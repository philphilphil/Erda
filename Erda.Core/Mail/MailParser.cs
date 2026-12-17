using System.Text.Json;
using MimeKit;
using MimeKit.Text;

namespace Erda.Core.Mail;

/// <summary>One attachment as listed at intake. <see cref="FileName"/> is sender-controlled: sanitise it
/// before using it as a download name. <see cref="Bytes"/> is the decoded size, or -1 if it could not be
/// measured.</summary>
public sealed record MailAttachmentInfo(int Index, string FileName, string ContentType, long Bytes);

/// <summary>
/// What intake keeps of a parsed message. Every value comes from sender-controlled headers or content
/// and is untrusted; the owner check is separate (<see cref="MailOwnerCheck"/>).
/// </summary>
public sealed record ParsedMail(
    string? FromHeader,
    string? FromAddress,
    string? ReplyTo,
    string? To,
    string? Subject,
    string? TextBody,
    string? MessageId,
    string? InReplyTo,
    string? References,
    DateTimeOffset? Date,
    bool AutomatedHeaders,
    IReadOnlyList<MailAttachmentInfo> Attachments,
    int AttachmentCount);

/// <summary>
/// MIME parsing for inbound mail, on MimeKit. Turns a raw RFC 5322 message into the fields stored on a
/// <see cref="Data.MailRow"/>: addresses as display text, a plain-text body (an HTML-only mail is
/// converted to readable text, never stored as HTML), threading ids in wire form, the automated-mail
/// headers, and the attachment list. Attachment bytes are not extracted here; <see cref="AttachmentAt"/>
/// finds one again by its index, which is its position in <see cref="MimeMessage.Attachments"/>.
/// </summary>
public static class MailParser
{
    /// <summary>JSON shape of <see cref="Data.MailRow.AttachmentsJson"/>.</summary>
    public static readonly JsonSerializerOptions AttachmentJson = new(JsonSerializerDefaults.Web);

    /// <summary>Parses a raw message. Throws (typically <see cref="FormatException"/>) when it is not a
    /// message at all; intake catches that and stores the mail as unparsed and untrusted.</summary>
    public static async Task<MimeMessage> LoadAsync(Stream raw, CancellationToken ct = default) =>
        await MimeMessage.LoadAsync(raw, ct);

    /// <summary>
    /// True when the message has more than <see cref="MailLimits.MaxMimeParts"/> MIME entities (leaf parts,
    /// multiparts and attached messages, at any depth, inside nested <c>message/rfc822</c> parts too). A
    /// streaming pass with MimeKit's <see cref="MimeReader"/>: no tree is built, and it stops at the first
    /// entity over the limit, so its cost is bounded whatever the input. Call it before
    /// <see cref="LoadAsync"/>, which allocates per part. A message MimeKit cannot read at all is not "too
    /// complex": <see cref="LoadAsync"/> reports that.
    /// </summary>
    public static async Task<bool> IsTooComplexAsync(Stream raw, CancellationToken ct = default)
    {
        var counter = new PartCounter(raw, MailLimits.MaxMimeParts);
        try
        {
            await counter.ReadMessageAsync(ct);
        }
        catch (PartLimitReached)
        {
            return true;
        }
        catch (FormatException)
        {
            // not a message; the full parse decides what to store
        }
        return false;
    }

    /// <summary>
    /// Parses only the header block of a raw message, for a mail too complex to parse whole: the owner
    /// check, From, Subject and the threading ids need nothing else. The result has no body and no
    /// attachments. Throws like <see cref="LoadAsync"/> when the headers cannot be read.
    /// </summary>
    public static async Task<MimeMessage> LoadHeadersOnlyAsync(Stream raw, CancellationToken ct = default)
    {
        var headers = await new MimeParser(raw, MimeFormat.Entity).ParseHeadersAsync(ct);
        using var block = new MemoryStream();
        await headers.WriteToAsync(FormatOptions.Default, block, ct);
        block.Write("\r\n"u8);
        block.Position = 0;
        return await MimeMessage.LoadAsync(block, ct);
    }

    /// <summary>Extracts the stored fields from a parsed message.</summary>
    public static ParsedMail Extract(MimeMessage message)
    {
        var fromAddress = SingleFromMailbox(message)?.Address;
        var attachments = ListAttachments(message, out var attachmentCount);

        return new ParsedMail(
            FromHeader: FromDisplay(message),
            FromAddress: MailAddresses.IsPlain(fromAddress) ? fromAddress : null,
            ReplyTo: Display(message.ReplyTo),
            To: Display(message.To),
            Subject: message.Headers.Contains(HeaderId.Subject) ? message.Subject : null,
            TextBody: TextBody(message),
            MessageId: WireId(message.MessageId),
            InReplyTo: WireId(message.InReplyTo),
            References: WireIds(message.References),
            Date: message.Headers.Contains(HeaderId.Date) && message.Date != DateTimeOffset.MinValue ? message.Date : null,
            AutomatedHeaders: HasAutomatedHeaders(message),
            Attachments: attachments,
            AttachmentCount: attachmentCount);
    }

    /// <summary>
    /// The one mailbox when the message has exactly one <c>From</c> header holding exactly one mailbox
    /// (not a group, no source route), else null. Parsed from the header's raw bytes, so what is checked
    /// is what the sender wrote, not a merged view of several headers.
    /// </summary>
    public static MailboxAddress? SingleFromMailbox(MimeMessage message)
    {
        Header? only = null;
        foreach (var header in message.Headers)
        {
            if (header.Id != HeaderId.From) continue;
            if (only is not null) return null; // more than one From header
            only = header;
        }
        if (only is null) return null;

        if (!InternetAddressList.TryParse(ParserOptions.Default, only.RawValue, out var list) || list.Count != 1)
            return null;
        return list[0] is MailboxAddress { Route.Count: 0 } mailbox ? mailbox : null;
    }

    /// <summary>
    /// <c>Auto-Submitted</c> other than <c>no</c> (any of several such headers), or <c>Precedence</c> of
    /// <c>bulk</c>, <c>list</c> or <c>junk</c>. An empty <c>Auto-Submitted</c> counts as automated: anything
    /// but an explicit <c>no</c> fails closed.
    /// </summary>
    public static bool HasAutomatedHeaders(MimeMessage message)
    {
        foreach (var header in message.Headers)
        {
            if (header.Id == HeaderId.AutoSubmitted)
            {
                if (!string.Equals(FirstToken(header.Value), "no", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (header.Field.Equals("Precedence", StringComparison.OrdinalIgnoreCase))
            {
                var token = FirstToken(header.Value);
                if (token.Equals("bulk", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("list", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("junk", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    /// <summary>The attachment at <paramref name="index"/> in <see cref="MimeMessage.Attachments"/> order, or
    /// null; only the first <see cref="MailLimits.MaxStoredAttachments"/> are reachable, as only they are listed.</summary>
    public static MimeEntity? AttachmentAt(MimeMessage message, int index) =>
        index is < 0 or >= MailLimits.MaxStoredAttachments ? null : message.Attachments.Skip(index).FirstOrDefault();

    /// <summary>A display name for an attachment entity (sender-controlled; sanitise before use as a file name).</summary>
    public static string AttachmentName(MimeEntity entity, int index) => entity switch
    {
        MimePart part when !string.IsNullOrWhiteSpace(part.FileName) => part.FileName,
        MessagePart message when !string.IsNullOrWhiteSpace(message.ContentDisposition?.FileName) => message.ContentDisposition!.FileName,
        MessagePart => $"attachment-{index + 1}.eml",
        _ => $"attachment-{index + 1}",
    };

    /// <summary>The first <see cref="MailLimits.MaxStoredAttachments"/> attachments, and how many there are.</summary>
    private static IReadOnlyList<MailAttachmentInfo> ListAttachments(MimeMessage message, out int count)
    {
        var list = new List<MailAttachmentInfo>();
        count = 0;
        foreach (var entity in message.Attachments)
        {
            if (count < MailLimits.MaxStoredAttachments)
                list.Add(new MailAttachmentInfo(count, AttachmentName(entity, count), entity.ContentType.MimeType, MeasureBytes(entity)));
            count++;
        }
        return list;
    }

    private static long MeasureBytes(MimeEntity entity)
    {
        try
        {
            using var counter = new CountingStream();
            switch (entity)
            {
                case MimePart { Content: not null } part:
                    part.Content.DecodeTo(counter);
                    break;
                case MessagePart { Message: not null } message:
                    message.Message.WriteTo(counter);
                    break;
                default:
                    return 0;
            }
            return counter.Length;
        }
        catch
        {
            return -1; // malformed content: still listed, size unknown
        }
    }

    /// <summary>The plain-text body; when there is none (or it is blank), the HTML body converted to text.</summary>
    private static string? TextBody(MimeMessage message)
    {
        var text = message.TextBody;
        if (!string.IsNullOrWhiteSpace(text))
            return text;

        var html = message.HtmlBody;
        if (string.IsNullOrWhiteSpace(html))
            return text;

        // Link URLs and image alt text stay in the text: they are part of what the mail says. Scripts,
        // styles and hidden elements are dropped by the converter, and nothing external is fetched.
        var converter = new HtmlToText { OutputLinkUrls = true, OutputImageAltText = true };
        return converter.Convert(html).Trim();
    }

    private static string? FromDisplay(MimeMessage message)
    {
        var parts = new List<string>();
        foreach (var header in message.Headers)
        {
            if (header.Id != HeaderId.From) continue;
            parts.Add(InternetAddressList.TryParse(ParserOptions.Default, header.RawValue, out var list)
                ? list.ToString()
                : header.Value.Trim());
        }
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    private static string? Display(InternetAddressList list) => list.Count == 0 ? null : list.ToString();

    /// <summary>
    /// A message id in wire form (<c>&lt;id&gt;</c>), or null when absent or when it holds anything that could
    /// not sit inside a header unchanged (whitespace, control characters, angle brackets, non-ASCII). The ids
    /// are copied into the headers of replies, so a value that could break a header is dropped, not escaped.
    /// </summary>
    private static string? WireId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 900) return null;
        foreach (var c in id)
            if (c <= ' ' || c >= 0x7F || c == '<' || c == '>')
                return null;
        return $"<{id}>";
    }

    private static string? WireIds(MessageIdList ids)
    {
        var wire = ids.Select(WireId).OfType<string>().ToList();
        return wire.Count == 0 ? null : string.Join(' ', wire);
    }

    /// <summary>The value's first token: before any <c>;</c> parameter or <c>(</c> comment, trimmed.</summary>
    private static string FirstToken(string? value)
    {
        var v = value ?? "";
        var cut = v.IndexOfAny([';', '(']);
        return (cut >= 0 ? v[..cut] : v).Trim();
    }

    /// <summary>Thrown by <see cref="PartCounter"/> to stop reading at the first entity over the limit.</summary>
    private sealed class PartLimitReached : Exception;

    /// <summary>A <see cref="MimeReader"/> that only counts entities, and stops past <paramref name="limit"/>.</summary>
    private sealed class PartCounter(Stream stream, int limit) : MimeReader(ParserOptions.Default, stream, MimeFormat.Entity)
    {
        private int _count;

        private void Count()
        {
            if (++_count > limit)
                throw new PartLimitReached();
        }

        protected override void OnMimePartBegin(ContentType contentType, long beginOffset, int beginLineNumber, CancellationToken cancellationToken)
        {
            Count();
            base.OnMimePartBegin(contentType, beginOffset, beginLineNumber, cancellationToken);
        }

        protected override void OnMultipartBegin(ContentType contentType, long beginOffset, int beginLineNumber, CancellationToken cancellationToken)
        {
            Count();
            base.OnMultipartBegin(contentType, beginOffset, beginLineNumber, cancellationToken);
        }

        protected override void OnMessagePartBegin(ContentType contentType, long beginOffset, int beginLineNumber, CancellationToken cancellationToken)
        {
            Count();
            base.OnMessagePartBegin(contentType, beginOffset, beginLineNumber, cancellationToken);
        }
    }

    /// <summary>Write-only stream that only counts bytes, to measure a decoded attachment without holding it.</summary>
    private sealed class CountingStream : Stream
    {
        private long _length;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get => _length; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _length += count;
        public override void Write(ReadOnlySpan<byte> buffer) => _length += buffer.Length;
    }
}
