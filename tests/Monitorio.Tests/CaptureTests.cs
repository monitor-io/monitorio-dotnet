using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Monitorio.Tests;

public class CaptureTests
{
    [Fact]
    public void CaptureException_posts_one_gzipped_envelope_to_the_ingest_host()
    {
        using var harness = new CaptureHarness();

        var eventId = harness.Client.CaptureException(Thrown(new InvalidOperationException("kaboom")));

        var envelope = Assert.Single(harness.Envelopes());
        Assert.Matches("^[0-9a-f]{32}$", eventId);
        Assert.Equal("https://ingest.monitor.io/e", envelope.Request.Uri.AbsoluteUri);
        Assert.Equal("application/x-sentry-envelope", envelope.Request.ContentType);
        Assert.Equal("gzip", string.Join(",", envelope.Request.Message.Content!.Headers.ContentEncoding));
        Assert.Equal(MonitorioClient.UserAgent, envelope.Request.Header("User-Agent"));
        Assert.Equal(
            $"Sentry sentry_key={CaptureHarness.IngestKey}, sentry_version=7, sentry_client={EventBuilder.SdkName}/{EventBuilder.SdkVersion}",
            envelope.Request.Header("X-Sentry-Auth"));
        Assert.Null(envelope.Request.Message.Headers.Authorization);

        Assert.Equal(eventId, envelope.Header.GetProperty("event_id").GetString());
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{6}Z$", envelope.Header.GetProperty("sent_at").GetString());
        Assert.Equal("monitorio-dotnet", envelope.Header.GetProperty("sdk").GetProperty("name").GetString());
        Assert.Equal(EventBuilder.SdkVersion, envelope.Header.GetProperty("sdk").GetProperty("version").GetString());
        Assert.Equal($"https://{CaptureHarness.IngestKey}@ingest.monitor.io/1", envelope.Header.GetProperty("dsn").GetString());

        Assert.Equal("event", envelope.ItemHeader.GetProperty("type").GetString());
        Assert.Equal("application/json", envelope.ItemHeader.GetProperty("content_type").GetString());
        Assert.Equal(envelope.PayloadBytes, envelope.ItemHeader.GetProperty("length").GetInt32());
    }

    [Fact]
    public void An_exception_event_carries_the_python_sdk_fields()
    {
        using var harness = new CaptureHarness();

        var eventId = harness.Client.CaptureException(Thrown(new InvalidOperationException("kaboom")));

        var sent = harness.Event();
        Assert.Equal(eventId, sent.GetProperty("event_id").GetString());
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{6}Z$", sent.GetProperty("timestamp").GetString());
        Assert.Equal("csharp", sent.GetProperty("platform").GetString());
        Assert.Equal("error", sent.GetProperty("level").GetString());
        Assert.Equal(System.Environment.MachineName, sent.GetProperty("server_name").GetString());
        Assert.Equal("monitorio-dotnet", sent.GetProperty("sdk").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Object, sent.GetProperty("tags").ValueKind);
        Assert.Equal(JsonValueKind.Object, sent.GetProperty("extra").ValueKind);
        Assert.False(string.IsNullOrEmpty(sent.GetProperty("release").GetString()));
        Assert.False(string.IsNullOrEmpty(sent.GetProperty("environment").GetString()));
        var contexts = sent.GetProperty("contexts");
        Assert.Equal(".NET", contexts.GetProperty("runtime").GetProperty("name").GetString());
        Assert.False(string.IsNullOrEmpty(contexts.GetProperty("runtime").GetProperty("version").GetString()));
        Assert.False(string.IsNullOrEmpty(contexts.GetProperty("runtime").GetProperty("raw_description").GetString()));
        Assert.False(string.IsNullOrEmpty(contexts.GetProperty("os").GetProperty("name").GetString()));
        Assert.False(string.IsNullOrEmpty(contexts.GetProperty("os").GetProperty("version").GetString()));
        Assert.False(string.IsNullOrEmpty(contexts.GetProperty("os").GetProperty("raw_description").GetString()));
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{6}Z$", contexts.GetProperty("app").GetProperty("app_start_time").GetString());
        foreach (var unset in new[] { "fingerprint", "message", "user", "request", "breadcrumbs", "transaction" })
        {
            Assert.False(sent.TryGetProperty(unset, out _), unset);
        }

        var value = Assert.Single(sent.GetProperty("exception").GetProperty("values").EnumerateArray());
        Assert.Equal("System.InvalidOperationException", value.GetProperty("type").GetString());
        Assert.Equal("kaboom", value.GetProperty("value").GetString());
        Assert.Equal("System", value.GetProperty("module").GetString());
        Assert.Equal("generic", value.GetProperty("mechanism").GetProperty("type").GetString());
        Assert.True(value.GetProperty("mechanism").GetProperty("handled").GetBoolean());

        var frames = value.GetProperty("stacktrace").GetProperty("frames").EnumerateArray().ToList();
        var crash = frames[^1];
        Assert.Equal(nameof(Thrown), crash.GetProperty("function").GetString());
        Assert.Equal(typeof(CaptureTests).FullName, crash.GetProperty("module").GetString());
        Assert.True(crash.GetProperty("in_app").GetBoolean());
        Assert.Equal("CaptureTests.cs", crash.GetProperty("filename").GetString());
        Assert.EndsWith("CaptureTests.cs", crash.GetProperty("abs_path").GetString());
        Assert.True(crash.GetProperty("lineno").GetInt32() > 0);
        Assert.Contains("throw exception;", crash.GetProperty("context_line").GetString());
        Assert.Equal(5, crash.GetProperty("pre_context").GetArrayLength());
        Assert.InRange(crash.GetProperty("post_context").GetArrayLength(), 1, 5);
        Assert.All(frames, frame => Assert.False(frame.TryGetProperty("vars", out _)));
    }

    [Fact]
    public void Chained_exceptions_are_sent_oldest_cause_first()
    {
        using var harness = new CaptureHarness();
        var root = Thrown(new ArgumentException("root cause"));
        var middle = Thrown(new InvalidOperationException("middle", root));
        var raised = Thrown(new ApplicationException("raised", middle));

        harness.Client.CaptureException(raised);

        var values = harness.Event().GetProperty("exception").GetProperty("values").EnumerateArray().ToList();
        Assert.Equal(new[] { "root cause", "middle", "raised" }, values.Select(v => v.GetProperty("value").GetString()));
        Assert.All(values, v => Assert.True(v.GetProperty("stacktrace").GetProperty("frames").GetArrayLength() > 0));
    }

    [Fact]
    public void The_members_of_an_aggregate_exception_are_sent_ahead_of_it()
    {
        using var harness = new CaptureHarness();
        var first = new InvalidOperationException("first", new ArgumentException("cause of first"));
        var aggregate = new AggregateException("several failed", first, new TimeoutException("second"));

        harness.Client.CaptureException(aggregate);

        var values = harness.Event().GetProperty("exception").GetProperty("values").EnumerateArray().ToList();
        Assert.Equal(
            new[] { "System.TimeoutException", "System.ArgumentException", "System.InvalidOperationException", "System.AggregateException" },
            values.Select(v => v.GetProperty("type").GetString()));
    }

    [Fact]
    public void A_chain_is_cut_to_the_ten_exceptions_nearest_the_raised_one()
    {
        using var harness = new CaptureHarness();
        Exception chain = new Exception("0");
        for (var i = 1; i < 25; i++)
        {
            chain = new Exception(i.ToString(), chain);
        }

        harness.Client.CaptureException(chain);

        var values = harness.Event().GetProperty("exception").GetProperty("values").EnumerateArray().ToList();
        Assert.Equal(Enumerable.Range(15, 10).Select(i => i.ToString()), values.Select(v => v.GetProperty("value").GetString()));
    }

    [Fact]
    public void An_exception_that_was_never_thrown_gets_the_stack_of_the_capture_call()
    {
        using var harness = new CaptureHarness();

        harness.Client.CaptureException(new InvalidOperationException("never thrown"));

        var value = Assert.Single(harness.Event().GetProperty("exception").GetProperty("values").EnumerateArray());
        var frames = value.GetProperty("stacktrace").GetProperty("frames").EnumerateArray().ToList();
        Assert.Equal(nameof(An_exception_that_was_never_thrown_gets_the_stack_of_the_capture_call), frames[^1].GetProperty("function").GetString());
        Assert.Equal(typeof(CaptureTests).FullName, frames[^1].GetProperty("module").GetString());
    }

    [Fact]
    public async Task Frames_of_async_methods_lambdas_and_local_functions_carry_the_source_names()
    {
        using var harness = new CaptureHarness();
        Exception? caught = null;
        try
        {
            await FailsAsync();
        }
        catch (InvalidOperationException ex)
        {
            caught = ex;
        }

        harness.Client.CaptureException(caught);

        var frames = harness.Event().GetProperty("exception").GetProperty("values")[0]
            .GetProperty("stacktrace").GetProperty("frames").EnumerateArray().ToList();
        var names = frames.Where(f => f.GetProperty("module").GetString() == typeof(CaptureTests).FullName)
            .Select(f => f.GetProperty("function").GetString()).ToList();
        Assert.Equal(4, names.Count);
        Assert.Equal(nameof(Frames_of_async_methods_lambdas_and_local_functions_carry_the_source_names), names[0]);
        Assert.Equal(nameof(FailsAsync), names[1]);
        Assert.Matches("^" + nameof(FailsAsync) + @" \{ <lambda_\d+> \}$", names[2]);
        Assert.Equal(nameof(FailsAsync) + " { Local }", names[3]);
        Assert.All(frames, f => Assert.DoesNotMatch("MoveNext|TaskAwaiter|ExceptionDispatchInfo", f.GetProperty("function").GetString() + f.GetProperty("module").GetString()));
    }

    [Fact]
    public async Task Lambdas_of_one_method_get_different_function_names_so_their_errors_do_not_share_a_group()
    {
        // The server groups by the (module, function) pairs of the in-app frames. A minimal-API app
        // declares every handler as a lambda of one method, so each lambda needs its own name.
        var groupingKeys = new Dictionary<string, string>();
        var throwingFrames = new Dictionary<string, string?>();
        foreach (var (route, handler) in Handlers.Map("captured"))
        {
            using var harness = new CaptureHarness();
            Exception? caught = null;
            try
            {
                await handler();
            }
            catch (InvalidOperationException ex)
            {
                caught = ex;
            }

            harness.Client.CaptureException(caught);

            var frames = harness.Event().GetProperty("exception").GetProperty("values")[0]
                .GetProperty("stacktrace").GetProperty("frames").EnumerateArray()
                .Where(f => f.GetProperty("in_app").GetBoolean()
                    && f.GetProperty("module").GetString() == typeof(Handlers).FullName)
                .ToList();
            throwingFrames[route] = frames[^1].GetProperty("function").GetString();
            groupingKeys[route] = string.Join(" > ", frames.Select(f => f.GetProperty("function").GetString()));
        }

        Assert.Equal("Map { Local }", throwingFrames["/local"]);
        foreach (var route in new[] { "/sync", "/capturing", "/async", "/lambda-in-local" })
        {
            Assert.Matches(@"^Map \{ <lambda_\d+> \}$", throwingFrames[route]);
        }

        Assert.Equal(5, groupingKeys.Count);
        Assert.Equal(groupingKeys.Count, groupingKeys.Values.Distinct().Count());
        Assert.Equal(throwingFrames.Count, throwingFrames.Values.Distinct().Count());
    }

    [Theory]
    [InlineData("<Main>b__0_3", "Main { <lambda_3> }")] // a lambda that captures nothing: <method>b__<method ordinal>_<lambda ordinal>
    [InlineData("<Main>b__12", "Main { <lambda_12> }")] // a lambda in a closure class: <method>b__<lambda ordinal>
    [InlineData("<<Main>$>b__0_7", "<Main>$ { <lambda_7> }")] // top-level statements
    [InlineData("<Main>b__0#1_3#2", "Main { <lambda_3> }")] // edited by hot reload
    [InlineData("<Main>g__Helper|0_1", "Main { Helper }")]
    [InlineData("<.ctor>b__2_0", ".ctor { <lambda_0> }")]
    [InlineData("<Main>b__", "Main { <lambda> }")] // no ordinal to read
    [InlineData("Main", "Main")]
    [InlineData("lambda_method29", "lambda_method29")]
    public void Compiler_generated_method_names_become_source_names(string compilerName, string expected)
    {
        Assert.Equal(expected, StackFrames.SourceName(compilerName));
    }

    [Fact]
    public void Framework_frames_are_not_in_app()
    {
        using var harness = new CaptureHarness();
        Exception? caught = null;
        try
        {
            new List<int> { 1 }.ForEach(_ => throw new InvalidOperationException("in a callback"));
        }
        catch (InvalidOperationException ex)
        {
            caught = ex;
        }

        harness.Client.CaptureException(caught);

        var frames = harness.Event().GetProperty("exception").GetProperty("values")[0]
            .GetProperty("stacktrace").GetProperty("frames").EnumerateArray().ToList();
        var forEach = Assert.Single(frames, f => f.GetProperty("function").GetString() == "ForEach");
        Assert.StartsWith("System.Collections.Generic.List", forEach.GetProperty("module").GetString());
        Assert.False(forEach.GetProperty("in_app").GetBoolean());
        Assert.True(frames[^1].GetProperty("in_app").GetBoolean());
    }

    [Fact]
    public void Sdk_integration_assemblies_are_treated_as_sdk_frames()
    {
        Assert.True(StackFrames.IsSdkAssembly(typeof(StackFrames).Assembly));
        Assert.True(StackFrames.IsSdkAssemblyName("Monitorio.Sdk.AspNetCore"));
        Assert.True(StackFrames.IsSdkAssemblyName("Monitorio.Sdk.Serilog"));
        Assert.False(StackFrames.IsSdkAssemblyName("MyApp.Web"));
    }

    [Fact]
    public void A_deep_stack_keeps_fifty_frames_from_each_end()
    {
        using var harness = new CaptureHarness();
        Exception? caught = null;
        try
        {
            Recurse(300);
        }
        catch (InvalidOperationException ex)
        {
            caught = ex;
        }

        harness.Client.CaptureException(caught);

        var frames = harness.Event().GetProperty("exception").GetProperty("values")[0]
            .GetProperty("stacktrace").GetProperty("frames").EnumerateArray().ToList();
        Assert.Equal(100, frames.Count);
        Assert.Equal(nameof(A_deep_stack_keeps_fifty_frames_from_each_end), frames[0].GetProperty("function").GetString());
        Assert.Equal(nameof(Recurse), frames[^1].GetProperty("function").GetString());
    }

    [Fact]
    public void Options_set_level_tags_extra_fingerprint_binding_release_and_environment()
    {
        using var harness = new CaptureHarness(o =>
        {
            o.Release = "2.4.1";
            o.Environment = "production";
        });

        harness.Client.CaptureException(new InvalidOperationException("kaboom"), new CaptureOptions
        {
            Monitor = "import-orders",
            Series = "run-17",
            Level = CaptureLevel.Fatal,
            Tags = new Dictionary<string, string> { ["region"] = "us-east-1" },
            Extra = new Dictionary<string, object?> { ["batch"] = 42, ["order"] = new { Id = 7, Lines = new[] { "a", "b" } } },
            Fingerprint = new[] { "import-orders", "timeout" },
        });

        var sent = harness.Event();
        Assert.Equal("fatal", sent.GetProperty("level").GetString());
        Assert.Equal("2.4.1", sent.GetProperty("release").GetString());
        Assert.Equal("production", sent.GetProperty("environment").GetString());
        Assert.Equal(
            new[] { "cronitor.monitor=import-orders", "cronitor.series=run-17", "region=us-east-1" },
            sent.GetProperty("tags").EnumerateObject().Select(t => $"{t.Name}={t.Value.GetString()}"));
        Assert.Equal(42, sent.GetProperty("extra").GetProperty("batch").GetInt32());
        Assert.Equal(7, sent.GetProperty("extra").GetProperty("order").GetProperty("Id").GetInt32());
        Assert.Equal("b", sent.GetProperty("extra").GetProperty("order").GetProperty("Lines")[1].GetString());
        Assert.Equal(new[] { "import-orders", "timeout" }, sent.GetProperty("fingerprint").EnumerateArray().Select(p => p.GetString()));
    }

    [Theory]
    [InlineData(CaptureLevel.Fatal, "fatal")]
    [InlineData(CaptureLevel.Error, "error")]
    [InlineData(CaptureLevel.Warning, "warning")]
    [InlineData(CaptureLevel.Info, "info")]
    [InlineData(CaptureLevel.Debug, "debug")]
    [InlineData((CaptureLevel)99, "error")]
    public void Levels_are_sent_by_name(CaptureLevel level, string expected)
    {
        using var harness = new CaptureHarness();

        harness.Client.CaptureMessage("hello", new CaptureOptions { Level = level });

        Assert.Equal(expected, harness.Event().GetProperty("level").GetString());
    }

    [Fact]
    public void CaptureMessage_sends_a_formatted_message_at_info_level()
    {
        using var harness = new CaptureHarness();

        var eventId = harness.Client.CaptureMessage("Disk 90% full", new CaptureOptions { Fingerprint = new[] { "disk-space" } });

        var sent = harness.Event();
        Assert.Equal(eventId, sent.GetProperty("event_id").GetString());
        Assert.Equal("Disk 90% full", sent.GetProperty("message").GetProperty("formatted").GetString());
        Assert.Equal("info", sent.GetProperty("level").GetString());
        Assert.Equal("disk-space", Assert.Single(sent.GetProperty("fingerprint").EnumerateArray()).GetString());
        Assert.False(sent.TryGetProperty("exception", out _));
    }

    [Fact]
    public void Monitor_captures_are_bound_to_the_monitor_and_its_environment()
    {
        using var harness = new CaptureHarness();
        var monitor = harness.Client.Monitor("import-orders", environment: "staging");

        monitor.CaptureException(new InvalidOperationException("kaboom"), new CaptureOptions { Monitor = "ignored", Series = "run-3" });
        monitor.CaptureMessage("Import finished with warnings", new CaptureOptions { Level = CaptureLevel.Warning });

        var envelopes = harness.Envelopes();
        Assert.Equal(2, envelopes.Count);
        Assert.All(envelopes, e => Assert.Equal("import-orders", e.Tag("cronitor.monitor")));
        Assert.All(envelopes, e => Assert.Equal("staging", e.Event.GetProperty("environment").GetString()));
        Assert.Equal("run-3", envelopes[0].Tag("cronitor.series"));
        Assert.True(envelopes[0].Exceptions[0].GetProperty("mechanism").GetProperty("handled").GetBoolean());
        Assert.Equal("warning", envelopes[1].Event.GetProperty("level").GetString());
    }

    [Fact]
    public void The_binding_tags_can_be_given_as_tags()
    {
        using var harness = new CaptureHarness();

        harness.Client.CaptureMessage("hello", new CaptureOptions
        {
            Tags = new Dictionary<string, string> { ["cronitor.monitor"] = "from-tags", ["cronitor.series"] = "s-1" },
        });

        var envelope = Assert.Single(harness.Envelopes());
        Assert.Equal("from-tags", envelope.Tag("cronitor.monitor"));
        Assert.Equal("s-1", envelope.Tag("cronitor.series"));
        Assert.Equal(2, envelope.Event.GetProperty("tags").EnumerateObject().Count());
    }

    [Fact]
    public void Field_sizes_are_capped()
    {
        var huge = new string('x', 3_000_000);
        using var harness = new CaptureHarness(o =>
        {
            o.Release = huge;
            o.Environment = huge;
        });
        var tags = Enumerable.Range(0, 80).ToDictionary(i => $"tag-{i:000}", _ => huge);
        tags[huge] = "long key";
        var options = new CaptureOptions
        {
            Monitor = huge,
            Series = huge,
            Tags = tags,
            Extra = new Dictionary<string, object?> { ["big"] = huge, [huge] = 1 },
            Fingerprint = Enumerable.Repeat(huge, 40),
        };

        harness.Client.CaptureException(Thrown(new GenericException<Dictionary<string, List<Tuple<int, string, Guid, DateTimeOffset>>>>(huge)), options);
        harness.Client.CaptureMessage(huge, options);

        var envelopes = harness.Envelopes();
        Assert.Equal(2, envelopes.Count);
        foreach (var envelope in envelopes)
        {
            Assert.InRange(envelope.PayloadBytes, 1, 1_000_000);
            var sent = envelope.Event;
            Assert.Equal(255, sent.GetProperty("release").GetString()!.Length);
            Assert.Equal(255, sent.GetProperty("environment").GetString()!.Length);
            var sentTags = sent.GetProperty("tags").EnumerateObject().ToList();
            Assert.Equal(50, sentTags.Count);
            Assert.Equal(new[] { "cronitor.monitor", "cronitor.series" }, sentTags.Take(2).Select(t => t.Name));
            Assert.All(sentTags, t => Assert.InRange(t.Name.Length, 1, 64));
            Assert.All(sentTags, t => Assert.Equal(400, t.Value.GetString()!.Length));
            var fingerprint = sent.GetProperty("fingerprint").EnumerateArray().ToList();
            Assert.Equal(32, fingerprint.Count);
            Assert.All(fingerprint, part => Assert.Equal(1024, part.GetString()!.Length));
            Assert.Equal(4000, sent.GetProperty("extra").GetProperty("big").GetString()!.Length);
        }

        var value = envelopes[0].Exceptions[0];
        Assert.Equal(4000, value.GetProperty("value").GetString()!.Length);
        Assert.Equal(128, value.GetProperty("type").GetString()!.Length);
        Assert.Equal(4000, envelopes[1].Event.GetProperty("message").GetProperty("formatted").GetString()!.Length);
    }

    // Built inside the test: the runner formats theory arguments, and overflows its stack on the cyclic ones.
    private static readonly Dictionary<string, Func<object?>> HostileValues = new()
    {
        ["a dictionary that holds itself"] = () =>
        {
            var map = new Dictionary<string, object?>();
            map["self"] = map;
            return map;
        },
        ["a list that holds itself"] = () =>
        {
            var list = new List<object?>();
            list.Add(list);
            return list;
        },
        ["an object graph with a cycle"] = () =>
        {
            var node = new Node();
            node.Next = new Node { Next = node };
            return node;
        },
        ["a getter that throws"] = () => new ThrowingGetter(),
        ["a ToString that throws"] = () => new ThrowingToString(),
        ["a key whose ToString throws"] = () => new Dictionary<object, object?> { [new ThrowingToString()] = 1 },
        ["an enumerator that throws"] = ThrowingSequence,
        ["an endless sequence"] = EndlessSequence,
        ["200 levels of nesting"] = () =>
        {
            object? deep = "leaf";
            for (var i = 0; i < 200; i++)
            {
                deep = new List<object?> { deep };
            }

            return deep;
        },
        ["a 3 MB string"] = () => new string('x', 3_000_000),
        ["many large strings"] = () => Enumerable.Repeat(new string('y', 100_000), 2000).ToList(),
        ["many multi-byte strings"] = () => Enumerable.Repeat(new string('\u20ac', 4000), 2000).ToList(),
        ["non-finite numbers"] = () => new object[] { double.NaN, double.PositiveInfinity, float.NegativeInfinity },
        ["lone surrogates"] = () => "bad \ud800 text \udc00",
        ["an exception"] = () => new InvalidOperationException("inside extra"),
        ["a type and a delegate"] = () => new object[] { typeof(string), new Func<int>(() => 1) },
        ["a stream"] = () => new MemoryStream(new byte[10]),
        ["5 MB of bytes"] = () => new byte[5_000_000],
        ["a task"] = () => Task.FromResult(1),
    };

    public static TheoryData<string> HostileValueNames()
    {
        var names = new TheoryData<string>();
        foreach (var name in HostileValues.Keys)
        {
            names.Add(name);
        }

        return names;
    }

    [Theory]
    [MemberData(nameof(HostileValueNames))]
    public void A_hostile_extra_value_is_sent_as_valid_json_under_the_size_limit(string name)
    {
        using var harness = new CaptureHarness();

        var eventId = harness.Client.CaptureException(
            Thrown(new InvalidOperationException("kaboom")),
            new CaptureOptions { Extra = new Dictionary<string, object?> { ["kept"] = "yes", ["value"] = HostileValues[name]() } });

        Assert.NotNull(eventId);
        var envelope = Assert.Single(harness.Envelopes());
        Assert.InRange(envelope.PayloadBytes, 1, 1_000_000);
        Assert.Equal(JsonValueKind.Object, envelope.Event.GetProperty("extra").ValueKind);
        Assert.Empty(harness.Log.Entries);
    }

    [Fact]
    public void Cycles_and_unreadable_values_are_replaced_where_they_occur()
    {
        using var harness = new CaptureHarness();
        var node = new Node { Name = "a" };
        node.Next = node;

        harness.Client.CaptureMessage("hello", new CaptureOptions
        {
            Extra = new Dictionary<string, object?>
            {
                ["node"] = node,
                ["getter"] = new ThrowingGetter(),
                ["text"] = new ThrowingToString(),
                ["numbers"] = new object[] { double.NaN, 1.5, 3L },
                ["surrogate"] = "bad \ud800 text",
            },
        });

        var extra = harness.Event().GetProperty("extra");
        Assert.Equal("a", extra.GetProperty("node").GetProperty("Name").GetString());
        Assert.Equal("<cycle>", extra.GetProperty("node").GetProperty("Next").GetString());
        Assert.Equal("fine", extra.GetProperty("getter").GetProperty("Fine").GetString());
        Assert.Equal("<unreadable: InvalidOperationException>", extra.GetProperty("getter").GetProperty("Broken").GetString());
        Assert.Equal("<unreadable: InvalidOperationException>", extra.GetProperty("text").GetString());
        Assert.Equal("NaN", extra.GetProperty("numbers")[0].GetString());
        Assert.Equal(1.5, extra.GetProperty("numbers")[1].GetDouble());
        Assert.Equal(3, extra.GetProperty("numbers")[2].GetInt64());
        Assert.Equal("bad \ufffd text", extra.GetProperty("surrogate").GetString());
    }

    [Fact]
    public void Hostile_tags_fingerprint_and_exception_never_throw_out_of_capture()
    {
        using var harness = new CaptureHarness();
        var options = new CaptureOptions
        {
            Tags = new ThrowingDictionary<string>(),
            Extra = new ThrowingDictionary<object?>(),
            Fingerprint = ThrowingSequence().Cast<string>(),
        };

        var eventId = harness.Client.CaptureException(Thrown(new UnreadableException()), options);

        Assert.NotNull(eventId);
        var value = harness.Event().GetProperty("exception").GetProperty("values")[0];
        Assert.EndsWith("+UnreadableException", value.GetProperty("type").GetString());
        Assert.Equal("<unreadable: InvalidOperationException>", value.GetProperty("value").GetString());
    }

    [Fact]
    public void Capture_returns_null_for_nothing_to_send()
    {
        using var harness = new CaptureHarness();

        Assert.Null(harness.Client.CaptureException(null));
        Assert.Null(harness.Client.CaptureMessage(null));

        Assert.Empty(harness.Envelopes());
    }

    [Fact]
    public void Without_an_ingest_key_capture_sends_nothing_and_says_so_once()
    {
        using var harness = new CaptureHarness(o => o.IngestKey = null);

        Assert.Null(harness.Client.CaptureException(new InvalidOperationException("kaboom")));
        Assert.Null(harness.Client.CaptureMessage("hello"));
        Assert.True(harness.Client.Flush());

        Assert.Empty(harness.Http.Requests);
        var entry = Assert.Single(harness.Log.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Contains("MonitorioOptions.IngestKey", entry.Message);
    }

    [Theory]
    [InlineData("https://0123456789abcdef@ingest.monitor.io/1")]
    [InlineData("0123456789abcdef@ingest.monitor.io")]
    [InlineData("ingest.monitor.io/0123456789abcdef")]
    public void A_url_or_dsn_as_ingest_key_sends_nothing_and_is_reported_once_without_the_value(string key)
    {
        using var harness = new CaptureHarness(o => o.IngestKey = key);

        Assert.Null(harness.Client.CaptureMessage("one"));
        Assert.Null(harness.Client.CaptureMessage("two"));

        Assert.Empty(harness.Http.Requests);
        Assert.Single(harness.Log.Entries);
        Assert.DoesNotContain("0123456789abcdef", harness.Log.Text);
    }

    [Theory]
    [InlineData("https://proxy.example", "https://proxy.example/e", "https://KEY@proxy.example/1")]
    [InlineData("proxy.example/", "https://proxy.example/e", "https://KEY@proxy.example/1")]
    [InlineData("http://127.0.0.1:9000/ingest/", "http://127.0.0.1:9000/ingest/e", "http://KEY@127.0.0.1:9000/ingest/1")]
    [InlineData("https://user:secret@collector.example:8443/a/b?x=1#frag", "https://collector.example:8443/a/b/e", "https://KEY@collector.example:8443/a/b/1")]
    [InlineData("http://[::1]:9000", "http://[::1]:9000/e", "http://KEY@[::1]:9000/1")]
    public void Envelopes_follow_the_ingest_url(string ingestUrl, string expectedUrl, string expectedDsn)
    {
        using var harness = new CaptureHarness(o => o.IngestUrl = ingestUrl);

        harness.Client.CaptureMessage("hello");

        var envelope = Assert.Single(harness.Envelopes());
        Assert.Equal(expectedUrl, envelope.Request.Uri.AbsoluteUri);
        Assert.Equal(expectedDsn.Replace("KEY", CaptureHarness.IngestKey), envelope.Header.GetProperty("dsn").GetString());
    }

    [Fact]
    public void The_ingest_key_and_url_are_read_when_the_event_is_captured()
    {
        using var harness = new CaptureHarness(o => o.IngestKey = null);

        harness.Client.Options.IngestKey = "set-after-construction";
        harness.Client.Options.IngestUrl = "https://proxy.example";
        harness.Client.CaptureMessage("hello");

        var envelope = Assert.Single(harness.Envelopes());
        Assert.Equal("https://proxy.example/e", envelope.Request.Uri.AbsoluteUri);
        Assert.Contains("sentry_key=set-after-construction,", envelope.Request.Header("X-Sentry-Auth"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Exception Thrown(Exception exception)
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Recurse(int depth) =>
        depth == 0 ? throw new InvalidOperationException("bottom") : Recurse(depth - 1) + 1;

    private static async Task FailsAsync()
    {
        await Task.Yield();
        Func<Task> lambda = async () =>
        {
            await Task.Yield();
            Local();
        };
        await lambda();

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Local() => throw new InvalidOperationException("from a local function");
    }

    /// <summary>Handlers declared the way a minimal-API app declares them: lambdas and local functions of one method.</summary>
    private static class Handlers
    {
        public static Dictionary<string, Func<Task>> Map(string captured)
        {
            return new Dictionary<string, Func<Task>>
            {
                ["/sync"] = () => throw new InvalidOperationException("handler failed"),
                ["/capturing"] = () => throw new InvalidOperationException("handler failed: " + captured),
                ["/async"] = async () =>
                {
                    await Task.Yield();
                    throw new InvalidOperationException("handler failed");
                },
                ["/local"] = Local,
                ["/lambda-in-local"] = Nested(),
            };

            [MethodImpl(MethodImplOptions.NoInlining)]
            static Task Local() => throw new InvalidOperationException("handler failed");

            static Func<Task> Nested() => () => throw new InvalidOperationException("handler failed");
        }
    }

    private static IEnumerable<object?> ThrowingSequence()
    {
        yield return "first";
        throw new InvalidOperationException("enumeration failed");
    }

    private static IEnumerable<object?> EndlessSequence()
    {
        while (true)
        {
            yield return new string('z', 1000);
        }
    }

    private sealed class Node
    {
        public string? Name { get; set; }

        public Node? Next { get; set; }
    }

    private sealed class ThrowingGetter
    {
        public string Fine => "fine";

        public string Broken => throw new InvalidOperationException("no value for you");
    }

    private sealed class ThrowingToString
    {
        public override string ToString() => throw new InvalidOperationException("no text for you");
    }

    private sealed class UnreadableException : Exception
    {
        public override string Message => throw new InvalidOperationException("no message for you");

        public override string? StackTrace => throw new InvalidOperationException("no stack for you");
    }

    private sealed class GenericException<T> : Exception
    {
        public GenericException(string message)
            : base(message)
        {
        }
    }

    private sealed class ThrowingDictionary<TValue> : Dictionary<string, TValue>, IEnumerable<KeyValuePair<string, TValue>>
    {
        IEnumerator<KeyValuePair<string, TValue>> IEnumerable<KeyValuePair<string, TValue>>.GetEnumerator() =>
            throw new InvalidOperationException("enumeration failed");
    }
}
