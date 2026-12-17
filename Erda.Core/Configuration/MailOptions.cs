namespace Erda.Core.Configuration;

/// <summary>
/// Settings for Erda's mailbox (bound from the "Mail" config section). Inbound mail arrives from a
/// Cloudflare Email Routing Worker as raw RFC 5322 bytes on <c>POST /email/inbound</c>; outbound mail goes
/// through Cloudflare's Email Sending REST API. Every reply and summary is also announced to the owner
/// over WhatsApp, and a draft to anyone else is released only by a code sent on WhatsApp, so the
/// mailbox requires the WhatsApp channel (enforced where the route is mapped, like Upload).
/// </summary>
public sealed class MailOptions
{
    public const string SectionName = "Mail";

    /// <summary>Master switch. When false, <c>POST /email/inbound</c> is not mapped. Every other setting
    /// is required (validated at startup) only when this is true.</summary>
    public bool Enabled { get; set; }

    /// <summary>Erda's own address, e.g. <c>erda@example.com</c>. Every outgoing mail is sent from it.
    /// Required (a single plain ASCII address) when <see cref="Enabled"/>.</summary>
    public string Address { get; set; } = "";

    /// <summary>The one address that counts as the owner. Mail from it is trusted only when Cloudflare's
    /// own DMARC result also passes for its domain (see <c>MailOwnerCheck</c>); mail to it is sent without
    /// a draft. Exactly one address, deliberately: a second "owner" address would be a second key to the
    /// full tool set. Required when <see cref="Enabled"/>.</summary>
    public string OwnerAddress { get; set; } = "";

    /// <summary>Bearer secret the Worker presents as <c>Authorization: Bearer &lt;secret&gt;</c> on
    /// <c>POST /email/inbound</c>. Compared in constant time, before the body is read. It is the only guard
    /// for a LAN caller that bypasses Cloudflare Access, since the port is published on the LAN.
    /// Required when <see cref="Enabled"/>.</summary>
    public string InboundSecret { get; set; } = "";

    /// <summary>The Cloudflare account id in the Email Sending REST path. Required when <see cref="Enabled"/>.</summary>
    public string CloudflareAccountId { get; set; } = "";

    /// <summary>A send-only Cloudflare API token for Email Sending. Required when <see cref="Enabled"/>.</summary>
    public string SendApiToken { get; set; } = "";

    /// <summary>The most mails Erda may send in any rolling 24 hours, counted across every send. Required
    /// (positive) when <see cref="Enabled"/>.</summary>
    public int DailySendCap { get; set; }
}
