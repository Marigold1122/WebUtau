using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.ML.OnnxRuntime.Tensors;
using NumSharp;

using OpenUtau.Core.Render;

namespace OpenUtau.Core.DiffSinger
{
    public class DiffSingerSpeakerEmbedManager
    {
        DsConfig dsConfig;
        string rootPath;
        readonly string allowedRoot;
        private readonly object _embedLock = new();
        public volatile NDArray speakerEmbeds = null;
        const string VoiceColorHeader = DiffSingerUtils.VoiceColorHeader;

        public DiffSingerSpeakerEmbedManager(DsConfig dsConfig, string rootPath, string? singerLocation = null) {
            this.dsConfig = dsConfig;
            this.rootPath = rootPath;
            allowedRoot = singerLocation ?? rootPath;
        }
        public NDArray loadSpeakerEmbed(string speaker) {
            string path = DiffSingerUtils.ResolvePathWithinRoot(rootPath, speaker + ".emb", allowedRoot);
            if(File.Exists(path)) {
                using var reader = new BinaryReader(File.OpenRead(path));
                return np.array<float>(Enumerable.Range(0, dsConfig.hiddenSize)
                    .Select(i => reader.ReadSingle()));
            } else {
                throw new Exception($"Speaker embed file {path} not found");
            }
        }

        public NDArray getSpeakerEmbeds() {
            if (speakerEmbeds is not null || dsConfig.speakers == null) return speakerEmbeds;
            lock (_embedLock) {
                if (speakerEmbeds is null) {
                    var embeds = np.zeros<float>(dsConfig.hiddenSize, dsConfig.speakers.Count);
                    foreach(var spkId in Enumerable.Range(0, dsConfig.speakers.Count)) {
                        embeds[":", spkId] = loadSpeakerEmbed(dsConfig.speakers[spkId]);
                    }
                    speakerEmbeds = embeds;
                }
            }
            return speakerEmbeds;
        }

        public bool IsVoiceColorCurve(string abbr, out int subBankId) {
            subBankId = 0;
            if (abbr.StartsWith(VoiceColorHeader) && int.TryParse(abbr.Substring(2), out subBankId)) {;
                subBankId -= 1;
                return true;
            } else {
                return false;
            }
        }

        public int getSpeakerIndexBySuffix(string suffix){
            if (dsConfig.speakers == null || dsConfig.speakers.Count == 0) return 0;
            var speakerIndex = dsConfig.speakers.IndexOf(suffix);
            if (speakerIndex >= 0) return speakerIndex;
            if (string.IsNullOrEmpty(suffix)) return 0;

            static string NormalizeSpeakerPath(string name) {
                var normalized = name.Replace('\\', '/').Trim();
                while (normalized.StartsWith("./", StringComparison.Ordinal)) {
                    normalized = normalized[2..];
                }
                return normalized.EndsWith(".emb", StringComparison.OrdinalIgnoreCase)
                    ? normalized[..^4] : normalized;
            }

            static string Basename(string name) {
                var normalized = NormalizeSpeakerPath(name);
                var slash = normalized.LastIndexOf('/');
                return slash >= 0 ? normalized[(slash + 1)..] : normalized;
            }

            var targetPath = NormalizeSpeakerPath(suffix);
            speakerIndex = dsConfig.speakers.FindIndex(s => NormalizeSpeakerPath(s) == targetPath);
            if (speakerIndex >= 0) return speakerIndex;
            speakerIndex = dsConfig.speakers.FindIndex(s =>
                string.Equals(NormalizeSpeakerPath(s), targetPath, StringComparison.OrdinalIgnoreCase));
            if (speakerIndex >= 0) return speakerIndex;

            var target = Basename(suffix);
            speakerIndex = dsConfig.speakers.FindIndex(s => Basename(s) == target);
            if (speakerIndex < 0) {
                speakerIndex = dsConfig.speakers.FindIndex(s => string.Equals(Basename(s), target, StringComparison.OrdinalIgnoreCase));
            }
            return Math.Max(0, speakerIndex);
        }

        //used by phonemizer (duration model)
        public Tensor<float> PhraseSpeakerEmbedByPhone(string[] speakerByPhone){
            var hiddenSize = dsConfig.hiddenSize;
            var speakerEmbeds = getSpeakerEmbeds();
            var totalPhones = speakerByPhone.Length;
            NDArray spkCurves = np.zeros<float>(totalPhones, dsConfig.speakers.Count);
            foreach(int phoneId in Enumerable.Range(0,totalPhones)) {
                var spkId = getSpeakerIndexBySuffix(speakerByPhone[phoneId]);
                spkCurves[phoneId, spkId] = 1;
            }
            var spkEmbedResult = np.dot(spkCurves, speakerEmbeds.T);
            var spkEmbedTensor = new DenseTensor<float>(spkEmbedResult.ToArray<float>(), 
                new int[] { totalPhones, hiddenSize })
                .Reshape(new int[] { 1, totalPhones, hiddenSize });
            return spkEmbedTensor;
        }

        //used by variance, pitch and acoustic
        public Tensor<float> PhraseSpeakerEmbedByFrame(RenderPhrase phrase, IList<int> durations, float frameMs, int totalFrames, int headFrames, int tailFrames){
            var singer = phrase.singer;
            var hiddenSize = dsConfig.hiddenSize;
            var speakerEmbeds = getSpeakerEmbeds();
            //get default speaker for each phoneme
            var headDefaultSpk = getSpeakerIndexBySuffix(phrase.phones[0].suffix);
            var tailDefaultSpk = getSpeakerIndexBySuffix(phrase.phones[^1].suffix);
            var defaultSpkByFrame = Enumerable.Repeat(headDefaultSpk, headFrames).ToList();
            defaultSpkByFrame.AddRange(Enumerable.Range(0, phrase.phones.Length)
                .SelectMany(phIndex => Enumerable.Repeat(getSpeakerIndexBySuffix(phrase.phones[phIndex].suffix), durations[phIndex+1])));
            defaultSpkByFrame.AddRange(Enumerable.Repeat(tailDefaultSpk, tailFrames));
            //get speaker curves
            NDArray spkCurves = np.zeros<float>(totalFrames, dsConfig.speakers.Count);
            foreach(var curve in phrase.curves) {
                if(IsVoiceColorCurve(curve.Item1,out int subBankId) && subBankId < singer.Subbanks.Count) {
                    var spkId = getSpeakerIndexBySuffix(singer.Subbanks[subBankId].Suffix);
                    spkCurves[":", spkId] += DiffSingerUtils.SampleCurve(phrase, curve.Item2, 0, 
                        frameMs, totalFrames, headFrames, tailFrames, x => x * 0.01f)
                        .Select(f => (float)f).ToArray();
                }
            }
            foreach(int frameId in Enumerable.Range(0,totalFrames)) {
                //standarization
                var spkSum = spkCurves[frameId, ":"].ToArray<float>().Sum();
                if (spkSum > 1) {
                    spkCurves[frameId, ":"] /= spkSum;
                } else {
                    spkCurves[frameId, defaultSpkByFrame[frameId]] += 1 - spkSum;
                }
            }
            var spkEmbedResult = np.dot(spkCurves, speakerEmbeds.T);
            var spkEmbedTensor = new DenseTensor<float>(spkEmbedResult.ToArray<float>(), 
                new int[] { totalFrames, hiddenSize })
                .Reshape(new int[] { 1, totalFrames, hiddenSize });
            return spkEmbedTensor;
        }
    }
}
