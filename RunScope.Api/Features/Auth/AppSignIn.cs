using Microsoft.AspNetCore.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace RunScope.Api.Features.Auth;

// Google sign-in from the iOS app. Android gets back into the app with an
// App Link; the iOS equivalent (Universal Links) needs a paid developer
// account, so iOS comes back through the app's URL scheme instead. Any app can
// claim a URL scheme, so like PKCE the app sends the SHA-256 of a secret when
// it starts, and the token it gets back only works alongside that secret.
public static partial class AppSignIn
{
    public const string IosScheme = "net.stablesea.runscope";

    private const string ClientKey    = "app_client";
    private const string ChallengeKey = "app_challenge";

    [GeneratedRegex("^[A-Za-z0-9_-]{43}$")]
    private static partial Regex Base64UrlSha256();

    [GeneratedRegex("^[A-Za-z0-9._~-]{43,128}$")]
    private static partial Regex VerifierShape();

    // Remembers the app and its challenge through the Google round trip.
    public static bool Begin(AuthenticationProperties properties, string client, string? challenge)
    {
        if (client != "ios" || challenge is null || !Base64UrlSha256().IsMatch(challenge))
            return false;
        properties.Items[ClientKey]    = client;
        properties.Items[ChallengeKey] = challenge;
        return true;
    }

    public static string? ChallengeFor(AuthenticationProperties? properties) =>
        properties is not null && properties.Items.TryGetValue(ChallengeKey, out var c) ? c : null;

    public static string CallbackUrl(AuthenticationProperties? properties, string frontendBase, string returnUrl, string token)
    {
        var query = $"returnUrl={Uri.EscapeDataString(returnUrl)}&token={token}";
        return properties is not null && properties.Items.TryGetValue(ClientKey, out var client) && client == "ios"
            ? $"{IosScheme}://auth/callback?{query}"
            : $"{frontendBase}/auth/callback?{query}";
    }

    // Tokens from web and Android sign-ins carry no challenge and need no secret.
    public static bool Verifies(string? challenge, string? verifier)
    {
        if (challenge is null) return true;
        if (verifier is null || !VerifierShape().IsMatch(verifier)) return false;
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        var expected = Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(challenge));
    }
}
