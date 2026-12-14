using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Linq;
using OpenUtau.Api;
using Microsoft.ML.OnnxRuntime.Tensors;
using Newtonsoft.Json;
using OpenUtau.Core.Render;

namespace OpenUtau.Core.DiffSinger {
    public static class DiffSingerUtils {
        public const string VELC = "velc";
        public const string ENE = "ene";
        public const string PEXP = "pexp";
        public const string VoiceColorHeader = "cl";
        public const int headFrames = 8;
        public const int tailFrames = 8;

        public static string ResolvePath(string rootPath, string relativePath) =>
            Path.GetFullPath(Path.Combine(rootPath, relativePath.Replace('\\', '/')));

        public static string ResolvePathWithinRoot(string rootPath, string relativePath, string allowedRoot) {
            var path = ResolvePath(rootPath, relativePath);
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(allowedRoot));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            // 逐级检查已存在的链接，防止目录链接把合法的相对路径指向声库外。
            void Validate(string candidate, int depth) {
                if (candidate.Equals(root, comparison)) return;
                if (depth > 32 || !candidate.StartsWith(prefix, comparison))
                    throw new InvalidDataException($"路径超出声库根目录或链接层级过深：{relativePath}");
                var current = root;
                foreach (var part in candidate[prefix.Length..].Split(Path.DirectorySeparatorChar)) {
                    if (part.Length == 0) continue;
                    var parent = current;
                    current = Path.Combine(parent, part);
                    FileSystemInfo entry = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                    if (entry.LinkTarget is { } target)
                        Validate(Path.GetFullPath(target, parent), depth + 1);
                }
            }
            Validate(path, 0);
            return path;
        }

        internal static string AcousticRoot(string location) =>
            !File.Exists(Path.Combine(location, "dsconfig.yaml")) &&
            File.Exists(Path.Combine(location, "dsmain", "dsconfig.yaml"))
                ? Path.Combine(location, "dsmain") : location;

        public static string[] GetDictionarySearchDirs(string rootPath, string? singerLocation = null,
                string? phonemesRelativePath = null) {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
            var dirs = new List<string> { root };
            if (string.IsNullOrEmpty(singerLocation) &&
                    Path.GetFileName(root).ToLowerInvariant() is "dsdur" or "dspitch" or "dsvariance" or "dsmain") {
                singerLocation = Path.GetDirectoryName(root);
            }
            if (!string.IsNullOrEmpty(singerLocation)) {
                dirs.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(singerLocation)));
            }
            if (!string.IsNullOrEmpty(phonemesRelativePath)) {
                dirs.Add(Path.GetDirectoryName(ResolvePathWithinRoot(root, phonemesRelativePath, singerLocation ?? root)));
            }
            return dirs.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
        }

        public static string? FindDictionaryPath(IEnumerable<string> searchDirs, IEnumerable<string> dictionaryNames) {
            foreach (var name in dictionaryNames) {
                foreach (var dir in searchDirs) {
                    var path = ResolvePathWithinRoot(dir, name, dir);
                    if (File.Exists(path)) return path;
                }
            }
            return null;
        }

        internal static IEnumerable<string> LanguageDictionaries(IEnumerable<string> dirs) =>
            dirs.Where(Directory.Exists).SelectMany(dir =>
                Directory.EnumerateFiles(dir, "dsdict-*.yaml")
                    .Select(file => ResolvePathWithinRoot(dir, file, dir)).OrderBy(path => path, StringComparer.Ordinal));

        public static IG2p LoadSymbolTypeG2p(string rootPath, string? singerLocation = null,
                string? phonemesRelativePath = null) {
            var dirs = GetDictionarySearchDirs(rootPath, singerLocation, phonemesRelativePath);
            var path = FindDictionaryPath(dirs, new[] { "dsdict.yaml" });
            var files = path == null ? LanguageDictionaries(dirs).ToArray() : new[] { path };
            if (files.Length == 0) {
                throw new FileNotFoundException($"未找到 dsdict.yaml 或 dsdict-*.yaml，已搜索 {string.Join(", ", dirs)}");
            }
            var builder = G2pDictionary.NewBuilder();
            foreach (var file in files) {
                builder.Load(File.ReadAllText(file));
            }
            return builder.AddSymbol("SP", true).AddSymbol("AP", true).Build();
        }

        public static long[] ComputeWordDurationsFromPhonemeDurations(IReadOnlyList<int> phDur, IReadOnlyList<long> wordDiv) {
            var durations = new long[wordDiv.Count];
            int offset = 0;
            for (int i = 0; i < wordDiv.Count; i++) {
                if (wordDiv[i] < 0 || wordDiv[i] > phDur.Count - offset) {
                    throw new ArgumentException("分组大小超出音素范围", nameof(wordDiv));
                }
                for (int j = 0; j < wordDiv[i]; j++) {
                    durations[i] += phDur[offset++];
                }
                durations[i] = Math.Max(0, durations[i]);
            }
            if (offset != phDur.Count) throw new ArgumentException("分组未覆盖全部音素", nameof(wordDiv));
            return durations;
        }

        public static float GetHeadMs(RenderPhrase phrase) {
            var singer = phrase.singer as DiffSingerSinger;
            if (singer == null) {
                throw new InvalidDataException("Singer is not DiffSingerSinger.");
            }
            return singer.dsConfig.frameMs() * DiffSingerUtils.headFrames;
        }

        public static float GetTailMs(RenderPhrase phrase) {
            var singer = phrase.singer as DiffSingerSinger;
            if (singer == null) {
                throw new InvalidDataException("Singer is not DiffSingerSinger.");
            }
            return singer.dsConfig.frameMs() * DiffSingerUtils.tailFrames;
        }

        public static double[] SampleCurve(RenderPhrase phrase, float[] curve, double defaultValue, double frameMs, int length, int headFrames, int tailFrames, Func<double, double> convert) {
            const int interval = 5;
            var result = new double[length];
            if (curve == null) {
                Array.Fill(result, defaultValue);
                return result;
            }

            for (int i = 0; i < length - headFrames - tailFrames; i++) {
                double posMs = phrase.positionMs - phrase.leadingMs + i * frameMs;
                int ticks = phrase.timeAxis.MsPosToTickPos(posMs) - (phrase.position - phrase.leading);
                int index = Math.Max(0, (int)((double)ticks / interval));
                if (index < curve.Length) {
                    result[i + headFrames] = convert(curve[index]);
                }
            }
            //Fill head and tail
            Array.Fill(result, convert(curve[0]), 0, headFrames);
            Array.Fill(result, convert(curve[^1]), length - tailFrames, tailFrames);
            return result;
        }


        //MusicMath.Linear, but float numbers are used instead of double
        public static float LinearF(float x0, float x1, float y0, float y1, float x) {
            const float ep = 0.001f;
            if(x1 - x0 < ep){
                return y1;
            }
            return y0 + (y1 - y0) * (x - x0) / (x1 - x0);
        }

        /// <summary>
        /// Resample a curve to a new length.
        /// Used when the hopsize of the variance model is different from the hopsize of the acoustic model.
        /// </summary>
        /// <param name="curve">The curve to resample.</param>
        /// <param name="length">The new length of the curve.</param>
        public static float[] ResampleCurve(float[] curve, int length) {
            if (curve == null || curve.Length == 0) {
                return null;
            }
            if(length == curve.Length){
                return curve;
            }
            if(length == 1){
                return new float[]{curve[0]};
            }
            float[] result = new float[length];
            for (int i = 0; i < length; i++) {
                var x = (float)i / (length - 1) * (curve.Length - 1);
                int x0 = (int)x;
                int x1 = Math.Min(x0 + 1, curve.Length - 1);
                float y0 = curve[x0];
                float y1 = curve[x1];
                result[i] = LinearF(x0, x1, y0, y1, x);
            }
            return result;
        }

        /// <summary>
        /// Validate the shape of a tensor.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="tensor">Tensor to be validated</param>
        /// <param name="expectedShape">Expected shape of the tensor, -1 means the length of the axis is dynamic</param>
        /// <returns></returns>
        public static bool ValidateShape<T>(Tensor<T> tensor, int[] expectedShape){
            var shape = tensor.Dimensions;
            if(shape.Length != expectedShape.Length){
                return false;
            }
            for (int i = 0; i < shape.Length; i++) {
                if(shape[i] != expectedShape[i] && expectedShape[i] != -1){
                    return false;
                }
            }
            return true;
        }

        public static string ShapeString<T>(Tensor<T> tensor){
            var shape = tensor.Dimensions;
            return "(" + string.Join(", ", shape.ToArray()) + ")";
        }

        public static Dictionary<string, int> LoadPhonemes(string filePath){
            switch(Path.GetExtension(filePath).ToLower()){
                case ".json":
                    return LoadPhonemesFromJson(filePath);
                default:
                    return LoadPhonemesFromTxt(filePath);
            }
        }

        static Dictionary<string, int> LoadPhonemesFromJson(string filePath){
            var json = File.ReadAllText(filePath, Encoding.UTF8);
            return JsonConvert.DeserializeObject<Dictionary<string, int>>(json);
        }

        static Dictionary<string, int> LoadPhonemesFromTxt(string filePath){
            var lines = File.ReadAllLines(filePath, Encoding.UTF8);
            var result = new Dictionary<string, int>();
            for (int i = 0; i < lines.Length; i++) {
                result[lines[i]] = i;
            }
            return result;
        }

        public static Dictionary<string, int> LoadLanguageIds(string filePath){
            var json = File.ReadAllText(filePath, Encoding.UTF8);
            return JsonConvert.DeserializeObject<Dictionary<string, int>>(json);
        }

        public static string PhonemeLanguage(string phoneme){
            if(phoneme.Contains("/")){
                return phoneme.Split("/")[0];
            }
            return "";
        }
    }
}
