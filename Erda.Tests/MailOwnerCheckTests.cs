using Erda.Core.Mail;
using MimeKit;
using Xunit;
using static Erda.Tests.MailTestData;

namespace Erda.Tests;

/// <summary>
/// The owner check is the only thing between a stranger's mail and the full tool set, so it is pinned
/// case by case: it must pass for exactly one shape (one From header, one mailbox equal to the owner, the
/// FIRST Authentication-Results from <c>mx.cloudflare.net</c> with one dmarc=pass for the owner's domain)
/// and fail closed for everything else.
/// </summary>
public class MailOwnerCheckTests
{
    private static MailOwnerVerdict Check(string raw, string owner = Owner) =>
        MailOwnerCheck.Evaluate(MimeMessage.Load(Stream(raw)), owner);

    private static void AssertNotOwner(string raw, string reason, bool claimsOwner = true)
    {
        var verdict = Check(raw);
        Assert.False(verdict.IsOwner);
        Assert.Equal(reason, verdict.Reason);
        Assert.Equal(claimsOwner, verdict.ClaimsOwner);
        Assert.Equal(claimsOwner, verdict.UnverifiedOwner);
    }

    // ---------------------------------------------------------------------------
    // The one passing shape
    // ---------------------------------------------------------------------------

    [Fact]
    public void Owner_with_cloudflare_dmarc_pass_is_the_owner()
    {
        var verdict = Check(Text());
        Assert.True(verdict.IsOwner);
        Assert.Equal("owner", verdict.Reason);
        Assert.True(verdict.ClaimsOwner);
        Assert.False(verdict.UnverifiedOwner);
    }

    [Theory]
    [InlineData("From: SAM@Example.COM")]
    [InlineData("From: \"Sam S.\" <sam@example.com>")]
    [InlineData("From: sam@example.com (Sam)")]
    public void Address_case_and_display_names_do_not_matter(string from)
    {
        Assert.True(Check(Text(from: [from])).IsOwner);
    }

    [Fact]
    public void Configured_owner_address_is_compared_ignoring_case()
    {
        Assert.True(Check(Text(), owner: "Sam@EXAMPLE.com").IsOwner);
    }

    [Fact]
    public void Later_authentication_results_are_never_consulted()
    {
        // Cloudflare's header passes; a sender-written one further down says fail. Only the first counts.
        var raw = Text(extraHeaders: [Cloudflare("dmarc=fail header.from=example.com")]);
        Assert.True(Check(raw).IsOwner);
    }

    [Fact]
    public void Dmarc_tokens_are_case_insensitive_per_rfc()
    {
        Assert.True(Check(Text(headersTop: [Cloudflare("DMARC=PASS Header.From=EXAMPLE.COM")])).IsOwner);
    }

    // ---------------------------------------------------------------------------
    // Authentication-Results: first header only, Cloudflare's authserv-id only
    // ---------------------------------------------------------------------------

    [Fact]
    public void Forged_pass_below_a_failing_cloudflare_header_is_ignored()
    {
        var raw = Text(
            headersTop: [Cloudflare("dmarc=fail header.from=example.com")],
            extraHeaders: [CloudflarePass]);
        AssertNotOwner(raw, "dmarc-result");
    }

    [Fact]
    public void Forged_pass_below_a_cloudflare_header_without_dmarc_is_ignored()
    {
        var raw = Text(headersTop: [Cloudflare(dmarc: null)], extraHeaders: [CloudflarePass]);
        AssertNotOwner(raw, "dmarc-count");
    }

    [Fact]
    public void A_first_header_from_another_authserv_id_fails_even_with_cloudflare_pass_below()
    {
        // Fails closed on the first header; it never falls through to a later one that would pass.
        var raw = Text(headersTop: [Cloudflare("dmarc=pass header.from=example.com", authServId: "mx.example.net"), CloudflarePass]);
        AssertNotOwner(raw, "authserv-id");
    }

    [Theory]
    [InlineData("MX.CLOUDFLARE.NET")]
    [InlineData("cloudflare.net")]
    [InlineData("mx.cloudflare.net.example.net")]
    [InlineData("evil-mx.cloudflare.net")]
    [InlineData("mx.cloudflare.com")]
    [InlineData("\"mx.cloudflare.net \"")]
    public void Wrong_authserv_id_fails(string authServId)
    {
        var raw = Text(headersTop: [Cloudflare("dmarc=pass header.from=example.com", authServId)]);
        var verdict = Check(raw);
        Assert.False(verdict.IsOwner);
        Assert.True(verdict.Reason is "authserv-id" or "authres-unparsed", verdict.Reason);
    }

    [Theory]
    [InlineData("ARC-Authentication-Results: i=1; mx.cloudflare.net; dmarc=pass header.from=example.com")]
    [InlineData("X-Original-Authentication-Results: mx.cloudflare.net; dmarc=pass header.from=example.com")]
    public void Lookalike_result_headers_above_cloudflare_are_not_authentication_results(string header)
    {
        var raw = Text(headersTop: [header, Cloudflare("dmarc=fail header.from=example.com")]);
        AssertNotOwner(raw, "dmarc-result");
    }

    [Fact]
    public void No_authentication_results_fails()
    {
        AssertNotOwner(Text(headersTop: []), "authres-missing");
    }

    [Fact]
    public void Unparseable_first_authentication_results_fails_even_with_a_pass_below()
    {
        var raw = Text(headersTop: ["Authentication-Results: ;;; = = (", CloudflarePass]);
        var verdict = Check(raw);
        Assert.False(verdict.IsOwner);
        Assert.True(verdict.Reason is "authres-unparsed" or "authserv-id", verdict.Reason);
    }

    // ---------------------------------------------------------------------------
    // DMARC
    // ---------------------------------------------------------------------------

    [Theory]
    [InlineData("dmarc=fail header.from=example.com")]
    [InlineData("dmarc=none header.from=example.com")]
    [InlineData("dmarc=temperror header.from=example.com")]
    [InlineData("dmarc=permerror header.from=example.com")]
    [InlineData("dmarc=bestguesspass header.from=example.com")]
    public void Dmarc_other_than_pass_fails(string dmarc)
    {
        AssertNotOwner(Text(headersTop: [Cloudflare(dmarc)]), "dmarc-result");
    }

    [Fact]
    public void Duplicate_dmarc_results_fail_even_when_both_pass()
    {
        var header =
            "Authentication-Results: mx.cloudflare.net;\r\n" +
            "\tdmarc=pass header.from=example.com;\r\n" +
            "\tdmarc=pass header.from=example.com";
        AssertNotOwner(Text(headersTop: [header]), "dmarc-count");
    }

    [Fact]
    public void Duplicate_dmarc_results_fail_when_one_fails()
    {
        var header =
            "Authentication-Results: mx.cloudflare.net;\r\n" +
            "\tdmarc=fail header.from=example.com;\r\n" +
            "\tdmarc=pass header.from=example.com";
        AssertNotOwner(Text(headersTop: [header]), "dmarc-count");
    }

    [Theory]
    [InlineData("dmarc=pass header.from=example.net")]            // another domain passed DMARC
    [InlineData("dmarc=pass header.from=mail.example.com")]       // a subdomain is not the domain
    [InlineData("dmarc=pass header.from=example.com.evil.test")]
    [InlineData("dmarc=pass")]                                    // no header.from at all
    [InlineData("dmarc=pass smtp.mailfrom=example.com")]          // wrong property
    [InlineData("dmarc=pass header.from=example.com header.from=example.net")] // ambiguous
    public void Dmarc_header_from_must_be_exactly_the_owner_domain(string dmarc)
    {
        AssertNotOwner(Text(headersTop: [Cloudflare(dmarc)]), "dmarc-header-from");
    }

    // ---------------------------------------------------------------------------
    // From
    // ---------------------------------------------------------------------------

    [Fact]
    public void Two_from_headers_fail_even_when_both_are_the_owner()
    {
        AssertNotOwner(Text(from: [$"From: {Owner}", $"From: {Owner}"]), "from-count");
    }

    [Fact]
    public void Owner_from_plus_a_second_from_header_fails()
    {
        AssertNotOwner(Text(from: ["From: mallory@example.net", $"From: {Owner}"]), "from-count");
    }

    [Fact]
    public void No_from_header_fails()
    {
        AssertNotOwner(Text(from: []), "from-count", claimsOwner: false);
    }

    [Theory]
    [InlineData("From: sam@example.com, mallory@example.net")]
    [InlineData("From: mallory@example.net, sam@example.com")]
    [InlineData("From: sam@example.com, sam@example.com")]
    [InlineData("From: Friends: sam@example.com;")]               // a group, not a mailbox
    [InlineData("From: <@relay.example.net:sam@example.com>")]    // a source route
    [InlineData("From:")]
    public void From_must_hold_exactly_one_plain_mailbox(string from)
    {
        var verdict = Check(Text(from: [from]));
        Assert.False(verdict.IsOwner);
        Assert.Equal("from-mailbox", verdict.Reason);
    }

    [Theory]
    [InlineData("From: \"sam@example.com\" <mallory@example.net>")]
    [InlineData("From: sam@example.com <mallory@example.net>")]
    [InlineData("From: \"Sam <sam@example.com>\" <mallory@example.net>")]
    [InlineData("From: =?utf-8?q?sam=40example=2Ecom?= <mallory@example.net>")]
    public void Display_name_spoofing_is_third_party_and_flagged(string from)
    {
        // Even with Cloudflare's pass for example.com in the header (a forwarder, say): the mailbox decides.
        AssertNotOwner(Text(from: [from]), "from-mismatch");
    }

    [Theory]
    [InlineData("sam@example.com.evil.test")]
    [InlineData("sam@examp1e.com")]
    [InlineData("sam@exampie.com")]
    [InlineData("sam@xn--exmple-cua.com")]
    [InlineData("sam@ex\u0430mple.com")]   // Cyrillic a
    [InlineData("s\u0430m@example.com")]   // Cyrillic a in the local part
    [InlineData("\u017Fam@example.com")]    // long s
    [InlineData("sam@example.com\u200B")]  // zero-width space
    [InlineData("sam+erda@example.com")]
    [InlineData("\"sam\"@example.com")]
    public void Lookalike_addresses_are_not_the_owner(string address)
    {
        var verdict = Check(Text(from: [$"From: {address}"]));
        Assert.False(verdict.IsOwner);
        Assert.True(verdict.Reason is "from-mismatch" or "from-mailbox", verdict.Reason);
    }

    [Fact]
    public void A_stranger_is_third_party_and_not_flagged()
    {
        var raw = Text(
            headersTop: [Cloudflare("dmarc=pass header.from=example.net")],
            from: ["From: Alex <alex@example.net>"]);
        AssertNotOwner(raw, "from-mismatch", claimsOwner: false);
    }

    [Fact]
    public void Unconfigured_owner_address_trusts_nobody()
    {
        var verdict = Check(Text(), owner: "");
        Assert.False(verdict.IsOwner);
        Assert.Equal("owner-not-configured", verdict.Reason);
    }
}
