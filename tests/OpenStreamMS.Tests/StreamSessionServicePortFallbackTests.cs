using OpenStreamMS.Core.Api;
using OpenStreamMS.Core.Helpers;
using OpenStreamMS.Services.StreamingHosts.Sunshine;

namespace OpenStreamMS.Tests;

/// <summary>
/// El aviso de que PlanPortsAsync falló y se usa el reparto de puertos de Sunshine: incluye
/// sesión y error, y solo se emite una vez por sesión y error aunque ClaimPorts se repita.
/// </summary>
public sealed class StreamSessionServicePortFallbackTests
{
    private static StreamSessionService Service() => new(new ServiceConfig(), new SunshineHostProvider());

    private static StreamSession Session(string name = "Sala") => new()
    {
        Name = name,
        SunshineStreamPort = 1000,
        StreamProtocol = StreamProtocol.Moonlight,
    };

    [Fact]
    public void FallbackWarningIsEmittedOncePerSessionAndError()
    {
        var service = Service();
        var session = Session();
        const string error = "Puerto base 1000 fuera de rango (se necesitan 995-1021).";

        var first = service.PortPlanFallbackWarning(session, error);
        Assert.NotNull(first);
        Assert.Contains(session.Name, first);
        Assert.Contains(error, first);
        Assert.Contains("reparto de puertos de Sunshine", first);
        Assert.Null(service.PortPlanFallbackWarning(session, error));

        var otherError = service.PortPlanFallbackWarning(session, "otro error");
        Assert.NotNull(otherError);
        Assert.Contains("otro error", otherError);
        Assert.Null(service.PortPlanFallbackWarning(session, "otro error"));

        Assert.NotNull(service.PortPlanFallbackWarning(Session("Otra"), error));
    }

    [Fact]
    public void FallbackWarningIsEmittedOnceWhenManyThreadsClaimAtOnce()
    {
        var service = Service();
        var session = Session();
        int emitted = 0;

        Parallel.For(0, 64, _ =>
        {
            if (service.PortPlanFallbackWarning(session, "fallo") is not null)
                Interlocked.Increment(ref emitted);
        });

        Assert.Equal(1, emitted);
    }
}
