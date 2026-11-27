using System.Windows;
using Microsoft.Win32;

namespace Ferry.App.Services;

/// <summary>Swaps the light and dark colour dictionaries; "System" follows the Windows app theme live.</summary>
public static class ThemeManager
{
    static string _theme = "System";
    static bool _listening;

    public static bool IsDark { get; private set; } = true;

    public static void Apply(string theme)
    {
        _theme = theme;
        if (!_listening)
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            _listening = true;
        }

        Load(theme switch
        {
            "Dark" => true,
            "Light" => false,
            _ => SystemUsesDarkTheme(),
        });
    }

    /// <summary>Forces a theme without touching the saved preference (used for screenshots).</summary>
    public static void Load(bool dark)
    {
        IsDark = dark;
        var dictionaries = Application.Current?.Resources.MergedDictionaries;
        if (dictionaries is null) return;

        var replacement = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/Ferry;component/Themes/Colors.{(dark ? "Dark" : "Light")}.xaml", UriKind.Absolute),
        };

        for (int i = 0; i < dictionaries.Count; i++)
        {
            var source = dictionaries[i].Source?.OriginalString ?? "";
            if (source.Contains("Colors.Dark.xaml", StringComparison.OrdinalIgnoreCase) ||
                source.Contains("Colors.Light.xaml", StringComparison.OrdinalIgnoreCase))
            {
                dictionaries[i] = replacement;
                return;
            }
        }

        dictionaries.Insert(0, replacement);
    }

    static bool SystemUsesDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_theme != "System" || e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle)) return;
        Application.Current?.Dispatcher.BeginInvoke(() => Apply("System"));
    }
}
