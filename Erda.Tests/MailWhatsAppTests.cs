using System.Net;
using Erda.Core.Abstractions;
using Erda.Core.Configuration;
using Erda.Core.Data;
using Erda.Core.Mail;
using Erda.Core.Services;
using Erda.Core.WhatsApp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using static Erda.Tests.MailTestData;

namespace Erda.Tests;

/// <summary>
/// The WhatsApp side of drafts: commands are decided in <see cref="WhatsAppChannelService"/> before the agent,
/// only after the owner and dev-prefix gates, and a command that Erda itself sent can never approve a draft,
/// even if the bridge relayed Erda's own output back.
/// </summary>
public class MailWhatsAppTests
{
    private const string OwnerNumber = "+49 151 2345 6789";
    private const string OwnerJid = "4915123456789@s.whatsapp.net";

    private sealed class FakeApprovals : IMailDraftApprovals
    {
        public List<string?> Texts { get; } = [];
        public Task<string?> TryHandleWhatsAppAsync(string? text, CancellationToken ct = default)
        {
            Texts.Add(text);
            return Task.FromResult(MailDraftCommand.TryParse(text, out _) ? "handled by code" : null);
        }
        public Task<string> RedactCodesAsync(string text, CancellationToken ct = default) => Task.FromResult(text.Replace("4821", "[draft code removed]"));
        public Task<IReadOnlyList<ExpiredDraft>> ExpireDueAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ExpiredDraft>>([]);
        public Task<MailSendSweep> SweepInterruptedSendsAsync(CancellationToken ct = default) => Task.FromResult(new MailSendSweep(0, 0));
    }

    private sealed class OkHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private static WhatsAppChannelService Channel(IWhatsAppSender sender, IAgentResponder responder, IMailDraftApprovals approvals,
        string environment = "Production") =>
        new(Options.Create(new WhatsAppOptions { Enabled = true, OwnerNumber = OwnerNumber, MediaTempDir = Path.GetTempPath(), DevPrefix = "@dev" }),
            responder, new FakeTranscriber(), new FakeMemoProcessor(), sender, new FakeVoiceMemoArchive(),
            new FakeHostEnvironment { EnvironmentName = environment },
            new CurrentTimeContext(new FakeClock(), Options.Create(new ReminderOptions())),
            NullLogger<WhatsAppChannelService>.Instance, approvals);

    private static InboundMessage Text(string text, string from = OwnerJid, string type = "text") =>
        new() { From = from, Chat = from, Type = type, Text = text };

    [Fact]
    public async Task A_draft_command_is_answered_by_code_and_never_reaches_the_agent()
    {
        var (sender, responder, approvals) = (new FakeWhatsAppSender(), new FakeAgentResponder(), new FakeApprovals());

        await Channel(sender, responder, approvals).ProcessAsync(Text("send 4821"));

        Assert.Empty(responder.Calls);
        Assert.Equal("handled by code", Assert.Single(sender.Sent).Text);
    }

    [Fact]
    public async Task Other_text_still_goes_to_the_agent()
    {
        var (sender, responder, approvals) = (new FakeWhatsAppSender(), new FakeAgentResponder(), new FakeApprovals());

        await Channel(sender, responder, approvals).ProcessAsync(Text("send Alex a note"));

        Assert.Single(responder.Calls);
        Assert.Equal(["send Alex a note"], approvals.Texts);
    }

    [Fact]
    public async Task A_stranger_never_reaches_the_draft_commands()
    {
        var (sender, responder, approvals) = (new FakeWhatsAppSender(), new FakeAgentResponder(), new FakeApprovals());

        await Channel(sender, responder, approvals).ProcessAsync(Text("send 4821", from: "4917000000000@s.whatsapp.net"));

        Assert.Empty(approvals.Texts);
        Assert.Empty(sender.Sent);
    }

    [Fact]
    public async Task The_dev_prefix_gate_comes_first()
    {
        var (sender, responder, approvals) = (new FakeWhatsAppSender(), new FakeAgentResponder(), new FakeApprovals());

        await Channel(sender, responder, approvals).ProcessAsync(Text("@dev send 4821")); // production ignores dev traffic
        Assert.Empty(approvals.Texts);

        await Channel(sender, responder, approvals, environment: "Development").ProcessAsync(Text("@dev send 4821"));
        Assert.Equal(["send 4821"], approvals.Texts);
    }

    [Fact]
    public async Task An_image_caption_is_not_a_command()
    {
        var (sender, responder, approvals) = (new FakeWhatsAppSender(), new FakeAgentResponder(), new FakeApprovals());
        await Channel(sender, responder, approvals).ProcessAsync(Text("send 4821", type: "image"));
        Assert.Empty(approvals.Texts);
    }

    [Fact]
    public async Task The_whatsapp_sender_records_commands_erda_sends()
    {
        var guard = new WhatsAppEchoGuard(new FakeClock());
        var sender = new WhatsAppSender(new HttpClient(new OkHandler()),
            Options.Create(new WhatsAppOptions { BridgeUrl = "http://bridge", SharedSecret = "s" }),
            new FakeHostEnvironment { EnvironmentName = "Production" }, NullLogger<WhatsAppSender>.Instance, guard);

        await sender.SendAsync(OwnerJid, "send 4821");

        Assert.True(guard.WasSentByErda("4821"));
    }

    private (WhatsAppChannelService Channel, FakeAgentResponder Agent, FakeTranscriber Transcriber, FakeVoiceMemoArchive Archive,
        MailOutbox Outbox, FakeMailSendClient Client, FakeWhatsAppSender Sender) RealOutboxChannel()
    {
        var db = TestDb.NewFactory();
        var clock = new FakeClock();
        var sender = new FakeWhatsAppSender();
        var client = new FakeMailSendClient();
        var outbox = new MailOutbox(db, client, sender, new WhatsAppEchoGuard(clock),
            Options.Create(new MailOptions { Enabled = true, Address = ErdaAddress, OwnerAddress = Owner, DailySendCap = 10 }),
            Options.Create(new WhatsAppOptions { Enabled = true, OwnerNumber = OwnerNumber }),
            clock, NullLogger<MailOutbox>.Instance);
        var agent = new FakeAgentResponder();
        var transcriber = new FakeTranscriber();
        var archive = new FakeVoiceMemoArchive();
        var channel = new WhatsAppChannelService(
            Options.Create(new WhatsAppOptions { Enabled = true, OwnerNumber = OwnerNumber, MediaTempDir = Path.GetTempPath(), DevPrefix = "@dev" }),
            agent, transcriber, new FakeMemoProcessor(), sender, archive,
            new FakeHostEnvironment { EnvironmentName = "Production" },
            new CurrentTimeContext(clock, Options.Create(new ReminderOptions())),
            NullLogger<WhatsAppChannelService>.Instance, outbox);
        return (channel, agent, transcriber, archive, outbox, client, sender);
    }

    private static string AllAgentText(FakeAgentResponder agent) =>
        string.Join("\n", agent.Calls.SelectMany(c => c).Select(m => string.Join(" ", m.Contents.OfType<Microsoft.Extensions.AI.TextContent>().Select(t => t.Text))));

    [Fact]
    public async Task A_pending_code_never_reaches_the_agent_in_text_voice_or_captions()
    {
        var (channel, agent, transcriber, archive, outbox, client, sender) = RealOutboxChannel();
        await outbox.SendAsync(new OutgoingMail(["alex@example.net"], "s", "b"));
        var code = MailDraftCommand.CodeTokens(sender.Sent[^1].Text).Single(t => int.Parse(t) is < MailOutbox.ReservedCodesFrom or > MailOutbox.ReservedCodesTo);

        await channel.ProcessAsync(Text($"what is {code} about? the message you sent me earlier did not make it clear to me"));

        var audio = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".ogg");
        await File.WriteAllBytesAsync(audio, [1, 2, 3]);
        transcriber.Transcript = $"please send {code} now";
        await channel.ProcessAsync(new InboundMessage { From = OwnerJid, Chat = OwnerJid, Type = "audio", Ptt = true, MediaPath = audio, MimeType = "audio/ogg" });

        var image = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".jpg");
        await File.WriteAllBytesAsync(image, [0xFF, 0xD8, 0xFF]);
        await channel.ProcessAsync(new InboundMessage { From = OwnerJid, Chat = OwnerJid, Type = "image", MediaPath = image, MimeType = "image/jpeg", Text = $"send {code}" });

        Assert.Equal(3, agent.Calls.Count);
        var seen = AllAgentText(agent);
        Assert.DoesNotContain(code, seen);
        Assert.Equal(3, seen.Split(MailOutbox.RedactedCode).Length - 1);
        // The voice archive (shown on the panel) keeps the redacted transcript too.
        Assert.DoesNotContain(code, archive.Completed.Single().Transcript);
        Assert.Empty(client.Calls); // and nothing was approved along the way
    }

    [Fact]
    public async Task A_short_text_with_a_pending_code_is_answered_by_code_not_the_agent()
    {
        var (channel, agent, _, _, outbox, client, sender) = RealOutboxChannel();
        await outbox.SendAsync(new OutgoingMail(["alex@example.net"], "s", "b"));
        var code = MailDraftCommand.CodeTokens(sender.Sent[^1].Text).Single(t => int.Parse(t) is < MailOutbox.ReservedCodesFrom or > MailOutbox.ReservedCodesTo);

        await channel.ProcessAsync(Text($"pls send {code}"));
        await channel.ProcessAsync(Text("send 3 ideas for dinner"));

        Assert.Contains("not the exact command", sender.Sent[^2].Text);
        var call = Assert.Single(agent.Calls); // only the dinner question went to the agent
        Assert.Contains("send 3 ideas for dinner", AllAgentText(agent));
        Assert.Empty(client.Calls);
    }

    /// <summary>
    /// The self-approval attack end to end, assuming the bridge relayed Erda's own messages (it does not;
    /// see relayDecision): the agent's reply "send &lt;code&gt;" goes out through the real sender and comes
    /// back as an owner message. It must not send the mail.
    /// </summary>
    [Fact]
    public async Task Erdas_own_reply_coming_back_cannot_approve_its_draft()
    {
        var db = TestDb.NewFactory();
        var clock = new FakeClock();
        var guard = new WhatsAppEchoGuard(clock);
        var bridge = new OkHandler();
        var sender = new WhatsAppSender(new HttpClient(bridge),
            Options.Create(new WhatsAppOptions { BridgeUrl = "http://bridge", SharedSecret = "s" }),
            new FakeHostEnvironment { EnvironmentName = "Production" }, NullLogger<WhatsAppSender>.Instance, guard);
        var client = new FakeMailSendClient();
        var outbox = new MailOutbox(db, client, sender, guard,
            Options.Create(new MailOptions { Enabled = true, Address = ErdaAddress, OwnerAddress = Owner, DailySendCap = 10 }),
            Options.Create(new WhatsAppOptions { Enabled = true, OwnerNumber = OwnerNumber }),
            clock, NullLogger<MailOutbox>.Instance);

        var drafted = await outbox.SendAsync(new OutgoingMail(["alex@example.net"], "s", "b"));
        string code;
        await using (var ctx = await db.CreateDbContextAsync())
            code = (await ctx.MailDrafts.SingleAsync()).Code;

        // Suppose the model learned the code and made it its whole reply.
        var responder = new FakeAgentResponder { Reply = new AgentReply($"send {code}", 1, 1, 2, []) };
        var channel = Channel(sender, responder, outbox);
        await channel.ProcessAsync(Text("what should I reply?"));   // the agent answers "send <code>"
        await channel.ProcessAsync(Text($"send {code}"));           // ...and it comes back as if from the owner

        Assert.Empty(client.Calls);
        await using var check = await db.CreateDbContextAsync();
        Assert.Equal(MailDraftStatus.Cancelled, (await check.MailDrafts.SingleAsync(d => d.Id == drafted.DraftId)).Status);
    }
}
