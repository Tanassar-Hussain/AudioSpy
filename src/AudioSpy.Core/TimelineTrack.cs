namespace AudioSpy.Core;

/// <summary>
/// One recorded track (16 kHz mono WAV) whose samples are addressed by time since the meeting started.
/// Sources add audio at the moment it was heard. Moments with no audio stay silent, so the track never
/// drifts: Windows delivers no loopback data at all while nothing is playing.
/// </summary>
public sealed class TimelineTrack : IDisposable
{
    public const int Rate = 16000;
    const int Capacity = Rate * 20;

    readonly Lock _gate = new();
    readonly float[] _ring = new float[Capacity];
    readonly FileStream _file;
    long _flushed;
    long _lastHeaderAt;

    public TimelineTrack(string path)
    {
        _file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
        Wav.WriteHeader(_file, 0);
    }

    /// <summary>Samples already written to disk.</summary>
    public long Written { get { lock (_gate) return _flushed; } }

    /// <summary>Samples that arrived too late to be placed. Should stay 0.</summary>
    public long LateSamples { get; private set; }

    /// <summary>Mixes samples in at an absolute position. Sources may overlap; they are summed.</summary>
    public void Add(long index, ReadOnlySpan<float> samples)
    {
        lock (_gate)
        {
            if (index < _flushed)
            {
                var skip = (int)Math.Min(samples.Length, _flushed - index);
                LateSamples += skip;
                samples = samples[skip..];
                index += skip;
            }
            while (!samples.IsEmpty)
            {
                if (index >= _flushed + Capacity) Flush(index - Capacity / 2);
                var n = (int)Math.Min(samples.Length, _flushed + Capacity - index);
                for (var i = 0; i < n; i++) _ring[(index + i) % Capacity] += samples[i];
                samples = samples[n..];
                index += n;
            }
        }
    }

    /// <summary>Writes everything before <paramref name="index"/> to disk.</summary>
    public void FlushUntil(long index) { lock (_gate) Flush(index); }

    void Flush(long until)
    {
        Span<byte> bytes = stackalloc byte[4096];
        while (_flushed < until)
        {
            var n = (int)Math.Min(bytes.Length / 2, until - _flushed);
            for (var i = 0; i < n; i++)
            {
                ref var s = ref _ring[(_flushed + i) % Capacity];
                BitConverter.TryWriteBytes(bytes[(i * 2)..], (short)(Math.Clamp(s, -1f, 1f) * 32767));
                s = 0;
            }
            _file.Write(bytes[..(n * 2)]);
            _flushed += n;
        }
        // Refresh the header every 5 s so a crash or power cut still leaves a playable recording.
        if (_flushed - _lastHeaderAt >= Rate * 5) Commit();
        else _file.Flush(); // the live preview reads this file
    }

    void Commit()
    {
        Wav.WriteHeader(_file, _flushed);
        _file.Flush(true);
        _lastHeaderAt = _flushed;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (!_file.CanWrite) return;
            Commit();
            _file.Dispose();
        }
    }
}
