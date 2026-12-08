using Erda.Agents;
using Erda.Agents.Mcp;
using Erda.Core.Configuration;
using Erda.Core.Services;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Erda.Tests;

/// <summary>
/// <see cref="AskErdaService"/> (the MCP <c>ask_erda</c> logic): a fast turn is returned inline; a turn
/// past the deadline returns "still working", keeps running despite the request ending, and is
/// delivered over WhatsApp (or only recorded when WhatsApp is off). Uses a real
/// <see cref="ChatClientAgent"/> over a fake <see cref="IChatClient"/>, like <see cref="WebChatServiceTests"/>.
/// </summary>
public class AskErdaServiceTests
{
    private const string Owner = "+49 151 0000000";
    private const string OwnerJid = "491510000000@s.whatsapp.net";

    private sealed class Harness
    {
        public required AskErdaService Service { get; init; }
        public required ScriptedChatClient Client { get; init; }
        public required FakeWhatsAppSender Sender { get; init; }
        public required FakeActivityRecorder Recorder { get; init; }
        public required FakeLifetime Lifetime { get; init; }
    }

    private static Harness Make(TimeSpan deadline, bool whatsAppEnabled = true, params string[] reply)
    {
        var client = new ScriptedChatClient(reply.Length == 0 ? ["Done."] : reply);
        var agent = new ChatClientAgent(client, instructions: "test", name: ErdaAgent.Name,
            description: null, tools: null, loggerFactory: null, services: null);
        var sender = new FakeWhatsAppSender();
        var recorder = new FakeActivityRecorder();
        var lifetime = new FakeLifetime();
        var service = new AskErdaService(
            agent,
            new CurrentTimeContext(new FakeClock(), Options.Create(new ReminderOptions())),
            sender,
            Options.Create(new WhatsAppOptions { Enabled = whatsAppEnabled, OwnerNumber = Owner }),
            recorder,
            lifetime,
            NullLogger<AskErdaService>.Instance)
        {
            InlineDeadline = deadline,
        };
        return new Harness { Service = service, Client = client, Sender = sender, Recorder = recorder, Lifetime = lifetime };
    }

    /// <summary>Polls until <paramref name="condition"/> holds (background delivery), failing after 5 s.</summary>
    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 250 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition(), "condition not met within 5 s");
    }

    // ---- Inline path ----

    [Fact]
    public async Task A_fast_turn_returns_the_reply_inline_and_sends_nothing_to_whatsapp()
    {
        var h = Make(TimeSpan.FromSeconds(30), reply: ["Reminder ", "set for 9:00."]);

        var result = await h.Service.AskAsync("remind me at 9", CancellationToken.None);

        Assert.Equal("Reminder set for 9:00.", result);
        Assert.Empty(h.Sender.Sent);
        var entry = Assert.Single(h.Recorder.Records);
        Assert.Equal("mcp", entry.Kind);
        Assert.Contains("Reminder set", entry.Summary);
    }

    [Fact]
    public async Task The_turn_carries_the_time_context_the_channel_framing_and_the_message_verbatim()
    {
        var h = Make(TimeSpan.FromSeconds(30));

        await h.Service.AskAsync("  add milk to Groceries  ", CancellationToken.None);

        var messages = Assert.Single(h.Client.Calls);
        var user = messages.Where(m => m.Role == ChatRole.User).Select(m => m.Text).ToList();
        Assert.Equal(3, user.Count);
        Assert.StartsWith("[Context] Current time:", user[0]);
        Assert.StartsWith("[Context] Channel:", user[1]);
        Assert.Contains("Claude", user[1]);
        Assert.Equal("add milk to Groceries", user[2]);
    }

    [Fact]
    public async Task Every_call_runs_on_a_fresh_session()
    {
        var h = Make(TimeSpan.FromSeconds(30));

        await h.Service.AskAsync("first", CancellationToken.None);
        await h.Service.AskAsync("second", CancellationToken.None);

        Assert.Equal(2, h.Client.Calls.Count);
        // A reused session would replay the first exchange; a fresh one carries no assistant turn.
        Assert.All(h.Client.Calls, call => Assert.DoesNotContain(call, m => m.Role == ChatRole.Assistant));
        Assert.DoesNotContain(h.Client.Calls[1], m => m.Text == "first");
    }

    [Fact]
    public async Task A_turn_that_fails_inline_surfaces_as_an_error_and_is_recorded()
    {
        var h = Make(TimeSpan.FromSeconds(30));
        h.Client.Throw = new HttpRequestException("LiteLLM unreachable");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Service.AskAsync("hi", CancellationToken.None));

        Assert.Contains("LiteLLM unreachable", ex.Message);
        Assert.Contains(h.Recorder.Records, r => r.Kind == "mcp" && r.Summary.Contains("failed"));
        Assert.Empty(h.Sender.Sent);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task An_empty_message_is_rejected_without_running_a_turn(string? message)
    {
        var h = Make(TimeSpan.FromSeconds(30));

        await Assert.ThrowsAsync<ArgumentException>(() => h.Service.AskAsync(message, CancellationToken.None));

        Assert.Empty(h.Client.Calls);
    }

    [Fact]
    public async Task An_oversized_message_is_rejected()
    {
        var h = Make(TimeSpan.FromSeconds(30));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            h.Service.AskAsync(new string('x', AskErdaService.MaxMessageChars + 1), CancellationToken.None));

        Assert.Empty(h.Client.Calls);
    }

    // ---- Handoff path ----

    [Fact]
    public async Task A_slow_turn_returns_still_working_then_delivers_the_reply_over_whatsapp()
    {
        var h = Make(TimeSpan.FromMilliseconds(50), reply: "Event created for Friday.");
        h.Client.Gate = new TaskCompletionSource();

        var result = await h.Service.AskAsync("put dinner on Friday in my calendar", CancellationToken.None);

        Assert.Contains("still working", result);
        Assert.Contains("WhatsApp", result);
        Assert.Empty(h.Sender.Sent);

        h.Client.Gate.SetResult(); // the turn finishes after the caller has its answer
        await Eventually(() => h.Sender.Sent.Count == 1);

        var (to, text) = h.Sender.Sent[0];
        Assert.Equal(OwnerJid, to);
        Assert.Contains("Event created for Friday.", text);
        Assert.Contains("put dinner on Friday", text); // names the request it answers
        Assert.Contains(h.Recorder.Snapshot(), r => r.Summary.Contains("handed off"));
        Assert.Contains(h.Recorder.Snapshot(), r => r.Summary.Contains("(late)") && r.Summary.Contains("Event created"));
    }

    [Fact]
    public async Task The_handed_off_turn_survives_the_request_being_cancelled()
    {
        var h = Make(TimeSpan.FromSeconds(30), reply: "Finished anyway.");
        h.Client.Gate = new TaskCompletionSource();
        using var request = new CancellationTokenSource();

        var call = h.Service.AskAsync("long job", request.Token);
        await Eventually(() => h.Client.Calls.Count == 1); // the turn is underway
        request.Cancel();                                  // the HTTP request ends (Cloudflare cut, client gone)
        var result = await call;

        Assert.Contains("still working", result);
        h.Client.Gate.SetResult();
        await Eventually(() => h.Sender.Sent.Count == 1);
        Assert.Contains("Finished anyway.", h.Sender.Sent[0].Text);
        Assert.False(h.Client.LastToken.IsCancellationRequested);
    }

    [Fact]
    public async Task A_handed_off_turn_that_fails_sends_a_short_failure_note()
    {
        var h = Make(TimeSpan.FromMilliseconds(50));
        h.Client.Gate = new TaskCompletionSource();
        h.Client.Throw = new HttpRequestException("model overloaded");

        await h.Service.AskAsync("do something slow", CancellationToken.None);
        h.Client.Gate.SetResult();
        await Eventually(() => h.Sender.Sent.Count == 1);

        Assert.Contains("could not finish", h.Sender.Sent[0].Text);
        Assert.Contains("model overloaded", h.Sender.Sent[0].Text);
    }

    [Fact]
    public async Task With_whatsapp_off_a_late_reply_is_only_recorded()
    {
        var h = Make(TimeSpan.FromMilliseconds(50), whatsAppEnabled: false, reply: "Late but done.");
        h.Client.Gate = new TaskCompletionSource();

        var result = await h.Service.AskAsync("slow thing", CancellationToken.None);

        Assert.Contains("activity feed", result);
        Assert.DoesNotContain("over WhatsApp when", result);
        h.Client.Gate.SetResult();
        await Eventually(() => h.Recorder.Snapshot().Any(r => r.Summary.Contains("(late)")));
        Assert.Empty(h.Sender.Sent);
    }

    [Fact]
    public async Task App_shutdown_cancels_a_handed_off_turn_without_a_whatsapp_message()
    {
        var h = Make(TimeSpan.FromMilliseconds(50));
        h.Client.Gate = new TaskCompletionSource();

        await h.Service.AskAsync("slow thing", CancellationToken.None);
        h.Lifetime.Stop();

        await Eventually(() => h.Recorder.Snapshot().Any(r => r.Summary.Contains("shutdown")));
        Assert.Empty(h.Sender.Sent);
    }

    [Fact]
    public void The_production_deadline_stays_inside_cloudflares_100_second_cutoff()
    {
        Assert.Equal(TimeSpan.FromSeconds(80), AskErdaService.DefaultInlineDeadline);
    }

    // ---- Fakes ----

    /// <summary>
    /// Streaming fake <see cref="IChatClient"/>: optionally waits on <see cref="Gate"/> (a slow turn),
    /// then throws <see cref="Throw"/> or yields the scripted deltas. Records each call's messages and
    /// the token the turn ran under.
    /// </summary>
    internal sealed class ScriptedChatClient(string[] deltas) : IChatClient
    {
        private readonly List<List<ChatMessage>> _calls = [];

        public TaskCompletionSource? Gate { get; set; }
        public Exception? Throw { get; set; }
        public CancellationToken LastToken { get; private set; }

        public IReadOnlyList<List<ChatMessage>> Calls { get { lock (_calls) return _calls.ToList(); } }

        public ChatClientMetadata Metadata => new("fake", null, null);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotImplementedException("Only streaming is exercised.");

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            lock (_calls) _calls.Add(messages.ToList());
            LastToken = cancellationToken;

            if (Gate is not null)
                await Gate.Task.WaitAsync(cancellationToken);
            if (Throw is not null)
                throw Throw;

            foreach (var delta in deltas)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent(delta)]);
                await Task.Yield();
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    internal sealed class FakeLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => _stopping.Cancel();
        public void Stop() => _stopping.Cancel();
    }
}
