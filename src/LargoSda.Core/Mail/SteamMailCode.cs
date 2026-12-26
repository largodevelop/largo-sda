using System.Net;
using System.Text.RegularExpressions;

namespace LargoSda.Core;

/// <summary>What the Steam email is about.</summary>
public enum SteamMailKind
{
    /// <summary>Could not tell (unknown language / wording).</summary>
    Unknown,
    /// <summary>Steam Guard code for logging in from a new computer.</summary>
    Login,
    /// <summary>Confirmation code for adding the mobile authenticator.</summary>
    Authenticator,
}

public sealed record SteamMailMatch(string Code, SteamMailKind Kind);

/// <summary>
/// Pure parser for Steam emails: finds the 5-character code and tells a login email from an
/// authenticator-setup email. Works on HTML or plain text; the language of the email does not matter.
/// </summary>
public static class SteamMailCode
{
    // Words of the template that look like a code.
    private static readonly HashSet<string> NotCodes = new(StringComparer.Ordinal)
    {
        "STEAM", "VALVE", "GUARD", "LOGIN", "EMAIL", "CODE", "HELLO", "THANK", "TEAM", "SUPPORT",
        "ACCOUNT", "MOBILE", "STORE", "HTTPS", "STYLE", "TITLE", "WIDTH", "ВХОД", "ЛОГИН",
    };

    // Steam's own code alphabet: used to choose between candidates in plain text.
    private const string SteamAlphabet = "23456789BCDFGHJKMNPQRTVWXY";

    private static readonly string[] AuthenticatorWords =
    [
        "authenticator", "authentificator", "autenticador", "authentifikator", "authentificateur",
        "аутентификатор", "аутентификац", "аутентифікатор", "autentykator", "autenticatore", "authenticatie",
        "authentikator", "验证器", "驗證器", "認証", "인증기", "mobile guard", "мобильный guard", "мобильного guard",
    ];

    private static readonly string[] LoginWords =
    [
        "new computer", "new device", "access from", "sign in", "log in", "login", "нового компьютер",
        "новый компьютер", "новое устройств", "нового устройств", "вход", "доступ", "neuen computer", "nouvel ordinateur",
        "nuevo equipo", "nuovo computer", "nowego komputera", "新电脑", "新電腦",
    ];

    // <td ...>ABCDE</td>: the code alone in an element (Steam gives it a big font).
    private static readonly Regex Element = new(
        @"<(?<tag>td|span|div|p|h[1-6]|b|strong|a|font)\b(?<attrs>[^>]*)>\s*(?<code>[A-Z0-9]{5})\s*</\k<tag>>",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex FontSize = new(@"font-size\s*:\s*(?<n>\d+(?:\.\d+)?)\s*(?<u>px|pt)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Token = new(@"(?<![A-Za-z0-9])[A-Z0-9]{5}(?![A-Za-z0-9])", RegexOptions.Compiled);
    private static readonly Regex Tags = new(@"<[^>]+>", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex Hidden = new(@"<(script|style|head)\b.*?</\1>",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

    /// <summary>Null when no code is found.</summary>
    public static SteamMailMatch? Parse(string? subject, string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        var code = FindCode(body);
        return code is null ? null : new SteamMailMatch(code, DetectKind(subject, body));
    }

    public static SteamMailKind DetectKind(string? subject, string? body)
    {
        // The subject is the most reliable; fall back to the body.
        var bySubject = Classify((subject ?? "").ToLowerInvariant());
        return bySubject != SteamMailKind.Unknown ? bySubject : Classify(PlainText(body ?? "").ToLowerInvariant());
    }

    private static SteamMailKind Classify(string lower)
    {
        if (lower.Length == 0) return SteamMailKind.Unknown;
        if (AuthenticatorWords.Any(lower.Contains)) return SteamMailKind.Authenticator;
        if (LoginWords.Any(lower.Contains)) return SteamMailKind.Login;
        return SteamMailKind.Unknown;
    }

    private static string? FindCode(string body)
    {
        var cleaned = Hidden.Replace(body, " ");

        // 1. The code alone in an element; the biggest font wins, otherwise the first.
        string? best = null;
        double bestSize = -1;
        foreach (Match m in Element.Matches(cleaned))
        {
            var code = m.Groups["code"].Value;
            if (NotCodes.Contains(code)) continue;
            var size = SizeOf(m.Groups["attrs"].Value);
            if (size > bestSize)
            {
                best = code;
                bestSize = size;
            }
        }
        if (best is not null) return best;

        // 2. Plain text: a line that is just the code, then any token (Steam's alphabet first).
        var text = PlainText(cleaned);
        foreach (var line in text.Split('\n'))
        {
            var t = line.Trim();
            if (t.Length == 5 && Token.IsMatch(t) && !NotCodes.Contains(t)) return t;
        }

        var tokens = Token.Matches(text).Select(m => m.Value).Where(v => !NotCodes.Contains(v)).ToList();
        return tokens.FirstOrDefault(v => v.All(SteamAlphabet.Contains));
    }

    private static double SizeOf(string attrs)
    {
        var m = FontSize.Match(attrs);
        if (!m.Success) return attrs.Contains("title", StringComparison.OrdinalIgnoreCase) ? 20 : 0;
        var n = double.Parse(m.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture);
        return m.Groups["u"].Value.Equals("pt", StringComparison.OrdinalIgnoreCase) ? n * 1.333 : n;
    }

    private static string PlainText(string body)
    {
        var s = Hidden.Replace(body, " ");
        s = Regex.Replace(s, @"<(br|/p|/div|/tr|/td|/h[1-6])\b[^>]*>", "\n", RegexOptions.IgnoreCase);
        s = Tags.Replace(s, " ");
        return WebUtility.HtmlDecode(s);
    }
}
