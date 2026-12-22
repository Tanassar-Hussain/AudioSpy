using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace AudioSpy.Core;

/// <summary>Where things live. Audio and voiceprints stay in local app data, which is not synced to the cloud.</summary>
public sealed record AppFolders(string Root, string Scripts)
{
    /// <summary>AUDIOSPY_HOME moves everything into one folder, for testing or a portable copy.</summary>
    public static AppFolders Default => Environment.GetEnvironmentVariable("AUDIOSPY_HOME") is { Length: > 0 } home ? new(home, Path.Combine(home, "scripts")) : new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioSpy"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AudioSpy"));

    public string Meetings => Path.Combine(Root, "meetings");
    public string Models => Path.Combine(Root, "models");
    public string Voices => Path.Combine(Root, "voices.json");
    public string Settings => Path.Combine(Root, "settings.json");
}

public sealed class UserSettings
{
    public string MyName { get; set; } = "";
    public string Language { get; set; } = "en";
    public string? MicId { get; set; }
    public bool SharedMic { get; set; }

    public static UserSettings Load(string path)
    {
        UserSettings? settings = null;
        try { if (File.Exists(path)) settings = JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(path)); }
        catch (Exception e) when (e is IOException or JsonException) { }
        settings ??= new();
        if (string.IsNullOrWhiteSpace(settings.MyName)) settings.MyName = WindowsName();
        return settings;
    }

    public void Save(string path) => SafeFile.Write(path, JsonSerializer.Serialize(this));

    static string WindowsName()
    {
        var name = new StringBuilder(256);
        var size = name.Capacity;
        return GetUserNameExW(3, name, ref size) && name.Length > 0 ? name.ToString() : Environment.UserName;
    }

    [DllImport("secur32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool GetUserNameExW(int format, StringBuilder name, ref int size);
}
