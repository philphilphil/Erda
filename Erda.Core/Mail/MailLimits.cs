namespace Erda.Core.Mail;

/// <summary>Fixed mailbox limits. Constants, not settings: they mirror Cloudflare's own limits.</summary>
public static class MailLimits
{
    /// <summary>The largest raw message accepted on <c>POST /email/inbound</c>: 25 MiB, Cloudflare Email Routing's own cap.</summary>
    public const long MaxMessageBytes = 25L * 1024 * 1024;
}
