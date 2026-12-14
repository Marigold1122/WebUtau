namespace WebUtau.ServiceCore;

public sealed class ServiceRuntimeOptions {
    public const string SectionName = "WebUtau";
    public string DeploymentMode { get; set; } = "Local";
    public bool Internet => DeploymentMode.Equals("Internet", StringComparison.OrdinalIgnoreCase);
    private string? bind;
    public string BindUrl {
        get => bind ?? (Internet ? "http://0.0.0.0:38510" : "http://127.0.0.1:38510");
        set => bind = value;
    }
    public string GuestSessionSecret { get; set; } = "";
    public string GuestCookieName { get; set; } = "webutau_sid";
    public int GuestSessionDays { get; set; } = 30;
    public string MetricsToken { get; set; } = "";
    public string[] AllowedCorsOrigins { get; set; } = [];
    public string[] TrustedProxies { get; set; } = [];
    public bool TrustCloudflareConnectingIp { get; set; }
    public string[] AllowedVoicebankIds { get; set; } = [];
    public bool Allows(string id) => AllowedVoicebankIds.Length == 0 || AllowedVoicebankIds.Contains(id);
    private bool? upload, ai;
    public bool? EnableVoicebankUpload { get => !Internet && (upload ?? true); set => upload = value; }
    public bool? EnableLyricAI { get => ai ?? !Internet; set => ai = value; }
    private long? bytes;
    public long MaxMidiBytes { get => bytes ?? (Internet ? 2L : 50L) * 1024 * 1024; set => bytes = value; }
    public int MaxSongDurationSeconds { get; set; } = 600;
    public int MaxNoteCount { get; set; } = 5000;
    public int MaxVocalTracks { get; set; } = 1;
    public int MaxPitchDeviationPoints { get; set; } = 100_000;
    public int MaxEditCommandsPerRequest { get; set; } = 200;
    public int MaxActiveJobsPerGuest { get; set; } = 1;
    public int MaxQueuedJobsPerGuest { get; set; } = 1;
    public int MaxGlobalQueuedJobs { get; set; } = 16;
    public int JobRetentionHours { get; set; } = 1;
    public int EstimatedSecondsPerJob { get; set; } = 25;
    public int LyricAIDailyGlobalBudgetCalls { get; set; } = 200;
    public int LyricAIMaxOutputTokens { get; set; } = 2048;
    public int LyricAIMaxPromptChars { get; set; } = 8000;
    public string PostgresConnectionString { get; set; } = "";
    public string RedisConnectionString { get; set; } = "";
    public string S3Endpoint { get; set; } = "";
    public string S3Bucket { get; set; } = "webutau-artifacts";
    public string S3AccessKey { get; set; } = "";
    public string S3SecretKey { get; set; } = "";
    public string S3Region { get; set; } = "us-east-1";
    public bool S3ForcePathStyle { get; set; } = true;
    public string WorkerId { get; set; } = Environment.MachineName;
    public string WorkerAdminBindUrl { get; set; } = "http://0.0.0.0:38520";
    public bool RequireGpu { get; set; }
    public string? WarmupVoicebankId { get; set; }
    public int MaxHotProjects { get; set; } = 16;
    public int MaxConcurrentJobs { get; set; } = 2;
    public int MaxConcurrentPhraseRenders { get; set; } = 1;
    public int ShutdownGraceSeconds { get; set; } = 25;
}
