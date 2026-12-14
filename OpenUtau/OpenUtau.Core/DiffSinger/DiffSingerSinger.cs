using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using K4os.Hash.xxHash;
using OpenUtau.Classic;
using OpenUtau.Core.Ustx;
using Serilog;
using Microsoft.ML.OnnxRuntime;

namespace OpenUtau.Core.DiffSinger {
    class DiffSingerSinger : USinger {
        public override string Id => voicebank.Id;
        public override string Name => voicebank.Name;
        public override Dictionary<string, string> LocalizedNames => voicebank.LocalizedNames;
        public override USingerType SingerType => voicebank.SingerType;
        public override string BasePath => voicebank.BasePath;
        public override string Author => voicebank.Author;
        public override string Voice => voicebank.Voice;
        public override string Location => Path.GetDirectoryName(voicebank.File);
        public override string Web => voicebank.Web;
        public override string Version => voicebank.Version;
        public override string OtherInfo => voicebank.OtherInfo;
        public override IList<string> Errors => errors;
        public override string Avatar => voicebank.Image == null ? null : DiffSingerUtils.ResolvePathWithinRoot(Location, voicebank.Image, Location);
        public override byte[] AvatarData => avatarData;
        public override string Portrait => voicebank.Portrait == null ? null : DiffSingerUtils.ResolvePathWithinRoot(Location, voicebank.Portrait, Location);
        public override float PortraitOpacity => voicebank.PortraitOpacity;
        public override int PortraitHeight => voicebank.PortraitHeight;
        public override string Sample => voicebank.Sample == null ? null : DiffSingerUtils.ResolvePathWithinRoot(Location, voicebank.Sample, Location);
        public override string DefaultPhonemizer => voicebank.DefaultPhonemizer;
        public override Encoding TextFileEncoding => voicebank.TextFileEncoding;
        public override IList<USubbank> Subbanks => subbanks;
        public override IList<UOto> Otos => otos;

        Voicebank voicebank;
        List<string> errors = new List<string>();
        Dictionary<string, string[]> table = new Dictionary<string, string[]>();
        public byte[] avatarData;
        List<USubbank> subbanks = new List<USubbank>();
        List<UOto> otos = new List<UOto>();
        Dictionary<string, UOto> otoMap = new Dictionary<string, UOto>();
        public List<string> phonemes = new List<string>();
        Dictionary<string, int> phonemeTokens;
        public Dictionary<string, int> languageIds = new Dictionary<string, int>();
        readonly string acousticRootPath;
        public DsConfig dsConfig;
        public ulong acousticHash;
        public InferenceSession acousticSession = null;
        public DsVocoder vocoder = null;
        public DsPitch pitchPredictor = null;
        public DiffSingerSpeakerEmbedManager speakerEmbedManager = null;
        public DsVariance variancePredictor = null;
        // Guards lazy-loading of all of the above so concurrent render requests
        // do not accidentally create duplicate InferenceSessions.
        private readonly object lazyInitLock = new object();
        public bool HasPitchPredictor => File.Exists(Path.Join(Location, "dspitch", "dsconfig.yaml"));
        public bool HasVariancePredictor => File.Exists(Path.Join(Location,"dsvariance", "dsconfig.yaml"));

        public DiffSingerSinger(Voicebank voicebank) {
            this.voicebank = voicebank;
            //Load Avatar
            if (Avatar != null && File.Exists(Avatar)) {
                try {
                    using (var stream = new FileStream(Avatar, FileMode.Open, FileAccess.Read)) {
                        using (var memoryStream = new MemoryStream()) {
                            stream.CopyTo(memoryStream);
                            avatarData = memoryStream.ToArray();
                        }
                    }
                } catch (Exception e) {
                    avatarData = null;
                    Log.Error(e, "Failed to load avatar data.");
                }
            } else {
                avatarData = null;
                Log.Error("Avatar can't be found");
            }

            subbanks.Clear();
            subbanks.AddRange(voicebank.Subbanks
                .Select(subbank => new USubbank(subbank)));

            //Load diffsinger config of a voicebank
            acousticRootPath = DiffSingerUtils.AcousticRoot(Location);
            string configPath = DiffSingerUtils.ResolvePathWithinRoot(acousticRootPath, "dsconfig.yaml", Location);
            if(configPath != null && File.Exists(configPath)){
                try {
                    dsConfig = Core.Yaml.DefaultDeserializer.Deserialize<DsConfig>(
                        File.ReadAllText(configPath, Encoding.UTF8));
                } catch (Exception e) {
                    Log.Error(e, $"Failed to load dsconfig.yaml for {Name} from {configPath}");
                    dsConfig = new DsConfig();
                }
            } else {
                Log.Error($"dsconfig.yaml not found for {Name} at {configPath}");
                dsConfig = new DsConfig();
            }

            //Load phoneme list
            string phonemesPath = DiffSingerUtils.ResolvePathWithinRoot(acousticRootPath, dsConfig.phonemes, Location);
            if(phonemesPath != null && File.Exists(phonemesPath)){
                try {
                    phonemeTokens = DiffSingerUtils.LoadPhonemes(phonemesPath);
                    phonemes = phonemeTokens.Keys.ToList();
                } catch (Exception e){
                    Log.Error(e, $"Failed to load phoneme list for {Name} from {phonemesPath}");
                }
            } else {
                Log.Error($"phonemes file not found for {Name} at {phonemesPath}");
            }

            //Load language Id if needed
            if(dsConfig.use_lang_id){
                if(dsConfig.languages == null){
                    Log.Error("\"languages\" field is not specified in dsconfig.yaml");
                } else {
                var langIdPath = DiffSingerUtils.ResolvePathWithinRoot(acousticRootPath, dsConfig.languages, Location);
                    try {
                        languageIds = DiffSingerUtils.LoadLanguageIds(langIdPath);
                    } catch (Exception e) {
                        Log.Error(e, $"failed to load language id from {langIdPath}");
                    }
                }
            }

            var dummyOtoSet = new UOtoSet(new OtoSet(), Location);
            foreach (var phone in phonemes) {
                var uOto = UOto.OfDummy(phone);
                if (!otoMap.ContainsKey(uOto.Alias)) {
                    otos.Add(uOto);
                    otoMap.Add(uOto.Alias, uOto);
                } else {
                    //Errors.Add($"oto conflict {Otos[oto.Alias].Set}/{oto.Alias} and {otoSet.Name}/{oto.Alias}");
                }
            }

            found = true;
            loaded = true;
        }

        public override bool TryGetOto(string phoneme, out UOto oto) {
            var parts = phoneme.Split();
            if (parts.All(p => phonemes.Contains(p))) {
                oto = UOto.OfDummy(phoneme);
                return true;
            }
            oto = null;
            return false;
        }

        public override IEnumerable<UOto> GetSuggestions(string text) {
            if (text != null) {
                text = text.ToLowerInvariant().Replace(" ", "");
            }
            bool all = string.IsNullOrEmpty(text);
            return table.Keys
                .Where(key => all || key.Contains(text))
                .Select(key => UOto.OfDummy(key));
        }

        public override byte[] LoadPortrait() {
            return string.IsNullOrEmpty(Portrait)
                ? null
                : File.ReadAllBytes(Portrait);
        }

        public InferenceSession getAcousticSession() {
            if (acousticSession is not null) return acousticSession;
            lock (lazyInitLock) {
                if (acousticSession is null) {
                    var acousticPath = DiffSingerUtils.ResolvePathWithinRoot(acousticRootPath, dsConfig.acoustic, Location);
                    var acousticBytes = File.ReadAllBytes(acousticPath);
                    acousticHash = XXH64.DigestOf(acousticBytes);
                    acousticSession = Onnx.getInferenceSession(acousticBytes);
                }
                return acousticSession;
            }
        }

        public DsVocoder getVocoder() {
            if (vocoder is not null) return vocoder;
            lock (lazyInitLock) {
                if (vocoder is null) {
                    var roots = new[] { Location, acousticRootPath }.Distinct();
                    var names = new[] { "dsvocoder", dsConfig.vocoder };
                    var directory = names.Where(name => !string.IsNullOrEmpty(name))
                        .SelectMany(name => roots
                            .Where(root => root == acousticRootPath || !name.Replace('\\', '/').Split('/').Contains(".."))
                            .Select(root => DiffSingerUtils.ResolvePathWithinRoot(root, name, Location)))
                        .FirstOrDefault(dir => File.Exists(Path.Combine(dir, "vocoder.yaml")));
                    if (directory == null && string.IsNullOrEmpty(dsConfig.vocoder)) {
                        throw new FileNotFoundException($"声库 {Location} 未提供内置声码器，也未配置 vocoder");
                    }
                    vocoder = directory == null ? new DsVocoder(dsConfig.vocoder) : new DsVocoder(directory, Location);
                }
                return vocoder;
            }
        }

        public DsPitch? getPitchPredictor(){
            if (pitchPredictor is not null) return pitchPredictor;
            lock (lazyInitLock) {
                if (pitchPredictor is null && HasPitchPredictor) {
                    pitchPredictor = new DsPitch(Path.Join(Location, "dspitch"), Location);
                }
                return pitchPredictor;
            }
        }

        public DiffSingerSpeakerEmbedManager getSpeakerEmbedManager(){
            if (speakerEmbedManager is not null) return speakerEmbedManager;
            lock (lazyInitLock) {
                if (speakerEmbedManager is null) {
                    speakerEmbedManager = new DiffSingerSpeakerEmbedManager(dsConfig, acousticRootPath, Location);
                }
                return speakerEmbedManager;
            }
        }

        public DsVariance? getVariancePredictor(){
            if (variancePredictor is not null) return variancePredictor;
            lock (lazyInitLock) {
                if (variancePredictor is null && HasVariancePredictor) {
                    variancePredictor = new DsVariance(Path.Join(Location, "dsvariance"), Location);
                }
                return variancePredictor;
            }
        }

        public int PhonemeTokenize(string phoneme){
            bool success = phonemeTokens.TryGetValue(phoneme, out int token);
            if(!success){
                throw new Exception($"Phoneme \"{phoneme}\" isn't supported by acoustic model. Please check {DiffSingerUtils.ResolvePathWithinRoot(acousticRootPath, dsConfig.phonemes, Location)}");
            }
            return token;
        }

        public override void FreeMemory(){
            Log.Information($"Freeing memory for singer {Id}");
            if(acousticSession != null) {
                lock(acousticSession) {
                    acousticSession?.Dispose();
                }
                acousticSession = null;
            }
            if(vocoder != null) {
                lock(vocoder) {
                    vocoder?.Dispose();
                }
                vocoder = null;
            }
            if(pitchPredictor != null) {
                lock(pitchPredictor) {
                    pitchPredictor?.Dispose();
                }
                pitchPredictor = null;
            }
            if(variancePredictor != null){
                lock(variancePredictor) {
                    variancePredictor?.Dispose();
                }
                variancePredictor = null;
            }
        }
    }
}
