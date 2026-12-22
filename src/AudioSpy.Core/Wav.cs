using System.Text;

namespace AudioSpy.Core;

/// <summary>Minimal 16-bit PCM WAV reading and writing.</summary>
public static class Wav
{
    public static void WriteHeader(Stream s, long samples)
    {
        var bytes = checked((uint)(samples * 2));
        s.Position = 0;
        using (var w = new BinaryWriter(s, Encoding.ASCII, leaveOpen: true))
        {
            w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVEfmt "u8); w.Write(16);
            w.Write((short)1); w.Write((short)1); w.Write(TimelineTrack.Rate); w.Write(TimelineTrack.Rate * 2);
            w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(bytes);
        }
        s.Seek(0, SeekOrigin.End);
    }

    /// <summary>Reads a 16 kHz mono 16-bit WAV. Audio past a stale header (after a crash) is included.</summary>
    public static float[] Read(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var r = new BinaryReader(f, Encoding.ASCII);
        if (f.Length < 44 || Encoding.ASCII.GetString(r.ReadBytes(4)) != "RIFF") throw new InvalidDataException($"{path} is not a WAV file.");
        f.Position = 12;
        while (true)
        {
            var id = Encoding.ASCII.GetString(r.ReadBytes(4));
            var size = r.ReadUInt32();
            if (id == "fmt ")
            {
                var (format, channels, rate) = (r.ReadInt16(), r.ReadInt16(), r.ReadInt32());
                r.ReadBytes(6);
                var bits = r.ReadInt16();
                if (channels != 1 || rate != TimelineTrack.Rate || bits != 16 || format is not (1 or -2))
                    throw new InvalidDataException($"{Path.GetFileName(path)} must be 16 kHz mono 16-bit (found {rate} Hz, {channels} channel(s), {bits}-bit).");
                f.Position += size - 16;
            }
            else if (id == "data") break;
            else f.Position += size + (size & 1);
        }
        var samples = new float[(f.Length - f.Position) / 2];
        var buffer = new byte[1 << 16];
        for (int done = 0, n; done < samples.Length && (n = f.ReadAtLeast(buffer, Math.Min(buffer.Length, (samples.Length - done) * 2), false)) > 1;)
            for (var i = 0; i + 1 < n && done < samples.Length; i += 2) samples[done++] = BitConverter.ToInt16(buffer, i) / 32768f;
        return samples;
    }
}
