using System.Net;
using LargoSda.Core;

namespace LargoSda.Core.Tests;

public class RecoveryTests
{
    private sealed class Handler(Func<HttpRequestMessage, string, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string Body { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            Body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            return reply(request, Body);
        }
    }

    private static HttpResponseMessage Proto(ProtoWriter body, int eResult = 1)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body.ToArray()) };
        response.Headers.Add("x-eresult", eResult.ToString());
        return response;
    }

    private static ProtoMessage DecodeInput(string formBody)
    {
        var pair = formBody.Split('&').First(p => p.StartsWith("input_protobuf_encoded="));
        var value = Uri.UnescapeDataString(pair["input_protobuf_encoded=".Length..]);
        return ProtoMessage.Parse(Convert.FromBase64String(value));
    }

    [Fact]
    public async Task Remove_sends_code_reason_and_scheme_to_the_right_address()
    {
        var handler = new Handler((_, _) => Proto(new ProtoWriter().Bool(1, true)));
        var result = await new AuthenticatorRemover(new HttpClient(handler)).RemoveAsync(" R76930 ", "tok/en");

        Assert.True(result.Success);
        Assert.Equal(HttpMethod.Post, handler.Request!.Method);
        Assert.Equal("https://api.steampowered.com/ITwoFactorService/RemoveAuthenticator/v1/?access_token=tok%2Fen",
            handler.Request.RequestUri!.AbsoluteUri);

        var input = DecodeInput(handler.Body);
        Assert.Equal("R76930", input.String(2));
        Assert.Equal(1UL, input.UInt64(5));
        Assert.Equal(1UL, input.UInt64(6));
    }

    [Fact]
    public async Task Remove_refusal_reports_attempts_left()
    {
        var handler = new Handler((_, _) => Proto(new ProtoWriter().Bool(1, false).Int32(5, 4)));
        var result = await new AuthenticatorRemover(new HttpClient(handler)).RemoveAsync("R1", "t");

        Assert.False(result.Success);
        Assert.Equal(4, result.AttemptsRemaining);
        Assert.Contains("4", AuthenticatorRemover.Describe(result));
    }

    [Fact]
    public async Task Remove_without_code_does_not_call_steam()
    {
        var handler = new Handler((_, _) => Proto(new ProtoWriter().Bool(1, true)));
        await Assert.ThrowsAsync<SteamApiException>(() => new AuthenticatorRemover(new HttpClient(handler)).RemoveAsync("  ", "t"));
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task Remove_http_error_becomes_steam_exception()
    {
        var handler = new Handler((_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        await Assert.ThrowsAsync<SteamApiException>(() => new AuthenticatorRemover(new HttpClient(handler)).RemoveAsync("R1", "t"));
    }

    [Fact]
    public async Task Service_without_session_asks_to_sign_in_again()
    {
        var handler = new Handler((_, _) => Proto(new ProtoWriter().Bool(1, true)));
        var service = new SteamAccountService(new HttpClient(handler), new SteamTime());
        var account = new MaFile { AccountName = "x", RevocationCode = "R1" };
        await Assert.ThrowsAsync<SessionExpiredException>(() => service.RemoveAuthenticatorAsync(account));
        Assert.Null(handler.Request);
    }

    [Fact]
    public void Archive_moves_the_file_next_to_the_maFiles_folder_and_never_overwrites()
    {
        var root = Path.Combine(Path.GetTempPath(), "sda-unlink-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "maFiles");
        Directory.CreateDirectory(folder);
        try
        {
            var file = Path.Combine(folder, "acc.maFile");
            File.WriteAllText(file, "one");
            var moved = UnlinkedFiles.Archive(file, folder);

            Assert.False(File.Exists(file));
            Assert.Equal(Path.Combine(root, "maFiles-отвязанные", "acc.maFile"), moved);
            Assert.Equal("one", File.ReadAllText(moved));

            File.WriteAllText(file, "two");
            var second = UnlinkedFiles.Archive(file, folder);
            Assert.NotEqual(moved, second);
            Assert.Equal("one", File.ReadAllText(moved));
            Assert.Equal("two", File.ReadAllText(second));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ---- Outlook views (Focused / Other / Junk) ----

    private static readonly DateTime Now = new(2026, 11, 15, 14, 30, 0);

    [Theory]
    [InlineData("Steam Support Ваш код 12:34", 12, 34, 0)]
    [InlineData("Steam Support Your code 3:05 PM", 15, 5, 0)]
    [InlineData("Steam Support Your code 12:05 AM", 0, 5, 0)]
    [InlineData("Steam Support Код Вчера", 0, 0, -1)]
    [InlineData("Steam Support Code Yesterday 12:34", 0, 0, -1)]
    [InlineData("Steam Support Code Wed 12:34", 0, 0, -2)]
    [InlineData("Steam Support Code 11.11.2026", 0, 0, -2)]
    public void Row_time_is_read_from_the_label(string label, int h, int m, int dayShift)
    {
        var t = OutlookRowTime.TryParse(label, Now)!.Value;
        Assert.Equal(Now.Date.AddDays(dayShift).AddHours(h).AddMinutes(m), t);
    }

    [Fact]
    public void Row_time_unknown_when_there_is_none()
    {
        Assert.Null(OutlookRowTime.TryParse("Steam Support: Your account", Now));
        Assert.Null(OutlookRowTime.TryParse("", Now));
    }

    [Fact]
    public void View_round_follows_tabs_then_junk()
    {
        Assert.Equal("other", OutlookViews.Next("focused", true));
        Assert.Equal("junk", OutlookViews.Next("other", true));
        Assert.Equal("focused", OutlookViews.Next("junk", true));
        Assert.Equal("junk", OutlookViews.Next("inbox", false));
        Assert.Equal("inbox", OutlookViews.Next("junk", false));
        Assert.Equal("focused", OutlookViews.Home(true));
        Assert.Equal("inbox", OutlookViews.Home(false));
    }

    private static OutlookListEvent L(string view, params (string Key, string Label)[] rows) =>
        new(true, rows.Select(r => new OutlookItem(r.Key, r.Label)).ToList(), view, true);

    [Fact]
    public void Mail_first_seen_in_another_tab_is_fresh_by_time_not_old_because_the_tab_was_unopened()
    {
        var inbox = new OutlookInbox();
        inbox.Observe(L("focused", ("f-old", "Steam Support Access 09:10")), Now); // baseline before the request
        inbox.BeginWait(Now.AddSeconds(-20));                                       // code requested at 14:30

        // The mail landed in "Other". Time 14:30 is not older than the request, the 09:10 one is.
        inbox.Observe(L("other", ("o-old", "Steam Support Old code 09:11"), ("o-new", "Steam Support Your code 14:30"),
            ("o-friend", "Anna Lunch 14:30")), Now);

        Assert.Equal("other", inbox.PendingView);
        Assert.Equal("o-new", inbox.TakeNext("other")!.Key);
        Assert.Null(inbox.TakeNext());
    }

    [Fact]
    public void Unopened_view_without_readable_time_falls_back_to_unread()
    {
        var inbox = new OutlookInbox();
        inbox.Observe(L("focused", ("a", "Anna hi")), Now);
        inbox.BeginWait(Now);

        inbox.Observe(L("junk", ("j1", "Steam Support Access from new computer"), ("j2", "Unread Steam Support Your Steam code")), Now);
        Assert.Equal("j2", inbox.TakeNext()!.Key);
        Assert.Null(inbox.TakeNext());
    }

    [Fact]
    public void Same_key_in_two_views_is_two_messages_and_an_observed_view_uses_the_plain_rule()
    {
        var inbox = new OutlookInbox();
        inbox.Observe(L("focused", ("k", "Steam Support old 08:00")), Now);
        inbox.BeginWait(Now);
        inbox.Observe(L("other", ("k", "Steam Support old 08:00")), Now); // old by time in the other view
        Assert.Equal(0, inbox.PendingCount);

        inbox.Observe(L("other", ("k", "Steam Support old 08:00"), ("n", "Steam Support new 14:31")), Now); // second look: any new key
        Assert.Equal("n", inbox.TakeNext("other")!.Key);

        inbox.Observe(L("focused", ("k", "Steam Support old 08:00"), ("n", "Steam Support new 14:31")), Now);
        Assert.Equal("focused", inbox.PendingView); // "n" is new for this view
    }

    [Fact]
    public void Views_opened_outside_a_wait_are_only_remembered()
    {
        var inbox = new OutlookInbox();
        inbox.Observe(L("focused", ("a", "x")), Now);
        inbox.Observe(L("other", ("s", "Unread Steam Support Code")), Now);
        Assert.Equal(0, inbox.PendingCount);
    }
}
