using LargoSda.Core;
using Xunit;

public class MailHostsTests
{
    [Theory]
    [InlineData("https://outlook.live.com/mail/0/", MailLinkAction.Stay)]
    [InlineData("https://login.live.com/login.srf", MailLinkAction.Stay)]
    [InlineData("https://login.microsoftonline.com/common/oauth2/nativeclient", MailLinkAction.Stay)]
    [InlineData("about:blank", MailLinkAction.Stay)]
    [InlineData("https://store.steampowered.com/account/", MailLinkAction.OpenOutside)]
    [InlineData("https://help.steampowered.com/", MailLinkAction.OpenOutside)]
    [InlineData("https://casino-promo.example/", MailLinkAction.Block)]
    [InlineData("https://live.com.evil.example/", MailLinkAction.Block)]
    [InlineData("https://evillive.com/", MailLinkAction.Block)]
    [InlineData("http://outlook.live.com/", MailLinkAction.Block)]
    [InlineData("javascript:alert(1)", MailLinkAction.Block)]
    [InlineData("", MailLinkAction.Block)]
    public void Decides_what_the_mail_window_opens(string url, MailLinkAction expected) =>
        Assert.Equal(expected, MailHosts.Decide(url));
}
