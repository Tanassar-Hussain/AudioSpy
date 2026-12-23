using AudioSpy.Core;

public sealed class CoreTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("audiospy-test").FullName;
    public void Dispose() => Directory.Delete(_dir, true);
    string At(string name) => Path.Combine(_dir, name);
    static float[] Tone(int n, float v) => [.. Enumerable.Repeat(v, n)];

    // ---- recording timeline ----
    [Fact]
    public void Silence_between_sounds_keeps_its_length()
    {
        using (var t = new TimelineTrack(At("a.wav"))) { t.Add(16000, Tone(160, 0.5f)); t.Add(16000 * 90, Tone(160, 0.25f)); t.FlushUntil(16000 * 100); Assert.Equal(0, t.LateSamples); }
        var s = Wav.Read(At("a.wav"));
        Assert.Equal(16000 * 100, s.Length);
        Assert.Equal(0, s[15999]); Assert.Equal(0.5f, s[16000], 3); Assert.Equal(0, s[16160]);
        Assert.Equal(0.25f, s[16000 * 90], 3); Assert.Equal(0, s[16000 * 90 + 160]);
    }

    [Fact]
    public void Two_devices_are_mixed_and_loud_audio_is_limited()
    {
        using (var t = new TimelineTrack(At("a.wav"))) { t.Add(0, Tone(100, 0.3f)); t.Add(50, Tone(100, 0.3f)); t.Add(200, Tone(10, 0.9f)); t.Add(200, Tone(10, 0.9f)); t.FlushUntil(300); }
        var s = Wav.Read(At("a.wav"));
        Assert.Equal(0.3f, s[10], 3); Assert.Equal(0.6f, s[75], 3); Assert.Equal(1f, s[205], 3);
    }

    [Fact]
    public void Late_audio_is_counted_not_misplaced()
    {
        using var t = new TimelineTrack(At("a.wav"));
        t.FlushUntil(1000); t.Add(900, Tone(200, 0.5f));
        Assert.Equal(100, t.LateSamples);
    }

    [Fact]
    public void Recording_is_readable_after_a_crash()
    {
        var t = new TimelineTrack(At("a.wav"));
        t.Add(0, Tone(16000 * 7, 0.5f)); t.FlushUntil(16000 * 7); // never disposed
        Assert.Equal(16000 * 7, Wav.Read(At("a.wav")).Length);
        t.Dispose();
    }

    // ---- transcription layout ----
    [Fact]
    public void Chunks_fit_whisper_and_lose_nothing()
    {
        var speech = new List<Span> { new(0, 10), new(11, 25), new(26, 30), new(40, 110), new(111, 111.4) };
        var chunks = Chunks.Pack(speech);
        Assert.All(chunks, c => Assert.True(c.Sum(p => p.Length) + 0.4 * (c.Count - 1) <= 28.001));
        Assert.Equal(speech.Sum(s => s.Length), chunks.SelectMany(c => c).Sum(p => p.Length), 6);
        Assert.Equal(chunks.SelectMany(c => c).OrderBy(p => p.Start), chunks.SelectMany(c => c));
    }

    [Fact]
    public void Padding_never_overlaps()
    {
        var p = SpeechFinder.Pad([new(0.1, 1), new(1.1, 2), new(5, 6)], 0.2, 6.1);
        Assert.Equal(0, p[0].Start);
        for (var i = 1; i < p.Count; i++) Assert.True(p[i].Start >= p[i - 1].End);
        Assert.True(p[^1].End <= 6.1 + 1e-9);
        Assert.True(p[0].End >= 1 && p[1].End >= 2);
    }

    // ---- who said what ----
    static float[] Print(params float[] v) => VoiceSeparator.Normalise(v);

    [Fact]
    public void Split_voices_join_and_scraps_go_to_the_closest_person()
    {
        var spans = new List<VoiceSpan> { new(0, 10, 7), new(10, 20, 3), new(20, 30, 9), new(30, 30.8, 5) };
        var prints = new Dictionary<int, float[]> { [0] = Print(1, 0, 0), [1] = Print(0, 1, 0), [2] = Print(0.95f, 0.1f, 0), [3] = Print(0.1f, 0.5f, 0.8f) };
        var (result, people) = VoiceSeparator.MergeVoices(spans, prints);
        Assert.Equal([0, 1, 0, 1], result.Select(s => s.Voice));
        Assert.Equal(2, people.Count);
    }

    [Fact]
    public void Merging_handles_no_speech_and_no_voiceprints()
    {
        Assert.Empty(VoiceSeparator.MergeVoices([], new Dictionary<int, float[]>()).Spans);
        Assert.Equal(0, Assert.Single(VoiceSeparator.MergeVoices([new(0, 0.3, 4)], new Dictionary<int, float[]>()).Spans).Voice);
    }

    [Fact]
    public void Words_follow_the_voice_speaking_and_nothing_is_dropped()
    {
        var words = new List<Word> { new(0.5, 0.8, "Any"), new(0.8, 1.2, "problems?"), new(2.5, 2.7, "No."), new(4.4, 4.6, "Bye.") };
        var turns = TurnBuilder.Build(words, [new(0, 1.3, 0), new(2, 2.8, 1), new(4, 4.3, 0)], v => $"pc{v}");
        Assert.Equal(["pc0|Any problems?", "pc1|No.", "pc0|Bye."], turns.Select(t => $"{t.SpeakerId}|{t.Text}"));
    }

    [Fact]
    public void A_clear_majority_keeps_a_sentence_whole_but_an_even_split_stays_split()
    {
        static List<Word> Say(double at, string text) => [.. text.Split(' ').Select((t, i) => new Word(at + i * 0.5, at + i * 0.5 + 0.3, t))];
        var whole = TurnBuilder.Build(Say(0, "We ship it on Friday."), [new(0, 2, 0), new(2.1, 3, 1)], v => $"pc{v}");
        Assert.Equal("pc0|We ship it on Friday.", Assert.Single(whole.Select(t => $"{t.SpeakerId}|{t.Text}")));
        var split = TurnBuilder.Build(Say(0, "So what do you"), [new(0, 1, 0), new(1.1, 3, 1)], v => $"pc{v}");
        Assert.Equal(["pc0|So what", "pc1|do you"], split.Select(t => $"{t.SpeakerId}|{t.Text}"));
    }

    [Fact]
    public void Echo_from_loudspeakers_is_removed_but_real_replies_stay()
    {
        Word[] others = [new(1, 1.2, "Can"), new(1.2, 1.4, "you"), new(1.4, 1.6, "send"), new(1.6, 1.8, "it?"), new(9, 9.2, "Yes.")];
        Word[] mic = [new(1.1, 1.3, "can"), new(1.3, 1.5, "you"), new(1.5, 1.7, "send"), new(1.7, 1.9, "it"), new(4, 4.2, "Yes,"), new(4.2, 4.5, "today."), new(10, 10.2, "Yes.")];
        Assert.Equal("Yes, today. Yes.", string.Join(' ', TurnBuilder.RemoveEcho(mic, others).Select(w => w.Text)));
    }

    [Fact]
    public void Own_words_right_after_an_echo_are_kept()
    {
        Word[] others = [new(1, 1.2, "Nothing"), new(1.2, 1.4, "from"), new(1.4, 1.6, "me.")];
        Word[] mic = [new(1.1, 1.3, "Nothing"), new(1.3, 1.5, "from"), new(1.5, 1.7, "me."), new(2, 2.2, "Thanks"), new(2.2, 2.5, "everyone.")];
        Assert.Equal("Thanks everyone.", string.Join(' ', TurnBuilder.RemoveEcho(mic, others).Select(w => w.Text)));
    }

    [Fact]
    public void A_word_never_reaches_into_the_next_stretch_of_speech()
    {
        (double, Span)[] map = [(0, new(20, 30)), (10.4, new(34, 38))];
        var w = Chunks.Place("days.", 9.5, 10.6, map); // the full stop was timed after the silence
        Assert.Equal(29.5, w.Start, 3); Assert.Equal(30, w.End, 3);
        Assert.Equal(34.1, Chunks.Place("Yes,", 10.5, 10.7, map).Start, 3);
    }

    // ---- script, names, storage ----
    Meeting Sample()
    {
        var m = Meeting.Create(_dir, "Sprint: plan / review?", new DateTime(2026, 12, 23, 10, 30, 0));
        m.Seconds = 125;
        m.Speakers = [new() { Id = "me", Name = "Asha", Named = true }, new() { Id = "pc0", Name = "Speaker 1", Voiceprint = Print(1, 0) }, new() { Id = "pc1", Name = "Speaker 2", Voiceprint = Print(0.9f, 0.4f) }];
        m.Turns = [new(4, 6, "pc0", "Hello."), new(7, 8, "me", "Hi."), new(9, 10, "pc0", "Ready?"), new(10.5, 11, "pc1", "Let's go.")];
        return m;
    }

    [Fact]
    public void Script_is_readable_and_in_order()
    {
        var text = File.ReadAllText(Sample().WriteScript(At("out")));
        Assert.Contains("10:30 to 10:32", text);
        Assert.Contains("People: Speaker 1, Asha, Speaker 2", text);
        Assert.Contains("[10:30:04] Speaker 1: Hello.\r\n[10:30:07] Asha: Hi.\r\n[10:30:09] Speaker 1: Ready?\r\n[10:30:10] Speaker 2: Let's go.", text);
    }

    [Fact]
    public void Giving_split_voices_one_name_joins_them_and_is_remembered()
    {
        var m = Sample(); var book = new VoiceBook(At("voices.json"));
        m.WriteScript(At("out"));
        MeetingProcessor.Rename(m, m.Speakers[1], "Bilal", book, At("out"));
        var path = MeetingProcessor.Rename(m, m.Speakers[2], "Bilal", book, At("out"));
        Assert.Contains("Bilal: Ready? Let's go.", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(At("out")));
        Assert.Equal("Bilal", new VoiceBook(At("voices.json")).Match(Print(1, 0.1f))?.Name);
        Assert.Null(book.Match(Print(0, 1)));
        MeetingProcessor.Rename(Meeting.Load(m.Folder), m.Speakers[1], "Chen", book, At("out")); // correcting a mistake
        Assert.Equal("Chen", book.Match(Print(1, 0))?.Name);
    }

    [Fact]
    public void A_script_edited_by_hand_is_never_overwritten()
    {
        var m = Sample(); var first = m.WriteScript(At("out"));
        File.AppendAllText(first, "my notes");
        var second = m.WriteScript(At("out"));
        Assert.NotEqual(first, second);
        Assert.EndsWith("my notes", File.ReadAllText(first));
    }

    [Fact]
    public void Meetings_survive_reload_and_bad_folders_are_skipped()
    {
        Sample().Save(); Directory.CreateDirectory(At("junk")); Directory.CreateDirectory(At("broken")); File.WriteAllText(Path.Combine(At("broken"), "meeting.json"), "{oops");
        var m = Assert.Single(Meeting.LoadAll(_dir));
        Assert.Equal(4, m.Turns.Count); Assert.Equal(2, m.Speakers[1].Voiceprint!.Length);
    }

    [Theory]
    [InlineData("a/b:c", "a b c")] [InlineData("  ..", "Meeting")] [InlineData("", "Meeting")]
    public void Titles_become_safe_file_names(string title, string expected) => Assert.Equal(expected, SafeFile.CleanName(title));

    [Fact]
    public void Damaged_voice_file_is_kept_aside()
    {
        File.WriteAllText(At("voices.json"), "[{");
        Assert.Empty(new VoiceBook(At("voices.json")).Names);
        Assert.True(File.Exists(At("voices damaged.json")));
    }

    // ---- names from Teams ----
    [Theory]
    [InlineData("Lee, Sam (External)", "Lee, Sam")] [InlineData(" Asha Rao (Guest) (Unverified)", "Asha Rao")] [InlineData("Guest Relations", "Guest Relations")]
    [InlineData("Unknown User", null)] [InlineData("Speaker 2", null)] [InlineData("  ", null)]
    public void Teams_labels_are_dropped_and_hidden_names_are_not_used(string shown, string? expected) => Assert.Equal(expected, CaptionLog.RealName(shown));

    [Fact]
    public void Captions_survive_corrections_scrolling_and_redraws()
    {
        var log = new CaptionLog();
        log.Update([("1", "Ann", "we should uh")], 1);
        log.Update([("1", "Ann", "we should move the release")], 2);                                       // corrected as it grows
        log.Update([("1", "Bob", "yes"), ("2", "Ann", "we should move the release to Friday")], 3);          // the list reused row 1 for someone else
        log.Update([("1", "Bob", "yes"), ("9", "Ann", "we should move the release to Friday"), ("10", "Bob", "yes")], 4); // redrawn, and a second yes
        Assert.Equal([("Ann", "we should move the release to Friday"), ("Bob", "yes"), ("Bob", "yes")], log.All.Select(c => (c.Name, c.Text)));
        log.Save(_dir);
        Assert.Equal(log.All, CaptionLog.Load(_dir));
        Assert.Empty(CaptionLog.Load(At("missing")));
    }

    static List<Word> Speech(double at, string text) => [.. text.Split(' ').Select((w, i) => new Word(at + i * 0.3, at + i * 0.3 + 0.25, w))];
    static readonly Func<int, string> Pc = v => $"pc{v}";

    [Fact]
    public void Teams_names_reach_the_right_words_even_when_two_people_share_a_voice()
    {
        List<Word> words = [.. Speech(0, "Shall we start with the budget for next year?"), .. Speech(4, "Yes the numbers are ready and I sent them."), .. Speech(9, "I have one question about travel."), .. Speech(13, "Nobody captioned this at all.")];
        int[] voice = [.. words.Select(w => w.Start < 4 ? 0 : 1)]; // the second and third speakers sound alike
        Caption[] captions = [new("Ann", "shall we start with the budget next year", 2, 5), new("Bob", "Yes, the numbers are ready and I send them", 6, 9), new("Cat", "I have one question about travel", 11, 13)];
        var (ids, people) = TeamsNames.Assign(words, voice, captions, Pc);
        string Who(double at) => people.TryGetValue(ids[words.FindIndex(w => w.Start >= at)], out var p) ? p.Name : ids[words.FindIndex(w => w.Start >= at)];
        Assert.Equal(("Ann", "Bob", "Cat"), (Who(0), Who(4), Who(9)));
    }

    [Fact]
    public void Without_captions_nothing_changes_and_thin_evidence_is_ignored()
    {
        var words = Speech(0, "Good morning everyone, let us begin.");
        int[] voice = [0, 0, 0, 1, 1, 1];
        Assert.Equal(voice.Select(Pc), TeamsNames.Assign(words, voice, [], Pc).Ids);
        // One word in common, a caption from long before, and a caption from long after.
        Caption[] captions = [new("Ann", "morning is when I like to run", 1, 3), new("Bob", "good morning everyone let us begin", -60, -50), new("Cat", "good morning everyone let us begin", 40, 42)];
        Assert.Equal(voice.Select(Pc), TeamsNames.Assign(words, voice, captions, Pc).Ids);
    }

    [Fact]
    public void A_one_word_reply_is_named_only_when_it_is_clear_who_said_it()
    {
        List<Word> words = [new(10, 10.3, "No."), new(40, 40.3, "Yes."), new(42, 42.3, "Yes."), new(70, 70.3, "Sure.")];
        Caption[] captions = [new("Ann", "No.", 11, 12), new("Bob", "Yes.", 43, 44), new("Ann", "Sure", 71, 72), new("Bob", "Sure", 72, 73)];
        var (ids, people) = TeamsNames.Assign(words, [0, 0, 0, 0], captions, Pc);
        Assert.Equal("Ann", people[ids[0]].Name);
        Assert.Equal(["pc0", "pc0", "pc0"], ids[1..]);
    }

    [Fact]
    public void People_whose_names_hold_commas_are_listed_clearly()
    {
        Assert.Equal("Ann, Bob", ScriptWriter.NameList(["Ann", "Bob"]));
        Assert.Equal("Ann; Smith, Susan", ScriptWriter.NameList(["Ann", "Smith, Susan"]));
    }

    [Fact]
    public void People_in_one_meeting_room_stay_apart()
    {
        var text = string.Join(' ', Enumerable.Range(0, 40).Select(i => $"word{i}"));
        List<Word> words = [.. Speech(0, text + "."), .. Speech(20, text.Replace("word", "other") + ".")];
        int[] voice = [.. words.Select(w => w.Start < 20 ? 0 : 1)];
        var (ids, people) = TeamsNames.Assign(words, voice, [new("Room 2", text, 2, 14), new("Room 2", text.Replace("word", "other"), 22, 34)], Pc);
        Assert.Equal(["Room 2, voice 1", "Room 2, voice 2"], ids.Distinct().Select(i => people[i].Name));
    }

    [Fact]
    public void Everyone_on_the_call_is_played_from_the_call_and_only_you_from_the_microphone()
    {
        // The ids come from the code that makes them, so a new kind of id cannot go unnoticed.
        var text = string.Join(' ', Enumerable.Range(0, 40).Select(i => $"word{i}"));
        List<Word> words = [.. Speech(0, text + "."), .. Speech(20, text.Replace("word", "other") + "."), .. Speech(40, "This was Ann speaking to everybody."), .. Speech(60, "Nobody captioned this at all.")];
        int[] voice = [.. words.Select(w => (int)w.Start / 20)];
        Caption[] captions = [new("Room 2", text, 2, 14), new("Room 2", text.Replace("word", "other"), 22, 34), new("Ann", "this was Ann speaking to everybody", 41, 44)];
        var ids = TeamsNames.Assign(words, voice, captions, Pc).Ids.Distinct().ToList();
        Assert.Equal(["teams0v0", "teams0v1", "teams1", "pc3"], ids);
        Assert.All(ids, id => Assert.Equal(MeetingRecorder.OthersFile, MeetingProcessor.TrackOf(id)));
        Assert.All(["me", "room0", "room12"], id => Assert.Equal(MeetingRecorder.MicFile, MeetingProcessor.TrackOf(id)));
    }

    [Fact]
    public void A_name_you_typed_beats_teams_only_for_the_same_person()
    {
        var voices = new VoiceBook(At("voices.json"));
        voices.Learn("Susan", "old/pc0", [1, 0, 0]); voices.Learn("Omar", "old/pc1", [0, 1, 0]);
        var meeting = new Meeting { Turns = [new(0, 1, "teams0", "a"), new(1, 2, "teams1", "b"), new(2, 3, "teams2v3", "c"), new(3, 4, "pc4", "d"), new(4, 5, "me", "e")] };
        var people = new Dictionary<string, TeamsNames.Person> { ["teams0"] = new("Smith, Susan", 0, false), ["teams1"] = new("Priya Nair", 1, false), ["teams2v3"] = new("Room 2, voice 1", 3, true) };
        var prints = new Dictionary<int, float[]> { [0] = [1, 0, 0], [1] = [0, 1, 0], [3] = [0, 0, 1], [4] = [0, 0, 1] };
        var named = MeetingProcessor.NameSpeakers(meeting, new("Me"), people, prints, [], voices);
        Assert.Equal([("Susan", true), ("Priya Nair", true), ("Room 2, voice 1", false), ("Speaker 1", false), ("Me", true)], named.Select(s => (s.Name, s.Named)));
        Assert.Equal(["Omar", "Susan"], voices.Names); // Teams names are never learned by themselves
    }
}
