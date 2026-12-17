using Erda.Core.Configuration;
using Erda.Core.Scheduling;
using Erda.Core.Services;
using Erda.Core.Services.Seq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Erda.Tests;

public class ErrorWatchSchedulerTests
{
    private const string OwnerJid = "4915123456789@s.whatsapp.net";

    private static SeqError Err(string id, string template, string level = "Error", DateTimeOffset? ts = null) =>
        new()
        {
            Id = id,
            Level = level,
            MessageTemplate = template,
            RenderedMessage = template,
            Timestamp = ts ?? DateTimeOffset.UtcNow,
        };

    private static SeqError ErrWithVenue(string id, string venue, DateTimeOffset ts) =>
        new()
        {
            Id = id,
            Level = "Error",
            MessageTemplate = "scrape_error",
            RenderedMessage = "scrape_error",
            Timestamp = ts,
            Properties = new Dictionary<string, string> { ["venue"] = venue },
        };

    private static ErrorWatchStateStore TempStore() => new(TestDb.NewFactory());

    private static ErrorWatchScheduler Build(
        FakeSeqClient seq, FakeWhatsAppSender sender, FakeAnalyzer analyzer, IClock clock) =>
        new(
            Options.Create(new ErrorWatchOptions()),
            Options.Create(new SeqOptions { ServerUrl = "http://seq" }),
            Options.Create(new WhatsAppOptions { OwnerNumber = "+49 151 2345 6789" }),
            seq, analyzer, sender, TempStore(), new FakeActivityRecorder(), clock, NullLogger<ErrorWatchScheduler>.Instance);

    private static (ErrorWatchScheduler Scheduler, FakeSeqClient Seq, FakeAnalyzer Analyzer, FakeWhatsAppSender Sender) Make()
    {
        var seq = new FakeSeqClient();
        var analyzer = new FakeAnalyzer();
        var sender = new FakeWhatsAppSender();
        return (Build(seq, sender, analyzer, new FakeClock()), seq, analyzer, sender);
    }

    private static ErrorWatchState StateFrom(int minutesAgo = 10) =>
        new() { LastTimestampUtc = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo) };

    [Fact]
    public async Task New_errors_alert_once_per_signature_then_dedup()
    {
        var (scheduler, seq, analyzer, sender) = Make();
        var opts = new ErrorWatchOptions { AnalyzeErrors = true, MaxAlertsPerPoll = 5 };
        var store = TempStore();
        var state = StateFrom();

        // e3 shares e1's signature (same template) -> only two new signatures.
        seq.Responses.Enqueue([Err("e1", "A {x}"), Err("e2", "B {y}"), Err("e3", "A {x}")]);
        await scheduler.PollOnceAsync(opts, store, state, OwnerJid, default);

        Assert.Equal(2, sender.Sent.Count);
        Assert.Equal(2, analyzer.Calls);

        // Same events returned next poll -> already seen by id -> nothing new.
        seq.Responses.Enqueue([Err("e1", "A {x}"), Err("e2", "B {y}")]);
        await scheduler.PollOnceAsync(opts, store, state, OwnerJid, default);

        Assert.Equal(2, sender.Sent.Count);
    }

    [Fact]
    public async Task Respects_MaxAlertsPerPoll_and_sends_a_summary()
    {
        var seq = new FakeSeqClient();
        var analyzer = new FakeAnalyzer();
        var sender = new FakeWhatsAppSender();
        var scheduler = Build(seq, sender, analyzer, new FakeClock());

        var opts = new ErrorWatchOptions { AnalyzeErrors = false, MaxAlertsPerPoll = 2 };
        seq.Responses.Enqueue([Err("e1", "A"), Err("e2", "B"), Err("e3", "C"), Err("e4", "D")]);

        await scheduler.PollOnceAsync(opts, TempStore(), StateFrom(), OwnerJid, default);

        // 2 alerts + 1 "more suppressed" summary, no analyzer calls.
        Assert.Equal(3, sender.Sent.Count);
        Assert.Equal(0, analyzer.Calls);
        Assert.Contains("more new error", sender.Sent[^1].Text);
    }

    [Fact]
    public async Task Watermark_advances_to_newest_event()
    {
        var (scheduler, seq, _, _) = Make();
        var opts = new ErrorWatchOptions { AnalyzeErrors = false };
        var state = StateFrom();
        var t1 = DateTimeOffset.UtcNow.AddMinutes(-5);
        var t2 = DateTimeOffset.UtcNow.AddMinutes(-1);
        seq.Responses.Enqueue([Err("e1", "A", ts: t1), Err("e2", "B", ts: t2)]);

        await scheduler.PollOnceAsync(opts, TempStore(), state, OwnerJid, default);

        Assert.Equal(t2, state.LastTimestampUtc);
    }

    [Fact]
    public async Task No_events_is_a_noop()
    {
        var (scheduler, _, _, sender) = Make();
        await scheduler.PollOnceAsync(new ErrorWatchOptions(), TempStore(), StateFrom(), OwnerJid, default);
        Assert.Empty(sender.Sent);
    }

    [Fact]
    public async Task Recurring_signature_is_suppressed_within_cooldown_then_re_alerts_after_it()
    {
        var clock = new FakeClock();
        var seq = new FakeSeqClient();
        var sender = new FakeWhatsAppSender();
        var scheduler = Build(seq, sender, new FakeAnalyzer(), clock);
        var opts = new ErrorWatchOptions { MaxAlertsPerPoll = 5, ReAlertAfter = TimeSpan.FromHours(6) };
        var store = TempStore();
        var state = new ErrorWatchState { LastTimestampUtc = clock.UtcNow.AddMinutes(-10) };

        // First occurrence -> alert.
        seq.Responses.Enqueue([Err("e1", "scrape_error", ts: clock.UtcNow)]);
        await scheduler.PollOnceAsync(opts, store, state, OwnerJid, default);
        Assert.Single(sender.Sent);

        // Same signature an hour later (new event id) -> within cooldown -> suppressed.
        clock.UtcNow = clock.UtcNow.AddHours(1);
        seq.Responses.Enqueue([Err("e2", "scrape_error", ts: clock.UtcNow)]);
        await scheduler.PollOnceAsync(opts, store, state, OwnerJid, default);
        Assert.Single(sender.Sent);

        // Same signature past the cooldown -> re-alerts.
        clock.UtcNow = clock.UtcNow.AddHours(6);
        seq.Responses.Enqueue([Err("e3", "scrape_error", ts: clock.UtcNow)]);
        await scheduler.PollOnceAsync(opts, store, state, OwnerJid, default);
        Assert.Equal(2, sender.Sent.Count);
    }

    [Fact]
    public async Task Without_ReAlertAfter_a_recurring_signature_never_re_alerts()
    {
        var clock = new FakeClock();
        var seq = new FakeSeqClient();
        var sender = new FakeWhatsAppSender();
        var scheduler = Build(seq, sender, new FakeAnalyzer(), clock);
        var opts = new ErrorWatchOptions { MaxAlertsPerPoll = 5 }; // ReAlertAfter null
        var store = TempStore();
        var state = new ErrorWatchState { LastTimestampUtc = clock.UtcNow.AddMinutes(-10) };

        seq.Responses.Enqueue([Err("e1", "scrape_error", ts: clock.UtcNow)]);
        await scheduler.PollOnceAsync(opts, store, state, OwnerJid, default);

        clock.UtcNow = clock.UtcNow.AddDays(30);
        seq.Responses.Enqueue([Err("e2", "scrape_error", ts: clock.UtcNow)]);
        await scheduler.PollOnceAsync(opts, store, state, OwnerJid, default);

        Assert.Single(sender.Sent);
    }

    [Fact]
    public async Task Signature_properties_split_distinct_values_into_separate_alerts()
    {
        var clock = new FakeClock();
        var seq = new FakeSeqClient();
        var sender = new FakeWhatsAppSender();
        var scheduler = Build(seq, sender, new FakeAnalyzer(), clock);
        var opts = new ErrorWatchOptions { MaxAlertsPerPoll = 5, SignatureProperties = "venue" };
        var state = new ErrorWatchState { LastTimestampUtc = clock.UtcNow.AddMinutes(-10) };

        // Same constant template, different venue -> two signatures -> two alerts, each naming its venue.
        seq.Responses.Enqueue([ErrWithVenue("e1", "Konzerthaus", clock.UtcNow), ErrWithVenue("e2", "Philharmonie", clock.UtcNow)]);
        await scheduler.PollOnceAsync(opts, TempStore(), state, OwnerJid, default);

        Assert.Equal(2, sender.Sent.Count);
        Assert.Contains(sender.Sent, m => m.Text.Contains("Konzerthaus"));
        Assert.Contains(sender.Sent, m => m.Text.Contains("Philharmonie"));
    }

    [Fact]
    public async Task Poll_failures_log_as_error_only_after_several_in_a_row()
    {
        // Two failures, a success (resets the count), then failures from there on.
        var seq = new FlakySeqClient(call => call != 3);
        var logger = new LevelLogger();
        using var scheduler = new ErrorWatchScheduler(
            Options.Create(new ErrorWatchOptions { Enabled = true, PollInterval = TimeSpan.FromMilliseconds(5), MinLevel = "Warning" }),
            Options.Create(new SeqOptions { ServerUrl = "http://seq" }),
            Options.Create(new WhatsAppOptions { OwnerNumber = "+49 151 2345 6789" }),
            seq, new FakeAnalyzer(), new FakeWhatsAppSender(), TempStore(), new FakeActivityRecorder(), new FakeClock(), logger);

        await scheduler.StartAsync(default);
        await logger.FirstError.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await scheduler.StopAsync(default);

        Assert.Equal(
            [LogLevel.Information, LogLevel.Information, LogLevel.Information, LogLevel.Information, LogLevel.Error],
            logger.FailureLevels.Take(5));
    }

    private sealed class FlakySeqClient(Func<int, bool> fails) : ISeqClient
    {
        private int _calls;

        public Task<IReadOnlyList<SeqError>> QueryErrorsAsync(
            string filter, DateTimeOffset? fromUtc, int count, CancellationToken cancellationToken = default) =>
            fails(++_calls)
                ? Task.FromException<IReadOnlyList<SeqError>>(new HttpRequestException("Network is unreachable"))
                : Task.FromResult<IReadOnlyList<SeqError>>([]);
    }

    /// <summary>Records the level of every log call that carries an exception.</summary>
    private sealed class LevelLogger : ILogger<ErrorWatchScheduler>
    {
        public List<LogLevel> FailureLevels { get; } = [];
        public TaskCompletionSource FirstError { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is null) return;
            FailureLevels.Add(logLevel);
            if (logLevel == LogLevel.Error) FirstError.TrySetResult();
        }
    }
}
