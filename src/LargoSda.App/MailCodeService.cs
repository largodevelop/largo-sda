using LargoSda.Core;

namespace LargoSda.App;

/// <summary>
/// Connects a mailbox and fetches Steam codes from it: Microsoft (sign-in window + Graph, or the Outlook window)
/// or any other popular mail service through IMAP.
/// </summary>
public sealed class MailCodeService(HttpClient http, AppSettings settings, MailStore store)
{
    private readonly Dictionary<string, MicrosoftTokens> _access = new(StringComparer.OrdinalIgnoreCase);

    public string ClientId =>
        !string.IsNullOrWhiteSpace(settings.MicrosoftClientId) ? settings.MicrosoftClientId.Trim() : MicrosoftOAuth.DefaultClientId;

    /// <summary>The official way: Microsoft sign-in window + Graph. Used when a client_id is set; it is the main path then.</summary>
    public bool UseOAuth => OperatingSystem.IsWindows() && MicrosoftOAuth.IsConfigured(ClientId);

    /// <summary>Mail can be read on this PC: through OAuth when a client_id is set, otherwise through the Outlook window.</summary>
    public bool Available => OperatingSystem.IsWindows();

    /// <summary>Mail of this address can be read here: IMAP works everywhere, Microsoft only on Windows.</summary>
    public bool AvailableFor(string? email) => ImapHosts.ProviderFor(email) switch
    {
        MailProvider.Imap => true,
        MailProvider.Microsoft => Available,
        _ => false,
    };

    public const string UnknownMailText =
        "Не знаю IMAP-сервер этой почты. Поддерживаются: " + ImapHosts.SupportedText + ". Коды введёте вручную.";

    public const string UnavailableText =
        "Чтение почты пока не настроено в этой сборке (нет client_id приложения Microsoft). Коды вводятся вручную.";

    /// <summary>Makes sure there is a live Microsoft login for this mailbox; opens the sign-in window when there is not.</summary>
    public async Task EnsureSignedInAsync(string email, string? mailPassword, CancellationToken ct)
    {
        email = email.Trim();
        if (!string.IsNullOrEmpty(mailPassword)) store.SetPassword(email, mailPassword);

        switch (ImapHosts.ProviderFor(email))
        {
            case MailProvider.Imap:
                await EnsureImapAsync(email, ct);
                return;
            case MailProvider.Unknown:
                throw new ImapMailException(UnknownMailText);
        }

        if (!UseOAuth)
        {
            await EnsureWebAsync(email, ct);
            return;
        }

        if (await TryRefreshAsync(email, ct) is not null) return;

        var oauth = new MicrosoftOAuth(http, ClientId);
        var pkce = MicrosoftOAuth.CreatePkce();
        var state = MicrosoftOAuth.NewState();
        var url = oauth.BuildAuthorizeUrl(email, pkce.Challenge, state);

        var redirect = await OutlookSignIn.RunAsync(url, email, store.GetPassword(email), ct);
        if (redirect is null) throw new MicrosoftAuthException("Окно входа в почту закрыто.", "cancelled");

        var code = MicrosoftOAuth.ParseRedirect(redirect, state);
        var tokens = await oauth.ExchangeCodeAsync(code, pkce.Verifier, ct);
        Remember(email, tokens);
        AppLog.Write($"Почта {email}: вход выполнен");
    }

    /// <summary>Waits for a Steam code in the mailbox; null when it did not arrive in time.</summary>
    public Task<string?> WaitForCodeAsync(string email, SteamMailKind kind, DateTimeOffset since, CancellationToken ct)
    {
        email = email.Trim();

        switch (ImapHosts.ProviderFor(email))
        {
            case MailProvider.Imap:
                return WaitImapAsync(email, kind, since, ct);
            case MailProvider.Unknown:
                throw new ImapMailException(UnknownMailText);
        }

        if (!UseOAuth) return WaitWebAsync(email, kind, since, ct);

        var waiter = new SteamMailWaiter(new GraphMailClient(http), token => AccessTokenAsync(email, token))
        {
            Log = text => AppLog.Write($"Почта {email}: {text}"),
            Used = UsedCodes(email),
        };
        return waiter.WaitForCodeAsync(kind, since, ct);
    }

    // ---------- IMAP (Mail.ru, Rambler, Yandex, Gmail, GMX, Yahoo, iCloud) ----------

    /// <summary>Checks the login and password by really connecting to the IMAP server.</summary>
    private async Task EnsureImapAsync(string email, CancellationToken ct)
    {
        ImapHosts.TryResolve(email, out var host, out var port);
        var password = store.GetPassword(email);
        if (string.IsNullOrEmpty(password))
            throw new ImapMailException("Не указан пароль почты. " + ImapErrors.AppPasswordHint);

        await ImapConnection.VerifyAsync(host, port, email, password, ct);
        AppLog.Write($"Почта {email}: вход по IMAP выполнен ({host})");
    }

    private Task<string?> WaitImapAsync(string email, SteamMailKind kind, DateTimeOffset since, CancellationToken ct)
    {
        ImapHosts.TryResolve(email, out var host, out var port);
        var password = store.GetPassword(email);
        if (string.IsNullOrEmpty(password))
            throw new ImapMailException("Не указан пароль почты. " + ImapErrors.AppPasswordHint);

        var waiter = new ImapSteamMailWaiter(host, port, email, password)
        {
            Log = text => AppLog.Write($"Почта {email}: {text}"),
            Used = UsedCodes(email),
        };
        return waiter.WaitForCodeAsync(kind, since, ct);
    }

    // ---------- Outlook on the web (no client_id needed) ----------

    private static readonly TimeSpan WebSignInTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan WebWaitTimeout = TimeSpan.FromMinutes(3);

    /// <summary>Opens the mail window and waits until the inbox is visible (the person passes any checks there).</summary>
    private async Task EnsureWebAsync(string email, CancellationToken ct)
    {
        var window = await OutlookMailWindow.OpenAsync(email, store.GetPassword(email));
        await window.SignedIn.WaitAsync(WebSignInTimeout, ct);
    }

    /// <summary>
    /// Reads the code from the open mail window. A window the person closed is opened again (up to twice) while a code is needed.
    /// </summary>
    private async Task<string?> WaitWebAsync(string email, SteamMailKind kind, DateTimeOffset since, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + WebWaitTimeout;
        for (var opens = 0; opens < 3; opens++)
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return null;

            try
            {
                var window = await OutlookMailWindow.OpenAsync(email, store.GetPassword(email));
                await window.SignedIn.WaitAsync(WebSignInTimeout, ct);
                var result = await window.WaitForCodeAsync(kind, UsedCodes(email), since, deadline - DateTime.UtcNow, ct);
                if (result.Code is not null)
                {
                    // Код привязки — последний код из почты для этого аккаунта: окно почты больше не нужно.
                    if (kind == SteamMailKind.Authenticator) OutlookMailWindow.CloseAllExcept(null);
                    return result.Code;
                }
                if (!result.Closed) return null;
                AppLog.Write($"Почта {email}: окно закрыто, пока нужен код — открываю снова");
            }
            catch (MicrosoftAuthException ex) when (ex.Error == "cancelled")
            {
                // closed before sign-in finished: try to open again
            }
        }
        return null;
    }

    public void CloseOtherWindows(string? email) => OutlookMailWindow.CloseAllExcept(email);

    /// <summary>"Открыть почту" in the account menu.</summary>
    public Task OpenWindowAsync(string email) => OutlookMailWindow.OpenAsync(email, store.GetPassword(email));

    /// <summary>"Выйти из почты": closes the window and deletes the browser profile of this mailbox.</summary>
    public async Task SignOutAsync(string email)
    {
        await OutlookMailWindow.SignOutAsync(email);
        store.SetRefreshToken(email, null);
        _access.Remove(email);
    }

    private readonly Dictionary<string, HashSet<string>> _usedCodes = new(StringComparer.OrdinalIgnoreCase);

    private HashSet<string> UsedCodes(string email)
    {
        lock (_usedCodes)
        {
            if (!_usedCodes.TryGetValue(email, out var set)) _usedCodes[email] = set = new HashSet<string>(StringComparer.Ordinal);
            return set;
        }
    }

    private async Task<string> AccessTokenAsync(string email, CancellationToken ct)
    {
        if (_access.TryGetValue(email, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow) return cached.AccessToken;
        var tokens = await TryRefreshAsync(email, ct)
                     ?? throw new MicrosoftAuthException("Вход в почту устарел, войдите ещё раз.", "invalid_grant");
        return tokens.AccessToken;
    }

    /// <summary>Null when there is no saved login or Microsoft says it is dead; other failures (network) are thrown.</summary>
    private async Task<MicrosoftTokens?> TryRefreshAsync(string email, CancellationToken ct)
    {
        var refresh = store.GetRefreshToken(email);
        if (string.IsNullOrEmpty(refresh)) return null;
        try
        {
            var tokens = await new MicrosoftOAuth(http, ClientId).RefreshAsync(refresh, ct);
            Remember(email, tokens);
            return tokens;
        }
        catch (MicrosoftAuthException ex) when (ex.NeedsSignIn)
        {
            store.SetRefreshToken(email, null);
            _access.Remove(email);
            return null;
        }
    }

    private void Remember(string email, MicrosoftTokens tokens)
    {
        _access[email] = tokens;
        if (!string.IsNullOrEmpty(tokens.RefreshToken)) store.SetRefreshToken(email, tokens.RefreshToken);
    }
}
