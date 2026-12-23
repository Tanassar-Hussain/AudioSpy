namespace AudioSpy.Core;

public sealed record ProcessOptions(string MyName, string Language = "en", bool SharedMic = false);

/// <summary>Turns a finished recording into a named, time-ordered script.</summary>
public sealed class MeetingProcessor(EngineModels models, VoiceBook voices)
{
    const string Me = "me", Room = "room";

    /// <summary>The recording a person can be heard in. Everyone who was not at this microphone was on the call.</summary>
    public static string TrackOf(string speakerId) => speakerId == Me || speakerId.StartsWith(Room) ? MeetingRecorder.MicFile : MeetingRecorder.OthersFile;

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
        // Names from Teams captions, if they were showing during the call.
        var (ids, credited) = TeamsNames.Assign(remoteWords, TurnBuilder.Voices(remoteWords, remoteVoices.Spans), CaptionLog.Load(meeting.Folder), v => $"pc{v}");
        var remoteTurns = TurnBuilder.Group(remoteWords.Select((w, i) => (w, ids[i])));
        var micTurns = options.SharedMic
            ? TurnBuilder.Build(micWords, roomVoices.Spans, v => $"{Room}{v}")
            : TurnBuilder.Group(micWords.Select(w => (w, Me)));

        meeting.Turns = [.. remoteTurns.Concat(micTurns).OrderBy(t => t.Start)];
        meeting.Speakers = NameSpeakers(meeting, options, credited, remoteVoices.Prints, roomVoices.Prints, voices);
        meeting.State = MeetingState.Done;
        meeting.Save();
        progress?.Report(1);
    }

    internal static List<Speaker> NameSpeakers(Meeting meeting, ProcessOptions options, Dictionary<string, TeamsNames.Person> people, Dictionary<int, float[]> remote, Dictionary<int, float[]> room, VoiceBook voices)
    {
        var speakers = new List<Speaker>();
        var unknown = 0;
        foreach (var id in meeting.Turns.Select(t => t.SpeakerId).Distinct())
        {
            if (id == Me) { speakers.Add(new Speaker { Id = Me, Name = options.MyName, Named = true }); continue; }
            if (people.TryGetValue(id, out var person))
            {
                var voice = person.Voice is { } v ? remote.GetValueOrDefault(v) : null;
                var typed = voice is null ? null : voices.Match(voice)?.Name;
                // Teams' name wins over a voice match, unless the match is the user's own way of writing the same
                // person's name. In a shared room Teams cannot tell people apart, so there the voice wins.
                var use = typed is not null && (person.Shared || TeamsNames.Alike(typed, person.Name)) ? typed : null;
                speakers.Add(new Speaker { Id = id, Voiceprint = voice, Name = use ?? person.Name, Named = use is not null || !person.Shared });
                continue;
            }
            var (prints, key) = id.StartsWith(Room) ? (room, int.Parse(id[Room.Length..])) : (remote, int.Parse(id[2..]));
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
