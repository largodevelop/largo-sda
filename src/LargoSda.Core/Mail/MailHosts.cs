namespace LargoSda.Core;

public enum MailLinkAction { Stay, OpenOutside, Block }

/// <summary>
/// What the mail window may open. Only Microsoft sign-in and Outlook pages stay in the window; Steam links open in the
/// default browser; everything else (ads in the free Outlook, casino pop-ups, trackers) is blocked.
/// </summary>
public static class MailHosts
{
    private static readonly string[] Microsoft =
    [
        "live.com", "live.net", "outlook.com", "office.com", "office.net", "office365.com", "microsoft.com",
        "microsoftonline.com", "microsoftonline-p.com", "msauth.net", "msftauth.net", "msocdn.com", "hotmail.com",
    ];

    private static readonly string[] Steam = ["steampowered.com", "steamcommunity.com"];

    public static MailLinkAction Decide(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return MailLinkAction.Block;
        if (url.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return MailLinkAction.Stay;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return MailLinkAction.Block;
        if (uri.Scheme != Uri.UriSchemeHttps) return MailLinkAction.Block;
        var host = uri.Host.ToLowerInvariant();
        if (Matches(host, Microsoft)) return MailLinkAction.Stay;
        if (Matches(host, Steam)) return MailLinkAction.OpenOutside;
        return MailLinkAction.Block;
    }

    private static bool Matches(string host, string[] domains) =>
        domains.Any(d => host == d || host.EndsWith("." + d, StringComparison.Ordinal));
}
