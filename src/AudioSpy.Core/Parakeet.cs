using SherpaOnnx;

namespace AudioSpy.Core;

/// <summary>NVIDIA Parakeet TDT, English. Runs on the processor, so it needs no particular graphics card.</summary>
public sealed class ParakeetTranscriber : ITranscriber
{
    readonly OfflineRecognizer _recognizer;

    public ParakeetTranscriber(string folder)
    {
        var config = new OfflineRecognizerConfig();
        config.ModelConfig.Transducer.Encoder = Path.Combine(folder, "encoder.int8.onnx");
        config.ModelConfig.Transducer.Decoder = Path.Combine(folder, "decoder.int8.onnx");
        config.ModelConfig.Transducer.Joiner = Path.Combine(folder, "joiner.int8.onnx");
        config.ModelConfig.Tokens = Path.Combine(folder, "tokens.txt");
        config.ModelConfig.ModelType = "nemo_transducer";
        config.ModelConfig.NumThreads = Math.Clamp(Environment.ProcessorCount / 3, 1, 6);
        _recognizer = new OfflineRecognizer(config);
    }

    public Task<List<Word>> TranscribeAsync(float[] audio, IReadOnlyList<Span> speech, string language, IProgress<double>? progress = null, CancellationToken ct = default) => Task.Run(() =>
    {
        var words = new List<Word>();
        var chunks = Chunks.Pack(speech);
        for (var c = 0; c < chunks.Count; c++)
        {
            ct.ThrowIfCancellationRequested();
            var (samples, map) = Chunks.Cut(audio, chunks[c]);
            using var stream = _recognizer.CreateStream();
            stream.AcceptWaveform(TimelineTrack.Rate, samples);
            lock (_recognizer) _recognizer.Decode(stream); // shared by the live preview and a script being made
            var result = stream.Result;
            words.AddRange(ToWords(result.Tokens, result.Timestamps, result.Durations, map));
            progress?.Report((c + 1.0) / chunks.Count);
        }
        return words;
    }, ct);

    /// <summary>Joins word pieces. A piece that begins a word starts with a space (or the "▁" marker).</summary>
    public static IEnumerable<Word> ToWords(string[]? tokens, float[]? starts, float[]? durations, IReadOnlyList<(double At, Span Source)> map)
    {
        if (tokens is null || starts is null) yield break;
        var (text, from, to) = ("", 0.0, 0.0);
        for (var i = 0; i < Math.Min(tokens.Length, starts.Length); i++)
        {
            var piece = tokens[i].Replace('▁', ' ');
            if (piece.StartsWith(' ') && text.Length > 0) { yield return Chunks.Place(text, from, to, map); text = ""; }
            piece = piece.Trim();
            if (piece.Length == 0) continue;
            if (text.Length == 0) from = starts[i];
            text += piece;
            to = starts[i] + (durations is not null && i < durations.Length ? durations[i] : 0.08);
        }
        if (text.Length > 0) yield return Chunks.Place(text, from, to, map);
    }

    public void Dispose() => _recognizer.Dispose();
}
