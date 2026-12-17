namespace Erda.Server.Api;

// Wire-contract DTOs for the panel's read-only Mailbox page. Deliberately explicit rather than the Core
// views, so nothing new on a Core record (above all a draft's release code) can reach the panel by
// accident. Every header-derived string is sender-controlled; the SPA renders them as plain text only, and
// From, Reply-To, To, Subject and the envelope arrive with hidden and bidi characters already made visible
// (⟨U+202E⟩, as in the WhatsApp notices). Error is set only for failures; Note is a neutral remark.
// Enum values are the lowercase-kebab wire strings (see MailWire / MailDraftWire).

/// <summary>A page of mail, newest first. <c>Enabled</c> reports <c>Mail:Enabled</c>, so the page can say the
/// mailbox is off; what was stored while it was on stays readable. Pass <c>NextBeforeId</c> as <c>before</c>
/// for the next page; null on the last one.</summary>
public sealed record MailListResponse(bool Enabled, IReadOnlyList<MailListItemDto> Items, long? NextBeforeId);

/// <summary>A mail in the list (no body). <c>Trust</c> is <c>owner</c> or <c>third-party</c> for received
/// mail and null for sent mail, where it means nothing.</summary>
public sealed record MailListItemDto(
    long Id,
    string Direction,
    string Status,
    string? Trust,
    bool UnverifiedOwner,
    bool Automated,
    string? From,
    string? To,
    string? Subject,
    DateTime CreatedAtUtc,
    DateTime? SentAtUtc,
    int AttachmentCount,
    bool HasSummary,
    string? Error,
    string? Note);

/// <summary>One mail with its plain-text body (an HTML-only mail was converted to text at intake; raw HTML
/// never reaches the panel), Erda's summary for third-party mail, and its attachments as metadata.</summary>
public sealed record MailDetailDto(
    long Id,
    string Direction,
    string Status,
    string? Trust,
    bool UnverifiedOwner,
    bool Automated,
    string? From,
    string? ReplyTo,
    string? To,
    string? Subject,
    string? EnvelopeFrom,
    string? EnvelopeTo,
    DateTimeOffset? DateHeader,
    DateTime CreatedAtUtc,
    DateTime? CompletedAtUtc,
    DateTime? SentAtUtc,
    string? TextBody,
    string? Summary,
    IReadOnlyList<MailAttachmentDto> Attachments,
    bool HasRaw,
    long RawBytes,
    string? Error,
    string? Note);

/// <summary>An attachment of a received mail. <c>FileName</c> is the sanitised name the download is saved
/// under; <c>ContentType</c> is what the sender claimed (the download is always <c>application/octet-stream</c>).</summary>
public sealed record MailAttachmentDto(int Index, string FileName, string ContentType, long Bytes);

/// <summary>A page of drafts, newest first; same paging and <c>Enabled</c> as <see cref="MailListResponse"/>.</summary>
public sealed record MailDraftListResponse(bool Enabled, IReadOnlyList<MailDraftDto> Items, long? NextBeforeId);

/// <summary>
/// A draft to a non-owner recipient, read-only. There is deliberately no code property: the release code
/// exists only in the DB and in the owner's WhatsApp message, and drafts are approved only there.
/// </summary>
public sealed record MailDraftDto(
    long Id,
    string Status,
    IReadOnlyList<string> Recipients,
    string Subject,
    string Body,
    long? ReplyToMailId,
    DateTime CreatedAtUtc,
    DateTime ExpiresAtUtc,
    DateTime? DecidedAtUtc,
    long? SentMailId,
    string? Error);
