using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using QuantityTracker.Core.Services;
using QuantityTracker.Desktop.Services;
using Serilog;

namespace QuantityTracker.Desktop.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly InputPipeline _pipeline;
    private readonly ISettingsService _settings;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };

    public MainViewModel(IServiceProvider sp, InputPipeline pipeline, ISettingsService settings, AppEvents events)
    {
        _pipeline = pipeline;
        _settings = settings;
        Pages.Add(sp.GetRequiredService<DashboardViewModel>());
        Pages.Add(sp.GetRequiredService<StatsViewModel>());
        Pages.Add(sp.GetRequiredService<TradesViewModel>());
        Pages.Add(sp.GetRequiredService<HistoryViewModel>());
        Pages.Add(sp.GetRequiredService<ReportsViewModel>());
        Pages.Add(sp.GetRequiredService<OperatorsViewModel>());
        Pages.Add(sp.GetRequiredService<DevicesViewModel>());
        Pages.Add(sp.GetRequiredService<DeviceConfigViewModel>());
        Pages.Add(sp.GetRequiredService<DiagnosticsViewModel>());
        Pages.Add(sp.GetRequiredService<CentralViewModel>());
        Pages.Add(sp.GetRequiredService<AdminViewModel>());
        Pages.Add(sp.GetRequiredService<SettingsViewModel>());
        Central = sp.GetRequiredService<CentralViewModel>();
        if (App.IsSimulation) Pages.Add(sp.GetRequiredService<SimulationViewModel>());

        _isNavCollapsed = settings.Current.NavCollapsed;
        Sounds.Enabled = settings.Current.SoundsEnabled;
        settings.Changed += s => Ui.Post(() => Sounds.Enabled = s.SoundsEnabled);
        events.DevicesChanged += () => Ui.Post(UpdateCaptureStatus);

        _clock.Tick += (_, _) =>
        {
            Now = DateTime.Now.ToString("ddd dd MMM yyyy  HH:mm:ss");
            UpdateCaptureStatus();
        };
        _clock.Start();
        Now = DateTime.Now.ToString("ddd dd MMM yyyy  HH:mm:ss");
        UpdateCaptureStatus();
        SelectedPage = Pages[0];
    }

    public ObservableCollection<PageViewModel> Pages { get; } = [];
    /// <summary>Link to the central server, shown in the top bar while this PC is a station.</summary>
    public CentralViewModel Central { get; }
    public bool IsSimulation => App.IsSimulation;
    public string ModeBanner => "SIMULATION MODE – virtual numpads, separate database. Nothing here affects production data.";
    public string WindowTitle => App.IsSimulation ? "Quantity Control Center – SIMULATION" : "Quantity Control Center";

    [ObservableProperty] private PageViewModel? _selectedPage;
    [ObservableProperty] private string _now = "";
    [ObservableProperty] private string _captureStatus = "";
    [ObservableProperty] private bool _captureHealthy;

    /// <summary>The side menu shows only icons when collapsed. Remembered between runs.</summary>
    [ObservableProperty] private bool _isNavCollapsed;

    [RelayCommand]
    private async Task ToggleNav()
    {
        IsNavCollapsed = !IsNavCollapsed;
        try { await _settings.SaveAsync(_settings.Current with { NavCollapsed = IsNavCollapsed }); }
        catch (Exception ex) { Log.Warning(ex, "Saving the side menu state failed"); }
    }

    partial void OnSelectedPageChanged(PageViewModel? value)
    {
        if (value is null) return;
        _ = SafeNavigate(value);
    }

    private static async Task SafeNavigate(PageViewModel page)
    {
        try { await page.OnNavigatedToAsync(); }
        catch (Exception ex)
        {
            Log.Error(ex, "Navigation to {Page} failed", page.Title);
            Ui.Error($"Could not load {page.Title}:\n\n{ex.Message}");
        }
    }

    public void NavigateToHistory(int? operatorId)
    {
        var history = Pages.OfType<HistoryViewModel>().First();
        if (operatorId is int id) history.PendingOperatorFilter = id;
        if (SelectedPage == history) _ = SafeNavigate(history);
        else SelectedPage = history;
    }

    private void UpdateCaptureStatus()
    {
        var src = _pipeline.Source;
        CaptureHealthy = src.IsRunning && _pipeline.IsRunning;
        CaptureStatus = CaptureHealthy
            ? $"Capturing · {src.Description}"
            : $"Input capture NOT running{(src.LastError is null ? "" : ": " + src.LastError)}";
    }

    [RelayCommand]
    private async Task ToggleTheme()
    {
        var next = ThemeService.Current == "Dark" ? "Light" : "Dark";
        ThemeService.Apply(next);
        try { await _settings.SaveAsync(_settings.Current with { Theme = next }); }
        catch (Exception ex) { Log.Warning(ex, "Saving theme failed"); }
    }
}
