using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace QuantityTracker.Core.Models;

/// <summary>Stored as text. Exactly one trade is <see cref="Open"/> at any time (a unique filtered index enforces "at most one").</summary>
public enum TradeStatus
{
    /// <summary>Receiving numpad entries. Opened automatically when the previous trade is submitted.</summary>
    Open = 1,
    /// <summary>Submitted by the trade runner: its entries were accepted and the next trade was opened in the same transaction.</summary>
    Submitted = 2,
}

/// <summary>
/// A trade groups the numpad entries between two presses of Submit. Trades are never created, named or started by hand:
/// the next one opens the moment the current one is submitted, and its name comes from Settings → Trade naming.
/// </summary>
public class Trade
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public TradeStatus Status { get; set; }
    /// <summary>Position in the naming sequence (0 = first name after a reset). Used to work out the next name.</summary>
    public int NameIndex { get; set; }
    /// <summary><see cref="TradeNaming.Key"/> of the naming rule this name came from. A different rule restarts the sequence.</summary>
    public string NamingKey { get; set; } = "";
    public DateTime OpenedAtUtc { get; set; }
    public DateTime? SubmittedAtUtc { get; set; }
    public string? SubmittedBy { get; set; }

    public string Label => $"{Name} (#{Id})";
}

public enum TradeNamingMode
{
    /// <summary>A pattern with a counter, e.g. T-{yy}{MM}{dd}-{n:2}.</summary>
    Pattern = 0,
    /// <summary>A fixed list of names, used in order.</summary>
    List = 1,
}

public enum TradeListEnd
{
    /// <summary>Start again from the top with a round suffix: Lot A-2, Lot B-2 …</summary>
    Repeat = 0,
    /// <summary>Carry on with numbers: Trade 6, Trade 7 …</summary>
    Numbers = 1,
}

/// <summary>How new trades are named (Settings → Trade naming).</summary>
public sealed record TradeNaming
{
    public const string DefaultPattern = "T-{yy}{MM}{dd}-{n:2}";

    public TradeNamingMode Mode { get; init; } = TradeNamingMode.Pattern;
    public string Pattern { get; init; } = DefaultPattern;
    public int CounterStart { get; init; } = 1;
    /// <summary>Pattern: restart the counter every day. List: go back to the first name every day.</summary>
    public bool ResetDaily { get; init; } = true;
    public IReadOnlyList<string> Names { get; init; } = [];
    public TradeListEnd WhenListEnds { get; init; } = TradeListEnd.Repeat;

    /// <summary>Identifies the rule (not the daily reset). Trades opened under another rule do not continue its sequence.</summary>
    [JsonIgnore]
    public string Key
    {
        get
        {
            var text = Mode == TradeNamingMode.Pattern
                ? $"P|{Pattern}|{CounterStart}"
                : $"L|{(int)WhenListEnds}|{string.Join("\n", Names)}";
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
        }
    }

    // Value equality for the list (records compare references otherwise).
    public bool Equals(TradeNaming? other) =>
        other is not null && Mode == other.Mode && Pattern == other.Pattern && CounterStart == other.CounterStart && ResetDaily == other.ResetDaily
        && WhenListEnds == other.WhenListEnds && Names.SequenceEqual(other.Names);

    public override int GetHashCode() => HashCode.Combine(Mode, Pattern, CounterStart, ResetDaily, WhenListEnds, Names.Count);
}

/// <summary>Validation, formatting and (de)serialization of trade names.</summary>
public static partial class TradeNames
{
    public const int MaxNameLength = 100;
    public const int MaxPatternLength = 60;
    public const int MaxListNames = 500;
    public const int MaxListNameLength = 80;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    [GeneratedRegex(@"\{(n(?::(\d))?|yyyy|yy|MM|dd)\}")]
    private static partial Regex Token();

    [GeneratedRegex(@"\{n(?::\d)?\}")]
    private static partial Regex CounterToken();

    public static string Serialize(TradeNaming naming) => JsonSerializer.Serialize(naming, Json);

    public static TradeNaming Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new TradeNaming();
        try { return JsonSerializer.Deserialize<TradeNaming>(json, Json) ?? new TradeNaming(); }
        catch (JsonException) { return new TradeNaming(); }
    }

    /// <summary>Trims and checks a naming rule. Throws <see cref="DomainValidationException"/> with a readable message.</summary>
    public static TradeNaming Normalize(TradeNaming n)
    {
        if (!Enum.IsDefined(n.Mode)) throw new DomainValidationException("Unknown trade naming option.");
        if (n.Mode == TradeNamingMode.Pattern)
        {
            var pattern = (n.Pattern ?? "").Trim();
            if (pattern.Length == 0) throw new DomainValidationException("Enter a trade name pattern, for example " + TradeNaming.DefaultPattern + ".");
            if (pattern.Length > MaxPatternLength) throw new DomainValidationException($"The trade name pattern is too long (max {MaxPatternLength} characters).");
            if (!CounterToken().IsMatch(pattern))
                throw new DomainValidationException("The pattern needs a counter: {n}, or {n:2} for two digits (01, 02 …).");
            var leftover = Token().Replace(pattern, "");
            if (leftover.Contains('{') || leftover.Contains('}'))
                throw new DomainValidationException("The pattern has an unknown {…} part. Use {n}, {n:2}, {yyyy}, {yy}, {MM} or {dd}.");
            if (n.CounterStart is < 0 or > 1_000_000) throw new DomainValidationException("The counter must start between 0 and 1,000,000.");
            return n with { Pattern = pattern, Names = n.Names.Select(x => x.Trim()).Where(x => x.Length > 0).ToList() };
        }

        var names = (n.Names ?? []).Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).ToList();
        if (names.Count == 0) throw new DomainValidationException("Enter at least one trade name (one per line).");
        if (names.Count > MaxListNames) throw new DomainValidationException($"At most {MaxListNames} trade names can be listed.");
        if (names.FirstOrDefault(x => x.Length > MaxListNameLength) is { } longName)
            throw new DomainValidationException($"Trade name '{longName[..20]}…' is too long (max {MaxListNameLength} characters).");
        if (!Enum.IsDefined(n.WhenListEnds)) throw new DomainValidationException("Choose what happens when the list runs out.");
        return n with { Names = names, Pattern = string.IsNullOrWhiteSpace(n.Pattern) ? TradeNaming.DefaultPattern : n.Pattern.Trim() };
    }

    /// <summary>The name at position <paramref name="index"/> (0-based since the last reset), dated <paramref name="local"/>.</summary>
    public static string Format(TradeNaming n, int index, DateTime local)
    {
        string name;
        if (n.Mode == TradeNamingMode.List && n.Names.Count > 0)
        {
            var count = n.Names.Count;
            if (index < count) name = n.Names[index];
            else if (n.WhenListEnds == TradeListEnd.Repeat) name = $"{n.Names[index % count]}-{index / count + 1}";
            else name = $"Trade {index + 1}";
        }
        else
        {
            var counter = (long)n.CounterStart + index;
            name = Token().Replace(n.Pattern, m => m.Groups[1].Value switch
            {
                "yyyy" => local.ToString("yyyy", CultureInfo.InvariantCulture),
                "yy" => local.ToString("yy", CultureInfo.InvariantCulture),
                "MM" => local.ToString("MM", CultureInfo.InvariantCulture),
                "dd" => local.ToString("dd", CultureInfo.InvariantCulture),
                _ => m.Groups[2].Success ? counter.ToString("D" + m.Groups[2].Value, CultureInfo.InvariantCulture) : counter.ToString(CultureInfo.InvariantCulture),
            });
        }
        return name.Length <= MaxNameLength ? name : name[..MaxNameLength];
    }

    /// <summary>
    /// Position of the next trade's name: one after the last trade's, or 0 when there is no previous trade, the rule changed,
    /// or the daily reset is on and the last trade was opened on an earlier day.
    /// </summary>
    public static int NextIndex(TradeNaming n, Trade? last, DateTime nowLocal)
    {
        if (last is null || last.NamingKey != n.Key) return 0;
        if (n.ResetDaily && last.OpenedAtUtc.ToLocalTime().Date != nowLocal.Date) return 0;
        return last.NameIndex + 1;
    }

    /// <summary>The names of the next <paramref name="count"/> trades opened today after <paramref name="last"/> (Settings preview).</summary>
    public static IReadOnlyList<string> Preview(TradeNaming n, Trade? last, DateTime nowLocal, int count = 8)
    {
        var start = NextIndex(n, last, nowLocal);
        return Enumerable.Range(start, count).Select(i => Format(n, i, nowLocal)).ToList();
    }
}
