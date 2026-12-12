namespace Monitorio.Tests;

/// <summary>
/// A scope keeps private copies of its breadcrumbs. A pushed scope starts with the breadcrumbs of
/// its parent; it shares those copies instead of copying each one again.
/// </summary>
public class ScopeBreadcrumbSharingTests
{
    [Fact]
    public void Pushing_a_scope_does_not_copy_every_breadcrumb_of_the_parent()
    {
        using var harness = new CaptureHarness();
        var client = harness.Client;
        for (var i = 0; i < 100; i++)
        {
            client.AddBreadcrumb(
                "Background worker tick " + i,
                category: "Shop.Worker",
                data: new Dictionary<string, string> { ["tick"] = i.ToString(), ["queue"] = "orders", ["state"] = "idle" });
        }

        for (var i = 0; i < 10; i++)
        {
            client.PushScope().Dispose();
        }

        const int Rounds = 200;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Rounds; i++)
        {
            client.PushScope().Dispose();
        }

        var perScope = (GC.GetAllocatedBytesForCurrentThread() - before) / Rounds;

        // One copy of 100 breadcrumbs with their data is about 40 KB. A scope that shares them
        // needs the scope object and one array of 100 references.
        Assert.True(perScope < 4096, $"PushScope allocated {perScope} bytes with 100 breadcrumbs on the parent scope.");
    }

    [Fact]
    public void A_pushed_scope_starts_with_the_parents_breadcrumbs_and_keeps_its_own_to_itself()
    {
        using var harness = new CaptureHarness();
        var client = harness.Client;
        client.AddBreadcrumb("from the root", data: new Dictionary<string, string> { ["k"] = "root" });

        using (client.PushScope())
        {
            client.AddBreadcrumb("inside the request");
            client.ConfigureScope(scope =>
            {
                var crumbs = scope.Breadcrumbs;
                Assert.Equal(new[] { "from the root", "inside the request" }, crumbs.Select(c => c.Message));

                // What a scope hands out is a copy. A change to it reaches no scope.
                crumbs[0].Message = "changed by the caller";
                crumbs[0].Data!["k"] = "changed";
            });
            client.CaptureMessage("inside");
        }

        client.CaptureMessage("outside");

        var envelopes = harness.Envelopes();
        Assert.Equal(2, envelopes.Count);
        var inside = envelopes[0].Event.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
        Assert.Equal(new[] { "from the root", "inside the request" }, inside.Select(c => c.GetProperty("message").GetString()));
        Assert.Equal("root", inside[0].GetProperty("data").GetProperty("k").GetString());

        var outside = envelopes[1].Event.GetProperty("breadcrumbs").GetProperty("values").EnumerateArray().ToList();
        var only = Assert.Single(outside);
        Assert.Equal("from the root", only.GetProperty("message").GetString());
        Assert.Equal("root", only.GetProperty("data").GetProperty("k").GetString());
    }
}
