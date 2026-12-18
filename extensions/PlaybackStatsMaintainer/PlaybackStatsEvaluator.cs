using System.Text.Json;
using Cove.Core.Entities;

namespace PlaybackStatsMaintainer;

/// <summary>
/// Tracking thresholds mirroring Cove's upstream <c>UserEngagementService.DefaultTrackingSettings</c>.
/// </summary>
public sealed record PlaybackTrackingThresholds(
    bool Enabled,
    int MinViewSeconds,
    double ViewCompletionRatio,
    int MinImageDetailViewSeconds,
    int SessionIdleTimeoutSec)
{
    public static readonly PlaybackTrackingThresholds Default = new(
        Enabled: true,
        MinViewSeconds: 30,
        ViewCompletionRatio: 0.45d,
        MinImageDetailViewSeconds: 5,
        SessionIdleTimeoutSec: 1800);
}

public readonly record struct SessionEvaluationResult(
    bool CompletedByCoverage,
    bool CountsAsView,
    bool NewlyCompleted,
    bool NewlyCountedAsView);

/// <summary>
/// Pure, deterministic evaluation logic matching Cove's upstream <c>UserEngagementService</c>
/// for finalizing idle <see cref="PlaybackSession"/> rows and mapping them to
/// <see cref="UserEntityAffinity"/> counts.
/// </summary>
public static class PlaybackStatsEvaluator
{
    /// <summary>
    /// Parses per-user tracking preferences from <c>User.UiPreferencesJson</c> (<c>tracking</c> object),
    /// clamping values identically to Cove's <c>UserEngagementService.GetTrackingSettingsAsync</c>.
    /// </summary>
    public static PlaybackTrackingThresholds ParseTrackingThresholds(string? uiPreferencesJson)
    {
        if (string.IsNullOrWhiteSpace(uiPreferencesJson))
            return PlaybackTrackingThresholds.Default;

        try
        {
            using var doc = JsonDocument.Parse(uiPreferencesJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return PlaybackTrackingThresholds.Default;

            if (!TryGetPropertyCaseInsensitive(doc.RootElement, "tracking", out var trackingEl) ||
                trackingEl.ValueKind != JsonValueKind.Object)
            {
                return PlaybackTrackingThresholds.Default;
            }

            var enabled = TryGetBool(trackingEl, "enabled") ?? PlaybackTrackingThresholds.Default.Enabled;
            var minViewSeconds = Math.Clamp(
                TryGetInt(trackingEl, "minViewSeconds") ?? PlaybackTrackingThresholds.Default.MinViewSeconds,
                0,
                86_400);
            var viewCompletionRatio = Math.Clamp(
                TryGetDouble(trackingEl, "viewCompletionRatio") ?? PlaybackTrackingThresholds.Default.ViewCompletionRatio,
                0.05d,
                1.0d);
            var minImageDetailViewSeconds = Math.Clamp(
                TryGetInt(trackingEl, "minImageDetailViewSeconds") ?? PlaybackTrackingThresholds.Default.MinImageDetailViewSeconds,
                0,
                86_400);
            var sessionIdleTimeoutSec = Math.Clamp(
                TryGetInt(trackingEl, "sessionIdleTimeoutSec") ?? PlaybackTrackingThresholds.Default.SessionIdleTimeoutSec,
                10,
                86_400);

            return new PlaybackTrackingThresholds(
                enabled,
                minViewSeconds,
                viewCompletionRatio,
                minImageDetailViewSeconds,
                sessionIdleTimeoutSec);
        }
        catch (JsonException)
        {
            return PlaybackTrackingThresholds.Default;
        }
    }

    public static bool IsStaleOpenSession(
        PlaybackSession session,
        DateTime nowUtc,
        int sessionIdleTimeoutSec)
    {
        if (session.State is not (PlaybackSessionState.Active or PlaybackSessionState.Paused))
            return false;

        var cutoff = nowUtc - TimeSpan.FromSeconds(Math.Max(10, sessionIdleTimeoutSec));
        return session.LastSeenAt <= cutoff;
    }

    /// <summary>
    /// Evaluates whether a finalized <see cref="PlaybackSession"/> qualifies for
    /// <see cref="PlaybackSession.IsCompleted"/> and <see cref="PlaybackSession.CountsAsView"/>.
    /// </summary>
    public static SessionEvaluationResult EvaluateFinalizedSession(
        PlaybackSession session,
        PlaybackTrackingThresholds thresholds)
    {
        var clipDuration = session.ClipStartSec.HasValue &&
                           session.ClipEndSec.HasValue &&
                           session.ClipEndSec.Value > session.ClipStartSec.Value
            ? session.ClipEndSec.Value - session.ClipStartSec.Value
            : (double?)null;

        var completedByCoverage =
            ((session.HostType == InteractionHostType.Video || session.HostType == InteractionHostType.Audio)
                && session.MediaDurationSec > 0d
                && session.TotalWatchedSec >= session.MediaDurationSec * thresholds.ViewCompletionRatio)
            || (session.HostType == InteractionHostType.Segment
                && clipDuration.HasValue
                && session.TotalWatchedSec >= clipDuration.Value * thresholds.ViewCompletionRatio);

        var countsAsView = session.HostType switch
        {
            InteractionHostType.Image => session.TotalWatchedSec >= thresholds.MinImageDetailViewSeconds,
            InteractionHostType.Text => session.TotalWatchedSec >= thresholds.MinImageDetailViewSeconds,
            InteractionHostType.Video => session.TotalWatchedSec >= thresholds.MinViewSeconds || completedByCoverage,
            InteractionHostType.Audio => session.TotalWatchedSec >= thresholds.MinViewSeconds || completedByCoverage,
            InteractionHostType.Segment => session.TotalWatchedSec >= thresholds.MinViewSeconds || completedByCoverage,
            _ => false,
        };

        var newlyCompleted = !session.IsCompleted && completedByCoverage;
        var newlyCountedAsView = !session.CountsAsView && countsAsView;

        return new SessionEvaluationResult(
            CompletedByCoverage: completedByCoverage,
            CountsAsView: countsAsView,
            NewlyCompleted: newlyCompleted,
            NewlyCountedAsView: newlyCountedAsView);
    }

    /// <summary>
    /// Maps <see cref="InteractionHostType"/> to <see cref="AffinityHostType"/> identically to
    /// Cove's <c>UserEngagementService.TryMapAffinityHostType</c>.
    /// </summary>
    public static bool TryMapAffinityHostType(InteractionHostType hostType, out AffinityHostType affinityHostType)
    {
        affinityHostType = hostType switch
        {
            InteractionHostType.Video => AffinityHostType.Video,
            InteractionHostType.Image => AffinityHostType.Image,
            InteractionHostType.Audio => AffinityHostType.Audio,
            InteractionHostType.Text => AffinityHostType.Text,
            InteractionHostType.Segment => AffinityHostType.Segment,
            InteractionHostType.Performer => AffinityHostType.Performer,
            InteractionHostType.Face => AffinityHostType.Face,
            InteractionHostType.Tag => AffinityHostType.Tag,
            InteractionHostType.Studio => AffinityHostType.Studio,
            InteractionHostType.Gallery => AffinityHostType.Gallery,
            InteractionHostType.Group => AffinityHostType.Group,
            _ => default,
        };

        return affinityHostType != default;
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool? TryGetBool(JsonElement obj, string name)
    {
        if (!TryGetPropertyCaseInsensitive(obj, name, out var el))
            return null;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    private static int? TryGetInt(JsonElement obj, string name)
    {
        if (!TryGetPropertyCaseInsensitive(obj, name, out var el))
            return null;
        return el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var value) ? value : null;
    }

    private static double? TryGetDouble(JsonElement obj, string name)
    {
        if (!TryGetPropertyCaseInsensitive(obj, name, out var el))
            return null;
        return el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var value) ? value : null;
    }
}
