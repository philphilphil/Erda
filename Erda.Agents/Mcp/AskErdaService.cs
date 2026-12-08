using System.Diagnostics;
using Erda.Core.Configuration;
using Erda.Core.Services;
using Erda.Core.WhatsApp;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Erda.Agents.Mcp;

/// <summary>
/// Backs the MCP <c>ask_erda</c> tool: one full turn of the <c>erda</c> agent on a FRESH session per call
/// — no shared session and no history across calls, because Claude carries its own conversation and
/// sends whatever context the turn needs. Unlike <see cref="WebChat.WebChatService"/> there is no gate:
/// fresh sessions share no state, so concurrent calls are independent.
/// <para>
/// The timeout behaviour is the point of this class. The endpoint sits behind Cloudflare, whose proxy
/// kills a response that stays silent for ~100 s, and a tool-heavy turn can run longer. So the call waits
/// at most <see cref="InlineDeadline"/> (80 s): a turn finished by then is returned inline; otherwise the
/// caller is told Erda is still working, and the turn carries on in the background — bound to app
/// shutdown, never to the HTTP request — and its reply (or a short failure note) goes to the owner over
/// WhatsApp, or only to the log + activity feed when WhatsApp is off. A turn, once started, is never torn
/// down by the request ending: it may already be halfway through writing notes or reminders.
/// </para>
/// </summary>
public sealed class AskErdaService(
    [FromKeyedServices(ErdaAgent.Name)] AIAgent agent,
    CurrentTimeContext timeContext,
    IWhatsAppSender whatsApp,
    IOptions<WhatsAppOptions> whatsAppOptions,
    IActivityRecorder recorder,
    IHostApplicationLifetime lifetime,
    ILogger<AskErdaService> logger)
{
    /// <summary>How long a call waits for the turn before handing off — comfortably inside Cloudflare's
    /// ~100 s idle-response cut-off, leaving room for the MCP framing and the proxy hop.</summary>
    public static readonly TimeSpan DefaultInlineDeadline = TimeSpan.FromSeconds(80);

    /// <summary>Longest accepted message. A long paste to file belongs in <c>send_to_inbox</c>.</summary>
    public const int MaxMessageChars = 100_000;

    /// <summary>The handoff deadline; shortened by tests.</summary>
    public TimeSpan InlineDeadline { get; init; } = DefaultInlineDeadline;

    /// <summary>
    /// The channel framing, sent as its own "[Context]" user message (like the current-time line) so the
    /// owner's text reaches the agent unaltered.
    /// </summary>
    internal const string ChannelContext =
        "[Context] Channel: this request was relayed by Claude through Erda's MCP connector, on the owner's " +
        "behalf, from a Claude conversation. It is a fresh single-turn session with no earlier Erda history: " +
        "Claude holds the surrounding conversation, so act on the message as given rather than asking " +
        "follow-up questions. Your reply is returned to Claude as the tool result (or sent to the owner over " +
        "WhatsApp if the turn runs long).";

    /// <summary>
    /// Runs the turn and returns the reply text, or — past <see cref="InlineDeadline"/> — a "still
    /// working" note while the turn continues in the background. Throws <see cref="ArgumentException"/>
    /// for an empty/oversized message and <see cref="InvalidOperationException"/> if the turn fails
    /// within the deadline.
    /// </summary>
    public async Task<string> AskAsync(string? message, CancellationToken requestAborted)
    {
        message = message?.Trim() ?? "";
        if (message.Length == 0)
            throw new ArgumentException("The message is empty: say what Erda should do.");
        if (message.Length > MaxMessageChars)
            throw new ArgumentException(
                $"The message is {message.Length} characters long; the limit is {MaxMessageChars}. " +
                "To file long content, use send_to_inbox instead.");

        var stopwatch = Stopwatch.StartNew();

        // Bound to app shutdown only, and started on the thread pool so the deadline below starts ticking
        // at once. requestAborted deliberately never reaches the turn (see the class remarks).
        var stopping = lifetime.ApplicationStopping;
        var turn = Task.Run(() => RunTurnAsync(message, stopping), CancellationToken.None);

        // WhenAny never throws: a caller that goes away just ends the wait early (a cancelled Delay), and
        // the turn is then handed off like a slow one, so its result still reaches the owner.
        await Task.WhenAny(turn, Task.Delay(InlineDeadline, requestAborted));

        if (turn.IsCompleted)
            return await CompleteInline(turn, stopwatch.Elapsed);

        // Past the deadline (or the caller went away): hand off. DeliverLaterAsync observes every outcome,
        // so the discarded task can never fault unobserved.
        _ = DeliverLaterAsync(turn, message);

        var deliversToWhatsApp = whatsAppOptions.Value.Enabled;
        logger.LogInformation(
            "ask_erda: turn still running after {Seconds:F0} s; handing off ({Delivery}).",
            stopwatch.Elapsed.TotalSeconds, deliversToWhatsApp ? "WhatsApp" : "activity feed only");
        recorder.Record("mcp", $"ask_erda: still running after {(int)InlineDeadline.TotalSeconds} s — handed off",
            new { tool = "ask_erda", delivered = deliversToWhatsApp ? "whatsapp" : "activity", preview = Preview(message) });

        return deliversToWhatsApp
            ? $"Erda is still working on this (it has taken longer than {(int)InlineDeadline.TotalSeconds} seconds). " +
              "The turn keeps running, and the result will be sent to the owner over WhatsApp when it is done. " +
              "Do not resend the request."
            : $"Erda is still working on this (it has taken longer than {(int)InlineDeadline.TotalSeconds} seconds). " +
              "The turn keeps running in the background; WhatsApp delivery is off, so its result will only appear " +
              "in Erda's activity feed. Do not resend the request.";
    }

    private async Task<string> CompleteInline(Task<string> turn, TimeSpan elapsed)
    {
        try
        {
            var reply = await turn;
            recorder.Record("mcp", $"ask_erda: {Summarize(reply)}",
                new { tool = "ask_erda", delivered = "inline", elapsedMs = (long)elapsed.TotalMilliseconds });
            return reply;
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            recorder.Record("mcp", "ask_erda: interrupted by shutdown", new { tool = "ask_erda" });
            throw new InvalidOperationException("Erda is shutting down and could not finish the request; try again shortly.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "ask_erda: agent turn failed.");
            recorder.Record("mcp", $"ask_erda failed: {Truncate(ex.Message)}", new { tool = "ask_erda", error = ex.GetType().Name });
            throw new InvalidOperationException($"Erda could not complete the request: {ex.Message}", ex);
        }
    }

    /// <summary>One turn on a fresh session, streamed and aggregated like every other channel.</summary>
    private async Task<string> RunTurnAsync(string message, CancellationToken ct)
    {
        var session = await agent.CreateSessionAsync(ct);
        List<ChatMessage> turn =
        [
            timeContext.Message(),
            new(ChatRole.User, ChannelContext),
            new(ChatRole.User, message),
        ];
        var response = await agent.RunStreamingAsync(turn, session, null, ct).ToAgentResponseAsync(ct);
        var text = response.Text?.Trim();
        return string.IsNullOrEmpty(text) ? "(Erda finished without a text reply.)" : text;
    }

    /// <summary>
    /// Waits out a handed-off turn and delivers its outcome. Never throws: this runs detached, and the
    /// sender itself never throws either.
    /// </summary>
    private async Task DeliverLaterAsync(Task<string> turn, string message)
    {
        try
        {
            var options = whatsAppOptions.Value;
            string text;
            try
            {
                var reply = await turn;
                recorder.Record("mcp", $"ask_erda (late): {Summarize(reply)}",
                    // With WhatsApp off the activity feed is the only place the reply lands, so keep it whole.
                    new { tool = "ask_erda", delivered = options.Enabled ? "whatsapp" : "activity", reply = options.Enabled ? null : reply });
                text = $"Erda, on your request from Claude (\"{Preview(message)}\"):\n\n{reply}";
            }
            catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
            {
                logger.LogWarning("ask_erda: handed-off turn interrupted by shutdown.");
                recorder.Record("mcp", "ask_erda (late): interrupted by shutdown", new { tool = "ask_erda" });
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "ask_erda: handed-off agent turn failed.");
                recorder.Record("mcp", $"ask_erda (late) failed: {Truncate(ex.Message)}", new { tool = "ask_erda", error = ex.GetType().Name });
                text = $"⚠️ Erda could not finish your request from Claude (\"{Preview(message)}\"): {Truncate(ex.Message)}";
            }

            if (!options.Enabled)
            {
                logger.LogInformation("ask_erda: WhatsApp is off; the late result is only in the activity feed.");
                return;
            }

            var ownerJid = WhatsAppJid.FromNumber(options.OwnerNumber);
            if (string.IsNullOrEmpty(ownerJid))
            {
                logger.LogWarning("ask_erda: WhatsApp owner number not configured; cannot deliver the late result.");
                return;
            }

            if (!await whatsApp.SendAsync(ownerJid, text, lifetime.ApplicationStopping))
                logger.LogWarning("ask_erda: the WhatsApp bridge did not accept the late result.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "ask_erda: delivering a handed-off result failed.");
        }
    }

    private static string Summarize(string text) => Truncate(text.ReplaceLineEndings(" ").Trim(), 100);

    private static string Preview(string message) => Truncate(message.ReplaceLineEndings(" ").Trim(), 80);

    private static string Truncate(string text, int max = 200) => text.Length > max ? text[..max] + "…" : text;
}
