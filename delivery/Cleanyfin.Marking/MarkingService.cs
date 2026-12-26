using System.Collections.Immutable;
using System.Security.Cryptography;
using Cleanyfin.Delivery;

namespace Cleanyfin.Marking;

/// <summary>
/// Capture → proposed mark → refined mark → recorded acceptance → annotation-snapshot-v1. Pure: no HTTP, no media.
/// Every decision is an audit event naming actor, subject and digest. Nothing here guesses a boundary, accepts on
/// anyone's behalf, or carries a mark to another file.
/// </summary>
public sealed class MarkingService(IMarkingStore store, Governance governance, Taxonomy taxonomy, TimeProvider clock,
    IIssuedPlanLookup? plans = null)
{
    public const string HouseholdLicense = MarkLicenses.HouseholdPrivate;
    public const string HouseholdOriginalLicense = MarkLicenses.HouseholdOriginal;
    public const string ExternalImportLicense = MarkLicenses.ExternalImport;
    public const string Proposed = "proposed", Accepted = "accepted", Rejected = "rejected", Withdrawn = "withdrawn";

    public IMarkingStore Store => store;

    /// <summary>
    /// Records one press. Any household member may add captures (a viewer's "flag"). A suggester (household compute
    /// service) may only add captures from the <c>service</c> surface, and only suggesters may use that surface.
    /// </summary>
    public MarkingResult<Capture> AddCapture(Capture capture) => Run(() =>
    {
        Require(governance.IsMember(capture.Author), MarkingRefusal.UnknownMember);
        Require(governance.IsSuggester(capture.Author) == (capture.Surface == "service"), MarkingRefusal.NotPermitted);
        var check = MarkingDocuments.ParseCapture(MarkingDocuments.WriteCapture(capture));
        Require(check.Accepted, check.Reason ?? MarkingRefusal.InvalidValue);
        store.AppendCapture(capture, clock.GetUtcNow(), capture.Author);
        return capture;
    });

    /// <summary>Source-clock position of a capture, through the issued plan's kept ranges when it was on a filtered clock.</summary>
    public static MarkingResult<SourcePosition> FilteredToSource(Capture capture, IIssuedPlanLookup? plans) => Run(() =>
    {
        if (capture.Clock.Kind == "source")
            return new SourcePosition(capture.AtMs, capture.EndAtMs);
        Require(capture.Clock.Kind == "filtered" && capture.Clock.PlanRev is not null, MarkingRefusal.InvalidValue);
        // An unknown plan revision leaves the capture unmapped, for manual placement; nothing is guessed.
        var plan = plans?.FindIssuedPlan(capture.Clock.PlanRev!) ?? throw new MarkingRejected(MarkingRefusal.UnknownPlan);
        Require(plan.Source.ItemId == capture.Target.ItemId && plan.Source.MediaSourceId == capture.Target.MediaSourceId &&
            plan.Source.ServerRef == capture.Target.ServerRef, MarkingRefusal.BindingMismatch);
        var timeline = plan.Timeline;
        Require(capture.AtMs <= timeline.FilteredDurationMs && (capture.EndAtMs ?? 0) <= timeline.FilteredDurationMs,
            MarkingRefusal.OutsideTimeline);
        Require(!timeline.KeptRanges.IsEmpty, MarkingRefusal.OutsideTimeline);
        return new SourcePosition(timeline.FilteredToSource(capture.AtMs),
            capture.EndAtMs is { } end ? timeline.FilteredToSource(end) : null);
    });

    /// <summary>
    /// A proposed mark whose bounds are only the capture's search window (<c>boundsSource: capture-window</c>). It has no
    /// category, severity or action yet and cannot be accepted until a person sets exact bounds.
    /// </summary>
    public MarkingResult<Mark> CaptureToDraftMark(string captureRef, string markRef, string bindingRev, string actor,
        PressSeen? seen = null) => Run(() =>
    {
        Require(governance.MayMark(actor), MarkingRefusal.NotPermitted);
        var capture = store.FindCapture(captureRef) ?? throw new MarkingRejected(MarkingRefusal.UnknownCapture);
        RequireAsSeen(captureRef, bindingRev, seen);
        var position = FilteredToSource(capture, plans);
        if (!position.Accepted)
            throw new MarkingRejected(position.Reason!.Value);
        var at = position.Value!;
        var start = Math.Max(0, at.AtMs - capture.Window.BeforeMs);
        var end = (at.EndAtMs ?? at.AtMs) + capture.Window.AfterMs;
        if (end <= start)
            end = start + 1;
        var method = capture.Surface == "service" ? "auto:service" : "live";
        return Create(new Mark(markRef, 1, bindingRev, start, end, Mark.CaptureWindowBounds, null, null, null, null, Proposed,
            new([capture.Ref], method, actor, HouseholdLicense), actor, null));
    });

    /// <summary>
    /// A reviewer places exact bounds for a capture directly. This is how an unmapped capture (an unknown filtered plan)
    /// still becomes a mark: by a person, on the source clock.
    /// </summary>
    public MarkingResult<Mark> PlaceFromCapture(string captureRef, string markRef, string bindingRev, MarkEdit exact, string actor,
        PressSeen? seen = null) => Run(() =>
    {
        Require(governance.MayMark(actor), MarkingRefusal.NotPermitted);
        var capture = store.FindCapture(captureRef) ?? throw new MarkingRejected(MarkingRefusal.UnknownCapture);
        RequireAsSeen(captureRef, bindingRev, seen);
        var (category, subcategory) = Classify(exact, previousSubcategory: null);
        return Create(WithDigest(new Mark(markRef, 1, bindingRev, exact.StartMs, exact.EndMs, Mark.ReviewerBounds, category,
            subcategory, exact.Severity, exact.Action, Proposed, new([capture.Ref], "refined", actor, HouseholdLicense), actor, null)));
    });

    /// <summary>
    /// Two people can decide on the same press at once, or on a file that is replaced meanwhile. The caller's view of both
    /// is compared here, under the same lock as the write, so only the first decision counts and the other is told.
    /// </summary>
    private void RequireAsSeen(string captureRef, string bindingRev, PressSeen? seen)
    {
        Require(seen?.BindingRev is null || seen.BindingRev == bindingRev, MarkingRefusal.StaleRevision);
        if (seen?.Marks is not { } known)
            return;
        var now = store.LatestMarks().Where(m => m.Provenance.From.Contains(captureRef)).Select(m => new MarkSeen(m.Ref, m.Rev, m.State));
        Require(now.ToHashSet().SetEquals(known), MarkingRefusal.StaleRevision);
    }

    /// <summary>
    /// Creates a proposed mark from a human-reviewed subtitle suggestion. Subtitle cues are not frame-qualified, so
    /// zero-leak <c>cut</c> is refused here (use <c>skip</c>, <c>mute</c>, or <c>mark</c>). The mark starts in
    /// <c>proposed</c> and never enters a snapshot until a reviewer explicitly accepts and publishes it.
    /// </summary>
    public MarkingResult<Mark> ProposeFromSubtitle(string markRef, string bindingRev, MarkEdit exact, string actor) =>
        ProposeDerived(markRef, bindingRev, exact, "auto:subtitle", actor);

    /// <summary>
    /// Creates a proposed mark from an imported MCF (<c>import:mcf</c>) or EDL (<c>import:edl</c>) entry after human
    /// vetting. Imported timings are not frame-qualified zero-leak cuts, so <c>cut</c> is refused. Origin defaults
    /// closed to <c>external</c> (<c>external-import</c> license) so third-party files are never shared as CC0.
    /// </summary>
    public MarkingResult<Mark> ProposeFromImport(string markRef, string bindingRev, MarkEdit exact, string method, string actor,
        string origin = "external") => Run(() =>
    {
        Require(method is "import:mcf" or "import:edl", MarkingRefusal.InvalidValue);
        Require(origin is "self" or "external", MarkingRefusal.InvalidValue);
        var license = origin == "self" ? HouseholdOriginalLicense : ExternalImportLicense;
        var inner = ProposeDerived(markRef, bindingRev, exact, method, actor, license);
        if (!inner.Accepted)
            throw new MarkingRejected(inner.Reason!.Value, inner.DeliveryReason, inner.Line);
        return inner.Value!;
    });

    /// <summary>Pure pre-flight check for a derived mark (subtitle or import) so batch callers never half-commit.</summary>
    public MarkingResult<MarkEdit> ValidateDerived(MarkEdit exact, string method, string actor) => Run(() =>
    {
        Require(governance.MayMark(actor), MarkingRefusal.NotPermitted);
        Require(method is "auto:subtitle" or "import:mcf" or "import:edl", MarkingRefusal.InvalidValue);
        Require(exact.Action != "cut", MarkingRefusal.InvalidValue);
        var (category, subcategory) = Classify(exact, previousSubcategory: null);
        return exact with { Category = category, Subcategory = subcategory };
    });

    private MarkingResult<Mark> ProposeDerived(string markRef, string bindingRev, MarkEdit exact, string method, string actor,
        string license = HouseholdLicense) => Run(() =>
    {
        Require(governance.MayMark(actor), MarkingRefusal.NotPermitted);
        Require(exact.Action != "cut", MarkingRefusal.InvalidValue);
        var (category, subcategory) = Classify(exact, previousSubcategory: null);
        var flags = exact.ReviewFlags.IsDefaultOrEmpty ? default : exact.ReviewFlags.Distinct(StringComparer.Ordinal).ToImmutableArray();
        return Create(WithDigest(new Mark(markRef, 1, bindingRev, exact.StartMs, exact.EndMs, Mark.ReviewerBounds, category,
            subcategory, exact.Severity, exact.Action, Proposed, new([], method, actor, license, flags), actor, null)));
    });

    /// <summary>
    /// Sets exact bounds and classification as a new revision in <c>proposed</c>. Editing an accepted mark therefore
    /// drops it from the next snapshot until that new revision is accepted. Markers may edit only their own proposed marks.
    /// Editing never clears an <c>external-import</c> license or launders a legacy imported mark into a shareable state.
    /// With <paramref name="expectedState"/>, a mark someone rejected or withdrew in the meantime is not brought back.
    /// </summary>
    public MarkingResult<Mark> Edit(string markRef, int expectedRev, MarkEdit edit, string actor, string? expectedState = null) => Run(() =>
    {
        var latest = store.FindMark(markRef) ?? throw new MarkingRejected(MarkingRefusal.UnknownMark);
        Require(latest.Rev == expectedRev && (expectedState is null || latest.State == expectedState), MarkingRefusal.StaleRevision);
        Require(governance.MayReview(actor) ||
            (governance.MayMark(actor) && latest.Provenance.By == actor && latest.State == Proposed), MarkingRefusal.NotPermitted);
        var (category, subcategory) = Classify(edit, latest.Subcategory);
        var rev1Method = store.FindMark(markRef, 1)?.Provenance.Method ?? latest.Provenance.Method;
        var license = latest.Provenance.License == ExternalImportLicense ||
            (latest.Provenance.License == HouseholdLicense && rev1Method.StartsWith("import:", StringComparison.Ordinal))
            ? ExternalImportLicense
            : latest.Provenance.License;
        var next = WithDigest(latest with
        {
            Rev = latest.Rev + 1, StartMs = edit.StartMs, EndMs = edit.EndMs, BoundsSource = Mark.ReviewerBounds,
            Category = category, Subcategory = subcategory, Severity = edit.Severity, Action = edit.Action, State = Proposed,
            Provenance = latest.Provenance with { Method = "refined", License = license }, EditedBy = actor
        });
        store.PutMark(next, clock.GetUtcNow(), actor);
        return next;
    });

    /// <summary>
    /// Accepts exactly <paramref name="markRef"/>@<paramref name="rev"/>. Reviewers only; the same person may mark and
    /// approve unless the household requires a second reviewer (R17). The audit event binds the digest.
    /// With the item's <paramref name="current"/> binding, accepting a mark on that file also withdraws the one mark it stands
    /// in for on a file since replaced, which would otherwise block publishing: the one the caller names in
    /// <paramref name="replaces"/>, or else the press's mark on an old file when it only ever had one. With several there is
    /// no telling which was meant, so all stay for a person to decide. The old mark goes first, so a failed write leaves the
    /// new one proposed and the whole step can be repeated.
    /// </summary>
    public MarkingResult<AuditEvent> Accept(string markRef, int rev, string actor, SourceBinding? current = null,
        string? replaces = null) => Run(() =>
    {
        var mark = Decide(markRef, rev, actor);
        Require(mark.IsComplete, MarkingRefusal.IncompleteMark);
        Require(mark.BoundsSource == Mark.ReviewerBounds, MarkingRefusal.BoundsNotRefined);
        Require(mark.ContentSha256 == mark.ComputeContentSha256(), MarkingRefusal.DigestMismatch);
        Require(governance.Approval.SelfApproval || (mark.Provenance.By != actor && mark.EditedBy != actor),
            MarkingRefusal.SecondReviewerRequired);
        Mark? old = null;
        if (current is not null && mark.BindingRev == current.BindingRev)
        {
            var samePress = store.LatestMarks().Where(m => m.BindingRev != current.BindingRev &&
                m.Provenance.From.Intersect(mark.Provenance.From).Any()).ToArray();
            old = replaces is not null ? samePress.FirstOrDefault(m => m.Ref == replaces) : samePress.Length == 1 ? samePress[0] : null;
            if (old?.State is not (Proposed or Accepted))
                old = null;
        }
        // Someone else already decided on the named mark, or the file changed again.
        Require(replaces is null || old is not null, MarkingRefusal.StaleRevision);
        if (old is not null)
            store.PutMark(old with { State = Withdrawn }, clock.GetUtcNow(), actor);
        return store.PutMark(mark with { State = Accepted }, clock.GetUtcNow(), actor);
    });

    public MarkingResult<AuditEvent> Reject(string markRef, int rev, string actor) => Run(() =>
    {
        var mark = Decide(markRef, rev, actor);
        return store.PutMark(mark with { State = Rejected }, clock.GetUtcNow(), actor);
    });

    /// <summary>Removes a mark from future snapshots. Reviewers only; the revision stays in the record.</summary>
    public MarkingResult<AuditEvent> Withdraw(string markRef, int rev, string actor) => Run(() =>
    {
        Require(governance.MayReview(actor), MarkingRefusal.NotPermitted);
        var mark = store.FindMark(markRef) ?? throw new MarkingRejected(MarkingRefusal.UnknownMark);
        Require(mark.Rev == rev, MarkingRefusal.StaleRevision);
        Require(mark.State is Proposed or Accepted, MarkingRefusal.NotProposed);
        return store.PutMark(mark with { State = Withdrawn }, clock.GetUtcNow(), actor);
    });

    /// <summary>
    /// Open (proposed or accepted) marks on the same item that were made on a different edition than
    /// <paramref name="current"/>: the "file changed, review again" list. Marks are never moved to the new edition.
    /// </summary>
    public IEnumerable<Mark> StaleMarks(SourceBinding current)
    {
        // A mark belongs to an item through its binding (plugin form "bind:<item>:<edition>") or the captures it came from.
        var prefix = "bind:" + current.ItemId + ":";
        bool SameItem(Mark m) => m.BindingRev.StartsWith(prefix, StringComparison.Ordinal) ||
            m.Provenance.From.Any(r => store.FindCapture(r)?.Target.ItemId == current.ItemId);
        return store.LatestMarks().Where(m => m.BindingRev != current.BindingRev && m.State is Proposed or Accepted && SameItem(m));
    }

    /// <summary>
    /// Accepted marks for one binding → annotation-snapshot-v1 bytes, validated by the existing strict reader. A mark is
    /// included only if its latest revision is accepted and the verified audit log holds a <c>mark.accept</c> for that
    /// exact ref@rev and digest. Reviewers only. <paramref name="expiresAt"/> defaults to the household's expiry and may
    /// not exceed it. With a <paramref name="target"/>, the bytes are staged there before the <c>snapshot.publish</c>
    /// event and made visible after it (<see cref="ISnapshotTarget"/>); an I/O failure is rethrown, and the record never
    /// ends on a publish that did not happen. Without one, the caller owns the bytes and their delivery.
    /// </summary>
    public MarkingResult<PublishedSnapshot> Publish(SourceBinding binding, string actor, string snapshotRev,
        DateTimeOffset? expiresAt = null, ISnapshotTarget? target = null) => Run(() =>
    {
        Require(governance.MayReview(actor), MarkingRefusal.NotPermitted);
        Require(StrictJson.IsReference(snapshotRev), MarkingRefusal.InvalidValue);
        var log = AuditLog.Verify(store.AuditLines());
        if (!log.Accepted)
            throw new MarkingRejected(MarkingRefusal.AuditChainBroken, line: log.Line);
        var acceptances = log.Value!.Where(e => e.Type == AuditTypes.MarkAccept)
            .Select(e => (e.Subject, e.Digest)).ToHashSet();
        var now = clock.GetUtcNow();
        var limit = now.AddDays(governance.Approval.SnapshotExpiryDays);
        var expires = expiresAt ?? limit;
        Require(expires > now && expires <= limit, MarkingRefusal.InvalidExpiry);
        // A file that changed since some of its open marks were made is not published at all: not with the old marks
        // (they describe other bytes) and not without them (that would silently drop reviewed filtering). The
        // reviewer withdraws or rejects each "file changed" mark, and re-marks the new file, first.
        Require(!StaleMarks(binding).Any(), MarkingRefusal.FileChanged);
        var annotations = ImmutableArray.CreateBuilder<AcceptedAnnotation>();
        foreach (var mark in store.LatestMarks().Where(m => m.BindingRev == binding.BindingRev && m.State == Accepted)
                     .OrderBy(m => m.StartMs).ThenBy(m => m.Ref, StringComparer.Ordinal))
        {
            Require(acceptances.Contains((Subject(mark), mark.ContentSha256)), MarkingRefusal.NoRecordedAcceptance);
            annotations.Add(mark.ToAnnotation());
        }
        var snapshot = new AcceptedAnnotationSnapshot(snapshotRev, PlanValidator.ReviewedCoverage, now, expires, binding,
            annotations.ToImmutable());
        var bytes = MarkingDocuments.WriteSnapshot(snapshot);
        var reread = ResolverInputReader.ParseSnapshot(bytes);
        if (!reread.Accepted)
            throw new MarkingRejected(MarkingRefusal.SnapshotInvalid, reread.Reason);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        // Stage first: bytes that never reached the disk are never claimed as published.
        using var staged = target?.Stage(bytes);
        var e = store.AppendAudit(now, actor, AuditTypes.SnapshotPublish, snapshotRev, digest);
        if (staged is not null)
        {
            try
            {
                staged.Commit();
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                // The resolver never saw these bytes: the record must say so rather than end on the publish.
                store.AppendAudit(Later(now), actor, AuditTypes.SnapshotPublishFailed, snapshotRev, digest);
                throw;
            }
        }
        return new PublishedSnapshot(bytes, reread.Value!, e);
    });

    /// <summary>
    /// Governance floor + a viewer's own preferences → the existing household-policy-v1, stricter wins: a category is
    /// filtered if the floor or the viewer filters it, at the lower minimum severity. A preference can never loosen the
    /// floor; under <c>viewerMay: none</c> preferences are ignored. policyRev changes whenever either revision changes.
    /// </summary>
    public static MarkingResult<CompiledPolicy> CompilePolicy(Governance governance, string profileRef, HouseholdPolicy? viewerPrefs) => Run(() =>
    {
        var profile = governance.Profiles.FirstOrDefault(p => p.ProfileRef == profileRef)
            ?? throw new MarkingRejected(MarkingRefusal.UnknownProfile);
        Require(viewerPrefs is null || viewerPrefs.ProfileRef == profileRef, MarkingRefusal.ProfileMismatch);
        var prefs = profile.ViewerMay == "tighten-only" ? viewerPrefs : null;
        if (prefs is not null)
        {
            Require(!prefs.Rules.IsDefault && prefs.Rules.Length <= CoreCategories.All.Length, MarkingRefusal.LimitExceeded);
            Require(prefs.Rules.All(r => CoreCategories.IsCore(r.Category)), MarkingRefusal.UnknownCategory);
            Require(prefs.Rules.All(r => r.MinimumSeverity is >= 0 and <= 3), MarkingRefusal.InvalidValue);
            Require(prefs.Rules.Select(r => r.Category).Distinct().Count() == prefs.Rules.Length, MarkingRefusal.ConflictingInput);
        }
        var rules = ImmutableArray.CreateBuilder<CategoryRule>();
        foreach (var category in CoreCategories.All)
        {
            var floor = profile.Floor.FirstOrDefault(r => r.Category == category && r.Filter);
            var own = prefs?.Rules.FirstOrDefault(r => r.Category == category && r.Filter);
            if (floor is null && own is null)
                continue;
            var minimum = Math.Min(floor?.MinimumSeverity ?? 3, own?.MinimumSeverity ?? 3);
            rules.Add(new CategoryRule(category, minimum, true));
        }
        var policyRev = $"compiled:{governance.Rev}:{(prefs is null ? "none" : prefs.PolicyRev)}";
        Require(StrictJson.IsReference(policyRev), MarkingRefusal.LimitExceeded);
        var policy = new HouseholdPolicy(profileRef, policyRev, governance.Rev, rules.ToImmutable());
        var bytes = MarkingDocuments.WritePolicy(policy);
        var reread = ResolverInputReader.ParsePolicy(bytes);
        if (!reread.Accepted)
            throw new MarkingRejected(MarkingRefusal.SnapshotInvalid, reread.Reason);
        return new CompiledPolicy(bytes, reread.Value!);
    });

    public static string Subject(Mark mark) => FormattableString.Invariant($"{mark.Ref}@{mark.Rev}");

    private Mark Decide(string markRef, int rev, string actor)
    {
        Require(governance.MayReview(actor), MarkingRefusal.NotPermitted);
        var mark = store.FindMark(markRef) ?? throw new MarkingRejected(MarkingRefusal.UnknownMark);
        Require(mark.Rev == rev, MarkingRefusal.StaleRevision);
        Require(mark.State == Proposed, MarkingRefusal.NotProposed);
        return mark;
    }

    private Mark Create(Mark mark)
    {
        Require(StrictJson.IsReference(mark.Ref) && StrictJson.IsReference(mark.BindingRev), MarkingRefusal.InvalidValue);
        Require(store.FindMark(mark.Ref) is null, MarkingRefusal.DuplicateReference);
        store.PutMark(mark, clock.GetUtcNow(), mark.EditedBy);
        return mark;
    }

    private (string Category, string? Subcategory) Classify(MarkEdit edit, string? previousSubcategory)
    {
        Require(edit.StartMs >= 0 && edit.StartMs < edit.EndMs, MarkingRefusal.InvalidInterval);
        Require(edit.Severity is >= 0 and <= 3, MarkingRefusal.InvalidValue);
        Require(edit.Action is "skip" or "cut" or "mute" or "mark", MarkingRefusal.InvalidValue);
        string? core = edit.Category;
        Require(core is null || CoreCategories.IsCore(core), MarkingRefusal.UnknownCategory);
        if (edit.Subcategory is { } sub)
        {
            Require(StrictJson.IsConceptId(sub), MarkingRefusal.UnknownConcept);
            // A retired concept stays resolvable for old revisions but is not used for new labels.
            Require(sub == previousSubcategory || !taxonomy.IsDeprecated(sub), MarkingRefusal.ConceptDeprecated);
            var rolled = taxonomy.RollUp(sub);
            Require(rolled.Accepted, rolled.Reason ?? MarkingRefusal.UnknownConcept);
            Require(core is null || core == rolled.Value, MarkingRefusal.SubcategoryMismatch);
            core = rolled.Value;
        }
        return (core ?? throw new MarkingRejected(MarkingRefusal.IncompleteMark), edit.Subcategory);
    }

    private DateTimeOffset Later(DateTimeOffset earlier)
    {
        var now = clock.GetUtcNow();
        return now < earlier ? earlier : now;
    }

    private static Mark WithDigest(Mark mark) => mark with { ContentSha256 = mark.ComputeContentSha256() };

    private static void Require(bool ok, MarkingRefusal reason)
    {
        if (!ok)
            throw new MarkingRejected(reason);
    }

    private static MarkingResult<T> Run<T>(Func<T> body) where T : class
    {
        try
        {
            return MarkingResult<T>.Allow(body());
        }
        catch (MarkingRejected e)
        {
            return MarkingResult<T>.Refuse(e.Reason, e.DeliveryReason, e.Line);
        }
    }
}
