namespace QuantityTracker.Contracts;

// Reports and the one-time import (QTC-CR-003 WP09).

/// <summary>
/// One row of the entries report. <see cref="Source"/> is "Live" for entries the server ordered, "Imported" for entries a
/// PC recorded before it joined (no sequence, no arrival time). Only rows of rooms the viewer may see are ever returned.
/// </summary>
public sealed record ReportRow(
    string Source, long? Sequence, string? TradeGroup, string? Trade, string Region, string Room, string? StationPc,
    string NumpadId, string OperatorName, int Quantity, DateTime TypedAtUtc, DateTime? ArrivedAtUtc, bool Late, string Status);

/// <summary>One trade with the quantity of the viewer's rooms in it.</summary>
public sealed record TradeReportRow(
    long Id, int TradeGroupId, string TradeGroup, string Name, string Status, DateTime OpenedAtUtc, DateTime? SubmittedAtUtc,
    string? SubmittedBy, string? OverrideReason, int Count, long Quantity);

/// <summary>An entry recorded on a PC before it was a station, sent once (station side).</summary>
public sealed record ImportInput(
    Guid SubmissionGuid, long LocalSequence, string? TradeName, string NumpadId, string OperatorName, int Quantity, DateTime TypedAtUtc, string Status);

public sealed record ImportResult(int Added, int AlreadyHad);
