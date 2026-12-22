using System.Diagnostics;
using System.Text.Json;
using AudioSpy.Core;

switch (args.FirstOrDefault())
{
    case "words": // words <wav> <modelDir> <out.json> : raw engine output for accuracy scoring
    {
        var dir = args[2];
        var models = new EngineModels(Path.Combine(dir, "silero_vad.onnx"), Path.Combine(dir, "seg_hf.onnx"), Path.Combine(dir, "titanet.onnx"));
        var audio = Wav.Read(args[1]);
        // Text runs on the GPU and voices on the CPU, so they can run side by side.
        var text = Task.Run(async () =>
        {
            var clock = Stopwatch.StartNew();
            var speech = SpeechFinder.Find(models.Vad, audio);
            Console.WriteLine($"speech: {speech.Count} spans, {speech.Sum(s => s.Length):F0}s of {audio.Length / 16000}s, took {clock.Elapsed.TotalSeconds:F1}s");
            clock.Restart();
            using var transcriber = new Transcriber(Path.Combine(dir, "turbo-q5.bin"));
            var result = await transcriber.TranscribeAsync(audio, speech, "en");
            Console.WriteLine($"text:   {result.Count} words on {Transcriber.Hardware}, took {clock.Elapsed.TotalSeconds:F1}s");
            return result;
        });
        var separate = args.Contains("--text-only") ? Task.FromResult(new List<VoiceSpan>()) : Task.Run(() =>
        {
            var clock = Stopwatch.StartNew();
            var result = new VoiceSeparator(models).FindPeople(audio).Spans;
            Console.WriteLine($"voices: {result.Select(v => v.Voice).Distinct().Count()}, took {clock.Elapsed.TotalSeconds:F1}s");
            return result;
        });
        var (words, voices) = (await text, await separate);
        File.WriteAllText(args[3], JsonSerializer.Serialize(new { words, voices }));
        return 0;
    }
    case "asr": // asr <turbo|large|parakeet folder> <wav> <modelDir> <out.json> : compare speech models
    {
        var dir = args[3];
        var audio = Wav.Read(args[2]);
        var speech = SpeechFinder.Find(Path.Combine(dir, "silero_vad.onnx"), audio);
        using ITranscriber engine = args[1] switch
        {
            "turbo" => new Transcriber(Path.Combine(dir, "turbo-q5.bin")),
            "large" => new Transcriber(Path.Combine(dir, "large-q5.bin"), Whisper.net.WhisperAlignmentHeadsPreset.LargeV3),
            _ => new ParakeetTranscriber(Path.Combine(dir, args[1])),
        };
        var clock = Stopwatch.StartNew();
        var words = await engine.TranscribeAsync(audio, speech, "en");
        Console.WriteLine($"{args[1]}: {words.Count} words, {clock.Elapsed.TotalSeconds:F1}s for {audio.Length / 16000}s of audio = {audio.Length / 16000.0 / clock.Elapsed.TotalSeconds:F0}x realtime");
        File.WriteAllText(args[4], JsonSerializer.Serialize(new { words, voices = Array.Empty<VoiceSpan>() }));
        return 0;
    }
    case "voices": // voices <wav> <modelDir> <out.json> <threshold> : raw voice spans + a voiceprint for each, for tuning
    {
        var dir = args[2];
        var models = new EngineModels("", Path.Combine(dir, "seg_hf.onnx"), Path.Combine(dir, "titanet.onnx"));
        var audio = Wav.Read(args[1]);
        var separator = new VoiceSeparator(models) { Threshold = float.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture) };
        var spans = separator.Separate(audio);
        var prints = separator.Voiceprints(audio, [.. spans.Select((s, i) => s with { Voice = i })]);
        File.WriteAllText(args[3], JsonSerializer.Serialize(new { spans, prints }));
        Console.WriteLine($"{Path.GetFileName(args[1])} thr={args[4]}: {spans.Count} spans, {spans.Select(s => s.Voice).Distinct().Count()} raw voices, {prints.Count} voiceprints");
        return 0;
    }
    case "import": // import <others.wav> [me.wav] : full pipeline on existing recordings, using the app's own models
    {
        var folders = AppFolders.Default;
        var store = new ModelStore(folders.Models);
        var settings = UserSettings.Load(folders.Settings);
        if (!store.Ready(settings.Language)) await store.DownloadAsync(settings.Language, new Progress<double>(p => Console.Write($"\rdownloading models {p:P0} ")));
        var meeting = Meeting.Create(folders.Meetings, Path.GetFileNameWithoutExtension(args[1]), DateTime.Now);
        File.Copy(args[1], Path.Combine(meeting.Folder, MeetingRecorder.OthersFile));
        if (args.Length > 2) File.Copy(args[2], Path.Combine(meeting.Folder, MeetingRecorder.MicFile));
        meeting.Seconds = Wav.Read(args[1]).Length / (double)TimelineTrack.Rate;
        var clock = Stopwatch.StartNew();
        var transcriber = store.LoadTranscriber(settings.Language);
        await new MeetingProcessor(store.Models, new VoiceBook(folders.Voices)).RunAsync(meeting, transcriber, new(settings.MyName, settings.Language));
        var path = meeting.WriteScript(folders.Scripts);
        Console.WriteLine($"{meeting.Seconds:F0}s meeting took {clock.Elapsed.TotalSeconds:F0}s\nmeeting: {meeting.Folder}\nscript: {path}\n\n{File.ReadAllText(path)}");
        return 0;
    }
    case "record": // record <folder> <seconds> [--no-mic] : record this PC and the microphone
    {
        using var recorder = new MeetingRecorder(args[1]) { MicMuted = args.Contains("--no-mic") };
        var seconds = double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);
        while (recorder.Elapsed.TotalSeconds < seconds) Thread.Sleep(50);
        Console.WriteLine(string.Join("\n", recorder.Status));
        recorder.Dispose();
        Console.WriteLine($"late samples: {recorder.LateSamples}");
        return 0;
    }
    default:
        Console.WriteLine("usage: audiospy-cli import <others.wav> [me.wav] | record <folder> <seconds> [--no-mic] | words <wav> <modelDir> <out.json> | voices <wav> <modelDir> <out.json> <threshold>");
        return 1;
}
