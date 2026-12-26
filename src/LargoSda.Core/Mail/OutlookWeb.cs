using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LargoSda.Core;

/// <summary>A row of the Outlook message list as the page script sees it.</summary>
public sealed record OutlookItem(string Key, string Label, string View = "");

public abstract record OutlookEvent;

/// <summary>The message list of the Outlook page. <paramref name="HasList"/> is false while the page is not the inbox (sign-in, loading).</summary>
public sealed record OutlookListEvent(bool HasList, IReadOnlyList<OutlookItem> Items, string View = OutlookViews.Inbox, bool HasTabs = false)
    : OutlookEvent;

/// <summary>The opened message: subject and the HTML/text of the reading pane.</summary>
public sealed record OutlookMessageEvent(string Subject, string Body, string? Key = null) : OutlookEvent;

/// <summary>Messages the page script sends with window.chrome.webview.postMessage(JSON).</summary>
public static class OutlookWebProtocol
{
    /// <summary>Null for anything that is not a well-formed message (the page is not ours to trust).</summary>
    public static OutlookEvent? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 2_000_000) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type)) return null;

            switch (type.GetString())
            {
                case "list":
                    var items = new List<OutlookItem>();
                    if (root.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        foreach (var it in arr.EnumerateArray())
                        {
                            var key = it.TryGetProperty("key", out var k) ? k.GetString() : null;
                            var label = it.TryGetProperty("label", out var l) ? l.GetString() : null;
                            if (!string.IsNullOrEmpty(key)) items.Add(new OutlookItem(key, label ?? ""));
                        }
                    var hasList = root.TryGetProperty("hasList", out var h) && h.ValueKind == JsonValueKind.True;
                    var view = root.TryGetProperty("view", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    var hasTabs = root.TryGetProperty("hasTabs", out var ht) && ht.ValueKind == JsonValueKind.True;
                    return new OutlookListEvent(hasList, items, OutlookViews.Normalize(view), hasTabs);

                case "message":
                    var subject = root.TryGetProperty("subject", out var s) ? s.GetString() ?? "" : "";
                    var body = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
                    var msgKey = root.TryGetProperty("key", out var mk) && mk.ValueKind == JsonValueKind.String ? mk.GetString() : null;
                    return new OutlookMessageEvent(subject, body, msgKey);

                default:
                    return null;
            }
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>The places Steam mail can land in Outlook: the "Focused" and "Other" tabs of the inbox, and Junk.</summary>
public static class OutlookViews
{
    public const string Inbox = "inbox";     // inbox without tabs
    public const string Focused = "focused";
    public const string Other = "other";
    public const string Junk = "junk";

    public static string Normalize(string? view) => view is Inbox or Focused or Other or Junk ? view : Inbox;

    /// <summary>Where to look first (and where to go back to after a code is taken).</summary>
    public static string Home(bool hasTabs) => hasTabs ? Focused : Inbox;

    /// <summary>The next place in the round: Focused → Other → Junk → Focused (without tabs: Inbox → Junk → Inbox).</summary>
    public static string Next(string current, bool hasTabs)
    {
        string[] round = hasTabs ? [Focused, Other, Junk] : [Inbox, Junk];
        var at = Array.IndexOf(round, current);
        return round[(at + 1) % round.Length];
    }
}

/// <summary>Reads the received time from a message row label ("… 12:34", "Вчера", "Wed 3:05 PM"); the page language may be ru or en.</summary>
public static class OutlookRowTime
{
    private static readonly Regex Clock = new(@"(?<!\d)(?<h>\d{1,2}):(?<m>\d{2})(?:\s*(?<ap>[AaPp])\.?[Mm]\.?)?(?!\d)", RegexOptions.Compiled);
    private static readonly Regex Yesterday = new(@"\b(yesterday|вчера)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex OlderDay = new(
        @"\b(mon|tue|wed|thu|fri|sat|sun|пн|вт|ср|чт|пт|сб|вс|понедельник|вторник|сред[аы]|четверг|пятниц[аы]|суббот[аы]|воскресенье)\b|\d{1,2}[./]\d{1,2}[./]\d{2,4}|\b(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec|янв|фев|мар|апр|ма[йя]|июн|июл|авг|сен|окт|ноя|дек)[a-zа-я]*\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Local time of the message, minute precision; a day without a clock gives that day at 00:00; null when the label has no time at all.
    /// The last time-like text wins (the time is at the end of the label; the preview text comes before it).
    /// </summary>
    public static DateTime? TryParse(string? label, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;

        Match? clock = null;
        foreach (Match m in Clock.Matches(label))
            if (int.Parse(m.Groups["h"].Value) < 24 && int.Parse(m.Groups["m"].Value) < 60) clock = m;

        // A day word right before the clock ("Wed 12:34", "Вчера 12:34") says the clock is not today's.
        var before = clock is null ? label : label[..clock.Index];
        var near = before.Length > 16 ? before[^16..] : before;
        var day = Yesterday.IsMatch(near) ? now.Date.AddDays(-1) : OlderDay.IsMatch(near) ? now.Date.AddDays(-2) : (DateTime?)null;

        if (clock is not null && day is null)
        {
            var h = int.Parse(clock.Groups["h"].Value);
            var min = int.Parse(clock.Groups["m"].Value);
            var ap = clock.Groups["ap"].Value;
            if (ap.Length > 0)
            {
                if (char.ToLowerInvariant(ap[0]) == 'p' && h < 12) h += 12;
                else if (char.ToLowerInvariant(ap[0]) == 'a' && h == 12) h = 0;
            }
            return now.Date.AddHours(h).AddMinutes(min);
        }
        if (day is not null) return day;

        if (Yesterday.IsMatch(label)) return now.Date.AddDays(-1);
        return OlderDay.IsMatch(label) ? now.Date.AddDays(-2) : null;
    }
}

/// <summary>
/// Keeps track of which messages were already in the mailbox, separately for every place Outlook shows mail
/// (Focused, Other, Junk). The first list seen is the baseline (taken before Steam is asked for a code); later Steam messages
/// that were not there are "fresh". A place that is opened for the first time during a wait has no earlier list, so there
/// a message counts as old when its row shows a time before the wait began, or, when the time cannot be read, when it is not unread.
/// </summary>
public sealed class OutlookInbox
{
    private const int MaxAttempts = 3;

    private static readonly Regex SteamWord = new(@"\bsteam\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Unread = new(@"\bunread\b|непрочитан", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HashSet<string> _known = [];
    private readonly HashSet<string> _viewsSeen = [];
    private readonly List<OutlookItem> _pending = [];
    private readonly Dictionary<string, int> _attempts = [];
    private DateTime? _since;

    public bool HasBaseline { get; private set; }
    public int PendingCount => _pending.Count;

    /// <summary>The place of the oldest message waiting to be opened, or null.</summary>
    public string? PendingView => _pending.Count > 0 ? _pending[0].View : null;

    public static bool IsFromSteam(string? label) =>
        !string.IsNullOrEmpty(label) && (label.Contains("steampowered", StringComparison.OrdinalIgnoreCase) || SteamWord.IsMatch(label));

    public static bool IsUnread(string? label) => !string.IsNullOrEmpty(label) && Unread.IsMatch(label);

    /// <summary>A code is being waited for; <paramref name="requestedAt"/> is local time when it was requested.</summary>
    public void BeginWait(DateTime requestedAt) => _since = requestedAt;

    public void EndWait() => _since = null;

    public void Observe(OutlookListEvent list) => Observe(list, DateTime.Now);

    public void Observe(OutlookListEvent list, DateTime now)
    {
        if (!list.HasList && list.Items.Count == 0) return; // not an inbox page: nothing can be said about it

        var firstOfView = _viewsSeen.Add(list.View);
        var sinceMinute = _since is { } s ? Floor(s - TimeSpan.FromSeconds(60)) : (DateTime?)null;

        foreach (var raw in list.Items)
        {
            var item = raw with { View = list.View };
            var id = Id(item);
            var isNew = _known.Add(id);

            if (!HasBaseline) continue; // the very first list: everything in it is "before"
            if (!isNew || !IsFromSteam(item.Label)) continue;

            if (firstOfView && sinceMinute is { } floor)
            {
                // Nothing to compare with: decide by the row itself.
                var time = OutlookRowTime.TryParse(item.Label, now);
                var fresh = time is { } t ? t >= floor : IsUnread(item.Label);
                if (!fresh) continue;
            }
            else if (firstOfView)
            {
                continue; // opened outside a wait: only remember it
            }
            _pending.Add(item);
        }
        HasBaseline = true;
    }

    /// <summary>The next message to open; with <paramref name="view"/> only one from that place.</summary>
    public OutlookItem? TakeNext(string? view = null)
    {
        var at = _pending.FindIndex(i => view is null || i.View == view);
        if (at < 0) return null;
        var item = _pending[at];
        _pending.RemoveAt(at);
        return item;
    }

    /// <summary>The message did not open or had no usable body: try again a couple of times, then give up.</summary>
    public void Retry(OutlookItem item)
    {
        var id = Id(item);
        _attempts[id] = _attempts.GetValueOrDefault(id) + 1;
        if (_attempts[id] < MaxAttempts) _pending.Add(item);
    }

    private static string Id(OutlookItem item) => item.View + "|" + item.Key;

    private static DateTime Floor(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, t.Kind);
}

/// <summary>Turns an opened Outlook message into a Steam code.</summary>
public static class OutlookCodeReader
{
    public enum Outcome { Code, NoCode, WrongKind, AlreadyUsed }

    /// <summary>
    /// <paramref name="used"/> holds the codes already handed out for this mailbox; a returned code is added to it.
    /// A message of the other kind (login vs authenticator) is skipped; an unrecognised kind is accepted.
    /// </summary>
    public static (Outcome Outcome, string? Code) Read(OutlookMessageEvent message, SteamMailKind wanted, ISet<string> used)
    {
        var found = SteamMailCode.Parse(message.Subject, message.Body);
        if (found is null) return (Outcome.NoCode, null);
        if (found.Kind != SteamMailKind.Unknown && found.Kind != wanted) return (Outcome.WrongKind, null);
        if (!used.Add(found.Code)) return (Outcome.AlreadyUsed, null);
        return (Outcome.Code, found.Code);
    }
}

public static class MailProfile
{
    /// <summary>Short stable folder name for the browser profile of one mailbox.</summary>
    public static string FolderName(string email) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant())))[..12].ToLowerInvariant();
}
