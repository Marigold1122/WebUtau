using DiffSingerApi.Models;
using DiffSingerApi.Services;
using Microsoft.Extensions.Configuration;
using OpenUtau.Core.DiffSinger;
using Xunit;

namespace DiffSingerApi.Tests;

public sealed class EngineLifecycleTests : IDisposable {
    private readonly string root = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(root, true);

    private SynthesisService CreateService() => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> {
            ["OutputPath"] = root,
            ["UploadsPath"] = root,
            ["VoicebanksPath"] = root,
        }).Build());

    [Fact]
    public void ModelPathsStayWithinSingerRoot() {
        var module = Path.Combine(root, "dsdur");
        Assert.Equal(Path.Combine(root, "dsvariance", "a.onnx"),
            DiffSingerUtils.ResolvePathWithinRoot(module, "../dsvariance/a.onnx", root));
        Assert.Equal(root, DiffSingerUtils.ResolvePathWithinRoot(module, "..", root));
        foreach (var path in new[] { "../../escape.onnx", @"..\..\escape.onnx", root + "2/escape.onnx" }) {
            Assert.Throws<InvalidDataException>(() => DiffSingerUtils.ResolvePathWithinRoot(module, path, root));
        }
    }

    [Fact]
    public void LinkCannotRedirectModelOutsideSingerRoot() {
        if (OperatingSystem.IsWindows()) return;
        var bank = Directory.CreateDirectory(Path.Combine(root, "bank")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(bank, "models"), root);
        Assert.Throws<InvalidDataException>(() =>
            DiffSingerUtils.ResolvePathWithinRoot(bank, "models/model.onnx", bank));
    }

    [Fact]
    public void CompletedHotProjectAllowsConsecutiveImmediateEdits() {
        var path = Path.Combine(root,"hot_p0.wav");
        using (var writer = new NAudio.Wave.WaveFileWriter(path,new NAudio.Wave.WaveFormat(44100,16,1)))
            writer.WriteSample(0.25f);
        var service = CreateService();
        var job = new SynthesisJob {
            JobId = "hot", AllPhrases = [null!],
            Phrases = [new() { Status = "completed", OutputPath = path, DurationMs = 10 }]
        };
        job.RenderedSet.Add(0);
        for (int i = 0; i < 2; i++) {
            service.RenderPhrases(job,job.AllPhrases,null!);
            Assert.Equal("completed",job.Status);
            using var scope = service.BeginEdit(job,0);
            Assert.True(job.CurrentPhraseQuietGate.IsSet);
        }
        job.CurrentPhraseQuietGate.Reset();
        Assert.Throws<OperationCanceledException>(() =>
            service.RenderPhrases(job,job.AllPhrases,null!,new CancellationToken(true)));
        Assert.True(job.CurrentPhraseQuietGate.IsSet);
    }

    [Fact]
    public void BusyRenderRejectsEditAndRestoresGate() {
        var service = CreateService();
        var job = new SynthesisJob { Status = "rendering" };
        job.CurrentPhraseQuietGate.Reset();
        var error = Assert.Throws<EditNotesRejectedException>(() => service.BeginEdit(job, 0));
        Assert.Equal("当前任务正在渲染中，请稍后重试", error.Message);
        Assert.True(job.RenderGate.IsSet);
        Assert.Equal(1, job.EditLock.CurrentCount);
        Assert.Equal(0, job.Revision);
        Assert.Equal("rendering", job.Status);
    }

    [Fact]
    public async Task ConcurrentSpeakerReadsPublishOneArrayAndCloseFile() {
        var file = Path.Combine(root, "soft.emb");
        File.WriteAllBytes(file, new byte[8]);
        var manager = new DiffSingerSpeakerEmbedManager(new DsConfig {
            speakers = new() { "soft" }, hiddenSize = 2,
        }, root);
        var results = await Task.WhenAll(Enumerable.Range(0, 32)
            .Select(_ => Task.Run(() => manager.getSpeakerEmbeds())));
        Assert.NotNull(results[0]);
        Assert.All(results, value => Assert.Same(results[0], value));
        using var exclusive = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<InvalidDataException>(() => manager.loadSpeakerEmbed("../escape"));
    }

    [Fact]
    public async Task EditRefreshesHeartbeatAndBindsRenderToJobCancellation() {
        var service = CreateService();
        var job = new SynthesisJob {
            Status = "completed", Revision = 3, LastHeartbeatAt = DateTime.UnixEpoch,
            CompletedAt = DateTime.UnixEpoch, AllPhrases = new(), Phrases = new(),
        };
        job.RenderGate.Reset();
        var before = DateTime.UtcNow;
        service.TransitionToBackgroundRenderPhase(job, 1, 1);
        var task = job.ActiveRenderTask;
        try {
            Assert.NotNull(task);
            Assert.NotNull(job.RenderLoopCts);
            Assert.Equal(4, job.Revision);
            Assert.True(job.LastHeartbeatAt >= before);
            Assert.Null(job.CompletedAt);
            Assert.Equal("rendering", job.Status);
        } finally {
            job.JobCts.Cancel();
            if (task != null) await task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.NotNull(job.CompletedAt);
        Assert.Null(job.RenderLoopCts);
    }

    [Theory]
    [InlineData("completed", "failed", "partial_failed")]
    [InlineData("failed", "failed", "failed")]
    [InlineData("completed", "completed", "partial_failed")]
    public void MissingOrFailedAudioNeverCompletes(string first, string second, string expected) {
        var job = new SynthesisJob {
            JobId = "sample",
            Phrases = new() { new() { Status = first }, new() { Status = second } },
            OutputPath = "old.wav",
        };
        CreateService().CompleteRender(job);
        Assert.Equal(expected, job.Status);
        Assert.NotNull(job.CompletedAt);
        Assert.Null(job.OutputPath);
        Assert.NotNull(job.Error);
    }

    [Fact]
    public void SuccessfulMergeReplacesPriorOutputAndLeavesNoTemporaryFile() {
        var input = Path.Combine(root, "sample_p0.wav");
        var output = Path.Combine(root, "sample.wav");
        using (var writer = new NAudio.Wave.WaveFileWriter(input, new NAudio.Wave.WaveFormat(44100, 16, 1))) {
            writer.WriteSample(0.25f);
        }
        File.WriteAllText(output, "旧音频");
        var job = new SynthesisJob {
            JobId = "sample",
            Phrases = new() { new() { Status = "completed", OutputPath = input, DurationMs = 10 } },
        };
        CreateService().CompleteRender(job);
        Assert.Equal("completed", job.Status);
        Assert.Equal(output, job.OutputPath);
        Assert.NotNull(job.CompletedAt);
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        using var reader = new NAudio.Wave.WaveFileReader(output);
        Assert.True(reader.Length > 0);
    }

    [Fact]
    public async Task DeleteWaitsForOutstandingWritesBeforeCleanup() {
        var service = CreateService();
        var id = service.EnqueueJob(Path.Combine(root, "sample.mid"), "sample", "ZH");
        var job = service.GetJob(id)!;
        var path = Path.Combine(root, id + ".wav");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        job.ActiveRenderTask = Task.Run(async () => {
            await release.Task;
            File.WriteAllText(path, "延迟写入");
        });
        Assert.True(service.DeleteJob(id));
        Assert.True(job.JobCts.IsCancellationRequested);
        release.SetResult();
        await service.StopAsync(CancellationToken.None);
        Assert.True(job.ActiveRenderTask.IsCompletedSuccessfully);
        Assert.False(File.Exists(path));
    }
}
