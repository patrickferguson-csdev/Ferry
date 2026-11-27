using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace Ferry.App.ViewModels;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    /// <summary>Raises PropertyChanged; an empty name refreshes every binding.</summary>
    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class RelayCommand : ICommand
{
    readonly Action<object?> _execute;
    readonly Func<object?, bool>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute())
    {
    }

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter) => _execute(parameter);
}

/// <summary>An overlay that can be dismissed with Escape or by clicking outside it.</summary>
public interface IDismissable
{
    void Dismiss();
}

/// <summary>Things view models need from the app shell (dialogs, Explorer, clipboard, theme).</summary>
public interface IAppHost
{
    IReadOnlyList<string>? PickFiles();

    IReadOnlyList<string>? PickFolders();

    string? PickFolder(string title, string? initialDirectory);

    void Reveal(string path);

    void Open(string path);

    void CopyText(string text);

    void ApplyTheme(string theme);

    bool StartWithWindows { get; set; }

    string DataDirectory { get; }

    void BringToFront();
}

internal static class CollectionSync
{
    /// <summary>Makes <paramref name="target"/> match <paramref name="desired"/> with minimal moves, so the UI doesn't flicker.</summary>
    public static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> desired) where T : class
    {
        var keep = new HashSet<T>(desired);
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!keep.Contains(target[i])) target.RemoveAt(i);
        }

        for (int i = 0; i < desired.Count; i++)
        {
            var item = desired[i];
            int current = target.IndexOf(item);
            if (current < 0) target.Insert(i, item);
            else if (current != i) target.Move(current, i);
        }
    }
}
