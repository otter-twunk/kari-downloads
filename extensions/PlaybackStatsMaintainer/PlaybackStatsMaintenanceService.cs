using Cove.Core.Entities;
using Cove.Core.Entities.Auth;
using Cove.Plugins;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace PlaybackStatsMaintainer;

public sealed record PlaybackStatsRunSummary(
    DateTime CompletedAtUtc,
    int SessionsFinalized,
    int ViewsAwarded,
    int CompletionsAwarded,
    int AffinitiesUpdated,
    int AffinitiesCreated,
    int SessionsSkippedDisabled);

public sealed record PlaybackStatsReconcileSummary(
    DateTime CompletedAtUtc,
    int GroupsChecked,
    int AffinitiesUpdated,
    int AffinitiesCreated,
    long ViewsAdded,
    long CompletionsAdded);

public sealed record PlaybackStatsStatusDto(
    string ExtensionId,
    string Version,
    string Status,
    int PendingStaleSessions,
    PlaybackStatsRunSummary? LastRun,
    PlaybackStatsReconcileSummary? LastReconcile);

public sealed class PlaybackStatsMaintenanceService(
    IExtensionServiceScopeFactory scopeFactory,
    ILogger<PlaybackStatsMaintenanceService> logger) : IDisposable
{
    private const int BatchSize = 500;
    private static readonly TimeSpan InitialBackgroundDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan BackgroundInterval = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _runGate = new(1, 1);
    private PlaybackStatsRunSummary? _lastRun;
    private PlaybackStatsReconcileSummary? _lastReconcile;

    public async Task RunBackgroundLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(InitialBackgroundDelay, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await TryRunScheduledPassAsync(ct);

        using var timer = new PeriodicTimer(BackgroundInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await TryRunScheduledPassAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task TryRunScheduledPassAsync(CancellationToken ct)
    {
        try
        {
            var summary = await FinalizeStaleSessionsAsync(progress: null, ct);
            if (summary.SessionsFinalized > 0)
            {
                logger.LogInformation(
                    "PlaybackStatsMaintainer finalized {Sessions} stale playback session(s): +{Views} views, +{Completions} completions ({Updated} affinities updated, {Created} created).",
                    summary.SessionsFinalized,
                    summary.ViewsAwarded,
                    summary.CompletionsAwarded,
                    summary.AffinitiesUpdated,
                    summary.AffinitiesCreated);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "PlaybackStatsMaintainer scheduled pass failed.");
        }
    }

    public async Task<PlaybackStatsStatusDto> GetStatusAsync(string extensionId, string version, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DbContext>();

        var defaultCutoff = DateTime.UtcNow - TimeSpan.FromSeconds(PlaybackTrackingThresholds.Default.SessionIdleTimeoutSec);
        var pending = await db.Set<PlaybackSession>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .CountAsync(
                s => (s.State == PlaybackSessionState.Active || s.State == PlaybackSessionState.Paused)
                     && s.LastSeenAt <= defaultCutoff,
                ct);

        return new PlaybackStatsStatusDto(
            ExtensionId: extensionId,
            Version: version,
            Status: "active",
            PendingStaleSessions: pending,
            LastRun: _lastRun,
            LastReconcile: _lastReconcile);
    }

    public async Task<PlaybackStatsRunSummary> FinalizeStaleSessionsAsync(IJobProgress? progress, CancellationToken ct)
    {
        await _runGate.WaitAsync(ct);
        try
        {
            var nowUtc = DateTime.UtcNow;
            var userThresholds = await LoadUserThresholdsAsync(ct);
            var minTimeoutSec = userThresholds.Values.Count > 0
                ? userThresholds.Values.Min(t => t.SessionIdleTimeoutSec)
                : PlaybackTrackingThresholds.Default.SessionIdleTimeoutSec;
            var broadCutoffUtc = nowUtc - TimeSpan.FromSeconds(Math.Max(10, minTimeoutSec));

            var totalFinalized = 0;
            var totalViewsAwarded = 0;
            var totalCompletionsAwarded = 0;
            var totalAffinitiesUpdated = 0;
            var totalAffinitiesCreated = 0;
            var totalSkippedDisabled = 0;
            var lastProcessedId = 0;

            progress?.Report(5, "Scanning stale playback sessions...");

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<DbContext>();

                var batch = await db.Set<PlaybackSession>()
                    .IgnoreQueryFilters()
                    .Where(s => s.Id > lastProcessedId
                        && (s.State == PlaybackSessionState.Active || s.State == PlaybackSessionState.Paused)
                        && s.LastSeenAt <= broadCutoffUtc)
                    .OrderBy(s => s.Id)
                    .Take(BatchSize)
                    .ToListAsync(ct);

                if (batch.Count == 0)
                    break;

                lastProcessedId = batch[^1].Id;

                var pendingAffinityDeltas = new Dictionary<(int UserId, AffinityHostType HostType, int HostId), AffinityDelta>();
                var batchFinalized = 0;

                foreach (var session in batch)
                {
                    var thresholds = userThresholds.TryGetValue(session.UserId, out var userPref)
                        ? userPref
                        : PlaybackTrackingThresholds.Default;

                    if (!thresholds.Enabled)
                    {
                        totalSkippedDisabled++;
                        continue;
                    }

                    if (!PlaybackStatsEvaluator.IsStaleOpenSession(session, nowUtc, thresholds.SessionIdleTimeoutSec))
                        continue;

                    var eval = PlaybackStatsEvaluator.EvaluateFinalizedSession(session, thresholds);

                    session.State = PlaybackSessionState.Abandoned;
                    session.EndedAt ??= session.LastSeenAt;
                    if (eval.CompletedByCoverage)
                        session.IsCompleted = true;
                    if (eval.CountsAsView)
                        session.CountsAsView = true;
                    session.UpdatedAt = nowUtc;

                    batchFinalized++;
                    if (eval.NewlyCountedAsView)
                        totalViewsAwarded++;
                    if (eval.NewlyCompleted)
                        totalCompletionsAwarded++;

                    if ((eval.NewlyCountedAsView || eval.NewlyCompleted) &&
                        PlaybackStatsEvaluator.TryMapAffinityHostType(session.HostType, out var affinityHostType))
                    {
                        var key = (session.UserId, affinityHostType, session.HostId);
                        if (!pendingAffinityDeltas.TryGetValue(key, out var delta))
                        {
                            delta = new AffinityDelta();
                            pendingAffinityDeltas[key] = delta;
                        }

                        if (eval.NewlyCountedAsView)
                            delta.ViewsToAdd++;
                        if (eval.NewlyCompleted)
                            delta.CompletionsToAdd++;
                        if (delta.LatestConsumedAtUtc is null || session.LastSeenAt > delta.LatestConsumedAtUtc)
                            delta.LatestConsumedAtUtc = session.LastSeenAt;
                    }
                }

                if (pendingAffinityDeltas.Count > 0)
                {
                    var (updated, created) = await ApplyAffinityDeltasAsync(db, pendingAffinityDeltas, nowUtc, ct);
                    totalAffinitiesUpdated += updated;
                    totalAffinitiesCreated += created;
                }

                if (batchFinalized > 0)
                {
                    await db.SaveChangesAsync(ct);
                    totalFinalized += batchFinalized;
                }

                progress?.Report(
                    Math.Min(95, 10 + (int)Math.Min(85, totalFinalized / 20.0)),
                    $"Finalized {totalFinalized} stale session(s) (+{totalViewsAwarded} views, +{totalCompletionsAwarded} completed)...");
            }

            var summary = new PlaybackStatsRunSummary(
                CompletedAtUtc: DateTime.UtcNow,
                SessionsFinalized: totalFinalized,
                ViewsAwarded: totalViewsAwarded,
                CompletionsAwarded: totalCompletionsAwarded,
                AffinitiesUpdated: totalAffinitiesUpdated,
                AffinitiesCreated: totalAffinitiesCreated,
                SessionsSkippedDisabled: totalSkippedDisabled);

            _lastRun = summary;

            progress?.Report(
                100,
                $"Done: finalized {totalFinalized} session(s), +{totalViewsAwarded} views, +{totalCompletionsAwarded} completed.");

            return summary;
        }
        finally
        {
            _runGate.Release();
        }
    }

    /// <summary>
    /// Reconciles <see cref="UserEntityAffinity.ViewCount"/> and <see cref="UserEntityAffinity.CompleteCount"/>
    /// against finalized <see cref="PlaybackSession"/> rows, raising any affinity counts that are lower
    /// than the recorded finalized session totals (never lowering existing counts).
    /// </summary>
    public async Task<PlaybackStatsReconcileSummary> ReconcileAffinityCountsAsync(IJobProgress? progress, CancellationToken ct)
    {
        await _runGate.WaitAsync(ct);
        try
        {
            var nowUtc = DateTime.UtcNow;
            progress?.Report(5, "Aggregating finalized playback sessions...");

            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DbContext>();

            var aggregates = await db.Set<PlaybackSession>()
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(s => s.CountsAsView || s.IsCompleted)
                .GroupBy(s => new { s.UserId, s.HostType, s.HostId })
                .Select(g => new
                {
                    g.Key.UserId,
                    g.Key.HostType,
                    g.Key.HostId,
                    Views = g.Count(s => s.CountsAsView),
                    Completes = g.Count(s => s.IsCompleted),
                    MaxLastSeenAt = g.Max(s => s.LastSeenAt),
                })
                .ToListAsync(ct);

            var groupsChecked = 0;
            var affinitiesUpdated = 0;
            var affinitiesCreated = 0;
            long viewsAdded = 0;
            long completionsAdded = 0;

            for (var offset = 0; offset < aggregates.Count; offset += BatchSize)
            {
                ct.ThrowIfCancellationRequested();

                var slice = aggregates.Skip(offset).Take(BatchSize).ToList();
                var userIds = slice.Select(x => x.UserId).Distinct().ToList();
                var hostIds = slice.Select(x => x.HostId).Distinct().ToList();

                var existingAffinities = await db.Set<UserEntityAffinity>()
                    .IgnoreQueryFilters()
                    .Where(a => userIds.Contains(a.UserId) && hostIds.Contains(a.HostId))
                    .ToListAsync(ct);

                var existingByKey = existingAffinities.ToDictionary(a => (a.UserId, a.HostType, a.HostId));

                foreach (var agg in slice)
                {
                    if (!PlaybackStatsEvaluator.TryMapAffinityHostType(agg.HostType, out var affinityHostType))
                        continue;

                    groupsChecked++;
                    var key = (agg.UserId, affinityHostType, agg.HostId);

                    if (!existingByKey.TryGetValue(key, out var affinity))
                    {
                        affinity = new UserEntityAffinity
                        {
                            UserId = agg.UserId,
                            HostType = affinityHostType,
                            HostId = agg.HostId,
                            ViewCount = agg.Views,
                            CompleteCount = agg.Completes,
                            LastConsumedAt = agg.MaxLastSeenAt,
                            CreatedAt = nowUtc,
                            UpdatedAt = nowUtc,
                        };
                        db.Set<UserEntityAffinity>().Add(affinity);
                        existingByKey[key] = affinity;
                        affinitiesCreated++;
                        viewsAdded += agg.Views;
                        completionsAdded += agg.Completes;
                        continue;
                    }

                    var changed = false;
                    if (affinity.ViewCount < agg.Views)
                    {
                        viewsAdded += agg.Views - affinity.ViewCount;
                        affinity.ViewCount = agg.Views;
                        changed = true;
                    }

                    if (affinity.CompleteCount < agg.Completes)
                    {
                        completionsAdded += agg.Completes - affinity.CompleteCount;
                        affinity.CompleteCount = agg.Completes;
                        changed = true;
                    }

                    if (changed)
                    {
                        if (affinity.LastConsumedAt is null || agg.MaxLastSeenAt > affinity.LastConsumedAt)
                            affinity.LastConsumedAt = agg.MaxLastSeenAt;
                        affinity.UpdatedAt = nowUtc;
                        affinitiesUpdated++;
                    }
                }

                await db.SaveChangesAsync(ct);

                var pct = aggregates.Count == 0
                    ? 100
                    : Math.Min(98, 10 + (int)(88.0 * Math.Min(aggregates.Count, offset + slice.Count) / aggregates.Count));
                progress?.Report(pct, $"Checked {groupsChecked} entity groups...");
            }

            var summary = new PlaybackStatsReconcileSummary(
                CompletedAtUtc: DateTime.UtcNow,
                GroupsChecked: groupsChecked,
                AffinitiesUpdated: affinitiesUpdated,
                AffinitiesCreated: affinitiesCreated,
                ViewsAdded: viewsAdded,
                CompletionsAdded: completionsAdded);

            _lastReconcile = summary;

            progress?.Report(
                100,
                $"Reconciled {groupsChecked} groups: +{viewsAdded} views, +{completionsAdded} completed ({affinitiesUpdated} updated, {affinitiesCreated} created).");

            return summary;
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task<Dictionary<int, PlaybackTrackingThresholds>> LoadUserThresholdsAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DbContext>();

        var users = await db.Set<User>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Select(u => new { u.Id, u.UiPreferencesJson })
            .ToListAsync(ct);

        var map = new Dictionary<int, PlaybackTrackingThresholds>(users.Count);
        foreach (var user in users)
        {
            map[user.Id] = PlaybackStatsEvaluator.ParseTrackingThresholds(user.UiPreferencesJson);
        }

        return map;
    }

    private static async Task<(int Updated, int Created)> ApplyAffinityDeltasAsync(
        DbContext db,
        Dictionary<(int UserId, AffinityHostType HostType, int HostId), AffinityDelta> deltas,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var userIds = deltas.Keys.Select(k => k.UserId).Distinct().ToList();
        var hostIds = deltas.Keys.Select(k => k.HostId).Distinct().ToList();

        var existing = await db.Set<UserEntityAffinity>()
            .IgnoreQueryFilters()
            .Where(a => userIds.Contains(a.UserId) && hostIds.Contains(a.HostId))
            .ToListAsync(ct);

        var byKey = existing.ToDictionary(a => (a.UserId, a.HostType, a.HostId));
        var updated = 0;
        var created = 0;

        foreach (var (key, delta) in deltas)
        {
            if (!byKey.TryGetValue(key, out var affinity))
            {
                affinity = new UserEntityAffinity
                {
                    UserId = key.UserId,
                    HostType = key.HostType,
                    HostId = key.HostId,
                    ViewCount = delta.ViewsToAdd,
                    CompleteCount = delta.CompletionsToAdd,
                    LastConsumedAt = delta.LatestConsumedAtUtc ?? nowUtc,
                    CreatedAt = nowUtc,
                    UpdatedAt = nowUtc,
                };
                db.Set<UserEntityAffinity>().Add(affinity);
                byKey[key] = affinity;
                created++;
                continue;
            }

            affinity.ViewCount += delta.ViewsToAdd;
            affinity.CompleteCount += delta.CompletionsToAdd;
            if (delta.LatestConsumedAtUtc is { } latest &&
                (affinity.LastConsumedAt is null || latest > affinity.LastConsumedAt))
            {
                affinity.LastConsumedAt = latest;
            }

            affinity.UpdatedAt = nowUtc;
            updated++;
        }

        return (updated, created);
    }

    public void Dispose() => _runGate.Dispose();

    private sealed class AffinityDelta
    {
        public int ViewsToAdd { get; set; }
        public int CompletionsToAdd { get; set; }
        public DateTime? LatestConsumedAtUtc { get; set; }
    }
}
