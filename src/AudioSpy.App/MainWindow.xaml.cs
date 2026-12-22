using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AudioSpy.Core;

namespace AudioSpy.App;

/// <summary>A meeting in the sidebar.</summary>
public sealed class MeetingItem(Meeting meeting) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public Meeting Meeting => meeting;
    public string Title => meeting.Title;
    public bool Busy { get; private set; }
    public double Progress { get; private set; }
    public string? Error { get; private set; }
    public bool Waiting => !Busy && meeting.State == MeetingState.Recorded;
    public string Subtitle => $"{meeting.StartedAt:d MMM, HH:mm}  " + (Busy ? Progress > 0 ? $"Making script {Progress:P0}" : "Waiting to make script" : meeting.State switch { MeetingState.Recording => "Recording", MeetingState.Recorded => "No script yet", _ => Length });
    public string Length => meeting.Seconds < 60 ? $"{meeting.Seconds:F0} sec" : $"{meeting.Seconds / 60:F0} min";
    public string WorkText => Busy ? "Writing the script and working out who said what. You can record another meeting while this runs."
        : Error is not null ? $"The script could not be made: {Error} The recording is safe, so you can try again."
        : $"This {Length} recording is saved but has no script yet.";

    public void Set(bool busy, double progress = 0, string? error = null)
    {
        (Busy, Progress, Error) = (busy, progress, error);
        Refresh();
    }

    public void Refresh() => PropertyChanged?.Invoke(this, new(null));
}

public sealed record PersonRow(Speaker Speaker, string Talk, Brush Brush, IReadOnlyList<string> Known)
{
    public string Name => Speaker.Name;
    public string PlayLabel => $"Play {Name}";
    public string EditLabel => $"Name for {Name}";
}

public sealed record LineRow(Turn Turn, string Time, string Name, Brush Brush) { public string Text => Turn.Text; }

public partial class MainWindow : Window
{
    static readonly Dictionary<string, string> Languages = new()
    {
        ["en"] = "English", ["auto"] = "Detect automatically", ["ur"] = "Urdu", ["hi"] = "Hindi", ["ar"] = "Arabic",
        ["es"] = "Spanish", ["fr"] = "French", ["de"] = "German", ["pt"] = "Portuguese", ["zh"] = "Chinese",
    };
    // Readable on both light and dark backgrounds.
    static readonly Brush[] Colours = [.. new[] { "#3B82F6", "#D9730D", "#16A34A", "#C026D3", "#0D9488", "#DC2626", "#7C6FF0", "#A16207" }.Select(c => { var b = (Brush)new BrushConverter().ConvertFromString(c)!; b.Freeze(); return b; })];

    readonly AppFolders _folders = AppFolders.Default;
    readonly ObservableCollection<MeetingItem> _meetings = [];
    readonly ObservableCollection<LiveLine> _live = [];
    readonly SemaphoreSlim _oneScriptAtATime = new(1);
    readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(100) };
    readonly DispatcherTimer _playStop = new();
    readonly MediaPlayer _player = new();
    readonly UserSettings _settings;
    readonly VoiceBook _voices;
    readonly ModelStore _store;

    string _setupLanguage = "en";
    MeetingItem? _recording;
    MeetingRecorder? _recorder;
    TeamsCaptionReader? _teams;
    LivePreview? _preview;
    DateTime _lastSound;
    TimeSpan _playFrom;
    bool _stopping, _closing;

    public MainWindow()
    {
        InitializeComponent();
        _settings = UserSettings.Load(_folders.Settings);
        _voices = new VoiceBook(_folders.Voices);
        _store = new ModelStore(_folders.Models);
        MeetingList.ItemsSource = _meetings;
        LiveList.ItemsSource = _live;
        LanguageBox.ItemsSource = Languages;
        _tick.Tick += (_, _) => UpdateRecording();
        _playStop.Tick += (_, _) => StopPlaying();
        // The position can only be set once the file is open.
        _player.MediaOpened += (_, _) => { _player.Position = _playFrom; _player.Play(); _playStop.Start(); };
        _player.MediaFailed += (_, e) => App.Log(e.ErrorException);
    }

    void Window_Loaded(object sender, RoutedEventArgs e)
    {
        foreach (var m in Meeting.LoadAll(_folders.Meetings))
        {
            // Left over from a crash or power cut: the audio was saved as it was recorded.
            if (m.State == MeetingState.Recording) FinishRecording(m);
            _meetings.Add(new(m));
        }
        if (_store.Ready(_settings.Language)) ShowHome(); else ShowSetup(_settings.Language);
    }

    static void FinishRecording(Meeting m)
    {
        double Length(string file) => new FileInfo(Path.Combine(m.Folder, file)) is { Exists: true } f ? Math.Max(0, f.Length - 44) / 2.0 / TimelineTrack.Rate : 0;
        m.Seconds = Math.Max(Length(MeetingRecorder.OthersFile), Length(MeetingRecorder.MicFile));
        m.State = MeetingState.Recorded;
        m.Save();
    }

    void Show(UIElement panel)
    {
        foreach (var p in new UIElement[] { SetupPanel, HomePanel, RecordPanel, WorkPanel, ReviewPanel }) p.Visibility = p == panel ? Visibility.Visible : Visibility.Collapsed;
        if (panel != ReviewPanel) StopPlaying();
    }

    // ---- first run ----
    void ShowSetup(string language)
    {
        _setupLanguage = language;
        SetupBar.Value = 0;
        SetupText.Text = $"AudioSpy needs its {(language == "en" ? "English" : "multi-language")} speech models ({_store.BytesToDownload(language) / 1e6:F0} MB). After this it works without the internet, and your meetings never leave this PC.";
        NewButton.IsEnabled = false;
        Show(SetupPanel);
    }

    async void Setup_Click(object sender, RoutedEventArgs e)
    {
        SetupButton.IsEnabled = false;
        try
        {
            await _store.DownloadAsync(_setupLanguage, new Progress<double>(p => { SetupBar.Value = p; SetupButton.Content = $"Downloading {p:P0}"; }));
            NewButton.IsEnabled = true;
            ShowHome();
        }
        catch (Exception x)
        {
            App.Log(x);
            SetupText.Text = $"The download stopped: {x.Message} Check your connection and try again. It continues where it left off.";
        }
        SetupButton.Content = "Download";
        SetupButton.IsEnabled = true;
    }

    // ---- home ----
    void New_Click(object sender, RoutedEventArgs e)
    {
        MeetingList.SelectedItem = null;
        if (_recording is null) ShowHome(); else Show(RecordPanel);
    }

    void ShowHome()
    {
        MeetingList.SelectedItem = null;
        TitleBox.Text = "Team meeting";
        NameBox.Text = _settings.MyName;
        LanguageBox.SelectedValue = _settings.Language;
        List<KeyValuePair<string, string>> mics = [new("", "Windows default")];
        try { mics.AddRange(MeetingRecorder.Microphones().Select(m => new KeyValuePair<string, string>(m.Id, m.Name))); }
        catch (Exception x) { App.Log(x); }
        MicBox.ItemsSource = mics;
        MicBox.SelectedValue = _settings.MicId ?? "";
        if (MicBox.SelectedIndex < 0) MicBox.SelectedIndex = 0;
        SharedBox.IsChecked = _settings.SharedMic;
        VoiceList.ItemsSource = _voices.Names;
        VoicesPanel.Visibility = _voices.Names.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Show(HomePanel);
    }

    void Forget_Click(object sender, RoutedEventArgs e)
    {
        var name = (string)((Button)sender).Tag;
        if (MessageBox.Show(this, $"Forget {name}'s voice? AudioSpy will not recognise them in later meetings. Existing scripts stay the same.", "Forget voice", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        _voices.Forget(name);
        VoiceList.ItemsSource = _voices.Names;
        VoicesPanel.Visibility = _voices.Names.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    Task<ITranscriber> GetTranscriber(string language) => Task.Run(() => _store.LoadTranscriber(language));

    ProcessOptions Options => new(_settings.MyName, _settings.Language, _settings.SharedMic);

    // ---- recording ----
    async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_recording is not null) return;
        _settings.MyName = NameBox.Text.Trim() is { Length: > 0 } name ? name : "Me";
        _settings.Language = LanguageBox.SelectedValue as string ?? "en";
        _settings.MicId = MicBox.SelectedValue is string { Length: > 0 } mic ? mic : null;
        _settings.SharedMic = SharedBox.IsChecked == true;

        MeetingItem item;
        try
        {
            _settings.Save(_folders.Settings);
            if (!_store.Ready(_settings.Language)) { ShowSetup(_settings.Language); return; }
            var meeting = Meeting.Create(_folders.Meetings, TitleBox.Text.Trim() is { Length: > 0 } title ? title : "Meeting", DateTime.Now, Options);
            var recorder = _recorder = new MeetingRecorder(meeting.Folder, _settings.MicId);
            _teams = new TeamsCaptionReader(meeting.Folder, () => recorder.Elapsed.TotalSeconds);
            item = _recording = new MeetingItem(meeting);
        }
        catch (Exception x)
        {
            App.Log(x);
            MessageBox.Show(this, $"The recording could not start: {x.Message}", "AudioSpy", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        _meetings.Insert(0, item);
        _live.Clear();
        _lastSound = DateTime.Now;
        MuteBox.IsChecked = false;
        RecordTitle.Text = item.Title;
        PreviewNote.Text = "Loading speech recognition. Recording has already started.";
        NewButton.Content = "Back to recording";
        UpdateRecording();
        _tick.Start();
        Show(RecordPanel);

        try
        {
            var transcriber = await GetTranscriber(_settings.Language);
            if (_recording != item || _stopping) return;
            _preview = new LivePreview(_recorder, item.Meeting.Folder, transcriber, _store.Models, _voices, Options);
            _preview.Heard += line => Dispatcher.BeginInvoke(() => { if (_recording == item) { _live.Add(line); LiveList.ScrollIntoView(line); } });
            _preview.Stopped += why => Dispatcher.BeginInvoke(() => PreviewNote.Text = $"Live text stopped ({why}). The recording is not affected.");
            PreviewNote.Text = "A rough preview. Names and wording are worked out properly when you stop.";
        }
        catch (Exception x)
        {
            App.Log(x);
            PreviewNote.Text = $"Live text is unavailable ({x.Message}). The recording is not affected.";
        }
    }

    void UpdateRecording()
    {
        if (_recorder is not { } r) return;
        Clock.Text = r.Elapsed.ToString(r.Elapsed.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss");
        var (others, mic) = r.TakePeaks();
        if (others > 0.001f) _lastSound = DateTime.Now;
        static double Meter(float peak) => Math.Clamp(1 + Math.Log10(Math.Max(peak, 1e-6)) / 2.5, 0, 1);
        OthersMeter.Value = Math.Max(Meter(others), OthersMeter.Value - 0.05);
        MicMeter.Value = Math.Max(Meter(mic), MicMeter.Value - 0.05);
        RecordNote.Text = r.Failure is { } failure ? failure + " Stop now to keep what was recorded so far."
            : r.Elapsed.TotalSeconds < 3 ? ""
            : !r.HasOutput ? "No speaker or headset is connected, so other people cannot be recorded."
            : !r.HasMic ? "No microphone was found, so your own voice is not being recorded."
            : DateTime.Now - _lastSound > TimeSpan.FromSeconds(60) ? "Nothing has played on this PC for a minute. If people are talking, check the call's sound."
            : "";
        NamesNote.Text = _teams switch
        {
            { Names: { Count: > 0 } names } => $"Names from Teams so far: {ScriptWriter.NameList(names)}",
            { State: TeamsState.Reading } => "Connected to Teams captions. Names appear here as people speak.",
            { State: TeamsState.CaptionsOff } => "To get real names, turn on live captions in Teams: More > Language and speech > Show live captions. Leave them showing until the meeting ends.",
            _ => "",
        };
    }

    void Mute_Click(object sender, RoutedEventArgs e) { if (_recorder is { } r) r.MicMuted = MuteBox.IsChecked == true; }

    async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (await StopRecording() is not { } item) return;
        MeetingList.SelectedItem = item;
        await MakeScript(item);
    }

    async Task<MeetingItem?> StopRecording()
    {
        if (_recording is not { } item || _recorder is not { } recorder || _stopping) return null;
        _stopping = true;
        StopButton.IsEnabled = false;
        try
        {
            await Task.Run(recorder.Dispose);
            if (_teams is { } teams)
            {
                await Task.Run(teams.Dispose);
                if (teams.Problem is { } problem) App.Log(problem);
            }
            _tick.Stop();
            FinishRecording(item.Meeting);
            if (_preview is { } preview) await preview.DisposeAsync();
        }
        finally
        {
            (_recording, _recorder, _teams, _preview, _stopping) = (null, null, null, null, false);
            StopButton.IsEnabled = true;
            NewButton.Content = "New recording";
            item.Refresh();
        }
        return item;
    }

    // ---- making the script ----
    async Task MakeScript(MeetingItem item)
    {
        if (item.Busy || item.Meeting.State == MeetingState.Recording) return;
        item.Set(true);
        ShowSelected();
        string? error = null;
        await _oneScriptAtATime.WaitAsync();
        try
        {
            var options = item.Meeting.Options ?? Options;
            if (!_store.Ready(options.Language)) await _store.DownloadAsync(options.Language);
            var transcriber = await GetTranscriber(options.Language);
            var progress = new Progress<double>(p => { if (item.Busy) item.Set(true, p); });
            await Task.Run(() => new MeetingProcessor(_store.Models, _voices).RunAsync(item.Meeting, transcriber, options, progress));
            item.Meeting.WriteScript(_folders.Scripts);
        }
        catch (Exception x) { App.Log(x); error = x.Message; }
        finally { _oneScriptAtATime.Release(); }
        item.Set(false, 0, error);
        ShowSelected();
    }

    async void Make_Click(object sender, RoutedEventArgs e) { if (WorkPanel.DataContext is MeetingItem item) await MakeScript(item); }

    // ---- reviewing ----
    MeetingItem? Selected => MeetingList.SelectedItem as MeetingItem;

    void Meeting_Selected(object sender, SelectionChangedEventArgs e) => ShowSelected();

    void ShowSelected()
    {
        if (Selected is not { } item) return;
        if (item == _recording) { Show(RecordPanel); return; }
        if (item.Busy || item.Meeting.State != MeetingState.Done) { WorkPanel.DataContext = item; Show(WorkPanel); return; }
        ShowReview(item);
        Show(ReviewPanel);
    }

    void ShowReview(MeetingItem item)
    {
        var m = item.Meeting;
        ReviewTitle.Text = m.Title;
        ReviewInfo.Text = $"{m.StartedAt:dddd d MMMM yyyy, HH:mm}  ({item.Length})\n{m.ScriptPath}";
        PeopleHint.Text = m.Turns.Count == 0 ? "No speech was found. Check that the call was playing on this PC, and that music or a video was not covering it."
            : m.Speakers.Any(s => !s.Named) ? "Press Play to hear a voice, then type the person's name. AudioSpy will recognise them next time. Give two entries the same name if they are one person."
            : "Wrong name? Type the right one and AudioSpy will remember it.";
        // People sharing a name share a colour.
        var colour = m.Speakers.Select(s => s.Name).Distinct().Select((n, i) => (n, i)).ToDictionary(p => p.n, p => Colours[p.i % Colours.Length]);
        var talk = m.Turns.GroupBy(t => t.SpeakerId).ToDictionary(g => g.Key, g => g.Sum(t => t.End - t.Start));
        // Longest talkers first: brief extra voices are the least worth naming.
        PeopleList.ItemsSource = m.Speakers.OrderByDescending(s => talk.GetValueOrDefault(s.Id)).Select(s => new PersonRow(s, talk.GetValueOrDefault(s.Id) is var t && t < 60 ? $"{Math.Max(1, t):F0}s" : $"{t / 60:F0} min", colour[s.Name], _voices.Names)).ToList();
        var names = m.Speakers.ToDictionary(s => s.Id, s => s.Name);
        LineList.ItemsSource = ScriptWriter.Join(m.Turns, id => names[id]).Select(l => new LineRow(l.Turn, m.StartedAt.AddSeconds(l.Turn.Start).ToString("HH:mm:ss"), l.Name, colour[l.Name])).ToList();
    }

    void Commit_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (sender == ReviewTitle) ReviewTitle_Commit(sender, e); else Person_Commit(sender, e);
    }

    void Person_Commit(object sender, RoutedEventArgs e)
    {
        var box = (ComboBox)sender;
        // Opening the list moves focus inside the box; only act once focus really leaves.
        if (e is KeyboardFocusChangedEventArgs f && (box.IsDropDownOpen || f.NewFocus is DependencyObject d && box.IsAncestorOf(d))) return;
        if (Selected is not { } item || box.DataContext is not PersonRow row) return;
        var name = box.Text.Trim();
        if (name.Length == 0) { box.Text = row.Name; return; }
        if (name == row.Name) return;
        Save(() => MeetingProcessor.Rename(item.Meeting, row.Speaker, name, _voices, _folders.Scripts));
        Dispatcher.BeginInvoke(() => { if (Selected == item) ShowReview(item); });
    }

    /// <summary>Choosing a known name from the list counts as entering it.</summary>
    void Person_Picked(object? sender, EventArgs e)
    {
        if (sender is ComboBox { SelectedItem: string } box) Person_Commit(box, new RoutedEventArgs());
    }

    void ReviewTitle_Commit(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item || item.Meeting.State != MeetingState.Done) return;
        var title = ReviewTitle.Text.Trim();
        if (title.Length == 0) { ReviewTitle.Text = item.Title; return; }
        if (title == item.Title) return;
        item.Meeting.Title = title;
        Save(() => item.Meeting.WriteScript(_folders.Scripts));
        item.Refresh();
        ShowReview(item);
    }

    void Save(Action save)
    {
        try { save(); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            App.Log(x);
            MessageBox.Show(this, $"The script file could not be saved: {x.Message}\n\nIf it is open in another program, close it and try again.", "AudioSpy", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>The script file, rewritten first if it was moved or deleted.</summary>
    string? ScriptOf(MeetingItem item)
    {
        if (!File.Exists(item.Meeting.ScriptPath)) { Save(() => item.Meeting.WriteScript(_folders.Scripts)); ShowReview(item); }
        return File.Exists(item.Meeting.ScriptPath) ? item.Meeting.ScriptPath : null;
    }

    void OpenScript_Click(object sender, RoutedEventArgs e) { if (Selected is { } i && ScriptOf(i) is { } p) Process.Start(new ProcessStartInfo(p) { UseShellExecute = true }); }
    void ShowScript_Click(object sender, RoutedEventArgs e) { if (Selected is { } i && ScriptOf(i) is { } p) Process.Start("explorer.exe", $"/select,\"{p}\""); }

    async void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item) return;
        try { Clipboard.SetText(ScriptWriter.Format(item.Meeting)); CopyButton.Content = "Copied"; }
        catch (System.Runtime.InteropServices.ExternalException) { CopyButton.Content = "Clipboard is busy"; }
        await Task.Delay(1500);
        CopyButton.Content = "Copy text";
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { Busy: false } item || item == _recording) return;
        var kept = item.Meeting.ScriptPath is { } p && File.Exists(p) ? $"\n\nThe script file stays:\n{p}" : "";
        if (MessageBox.Show(this, $"Delete the recording of \"{item.Title}\"? This cannot be undone.{kept}", "Delete recording", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        StopPlaying();
        try { Directory.Delete(item.Meeting.Folder, true); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { App.Log(x); MessageBox.Show(this, $"It could not be deleted: {x.Message}", "AudioSpy"); return; }
        _meetings.Remove(item);
        ShowHome();
    }

    // ---- playback ----
    void PlayPerson_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item || ((Button)sender).DataContext is not PersonRow row) return;
        if (item.Meeting.Turns.Where(t => t.SpeakerId == row.Speaker.Id).MaxBy(t => t.End - t.Start) is { } longest) Play(item.Meeting, longest, 8);
    }

    void Line_Play(object sender, MouseButtonEventArgs e) { if (Selected is { } item && LineList.SelectedItem is LineRow line) Play(item.Meeting, line.Turn, 60); }

    void Play(Meeting m, Turn turn, double most)
    {
        StopPlaying();
        var path = Path.Combine(m.Folder, turn.SpeakerId.StartsWith("pc") ? MeetingRecorder.OthersFile : MeetingRecorder.MicFile);
        if (!File.Exists(path)) return;
        _playFrom = TimeSpan.FromSeconds(Math.Max(0, turn.Start - 0.3));
        _playStop.Interval = TimeSpan.FromSeconds(Math.Clamp(turn.End - turn.Start + 0.8, 1, most));
        _player.Open(new Uri(path));
    }

    void StopPlaying() { _playStop.Stop(); _player.Close(); }

    // ---- closing ----
    async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_closing) return;
        if (_recording is not null)
        {
            e.Cancel = true;
            if (MessageBox.Show(this, "A meeting is being recorded. Stop and close? The recording is saved, and you can make its script next time.", "AudioSpy", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
            await StopRecording();
            _closing = true;
            _ = Dispatcher.BeginInvoke(Close);
        }
        else if (_meetings.Any(m => m.Busy) && MessageBox.Show(this, "A script is still being made. Close anyway? The recording is saved, and you can make its script next time.", "AudioSpy", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) e.Cancel = true;
    }
}
