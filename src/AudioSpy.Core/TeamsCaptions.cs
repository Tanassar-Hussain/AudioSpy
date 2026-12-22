using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace AudioSpy.Core;

/// <summary>A live caption: who Teams says spoke, the words, and when it was on screen in seconds from the start of the recording.</summary>
public sealed record Caption(string Name, string Text, double First, double Last);

/// <summary>Collects captions as Teams shows, corrects and scrolls them away.</summary>
public sealed partial class CaptionLog
{
    public const string FileName = "teams-names.json";

    readonly List<Caption> _all = [];
    readonly Dictionary<string, int> _rows = [];
    double _lastRead;

    public IReadOnlyList<Caption> All => _all;

    /// <summary>Takes the rows on screen now. Returns true if anything was new.</summary>
    public bool Update(IEnumerable<(string Key, string Name, string Text)> rows, double now)
    {
        var changed = false;
        foreach (var (key, shownName, text) in rows)
        {
            if (RealName(shownName) is not { } name || text.Length == 0) continue;
            if (_rows.TryGetValue(key, out var i) && IsSame(_all[i], name, text))
            {
                if (_all[i].Text == text && _all[i].Name == name) continue;
                _all[i] = _all[i] with { Name = name, Text = text, Last = now };
            }
            else
            {
                // Teams redraws the list now and then, which gives an old caption a new row. Short ones are not
                // looked up, because someone saying "yes" again is a new caption.
                i = Words(text).Length < 4 ? -1 : _all.FindLastIndex(c => c.Name == name && IsSame(c, name, text));
                if (i >= 0 && _all[i].Text == text) { _rows[key] = i; continue; }
                if (i >= 0) _all[i] = _all[i] with { Text = text, Last = now };
                // It appeared some time after the last look, so that is the earliest it can be.
                else { i = _all.Count; _all.Add(new(name, text, _lastRead, now)); }
                _rows[key] = i;
            }
            changed = true;
        }
        _lastRead = now;
        return changed;
    }

    /// <summary>The same caption, perhaps grown or with its latest words corrected.</summary>
    static bool IsSame(Caption old, string name, string text)
    {
        var (a, b) = (Words(old.Text), Words(text));
        var n = Math.Min(a.Length, b.Length);
        return old.Name == name && Enumerable.Range(0, n).Count(i => a[i] == b[i]) >= 0.6 * n;
    }

    internal static string[] Words(string text) => [.. text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(TurnBuilder.Plain).Where(w => w.Length > 0)];

    /// <summary>The person's name without Teams' labels, or null when Teams does not say who it is.</summary>
    public static string? RealName(string shown)
    {
        var name = Labels().Replace(shown.Trim(), "").Trim();
        return name.Length == 0 || Nobody().IsMatch(name) ? null : name;
    }

    [GeneratedRegex(@"(\s*\((guest|external|unverified)\))+$", RegexOptions.IgnoreCase)] private static partial Regex Labels();
    [GeneratedRegex(@"^(unknown( (user|speaker))?|anonymous( user)?|guest|(speaker|user)\s*\d*)$", RegexOptions.IgnoreCase)] private static partial Regex Nobody();

    public void Save(string folder) => SafeFile.Write(Path.Combine(folder, FileName), JsonSerializer.Serialize(_all));

    public static IReadOnlyList<Caption> Load(string folder)
    {
        try { return JsonSerializer.Deserialize<List<Caption>>(File.ReadAllText(Path.Combine(folder, FileName))) ?? []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }
}

public enum TeamsState { NotInCall, CaptionsOff, Reading }

/// <summary>
/// Reads speaker names from the live captions Teams shows on screen, through the accessibility interface that
/// screen readers use. It runs on its own thread, so a busy or stuck Teams can never hold up the recording.
///
/// Only the captions panel is ever read. To find it, Teams windows are searched by element ids and classes,
/// which hold no text, so chats and other content are not looked at.
/// </summary>
public sealed class TeamsCaptionReader : IDisposable
{
    const string RowClass = "fui-ChatMessageCompact__body"; // also used by chat, so rows count only inside the captions panel
    const string LeaveButton = "hangup-button";

    readonly CaptionLog _log = new();
    readonly string _folder;
    readonly Func<double> _now;
    readonly ManualResetEventSlim _stop = new();
    readonly Thread _thread;
    readonly Dictionary<IntPtr, long> _nextLook = [];
    AutomationElement? _panel;
    IntPtr _panelWindow;
    long _panelCheck;

    /// <param name="now">Seconds since the recording began.</param>
    public TeamsCaptionReader(string folder, Func<double> now)
    {
        (_folder, _now) = (folder, now);
        _thread = new Thread(Run) { IsBackground = true, Name = "teams-names", Priority = ThreadPriority.BelowNormal };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public TeamsState State { get; private set; }

    /// <summary>People heard so far, in the order they first spoke.</summary>
    public IReadOnlyList<string> Names { get; private set; } = [];

    /// <summary>Set if names could not be read or saved. The recording is not affected.</summary>
    public Exception? Problem { get; private set; }

    /// <summary>The last time a window could not be read, for troubleshooting. It is tried again shortly.</summary>
    public Exception? LastMiss { get; private set; }

    static bool IsPassing(Exception e) => e is ElementNotAvailableException or COMException or InvalidOperationException or TimeoutException or Win32Exception or ArgumentException;

    void Run()
    {
        long saved = 0;
        var unsaved = false;
        do
        {
            try
            {
                if (Read() is { } rows && _log.Update(rows, _now()))
                {
                    Names = [.. _log.All.Select(c => c.Name).Distinct()];
                    unsaved = true;
                }
            }
            catch (Exception e) when (IsPassing(e))
            {
                (_panel, LastMiss) = (null, e); // the window closed or changed while it was being read
            }
            catch (Exception e) { Problem = e; return; }

            if (unsaved && (_stop.IsSet || Environment.TickCount64 - saved > 5000))
                try { _log.Save(_folder); (saved, unsaved) = (Environment.TickCount64, false); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Problem = e; }
        } while (!_stop.Wait(_panel is null ? 2000 : 700));
        if (unsaved) try { _log.Save(_folder); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Problem = e; }
    }

    /// <summary>The captions on screen, or null if there is no captions panel.</summary>
    List<(string Key, string Name, string Text)>? Read()
    {
        if (_panel is not null && (!IsWindowVisible(_panelWindow) || Environment.TickCount64 >= _panelCheck)) _panel = null;
        // The panel is looked up again every few seconds, because Teams replaces it when the layout changes.
        if (_panel is null && !FindPanel()) return null;
        State = TeamsState.Reading;
        return ReadRows(_panel!);
    }

    bool FindPanel()
    {
        var windows = TeamsWindows();
        foreach (var gone in _nextLook.Keys.Except(windows).ToList()) _nextLook.Remove(gone);
        var inCall = false;
        // The window that had the captions last time is tried first.
        foreach (var window in windows.OrderByDescending(w => w == _panelWindow))
        {
            if (window != _panelWindow && _nextLook.TryGetValue(window, out var next) && Environment.TickCount64 < next) continue;
            List<Node> all;
            AutomationElement? panel;
            try
            {
                all = [.. Tree(AutomationElement.FromHandle(window), IdsOnly).All()];
                panel = PanelIn(all);
            }
            catch (Exception e) when (IsPassing(e))
            {
                // One window that will not answer must not hide the others.
                LastMiss = e;
                _nextLook[window] = Environment.TickCount64 + 4_000;
                continue;
            }
            if (panel is not null)
            {
                (_panel, _panelWindow, _panelCheck) = (panel, window, Environment.TickCount64 + 5000);
                return true;
            }
            var call = all.Any(n => n.Id == LeaveButton);
            inCall |= call;
            // The main Teams window is large and never has captions, so it is looked at less often.
            // A nearly empty window has not switched its accessibility on yet, so it is looked at again soon.
            _nextLook[window] = Environment.TickCount64 + (call || all.Count < 30 ? 0 : all.Count > 600 ? 30_000 : 6_000);
        }
        _panelWindow = 0;
        State = inCall ? TeamsState.CaptionsOff : TeamsState.NotInCall;
        return false;
    }

    /// <summary>The captions panel, found from its own buttons, whose ids start with "captions-".</summary>
    static AutomationElement? PanelIn(List<Node> all)
    {
        static bool Named(Node n) { try { return n.Element.Current.Name.Contains("caption", StringComparison.OrdinalIgnoreCase); } catch (ElementNotAvailableException) { return false; } }
        if (all.Find(n => n.Id.StartsWith("captions-", StringComparison.OrdinalIgnoreCase)) is { } button)
        {
            var above = button.Ancestors().Take(6).ToList();
            if (above.Find(Named) is { } named) return named.Element;
            // In other languages the panel has another name. Staying close to its button keeps chat rows out.
            return above.Take(3).FirstOrDefault(a => a.All().Any(IsRow))?.Element;
        }
        return all.Find(IsRow)?.Ancestors().Take(10).FirstOrDefault(Named)?.Element;
    }

    static List<(string, string, string)> ReadRows(AutomationElement panel)
    {
        var rows = new List<(string, string, string)>();
        foreach (var row in Tree(panel, WithText).All().Where(IsRow))
        {
            // The first text is the speaker and the rest is what they said.
            var texts = row.All().Where(n => n.IsText && !n.Children.Exists(c => c.IsText)).Select(n => n.Element.Cached.Name.Trim()).Where(t => t.Length > 0).ToList();
            if (texts.Count < 2) continue;
            var key = string.Join('.', (int[])row.Element.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty));
            rows.Add((key, texts[0], string.Join(' ', texts.Skip(1))));
        }
        return rows;
    }

    static bool IsRow(Node n) => n.Class.Contains(RowClass, StringComparison.Ordinal);

    // ---- accessibility tree ----
    sealed record Node(AutomationElement Element, string Id, string Class, bool IsText, Node? Parent)
    {
        public List<Node> Children { get; } = [];
        public IEnumerable<Node> All() => Children.SelectMany(c => c.All()).Prepend(this);
        public IEnumerable<Node> Ancestors() { for (var p = Parent; p is not null; p = p.Parent) yield return p; }
    }

    static readonly CacheRequest IdsOnly = Request(AutomationElement.AutomationIdProperty, AutomationElement.ClassNameProperty, AutomationElement.ControlTypeProperty);
    static readonly CacheRequest WithText = Request(AutomationElement.AutomationIdProperty, AutomationElement.ClassNameProperty, AutomationElement.ControlTypeProperty, AutomationElement.NameProperty, AutomationElement.RuntimeIdProperty);

    static CacheRequest Request(params AutomationProperty[] properties)
    {
        var request = new CacheRequest { TreeScope = TreeScope.Subtree, TreeFilter = Automation.RawViewCondition };
        foreach (var p in properties) request.Add(p);
        return request;
    }

    /// <summary>Copies a window's or panel's tree in one call, with only the requested properties.</summary>
    static Node Tree(AutomationElement element, CacheRequest request)
    {
        return Copy(element.GetUpdatedCache(request), null);
        static Node Copy(AutomationElement e, Node? parent)
        {
            var node = new Node(e, e.Cached.AutomationId ?? "", e.Cached.ClassName ?? "", e.Cached.ControlType == ControlType.Text, parent);
            foreach (AutomationElement child in e.CachedChildren) node.Children.Add(Copy(child, node));
            return node;
        }
    }

    // ---- windows ----
    static List<IntPtr> TeamsWindows()
    {
        var ids = new HashSet<uint>();
        foreach (var p in Process.GetProcessesByName("ms-teams")) using (p) ids.Add((uint)p.Id);
        var found = new List<IntPtr>();
        if (ids.Count > 0)
            EnumWindows((window, _) =>
            {
                GetWindowThreadProcessId(window, out var id);
                if (ids.Contains(id) && IsWindowVisible(window)) found.Add(window);
                return true;
            }, 0);
        return found;
    }

    delegate bool WindowFound(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowFound found, IntPtr data);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);

    public void Dispose()
    {
        _stop.Set();
        // If Teams is not answering, leave the thread behind; names are saved every few seconds anyway.
        if (_thread.Join(3000)) _stop.Dispose();
    }
}
