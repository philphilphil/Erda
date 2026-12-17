using MimeKit;
using MimeKit.Cryptography;

namespace Erda.Core.Mail;

/// <summary>
/// The outcome of <see cref="MailOwnerCheck.Evaluate"/>. <see cref="Reason"/> is a fixed code (never an
/// address or header text), so it is safe to log.
/// </summary>
/// <param name="IsOwner">All conditions held: the mail gets the owner's full tool set.</param>
/// <param name="ClaimsOwner">A From header mentions the owner's address (as the address or inside a display
/// name). Together with <c>!IsOwner</c> this flags a spoof, or the owner's mail arriving by a path that broke DMARC.</param>
/// <param name="Reason">Why it is not the owner (<c>from-count</c>, <c>dmarc-result</c>, …), or <c>owner</c>.</param>
public sealed record MailOwnerVerdict(bool IsOwner, bool ClaimsOwner, string Reason)
{
    public bool UnverifiedOwner => ClaimsOwner && !IsOwner;
}

/// <summary>
/// Decides whether an inbound mail is from the owner. Security-critical and fail-closed: a mail is the
/// owner's only if ALL of these hold, and anything else, including a parse failure, is third-party.
/// <list type="number">
/// <item>Exactly one <c>From</c> header with exactly one mailbox, equal to the owner address (ASCII,
/// case-insensitive). Display names never count.</item>
/// <item>The FIRST <c>Authentication-Results</c> header in raw order parses and its authserv-id is exactly
/// <see cref="CloudflareAuthServId"/>. Cloudflare prepends its own header above everything the sender wrote,
/// so later ones are the sender's and are never consulted, whatever they claim.</item>
/// <item>That header has exactly one <c>dmarc</c> result, it is <c>pass</c>, and it carries exactly one
/// <c>header.from</c>, equal to the owner address's domain.</item>
/// </list>
/// This relies on Cloudflare always adding its header to the message the Worker forwards: if a mail ever
/// arrived without it, the sender's own first header would be the one read. It is the DMARC pass on the
/// owner's domain that ties the From address to the owner's provider; the address match ties it to the
/// owner's mailbox there.
/// </summary>
public static class MailOwnerCheck
{
    /// <summary>The authserv-id Cloudflare Email Routing writes in its <c>Authentication-Results</c> header.</summary>
    public const string CloudflareAuthServId = "mx.cloudflare.net";

    public static MailOwnerVerdict Evaluate(MimeMessage message, string ownerAddress)
    {
        var claims = ClaimsOwner(message, ownerAddress);
        MailOwnerVerdict Not(string reason) => new(false, claims, reason);

        var ownerDomain = MailAddresses.DomainOf(ownerAddress);
        if (ownerDomain is null)
            return Not("owner-not-configured");

        // 1. One From header, one mailbox, the owner's address.
        var fromCount = message.Headers.Count(h => h.Id == HeaderId.From);
        if (fromCount != 1)
            return Not("from-count");
        var mailbox = MailParser.SingleFromMailbox(message);
        if (mailbox is null)
            return Not("from-mailbox");
        if (!MailAddresses.SameAddress(mailbox.Address, ownerAddress))
            return Not("from-mismatch");

        // 2. The first Authentication-Results header, and only that one.
        var first = message.Headers.FirstOrDefault(h => h.Id == HeaderId.AuthenticationResults);
        if (first is null)
            return Not("authres-missing");
        if (!AuthenticationResults.TryParse(first.RawValue, out var authres) || authres is null)
            return Not("authres-unparsed");
        if (!string.Equals(authres.AuthenticationServiceIdentifier, CloudflareAuthServId, StringComparison.Ordinal))
            return Not("authserv-id");

        // 3. Exactly one dmarc result: pass, for the owner's domain.
        var dmarc = authres.Results.Where(r => string.Equals(r.Method, "dmarc", StringComparison.OrdinalIgnoreCase)).ToList();
        if (dmarc.Count != 1)
            return Not("dmarc-count");
        if (!string.Equals(dmarc[0].Result, "pass", StringComparison.OrdinalIgnoreCase))
            return Not("dmarc-result");
        var headerFrom = dmarc[0].Properties
            .Where(p => string.Equals(p.PropertyType, "header", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(p.Property, "from", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (headerFrom.Count != 1 || !SameDomain(headerFrom[0].Value, ownerDomain))
            return Not("dmarc-header-from");

        return new MailOwnerVerdict(true, claims, "owner");
    }

    /// <summary>
    /// Whether any From header mentions the owner's address anywhere: as a parsed address, inside a display
    /// name, or in the header text itself. Deliberately loose, since it only raises a warning flag.
    /// </summary>
    public static bool ClaimsOwner(MimeMessage message, string ownerAddress)
    {
        if (string.IsNullOrWhiteSpace(ownerAddress))
            return false;

        foreach (var header in message.Headers)
        {
            if (header.Id != HeaderId.From) continue;
            if (Mentions(header.Value, ownerAddress))
                return true;
            if (!InternetAddressList.TryParse(ParserOptions.Default, header.RawValue, out var list))
                continue;
            foreach (var mailbox in list.Mailboxes)
                if (MailAddresses.SameAddress(mailbox.Address, ownerAddress) || Mentions(mailbox.Name, ownerAddress))
                    return true;
        }
        return false;
    }

    private static bool Mentions(string? text, string ownerAddress) =>
        text is not null && text.Contains(ownerAddress, StringComparison.OrdinalIgnoreCase);

    /// <summary>ASCII-only, case-insensitive domain equality (the same lookalike reasoning as <see cref="MailAddresses"/>).</summary>
    private static bool SameDomain(string? value, string ownerDomain)
    {
        if (string.IsNullOrEmpty(value)) return false;
        foreach (var c in value)
            if (c <= ' ' || c >= 0x7F)
                return false;
        return string.Equals(value, ownerDomain, StringComparison.OrdinalIgnoreCase);
    }
}
