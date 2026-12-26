using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LargoSda.Core;

public sealed record MicrosoftTokens(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt);

public sealed record PkcePair(string Verifier, string Challenge);

public sealed class MicrosoftAuthException(string message, string? error = null) : Exception(message)
{
    public string? Error { get; } = error;

    /// <summary>Refresh token is dead (expired, revoked, password changed): sign in again in the window.</summary>
    public bool NeedsSignIn => Error is "invalid_grant" or "interaction_required" or "consent_required" or "login_required";
}

/// <summary>
/// Microsoft identity platform for personal accounts (outlook.com, hotmail.com, live.com, msn.com):
/// OAuth 2.0 authorization code + PKCE, public client (no client secret).
/// </summary>
public sealed class MicrosoftOAuth(HttpClient http, string clientId)
{
    /// <summary>Application (client) ID from Microsoft Entra; empty until the owner registers the app.</summary>
    public const string DefaultClientId = "";

    public const string RedirectUri = "https://login.microsoftonline.com/common/oauth2/nativeclient";
    public const string Scope = "offline_access https://graph.microsoft.com/Mail.Read";

    private const string Authority = "https://login.microsoftonline.com/consumers/oauth2/v2.0";

    public static bool IsConfigured(string? clientId) => !string.IsNullOrWhiteSpace(clientId);

    /// <summary>Outlook / Hotmail family: one Microsoft system.</summary>
    public static bool IsMicrosoftMail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;
        email = email.Trim();
        var at = email.LastIndexOf('@');
        if (at <= 0 || at == email.Length - 1) return false;
        var domain = email[(at + 1)..].ToLowerInvariant();
        return domain is "msn.com" or "passport.com"
            || domain.StartsWith("outlook.") || domain.StartsWith("hotmail.") || domain.StartsWith("live.");
    }

    public static PkcePair CreatePkce()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return new PkcePair(verifier, challenge);
    }

    public static string NewState() => Base64Url(RandomNumberGenerator.GetBytes(16));

    public Uri BuildAuthorizeUrl(string email, string challenge, string state)
    {
        var parts = new (string Key, string Value)[]
        {
            ("client_id", clientId),
            ("response_type", "code"),
            ("redirect_uri", RedirectUri),
            ("response_mode", "query"),
            ("scope", Scope),
            ("login_hint", email),
            ("prompt", "select_account"),
            ("code_challenge", challenge),
            ("code_challenge_method", "S256"),
            ("state", state),
        };
        var query = string.Join("&", parts.Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value)));
        return new Uri($"{Authority}/authorize?{query}");
    }

    public static bool IsRedirect(Uri? uri) =>
        uri is not null && uri.AbsoluteUri.StartsWith(RedirectUri, StringComparison.OrdinalIgnoreCase);

    /// <summary>Takes the code out of the redirect address; throws when the state does not match or Microsoft returned an error.</summary>
    public static string ParseRedirect(Uri uri, string expectedState)
    {
        var query = ParseQuery(uri.Query);
        if (query.TryGetValue("error", out var error))
        {
            query.TryGetValue("error_description", out var description);
            throw new MicrosoftAuthException(
                error == "access_denied" ? "Вход в почту отклонён." : $"Microsoft: {description ?? error}", error);
        }
        if (!query.TryGetValue("state", out var state) || state != expectedState)
            throw new MicrosoftAuthException("Ответ Microsoft не подошёл (state). Попробуйте войти ещё раз.", "bad_state");
        if (!query.TryGetValue("code", out var code) || code.Length == 0)
            throw new MicrosoftAuthException("Microsoft не вернул код входа.", "no_code");
        return code;
    }

    public Task<MicrosoftTokens> ExchangeCodeAsync(string code, string verifier, CancellationToken ct = default) =>
        PostAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = verifier,
        }, null, ct);

    public Task<MicrosoftTokens> RefreshAsync(string refreshToken, CancellationToken ct = default) =>
        PostAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
        }, refreshToken, ct);

    private async Task<MicrosoftTokens> PostAsync(Dictionary<string, string> form, string? oldRefresh, CancellationToken ct)
    {
        form["client_id"] = clientId;
        form["redirect_uri"] = RedirectUri;
        form["scope"] = Scope;

        using var response = await http.PostAsync($"{Authority}/token", new FormUrlEncodedContent(form), ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        JsonElement root;
        try
        {
            root = JsonDocument.Parse(text).RootElement;
        }
        catch (JsonException)
        {
            throw new MicrosoftAuthException($"Microsoft ответил непонятно (HTTP {(int)response.StatusCode}).");
        }

        if (!response.IsSuccessStatusCode)
        {
            var error = root.TryGetProperty("error", out var e) ? e.GetString() : null;
            throw new MicrosoftAuthException(
                error == "invalid_grant" ? "Вход в почту устарел, войдите ещё раз." : $"Microsoft отказал: {error ?? "HTTP " + (int)response.StatusCode}",
                error);
        }

        var access = root.GetProperty("access_token").GetString()!;
        var refresh = root.TryGetProperty("refresh_token", out var r) ? r.GetString() : null;
        var expires = root.TryGetProperty("expires_in", out var x) && x.TryGetInt32(out var sec) ? sec : 3600;
        return new MicrosoftTokens(access, refresh ?? oldRefresh ?? "", DateTimeOffset.UtcNow.AddSeconds(expires - 60));
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>();
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var key = WebUtility.UrlDecode(eq < 0 ? part : part[..eq]);
            result[key] = eq < 0 ? "" : WebUtility.UrlDecode(part[(eq + 1)..]);
        }
        return result;
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
