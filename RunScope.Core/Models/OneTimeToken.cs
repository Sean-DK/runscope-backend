namespace RunScope.Core.Models;

public class OneTimeToken
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public string Token { get; set; } = string.Empty;

    public DateTime ExpiresAt { get; set; }

    public bool Used { get; set; }

    // For sign-ins handed back to the iOS app through its URL scheme: the
    // SHA-256 of a secret only the app holds, which the exchange must show.
    // Any app can claim a URL scheme, so the token alone isn't enough there.
    public string? CodeChallenge { get; set; }

    public User User { get; set; } = null!;
}