using Microsoft.AspNetCore.Http.HttpResults;
using OpenStreamMS.Services.Drivers;
using OpenStreamMS.Services.Localization;

namespace OpenStreamMS.Core.Api;

public record DriverLogResponse(string[] Lines, bool Busy, string? LastAction);

public static class DriverEndpoints
{
    public static IEndpointRouteBuilder MapDriverApis(this IEndpointRouteBuilder app)
    {
        app.MapDriverApi<ViGEmBusManager>("vigembus");
        app.MapDriverApi<HidHideManager>("hidhide");
        return app;
    }

    private static void MapDriverApi<TManager>(this IEndpointRouteBuilder app, string route)
        where TManager : NefariusDriverManager
    {
        string name = typeof(TManager).Name.Replace("Manager", "");
        var group = app.MapGroup($"/api/{route}").WithTags(name);

        string statusDescriptionKey = route == "vigembus"
            ? "api.drivers.vigembus.status.description"
            : "api.drivers.hidhide.status.description";

        group.MapGet("/status", (TManager mgr) =>
                TypedResults.Ok(mgr.GetStatus()))
             .WithName($"Get{name}Status")
             .WithMetadata(new LocalizedOpenApiSummary("api.drivers.status.summary", statusDescriptionKey));

        group.MapGet("/log", (TManager mgr) =>
                TypedResults.Ok(new DriverLogResponse(mgr.GetLog(), mgr.IsBusy, mgr.GetStatus().LastAction)))
             .WithName($"Get{name}Log")
             .WithMetadata(new LocalizedOpenApiSummary("api.drivers.log.summary", "api.drivers.log.description"));

        group.MapPost("/install", (TManager mgr) => Run(mgr, route, mgr.InstallAsync))
             .WithName($"Install{name}")
             .WithMetadata(new LocalizedOpenApiSummary("api.drivers.install.summary", "api.drivers.install.description"));

        group.MapPost("/uninstall", (TManager mgr) => Run(mgr, route, mgr.UninstallAsync))
             .WithName($"Uninstall{name}")
             .WithMetadata(new LocalizedOpenApiSummary("api.drivers.uninstall.summary", "api.drivers.uninstall.description"));
    }

    private static Results<Accepted, BadRequest<string>> Run(
        NefariusDriverManager mgr, string route, Func<CancellationToken, Task> op)
    {
        if (mgr.IsBusy)
            return TypedResults.BadRequest(RequestCulture.T("driver.operationInProgress", mgr.Name));

        _ = Task.Run(() => op(CancellationToken.None));
        return TypedResults.Accepted($"/api/{route}/status");
    }
}