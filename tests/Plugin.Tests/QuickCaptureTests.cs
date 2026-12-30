using System.Text.Json;
using Cleanyfin.Marking;
using Jellyfin.Plugin.Cleanyfin.Marking;
using Microsoft.AspNetCore.Mvc;

namespace PluginTests;

/// <summary>Server-side TV quick-capture session disambiguation, timing honesty, rate limit, and per-user phone handoff.</summary>
[Trait("Category", "Plugin")]
public sealed class QuickCaptureTests
{
    private static readonly Guid Alice = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Bob = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 15, 0, 10, TimeSpan.Zero);

    private static PlayingSessionSnapshot Session(Guid user, string sessionId, string deviceId, string deviceName,
        long posMs, bool paused, DateTimeOffset? checkIn, long runtimeMs = 7_200_000, string itemId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa") =>
        new(sessionId, user, deviceId, deviceName, itemId, itemId, posMs, runtimeMs, paused, checkIn);

    [Fact]
    public void BuildsValidCaptureV1WithProjectedTimeWhenPlayingAndExactTimeWhenPaused()
    {
        var playing = Session(Alice, "sess-1", "dev-tv", "Living Room TV", 120_000, paused: false, checkIn: Now.AddSeconds(-4));
        var plan = QuickCapture.SelectAndBuild([playing], Alice, "jf:user:alice", "srv:1",
            new QuickCaptureRequest(null, null, "language", "both"), Now);

        Assert.Null(plan.Refusal);
        Assert.NotNull(plan.Capture);
        Assert.Equal(124_000, plan.AtMs);
        Assert.Equal("hotkey", plan.Capture!.Surface);
        Assert.Equal(9_000, plan.Capture.Window.BeforeMs); // 5000ms reaction + 4000ms report age
        Assert.Equal(1_500, plan.Capture.Window.AfterMs);
        Assert.Equal(120_000, plan.Capture.Observed!.SessionPositionMs);
        Assert.False(plan.Capture.Observed.Paused);
        Assert.Equal("language", plan.Capture.Category);
        Assert.True(MarkingDocuments.ParseCapture(MarkingDocuments.WriteCapture(plan.Capture)).Accepted);

        // Paused session must NOT project forward and tolerates up to 5 minutes without a progress report.
        var paused = Session(Alice, "sess-1", "dev-tv", "Living Room TV", 120_000, paused: true, checkIn: Now.AddMinutes(-4));
        var pausedPlan = QuickCapture.SelectAndBuild([paused], Alice, "jf:user:alice", "srv:1",
            new QuickCaptureRequest(null, null, null, "mark"), Now);
        Assert.Null(pausedPlan.Refusal);
        Assert.Equal(120_000, pausedPlan.AtMs);
        Assert.Equal(5_000, pausedPlan.Capture!.Window.BeforeMs);
        Assert.True(pausedPlan.Capture.Observed!.Paused);

        // Paused session older than 5 minutes is refused as stale.
        var stalePaused = Session(Alice, "sess-1", "dev-tv", "Living Room TV", 120_000, paused: true, checkIn: Now.AddMinutes(-6));
        Assert.Equal("StaleSession", QuickCapture.SelectAndBuild([stalePaused], Alice, "jf:user:alice", "srv:1",
            new QuickCaptureRequest(null, null, null, "mark"), Now).Refusal);
    }

    [Fact]
    public void ElapsedTimeIsCountedOnceWhenJellyfinHasAlreadyAdvancedTheSessionPosition()
    {
        // The player reported 120.0 s four seconds ago; Jellyfin's one-second timer has since moved the session to 124.0 s.
        var advanced = Session(Alice, "sess-1", "dev-tv", "Living Room TV", 124_000, paused: false, checkIn: Now.AddSeconds(-4));
        QuickCapturePlan Build(TvPlaybackClock? clock) => QuickCapture.SelectAndBuild(
            [QuickCapture.WithPlayerReport(advanced, clock)], Alice, "jf:user:alice", "srv:1",
            new QuickCaptureRequest(null, null, null, "mark"), Now);

        using var clock = new TvPlaybackClock(sessions: null, new FixedTime(Now.AddSeconds(-4)));
        clock.RecordProgress("sess-1", Alice, "Living Room TV", Guid.Parse(advanced.ItemId), "Movie",
            120_000 * TimeSpan.TicksPerMillisecond, paused: false, isAutomated: false, runTimeTicks: null);
        var reported = Build(clock);
        Assert.Equal(124_000, reported.AtMs);
        Assert.Equal(120_000, reported.Capture!.Observed!.SessionPositionMs);

        // With no recorded report, the advanced session position is used as is and the search window still widens.
        var unreported = Build(null);
        Assert.Equal(124_000, unreported.AtMs);
        Assert.Equal(9_000, unreported.Capture!.Window.BeforeMs);
    }

    [Fact]
    public void AnyoneOnThisTvNeedsAnAdministratorAndANamedTvAndNeverPicksAnotherRoom()
    {
        var bobHere = Session(Bob, "sess-b", "dev-tv", "GoogleTV", 60_000, paused: false, checkIn: Now.AddSeconds(-1));
        var bobElsewhere = Session(Bob, "sess-c", "dev-den", "Den TV", 5_000, paused: false, checkIn: Now.AddSeconds(-1));
        QuickCapturePlan Mark(string? tv, bool anyone, bool admin, params PlayingSessionSnapshot[] playing) =>
            QuickCapture.SelectAndBuild(playing, Alice, "jf:user:alice", "srv:1",
                new QuickCaptureRequest(null, tv, null, "mark", anyone), Now, () => admin);

        // Alice's remote marks Bob's movie on this TV, and the mark still belongs to Alice.
        var plan = Mark("googletv", true, true, bobHere, bobElsewhere);
        Assert.Null(plan.Refusal);
        Assert.Equal("sess-b", plan.Session!.SessionId);
        Assert.Equal("jf:user:alice", plan.Capture!.Author);

        Assert.Equal("NoActiveSession", Mark("googletv", false, true, bobHere).Refusal);
        Assert.Equal("AdminRequired", Mark("googletv", true, false, bobHere).Refusal);
        Assert.Equal("DeviceNameRequired", Mark(null, true, true, bobElsewhere).Refusal);
        Assert.Equal("NoActiveSession", Mark("googletv", true, true, bobElsewhere).Refusal);

        // Own playback keeps working without a TV name, and for people who aren't administrators.
        var alice = Session(Alice, "sess-a", "dev-tv", "GoogleTV", 1_000, paused: false, checkIn: Now.AddSeconds(-1));
        Assert.Equal("sess-a", Mark(null, true, true, alice, bobElsewhere).Session!.SessionId);
        Assert.Equal("sess-a", Mark("googletv", true, false, alice, bobHere).Session!.SessionId);

        // A leftover session from before an account switch doesn't block the live one; with two live
        // ones the caller's own wins, and two other people's are refused.
        var leftover = alice with { LastPlaybackCheckIn = Now.AddMinutes(-3) };
        Assert.Equal("sess-b", Mark("googletv", true, true, leftover, bobHere).Session!.SessionId);
        Assert.Equal("sess-a", Mark("googletv", true, true, alice, bobHere).Session!.SessionId);
        Assert.Equal("AmbiguousSession", Mark("googletv", true, true, bobHere, bobHere with { SessionId = "sess-d" }).Refusal);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public void EnforcesUserIsolationDisambiguationStalenessAndDeterministic2SecondDedupe()
    {
        var bobSession = Session(Bob, "s-bob", "dev-bob", "Bedroom TV", 50_000, false, Now.AddSeconds(-2));
        var noSession = QuickCapture.SelectAndBuild([bobSession], Alice, "jf:user:alice", "srv:1",
            new QuickCaptureRequest(null, null, null, "both"), Now);
        Assert.Equal(("NoActiveSession", 409), (noSession.Refusal, noSession.StatusCode));

        var tv1 = Session(Alice, "s-1", "dev-1", "Living Room", 50_000, false, Now.AddSeconds(-2));
        var tv2 = Session(Alice, "s-2", "dev-2", "Den TV", 80_000, false, Now.AddSeconds(-1));
        var ambiguous = QuickCapture.SelectAndBuild([tv1, tv2], Alice, "jf:user:alice", "srv:1",
            new QuickCaptureRequest(null, null, null, "both"), Now);
        Assert.Equal(("AmbiguousSession", 409), (ambiguous.Refusal, ambiguous.StatusCode));

        // Targeting by deviceName disambiguates cleanly.
        var disambiguated = QuickCapture.SelectAndBuild([tv1, tv2], Alice, "jf:user:alice", "srv:1",
            new QuickCaptureRequest(null, "den tv", null, "both"), Now);
        Assert.Null(disambiguated.Refusal);
        Assert.Equal("s-2", disambiguated.Session!.SessionId);

        // Stale session (> 60s old or missing check-in) is refused honestly.
        var stale = Session(Alice, "s-1", "dev-1", "Living Room", 50_000, false, Now.AddSeconds(-61));
        Assert.Equal("StaleSession", QuickCapture.SelectAndBuild([stale], Alice, "jf:user:alice", "srv:1",
            new QuickCaptureRequest(null, null, null, "both"), Now).Refusal);
        var noCheckIn = Session(Alice, "s-1", "dev-1", "Living Room", 50_000, false, null);
        Assert.Equal("StaleSession", QuickCapture.SelectAndBuild([noCheckIn], Alice, "jf:user:alice", "srv:1",
            new QuickCaptureRequest(null, null, null, "both"), Now).Refusal);

        // Deterministic 2-second dedupe ref: same 2s bucket yields identical ref; next bucket yields new ref.
        var refA = QuickCapture.DeterministicRef(Alice, "s-1", "aaaa", Now);
        var refB = QuickCapture.DeterministicRef(Alice, "s-1", "aaaa", Now.AddMilliseconds(900));
        var refC = QuickCapture.DeterministicRef(Alice, "s-1", "aaaa", Now.AddSeconds(2));
        Assert.Equal(refA, refB);
        Assert.NotEqual(refA, refC);
    }

    [Fact]
    public void HandoffStoreIsolatesUsersExpiresAfter3MinutesAndRateLimitsPerUser()
    {
        var store = new TvHandoffStore();
        var intent = new TvHandoffIntent("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 95_000, "cap:tv:1234", "Living Room",
            "jf:user:alice", Now, Now + TvHandoffStore.HandoffTtl);
        store.SetHandoff(Alice, intent);

        Assert.NotNull(store.GetHandoff(Alice, Now.AddMinutes(2)));
        Assert.Null(store.GetHandoff(Bob, Now.AddMinutes(1)));
        Assert.Null(store.GetHandoff(Alice, Now.AddMinutes(3)));

        // Clearing Bob never clears Alice; clearing Alice removes hers.
        store.SetHandoff(Alice, intent);
        store.ClearHandoff(Bob);
        Assert.NotNull(store.GetHandoff(Alice, Now.AddSeconds(10)));
        store.ClearHandoff(Alice);
        Assert.Null(store.GetHandoff(Alice, Now.AddSeconds(10)));

        // Rate limit: 15 requests/min allowed, 16th refused, allowed again after 61s.
        for (int i = 0; i < TvHandoffStore.MaxRequestsPerMinute; i++)
            Assert.True(store.TryAllowRate(Alice, Now.AddMilliseconds(i * 100)));
        Assert.False(store.TryAllowRate(Alice, Now.AddSeconds(5)));
        Assert.True(store.TryAllowRate(Bob, Now.AddSeconds(5)));
        Assert.True(store.TryAllowRate(Alice, Now.AddSeconds(61)));
    }

    [Fact]
    public async Task MarkingControllerQuickCaptureAndHandoffEnforcePersonAuthAndClearCleanly()
    {
        var store = new TvHandoffStore();
        var apiKeyController = new MarkingController(FakeAuth.ApiKey(), handoffStore: store)
        {
            ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
        };
        Assert.Equal(403, (await Results.Run(await apiKeyController.QuickCapturePost(), apiKeyController.HttpContext)).Status);
        Assert.Equal(403, (await Results.Run(await apiKeyController.GetHandoff(), apiKeyController.HttpContext)).Status);
        Assert.Equal(403, (await Results.Run(await apiKeyController.ClearHandoff(), apiKeyController.HttpContext)).Status);

        var aliceUser = Results.NewUser("alice");
        var personController = new MarkingController(FakeAuth.Person(aliceUser), handoffStore: store)
        {
            ControllerContext = new ControllerContext { HttpContext = Results.NewContext() },
            ClockOverride = () => Now,
        };

        // No active handoff returns { active: false }.
        var getEmpty = await Results.Run(await personController.GetHandoff(), personController.HttpContext);
        Assert.Equal(200, getEmpty.Status);
        Assert.False(JsonDocument.Parse(getEmpty.Body).RootElement.GetProperty("active").GetBoolean());

        // Clearing removes only this user's intent and returns 204.
        store.SetHandoff(aliceUser.Id, new TvHandoffIntent("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 10_000, null, null,
            "jf:user:alice", Now, Now + TvHandoffStore.HandoffTtl));
        store.SetHandoff(Bob, new TvHandoffIntent("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", 20_000, null, null,
            "jf:user:bob", Now, Now + TvHandoffStore.HandoffTtl));
        var del = await Results.Run(await personController.ClearHandoff(), personController.HttpContext);
        Assert.Equal(204, del.Status);
        Assert.Null(store.GetHandoff(aliceUser.Id, Now));
        Assert.NotNull(store.GetHandoff(Bob, Now));

        // Missing ISessionManager returns 503 SessionManagerUnavailable cleanly.
        var noMgr = await Results.Run(await personController.QuickCapturePost(), personController.HttpContext);
        Assert.Equal(503, noMgr.Status);
        Assert.Contains("SessionManagerUnavailable", noMgr.Body);

        // Exhausting the per-user rate limit returns 429 RateLimited.
        for (int i = 0; i < TvHandoffStore.MaxRequestsPerMinute; i++)
            store.TryAllowRate(aliceUser.Id, Now);
        var limited = await Results.Run(await personController.QuickCapturePost(), personController.HttpContext);
        Assert.Equal(429, limited.Status);
        Assert.Contains("RateLimited", limited.Body);
    }

    [Fact]
    public void PausedLeftoverOnSameDeviceDoesNotHideActiveChildPlayback()
    {
        // Jellyfin 12+ keys sessions by (appName, deviceId, userId), so pausing and switching accounts on the same TV
        // leaves the previous viewer's paused session alive on the same DeviceId for up to 5 minutes.
        var parentPaused = Session(Alice, "sess-parent", "dev-tv", "Living Room TV", 2_400_000, paused: true,
            checkIn: Now.AddSeconds(-30), itemId: "11111111111111111111111111111111");
        var childPlaying = Session(Bob, "sess-child", "dev-tv", "Living Room TV", 10_000, paused: false,
            checkIn: Now.AddSeconds(-1), itemId: "22222222222222222222222222222222");

        var plan = QuickCapture.SelectAndBuild([parentPaused, childPlaying], Alice, "jf:user:alice", "srv:1",
            new QuickCaptureRequest(null, "Living Room TV", null, "mark", AnyViewer: true), Now, () => true);

        Assert.Null(plan.Refusal);
        Assert.Equal("sess-child", plan.Session!.SessionId);
        Assert.Equal(Bob, plan.Session.UserId);

        // Two non-admin viewers on the same TV: paused leftover must not cause AmbiguousSession against active playback.
        var carol = Guid.Parse("33333333-3333-4333-8333-333333333333");
        var kid1Paused = parentPaused with { UserId = Bob, SessionId = "sess-kid1" };
        var kid2Playing = childPlaying with { UserId = carol, SessionId = "sess-kid2" };
        var kidPlan = QuickCapture.SelectAndBuild([kid1Paused, kid2Playing], Alice, "jf:user:alice", "srv:1",
            new QuickCaptureRequest(null, "Living Room TV", null, "mark", AnyViewer: true), Now, () => true);
        Assert.Null(kidPlan.Refusal);
        Assert.Equal("sess-kid2", kidPlan.Session!.SessionId);

        // Across two different TVs sharing a name (different DeviceIds), keep the caller-wins tie-breaker.
        var otherTvPlaying = childPlaying with { DeviceId = "dev-tv-2" };
        var twoTvs = QuickCapture.SelectAndBuild([parentPaused, otherTvPlaying], Alice, "jf:user:alice", "srv:1",
            new QuickCaptureRequest(null, "Living Room TV", null, "mark", AnyViewer: true), Now, () => true);
        Assert.Null(twoTvs.Refusal);
        Assert.Equal("sess-parent", twoTvs.Session!.SessionId);
    }
}
