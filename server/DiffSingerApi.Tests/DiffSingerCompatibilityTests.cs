using System.IO.Compression;
using System.Text;
using DiffSingerApi.Services;
using Microsoft.Extensions.Configuration;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Ustx;
using Xunit;

namespace DiffSingerApi.Tests;

public sealed class DiffSingerCompatibilityTests : IDisposable {
    private readonly string root = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(root, true);

    private string Write(string relative, string content = "") {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Theory]
    [InlineData("dsdur")]
    [InlineData("dspitch")]
    [InlineData("dsvariance")]
    [InlineData("dsmain")]
    public void DictionarySearchPrefersLanguageAcrossDirectories(string module) {
        var dir = Path.Combine(root, module);
        var generic = Write($"{module}/dsdict.yaml", "symbols: [{symbol: a, type: vowel}]");
        var specific = Write("shared/dsdict-ja.yaml");
        var dirs = DiffSingerUtils.GetDictionarySearchDirs(dir, null, @"..\shared\phones.json");
        Assert.Equal(new[] { dir, root, Path.Combine(root, "shared") }, dirs);
        Assert.Equal(specific, DiffSingerUtils.FindDictionaryPath(dirs, new[] { "dsdict-ja.yaml", "dsdict.yaml" }));
        Assert.Equal(generic, DiffSingerUtils.ResolvePath(root, $@"{module}\dsdict.yaml"));
        Assert.True(DiffSingerUtils.LoadSymbolTypeG2p(dir).IsVowel("a"));
        Assert.Equal(new[] { dir, root }, DiffSingerUtils.GetDictionarySearchDirs(dir, root, @"..\phones.txt"));
    }

    [Fact]
    public void DictionaryFallsBackToRootThenMergesLanguages() {
        var dir = Path.Combine(root, "dspitch");
        var generic = Write("dsdict.yaml", "symbols: [{symbol: u, type: vowel}]");
        Write("dspitch/dsdict-en.yaml", "symbols: [{symbol: k, type: consonant}]");
        Write("dsdict-ja.yaml", "symbols: [{symbol: a, type: vowel}]");
        var first = DiffSingerUtils.LoadSymbolTypeG2p(dir);
        Assert.True(first.IsVowel("u"));
        Assert.False(first.IsValidSymbol("k"));
        File.Delete(generic);
        var merged = DiffSingerUtils.LoadSymbolTypeG2p(dir);
        Assert.True(merged.IsValidSymbol("k"));
        Assert.False(merged.IsVowel("k"));
        Assert.True(merged.IsVowel("a"));
        Assert.True(merged.IsVowel("SP"));
        Assert.True(merged.IsVowel("AP"));
    }

    [Fact]
    public void MissingDictionaryListsSearchPaths() {
        var error = Assert.Throws<FileNotFoundException>(() =>
            DiffSingerUtils.LoadSymbolTypeG2p(Path.Combine(root, "dsdur"), null, @"..\shared\phones.txt"));
        Assert.Contains(Path.Combine(root, "shared"), error.Message);
        Assert.Contains(Path.Combine(root, "dsdur"), error.Message);
    }

    [Fact]
    public void SpeakerPrefersExactPathThenNormalizedPathThenBasename() {
        var config = new DsConfig { speakers = new() { "soft", @"..\embeds\bright", "../other/Bright", "local/Bright" } };
        var manager = new DiffSingerSpeakerEmbedManager(config, root);
        Assert.Equal(3, manager.getSpeakerIndexBySuffix("local/Bright"));
        Assert.Equal(3, manager.getSpeakerIndexBySuffix(@"local\Bright.emb"));
        Assert.Equal(3, manager.getSpeakerIndexBySuffix(@"./LOCAL\bright.emb"));
        Assert.Equal(2, manager.getSpeakerIndexBySuffix(@"colors\Bright.emb"));
        Assert.Equal(1, manager.getSpeakerIndexBySuffix("BRIGHT"));
        Assert.Equal(0, manager.getSpeakerIndexBySuffix("missing"));
    }

    [Fact]
    public void WordDurationsPreserveRoundedFrames() {
        int[] frames = { 8, 0, 3, 1, 2, 8 };
        var result = DiffSingerUtils.ComputeWordDurationsFromPhonemeDurations(frames, new long[] { 2, 1, 3 });
        Assert.Equal(new long[] { 8, 3, 11 }, result);
        Assert.Equal(frames.Sum(), result.Sum());
        Assert.Throws<ArgumentException>(() =>
            DiffSingerUtils.ComputeWordDurationsFromPhonemeDurations(frames, new long[] { 2, 3 }));
    }

    [Fact]
    public void RelativeDurationConfigDeserializes() {
        Assert.Equal("rel", Yaml.DefaultDeserializer.Deserialize<DsConfig>("dur_type: rel").dur_type);
    }

    [Fact]
    public void ModularSingerIsRecognized() {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var character = Write("singer/character.txt", "name=test");
        Write("singer/dsmain/dsconfig.yaml", @"phonemes: ..\shared\phones.txt");
        var bank = new Voicebank();
        VoicebankLoader.LoadInfo(bank, character, root);
        Assert.Equal(USingerType.DiffSinger, bank.SingerType);
    }

    [Theory]
    [InlineData("dsmain/dsconfig.yaml")]
    [InlineData("dsconfig.yaml")]
    [InlineData("character.txt")]
    public void NestedZipStopsAtSingerRootAndIsDiscoverable(string marker) {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var path = Path.Combine(root, "Singer.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create)) {
            zip.CreateEntry("__MACOSX/metadata");
            zip.CreateEntry("outer/.DS_Store");
            zip.CreateEntry("outer/inner/.hidden/file");
            zip.CreateEntry("outer/inner/Singer/" + marker);
        }
        var installed = VoicebankService.InstallArchive(path, "Singer.zip", root);
        Assert.Equal(Path.Combine(root, "Singer"), installed);
        Assert.True(File.Exists(Path.Combine(installed, marker)));
        Assert.True(File.Exists(Path.Combine(installed, "character.txt")));
        var discovered = new VoicebankLoader(root).SearchAll().ToArray();
        Assert.Contains(discovered, vb => vb.Name == "Singer" || Path.GetDirectoryName(vb.File) == installed);
    }

    [Fact]
    public void MissingLinguisticOrDurDoesNotCrashSetSinger() {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var charPath = Write("incomplete/character.txt", "name=Incomplete");
        Write("incomplete/dsconfig.yaml", "phonemes: phones.json\nacoustic: ac.onnx\n");
        Write("incomplete/phones.json", "{\"SP\": 0, \"a\": 1}");
        Write("incomplete/dsdict-zh.yaml", "symbols: [{symbol: a, type: vowel}]\nentries: [{grapheme: ma, phonemes: [a]}]\n");
        var bank = new Voicebank();
        VoicebankLoader.LoadInfo(bank, charPath, root);
        var singer = new OpenUtau.Classic.ClassicSinger(bank);
        var phonemizer = new DiffSingerJapanesePhonemizer();
        phonemizer.SetSinger(singer);
    }

    [Fact]
    public void SeedSearchSkipsHiddenTreesAndFindsNestedVocoder() {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["VoicebanksPath"] = root, ["UploadsPath"] = root, ["OutputPath"] = root,
            ["PcNsfHifiganSeedPath"] = Path.Combine(root, "missing")
        }).Build();
        var service = new SynthesisService(config);
        void AddVocoder(string dir) {
            Write($"{dir}/dsvocoder/vocoder.yaml", @"model: models\v.onnx");
            Write($"{dir}/dsvocoder/models/v.onnx");
        }
        AddVocoder("__MACOSX");
        AddVocoder(".hidden");
        Assert.Null(service.FindPcNsfHifiganSeed());
        AddVocoder("nested/singer/dsmain");
        Assert.Equal(Path.Combine(root, "nested/singer/dsmain/dsvocoder"), service.FindPcNsfHifiganSeed());
    }
}
