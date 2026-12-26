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
    /// replaced. <c>Waiting</c>: approved marks the snapshot lacks, and dropped marks it still holds.
    /// </summary>
    internal static (int ToCheck, int Waiting) Count(IReadOnlyCollection<Capture> captures, IReadOnlyCollection<Mark> marks,
        AcceptedAnnotationSnapshot? published, string? bindingRev)
    {
        var decided = marks.SelectMany(m => m.Provenance.From).ToImmutableHashSet();
        int toCheck = captures.Count(c => !decided.Contains(c.Ref)), waiting = 0;
        foreach (var mark in marks)
        {
            var replaced = bindingRev is not null && mark.BindingRev != bindingRev;
            if (mark.State == MarkingService.Proposed || (mark.State == MarkingService.Accepted && replaced))
                toCheck++;
            else if (mark.State == MarkingService.Accepted ? TurnedOn(mark, published) != Current : TurnedOn(mark, published) is not null)
                waiting++;
        }
        return (toCheck, waiting);
    }
}
