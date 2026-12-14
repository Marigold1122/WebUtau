using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;

namespace WebUtau.ServiceCore;

public sealed class MidiBudgetValidator(ServiceRuntimeOptions options) {
    public string? Validate(byte[] bytes) {
        using var stream = new MemoryStream(bytes, false);
        return Validate(stream);
    }

    public string? Validate(MemoryStream stream) {
        if (stream.Length > options.MaxMidiBytes) return "midi_too_large";
        if (stream.Length == 0) return "empty_midi";
        try {
            stream.Position = 0;
            var midi = MidiFile.Read(stream);
            // OpenUtau 使用四分音符分辨率做坐标换算，不支持 SMPTE 时间码。
            if (midi.TimeDivision is not TicksPerQuarterNoteTimeDivision ppq || ppq.TicksPerQuarterNote <= 0)
                return "invalid_midi";
            int tracks = 0, notes = 0;
            foreach (var track in midi.GetTrackChunks()) {
                var count = track.GetNotes().Count;
                if (count == 0) continue;
                notes += count;
                if (notes > options.MaxNoteCount) return "too_many_notes";
                if (++tracks > options.MaxVocalTracks) return "too_many_tracks";
            }
            if (notes == 0) return "empty_midi";
            var duration = midi.GetDuration<MetricTimeSpan>();
            return duration.TotalMicroseconds > options.MaxSongDurationSeconds * 1_000_000L ? "song_too_long" : null;
        } catch (Exception ex) when (ex is not OutOfMemoryException) {
            return "invalid_midi";
        }
    }
}
