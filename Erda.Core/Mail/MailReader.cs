using System.Text.Json;
using Erda.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace Erda.Core.Mail;

/// <summary>Which mail to list. Keyset paging: pass the previous page's <see cref="MailPage{T}.NextBeforeId"/>
/// as <paramref name="BeforeId"/>. <paramref name="Limit"/> is clamped to 1–200.</summary>
public sealed record MailListQuery(MailDirection? Direction = null, long? BeforeId = null, int Limit = 50);

/// <summary>Which drafts to list (newest first, keyset paging like <see cref="MailListQuery"/>).</summary>
public sealed record MailDraftListQuery(MailDraftStatus? Status = null, long? BeforeId = null, int Limit = 50);

/// <summary>One page, newest first. <see cref="NextBeforeId"/> is null on the last page.</summary>
public sealed record MailPage<T>(IReadOnlyList<T> Items, long? NextBeforeId);

/// <summary>
/// A mail in a list. Enums are their kebab wire strings, like <c>VoiceMemoView</c>. Header-derived values are
/// sender-controlled. No body: fetch one mail for that (<see cref="IMailStore.GetAsync"/>), so the caller
/// decides what of an untrusted body it shows to whom.
/// </summary>
public sealed record MailSummaryView(
    long Id,
    string Direction,
    string Status,
    string Trust,
    bool UnverifiedOwner,
    bool Automated,
    string? From,
    string? To,
    string? Subject,
    DateTime CreatedAtUtc,
    DateTime? SentAtUtc,
    int AttachmentCount,
    bool HasSummary,
    string? Error);

/// <summary>
/// A draft as the panel and the agent may see it. There is deliberately no code property: the release code
/// exists only in the DB and in the owner's WhatsApp message.
/// </summary>
public sealed record MailDraftView(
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

/// <summary>Read-only access to mail in both directions and to drafts, for agent tools and the panel. It can
/// neither send nor approve anything.</summary>
public interface IMailbox
{
    Task<MailPage<MailSummaryView>> ListMailAsync(MailListQuery query, CancellationToken ct = default);
    Task<MailPage<MailDraftView>> ListDraftsAsync(MailDraftListQuery query, CancellationToken ct = default);
    Task<MailDraftView?> GetDraftAsync(long id, CancellationToken ct = default);
}

/// <inheritdoc />
public sealed class MailReader(IDbContextFactory<ErdaDbContext> dbFactory) : IMailbox
{
    public const int MaxLimit = 200;

    /// <inheritdoc />
    public async Task<MailPage<MailSummaryView>> ListMailAsync(MailListQuery query, CancellationToken ct = default)
    {
        var limit = Math.Clamp(query.Limit, 1, MaxLimit);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var q = db.Mail.AsNoTracking();
        if (query.Direction is { } direction) q = q.Where(m => m.Direction == direction);
        if (query.BeforeId is { } before) q = q.Where(m => m.Id < before);
        var rows = await q.OrderByDescending(m => m.Id).Take(limit + 1)
            .Select(m => new
            {
                m.Id, m.Direction, m.Status, m.Trust, m.UnverifiedOwner, m.Automated, m.FromHeader, m.To, m.Subject,
                m.CreatedAtUtc, m.SentAtUtc, m.AttachmentsJson, HasSummary = m.Summary != null, m.Error,
            })
            .ToListAsync(ct);

        var items = rows.Take(limit).Select(m => new MailSummaryView(
            m.Id, m.Direction.ToWire(), m.Status.ToWire(), m.Trust.ToWire(), m.UnverifiedOwner, m.Automated,
            m.FromHeader, m.To, m.Subject, m.CreatedAtUtc, m.SentAtUtc, CountAttachments(m.AttachmentsJson),
            m.HasSummary, m.Error)).ToList();
        return new MailPage<MailSummaryView>(items, rows.Count > limit ? items[^1].Id : null);
    }

    /// <inheritdoc />
    public async Task<MailPage<MailDraftView>> ListDraftsAsync(MailDraftListQuery query, CancellationToken ct = default)
    {
        var limit = Math.Clamp(query.Limit, 1, MaxLimit);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var q = db.MailDrafts.AsNoTracking();
        if (query.Status is { } status) q = q.Where(d => d.Status == status);
        if (query.BeforeId is { } before) q = q.Where(d => d.Id < before);
        var rows = await Project(q.OrderByDescending(d => d.Id).Take(limit + 1)).ToListAsync(ct);
        var items = rows.Take(limit).Select(ToView).ToList();
        return new MailPage<MailDraftView>(items, rows.Count > limit ? items[^1].Id : null);
    }

    /// <inheritdoc />
    public async Task<MailDraftView?> GetDraftAsync(long id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await Project(db.MailDrafts.AsNoTracking().Where(d => d.Id == id)).FirstOrDefaultAsync(ct);
        return row is null ? null : ToView(row);
    }

    /// <summary>The draft columns without <see cref="MailDraftRow.Code"/>: it is never even loaded.</summary>
    private sealed record DraftColumns(
        long Id, MailDraftStatus Status, string Recipients, string Subject, string Body, long? ReplyToMailId,
        DateTime CreatedAtUtc, DateTime ExpiresAtUtc, DateTime? DecidedAtUtc, long? SentMailId, string? Error);

    private static IQueryable<DraftColumns> Project(IQueryable<MailDraftRow> q) => q.Select(d => new DraftColumns(
        d.Id, d.Status, d.Recipients, d.Subject, d.Body, d.ReplyToMailId, d.CreatedAtUtc, d.ExpiresAtUtc,
        d.DecidedAtUtc, d.SentMailId, d.Error));

    private static MailDraftView ToView(DraftColumns d) => new(
        d.Id, d.Status.ToWire(),
        d.Recipients.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        d.Subject, d.Body, d.ReplyToMailId, d.CreatedAtUtc, d.ExpiresAtUtc, d.DecidedAtUtc, d.SentMailId, d.Error);

    private static int CountAttachments(string? json)
    {
        if (string.IsNullOrEmpty(json)) return 0;
        try
        {
            return JsonSerializer.Deserialize<List<MailAttachmentInfo>>(json, MailParser.AttachmentJson)?.Count ?? 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }
}
