using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuantityTracker.Core.Models;

/// <summary>Draft → Running → Closed. At most one trade is Running (a unique filtered index enforces it).</summary>
public enum TradeStatus
{
    /// <summary>Created; entries are not accepted yet.</summary>
    Draft = 0,
    /// <summary>Started by the administrator; every committed entry is tagged with this trade.</summary>
    Running = 1,
    /// <summary>Ended by the administrator; new entries are refused. Pending entries can still be accepted or rejected.</summary>
    Closed = 2,
}

/// <summary>
/// A trade groups the entries recorded between Start and End. Entries are only recorded while a trade is Running;
/// otherwise they are discarded (desktop numpads) or refused (web operators).
/// </summary>
public class Trade
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public TradeStatus Status { get; set; }
    /// <summary>The custom field values, as a JSON array of <see cref="TradeFieldValue"/> (label and type are copied, so later changes to the field list do not alter old trades).</summary>
    public string FieldsJson { get; set; } = "[]";
    public DateTime CreatedAtUtc { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime? StartedAtUtc { get; set; }
    public string? StartedBy { get; set; }
    public DateTime? ClosedAtUtc { get; set; }
    public string? ClosedBy { get; set; }

    public IReadOnlyList<TradeFieldValue> Fields => TradeFields.ParseValues(FieldsJson);
    public string Label => $"#{Id} {Name}";
}

public enum TradeFieldType
{
    Text = 0,
    Number = 1,
    Date = 2,
    Dropdown = 3,
}

/// <summary>An administrator-defined field shown on the New Trade form (Settings → Trade fields).</summary>
public sealed record TradeFieldDefinition(string Label, TradeFieldType Type = TradeFieldType.Text, bool Required = false, IReadOnlyList<string>? Options = null);

/// <summary>A value entered for a trade. The label and type are snapshots of the definition at the time.</summary>
public sealed record TradeFieldValue(string Label, TradeFieldType Type, string? Value);

/// <summary>Validation and JSON (de)serialization of trade field definitions and values (shared by desktop and server).</summary>
public static class TradeFields
{
    public const int MaxFields = 20;
    public const int MaxLabelLength = 60;
    public const int MaxValueLength = 200;
    public const int MaxOptions = 50;
    public const int MaxNameLength = 100;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);

    public static IReadOnlyList<TradeFieldDefinition> ParseDefinitions(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<TradeFieldDefinition>>(json, Json) ?? []; }
        catch (JsonException) { return []; }
    }

    public static IReadOnlyList<TradeFieldValue> ParseValues(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<TradeFieldValue>>(json, Json) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>Trims and checks a field list. Throws <see cref="DomainValidationException"/> with a readable message.</summary>
    public static IReadOnlyList<TradeFieldDefinition> NormalizeDefinitions(IEnumerable<TradeFieldDefinition>? definitions)
    {
        var list = new List<TradeFieldDefinition>();
        foreach (var d in definitions ?? [])
        {
            var label = (d.Label ?? "").Trim();
            if (label.Length == 0) continue; // an empty row in an editor is ignored
            if (label.Length > MaxLabelLength) throw new DomainValidationException($"Trade field name '{label[..20]}…' is too long (max {MaxLabelLength}).");
            if (list.Any(x => string.Equals(x.Label, label, StringComparison.OrdinalIgnoreCase)))
                throw new DomainValidationException($"Trade field '{label}' is listed twice.");
            if (!Enum.IsDefined(d.Type)) throw new DomainValidationException($"Trade field '{label}' has an unknown type.");
            IReadOnlyList<string>? options = null;
            if (d.Type == TradeFieldType.Dropdown)
            {
                options = (d.Options ?? []).Select(o => (o ?? "").Trim()).Where(o => o.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (options.Count == 0) throw new DomainValidationException($"Dropdown field '{label}' needs at least one option.");
                if (options.Count > MaxOptions) throw new DomainValidationException($"Dropdown field '{label}' has too many options (max {MaxOptions}).");
                if (options.Any(o => o.Length > MaxValueLength)) throw new DomainValidationException($"An option of '{label}' is too long (max {MaxValueLength}).");
            }
            list.Add(new TradeFieldDefinition(label, d.Type, d.Required, options));
        }
        if (list.Count > MaxFields) throw new DomainValidationException($"At most {MaxFields} trade fields can be defined.");
        return list;
    }

    /// <summary>
    /// Checks the values entered on the trade form against the current definitions and returns the values to store
    /// (one per definition, in definition order). Values for fields that are no longer defined are dropped.
    /// </summary>
    public static IReadOnlyList<TradeFieldValue> Validate(IReadOnlyList<TradeFieldDefinition> definitions, IReadOnlyDictionary<string, string?> values)
    {
        var result = new List<TradeFieldValue>();
        foreach (var d in definitions)
        {
            var raw = values.FirstOrDefault(v => string.Equals(v.Key, d.Label, StringComparison.OrdinalIgnoreCase)).Value?.Trim();
            if (string.IsNullOrEmpty(raw))
            {
                if (d.Required) throw new DomainValidationException($"'{d.Label}' is required.");
                result.Add(new TradeFieldValue(d.Label, d.Type, null));
                continue;
            }
            if (raw.Length > MaxValueLength) throw new DomainValidationException($"'{d.Label}' is too long (max {MaxValueLength}).");
            switch (d.Type)
            {
                case TradeFieldType.Number:
                    if (!decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var n))
                        throw new DomainValidationException($"'{d.Label}' must be a number.");
                    raw = n.ToString(CultureInfo.InvariantCulture);
                    break;
                case TradeFieldType.Date:
                    if (!DateOnly.TryParse(raw, CultureInfo.InvariantCulture, out var date) && !DateOnly.TryParse(raw, CultureInfo.CurrentCulture, out date))
                        throw new DomainValidationException($"'{d.Label}' must be a date (yyyy-mm-dd).");
                    raw = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    break;
                case TradeFieldType.Dropdown:
                    var match = d.Options?.FirstOrDefault(o => string.Equals(o, raw, StringComparison.OrdinalIgnoreCase));
                    raw = match ?? throw new DomainValidationException($"'{raw}' is not an option of '{d.Label}'.");
                    break;
            }
            result.Add(new TradeFieldValue(d.Label, d.Type, raw));
        }
        return result;
    }

    public static string NormalizeName(string? name)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0) throw new DomainValidationException("Trade name is required.");
        if (n.Length > MaxNameLength) throw new DomainValidationException($"Trade name is too long (max {MaxNameLength}).");
        return n;
    }

    /// <summary>"Field: value · Field: value" for lists and reports.</summary>
    public static string Summary(IEnumerable<TradeFieldValue> values) =>
        string.Join(" · ", values.Where(v => !string.IsNullOrEmpty(v.Value)).Select(v => $"{v.Label}: {v.Value}"));
}
