using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Cleanyfin.Configuration;

/// <summary>Cleanyfin plugin settings.</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Base URL of the cleanyfin API server (the crowdsourced hub). Blank or whitespace means household marks only:
    /// no hub lookup and no hub submission.
    /// </summary>
    public string ApiBaseUrl { get; set; } = "http://localhost:8080";

    /// <summary>
    /// No longer used. Kept so configuration saved by older versions still loads. Hub writes are signed
    /// (<c>cleanyfin-request-v1</c>) with each Jellyfin user's own Ed25519 key, and the hub records that key's id
    /// (<c>GET /Cleanyfin/SigningIdentity</c>) as the submitter; a free-text id is refused by the hub.
    /// </summary>
    public string SubmitterId { get; set; } = string.Empty;

    /// <summary>Comma-separated hub categories to turn into skip segments; empty means every category.</summary>
    public string SegmentCategories { get; set; } = string.Empty;

    /// <summary>
    /// Opt-in R04 calibration fallback: when the hub has no exact segments for this file's fingerprint, query
    /// <c>/api/v1/calibrations/hash/{prefix}</c> (k-anonymity) for an unambiguous approved release offset verified
    /// against this file's runtime, then fetch and shift the target release's segments locally. Default false.
    /// </summary>
    public bool UseCalibratedHubSegments { get; set; }

    /// <summary>
    /// Optional comma-separated R09 curator handles (or <c>ed25519:</c> key ids, up to 10) to subscribe to on the
    /// hub. Subscribed curator locked skips override overlapping unlocked hub skips of the same category, and endorsed
    /// skips override overlapping unendorsed community skips. Household marks always apply first.
    /// Note: the sorted subscription list is sent on hub lookups (titles remain k-anonymous via hash prefixes, while
    /// the static curator list itself is visible to the hub).
    /// </summary>
    public string SubscribedCurators { get; set; } = string.Empty;

    /// <summary>
    /// When true (with <see cref="SubscribedCurators"/> configured), ignore unendorsed community hub segments and
    /// only use hub segments endorsed by a subscribed curator. Household published marks still apply. Default false.
    /// </summary>
    public bool CuratorsOnly { get; set; }

    /// <summary>
    /// Jellyfin Media Segment type the skips are emitted as: Commercial (default), Intro, Outro, Preview, Recap or
    /// Unknown. Anything else falls back to Commercial. Wholphin ignores Unknown segments, so Unknown is opt-in only.
    /// Native segments are best-effort cooperative skips (the client polls, roughly every 500 ms in Wholphin).
    /// </summary>
    public string SegmentType { get; set; } = "Commercial";

    /// <summary>
    /// Inject a discreet Cleanyfin Mark and Start/Stop scene button into Jellyfin Web's video player bar
    /// (<c>/web/index.html</c>) in memory. Modifies no files on disk. Default true.
    /// </summary>
    public bool EnableWebOsdMarking { get; set; } = true;

    // Disposable auth-range fixture only (server version fixed by JellyfinTarget). Not household playback configuration.
    public bool EnableAuthRangeLab { get; set; }
    // When on, require eligible evidence even if the lab flag is also set.
    public bool EnableProductionEligibility { get; set; }
    // Mutually exclusive diagnostic mode; fixed-plan issuance is unavailable in shelf mode.
    public bool EnableLegacyRangeFixture { get; set; }
    public string LabOrigin { get; set; } = string.Empty;
    public string LabItemId { get; set; } = string.Empty;
    public string LabViewerId { get; set; } = string.Empty;
    public string LabDeviceId { get; set; } = string.Empty;
    public string LabSourceSha256 { get; set; } = string.Empty;
    public string LabPlanSha256 { get; set; } = string.Empty;
    // An explicit lab marker for the separately configured emulator origin.
    public string LabPointerKey { get; set; } = string.Empty;
    public bool LabWithholdProjection { get; set; }
    public int LabLifetimeSeconds { get; set; } = 120;

    // Household file check: pace for the one-time background hash of a movie file, in bytes per second
    // (0 = as fast as the disk allows). Lower it if a NAS share is busy while a new title is first checked.
    public long EditionHashBytesPerSecond { get; set; }
}
