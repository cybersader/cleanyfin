using System.Collections.Immutable;
using Cleanyfin.Delivery;
using Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin.Marking;

namespace PluginTests;

/// <summary>What the review page counts as "to check" and "not turned on yet".</summary>
[Trait("Category", "Plugin")]
public class SceneStatesTests
{
    private const string Item = "00000000000000000000000000000042", Now = "bind:" + Item + ":new", Before = "bind:" + Item + ":old";

    private static Capture Press(string name) => new("cap:" + name, DateTimeOffset.UnixEpoch, "jf:user:1", "phone",
        new CaptureTarget("server", Item, Item), CaptureClock.Source, "point", 60_000, null, new CaptureWindow(5_000, 1_500));

    private static Mark Scene(string name, string state, string? from = null, string binding = Now, long endMs = 12_000)
    {
        var mark = new Mark("mark:" + name, 1, binding, 10_000, endMs, Mark.ReviewerBounds, "nudity", null, 2, "skip", state,
            new MarkProvenance(from is null ? [] : ["cap:" + from], "refined", "jf:user:1", MarkLicenses.HouseholdPrivate), "jf:user:1", null);
        return mark with { ContentSha256 = mark.ComputeContentSha256() };
    }

    private static AcceptedAnnotationSnapshot On(params Mark[] marks) => new("home:snap:1", PlanValidator.ReviewedCoverage,
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1), null!,
        [.. marks.Select(m => new AcceptedAnnotation(m.Ref, m.ContentSha256!, m.Category!, m.Severity!.Value, m.Action!, m.StartMs, m.EndMs))]);

    [Fact]
    public void APressThatBecameAMarkIsCountedOnce()
    {
        Assert.Equal((2, 0), SceneStates.Count([Press("a"), Press("b")], [], null, Now));
        Assert.Equal((2, 0), SceneStates.Count([Press("a"), Press("b")], [Scene("1", MarkingService.Proposed, "a")], null, Now));
        Assert.Equal((1, 0), SceneStates.Count([Press("a"), Press("b")], [Scene("1", MarkingService.Rejected, "a")], null, Now));
    }

    [Fact]
    public void ApprovedScenesWaitUntilTheSnapshotHoldsTheirExactValues()
    {
        var approved = Scene("1", MarkingService.Accepted, "a");
        Assert.Equal((0, 1), SceneStates.Count([Press("a")], [approved], null, Now));
        Assert.Equal((0, 0), SceneStates.Count([Press("a")], [approved], On(approved), Now));
        Assert.Equal(SceneStates.Current, SceneStates.TurnedOn(approved, On(approved)));

        // Edited after it was turned on: the TV still follows the older version.
        var edited = Scene("1", MarkingService.Accepted, "a", endMs: 15_000);
        Assert.Equal(SceneStates.Older, SceneStates.TurnedOn(edited, On(approved)));
        Assert.Equal((0, 1), SceneStates.Count([Press("a")], [edited], On(approved), Now));
        Assert.Equal((1, 0), SceneStates.Count([Press("a")], [edited with { State = MarkingService.Proposed }], On(approved), Now));
    }

    [Fact]
    public void ADroppedSceneWaitsWhileItIsStillOnAndAReplacedFileNeedsANewCheck()
    {
        var dropped = Scene("1", MarkingService.Withdrawn, "a");
        Assert.Equal((0, 1), SceneStates.Count([Press("a")], [dropped], On(dropped), Now));
        Assert.Equal((0, 0), SceneStates.Count([Press("a")], [dropped], null, Now));

        var old = Scene("2", MarkingService.Accepted, "a", Before);
        Assert.Equal((1, 0), SceneStates.Count([Press("a")], [old], On(old), Now));
        // Placed again on the new file: one scene to check, not two; and once approved, nothing left over to turn off.
        var again = Scene("3", MarkingService.Proposed, "a");
        Assert.Equal((1, 0), SceneStates.Count([Press("a")], [old, again], On(old), Now));
        Assert.Equal((0, 1), SceneStates.Count([Press("a")],
            [old with { State = MarkingService.Withdrawn }, again with { State = MarkingService.Accepted }], On(old), Now));
        // Two marks from one press: the dropped one still counts while its skip is on.
        Assert.Equal((0, 1), SceneStates.Count([Press("a")], [dropped, Scene("4", MarkingService.Accepted, "a")],
            On(dropped, Scene("4", MarkingService.Accepted, "a")), Now));
        // While the file is still being checked nothing is claimed about it.
        Assert.Equal((0, 0), SceneStates.Count([Press("a")], [old], On(old), null));
    }

    [Fact]
    public void MultipleOldMarksFromOnePressStayToCheckUntilDecided()
    {
        // Two marks from one press on a replaced file (e.g. a split scene or a rejected mark plus an accepted mark):
        // MarkingService.Accept refuses to auto-withdraw when samePress.Length > 1, and scenes-core.js keeps every open
        // old mark visible to check. SceneStates.Count must agree with both instead of hiding the old open marks.
        var oldA = Scene("1", MarkingService.Accepted, "a", Before, endMs: 12_000);
        var oldB = Scene("2", MarkingService.Accepted, "a", Before, endMs: 15_000);
        var proposed = Scene("3", MarkingService.Proposed, "a", Now, endMs: 12_000);
        Assert.Equal((3, 0), SceneStates.Count([Press("a")], [oldA, oldB, proposed], On(oldA, oldB), Now));

        var rejectedOld = Scene("2", MarkingService.Rejected, "a", Before, endMs: 15_000);
        Assert.Equal((2, 0), SceneStates.Count([Press("a")], [oldA, rejectedOld, proposed], On(oldA), Now));
    }
}
