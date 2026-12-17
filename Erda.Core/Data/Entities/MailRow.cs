namespace Erda.Core.Data;

/// <summary>Which way a stored mail went.</summary>
public enum MailDirection
{
    /// <summary>Received on <c>POST /email/inbound</c>; its raw bytes are in the mail archive.</summary>
    Inbound,

    /// <summary>Sent by Erda through the Email Sending API; it has no raw file.</summary>
    Outbound,
}

/// <summary>
/// Where a mail is in its lifecycle. Inbound rows go <c>pending → processing → done|skipped|failed</c>;
/// outbound rows go <c>sending → sent|failed|unknown</c>.
/// </summary>
public enum MailStatus
{
    /// <summary>Inbound: stored, waiting for the background processor. Survives a restart: the DB is the queue.</summary>
    Pending,

    /// <summary>
    /// Inbound: claimed by the processor, which may be running an agent turn. A row still here at startup
    /// belongs to a dead process and becomes <see cref="Failed"/>; it is never re-run, because the turn may
    /// already have had side effects.
    /// </summary>
    Processing,

    /// <summary>Inbound: handled (an owner turn ran, or a third-party summary was sent).</summary>
    Done,

    /// <summary>Inbound: stored only, deliberately not acted on (automated mail, summary rate limit).</summary>
    Skipped,

    /// <summary>Inbound processing or an outbound send failed. <see cref="MailRow.Error"/> says why.</summary>
    Failed,

    /// <summary>Outbound: written before the API call, so a send that crashes mid-call still counts toward the cap.</summary>
    Sending,

    /// <summary>Outbound: Cloudflare reported the recipient delivered or queued.</summary>
    Sent,

    /// <summary>
    /// Outbound: the send may or may not have gone out (a timeout, a dropped connection, a 5xx, a partial
    /// result, or a restart mid-send). Never retried automatically; the owner is told.
    /// </summary>
    Unknown,
}

/// <summary>Whether an inbound mail passed the owner check (see <c>MailOwnerCheck</c>).</summary>
public enum MailTrust
{
    /// <summary>Anyone else, including any mail that claims the owner's address but fails the check. The default, so an unset value fails closed.</summary>
    ThirdParty,

    /// <summary>From the owner's address with Cloudflare's own DMARC pass for its domain.</summary>
    Owner,
}

/// <summary>
/// Why an inbound mail was stored only (<see cref="MailStatus.Skipped"/>). The processor's limits key on this,
/// never on the readable <see cref="MailRow.Note"/>.
/// </summary>
public enum MailSkipReason
{
    /// <summary>More third-party notices in the window than the limit allows.</summary>
    RateLimited,

    /// <summary>Verified owner mail with automated headers: never a turn or a reply.</summary>
    AutomatedOwner,

    /// <summary>Verified owner mail whose body could not be read (too many MIME parts): no turn on an empty body.</summary>
    TooComplex,
}

/// <summary>
/// The DB/wire spelling of the mail enums: lowercase kebab (<c>third-party</c>, <c>processing</c>, …),
/// like <see cref="VoiceMemoWire"/>. Shared by the EF value conversions and any panel JSON. Unknown values
/// parse to the fail-closed member: <c>third-party</c>, and <c>failed</c> (never <c>pending</c>, which
/// would queue an unknown row for an agent turn).
/// </summary>
public static class MailWire
{
    public static string ToWire(this MailDirection direction) => direction switch
    {
        MailDirection.Outbound => "outbound",
        _ => "inbound",
    };

    public static MailDirection ParseDirection(string value) => value switch
    {
        "outbound" => MailDirection.Outbound,
        _ => MailDirection.Inbound,
    };

    public static string ToWire(this MailStatus status) => status switch
    {
        MailStatus.Pending => "pending",
        MailStatus.Processing => "processing",
        MailStatus.Done => "done",
        MailStatus.Skipped => "skipped",
        MailStatus.Sending => "sending",
        MailStatus.Sent => "sent",
        MailStatus.Unknown => "unknown",
        _ => "failed",
    };

    public static MailStatus ParseStatus(string value) => value switch
    {
        "pending" => MailStatus.Pending,
        "processing" => MailStatus.Processing,
        "done" => MailStatus.Done,
        "skipped" => MailStatus.Skipped,
        "sending" => MailStatus.Sending,
        "sent" => MailStatus.Sent,
        "unknown" => MailStatus.Unknown,
        _ => MailStatus.Failed,
    };

    public static string ToWire(this MailTrust trust) => trust switch
    {
        MailTrust.Owner => "owner",
        _ => "third-party",
    };

    public static MailTrust ParseTrust(string value) => value switch
    {
        "owner" => MailTrust.Owner,
        _ => MailTrust.ThirdParty,
    };

    public static string ToWire(this MailSkipReason reason) => reason switch
    {
        MailSkipReason.AutomatedOwner => "automated-owner",
        MailSkipReason.TooComplex => "too-complex",
        _ => "rate-limited",
    };

    /// <summary>Unknown values read as <see cref="MailSkipReason.RateLimited"/>: at worst one notice fewer.</summary>
    public static MailSkipReason ParseSkipReason(string value) => value switch
    {
        "automated-owner" => MailSkipReason.AutomatedOwner,
        "too-complex" => MailSkipReason.TooComplex,
        _ => MailSkipReason.RateLimited,
    };
}

/// <summary>
/// One mail, received or sent. Inbound rows hold what was parsed from the raw message at intake (the raw
/// bytes stay in <c>mail-archive/</c> beside the DB, under <see cref="RawFileName"/>); outbound rows hold
/// what Erda sent. Every header-derived value is sender-controlled and untrusted, except <see cref="Trust"/>,
/// which Erda computed. Times are UTC <see cref="DateTime"/>, not <see cref="DateTimeOffset"/>, because the
/// SQLite provider cannot translate <see cref="DateTimeOffset"/> comparisons, and the send cap and the
/// summary rate limit both count rows in a rolling window.
/// </summary>
public sealed class MailRow
{
    public long Id { get; set; }
    public MailDirection Direction { get; set; }
    public MailStatus Status { get; set; } = MailStatus.Pending;

    /// <summary>Inbound only. Defaults to <see cref="MailTrust.ThirdParty"/>; meaningless on outbound rows.</summary>
    public MailTrust Trust { get; set; } = MailTrust.ThirdParty;

    /// <summary>
    /// Inbound: the mail claims the owner's address (in a From header, as an address or inside a display
    /// name) but is not <see cref="MailTrust.Owner"/>. Worth a warning: it is either a spoof or the owner's
    /// mail arriving by a path that broke DMARC.
    /// </summary>
    public bool UnverifiedOwner { get; set; }

    /// <summary>
    /// Inbound: a bounce (empty envelope From), <c>Auto-Submitted</c> other than <c>no</c>, or
    /// <c>Precedence: bulk|list|junk</c>. Such mail never gets an agent turn or a reply, even from the owner.
    /// </summary>
    public bool Automated { get; set; }

    /// <summary>SMTP envelope sender as the Worker reported it; empty for a bounce.</summary>
    public string EnvelopeFrom { get; set; } = "";

    /// <summary>SMTP envelope recipient as the Worker reported it.</summary>
    public string EnvelopeTo { get; set; } = "";

    /// <summary>The From header(s) as display text (several joined with <c>, </c>), or null if absent.</summary>
    public string? FromHeader { get; set; }

    /// <summary>The address when there is exactly one From header with exactly one plain mailbox, else null.</summary>
    public string? FromAddress { get; set; }

    /// <summary>Reply-To addresses joined with <c>, </c>, or null.</summary>
    public string? ReplyTo { get; set; }

    /// <summary>To addresses joined with <c>, </c>. For outbound rows, the recipients Erda sent to.</summary>
    public string? To { get; set; }

    public string? Subject { get; set; }

    /// <summary>The plain-text body. An HTML-only mail is converted to readable text; raw HTML is never stored here.</summary>
    public string? TextBody { get; set; }

    /// <summary>The Message-ID in wire form, with angle brackets (<c>&lt;id@host&gt;</c>), or null.</summary>
    public string? MessageId { get; set; }

    /// <summary>The In-Reply-To id in wire form, with angle brackets, or null.</summary>
    public string? InReplyTo { get; set; }

    /// <summary>The References ids in wire form, space-separated, each in angle brackets, or null.</summary>
    public string? References { get; set; }

    /// <summary>The mail's own Date header. Sender-claimed, so for display only.</summary>
    public DateTimeOffset? DateHeader { get; set; }

    /// <summary>When the row was written: for inbound rows, when Erda received and stored the mail.</summary>
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>Inbound: when the processor claimed the row.</summary>
    public DateTime? ProcessingStartedAtUtc { get; set; }

    /// <summary>When the row reached a terminal status.</summary>
    public DateTime? CompletedAtUtc { get; set; }

    /// <summary>Outbound: when Cloudflare accepted the send.</summary>
    public DateTime? SentAtUtc { get; set; }

    /// <summary>Third-party inbound: the tool-free summary the owner was sent.</summary>
    public string? Summary { get; set; }

    /// <summary>Why the row failed. Only set for failures (<see cref="MailStatus.Failed"/>, <see cref="MailStatus.Unknown"/>). Never mail content.</summary>
    public string? Error { get; set; }

    /// <summary>
    /// A neutral, readable note that is not a failure: what intake could not read ("too complex", "partly
    /// unparseable: …") and why a mail was stored only. Notes accumulate (<c>; </c>-joined) rather than
    /// overwrite. Never mail content. Display only: no logic reads it.
    /// </summary>
    public string? Note { get; set; }

    /// <summary>Inbound <see cref="MailStatus.Skipped"/> rows: why. Null otherwise.</summary>
    public MailSkipReason? SkipReason { get; set; }

    /// <summary>
    /// Inbound: this mail triggered one of the owner notices that are limited per window (the third-party
    /// rate-limit notice, the automated-owner notice). The limits count these rows, so they survive restarts.
    /// </summary>
    public bool LimitedNoticeSent { get; set; }

    /// <summary>
    /// Inbound: the mail has more than <c>MailLimits.MaxMimeParts</c> MIME parts, so only its headers were
    /// parsed: no body text, no attachment list. Its raw file is kept whole.
    /// </summary>
    public bool TooComplex { get; set; }

    /// <summary>Inbound: how many attachments the mail has. Can exceed the entries kept in <see cref="AttachmentsJson"/>.</summary>
    public int AttachmentCount { get; set; }

    /// <summary>Inbound: the raw <c>.eml</c> file's name inside <c>mail-archive/</c>, generated by Erda. Null on outbound rows.</summary>
    public string? RawFileName { get; set; }

    /// <summary>Inbound: size of the raw message in bytes.</summary>
    public long RawBytes { get; set; }

    /// <summary>
    /// Inbound: lowercase hex SHA-256 of the raw bytes, unique, so a redelivered mail is stored once.
    /// Never deduplicated on Message-ID, which the sender controls. Null on outbound rows (SQLite's
    /// unique index allows many NULLs).
    /// </summary>
    public string? Sha256 { get; set; }

    /// <summary>
    /// Inbound: the second dedup key for a sender's SMTP retry (see <c>MailRetryKey</c>), lowercase hex, or
    /// null when the mail has no Message-ID. Unique; a key older than <c>MailRetryKey.Window</c> is cleared
    /// when the same key arrives again, so the new mail is accepted and holds it from then on.
    /// </summary>
    public string? RetryKey { get; set; }

    /// <summary>
    /// Inbound: the attachments as a JSON array of <c>MailAttachmentInfo</c>, listed at intake, at most
    /// <c>MailLimits.MaxStoredAttachments</c> of them (the first ones; <see cref="AttachmentCount"/> has the
    /// total). The bytes are not extracted; they are read on demand from the raw file by <c>MailAttachmentInfo.Index</c>.
    /// </summary>
    public string? AttachmentsJson { get; set; }
}
