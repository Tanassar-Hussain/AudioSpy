using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace AudioSpy.Core;

/// <summary>Downloads the speech models once, checks them, and keeps them on this PC.</summary>
public sealed class ModelStore(string folder)
{
    sealed record Model(string File, string Url, long Size, string Sha256);

    const string Releases = "https://github.com/k2-fsa/sherpa-onnx/releases/download/";
    static readonly Model
        Whisper = new("ggml-large-v3-turbo-q5_0.bin", "https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-large-v3-turbo-q5_0.bin", 574041195, "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2"),
        Vad = new("silero_vad.onnx", Releases + "asr-models/silero_vad.onnx", 643854, "9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6"),
        Segmentation = new("pyannote-segmentation-3-0.onnx", "https://huggingface.co/csukuangfj/sherpa-onnx-pyannote-segmentation-3-0/resolve/9403a6902bb58e3d5ae8c7e77c3422de279db2e0/model.onnx", 5992913, "220ad67ca923bef2fa91f2390c786097bf305bceb5e261d4af67b38e938e1079"),
        Embedding = new("nemo_en_titanet_small.onnx", Releases + "speaker-recongition-models/nemo_en_titanet_small.onnx", 40257283, "ad4a1802485d8b34c722d2a9d04249662f2ece5d28a7a039063ca22f515a789e");
    const string ParakeetUrl = "https://huggingface.co/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8/resolve/84b478d541cdbf0c296a7ab5f1e20a6f8f998114/";
    static readonly Model[] Parakeet =
    [
        new(@"parakeet-tdt-0.6b-v2\tokens.txt", ParakeetUrl + "tokens.txt", 9384, "ec182b70dd42113aff6c5372c75cac58c952443eb22322f57bbd7f53977d497d"),
        new(@"parakeet-tdt-0.6b-v2\joiner.int8.onnx", ParakeetUrl + "joiner.int8.onnx", 1739080, "77a29f3e5ac7d37074e0af465391b80f314015d5b97f0f90c6c7767f1d56f428"),
        new(@"parakeet-tdt-0.6b-v2\decoder.int8.onnx", ParakeetUrl + "decoder.int8.onnx", 7257753, "4d097bae3bac5c96018d5293ba39f1b657296102b142affda40378f38b020f41"),
        new(@"parakeet-tdt-0.6b-v2\encoder.int8.onnx", ParakeetUrl + "encoder.int8.onnx", 652282309, "92a10bd9c23936ea0566c29f963bc57c2a5df4261b6a8921c39abea66557ca8b"),
    ];

    /// <summary>
    /// English uses Parakeet: on a real meeting it made fewer mistakes than Whisper (20.3% against 23.9%) and
    /// missed far fewer clearly spoken words (2.5% against 6.8%). Whisper covers every other language.
    /// </summary>
    static bool UsesParakeet(string language) => language == "en";
    static Model[] Needed(string language) => [Vad, Segmentation, Embedding, .. UsesParakeet(language) ? Parakeet : [Whisper]];

    string PathOf(Model m) => Path.Combine(folder, m.File);
    bool Present(Model m) => new FileInfo(PathOf(m)) is { Exists: true } f && f.Length == m.Size;

    public bool Ready(string language) => Needed(language).All(Present);
    public long BytesToDownload(string language) => Needed(language).Where(m => !Present(m)).Sum(m => m.Size);
    public EngineModels Models => new(PathOf(Vad), PathOf(Segmentation), PathOf(Embedding));

    readonly Dictionary<bool, ITranscriber> _loaded = [];

    /// <summary>Loads the speech model for a language, or returns it if it is already loaded.</summary>
    public ITranscriber LoadTranscriber(string language)
    {
        lock (_loaded)
        {
            if (_loaded.TryGetValue(UsesParakeet(language), out var ready)) return ready;
            return _loaded[UsesParakeet(language)] = UsesParakeet(language) ? new ParakeetTranscriber(Path.GetDirectoryName(PathOf(Parakeet[0]))!) : new Transcriber(PathOf(Whisper));
        }
    }

    /// <summary>Fetches whatever is missing. An interrupted download continues where it stopped.</summary>
    public async Task DownloadAsync(string language, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        long total = Math.Max(1, BytesToDownload(language)), done = 0;
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        foreach (var m in Needed(language).Where(m => !Present(m)))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PathOf(m))!);
            var part = PathOf(m) + ".part";
            for (var attempt = 1; ; attempt++)
            {
                try { await Fetch(http, m, part, n => progress?.Report((double)(done + n) / total), ct); break; }
                catch (Exception e) when (attempt < 4 && !ct.IsCancellationRequested && e is HttpRequestException or IOException or TimeoutException)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
                }
            }
            string hash;
            await using (var f = File.OpenRead(part)) hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct));
            if (hash != m.Sha256)
            {
                File.Delete(part);
                throw new InvalidDataException($"The download of {m.File} was damaged. Please try again.");
            }
            File.Move(part, PathOf(m), true);
            done += m.Size;
        }
    }

    static async Task Fetch(HttpClient http, Model m, string part, Action<long> report, CancellationToken ct)
    {
        await using var file = new FileStream(part, FileMode.OpenOrCreate, FileAccess.Write);
        if (file.Length > m.Size) file.SetLength(0);
        if (file.Length == m.Size) return;
        using var request = new HttpRequestMessage(HttpMethod.Get, m.Url);
        if (file.Length > 0) request.Headers.Range = new RangeHeaderValue(file.Length, null);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != System.Net.HttpStatusCode.PartialContent) file.SetLength(0);
        file.Seek(0, SeekOrigin.End);
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[1 << 17];
        while (true)
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stall.CancelAfter(TimeSpan.FromSeconds(30));
            int n;
            try { n = await body.ReadAsync(buffer, stall.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("The download stalled."); }
            if (n == 0) break;
            await file.WriteAsync(buffer.AsMemory(0, n), ct);
            report(file.Length);
        }
        if (file.Length < m.Size) throw new IOException("The connection closed early.");
    }
}
