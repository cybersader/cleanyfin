using System.Collections.Immutable;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cleanyfin.Delivery;
using Cleanyfin.Marking;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Cleanyfin;
using Jellyfin.Plugin.Cleanyfin.Configuration;
using Jellyfin.Plugin.Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin.Profiles;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model;
using MediaBrowser.Model.MediaSegments;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace PluginTests
{

[Trait("Category", "Plugin")]
public sealed class ViewerProfilesTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "cleanyfin-profiles-test-" + Guid.NewGuid().ToString("N"));

    public ViewerProfilesTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    // ---------------- resolution & parental-rating fallback ----------------

    /// <summary>The defaults with the parental-rating rule switched on, as an admin would.</summary>
    private static ViewerProfilesConfig RatingRuleOn()
    {
        var config = ViewerProfileResolver.DefaultConfig();
        return config with { ParentalFallback = config.ParentalFallback with { Enabled = true } };
    }

    [Theory]
    [InlineData(7)]
    [InlineData(14)]
    [InlineData(null)]
    public void UntilAnAdminChoosesOtherwiseEveryAccountKeepsTheHouseholdDefault(int? score)
    {
        var resolved = ViewerProfileResolver.Resolve(ViewerProfileResolver.DefaultConfig(), Guid.NewGuid(), score);

        Assert.Equal("household-default", resolved.EffectiveProfileId);
        foreach (var category in CoreCategories.All)
            Assert.True(ViewerProfileResolver.ShouldFilter(resolved, category, 0));
    }

    [Theory]
    [InlineData(0, "kids", ViewerProfileResolver.SourceParentalRating)]
    [InlineData(7, "kids", ViewerProfileResolver.SourceParentalRating)]
    [InlineData(10, "kids", ViewerProfileResolver.SourceParentalRating)]
    [InlineData(13, "teens", ViewerProfileResolver.SourceParentalRating)]
    [InlineData(14, "teens", ViewerProfileResolver.SourceParentalRating)]
    [InlineData(17, "household-default", ViewerProfileResolver.SourceHouseholdDefault)]
    [InlineData(null, "household-default", ViewerProfileResolver.SourceHouseholdDefault)]
    public void AutoModeMapsJellyfinParentalRatingScoreToKidsTeensOrDefault(int? score, string expectedProfileId, string expectedSource)
    {
        var config = RatingRuleOn();
        var userId = Guid.NewGuid();

        var resolved = ViewerProfileResolver.Resolve(config, userId, score);

        Assert.Equal(expectedProfileId, resolved.EffectiveProfileId);
        Assert.Equal(expectedSource, resolved.Source);
    }

    [Fact]
    public void DisablingParentalFallbackSendsAutoUsersToHouseholdDefault()
    {
        var baseCfg = RatingRuleOn();
        var config = baseCfg with
        {
            ParentalFallback = baseCfg.ParentalFallback with { Enabled = false },
        };

        var resolved = ViewerProfileResolver.Resolve(config, Guid.NewGuid(), maxParentalRatingScore: 7);

        Assert.Equal("household-default", resolved.EffectiveProfileId);
        Assert.Equal(ViewerProfileResolver.SourceHouseholdDefault, resolved.Source);
    }

    [Fact]
    public void ExplicitProfileAndCustomRulesOverrideJellyfinParentalRating()
    {
        var kidId = Guid.NewGuid();
        var teenId = Guid.NewGuid();
        var baseCfg = RatingRuleOn();
        var customRules = CoreCategories.All
            .Select(c => new ViewerProfileRule(c, Filter: c == "gore", MinimumSeverity: 1))
            .ToArray();
        var config = baseCfg with
        {
            Users = new Dictionary<string, UserProfileAssignment>(StringComparer.Ordinal)
            {
                [ViewerProfileResolver.UserKey(kidId)] = new(ViewerProfileResolver.ModeProfile, ViewerProfileResolver.AdultsId),
                [ViewerProfileResolver.UserKey(teenId)] = new(ViewerProfileResolver.ModeCustom, null, customRules),
            },
        };

        var explicitAdult = ViewerProfileResolver.Resolve(config, kidId, maxParentalRatingScore: 7);
        Assert.Equal("adults", explicitAdult.EffectiveProfileId);
        Assert.Equal(ViewerProfileResolver.SourceExplicitProfile, explicitAdult.Source);
        Assert.True(explicitAdult.IsUnfiltered);

        var explicitCustom = ViewerProfileResolver.Resolve(config, teenId, maxParentalRatingScore: 10);
        Assert.Equal("custom", explicitCustom.EffectiveProfileId);
        Assert.Equal(ViewerProfileResolver.SourceExplicitCustom, explicitCustom.Source);
        Assert.False(explicitCustom.IsUnfiltered);
        Assert.True(ViewerProfileResolver.ShouldFilter(explicitCustom, "gore", 1));
        Assert.False(ViewerProfileResolver.ShouldFilter(explicitCustom, "profanity", 3));
    }

    [Fact]
    public void CustomParentalThresholdsAndCustomProfilesAreConfigurable()
    {
        var baseCfg = RatingRuleOn();
        var familyPreset = new ViewerProfilePreset(
            "family-movie-night",
            "Family Movie Night",
            BuiltIn: false,
            Rules: CoreCategories.All.Select(c => new ViewerProfileRule(c, Filter: true, MinimumSeverity: 2)).ToArray());

        var candidate = baseCfg with
        {
            DefaultProfileId = "adults",
            ParentalFallback = new ParentalRatingFallback(true, 7, "kids", 13, "family-movie-night"),
            Profiles = [.. baseCfg.Profiles, familyPreset],
        };

        var (normalized, error) = ViewerProfileResolver.ValidateAndNormalize(candidate);
        Assert.Null(error);
        Assert.NotNull(normalized);

        Assert.Equal("kids", ViewerProfileResolver.Resolve(normalized!, Guid.NewGuid(), 7).EffectiveProfileId);
        Assert.Equal("family-movie-night", ViewerProfileResolver.Resolve(normalized!, Guid.NewGuid(), 10).EffectiveProfileId);
        Assert.Equal("family-movie-night", ViewerProfileResolver.Resolve(normalized!, Guid.NewGuid(), 13).EffectiveProfileId);
        Assert.Equal("adults", ViewerProfileResolver.Resolve(normalized!, Guid.NewGuid(), 14).EffectiveProfileId);
    }

    [Fact]
    public void ShouldFilterEnforcesSeverityBoundsAndFailSafeBehavior()
    {
        var config = RatingRuleOn();
        var kids = ViewerProfileResolver.Resolve(config, Guid.NewGuid(), 10);
        var teens = ViewerProfileResolver.Resolve(config, Guid.NewGuid(), 13);
        var adults = ViewerProfileResolver.Resolve(config with { DefaultProfileId = "adults" }, Guid.NewGuid(), null);

        // Kids: 1+ across all categories, 0 allowed.
        Assert.False(ViewerProfileResolver.ShouldFilter(kids, "profanity", 0));
        Assert.True(ViewerProfileResolver.ShouldFilter(kids, "profanity", 1));
        Assert.True(ViewerProfileResolver.ShouldFilter(kids, "gore", 3));
        // Missing severity or unknown category fails safe (filtered) for a filtered profile.
        Assert.True(ViewerProfileResolver.ShouldFilter(kids, "profanity", null));
        Assert.True(ViewerProfileResolver.ShouldFilter(kids, "future_category", 1));

        // Teens: sex_scene & nudity at 1+, others at 2+.
        Assert.False(ViewerProfileResolver.ShouldFilter(teens, "profanity", 1));
        Assert.True(ViewerProfileResolver.ShouldFilter(teens, "profanity", 2));
        Assert.True(ViewerProfileResolver.ShouldFilter(teens, "nudity", 1));
        Assert.True(ViewerProfileResolver.ShouldFilter(teens, "sex_scene", 1));

        // Adults (unfiltered): drops every Cleanyfin segment, even missing severity or unknown category.
        Assert.False(ViewerProfileResolver.ShouldFilter(adults, "gore", 3));
        Assert.False(ViewerProfileResolver.ShouldFilter(adults, "profanity", null));
        Assert.False(ViewerProfileResolver.ShouldFilter(adults, "future_category", 3));
    }

    // ---------------- store validation, persistence & fail-safe ----------------

    [Fact]
    public void StoreSavesReloadsResetsBuiltInsAndRejectsCorruptFiles()
    {
        var store = new ViewerProfileStore(() => _tempDir);
        var initial = store.LoadStrict();
        Assert.Equal(4, initial.Profiles.Count);

        var custom = new ViewerProfilePreset(
            "date-night",
            "Date Night",
            BuiltIn: false,
            Rules: CoreCategories.All.Select(c => new ViewerProfileRule(c, Filter: c == "gore", MinimumSeverity: 3)).ToArray());
        var userId = Guid.NewGuid();
        var modifiedKids = initial.Profiles.Single(p => p.Id == "kids") with
        {
            Rules = CoreCategories.All.Select(c => new ViewerProfileRule(c, Filter: true, MinimumSeverity: 3)).ToArray(),
        };
        var updated = initial with
        {
            Profiles = [.. initial.Profiles.Where(p => p.Id != "kids"), modifiedKids, custom],
            Users = new Dictionary<string, UserProfileAssignment>(StringComparer.Ordinal)
            {
                [ViewerProfileResolver.UserKey(userId)] = new(ViewerProfileResolver.ModeProfile, "date-night"),
            },
        };

        var (saved, digest, err) = store.Save(updated);
        Assert.Null(err);
        Assert.NotNull(saved);
        Assert.Equal(64, digest!.Length);

        // Fresh store instance reads persisted file cleanly.
        var reloaded = new ViewerProfileStore(() => _tempDir).TryLoadForPlayback();
        Assert.NotNull(reloaded);
        Assert.Equal(5, reloaded!.Profiles.Count);
        Assert.Equal("date-night", ViewerProfileResolver.Resolve(reloaded, userId, null).EffectiveProfileId);

        // ResetBuiltInPresets restores Kids to 1+ while keeping custom preset & user assignment.
        var reset = ViewerProfileResolver.ResetBuiltInPresets(reloaded);
        Assert.Equal(5, reset.Profiles.Count);
        Assert.Contains(reset.Profiles, p => p.Id == "date-night");
        Assert.Equal(1, reset.Profiles.Single(p => p.Id == "kids").Rules.Single(r => r.Category == "profanity").MinimumSeverity);
        Assert.Equal("date-night", ViewerProfileResolver.Resolve(reset, userId, null).EffectiveProfileId);

        // Corrupting the file makes playback fail safe (null) and strict admin load throw StoreUnreadable.
        File.WriteAllText(Path.Combine(_tempDir, ViewerProfileStore.FileName), "{not-valid-json");
        Assert.Null(new ViewerProfileStore(() => _tempDir).TryLoadForPlayback());
        Assert.Throws<StoreUnreadable>(() => new ViewerProfileStore(() => _tempDir).LoadStrict());
    }

    [Fact]
    public void ValidationRejectsDanglingReferencesAndInvalidScores()
    {
        var baseCfg = RatingRuleOn();

        Assert.Equal("InvalidParentalScore", ViewerProfileResolver.ValidateAndNormalize(baseCfg with
        {
            ParentalFallback = baseCfg.ParentalFallback with { KidsMaxScore = 15, TeensMaxScore = 10 },
        }).Error);

        Assert.Equal("UnknownDefaultProfile", ViewerProfileResolver.ValidateAndNormalize(baseCfg with
        {
            DefaultProfileId = "nonexistent",
        }).Error);

        Assert.Equal("MissingBuiltInProfile", ViewerProfileResolver.ValidateAndNormalize(baseCfg with
        {
            Profiles = baseCfg.Profiles.Where(p => p.Id != "adults").ToArray(),
        }).Error);

        Assert.Equal("UnknownAssignedProfile", ViewerProfileResolver.ValidateAndNormalize(baseCfg with
        {
            Users = new Dictionary<string, UserProfileAssignment>
            {
                [ViewerProfileResolver.UserKey(Guid.NewGuid())] = new(ViewerProfileResolver.ModeProfile, "missing"),
            },
        }).Error);
    }

    // ---------------- end-to-end provider + index + action filter ----------------

    [Fact]
    public async Task ActionFilterTailorsCleanyfinSegmentsPerViewerWhilePreservingIntroSkipper()
    {
        var itemId = Guid.NewGuid();
        var movie = new Movie { Id = itemId, Name = "Sample", RunTimeTicks = TimeSpan.FromMinutes(100).Ticks };
        var (library, libState) = FakeLibrary.Create();
        libState.Items[itemId] = movie;

        var fp = Moviehash.Fingerprint(movie.Path, itemId);
        var durationMs = movie.RunTimeTicks!.Value / TimeSpan.TicksPerMillisecond;
        var hubBody = JsonSerializer.Serialize(new
        {
            byFingerprint = new Dictionary<string, object[]>
            {
                [fp] =
                [
                    new { startMs = 60_000, endMs = 65_000, durationMs, category = "profanity", severity = 1, action = "skip" },
                    new { startMs = 120_000, endMs = 130_000, durationMs, category = "nudity", severity = 1, action = "skip" },
                    new { startMs = 240_000, endMs = 260_000, durationMs, category = "gore", severity = 3, action = "skip" },
                ],
            },
        });

        var handler = new RecordingHandler(_ => RecordingHandler.Reply(HttpStatusCode.OK, hubBody));
        var index = new CleanyfinSegmentIndex(() => _tempDir);
        var config = new PluginConfiguration { ApiBaseUrl = "https://hub.example.test", SegmentType = "Commercial" };
        var provider = new CleanyfinSegmentProvider(
            new FakeHttpClientFactory(handler),
            library,
            NullLogger<CleanyfinSegmentProvider>.Instance,
            () => config,
            segmentIndex: index);

        var emitted = await provider.GetMediaSegments(
            new MediaSegmentGenerationRequest { ItemId = itemId, ExistingSegments = [] },
            CancellationToken.None);
        Assert.Equal(3, emitted.Count);

        // Simulate Jellyfin DB containing Intro Skipper's Intro + Cleanyfin's 3 Commercial skips.
        var introSeg = new MediaSegmentDto
        {
            Id = Guid.NewGuid(),
            ItemId = itemId,
            Type = MediaSegmentType.Intro,
            StartTicks = 10_000L * TimeSpan.TicksPerMillisecond,
            EndTicks = 40_000L * TimeSpan.TicksPerMillisecond,
        };
        var allJellyfinSegments = new List<MediaSegmentDto> { introSeg };
        allJellyfinSegments.AddRange(emitted);

        var kid = Results.NewUser("Kid");
        kid.MaxParentalRatingScore = 10; // PG -> auto Kids
        var teen = Results.NewUser("Teen");
        teen.MaxParentalRatingScore = 13; // PG-13 -> auto Teens
        var adult = Results.NewUser("Adult");

        var profileStore = new ViewerProfileStore(() => _tempDir);
        var cfg = RatingRuleOn();
        cfg = cfg with
        {
            Users = new Dictionary<string, UserProfileAssignment>
            {
                [ViewerProfileResolver.UserKey(adult.Id)] = new(ViewerProfileResolver.ModeProfile, ViewerProfileResolver.AdultsId),
            },
        };
        Assert.Null(profileStore.Save(cfg).Error);

        // Kid gets Intro + all 3 Cleanyfin skips (profanity 1, nudity 1, gore 3).
        var (kidResult, kidCtx) = await RunActionFilterAsync(itemId, allJellyfinSegments, FakeAuth.Person(kid), profileStore, index, library, config);
        Assert.Equal(4, kidResult.Items.Count);
        Assert.Equal(4, kidResult.TotalRecordCount);
        Assert.Equal("private, no-store", kidCtx.Response.Headers.CacheControl.ToString());

        // Teen gets Intro + nudity(1) + gore(3), while mild profanity(1) is removed.
        var (teenResult, _) = await RunActionFilterAsync(itemId, allJellyfinSegments, FakeAuth.Person(teen), profileStore, index, library, config);
        Assert.Equal(3, teenResult.Items.Count);
        Assert.Contains(teenResult.Items, s => s.Type == MediaSegmentType.Intro);
        Assert.DoesNotContain(teenResult.Items, s => s.StartTicks == 60_000L * TimeSpan.TicksPerMillisecond);
        Assert.Contains(teenResult.Items, s => s.StartTicks == 120_000L * TimeSpan.TicksPerMillisecond);
        Assert.Contains(teenResult.Items, s => s.StartTicks == 240_000L * TimeSpan.TicksPerMillisecond);

        // Adult gets ONLY Intro Skipper's Intro; all 3 Cleanyfin skips are removed.
        var (adultResult, _) = await RunActionFilterAsync(itemId, allJellyfinSegments, FakeAuth.Person(adult), profileStore, index, library, config);
        var onlySeg = Assert.Single(adultResult.Items);
        Assert.Equal(MediaSegmentType.Intro, onlySeg.Type);
        Assert.Equal(1, adultResult.TotalRecordCount);

        // API key receives unmodified segments (not a person).
        var (apiKeyResult, _) = await RunActionFilterAsync(itemId, allJellyfinSegments, FakeAuth.ApiKey(), profileStore, index, library, config);
        Assert.Equal(4, apiKeyResult.Items.Count);

        // CleanupExtractedData removes persisted index file cleanly.
        await provider.CleanupExtractedData(itemId, CancellationToken.None);
        Assert.False(File.Exists(Path.Combine(_tempDir, CleanyfinSegmentIndex.DirectoryName, itemId.ToString("N") + ".json")));
    }

    [Fact]
    public async Task HouseholdSnapshotWorksImmediatelyWithoutPreExistingSegmentIndex()
    {
        var shelfRoot = Path.Combine(_tempDir, "shelf");
        var markingRoot = Path.Combine(_tempDir, "marking");
        Directory.CreateDirectory(Path.Combine(shelfRoot, "snapshots"));
        Directory.CreateDirectory(markingRoot);

        var itemId = Guid.NewGuid();
        var itemHex = itemId.ToString("N");
        var movieFile = Path.Combine(_tempDir, "movie.mkv");
        File.WriteAllBytes(movieFile, new byte[128]);
        var movie = new Movie { Id = itemId, Name = "Local", Path = movieFile, RunTimeTicks = TimeSpan.FromMinutes(60).Ticks };
        var (library, libState) = FakeLibrary.Create();
        libState.Items[itemId] = movie;

        var adminRef = "jf:user:" + Guid.NewGuid().ToString("N");
        var gov = new Governance("gov:1", [new Member(adminRef, [Roles.Admin, Roles.Reviewer])], [], new ApprovalSettings(true, 365));
        var store = new PluginMarkingStore(markingRoot);
        var svc = new MarkingService(store, gov, Taxonomy.Empty, TimeProvider.System);
        var binding = new SourceBinding("srv:1", itemHex, itemHex, new string('a', 64), 128, "tl:1", $"bind:{itemHex}:1", 3_600_000, "source-presentation-zero",
            [new TrackClock(0, "video", 1, 1000, 0, 0), new TrackClock(1, "audio", 1, 1000, 0, 0)]);

        var m1 = svc.ProposeFromSubtitle("m:1", binding.BindingRev, new MarkEdit(30_000, 35_000, "profanity", null, 1, "skip"), adminRef);
        Assert.True(m1.Accepted);
        Assert.True(svc.Accept(m1.Value!.Ref, m1.Value.Rev, adminRef).Accepted);
        var m2 = svc.ProposeFromSubtitle("m:2", binding.BindingRev, new MarkEdit(90_000, 98_000, "gore", null, 3, "skip"), adminRef);
        Assert.True(m2.Accepted);
        Assert.True(svc.Accept(m2.Value!.Ref, m2.Value.Rev, adminRef).Accepted);
        var snapTarget = new FileSnapshotTarget(Path.Combine(shelfRoot, "snapshots", itemHex + ".json"));
        Assert.True(svc.Publish(binding, adminRef, "snap:1", target: snapTarget).Accepted);

        var household = new HouseholdSnapshots(() => shelfRoot, () => markingRoot, TimeProvider.System);
        // Note: segment-index directory does NOT exist (pre-upgrade scenario).
        var index = new CleanyfinSegmentIndex(() => markingRoot, household);
        var profileStore = new ViewerProfileStore(() => markingRoot);
        Assert.Null(profileStore.Save(RatingRuleOn()).Error);

        var teen = Results.NewUser("Teen");
        teen.MaxParentalRatingScore = 13;

        var dbSegments = new List<MediaSegmentDto>
        {
            new() { Id = Guid.NewGuid(), ItemId = itemId, Type = MediaSegmentType.Commercial, StartTicks = 30_000L * TimeSpan.TicksPerMillisecond, EndTicks = 35_000L * TimeSpan.TicksPerMillisecond },
            new() { Id = Guid.NewGuid(), ItemId = itemId, Type = MediaSegmentType.Commercial, StartTicks = 90_000L * TimeSpan.TicksPerMillisecond, EndTicks = 98_000L * TimeSpan.TicksPerMillisecond },
        };

        var (teenResult, _) = await RunActionFilterAsync(itemId, dbSegments, FakeAuth.Person(teen), profileStore, index, library, new PluginConfiguration());
        var kept = Assert.Single(teenResult.Items);
        Assert.Equal(90_000L * TimeSpan.TicksPerMillisecond, kept.StartTicks);
    }

    [Fact]
    public async Task CorruptProfilesFileFailsSafeByKeepingAllSegments()
    {
        var itemId = Guid.NewGuid();
        var index = new CleanyfinSegmentIndex(() => _tempDir);
        index.Save(itemId, [new ClassifiedSegment(10_000, 20_000, MediaSegmentType.Commercial, "profanity", 1, "hub")]);

        File.WriteAllText(Path.Combine(_tempDir, ViewerProfileStore.FileName), "corrupt");
        var profileStore = new ViewerProfileStore(() => _tempDir);
        var adult = Results.NewUser("Adult");
        var (library, _) = FakeLibrary.Create();

        var dbSegments = new List<MediaSegmentDto>
        {
            new() { Id = Guid.NewGuid(), ItemId = itemId, Type = MediaSegmentType.Commercial, StartTicks = 10_000, EndTicks = 20_000 },
        };

        var (result, _) = await RunActionFilterAsync(itemId, dbSegments, FakeAuth.Person(adult), profileStore, index, library, new PluginConfiguration());
        Assert.Single(result.Items);
    }

    [Fact]
    public void MultiCategorySameSpanKeepsSkipIfAnyCategoryMatchesProfile()
    {
        var cfg = RatingRuleOn();
        var teens = ViewerProfileResolver.Resolve(cfg, Guid.NewGuid(), 13);
        var seg = new MediaSegmentDto { ItemId = Guid.NewGuid(), Type = MediaSegmentType.Commercial, StartTicks = 1000, EndTicks = 5000 };
        var classified = new ClassifiedSegment[]
        {
            new(1000, 5000, MediaSegmentType.Commercial, "profanity", 1, "household"), // below Teen threshold (2)
            new(1000, 5000, MediaSegmentType.Commercial, "gore", 3, "household"),      // meets Teen threshold (2)
        };

        var filtered = MediaSegmentsActionFilter.FilterSegments([seg], classified, teens);
        Assert.Single(filtered);
    }

    // ---------------- Profiles HTTP API trust boundaries ----------------

    [Fact]
    public async Task ProfilesApiEnforcesPersonAuthAdminOnlyWritesAndZeroUserLeakage()
    {
        var store = new ViewerProfileStore(() => _tempDir);
        Assert.Null(store.Save(RatingRuleOn()).Error);
        var adminUser = Results.NewUser("Parent");
        var kidUser = Results.NewUser("Kid");
        kidUser.MaxParentalRatingScore = 10;

        IReadOnlyList<MarkingController.ProfileUserInfo> allUsers =
        [
            new(adminUser.Id, adminUser.Username, true, null),
            new(kidUser.Id, kidUser.Username, false, 10),
        ];

        // 1. API key is refused with 403 NotAPerson.
        var apiKeyCtrl = NewProfileController(FakeAuth.ApiKey(), store, _ => (true, allUsers));
        var apiKeyRes = await Results.Run(await apiKeyCtrl.GetProfilesState(), apiKeyCtrl.HttpContext);
        Assert.Equal(403, apiKeyRes.Status);
        Assert.Equal("NotAPerson", apiKeyRes.Headers["X-Cleanyfin-Refusal"].ToString());

        // 2. Non-admin viewer sees only their own profile (never other family accounts or editable config).
        var viewerCtrl = NewProfileController(FakeAuth.Person(kidUser), store, id => (false, [new(id, "Kid", false, 10)]));
        var viewerState = await Results.Run(await viewerCtrl.GetProfilesState(), viewerCtrl.HttpContext);
        Assert.Equal(200, viewerState.Status);
        using (var doc = JsonDocument.Parse(viewerState.Body))
        {
            Assert.False(doc.RootElement.GetProperty("isAdmin").GetBoolean());
            Assert.Equal("kids", doc.RootElement.GetProperty("me").GetProperty("effective").GetProperty("profileId").GetString());
            Assert.False(doc.RootElement.TryGetProperty("users", out _));
            Assert.False(doc.RootElement.TryGetProperty("config", out _));
        }

        // Non-admin write attempts are refused with 403 NotPermitted.
        var validBody = ViewerProfileResolver.Serialize(RatingRuleOn());
        var viewerPutCtrl = NewProfileController(FakeAuth.Person(kidUser), store, id => (false, [new(id, "Kid", false, 10)]), validBody);
        var viewerPutRes = await Results.Run(await viewerPutCtrl.PutProfilesConfig(), viewerPutCtrl.HttpContext);
        Assert.Equal(403, viewerPutRes.Status);

        var viewerResetCtrl = NewProfileController(FakeAuth.Person(kidUser), store, id => (false, [new(id, "Kid", false, 10)]));
        var viewerResetRes = await Results.Run(await viewerResetCtrl.ResetProfilePresets(), viewerResetCtrl.HttpContext);
        Assert.Equal(403, viewerResetRes.Status);

        // 3. Admin gets full state, saves updated config, and persists across reloads.
        var adminCtrl = NewProfileController(FakeAuth.Person(adminUser), store, _ => (true, allUsers));
        var adminState = await Results.Run(await adminCtrl.GetProfilesState(), adminCtrl.HttpContext);
        Assert.Equal(200, adminState.Status);
        using (var doc = JsonDocument.Parse(adminState.Body))
        {
            Assert.True(doc.RootElement.GetProperty("isAdmin").GetBoolean());
            Assert.Equal(2, doc.RootElement.GetProperty("users").GetArrayLength());
        }

        var nextCfg = RatingRuleOn() with
        {
            Users = new Dictionary<string, UserProfileAssignment>
            {
                [ViewerProfileResolver.UserKey(adminUser.Id)] = new(ViewerProfileResolver.ModeProfile, ViewerProfileResolver.AdultsId),
            },
        };
        var adminPutCtrl = NewProfileController(FakeAuth.Person(adminUser), store, _ => (true, allUsers), ViewerProfileResolver.Serialize(nextCfg));
        var adminPutRes = await Results.Run(await adminPutCtrl.PutProfilesConfig(), adminPutCtrl.HttpContext);
        Assert.Equal(200, adminPutRes.Status);
        using (var doc = JsonDocument.Parse(adminPutRes.Body))
        {
            Assert.Equal("adults", doc.RootElement.GetProperty("me").GetProperty("effective").GetProperty("profileId").GetString());
            Assert.True(doc.RootElement.GetProperty("me").GetProperty("effective").GetProperty("isUnfiltered").GetBoolean());
        }

        // Invalid config returns 422.
        var badCfg = nextCfg with { DefaultProfileId = "does-not-exist" };
        var badPutCtrl = NewProfileController(FakeAuth.Person(adminUser), store, _ => (true, allUsers), ViewerProfileResolver.Serialize(badCfg));
        var badPutRes = await Results.Run(await badPutCtrl.PutProfilesConfig(), badPutCtrl.HttpContext);
        Assert.Equal(422, badPutRes.Status);
    }

    [Fact]
    public async Task CancelledSegmentRefreshPreservesExistingSegmentIndex()
    {
        var itemId = Guid.NewGuid();
        var movie = new Movie { Id = itemId, Name = "CancelTest", RunTimeTicks = TimeSpan.FromMinutes(100).Ticks };
        var (library, libState) = FakeLibrary.Create();
        libState.Items[itemId] = movie;

        var index = new CleanyfinSegmentIndex(() => _tempDir);
        var original = new ClassifiedSegment(60_000L * TimeSpan.TicksPerMillisecond, 70_000L * TimeSpan.TicksPerMillisecond, MediaSegmentType.Commercial, "gore", 3, "hub");
        index.Save(itemId, [original]);

        var handler = new RecordingHandler(_ => throw new InvalidOperationException("should not reach hub when cancelled"));
        var config = new PluginConfiguration { ApiBaseUrl = "https://hub.example.test", SegmentType = "Commercial" };
        var provider = new CleanyfinSegmentProvider(
            new FakeHttpClientFactory(handler),
            library,
            NullLogger<CleanyfinSegmentProvider>.Instance,
            () => config,
            segmentIndex: index);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetMediaSegments(
            new MediaSegmentGenerationRequest { ItemId = itemId, ExistingSegments = [] },
            cts.Token));

        var preserved = index.GetForItem(itemId, movie, config);
        Assert.NotNull(preserved);
        var entry = Assert.Single(preserved!);
        Assert.Equal("gore", entry.Category);
    }

    [Fact]
    public async Task ProfilesApiEnforcesOptimisticConcurrencyAndAuditBeforeCommit()
    {
        var store = new ViewerProfileStore(() => _tempDir);
        var adminUser = Results.NewUser("Parent");
        IReadOnlyList<MarkingController.ProfileUserInfo> allUsers = [new(adminUser.Id, adminUser.Username, true, null)];

        // Initial state returns revision = "default".
        var getCtrl = NewProfileController(FakeAuth.Person(adminUser), store, _ => (true, allUsers));
        var getRes = await Results.Run(await getCtrl.GetProfilesState(), getCtrl.HttpContext);
        Assert.Equal(200, getRes.Status);
        string rev0;
        using (var doc = JsonDocument.Parse(getRes.Body))
        {
            rev0 = doc.RootElement.GetProperty("revision").GetString()!;
            Assert.Equal(ViewerProfileStore.DefaultRevision, rev0);
        }

        // 1. Audit failure aborts BEFORE commit: live config stays untouched and no .tmp files remain.
        var cfgA = RatingRuleOn() with { DefaultProfileId = "adults" };
        var failingAuditCtrl = NewProfileController(
            FakeAuth.Person(adminUser),
            store,
            _ => (true, allUsers),
            ViewerProfileResolver.Serialize(cfgA),
            expectedRev: rev0,
            auditOverride: (_, _, _, _, _) => throw new IOException("disk full"));
        var failRes = await Results.Run(await failingAuditCtrl.PutProfilesConfig(), failingAuditCtrl.HttpContext);
        Assert.Equal(503, failRes.Status);
        Assert.Equal("household-default", store.LoadStrict().DefaultProfileId);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));

        // 2. Successful audited save advances revision.
        var auditedDigests = new List<string>();
        var saveCtrl = NewProfileController(
            FakeAuth.Person(adminUser),
            store,
            _ => (true, allUsers),
            ViewerProfileResolver.Serialize(cfgA),
            expectedRev: rev0,
            auditOverride: (_, _, type, subject, digest) =>
            {
                Assert.Equal(AuditTypes.GovernanceChange, type);
                Assert.Equal("viewer-profiles-v1", subject);
                auditedDigests.Add(digest);
            });
        var saveRes = await Results.Run(await saveCtrl.PutProfilesConfig(), saveCtrl.HttpContext);
        Assert.Equal(200, saveRes.Status);
        string rev1;
        using (var doc = JsonDocument.Parse(saveRes.Body))
        {
            rev1 = doc.RootElement.GetProperty("revision").GetString()!;
        }
        Assert.Single(auditedDigests);
        Assert.Equal(auditedDigests[0], rev1);

        // 3. Stale browser tab sending rev0 gets 409 StaleRevision on both PUT and POST reset-presets.
        var stalePut = NewProfileController(
            FakeAuth.Person(adminUser),
            store,
            _ => (true, allUsers),
            ViewerProfileResolver.Serialize(RatingRuleOn()),
            expectedRev: rev0);
        var stalePutRes = await Results.Run(await stalePut.PutProfilesConfig(), stalePut.HttpContext);
        Assert.Equal(409, stalePutRes.Status);
        Assert.Equal("StaleRevision", stalePutRes.Headers["X-Cleanyfin-Refusal"].ToString());
        Assert.Equal("adults", store.LoadStrict().DefaultProfileId);

        var staleReset = NewProfileController(FakeAuth.Person(adminUser), store, _ => (true, allUsers), expectedRev: rev0);
        var staleResetRes = await Results.Run(await staleReset.ResetProfilePresets(), staleReset.HttpContext);
        Assert.Equal(409, staleResetRes.Status);
        Assert.Equal("StaleRevision", staleResetRes.Headers["X-Cleanyfin-Refusal"].ToString());

        // 4. Current revision rev1 succeeds on reset-presets.
        var okReset = NewProfileController(FakeAuth.Person(adminUser), store, _ => (true, allUsers), expectedRev: rev1);
        var okResetRes = await Results.Run(await okReset.ResetProfilePresets(), okReset.HttpContext);
        Assert.Equal(200, okResetRes.Status);
    }

    [Fact]
    public void MaxFiveHundredCustomUsersFitWithinStoreSizeLimit()
    {
        var store = new ViewerProfileStore(() => _tempDir);
        var users = new Dictionary<string, UserProfileAssignment>(StringComparer.Ordinal);
        var customRules = CoreCategories.All.Select(c => new ViewerProfileRule(c, Filter: true, MinimumSeverity: 2)).ToArray();
        for (int i = 0; i < ViewerProfileResolver.MaxUsers; i++)
        {
            users[Guid.NewGuid().ToString("N")] = new UserProfileAssignment(ViewerProfileResolver.ModeCustom, null, customRules);
        }

        var cfg = RatingRuleOn() with { Users = users };
        var (saved, _, err) = store.Save(cfg);
        Assert.Null(err);
        Assert.NotNull(saved);
        Assert.Equal(ViewerProfileResolver.MaxUsers, saved!.Users.Count);
        Assert.Equal(ViewerProfileResolver.MaxUsers, new ViewerProfileStore(() => _tempDir).LoadStrict().Users.Count);
    }

    // ---------------- live per-viewer Web profanity muting ----------------

    [Fact]
    public async Task ProviderIndexesHubAndHouseholdMutesWithoutEmittingNativeSkipsAndServesPerViewerMutes()
    {
        var itemId = Guid.NewGuid();
        var movie = new Movie { Id = itemId, Name = "MuteTest", RunTimeTicks = TimeSpan.FromMinutes(100).Ticks };
        var (library, libState) = FakeLibrary.Create();
        libState.Items[itemId] = movie;

        var fp = Moviehash.Fingerprint(movie.Path, itemId);
        var durationMs = movie.RunTimeTicks!.Value / TimeSpan.TicksPerMillisecond;
        var hubBody = JsonSerializer.Serialize(new
        {
            byFingerprint = new Dictionary<string, object[]>
            {
                [fp] =
                [
                    new { startMs = 30_000, endMs = 40_000, durationMs, category = "gore", severity = 3, action = "skip" },
                    new { startMs = 60_000, endMs = 61_000, durationMs, category = "profanity", severity = 1, action = "mute" },
                    new { startMs = 60_800, endMs = 62_000, durationMs, category = "profanity", severity = 1, action = "mute" },
                    new { startMs = 120_000, endMs = 121_500, durationMs, category = "profanity", severity = 2, action = "mute" },
                    new { startMs = 180_000, endMs = 181_000, durationMs, category = "profanity", severity = 3, action = "mute" },
                ],
            },
        });

        var handler = new RecordingHandler(_ => RecordingHandler.Reply(HttpStatusCode.OK, hubBody));
        var index = new CleanyfinSegmentIndex(() => _tempDir);
        var config = new PluginConfiguration { ApiBaseUrl = "https://hub.example.test", SegmentType = "Commercial" };
        var provider = new CleanyfinSegmentProvider(
            new FakeHttpClientFactory(handler),
            library,
            NullLogger<CleanyfinSegmentProvider>.Instance,
            () => config,
            segmentIndex: index);

        var emitted = await provider.GetMediaSegments(
            new MediaSegmentGenerationRequest { ItemId = itemId, ExistingSegments = [] },
            CancellationToken.None);

        // Native Jellyfin segments contain ONLY the single skip, never any mute spans.
        var onlySkip = Assert.Single(emitted);
        Assert.Equal(30_000L * TimeSpan.TicksPerMillisecond, onlySkip.StartTicks);

        // MediaSegmentsActionFilter ignores mute entries in the index even if another provider shares exact ticks.
        var foreignSegAtMuteTicks = new MediaSegmentDto
        {
            ItemId = itemId,
            Type = MediaSegmentType.Commercial,
            StartTicks = 120_000L * TimeSpan.TicksPerMillisecond,
            EndTicks = 121_500L * TimeSpan.TicksPerMillisecond,
        };
        var adultProfile = ViewerProfileResolver.Resolve(RatingRuleOn() with { DefaultProfileId = "adults" }, Guid.NewGuid(), null);
        var classified = index.GetForItem(itemId, movie, config)!;
        Assert.Single(MediaSegmentsActionFilter.FilterSegments([foreignSegAtMuteTicks], classified, adultProfile));

        var profileStore = new ViewerProfileStore(() => _tempDir);
        var kid = Results.NewUser("Kid");
        kid.MaxParentalRatingScore = 10;
        var teen = Results.NewUser("Teen");
        teen.MaxParentalRatingScore = 13;
        var adult = Results.NewUser("Adult");
        var cfg = RatingRuleOn() with
        {
            Users = new Dictionary<string, UserProfileAssignment>
            {
                [ViewerProfileResolver.UserKey(adult.Id)] = new(ViewerProfileResolver.ModeProfile, ViewerProfileResolver.AdultsId),
            },
        };
        Assert.Null(profileStore.Save(cfg).Error);

        // 1. API key is refused with 403 NotAPerson.
        var apiKeyCtrl = NewMutesController(FakeAuth.ApiKey(), profileStore, index, (_, _) => (movie, null), config);
        var apiKeyRes = await Results.Run(await apiKeyCtrl.GetItemMutes(itemId.ToString("N")), apiKeyCtrl.HttpContext);
        Assert.Equal(403, apiKeyRes.Status);

        // 2. Invisible item is refused with 404 UnknownItem.
        var hiddenCtrl = NewMutesController(FakeAuth.Person(kid), profileStore, index, (_, _) => (null, 10), config);
        var hiddenRes = await Results.Run(await hiddenCtrl.GetItemMutes(itemId.ToString("N")), hiddenCtrl.HttpContext);
        Assert.Equal(404, hiddenRes.Status);

        // 3. Kid gets all profanity mutes (1+), with overlapping [60000,61000]+[60800,62000] merged to [60000,62000].
        var kidCtrl = NewMutesController(FakeAuth.Person(kid), profileStore, index, (_, _) => (movie, 10), config);
        var kidRes = await Results.Run(await kidCtrl.GetItemMutes(itemId.ToString("N")), kidCtrl.HttpContext);
        Assert.Equal(200, kidRes.Status);
        Assert.Equal("private, no-store", kidRes.Headers.CacheControl.ToString());
        using (var doc = JsonDocument.Parse(kidRes.Body))
        {
            Assert.False(doc.RootElement.GetProperty("isUnfiltered").GetBoolean());
            var mutes = doc.RootElement.GetProperty("mutes");
            Assert.Equal(3, mutes.GetArrayLength());
            Assert.Equal(60_000, mutes[0].GetProperty("startMs").GetInt64());
            Assert.Equal(62_000, mutes[0].GetProperty("endMs").GetInt64());
            Assert.Equal(120_000, mutes[1].GetProperty("startMs").GetInt64());
            Assert.Equal(180_000, mutes[2].GetProperty("startMs").GetInt64());
        }

        // 4. Teen gets strong+ profanity mutes (2+), dropping mild (1) [60000,62000].
        var teenCtrl = NewMutesController(FakeAuth.Person(teen), profileStore, index, (_, _) => (movie, 13), config);
        var teenRes = await Results.Run(await teenCtrl.GetItemMutes(itemId.ToString("N")), teenCtrl.HttpContext);
        Assert.Equal(200, teenRes.Status);
        using (var doc = JsonDocument.Parse(teenRes.Body))
        {
            var mutes = doc.RootElement.GetProperty("mutes");
            Assert.Equal(2, mutes.GetArrayLength());
            Assert.Equal(120_000, mutes[0].GetProperty("startMs").GetInt64());
            Assert.Equal(180_000, mutes[1].GetProperty("startMs").GetInt64());
        }

        // 5. Adult gets empty mute list and isUnfiltered = true.
        var adultCtrl = NewMutesController(FakeAuth.Person(adult), profileStore, index, (_, _) => (movie, null), config);
        var adultRes = await Results.Run(await adultCtrl.GetItemMutes(itemId.ToString("N")), adultCtrl.HttpContext);
        Assert.Equal(200, adultRes.Status);
        using (var doc = JsonDocument.Parse(adultRes.Body))
        {
            Assert.True(doc.RootElement.GetProperty("isUnfiltered").GetBoolean());
            Assert.Equal(0, doc.RootElement.GetProperty("mutes").GetArrayLength());
        }

        // 5b. An administrator's TV gets the watcher's spans, not the administrator's own; nobody else may ask.
        MarkingController ForViewer(bool admin) => NewMutesController(FakeAuth.Person(adult), profileStore, index,
            (who, _) => (movie, who == kid.Id ? 10 : null), config, admin);
        var tvCtrl = ForViewer(admin: true);
        var tvRes = await Results.Run(await tvCtrl.GetItemMutes(itemId.ToString("N"), kid.Id.ToString("N")), tvCtrl.HttpContext);
        Assert.Equal(200, tvRes.Status);
        using (var doc = JsonDocument.Parse(tvRes.Body))
            Assert.Equal(3, doc.RootElement.GetProperty("mutes").GetArrayLength());
        var nosyCtrl = ForViewer(admin: false);
        var nosyRes = await Results.Run(await nosyCtrl.GetItemMutes(itemId.ToString("N"), kid.Id.ToString("N")), nosyCtrl.HttpContext);
        Assert.Equal(403, nosyRes.Status);
        var selfCtrl = ForViewer(admin: false);
        Assert.Equal(200, (await Results.Run(await selfCtrl.GetItemMutes(itemId.ToString("N"), adult.Id.ToString("N")), selfCtrl.HttpContext)).Status);

        // 6. Corrupt profiles file fails safe by returning all mute spans.
        File.WriteAllText(Path.Combine(_tempDir, ViewerProfileStore.FileName), "{corrupt");
        var corruptCtrl = NewMutesController(FakeAuth.Person(adult), new ViewerProfileStore(() => _tempDir), index, (_, _) => (movie, null), config);
        var corruptRes = await Results.Run(await corruptCtrl.GetItemMutes(itemId.ToString("N")), corruptCtrl.HttpContext);
        Assert.Equal(200, corruptRes.Status);
        using (var doc = JsonDocument.Parse(corruptRes.Body))
        {
            Assert.Equal(3, doc.RootElement.GetProperty("mutes").GetArrayLength());
        }
    }

    [Fact]
    public async Task HouseholdPublishedMuteMarksWorkImmediatelyWithoutSegmentIndex()
    {
        var shelfRoot = Path.Combine(_tempDir, "shelf-mute");
        var markingRoot = Path.Combine(_tempDir, "marking-mute");
        Directory.CreateDirectory(Path.Combine(shelfRoot, "snapshots"));
        Directory.CreateDirectory(markingRoot);

        var itemId = Guid.NewGuid();
        var itemHex = itemId.ToString("N");
        var movieFile = Path.Combine(_tempDir, "movie-mute.mkv");
        File.WriteAllBytes(movieFile, new byte[128]);
        var movie = new Movie { Id = itemId, Name = "LocalMute", Path = movieFile, RunTimeTicks = TimeSpan.FromMinutes(60).Ticks };

        var adminRef = "jf:user:" + Guid.NewGuid().ToString("N");
        var gov = new Governance("gov:1", [new Member(adminRef, [Roles.Admin, Roles.Reviewer])], [], new ApprovalSettings(true, 365));
        var store = new PluginMarkingStore(markingRoot);
        var svc = new MarkingService(store, gov, Taxonomy.Empty, TimeProvider.System);
        var binding = new SourceBinding("srv:1", itemHex, itemHex, new string('a', 64), 128, "tl:1", $"bind:{itemHex}:1", 3_600_000, "source-presentation-zero",
            [new TrackClock(0, "video", 1, 1000, 0, 0), new TrackClock(1, "audio", 1, 1000, 0, 0)]);

        var m1 = svc.ProposeFromSubtitle("m:mute1", binding.BindingRev, new MarkEdit(45_000, 45_900, "profanity", null, 2, "mute"), adminRef);
        Assert.True(m1.Accepted);
        Assert.True(svc.Accept(m1.Value!.Ref, m1.Value.Rev, adminRef).Accepted);
        var snapTarget = new FileSnapshotTarget(Path.Combine(shelfRoot, "snapshots", itemHex + ".json"));
        Assert.True(svc.Publish(binding, adminRef, "snap:mute1", target: snapTarget).Accepted);

        var household = new HouseholdSnapshots(() => shelfRoot, () => markingRoot, TimeProvider.System);
        var index = new CleanyfinSegmentIndex(() => markingRoot, household);
        var profileStore = new ViewerProfileStore(() => markingRoot);

        var teen = Results.NewUser("Teen");
        var ctrl = NewMutesController(FakeAuth.Person(teen), profileStore, index, (_, _) => (movie, 13), new PluginConfiguration());
        var res = await Results.Run(await ctrl.GetItemMutes(itemHex), ctrl.HttpContext);
        Assert.Equal(200, res.Status);
        using var doc = JsonDocument.Parse(res.Body);
        var mutes = doc.RootElement.GetProperty("mutes");
        Assert.Equal(1, mutes.GetArrayLength());
        Assert.Equal(45_000, mutes[0].GetProperty("startMs").GetInt64());
        Assert.Equal(45_900, mutes[0].GetProperty("endMs").GetInt64());
    }

    [Fact]
    public async Task LegacyV1SegmentIndexMergesHouseholdMuteMarksOnUpgradeAndAcceptsMixedCaseHubMute()
    {
        var shelfRoot = Path.Combine(_tempDir, "shelf-v1");
        var markingRoot = Path.Combine(_tempDir, "marking-v1");
        Directory.CreateDirectory(Path.Combine(shelfRoot, "snapshots"));
        Directory.CreateDirectory(Path.Combine(markingRoot, CleanyfinSegmentIndex.DirectoryName));

        var itemId = Guid.NewGuid();
        var itemHex = itemId.ToString("N");
        var movieFile = Path.Combine(_tempDir, "movie-v1.mkv");
        File.WriteAllBytes(movieFile, new byte[128]);
        var movie = new Movie { Id = itemId, Name = "UpgradeMute", Path = movieFile, RunTimeTicks = TimeSpan.FromMinutes(60).Ticks };

        var adminRef = "jf:user:" + Guid.NewGuid().ToString("N");
        var gov = new Governance("gov:1", [new Member(adminRef, [Roles.Admin, Roles.Reviewer])], [], new ApprovalSettings(true, 365));
        var store = new PluginMarkingStore(markingRoot);
        var svc = new MarkingService(store, gov, Taxonomy.Empty, TimeProvider.System);
        var binding = new SourceBinding("srv:1", itemHex, itemHex, new string('a', 64), 128, "tl:1", $"bind:{itemHex}:1", 3_600_000, "source-presentation-zero",
            [new TrackClock(0, "video", 1, 1000, 0, 0), new TrackClock(1, "audio", 1, 1000, 0, 0)]);

        var m1 = svc.ProposeFromSubtitle("m:v1mute", binding.BindingRev, new MarkEdit(55_000, 56_000, "profanity", null, 2, "mute"), adminRef);
        Assert.True(m1.Accepted);
        Assert.True(svc.Accept(m1.Value!.Ref, m1.Value.Rev, adminRef).Accepted);
        Assert.True(svc.Publish(binding, adminRef, "snap:v1", target: new FileSnapshotTarget(Path.Combine(shelfRoot, "snapshots", itemHex + ".json"))).Accepted);

        // Simulate a pre-upgrade v1 segment-index file containing only skips (no mutes).
        var v1Json = "{\"version\":1,\"segments\":[{\"startTicks\":100000000,\"endTicks\":150000000,\"type\":\"Commercial\",\"category\":\"gore\",\"severity\":3,\"source\":\"hub\"}]}";
        File.WriteAllText(Path.Combine(markingRoot, CleanyfinSegmentIndex.DirectoryName, itemHex + ".json"), v1Json);

        var household = new HouseholdSnapshots(() => shelfRoot, () => markingRoot, TimeProvider.System);
        var index = new CleanyfinSegmentIndex(() => markingRoot, household);
        var profileStore = new ViewerProfileStore(() => markingRoot);

        var teen = Results.NewUser("Teen");
        var ctrl = NewMutesController(FakeAuth.Person(teen), profileStore, index, (_, _) => (movie, 13), new PluginConfiguration());
        var res = await Results.Run(await ctrl.GetItemMutes(itemHex), ctrl.HttpContext);
        Assert.Equal(200, res.Status);
        using (var doc = JsonDocument.Parse(res.Body))
        {
            var mutes = doc.RootElement.GetProperty("mutes");
            Assert.Equal(1, mutes.GetArrayLength());
            Assert.Equal(55_000, mutes[0].GetProperty("startMs").GetInt64());
        }

        // Verify case-insensitive Hub "Mute" action is accepted when curator-endorsed.
        var mixedCaseAccepted = CleanyfinSegmentProvider.AcceptClassified(
            itemId,
            [new CleanyfinSegmentProvider.ApiSegment { StartMs = 10_000, EndMs = 11_000, DurationMs = 3_600_000, Category = "profanity", Severity = 2, Action = "Mute" }],
            movie.RunTimeTicks,
            categories: null,
            actions: CleanyfinSegmentProvider.LocalMuteActions,
            classifiedAction: CleanyfinSegmentProvider.MuteAction);
        Assert.Single(mixedCaseAccepted);
    }

    [Fact]
    public async Task TvPlaybackClockIgnoresAutomatedTicksAndTvClockEndpointEnforcesDeviceAndAuth()
    {
        var t0 = new DateTimeOffset(2026, 12, 24, 14, 0, 0, 250, TimeSpan.Zero);
        var fakeClock = new MutableTimeProvider(t0);
        using var tvClock = new TvPlaybackClock(sessions: null, fakeClock);

        var userId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        // Non-automated client progress report at 10,000 ms is recorded.
        tvClock.RecordProgress("sess-1", userId, "Living Room TV", itemId, "Sample Movie",
            positionTicks: 10_000L * TimeSpan.TicksPerMillisecond, paused: false, isAutomated: false, runTimeTicks: 3_600_000L * TimeSpan.TicksPerMillisecond);
        // Automated +1s Jellyfin timer tick 1s later MUST be ignored so position + elapsed is never double-counted.
        fakeClock.Advance(TimeSpan.FromMilliseconds(1_000));
        tvClock.RecordProgress("sess-1", userId, "Living Room TV", itemId, "Sample Movie",
            positionTicks: 11_000L * TimeSpan.TicksPerMillisecond, paused: false, isAutomated: true, runTimeTicks: 3_600_000L * TimeSpan.TicksPerMillisecond);

        var latest = tvClock.TryGetLatestForSession("sess-1", userId, itemId);
        Assert.NotNull(latest);
        Assert.Equal(10_000L, latest!.PositionMs);
        Assert.Equal(t0.ToUnixTimeMilliseconds(), latest.ReportedAtMs);

        // Clearing the session removes the sample.
        tvClock.ClearSession("sess-1");
        Assert.Null(tvClock.TryGetLatestForSession("sess-1", userId, itemId));

        // Controller trust boundary: API key -> 403 NotAPerson; blank deviceName -> 400 DeviceNameRequired.
        var apiKeyCtrl = new MarkingController(FakeAuth.ApiKey(), tvPlaybackClock: tvClock)
        {
            ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
        };
        var apiKeyRes = await Results.Run(await apiKeyCtrl.GetTvClock("Living Room TV"), apiKeyCtrl.HttpContext);
        Assert.Equal(403, apiKeyRes.Status);

        var person = Results.NewUser("Viewer");
        var personCtrl = new MarkingController(FakeAuth.Person(person), tvPlaybackClock: tvClock)
        {
            ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
        };
        var missingDevRes = await Results.Run(await personCtrl.GetTvClock(""), personCtrl.HttpContext);
        Assert.Equal(400, missingDevRes.Status);
        Assert.Equal("DeviceNameRequired", missingDevRes.Headers["X-Cleanyfin-Refusal"].ToString());
    }

    private sealed class MutableTimeProvider(DateTimeOffset current) : TimeProvider
    {
        private DateTimeOffset _current = current;
        public override DateTimeOffset GetUtcNow() => _current;
        public void Advance(TimeSpan delta) => _current = _current.Add(delta);
    }

    // ---------------- helpers ----------------

    private static MarkingController NewMutesController(
        IAuthorizationContext auth,
        ViewerProfileStore store,
        CleanyfinSegmentIndex index,
        Func<Guid, Guid, (Video? Video, int? MaxParentalRatingScore)> access,
        PluginConfiguration config,
        bool isAdmin = false)
    {
        var ctx = Results.NewContext();
        return new MarkingController(auth, profileStore: store, segmentIndex: index)
        {
            ControllerContext = new ControllerContext { HttpContext = ctx },
            MuteAccessOverride = access,
            ProfileAccessOverride = _ => (isAdmin, []),
            ConfigurationOverride = () => config,
        };
    }

    private static MarkingController NewProfileController(
        IAuthorizationContext auth,
        ViewerProfileStore store,
        Func<Guid, (bool IsAdmin, IReadOnlyList<MarkingController.ProfileUserInfo> Users)> access,
        byte[]? body = null,
        string? expectedRev = null,
        Action<DateTimeOffset, string, string, string, string>? auditOverride = null)
    {
        var ctx = Results.NewContext();
        if (body is not null)
        {
            ctx.Request.Body = new MemoryStream(body);
            ctx.Request.ContentType = "application/json";
        }
        if (!string.IsNullOrEmpty(expectedRev))
        {
            ctx.Request.Headers[MarkingController.ProfileRevisionHeader] = expectedRev;
        }
        return new MarkingController(auth, profileStore: store)
        {
            ControllerContext = new ControllerContext { HttpContext = ctx },
            ProfileAccessOverride = access,
            ProfileAuditOverride = auditOverride,
        };
    }

    private static async Task<(QueryResult<MediaSegmentDto> Result, HttpContext Context)> RunActionFilterAsync(
        Guid itemId,
        IReadOnlyList<MediaSegmentDto> returnedSegments,
        IAuthorizationContext auth,
        ViewerProfileStore profileStore,
        CleanyfinSegmentIndex segmentIndex,
        ILibraryManager library,
        PluginConfiguration config)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(auth)
            .AddSingleton(profileStore)
            .AddSingleton(segmentIndex)
            .AddSingleton(library)
            .BuildServiceProvider();

        var httpCtx = new DefaultHttpContext { RequestServices = services };
        var descriptor = new ControllerActionDescriptor
        {
            ControllerTypeInfo = typeof(global::Jellyfin.Api.Controllers.MediaSegmentsController).GetTypeInfo(),
            MethodInfo = typeof(global::Jellyfin.Api.Controllers.MediaSegmentsController).GetMethod(nameof(global::Jellyfin.Api.Controllers.MediaSegmentsController.GetItemSegments))!,
        };

        var actionCtx = new ActionContext(httpCtx, new RouteData(), descriptor);
        var executing = new ActionExecutingContext(
            actionCtx,
            [],
            new Dictionary<string, object?> { ["itemId"] = itemId },
            controller: new object());

        var initialResult = new OkObjectResult(new QueryResult<MediaSegmentDto>
        {
            Items = returnedSegments.ToArray(),
            StartIndex = 0,
            TotalRecordCount = returnedSegments.Count,
        });

        ActionExecutedContext? executed = null;
        var filter = new MediaSegmentsActionFilter(() => config);
        await filter.OnActionExecutionAsync(executing, () =>
        {
            executed = new ActionExecutedContext(actionCtx, [], controller: new object())
            {
                Result = initialResult,
            };
            return Task.FromResult(executed);
        });

        var obj = Assert.IsAssignableFrom<ObjectResult>(executed!.Result);
        var qr = Assert.IsType<QueryResult<MediaSegmentDto>>(obj.Value);
        return (qr, httpCtx);
    }
}
}

namespace Jellyfin.Api.Controllers
{
    /// <summary>
    /// Minimal stand-in whose full type name matches Jellyfin's real <c>MediaSegmentsController</c> so unit tests
    /// exercise <see cref="MediaSegmentsActionFilter"/>'s exact descriptor match without referencing <c>Jellyfin.Api</c>.
    /// </summary>
    internal sealed class MediaSegmentsController
    {
        public void GetItemSegments(Guid itemId) => _ = itemId;
    }
}
