using LargoSda.Core;
using Xunit;

public class ImapHostsTests
{
    [Theory]
    [InlineData("a@mail.ru", "imap.mail.ru")]
    [InlineData("a@inbox.ru", "imap.mail.ru")]
    [InlineData("a@list.ru", "imap.mail.ru")]
    [InlineData("a@bk.ru", "imap.mail.ru")]
    [InlineData("a@internet.ru", "imap.mail.ru")]
    [InlineData("a@rambler.ru", "imap.rambler.ru")]
    [InlineData("a@lenta.ru", "imap.rambler.ru")]
    [InlineData("a@autorambler.ru", "imap.rambler.ru")]
    [InlineData("a@yandex.ru", "imap.yandex.ru")]
    [InlineData("a@ya.ru", "imap.yandex.ru")]
    [InlineData("a@yandex.com", "imap.yandex.ru")]
    [InlineData("a@gmail.com", "imap.gmail.com")]
    [InlineData("a@googlemail.com", "imap.gmail.com")]
    [InlineData("a@gmx.com", "imap.gmx.com")]
    [InlineData("a@gmx.net", "imap.gmx.com")]
    [InlineData("a@gmx.de", "imap.gmx.com")]
    [InlineData("a@yahoo.com", "imap.mail.yahoo.com")]
    [InlineData("a@icloud.com", "imap.mail.me.com")]
    [InlineData("a@me.com", "imap.mail.me.com")]
    [InlineData("  A@Mail.RU ", "imap.mail.ru")]
    public void Resolves_imap_host(string email, string host)
    {
        Assert.True(ImapHosts.TryResolve(email, out var found, out var port));
        Assert.Equal(host, found);
        Assert.Equal(993, port);
    }

    [Theory]
    [InlineData("a@outlook.com")]
    [InlineData("a@hotmail.com")]
    [InlineData("a@live.com")]
    [InlineData("a@unknown-mail.example")]
    [InlineData("not-an-email")]
    [InlineData("")]
    public void Does_not_resolve_microsoft_or_unknown(string email) =>
        Assert.False(ImapHosts.TryResolve(email, out _, out _));

    [Theory]
    [InlineData("a@outlook.com", MailProvider.Microsoft)]
    [InlineData("a@hotmail.com", MailProvider.Microsoft)]
    [InlineData("a@live.ru", MailProvider.Microsoft)]
    [InlineData("a@gmail.com", MailProvider.Imap)]
    [InlineData("a@yandex.ru", MailProvider.Imap)]
    [InlineData("a@unknown-mail.example", MailProvider.Unknown)]
    [InlineData(null, MailProvider.Unknown)]
    public void Picks_provider(string? email, MailProvider expected) =>
        Assert.Equal(expected, ImapHosts.ProviderFor(email));
}
