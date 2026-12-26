namespace LargoSda.Core;

/// <summary>One line of the batch list: login:password[:email:emailPassword].</summary>
public sealed record BatchLine(string Login, string Password, string? Email, string? EmailPassword)
{
    /// <summary>
    /// Null for an empty line. Passwords may contain ':'; the email is the first part (after the password) that looks like an address.
    /// </summary>
    public static BatchLine? Parse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var parts = line.Trim().Split(':');
        if (parts.Length < 2 || parts[0].Trim().Length == 0 || parts[1].Length == 0) return null;

        var emailAt = -1;
        for (var i = 2; i < parts.Length; i++)
            if (LooksLikeEmail(parts[i])) { emailAt = i; break; }

        if (emailAt < 0) return new BatchLine(parts[0].Trim(), string.Join(':', parts[1..]), null, null);

        var emailPassword = emailAt + 1 < parts.Length ? string.Join(':', parts[(emailAt + 1)..]) : null;
        return new BatchLine(parts[0].Trim(), string.Join(':', parts[1..emailAt]), parts[emailAt].Trim(),
            string.IsNullOrEmpty(emailPassword) ? null : emailPassword);
    }

    private static bool LooksLikeEmail(string s)
    {
        s = s.Trim();
        var at = s.IndexOf('@');
        return at > 0 && at < s.Length - 3 && s.IndexOf('.', at) > at + 1 && !s.Contains(' ');
    }
}
