using Erda.Core.Configuration;
using Erda.Core.Mail;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace Erda.Server.Mail;

/// <summary>
/// Maps <c>POST /email/inbound</c>, where the Cloudflare Email Routing Worker delivers each received mail as
/// raw RFC 5322 bytes. The wire contract the Worker relies on:
/// <list type="bullet">
/// <item><c>Authorization: Bearer &lt;Mail:InboundSecret&gt;</c>, checked before the body is read; else 401.
/// The <c>CF-Access-Client-*</c> headers are for Cloudflare Access and ignored here.</item>
/// <item><c>X-Envelope-From</c> / <c>X-Envelope-To</c>: the SMTP envelope; an empty From is a bounce. With
/// <c>X-Envelope-Encoding: percent</c> both are percent-encoded UTF-8. Metadata only: an odd value is
/// stored as best it can be and never causes a 400, which the Worker would treat as permanent.</item>
/// <item>Exactly <c>202</c> with <c>{"status":"accepted"}</c> or <c>{"status":"duplicate"}</c>, and only once the
/// raw mail and its row are durably stored. 400 for an empty body, 413 above 26 MiB (the stated limit is
/// 25 MiB; the slack absorbs headers Cloudflare may add after counting, with or without Content-Length),
/// 503 for anything transient, including a disk short of space and third-party mail over its daily budget.
/// The Worker retries everything that is not a 202.</item>
/// </list>
/// Not mapped when <c>Mail:Enabled</c> is false, like <c>/upload</c>.
/// </summary>
public static class MailEndpoints
{
    public const string InboundPath = "/email/inbound";

    public static void MapMailInbound(this WebApplication app)
    {
        var mail = app.Services.GetRequiredService<IOptions<MailOptions>>().Value;
        var whatsApp = app.Services.GetRequiredService<IOptions<WhatsAppOptions>>().Value;
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Mail");

        if (!mail.Enabled)
        {
            log.LogInformation("Mailbox disabled (Mail:Enabled=false); POST {Path} not mapped.", InboundPath);
            return;
        }

        // Summaries, replies and draft approvals all go over WhatsApp. Fail fast at startup rather than
        // accept mail we can never act on.
        if (!whatsApp.Enabled)
            throw new InvalidOperationException(
                "Mail:Enabled=true requires WhatsApp:Enabled=true: mail summaries, reply notices and the release " +
                "codes for drafts are delivered over WhatsApp. Enable WhatsApp or set Mail__Enabled=false.");

        log.LogInformation("Mailbox enabled; mapping POST {Path}.", InboundPath);

        app.MapPost(InboundPath, async (HttpRequest request, MailIntake intake, ILoggerFactory lf, CancellationToken ct) =>
        {
            var inLog = lf.CreateLogger("MailInbound");

            // Authenticate before touching the body. No drain on 401: an unauthenticated caller gets
            // nothing read on its behalf.
            if (!intake.IsAuthorized(request.Headers.Authorization.ToString()))
                return Results.Json(new { error = "unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);

            // Kestrel's own cap just above ours, so its limit never fires first and our bounded read decides.
            var sizeFeature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (sizeFeature is { IsReadOnly: false })
                sizeFeature.MaxRequestBodySize = MailLimits.MaxIntakeBytes + 64 * 1024;

            try
            {
                var result = await intake.IngestAsync(
                    request.ContentLength,
                    request.Body,
                    request.Headers["X-Envelope-From"].ToString(),
                    request.Headers["X-Envelope-To"].ToString(),
                    request.Headers["X-Envelope-Encoding"].ToString(),
                    ct);

                return result.Outcome switch
                {
                    MailIngestOutcome.Accepted => Results.Json(new { status = "accepted" }, statusCode: StatusCodes.Status202Accepted),
                    MailIngestOutcome.Duplicate => Results.Json(new { status = "duplicate" }, statusCode: StatusCodes.Status202Accepted),
                    MailIngestOutcome.TooLarge => Results.Json(new { error = "message too large" }, statusCode: StatusCodes.Status413PayloadTooLarge),
                    // Not stored for now; the Worker keeps the mail and retries for up to 7 days.
                    MailIngestOutcome.LowDisk => Results.Json(new { error = "low disk space" }, statusCode: StatusCodes.Status503ServiceUnavailable),
                    MailIngestOutcome.OverBudget => Results.Json(new { error = "over the daily budget for mail from others" }, statusCode: StatusCodes.Status503ServiceUnavailable),
                    _ => Results.Json(new { error = "empty body" }, statusCode: StatusCodes.Status400BadRequest),
                };
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return Results.Json(new { error = "message too large" }, statusCode: StatusCodes.Status413PayloadTooLarge);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // the Worker went away; it retries
            }
            catch (Exception ex)
            {
                // Disk or DB trouble: nothing was committed, so the Worker must retry. Log the type only;
                // the message could carry nothing from the mail, but keep the habit.
                inLog.LogWarning("Could not store an inbound mail ({Error}); answering 503 so the Worker retries.", ex.GetType().Name);
                return Results.Json(new { error = "temporarily unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });
    }
}
