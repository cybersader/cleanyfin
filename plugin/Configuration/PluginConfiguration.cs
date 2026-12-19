using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Cleanyfin.Configuration;

/// <summary>Cleanyfin plugin settings.</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Base URL of the cleanyfin API server (the crowdsourced hub).</summary>
    public string ApiBaseUrl { get; set; } = "http://localhost:8080";

    /// <summary>
    /// Pseudonymous submitter id forwarded with every segment this server submits to the hub. A submitter
    /// named in a request body is never used; when this is empty each Jellyfin user gets a derived pseudonym.
    /// </summary>
    public string SubmitterId { get; set; } = string.Empty;

    /// <summary>Comma-separated hub categories to turn into skip segments; empty means every category.</summary>
    public string SegmentCategories { get; set; } = string.Empty;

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
