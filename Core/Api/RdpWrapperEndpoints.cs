using OpenStreamMS.Services.Session;
using OpenStreamMS.Services.Localization;

namespace OpenStreamMS.Core.Api;

public static class RdpWrapperEndpoints
{
    public static IEndpointRouteBuilder MapRdpWrapperApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/rdpwrap").WithTags("Multi-RDP");

        group.MapGet("/status", (RdpWrapperManager mgr) =>
                TypedResults.Ok(mgr.GetStatus()))
             .WithName("GetRdpWrapperStatus")
             .WithMetadata(new LocalizedOpenApiSummary("api.rdpwrap.status", "api.rdpwrap.status.description"));

        return app;
    }
}
