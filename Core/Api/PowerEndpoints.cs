using System.Diagnostics;
using Microsoft.AspNetCore.Http.HttpResults;
using OpenStreamMS.Services;
using OpenStreamMS.Services.Localization;

namespace OpenStreamMS.Core.Api;

public record PowerActionRequest(int? DelaySeconds = null, string? Message = null);

public record PowerResponse(string Action, int DelaySeconds, string? Message);

/// <summary>
/// Endpoints para apagar/reiniciar/cancelar el equipo desde el panel web.
/// Usa <c>shutdown.exe</c> de Windows; requiere SeShutdownPrivilege (el servicio
/// corre como SYSTEM, asi que la tiene).
/// </summary>
public static class PowerEndpoints
{
    private const int DefaultDelaySeconds = 10;
    private const int MaxDelaySeconds = 3600;

    public static IEndpointRouteBuilder MapPowerApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/power").WithTags("Power");

        group.MapPost("/shutdown", (PowerActionRequest? req) =>
                RunShutdown(isRestart: false, req))
             .WithName("PowerShutdown")
             .WithMetadata(new LocalizedOpenApiSummary("api.power.shutdown", "api.power.shutdown.description"))
             .WithDescription("Ejecuta `shutdown.exe /s /t <delay> /f`. Cancelable con /api/power/cancel mientras el countdown sigue activo.");

        group.MapPost("/restart", (PowerActionRequest? req) =>
                RunShutdown(isRestart: true, req))
             .WithName("PowerRestart")
             .WithMetadata(new LocalizedOpenApiSummary("api.power.restart", "api.power.restart.description"))
             .WithDescription("Ejecuta `shutdown.exe /r /t <delay> /f`. Cancelable con /api/power/cancel mientras el countdown sigue activo.");

        group.MapPost("/cancel", Cancel)
             .WithName("PowerCancel")
             .WithMetadata(new LocalizedOpenApiSummary("api.power.cancel"));

        return app;
    }

    /// <summary>Cancela un apagado o reinicio pendiente (también desde el HUD).</summary>
    internal static IResult Cancel()
    {
        var (ok, output) = RunShutdownExe("/a");
        if (ok)
        {
            Logger.Log(RequestCulture.T("power.cancelled"));
            return Results.Ok(new PowerResponse("cancel", 0, null));
        }
        // exit code 1116 = no hay shutdown pendiente. No es error real.
        Logger.Log(RequestCulture.T("power.noPending", output.Trim()));
        return Results.Ok(new PowerResponse("cancel-noop", 0, null));
    }

    internal static IResult RunShutdown(bool isRestart, PowerActionRequest? req)
    {
        var delay = ClampDelay(req?.DelaySeconds ?? DefaultDelaySeconds);
        var message = string.IsNullOrWhiteSpace(req?.Message)
            ? (isRestart ? RequestCulture.T("power.restartMessage") : RequestCulture.T("power.shutdownMessage"))
            : req!.Message!.Trim();

        var args = new List<string>
        {
            isRestart ? "/r" : "/s",
            "/t", delay.ToString(),
            "/f",
            "/c", message,
        };

        var (ok, output) = RunShutdownExe(args.ToArray());
        if (!ok)
        {
            Logger.Warning(RequestCulture.T("power.shutdownFailed", output.Trim()));
            return Results.Problem(
                title:  RequestCulture.T("power.failedToStart"),
                detail: output.Trim(),
                statusCode: 500);
        }

        Logger.Log(RequestCulture.T("power.scheduled", isRestart ? RequestCulture.T("power.restartMessage") : RequestCulture.T("power.shutdownMessage"), delay));
        return Results.Ok(new PowerResponse(
            isRestart ? "restart" : "shutdown", delay, message));
    }

    private static (bool ok, string output) RunShutdownExe(params string[] args)
    {
        var psi = new ProcessStartInfo("shutdown.exe")
        {
            UseShellExecute        = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        try
        {
            using var p = Process.Start(psi);
            if (p is null) return (false, RequestCulture.T("power.failedToLaunch"));

            var stdout = p.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            if (!p.WaitForExit(10_000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (false, RequestCulture.T("power.shutdownTimeout"));
            }

            var combined = string.Join(
                Environment.NewLine,
                new[] { stdout, stderr }.Where(s => !string.IsNullOrWhiteSpace(s)));
            return (p.ExitCode == 0, combined);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static int ClampDelay(int seconds) =>
        seconds < 0 ? 0 : seconds > MaxDelaySeconds ? MaxDelaySeconds : seconds;
}