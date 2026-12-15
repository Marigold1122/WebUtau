using DiffSingerApi.Services;
using DiffSingerWorker;
using Serilog;
using WebUtau.ServiceCore;

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console()
    .CreateLogger();

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseSerilog();
var options = builder.Configuration.GetSection(ServiceRuntimeOptions.SectionName).Get<ServiceRuntimeOptions>() ?? new();
options.DeploymentMode = "Internet";
builder.WebHost.UseUrls(options.WorkerAdminBindUrl);
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(options.ShutdownGraceSeconds + 10));
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<ServiceMetrics>();
builder.Services.AddSingleton<PostgresJobRepository>();
builder.Services.AddSingleton<RedisJobCoordinator>();
builder.Services.AddSingleton<S3ArtifactStore>();
builder.Services.AddSingleton<SynthesisService>(_ => {
    var root = Directory.CreateTempSubdirectory("webutau-").FullName;
    builder.Configuration["OutputPath"] = root;
    builder.Configuration["UploadsPath"] = root;
    builder.Configuration["MaxConcurrentPhraseRenders"] = options.MaxConcurrentPhraseRenders.ToString();
    builder.Configuration["MaxConcurrentJobs"] = options.MaxConcurrentJobs.ToString();
    return new SynthesisService(builder.Configuration);
});
builder.Services.AddSingleton<InferenceWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<InferenceWorker>());
var app = builder.Build();
app.MapManagement(app.Services.GetRequiredService<InferenceWorker>().ReadyAsync);
app.Run();
