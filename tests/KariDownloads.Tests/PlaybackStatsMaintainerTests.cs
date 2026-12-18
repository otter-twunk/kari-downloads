using Cove.Core.Entities;
using PlaybackStatsMaintainer;

namespace KariDownloads.Tests;

public sealed class PlaybackStatsMaintainerTests
{
    [Fact]
    public void ParseTrackingThresholds_NullOrInvalidJson_ReturnsDefaults()
    {
        Assert.Equal(PlaybackTrackingThresholds.Default, PlaybackStatsEvaluator.ParseTrackingThresholds(null));
        Assert.Equal(PlaybackTrackingThresholds.Default, PlaybackStatsEvaluator.ParseTrackingThresholds(""));
        Assert.Equal(PlaybackTrackingThresholds.Default, PlaybackStatsEvaluator.ParseTrackingThresholds("{not valid json"));
        Assert.Equal(PlaybackTrackingThresholds.Default, PlaybackStatsEvaluator.ParseTrackingThresholds("{}"));
    }

    [Fact]
    public void ParseTrackingThresholds_ParsesAndClampsCustomPreferences()
    {
        var json = """
            {
              "tracking": {
                "enabled": false,
                "minViewSeconds": 45,
                "viewCompletionRatio": 0.75,
                "minImageDetailViewSeconds": 10,
                "sessionIdleTimeoutSec": 3
              }
            }
            """;

        var parsed = PlaybackStatsEvaluator.ParseTrackingThresholds(json);
        Assert.False(parsed.Enabled);
        Assert.Equal(45, parsed.MinViewSeconds);
        Assert.Equal(0.75d, parsed.ViewCompletionRatio);
        Assert.Equal(10, parsed.MinImageDetailViewSeconds);
        Assert.Equal(10, parsed.SessionIdleTimeoutSec); // clamped to minimum 10s
    }

    [Fact]
    public void IsStaleOpenSession_RespectsStateAndIdleCutoff()
    {
        var now = new DateTime(2026, 12, 19, 8, 0, 0, DateTimeKind.Utc);

        var stalePaused = new PlaybackSession
        {
            State = PlaybackSessionState.Paused,
            LastSeenAt = now.AddMinutes(-31),
        };
        var recentActive = new PlaybackSession
        {
            State = PlaybackSessionState.Active,
            LastSeenAt = now.AddMinutes(-5),
        };
        var alreadyEnded = new PlaybackSession
        {
            State = PlaybackSessionState.Ended,
            LastSeenAt = now.AddHours(-5),
        };
        var alreadyAbandoned = new PlaybackSession
        {
            State = PlaybackSessionState.Abandoned,
            LastSeenAt = now.AddHours(-5),
        };

        Assert.True(PlaybackStatsEvaluator.IsStaleOpenSession(stalePaused, now, 1800));
        Assert.False(PlaybackStatsEvaluator.IsStaleOpenSession(recentActive, now, 1800));
        Assert.False(PlaybackStatsEvaluator.IsStaleOpenSession(alreadyEnded, now, 1800));
        Assert.False(PlaybackStatsEvaluator.IsStaleOpenSession(alreadyAbandoned, now, 1800));
    }

    [Fact]
    public void EvaluateFinalizedSession_VideoViewWithoutCompletion()
    {
        var session = new PlaybackSession
        {
            HostType = InteractionHostType.Video,
            MediaDurationSec = 1000,
            TotalWatchedSec = 60,
        };

        var result = PlaybackStatsEvaluator.EvaluateFinalizedSession(session, PlaybackTrackingThresholds.Default);

        Assert.True(result.CountsAsView);
        Assert.True(result.NewlyCountedAsView);
        Assert.False(result.CompletedByCoverage);
        Assert.False(result.NewlyCompleted);
    }

    [Fact]
    public void EvaluateFinalizedSession_ShortVideoCompletedByCoverage_CountsAsViewAndCompleted()
    {
        var session = new PlaybackSession
        {
            HostType = InteractionHostType.Video,
            MediaDurationSec = 20,
            TotalWatchedSec = 10, // 50% >= 45%, even though < 30s
        };

        var result = PlaybackStatsEvaluator.EvaluateFinalizedSession(session, PlaybackTrackingThresholds.Default);

        Assert.True(result.CompletedByCoverage);
        Assert.True(result.NewlyCompleted);
        Assert.True(result.CountsAsView);
        Assert.True(result.NewlyCountedAsView);
    }

    [Fact]
    public void EvaluateFinalizedSession_ShortGlance_DoesNotCount()
    {
        var session = new PlaybackSession
        {
            HostType = InteractionHostType.Video,
            MediaDurationSec = 600,
            TotalWatchedSec = 12,
        };

        var result = PlaybackStatsEvaluator.EvaluateFinalizedSession(session, PlaybackTrackingThresholds.Default);

        Assert.False(result.CountsAsView);
        Assert.False(result.CompletedByCoverage);
        Assert.False(result.NewlyCountedAsView);
        Assert.False(result.NewlyCompleted);
    }

    [Fact]
    public void EvaluateFinalizedSession_SegmentUsesClipDurationForCompletion()
    {
        var session = new PlaybackSession
        {
            HostType = InteractionHostType.Segment,
            MediaDurationSec = 1200,
            ClipStartSec = 100,
            ClipEndSec = 140, // 40s clip
            TotalWatchedSec = 20, // 50% of clip >= 45%
        };

        var result = PlaybackStatsEvaluator.EvaluateFinalizedSession(session, PlaybackTrackingThresholds.Default);

        Assert.True(result.CompletedByCoverage);
        Assert.True(result.CountsAsView);
        Assert.True(result.NewlyCompleted);
        Assert.True(result.NewlyCountedAsView);
    }

    [Fact]
    public void EvaluateFinalizedSession_ImageAndTextUseMinImageDetailViewSeconds()
    {
        var imageSession = new PlaybackSession
        {
            HostType = InteractionHostType.Image,
            TotalWatchedSec = 6,
        };
        var textSession = new PlaybackSession
        {
            HostType = InteractionHostType.Text,
            TotalWatchedSec = 4,
        };

        var imgResult = PlaybackStatsEvaluator.EvaluateFinalizedSession(imageSession, PlaybackTrackingThresholds.Default);
        var txtResult = PlaybackStatsEvaluator.EvaluateFinalizedSession(textSession, PlaybackTrackingThresholds.Default);

        Assert.True(imgResult.CountsAsView);
        Assert.False(imgResult.CompletedByCoverage);
        Assert.False(txtResult.CountsAsView);
    }

    [Fact]
    public void EvaluateFinalizedSession_IsIdempotentWhenAlreadyMarked()
    {
        var session = new PlaybackSession
        {
            HostType = InteractionHostType.Video,
            MediaDurationSec = 100,
            TotalWatchedSec = 90,
            CountsAsView = true,
            IsCompleted = true,
        };

        var result = PlaybackStatsEvaluator.EvaluateFinalizedSession(session, PlaybackTrackingThresholds.Default);

        Assert.True(result.CountsAsView);
        Assert.True(result.CompletedByCoverage);
        Assert.False(result.NewlyCountedAsView);
        Assert.False(result.NewlyCompleted);
    }

    [Fact]
    public void TryMapAffinityHostType_MapsSegmentAndMediaTypesAccurately()
    {
        Assert.True(PlaybackStatsEvaluator.TryMapAffinityHostType(InteractionHostType.Video, out var video));
        Assert.Equal(AffinityHostType.Video, video);

        Assert.True(PlaybackStatsEvaluator.TryMapAffinityHostType(InteractionHostType.Segment, out var segment));
        Assert.Equal(AffinityHostType.Segment, segment);

        Assert.True(PlaybackStatsEvaluator.TryMapAffinityHostType(InteractionHostType.Audio, out var audio));
        Assert.Equal(AffinityHostType.Audio, audio);

        Assert.True(PlaybackStatsEvaluator.TryMapAffinityHostType(InteractionHostType.Text, out var text));
        Assert.Equal(AffinityHostType.Text, text);

        Assert.False(PlaybackStatsEvaluator.TryMapAffinityHostType((InteractionHostType)999, out _));
    }

    [Fact]
    public void Extension_RegistersJobsAndPermissions()
    {
        var ext = new PlaybackStatsMaintainerExtension();

        var jobs = ext.Jobs.ToList();
        Assert.Contains(jobs, j => j.Id == PlaybackStatsMaintainerExtension.FinalizeStaleJobId && j.ShowInTaskList);
        Assert.Contains(jobs, j => j.Id == PlaybackStatsMaintainerExtension.ReconcileAffinitiesJobId && j.ShowInTaskList);

        var perms = ext.ContributePermissions().ToList();
        Assert.Contains(perms, p => p.Key == PlaybackStatsMaintainerExtension.ReadPerm);
        Assert.Contains(perms, p => p.Key == PlaybackStatsMaintainerExtension.RunPerm && p.Dangerous);
    }
}
