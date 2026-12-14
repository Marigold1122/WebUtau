using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using K4os.Hash.xxHash;
using Serilog;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

using OpenUtau.Api;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("DiffSingerApi.Tests")]

namespace OpenUtau.Core.DiffSinger
{
    public abstract class DiffSingerBasePhonemizer : MachineLearningPhonemizer
    {
        USinger singer;
        DsConfig dsConfig;
        Dictionary<string, int>languageIds = new Dictionary<string, int>();
        string rootPath;
        protected string? singerLocation { get; private set; }
        float frameMs;
        // 音素器只持有模型标识。被淘汰后可按路径重新加载，但不混用替换后的模型。
        internal record ModelKey(string Path, ulong Hash);

        internal sealed class SessionCache<T>(Func<byte[],T> create, int capacity = 16) where T : IDisposable {
            private sealed class Entry(ModelKey key, T session) {
                public readonly ModelKey Key = key;
                public readonly T Session = session;
                public long LastUse;
                public int Users;
                public bool Retired;
            }

            private long clock;
            private readonly Dictionary<string,Entry> entries = new(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

            private void Retire(Entry entry) {
                entries.Remove(entry.Key.Path);
                entry.Retired = true;
                if (entry.Users == 0) entry.Session.Dispose();
            }

            public void Clear() {
                lock (entries) {
                    foreach (var entry in entries.Values.ToArray()) Retire(entry);
                }
            }

            private Entry Load(string path, ulong? expected) {
                var bytes = File.ReadAllBytes(path);
                var hash = XXH64.DigestOf(bytes);
                if (expected.HasValue && hash != expected)
                    throw new InvalidDataException("声库模型已替换，请重新加载声库");
                if (!entries.TryGetValue(path, out var entry) || entry.Key.Hash != hash) {
                    var replacement = new Entry(new ModelKey(path,hash),create(bytes));
                    if (entry != null) Retire(entry);
                    if (entries.Count >= capacity) Retire(entries.Values.MinBy(e => e.LastUse)!);
                    entries[path] = entry = replacement;
                }
                entry.LastUse = ++clock;
                return entry;
            }

            public ModelKey Open(string path) {
                lock (entries) return Load(Path.GetFullPath(path),null).Key;
            }

            public void Use(ModelKey key, Action<T> run) {
                Entry entry;
                lock (entries) {
                    entry = entries.TryGetValue(key.Path,out var cached) && cached.Key.Hash == key.Hash
                        ? cached : Load(key.Path,key.Hash);
                    entry.LastUse = ++clock;
                    entry.Users++;
                }
                try {
                    lock (entry) run(entry.Session);
                } finally {
                    // 替换或清理时，等最后一个推理调用退出后再释放原生资源。
                    lock (entries) {
                        if (--entry.Users == 0 && entry.Retired) entry.Session.Dispose();
                    }
                }
            }
        }

        private static readonly SessionCache<InferenceSession> sessions = new(bytes => new InferenceSession(bytes));
        public static void ClearSharedSessions() => sessions.Clear();

        ModelKey linguisticModel;
        ModelKey durationModel;
        IG2p g2p;
        Dictionary<string, int> phonemeTokens;
        DiffSingerSpeakerEmbedManager speakerEmbedManager;

        string defaultPause = "SP";
        protected virtual string GetDictionaryName()=>"dsdict.yaml";
        public virtual string GetLangCode()=>String.Empty;//The language code of the language the phonemizer is made for

        private bool _singerLoaded;

        public override void SetSinger(USinger singer) {
            Log.Information($"DiffSingerBasePhonemizer.SetSinger: singer={singer?.Name}, location={singer?.Location}, _singerLoaded={_singerLoaded}");
            if (_singerLoaded && singer == this.singer) return;
            try {
                _singerLoaded = _executeSetSinger(singer);
                Log.Information($"DiffSingerBasePhonemizer.SetSinger: _singerLoaded={_singerLoaded}");
            } catch (Exception ex) {
                Log.Error(ex, "DiffSingerBasePhonemizer.SetSinger failed");
                _singerLoaded = false;
                throw;
            }
        }

        private bool _executeSetSinger(USinger singer) {
            this.singer = singer;
            if (singer == null) {
                return false;
            }
            if(singer.Location == null){
                Log.Error("Singer location is null");
                return false;
            }
            singerLocation = singer.Location;
            speakerEmbedManager = null;
            if (File.Exists(Path.Join(singer.Location, "dsdur", "dsconfig.yaml"))) {
                rootPath = Path.Combine(singer.Location, "dsdur");
            } else {
                rootPath = DiffSingerUtils.AcousticRoot(singer.Location);
            }
            //Load Config
            var configPath = DiffSingerUtils.ResolvePathWithinRoot(rootPath, "dsconfig.yaml", singerLocation ?? rootPath);
            try {
                var configTxt = File.ReadAllText(configPath);
                dsConfig = Yaml.DefaultDeserializer.Deserialize<DsConfig>(configTxt);
            } catch(Exception e) {
                Log.Error(e, $"failed to load dsconfig from {configPath}");
                return false;
            }
            //Load language id if needed
            if (dsConfig.use_lang_id) {
                if (dsConfig.languages == null) {
                    Log.Error("\"languages\" field is not specified in dsconfig.yaml");
                    return false;
                }
                var langIdPath = DiffSingerUtils.ResolvePathWithinRoot(rootPath, dsConfig.languages, singerLocation ?? rootPath);
                try {
                    languageIds = DiffSingerUtils.LoadLanguageIds(langIdPath);
                } catch (Exception e) {
                    Log.Error(e, $"failed to load language id from {langIdPath}");
                    return false;
                }
            }
            this.frameMs = dsConfig.frameMs();
            //Load g2p
            g2p = LoadG2p(rootPath, dsConfig.use_lang_id);
            //Load phonemes list
            if (string.IsNullOrWhiteSpace(dsConfig.phonemes)) {
                Log.Error("\"phonemes\" field is not specified in dsconfig.yaml");
                return false;
            }
            string phonemesPath = DiffSingerUtils.ResolvePathWithinRoot(rootPath, dsConfig.phonemes, singerLocation ?? rootPath);
            try {
                phonemeTokens = DiffSingerUtils.LoadPhonemes(phonemesPath);
            } catch (Exception e) {
                Log.Error(e, $"failed to load phonemes from {phonemesPath}");
                return false;
            }
            //Load models
            if (string.IsNullOrWhiteSpace(dsConfig.linguistic)) {
                Log.Error("\"linguistic\" field is not specified in dsconfig.yaml");
                return false;
            }
            var linguisticModelPath = DiffSingerUtils.ResolvePathWithinRoot(rootPath, dsConfig.linguistic, singerLocation ?? rootPath);
            try {
                linguisticModel = sessions.Open(linguisticModelPath);
            } catch (Exception e) {
                Log.Error(e, $"failed to load linguistic model from {linguisticModelPath}");
                return false;
            }
            if (string.IsNullOrWhiteSpace(dsConfig.dur)) {
                Log.Error("\"dur\" field is not specified in dsconfig.yaml");
                return false;
            }
            var durationModelPath = DiffSingerUtils.ResolvePathWithinRoot(rootPath, dsConfig.dur, singerLocation ?? rootPath);
            try {
                durationModel = sessions.Open(durationModelPath);
            } catch (Exception e) {
                Log.Error(e, $"failed to load duration model from {durationModelPath}");
                return false;
            }
            return true;
        }

        protected string? FindDictionaryPath(string rootPath, string? specificDictionaryName = null) {
            var dirs = DiffSingerUtils.GetDictionarySearchDirs(rootPath, singerLocation, dsConfig?.phonemes);
            var names = specificDictionaryName == null ? new[] { "dsdict.yaml" } : new[] { specificDictionaryName, "dsdict.yaml" };
            return DiffSingerUtils.FindDictionaryPath(dirs, names);
        }

        protected IEnumerable<string> DictionaryPaths(string rootPath) {
            var path = FindDictionaryPath(rootPath, GetDictionaryName());
            return path != null ? new[] { path } : Array.Empty<string>();
        }

        protected virtual IG2p LoadG2p(string rootPath, bool useLangId = false) {
            var builder = G2pDictionary.NewBuilder();
            foreach (var path in DictionaryPaths(rootPath)) {
                try {
                    builder.Load(File.ReadAllText(path));
                } catch (Exception e) {
                    Log.Error(e, $"加载词典失败 {path}");
                }
            }
            return builder.AddSymbol("SP", true).AddSymbol("AP", true).Build();
        }

        //Check if the phoneme is supported. If unsupported, return an empty string.
        //And apply language prefix to phoneme
        string ValidatePhoneme(string phoneme){
            if(g2p.IsValidSymbol(phoneme) && phonemeTokens.ContainsKey(phoneme)){
                return phoneme;
            }
            var langCode = GetLangCode();
            if(langCode != String.Empty){
                var phonemeWithLanguage = langCode + "/" + phoneme;
                if(g2p.IsValidSymbol(phonemeWithLanguage)  && phonemeTokens.ContainsKey(phonemeWithLanguage)){
                    return phonemeWithLanguage;
                }
            }
            return String.Empty;
        }

        string[] ParsePhoneticHint(string phoneticHint) {
            return phoneticHint.Split()
                .Select(ValidatePhoneme)
                .Where(s => !String.IsNullOrEmpty(s)) // skip invalid symbols.
                .ToArray();
        }

        string[] GetSymbols(Note note) {
            //priority:
            //1. phonetic hint
            //2. query from g2p dictionary
            //3. treat lyric as phonetic hint, including single phoneme
            //4. empty
            if (!string.IsNullOrEmpty(note.phoneticHint)) {
                // Split space-separated symbols into an array.
                return ParsePhoneticHint(note.phoneticHint);
            }
            // User has not provided hint, query g2p dictionary.
            var g2presult = g2p.Query(note.lyric)
                ?? g2p.Query(note.lyric.ToLowerInvariant());
            if(g2presult != null) {
                return g2presult;
            }
            //not found in g2p dictionary, treat lyric as phonetic hint
            var lyricSplited = ParsePhoneticHint(note.lyric);
            if (lyricSplited.Length > 0) {
                return lyricSplited;
            }
            return new string[] { };
        }

        string GetSpeakerAtIndex(Note note, int index){
            var attr = note.phonemeAttributes?.FirstOrDefault(attr => attr.index == index) ?? default;
            var speaker = singer.Subbanks
                .Where(subbank => subbank.Color == attr.voiceColor && subbank.toneSet.Contains(note.tone))
                .FirstOrDefault();
            if(speaker is null) {
                return "";
            }
            return speaker.Suffix;
        }

        protected bool IsSyllableVowelExtensionNote(Note note) {
            return note.lyric.StartsWith("+~") || note.lyric.StartsWith("+*");
        }

        /// <summary>
        /// distribute phonemes to each note inside the group
        /// </summary>
        List<phonemesPerNote> ProcessWord(Note[] notes, string[] symbols){
            //Check if all phonemes are defined in dsdict.yaml (for their types)
            foreach (var symbol in symbols) {
                if (!g2p.IsValidSymbol(symbol)) {
                    throw new InvalidDataException(
                        $"Type definition of symbol \"{symbol}\" not found. Consider adding it to dsdict.yaml (or dsdict-<lang>.yaml) of the phonemizer.");
                }
            }
            var wordPhonemes = new List<phonemesPerNote>{
                new phonemesPerNote(-1, notes[0].tone)
            };
            var dsPhonemes = symbols
                .Select((symbol, index) => new dsPhoneme(symbol, GetSpeakerAtIndex(notes[0], index)))
                .ToArray();
            var isVowel = dsPhonemes.Select(s => g2p.IsVowel(s.Symbol)).ToArray();
            var isGlide = dsPhonemes.Select(s => g2p.IsGlide(s.Symbol)).ToArray();
            var nonExtensionNotes = notes.Where(n=>!IsSyllableVowelExtensionNote(n)).ToArray();
            var isStart = new bool[dsPhonemes.Length];
            if(isVowel.All(b=>!b)){
                isStart[0] = true;
            }
            for(int i=0; i<dsPhonemes.Length; i++){
                if(isVowel[i]){
                    //In "Consonant-Glide-Vowel" syllable, the glide phoneme is the first phoneme in the note's timespan.
                    if(i>=2 && isGlide[i-1] && !isVowel[i-2]){
                        isStart[i-1] = true;
                    }else{
                        isStart[i] = true;
                    }
                }
            }
            //distribute phonemes to notes
            var noteIndex = 0;
            for (int i = 0; i < dsPhonemes.Length; i++) {
                if (isStart[i] && noteIndex < nonExtensionNotes.Length) {
                    var note = nonExtensionNotes[noteIndex];
                    wordPhonemes.Add(new phonemesPerNote(note.position, note.tone));
                    noteIndex++;
                }
                wordPhonemes[^1].Phonemes.Add(dsPhonemes[i]);
            }
            return wordPhonemes;
        }

        int framesBetweenTickPos(double tickPos1, double tickPos2) {
            return (int)(timeAxis.TickPosToMsPos(tickPos2)/frameMs) 
                - (int)(timeAxis.TickPosToMsPos(tickPos1)/frameMs);
        }

        public static IEnumerable<double> CumulativeSum(IEnumerable<double> sequence, double start = 0) {
            double sum = start;
            foreach (var item in sequence) {
                sum += item;
                yield return sum;
            }
        }

        public static IEnumerable<int> CumulativeSum(IEnumerable<int> sequence, int start = 0) {
            int sum = start;
            foreach (var item in sequence) {
                sum += item;
                yield return sum;
            }
        }

        public List<double> stretch(IList<double> source, double ratio, double endPos) {
            //source：音素时长序列，单位ms
            //ratio：缩放比例
            //endPos：目标终点时刻，单位ms
            //输出：缩放后的音素位置，单位ms
            double startPos = endPos - source.Sum() * ratio;
            var result = CumulativeSum(source.Select(x => x * ratio).Prepend(0), startPos).ToList();
            result.RemoveAt(result.Count - 1);
            return result;
        }
        
        public DiffSingerSpeakerEmbedManager getSpeakerEmbedManager(){
            if(speakerEmbedManager is null) {
                speakerEmbedManager = new DiffSingerSpeakerEmbedManager(dsConfig, rootPath, singerLocation ?? rootPath);
            }
            return speakerEmbedManager;
        }

        int PhonemeTokenize(string phoneme){
            bool success = phonemeTokens.TryGetValue(phoneme, out int token);
            if(!success){
                throw new Exception($"Phoneme \"{phoneme}\" isn't supported by timing model. Please check {DiffSingerUtils.ResolvePathWithinRoot(rootPath, dsConfig.phonemes, singerLocation ?? rootPath)}");
            }
            return token;
        }
        
        protected override void ProcessPart(Note[][] phrase) {
            float padding = 500f;//Padding time for consonants at the beginning of a sentence, ms
            float frameMs = dsConfig.frameMs();
            var startMs = timeAxis.TickPosToMsPos(phrase[0][0].position) - padding;
            var lastNote = phrase[^1][^1];
            var endTick = lastNote.position+lastNote.duration;
            //[(Tick position of note, [phonemes])]
            //The first item of this list is for the consonants before the first note.
            var phrasePhonemes = new List<phonemesPerNote>{
                new phonemesPerNote(-1,phrase[0][0].tone, new List<dsPhoneme>{new dsPhoneme("SP", GetSpeakerAtIndex(phrase[0][0], 0))})
            };
            var notePhIndex = new List<int> { 1 };
            var wordFound = new bool[phrase.Length];
            foreach (int wordIndex in Enumerable.Range(0, phrase.Length)) {
                Note[] word = phrase[wordIndex];
                var symbols = GetSymbols(word[0]).Where(s => phonemeTokens.ContainsKey(s)).ToArray();
                if (symbols == null || symbols.Length == 0) {
                    symbols = new string[] { defaultPause };
                    wordFound[wordIndex] = false;
                } else {
                    wordFound[wordIndex] = true;
                }
                var wordPhonemes = ProcessWord(word, symbols);
                phrasePhonemes[^1].Phonemes.AddRange(wordPhonemes[0].Phonemes);
                phrasePhonemes.AddRange(wordPhonemes.Skip(1));
                notePhIndex.Add(notePhIndex[^1]+wordPhonemes.SelectMany(n=>n.Phonemes).Count());
            }
            
            phrasePhonemes.Add(new phonemesPerNote(endTick,lastNote.tone));
            phrasePhonemes[0].Position = timeAxis.MsPosToTickPos(
                timeAxis.TickPosToMsPos(phrasePhonemes[1].Position)-padding
                );
            //Linguistic Encoder
            var tokens = phrasePhonemes
                .SelectMany(n => n.Phonemes)
                .Select(p => (Int64)PhonemeTokenize(p.Symbol))
                .ToArray();
            var word_div = phrasePhonemes.Take(phrasePhonemes.Count-1)
                .Select(n => (Int64)n.Phonemes.Count)
                .ToArray();
            //Pairwise(phrasePhonemes)
            var word_dur = phrasePhonemes
                .Zip(phrasePhonemes.Skip(1), (a, b) => (long)framesBetweenTickPos(a.Position, b.Position))
                .ToArray();
            //Call Diffsinger Linguistic Encoder model
            var linguisticInputs = new List<NamedOnnxValue>();
            linguisticInputs.Add(NamedOnnxValue.CreateFromTensor("tokens",
                new DenseTensor<Int64>(tokens, new int[] { tokens.Length }, false)
                .Reshape(new int[] { 1, tokens.Length })));
            linguisticInputs.Add(NamedOnnxValue.CreateFromTensor("word_div",
                new DenseTensor<Int64>(word_div, new int[] { word_div.Length }, false)
                .Reshape(new int[] { 1, word_div.Length })));
            linguisticInputs.Add(NamedOnnxValue.CreateFromTensor("word_dur",
                new DenseTensor<Int64>(word_dur, new int[] { word_dur.Length }, false)
                .Reshape(new int[] { 1, word_dur.Length })));
            //Language id
            if(dsConfig.use_lang_id){
                var langIdByPhone = phrasePhonemes
                    .SelectMany(n => n.Phonemes)
                    .Select(p => (long)languageIds.GetValueOrDefault(p.Language(), 0))
                    .ToArray();
                var langIdTensor = new DenseTensor<Int64>(langIdByPhone, new int[] { langIdByPhone.Length }, false)
                    .Reshape(new int[] { 1, langIdByPhone.Length });
                linguisticInputs.Add(NamedOnnxValue.CreateFromTensor("languages", langIdTensor));
            }
            Tensor<float> encoder_out = null!;
            Tensor<bool> x_masks = null!;
            sessions.Use(linguisticModel, session => {
                Onnx.VerifyInputNames(session, linguisticInputs);
                using var outputs = session.Run(linguisticInputs);
                encoder_out = outputs.First(o => o.Name == "encoder_out").AsTensor<float>().Clone();
                x_masks = outputs.First(o => o.Name == "x_masks").AsTensor<bool>().Clone();
            });
            //Duration Predictor
            var ph_midi = phrasePhonemes
                .SelectMany(n=>Enumerable.Repeat((Int64)n.Tone, n.Phonemes.Count))
                .ToArray();
            //Call Diffsinger Duration Predictor model
            var durationInputs = new List<NamedOnnxValue>();
            durationInputs.Add(NamedOnnxValue.CreateFromTensor("encoder_out", encoder_out));
            durationInputs.Add(NamedOnnxValue.CreateFromTensor("x_masks", x_masks));
            durationInputs.Add(NamedOnnxValue.CreateFromTensor("ph_midi",
                new DenseTensor<Int64>(ph_midi, new int[] { ph_midi.Length }, false)
                .Reshape(new int[] { 1, ph_midi.Length })));
            //Speaker
            if(dsConfig.speakers != null){
                var speakerEmbedManager = getSpeakerEmbedManager();
                var speakersByPhone =  phrasePhonemes
                    .SelectMany(n => n.Phonemes)
                    .Select(p => p.Speaker)
                    .ToArray();
                var spkEmbedTensor = speakerEmbedManager.PhraseSpeakerEmbedByPhone(speakersByPhone);
                durationInputs.Add(NamedOnnxValue.CreateFromTensor("spk_embed", spkEmbedTensor));
            }
            List<double> durationFrames = null!;
            sessions.Use(durationModel, session => {
                bool feedWordInputs = string.Equals(dsConfig.dur_type, "rel", StringComparison.OrdinalIgnoreCase) ||
                    (string.IsNullOrEmpty(dsConfig.dur_type) && session.InputMetadata.ContainsKey("word_div"));
                if (feedWordInputs) {
                    durationInputs.AddRange(linguisticInputs.Where(input => input.Name is "word_div" or "word_dur"));
                }
                Onnx.VerifyInputNames(session, durationInputs);
                using var outputs = session.Run(durationInputs);
                durationFrames = outputs.First().AsTensor<float>().Select(x => (double)x).ToList();
            });

            //Alignment
            //(the index of the phoneme to be aligned, the Ms position of the phoneme)
            var phAlignPoints = new List<Tuple<int, double>>();
            phAlignPoints = CumulativeSum(phrasePhonemes.Select(n => n.Phonemes.Count).ToList(), 0)
                .Zip(phrasePhonemes.Skip(1), 
                    (a, b) => new Tuple<int, double>(a, timeAxis.TickPosToMsPos(b.Position)))
                .ToList();
            var positions = new List<double>();
            List<double> alignGroup = durationFrames.GetRange(1, phAlignPoints[0].Item1 - 1);
            
            var phs = phrasePhonemes.SelectMany(n => n.Phonemes).ToList();
            //The starting consonant's duration keeps unchanged
            positions.AddRange(stretch(alignGroup, frameMs, phAlignPoints[0].Item2));
            //Stretch the duration of the rest phonemes
            foreach (var pair in phAlignPoints.Zip(phAlignPoints.Skip(1), (a, b) => Tuple.Create(a, b))) {
                var currAlignPoint = pair.Item1;
                var nextAlignPoint = pair.Item2;
                alignGroup = durationFrames.GetRange(currAlignPoint.Item1, nextAlignPoint.Item1 - currAlignPoint.Item1);
                if (alignGroup.Count == 0) continue;
                double sum = alignGroup.Sum();
                if (sum <= 1e-6) {
                    alignGroup = Enumerable.Repeat(1.0, alignGroup.Count).ToList();
                    sum = alignGroup.Count;
                }
                double ratio = (nextAlignPoint.Item2 - currAlignPoint.Item2) / sum;
                positions.AddRange(stretch(alignGroup, ratio, nextAlignPoint.Item2));
            }

            //Convert the position sequence to tick and fill into the result list
            int index = 1;
            foreach (int wordIndex in Enumerable.Range(0, phrase.Length)) {
                Note[] word = phrase[wordIndex];
                var noteResult = new List<Tuple<string, int>>();
                if (!wordFound[wordIndex]){
                    //partResult[word[0].position] = noteResult;
                    continue;
                }
                if (word[0].lyric.StartsWith("+")) {
                    continue;
                }
                double notePos = timeAxis.TickPosToMsPos(word[0].position);//start position of the note, ms
                for (int phIndex = notePhIndex[wordIndex]; phIndex < notePhIndex[wordIndex + 1]; ++phIndex) {
                    if (!String.IsNullOrEmpty(phs[phIndex].Symbol)) {
                        noteResult.Add(Tuple.Create(phs[phIndex].Symbol, timeAxis.TicksBetweenMsPos(
                           notePos, positions[phIndex - 1])));
                    }
                }
                partResult[word[0].position] = noteResult;
            }
        }
    }

    struct dsPhoneme{
        public string Symbol;
        public string Speaker;

        public dsPhoneme(string symbol, string speaker){
            Symbol = symbol;
            Speaker = speaker;
        }

        public string Language(){
            return DiffSingerUtils.PhonemeLanguage(Symbol);
        }
    }

    class phonemesPerNote{
        public int Position;
        public int Tone;
        public List<dsPhoneme> Phonemes;

        public phonemesPerNote(int position, int tone, List<dsPhoneme> phonemes)
        {
            Position = position;
            Tone = tone;
            Phonemes = phonemes;
        }

        public phonemesPerNote(int position, int tone)
        {
            Position = position;
            Tone = tone;
            Phonemes = new List<dsPhoneme>();
        }
    }
}
