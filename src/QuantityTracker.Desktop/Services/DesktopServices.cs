using System.Diagnostics;
using System.Media;
using System.Windows;
using Microsoft.Win32;
using Serilog;

namespace QuantityTracker.Desktop.Services;

/// <summary>Light/dark theme: WPF Fluent ThemeMode for standard controls plus the app's own palette dictionary.</summary>
public static class ThemeService
{
    public static string Current { get; private set; } = "Light";

    public static void Apply(string? theme)
    {
        var effective = theme switch
        {
            "Dark" => "Dark",
            "System" => SystemUsesLightTheme() ? "Light" : "Dark",
            _ => "Light",
        };
        Current = effective;
        var app = Application.Current;
#pragma warning disable WPF0001
        app.ThemeMode = effective == "Dark" ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001

        var dicts = app.Resources.MergedDictionaries;
        // Our own palette only: WPF's Fluent dictionaries (Fluent.Light.xaml / Fluent.Dark.xaml) live in the
        // same collection and must not be touched.
        static bool IsOwnPalette(ResourceDictionary d) =>
            d.Source?.OriginalString is { } s && !s.Contains("Fluent", StringComparison.OrdinalIgnoreCase) &&
            (s.EndsWith("Themes/Light.xaml", StringComparison.OrdinalIgnoreCase) || s.EndsWith("Themes/Dark.xaml", StringComparison.OrdinalIgnoreCase));

        var next = new ResourceDictionary { Source = new Uri($"Themes/{effective}.xaml", UriKind.Relative) };
        var palette = dicts.FirstOrDefault(IsOwnPalette);
        if (palette is null) dicts.Add(next);
        else dicts[dicts.IndexOf(palette)] = next;
        Serilog.Log.Debug("Theme applied: {Theme}", effective);
    }

    private static bool SystemUsesLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is not int v || v != 0;
        }
        catch
        {
            return true;
        }
    }
}

/// <summary>UI-thread helpers and dialogs.</summary>
public static class Ui
{
    public static void Post(Action action)
    {
        var d = Application.Current?.Dispatcher;
        if (d is null) return;
        if (d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }

    public static void Info(string message) =>
        MessageBox.Show(Application.Current.MainWindow!, message, "Quantity Control Center", MessageBoxButton.OK, MessageBoxImage.Information);

    public static void Warn(string message) =>
        MessageBox.Show(Application.Current.MainWindow!, message, "Quantity Control Center", MessageBoxButton.OK, MessageBoxImage.Warning);

    public static void Error(string message) =>
        MessageBox.Show(Application.Current.MainWindow!, message, "Quantity Control Center", MessageBoxButton.OK, MessageBoxImage.Error);

    public static bool Confirm(string message) =>
        MessageBox.Show(Application.Current.MainWindow!, message, "Quantity Control Center", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    public static void OpenFolder(string path)
    {
        try
        {
            System.IO.Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not open folder {Path}", path);
        }
    }

    public static void SelectFile(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warning(ex, "Could not open Explorer"); }
    }
}

public static class Sounds
{
    public static bool Enabled { get; set; } = true;
    public static void Submitted() { if (Enabled) SystemSounds.Asterisk.Play(); }
    public static void Problem() { if (Enabled) SystemSounds.Hand.Play(); }
}

/// <summary>Per-user auto-start via HKCU\...\Run (no elevation needed).</summary>
public static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "QuantityControlCenter";

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(ValueName, $"\"{Environment.ProcessPath}\"");
        else if (key.GetValue(ValueName) is not null) key.DeleteValue(ValueName);
    }

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is not null;
    }
}
