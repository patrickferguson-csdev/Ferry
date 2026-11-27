using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace Ferry.App.Controls;

/// <summary>Attached properties used by the control templates.</summary>
public static class Ui
{
    /// <summary>An icon-font glyph shown by buttons, menu items and navigation items.</summary>
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.RegisterAttached(
        "Glyph", typeof(string), typeof(Ui), new FrameworkPropertyMetadata(null));

    public static string? GetGlyph(DependencyObject element) => (string?)element.GetValue(GlyphProperty);

    public static void SetGlyph(DependencyObject element, string? value) => element.SetValue(GlyphProperty, value);

    /// <summary>Placeholder text shown in an empty text box.</summary>
    public static readonly DependencyProperty HintProperty = DependencyProperty.RegisterAttached(
        "Hint", typeof(string), typeof(Ui), new FrameworkPropertyMetadata(null));

    public static string? GetHint(DependencyObject element) => (string?)element.GetValue(HintProperty);

    public static void SetHint(DependencyObject element, string? value) => element.SetValue(HintProperty, value);

    /// <summary>A small count shown at the end of a navigation item.</summary>
    public static readonly DependencyProperty BadgeProperty = DependencyProperty.RegisterAttached(
        "Badge", typeof(string), typeof(Ui), new FrameworkPropertyMetadata(null));

    public static string? GetBadge(DependencyObject element) => (string?)element.GetValue(BadgeProperty);

    public static void SetBadge(DependencyObject element, string? value) => element.SetValue(BadgeProperty, value);

    /// <summary>Moves keyboard focus to the element as soon as it appears.</summary>
    public static readonly DependencyProperty FocusOnLoadProperty = DependencyProperty.RegisterAttached(
        "FocusOnLoad", typeof(bool), typeof(Ui), new PropertyMetadata(false, OnFocusOnLoadChanged));

    public static bool GetFocusOnLoad(DependencyObject element) => (bool)element.GetValue(FocusOnLoadProperty);

    public static void SetFocusOnLoad(DependencyObject element, bool value) => element.SetValue(FocusOnLoadProperty, value);

    static void OnFocusOnLoadChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not FrameworkElement framework || e.NewValue is not true) return;
        framework.Loaded += (_, _) => framework.Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Input,
            () => Keyboard.Focus(framework));
    }

    /// <summary>Pressing Enter in the text box commits its binding immediately.</summary>
    public static readonly DependencyProperty CommitOnEnterProperty = DependencyProperty.RegisterAttached(
        "CommitOnEnter", typeof(bool), typeof(Ui), new PropertyMetadata(false, OnCommitOnEnterChanged));

    public static bool GetCommitOnEnter(DependencyObject element) => (bool)element.GetValue(CommitOnEnterProperty);

    public static void SetCommitOnEnter(DependencyObject element, bool value) => element.SetValue(CommitOnEnterProperty, value);

    static void OnCommitOnEnterChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not TextBox textBox) return;
        if ((bool)e.NewValue) textBox.KeyDown += CommitOnEnter;
        else textBox.KeyDown -= CommitOnEnter;
    }

    static void CommitOnEnter(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox textBox) return;
        textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        textBox.SelectAll();
        e.Handled = true;
    }
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class EmptyToCollapsedConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is null || (value is string text && text.Length == 0) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Segoe MDL2 / Fluent icon code points used in view models.</summary>
public static class Glyphs
{
    public const string Folder = "";
    public const string Document = "";
    public const string Copy = "";
    public const string ArrowDown = "";
    public const string ArrowUp = "";
    public const string Monitor = "";
    public const string Laptop = "";
    public const string Check = "";
    public const string Error = "";
    public const string Info = "";
    public const string Warning = "";
}
