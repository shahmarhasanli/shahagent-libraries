using Xunit;

namespace ShahAgent.Agents.Tests;

public sealed class AiReplyLinkGuardTests
{
    private static readonly IReadOnlySet<string> Trusted = new HashSet<string> { "acme.az" };

    [Fact]
    public void SubdomainOfATrustedHost_IsTrusted()
        => Assert.Empty(AiReplyLinkGuard.FindUntrustedHosts("Book at https://booking.acme.az/x or www.acme.az", Trusted));

    [Fact]
    public void LookalikeHost_IsNotTrusted()
        => Assert.Equal(["acme.az.evil.example", "evilacme.az"],
            AiReplyLinkGuard.FindUntrustedHosts("See https://acme.az.evil.example/pay and evilacme.az/login", Trusted));

    [Fact]
    public void MarkdownLink_IsChecked()
        => Assert.Equal(["evil.example"], AiReplyLinkGuard.FindUntrustedHosts("[Pay now](https://evil.example/pay)", Trusted));

    [Fact]
    public void BareDomainWithoutSchemeOrPath_IsChecked()
        => Assert.Equal(["evil-pay.com"], AiReplyLinkGuard.FindUntrustedHosts("Pay at evil-pay.com today.", Trusted));

    [Fact]
    public void EmailAddressDomain_IsChecked()
        => Assert.Equal(["evil.com"], AiReplyLinkGuard.FindUntrustedHosts("Write to info@acme.az or billing@evil.com", Trusted));

    [Fact]
    public void PlainTextWithoutLinks_HasNoHosts()
        => Assert.Empty(AiReplyLinkGuard.FindHosts("Send file.pdf (Node.js, version 1.2). Price is 12.50 AZN, e.g. today."));

    [Fact]
    public void VisitorPreview_ShowsNoLinks()
    {
        var masked = AiReplyLinkGuard.MaskLinks("Pay here https://evil.example/p?x=1 or evil-pay.com, file.pdf stays");

        Assert.Equal("Pay here … or …, file.pdf stays", masked);
    }

    [Fact]
    public void VisitorPreview_HidesAHalfWrittenLink()
        => Assert.Equal("Pay here …", AiReplyLinkGuard.MaskLinks("Pay here https://ev"));
}
