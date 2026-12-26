using System.Net;
using System.Text;
using LargoSda.Core;

namespace LargoSda.Core.Tests;

public class MailTests
{
    // ---- fixtures: shaped like the real Steam HTML emails ----

    private const string LoginEn = """
        <html><head><style>.title-48 { font-size: 48px; }</style></head><body>
        <table><tr><td class="header">Steam</td></tr>
        <tr><td>Dear vx3138187,</td></tr>
        <tr><td>Here is the Steam Guard code you'll need to complete the login:</td></tr>
        <tr><td class="title-48 c-blue1 fw-b a-center" style="font-size: 48px; font-weight: bold;">
            K7XQ2
        </td></tr>
        <tr><td>This email was generated because of a login attempt from a new computer. STEAM Support Team</td></tr>
        </table></body></html>
        """;

    private const string LoginRu = """
        <html><body><table>
        <tr><td>Уважаемый(ая) vx3138187!</td></tr>
        <tr><td>Вот код Steam Guard, необходимый для входа в аккаунт:</td></tr>
        <tr><td style="font-size: 36px; font-weight: bold;">4NRWB</td></tr>
        <tr><td>Это письмо отправлено, так как выполнен вход с нового компьютера.</td></tr>
        </table></body></html>
        """;

    private const string AuthEn = """
        <html><body><table>
        <tr><td>Hello vx3138187,</td></tr>
        <tr><td>Use this code to finish adding the Steam Mobile Authenticator to your account:</td></tr>
        <tr><td style="font-size: 48px; font-weight: bold;">9TGHD</td></tr>
        </table></body></html>
        """;

    private const string AuthRu = """
        <html><body>
        <p>Здравствуйте, vx3138187!</p>
        <p>Введите этот код, чтобы завершить привязку мобильного аутентификатора Steam:</p>
        <p style="font-size: 44px">M2PCV</p>
        </body></html>
        """;

    private const string PlainLogin = "Hello,\r\nHere is your Steam Guard code:\r\n\r\nB6FJQ\r\n\r\nIf you did not request this, ignore it.\r\nThe Steam Team\r\n";

    [Fact]
    public void Parses_login_mail_in_english()
    {
        var m = SteamMailCode.Parse("Your Steam account: Access from new computer", LoginEn)!;
        Assert.Equal("K7XQ2", m.Code);
        Assert.Equal(SteamMailKind.Login, m.Kind);
    }

    [Fact]
    public void Parses_login_mail_in_russian()
    {
        var m = SteamMailCode.Parse("Ваш аккаунт Steam: доступ с нового компьютера", LoginRu)!;
        Assert.Equal("4NRWB", m.Code);
        Assert.Equal(SteamMailKind.Login, m.Kind);
    }

    [Fact]
    public void Parses_authenticator_mail_in_english()
    {
        var m = SteamMailCode.Parse("Steam Mobile Authenticator setup", AuthEn)!;
        Assert.Equal("9TGHD", m.Code);
        Assert.Equal(SteamMailKind.Authenticator, m.Kind);
    }

    [Fact]
    public void Parses_authenticator_mail_in_russian()
    {
        var m = SteamMailCode.Parse("Привязка мобильного аутентификатора Steam", AuthRu)!;
        Assert.Equal("M2PCV", m.Code);
        Assert.Equal(SteamMailKind.Authenticator, m.Kind);
    }

    [Fact]
    public void Kind_comes_from_body_when_subject_is_unknown_language()
    {
        Assert.Equal(SteamMailKind.Authenticator, SteamMailCode.DetectKind("Steam 💬", AuthRu));
        Assert.Equal(SteamMailKind.Unknown, SteamMailCode.DetectKind("Steam", "<td>ABCDE</td>"));
    }

    [Fact]
    public void Falls_back_to_plain_text()
    {
        var m = SteamMailCode.Parse("Steam Guard", PlainLogin)!;
        Assert.Equal("B6FJQ", m.Code);
    }

    [Fact]
    public void Template_words_are_not_codes()
    {
        Assert.Null(SteamMailCode.Parse("Steam", "<html><body><td>STEAM</td><td>VALVE</td><p>Hello from STEAM team</p></body></html>"));
        Assert.Null(SteamMailCode.Parse("Steam", ""));
        Assert.Null(SteamMailCode.Parse("Steam", null));
    }

    [Fact]
    public void Biggest_font_wins()
    {
        var html = "<td style=\"font-size: 12px\">SMALL</td><td style=\"font-size: 40px\">K7XQ2</td>";
        Assert.Equal("K7XQ2", SteamMailCode.Parse("x", html)!.Code);
    }

    // ---- sender / folder logic ----

    [Theory]
    [InlineData("noreply@steampowered.com", true)]
    [InlineData("NoReply@STEAMPOWERED.com", true)]
    [InlineData("mail@store.steampowered.com", true)]
    [InlineData("noreply@steampowered.com.evil.ru", false)]
    [InlineData("noreply@notsteampowered.com", false)]
    [InlineData("", false)]
    public void Sender_filter(string address, bool expected) =>
        Assert.Equal(expected, SteamMailWaiter.IsFromSteam(address));

    [Theory]
    [InlineData("a@outlook.com", true)]
    [InlineData("a@hotmail.com", true)]
    [InlineData("a@Hotmail.co.uk", true)]
    [InlineData("a@live.com", true)]
    [InlineData("a@msn.com", true)]
    [InlineData("a@gmail.com", false)]
    [InlineData("nonsense", false)]
    public void Microsoft_mail_detection(string email, bool expected) =>
        Assert.Equal(expected, MicrosoftOAuth.IsMicrosoftMail(email));

    private sealed class FakeHandler(Func<HttpRequestMessage, (HttpStatusCode, string)> reply) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            var (status, body) = reply(request);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static string Messages(params (string Subject, string From, DateTimeOffset At, string Body)[] items) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            value = items.Select(i => new
            {
                subject = i.Subject,
                from = new { emailAddress = new { address = i.From } },
                receivedDateTime = i.At.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                body = new { contentType = "html", content = i.Body },
            }),
        });

    [Fact]
    public async Task Waiter_takes_new_steam_mail_and_skips_old_and_foreign()
    {
        var now = DateTimeOffset.UtcNow;
        var handler = new FakeHandler(r => (HttpStatusCode.OK, r.RequestUri!.AbsoluteUri.Contains("/inbox/")
            ? Messages(
                ("Access from new computer", "noreply@steampowered.com", now.AddSeconds(5), LoginEn),
                ("Old", "noreply@steampowered.com", now.AddMinutes(-30), LoginRu),
                ("Phish", "noreply@evil.com", now.AddSeconds(6), AuthEn))
            : Messages()));
        var waiter = new SteamMailWaiter(new GraphMailClient(new HttpClient(handler)), _ => Task.FromResult("tok"))
        {
            Interval = TimeSpan.FromMilliseconds(10),
            Timeout = TimeSpan.FromSeconds(2),
        };

        Assert.Equal("K7XQ2", await waiter.WaitForCodeAsync(SteamMailKind.Login, now));
        Assert.Equal("Bearer", handler.Requests[0].Headers.Authorization!.Scheme);
        Assert.Contains("%24top=15", handler.Requests[0].RequestUri!.AbsoluteUri.Replace("$", "%24"));
    }

    [Fact]
    public async Task Waiter_does_not_hand_out_the_same_code_twice()
    {
        var now = DateTimeOffset.UtcNow;
        var handler = new FakeHandler(r => (HttpStatusCode.OK, r.RequestUri!.AbsoluteUri.Contains("/inbox/")
            ? Messages(("Access from new computer", "noreply@steampowered.com", now.AddSeconds(5), LoginEn))
            : Messages()));
        var used = new HashSet<string>();
        SteamMailWaiter Make() => new(new GraphMailClient(new HttpClient(handler)), _ => Task.FromResult("tok"))
        {
            Interval = TimeSpan.FromMilliseconds(10),
            Timeout = TimeSpan.FromMilliseconds(200),
            Used = used,
        };

        Assert.Equal("K7XQ2", await Make().WaitForCodeAsync(SteamMailKind.Login, now));
        Assert.Null(await Make().WaitForCodeAsync(SteamMailKind.Login, now));
    }

    [Fact]
    public async Task Waiter_wants_the_right_kind_and_checks_junk()
    {
        var now = DateTimeOffset.UtcNow;
        var handler = new FakeHandler(r => (HttpStatusCode.OK, r.RequestUri!.AbsoluteUri.Contains("/junkemail/")
            ? Messages(("Steam Mobile Authenticator", "noreply@steampowered.com", now.AddSeconds(3), AuthEn))
            : Messages(("Access from new computer", "noreply@steampowered.com", now.AddSeconds(1), LoginEn))));
        var waiter = new SteamMailWaiter(new GraphMailClient(new HttpClient(handler)), _ => Task.FromResult("tok"))
        {
            Interval = TimeSpan.FromMilliseconds(10),
            Timeout = TimeSpan.FromSeconds(2),
        };

        Assert.Equal("9TGHD", await waiter.WaitForCodeAsync(SteamMailKind.Authenticator, now));
    }

    [Fact]
    public async Task Waiter_returns_null_on_timeout_and_logs_subject_only()
    {
        var now = DateTimeOffset.UtcNow;
        var handler = new FakeHandler(_ => (HttpStatusCode.OK,
            Messages(("Something odd", "noreply@steampowered.com", now.AddSeconds(2), "<p>no code here</p>"))));
        var log = new List<string>();
        var waiter = new SteamMailWaiter(new GraphMailClient(new HttpClient(handler)), _ => Task.FromResult("tok"))
        {
            Interval = TimeSpan.FromMilliseconds(10),
            Timeout = TimeSpan.FromMilliseconds(80),
            Log = log.Add,
        };

        Assert.Null(await waiter.WaitForCodeAsync(SteamMailKind.Login, now));
        Assert.Contains(log, l => l.Contains("Something odd"));
        Assert.DoesNotContain(log, l => l.Contains("no code here"));
    }

    [Fact]
    public async Task Waiter_can_be_cancelled()
    {
        var handler = new FakeHandler(_ => (HttpStatusCode.OK, Messages()));
        var waiter = new SteamMailWaiter(new GraphMailClient(new HttpClient(handler)), _ => Task.FromResult("tok"))
        {
            Interval = TimeSpan.FromMilliseconds(10),
            Timeout = TimeSpan.FromSeconds(30),
        };
        using var cts = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => waiter.WaitForCodeAsync(SteamMailKind.Login, DateTimeOffset.UtcNow, cts.Token));
    }

    [Fact]
    public async Task Graph_401_means_sign_in_again()
    {
        var handler = new FakeHandler(_ => (HttpStatusCode.Unauthorized, "{}"));
        var ex = await Assert.ThrowsAsync<MicrosoftAuthException>(
            () => new GraphMailClient(new HttpClient(handler)).GetRecentAsync("t", "inbox"));
        Assert.True(ex.NeedsSignIn);
    }

    // ---- OAuth ----

    [Fact]
    public void Authorize_url_has_pkce_and_hint()
    {
        var oauth = new MicrosoftOAuth(new HttpClient(), "client-123");
        var pkce = MicrosoftOAuth.CreatePkce();
        var url = oauth.BuildAuthorizeUrl("me@outlook.com", pkce.Challenge, "st8");
        var s = url.AbsoluteUri;

        Assert.StartsWith("https://login.microsoftonline.com/consumers/oauth2/v2.0/authorize?", s);
        Assert.Contains("client_id=client-123", s);
        Assert.Contains("response_type=code", s);
        Assert.Contains("login_hint=me%40outlook.com", s);
        Assert.Contains("prompt=select_account", s);
        Assert.Contains("code_challenge_method=S256", s);
        Assert.Contains("code_challenge=" + pkce.Challenge, s);
        Assert.Contains("state=st8", s);
        Assert.Contains("offline_access", s);
        Assert.Contains("Mail.Read", s);

        // S256: challenge is base64url(sha256(verifier))
        var expected = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(pkce.Verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(expected, pkce.Challenge);
    }

    [Fact]
    public void Redirect_parsing()
    {
        var ok = new Uri(MicrosoftOAuth.RedirectUri + "?code=M.R3_abc%2Fx&state=st8");
        Assert.True(MicrosoftOAuth.IsRedirect(ok));
        Assert.Equal("M.R3_abc/x", MicrosoftOAuth.ParseRedirect(ok, "st8"));

        Assert.False(MicrosoftOAuth.IsRedirect(new Uri("https://login.live.com/login.srf")));
        Assert.Throws<MicrosoftAuthException>(() => MicrosoftOAuth.ParseRedirect(ok, "other"));
        Assert.Throws<MicrosoftAuthException>(() =>
            MicrosoftOAuth.ParseRedirect(new Uri(MicrosoftOAuth.RedirectUri + "?error=access_denied&state=st8"), "st8"));
    }

    [Fact]
    public async Task Token_exchange_and_refresh()
    {
        var handler = new FakeHandler(r => (HttpStatusCode.OK,
            """{"access_token":"AT","refresh_token":"RT2","expires_in":3600}"""));
        var oauth = new MicrosoftOAuth(new HttpClient(handler), "client-123");

        var tokens = await oauth.ExchangeCodeAsync("the-code", "the-verifier");
        Assert.Equal("AT", tokens.AccessToken);
        Assert.Equal("RT2", tokens.RefreshToken);
        Assert.Contains("grant_type=authorization_code", handler.Bodies[0]);
        Assert.Contains("code_verifier=the-verifier", handler.Bodies[0]);
        Assert.DoesNotContain("client_secret", handler.Bodies[0]);

        await oauth.RefreshAsync("RT1");
        Assert.Contains("grant_type=refresh_token", handler.Bodies[1]);
        Assert.Contains("refresh_token=RT1", handler.Bodies[1]);
    }

    [Fact]
    public async Task Invalid_grant_needs_sign_in()
    {
        var handler = new FakeHandler(_ => (HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"expired"}"""));
        var ex = await Assert.ThrowsAsync<MicrosoftAuthException>(
            () => new MicrosoftOAuth(new HttpClient(handler), "c").RefreshAsync("old"));
        Assert.True(ex.NeedsSignIn);
    }

    [Theory]
    [InlineData("vx:pass", "vx", "pass", null, null)]
    [InlineData("vx:pass:me@outlook.com:mpass", "vx", "pass", "me@outlook.com", "mpass")]
    [InlineData("vx:pass:me@hotmail.com", "vx", "pass", "me@hotmail.com", null)]
    [InlineData("vx:pa:ss:me@live.com:m:p", "vx", "pa:ss", "me@live.com", "m:p")]
    [InlineData("vx:pa:ss", "vx", "pa:ss", null, null)]
    public void Batch_line_parsing(string line, string login, string pass, string? mail, string? mailPass)
    {
        var b = BatchLine.Parse(line)!;
        Assert.Equal((login, pass, mail, mailPass), (b.Login, b.Password, b.Email, b.EmailPassword));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("justlogin")]
    public void Batch_line_invalid_or_empty(string line) => Assert.Null(BatchLine.Parse(line));

    // ---- Outlook web path ----

    [Fact]
    public void Web_event_list_and_message_parse()
    {
        var list = OutlookWebProtocol.Parse("""{"type":"list","hasList":true,"items":[{"key":"a","label":"Steam Support Код"},{"key":"","label":"x"},{"key":"b"}]}""");
        var l = Assert.IsType<OutlookListEvent>(list);
        Assert.True(l.HasList);
        Assert.Equal(["a", "b"], l.Items.Select(i => i.Key));

        var msg = Assert.IsType<OutlookMessageEvent>(OutlookWebProtocol.Parse("""{"type":"message","subject":"S","body":"<td>K7XQ2</td>"}"""));
        Assert.Equal("S", msg.Subject);
        Assert.Equal("<td>K7XQ2</td>", msg.Body);

        Assert.Null(OutlookWebProtocol.Parse("not json"));
        Assert.Null(OutlookWebProtocol.Parse("""{"type":"other"}"""));
        Assert.Null(OutlookWebProtocol.Parse("[1]"));
        Assert.Null(OutlookWebProtocol.Parse(null));
    }

    private static OutlookListEvent L(bool has, params (string Key, string Label)[] items) =>
        new(has, items.Select(i => new OutlookItem(i.Key, i.Label)).ToList());

    [Fact]
    public void Inbox_first_list_is_baseline_and_only_new_steam_mail_is_fresh()
    {
        var inbox = new OutlookInbox();
        inbox.Observe(L(false)); // sign-in page: ignored
        Assert.False(inbox.HasBaseline);

        inbox.Observe(L(true, ("old", "Steam Support: Access from new computer")));
        Assert.True(inbox.HasBaseline);
        Assert.Equal(0, inbox.PendingCount);

        inbox.Observe(L(true, ("old", "Steam Support: Access from new computer"), ("friend", "Anna: lunch?"),
            ("new", "Steam Support Ваш код Steam Guard")));
        Assert.Equal("new", inbox.TakeNext()!.Key);
        Assert.Null(inbox.TakeNext());

        inbox.Observe(L(true, ("new", "Steam Support Ваш код Steam Guard"))); // not queued twice
        Assert.Equal(0, inbox.PendingCount);
    }

    [Fact]
    public void Inbox_empty_list_page_still_makes_a_baseline_and_retries_are_limited()
    {
        var inbox = new OutlookInbox();
        inbox.Observe(L(true));
        Assert.True(inbox.HasBaseline);

        inbox.Observe(L(true, ("m", "noreply@steampowered.com")));
        inbox.Retry(inbox.TakeNext()!);
        inbox.Retry(inbox.TakeNext()!);
        inbox.Retry(inbox.TakeNext()!);
        Assert.Null(inbox.TakeNext());
    }

    [Theory]
    [InlineData("Steam Support Your Steam account", true)]
    [InlineData("noreply@steampowered.com", true)]
    [InlineData("Steampunk Weekly newsletter", false)]
    [InlineData("Anna: lunch?", false)]
    public void Steam_sender_detection(string label, bool expected) => Assert.Equal(expected, OutlookInbox.IsFromSteam(label));

    [Fact]
    public void Reader_returns_code_once_and_checks_kind()
    {
        var used = new HashSet<string>();
        var login = new OutlookMessageEvent("Access from new computer", LoginEn);

        var first = OutlookCodeReader.Read(login, SteamMailKind.Login, used);
        Assert.Equal((OutlookCodeReader.Outcome.Code, "K7XQ2"), first);
        Assert.Equal(OutlookCodeReader.Outcome.AlreadyUsed, OutlookCodeReader.Read(login, SteamMailKind.Login, used).Outcome);

        var auth = new OutlookMessageEvent("Steam Mobile Authenticator setup", AuthEn);
        Assert.Equal(OutlookCodeReader.Outcome.WrongKind, OutlookCodeReader.Read(auth, SteamMailKind.Login, new HashSet<string>()).Outcome);
        Assert.Equal("9TGHD", OutlookCodeReader.Read(auth, SteamMailKind.Authenticator, used).Code);

        Assert.Equal(OutlookCodeReader.Outcome.NoCode,
            OutlookCodeReader.Read(new OutlookMessageEvent("Hi", "<p>nothing</p>"), SteamMailKind.Login, used).Outcome);
    }

    [Fact]
    public void Profile_folder_is_short_stable_and_case_insensitive()
    {
        var a = MailProfile.FolderName("Me@Outlook.com ");
        Assert.Equal(12, a.Length);
        Assert.Equal(a, MailProfile.FolderName("me@outlook.com"));
        Assert.NotEqual(a, MailProfile.FolderName("other@outlook.com"));
    }
}
