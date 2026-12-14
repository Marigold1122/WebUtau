using System.Net;
using System.Security.Cryptography;
using System.Text;
using WebUtau.ServiceCore;

namespace DiffSingerApi.Services;

public static class Management {
    public static void MapManagement(this WebApplication app, Func<Task<bool>> ready) {
        var options = app.Services.GetRequiredService<ServiceRuntimeOptions>();
        var metrics = app.Services.GetRequiredService<ServiceMetrics>();
        app.Use(async (ctx, next) => {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            try { await next(); }
            finally {
                metrics.Increment("requests");
                metrics.Observe("request_duration", System.Diagnostics.Stopwatch.GetElapsedTime(start));
            }
        });
        app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
        app.MapGet("/readyz", async () => {
            try {
                if (await ready()) return Results.Ok(new { status = "ready" });
            } catch (Exception) { metrics.Increment("readiness_failures"); }
            return Results.StatusCode(503);
        });
        app.MapGet("/metrics", (HttpContext ctx) => {
            var ip = ctx.Connection.RemoteIpAddress;
            var token = ctx.Request.Headers["X-Metrics-Token"].ToString();
            if ((ip == null || !IPAddress.IsLoopback(ip)) &&
                (string.IsNullOrWhiteSpace(options.MetricsToken) || !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(options.MetricsToken)))) return Results.NotFound();
            return Results.Text(metrics.Export(), "text/plain; version=0.0.4");
        });
    }
}
