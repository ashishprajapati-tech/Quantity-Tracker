using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Desktop.Services;
using QuantityTracker.Infrastructure;
using QuantityTracker.Infrastructure.Services;

namespace QuantityTracker.Desktop.ViewModels;

public sealed partial class SettingsViewModel : PageViewModel
{
    private readonly ISettingsService _settings;
    private readonly BackupService _backup;
    private readonly RetentionService _retention;
    private readonly AppPaths _paths;

    public SettingsViewModel(ISettingsService settings, BackupService backup, RetentionService retention, AppPaths paths)
    {
        _settings = settings;
        _backup = backup;
        _retention = retention;
        _paths = paths;
    }

    public override string Title => "Settings";
    public override string Icon => "\uE713";

    public IReadOnlyList<string> Themes { get; } = ["Light", "Dark", "System"];
    public string DataRoot => _paths.Root;
    public string DatabasePath => _paths.DatabasePath;
    public string LogDir => _paths.LogDir;
    public bool IsSimulation => App.IsSimulation;

    [ObservableProperty] private int _maxQuantity;
    [ObservableProperty] private bool _allowZero;
    [ObservableProperty] private string _theme = "Light";
    [ObservableProperty] private bool _soundsEnabled;
    [ObservableProperty] private int _retentionDays;
    [ObservableProperty] private string? _csvExportDirectory;
    [ObservableProperty] private string? _backupDirectory;
    [ObservableProperty] private bool _autoStart;
    [ObservableProperty] private bool _autoAcceptSamePortReplacement;
    [ObservableProperty] private bool _rejectEnabled;

    /// <summary>The fields of the New Trade form (edited in place; saved with the other settings).</summary>
    public ObservableCollection<TradeFieldRow> TradeFieldRows { get; } = [];
    public IReadOnlyList<TradeFieldType> FieldTypes { get; } = Enum.GetValues<TradeFieldType>();

    [RelayCommand]
    private void AddTradeField() => TradeFieldRows.Add(new TradeFieldRow());

    [RelayCommand]
    private void RemoveTradeField(TradeFieldRow? row)
    {
        if (row is not null) TradeFieldRows.Remove(row);
    }

    public override Task OnNavigatedToAsync()
    {
        var s = _settings.Current;
        MaxQuantity = s.MaxQuantity;
        AllowZero = s.AllowZero;
        Theme = s.Theme;
        SoundsEnabled = s.SoundsEnabled;
        RetentionDays = s.RetentionDays;
        CsvExportDirectory = s.CsvExportDirectory;
        BackupDirectory = s.BackupDirectory;
        AutoStart = AutoStartSafe();
        AutoAcceptSamePortReplacement = s.AutoAcceptSamePortReplacement;
        RejectEnabled = s.RejectEnabled;
        TradeFieldRows.Clear();
        foreach (var f in s.TradeFields) TradeFieldRows.Add(TradeFieldRow.From(f));
        return Task.CompletedTask;
    }

    private static bool AutoStartSafe()
    {
        try { return Services.AutoStart.IsEnabled(); } catch { return false; }
    }

    [RelayCommand]
    private Task Save() => RunAsync(async () =>
    {
        var next = _settings.Current with
        {
            MaxQuantity = MaxQuantity,
            AllowZero = AllowZero,
            Theme = Theme,
            SoundsEnabled = SoundsEnabled,
            RetentionDays = RetentionDays,
            CsvExportDirectory = string.IsNullOrWhiteSpace(CsvExportDirectory) ? null : CsvExportDirectory.Trim(),
            BackupDirectory = string.IsNullOrWhiteSpace(BackupDirectory) ? null : BackupDirectory.Trim(),
            AutoStart = AutoStart,
            AutoAcceptSamePortReplacement = AutoAcceptSamePortReplacement,
            RejectEnabled = RejectEnabled,
            TradeFields = TradeFieldRows.Select(r => r.ToDefinition()).ToList(),
        };
        await _settings.SaveAsync(next);
        TradeFieldRows.Clear();
        foreach (var f in _settings.Current.TradeFields) TradeFieldRows.Add(TradeFieldRow.From(f));
        ThemeService.Apply(next.Theme);
        if (!App.IsSimulation) AutoStartSet(next.AutoStart);
    }, "Settings saved");

    private void AutoStartSet(bool on)
    {
        try { Services.AutoStart.Set(on); }
        catch (Exception ex) { Ui.Warn("Could not update auto-start: " + ex.Message); }
    }

    [RelayCommand]
    private void BrowseExport()
    {
        var d = new OpenFolderDialog { Title = "CSV export folder", InitialDirectory = CsvExportDirectory ?? _paths.ExportDir };
        if (d.ShowDialog() == true) CsvExportDirectory = d.FolderName;
    }

    [RelayCommand]
    private void BrowseBackup()
    {
        var d = new OpenFolderDialog { Title = "Backup folder", InitialDirectory = BackupDirectory ?? _paths.BackupDir };
        if (d.ShowDialog() == true) BackupDirectory = d.FolderName;
    }

    [RelayCommand]
    private Task BackupNow() => RunAsync(async () =>
    {
        var path = await _backup.BackupAsync(_settings.Current.BackupDirectory);
        StatusMessage = "Backup written to " + path;
        Ui.SelectFile(path);
    });

    [RelayCommand]
    private Task Restore() => RunAsync(async () =>
    {
        var d = new OpenFileDialog { Title = "Select a backup to restore", Filter = "Database backup (*.db)|*.db", InitialDirectory = _settings.Current.BackupDirectory ?? _paths.BackupDir };
        if (d.ShowDialog() != true) return;
        if (!Ui.Confirm("Restore this backup?\n\nThe application will restart. The current database is kept in the Backups folder as 'pre-restore_…'. " +
                        "Entries recorded after the backup was taken will not be in the restored database."))
            return;
        await _backup.StageRestoreAsync(d.FileName);
        App.Restart(App.IsSimulation);
    });

    [RelayCommand]
    private Task ApplyRetention() => RunAsync(async () =>
    {
        if (_settings.Current.RetentionDays <= 0)
        {
            Ui.Info("Retention is set to 0 (keep forever). Save a retention period first.");
            return;
        }
        var n = await _retention.ApplyAsync();
        StatusMessage = $"Retention applied: {n} processed entries purged";
    });

    [RelayCommand]
    private void OpenDataFolder() => Ui.OpenFolder(_paths.Root);

    [RelayCommand]
    private void SwitchMode()
    {
        var target = App.IsSimulation ? "production" : "simulation";
        if (Ui.Confirm($"Restart the application in {target} mode?"))
            App.Restart(!App.IsSimulation);
    }
}

/// <summary>One editable row of Settings → Trade fields.</summary>
public sealed partial class TradeFieldRow : ObservableObject
{
    [ObservableProperty] private string _label = "";
    [ObservableProperty] private TradeFieldType _type = TradeFieldType.Text;
    [ObservableProperty] private bool _required;
    /// <summary>Dropdown options, comma-separated.</summary>
    [ObservableProperty] private string _options = "";

    public bool IsDropdown => Type == TradeFieldType.Dropdown;
    partial void OnTypeChanged(TradeFieldType value) => OnPropertyChanged(nameof(IsDropdown));

    public static TradeFieldRow From(TradeFieldDefinition d) =>
        new() { Label = d.Label, Type = d.Type, Required = d.Required, Options = string.Join(", ", d.Options ?? []) };

    public TradeFieldDefinition ToDefinition() =>
        new(Label, Type, Required, Type == TradeFieldType.Dropdown ? Options.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) : null);
}
