using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using DiffSingerApi.Controllers;
using WebUtau.ServiceCore;

namespace DiffSingerApi.Services;

public sealed class DeploymentControllers(bool internet) : IApplicationModelConvention {
    public void Apply(ApplicationModel model) {
        var excluded = internet ? typeof(SynthesisController) : typeof(InternetController);
        foreach (var controller in model.Controllers.Where(c => c.ControllerType.AsType() == excluded).ToList())
            model.Controllers.Remove(controller);
    }
}

public sealed class GuestSessionMiddleware(RequestDelegate next) {
    public async Task InvokeAsync(HttpContext ctx, GuestSessionSigner signer, ServiceRuntimeOptions options) {
        var now = DateTimeOffset.UtcNow;
        if (!signer.TryValidate(ctx.Request.Cookies[options.GuestCookieName], now, out var id)) {
            var ttl = TimeSpan.FromDays(options.GuestSessionDays);
            var token = signer.Issue(now, ttl);
            if (!signer.TryValidate(token, now, out id)) throw new InvalidOperationException("游客会话有效期无效");
            ctx.Response.Cookies.Append(options.GuestCookieName, token, new CookieOptions {
                HttpOnly = true, Secure = ctx.Request.IsHttps, Path = "/", MaxAge = ttl,
                SameSite = ctx.Request.IsHttps && options.AllowedCorsOrigins.Length > 0 ? SameSiteMode.None : SameSiteMode.Lax
            });
        }
        ctx.Items["GuestId"] = id;
        await next(ctx);
    }
}

public static class Gateway {
    public static void UseTrustedHeaders(this IApplicationBuilder app, ServiceRuntimeOptions options) {
        if (options.TrustedProxies.Length == 0) return;
        var headers = new ForwardedHeadersOptions {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardLimit = 1
        };
        headers.KnownNetworks.Clear();
        headers.KnownProxies.Clear();
        foreach (var proxy in options.TrustedProxies) {
            var parts = proxy.Split('/');
            var ip = IPAddress.Parse(parts[0]);
            if (parts.Length == 1) headers.KnownProxies.Add(ip);
            else headers.KnownNetworks.Add(new Microsoft.AspNetCore.HttpOverrides.IPNetwork(ip, int.Parse(parts[1])));
        }
        if (options.TrustCloudflareConnectingIp) {
            app.Use(async (ctx, next) => {
                var ip = ctx.Connection.RemoteIpAddress;
                if (ip?.IsIPv4MappedToIPv6 == true) ip = ip.MapToIPv4();
                if (ip != null && (headers.KnownProxies.Contains(ip) || headers.KnownNetworks.Any(n => n.Contains(ip))) &&
                    IPAddress.TryParse(ctx.Request.Headers["CF-Connecting-IP"].ToString(), out var client))
                    ctx.Request.Headers["X-Forwarded-For"] = client.ToString();
                await next();
            });
        }
        app.UseForwardedHeaders(headers);
    }

    public static string ClientIp(HttpContext ctx) {
        var ip = ctx.Connection.RemoteIpAddress;
        return (ip?.IsIPv4MappedToIPv6 == true ? ip.MapToIPv4() : ip)?.ToString() ?? "unknown";
    }
}
