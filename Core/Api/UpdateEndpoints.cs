using OpenStreamMS.Services.Localization;
using OpenStreamMS.Core.Helpers;
using OpenStreamMS.Services.Updates;

namespace OpenStreamMS.Core.Api;

/// <param name="CheckForUpdates">Mirar sola en GitHub si hay versión nueva al abrir el panel.</param>
/// <param name="Dismissed">Versión que no se vuelve a anunciar en la barra ("" = ninguna).</param>
public record UpdateSettingsRequest(bool? CheckForUpdates, string? Dismissed);

/// <param name="Version">Versión que el panel enseña como nueva; tiene que ser la última publicada.</param>
public record InstallUpdateRequest(string? Version);

/// <summary>Versión instalada y aviso de versiones nuevas (Acerca de y barra del panel).</summary>
public static class UpdateEndpoints
{
    public static IEndpointRouteBuilder MapUpdateApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/updates").WithTags("Updates");

        group.MapGet("/", async (UpdateChecker u) => TypedResults.Ok(await u.CheckAsync()))
             .WithMetadata(new LocalizedOpenApiSummary("api.updates.status"));

        group.MapPost("/check", async (UpdateChecker u) => TypedResults.Ok(await u.CheckAsync(force: true)))
             .WithMetadata(new LocalizedOpenApiSummary("api.updates.check"));

        group.MapPut("/settings", (UpdateSettingsRequest req, ServiceConfig cfg, UpdateChecker u) =>
             {
                 var dismissed = req.Dismissed?.Trim();
                 if (dismissed is not null && dismissed.Length > 0 && AppVersion.Parse(dismissed) is null)
                     return Results.BadRequest();
                 bool changed = false;
                 if (req.CheckForUpdates is { } on && on != cfg.CheckForUpdates) { cfg.CheckForUpdates = on; changed = true; }
                 if (dismissed is not null && dismissed != cfg.UpdateDismissed) { cfg.UpdateDismissed = dismissed; changed = true; }
                 if (changed) cfg.Save();
                 return Results.Ok(u.Status());
             })
             .WithMetadata(new LocalizedOpenApiSummary("api.updates.settings"));

        group.MapPost("/install", (InstallUpdateRequest req, UpdateInstaller installer) =>
                 installer.Start(req.Version) is { } error
                     ? Results.Conflict(new { error })
                     : Results.Accepted("/api/updates/install", installer.Status))
             .WithMetadata(new LocalizedOpenApiSummary("api.updates.install"));

        group.MapGet("/install", (UpdateInstaller installer) => TypedResults.Ok(installer.Status))
             .WithMetadata(new LocalizedOpenApiSummary("api.updates.installStatus"));

        return app;
    }
}
