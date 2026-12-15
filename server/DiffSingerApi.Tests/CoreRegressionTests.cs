using System.Text.Json;
using DiffSingerApi.Controllers;
using DiffSingerApi.Models;
using DiffSingerApi.Services;
using WebUtau.ServiceCore;
using Xunit;

namespace DiffSingerApi.Tests;

public sealed class CoreRegressionTests {
    [Fact]
    public void LyricChangesPreserveCachedAudioOutsideImmediateNeighbours() {
        var job = new SynthesisJob {
            Phrases = Enumerable.Range(0, 35).Select(i => new PhraseJob {
                Index = i, Status = "completed", OutputPath = $"{i}.wav"
            }).ToList(),
            RenderedSet = Enumerable.Range(0, 35).ToHashSet()
        };
        Assert.Equal(new[] { 16, 17, 18 }, SynthesisService.QueueNoteChanges(job, [17], false));
        Assert.Equal(32, job.RenderedSet.Count);
        Assert.Equal("15.wav", job.Phrases[15].OutputPath);
        Assert.Equal("completed", job.Phrases[19].Status);
        Assert.Null(job.Phrases[17].OutputPath);
        Assert.Equal(16, job.PriorityPhraseIndex);
        Assert.Equal(new[] { 0, 1, 2, 33, 34 }, SynthesisService.QueueNoteChanges(job, [0, 1, 34], false));
        job.Phrases.RemoveAt(34);
        Assert.Equal(Enumerable.Range(0, 34), SynthesisService.QueueNoteChanges(job, [], true));
        Assert.Empty(job.RenderedSet);
        Assert.All(job.Phrases, p => Assert.Equal("pending", p.Status));
    }

    [Fact]
    public void WholeSongBudgetsDoNotRelaxMixedOrStructuralEdits() {
        var options = new ServiceRuntimeOptions { MaxNoteCount = 454 };
        var request = new SynthesisController.EditNotesRequest {
            Edits = Enumerable.Range(0, 454).Select(_ => new NoteEdit { Action = "lyric" }).ToList()
        };
        Assert.False(InternetController.OverBudget(options, "initial_notes", 454));
        Assert.True(InternetController.OverBudget(options, "initial_notes", 455));
        bool Exceeded() => InternetController.OverBudget(options, "edit_notes", request.Edits.Count, request);
        Assert.False(Exceeded());
        request.Edits.Add(new NoteEdit { Action = "lyric" });
        Assert.True(Exceeded());
        request.Edits.RemoveAt(454);
        request.Edits[0].Action = "move";
        Assert.True(Exceeded());
        request.Edits.RemoveRange(200, 254);
        Assert.False(Exceeded());
    }

    [Fact]
    public void PollingSnapshotExcludesPredictionAndCommandBodies() {
        var job = new InternetJobRecord("id", "owner", "singer", null, "input", null) {
            EditResponse = JsonSerializer.SerializeToElement(new { pitchCurve = new string('x', 2_000_000) })
        };
        var snapshot = JsonSerializer.SerializeToElement(job);
        foreach (var field in new[] { "Pitch", "Phonemes", "EditResponse" })
            Assert.False(snapshot.TryGetProperty(field, out _));
        Assert.Equal("owner", snapshot.GetProperty("OwnerId").GetString());
    }

    [Fact]
    public void TunnelRateLimitTrustsOnlyLoopback() {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "deploy/nginx/webutau.conf")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var lines = File.ReadAllLines(Path.Combine(directory.FullName, "deploy/nginx/webutau.conf"))
            .Select(line => line.Trim()).ToArray();
        Assert.Equal(new[] {
            "set_real_ip_from 127.0.0.1;",
            "set_real_ip_from ::1;",
            "set_real_ip_from 172.16.0.0/12;",
            "set_real_ip_from 10.0.0.0/8;",
            "set_real_ip_from 192.168.0.0/16;"
        }, lines.Where(line => line.StartsWith("set_real_ip_from ")));
        Assert.DoesNotContain(lines, line => line.Contains("0.0.0.0/0", StringComparison.Ordinal));
        Assert.Contains("real_ip_header CF-Connecting-IP;", lines);
        Assert.Contains("real_ip_recursive on;", lines);
        Assert.Contains("limit_req_status 429;", lines);
        Assert.Equal(3, lines.Count(line => line.StartsWith("limit_req_zone $binary_remote_addr ")));
    }
}
