using System.Security.Cryptography;
using System.Text;

namespace QuantityTracker.Server.Security;

/// <summary>
/// Salted PBKDF2-HMAC-SHA256 hashing for PINs and administrator passwords.
/// Stored format: <c>pbkdf2-sha256$&lt;iterations&gt;$&lt;base64 salt&gt;$&lt;base64 hash&gt;</c>. The plaintext is never stored or logged.
/// PINs are short, so the real protection against guessing is the server-side lockout and rate limiting; the hash
/// protects the PINs if the database file is copied.
/// </summary>
public sealed class SecretHasher(int iterations)
{
    private const string Prefix = "pbkdf2-sha256";
    private const int SaltSize = 16;
    private const int HashSize = 32;
    private readonly string _dummy = HashCore("dummy-secret-for-timing", RandomNumberGenerator.GetBytes(SaltSize), iterations);

    public int Iterations { get; } = iterations;

    public string Hash(string secret) => HashCore(secret, RandomNumberGenerator.GetBytes(SaltSize), Iterations);

    private static string HashCore(string secret, byte[] salt, int iterations)
    {
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(secret), salt, iterations, HashAlgorithmName.SHA256, HashSize);
        return $"{Prefix}${iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    /// <summary>Constant-time verification. A null/garbled stored value verifies against a dummy hash (same cost) and fails.</summary>
    public bool Verify(string secret, string? stored)
    {
        if (!TryParse(stored, out var iter, out var salt, out var expected))
        {
            TryParse(_dummy, out iter, out salt, out expected);
            Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(secret), salt, iter, HashAlgorithmName.SHA256, HashSize);
            return false;
        }
        var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(secret), salt, iter, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>Spends the same time as a real verification (unknown user names must not be detectable by timing).</summary>
    public void BurnTime(string secret) => Verify(secret, null);

    private static bool TryParse(string? stored, out int iterations, out byte[] salt, out byte[] hash)
    {
        iterations = 0;
        salt = hash = [];
        var parts = stored?.Split('$');
        if (parts is not { Length: 4 } || parts[0] != Prefix || !int.TryParse(parts[1], out iterations) || iterations < 1) return false;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            hash = Convert.FromBase64String(parts[3]);
            return salt.Length >= 8 && hash.Length >= 16;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

public static class Tokens
{
    /// <summary>256-bit random token, base64url (cookie-safe).</summary>
    public static string New() => Base64Url(RandomNumberGenerator.GetBytes(32));

    /// <summary>SHA-256 hex of a token. Session cookies are looked up by this; the token itself is never stored.</summary>
    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static bool FixedTimeEquals(string? a, string? b)
    {
        if (a is null || b is null) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public static class PinGenerator
{
    /// <summary>Cryptographically random numeric PIN. Trivial patterns (all one digit, ascending/descending runs) are re-drawn.</summary>
    public static string Generate(int length)
    {
        while (true)
        {
            var chars = new char[length];
            for (var i = 0; i < length; i++) chars[i] = (char)('0' + RandomNumberGenerator.GetInt32(10));
            var pin = new string(chars);
            if (!IsTrivial(pin)) return pin;
        }
    }

    public static bool IsTrivial(string pin)
    {
        if (pin.Distinct().Count() == 1) return true;
        bool asc = true, desc = true;
        for (var i = 1; i < pin.Length; i++)
        {
            if (pin[i] - pin[i - 1] != 1) asc = false;
            if (pin[i - 1] - pin[i] != 1) desc = false;
        }
        return asc || desc;
    }
}
