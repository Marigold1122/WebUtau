using System.IO.Compression;
using DiffSingerApi.Models;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using Serilog;

namespace DiffSingerApi.Services;

public class VoicebankService {
    private readonly SynthesisService _synthesisService;

    public VoicebankService(SynthesisService synthesisService) {
        _synthesisService = synthesisService;
    }

    public List<VoicebankInfo> GetAll() {
        if (!_synthesisService.IsInitialized)
            return new List<VoicebankInfo>();

        // 当前运行时支持两类音源：
        //   - DiffSinger：有内嵌 ONNX 音高/表情预测
        //   - Classic UTAU：依赖手画 PIT，音素化与渲染复用 OpenUtau 的 Classic 渲染管线
        // 其它类型（Enunu / Voicevox / Vogen）需要外部服务进程，未在本项目集成，暂不暴露。
        return SingerManager.Inst.Singers.Values
            .Where(s => s.SingerType == USingerType.DiffSinger
                     || s.SingerType == USingerType.Classic)
            .Select(s => new VoicebankInfo {
                Id = s.Id,
                Name = s.Name,
                SingerType = s.SingerType.ToString(),
            })
            .ToList();
    }

    public async Task<string> UploadAsync(Stream zipStream, string fileName) {
        var tempZip = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.zip");
        try {
            using (var fs = File.Create(tempZip)) {
                await zipStream.CopyToAsync(fs);
            }

            var extractDir = InstallArchive(tempZip, fileName, _synthesisService.VoicebanksDir);
            _synthesisService.ReloadSingers();

            Log.Information("Voicebank uploaded: {Dir}", extractDir);
            return Path.GetFileName(extractDir);
        } finally {
            if (File.Exists(tempZip))
                File.Delete(tempZip);
        }
    }

    internal static string InstallArchive(string zipPath, string fileName, string voicebanksDir) {
        var staging = Path.Combine(voicebanksDir, $".upload-{Guid.NewGuid():N}");
        try {
            ZipFile.ExtractToDirectory(zipPath, staging);
            var root = staging;
            while (!File.Exists(Path.Combine(root, "character.txt")) &&
                   !File.Exists(Path.Combine(root, "dsconfig.yaml")) &&
                   !File.Exists(Path.Combine(root, "dsmain", "dsconfig.yaml"))) {
                var entries = Directory.EnumerateFileSystemEntries(root)
                    .Where(path => !IsIgnoredEntry(Path.GetFileName(path))).Take(2).ToArray();
                if (entries.Length != 1 || !Directory.Exists(entries[0])) {
                    throw new InvalidOperationException("声库缺少 character.txt、dsconfig.yaml 或 dsmain/dsconfig.yaml");
                }
                root = entries[0];
            }

            var name = root == staging ? Path.GetFileNameWithoutExtension(fileName) : Path.GetFileName(root);
            if (string.IsNullOrWhiteSpace(name) || IsIgnoredEntry(name)) {
                throw new InvalidOperationException("声库目录名无效");
            }
            var charTxtPath = Path.Combine(root, "character.txt");
            if (!File.Exists(charTxtPath)) {
                File.WriteAllText(charTxtPath, $"name={name}\n", System.Text.Encoding.UTF8);
            }
            var destination = Path.Combine(voicebanksDir, name);
            if (Directory.Exists(destination)) Directory.Delete(destination, true);
            Directory.Move(root, destination);
            return destination;
        } finally {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
        }
    }

    internal static bool IsIgnoredEntry(string name) =>
        name.StartsWith('.') || name.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase);
}
