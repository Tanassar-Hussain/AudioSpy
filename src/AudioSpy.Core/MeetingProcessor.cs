namespace AudioSpy.Core;

public sealed record ProcessOptions(string MyName, string Language = "en", bool SharedMic = false);

/// <summary>Turns a finished recording into a named, time-ordered script.</summary>
public sealed class MeetingProcessor(EngineModels models, VoiceBook voices)
{
    const string Me = "me";

    public async Task RunAsync(Meeting meeting, ITranscriber transcriber, ProcessOptions options, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var others = ReadTrack(meeting, MeetingRecorder.OthersFile);
        var mic = ReadTrack(meeting, MeetingRecorder.MicFile);
        var separator = new VoiceSeparator(models);

        double text = 0, people = 0;
        void Report() => progress?.Report(Math.Min(0.99, 0.6 * text + 0.4 * people));

        // Text uses the GPU and voices the CPU, so they run side by side.
        var findPeople = Task.Run(() =>
        {
            var remote = separator.FindPeople(others, new Relay(p => { people = options.SharedMic ? p / 2 : p; Report(); }), ct);
            var room = options.SharedMic ? separator.FindPeople(mic, new Relay(p => { people = 0.5 + p / 2; Report(); }), ct) : ([], []);
            return (Remote: remote, Room: room);
        }, ct);
        var writeText = Task.Run(async () =>
        {
            var remoteSpeech = SpeechFinder.Find(models.Vad, others, ct);
            var micSpeech = SpeechFinder.Find(models.Vad, mic, ct);
            double a = remoteSpeech.Sum(s => s.Length), b = micSpeech.Sum(s => s.Length), all = Math.Max(0.001, a + b);
            var remote = await transcriber.TranscribeAsync(others, remoteSpeech, options.Language, new Relay(p => { text = p * a / all; Report(); }), ct);
            var own = await transcriber.TranscribeAsync(mic, micSpeech, options.Language, new Relay(p => { text = (a + p * b) / all; Report(); }), ct);
            return (Remote: remote, Mic: own);
        }, ct);
        await Task.WhenAll(findPeople, writeText);
        var ((remoteVoices, roomVoices), (remoteWords, micWords)) = (await findPeople, await writeText);

        micWords = TurnBuilder.RemoveEcho(micWords, remoteWords);
        var remoteTurns = TurnBuilder.Build(remoteWords, remoteVoices.Spans, v => $"pc{v}");
        var micTurns = options.SharedMic
            ? TurnBuilder.Build(micWords, roomVoices.Spans, v => $"room{v}")
            : TurnBuilder.Group(micWords.Select(w => (w, Me)));

        meeting.Turns = [.. remoteTurns.Concat(micTurns).OrderBy(t => t.Start)];
        meeting.Speakers = NameSpeakers(meeting, options, remoteVoices.Prints, roomVoices.Prints);
        meeting.State = MeetingState.Done;
        meeting.Save();
        progress?.Report(1);
    }

    List<Speaker> NameSpeakers(Meeting meeting, ProcessOptions options, Dictionary<int, float[]> remote, Dictionary<int, float[]> room)
    {
        var speakers = new List<Speaker>();
        var unknown = 0;
        foreach (var id in meeting.Turns.Select(t => t.SpeakerId).Distinct())
        {
            if (id == Me) { speakers.Add(new Speaker { Id = Me, Name = options.MyName, Named = true }); continue; }
            var (prints, key) = id.StartsWith("room") ? (room, int.Parse(id[4..])) : (remote, int.Parse(id[2..]));
            var print = prints.GetValueOrDefault(key);
            var known = print is null ? null : voices.Match(print);
            speakers.Add(new Speaker { Id = id, Voiceprint = print, Named = known is not null, Name = known?.Name ?? $"Speaker {++unknown}" });
        }
        return speakers;
    }

    /// <summary>Names a speaker, remembers the voice for later meetings, and refreshes the script file.</summary>
    public static string Rename(Meeting meeting, Speaker speaker, string name, VoiceBook voices, string scriptFolder)
    {
        speaker.Name = name.Trim();
        speaker.Named = true;
        if (speaker.Voiceprint is not null) voices.Learn(speaker.Name, $"{meeting.Id}/{speaker.Id}", speaker.Voiceprint);
        return meeting.WriteScript(scriptFolder);
    }

    static float[] ReadTrack(Meeting meeting, string file)
    {
        var path = Path.Combine(meeting.Folder, file);
        return File.Exists(path) ? Wav.Read(path) : [];
    }

    /// <summary>Progress{T} posts to a captured context and can arrive out of order; this reports in place.</summary>
    sealed class Relay(Action<double> action) : IProgress<double> { public void Report(double value) => action(value); }
}
