using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using QuantityTracker.Core.Models;
using QuantityTracker.Core.Services;
using QuantityTracker.Desktop.Services;

namespace QuantityTracker.Desktop.ViewModels;

public sealed record OperatorRow(OperatorSummary Summary)
{
    public int Id => Summary.Operator.Id;
    public string Code => Summary.Operator.EmployeeCode;
    public string Name => Summary.Operator.Name;
    public string Location => Summary.Operator.Location;
    public string Device => Summary.DeviceLogicalId ?? "—";
    public string Active => Summary.Operator.IsActive ? "Active" : "Inactive";
    public bool IsActive => Summary.Operator.IsActive;
    public string Created => Summary.Operator.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd");
    public string Updated => Summary.Operator.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public int Entries => Summary.TotalEntries;
    public long TotalQuantity => Summary.TotalQuantity;
    public long PendingQuantity => Summary.PendingQuantity;
}

public sealed record AssignmentRow(string Device, string Operator, string From, string To, string? By);

public sealed partial class OperatorsViewModel : PageViewModel
{
    private static readonly Option NoDevice = new(null, "(no device)");
    private readonly IOperatorService _operators;
    private readonly IDeviceRepository _devices;
    private readonly IServiceProvider _sp;

    public OperatorsViewModel(IOperatorService operators, IDeviceRepository devices, IServiceProvider sp, AppEvents events)
    {
        _operators = operators;
        _devices = devices;
        _sp = sp;
        events.SubmissionCreated += _ => { /* totals refresh on navigation */ };
    }

    public override string Title => "Operators";
    public override string Icon => "\uE716";

    public ObservableCollection<OperatorRow> Rows { get; } = [];
    public ObservableCollection<Option> DeviceOptions { get; } = [];
    public ObservableCollection<AssignmentRow> Assignments { get; } = [];

    [ObservableProperty] private OperatorRow? _selected;
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private bool _isNew;
    [ObservableProperty] private string _editCode = "";
    [ObservableProperty] private string _editName = "";
    [ObservableProperty] private string _editLocation = "";
    [ObservableProperty] private Option? _editDevice;
    [ObservableProperty] private bool _showInactive = true;

    partial void OnShowInactiveChanged(bool value) => _ = RunAsync(LoadAsync);

    partial void OnSelectedChanged(OperatorRow? value)
    {
        if (value is null) return;
        IsNew = false;
        IsEditing = true;
        EditCode = value.Code;
        EditName = value.Name;
        EditLocation = value.Location;
        EditDevice = DeviceOptions.FirstOrDefault(d => d.Id == value.Summary.DeviceId) ?? NoDevice;
        _ = LoadAssignmentsAsync(value.Id);
    }

    public override Task OnNavigatedToAsync() => RunAsync(LoadAsync);

    private async Task LoadAsync()
    {
        var selectedId = Selected?.Id;
        var ops = await _operators.GetOperatorsAsync(ShowInactive);
        var devs = await _devices.GetAllAsync();
        DeviceOptions.Clear();
        DeviceOptions.Add(NoDevice);
        foreach (var d in devs) DeviceOptions.Add(new Option(d.Id, d.AssignedOperator is null ? d.LogicalDeviceId : $"{d.LogicalDeviceId} (now: {d.AssignedOperator.Name})"));
        Rows.Clear();
        foreach (var o in ops) Rows.Add(new OperatorRow(o));
        Selected = Rows.FirstOrDefault(r => r.Id == selectedId);
        if (Selected is null && !IsNew) IsEditing = false;
    }

    private async Task LoadAssignmentsAsync(int operatorId)
    {
        var history = await _devices.GetAssignmentHistoryAsync(null, operatorId);
        Assignments.Clear();
        foreach (var a in history)
            Assignments.Add(new AssignmentRow(a.LogicalDeviceIdSnapshot ?? $"#{a.DeviceId}", a.OperatorNameSnapshot ?? "",
                a.FromUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), a.ToUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "current", a.ChangedBy));
    }

    [RelayCommand]
    private void New()
    {
        Selected = null;
        IsNew = true;
        IsEditing = true;
        EditCode = "";
        EditName = "";
        EditLocation = "";
        EditDevice = NoDevice;
        Assignments.Clear();
    }

    [RelayCommand]
    private Task Save() => RunAsync(async () =>
    {
        int id;
        if (IsNew)
        {
            var op = await _operators.AddAsync(EditCode, EditName, EditLocation);
            id = op.Id;
        }
        else
        {
            if (Selected is null) return;
            id = Selected.Id;
            await _operators.UpdateAsync(id, EditCode, EditName, EditLocation);
        }

        var currentDevice = IsNew ? null : Selected?.Summary.DeviceId;
        var wanted = EditDevice?.Id;
        if (wanted != currentDevice)
        {
            if (wanted is not null && EditDevice!.Label.Contains("(now:") &&
                !Ui.Confirm($"{EditDevice.Label.Split(' ')[0]} is currently assigned to another operator. Reassign it to {EditName}?\n\nPast entries keep their original operator."))
                return;
            await _operators.AssignDeviceAsync(id, wanted);
        }
        IsNew = false;
        await LoadAsync();
        Selected = Rows.FirstOrDefault(r => r.Id == id);
    }, "Operator saved");

    [RelayCommand]
    private Task ToggleActive() => RunAsync(async () =>
    {
        if (Selected is null) return;
        var activate = !Selected.IsActive;
        if (!activate && !Ui.Confirm($"Deactivate {Selected.Name}? Their numpad will be unassigned. History is kept."))
            return;
        await _operators.SetActiveAsync(Selected.Id, activate);
        await LoadAsync();
    });

    [RelayCommand]
    private void ViewHistory()
    {
        if (Selected is null) return;
        _sp.GetRequiredService<MainViewModel>().NavigateToHistory(Selected.Id);
    }

    [RelayCommand]
    private void Cancel()
    {
        IsNew = false;
        IsEditing = Selected is not null;
        if (Selected is not null) OnSelectedChanged(Selected);
    }
}
