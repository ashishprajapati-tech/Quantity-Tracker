namespace QuantityTracker.Contracts;

/// <summary>
/// The desktop app signed the admin in with Google (system browser, PKCE) and sends the ID token Google gave it.
/// To renew, it sends a fresh ID token together with its current session token, so the 12-hour limit carries over.
/// </summary>
public sealed record GoogleSignInRequest(string IdToken, string? PreviousSession);

/// <summary>A short session token for the API and the live hub, renewed every few minutes while the admin stays signed in.</summary>
public sealed record SignInResponse(
    string AccessToken, DateTime ExpiresAtUtc, DateTime SessionStartedAtUtc,
    int UserId, string Email, string Name, string Role, int? RegionId, int? RoomId);
