namespace Erda.Core.Data;

/// <summary>Where a draft to a non-owner recipient is. Only <see cref="Pending"/> can be released.</summary>
public enum MailDraftStatus
{
    /// <summary>Waiting for the owner's <c>send &lt;code&gt;</c> or <c>discard &lt;code&gt;</c> on WhatsApp, until it expires.</summary>
    Pending,

    /// <summary>
    /// Released: claimed by one atomic <c>pending → sending</c> update, so a doubled <c>send</c> message
    /// sends once. A draft still here after a crash is not retried: the send may already have gone out.
    /// </summary>
    Sending,

    /// <summary>Sent; <see cref="MailDraftRow.SentMailId"/> links the outbound mail row.</summary>
    Sent,

    /// <summary>The owner discarded it.</summary>
    Discarded,

    /// <summary>Not released within its lifetime.</summary>
    Expired,

    /// <summary>The WhatsApp message showing the draft could not be delivered, so it can never be approved.</summary>
    Cancelled,

    /// <summary>The send was attempted and failed. <see cref="MailDraftRow.Error"/> says why.</summary>
    Failed,

    /// <summary>The send may or may not have gone out (see <see cref="MailStatus.Unknown"/>). Never resent.</summary>
    Unknown,
}

/// <summary>The DB/wire spelling of <see cref="MailDraftStatus"/>: lowercase kebab. Unknown values parse to
/// <c>failed</c>, never <c>pending</c>, so an unreadable row can never be released.</summary>
public static class MailDraftWire
{
    public static string ToWire(this MailDraftStatus status) => status switch
    {
        MailDraftStatus.Pending => "pending",
        MailDraftStatus.Sending => "sending",
        MailDraftStatus.Sent => "sent",
        MailDraftStatus.Discarded => "discarded",
        MailDraftStatus.Expired => "expired",
        MailDraftStatus.Cancelled => "cancelled",
        MailDraftStatus.Unknown => "unknown",
        _ => "failed",
    };

    public static MailDraftStatus ParseStatus(string value) => value switch
    {
        "pending" => MailDraftStatus.Pending,
        "sending" => MailDraftStatus.Sending,
        "sent" => MailDraftStatus.Sent,
        "discarded" => MailDraftStatus.Discarded,
        "expired" => MailDraftStatus.Expired,
        "cancelled" => MailDraftStatus.Cancelled,
        "unknown" => MailDraftStatus.Unknown,
        _ => MailDraftStatus.Failed,
    };
}

/// <summary>
/// An outgoing mail to anyone other than the owner, held until the owner releases it on WhatsApp.
/// Immutable once written: recipients, subject and body are exactly what the owner was shown, so only
/// the status columns ever change. Times are UTC <see cref="DateTime"/> for the same reason as on
/// <see cref="MailRow"/>: expiry is a comparison.
/// </summary>
public sealed class MailDraftRow
{
    public long Id { get; set; }
    public MailDraftStatus Status { get; set; } = MailDraftStatus.Pending;

    /// <summary>
    /// The 4-digit release code, from a cryptographic RNG. Unique among <see cref="MailDraftStatus.Pending"/>
    /// drafts (a filtered unique index; there are only 10,000 codes, so it cannot be globally unique).
    /// It must never reach the model: not in tool results, agent history, logs, the activity feed or the
    /// panel API. Only the owner's WhatsApp sees it.
    /// </summary>
    public string Code { get; set; } = "";

    /// <summary>The recipients as plain addresses, joined with <c>, </c>.</summary>
    public string Recipients { get; set; } = "";

    public string Subject { get; set; } = "";

    /// <summary>The plain-text body, at most 20,000 characters (enforced where the draft is created).</summary>
    public string Body { get; set; } = "";

    /// <summary>In-Reply-To in wire form (angle brackets), when the draft answers a stored mail.</summary>
    public string? InReplyTo { get; set; }

    /// <summary>References in wire form, space-separated, when the draft answers a stored mail.</summary>
    public string? References { get; set; }

    /// <summary>The stored mail this draft answers, if any.</summary>
    public long? ReplyToMailId { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    /// <summary>After this instant a pending draft can no longer be released (24 h after creation).</summary>
    public DateTime ExpiresAtUtc { get; set; }

    /// <summary>When the draft left <see cref="MailDraftStatus.Pending"/>.</summary>
    public DateTime? DecidedAtUtc { get; set; }

    /// <summary>The outbound <see cref="MailRow"/> once sent.</summary>
    public long? SentMailId { get; set; }

    /// <summary>Why the draft failed or was cancelled. Never the code or mail content.</summary>
    public string? Error { get; set; }
}
