using System.Net;
using DiffSingerApi.Controllers;
using DiffSingerApi.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc;
using WebUtau.ServiceCore;
using Xunit;

namespace DiffSingerApi.Tests;

public sealed class InternetServiceTests {
    private static ServiceRuntimeOptions Internet() => new() { DeploymentMode = "Internet" };

    [Fact]
    public void SessionRejectsTamperingAndExpiry() {
        var signer = new GuestSessionSigner(new string('密',32));
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var token = signer.Issue(now,TimeSpan.FromSeconds(10));
        Assert.True(signer.TryValidate(token,now,out var id));
        Assert.Matches("^[0-9a-f]{32}$",id);
        Assert.False(signer.TryValidate(token[..^1]+(token[^1]=='a' ? "b" : "a"),now,out _));
        Assert.False(signer.TryValidate(token.Replace(id,Guid.NewGuid().ToString("N")),now,out _));
        Assert.False(signer.TryValidate(token,now.AddSeconds(10),out _));
        Assert.False(signer.TryValidate(null,now,out _));
    }

    [Fact]
    public void DeploymentDefaults() {
        var options = new ServiceRuntimeOptions();
        Assert.Equal("Local",options.DeploymentMode);
        Assert.True(options.EnableVoicebankUpload);
        Assert.True(options.EnableLyricAI);
        Assert.Equal("http://127.0.0.1:38510",options.BindUrl);
        Assert.Equal(50*1024*1024,options.MaxMidiBytes);
        options.EnableVoicebankUpload = true;
        options.DeploymentMode = "Internet";
        Assert.False(options.EnableVoicebankUpload);
        Assert.False(options.EnableLyricAI);
        Assert.Empty(options.AllowedCorsOrigins);
        Assert.Empty(options.TrustedProxies);
        Assert.Equal("http://0.0.0.0:38510",options.BindUrl);
        Assert.Equal(2*1024*1024,options.MaxMidiBytes);
    }

    [Fact]
    public void MidiBudgetsUseTempoMap() {
        // 480 PPQ，四分音符时长 1.5 秒。
        var bytes = Convert.FromHexString("4D546864000000060000000101E04D54726B0000001400FF510316E36000903C648360803C0000FF2F00");
        var options = Internet();
        var validator = new MidiBudgetValidator(options);
        Assert.Null(validator.Validate(bytes));
        options.MaxSongDurationSeconds = 1;
        Assert.Equal("song_too_long",validator.Validate(bytes));
        options.MaxNoteCount = 0;
        Assert.Equal("too_many_notes",validator.Validate(bytes));
        options.MaxMidiBytes = bytes.Length-1;
        Assert.Equal("midi_too_large",validator.Validate(bytes));
        Assert.Equal("empty_midi",validator.Validate(Array.Empty<byte>()));
    }

    [Fact]
    public void UntrustedForwardedHeadersCannotChangeIp() {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:192.0.2.8");
        ctx.Request.Headers["X-Forwarded-For"] = "198.51.100.1, 192.0.2.1";
        ctx.Request.Headers["CF-Connecting-IP"] = "198.51.100.1";
        Assert.Equal("192.0.2.8",Gateway.ClientIp(ctx));
    }

    [Theory]
    [InlineData("192.0.2.4", false, "192.0.2.4")]
    [InlineData("192.0.2.4", true, "192.0.2.4")]
    [InlineData("10.0.0.7", false, "192.0.2.9")]
    [InlineData("10.0.0.7", true, "192.0.2.10")]
    public async Task OnlyTrustedPeerCanSupplyClientIp(string peer, bool trustCloudflare, string expected) {
        var options = Internet();
        options.TrustedProxies = ["10.0.0.0/24"];
        options.TrustCloudflareConnectingIp = trustCloudflare;
        await using var provider = new ServiceCollection().AddLogging().BuildServiceProvider();
        var app = new ApplicationBuilder(provider);
        app.UseTrustedHeaders(options);
        var ctx = new DefaultHttpContext { RequestServices = provider };
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        ctx.Request.Headers["X-Forwarded-For"] = "198.51.100.1, 192.0.2.9";
        ctx.Request.Headers["CF-Connecting-IP"] = "192.0.2.10";
        await app.Build()(ctx);
        Assert.Equal(expected,Gateway.ClientIp(ctx));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyOneSynthesisControllerIsRoutable(bool internet) {
        var services = new ServiceCollection().AddLogging();
        services.AddControllers(mvc => mvc.Conventions.Add(new DeploymentControllers(internet)))
            .AddApplicationPart(typeof(SynthesisController).Assembly);
        await using var provider = services.BuildServiceProvider();
        var actions = provider.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items
            .OfType<ControllerActionDescriptor>().Where(a => a.ControllerTypeInfo.AsType() == typeof(SynthesisController)
                || a.ControllerTypeInfo.AsType() == typeof(InternetController)).ToList();
        Assert.NotEmpty(actions);
        Assert.All(actions,a => Assert.Equal(internet ? typeof(InternetController) : typeof(SynthesisController),a.ControllerTypeInfo.AsType()));
        if (internet) Assert.All(actions, a => Assert.Contains(a.FilterDescriptors,
            f => f.Filter.GetType().Name == "ControllerActionFilter"));
        Assert.Single(actions,a => a.AttributeRouteInfo?.Template == "api/synthesize");
    }

    [Fact]
    public void MetricsAreAtomicAndUseInvariantDecimals() {
        var metrics = new ServiceMetrics();
        Parallel.For(0,100,i => metrics.Increment("jobs"));
        metrics.Observe("render",TimeSpan.FromMilliseconds(125));
        var text = metrics.Export();
        Assert.Contains("# TYPE webutau_jobs_total counter\nwebutau_jobs_total 100\n",text);
        Assert.Contains("webutau_render_seconds_count 1\n",text);
        Assert.Contains("webutau_render_seconds_sum 0.125\n",text);
    }

    [Fact]
    public async Task InternetRejectsUploadBeforeOpeningFile() {
        var controller = new VoicebankController(runtime:Internet());
        var result = Assert.IsType<StatusCodeResult>(await controller.Upload(null!));
        Assert.Equal(403,result.StatusCode);
    }
}
