extern alias worker;

using System.Text.Json;
using DiffSingerApi.Controllers;
using DiffSingerApi.Services;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Ustx;
using WebUtau.ServiceCore;
using Xunit;
using Worker = worker::DiffSingerWorker.InferenceWorker;
using Execution = worker::DiffSingerWorker.RenderExecution;

namespace DiffSingerApi.Tests;

public sealed class BackendRecoveryTests {
    private static InternetJobRecord Pending() => new("job","owner","a",null,"input",null) {
        PreviousStatus = "completed", OutputKey = "mix", Revision = 3,
        Pending = new("job",4,"pitch",JsonSerializer.SerializeToElement(new { }))
    };

    [Fact]
    public void PitchHasIndependentLimit() {
        var options = new ServiceRuntimeOptions();
        Assert.False(InternetController.OverBudget(options,"pitch",100_000));
        Assert.True(InternetController.OverBudget(options,"pitch",100_001));
        options.MaxPitchDeviationPoints = 5000;
        Assert.True(InternetController.OverBudget(options,"pitch",5001));
        foreach (var type in new[] { "edit_notes","note_params","phoneme_timing" }) {
            Assert.False(InternetController.OverBudget(options,type,200));
            Assert.True(InternetController.OverBudget(options,type,201));
        }
    }

    [Fact]
    public void TimeoutOnlyRestoresMatchingAttempt() {
        var job = Pending();
        var id = job.Pending!.CommandId;
        var claimed = job with { Status = "preparing", Version = 2 };
        var restored = claimed.RestoreEdit(id,true)!;
        Assert.Equal("completed",restored.Status);
        Assert.Equal("mix",restored.OutputKey);
        Assert.Equal(3,restored.Revision);
        Assert.Null(restored.Pending);
        Assert.Null(Pending().RestoreEdit(id,true));
        Assert.Null((claimed with { Pending = null, Revision = 4 }).RestoreEdit(id,true));
        var api = new InternetSynthesisCoordinator(null!,null!,null!,new(),new());
        var response = JsonSerializer.SerializeToElement(new { ok = true });
        Assert.Equal(response,api.Resolve(job,new("applied",response,null)).Job!.EditResponse);
        Assert.Equal("edit_timeout",api.Resolve(job,new("expired",null,null)).Rejection!.Code);
        Assert.Equal("edit_rejected",api.Resolve(job,new("failed",null,"edit_rejected")).Job!.EditError);
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public async Task ReconcileLostEnqueueOrExpire(bool edit,bool expired) {
        var job = Pending();
        if (!edit) job = job with { Pending = null };
        var events = new List<string>();
        await Worker.RecoverAsync(job,expired,
            j => { events.Add("queue"); return Task.FromResult<QueueRejection?>(new("job_busy",1)); },
            (j,e) => { events.Add("abort"); return Task.FromResult(j.RestoreEdit(j.Pending!.CommandId,e)); },
            c => { Assert.Equal(job.Pending,c); events.Add("drop"); return Task.CompletedTask; },
            j => { Assert.Null(j.Pending); events.Add("publish"); return Task.CompletedTask; });
        Assert.Equal(expired ? new[] { "abort","drop","publish" } : new[] { "queue" },events);
    }

    [Fact]
    public async Task InitializationRetriesTransientFailuresOnlyAndStopsAtTwelve() {
        var waits = new List<double>();
        Task Delay(TimeSpan delay,CancellationToken token) { waits.Add(delay.TotalSeconds); return Task.CompletedTask; }
        var attempts = 0;
        await Worker.InitializeAsync(() => ++attempts < 6 ? throw new TimeoutException() : Task.CompletedTask,default,Delay);
        Assert.Equal(new double[] { 2,4,8,15,15 },waits);
        attempts = 0;
        await Assert.ThrowsAsync<TimeoutException>(() => Worker.InitializeAsync(() => {
            attempts++;
            throw new TimeoutException();
        },default,Delay));
        Assert.Equal(12,attempts);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Worker.InitializeAsync(() => {
            attempts++;
            throw new InvalidOperationException();
        },default,Delay));
        Assert.Equal(13,attempts);
    }

    [Fact]
    public void WorkerCatalogCombinesOnlyAllowedSingersAndRoutesLocally() {
        PublishedVoicebank[] a = [new("a","甲"),new("x","其他","Classic")];
        PublishedVoicebank[] b = [new("b","乙"),new("c","丙")];
        var result = RedisJobCoordinator.MergeVoicebanks(new() { AllowedVoicebankIds = ["a","b","x"] },
            [..a,..b,..a]);
        Assert.Equal(new[] { "a","b" },result.Select(v => v.Id));
        Assert.True(Worker.Supports(a,Pending()));
        Assert.False(Worker.Supports(b,Pending()));
    }

    [Fact]
    public void MoveCountsOriginalDurationAndPartOffset() {
        var part = new UVoicePart { position = 200 };
        var note = UNote.Create();
        note.position = 500;
        note.duration = 300;
        part.notes.Add(note);
        var options = new ServiceRuntimeOptions { MaxSongDurationSeconds = 1 };
        Execution.ValidateBudget([part],options,t => t);
        note.position++;
        Assert.Throws<InvalidDataException>(() => Execution.ValidateBudget([part],options,t => t));
        options.MaxNoteCount = 0;
        Assert.Throws<InvalidDataException>(() => Execution.ValidateBudget([part],options,t => 0));
    }

    private sealed class Session : IDisposable {
        public int Disposals;
        public void Dispose() => Disposals++;
    }

    [Fact]
    public void CacheRetiresReplacedAndLeastRecentlyUsedSessionsAfterUse() {
        var dir = Directory.CreateTempSubdirectory();
        try {
            string Write(string name,string data) {
                var path = Path.Combine(dir.FullName,name);
                File.WriteAllText(path,data);
                return path;
            }
            var created = new List<Session>();
            var cache = new DiffSingerBasePhonemizer.SessionCache<Session>(_ => {
                var s = new Session();
                created.Add(s);
                return s;
            },2);
            var key = cache.Open(Write("a","1"));
            cache.Open(Write("b","2"));
            cache.Use(key,s => Assert.Same(created[0],s));
            cache.Open(Write("c","3"));
            Assert.Equal(1,created[1].Disposals);
            cache.Use(key,s => {
                cache.Open(Write("a","4"));
                Assert.Equal(0,s.Disposals);
            });
            Assert.Equal(1,created[0].Disposals);
            Assert.Throws<InvalidDataException>(() => cache.Use(key,_ => { }));
            cache.Clear();
            cache.Clear();
            Assert.All(created,s => Assert.Equal(1,s.Disposals));
        } finally { dir.Delete(true); }
    }
}
