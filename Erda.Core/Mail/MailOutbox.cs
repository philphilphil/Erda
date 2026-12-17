using System.Security.Cryptography;
using Erda.Core.Configuration;
using Erda.Core.Data;
using Erda.Core.Services;
using Erda.Core.WhatsApp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Erda.Core.Mail;

/// <summary>A mail Erda wants to send. <paramref name="ReplyToMailId"/> threads it under a stored mail.</summary>
public sealed record OutgoingMail(IReadOnlyList<string> To, string Subject, string Body, long? ReplyToMailId = null);

/// <summary>What became of an <see cref="OutgoingMail"/>.</summary>
public enum OutgoingMailStatus
{
    /// <summary>Sent to the owner (Cloudflare confirmed it).</summary>
    Sent,

    /// <summary>It may or may not have gone out. Not retried; the owner has been told on WhatsApp.</summary>
    Unknown,

    /// <summary>Not sent: Cloudflare refused it, or the draft could not be shown to the owner.</summary>
    Failed,

    /// <summary>A draft to someone other than the owner now waits for the owner's OK on WhatsApp.</summary>
    Drafted,

    /// <summary>Refused before anything happened (invalid input, the daily cap, too many pending drafts).</summary>
    Refused,
}

/// <param name="Message">A readable sentence for the caller (and so for the model): it never contains a draft code.</param>
/// <param name="MailId">The outbound <see cref="MailRow"/>, when a send was attempted.</param>
/// <param name="DraftId">The draft, for <see cref="OutgoingMailStatus.Drafted"/>.</param>
public sealed record OutgoingMailResult(OutgoingMailStatus Status, string Message, long? MailId = null, long? DraftId = null);

/// <summary>
/// The one way to send mail. Mail whose recipients are all the owner is sent at once; anything to anyone
/// else becomes a draft that only the owner can release, on WhatsApp, with a code the caller never sees.
/// This is the surface for agent tools; there is deliberately no way here to approve a draft.
/// </summary>
public interface IMailOutbox
{
    Task<OutgoingMailResult> SendAsync(OutgoingMail mail, CancellationToken ct = default);
}

/// <summary>Counts from <see cref="IMailDraftApprovals.SweepInterruptedSendsAsync"/>.</summary>
public sealed record MailSendSweep(int Mails, int Drafts);

/// <summary>A draft that just expired, for the owner's notice.</summary>
public sealed record ExpiredDraft(long Id, string Recipients);

/// <summary>
/// The owner's side of drafts: the WhatsApp <c>send</c>/<c>discard</c> commands, expiry and the startup sweep.
/// Used only by <c>WhatsAppChannelService</c> (after its owner and dev-prefix gates) and the maintenance
/// service; never exposed to the agent or the panel.
/// </summary>
public interface IMailDraftApprovals
{
    /// <summary>
    /// Handles a whole WhatsApp text message if it is (or looks like) a draft command, returning the reply to
    /// send back; null when the message is not one and should go on to the agent. Never throws for bad input.
    /// </summary>
    Task<string?> TryHandleWhatsAppAsync(string? text, CancellationToken ct = default);

    /// <summary>
    /// <paramref name="text"/> with every standalone occurrence of a pending draft's code replaced by
    /// <see cref="MailOutbox.RedactedCode"/>. Applied to everything from WhatsApp that reaches the agent (text,
    /// voice transcripts, image captions), so a code never enters the model's context or history.
    /// </summary>
    Task<string> RedactCodesAsync(string text, CancellationToken ct = default);

    /// <summary>Marks pending drafts past their expiry as expired and returns them.</summary>
    Task<IReadOnlyList<ExpiredDraft>> ExpireDueAsync(CancellationToken ct = default);

    /// <summary>
    /// Startup: outbound mails and drafts left <c>sending</c> by a dead process become <c>unknown</c>. They are
    /// never resent, since the send may already have gone out.
    /// </summary>
    Task<MailSendSweep> SweepInterruptedSendsAsync(CancellationToken ct = default);
}

/// <summary>
/// Implements <see cref="IMailOutbox"/> and <see cref="IMailDraftApprovals"/>, and is the only holder of
/// <see cref="IMailSendClient"/>. Every send, direct or released from a draft, goes through
/// <see cref="SendNowAsync"/>, which enforces <see cref="MailOptions.DailySendCap"/> atomically: the count and
/// the outbound row's insert happen in one <c>BEGIN IMMEDIATE</c> SQLite transaction, so concurrent sends
/// (also from separate connections) can never overshoot. Every attempt counts toward the cap, including
/// failed ones, so a failing loop cannot keep trying.
/// </summary>
public sealed class MailOutbox(
    IDbContextFactory<ErdaDbContext> dbFactory,
    IMailSendClient client,
    IWhatsAppSender whatsApp,
    WhatsAppEchoGuard echoGuard,
    IOptions<MailOptions> mailOptions,
    IOptions<WhatsAppOptions> whatsAppOptions,
    IClock clock,
    ILogger<MailOutbox> logger) : IMailOutbox, IMailDraftApprovals
{
    public static readonly TimeSpan DraftLifetime = TimeSpan.FromHours(24);
    public static readonly TimeSpan CapWindow = TimeSpan.FromHours(24);
    public static readonly TimeSpan WrongCodeWindow = TimeSpan.FromMinutes(10);
    public const int WrongCodeLimit = 5;
    public const int MaxDraftBodyChars = 20_000;
    public const int MaxDirectBodyChars = 100_000;
    public const int MaxSubjectChars = 300;
    public const int MaxRecipients = 10;
    public const int MaxPendingDrafts = 20;
    public const string InterruptedError = "Erda restarted during the send; it may or may not have gone out";

    /// <summary>A code used by any draft created or decided within this window is not issued again, so a
    /// repeated or redelivered <c>send 1234</c> can never release a newer draft the owner has not seen.</summary>
    public static readonly TimeSpan CodeReuseWindow = TimeSpan.FromHours(48);

    /// <summary>Codes never issued: 1900–2099 read as years, which ordinary messages are full of.</summary>
    public const int ReservedCodesFrom = 1900, ReservedCodesTo = 2099;

    /// <summary>What a pending draft's code is replaced with before a message reaches the agent.</summary>
    public const string RedactedCode = "[draft code removed]";

    private readonly object _wrongGate = new();
    private readonly List<DateTimeOffset> _wrongCodes = [];

    private string OwnerJid => WhatsAppJid.FromNumber(whatsAppOptions.Value.OwnerNumber);

    // ---------------------------------------------------------------------------------------------
    // IMailOutbox
    // ---------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<OutgoingMailResult> SendAsync(OutgoingMail mail, CancellationToken ct = default)
    {
        var o = mailOptions.Value;
        if (!o.Enabled)
            return Refused("The mailbox is switched off, so no mail can be sent.");

        var (recipients, problem) = Validate(mail, o);
        if (problem is not null)
            return Refused(problem);

        string? inReplyTo = null, references = null;
        if (mail.ReplyToMailId is { } replyTo)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var original = await db.Mail.AsNoTracking().FirstOrDefaultAsync(m => m.Id == replyTo, ct);
            if (original is null)
                return Refused($"There is no stored mail #{replyTo} to reply to.");
            inReplyTo = original.MessageId;
            references = CombineReferences(original.References, original.MessageId);
        }

        var toOwnerOnly = recipients.All(r => MailAddresses.SameAddress(r, o.OwnerAddress));
        if (!toOwnerOnly)
            return await CreateDraftAsync(recipients, mail.Subject, mail.Body, inReplyTo, references, mail.ReplyToMailId, ct);

        if (mail.Body.Length > MaxDirectBodyChars)
            return Refused($"The body is too long ({mail.Body.Length:N0} characters; at most {MaxDirectBodyChars:N0}).");

        var send = await SendNowAsync(recipients, mail.Subject, mail.Body, inReplyTo, references, ct);
        if (send.Refusal is not null)
            return Refused(send.Refusal);

        switch (send.Result!.Outcome)
        {
            case ProviderSendOutcome.Sent:
                return new OutgoingMailResult(OutgoingMailStatus.Sent, $"Sent to the owner (mail #{send.MailId}).", send.MailId);
            case ProviderSendOutcome.Failed:
                return new OutgoingMailResult(OutgoingMailStatus.Failed, $"Not sent: {send.Result.Detail}.", send.MailId);
            default:
                // The owner must hear this from code, not from whatever the caller does with the result.
                await whatsApp.SendAsync(OwnerJid,
                    $"⚠️ Mail #{send.MailId} to you may or may not have gone out ({send.Result.Detail}). " +
                    "It will not be resent automatically.", CancellationToken.None);
                return new OutgoingMailResult(OutgoingMailStatus.Unknown,
                    $"Mail #{send.MailId} may or may not have gone out ({send.Result.Detail}). It will not be resent; the owner has been told.",
                    send.MailId);
        }
    }

    private static (List<string> Recipients, string? Problem) Validate(OutgoingMail mail, MailOptions o)
    {
        var recipients = new List<string>();
        foreach (var raw in mail.To ?? [])
        {
            var r = raw?.Trim() ?? "";
            if (!MailAddresses.IsPlain(r))
                return (recipients, $"\"{MailDraftMessage.Visible(r)}\" is not a single plain email address (local@domain, ASCII only, no name or brackets).");
            if (MailAddresses.SameAddress(r, o.Address))
                return (recipients, "Erda cannot send mail to its own address.");
            if (!recipients.Any(x => MailAddresses.SameAddress(x, r)))
                recipients.Add(r);
        }
        if (recipients.Count == 0)
            return (recipients, "There is no recipient.");
        if (recipients.Count > MaxRecipients)
            return (recipients, $"Too many recipients ({recipients.Count}; at most {MaxRecipients}).");

        var subject = mail.Subject ?? "";
        if (subject.Contains('\r') || subject.Contains('\n'))
            return (recipients, "The subject must be a single line (no line breaks).");
        if (subject.Any(c => char.IsControl(c) && c != '\t'))
            return (recipients, "The subject contains control characters.");
        if (string.IsNullOrWhiteSpace(subject))
            return (recipients, "The subject is empty.");
        if (subject.Length > MaxSubjectChars)
            return (recipients, $"The subject is too long (at most {MaxSubjectChars} characters).");

        if (string.IsNullOrWhiteSpace(mail.Body))
            return (recipients, "The body is empty.");
        return (recipients, null);
    }

    /// <summary>The References for a reply: the original's References plus its Message-ID, oldest dropped
    /// first (keeping the thread root) so the header stays well under Cloudflare's limits.</summary>
    public static string? CombineReferences(string? references, string? messageId)
    {
        var ids = (references ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (messageId is not null && !ids.Contains(messageId))
            ids.Add(messageId);
        while (ids.Count > 2 && string.Join(' ', ids).Length > 1900)
            ids.RemoveAt(1);
        return ids.Count == 0 ? null : string.Join(' ', ids);
    }

    // ---------------------------------------------------------------------------------------------
    // The one send path
    // ---------------------------------------------------------------------------------------------

    private sealed record SendAttempt(string? Refusal, long? MailId, ProviderSendResult? Result);

    /// <summary>
    /// Reserve a slot under the daily cap by writing a <c>sending</c> row, call the provider, record the
    /// outcome. The only caller of <see cref="IMailSendClient"/>.
    /// </summary>
    private async Task<SendAttempt> SendNowAsync(
        IReadOnlyList<string> recipients, string subject, string body, string? inReplyTo, string? references, CancellationToken ct)
    {
        var o = mailOptions.Value;
        long mailId;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            // Microsoft.Data.Sqlite begins a non-deferred transaction as BEGIN IMMEDIATE: the write lock is
            // taken before the count, so two senders cannot both see room for one more.
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var now = clock.UtcNow.UtcDateTime;
            var since = now - CapWindow;
            var used = await db.Mail.CountAsync(m => m.Direction == MailDirection.Outbound && m.CreatedAtUtc > since, ct);
            if (used >= o.DailySendCap)
            {
                logger.LogWarning("Mail send refused: the daily cap of {Cap} is reached.", o.DailySendCap);
                return new SendAttempt(
                    $"The daily sending cap is reached ({o.DailySendCap} mails in 24 hours). Nothing was sent.", null, null);
            }

            var row = new MailRow
            {
                Direction = MailDirection.Outbound,
                Status = MailStatus.Sending,
                EnvelopeFrom = o.Address,
                EnvelopeTo = string.Join(", ", recipients),
                FromAddress = o.Address,
                FromHeader = $"{CloudflareMailClient.SenderName} <{o.Address}>",
                To = string.Join(", ", recipients),
                Subject = subject,
                TextBody = body,
                InReplyTo = inReplyTo,
                References = references,
                CreatedAtUtc = now,
            };
            db.Mail.Add(row);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            mailId = row.Id;
        }

        var headers = new Dictionary<string, string>();
        if (inReplyTo is not null) headers["In-Reply-To"] = inReplyTo;
        if (references is not null) headers["References"] = references;

        var result = await client.SendAsync(new ProviderSendRequest(o.Address, recipients, subject, body, headers), ct);

        var status = result.Outcome switch
        {
            ProviderSendOutcome.Sent => MailStatus.Sent,
            ProviderSendOutcome.Failed => MailStatus.Failed,
            _ => MailStatus.Unknown,
        };
        var done = clock.UtcNow.UtcDateTime;
        await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None))
        {
            await db.Mail
                .Where(m => m.Id == mailId && m.Status == MailStatus.Sending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.Status, status)
                    .SetProperty(m => m.CompletedAtUtc, done)
                    .SetProperty(m => m.SentAtUtc, status == MailStatus.Sent ? done : (DateTime?)null)
                    .SetProperty(m => m.MessageId, result.MessageId)
                    .SetProperty(m => m.Error, status == MailStatus.Sent ? null : Truncate(result.Detail)), CancellationToken.None);
        }

        logger.LogInformation("Outbound mail {Id} to {Count} recipient(s): {Outcome}.", mailId, recipients.Count, result.Outcome);
        return new SendAttempt(null, mailId, result);
    }

    // ---------------------------------------------------------------------------------------------
    // Drafts
    // ---------------------------------------------------------------------------------------------

    private async Task<OutgoingMailResult> CreateDraftAsync(
        IReadOnlyList<string> recipients, string subject, string body, string? inReplyTo, string? references,
        long? replyToMailId, CancellationToken ct)
    {
        if (!whatsAppOptions.Value.Enabled || string.IsNullOrEmpty(OwnerJid))
            return Refused("Mail to anyone but the owner needs the owner's OK on WhatsApp, and WhatsApp is not available.");
        if (body.Length > MaxDraftBodyChars)
            return Refused($"The body is too long for a draft ({body.Length:N0} characters; at most {MaxDraftBodyChars:N0}).");

        var now = clock.UtcNow.UtcDateTime;
        MailDraftRow draft;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            // One BEGIN IMMEDIATE transaction for the count, the code draw and the insert: concurrent drafts
            // are serialised, so a code is drawn only from codes nobody holds and the unique index (the
            // backstop) is never hit by the expected race.
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var pending = await db.MailDrafts.CountAsync(d => d.Status == MailDraftStatus.Pending && d.ExpiresAtUtc > now, ct);
            if (pending >= MaxPendingDrafts)
                return Refused($"There are already {pending} drafts waiting for the owner. Nothing new was drafted.");

            var code = await DrawCodeAsync(db, now, ct);
            if (code is null)
                return Refused("Could not allocate a draft code. Nothing was drafted.");

            draft = new MailDraftRow
            {
                Status = MailDraftStatus.Pending,
                Code = code,
                Recipients = string.Join(", ", recipients),
                Subject = subject,
                Body = body,
                InReplyTo = inReplyTo,
                References = references,
                ReplyToMailId = replyToMailId,
                CreatedAtUtc = now,
                ExpiresAtUtc = now + DraftLifetime,
            };
            db.MailDrafts.Add(draft);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        // Show the full draft, then the code in a separate message the body cannot imitate. If the owner
        // cannot see it, it can never be approved knowingly: cancel it.
        var shown = await whatsApp.SendAsync(OwnerJid,
                        MailDraftMessage.Draft(draft.Id, recipients, subject, body, inReplyTo), CancellationToken.None)
                    && await whatsApp.SendAsync(OwnerJid,
                        MailDraftMessage.Instructions(draft.Id, recipients, draft.Code, new DateTimeOffset(draft.ExpiresAtUtc, TimeSpan.Zero)),
                        CancellationToken.None);
        if (!shown)
        {
            await SetDraftStatusAsync(draft.Id, MailDraftStatus.Pending, MailDraftStatus.Cancelled, "the draft could not be shown on WhatsApp");
            await whatsApp.SendAsync(OwnerJid, $"Draft #{draft.Id} was cancelled: it could not be shown to you completely.", CancellationToken.None);
            logger.LogWarning("Mail draft {Id} cancelled: WhatsApp delivery failed.", draft.Id);
            return new OutgoingMailResult(OutgoingMailStatus.Failed,
                $"Draft #{draft.Id} could not be shown to the owner on WhatsApp, so it was cancelled. Nothing was sent.", DraftId: draft.Id);
        }

        logger.LogInformation("Mail draft {Id} created for {Count} recipient(s); waiting for the owner.", draft.Id, recipients.Count);
        return new OutgoingMailResult(OutgoingMailStatus.Drafted,
            $"Draft #{draft.Id} is waiting for the owner's OK on WhatsApp; it expires in 24 hours. Nothing has been sent yet.",
            DraftId: draft.Id);
    }

    /// <summary>
    /// A uniformly random code (cryptographic RNG) among those free: not pending, not used by a draft created
    /// or decided within <see cref="CodeReuseWindow"/>, and outside the reserved year range. Null when none is
    /// left, which takes thousands of drafts in two days.
    /// </summary>
    private static async Task<string?> DrawCodeAsync(ErdaDbContext db, DateTime now, CancellationToken ct)
    {
        var since = now - CodeReuseWindow;
        var used = (await db.MailDrafts
                .Where(d => d.Status == MailDraftStatus.Pending || d.CreatedAtUtc > since || d.DecidedAtUtc > since)
                .Select(d => d.Code)
                .ToListAsync(ct))
            .ToHashSet();
        var free = new List<string>(10_000);
        for (var c = 0; c < 10_000; c++)
        {
            if (c is >= ReservedCodesFrom and <= ReservedCodesTo)
                continue;
            var code = c.ToString("D4");
            if (!used.Contains(code))
                free.Add(code);
        }
        return free.Count == 0 ? null : free[RandomNumberGenerator.GetInt32(free.Count)];
    }

    // ---------------------------------------------------------------------------------------------
    // IMailDraftApprovals
    // ---------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<string?> TryHandleWhatsAppAsync(string? text, CancellationToken ct = default)
    {
        if (!mailOptions.Value.Enabled)
            return null;
        if (!MailDraftCommand.TryParse(text, out var command))
        {
            if (MailDraftCommand.LooksLikeCommand(text))
                return NotUnderstood;

            // A short message with the verb and a pending draft's code that is not the exact command (say
            // "please send 4821"): answered here, never passed on, so the code stays out of the model.
            // Longer text with a pending code goes on to the agent with the code redacted (RedactCodesAsync).
            if (MailDraftCommand.IsShortWithVerb(text))
            {
                var holder = await PendingDraftWithCodeInAsync(text, ct);
                if (holder is not null)
                    return $"This message holds the code of draft #{holder}, but it is not the exact command, so nothing was done " +
                           "and it was not passed to Erda. Reply with only the command from the instructions message: send, a space, " +
                           "and the 4 digits (or discard and the 4 digits).";
            }
            return null;
        }

        var now = clock.UtcNow.UtcDateTime;

        // A command Erda itself wrote is never the owner's decision; if one comes back, the code has leaked
        // to wherever Erda's output came from, so that draft is cancelled.
        if (echoGuard.WasSentByErda(command.Code))
        {
            var leaked = await CancelPendingAsync(d => d.Code == command.Code, "a matching command came from Erda's own output");
            logger.LogWarning("Ignored a draft command that matches Erda's own output; cancelled {Count} draft(s).", leaked.Count);
            return "⚠️ Ignored: that command matches a message Erda itself sent, so it cannot count as your approval." +
                   (leaked.Count > 0 ? $" Draft #{leaked[0]} was cancelled; ask Erda to draft it again." : "");
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var draft = await db.MailDrafts.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Code == command.Code && d.Status == MailDraftStatus.Pending, ct);

        if (draft is null)
        {
            // A real code of a draft that is already settled: say what happened to it. Not a wrong guess.
            var recentSince = now - CodeReuseWindow;
            var settled = await db.MailDrafts.AsNoTracking()
                .Where(d => d.Code == command.Code && d.CreatedAtUtc > recentSince)
                .OrderByDescending(d => d.Id)
                .FirstOrDefaultAsync(ct);
            if (settled is not null)
                return Settled(settled);
            return await WrongCodeAsync();
        }

        if (draft.ExpiresAtUtc <= now)
        {
            await SetDraftStatusAsync(draft.Id, MailDraftStatus.Pending, MailDraftStatus.Expired, null);
            return $"Draft #{draft.Id} expired at {draft.ExpiresAtUtc:yyyy-MM-dd HH:mm} UTC. Nothing was sent.";
        }

        if (command.Verb == MailDraftVerb.Discard)
        {
            var discarded = await db.MailDrafts
                .Where(d => d.Id == draft.Id && d.Status == MailDraftStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.Status, MailDraftStatus.Discarded)
                    .SetProperty(d => d.DecidedAtUtc, now), ct);
            logger.LogInformation("Mail draft {Id} discarded by the owner.", draft.Id);
            return discarded == 1
                ? $"🗑️ Draft #{draft.Id} discarded. Nothing was sent."
                : Settled(await db.MailDrafts.AsNoTracking().FirstAsync(d => d.Id == draft.Id, ct));
        }

        // pending → sending in one statement: a doubled "send" message sends once.
        var claimed = await db.MailDrafts
            .Where(d => d.Id == draft.Id && d.Status == MailDraftStatus.Pending && d.ExpiresAtUtc > now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, MailDraftStatus.Sending)
                .SetProperty(d => d.DecidedAtUtc, now), ct);
        if (claimed != 1)
            return Settled(await db.MailDrafts.AsNoTracking().FirstAsync(d => d.Id == draft.Id, ct));

        var recipients = draft.Recipients.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var send = await SendNowAsync(recipients, draft.Subject, draft.Body, draft.InReplyTo, draft.References, CancellationToken.None);
        if (send.Refusal is not null)
        {
            // Nothing went out: hand the draft back so the owner can try again before it expires.
            await db.MailDrafts
                .Where(d => d.Id == draft.Id && d.Status == MailDraftStatus.Sending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.Status, MailDraftStatus.Pending)
                    .SetProperty(d => d.DecidedAtUtc, (DateTime?)null), CancellationToken.None);
            return $"Draft #{draft.Id} was not sent: {send.Refusal} It stays pending until it expires.";
        }

        var (draftStatus, reply) = send.Result!.Outcome switch
        {
            ProviderSendOutcome.Sent => (MailDraftStatus.Sent,
                $"✅ Draft #{draft.Id} sent to {MailDraftMessage.Visible(draft.Recipients)}."),
            ProviderSendOutcome.Failed => (MailDraftStatus.Failed,
                $"❌ Draft #{draft.Id} was not sent: {send.Result.Detail}."),
            _ => (MailDraftStatus.Unknown,
                $"⚠️ Draft #{draft.Id} may or may not have gone out ({send.Result.Detail}). It will not be resent automatically."),
        };
        await db.MailDrafts
            .Where(d => d.Id == draft.Id && d.Status == MailDraftStatus.Sending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, draftStatus)
                .SetProperty(d => d.SentMailId, send.MailId)
                .SetProperty(d => d.Error, draftStatus == MailDraftStatus.Sent ? null : Truncate(send.Result.Detail)), CancellationToken.None);
        logger.LogInformation("Mail draft {Id} released by the owner: {Outcome}.", draft.Id, draftStatus.ToWire());
        return reply;
    }

    private const string NotUnderstood =
        "That looks like a draft command, but it was not understood. Reply exactly  send 1234  or  discard 1234  with the " +
        "draft's 4-digit code. Nothing was sent.";

    /// <summary>The id of a pending draft whose code appears in <paramref name="text"/> as a standalone token, or null.</summary>
    private async Task<long?> PendingDraftWithCodeInAsync(string? text, CancellationToken ct)
    {
        var tokens = MailDraftCommand.CodeTokens(text);
        if (tokens.Count == 0)
            return null;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.MailDrafts
            .Where(d => d.Status == MailDraftStatus.Pending && tokens.Contains(d.Code))
            .OrderBy(d => d.Id)
            .Select(d => (long?)d.Id)
            .FirstOrDefaultAsync(ct);
    }

    /// <inheritdoc />
    public async Task<string> RedactCodesAsync(string text, CancellationToken ct = default)
    {
        if (!mailOptions.Value.Enabled || string.IsNullOrEmpty(text))
            return text;
        var tokens = MailDraftCommand.CodeTokens(text);
        if (tokens.Count == 0)
            return text;
        List<string> pending;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            pending = await db.MailDrafts
                .Where(d => d.Status == MailDraftStatus.Pending && tokens.Contains(d.Code))
                .Select(d => d.Code)
                .ToListAsync(ct);
        if (pending.Count == 0)
            return text;
        logger.LogInformation("Redacted {Count} pending draft code(s) from a message before it reached the agent.", pending.Count);
        return MailDraftCommand.Redact(text, pending.ToHashSet(), RedactedCode);
    }

    /// <summary>
    /// A code that matches no draft. Five within <see cref="WrongCodeWindow"/> cancel every pending draft:
    /// guessing one of 10,000 codes must not be possible by trying.
    /// </summary>
    private async Task<string> WrongCodeAsync()
    {
        bool trip;
        lock (_wrongGate)
        {
            var now = clock.UtcNow;
            _wrongCodes.RemoveAll(t => t <= now - WrongCodeWindow);
            _wrongCodes.Add(now);
            trip = _wrongCodes.Count >= WrongCodeLimit;
            if (trip)
                _wrongCodes.Clear();
        }

        if (!trip)
            return "No pending draft has that code. Nothing was sent.";

        var cancelled = await CancelPendingAsync(_ => true, "too many wrong codes");
        logger.LogWarning("{Limit} wrong draft codes within {Window}; cancelled {Count} pending draft(s).",
            WrongCodeLimit, WrongCodeWindow, cancelled.Count);
        return $"🔒 {WrongCodeLimit} wrong codes within {WrongCodeWindow.TotalMinutes:0} minutes: all pending drafts were cancelled " +
               $"({cancelled.Count}). Nothing was sent. Ask Erda to draft again if needed.";
    }

    private static string Settled(MailDraftRow draft) => draft.Status switch
    {
        MailDraftStatus.Sent => $"Draft #{draft.Id} was already sent.",
        MailDraftStatus.Sending => $"Draft #{draft.Id} is being sent right now.",
        MailDraftStatus.Discarded => $"Draft #{draft.Id} was discarded. Nothing was sent.",
        MailDraftStatus.Expired => $"Draft #{draft.Id} expired. Nothing was sent.",
        MailDraftStatus.Cancelled => $"Draft #{draft.Id} was cancelled. Nothing was sent.",
        MailDraftStatus.Unknown => $"Draft #{draft.Id} may or may not have gone out; it will not be resent.",
        MailDraftStatus.Failed => $"Draft #{draft.Id} failed to send earlier; it will not be resent.",
        _ => $"Draft #{draft.Id} is still pending.",
    };

    private async Task<List<long>> CancelPendingAsync(System.Linq.Expressions.Expression<Func<MailDraftRow, bool>> filter, string reason)
    {
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        var ids = await db.MailDrafts.Where(d => d.Status == MailDraftStatus.Pending).Where(filter).Select(d => d.Id).ToListAsync();
        if (ids.Count == 0)
            return ids;
        var now = clock.UtcNow.UtcDateTime;
        await db.MailDrafts
            .Where(d => ids.Contains(d.Id) && d.Status == MailDraftStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, MailDraftStatus.Cancelled)
                .SetProperty(d => d.DecidedAtUtc, now)
                .SetProperty(d => d.Error, reason));
        return ids;
    }

    private async Task SetDraftStatusAsync(long id, MailDraftStatus from, MailDraftStatus to, string? error)
    {
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        var now = clock.UtcNow.UtcDateTime;
        await db.MailDrafts
            .Where(d => d.Id == id && d.Status == from)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, to)
                .SetProperty(d => d.DecidedAtUtc, now)
                .SetProperty(d => d.Error, error));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ExpiredDraft>> ExpireDueAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = clock.UtcNow.UtcDateTime;
        var due = await db.MailDrafts
            .Where(d => d.Status == MailDraftStatus.Pending && d.ExpiresAtUtc <= now)
            .Select(d => new ExpiredDraft(d.Id, d.Recipients))
            .ToListAsync(ct);
        if (due.Count == 0)
            return due;
        var ids = due.Select(d => d.Id).ToList();
        await db.MailDrafts
            .Where(d => ids.Contains(d.Id) && d.Status == MailDraftStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, MailDraftStatus.Expired)
                .SetProperty(d => d.DecidedAtUtc, now), ct);
        logger.LogInformation("Expired {Count} unreleased mail draft(s).", due.Count);
        return due;
    }

    /// <inheritdoc />
    public async Task<MailSendSweep> SweepInterruptedSendsAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = clock.UtcNow.UtcDateTime;
        var mails = await db.Mail
            .Where(m => m.Direction == MailDirection.Outbound && m.Status == MailStatus.Sending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, MailStatus.Unknown)
                .SetProperty(m => m.CompletedAtUtc, now)
                .SetProperty(m => m.Error, InterruptedError), ct);
        var drafts = await db.MailDrafts
            .Where(d => d.Status == MailDraftStatus.Sending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, MailDraftStatus.Unknown)
                .SetProperty(d => d.Error, InterruptedError), ct);
        if (mails + drafts > 0)
            logger.LogWarning("Marked {Mails} outbound mail(s) and {Drafts} draft(s) interrupted mid-send as unknown; they are not resent.", mails, drafts);
        return new MailSendSweep(mails, drafts);
    }

    private static OutgoingMailResult Refused(string message) => new(OutgoingMailStatus.Refused, message);

    private static string Truncate(string value) => value.Length > 500 ? value[..500] : value;
}
