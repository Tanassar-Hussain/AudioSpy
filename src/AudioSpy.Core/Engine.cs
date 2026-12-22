using SherpaOnnx;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace AudioSpy.Core;

public readonly record struct Span(double Start, double End) { public double Length => End - Start; }

/// <summary>A transcribed word, in seconds from the start of the track.</summary>
public sealed record Word(double Start, double End, string Text);

/// <summary>A stretch of speech by one detected voice.</summary>
public sealed record VoiceSpan(double Start, double End, int Voice);

public sealed record EngineModels(string Vad, string Segmentation, string Embedding);

/// <summary>Finds where people are speaking.</summary>
public static class SpeechFinder
{
    public static List<Span> Find(string vadModel, float[] audio, CancellationToken ct = default)
    {
        var config = new VadModelConfig { SampleRate = TimelineTrack.Rate, NumThreads = 1 };
        config.SileroVad.Model = vadModel;
        config.SileroVad.Threshold = 0.4f;
        config.SileroVad.MinSilenceDuration = 0.4f;
        config.SileroVad.MinSpeechDuration = 0.1f; // keep "yes", "no" and "bye"
        config.SileroVad.MaxSpeechDuration = 25f;
        config.SileroVad.WindowSize = 512;
        using var vad = new VoiceActivityDetector(config, 60);
        var found = new List<Span>();
        void Collect()
        {
            while (!vad.IsEmpty())
            {
                var s = vad.Front();
                found.Add(new((double)s.Start / TimelineTrack.Rate, (double)(s.Start + s.Samples.Length) / TimelineTrack.Rate));
                vad.Pop();
            }
        }
        var window = new float[512];
        for (var i = 0; i + window.Length <= audio.Length; i += window.Length)
        {
            if (i % (512 * 1000) == 0) ct.ThrowIfCancellationRequested();
            Array.Copy(audio, i, window, 0, window.Length);
            vad.AcceptWaveform(window);
            Collect();
        }
        vad.Flush();
        Collect();
        return Pad(found, 0.2, (double)audio.Length / TimelineTrack.Rate);
    }

    /// <summary>Widens each span so word edges are not clipped, without letting neighbours overlap.</summary>
    public static List<Span> Pad(IReadOnlyList<Span> spans, double pad, double length)
    {
        var result = new List<Span>();
        for (var i = 0; i < spans.Count; i++)
        {
            var start = Math.Max(result.Count > 0 ? result[^1].End : 0, spans[i].Start - pad);
            var limit = i + 1 < spans.Count ? (spans[i].End + spans[i + 1].Start) / 2 : length;
            result.Add(new(start, Math.Max(start, Math.Min(spans[i].End + pad, Math.Max(limit, spans[i].End)))));
        }
        return result;
    }
}

/// <summary>Packs speech into model-sized chunks and maps word times back to the recording.</summary>
public static class Chunks
{
    const double MaxChunk = 28, Gap = 0.4; // Whisper reads 30 s at a time

    /// <summary>Groups speech into chunks of at most 28 s so every pass of the model is well used.</summary>
    public static List<List<Span>> Pack(IReadOnlyList<Span> speech)
    {
        var chunks = new List<List<Span>>();
        var size = double.MaxValue;
        foreach (var s in speech)
        {
            for (var at = s.Start; at < s.End; at += MaxChunk)
            {
                var part = new Span(at, Math.Min(s.End, at + MaxChunk));
                if (size + Gap + part.Length > MaxChunk) { chunks.Add([]); size = 0; }
                chunks[^1].Add(part);
                size += Gap + part.Length;
            }
        }
        return chunks;
    }

    public static (float[] Samples, List<(double At, Span Source)> Map) Cut(float[] audio, List<Span> parts)
    {
        const int rate = TimelineTrack.Rate;
        var map = new List<(double, Span)>();
        var samples = new List<float>();
        foreach (var p in parts)
        {
            if (samples.Count > 0) samples.AddRange(new float[(int)(Gap * rate)]);
            map.Add(((double)samples.Count / rate, p));
            var from = Math.Clamp((int)(p.Start * rate), 0, audio.Length);
            samples.AddRange(audio.AsSpan(from, Math.Clamp((int)(p.End * rate) - from, 0, audio.Length - from)));
        }
        // whisper.cpp skips clips under a second, which would lose a lone "yes".
        if (samples.Count < rate * 5 / 4) samples.AddRange(new float[rate * 5 / 4 - samples.Count]);
        return (samples.ToArray(), map);
    }

    /// <summary>
    /// Maps a word from chunk time back to the recording. A word never outlasts the stretch of speech it began
    /// in: Whisper often times a final full stop after the next silence, which would glue separate turns together.
    /// </summary>
    public static Word Place(string text, double start, double end, IReadOnlyList<(double At, Span Source)> map)
    {
        var (at, source) = map.LastOrDefault(m => m.At <= start + 0.01, map[0]);
        var from = Math.Clamp(source.Start + (start - at), source.Start, source.End);
        return new(from, Math.Clamp(source.Start + (end - at), from, Math.Min(source.End, from + 1.5)), text);
    }
}

/// <summary>Speech to text with word times.</summary>
public interface ITranscriber : IDisposable
{
    /// <param name="language">Language code, or "auto".</param>
    Task<List<Word>> TranscribeAsync(float[] audio, IReadOnlyList<Span> speech, string language, IProgress<double>? progress = null, CancellationToken ct = default);
}

/// <summary>Whisper: many languages. Uses the NVIDIA GPU when it can, then any GPU, then the CPU.</summary>
public sealed class Transcriber : ITranscriber
{

    readonly WhisperFactory _factory;

    static Transcriber() => RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Cuda, RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu];

    public Transcriber(string modelPath, WhisperAlignmentHeadsPreset heads = WhisperAlignmentHeadsPreset.LargeV3Turbo) => _factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions
    {
        UseDtwTimeStamps = true,
        HeadsPreset = heads,
        UseFlashAttention = false, // whisper.cpp cannot produce DTW word times with flash attention
    });

    public static string Hardware => RuntimeOptions.LoadedLibrary?.ToString() ?? "not loaded";

    public async Task<List<Word>> TranscribeAsync(float[] audio, IReadOnlyList<Span> speech, string language, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var words = new List<Word>();
        var builder = _factory.CreateBuilder().WithNoContext().WithTokenTimestamps();
        builder = language == "auto" ? builder.WithLanguageDetection() : builder.WithLanguage(language);
        await using var processor = builder.Build();
        var chunks = Chunks.Pack(speech);
        for (var c = 0; c < chunks.Count; c++)
        {
            var (samples, map) = Chunks.Cut(audio, chunks[c]);
            await foreach (var segment in processor.ProcessAsync(samples, ct)) words.AddRange(ToWords(segment, map));
            progress?.Report((c + 1.0) / chunks.Count);
        }
        return words;
    }

    static IEnumerable<Word> ToWords(SegmentData segment, List<(double At, Span Source)> map)
    {
        // Word times come from token times by character position, so characters split over several tokens are safe.
        var text = segment.Text;
        var marks = new List<(int Char, double Time)>();
        var position = 0;
        foreach (var token in segment.Tokens ?? [])
        {
            if (token.Text is null || token.Text.StartsWith("[_") || token.Text.StartsWith("<|")) continue;
            marks.Add((position, (token.DtwTimestamp >= 0 ? token.DtwTimestamp : token.Start) / 100.0));
            position += token.Text.Length;
        }
        double start = segment.Start.TotalSeconds, end = Math.Max(start, segment.End.TotalSeconds);
        double TimeAt(int c)
        {
            if (marks.Count == 0 || position != text.Length) return start + (end - start) * c / Math.Max(1, text.Length);
            var i = marks.FindLastIndex(m => m.Char <= c);
            return i < 0 ? marks[0].Time : marks[i].Time;
        }
        for (var i = 0; i < text.Length;)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            var from = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
            if (i == from) break;
            yield return Chunks.Place(text[from..i], TimeAt(from), TimeAt(i - 1), map);
        }
    }

    public void Dispose() => _factory.Dispose();
}

/// <summary>Works out how many people spoke and when, and turns each voice into a comparable voiceprint.</summary>
public sealed class VoiceSeparator(EngineModels models)
{
    /// <summary>
    /// Deliberately splits voices finely. No single value suits both short and long meetings, so
    /// <see cref="MergeVoices"/> then joins the pieces that belong to one person.
    /// </summary>
    public float Threshold { get; init; } = 0.65f;

    /// <summary>Within one meeting, voices at least this alike are the same person. Tuned on three real meetings.</summary>
    public const float SamePerson = 0.70f;

    /// <summary>
    /// Needed to recognise someone from an earlier meeting. In real meetings the right person scored
    /// 0.91 to 0.95, the closest wrong one 0.71 and strangers under 0.25, so below this we do not guess.
    /// </summary>
    public const float KnownPerson = 0.75f;
    static int Threads => Math.Clamp(Environment.ProcessorCount / 3, 1, 6);

    public List<VoiceSpan> Separate(float[] audio, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (audio.Length < TimelineTrack.Rate) return [];
        var config = new OfflineSpeakerDiarizationConfig();
        config.Segmentation.Pyannote.Model = models.Segmentation;
        config.Segmentation.Pyannote.WindowShiftRatio = 0.25f;
        config.Segmentation.NumThreads = Threads;
        config.Embedding.Model = models.Embedding;
        config.Embedding.NumThreads = Threads;
        config.Clustering.Threshold = Threshold;
        using var diarizer = new OfflineSpeakerDiarization(config);
        OfflineSpeakerDiarizationProgressCallback report = (done, total, _) => { progress?.Report((double)done / Math.Max(1, total)); return 0; };
        var spans = diarizer.ProcessWithCallback(audio, report, IntPtr.Zero);
        GC.KeepAlive(report);
        ct.ThrowIfCancellationRequested();
        return [.. spans.Select(s => new VoiceSpan(s.Start, s.End, s.Speaker)).OrderBy(s => s.Start)];
    }

    /// <summary>Finds the people in a recording: who spoke when, and a voiceprint for each of them.</summary>
    public (List<VoiceSpan> Spans, Dictionary<int, float[]> Prints) FindPeople(float[] audio, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var spans = Separate(audio, progress, ct);
        var perSpan = Voiceprints(audio, [.. spans.Select((s, i) => s with { Voice = i })]);
        return MergeVoices(spans, perSpan);
    }

    /// <summary>
    /// Joins voices whose average voiceprints match, closest pair first. Scraps too short to be a real
    /// participant join whoever they sound most like. Voices are renumbered in order of appearance.
    /// </summary>
    public static (List<VoiceSpan> Spans, Dictionary<int, float[]> Prints) MergeVoices(IReadOnlyList<VoiceSpan> spans, IReadOnlyDictionary<int, float[]> perSpan)
    {
        if (spans.Count == 0) return ([], []);
        double Length(int i) => spans[i].End - spans[i].Start;
        var groups = Enumerable.Range(0, spans.Count).Where(perSpan.ContainsKey).GroupBy(i => spans[i].Voice)
            .Select(g => (Members: g.ToList(), Sum: Sum(g.Select(i => Scale(perSpan[i], (float)Math.Min(Length(i), 15)))))).ToList();
        if (groups.Count == 0) return ([.. spans.Select(s => s with { Voice = 0 })], []);

        while (groups.Count > 1)
        {
            var (best, x, y) = (-1f, 0, 0);
            var unit = groups.Select(g => Normalise(g.Sum)).ToList();
            for (var i = 0; i < unit.Count; i++)
                for (var j = i + 1; j < unit.Count; j++)
                    if (Similarity(unit[i], unit[j]) is var sim && sim > best) (best, x, y) = (sim, i, j);
            if (best < SamePerson) break;
            groups[x] = ([.. groups[x].Members, .. groups[y].Members], Sum([groups[x].Sum, groups[y].Sum]));
            groups.RemoveAt(y);
        }

        var enough = Math.Max(3.0, 0.004 * Enumerable.Range(0, spans.Count).Sum(Length));
        var real = groups.Where(g => g.Members.Sum(Length) >= enough).ToList();
        if (real.Count == 0) real = [groups.MaxBy(g => g.Members.Sum(Length))];
        var centres = real.Select(g => Normalise(g.Sum)).ToList();
        int Nearest(float[] print) => Enumerable.Range(0, centres.Count).MaxBy(k => Similarity(print, centres[k]));

        var owner = new int[spans.Count];
        Array.Fill(owner, -1);
        for (var k = 0; k < real.Count; k++) foreach (var i in real[k].Members) owner[i] = k;
        foreach (var g in groups.Except(real)) { var k = Nearest(Normalise(g.Sum)); foreach (var i in g.Members) owner[i] = k; }
        for (var i = 0; i < owner.Length; i++) if (owner[i] < 0) owner[i] = i > 0 ? owner[i - 1] : owner.FirstOrDefault(o => o >= 0, 0);

        var order = owner.Distinct().Select((k, n) => (k, n)).ToDictionary(p => p.k, p => p.n);
        return ([.. spans.Select((s, i) => s with { Voice = order[owner[i]] })], order.ToDictionary(p => p.Value, p => centres[p.Key]));
    }

    static float[] Scale(float[] v, float by) => [.. v.Select(x => x * by)];
    static float[] Sum(IEnumerable<float[]> vs) => vs.Aggregate((a, b) => [.. a.Zip(b, (x, y) => x + y)]);

    /// <summary>A normalised voiceprint for each voice, from its longest stretches (up to 40 s).</summary>
    public Dictionary<int, float[]> Voiceprints(float[] audio, IReadOnlyList<VoiceSpan> spans)
    {
        using var extractor = new SpeakerEmbeddingExtractor(new SpeakerEmbeddingExtractorConfig { Model = models.Embedding, NumThreads = Threads });
        var prints = new Dictionary<int, float[]>();
        foreach (var voice in spans.GroupBy(s => s.Voice))
        {
            using var stream = extractor.CreateStream();
            var taken = 0.0;
            foreach (var s in voice.OrderByDescending(s => s.End - s.Start).TakeWhile(_ => taken < 40))
            {
                var from = Math.Clamp((int)(s.Start * TimelineTrack.Rate), 0, audio.Length);
                var to = Math.Clamp((int)(Math.Min(s.End, s.Start + 15) * TimelineTrack.Rate), from, audio.Length);
                stream.AcceptWaveform(TimelineTrack.Rate, audio[from..to]);
                taken += (to - from) / (double)TimelineTrack.Rate;
            }
            stream.InputFinished();
            if (taken < 0.5 || !extractor.IsReady(stream)) continue;
            prints[voice.Key] = Normalise(extractor.Compute(stream));
        }
        return prints;
    }

    public static float[] Normalise(float[] v)
    {
        var n = MathF.Sqrt(v.Sum(x => x * x));
        return n < 1e-8f ? v : [.. v.Select(x => x / n)];
    }

    public static float Similarity(float[] a, float[] b) => a.Length != b.Length ? 0 : a.Zip(b, (x, y) => x * y).Sum();
}
