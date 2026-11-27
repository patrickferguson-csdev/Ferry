using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using Ferry.App.ViewModels;
using Microsoft.Win32;

namespace Ferry.App.Services;

/// <summary>Ferry runs once per user (per profile). A second launch just brings the first one forward.</summary>
public sealed class SingleInstance : IDisposable
{
    readonly Mutex _mutex;
    readonly EventWaitHandle _activation;
    readonly RegisteredWaitHandle _registration;

    SingleInstance(Mutex mutex, EventWaitHandle activation)
    {
        _mutex = mutex;
        _activation = activation;
        _registration = ThreadPool.RegisterWaitForSingleObject(activation, (_, _) => ActivationRequested?.Invoke(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    public event Action? ActivationRequested;

    public static SingleInstance? TryAcquire(string name)
    {
        var mutex = new Mutex(initiallyOwned: true, $@"Local\{name}", out var createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            return null;
        }

        return new SingleInstance(mutex, new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.Activate"));
    }

    public static void SignalExisting(string name)
    {
        try
        {
            using var activation = EventWaitHandle.OpenExisting($@"Local\{name}.Activate");
            activation.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
        }
    }

    public void Dispose()
    {
        _registration.Unregister(null);
        _activation.Dispose();
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
        }

        _mutex.Dispose();
    }
}

/// <summary>The "start when I sign in" entry under HKCU\...\Run.</summary>
public static class StartupRegistration
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "Ferry";

    public static bool IsEnabled(string executablePath)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string command && command.Contains(executablePath, StringComparison.OrdinalIgnoreCase);
    }

    public static void Set(bool enabled, string executablePath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(ValueName, $"\"{executablePath}\" --minimized");
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}

/// <summary>Shell services for view models: file pickers, Explorer, clipboard and theme.</summary>
public sealed class AppHost : IAppHost
{
    readonly Func<Window?> _owner;
    readonly Action _bringToFront;
    readonly string _executablePath;

    public AppHost(Func<Window?> owner, string dataDirectory, string executablePath, Action bringToFront)
    {
        _owner = owner;
        DataDirectory = dataDirectory;
        _executablePath = executablePath;
        _bringToFront = bringToFront;
    }

    public string DataDirectory { get; }

    public IReadOnlyList<string>? PickFiles()
    {
        var dialog = new OpenFileDialog { Multiselect = true, Title = "Choose files to send", CheckFileExists = true };
        return ShowDialog(dialog) ? dialog.FileNames : null;
    }

    public IReadOnlyList<string>? PickFolders()
    {
        var dialog = new OpenFolderDialog { Multiselect = true, Title = "Choose folders to send" };
        return ShowDialog(dialog) ? dialog.FolderNames : null;
    }

    public string? PickFolder(string title, string? initialDirectory)
    {
        var dialog = new OpenFolderDialog { Title = title };
        if (initialDirectory is not null && Directory.Exists(initialDirectory)) dialog.InitialDirectory = initialDirectory;
        return ShowDialog(dialog) ? dialog.FolderName : null;
    }

    bool ShowDialog(CommonDialog dialog)
    {
        var owner = _owner();
        return (owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) == true;
    }

    public void Reveal(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        else if (Path.GetDirectoryName(path) is { } parent && Directory.Exists(parent))
            Open(parent);
    }

    public void Open(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    public void CopyText(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (COMException)
        {
            // The clipboard is briefly locked by another app; not worth an error.
        }
    }

    public void ApplyTheme(string theme) => ThemeManager.Apply(theme);

    public bool StartWithWindows
    {
        get => _executablePath.Length > 0 && StartupRegistration.IsEnabled(_executablePath);
        set => StartupRegistration.Set(value, _executablePath);
    }

    public void BringToFront() => _bringToFront();
}

/// <param name="Profile">Separate settings, identity and transfers (lets two copies run on one PC).</param>
/// <param name="Minimized">Start in the notification area (used by "start when I sign in").</param>
/// <param name="SnapshotDirectory">Render every screen with sample data to PNG files, then exit.</param>
/// <param name="LocalOnly">Developer mode: accept connections from this PC only and skip discovery.</param>
public sealed record AppArguments(string? Profile, bool Minimized, string? SnapshotDirectory, bool LocalOnly)
{
    public static AppArguments Parse(IReadOnlyList<string> args)
    {
        string? profile = null, snapshot = null;
        bool minimized = false, localOnly = false;
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--profile" when i + 1 < args.Count:
                    var name = args[++i].Trim();
                    if (name.Length > 0 && name.All(c => char.IsLetterOrDigit(c) || c is '-' or '_')) profile = name;
                    break;
                case "--minimized":
                    minimized = true;
                    break;
                case "--snapshot" when i + 1 < args.Count:
                    snapshot = args[++i];
                    break;
                case "--local-only":
                    localOnly = true;
                    break;
            }
        }

        return new AppArguments(profile, minimized, snapshot, localOnly);
    }
}
