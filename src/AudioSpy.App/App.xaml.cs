using System.IO;
using System.Windows;
using AudioSpy.Core;

namespace AudioSpy.App;

public partial class App : Application
{
    Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Two copies would fight over the same recordings.
        _single = new Mutex(true, "AudioSpy " + AppFolders.Default.Root.ToLowerInvariant().Replace('\\', '/'), out var first);
        DispatcherUnhandledException += (_, x) =>
        {
            Log(x.Exception);
            MessageBox.Show($"Something went wrong: {x.Exception.Message}\n\nA recording in progress keeps running.", "AudioSpy", MessageBoxButton.OK, MessageBoxImage.Warning);
            x.Handled = true;
        };
        if (!first)
        {
            MessageBox.Show("AudioSpy is already open.", "AudioSpy");
            Shutdown();
            return;
        }
        base.OnStartup(e);
    }

    public static void Log(Exception e)
    {
        try { Directory.CreateDirectory(AppFolders.Default.Root); File.AppendAllText(Path.Combine(AppFolders.Default.Root, "log.txt"), $"{DateTime.Now:s} {e}\n\n"); }
        catch (IOException) { }
    }
}
