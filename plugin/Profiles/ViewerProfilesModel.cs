using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Cleanyfin.Marking;

namespace Jellyfin.Plugin.Cleanyfin.Profiles;

/// <summary>One category threshold inside a viewer profile (0..3, matching <c>CoreCategories.All</c>).</summary>
public sealed record ViewerProfileRule(
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("filter")] bool Filter,
    [property: JsonPropertyName("minimumSeverity")] int MinimumSeverity);

/// <summary>A named household profile (built-in or custom) defining rules for all nine core categories.</summary>
public sealed record ViewerProfilePreset(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("builtIn")] bool BuiltIn,
    [property: JsonPropertyName("rules")] IReadOnlyList<ViewerProfileRule> Rules);

/// <summary>Automatic fallback from a Jellyfin user's MaxParentalRatingScore when no explicit Cleanyfin profile is assigned.</summary>
public sealed record ParentalRatingFallback(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("kidsMaxScore")] int KidsMaxScore,
    [property: JsonPropertyName("kidsProfileId")] string KidsProfileId,
    [property: JsonPropertyName("teensMaxScore")] int TeensMaxScore,
    [property: JsonPropertyName("teensProfileId")] string TeensProfileId);

/// <summary>Explicit assignment for one Jellyfin user ID (mode: <c>auto</c>, <c>profile</c>, or <c>custom</c>).</summary>
public sealed record UserProfileAssignment(
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("profileId")] string? ProfileId = null,
    [property: JsonPropertyName("customRules")] IReadOnlyList<ViewerProfileRule>? CustomRules = null);

/// <summary>Household per-viewer profile configuration persisted at <c>viewer-profiles-v1.json</c>.</summary>
public sealed record ViewerProfilesConfig(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("defaultProfileId")] string DefaultProfileId,
    [property: JsonPropertyName("parentalFallback")] ParentalRatingFallback ParentalFallback,
    [property: JsonPropertyName("profiles")] IReadOnlyList<ViewerProfilePreset> Profiles,
    [property: JsonPropertyName("users")] IReadOnlyDictionary<string, UserProfileAssignment> Users);

/// <summary>The effective filter profile resolved for one Jellyfin user.</summary>
public sealed record ResolvedViewerProfile(
    string EffectiveProfileId,
    string EffectiveProfileName,
    string Source,
    string SourceDetail,
    IReadOnlyDictionary<string, ViewerProfileRule> Rules,
    bool IsUnfiltered);

/// <summary>Built-in presets, strict validation, JSON codec, and deterministic per-viewer resolution.</summary>
internal static class ViewerProfileResolver
{
    internal const int CurrentVersion = 1;
    internal const int MaxProfiles = 20;
    internal const int MaxUsers = 500;
    internal const int MinParentalScore = 0;
    internal const int MaxParentalScore = 18;
    internal const int DefaultKidsMaxScore = 10;   // Jellyfin 10.11+ age-based score: PG / TV-PG = 10
    internal const int DefaultTeensMaxScore = 14;  // Jellyfin 10.11+ age-based score: PG-13 = 13, TV-14 = 14

    internal const string HouseholdDefaultId = "household-default";
    internal const string KidsId = "kids";
    internal const string TeensId = "teens";
    internal const string AdultsId = "adults";

    internal const string ModeAuto = "auto";
    internal const string ModeProfile = "profile";
    internal const string ModeCustom = "custom";

    internal const string SourceExplicitProfile = "explicit-profile";
    internal const string SourceExplicitCustom = "explicit-custom";
    internal const string SourceParentalRating = "parental-rating";
    internal const string SourceHouseholdDefault = "household-default";

    private static readonly Regex ProfileIdPattern = new(@"^[a-z0-9][a-z0-9_-]{0,47}\z", RegexOptions.CultureInvariant);
    private static readonly Regex UserIdPattern = new(@"^[0-9a-f]{32}\z", RegexOptions.CultureInvariant);

    internal static readonly ImmutableHashSet<string> BuiltInIds =
        ImmutableHashSet.Create(StringComparer.Ordinal, HouseholdDefaultId, KidsId, TeensId, AdultsId);

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Factory-default built-in profiles in stable display order.</summary>
    internal static IReadOnlyList<ViewerProfilePreset> BuiltInPresets() =>
    [
        new ViewerProfilePreset(
            HouseholdDefaultId,
            "Household Default",
            BuiltIn: true,
            Rules: AllCategories(filter: true, minimumSeverity: 0)),
        new ViewerProfilePreset(
            KidsId,
            "Kids",
            BuiltIn: true,
            Rules: AllCategories(filter: true, minimumSeverity: 1)),
        new ViewerProfilePreset(
            TeensId,
            "Teens",
            BuiltIn: true,
            Rules: CoreCategories.All.Select(cat => new ViewerProfileRule(
                cat,
                Filter: true,
                MinimumSeverity: cat is "sex_scene" or "nudity" ? 1 : 2)).ToArray()),
        new ViewerProfilePreset(
            AdultsId,
            "Adults (Unfiltered)",
            BuiltIn: true,
            Rules: AllCategories(filter: false, minimumSeverity: 3)),
    ];

    internal static ViewerProfilesConfig DefaultConfig() => new(
        Version: CurrentVersion,
        DefaultProfileId: HouseholdDefaultId,
        // Off until an admin turns it on: Kids and Teens skip less than the household default, so an update must never
        // move an account there by itself (R18).
        ParentalFallback: new ParentalRatingFallback(
            Enabled: false,
            KidsMaxScore: DefaultKidsMaxScore,
            KidsProfileId: KidsId,
            TeensMaxScore: DefaultTeensMaxScore,
            TeensProfileId: TeensId),
        Profiles: BuiltInPresets(),
        Users: new Dictionary<string, UserProfileAssignment>(StringComparer.Ordinal));

    /// <summary>Validates and normalizes a config object; returns null plus a short error code on any violation.</summary>
    internal static (ViewerProfilesConfig? Config, string? Error) ValidateAndNormalize(ViewerProfilesConfig? input)
    {
        if (input is null)
            return (null, "InvalidConfig");
        if (input.Version != CurrentVersion)
            return (null, "UnsupportedVersion");
        if (input.Profiles is null || input.Profiles.Count == 0 || input.Profiles.Count > MaxProfiles)
            return (null, "InvalidProfiles");

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var normalizedProfiles = new List<ViewerProfilePreset>(input.Profiles.Count);
        foreach (var raw in input.Profiles)
        {
            if (raw is null || string.IsNullOrEmpty(raw.Id) || !ProfileIdPattern.IsMatch(raw.Id))
                return (null, "InvalidProfileId");
            if (!seenIds.Add(raw.Id))
                return (null, "DuplicateProfileId");
            var name = raw.Name?.Trim() ?? string.Empty;
            if (name.Length is < 1 or > 64 || name.IndexOfAny(['\r', '\n', '\0']) >= 0)
                return (null, "InvalidProfileName");
            var (rules, ruleErr) = ValidateAndNormalizeRules(raw.Rules);
            if (rules is null)
                return (null, ruleErr);
            normalizedProfiles.Add(new ViewerProfilePreset(raw.Id, name, BuiltInIds.Contains(raw.Id), rules));
        }

        // All four built-in profile IDs must always exist so defaults and resets remain well-defined.
        foreach (var builtIn in BuiltInIds)
        {
            if (!seenIds.Contains(builtIn))
                return (null, "MissingBuiltInProfile");
        }

        if (string.IsNullOrEmpty(input.DefaultProfileId) || !seenIds.Contains(input.DefaultProfileId))
            return (null, "UnknownDefaultProfile");

        var fb = input.ParentalFallback;
        if (fb is null)
            return (null, "InvalidParentalFallback");
        if (fb.KidsMaxScore < MinParentalScore || fb.KidsMaxScore > MaxParentalScore
            || fb.TeensMaxScore < MinParentalScore || fb.TeensMaxScore > MaxParentalScore
            || fb.KidsMaxScore > fb.TeensMaxScore)
            return (null, "InvalidParentalScore");
        if (string.IsNullOrEmpty(fb.KidsProfileId) || !seenIds.Contains(fb.KidsProfileId)
            || string.IsNullOrEmpty(fb.TeensProfileId) || !seenIds.Contains(fb.TeensProfileId))
            return (null, "UnknownFallbackProfile");

        var normalizedUsers = new SortedDictionary<string, UserProfileAssignment>(StringComparer.Ordinal);
        if (input.Users is not null)
        {
            if (input.Users.Count > MaxUsers)
                return (null, "TooManyUsers");
            foreach (var (rawUserId, assignment) in input.Users)
            {
                var uid = NormalizeUserKey(rawUserId);
                if (uid is null || assignment is null)
                    return (null, "InvalidUserId");
                if (normalizedUsers.ContainsKey(uid))
                    return (null, "DuplicateUserId");

                switch (assignment.Mode)
                {
                    case ModeAuto:
                        // Auto is the implicit default; omit redundant entries to keep storage clean.
                        break;
                    case ModeProfile:
                        if (string.IsNullOrEmpty(assignment.ProfileId) || !seenIds.Contains(assignment.ProfileId))
                            return (null, "UnknownAssignedProfile");
                        normalizedUsers[uid] = new UserProfileAssignment(ModeProfile, assignment.ProfileId, null);
                        break;
                    case ModeCustom:
                        var (customRules, customErr) = ValidateAndNormalizeRules(assignment.CustomRules);
                        if (customRules is null)
                            return (null, customErr);
                        normalizedUsers[uid] = new UserProfileAssignment(ModeCustom, null, customRules);
                        break;
                    default:
                        return (null, "InvalidAssignmentMode");
                }
            }
        }

        return (new ViewerProfilesConfig(
            CurrentVersion,
            input.DefaultProfileId,
            new ParentalRatingFallback(fb.Enabled, fb.KidsMaxScore, fb.KidsProfileId, fb.TeensMaxScore, fb.TeensProfileId),
            normalizedProfiles,
            normalizedUsers), null);
    }

    internal static (ViewerProfilesConfig? Config, string? Error) ParseJson(ReadOnlySpan<byte> utf8)
    {
        try
        {
            var raw = JsonSerializer.Deserialize<ViewerProfilesConfig>(utf8, JsonOptions);
            return ValidateAndNormalize(raw);
        }
        catch (JsonException)
        {
            return (null, "InvalidJson");
        }
    }

    internal static byte[] Serialize(ViewerProfilesConfig config) =>
        JsonSerializer.SerializeToUtf8Bytes(config, JsonOptions);

    internal static string? NormalizeUserKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (Guid.TryParse(raw.Trim(), out var guid) && guid != Guid.Empty)
            return guid.ToString("N");
        var lower = raw.Trim().ToLowerInvariant();
        return UserIdPattern.IsMatch(lower) && lower != "00000000000000000000000000000000" ? lower : null;
    }

    internal static string UserKey(Guid userId) => userId.ToString("N");

    /// <summary>Resets only the four built-in presets to factory defaults while keeping custom profiles and user assignments.</summary>
    internal static ViewerProfilesConfig ResetBuiltInPresets(ViewerProfilesConfig current)
    {
        var defaults = BuiltInPresets().ToDictionary(p => p.Id, StringComparer.Ordinal);
        var updated = new List<ViewerProfilePreset>(current.Profiles.Count);
        foreach (var preset in BuiltInPresets())
            updated.Add(preset);
        foreach (var existing in current.Profiles)
        {
            if (!defaults.ContainsKey(existing.Id))
                updated.Add(existing);
        }

        return current with { Profiles = updated };
    }

    /// <summary>Deterministically resolves which filter rules apply to one Jellyfin user.</summary>
    internal static ResolvedViewerProfile Resolve(ViewerProfilesConfig config, Guid userId, int? maxParentalRatingScore)
    {
        var byId = config.Profiles.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var key = UserKey(userId);
        if (userId != Guid.Empty && config.Users.TryGetValue(key, out var assignment))
        {
            if (assignment.Mode == ModeCustom && assignment.CustomRules is { Count: > 0 })
            {
                return BuildResolved("custom", "Custom rules", SourceExplicitCustom, "Custom rules assigned to this account", assignment.CustomRules);
            }

            if (assignment.Mode == ModeProfile && assignment.ProfileId is not null && byId.TryGetValue(assignment.ProfileId, out var assigned))
            {
                return BuildResolved(assigned.Id, assigned.Name, SourceExplicitProfile, $"Assigned explicitly to {assigned.Name}", assigned.Rules);
            }
        }

        var fb = config.ParentalFallback;
        if (fb.Enabled && maxParentalRatingScore is int score)
        {
            if (score <= fb.KidsMaxScore && byId.TryGetValue(fb.KidsProfileId, out var kids))
            {
                return BuildResolved(kids.Id, kids.Name, SourceParentalRating, $"Automatic from Jellyfin parental rating ({score} <= {fb.KidsMaxScore})", kids.Rules);
            }

            if (score <= fb.TeensMaxScore && byId.TryGetValue(fb.TeensProfileId, out var teens))
            {
                return BuildResolved(teens.Id, teens.Name, SourceParentalRating, $"Automatic from Jellyfin parental rating ({score} <= {fb.TeensMaxScore})", teens.Rules);
            }
        }

        var def = byId.TryGetValue(config.DefaultProfileId, out var d) ? d : BuiltInPresets()[0];
        return BuildResolved(def.Id, def.Name, SourceHouseholdDefault, $"Household default ({def.Name})", def.Rules);
    }

    /// <summary>
    /// Decides whether a Cleanyfin segment with <paramref name="category"/> and <paramref name="severity"/> should be
    /// skipped for <paramref name="profile"/>. Unfiltered profiles (every category off) always return false. Filtered
    /// profiles fail safe (return true) if a segment has a missing/unrecognized category or missing severity.
    /// </summary>
    internal static bool ShouldFilter(ResolvedViewerProfile profile, string? category, int? severity)
    {
        if (profile.IsUnfiltered)
            return false;

        var normalizedCategory = category?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(normalizedCategory) || !profile.Rules.TryGetValue(normalizedCategory, out var rule))
            return true;

        if (!rule.Filter)
            return false;

        var effectiveSeverity = severity is >= 0 and <= 3 ? severity.Value : 3;
        return effectiveSeverity >= rule.MinimumSeverity;
    }

    private static ResolvedViewerProfile BuildResolved(
        string id,
        string name,
        string source,
        string detail,
        IReadOnlyList<ViewerProfileRule> rules)
    {
        var dict = new Dictionary<string, ViewerProfileRule>(CoreCategories.All.Length, StringComparer.Ordinal);
        bool anyFiltered = false;
        foreach (var r in rules)
        {
            dict[r.Category] = r;
            if (r.Filter)
                anyFiltered = true;
        }

        return new ResolvedViewerProfile(id, name, source, detail, dict, IsUnfiltered: !anyFiltered);
    }

    private static (IReadOnlyList<ViewerProfileRule>? Rules, string? Error) ValidateAndNormalizeRules(IReadOnlyList<ViewerProfileRule>? raw)
    {
        if (raw is null || raw.Count == 0 || raw.Count > CoreCategories.All.Length)
            return (null, "InvalidRules");

        var map = new Dictionary<string, ViewerProfileRule>(StringComparer.Ordinal);
        foreach (var r in raw)
        {
            if (r is null || !CoreCategories.IsCore(r.Category))
                return (null, "UnknownCategory");
            if (r.MinimumSeverity is < 0 or > 3)
                return (null, "InvalidSeverity");
            if (!map.TryAdd(r.Category, r))
                return (null, "DuplicateCategory");
        }

        // Fill any omitted core category as disabled (filter: false, minSeverity: 3) so every preset has canonical 9 rules.
        var ordered = new ViewerProfileRule[CoreCategories.All.Length];
        for (int i = 0; i < CoreCategories.All.Length; i++)
        {
            var cat = CoreCategories.All[i];
            ordered[i] = map.TryGetValue(cat, out var found) ? found : new ViewerProfileRule(cat, false, 3);
        }

        return (ordered, null);
    }

    private static ViewerProfileRule[] AllCategories(bool filter, int minimumSeverity) =>
        CoreCategories.All.Select(cat => new ViewerProfileRule(cat, filter, minimumSeverity)).ToArray();
}
