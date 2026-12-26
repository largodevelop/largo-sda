namespace LargoSda.Core;

/// <summary>Как читать почту аккаунта: через Microsoft (Graph / окно Outlook), через IMAP или никак.</summary>
public enum MailProvider { Microsoft, Imap, Unknown }

/// <summary>Известные IMAP-серверы популярных почтовых сервисов (порт 993, SSL).</summary>
public static class ImapHosts
{
    public const int DefaultPort = 993;

    private static readonly Dictionary<string, string> Hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mail.ru"] = "imap.mail.ru",
        ["inbox.ru"] = "imap.mail.ru",
        ["list.ru"] = "imap.mail.ru",
        ["bk.ru"] = "imap.mail.ru",
        ["internet.ru"] = "imap.mail.ru",
        ["rambler.ru"] = "imap.rambler.ru",
        ["lenta.ru"] = "imap.rambler.ru",
        ["autorambler.ru"] = "imap.rambler.ru",
        ["myrambler.ru"] = "imap.rambler.ru",
        ["ro.ru"] = "imap.rambler.ru",
        ["yandex.ru"] = "imap.yandex.ru",
        ["yandex.com"] = "imap.yandex.ru",
        ["yandex.by"] = "imap.yandex.ru",
        ["yandex.kz"] = "imap.yandex.ru",
        ["yandex.ua"] = "imap.yandex.ru",
        ["ya.ru"] = "imap.yandex.ru",
        ["gmail.com"] = "imap.gmail.com",
        ["googlemail.com"] = "imap.gmail.com",
        ["gmx.com"] = "imap.gmx.com",
        ["gmx.net"] = "imap.gmx.com",
        ["gmx.de"] = "imap.gmx.com",
        ["yahoo.com"] = "imap.mail.yahoo.com",
        ["icloud.com"] = "imap.mail.me.com",
        ["me.com"] = "imap.mail.me.com",
    };

    /// <summary>Домен после «@» в нижнем регистре; null, если адрес не похож на почту.</summary>
    public static string? DomainOf(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        email = email.Trim();
        var at = email.LastIndexOf('@');
        if (at <= 0 || at == email.Length - 1) return null;
        return email[(at + 1)..].ToLowerInvariant();
    }

    /// <summary>IMAP-сервер для этой почты. Почты Microsoft сюда не попадают — их ведёт путь через Outlook.</summary>
    public static bool TryResolve(string? email, out string host, out int port)
    {
        host = "";
        port = DefaultPort;
        if (MicrosoftOAuth.IsMicrosoftMail(email)) return false;
        var domain = DomainOf(email);
        if (domain is null || !Hosts.TryGetValue(domain, out var found)) return false;
        host = found;
        return true;
    }

    public static MailProvider ProviderFor(string? email)
    {
        if (MicrosoftOAuth.IsMicrosoftMail(email)) return MailProvider.Microsoft;
        return TryResolve(email, out _, out _) ? MailProvider.Imap : MailProvider.Unknown;
    }

    /// <summary>Список для подсказки в интерфейсе.</summary>
    public const string SupportedText = "Mail.ru, Rambler, Яндекс, Gmail, GMX, Yahoo, iCloud, Outlook / Hotmail";
}
