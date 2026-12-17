using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Erda.Core.Configuration;
using Microsoft.Extensions.Options;

namespace Erda.Core.Mail;

/// <summary>What one call to the provider amounted to.</summary>
public enum ProviderSendOutcome
{
    /// <summary>Cloudflare answered <c>success: true</c> with every recipient in <c>delivered</c> or <c>queued</c>.</summary>
    Sent,

    /// <summary>Definitely not sent: Cloudflare refused the request, or it never left this host.</summary>
    Failed,

    /// <summary>May or may not have gone out: a timeout, a dropped connection, a 5xx, an unreadable answer, or a
    /// partial result. Never retried automatically, since a retry could send it twice.</summary>
    Unknown,
}

/// <param name="From">Erda's address (always <see cref="MailOptions.Address"/>).</param>
/// <param name="To">Plain recipient addresses, already validated.</param>
/// <param name="Headers">Threading headers only (<c>In-Reply-To</c>, <c>References</c>).</param>
public sealed record ProviderSendRequest(
    string From,
    IReadOnlyList<string> To,
    string Subject,
    string Text,
    IReadOnlyDictionary<string, string> Headers);

/// <param name="Detail">A short reason for the log and the owner: an HTTP status and Cloudflare's error code,
/// never the token or mail content.</param>
public sealed record ProviderSendResult(ProviderSendOutcome Outcome, string? MessageId, string Detail);

/// <summary>
/// The Cloudflare Email Sending client. Like <c>WhatsAppSender</c> it never throws: every outcome, including
/// cancellation, comes back as a <see cref="ProviderSendResult"/>. Only <c>MailOutbox</c> may call it; it
/// owns the daily cap, the recipient rules and the outbound rows.
/// </summary>
public interface IMailSendClient
{
    Task<ProviderSendResult> SendAsync(ProviderSendRequest request, CancellationToken ct = default);
}

/// <summary>
/// <c>POST https://api.cloudflare.com/client/v4/accounts/{id}/email/sending/send</c> with a Bearer token.
/// The body carries <c>from: {address, name}</c>, <c>to</c>, <c>subject</c>, <c>text</c>, an <c>html</c> part that
/// is only the HTML-encoded text, and <c>headers</c> for threading.
/// <para>
/// Classification is deliberately pessimistic. A 4xx, or a failure before the connection was established
/// (DNS, TLS), is <see cref="ProviderSendOutcome.Failed"/>. Everything that might have reached Cloudflare
/// without a clear answer is <see cref="ProviderSendOutcome.Unknown"/>: a timeout, a dropped connection, a
/// 5xx, a 2xx without <c>success: true</c>, or a 2xx that does not list every recipient as delivered or queued.
/// </para>
/// </summary>
public sealed class CloudflareMailClient(
    HttpClient http,
    IOptions<MailOptions> options,
    ILogger<CloudflareMailClient> logger) : IMailSendClient
{
    /// <summary>The From display name on every mail.</summary>
    public const string SenderName = "Erda";

    /// <summary>The client's timeout; set on the typed client in DI.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task<ProviderSendResult> SendAsync(ProviderSendRequest request, CancellationToken ct = default)
    {
        var o = options.Value;
        if (string.IsNullOrWhiteSpace(o.CloudflareAccountId) || string.IsNullOrWhiteSpace(o.SendApiToken))
            return new ProviderSendResult(ProviderSendOutcome.Failed, null, "mail sending is not configured");

        var url = $"https://api.cloudflare.com/client/v4/accounts/{Uri.EscapeDataString(o.CloudflareAccountId.Trim())}/email/sending/send";
        var body = new SendBody(
            From: new SenderAddress(request.From, SenderName),
            To: request.To,
            Subject: request.Subject,
            Text: request.Text,
            Html: TextToHtml(request.Text),
            Headers: request.Headers.Count == 0 ? null : request.Headers);

        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(body, options: Json),
            };
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", o.SendApiToken.Trim());

            // Awaited inside the request's using scope: an unawaited send would dispose the body first.
            using var response = await http.SendAsync(message, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            return Classify(response.StatusCode, text, request.To);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.NameResolutionError
                                                  or HttpRequestError.SecureConnectionError
                                                  or HttpRequestError.ProxyTunnelError)
        {
            // Nothing reached Cloudflare.
            return Log(new ProviderSendResult(ProviderSendOutcome.Failed, null, $"could not reach Cloudflare ({ex.HttpRequestError})"));
        }
        catch (HttpRequestException ex)
        {
            return Log(new ProviderSendResult(ProviderSendOutcome.Unknown, null, $"connection failed mid-request ({ex.HttpRequestError})"));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Log(new ProviderSendResult(ProviderSendOutcome.Unknown, null, "cancelled while sending (shutdown)"));
        }
        catch (OperationCanceledException)
        {
            return Log(new ProviderSendResult(ProviderSendOutcome.Unknown, null, "timed out waiting for Cloudflare"));
        }
        catch (Exception ex)
        {
            return Log(new ProviderSendResult(ProviderSendOutcome.Unknown, null, $"unexpected error ({ex.GetType().Name})"));
        }
    }

    /// <summary>Turns Cloudflare's answer into an outcome. Public for tests.</summary>
    public static ProviderSendResult Classify(HttpStatusCode status, string? body, IReadOnlyList<string> recipients)
    {
        var code = (int)status;
        Envelope? envelope = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(body))
                envelope = JsonSerializer.Deserialize<Envelope>(body, Json);
        }
        catch (JsonException)
        {
            // handled below as an unreadable answer
        }
        var errors = envelope?.Errors is { Count: > 0 } e
            ? string.Join("; ", e.Select(x => $"{x.Code} {x.Message}".Trim()))
            : null;

        if (code is >= 400 and < 500)
            return new ProviderSendResult(ProviderSendOutcome.Failed, null, $"Cloudflare refused it (HTTP {code}{(errors is null ? "" : ": " + errors)})");
        if (code >= 500 || code < 200 || code >= 300)
            return new ProviderSendResult(ProviderSendOutcome.Unknown, null, $"Cloudflare answered HTTP {code}{(errors is null ? "" : ": " + errors)}");
        if (envelope is null)
            return new ProviderSendResult(ProviderSendOutcome.Unknown, null, $"unreadable answer from Cloudflare (HTTP {code})");
        if (envelope.Success != true || envelope.Result is null)
            return new ProviderSendResult(ProviderSendOutcome.Unknown, null, $"Cloudflare did not confirm success{(errors is null ? "" : ": " + errors)}");

        var accepted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in envelope.Result.Delivered ?? []) accepted.Add(a);
        foreach (var a in envelope.Result.Queued ?? []) accepted.Add(a);
        var missing = recipients.Count(r => !accepted.Contains(r));
        if (missing == 0)
            return new ProviderSendResult(ProviderSendOutcome.Sent, envelope.Result.MessageId, "sent");

        var refused = (envelope.Result.PermanentBounces?.Count ?? 0) + (envelope.Result.SuppressedRecipients?.Count ?? 0);
        return missing == recipients.Count && refused >= recipients.Count
            ? new ProviderSendResult(ProviderSendOutcome.Failed, envelope.Result.MessageId,
                "every recipient bounced or is on Cloudflare's suppression list")
            : new ProviderSendResult(ProviderSendOutcome.Unknown, envelope.Result.MessageId,
                $"Cloudflare accepted it for {recipients.Count - missing} of {recipients.Count} recipient(s)");
    }

    /// <summary>The HTML part: the plain text, HTML-encoded, with its line breaks kept. No markup from the text survives.</summary>
    public static string TextToHtml(string text) =>
        "<div style=\"white-space:pre-wrap\">" + WebUtility.HtmlEncode(text) + "</div>";

    private ProviderSendResult Log(ProviderSendResult result)
    {
        logger.LogWarning("Cloudflare mail send: {Outcome} ({Detail}).", result.Outcome, result.Detail);
        return result;
    }

    private sealed record SenderAddress(string Address, string Name);

    private sealed record SendBody(
        SenderAddress From,
        IReadOnlyList<string> To,
        string Subject,
        string Text,
        string Html,
        IReadOnlyDictionary<string, string>? Headers);

    private sealed class Envelope
    {
        public bool? Success { get; set; }
        public List<ApiError>? Errors { get; set; }
        public SendResult? Result { get; set; }
    }

    private sealed class ApiError
    {
        public int Code { get; set; }
        public string? Message { get; set; }
    }

    private sealed class SendResult
    {
        [JsonPropertyName("message_id")] public string? MessageId { get; set; }
        public List<string>? Delivered { get; set; }
        [JsonPropertyName("permanent_bounces")] public List<string>? PermanentBounces { get; set; }
        public List<string>? Queued { get; set; }
        [JsonPropertyName("suppressed_recipients")] public List<string>? SuppressedRecipients { get; set; }
    }
}
