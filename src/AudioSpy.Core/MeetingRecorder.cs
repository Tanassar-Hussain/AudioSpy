using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AudioSpy.Core;

/// <summary>
/// Records a meeting as two aligned tracks: what the PC plays (everyone else) and the microphone (you).
/// Every active output is captured, because meeting apps often play to a headset that is not the Windows
/// default. Devices are re-checked every second, so plugging in a headset mid-call loses at most a moment.
/// </summary>
public sealed class MeetingRecorder : IDisposable
{
    public const string OthersFile = "others.wav", MicFile = "me.wav";

    readonly Dictionary<string, Source> _sources = [];
    readonly CancellationTokenSource _stop = new();
    readonly TimelineTrack _others, _mic;
    readonly string? _micId;
    readonly long _start;
    readonly Thread _thread;
    float _othersPeak, _micPeak;
    volatile bool _micMuted;

    public MeetingRecorder(string folder, string? micDeviceId = null)
    {
        Directory.CreateDirectory(folder);
        _others = new TimelineTrack(Path.Combine(folder, OthersFile));
        _mic = new TimelineTrack(Path.Combine(folder, MicFile));
        _micId = micDeviceId;
        _start = Stopwatch.GetTimestamp();
        _thread = new Thread(Run) { IsBackground = true, Name = "meeting-recorder" };
        _thread.Start();
    }

    /// <summary>While true, the microphone is recorded as silence.</summary>
    public bool MicMuted { get => _micMuted; set => _micMuted = value; }

    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_start);
    public long LateSamples => _others.LateSamples + _mic.LateSamples;

    /// <summary>Devices currently being recorded, or the reason one could not be opened.</summary>
    public IReadOnlyList<string> Status { get; private set; } = [];

    /// <summary>True once a microphone is being captured.</summary>
    public bool HasMic { get; private set; }
    public bool HasOutput { get; private set; }

    /// <summary>Set if saving stopped working (for example a full disk). What was saved before stays usable.</summary>
    public string? Failure { get; private set; }

    /// <summary>Samples of each track that are safely on disk.</summary>
    public (long Others, long Mic) Written => (_others.Written, _mic.Written);

    /// <summary>Loudest sample on each track since the last call, for level meters.</summary>
    public (float Others, float Mic) TakePeaks() => (Interlocked.Exchange(ref _othersPeak, 0), Interlocked.Exchange(ref _micPeak, 0));

    static long ToSamples(TimeSpan t) => (long)(t.TotalSeconds * TimelineTrack.Rate);

    void Run()
    {
        // Keep the PC awake: going to sleep would silently cut the recording.
        SetThreadExecutionState(Continuous | SystemRequired);
        using var devices = new MMDeviceEnumerator();
        while (!_stop.IsCancellationRequested)
        {
            try { Reconcile(devices); }
            catch (Exception e) { Status = [$"Audio devices unavailable: {e.Message}"]; }
            // Two seconds of slack lets every source deliver before a moment is finalised.
            Flush(ToSamples(Elapsed - TimeSpan.FromSeconds(2)));
            _stop.Token.WaitHandle.WaitOne(1000);
        }
        foreach (var s in _sources.Values) s.Dispose();
        Flush(ToSamples(Elapsed));
        SetThreadExecutionState(Continuous);
    }

    void Flush(long until)
    {
        if (Failure is not null) return;
        try { _others.FlushUntil(until); _mic.FlushUntil(until); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Failure = $"Recording could not be saved: {e.Message}"; }
    }

    const uint Continuous = 0x80000000, SystemRequired = 1;
    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);

    void Reconcile(MMDeviceEnumerator devices)
    {
        var wanted = new Dictionary<string, (MMDevice Device, bool Loopback)>();
        foreach (var d in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)) wanted["out:" + d.ID] = (d, true);
        if (FindMic(devices) is { } mic) wanted["mic:" + mic.ID] = (mic, false);

        foreach (var key in _sources.Keys.Where(k => !wanted.ContainsKey(k) || _sources[k].Ended).ToList())
        {
            _sources[key].Dispose();
            _sources.Remove(key);
        }

        var status = new List<string>();
        foreach (var (key, (device, loopback)) in wanted)
        {
            var label = (loopback ? "Speaker: " : "Microphone: ") + device.FriendlyName;
            if (!_sources.ContainsKey(key))
            {
                try { _sources[key] = new Source(this, device, loopback); }
                catch (Exception e) { status.Add($"{label} could not be opened ({e.Message})"); continue; }
            }
            status.Add(label);
        }
        HasMic = _sources.Keys.Any(k => k.StartsWith("mic:"));
        HasOutput = _sources.Keys.Any(k => k.StartsWith("out:"));
        Status = status;
    }

    /// <summary>Microphones that can be chosen, as (id, name).</summary>
    public static List<(string Id, string Name)> Microphones()
    {
        using var devices = new MMDeviceEnumerator();
        return [.. devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).Select(d => (d.ID, d.FriendlyName))];
    }

    MMDevice? FindMic(MMDeviceEnumerator devices)
    {
        var active = devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).ToList();
        if (active.FirstOrDefault(d => d.ID == _micId) is { } chosen) return chosen;
        return devices.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)
            ? devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)
            : active.FirstOrDefault();
    }

    void OnAudio(bool loopback, long index, ReadOnlySpan<float> samples)
    {
        if (!loopback && _micMuted) return;
        if (Failure is not null) return;
        try { (loopback ? _others : _mic).Add(index, samples); }
        catch (IOException e) { Failure = $"Recording could not be saved: {e.Message}"; return; }
        var peak = 0f;
        foreach (var s in samples) peak = Math.Max(peak, Math.Abs(s));
        ref var slot = ref loopback ? ref _othersPeak : ref _micPeak;
        if (peak > slot) slot = peak;
    }

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _thread.Join();
        foreach (var track in new[] { _others, _mic })
            try { track.Dispose(); } catch (IOException e) { Failure ??= $"Recording could not be saved: {e.Message}"; }
    }

    /// <summary>One capture stream, placed on the meeting timeline by its hardware timestamps.</summary>
    sealed class Source : IDisposable
    {
        const int Tolerance = TimelineTrack.Rate / 20; // 50 ms

        readonly MeetingRecorder _owner;
        readonly WasapiRecorder _recorder;
        readonly bool _loopback;
        long _next = -1;

        public Source(MeetingRecorder owner, MMDevice device, bool loopback)
        {
            (_owner, _loopback) = (owner, loopback);
            // Windows itself converts to 16 kHz mono, whatever the device's native format.
            var builder = new WasapiRecorderBuilder().WithDevice(device).WithSharedMode().WithBufferLength(200)
                .WithFormat(WaveFormat.CreateIeeeFloatWaveFormat(TimelineTrack.Rate, 1));
            if (loopback) builder = builder.WithLoopbackCapture();
            _recorder = builder.Build();
            _recorder.DataAvailable += OnData;
            _recorder.RecordingStopped += (_, _) => Ended = true;
            _recorder.StartRecording();
        }

        public bool Ended { get; private set; }

        void OnData(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
        {
            var samples = MemoryMarshal.Cast<byte, float>(buffer);
            if (samples.IsEmpty) return;
            // qpcPosition is in 100 ns units on the same clock as Stopwatch.
            var startTicks = (long)(_owner._start * (1e7 / Stopwatch.Frequency));
            var heardAt = (long)((qpcPosition - startTicks) / 1e7 * TimelineTrack.Rate);
            if (_next < 0 || heardAt > _next + Tolerance) _next = heardAt;      // first packet, or a gap
            else if (heardAt < _next - Tolerance)                               // clock ran ahead: skip the excess
            {
                var skip = (int)Math.Min(samples.Length, _next - heardAt);
                samples = samples[skip..];
            }
            if (_next < 0)
            {
                var skip = (int)Math.Min(samples.Length, -_next);
                samples = samples[skip..];
                _next += skip;
            }
            if (samples.IsEmpty) return;
            if (!flags.HasFlag(AudioClientBufferFlags.Silent)) _owner.OnAudio(_loopback, _next, samples);
            _next += samples.Length;
        }

        public void Dispose()
        {
            try { _recorder.StopRecording(); } catch { /* the device may already be gone */ }
            _recorder.Dispose();
        }
    }
}
