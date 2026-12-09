using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Cronitor.Tests;

public class ErrorCaptureCoreTests
{
    [Fact]
    public async Task Pushed_scopes_isolate_concurrent_async_flows_and_merge_with_per_call_options()
    {
        using var harness = new CaptureHarness(o => o.MaxBreadcrumbs = 2);
        harness.Client.SetTag("root", "yes");
        harness.Client.SetTag("shared", "root");
        harness.Client.AddBreadcrumb("root-crumb", category: "init");

        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;

        async Task RunFlowAsync(string id)
        {
            using (harness.Client.PushScope())
            {
                harness.Client.SetUser(new CronitorUser
                {
                    Id = $"user-{id}",
                    Username = $"name-{id}",
                    Email = $"{id}@example.com",
                    IpAddress = $"10.0.0.{id}",
                    Other = new Dictionary<string, string> { ["tier"] = $"tier-{id}" },
                });
                harness.Client.SetTag("flow", id);
                harness.Client.SetTag("shared", $"scope-{id}");
                harness.Client.SetContext("order", new { Id = id });
                harness.Client.SetExtra("flow_extra", id);
                harness.Client.SetExtra("override_me", "from-scope");
                harness.Client.ConfigureScope(s =>
                {
                    s.Transaction = $"GET /orders/{id}";
                    s.Level = CaptureLevel.Warning;
                    s.Fingerprint = new[] { "scope-fp", id };
                    s.Request = new CronitorRequest
                    {
                        Url = $"https://example.com/orders/{id}",
                        Method = "POST",
                        QueryString = $"id={id}",
                        Headers = new Dictionary<string, string> { ["X-Flow"] = id },
                        Cookies = $"sid={id}",
                        Data = new { Amount = 42 },
                        Env = new Dictionary<string, string> { ["REMOTE_ADDR"] = $"10.0.0.{id}" },
                    };
                });

                harness.Client.AddBreadcrumb($"crumb-1-{id}", category: "step", level: BreadcrumbLevel.Debug, data: new Dictionary<string, string> { ["n"] = "1" }, type: "default");
                harness.Client.AddBreadcrumb($"crumb-2-{id}", category: "step", level: BreadcrumbLevel.Info);

                if (Interlocked.Increment(ref entered) == 2)
                {
                    ready.TrySetResult(true);
                }

                await release.Task;
                await Task.Run(() =>
                {
                    harness.Client.CaptureMessage($"msg-{id}", new CaptureOptions
                    {
                        Tags = new Dictionary<string, string> { ["shared"] = $"call-{id}" },
                        Extra = new Dictionary<string, object?> { ["override_me"] = "from-call" },
                    });
                });
            }
        }

        var first = Task.Run(() => RunFlowAsync("1"));
        var second = Task.Run(() => RunFlowAsync("2"));
        await ready.Task;
        release.SetResult(true);
        await Task.WhenAll(first, second);

        // Root scope must be untouched after both pushed scopes are disposed.
        harness.Client.CaptureMessage("root-after");

        var events = harness.Envelopes().Select(e => e.Event).ToList();
        Assert.Equal(3, events.Count);

        foreach (var id in new[] { "1", "2" })
        {
            var ev = Assert.Single(events, e => e.GetProperty("message").GetProperty("formatted").GetString() == $"msg-{id}");
            Assert.Equal("warning", ev.GetProperty("level").GetString());
            Assert.Equal($"GET /orders/{id}", ev.GetProperty("transaction").GetString());
            Assert.Equal(new[] { "scope-fp", id }, ev.GetProperty("fingerprint").EnumerateArray().Select(p => p.GetString()));

            var user = ev.GetProperty("user");
            Assert.Equal($"user-{id}", user.GetProperty("id").GetString());
            Assert.Equal($"name-{id}", user.GetProperty("username").GetString());
            Assert.Equal($"{id}@example.com", user.GetProperty("email").GetString());
            Assert.Equal($"10.0.0.{id}", user.GetProperty("ip_address").GetString());
            Assert.Equal($"tier-{id}", user.GetProperty("tier").GetString());

            var tags = ev.GetProperty("tags");
            Assert.Equal("yes", tags.GetProperty("root").GetString());
            Assert.Equal(id, tags.GetProperty("flow").GetString());
            Assert.Equal($"call-{id}", tags.GetProperty("shared").GetString());

            Assert.Equal(id, ev.GetProperty("contexts").GetProperty("order").GetProperty("Id").GetString());
            Assert.Equal(id, ev.GetProperty("extra").GetProperty("flow_extra").GetString());
            Assert.Equal("from-call", ev.GetProperty("extra").GetProperty("override_me").GetString());

            var crumbs = ev.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
            Assert.Equal(2, crumbs.Count);
            Assert.Equal($"crumb-1-{id}", crumbs[0].GetProperty("message").GetString());
            Assert.Equal("debug", crumbs[0].GetProperty("level").GetString());
            Assert.Equal("1", crumbs[0].GetProperty("data").GetProperty("n").GetString());
            Assert.Equal($"crumb-2-{id}", crumbs[1].GetProperty("message").GetString());

            var request = ev.GetProperty("request");
            Assert.Equal($"https://example.com/orders/{id}", request.GetProperty("url").GetString());
            Assert.Equal("POST", request.GetProperty("method").GetString());
            Assert.Equal($"id={id}", request.GetProperty("query_string").GetString());
            Assert.Equal(id, request.GetProperty("headers").GetProperty("X-Flow").GetString());
            Assert.Equal($"sid={id}", request.GetProperty("cookies").GetString());
            Assert.Equal(42, request.GetProperty("data").GetProperty("Amount").GetInt32());
            Assert.Equal($"10.0.0.{id}", request.GetProperty("env").GetProperty("REMOTE_ADDR").GetString());
        }

        var rootEv = Assert.Single(events, e => e.GetProperty("message").GetProperty("formatted").GetString() == "root-after");
        Assert.False(rootEv.TryGetProperty("user", out _));
        Assert.False(rootEv.TryGetProperty("request", out _));
        Assert.False(rootEv.TryGetProperty("transaction", out _));
        Assert.Equal("root", rootEv.GetProperty("tags").GetProperty("shared").GetString());
        var rootCrumb = Assert.Single(rootEv.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray());
        Assert.Equal("root-crumb", rootCrumb.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Monitor_and_JobAsync_captures_use_the_active_scope()
    {
        using var harness = new CaptureHarness();

        using (harness.Client.PushScope())
        {
            harness.Client.SetUser(new CronitorUser { Id = "job-user" });
            harness.Client.AddBreadcrumb("before-job");

            harness.Client.Monitor("m1").CaptureMessage("monitor-msg");
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                harness.Client.JobAsync<int>("j1", () => throw new InvalidOperationException("job-boom")));
        }

        var envelopes = harness.Envelopes();
        Assert.Equal(2, envelopes.Count);
        Assert.All(envelopes, e =>
        {
            Assert.Equal("job-user", e.Event.GetProperty("user").GetProperty("id").GetString());
            Assert.Equal("before-job", Assert.Single(e.Event.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray()).GetProperty("message").GetString());
        });
    }

    [Fact]
    public void Global_hook_handlers_build_expected_events_and_flush_unhandled_exceptions()
    {
        using var harness = new CaptureHarness();
        harness.Client.Options.CaptureUnhandledExceptions = true;
        var hooks = new GlobalHooks(harness.Client);

        var fatal = new InvalidOperationException("crash");
        hooks.OnUnhandledException(this, new UnhandledExceptionEventArgs(fatal, isTerminating: true));

        // UnhandledException flushes synchronously before returning, so the envelope is already posted.
        List<SentEnvelope> sentAfterCrash;
        lock (harness.Http.Requests)
        {
            sentAfterCrash = harness.Http.Requests
                .Where(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/e", StringComparison.Ordinal))
                .Select(SentEnvelope.Parse)
                .ToList();
        }

        var crashEnvelope = Assert.Single(sentAfterCrash);
        Assert.Equal("fatal", crashEnvelope.Event.GetProperty("level").GetString());
        var crashMech = crashEnvelope.Exceptions[0].GetProperty("mechanism");
        Assert.Equal("AppDomain.UnhandledException", crashMech.GetProperty("type").GetString());
        Assert.False(crashMech.GetProperty("handled").GetBoolean());

        var unobserved = new AggregateException(new InvalidOperationException("bg"));
        var unobservedArgs = new UnobservedTaskExceptionEventArgs(unobserved);
        hooks.OnUnobservedTaskException(this, unobservedArgs);

        Assert.False(unobservedArgs.Observed);
        var all = harness.Envelopes();
        Assert.Equal(2, all.Count);
        Assert.Equal("error", all[1].Event.GetProperty("level").GetString());
        var taskMech = all[1].Exceptions[all[1].Exceptions.GetArrayLength() - 1].GetProperty("mechanism");
        Assert.Equal("UnobservedTaskException", taskMech.GetProperty("type").GetString());
        Assert.False(taskMech.GetProperty("handled").GetBoolean());
    }

    [Fact]
    public void Only_the_first_configured_client_installs_global_hooks_and_releases_them_on_dispose()
    {
        var noKey = new CronitorClient(new CronitorOptions { IngestKey = null, CaptureUnhandledExceptions = true }, new FakeHttpMessageHandler());
        var disabled = new CronitorClient(new CronitorOptions { IngestKey = CaptureHarness.IngestKey, CaptureUnhandledExceptions = false }, new FakeHttpMessageHandler());
        var first = new CronitorClient(new CronitorOptions { IngestKey = CaptureHarness.IngestKey, CaptureUnhandledExceptions = true }, new FakeHttpMessageHandler());
        var second = new CronitorClient(new CronitorOptions { IngestKey = CaptureHarness.IngestKey, CaptureUnhandledExceptions = true }, new FakeHttpMessageHandler());

        try
        {
            Assert.False(noKey.OwnsGlobalHooks);
            Assert.False(disabled.OwnsGlobalHooks);
            Assert.True(first.OwnsGlobalHooks);
            Assert.False(second.OwnsGlobalHooks);

            first.Dispose();

            using var third = new CronitorClient(new CronitorOptions { IngestKey = CaptureHarness.IngestKey, CaptureUnhandledExceptions = true }, new FakeHttpMessageHandler());
            Assert.True(third.OwnsGlobalHooks);
        }
        finally
        {
            second.Dispose();
            first.Dispose();
            disabled.Dispose();
            noKey.Dispose();
        }
    }

    [Fact]
    public void BeforeSend_can_drop_or_modify_events_and_a_throwing_callback_sends_unchanged_and_logs_once()
    {
        using var harness = new CaptureHarness(o =>
        {
            o.BeforeSend = ev =>
            {
                if (ev.Exception is ArgumentException)
                {
                    return null;
                }

                ev.Level = CaptureLevel.Warning;
                ev.Tags["modified"] = "true";
                ev.Extra["added"] = 99;
                ev.Contexts["custom"] = new { Ok = true };
                ev.User = new CronitorUser { Id = "u-before" };
                ev.Request = new CronitorRequest { Url = "https://example.com/a", Method = "GET" };
                ev.Transaction = "tx-before";
                ev.Fingerprint = new[] { "custom-fp" };
                ev.Release = "rel-before";
                ev.Environment = "env-before";
                ev.Breadcrumbs.Add(new CronitorBreadcrumb("from-before-send"));
                return ev;
            };
        });

        Assert.Null(harness.Client.CaptureException(new ArgumentException("dropped")));
        var keptId = harness.Client.CaptureException(new InvalidOperationException("kept"));
        Assert.NotNull(keptId);

        var sent = harness.Event();
        Assert.Equal("warning", sent.GetProperty("level").GetString());
        Assert.Equal("true", sent.GetProperty("tags").GetProperty("modified").GetString());
        Assert.Equal(99, sent.GetProperty("extra").GetProperty("added").GetInt32());
        Assert.True(sent.GetProperty("contexts").GetProperty("custom").GetProperty("Ok").GetBoolean());
        Assert.Equal("u-before", sent.GetProperty("user").GetProperty("id").GetString());
        Assert.Equal("https://example.com/a", sent.GetProperty("request").GetProperty("url").GetString());
        Assert.Equal("tx-before", sent.GetProperty("transaction").GetString());
        Assert.Equal("custom-fp", Assert.Single(sent.GetProperty("fingerprint").EnumerateArray()).GetString());
        Assert.Equal("rel-before", sent.GetProperty("release").GetString());
        Assert.Equal("env-before", sent.GetProperty("environment").GetString());
        Assert.Equal("from-before-send", Assert.Single(sent.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray()).GetProperty("message").GetString());

        using var throwing = new CaptureHarness(o =>
        {
            o.BeforeSend = ev =>
            {
                ev.Tags["corrupted"] = "yes";
                ev.Level = CaptureLevel.Fatal;
                throw new InvalidOperationException("callback failed");
            };
        });

        Assert.NotNull(throwing.Client.CaptureMessage("first"));
        Assert.NotNull(throwing.Client.CaptureMessage("second"));

        var envelopes = throwing.Envelopes();
        Assert.Equal(2, envelopes.Count);
        Assert.All(envelopes, e =>
        {
            Assert.Equal("info", e.Event.GetProperty("level").GetString());
            Assert.False(e.Event.GetProperty("tags").TryGetProperty("corrupted", out _));
        });
        var warning = Assert.Single(throwing.Log.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("BeforeSend", warning.Message);
    }

    [Fact]
    public void SampleRate_drops_before_BeforeSend_and_ignores_invalid_values_with_one_warning()
    {
        var beforeSendCalls = 0;
        using var zero = new CaptureHarness(o =>
        {
            o.SampleRate = 0.0;
            o.BeforeSend = ev =>
            {
                beforeSendCalls++;
                return ev;
            };
        });

        Assert.Null(zero.Client.CaptureMessage("dropped"));
        Assert.Null(zero.Client.CaptureException(new InvalidOperationException("dropped")));
        Assert.Equal(0, beforeSendCalls);
        Assert.Empty(zero.Envelopes());

        using var invalid = new CaptureHarness(o => o.SampleRate = 1.5);
        Assert.NotNull(invalid.Client.CaptureMessage("one"));
        Assert.NotNull(invalid.Client.CaptureMessage("two"));
        Assert.Equal(2, invalid.Envelopes().Count);
        var warning = Assert.Single(invalid.Log.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("SampleRate", warning.Message);
    }

    [Fact]
    public void Runtime_frames_including_global_namespace_Interop_are_not_in_app_and_prefixes_override()
    {
        Exception ioException;
        try
        {
            using var _ = File.OpenRead(Path.Combine(Path.GetTempPath(), $"cronitor-missing-{Guid.NewGuid():N}"));
            throw new InvalidOperationException("unreachable");
        }
        catch (Exception ex)
        {
            ioException = ex;
        }

        using var defaultHarness = new CaptureHarness();
        defaultHarness.Client.CaptureException(ioException);

        var frames = defaultHarness.Event().GetProperty("exception").GetProperty("values")[0]
            .GetProperty("stacktrace").GetProperty("frames").EnumerateArray().ToList();
        var runtimeFrames = frames.Where(f => f.GetProperty("module").GetString() != typeof(ErrorCaptureCoreTests).FullName).ToList();
        Assert.NotEmpty(runtimeFrames);
        Assert.All(runtimeFrames, f => Assert.False(f.GetProperty("in_app").GetBoolean(), f.GetProperty("module").GetString()));
        var interopFrames = runtimeFrames.Where(f => f.GetProperty("module").GetString()!.StartsWith("Interop", StringComparison.Ordinal)).ToList();
        if (!OperatingSystem.IsWindows())
        {
            Assert.NotEmpty(interopFrames);
        }

        Assert.All(interopFrames, f => Assert.False(f.GetProperty("in_app").GetBoolean()));
        var testFrame = Assert.Single(frames, f => f.GetProperty("module").GetString() == typeof(ErrorCaptureCoreTests).FullName);
        Assert.True(testFrame.GetProperty("in_app").GetBoolean());

        using var overrideHarness = new CaptureHarness(o =>
        {
            o.InAppExclude.Add("Cronitor.Tests");
            o.InAppInclude.Add("System.IO.");
        });
        overrideHarness.Client.CaptureException(ioException);

        var overridden = overrideHarness.Event().GetProperty("exception").GetProperty("values")[0]
            .GetProperty("stacktrace").GetProperty("frames").EnumerateArray().ToList();
        var excludedTestFrame = Assert.Single(overridden, f => f.GetProperty("module").GetString() == typeof(ErrorCaptureCoreTests).FullName);
        Assert.False(excludedTestFrame.GetProperty("in_app").GetBoolean());
        var includedIoFrames = overridden.Where(f => f.GetProperty("module").GetString()!.StartsWith("System.IO.", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(includedIoFrames);
        Assert.All(includedIoFrames, f => Assert.True(f.GetProperty("in_app").GetBoolean()));
    }

    [Fact]
    public void Exception_Data_string_entries_are_sent_in_mechanism_data_and_non_string_keys_are_skipped()
    {
        using var harness = new CaptureHarness();
        var inner = new ArgumentException("bad arg");
        inner.Data["inner_key"] = "inner_val";
        inner.Data[123] = "ignored";
        var outer = new InvalidOperationException("failed", inner);
        outer.Data["order_id"] = 42;
        outer.Data[new object()] = "also-ignored";
        outer.Data["long"] = new string('a', 5000);

        harness.Client.CaptureException(outer);

        var values = harness.Event().GetProperty("exception").GetProperty("values").EnumerateArray().ToList();
        Assert.Equal(2, values.Count);

        var innerData = values[0].GetProperty("mechanism").GetProperty("data");
        Assert.Equal("inner_val", innerData.GetProperty("inner_key").GetString());
        Assert.Single(innerData.EnumerateObject());

        var outerData = values[1].GetProperty("mechanism").GetProperty("data");
        Assert.Equal(42, outerData.GetProperty("order_id").GetInt32());
        Assert.Equal(4000, outerData.GetProperty("long").GetString()!.Length);
        Assert.Equal(2, outerData.EnumerateObject().Count());
    }

    [Fact]
    public void Envelope_trimming_drops_breadcrumbs_and_request_details_before_cutting_frames()
    {
        var ev = new Dictionary<string, object?>
        {
            ["extra"] = new Dictionary<string, object?>(),
            ["breadcrumbs"] = new Dictionary<string, object?>
            {
                ["values"] = Enumerable.Range(0, 100)
                    .Select(_ => (object?)new Dictionary<string, object?> { ["message"] = new string('b', 5000) })
                    .ToList(),
            },
            ["request"] = new Dictionary<string, object?>
            {
                ["url"] = "https://example.com/orders",
                ["method"] = "POST",
                ["data"] = new string('d', 950_000),
                ["cookies"] = "sid=abc",
                ["headers"] = new Dictionary<string, object?> { ["X-Test"] = "1" },
            },
            ["exception"] = new Dictionary<string, object?>
            {
                ["values"] = new List<object?>
                {
                    new Dictionary<string, object?>
                    {
                        ["stacktrace"] = new Dictionary<string, object?>
                        {
                            ["frames"] = Enumerable.Range(0, 30)
                                .Select(i => (object?)new Dictionary<string, object?> { ["function"] = $"F{i}" })
                                .ToList(),
                        },
                    },
                },
            },
        };

        var bytes = Envelope.EventBytes(ev);
        var parsed = JsonDocument.Parse(bytes).RootElement;

        Assert.InRange(bytes.Length, 1, Envelope.MaxEventBytes);
        Assert.False(parsed.TryGetProperty("breadcrumbs", out _));
        var req = parsed.GetProperty("request");
        Assert.Equal("https://example.com/orders", req.GetProperty("url").GetString());
        Assert.Equal("POST", req.GetProperty("method").GetString());
        Assert.False(req.TryGetProperty("data", out _));
        Assert.False(req.TryGetProperty("cookies", out _));
        Assert.False(req.TryGetProperty("headers", out _));
        Assert.Equal(30, parsed.GetProperty("exception").GetProperty("values")[0].GetProperty("stacktrace").GetProperty("frames").GetArrayLength());
    }
}

[Collection("env")]
public class AutoDetectTests
{
    private static EnvScope CleanEnv(params (string Name, string? Value)[] vars) =>
        EnvScope.Set(new (string, string?)[]
        {
            ("CRONITOR_ENVIRONMENT", null),
            ("CRONITOR_RELEASE", null),
            ("DOTNET_ENVIRONMENT", null),
            ("ASPNETCORE_ENVIRONMENT", null),
        }.Concat(vars).ToArray());

    [Fact]
    public async Task Auto_detected_environment_and_release_apply_to_error_events_only_and_never_pings()
    {
        using var _ = CleanEnv(("DOTNET_ENVIRONMENT", "Development"));
        var http = new FakeHttpMessageHandler();
        var options = new CronitorOptions
        {
            ApiKey = CaptureHarness.ApiKey,
            IngestKey = CaptureHarness.IngestKey,
            CaptureUnhandledExceptions = false,
            RetryBackoff = TimeSpan.Zero,
        };
        using var client = new CronitorClient(options, http);

        Assert.True(await client.Monitor("hb").PingAsync());
        await client.JobAsync("job-1", () => Task.CompletedTask);
        client.CaptureMessage("hello");
        Assert.True(client.Flush(TimeSpan.FromSeconds(10)));

        var pings = http.Requests.Where(r => r.Method == HttpMethod.Get).ToList();
        Assert.Equal(3, pings.Count);
        Assert.All(pings, p => Assert.Null(p.QueryValue("env")));

        var envelope = SentEnvelope.Parse(Assert.Single(http.Requests, r => r.Method == HttpMethod.Post));
        Assert.Equal("development", envelope.Event.GetProperty("environment").GetString());
        Assert.Contains("@", envelope.Event.GetProperty("release").GetString());
    }

    [Theory]
    [InlineData(null, null, null, null, "production")]
    [InlineData(null, null, null, "Staging", "staging")]
    [InlineData(null, null, "Production", "Development", "production")]
    [InlineData(null, null, "QA", null, "QA")]
    [InlineData(null, "custom-cronitor", "Development", "Staging", "custom-cronitor")]
    [InlineData("explicit-opt", "custom-cronitor", "Development", "Staging", "explicit-opt")]
    public void Environment_precedence_and_normalization(
        string? optionEnv,
        string? cronitorEnv,
        string? dotnetEnv,
        string? aspnetEnv,
        string expected)
    {
        using var _ = CleanEnv(
            ("CRONITOR_ENVIRONMENT", cronitorEnv),
            ("DOTNET_ENVIRONMENT", dotnetEnv),
            ("ASPNETCORE_ENVIRONMENT", aspnetEnv));

        using var harness = new CaptureHarness(o => o.Environment = optionEnv);
        harness.Client.CaptureMessage("hello");

        Assert.Equal(expected, harness.Event().GetProperty("environment").GetString());
    }
}
