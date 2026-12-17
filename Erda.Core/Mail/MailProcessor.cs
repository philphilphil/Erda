using Erda.Core.Abstractions;
using Erda.Core.Configuration;
using Erda.Core.Data;
using Erda.Core.Services;
using Erda.Core.WhatsApp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Erda.Core.Mail;

/// <summary>How the processor handles one claimed inbound mail. Decided from fields Erda computed, never from content.</summary>
public enum MailRoute
{
    /// <summary>Verified owner mail, not automated: one fresh full agent turn, answered by mail.</summary>
    OwnerTurn,

    /// <summary>Verified owner mail that is automated: stored and skipped, no turn and no reply; a one-line
    /// notice at most once per <see cref="MailProcessor.OwnerSkipNoticeWindow"/>.</summary>
    SkipAutomatedOwner,

    /// <summary>Verified owner mail too complex to read (see <see cref="MailLimits.MaxMimeParts"/>): no turn on an
    /// empty body; the owner is told instead.</summary>
    SkipTooComplexOwner,

    /// <summary>A bounce (empty envelope sender) not from the owner: a short notice only.</summary>
    Bounce,

    /// <summary>Anything else, including unverified "owner" mail and automated mail: a tool-free summary to the owner.</summary>
    ThirdPartySummary,
}

/// <summary>
/// Drains the inbound mail queue (the <c>Mail</c> rows), one mail at a time. Registered only when
/// <c>Mail:Enabled</c>.
/// <list type="bullet">
/// <item>At startup, before the first claim, rows a dead process left <c>processing</c> are failed (never
/// re-run: a turn may already have acted) and the owner is told on WhatsApp.</item>
/// <item>Verified owner mail runs ONE fresh full <c>erda</c> turn (never the live WhatsApp session), bound
/// to shutdown and to <see cref="TurnTimeout"/>, and the reply is mailed back to the owner, threaded. A
/// failure, an empty reply or a failed send is reported on WhatsApp; the turn is never re-run.</item>
/// <item>Everything else never reaches the agent, its tools or <see cref="IMailOutbox"/>: one
/// <see cref="IReasoner"/> call without tools or web search summarises it as delimited untrusted data, and the
/// summary goes to the owner straight through <see cref="IWhatsAppSender"/>. At most
/// <see cref="MaxNoticesPerWindow"/> such notices per rolling <see cref="NoticeWindow"/>, counted from the
/// DB so the limit survives restarts; beyond it mail is stored only, with one notice per window.</item>
/// <item>Automated mail never gets a turn or a reply: owner automated mail is skipped with a one-line notice
/// (at most one per <see cref="OwnerSkipNoticeWindow"/>, so a mail loop cannot flood WhatsApp), bounces get a
/// short notice, other automated mail (receipts, notifications) the normal summary.</item>
/// <item>Owner mail too complex to read gets no turn (it would run on an empty body); the owner is told.</item>
/// </list>
/// Logs and activity entries carry ids, routes and outcomes only, never mail content.
/// </summary>
public sealed class MailProcessor(
    IMailStore store,
    MailWorkSignal signal,
    IAgentResponder responder,
    IReasoner reasoner,
    IMailOutbox outbox,
    IWhatsAppSender whatsApp,
    CurrentTimeContext timeContext,
    IActivityRecorder recorder,
    IDbContextFactory<ErdaDbContext> dbFactory,
    IOptions<MailOptions> mailOptions,
    IOptions<WhatsAppOptions> whatsAppOptions,
    IClock clock,
    ILogger<MailProcessor> logger) : BackgroundService
{
    /// <summary>How often the queue is checked without a wake-up signal.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);

    /// <summary>Upper bound on an owner-mail turn. A turn cut off here is reported, not re-run.</summary>
    public static readonly TimeSpan DefaultTurnTimeout = TimeSpan.FromMinutes(15);

    /// <summary>Upper bound on a summary call; past it the owner gets the notice without a summary.</summary>
    public static readonly TimeSpan DefaultSummaryTimeout = TimeSpan.FromMinutes(3);

    /// <summary>The rolling window of the third-party notice limit.</summary>
    public static readonly TimeSpan NoticeWindow = TimeSpan.FromHours(1);

    /// <summary>Third-party notices (summaries and bounce notices) per <see cref="NoticeWindow"/>.</summary>
    public const int MaxNoticesPerWindow = 20;

    /// <summary>The rolling window of the automated-owner-mail notice: at most one per window.</summary>
    public static readonly TimeSpan OwnerSkipNoticeWindow = TimeSpan.FromHours(1);

    /// <summary>The <see cref="MailRow.Note"/> on a mail stored only because of the limit. Display only.</summary>
    public const string RateLimitedNote = "stored only: more than 20 mails from others in an hour";

    /// <summary>Shortened by tests.</summary>
    public TimeSpan TurnTimeout { get; init; } = DefaultTurnTimeout;

    /// <inheritdoc cref="TurnTimeout"/>
    public TimeSpan SummaryTimeout { get; init; } = DefaultSummaryTimeout;

    private string OwnerJid => WhatsAppJid.FromNumber(whatsAppOptions.Value.OwnerNumber);

    /// <summary>The route for a claimed inbound row. Fails closed: only verified, non-automated owner mail gets a turn.</summary>
    public static MailRoute Route(MailRow row)
    {
        if (row.Direction == MailDirection.Inbound && row.Trust == MailTrust.Owner)
            return row.Automated ? MailRoute.SkipAutomatedOwner
                : row.TooComplex ? MailRoute.SkipTooComplexOwner
                : MailRoute.OwnerTurn;
        return row.EnvelopeFrom.Length == 0 ? MailRoute.Bounce : MailRoute.ThirdPartySummary;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!mailOptions.Value.Enabled)
            return;

        if (!await StartupSweepAsync(stoppingToken))
            return;

        while (!stoppingToken.IsCancellationRequested)
        {
            await DrainAsync(stoppingToken);
            try
            {
                await signal.WaitAsync(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// The startup sweep, retried until it succeeds: no row is claimed before it has run, so a row a dead
    /// process left mid-turn can never be picked up again. Tells the owner which mails were interrupted.
    /// False only when shutdown came first. Public for tests.
    /// </summary>
    public async Task<bool> StartupSweepAsync(CancellationToken ct)
    {
        while (true)
        {
            try
            {
                store.DeleteStaleTempFiles();
                var interrupted = await store.SweepInterruptedAsync(ct);
                if (interrupted.Count > 0)
                {
                    recorder.Record("mail", $"{interrupted.Count} mail(s) interrupted by a restart marked failed",
                        new { ids = interrupted });
                    await NotifyOwnerAsync(MailPrompts.InterruptedNotice(interrupted), ct);
                }
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Mail startup sweep failed ({Error}); retrying before any mail is handled.", ex.GetType().Name);
                try { await Task.Delay(PollInterval, ct); }
                catch (OperationCanceledException) { return false; }
            }
        }
    }

    /// <summary>Claims and handles pending mail until none is left. Never throws except on shutdown. Public for tests.</summary>
    public async Task DrainAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            MailRow? row;
            try
            {
                row = await store.ClaimNextAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Could not claim the next mail ({Error}); trying again later.", ex.GetType().Name);
                return;
            }
            if (row is null)
                return;

            await HandleClaimedAsync(row, ct);
        }
    }

    /// <summary>
    /// Handles one claimed row. One bad mail never stops the loop: anything unexpected fails the row (it
    /// is never retried) and the owner is told. A shutdown mid-handling leaves the row <c>processing</c>, so
    /// the next startup's sweep fails it and tells the owner.
    /// </summary>
    private async Task HandleClaimedAsync(MailRow row, CancellationToken ct)
    {
        var route = Route(row);
        logger.LogInformation("Handling inbound mail {Id}: route={Route}.", row.Id, route);
        try
        {
            switch (route)
            {
                case MailRoute.OwnerTurn:
                    await HandleOwnerAsync(row, ct);
                    break;
                case MailRoute.SkipAutomatedOwner:
                    await SkipAutomatedOwnerAsync(row, ct);
                    break;
                case MailRoute.SkipTooComplexOwner:
                    await FinishAsync(row.Id, MailStatus.Skipped, null, note: "your mail was too complex to read, so no turn ran",
                        skip: MailSkipReason.TooComplex);
                    recorder.Record("mail", $"Mail #{row.Id}: owner mail too complex to read, not run", new { row.Id });
                    await NotifyOwnerAsync(MailPrompts.TooComplexOwnerNotice(row), CancellationToken.None);
                    break;
                case MailRoute.Bounce:
                case MailRoute.ThirdPartySummary:
                    await HandleThirdPartyAsync(row, route, ct);
                    break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.LogWarning("Shutdown while handling mail {Id}; the next startup marks it failed.", row.Id);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Handling mail {Id} failed ({Error}); it is marked failed and not retried.", row.Id, ex.GetType().Name);
            await SafeFailAsync(row.Id, $"handling failed: {ex.GetType().Name}");
            recorder.Record("mail", $"Mail #{row.Id}: handling failed", new { row.Id, error = ex.GetType().Name });
            await NotifyOwnerAsync(MailPrompts.HandlingFailedNotice(row.Id, ex.GetType().Name), CancellationToken.None);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Owner mail
    // ---------------------------------------------------------------------------------------------

    private async Task HandleOwnerAsync(MailRow row, CancellationToken ct)
    {
        List<ChatMessage> messages =
        [
            timeContext.Message(),
            new(ChatRole.User, MailPrompts.OwnerContext(row)),
            new(ChatRole.User, MailPrompts.OwnerMail(row)),
        ];

        AgentReply reply;
        using (var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            turnCts.CancelAfter(TurnTimeout);
            try
            {
                reply = await responder.RunOnceAsync(messages, turnCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // shutdown: left processing, failed and reported by the next startup's sweep
            }
            catch (OperationCanceledException)
            {
                await OwnerFailedAsync(row, "turn timed out",
                    $"the turn ran longer than {TurnTimeout.TotalMinutes:0} minutes and was stopped.", null);
                return;
            }
            catch (Exception ex)
            {
                await OwnerFailedAsync(row, $"turn failed: {ex.GetType().Name}", $"the agent turn failed ({ex.GetType().Name}).", null);
                return;
            }
        }

        if (reply.IsUpstreamFailure)
        {
            await OwnerFailedAsync(row, "the model returned nothing", "the model returned nothing (it may be overloaded).", null);
            return;
        }
        var text = reply.Text.Trim();
        if (text.Length == 0)
        {
            await OwnerFailedAsync(row, "empty reply", "the turn ended without a text reply.", null);
            return;
        }

        // The turn is over: the send is not torn down by a shutdown that starts now.
        var result = await outbox.SendAsync(
            new OutgoingMail([mailOptions.Value.OwnerAddress], MailText.ReplySubject(row.Subject), text, row.Id),
            CancellationToken.None);

        switch (result.Status)
        {
            case OutgoingMailStatus.Sent:
                await store.CompleteAsync(row.Id, MailStatus.Done, ct: CancellationToken.None);
                logger.LogInformation("Mail {Id}: owner turn answered by mail {Reply}.", row.Id, result.MailId);
                recorder.Record("mail", $"Mail #{row.Id}: answered the owner by mail",
                    new { row.Id, replyMailId = result.MailId, reply.ToolsUsed });
                break;
            case OutgoingMailStatus.Unknown:
                // The outbox has already told the owner; do not repeat it, and never resend.
                await SafeFailAsync(row.Id, $"the reply (mail #{result.MailId}) may or may not have been sent");
                logger.LogWarning("Mail {Id}: the reply's send outcome is unknown.", row.Id);
                recorder.Record("mail", $"Mail #{row.Id}: reply outcome unknown", new { row.Id, replyMailId = result.MailId });
                break;
            default:
                await OwnerFailedAsync(row, $"reply not sent: {result.Status}", $"the reply could not be mailed ({result.Message})", text);
                break;
        }
    }

    /// <summary>
    /// Automated owner mail gets no turn and no reply, but the owner should not wonder where it went: a
    /// one-line notice, at most one per <see cref="OwnerSkipNoticeWindow"/>, counted from the DB so a mail
    /// loop cannot flood WhatsApp, also across restarts.
    /// </summary>
    private async Task SkipAutomatedOwnerAsync(MailRow row, CancellationToken ct)
    {
        var since = clock.UtcNow.UtcDateTime - OwnerSkipNoticeWindow;
        bool noticeSentRecently;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            noticeSentRecently = await db.Mail.AnyAsync(m =>
                m.Direction == MailDirection.Inbound && m.SkipReason == MailSkipReason.AutomatedOwner
                && m.LimitedNoticeSent && m.CompletedAtUtc > since, ct);

        await FinishAsync(row.Id, MailStatus.Skipped, null, note: "automated mail from you: stored, not run",
            skip: MailSkipReason.AutomatedOwner, limitedNoticeSent: !noticeSentRecently);
        recorder.Record("mail", $"Mail #{row.Id}: automated mail from the owner stored, not answered", new { row.Id });
        if (!noticeSentRecently)
            await NotifyOwnerAsync(MailPrompts.AutomatedOwnerNotice(row, OwnerSkipNoticeWindow), CancellationToken.None);
    }

    private async Task OwnerFailedAsync(MailRow row, string error, string what, string? reply)
    {
        logger.LogWarning("Mail {Id}: owner turn not answered ({Reason}).", row.Id, error);
        await SafeFailAsync(row.Id, error);
        recorder.Record("mail", $"Mail #{row.Id}: owner mail not answered ({error})", new { row.Id });
        await NotifyOwnerAsync(MailPrompts.OwnerFailureNotice(row, what, reply), CancellationToken.None);
    }

    // ---------------------------------------------------------------------------------------------
    // Everyone else
    // ---------------------------------------------------------------------------------------------

    private async Task HandleThirdPartyAsync(MailRow row, MailRoute route, CancellationToken ct)
    {
        if (await RateLimitedAsync(row, ct))
            return;

        string notice;
        string? summary = null;
        if (route == MailRoute.Bounce)
        {
            notice = MailPrompts.BounceNotice(row);
        }
        else
        {
            string? reason = null;
            if (row.TooComplex)
                reason = $"the mail is too complex to read (more than {MailLimits.MaxMimeParts:N0} MIME parts)";
            else if (!MailPrompts.HasText(row))
                reason = "the mail has no readable text";
            else
                (summary, reason) = await SummarizeAsync(row, ct);
            notice = MailPrompts.ThirdPartyNotice(row, summary, reason);
        }

        var delivered = await NotifyOwnerAsync(notice, CancellationToken.None);
        if (delivered)
        {
            await store.CompleteAsync(row.Id, MailStatus.Done, summary, CancellationToken.None);
            recorder.Record("mail", $"Mail #{row.Id}: {(route == MailRoute.Bounce ? "bounce" : "mail from someone else")} announced to the owner",
                new { row.Id, summarized = summary is not null, row.UnverifiedOwner, row.Automated });
        }
        else
        {
            // Keep the summary for read_email and the panel even though the owner was not told.
            await FinishAsync(row.Id, MailStatus.Failed, summary, error: "the WhatsApp notice could not be delivered");
            recorder.Record("mail", $"Mail #{row.Id}: the WhatsApp notice could not be delivered", new { row.Id });
        }
    }

    /// <summary>One tool-free, search-free reasoner call. Never throws except on shutdown; a failure is a reason.</summary>
    private async Task<(string? Summary, string? Reason)> SummarizeAsync(MailRow row, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(SummaryTimeout);
        try
        {
            var prompt = MailPrompts.SummaryPrompt(row, MailPrompts.NewMarker());
            var text = (await reasoner.ReasonAsync(prompt, webSearch: false, cts.Token, logLabel: "mail summary")).Trim();
            if (text.Length == 0)
                return (null, "the summary came back empty");
            return (MailText.Cap(text, MailPrompts.MaxSummaryChars), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Mail {Id}: the summary call timed out.", row.Id);
            return (null, "the summary took too long");
        }
        catch (Exception ex)
        {
            logger.LogWarning("Mail {Id}: the summary call failed ({Error}).", row.Id, ex.GetType().Name);
            return (null, "the summary failed");
        }
    }

    /// <summary>
    /// Enforces <see cref="MaxNoticesPerWindow"/> from the DB, so it holds across restarts: the count is the
    /// non-owner mails announced (status <c>done</c>) in the last <see cref="NoticeWindow"/>. Over it, the
    /// mail is stored only, and the owner hears about it once per window.
    /// </summary>
    private async Task<bool> RateLimitedAsync(MailRow row, CancellationToken ct)
    {
        var since = clock.UtcNow.UtcDateTime - NoticeWindow;
        bool alreadyNotified;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var announced = await db.Mail.CountAsync(m =>
                m.Direction == MailDirection.Inbound && m.Trust == MailTrust.ThirdParty
                && m.Status == MailStatus.Done && m.CompletedAtUtc > since, ct);
            if (announced < MaxNoticesPerWindow)
                return false;
            alreadyNotified = await db.Mail.AnyAsync(m =>
                m.Direction == MailDirection.Inbound && m.SkipReason == MailSkipReason.RateLimited
                && m.LimitedNoticeSent && m.CompletedAtUtc > since, ct);
        }

        await FinishAsync(row.Id, MailStatus.Skipped, null, note: RateLimitedNote,
            skip: MailSkipReason.RateLimited, limitedNoticeSent: !alreadyNotified);
        logger.LogInformation("Mail {Id}: stored only, the notice limit is reached.", row.Id);
        recorder.Record("mail", $"Mail #{row.Id}: stored only (more than {MaxNoticesPerWindow} mails from others in an hour)", new { row.Id });
        if (!alreadyNotified)
            await NotifyOwnerAsync(MailPrompts.RateLimitNotice(MaxNoticesPerWindow, NoticeWindow), CancellationToken.None);
        return true;
    }

    // ---------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Finishes a claimed row for the cases <see cref="IMailStore"/> has no method for: a skip with its
    /// reason and a neutral note (appended to any intake note, never replacing it), and a failed notice whose
    /// summary is still worth keeping (<paramref name="error"/>, for failures only).
    /// </summary>
    private async Task FinishAsync(long id, MailStatus status, string? summary, string? note = null, string? error = null,
        MailSkipReason? skip = null, bool limitedNoticeSent = false)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
            var now = clock.UtcNow.UtcDateTime;
            await db.Mail
                .Where(m => m.Id == id && m.Direction == MailDirection.Inbound && m.Status == MailStatus.Processing)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.Status, status)
                    .SetProperty(m => m.Summary, summary)
                    .SetProperty(m => m.Note, m => note == null ? m.Note : m.Note == null ? note : m.Note + "; " + note)
                    .SetProperty(m => m.Error, error)
                    .SetProperty(m => m.SkipReason, skip)
                    .SetProperty(m => m.LimitedNoticeSent, limitedNoticeSent)
                    .SetProperty(m => m.CompletedAtUtc, now));
        }
        catch (Exception ex)
        {
            logger.LogWarning("Could not finish mail {Id} ({Error}); a restart will mark it failed.", id, ex.GetType().Name);
        }
    }

    private async Task SafeFailAsync(long id, string error)
    {
        try
        {
            await store.FailAsync(id, error, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Could not mark mail {Id} failed ({Error}); a restart will.", id, ex.GetType().Name);
        }
    }

    /// <summary>Sends a notice to the owner. Never throws (the sender never does); false when not delivered.</summary>
    private async Task<bool> NotifyOwnerAsync(string text, CancellationToken ct)
    {
        var jid = OwnerJid;
        if (string.IsNullOrEmpty(jid))
        {
            logger.LogWarning("Mail notice not sent: the WhatsApp owner number is not configured.");
            return false;
        }
        var sent = await whatsApp.SendAsync(jid, text, ct);
        if (!sent)
            logger.LogWarning("Mail notice not delivered: the WhatsApp bridge did not accept it.");
        return sent;
    }
}
