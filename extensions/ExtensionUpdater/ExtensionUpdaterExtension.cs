using Cove.Plugins;
using Cove.Sdk;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace ExtensionUpdater;

public sealed class ExtensionUpdaterExtension : CoveExtensionBase, IUIExtension, IApiExtension, IStatefulExtension
{
    private readonly ExtensionUpdaterService _service = new();

    public void SetStore(IExtensionStore store) => _service.AttachStore(store);

    public override void ConfigureServices(IServiceCollection services, ExtensionContext context)
    {
        services.AddSingleton(_service);
    }

    public override UIManifest GetUIManifest()
    {
        return ManifestBuilder()
            .WithRuntimeVersion("v1")
            .WithJsBundle("dist/bundle.js")
            .WithCssBundle("dist/bundle.css")
            .AddPage(
                route: "extension-updater",
                label: "Extension Updater",
                componentName: "ExtensionUpdaterPage",
                icon: "refresh-cw",
                showInNav: true,
                navOrder: 60)
            .Build();
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/ext/extension-updater");

        group.MapGet("/sources", async (CancellationToken ct) =>
        {
            var sources = await _service.GetSourcesAsync(ct);
            return Results.Ok(sources);
        }).RequireCovePermission("extensions.read");

        group.MapPost("/sources", async ([FromBody] ExtensionSourceEntry entry, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(entry.Url))
                return Results.BadRequest(new { message = "Source URL or GitHub owner/repo is required." });

            try
            {
                var saved = await _service.UpsertSourceAsync(entry, ct);
                return Results.Ok(saved);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireCovePermission("extensions.install");

        group.MapDelete("/sources/{sourceId}", async (string sourceId, CancellationToken ct) =>
        {
            var deleted = await _service.DeleteSourceAsync(sourceId, ct);
            return deleted ? Results.Ok(new { deleted = true }) : Results.NotFound();
        }).RequireCovePermission("extensions.install");

        group.MapPost("/sources/reset-defaults", async (CancellationToken ct) =>
        {
            var current = await _service.GetSourcesAsync(ct);
            var defaults = ExtensionUpdaterService.GetDefaultSources();
            foreach (var def in defaults)
            {
                if (!current.Any(s => string.Equals(s.Id, def.Id, StringComparison.OrdinalIgnoreCase)))
                    current.Insert(0, def);
            }
            await _service.SaveSourcesAsync(current, ct);
            return Results.Ok(current);
        }).RequireCovePermission("extensions.install");

        group.MapPost("/check", async ([FromQuery] bool? inspectStaticZips, CancellationToken ct) =>
        {
            var result = await _service.CheckSourcesAsync(inspectStaticZips ?? true, ct);
            return Results.Ok(result);
        }).RequireCovePermission("extensions.read");

        group.MapGet("/auth", async (CancellationToken ct) =>
        {
            var hasToken = await _service.HasGiteaTokenAsync(ct);
            return Results.Ok(new { hasGiteaToken = hasToken });
        }).RequireCovePermission("extensions.read");

        group.MapPost("/auth", async ([FromBody] GiteaAuthRequest body, CancellationToken ct) =>
        {
            await _service.SetGiteaTokenAsync(body.GiteaToken, ct);
            var hasToken = await _service.HasGiteaTokenAsync(ct);
            return Results.Ok(new { hasGiteaToken = hasToken });
        }).RequireCovePermission("extensions.install");

        group.MapPost("/download-proxy", async ([FromBody] DownloadProxyRequest body, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Url))
                return Results.BadRequest(new { message = "Download URL is required." });
            try
            {
                var (bytes, fileName) = await _service.DownloadPackageBytesAsync(body.Url, ct);
                return Results.File(bytes, "application/zip", fileName);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireCovePermission("extensions.install");

        group.MapGet("/local-package", async ([FromQuery] string sourceId, [FromQuery] string fileName, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(sourceId) || string.IsNullOrWhiteSpace(fileName))
                return Results.BadRequest(new { message = "sourceId and fileName are required." });
            try
            {
                var (bytes, safeName) = await _service.ReadLocalPackageBytesAsync(sourceId, fileName, ct);
                return Results.File(bytes, "application/zip", safeName);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireCovePermission("extensions.install");
    }
}

public sealed record GiteaAuthRequest(string? GiteaToken);
public sealed record DownloadProxyRequest(string Url);
