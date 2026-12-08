using System.Numerics;
using HqLive.Core;

namespace HqLive.Core.Tests;

public sealed class CanvasTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(-10, 36)]
    [InlineData(0, 36)]
    [InlineData(20_000_000, 124)]
    [InlineData(long.MaxValue, 150)]
    public void TokenDiameterUsesSpecifiedCurve(long tokens, double expected) =>
        Assert.Equal(expected, CanvasMath.TokenDiameter(tokens), 8);

    [Fact]
    public void DiameterGrowsLogarithmicallyAndElapsedUsesMinutes()
    {
        double at10k = 36 + 88 * Math.Log10(2) / Math.Log10(2001);
        Assert.Equal(at10k, CanvasMath.TokenDiameter(10_000), 8);
        Assert.Equal(at10k, CanvasMath.ElapsedDiameter(60), 8);
        Assert.True(CanvasMath.TokenDiameter(100_000) > at10k);
    }

    [Theory]
    [InlineData("claude-opus-5", CanvasTier.Dense)]
    [InlineData("claude-fable-5", CanvasTier.Dense)]
    [InlineData("claude-sonnet-5", CanvasTier.Medium)]
    [InlineData("claude-haiku-5", CanvasTier.Light)]
    [InlineData("gemini-4-carbon", CanvasTier.Dense)]
    [InlineData("gemini-4-neon", CanvasTier.Medium)]
    [InlineData("gemini-4-argon", CanvasTier.Light)]
    [InlineData("codex-large", CanvasTier.Dense)]
    [InlineData("codex-small", CanvasTier.Light)]
    public void ModelNameDeterminesTierWithoutPrice(string model, CanvasTier expected) =>
        Assert.Equal(expected, CanvasMath.ModelTier("opencode", model));

    [Fact]
    public void FirstMatchingPriceOverridesCodexAndOpenCodeName()
    {
        CanvasPrice[] rates = [new("gpt-small*", 5, null), new("gpt-*", 2, 10), new("gemini-*", null, 5)];
        Assert.Equal(CanvasTier.Dense, CanvasMath.ModelTier("codex", "gpt-small-v1", rates));
        Assert.Equal(CanvasTier.Medium, CanvasMath.ModelTier("codex", "gpt-large", rates));
        Assert.Equal(CanvasTier.Light, CanvasMath.ModelTier("opencode", "gemini-large", rates));
        Assert.Equal(CanvasTier.Light, CanvasMath.ModelTier("claude", "gpt-small-v1", rates));
    }

    [Fact]
    public void LayoutCentersAroundOriginConvergesAndRetainsPositionsAcrossRefresh()
    {
        CanvasLayoutNode[] nodes = [new("a", null, "local", 32), new("a1", "a", "local", 25),
            new("a2", "a", "local", 25), new("b", null, "local", 30), new("b1", "b", "local", 24)];
        var layout = new CanvasLayout(42);
        var other = new CanvasLayout(42);
        layout.Synchronize(nodes);
        other.Synchronize(nodes);
        float energy = float.MaxValue;
        for (int i = 0; i < 300 && energy >= CanvasLayout.SettledEnergy; i++)
        {
            energy = layout.Step();
            Assert.Equal(energy, other.Step());
        }

        Assert.True(energy < CanvasLayout.SettledEnergy, $"Energy was {energy}");
        var midpoint = (layout.Position("a") + layout.Position("b")) / 2;
        Assert.True(midpoint.Length() < 150, $"Roots should settle around origin; midpoint was {midpoint}");
        // Both clusters share one region now, so their repulsion stretches child links a little.
        Assert.InRange(Vector2.Distance(layout.Position("a"), layout.Position("a1")), 110, 230);
        var position = layout.Position("a1");
        Assert.False(layout.Synchronize(nodes.ToArray()));
        Assert.Equal(position, layout.Position("a1"));
        var reload = new CanvasLayout(42);
        reload.Synchronize(nodes, new Dictionary<string, Vector2> { ["a1"] = position });
        Assert.Equal(position, reload.Position("a1"));
    }

    [Fact]
    public void NewChildSpawnsNearParentWithoutMovingExistingNodes()
    {
        var layout = new CanvasLayout(42);
        CanvasLayoutNode parent = new("a", null, "local", 30);
        layout.Synchronize([parent]);
        var before = layout.Position("a");
        layout.Synchronize([parent, new("child", "a", "local", 20)]);
        Assert.Equal(before, layout.Position("a"));
        Assert.InRange(Vector2.Distance(before, layout.Position("child")), 50, 65);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThreeFourNodeTreesSettleWithoutOverlappingFootprints(bool restoreOverlappingPositions)
    {
        CanvasLayoutNode[] nodes =
        [
            new("a", null, "local", 62), new("a1", "a", "local", 42), new("a2", "a", "local", 25), new("a3", "a1", "local", 30),
            new("b", null, "local", 75), new("b1", "b", "local", 22), new("b2", "b", "local", 48), new("b3", "b", "local", 31),
            new("c", null, "local", 55), new("c1", "c", "local", 30), new("c2", "c", "local", 24), new("c3", "c", "local", 38)
        ];
        var layout = new CanvasLayout(42);
        layout.Synchronize(nodes, restoreOverlappingPositions ? nodes.ToDictionary(node => node.Id, _ => Vector2.Zero) : null);
        float energy = float.MaxValue;
        for (int i = 0; i < 400 && energy >= CanvasLayout.SettledEnergy; i++) energy = layout.Step();

        Assert.True(energy < CanvasLayout.SettledEnergy, $"Energy was {energy}");
        for (int i = 0; i < nodes.Length; i++)
        {
            var a = nodes[i];
            var aCenter = layout.Position(a.Id);
            var aLabel = CanvasLabelBox.Below(aCenter, a.Radius);
            foreach (var b in nodes.Skip(i + 1))
            {
                var bCenter = layout.Position(b.Id);
                var bLabel = CanvasLabelBox.Below(bCenter, b.Radius);
                Assert.True(Vector2.Distance(aCenter, bCenter) >= a.Radius + b.Radius, $"{a.Id} and {b.Id} circles");
                Assert.False(aLabel.Overlaps(bLabel), $"{a.Id} and {b.Id} labels");
                Assert.True(Clears(aLabel, bCenter, b.Radius), $"{a.Id} label and {b.Id} circle");
                Assert.True(Clears(bLabel, aCenter, a.Radius), $"{b.Id} label and {a.Id} circle");
            }
        }

        static bool Clears(CanvasLabelBox label, Vector2 center, float radius) =>
            Vector2.Distance(center, Vector2.Clamp(center, new(label.Left, label.Top), new(label.Right, label.Bottom))) >= radius;
    }

    [Theory]
    [InlineData(200, 0)]
    [InlineData(0, -200)]
    [InlineData(-140, 160)]
    public void EdgeEndpointsAreOnTheTwoRims(float x, float y)
    {
        Vector2 start = new(30, -50), end = start + new Vector2(x, y);
        var curve = Assert.IsType<CanvasBezier>(CanvasBezier.BetweenNodes(start, 32, end, 55));
        Assert.InRange(Vector2.Distance(start, curve.Start), 33.999f, 34.001f);
        Assert.InRange(Vector2.Distance(end, curve.End), 56.999f, 57.001f);
        for (int i = 1; i < 20; i++)
        {
            var point = curve.At(i / 20f);
            Assert.True(Vector2.Distance(start, point) > 34);
            Assert.True(Vector2.Distance(end, point) > 57);
        }
        Assert.Null(CanvasBezier.BetweenNodes(start, 32, start + Vector2.UnitX, 55));
    }

    [Fact]
    public void TreeIncludesAncestorsSiblingsAndDescendantsAndUsesExactExpiry()
    {
        var snapshot = new Snapshot
        {
            Running =
            [
                new() { Id = "active", ParentId = "parent", Status = "running" },
                new() { Id = "waiting", Status = "waiting" },
                new() { Id = "grandchild", ParentId = "expired", Status = "waiting" }
            ],
            RecentFinished =
            [
                new() { Id = "parent", Status = "done", EndedAt = Now.AddMinutes(-10),
                    Children = ["active", "sibling", "expired", "missing-time"] },
                new() { Id = "sibling", Status = "failed", EndedAt = Now.AddMinutes(-30).AddSeconds(1) },
                new() { Id = "expired", Status = "done", EndedAt = Now.AddMinutes(-30) },
                new() { Id = "missing-time", Status = "done" },
                new() { Id = "unrelated", Status = "done", EndedAt = Now }
            ]
        };
        var visible = CanvasTree.Assemble(snapshot, Now, true);
        Assert.Equal(new[] { "parent", "active", "sibling", "grandchild", "waiting" }, visible.Select(item => item.Run.Id));
        Assert.Equal("parent", visible.Single(item => item.Run.Id == "sibling").ParentId);
        Assert.Null(visible.Single(item => item.Run.Id == "grandchild").ParentId);
        Assert.DoesNotContain(CanvasTree.Assemble(snapshot, Now.AddSeconds(1), true), item => item.Run.Id == "sibling");
        var activeOnly = CanvasTree.Assemble(snapshot, Now, false);
        Assert.Equal(3, activeOnly.Count);
        Assert.All(activeOnly, item => Assert.Null(item.ParentId));
    }

    [Fact]
    public void RelationshipsHandleDuplicateAndCyclicLinks()
    {
        var snapshot = new Snapshot { Running =
        [
            new() { Id = "a", ParentId = "b", Status = "running" },
            new() { Id = "b", ParentId = "a", Status = "waiting" },
            new() { Id = "c", ParentId = "missing", Status = "waiting" }
        ], RecentFinished = [new() { Id = "b", Status = "done", EndedAt = Now }] };
        var tree = CanvasTree.Assemble(snapshot, Now, true);
        Assert.Equal(new[] { "b", "a", "c" }, tree.Select(item => item.Run.Id));
        Assert.Null(tree[0].ParentId);
        Assert.Equal("b", tree[1].ParentId);
        Assert.Null(tree[2].ParentId);
    }

    [Fact]
    public void HandoffMapsChildTimingAndExcerpts()
    {
        var parent = new Run { Id = "claude:local:parent", Title = "Parent session", Tool = "claude", TaskExcerpt = "Parent data" };
        var child = new Run { Id = "opencode:local:child", Title = "Child run", Tool = "opencode", Status = "done",
            StartedAt = Now.AddSeconds(-50), EndedAt = Now, Models = ["gemini-4-neon"], Tokens = new(Total: 42),
            TaskExcerpt = new string('a', 2001), ReportExcerpt = new string('b', 2001) };
        var handoff = CanvasHandoff.FromRuns(parent, child, Now);
        Assert.Equal("Parent session", handoff.From);
        Assert.Equal("Child run", handoff.To);
        Assert.Equal(child.StartedAt, handoff.LaunchedAt);
        Assert.Equal(Now, handoff.FinishedAt);
        Assert.Equal(50, handoff.DurationSeconds);
        Assert.Equal("Brief sent", handoff.BriefLabel);
        Assert.Equal(new string('a', 2000), handoff.Brief);
        Assert.Equal(new string('b', 2000), handoff.Result);
        Assert.Equal("gemini-4-neon", handoff.Model);
        Assert.Equal(42, handoff.Tokens.Total);
        handoff = CanvasHandoff.FromRuns(parent,
            child with { Status = "running", EndedAt = null, ReportExcerpt = null }, Now.AddSeconds(2));
        Assert.Equal("Brief sent", handoff.BriefLabel);
        Assert.Null(handoff.FinishedAt);
        Assert.Null(handoff.Result);
        Assert.Equal(52, handoff.DurationSeconds);
    }

    [Fact]
    public async Task CanvasOptionsAndPositionsRoundTripThroughSettingsStore()
    {
        using var folder = new TemporaryFolder();
        var store = new SettingsStore(folder.File("canvas-settings.json"));
        Assert.Equal(CanvasSizeBy.Tokens, (await store.LoadAsync()).CanvasSizeBy);
        CanvasPosition[] positions = [new("parent", -243, 55), new("child", -246, 171)];
        await store.SaveAsync(new AppSettings
        {
            CanvasShowFinished = false, CanvasSizeBy = CanvasSizeBy.Elapsed, CanvasPositions = positions
        });
        var restored = await store.LoadAsync();
        Assert.False(restored.CanvasShowFinished);
        Assert.Equal(CanvasSizeBy.Elapsed, restored.CanvasSizeBy);
        Assert.Equal(positions, restored.CanvasPositions);
    }

    [Theory]
    [InlineData("claude-opus-5", "Opus")]
    [InlineData("claude-sonnet-5-5", "Sonnet")]
    [InlineData("claude-haiku-5", "Haiku")]
    [InlineData("claude-fable-5", "Fable")]
    [InlineData("gpt-6.2-sol", "GPT-6.2")]
    [InlineData("GPT-5", "GPT-5")]
    [InlineData("gemini-4-neon", "Gemini")]
    [InlineData("mystery-model", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ModelBadgeMapsModelIdsToShortNames(string? model, string? expected) =>
        Assert.Equal(expected, CanvasIdentity.ModelBadge(model));

    [Theory]
    [InlineData(100, 100, 85)]
    [InlineData(60, 100, 60)]
    [InlineData(150, 40, 34)]
    public void SubagentIsNeverLargerThanEightyFivePercentOfParent(float diameter, float parent, float expected) =>
        Assert.Equal(expected, CanvasIdentity.SubagentDiameter(diameter, parent), 3);

    [Theory]
    [InlineData("claude", 63, false)]
    [InlineData("claude", 64, true)]
    [InlineData("codex", 100, true)]
    [InlineData("opencode", 100, false)]
    [InlineData("opencode", 120, true)]
    public void BadgeNeedsRoomUnderTheGlyph(string tool, float diameter, bool expected) =>
        Assert.Equal(expected, CanvasIdentity.ShowsBadge(tool, diameter));

    [Fact]
    public void GlyphIsFortyPercentOfDiameterWithFourteenPixelFloor()
    {
        Assert.Equal(14, CanvasIdentity.GlyphSize(30));
        Assert.Equal(40, CanvasIdentity.GlyphSize(100));
        Assert.Equal(new[] { "claude", "codex", "opencode" }, CanvasIdentity.Tools);
        Assert.All(CanvasIdentity.Tools, tool =>
        {
            Assert.NotEmpty(CanvasIdentity.Glyph(tool));
            Assert.NotEqual(CanvasIdentity.Tint(tool, false), CanvasIdentity.Tint(tool, true));
        });
        Assert.Equal(new CanvasRgb(0xC9, 0xA2, 0x7E), CanvasIdentity.Tint("claude", false));
        Assert.Equal(new CanvasRgb(0x89, 0xA5, 0x8C), CanvasIdentity.Tint("opencode", true));
    }

    [Fact]
    public async Task LegendCollapsedStateRoundTrips()
    {
        string path = Path.Combine(Path.GetTempPath(), $"hqlive-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SettingsStore(path);
            Assert.False((await store.LoadAsync()).CanvasLegendCollapsed);
            await store.SaveAsync(new AppSettings { CanvasLegendCollapsed = true });
            Assert.True((await store.LoadAsync()).CanvasLegendCollapsed);
        }
        finally { File.Delete(path); }
    }
}
