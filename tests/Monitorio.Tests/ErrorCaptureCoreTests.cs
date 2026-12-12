using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Monitorio.Tests;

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
                harness.Client.SetUser(new MonitorioUser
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
                    s.Request = new MonitorioRequest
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
            Assert.False(user.TryGetProperty("tier", out _));
            Assert.Equal($"tier-{id}", user.GetProperty("other").GetProperty("tier").GetString());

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
            harness.Client.SetUser(new MonitorioUser { Id = "job-user" });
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
    public void Unobserved_task_exceptions_are_sent_as_the_exceptions_the_task_threw()
    {
        using var harness = new CaptureHarness();
        harness.Client.Options.CaptureUnhandledExceptions = true;
        var hooks = new GlobalHooks(harness.Client);

        static Exception Thrown(Exception exception)
        {
            try
            {
                throw exception;
            }
            catch (Exception caught)
            {
                return caught;
            }
        }

        void Unobserved(AggregateException wrapper) =>
            hooks.OnUnobservedTaskException(this, new UnobservedTaskExceptionEventArgs(wrapper));

        // The runtime hands over a wrapper whose text is the same for every task.
        var failure = Thrown(new InvalidOperationException("order failed", new ArgumentException("bad id")));
        var wrapper = new AggregateException("A Task's exception(s) were not observed.", failure);
        Unobserved(wrapper);

        // Nested wrappers are flattened: one event for each exception a task threw.
        Unobserved(new AggregateException(Thrown(new TimeoutException("second")), new AggregateException(Thrown(new FormatException("third")))));

        // The wrapper and what it held count as captured; a member captured earlier is not sent again.
        Assert.Null(harness.Client.CaptureException(wrapper));
        Assert.Null(harness.Client.CaptureException(failure));
        var known = Thrown(new InvalidOperationException("known"));
        Assert.NotNull(harness.Client.CaptureException(known));
        Unobserved(new AggregateException(known, Thrown(new InvalidOperationException("fresh"))));

        // A wrapper that holds nothing is sent as it is.
        Unobserved(new AggregateException("empty"));

        var envelopes = harness.Envelopes();
        var sent = envelopes
            .Select(e => string.Join(" <- ", e.Exceptions.EnumerateArray().Reverse().Select(v => $"{v.GetProperty("type").GetString()}: {v.GetProperty("value").GetString()}")))
            .ToList();
        Assert.Equal(
            new[]
            {
                "System.InvalidOperationException: order failed <- System.ArgumentException: bad id",
                "System.TimeoutException: second",
                "System.FormatException: third",
                "System.InvalidOperationException: known",
                "System.InvalidOperationException: fresh",
                "System.AggregateException: empty",
            },
            sent);

        foreach (var index in new[] { 0, 1, 2, 4, 5 })
        {
            var primary = envelopes[index].Exceptions[envelopes[index].Exceptions.GetArrayLength() - 1];
            Assert.Equal("UnobservedTaskException", primary.GetProperty("mechanism").GetProperty("type").GetString());
            Assert.False(primary.GetProperty("mechanism").GetProperty("handled").GetBoolean());
            Assert.Equal("error", envelopes[index].Event.GetProperty("level").GetString());
        }

        // The primary exception has the frames of the throw, not of the finalizer thread.
        var frames = envelopes[0].Exceptions[1].GetProperty("stacktrace").GetProperty("frames");
        Assert.Contains("Thrown", frames[frames.GetArrayLength() - 1].GetProperty("function").GetString());
    }

    [Fact]
    public async Task Captures_of_an_exception_nothing_handled_use_the_scope_it_was_thrown_in()
    {
        using var harness = new CaptureHarness();
        harness.Client.Options.CaptureUnhandledExceptions = true;
        var hooks = new GlobalHooks(harness.Client);

        // Throws inside a pushed scope and tells the hooks, as the runtime does at every throw.
        Exception ThrowIn(string scope, Exception exception)
        {
            using (harness.Client.PushScope())
            {
                harness.Client.SetTag("thrown_in", scope);
                try
                {
                    throw exception;
                }
                catch (Exception caught)
                {
                    hooks.OnFirstChanceException(this, new FirstChanceExceptionEventArgs(caught));
                    return caught;
                }
            }
        }

        hooks.OnUnobservedTaskException(this, new UnobservedTaskExceptionEventArgs(new AggregateException(ThrowIn("task", new TimeoutException("task")))));

        // A wrapper thrown outside every scope uses the scope of what it wraps.
        var wrapper = new InvalidOperationException("wrapper", ThrowIn("inner", new FormatException("inner")));
        hooks.OnUnhandledException(this, new UnhandledExceptionEventArgs(wrapper, isTerminating: true));

        // A rethrow further out does not replace the scope of the first throw.
        var rethrown = ThrowIn("first", new ArgumentException("rethrown"));
        using (harness.Client.PushScope())
        {
            harness.Client.SetTag("thrown_in", "outer");
            hooks.OnFirstChanceException(this, new FirstChanceExceptionEventArgs(rethrown));
        }

        hooks.OnUnhandledException(this, new UnhandledExceptionEventArgs(rethrown, isTerminating: true));

        var failure = ThrowIn("job", new InvalidOperationException("job failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Client.JobAsync("j1", () => Task.FromException(failure)));

        // A capture the application makes itself keeps the scope that is active where it is made.
        harness.Client.CaptureException(ThrowIn("manual", new InvalidOperationException("manual")));
        harness.Client.ConfigureScope(scope => Assert.False(scope.Tags.ContainsKey("thrown_in")));

        var sent = harness.Envelopes()
            .Select(e => $"{e.Exceptions[e.Exceptions.GetArrayLength() - 1].GetProperty("value").GetString()}={e.Tag("thrown_in")}")
            .ToList();
        Assert.Equal(new[] { "task=task", "wrapper=inner", "rethrown=first", "job failed=job", "manual=" }, sent);
    }

    [Fact]
    public void The_first_chance_handler_never_throws_and_records_nothing_when_capture_is_off()
    {
        using var harness = new CaptureHarness();
        var hooks = new GlobalHooks(harness.Client);
        var thrown = new InvalidOperationException("boom");

        using (harness.Client.PushScope())
        {
            hooks.OnFirstChanceException(this, new FirstChanceExceptionEventArgs(thrown));
            Assert.Null(harness.Client.EnterScopeAtThrow(thrown));

            harness.Client.Options.CaptureUnhandledExceptions = true;
            hooks.OnFirstChanceException(this, new FirstChanceExceptionEventArgs(null!));
            hooks.OnFirstChanceException(this, new FirstChanceExceptionEventArgs(thrown));
        }

        using var entered = harness.Client.EnterScopeAtThrow(thrown);
        Assert.NotNull(entered);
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
                ev.User = new MonitorioUser
                {
                    Id = "u-before",
                    Other = new Dictionary<string, string> { ["email"] = "other@example.com", ["plan"] = "pro" },
                };
                ev.Request = new MonitorioRequest { Url = "https://example.com/a", Method = "GET" };
                ev.Transaction = "tx-before";
                ev.Fingerprint = new[] { "custom-fp" };
                ev.Release = "rel-before";
                ev.Environment = "env-before";
                ev.Breadcrumbs.Add(new MonitorioBreadcrumb("from-before-send"));
                ((List<string>)ev.Extra["items"]!).Add("before");
                return ev;
            };
        });

        harness.Client.SetExtra("items", new List<string> { "seed" });
        Assert.Null(harness.Client.CaptureException(new ArgumentException("dropped")));
        var keptId = harness.Client.CaptureException(new InvalidOperationException("kept"));
        Assert.NotNull(keptId);
        Assert.NotNull(harness.Client.CaptureMessage("second-kept"));

        var sentEnvelopes = harness.Envelopes();
        Assert.Equal(2, sentEnvelopes.Count);
        var sent = sentEnvelopes[0].Event;
        Assert.Equal("warning", sent.GetProperty("level").GetString());
        Assert.Equal("true", sent.GetProperty("tags").GetProperty("modified").GetString());
        Assert.Equal(99, sent.GetProperty("extra").GetProperty("added").GetInt32());
        Assert.Equal(new[] { "seed", "before" }, sentEnvelopes[1].Event.GetProperty("extra").GetProperty("items").EnumerateArray().Select(e => e.GetString()));
        Assert.True(sent.GetProperty("contexts").GetProperty("custom").GetProperty("Ok").GetBoolean());
        var sentUser = sent.GetProperty("user");
        Assert.Equal("u-before", sentUser.GetProperty("id").GetString());
        Assert.False(sentUser.TryGetProperty("email", out _));
        Assert.Equal("other@example.com", sentUser.GetProperty("other").GetProperty("email").GetString());
        Assert.Equal("pro", sentUser.GetProperty("other").GetProperty("plan").GetString());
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
                ((IDictionary<string, string>)ev.Contexts["tenant"]!)["id"] = "mutated";
                ((IDictionary<string, object?>)ev.Extra["nested"]!)["flag"] = "mutated";
                throw new InvalidOperationException("callback failed");
            };
        });

        throwing.Client.SetContext("tenant", new Dictionary<string, string> { ["id"] = "original" });
        throwing.Client.SetExtra("nested", new Dictionary<string, object?> { ["flag"] = "original" });
        Assert.NotNull(throwing.Client.CaptureMessage("first"));
        Assert.NotNull(throwing.Client.CaptureMessage("second"));

        var envelopes = throwing.Envelopes();
        Assert.Equal(2, envelopes.Count);
        Assert.All(envelopes, e =>
        {
            Assert.Equal("info", e.Event.GetProperty("level").GetString());
            Assert.False(e.Event.GetProperty("tags").TryGetProperty("corrupted", out _));
            Assert.Equal("original", e.Event.GetProperty("contexts").GetProperty("tenant").GetProperty("id").GetString());
            Assert.Equal("original", e.Event.GetProperty("extra").GetProperty("nested").GetProperty("flag").GetString());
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
            using var _ = File.OpenRead(Path.Combine(Path.GetTempPath(), $"monitorio-missing-{Guid.NewGuid():N}"));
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
            o.InAppExclude.Add("Monitorio.Tests");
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

    [Fact]
    public void Concurrent_captures_of_the_same_exception_send_at_most_once()
    {
        using var harness = new CaptureHarness();
        const int iterations = 200;
        const int threads = 8;

        for (var i = 0; i < iterations; i++)
        {
            var shared = new InvalidOperationException($"shared-{i}");
            var ids = new string?[threads];
            using var barrier = new Barrier(threads);
            var workers = Enumerable.Range(0, threads).Select(index => new Thread(() =>
            {
                barrier.SignalAndWait();
                ids[index] = harness.Client.CaptureException(shared);
            })).ToList();

            workers.ForEach(w => w.Start());
            workers.ForEach(w => w.Join());

            Assert.Single(ids, id => id is not null);
        }

        Assert.Equal(iterations, harness.Envelopes().Count);
    }

    [Fact]
    public void Envelope_trimming_drops_request_env_exception_data_and_contexts_before_cutting_frames()
    {
        var ev = new Dictionary<string, object?>
        {
            ["extra"] = new Dictionary<string, object?>(),
            ["request"] = new Dictionary<string, object?>
            {
                ["url"] = "https://example.com/orders",
                ["env"] = new Dictionary<string, object?> { ["BIG"] = new string('e', 500_000) },
            },
            ["contexts"] = new Dictionary<string, object?>
            {
                ["runtime"] = new Dictionary<string, object?> { ["name"] = ".NET" },
                ["os"] = new Dictionary<string, object?> { ["name"] = "Linux" },
                ["app"] = new Dictionary<string, object?> { ["app_name"] = "demo" },
                ["cart"] = new Dictionary<string, object?> { ["blob"] = new string('c', 950_000) },
            },
            ["exception"] = new Dictionary<string, object?>
            {
                ["values"] = new List<object?>
                {
                    new Dictionary<string, object?>
                    {
                        ["mechanism"] = new Dictionary<string, object?>
                        {
                            ["type"] = "generic",
                            ["handled"] = true,
                            ["data"] = new Dictionary<string, object?> { ["blob"] = new string('d', 500_000) },
                        },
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
        Assert.False(parsed.GetProperty("request").TryGetProperty("env", out _));
        Assert.False(parsed.GetProperty("exception").GetProperty("values")[0].GetProperty("mechanism").TryGetProperty("data", out _));
        var contexts = parsed.GetProperty("contexts");
        Assert.True(contexts.TryGetProperty("runtime", out _));
        Assert.True(contexts.TryGetProperty("os", out _));
        Assert.True(contexts.TryGetProperty("app", out _));
        Assert.False(contexts.TryGetProperty("cart", out _));
        Assert.Equal(30, parsed.GetProperty("exception").GetProperty("values")[0].GetProperty("stacktrace").GetProperty("frames").GetArrayLength());
        var trimmed = parsed.GetProperty("extra").GetProperty("_trimmed").GetString()!;
        Assert.Contains("request details dropped", trimmed);
        Assert.Contains("exception data dropped", trimmed);
        Assert.Contains("custom contexts dropped", trimmed);

        using var harness = new CaptureHarness();
        Exception BuildChain(int depth, Exception? inner)
        {
            var current = new InvalidOperationException($"layer {depth}", inner);
            for (var i = 0; i < 120; i++)
            {
                current.Data[$"blob{i}"] = new string('x', 4000);
            }

            return current;
        }

        harness.Client.CaptureException(BuildChain(3, BuildChain(2, BuildChain(1, null))));

        using (harness.Client.PushScope())
        {
            harness.Client.SetContext("cart", new Dictionary<string, object?>
            {
                ["rows"] = Enumerable.Range(0, 120).Select(_ => new string('中', 4000)).ToList(),
            });
            harness.Client.CaptureException(new InvalidOperationException("large-context"));
        }

        using (harness.Client.PushScope())
        {
            harness.Client.ConfigureScope(s => s.Request = new MonitorioRequest
            {
                Url = "https://example.com/env",
                Env = Enumerable.Range(0, 200).ToDictionary(i => $"VAR_{i}", _ => new string('中', 4000)),
            });
            harness.Client.CaptureException(new InvalidOperationException("large-env"));
        }

        var envelopes = harness.Envelopes();
        Assert.Equal(3, envelopes.Count);
        Assert.All(envelopes, envelope => Assert.InRange(envelope.PayloadBytes, 1, Envelope.MaxEventBytes));
        Assert.Contains("request details dropped", envelopes[2].Event.GetProperty("extra").GetProperty("_trimmed").GetString());
    }

    [Fact]
    public void Scope_dispose_handles_out_of_order_and_cross_flow_disposal()
    {
        using var harness = new CaptureHarness();

        var outer = harness.Client.PushScope();
        harness.Client.SetTag("where", "outer");
        var inner = harness.Client.PushScope();
        harness.Client.SetTag("where", "inner");

        outer.Dispose();
        inner.Dispose();

        harness.Client.SetTag("after", "root-write");
        string? seenOnFreshThread = null;
        var fresh = new Thread(() =>
            harness.Client.ConfigureScope(s => seenOnFreshThread = s.Tags.TryGetValue("after", out var v) ? v : null));
        using (ExecutionContext.SuppressFlow())
        {
            fresh.Start();
        }

        fresh.Join();
        harness.Client.CaptureMessage("after-out-of-order");

        IDisposable? flowAHandle = null;
        var flowA = new Thread(() =>
        {
            harness.Client.PushScope();
            harness.Client.SetUser(new MonitorioUser { Id = "alice" });
            flowAHandle = harness.Client.PushScope();
        });
        using (ExecutionContext.SuppressFlow())
        {
            flowA.Start();
        }

        flowA.Join();

        var flowB = new Thread(() =>
        {
            using (harness.Client.PushScope())
            {
                harness.Client.SetUser(new MonitorioUser { Id = "bob" });
                flowAHandle!.Dispose();
                harness.Client.CaptureMessage("from-flow-b");
            }
        });
        using (ExecutionContext.SuppressFlow())
        {
            flowB.Start();
        }

        flowB.Join();

        var flowC = new Thread(() => harness.Client.CaptureMessage("from-flow-c"));
        using (ExecutionContext.SuppressFlow())
        {
            flowC.Start();
        }

        flowC.Join();

        var events = harness.Envelopes().Select(e => e.Event).ToList();
        Assert.Equal(3, events.Count);
        Assert.Equal("root-write", seenOnFreshThread);
        Assert.False(events[0].GetProperty("tags").TryGetProperty("where", out _));
        Assert.Equal("bob", events[1].GetProperty("user").GetProperty("id").GetString());
        Assert.False(events[2].TryGetProperty("user", out _));
    }

    [Fact]
    public void Dedupe_covers_inner_exceptions_and_aggregate_members_across_manual_and_concurrent_captures()
    {
        using var harness = new CaptureHarness();

        var inner = new InvalidOperationException("inner-first");
        Assert.NotNull(harness.Client.CaptureException(inner));
        Assert.Null(harness.Client.CaptureException(new Exception("wrapper-after-inner", inner)));

        var memberA = new InvalidOperationException("agg-member-a");
        var memberB = new ArgumentException("agg-member-b");
        Assert.NotNull(harness.Client.CaptureException(new AggregateException(memberA, memberB)));
        Assert.Null(harness.Client.CaptureException(memberA));

        var capturedFirst = new InvalidOperationException("member-first");
        var unclaimedSibling = new InvalidOperationException("unclaimed-sibling");
        Assert.NotNull(harness.Client.CaptureException(capturedFirst));
        Assert.Null(harness.Client.CaptureException(new AggregateException(new AggregateException(capturedFirst), unclaimedSibling)));
        Assert.NotNull(harness.Client.CaptureException(unclaimedSibling));

        const int rounds = 50;
        for (var i = 0; i < rounds; i++)
        {
            var sharedInner = new InvalidOperationException($"race-inner-{i}");
            var sharedWrapper = new Exception($"race-wrapper-{i}", sharedInner);
            string? innerId = null;
            string? wrapperId = null;
            using var barrier = new Barrier(2);
            var t1 = new Thread(() =>
            {
                barrier.SignalAndWait();
                innerId = harness.Client.CaptureException(sharedInner);
            });
            var t2 = new Thread(() =>
            {
                barrier.SignalAndWait();
                wrapperId = harness.Client.CaptureException(sharedWrapper);
            });
            t1.Start();
            t2.Start();
            t1.Join();
            t2.Join();

            Assert.Equal(1, (innerId is not null ? 1 : 0) + (wrapperId is not null ? 1 : 0));
        }

        Assert.Equal(4 + rounds, harness.Envelopes().Count);
    }

    [Fact]
    public async Task Dedupe_covers_job_wrapper_rethrow_and_fire_and_forget_unobserved_task_hook()
    {
        using var harness = new CaptureHarness();
        harness.Client.Options.CaptureUnhandledExceptions = true;
        var hooks = new GlobalHooks(harness.Client);

        await Assert.ThrowsAsync<Exception>(() => harness.Client.JobAsync("wrap-job", async () =>
        {
            await Task.Yield();
            try
            {
                throw new InvalidOperationException("job-inner");
            }
            catch (Exception ex)
            {
                Assert.NotNull(harness.Client.CaptureException(ex));
                throw new Exception("job-wrapper", ex);
            }
        }));

        var faulted = harness.Client.JobAsync("ff-job", async () =>
        {
            await Task.Yield();
            throw new InvalidOperationException("ff-boom");
        });
        try
        {
            await faulted;
        }
        catch (InvalidOperationException)
        {
        }

        hooks.OnUnobservedTaskException(this, new UnobservedTaskExceptionEventArgs(faulted.Exception!));

        var envelopes = harness.Envelopes();
        Assert.Equal(2, envelopes.Count);
        Assert.Equal(1, envelopes.Count(e => e.Exceptions.EnumerateArray().Any(v => v.GetProperty("value").GetString() == "job-inner")));
        Assert.Equal(1, envelopes.Count(e => e.Exceptions.EnumerateArray().Any(v => v.GetProperty("value").GetString() == "ff-boom")));
    }

    [Fact]
    public void BeforeSend_reentrant_captures_are_dropped_without_recursion_and_guard_resets()
    {
        var depth = 0;
        var maxDepth = 0;
        var calls = 0;
        string? innerMessageId = "not-called";
        string? innerExceptionId = "not-called";
        MonitorioClient? client = null;

        using var harness = new CaptureHarness(o => o.BeforeSend = ev =>
        {
            var current = Interlocked.Increment(ref depth);
            maxDepth = Math.Max(maxDepth, current);
            calls++;
            try
            {
                if (ev.Message == "outer")
                {
                    innerMessageId = client!.CaptureMessage("reentrant-message");
                    innerExceptionId = client.CaptureException(new InvalidOperationException("reentrant-exception"));
                }
                else if (ev.Message == "throwing")
                {
                    Assert.Null(client!.CaptureMessage("reentrant-before-throw"));
                    throw new InvalidOperationException("boom");
                }

                return ev;
            }
            finally
            {
                Interlocked.Decrement(ref depth);
            }
        });
        client = harness.Client;

        Assert.NotNull(client.CaptureMessage("outer"));
        Assert.Null(innerMessageId);
        Assert.Null(innerExceptionId);
        Assert.NotNull(client.CaptureMessage("throwing"));
        Assert.NotNull(client.CaptureMessage("after-throw"));

        Assert.Equal(1, maxDepth);
        Assert.Equal(3, calls);
        var messages = harness.Envelopes().Select(e => e.Event.GetProperty("message").GetProperty("formatted").GetString()).ToList();
        Assert.Equal(new[] { "outer", "throwing", "after-throw" }, messages);
    }

    [Fact]
    public void Capture_and_hooks_never_throw_when_logger_and_BeforeSend_throw()
    {
        var http = new FakeHttpMessageHandler();
        using var noKey = new MonitorioClient(
            new MonitorioOptions { IngestKey = null, CaptureUnhandledExceptions = false },
            http,
            new ThrowingLogger());
        Assert.Null(noKey.CaptureException(new InvalidOperationException("no-key")));
        Assert.Null(noKey.CaptureMessage("no-key"));

        using var client = new MonitorioClient(
            new MonitorioOptions
            {
                IngestKey = CaptureHarness.IngestKey,
                CaptureUnhandledExceptions = false,
                SampleRate = 1.5,
                BeforeSend = _ => throw new InvalidOperationException("before-send failed"),
            },
            http,
            new ThrowingLogger());

        var eventId = client.CaptureException(new InvalidOperationException("boom"));
        Assert.NotNull(eventId);
        Assert.NotNull(client.CaptureMessage("hello"));
        client.Options.CaptureUnhandledExceptions = true;
        var hooks = new GlobalHooks(client);
        hooks.OnUnhandledException(this, new UnhandledExceptionEventArgs(new InvalidOperationException("fatal"), isTerminating: true));
        Assert.True(client.Flush(TimeSpan.FromSeconds(10)));

        var envelopes = http.Requests
            .Where(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/e", StringComparison.Ordinal))
            .Select(SentEnvelope.Parse)
            .ToList();
        Assert.Equal(3, envelopes.Count);
        Assert.Equal(eventId, envelopes[0].Event.GetProperty("event_id").GetString());
    }

    private sealed class ThrowingLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            throw new IOException("log sink unavailable");
    }
}

[Collection("env")]
public class AutoDetectTests
{
    private static EnvScope CleanEnv(params (string Name, string? Value)[] vars) =>
        EnvScope.Set(new (string, string?)[]
        {
            ("MONITORIO_ENVIRONMENT", null),
            ("MONITORIO_RELEASE", null),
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
        var options = new MonitorioOptions
        {
            ApiKey = CaptureHarness.ApiKey,
            IngestKey = CaptureHarness.IngestKey,
            CaptureUnhandledExceptions = false,
            RetryBackoff = TimeSpan.Zero,
        };
        using var client = new MonitorioClient(options, http);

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

    [Fact]
    public void Monitorio_environment_and_release_take_precedence_over_cronitor_fallback()
    {
        using (CleanEnv(
            ("MONITORIO_ENVIRONMENT", "monitorio-env"),
            ("CRONITOR_ENVIRONMENT", "cronitor-env"),
            ("MONITORIO_RELEASE", "monitorio-rel"),
            ("CRONITOR_RELEASE", "cronitor-rel")))
        {
            using var harness = new CaptureHarness(o =>
            {
                o.Environment = null;
                o.Release = null;
            });
            harness.Client.CaptureMessage("precedence");

            var ev = harness.Event();
            Assert.Equal("monitorio-env", ev.GetProperty("environment").GetString());
            Assert.Equal("monitorio-rel", ev.GetProperty("release").GetString());
        }

        using (CleanEnv(
            ("CRONITOR_ENVIRONMENT", "cronitor-env"),
            ("CRONITOR_RELEASE", "cronitor-rel")))
        {
            using var harness = new CaptureHarness(o =>
            {
                o.Environment = null;
                o.Release = null;
            });
            harness.Client.CaptureMessage("fallback");

            var ev = harness.Event();
            Assert.Equal("cronitor-env", ev.GetProperty("environment").GetString());
            Assert.Equal("cronitor-rel", ev.GetProperty("release").GetString());
        }
    }
}

/// <summary>
/// The hooks are owned by one client per process. A test class that runs in parallel and builds a
/// client with an ingest key can take them first, so this class is in the collection that never
/// runs beside another one.
/// </summary>
[Collection("env")]
public class GlobalHookOwnershipTests
{
    [Fact]
    public async Task A_crash_reported_after_await_left_a_pushed_scope_keeps_that_scope()
    {
        using var harness = new CaptureHarness(o => o.CaptureUnhandledExceptions = true);
        Assert.True(harness.Client.OwnsGlobalHooks);
        harness.Client.SetTag("root", "yes");

        async Task HandleOrderAsync()
        {
            using (harness.Client.PushScope())
            {
                harness.Client.SetTag("order", "1001");
                harness.Client.AddBreadcrumb("loading order");
                await Task.Yield();
                throw new InvalidOperationException("order failed");
            }
        }

        // As in `async Task Main`: the exception leaves the method, and with it the pushed scope,
        // before the unhandled-exception hook sees it.
        var crash = await Assert.ThrowsAsync<InvalidOperationException>(HandleOrderAsync);
        harness.Client.ConfigureScope(scope => Assert.False(scope.Tags.ContainsKey("order")));

        new GlobalHooks(harness.Client).OnUnhandledException(this, new UnhandledExceptionEventArgs(crash, isTerminating: true));

        var sent = harness.Event();
        Assert.Equal("fatal", sent.GetProperty("level").GetString());
        Assert.Equal("yes", sent.GetProperty("tags").GetProperty("root").GetString());
        Assert.Equal("1001", sent.GetProperty("tags").GetProperty("order").GetString());
        Assert.Equal("loading order", Assert.Single(sent.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray()).GetProperty("message").GetString());
    }

    [Fact]
    public void Disposing_the_hook_owner_stops_recording_scopes()
    {
        var harness = new CaptureHarness(o => o.CaptureUnhandledExceptions = true);
        Assert.True(harness.Client.OwnsGlobalHooks);

        Exception ThrowInScope()
        {
            using (harness.Client.PushScope())
            {
                try
                {
                    throw new InvalidOperationException("boom");
                }
                catch (Exception caught)
                {
                    return caught;
                }
            }
        }

        using (var entered = harness.Client.EnterScopeAtThrow(ThrowInScope()))
        {
            Assert.NotNull(entered);
        }

        harness.Dispose();
        Assert.Null(harness.Client.EnterScopeAtThrow(ThrowInScope()));
    }

    [Fact]
    public void Only_the_first_configured_client_installs_global_hooks_and_releases_them_on_dispose()
    {
        var noKey = new MonitorioClient(new MonitorioOptions { IngestKey = null, CaptureUnhandledExceptions = true }, new FakeHttpMessageHandler());
        var disabled = new MonitorioClient(new MonitorioOptions { IngestKey = CaptureHarness.IngestKey, CaptureUnhandledExceptions = false }, new FakeHttpMessageHandler());
        var first = new MonitorioClient(new MonitorioOptions { IngestKey = CaptureHarness.IngestKey, CaptureUnhandledExceptions = true }, new FakeHttpMessageHandler());
        var second = new MonitorioClient(new MonitorioOptions { IngestKey = CaptureHarness.IngestKey, CaptureUnhandledExceptions = true }, new FakeHttpMessageHandler());

        try
        {
            Assert.False(noKey.OwnsGlobalHooks);
            Assert.False(disabled.OwnsGlobalHooks);
            Assert.True(first.OwnsGlobalHooks);
            Assert.False(second.OwnsGlobalHooks);

            first.Dispose();

            using var third = new MonitorioClient(new MonitorioOptions { IngestKey = CaptureHarness.IngestKey, CaptureUnhandledExceptions = true }, new FakeHttpMessageHandler());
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
}
