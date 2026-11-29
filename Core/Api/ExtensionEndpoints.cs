using Microsoft.AspNetCore.StaticFiles;
using OpenStreamMS.Services.Extensions;
using OpenStreamMS.Services.Localization;

namespace OpenStreamMS.Core.Api;

public record ExtensionInstallRequest(string Token, string Sha256, bool Replace = false);
public record ExtensionEnableRequest(bool Enabled);
public record CatalogAddRequest(string Url);
public record ExtensionLogResponse(string[] Lines);

public static class ExtensionEndpoints
{
    public static IEndpointRouteBuilder MapExtensionApi(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/extensions").WithTags("Extensions");

        g.MapGet("", (ExtensionManager m) => TypedResults.Ok(m.GetAll()))
         .WithMetadata(new LocalizedOpenApiSummary("api.extensions.list"));

        g.MapGet("/operation/log", (ExtensionManager m) => TypedResults.Ok(new ExtensionLogResponse(m.GetOperationLog())))
         .WithMetadata(new LocalizedOpenApiSummary("api.extensions.operationLog"));

        g.MapPost("/preview", (PreviewRequest req, ExtensionManager m, CancellationToken ct) =>
                Guard(async () => Results.Ok(await m.PreviewAsync(req, ct))))
         .WithMetadata(new LocalizedOpenApiSummary("api.extensions.preview", "api.extensions.preview.description"));

        g.MapPost("/install", (ExtensionInstallRequest req, ExtensionManager m) =>
                Guard(() => { m.StartInstall(req.Token, req.Sha256, req.Replace); return Task.FromResult(Results.Accepted("/api/extensions")); }))
         .WithMetadata(new LocalizedOpenApiSummary("api.extensions.install"));

        g.MapPost("/{id}/uninstall", (string id, ExtensionManager m) =>
                Guard(() => { m.StartUninstall(id); return Task.FromResult(Results.Accepted("/api/extensions")); }))
         .WithMetadata(new LocalizedOpenApiSummary("api.extensions.uninstall"));

        g.MapPost("/{id}/enabled", (string id, ExtensionEnableRequest req, ExtensionManager m) =>
                Guard(() => { m.SetEnabled(id, req.Enabled); return Task.FromResult(Results.NoContent()); }))
         .WithMetadata(new LocalizedOpenApiSummary("api.extensions.enabled"));

        g.MapPost("/{id}/detect", (string id, ExtensionManager m) =>
                Guard(() => Task.FromResult(Results.Ok(new { installed = m.Recheck(id) }))))
         .WithMetadata(new LocalizedOpenApiSummary("api.extensions.detect"));

        g.MapGet("/{id}/update", (string id, ExtensionManager m, CancellationToken ct) =>
                Guard(async () => Results.Ok(await m.CheckUpdateAsync(id, ct))))
         .WithMetadata(new LocalizedOpenApiSummary("api.extensions.update"));

        g.MapGet("/{id}/log", (string id, ExtensionManager m) => TypedResults.Ok(new ExtensionLogResponse(m.GetLog(id))))
         .WithMetadata(new LocalizedOpenApiSummary("api.extensions.log"));

        // Iconos: imágenes de terceros. Con "sandbox" y nosniff, un SVG abierto fuera de un <img>
        // no puede ejecutar nada con el origen del panel.
        g.MapGet("/{id}/icon", (string id, HttpContext ctx, ExtensionManager m) =>
        {
            var file = m.ResolveIconFile(id);
            if (file is null) return Results.NotFound();
            IconHeaders(ctx);
            return Results.File(file, ExtensionFormat.IconContentType(file));
        }).WithMetadata(new LocalizedOpenApiSummary("api.extensions.icon"));

        g.MapGet("/catalogs/icon", async (string url, int index, HttpContext ctx, ExtensionManager m, CancellationToken ct) =>
        {
            var icon = await m.GetCatalogIconAsync(url, index, ct);
            if (icon is not { } i) return Results.NotFound();
            IconHeaders(ctx);
            return Results.Bytes(i.Bytes, i.ContentType);
        }).WithMetadata(new LocalizedOpenApiSummary("api.extensions.catalogIcon"));

        g.MapGet("/catalogs", (bool? refresh, ExtensionManager m, CancellationToken ct) =>
                Guard(async () => Results.Ok(await m.GetCatalogsAsync(refresh == true, ct))))
         .WithMetadata(new LocalizedOpenApiSummary("api.extensions.catalogs"));

        g.MapPost("/catalogs", (CatalogAddRequest req, ExtensionManager m, CancellationToken ct) =>
                Guard(async () => Results.Ok(await m.AddCatalogAsync(req.Url, ct))))
         .WithMetadata(new LocalizedOpenApiSummary("api.extensions.addCatalog"));

        g.MapDelete("/catalogs", (string url, ExtensionManager m) =>
                Guard(() => { m.RemoveCatalog(url); return Task.FromResult(Results.NoContent()); }))
         .WithMetadata(new LocalizedOpenApiSummary("api.extensions.removeCatalog"));

        // Pestañas: ficheros estáticos del paquete, con un token en la ruta (ver ResolvePanelFile).
        // La CSP "sandbox" aísla la página aunque se abra fuera del iframe del panel.
        var types = new FileExtensionContentTypeProvider();
        app.MapGet("/ext/{id}/{token}/{**path}", (string id, string token, string? path, HttpContext ctx, ExtensionManager m) =>
        {
            var file = m.ResolvePanelFile(id, token, path ?? "");
            if (file is null) return Results.NotFound();
            var h = ctx.Response.Headers;
            h["X-Frame-Options"] = "SAMEORIGIN";
            h["Content-Security-Policy"] =
                "sandbox allow-scripts allow-forms allow-popups allow-downloads; frame-ancestors 'self'";
            h["Cache-Control"] = "no-cache";
            h["Cross-Origin-Resource-Policy"] = "same-origin";
            if (!types.TryGetContentType(file, out var type)) type = "application/octet-stream";
            return Results.File(file, type);
        }).ExcludeFromDescription();

        return app;
    }

    static void IconHeaders(HttpContext ctx)
    {
        var h = ctx.Response.Headers;
        h["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
        h["X-Content-Type-Options"] = "nosniff";
        h["Cross-Origin-Resource-Policy"] = "same-origin";
        // La URL lleva la versión (?v=), así que puede guardarse.
        h["Cache-Control"] = "private, max-age=86400";
    }

    /// <summary>Errores esperables → 400/409/502 con el mensaje (ya traducido), no un 500.</summary>
    static async Task<IResult> Guard(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (ExtensionException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict); }
        catch (GitHubException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway); }
        catch (HttpRequestException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway); }
        catch (ExtensionFormatException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest); }
        catch (TaskCanceledException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status504GatewayTimeout); }
    }
}
