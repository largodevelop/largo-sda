using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LargoSda.App;

/// <summary>Plain app log next to the settings file (never contains passwords, codes or mail bodies).</summary>
public static class AppLog
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                var path = Path.Combine(AppSettings.DataDir, "LargoSDA.log");
                if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024)
                    File.Move(path, path + ".old", overwrite: true);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // logging must never break the app
        }
    }
}

/// <summary>
/// Mailbox data for accounts: mail password, Microsoft refresh token, and which mailbox belongs to which Steam login.
/// One DPAPI-encrypted file (current Windows user) next to the settings file — not in the maFiles folder.
/// </summary>
public sealed class MailStore
{
    public const string FileName = "LargoSDA.mail.dpapi";

    private static readonly byte[] Entropy = "LargoSDA.mail.v1"u8.ToArray();
    private static readonly object Gate = new();
    private static MailStore? _shared;

    /// <summary>One instance for the whole app, so the account list and the link window see the same data.</summary>
    public static MailStore Shared => _shared ??= Load();

    private sealed class Box
    {
        public Dictionary<string, MailEntry> Mails { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Accounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class MailEntry
    {
        public string? Password { get; set; }
        public string? RefreshToken { get; set; }
    }

    private static string PathOnDisk => Path.Combine(AppSettings.DataDir, FileName);

    private Box _box = new();

    private static MailStore Load()
    {
        var store = new MailStore();
        if (!OperatingSystem.IsWindows()) return store;
        try
        {
            if (File.Exists(PathOnDisk))
            {
                var blob = Convert.FromBase64String(File.ReadAllText(PathOnDisk).Trim());
                var json = Encoding.UTF8.GetString(ProtectedData.Unprotect(blob, Entropy, DataProtectionScope.CurrentUser));
                var box = JsonSerializer.Deserialize<Box>(json);
                if (box is not null)
                    store._box = new Box
                    {
                        Mails = new(box.Mails, StringComparer.OrdinalIgnoreCase),
                        Accounts = new(box.Accounts, StringComparer.OrdinalIgnoreCase),
                    };
            }
        }
        catch
        {
            // another Windows user / broken file: start empty
        }
        return store;
    }

    public string? GetPassword(string email) { lock (Gate) return _box.Mails.GetValueOrDefault(email.Trim())?.Password; }

    public string? GetRefreshToken(string email) { lock (Gate) return _box.Mails.GetValueOrDefault(email.Trim())?.RefreshToken; }

    public string? MailOf(string steamLogin) { lock (Gate) return _box.Accounts.GetValueOrDefault(steamLogin); }

    public void SetPassword(string email, string? password) =>
        Update(b => Entry(b, email).Password = string.IsNullOrEmpty(password) ? null : password);

    public void SetRefreshToken(string email, string? token) =>
        Update(b => Entry(b, email).RefreshToken = string.IsNullOrEmpty(token) ? null : token);

    /// <summary>Remembers the mailbox (and its password, when given) for a Steam login.</summary>
    public void LinkAccount(string steamLogin, string email, string? mailPassword) =>
        Update(b =>
        {
            b.Accounts[steamLogin] = email.Trim();
            if (!string.IsNullOrEmpty(mailPassword)) Entry(b, email).Password = mailPassword;
        });

    private static MailEntry Entry(Box box, string email)
    {
        email = email.Trim();
        if (!box.Mails.TryGetValue(email, out var entry)) box.Mails[email] = entry = new MailEntry();
        return entry;
    }

    private void Update(Action<Box> change)
    {
        lock (Gate)
        {
            change(_box);
            if (!OperatingSystem.IsWindows()) return;
            var json = JsonSerializer.Serialize(_box);
            var blob = ProtectedData.Protect(Encoding.UTF8.GetBytes(json), Entropy, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(Path.GetDirectoryName(PathOnDisk)!);
            var temp = PathOnDisk + ".tmp";
            File.WriteAllText(temp, Convert.ToBase64String(blob));
            File.Move(temp, PathOnDisk, overwrite: true);
        }
    }
}
