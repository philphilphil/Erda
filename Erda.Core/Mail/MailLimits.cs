namespace Erda.Core.Mail;

/// <summary>Fixed mailbox limits. Constants, not settings: they mirror Cloudflare's own limits or bound
/// what a stranger's mail can cost.</summary>
public static class MailLimits
{
    /// <summary>The stated limit for a raw message: 25 MiB, Cloudflare Email Routing's own cap.</summary>
    public const long MaxMessageBytes = 25L * 1024 * 1024;

    /// <summary>
    /// What <c>POST /email/inbound</c> and the store actually accept: <see cref="MaxMessageBytes"/> plus 1 MiB
    /// of slack. Cloudflare may count its cap before adding its own headers (Authentication-Results, ARC,
    /// Received), and a 413 is permanent for the Worker, which would drop a mail the sender was told was
    /// delivered.
    /// </summary>
    public const long MaxIntakeBytes = MaxMessageBytes + 1024L * 1024;

    /// <summary>
    /// Above this many MIME entities a mail is "too complex": only its headers are parsed. Parsing the whole
    /// tree costs memory per part, and a 25 MiB mail can hold millions of empty parts.
    /// </summary>
    public const int MaxMimeParts = 1000;

    /// <summary>At most this many attachments are listed in <c>MailRow.AttachmentsJson</c>, and downloadable.</summary>
    public const int MaxStoredAttachments = 200;

    /// <summary>Intake refuses (503, the Worker keeps the mail) when the archive's volume has less free space than this.</summary>
    public const long MinFreeDiskBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>Raw bytes of third-party mail accepted per rolling <see cref="ThirdPartyBudgetWindow"/>; beyond it, 503.</summary>
    public const long ThirdPartyDailyBudgetBytes = 500L * 1024 * 1024;

    /// <summary>The window of <see cref="ThirdPartyDailyBudgetBytes"/>.</summary>
    public static readonly TimeSpan ThirdPartyBudgetWindow = TimeSpan.FromHours(24);
}
