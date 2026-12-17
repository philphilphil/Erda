using System.Text.Json;
using Erda.Core.Configuration;
using Erda.Core.Data;
using Erda.Core.Mail;
using Microsoft.Extensions.Options;

namespace Erda.Server.Api;

/// <summary>
/// The panel's read-only Mailbox API over <see cref="IMailbox"/> and <see cref="IMailStore"/>: list mail
/// (direction filter, keyset paging), one mail with its text body and summary, an attachment or the raw
/// <c>.eml</c> as a forced download, and the drafts. GET only, by design: nothing here sends, approves,
/// edits or deletes, and no response carries a draft's release code (drafts are released only by the
/// owner's <c>send &lt;code&gt;</c> on WhatsApp). The routes stay mapped when <c>Mail:Enabled</c> is false so
/// stored mail remains readable; the list responses report the switch so the page can show that state.
/// </summary>
public static class MailPanelEndpoints
{
    public const int DefaultPageSize = 50;

    public static RouteGroupBuilder MapMailPanelEndpoints(this RouteGroupBuilder group)
    {
        var g = group.MapGroup("/mail");

        g.MapGet("", ListMail);
        g.MapGet("/drafts", ListDrafts);
        g.MapGet("/drafts/{id:long}", GetDraft);
        g.MapGet("/{id:long}", GetMail);
        g.MapGet("/{id:long}/raw", DownloadRaw);
        g.MapGet("/{id:long}/attachments/{index:int}", DownloadAttachment);

        return group;
    }

    private static async Task<IResult> ListMail(
        string? direction, long? before, int? limit,
        IMailbox mailbox, IOptions<MailOptions> options, CancellationToken ct)
    {
        MailDirection? dir = null;
        if (!string.IsNullOrEmpty(direction))
        {
            // ParseDirection maps anything unknown to "inbound"; refuse instead of silently filtering on that.
            var parsed = MailWire.ParseDirection(direction);
            if (parsed.ToWire() != direction)
                return Results.BadRequest(new ErrorResponse("direction must be 'inbound' or 'outbound'."));
            dir = parsed;
        }
        if (before is <= 0)
            return Results.BadRequest(new ErrorResponse("before must be a positive mail id."));

        var page = await mailbox.ListMailAsync(new MailListQuery(dir, before, limit ?? DefaultPageSize), ct);
        var items = page.Items.Select(m => new MailListItemDto(
            m.Id, m.Direction, m.Status, m.Direction == MailDirection.Inbound.ToWire() ? m.Trust : null,
            m.UnverifiedOwner, m.Automated, Shown(m.From), Shown(m.To), Shown(m.Subject), m.CreatedAtUtc, m.SentAtUtc,
            m.AttachmentCount, m.HasSummary, m.Error, m.Note)).ToList();
        return Results.Ok(new MailListResponse(options.Value.Enabled, items, page.NextBeforeId));
    }

    private static async Task<IResult> GetMail(long id, IMailStore store, CancellationToken ct)
    {
        var m = await store.GetAsync(id, ct);
        if (m is null)
            return Results.NotFound();

        var inbound = m.Direction == MailDirection.Inbound;
        return Results.Ok(new MailDetailDto(
            m.Id, m.Direction.ToWire(), m.Status.ToWire(), inbound ? m.Trust.ToWire() : null,
            m.UnverifiedOwner, m.Automated, Shown(m.FromHeader), Shown(m.ReplyTo), Shown(m.To), Shown(m.Subject),
            Shown(m.EnvelopeFrom), Shown(m.EnvelopeTo), m.DateHeader, m.CreatedAtUtc, m.CompletedAtUtc, m.SentAtUtc,
            m.TextBody, inbound ? m.Summary : null, Attachments(m.Id, m.AttachmentsJson),
            inbound && !string.IsNullOrEmpty(m.RawFileName), m.RawBytes, m.Error, m.Note));
    }

    private static async Task<IResult> DownloadRaw(long id, HttpResponse response, IMailStore store, CancellationToken ct)
    {
        var raw = await store.OpenRawAsync(id, ct);
        return raw is null
            ? Results.NotFound()
            : MailDownload.Send(response, raw, $"mail-{id}.eml", $"mail-{id}.eml");
    }

    private static async Task<IResult> DownloadAttachment(
        long id, int index, HttpResponse response, IMailStore store, CancellationToken ct)
    {
        var attachment = await store.OpenAttachmentAsync(id, index, ct);
        return attachment is null
            ? Results.NotFound()
            : MailDownload.Send(response, attachment.Content, attachment.FileName, AttachmentFallbackName(id, index));
    }

    private static async Task<IResult> ListDrafts(
        string? status, long? before, int? limit,
        IMailbox mailbox, IOptions<MailOptions> options, CancellationToken ct)
    {
        MailDraftStatus? filter = null;
        if (!string.IsNullOrEmpty(status))
        {
            // ParseStatus maps anything unknown to "failed"; refuse instead of silently filtering on that.
            var parsed = MailDraftWire.ParseStatus(status);
            if (parsed.ToWire() != status)
                return Results.BadRequest(new ErrorResponse($"unknown draft status '{status}'."));
            filter = parsed;
        }
        if (before is <= 0)
            return Results.BadRequest(new ErrorResponse("before must be a positive draft id."));

        var page = await mailbox.ListDraftsAsync(new MailDraftListQuery(filter, before, limit ?? DefaultPageSize), ct);
        return Results.Ok(new MailDraftListResponse(options.Value.Enabled, page.Items.Select(ToDto).ToList(), page.NextBeforeId));
    }

    private static async Task<IResult> GetDraft(long id, IMailbox mailbox, CancellationToken ct)
    {
        var draft = await mailbox.GetDraftAsync(id, ct);
        return draft is null ? Results.NotFound() : Results.Ok(ToDto(draft));
    }

    private static MailDraftDto ToDto(MailDraftView d) => new(
        d.Id, d.Status, d.Recipients, d.Subject, d.Body, d.ReplyToMailId, d.CreatedAtUtc, d.ExpiresAtUtc,
        d.DecidedAtUtc, d.SentMailId, d.Error);

    /// <summary>
    /// A header value as the panel shows it: hidden and reordering characters (bidi overrides, zero-width,
    /// controls) become visible <c>⟨U+XXXX⟩</c> tokens, exactly as in the WhatsApp notices, so a From cannot
    /// read as another address here either.
    /// </summary>
    private static string? Shown(string? value) => value is null ? null : MailDraftMessage.Visible(value);

    private static string AttachmentFallbackName(long id, int index) => $"mail-{id}-attachment-{index + 1}";

    /// <summary>The attachments as listed at intake. The name is sanitised exactly as the download is, so what
    /// the page shows is what gets saved; a raw name could use a bidi override to read as another extension.</summary>
    private static IReadOnlyList<MailAttachmentDto> Attachments(long id, string? json)
    {
        if (string.IsNullOrEmpty(json))
            return [];
        try
        {
            return (JsonSerializer.Deserialize<List<MailAttachmentInfo>>(json, MailParser.AttachmentJson) ?? [])
                .Select(a => new MailAttachmentDto(
                    a.Index, MailDownload.SanitizeFileName(a.FileName, AttachmentFallbackName(id, a.Index)), a.ContentType, a.Bytes))
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
