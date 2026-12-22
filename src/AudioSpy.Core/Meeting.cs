using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioSpy.Core;

public enum MeetingState { Recording, Recorded, Done }

public sealed class Speaker
{
    public required string Id { get; init; }
    public required string Name { get; set; }
    /// <summary>False while the name is only a placeholder such as "Speaker 2".</summary>
    public bool Named { get; set; }
    public float[]? Voiceprint { get; init; }
}

public sealed record Turn(double Start, double End, string SpeakerId, string Text);

/// <summary>One recorded meeting, stored in its own folder.</summary>
public sealed class Meeting
{
    const string FileName = "meeting.json";
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Converters = { new JsonStringEnumConverter() } };

    [JsonIgnore] public string Folder { get; private set; } = "";
    public string Title { get; set; } = "Meeting";
    public DateTime StartedAt { get; init; }
    public double Seconds { get; set; }
    public MeetingState State { get; set; }
    /// <summary>The choices made when recording began, so a later script uses them even after a restart.</summary>
    public ProcessOptions? Options { get; init; }
    public List<Speaker> Speakers { get; set; } = [];
    public List<Turn> Turns { get; set; } = [];
    public string? ScriptPath { get; set; }
    public string? ScriptHash { get; set; }

    [JsonIgnore] public string Id => Path.GetFileName(Folder);

    public static Meeting Create(string root, string title, DateTime startedAt, ProcessOptions? options = null)
    {
        var folder = Path.Combine(root, startedAt.ToString("yyyy-MM-dd HH.mm.ss"));
        Directory.CreateDirectory(folder);
        var meeting = new Meeting { Folder = folder, Title = title, StartedAt = startedAt, State = MeetingState.Recording, Options = options };
        meeting.Save();
        return meeting;
    }

    public static Meeting Load(string folder)
    {
        var meeting = JsonSerializer.Deserialize<Meeting>(File.ReadAllText(Path.Combine(folder, FileName)), Json) ?? throw new InvalidDataException("Empty meeting file.");
        meeting.Folder = folder;
        return meeting;
    }

    /// <summary>All meetings, newest first. Folders that cannot be read are skipped.</summary>
    public static List<Meeting> LoadAll(string root)
    {
        var found = new List<Meeting>();
        if (!Directory.Exists(root)) return found;
        foreach (var folder in Directory.GetDirectories(root))
            try { found.Add(Load(folder)); } catch (Exception e) when (e is IOException or JsonException or InvalidDataException or UnauthorizedAccessException) { }
        return [.. found.OrderByDescending(m => m.StartedAt)];
    }

    public void Save() => SafeFile.Write(Path.Combine(Folder, FileName), JsonSerializer.Serialize(this, Json));

    /// <summary>
    /// Writes the readable script. A script the user has edited by hand is never overwritten; the new
    /// version is saved beside it. Returns the path written.
    /// </summary>
    public string WriteScript(string scriptFolder)
    {
        var text = ScriptWriter.Format(this);
        var path = ScriptPath;
        if (path is null || !File.Exists(path) || Hash(File.ReadAllText(path)) != ScriptHash)
            path = SafeFile.Unused(scriptFolder, $"{StartedAt:yyyy-MM-dd HH.mm} {SafeFile.CleanName(Title)}", ".txt");
        SafeFile.Write(path, text);
        (ScriptPath, ScriptHash) = (path, Hash(text));
        Save();
        return path;
    }

    static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

public static class SafeFile
{
    /// <summary>Replaces a file in one step, so a crash never leaves it half written.</summary>
    public static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(false));
        File.Move(temp, path, true);
    }

    public static string CleanName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var clean = new string([.. name.Select(c => bad.Contains(c) ? ' ' : c)]).Trim(' ', '.');
        return clean.Length == 0 ? "Meeting" : clean[..Math.Min(80, clean.Length)].Trim(' ', '.');
    }

    public static string Unused(string folder, string name, string extension)
    {
        var path = Path.Combine(folder, name + extension);
        for (var n = 2; File.Exists(path); n++) path = Path.Combine(folder, $"{name} ({n}){extension}");
        return path;
    }
}

public static class ScriptWriter
{
    /// <summary>A readable list of people. Names such as "Smith, Susan" are kept apart with semicolons.</summary>
    public static string NameList(IEnumerable<string> names) => names.ToList() is var all && all.Exists(n => n.Contains(',')) ? string.Join("; ", all) : string.Join(", ", all);

    public static string Format(Meeting m)
    {
        var names = m.Speakers.ToDictionary(s => s.Id, s => s.Name);
        var length = TimeSpan.FromSeconds(m.Seconds);
        var text = new StringBuilder();
        text.AppendLine(m.Title);
        text.AppendLine($"{m.StartedAt:dddd d MMMM yyyy, HH:mm} to {m.StartedAt + length:HH:mm} ({(length.TotalMinutes < 1 ? $"{length.TotalSeconds:F0} seconds" : $"{length.TotalMinutes:F0} min")})");
        text.AppendLine("People: " + NameList(m.Turns.Select(t => names[t.SpeakerId]).Distinct()));
        text.AppendLine();
        // Voices given the same name read as one person.
        foreach (var (t, name) in Join(m.Turns, id => names[id])) text.AppendLine($"[{m.StartedAt.AddSeconds(t.Start):HH:mm:ss}] {name}: {t.Text}");
        if (m.Turns.Count == 0) text.AppendLine("(No speech was found in this recording.)");
        return text.ToString();
    }

    public static List<(Turn Turn, string Name)> Join(IEnumerable<Turn> turns, Func<string, string> nameOf)
    {
        var lines = new List<(Turn Turn, string Name)>();
        foreach (var t in turns)
        {
            var name = nameOf(t.SpeakerId);
            if (lines.Count > 0 && lines[^1] is var (last, lastName) && lastName == name && t.Start - last.End < 2)
                lines[^1] = (last with { End = Math.Max(last.End, t.End), Text = last.Text + " " + t.Text }, name);
            else lines.Add((t, name));
        }
        return lines;
    }
}

/// <summary>Turns timed words into who-said-what.</summary>
public static class TurnBuilder
{
    /// <summary>Where inside a word to look up who is speaking. Tuned against human labels of a real meeting.</summary>
    const double IntoWord = 0.25;

    /// <summary>If this share of a sentence belongs to one voice, the whole sentence does.</summary>
    const double ClearMajority = 0.65;

    public static List<Turn> Build(IReadOnlyList<Word> words, IReadOnlyList<VoiceSpan> voices, Func<int, string> idOf)
    {
        var voice = Voices(words, voices);
        return Group(words.Select((w, i) => (w, idOf(voice[i]))));
    }

    /// <summary>The detected voice that said each word.</summary>
    public static int[] Voices(IReadOnlyList<Word> words, IReadOnlyList<VoiceSpan> voices)
    {
        var voice = words.Select(w => VoiceAt(w.Start + IntoWord)).ToArray();
        foreach (var (from, count) in Sentences(words))
        {
            var top = voice[from..(from + count)].GroupBy(v => v).MaxBy(g => g.Count())!;
            if (top.Count() >= ClearMajority * count) Array.Fill(voice, top.Key, from, count);
        }
        return voice;

        int VoiceAt(double t) => voices.Count == 0 ? 0 : voices.MinBy(v => t < v.Start ? v.Start - t : t > v.End ? t - v.End : 0)!.Voice;
    }

    internal static IEnumerable<(int From, int Count)> Sentences(IReadOnlyList<Word> words)
    {
        for (int from = 0, i = 0; i < words.Count; i++)
            if (i + 1 == words.Count || ".?!".Contains(words[i].Text[^1]) || words[i + 1].Start - words[i].End > 1)
            {
                yield return (from, i + 1 - from);
                from = i + 1;
            }
    }

    public static List<Turn> Group(IEnumerable<(Word Word, string Id)> words)
    {
        var turns = new List<Turn>();
        foreach (var (w, id) in words)
        {
            // A new line starts when the speaker changes, after a pause, or at a sentence end once the line is long.
            if (turns.Count > 0 && turns[^1] is var last && last.SpeakerId == id && w.Start - last.End < 1.5 && !(last.Text.Length > 400 && ".?!".Contains(last.Text[^1])))
                turns[^1] = last with { End = Math.Max(last.End, w.End), Text = last.Text + " " + w.Text };
            else turns.Add(new(w.Start, w.End, id, w.Text));
        }
        return turns;
    }

    /// <summary>
    /// Removes the others' voices that leaked into the microphone, which happens when a call is played on
    /// speakers instead of a headset. Judged sentence by sentence, so your own words next to an echo are kept.
    /// </summary>
    public static List<Word> RemoveEcho(IReadOnlyList<Word> mic, IReadOnlyList<Word> others)
    {
        var heard = others.ToLookup(w => Plain(w.Text), w => w.Start);
        var kept = new List<Word>();
        foreach (var (from, count) in Sentences(mic))
        {
            var sentence = mic.Skip(from).Take(count).ToList();
            var window = count < 3 ? 0.5 : 1.0; // both people saying "yes" a second apart is not an echo
            var echoed = sentence.Count(w => Plain(w.Text) is { Length: > 0 } t && heard[t].Any(s => Math.Abs(s - w.Start) <= window));
            if (echoed < 0.6 * count) kept.AddRange(sentence);
        }
        return kept;
    }

    internal static string Plain(string word) => new([.. word.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
}

/// <summary>Voices the user has named, kept only on this PC so later meetings can recognise them.</summary>
public sealed class VoiceBook
{
    public sealed record Sample(string Name, string Source, float[] Print);

    readonly string _path;
    readonly List<Sample> _samples = [];

    public VoiceBook(string path)
    {
        _path = path;
        if (!File.Exists(path)) return;
        try { _samples = JsonSerializer.Deserialize<List<Sample>>(File.ReadAllText(path)) ?? []; }
        catch (JsonException) { File.Move(path, SafeFile.Unused(Path.GetDirectoryName(path)!, "voices damaged", ".json")); }
    }

    public IReadOnlyList<string> Names => [.. _samples.Select(s => s.Name).Distinct().Order(StringComparer.CurrentCultureIgnoreCase)];

    /// <summary>Learns a voice. Naming the same voice again replaces the earlier name, so mistakes can be undone.</summary>
    public void Learn(string name, string source, float[] print)
    {
        _samples.RemoveAll(s => s.Source == source);
        _samples.Add(new(name, source, print));
        Save();
    }

    public void Forget(string name) { _samples.RemoveAll(s => s.Name == name); Save(); }

    public (string Name, float Similarity)? Match(float[] print) => _samples.GroupBy(s => s.Name)
        .Select(g => (Name: g.Key, Similarity: VoiceSeparator.Similarity(print, VoiceSeparator.Normalise(g.Select(s => s.Print).Aggregate((a, b) => [.. a.Zip(b, (x, y) => x + y)])))))
        .Where(m => m.Similarity >= VoiceSeparator.KnownPerson).OrderByDescending(m => m.Similarity).Cast<(string, float)?>().FirstOrDefault();

    void Save() => SafeFile.Write(_path, JsonSerializer.Serialize(_samples));
}
