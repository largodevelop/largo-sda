using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LargoSda.Core;

public sealed record MailMessage(string Subject, string From, DateTimeOffset Received, string Body);

/// <summary>Reads the newest messages through Microsoft Graph (Mail.Read).</summary>
public sealed class GraphMailClient(HttpClient http)
{
    private const string Base = "https://graph.microsoft.com/v1.0/me/mailFolders";

    public async Task<IReadOnlyList<MailMessage>> GetRecentAsync(string accessToken, string folder, CancellationToken ct = default)
    {
        var url = $"{Base}/{folder}/messages?$top=15&$orderby=receivedDateTime desc&$select=subject,from,receivedDateTime,body";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await http.SendAsync(request, ct);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new MicrosoftAuthException("Вход в почту устарел, войдите ещё раз.", "invalid_grant");
        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw new MicrosoftAuthException("У приложения нет права читать почту (Mail.Read).", "forbidden");
        if (!response.IsSuccessStatusCode)
            throw new MicrosoftAuthException($"Почта не отвечает (HTTP {(int)response.StatusCode}).", "http");

        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct)).RootElement;
        var list = new List<MailMessage>();
        if (!root.TryGetProperty("value", out var items)) return list;
        foreach (var item in items.EnumerateArray())
        {
            var from = item.TryGetProperty("from", out var f) && f.ValueKind == JsonValueKind.Object
                       && f.TryGetProperty("emailAddress", out var ea) && ea.TryGetProperty("address", out var a)
                ? a.GetString() ?? "" : "";
            var received = item.TryGetProperty("receivedDateTime", out var rd) && rd.TryGetDateTimeOffset(out var dt) ? dt : default;
            var body = item.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.Object
                       && b.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
            list.Add(new MailMessage(item.TryGetProperty("subject", out var s) ? s.GetString() ?? "" : "", from, received, body));
        }
        return list;
    }
}

/// <summary>Waits for a Steam email with a code: polls Inbox and Junk, only mail from steampowered.com that is new enough.</summary>
public sealed class SteamMailWaiter(GraphMailClient mail, Func<CancellationToken, Task<string>> getAccessToken)
{
    public static readonly string[] Folders = ["inbox", "junkemail"];

    /// <summary>Gets the subject (never the body) of a Steam email that had no code in it.</summary>
    public Action<string>? Log { get; init; }

    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>Codes already handed out for this mailbox (login code must not be reused as the activation code).
    /// The returned code is added here.</summary>
    public ISet<string>? Used { get; init; }

    /// <summary>Null when nothing suitable arrived before the timeout.</summary>
    public async Task<string?> WaitForCodeAsync(SteamMailKind wanted, DateTimeOffset since, CancellationToken ct = default)
    {
        var from = since - TimeSpan.FromSeconds(60);
        var deadline = DateTime.UtcNow + Timeout;
        var logged = new HashSet<string>();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var token = await getAccessToken(ct);
            foreach (var folder in Folders)
            {
                IReadOnlyList<MailMessage> messages;
                try
                {
                    messages = await mail.GetRecentAsync(token, folder, ct);
                }
                catch (MicrosoftAuthException ex) when (ex.Error == "http" && folder != Folders[0])
                {
                    continue; // Junk folder may be unavailable; Inbox is the one that matters
                }

                foreach (var m in messages.Where(m => m.Received >= from && IsFromSteam(m.From)).OrderByDescending(m => m.Received))
                {
                    var found = SteamMailCode.Parse(m.Subject, m.Body);
                    if (found is null)
                    {
                        if (logged.Add(m.Subject + m.Received)) Log?.Invoke($"Письмо Steam без кода: «{m.Subject}»");
                        continue;
                    }
                    if (Used?.Contains(found.Code) == true) continue;
                    if (found.Kind == SteamMailKind.Unknown || found.Kind == wanted)
                    {
                        Used?.Add(found.Code);
                        return found.Code;
                    }
                }
            }

            if (DateTime.UtcNow + Interval > deadline) return null;
            await Task.Delay(Interval, ct);
        }
    }

    public static bool IsFromSteam(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return false;
        var at = address.LastIndexOf('@');
        var domain = (at < 0 ? address : address[(at + 1)..]).Trim().ToLowerInvariant();
        return domain == "steampowered.com" || domain.EndsWith(".steampowered.com");
    }
}
