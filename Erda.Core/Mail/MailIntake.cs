using System.Security.Cryptography;
using System.Text;
using Erda.Core.Configuration;
using Erda.Core.Services;
using Erda.Core.WhatsApp;
using Microsoft.Extensions.Options;

namespace Erda.Core.Mail;

/// <summary>
/// The host-agnostic half of <c>POST /email/inbound</c>: authenticates the Worker's bearer secret and hands
/// the raw message to <see cref="IMailStore"/>, then wakes the processor. HTTP concerns (status codes,
/// request-size limits, headers) stay in the endpoint, like <c>UploadIntake</c>. When the store refuses mail
/// for now (low disk, third-party budget), the owner hears about it on WhatsApp, at most once per
/// <see cref="NoticeInterval"/> per reason, so a Worker retrying every few minutes cannot flood the chat.
/// </summary>
public sealed class MailIntake(
    IOptions<MailOptions> options,
    IMailStore store,
    MailWorkSignal signal,
    IWhatsAppSender whatsApp,
    IOptions<WhatsAppOptions> whatsAppOptions,
    IClock clock)
{
    /// <summary>The least time between two notices for the same refusal reason.</summary>
    public static readonly TimeSpan NoticeInterval = TimeSpan.FromDays(1);

    private readonly Lock _noticeGate = new();
    private readonly Dictionary<MailIngestOutcome, DateTimeOffset> _lastNotice = [];

    /// <summary>
    /// Constant-time check of an <c>Authorization: Bearer &lt;secret&gt;</c> header against
    /// <see cref="MailOptions.InboundSecret"/>. False when the secret is unset (defence in depth: the route is
    /// not even mapped then), when the header is missing, or when the scheme or token does not match.
    /// </summary>
    public bool IsAuthorized(string? authorizationHeader)
    {
        var secret = options.Value.InboundSecret;
        if (string.IsNullOrEmpty(secret))
            return false;

        const string scheme = "Bearer ";
        if (string.IsNullOrEmpty(authorizationHeader) ||
            !authorizationHeader.StartsWith(scheme, StringComparison.Ordinal))
            return false;

        var provided = Encoding.UTF8.GetBytes(authorizationHeader[scheme.Length..].Trim());
        var expected = Encoding.UTF8.GetBytes(secret);
        return provided.Length == expected.Length && CryptographicOperations.FixedTimeEquals(provided, expected);
    }

    /// <summary>
    /// Store the raw message (see <see cref="IMailStore.StoreInboundAsync"/>) and, when it is new, wake the
    /// processor. Assumes the caller has already authorized the request. <paramref name="envelopeEncoding"/>
    /// is the <c>X-Envelope-Encoding</c> header: <c>percent</c> means both envelope values are percent-encoded
    /// UTF-8 (see <see cref="DecodeEnvelope"/>); anything else, or absent, means both are taken verbatim.
    /// </summary>
    public async Task<MailIngestResult> IngestAsync(
        long? declaredLength, Stream body, string? envelopeFrom, string? envelopeTo, string? envelopeEncoding = null,
        CancellationToken ct = default)
    {
        var percent = string.Equals(envelopeEncoding?.Trim(), "percent", StringComparison.OrdinalIgnoreCase);
        var result = await store.StoreInboundAsync(
            body, declaredLength, DecodeEnvelope(envelopeFrom, percent), DecodeEnvelope(envelopeTo, percent), ct);
        if (result.Outcome == MailIngestOutcome.Accepted)
            signal.Notify();
        else if (result.Outcome is MailIngestOutcome.LowDisk or MailIngestOutcome.OverBudget)
            await NotifyOwnerOnceAsync(result.Outcome);
        return result;
    }

    private async Task NotifyOwnerOnceAsync(MailIngestOutcome outcome)
    {
        var now = clock.UtcNow;
        lock (_noticeGate)
        {
            if (_lastNotice.TryGetValue(outcome, out var last) && now - last < NoticeInterval)
                return;
            _lastNotice[outcome] = now;
        }
        var jid = WhatsAppJid.FromNumber(whatsAppOptions.Value.OwnerNumber);
        if (jid.Length == 0)
            return;
        var text = outcome == MailIngestOutcome.LowDisk
            ? $"⚠️ Erda's disk has less than {MailLimits.MinFreeDiskBytes / (1024 * 1024 * 1024)} GB free, so incoming mail is not " +
              "being stored. Cloudflare keeps it and retries for up to 7 days; free some space. (At most one such notice a day.)"
            : $"⏸️ More than {MailLimits.ThirdPartyDailyBudgetBytes / (1024 * 1024)} MB of mail from other people arrived within 24 hours. " +
              "Further mail from others is held by Cloudflare and retried for up to 7 days; your own mail still comes through. " +
              "(At most one such notice a day.)";
        await whatsApp.SendAsync(jid, text, CancellationToken.None);
    }

    /// <summary>
    /// Decode one envelope value. HTTP header values are ASCII, so the Worker percent-encodes both values
    /// (<c>encodeURIComponent</c>) whenever either holds anything else, and says so with
    /// <c>X-Envelope-Encoding: percent</c>. A malformed sequence is left as it is and never fails the
    /// request: envelope values are metadata only, never part of the owner check, and a 400 would make the
    /// Worker drop the mail for good. Control characters are stripped afterwards by the store.
    /// </summary>
    public static string? DecodeEnvelope(string? value, bool percentEncoded)
    {
        if (!percentEncoded || string.IsNullOrEmpty(value))
            return value;
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (Exception)
        {
            return value;
        }
    }
}
