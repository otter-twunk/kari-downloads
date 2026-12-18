using Cove.Core.Auth;
using Cove.Plugins;
using Cove.Sdk;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace PlaybackStatsMaintainer;

public sealed class PlaybackStatsMaintainerExtension :
    JobExtensionBase,
    IBackgroundExtension,
    IApiExtension,
    IPermissionContributor
{
    public const string ReadPerm = "karinauts.tools.playback-stats-maintainer.read";
    public const string RunPerm = "karinauts.tools.playback-stats-maintainer.run";

    public const string FinalizeStaleJobId = "playback-stats-finalize-stale";
    public const string ReconcileAffinitiesJobId = "playback-stats-reconcile-affinities";

    private PlaybackStatsMaintenanceService? _service;

    public override void ConfigureServices(IServiceCollection services, ExtensionContext context)
    {
        services.AddSingleton<PlaybackStatsMaintenanceService>();
    }

    public override Task InitializeAsync(IServiceProvider services, CancellationToken ct = default)
    {
        _service = services.GetRequiredService<PlaybackStatsMaintenanceService>();
        return Task.CompletedTask;
    }

    public override Task ShutdownAsync(CancellationToken ct = default)
    {
        _service = null;
        return Task.CompletedTask;
    }

    public Task RunAsync(IServiceProvider services, CancellationToken ct)
    {
        var service = services.GetRequiredService<PlaybackStatsMaintenanceService>();
        return service.RunBackgroundLoopAsync(ct);
    }

    public IEnumerable<PermissionDefinition> ContributePermissions() =>
    [
        new(
            Key: ReadPerm,
            Category: "Playback Stats Maintainer",
            Description: "Read playback stats maintenance status and last run summary.",
            GrantToAdminsByDefault: true),
        new(
            Key: RunPerm,
            Category: "Playback Stats Maintainer",
            Description: "Run playback stats backfill and affinity reconciliation jobs.",
            GrantToAdminsByDefault: true,
            Dangerous: true),
    ];

    protected override void DefineJobs()
    {
        Job(
            id: FinalizeStaleJobId,
            name: "Playback Stats: Finalize Stale Sessions & Backfill",
            handler: async (_, progress, ct) =>
            {
                if (_service is not null)
                    await _service.FinalizeStaleSessionsAsync(progress, ct);
            },
            description: "Finalizes idle Active/Paused playback sessions past the session idle timeout and increments ViewCount / CompleteCount in user_entity_affinities.",
            supportsParameters: false,
            showInTaskList: true);

        Job(
            id: ReconcileAffinitiesJobId,
            name: "Playback Stats: Reconcile Affinity Counts",
            handler: async (_, progress, ct) =>
            {
                if (_service is not null)
                    await _service.ReconcileAffinityCountsAsync(progress, ct);
            },
            description: "Reconciles user_entity_affinities ViewCount and CompleteCount against finalized playback_sessions without lowering existing counts.",
            supportsParameters: false,
            showInTaskList: true);
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/ext/playback-stats-maintainer");

        group.MapGet("/status", async (PlaybackStatsMaintenanceService service, CancellationToken ct) =>
                Results.Ok(await service.GetStatusAsync(Id, Version, ct)))
            .RequireCovePermission(ReadPerm);

        group.MapPost("/run", async (PlaybackStatsMaintenanceService service, CancellationToken ct) =>
                Results.Ok(await service.FinalizeStaleSessionsAsync(progress: null, ct)))
            .RequireCovePermission(RunPerm);

        group.MapPost("/reconcile", async (PlaybackStatsMaintenanceService service, CancellationToken ct) =>
                Results.Ok(await service.ReconcileAffinityCountsAsync(progress: null, ct)))
            .RequireCovePermission(RunPerm);
    }
}
