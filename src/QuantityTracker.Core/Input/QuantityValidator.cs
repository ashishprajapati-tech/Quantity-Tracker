namespace QuantityTracker.Core.Input;

public readonly record struct QuantityValidation(bool IsValid, int Quantity, string? Error)
{
    public static QuantityValidation Ok(int q) => new(true, q, null);
    public static QuantityValidation Fail(string e) => new(false, 0, e);
}

public static class QuantityValidator
{
    public const string EmptyInput = "Empty input";

    public static QuantityValidation Validate(string? text, int maxQuantity, bool allowZero)
    {
        if (string.IsNullOrEmpty(text)) return QuantityValidation.Fail(EmptyInput);
        if (text.Contains('.') || text.Contains(',')) return QuantityValidation.Fail("Decimal values are not allowed");
        if (text[0] == '-') return QuantityValidation.Fail("Negative values are not allowed");
        foreach (var ch in text)
            if (!char.IsAsciiDigit(ch)) return QuantityValidation.Fail("Non-numeric input");

        var trimmed = text.TrimStart('0');
        long value = 0;
        if (trimmed.Length > 0)
        {
            if (trimmed.Length > 10 || !long.TryParse(trimmed, out value) || value > int.MaxValue)
                return QuantityValidation.Fail("Value is too large");
        }

        if (value == 0 && !allowZero) return QuantityValidation.Fail("Zero is not allowed");
        if (value > maxQuantity) return QuantityValidation.Fail($"Exceeds the maximum allowed quantity ({maxQuantity})");
        return QuantityValidation.Ok((int)value);
    }
}
