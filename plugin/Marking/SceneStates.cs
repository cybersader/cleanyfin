using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Cleanyfin.Delivery;
using Cleanyfin.Marking;

namespace Jellyfin.Plugin.Cleanyfin.Marking;

/// <summary>
/// What the review page says about a title's scenes: which marks the published snapshot already carries, how many scenes
/// a person still has to check, and how many decisions the TV does not follow yet. Pure, so it can be tested directly.
/// <c>scenes-core.js</c> applies the same rules to one open title.
/// </summary>
internal static class SceneStates
{
    /// <summary>The published snapshot holds exactly these values, or an earlier version of the same mark.</summary>
    internal const string Current = "current", Older = "older";

    internal static string? TurnedOn(Mark mark, AcceptedAnnotationSnapshot? published)
    {
        var on = published?.Annotations.FirstOrDefault(a => a.Ref == mark.Ref);
        return on is null ? null : on.ContentSha256 == mark.ContentSha256 ? Current : Older;
    }

    /// <summary>
    /// <c>ToCheck</c>: presses nobody has decided on, proposed marks, and open marks made on a file that has since been
    /// replaced. <c>Waiting</c>: approved marks the snapshot lacks, and dropped marks it still holds. A mark on a replaced
    /// file stops counting once a mark on the current file stands for the same press.
    /// </summary>
    internal static (int ToCheck, int Waiting) Count(IReadOnlyCollection<Capture> captures, IReadOnlyCollection<Mark> marks,
        AcceptedAnnotationSnapshot? published, string? bindingRev)
    {
        var decided = marks.SelectMany(m => m.Provenance.From).ToImmutableHashSet();
        int toCheck = captures.Count(c => !decided.Contains(c.Ref)), waiting = 0;
        bool Replaced(Mark m) => bindingRev is not null && m.BindingRev != bindingRev;
        // Mirror MarkingService.Accept and scenes-core.js: only a single old mark for a press is retired automatically
        // when re-placed on the new file; when several old marks share a press, each stays to check until decided.
        bool OnlyOldOne(Mark m) => marks.Count(x => Replaced(x) && x.Provenance.From.Any(m.Provenance.From.Contains)) == 1;
        ImmutableHashSet<string> Pressed(params string[] states) =>
            [.. marks.Where(m => !Replaced(m) && states.Contains(m.State)).SelectMany(m => m.Provenance.From)];
        var redone = Pressed(MarkingService.Proposed);
        var standing = Pressed(MarkingService.Proposed, MarkingService.Accepted);
        foreach (var mark in marks)
        {
            var replaced = Replaced(mark);
            var open = mark.State is MarkingService.Proposed or MarkingService.Accepted;
            if (replaced && mark.Provenance.From.Any((open ? redone : standing).Contains) && (!open || OnlyOldOne(mark)))
                continue;
            if (mark.State == MarkingService.Proposed || (mark.State == MarkingService.Accepted && replaced))
                toCheck++;
            else if (mark.State == MarkingService.Accepted ? TurnedOn(mark, published) != Current : TurnedOn(mark, published) is not null)
                waiting++;
        }
        return (toCheck, waiting);
    }
}
