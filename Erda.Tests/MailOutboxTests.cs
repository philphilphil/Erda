using System.Collections.Concurrent;
using System.Text.Json;
using Erda.Core.Configuration;
using Erda.Core.Data;
using Erda.Core.Mail;
using Erda.Core.WhatsApp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using static Erda.Tests.MailTestData;

namespace Erda.Tests;

/// <summary>A provider stand-in: records every call and answers with <see cref="Next"/>.</summary>
public sealed class FakeMailSendClient : IMailSendClient
{
    public ConcurrentQueue<ProviderSendRequest> Calls { get; } = new();
    public Func<ProviderSendRequest, ProviderSendResult> Next { get; set; } =
        _ => new ProviderSendResult(ProviderSendOutcome.Sent, "<cf-1@example.org>", "sent");
    public TimeSpan Delay { get; set; }

    public async Task<ProviderSendResult> SendAsync(ProviderSendRequest request, CancellationToken ct = default)
    {
        Calls.Enqueue(request);
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, CancellationToken.None);
        return Next(request);
    }
}

/// <summary>An <see cref="ILogger{T}"/> that keeps every formatted line, to prove what never gets logged.</summary>
public sealed class ListLogger<T> : ILogger<T>
{
    public ConcurrentQueue<string> Lines { get; } = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Lines.Enqueue(formatter(state, exception) + (exception is null ? "" : " " + exception));
}

/// <summary>
/// <see cref="MailOutbox"/>: the one send path. Mail only to the owner goes out at once; anything else becomes
/// a draft the owner releases on WhatsApp with a code that never leaves the owner's chat. The daily cap holds
/// under concurrency, a double "send" sends once, guessing cancels everything, Erda's own output can never
/// approve a draft, and nothing interrupted mid-send is ever resent.
/// </summary>
public sealed class MailOutboxTests
{
    private const string OwnerNumber = "+49 151 2345 6789";
    private const string OwnerJid = "4915123456789@s.whatsapp.net";
    private const string Stranger = "alex@example.net";

    private readonly IDbContextFactory<ErdaDbContext> _db = TestDb.NewFactory();
    private readonly FakeClock _clock = new();
    private readonly FakeMailSendClient _client = new();
    private readonly FakeWhatsAppSender _whatsApp = new();
    private readonly WhatsAppEchoGuard _echo;
    private readonly ListLogger<MailOutbox> _log = new();

    public MailOutboxTests() => _echo = new WhatsAppEchoGuard(_clock);

    private MailOutbox Outbox(int cap = 50, bool enabled = true, bool whatsApp = true) => new(
        _db, _client, _whatsApp, _echo,
        Options.Create(new MailOptions
        {
            Enabled = enabled, Address = ErdaAddress, OwnerAddress = Owner, InboundSecret = "s",
            CloudflareAccountId = "acct", SendApiToken = "token", DailySendCap = cap,
        }),
        Options.Create(new WhatsAppOptions { Enabled = whatsApp, OwnerNumber = OwnerNumber }),
        _clock, _log);

    private static OutgoingMail ToOwner(string body = "Your summary.", long? replyTo = null) =>
        new([Owner], "Re: summary", body, replyTo);

    private static OutgoingMail ToStranger(string body = "Hello Alex,\nsee you Friday.") =>
        new([Stranger], "Friday", body);

    private async Task<MailDraftRow> Draft(long id)
    {
        await using var db = await _db.CreateDbContextAsync();
        return await db.MailDrafts.SingleAsync(d => d.Id == id);
    }

    private async Task<MailRow> Mail(long id)
    {
        await using var db = await _db.CreateDbContextAsync();
        return await db.Mail.SingleAsync(m => m.Id == id);
    }

    private async Task<(long Id, string Code)> NewDraft(MailOutbox outbox, OutgoingMail? mail = null)
    {
        var result = await outbox.SendAsync(mail ?? ToStranger());
        Assert.Equal(OutgoingMailStatus.Drafted, result.Status);
        var draft = await Draft(result.DraftId!.Value);
        return (draft.Id, draft.Code);
    }

    private static string WrongCode(string code) => ((int.Parse(code) + 1) % 10_000).ToString("D4");

    // ---------------------------------------------------------------------------
    // Direct sends to the owner
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Mail_to_the_owner_is_sent_at_once_and_recorded()
    {
        var result = await Outbox().SendAsync(ToOwner());

        Assert.Equal(OutgoingMailStatus.Sent, result.Status);
        var call = Assert.Single(_client.Calls);
        Assert.Equal(ErdaAddress, call.From);
        Assert.Equal([Owner], call.To);
        Assert.Equal("Re: summary", call.Subject);
        Assert.Empty(call.Headers);

        var row = await Mail(result.MailId!.Value);
        Assert.Equal(MailDirection.Outbound, row.Direction);
        Assert.Equal(MailStatus.Sent, row.Status);
        Assert.Equal("<cf-1@example.org>", row.MessageId);
        Assert.Equal(_clock.UtcNow.UtcDateTime, row.SentAtUtc);
        Assert.Equal("Your summary.", row.TextBody);
        Assert.Empty(_whatsApp.Sent); // nothing to approve
    }

    [Theory]
    [InlineData("SAM@EXAMPLE.COM")]
    [InlineData(" sam@example.com ")]
    public async Task The_owner_is_recognised_ignoring_case_and_whitespace(string to)
    {
        var result = await Outbox().SendAsync(new OutgoingMail([to, Owner], "s", "b"));

        Assert.Equal(OutgoingMailStatus.Sent, result.Status);
        Assert.Single(Assert.Single(_client.Calls).To); // deduplicated
    }

    [Fact]
    public async Task A_reply_carries_the_threading_headers()
    {
        long inbound;
        await using (var db = await _db.CreateDbContextAsync())
        {
            var row = new MailRow
            {
                Direction = MailDirection.Inbound, Status = MailStatus.Done, CreatedAtUtc = DateTime.UtcNow,
                MessageId = "<q@example.com>", References = "<root@example.com> <mid@example.com>",
            };
            db.Mail.Add(row);
            await db.SaveChangesAsync();
            inbound = row.Id;
        }

        var result = await Outbox().SendAsync(ToOwner(replyTo: inbound));

        var headers = Assert.Single(_client.Calls).Headers;
        Assert.Equal("<q@example.com>", headers["In-Reply-To"]);
        Assert.Equal("<root@example.com> <mid@example.com> <q@example.com>", headers["References"]);
        Assert.Equal("<q@example.com>", (await Mail(result.MailId!.Value)).InReplyTo);
    }

    [Fact]
    public async Task Replying_to_a_missing_mail_is_refused()
    {
        var result = await Outbox().SendAsync(ToOwner(replyTo: 999));
        Assert.Equal(OutgoingMailStatus.Refused, result.Status);
        Assert.Empty(_client.Calls);
    }

    [Fact]
    public void Long_reference_chains_keep_the_root_and_stay_short()
    {
        var refs = string.Join(' ', Enumerable.Range(0, 200).Select(i => $"<id{i}@example.com>"));
        var combined = MailOutbox.CombineReferences(refs, "<last@example.com>")!;
        Assert.True(combined.Length <= 1900);
        Assert.StartsWith("<id0@example.com> ", combined);
        Assert.EndsWith("<last@example.com>", combined);
    }

    [Theory]
    [InlineData("sam@example.com\r\nBcc: x@example.net")]
    [InlineData("Sam <sam@example.com>")]
    [InlineData("sam@example.com, alex@example.net")]
    [InlineData("s\u0430m@example.com")]
    [InlineData("")]
    public async Task Bad_addresses_are_refused(string to)
    {
        var result = await Outbox().SendAsync(new OutgoingMail([to], "s", "b"));

        Assert.Equal(OutgoingMailStatus.Refused, result.Status);
        Assert.Empty(_client.Calls);
        Assert.Empty(_whatsApp.Sent);
    }

    [Theory]
    [InlineData("Hi\r\nBcc: x@example.net")]
    [InlineData("Hi\nthere")]
    [InlineData("Hi\rthere")]
    [InlineData("Hi\u0000")]
    [InlineData("  ")]
    public async Task Subjects_with_line_breaks_or_controls_are_refused(string subject)
    {
        var result = await Outbox().SendAsync(new OutgoingMail([Owner], subject, "b"));
        Assert.Equal(OutgoingMailStatus.Refused, result.Status);
        Assert.Empty(_client.Calls);
    }

    [Fact]
    public async Task Other_refusals()
    {
        var outbox = Outbox();
        Assert.Equal(OutgoingMailStatus.Refused, (await outbox.SendAsync(new OutgoingMail([], "s", "b"))).Status);
        Assert.Equal(OutgoingMailStatus.Refused, (await outbox.SendAsync(new OutgoingMail([ErdaAddress], "s", "b"))).Status);
        Assert.Equal(OutgoingMailStatus.Refused, (await outbox.SendAsync(new OutgoingMail([Owner], "s", " "))).Status);
        Assert.Equal(OutgoingMailStatus.Refused, (await outbox.SendAsync(new OutgoingMail(
            Enumerable.Range(0, 11).Select(i => $"p{i}@example.net").ToList(), "s", "b"))).Status);
        Assert.Equal(OutgoingMailStatus.Refused, (await outbox.SendAsync(ToOwner(new string('x', MailOutbox.MaxDirectBodyChars + 1)))).Status);
        Assert.Equal(OutgoingMailStatus.Refused, (await outbox.SendAsync(ToStranger(new string('x', MailOutbox.MaxDraftBodyChars + 1)))).Status);
        Assert.Equal(OutgoingMailStatus.Refused, (await Outbox(enabled: false).SendAsync(ToOwner())).Status);
        Assert.Equal(OutgoingMailStatus.Refused, (await Outbox(whatsApp: false).SendAsync(ToStranger())).Status);
        Assert.Empty(_client.Calls);
    }

    // ---------------------------------------------------------------------------
    // Outcomes
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task A_refused_send_is_failed_and_not_retried()
    {
        _client.Next = _ => new ProviderSendResult(ProviderSendOutcome.Failed, null, "Cloudflare refused it (HTTP 403)");

        var result = await Outbox().SendAsync(ToOwner());

        Assert.Equal(OutgoingMailStatus.Failed, result.Status);
        Assert.Single(_client.Calls);
        var row = await Mail(result.MailId!.Value);
        Assert.Equal(MailStatus.Failed, row.Status);
        Assert.Contains("403", row.Error);
    }

    [Fact]
    public async Task An_ambiguous_send_is_unknown_never_retried_and_the_owner_is_told()
    {
        _client.Next = _ => new ProviderSendResult(ProviderSendOutcome.Unknown, null, "timed out waiting for Cloudflare");

        var result = await Outbox().SendAsync(ToOwner());

        Assert.Equal(OutgoingMailStatus.Unknown, result.Status);
        Assert.Single(_client.Calls);
        Assert.Equal(MailStatus.Unknown, (await Mail(result.MailId!.Value)).Status);
        var notice = Assert.Single(_whatsApp.Sent);
        Assert.Equal(OwnerJid, notice.To);
        Assert.Contains("may or may not have gone out", notice.Text);
    }

    // ---------------------------------------------------------------------------
    // Daily cap
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task The_daily_cap_counts_every_attempt_in_a_rolling_day()
    {
        var outbox = Outbox(cap: 2);
        _client.Next = _ => new ProviderSendResult(ProviderSendOutcome.Failed, null, "x");
        await outbox.SendAsync(ToOwner("1"));
        _client.Next = _ => new ProviderSendResult(ProviderSendOutcome.Sent, "<m@x>", "sent");
        await outbox.SendAsync(ToOwner("2"));

        var third = await outbox.SendAsync(ToOwner("3"));
        Assert.Equal(OutgoingMailStatus.Refused, third.Status);
        Assert.Contains("cap", third.Message);
        Assert.Equal(2, _client.Calls.Count);

        _clock.UtcNow = _clock.UtcNow.AddHours(24).AddMinutes(1);
        Assert.Equal(OutgoingMailStatus.Sent, (await outbox.SendAsync(ToOwner("4"))).Status);
    }

    [Fact]
    public async Task The_daily_cap_holds_under_concurrent_sends()
    {
        _client.Delay = TimeSpan.FromMilliseconds(20);
        var start = new TaskCompletionSource();
        var tasks = Enumerable.Range(0, 16).Select(async i =>
        {
            var outbox = Outbox(cap: 3); // separate instances: separate connections, shared DB
            await start.Task;
            return await outbox.SendAsync(ToOwner($"mail {i}"));
        }).ToList();

        start.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(3, results.Count(r => r.Status == OutgoingMailStatus.Sent));
        Assert.Equal(13, results.Count(r => r.Status == OutgoingMailStatus.Refused));
        Assert.Equal(3, _client.Calls.Count);
        await using var db = await _db.CreateDbContextAsync();
        Assert.Equal(3, await db.Mail.CountAsync(m => m.Direction == MailDirection.Outbound));
    }

    // ---------------------------------------------------------------------------
    // Drafts
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Mail_to_anyone_else_becomes_a_draft_shown_in_full_with_the_code_apart()
    {
        var result = await Outbox().SendAsync(ToStranger());

        Assert.Equal(OutgoingMailStatus.Drafted, result.Status);
        Assert.Empty(_client.Calls);
        var draft = await Draft(result.DraftId!.Value);
        Assert.Equal(MailDraftStatus.Pending, draft.Status);
        Assert.Matches("^[0-9]{4}$", draft.Code);
        Assert.Equal(_clock.UtcNow.UtcDateTime.AddHours(24), draft.ExpiresAtUtc);

        Assert.Equal(2, _whatsApp.Sent.Count);
        var (shownTo, shown) = _whatsApp.Sent[0];
        Assert.Equal(OwnerJid, shownTo);
        Assert.Contains($"To: {Stranger}", shown);
        Assert.Contains("Subject: Friday", shown);
        Assert.Contains("┃ Hello Alex,", shown);
        Assert.Contains("┃ see you Friday.", shown);
        Assert.DoesNotContain(draft.Code, shown); // the code is never in the message the body sits in
        var instructions = _whatsApp.Sent[1].Text;
        Assert.Contains($"send {draft.Code}", instructions);
        Assert.Contains($"discard {draft.Code}", instructions);
        Assert.Contains(Stranger, instructions);

        // The caller (the model) learns the draft id, never the code.
        Assert.DoesNotContain(draft.Code, result.Message);
    }

    [Fact]
    public async Task One_non_owner_recipient_makes_the_whole_mail_a_draft()
    {
        var result = await Outbox().SendAsync(new OutgoingMail([Owner, Stranger], "s", "b"));
        Assert.Equal(OutgoingMailStatus.Drafted, result.Status);
        Assert.Empty(_client.Calls);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_draft_that_cannot_be_shown_is_cancelled(bool draftDelivered, bool codeDelivered)
    {
        _whatsApp.ResultQueue.Enqueue(draftDelivered);
        _whatsApp.ResultQueue.Enqueue(codeDelivered);

        var result = await Outbox().SendAsync(ToStranger());

        Assert.Equal(OutgoingMailStatus.Failed, result.Status);
        Assert.Equal(MailDraftStatus.Cancelled, (await Draft(result.DraftId!.Value)).Status);
    }

    [Fact]
    public async Task Codes_are_unique_among_pending_drafts_and_their_number_is_capped()
    {
        var outbox = Outbox();
        var codes = new List<string>();
        for (var i = 0; i < MailOutbox.MaxPendingDrafts; i++)
            codes.Add((await NewDraft(outbox, ToStranger($"draft {i}"))).Code);

        Assert.Equal(codes.Count, codes.Distinct().Count());
        Assert.Equal(OutgoingMailStatus.Refused, (await outbox.SendAsync(ToStranger("one too many"))).Status);
    }

    [Fact]
    public async Task Send_code_releases_the_draft_exactly_as_shown()
    {
        var outbox = Outbox();
        var (id, code) = await NewDraft(outbox);

        var reply = await outbox.TryHandleWhatsAppAsync($"send {code}");

        Assert.StartsWith("✅", reply);
        var call = Assert.Single(_client.Calls);
        Assert.Equal([Stranger], call.To);
        Assert.Equal("Friday", call.Subject);
        Assert.Equal("Hello Alex,\nsee you Friday.", call.Text);
        var draft = await Draft(id);
        Assert.Equal(MailDraftStatus.Sent, draft.Status);
        Assert.Equal(MailStatus.Sent, (await Mail(draft.SentMailId!.Value)).Status);
    }

    [Theory]
    [InlineData("SEND {0}")]
    [InlineData("  send   {0}  ")]
    [InlineData("`send {0}`")]
    [InlineData("/send {0}")]
    [InlineData("send {0}.")]
    [InlineData("*send {0}*")]
    public async Task Copy_paste_variations_still_match(string format)
    {
        var outbox = Outbox();
        var (id, code) = await NewDraft(outbox);

        await outbox.TryHandleWhatsAppAsync(string.Format(format, code));

        Assert.Equal(MailDraftStatus.Sent, (await Draft(id)).Status);
    }

    [Fact]
    public async Task A_doubled_send_message_sends_once()
    {
        var outbox = Outbox();
        var (id, code) = await NewDraft(outbox);
        _client.Delay = TimeSpan.FromMilliseconds(50);

        var replies = await Task.WhenAll(
            Enumerable.Range(0, 5).Select(_ => Outbox().TryHandleWhatsAppAsync($"send {code}")));

        Assert.Single(_client.Calls);
        Assert.Single(replies, r => r!.StartsWith("✅"));
        Assert.Equal(MailDraftStatus.Sent, (await Draft(id)).Status);
        Assert.Contains("already sent", await outbox.TryHandleWhatsAppAsync($"send {code}"));
    }

    [Fact]
    public async Task Discard_drops_the_draft_and_sends_nothing()
    {
        var outbox = Outbox();
        var (id, code) = await NewDraft(outbox);

        var reply = await outbox.TryHandleWhatsAppAsync($"discard {code}");

        Assert.Contains("discarded", reply);
        Assert.Equal(MailDraftStatus.Discarded, (await Draft(id)).Status);
        Assert.Contains("discarded", await outbox.TryHandleWhatsAppAsync($"send {code}"));
        Assert.Empty(_client.Calls);
    }

    [Fact]
    public async Task An_expired_draft_cannot_be_released()
    {
        var outbox = Outbox();
        var (id, code) = await NewDraft(outbox);
        _clock.UtcNow = _clock.UtcNow.AddHours(24);

        var reply = await outbox.TryHandleWhatsAppAsync($"send {code}");

        Assert.Contains("expired", reply);
        Assert.Equal(MailDraftStatus.Expired, (await Draft(id)).Status);
        Assert.Empty(_client.Calls);
    }

    [Fact]
    public async Task Expiry_pass_expires_due_drafts_only()
    {
        var outbox = Outbox();
        var (old, _) = await NewDraft(outbox, ToStranger("old"));
        _clock.UtcNow = _clock.UtcNow.AddHours(12);
        var (young, _) = await NewDraft(outbox, ToStranger("young"));
        _clock.UtcNow = _clock.UtcNow.AddHours(12);

        var expired = await outbox.ExpireDueAsync();

        Assert.Equal([old], expired.Select(e => e.Id));
        Assert.Equal(MailDraftStatus.Expired, (await Draft(old)).Status);
        Assert.Equal(MailDraftStatus.Pending, (await Draft(young)).Status);
    }

    [Fact]
    public async Task A_send_over_the_cap_leaves_the_draft_pending()
    {
        var outbox = Outbox(cap: 1);
        await outbox.SendAsync(ToOwner()); // uses the one slot
        var (id, code) = await NewDraft(outbox);

        var reply = await outbox.TryHandleWhatsAppAsync($"send {code}");

        Assert.Contains("cap", reply);
        Assert.Equal(MailDraftStatus.Pending, (await Draft(id)).Status);
        Assert.Single(_client.Calls);
    }

    [Theory]
    [InlineData(ProviderSendOutcome.Failed, MailDraftStatus.Failed, "❌")]
    [InlineData(ProviderSendOutcome.Unknown, MailDraftStatus.Unknown, "may or may not")]
    public async Task A_released_draft_records_failure_and_ambiguity_and_is_never_resent(
        ProviderSendOutcome outcome, MailDraftStatus status, string replyText)
    {
        var outbox = Outbox();
        var (id, code) = await NewDraft(outbox);
        _client.Next = _ => new ProviderSendResult(outcome, null, "detail");

        Assert.Contains(replyText, await outbox.TryHandleWhatsAppAsync($"send {code}"));
        Assert.Equal(status, (await Draft(id)).Status);

        await outbox.TryHandleWhatsAppAsync($"send {code}");
        Assert.Single(_client.Calls);
    }

    // ---------------------------------------------------------------------------
    // Wrong codes, near misses, Erda's own output
    // ---------------------------------------------------------------------------

    [Theory]
    [InlineData("send 48 21")]
    [InlineData("send 4821!!")]
    [InlineData("send #4821")]
    [InlineData("discard 12 34")]
    [InlineData("SEND - 482")]
    public async Task Verb_plus_only_digits_and_punctuation_gets_the_fixed_reply(string text)
    {
        Assert.Contains("not understood", await Outbox().TryHandleWhatsAppAsync(text));
    }

    [Fact]
    public async Task A_short_message_with_a_pending_code_and_the_verb_is_answered_by_code_and_counts_as_no_guess()
    {
        var outbox = Outbox();
        var (id, code) = await NewDraft(outbox);

        for (var i = 0; i < WrongCodeLimitPlusOne; i++)
        {
            var reply = await outbox.TryHandleWhatsAppAsync($"please send {code}");
            Assert.Contains($"draft #{id}", reply);
            Assert.DoesNotContain(code, reply);
        }
        Assert.Contains("not passed to Erda", await outbox.TryHandleWhatsAppAsync($"ok discard {code} then"));

        Assert.Empty(_client.Calls);
        Assert.Equal(MailDraftStatus.Pending, (await Draft(id)).Status); // never treated as a wrong guess
    }

    private const int WrongCodeLimitPlusOne = MailOutbox.WrongCodeLimit + 1;

    [Fact]
    public async Task Other_text_with_a_pending_code_goes_on_with_the_code_redacted()
    {
        var outbox = Outbox();
        var (_, code) = await NewDraft(outbox);
        var instructions = _whatsApp.Sent[1].Text; // the owner pasting the instructions message back

        var texts = new[]
        {
            $"what does {code} mean in the message you sent me earlier? I am not sure",
            $"meeting at {code} tomorrow",
            $"please send {code} to Alex once you have checked the attachment and the address twice",
            instructions,
        };
        foreach (var text in texts)
        {
            Assert.Null(await outbox.TryHandleWhatsAppAsync(text));
            var redacted = await outbox.RedactCodesAsync(text);
            Assert.DoesNotContain(code, redacted);
            Assert.Contains(MailOutbox.RedactedCode, redacted);
        }
        Assert.Empty(_client.Calls);
    }

    [Fact]
    public async Task Redaction_leaves_other_numbers_alone()
    {
        var outbox = Outbox();
        var (_, code) = await NewDraft(outbox);
        var other = WrongCode(code);

        var text = $"in 2026 we paid {other} EUR, ref {code}1 and x{code}, but {code}.";
        var redacted = await outbox.RedactCodesAsync(text);

        Assert.Equal($"in 2026 we paid {other} EUR, ref {code}1 and x{code}, but {MailOutbox.RedactedCode}.", redacted);
        Assert.Equal(text, await Outbox(enabled: false).RedactCodesAsync(text));
    }

    [Fact]
    public async Task Codes_in_the_year_range_are_never_issued()
    {
        // Every code outside 1900-2099 is taken by a draft from the last two days: nothing is left to issue.
        await using (var db = await _db.CreateDbContextAsync())
        {
            var recent = _clock.UtcNow.UtcDateTime.AddHours(-47);
            db.MailDrafts.AddRange(Enumerable.Range(0, 10_000)
                .Where(c => c is < MailOutbox.ReservedCodesFrom or > MailOutbox.ReservedCodesTo)
                .Select(c => SettledDraft(c.ToString("D4"), recent)));
            await db.SaveChangesAsync();
        }

        var result = await Outbox().SendAsync(ToStranger());

        Assert.Equal(OutgoingMailStatus.Refused, result.Status);
        Assert.Contains("code", result.Message);
    }

    [Fact]
    public async Task A_code_used_in_the_last_48_hours_is_not_issued_again()
    {
        // All codes but 0042 were used recently, one of them decided just now on a draft two days old.
        await using (var db = await _db.CreateDbContextAsync())
        {
            var now = _clock.UtcNow.UtcDateTime;
            db.MailDrafts.AddRange(Enumerable.Range(0, 10_000)
                .Where(c => c != 42)
                .Select(c => c == 7
                    ? SettledDraft("0007", now.AddHours(-60), decided: now.AddHours(-1))
                    : SettledDraft(c.ToString("D4"), now.AddHours(-47))));
            await db.SaveChangesAsync();
        }

        var (_, code) = await NewDraft(Outbox());
        Assert.Equal("0042", code);

        // Two days on, the old codes are free again (outside the reserved range).
        _clock.UtcNow = _clock.UtcNow.AddHours(49);
        var (_, later) = await NewDraft(Outbox(), ToStranger("later"));
        Assert.NotEqual("0042", later);
        Assert.False(int.Parse(later) is >= MailOutbox.ReservedCodesFrom and <= MailOutbox.ReservedCodesTo);
    }

    private static MailDraftRow SettledDraft(string code, DateTime created, DateTime? decided = null) => new()
    {
        Status = MailDraftStatus.Discarded, Code = code, Recipients = Stranger, Subject = "s", Body = "b",
        CreatedAtUtc = created, ExpiresAtUtc = created.AddHours(24), DecidedAtUtc = decided ?? created.AddMinutes(5),
    };

    [Fact]
    public async Task A_code_matching_no_draft_gets_a_fixed_reply()
    {
        var outbox = Outbox();
        Assert.Equal("No pending draft has that code. Nothing was sent.", await outbox.TryHandleWhatsAppAsync("send 0000"));
        Assert.Equal("No pending draft has that code. Nothing was sent.", await outbox.TryHandleWhatsAppAsync("discard 0000"));
    }

    [Fact]
    public async Task Five_wrong_codes_in_ten_minutes_cancel_every_pending_draft()
    {
        var outbox = Outbox();
        var (a, codeA) = await NewDraft(outbox, ToStranger("a"));
        var (b, codeB) = await NewDraft(outbox, ToStranger("b"));
        var wrong = Enumerable.Range(0, 10_000).Select(i => i.ToString("D4"))
            .Where(c => c != codeA && c != codeB).Take(5).ToList();

        for (var i = 0; i < 4; i++)
        {
            _clock.UtcNow = _clock.UtcNow.AddMinutes(2);
            Assert.StartsWith("No pending draft", await outbox.TryHandleWhatsAppAsync($"send {wrong[i]}"));
        }
        var fifth = await outbox.TryHandleWhatsAppAsync($"send {wrong[4]}");

        Assert.Contains("all pending drafts were cancelled (2)", fifth);
        Assert.Equal(MailDraftStatus.Cancelled, (await Draft(a)).Status);
        Assert.Equal(MailDraftStatus.Cancelled, (await Draft(b)).Status);
        Assert.Contains("cancelled", await outbox.TryHandleWhatsAppAsync($"send {codeA}"));
        Assert.Empty(_client.Calls);
    }

    [Fact]
    public async Task Wrong_codes_spread_over_more_than_ten_minutes_do_not_trip()
    {
        var outbox = Outbox();
        var (id, code) = await NewDraft(outbox);
        for (var i = 0; i < 8; i++)
        {
            _clock.UtcNow = _clock.UtcNow.AddMinutes(3);
            await outbox.TryHandleWhatsAppAsync($"send {WrongCode(code)}");
        }
        Assert.Equal(MailDraftStatus.Pending, (await Draft(id)).Status);
    }

    [Theory]
    [InlineData("send 482")]
    [InlineData("send 48211")]
    [InlineData("send #4821")]
    [InlineData("discard 12 34")]
    public async Task Near_misses_are_answered_by_code_and_never_reach_the_agent(string text)
    {
        var reply = await Outbox().TryHandleWhatsAppAsync(text);
        Assert.NotNull(reply);
        Assert.Contains("not understood", reply);
    }

    [Theory]
    [InlineData("send it to Alex")]
    [InlineData("please send 4821")] // no pending draft holds 4821 here
    [InlineData("send 3 ideas for dinner")]
    [InlineData("Send 2 reminders")]
    [InlineData("discard 1 of them")]
    [InlineData("send 4821 please")]
    [InlineData("sending 4 photos")]
    [InlineData("hello")]
    public async Task Ordinary_text_is_not_a_command(string text)
    {
        Assert.Null(await Outbox().TryHandleWhatsAppAsync(text));
    }

    [Fact]
    public async Task Commands_are_ignored_when_the_mailbox_is_off()
    {
        Assert.Null(await Outbox(enabled: false).TryHandleWhatsAppAsync("send 1234"));
    }

    [Fact]
    public async Task A_command_Erda_itself_wrote_never_approves_and_cancels_the_draft()
    {
        var outbox = Outbox();
        var (id, code) = await NewDraft(outbox);
        _echo.RecordOutgoing($"send {code}"); // as WhatsAppSender does for every outgoing text

        var reply = await outbox.TryHandleWhatsAppAsync($"send {code}");

        Assert.Contains("matches a message Erda itself sent", reply);
        Assert.Empty(_client.Calls);
        Assert.Equal(MailDraftStatus.Cancelled, (await Draft(id)).Status);
    }

    // ---------------------------------------------------------------------------
    // The code stays with the owner
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task The_code_never_appears_in_results_logs_or_views()
    {
        var outbox = Outbox();
        var result = await outbox.SendAsync(ToStranger());
        var draft = await Draft(result.DraftId!.Value);
        await outbox.TryHandleWhatsAppAsync($"send {WrongCode(draft.Code)}");
        await outbox.TryHandleWhatsAppAsync($"send {draft.Code}");

        Assert.DoesNotContain(draft.Code, result.Message);
        Assert.All(_log.Lines, line => Assert.DoesNotContain(draft.Code, line));
        Assert.All(_log.Lines, line => Assert.DoesNotContain(Stranger, line));

        var reader = new MailReader(_db);
        var view = await reader.GetDraftAsync(draft.Id);
        Assert.DoesNotContain(draft.Code, JsonSerializer.Serialize(view));
        Assert.DoesNotContain(draft.Code, JsonSerializer.Serialize(await reader.ListDraftsAsync(new MailDraftListQuery())));
        Assert.DoesNotContain(typeof(MailDraftView).GetProperties(), p => p.Name.Contains("Code", StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------------------
    // Startup sweep
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Sends_interrupted_by_a_restart_become_unknown_and_are_never_resent()
    {
        long mailId, draftId;
        await using (var db = await _db.CreateDbContextAsync())
        {
            var mail = new MailRow { Direction = MailDirection.Outbound, Status = MailStatus.Sending, CreatedAtUtc = DateTime.UtcNow };
            var inbound = new MailRow { Direction = MailDirection.Inbound, Status = MailStatus.Processing, CreatedAtUtc = DateTime.UtcNow, Sha256 = "x" };
            var draft = new MailDraftRow
            {
                Status = MailDraftStatus.Sending, Code = "1234", Recipients = Stranger, Subject = "s", Body = "b",
                CreatedAtUtc = DateTime.UtcNow, ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
            };
            db.AddRange(mail, inbound, draft);
            await db.SaveChangesAsync();
            (mailId, draftId) = (mail.Id, draft.Id);
        }

        var swept = await Outbox().SweepInterruptedSendsAsync();

        Assert.Equal(new MailSendSweep(1, 1), swept);
        Assert.Equal(MailStatus.Unknown, (await Mail(mailId)).Status);
        Assert.Equal(MailDraftStatus.Unknown, (await Draft(draftId)).Status);
        Assert.Contains("may or may not", await Outbox().TryHandleWhatsAppAsync("send 1234"));
        Assert.Empty(_client.Calls);
        await using var check = await _db.CreateDbContextAsync();
        Assert.Equal(MailStatus.Processing, (await check.Mail.SingleAsync(m => m.Direction == MailDirection.Inbound)).Status); // not this sweep's
    }

    [Fact]
    public async Task Maintenance_sweeps_at_start_and_announces_expired_drafts()
    {
        var outbox = Outbox();
        var (id, _) = await NewDraft(outbox);
        _whatsApp.Sent.Clear();
        _clock.UtcNow = _clock.UtcNow.AddHours(25);
        var maintenance = new MailMaintenance(outbox, _whatsApp,
            Options.Create(new MailOptions { Enabled = true }),
            Options.Create(new WhatsAppOptions { OwnerNumber = OwnerNumber }),
            NullLogger<MailMaintenance>.Instance);

        await maintenance.RunOnceAsync(CancellationToken.None);

        Assert.Equal(MailDraftStatus.Expired, (await Draft(id)).Status);
        Assert.Contains($"Draft #{id}", Assert.Single(_whatsApp.Sent).Text);
    }
}
