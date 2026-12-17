using Erda.Core.Configuration;
using Erda.Core.WhatsApp;
using Microsoft.Extensions.Options;

namespace Erda.Core.Mail;

/// <summary>
/// Background upkeep for outgoing mail, only when the mailbox is enabled. At startup, before the server takes
/// requests, outbound mails and drafts a dead process left mid-send are marked unknown (never resent), and the
/// owner is told. Then, every <see cref="Interval"/>, pending drafts past their 24 hours are expired, with a
/// short notice each.
/// </summary>
public sealed class MailMaintenance(
    IMailDraftApprovals approvals,
    IWhatsAppSender whatsApp,
    IOptions<MailOptions> mailOptions,
    IOptions<WhatsAppOptions> whatsAppOptions,
    ILogger<MailMaintenance> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private MailSendSweep? _swept;

    private string OwnerJid => WhatsAppJid.FromNumber(whatsAppOptions.Value.OwnerNumber);

    /// <summary>Runs the sweep before the host starts serving, so no new send can race it.</summary>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (mailOptions.Value.Enabled)
            _swept = await approvals.SweepInterruptedSendsAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!mailOptions.Value.Enabled)
            return;

        if (_swept is { } s && s.Mails + s.Drafts > 0)
            await whatsApp.SendAsync(OwnerJid,
                $"⚠️ Erda restarted while sending mail: {s.Mails} mail(s) and {s.Drafts} released draft(s) may or may not " +
                "have gone out. They will not be resent automatically.", stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            await RunOnceAsync(stoppingToken);
            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>One expiry pass. Public for tests.</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        try
        {
            foreach (var draft in await approvals.ExpireDueAsync(ct))
                await whatsApp.SendAsync(OwnerJid,
                    $"Draft #{draft.Id} to {MailDraftMessage.Visible(draft.Recipients)} expired after 24 hours. Nothing was sent.", ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning("Mail draft expiry pass failed ({Error}).", ex.GetType().Name);
        }
    }
}
