using SherpaOnnx;

namespace AudioSpy.Core;

public sealed record LiveLine(double Start, string Name, string Text);

/// <summary>
/// Shows rough text while the meeting runs. It only reads what the recorder has already saved, so it can
/// fall behind or fail without affecting the recording. The final script is always made from the full recording.
/// </summary>
public sealed class LivePreview : IAsyncDisposable
{
    readonly CancellationTokenSource _stop = new();
    readonly Task _work;

    public event Action<LiveLine>? Heard;
    public event Action<string>? Stopped;

    public LivePreview(MeetingRecorder recorder, string folder, ITranscriber transcriber, EngineModels models, VoiceBook voices, ProcessOptions options)
    {
        _work = Task.Run(async () =>
        {
            try
            {
                using var others = new Track(Path.Combine(folder, MeetingRecorder.OthersFile), models.Vad);
                using var mic = new Track(Path.Combine(folder, MeetingRecorder.MicFile), models.Vad);
                var separator = new VoiceSeparator(models);
                while (true)
                {
                    var (othersReady, micReady) = recorder.Written;
                    foreach (var (track, ready, isMic) in new[] { (others, othersReady, false), (mic, micReady, true) })
                        foreach (var (start, audio) in track.NewSpeech(ready))
                        {
                            var length = (double)audio.Length / TimelineTrack.Rate;
                            var words = await transcriber.TranscribeAsync(audio, [new(0, length)], options.Language, null, _stop.Token);
                            if (words.Count == 0) continue;
                            var name = isMic ? options.SharedMic ? "Your room" : options.MyName : "Others";
                            if ((!isMic || options.SharedMic) && length >= 1.5 && voices.Names.Count > 0
                                && separator.Voiceprints(audio, [new(0, length, 0)]).GetValueOrDefault(0) is { } print && voices.Match(print) is { } known) name = known.Name;
                            Heard?.Invoke(new(start, name, string.Join(' ', words.Select(w => w.Text))));
                        }
                    await Task.Delay(500, _stop.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Stopped?.Invoke(e.Message); }
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _work;
        _stop.Dispose();
    }

    sealed class Track : IDisposable
    {
        readonly FileStream _file;
        readonly VoiceActivityDetector _vad;
        readonly float[] _window = new float[512];
        long _read, _vadStart;

        public Track(string path, string vadModel)
        {
            _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var config = new VadModelConfig { SampleRate = TimelineTrack.Rate, NumThreads = 1 };
            config.SileroVad.Model = vadModel;
            config.SileroVad.MinSilenceDuration = 0.5f;
            config.SileroVad.MaxSpeechDuration = 12;
            config.SileroVad.WindowSize = 512;
            _vad = new VoiceActivityDetector(config, 30);
        }

        public IEnumerable<(double Start, float[] Audio)> NewSpeech(long ready)
        {
            // A slow PC skips ahead rather than showing ever older text.
            if (ready - _read > TimelineTrack.Rate * 45) { _vad.Reset(); _read = _vadStart = ready - TimelineTrack.Rate * 5; }
            var bytes = new byte[1024];
            _file.Position = 44 + _read * 2;
            while (_read + 512 <= ready && _file.ReadAtLeast(bytes, 1024, false) == 1024)
            {
                for (var i = 0; i < 512; i++) _window[i] = BitConverter.ToInt16(bytes, i * 2) / 32768f;
                _vad.AcceptWaveform(_window);
                _read += 512;
                while (!_vad.IsEmpty())
                {
                    var s = _vad.Front();
                    var (start, audio) = ((double)(_vadStart + s.Start) / TimelineTrack.Rate, s.Samples);
                    _vad.Pop();
                    yield return (start, audio);
                }
            }
        }

        public void Dispose() { _vad.Dispose(); _file.Dispose(); }
    }
}
