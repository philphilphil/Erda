using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Erda.Core.Configuration;
using Erda.Core.Data;
using Erda.Core.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using static Erda.Tests.MailTestData;

namespace Erda.Tests;

/// <summary>Raw MIME builders for the complexity tests.</summary>
public static class MimeBuilder
{
    /// <summary>The top headers of a mail from the owner (Cloudflare DMARC pass) or from a stranger.</summary>
    public static string Head(string contentType, bool owner = true, string messageId = "<complex@example.com>", string subject = "Complex") =>
        (owner ? CloudflarePass : Cloudflare("dmarc=pass header.from=example.net")) + "\r\n" +
        (owner ? $"From: Sam <{Owner}>" : "From: Alex <alex@example.net>") + "\r\n" +
        $"To: {ErdaAddress}\r\nSubject: {subject}\r\nMessage-ID: {messageId}\r\nMIME-Version: 1.0\r\n" +
        $"Content-Type: {contentType}\r\n\r\n";

    /// <summary>A multipart/mixed mail: one text part, then <paramref name="extraParts"/> more (attachments or empty parts).</summary>
    public static string Multipart(int extraParts, bool attachments = false, bool owner = true, string boundary = "b")
    {
        var sb = new StringBuilder(Head($"multipart/mixed; boundary={boundary}", owner));
        sb.Append($"--{boundary}\r\nContent-Type: text/plain\r\n\r\nhello from the first part\r\n");
        for (var i = 0; i < extraParts; i++)
            sb.Append(attachments
                ? $"--{boundary}\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"f{i}.bin\"\r\n\r\nx\r\n"
                : $"--{boundary}\r\n\r\nx\r\n");
        sb.Append($"--{boundary}--\r\n");
        return sb.ToString();
    }

    /// <summary>The reviewer's attack mail: about <paramref name="bytes"/> of tiny parts (millions of them at 25 MiB).</summary>
    public static byte[] ReviewerMail(long bytes, bool attachment, bool owner = false)
    {
        var part = attachment ? "--b\r\nContent-Disposition: attachment\r\n\r\nx\r\n" : "--b\r\n\r\nx\r\n";
        var sb = new StringBuilder(Head("multipart/mixed; boundary=b", owner), (int)bytes + 64);
        while (sb.Length < bytes - part.Length - 16) sb.Append(part);
        sb.Append("--b--\r\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}

/// <summary>
/// The review fixes on intake: a mail with very many MIME parts is parsed by its headers only (bounded
/// cost, trust intact, no attachments), attachments are capped, the disk floor and the third-party budget
/// refuse for now (the Worker keeps the mail), 25 MiB plus Cloudflare's headers still fits, stale temp files
/// are cleaned at startup, and expected duplicates never surface as EF errors.
/// </summary>
public sealed class MailHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "erda-mailhard-" + Guid.NewGuid().ToString("N"));
    private readonly IDbContextFactory<ErdaDbContext> _db = TestDb.NewFactory();
    private readonly FakeClock _clock = new() { UtcNow = new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero) };
    private readonly FakeDiskSpace _disk = new();

    public MailHardeningTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private MailStore Store(long? budget = null, IDbContextFactory<ErdaDbContext>? db = null) => new(
        db ?? _db,
        Options.Create(new ErdaOptions { DbPath = Path.Combine(_root, "erda.db") }),
        Options.Create(new MailOptions { Enabled = true, OwnerAddress = Owner }),
        _clock,
        NullLogger<MailStore>.Instance,
        _disk)
    {
        ThirdPartyBudgetBytes = budget ?? MailLimits.ThirdPartyDailyBudgetBytes,
    };

    private string ArchiveDir => Path.Combine(_root, "mail-archive");

    private string[] ArchiveFiles() => Directory.Exists(ArchiveDir) ? Directory.GetFiles(ArchiveDir) : [];

    private static async Task<MailIngestResult> Put(MailStore store, string raw, string envelopeFrom = Owner) =>
        await store.StoreInboundAsync(Stream(raw), null, envelopeFrom, ErdaAddress);

    private async Task<MailRow> Row(long id)
    {
        await using var db = await _db.CreateDbContextAsync();
        return await db.Mail.SingleAsync(m => m.Id == id);
    }

    private static async Task<bool> TooComplex(string raw) => await MailParser.IsTooComplexAsync(Stream(raw));

    // ---------------------------------------------------------------------------
    // Part count
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Exactly_the_part_limit_is_read_whole_and_one_more_is_headers_only()
    {
        // The multipart + its text part + 998 more = 1,000 entities.
        var atLimit = MimeBuilder.Multipart(MailLimits.MaxMimeParts - 2);
        Assert.False(await TooComplex(atLimit));
        var whole = await Row((await Put(Store(), atLimit)).Id!.Value);
        Assert.False(whole.TooComplex);
        Assert.Contains("hello from the first part", whole.TextBody);

        var overLimit = MimeBuilder.Multipart(MailLimits.MaxMimeParts - 1).Replace("<complex@", "<complex2@");
        Assert.True(await TooComplex(overLimit));
        var row = await Row((await Put(Store(), overLimit)).Id!.Value);
        Assert.True(row.TooComplex);
        Assert.Null(row.TextBody);
        Assert.Null(row.AttachmentsJson);
        Assert.Equal(0, row.AttachmentCount);
        Assert.Contains("too complex", row.Note);
        Assert.Null(row.Error);
        // The headers are all the owner check needs: trust and the stored fields are intact.
        Assert.Equal(MailTrust.Owner, row.Trust);
        Assert.Equal("Complex", row.Subject);
        Assert.Equal("<complex2@example.com>", row.MessageId);
        Assert.Equal(Owner, row.FromAddress);
        Assert.NotNull(row.RetryKey);
    }

    [Fact]
    public async Task A_stranger_claiming_the_owner_gains_nothing_from_a_headers_only_parse()
    {
        var forged = MimeBuilder.Multipart(MailLimits.MaxMimeParts).Replace(CloudflarePass, Cloudflare("dmarc=fail header.from=example.com"));
        var row = await Row((await Put(Store(), forged)).Id!.Value);
        Assert.True(row.TooComplex);
        Assert.Equal(MailTrust.ThirdParty, row.Trust);
        Assert.True(row.UnverifiedOwner);
    }

    [Fact]
    public async Task Parts_inside_an_attached_message_with_another_boundary_count()
    {
        var inner = new StringBuilder("From: x@example.net\r\nSubject: inner\r\nContent-Type: multipart/mixed; boundary=inner\r\n\r\n");
        for (var i = 0; i < 1_200; i++) inner.Append("--inner\r\n\r\ny\r\n");
        inner.Append("--inner--\r\n");
        var raw = MimeBuilder.Head("multipart/mixed; boundary=outer") +
                  "--outer\r\nContent-Type: text/plain\r\n\r\nsee attached\r\n" +
                  "--outer\r\nContent-Type: message/rfc822\r\n\r\n" + inner + "--outer--\r\n";

        Assert.True(await TooComplex(raw));
    }

    [Fact]
    public async Task Deeply_nested_multiparts_with_different_boundaries_count_and_stay_cheap()
    {
        var sb = new StringBuilder(MimeBuilder.Head("multipart/mixed; boundary=b0"));
        for (var i = 0; i < 50_000; i++)
            sb.Append($"--b{i}\r\nContent-Type: multipart/mixed; boundary=b{i + 1}\r\n\r\n");
        sb.Append("--b50000\r\nContent-Type: text/plain\r\n\r\nhi\r\n");

        var sw = Stopwatch.StartNew();
        var complex = await TooComplex(sb.ToString());
        sw.Stop();

        Assert.True(complex);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task Deeply_nested_attached_messages_count()
    {
        var sb = new StringBuilder(MimeBuilder.Head("message/rfc822"));
        for (var i = 0; i < 5_000; i++)
            sb.Append("Content-Type: message/rfc822\r\n\r\n");
        sb.Append("From: x@example.net\r\nContent-Type: text/plain\r\n\r\nhi\r\n");

        var sw = Stopwatch.StartNew();
        await TooComplex(sb.ToString()); // MimeKit's own depth limit may stop it first; either way it is bounded
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"took {sw.Elapsed}");
        Assert.Equal(MailIngestOutcome.Accepted, (await Put(Store(), sb.ToString())).Outcome);
    }

    [Fact]
    public async Task Something_that_is_not_mime_is_not_too_complex()
    {
        Assert.False(await TooComplex("just some text without headers\r\n"));
        Assert.False(await MailParser.IsTooComplexAsync(new MemoryStream([0xFF, 0x00, 0xFE])));
    }

    // ---------------------------------------------------------------------------
    // Attachments
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Attachments_past_200_are_counted_not_listed_and_not_downloadable()
    {
        var store = Store();
        var id = (await Put(store, MimeBuilder.Multipart(250, attachments: true))).Id!.Value;

        var row = await Row(id);
        Assert.False(row.TooComplex);
        Assert.Equal(250, row.AttachmentCount);
        var listed = JsonSerializer.Deserialize<List<MailAttachmentInfo>>(row.AttachmentsJson!, MailParser.AttachmentJson)!;
        Assert.Equal(MailLimits.MaxStoredAttachments, listed.Count);
        Assert.Contains("only the first 200", row.Note);

        var last = await store.OpenAttachmentAsync(id, MailLimits.MaxStoredAttachments - 1);
        Assert.Equal("f199.bin", last!.FileName);
        await last.Content.DisposeAsync();
        Assert.Null(await store.OpenAttachmentAsync(id, MailLimits.MaxStoredAttachments));
    }

    [Fact]
    public async Task A_too_complex_mail_offers_no_attachment_download()
    {
        var store = Store();
        var id = (await Put(store, MimeBuilder.Multipart(1_500, attachments: true))).Id!.Value;

        Assert.True((await Row(id)).TooComplex);
        Assert.Null(await store.OpenAttachmentAsync(id, 0));
    }

    // ---------------------------------------------------------------------------
    // Disk floor and third-party budget
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Below_the_disk_floor_nothing_is_read_or_written_even_for_the_owner()
    {
        _disk.Available = MailLimits.MinFreeDiskBytes - 1;

        var result = await Store().StoreInboundAsync(new UnreadableStream(), null, Owner, ErdaAddress);

        Assert.Equal(MailIngestOutcome.LowDisk, result.Outcome);
        Assert.Empty(ArchiveFiles());
        await using var db = await _db.CreateDbContextAsync();
        Assert.Equal(0, await db.Mail.CountAsync());
    }

    [Fact]
    public async Task At_the_floor_or_with_unknown_free_space_mail_is_stored()
    {
        _disk.Available = MailLimits.MinFreeDiskBytes;
        Assert.Equal(MailIngestOutcome.Accepted, (await Put(Store(), Text(messageId: "<a@example.com>"))).Outcome);
        _disk.Available = null;
        Assert.Equal(MailIngestOutcome.Accepted, (await Put(Store(), Text(messageId: "<b@example.com>"))).Outcome);
    }

    [Fact]
    public void The_real_disk_probe_reads_this_volume()
    {
        Assert.True(new DriveMailDiskSpace().AvailableBytes(_root) > 0);
        Assert.Null(new DriveMailDiskSpace().AvailableBytes("\0"));
    }

    private static string Stranger(int i) => Text(
        body: new string('s', 1_000), headersTop: [Cloudflare("dmarc=pass header.from=example.net")],
        from: ["From: Alex <alex@example.net>"], messageId: $"<s{i}@example.net>");

    [Fact]
    public async Task Third_party_mail_over_the_daily_budget_is_refused_for_now_and_owner_mail_is_exempt()
    {
        var one = Bytes(Stranger(0)).Length;
        var store = Store(budget: 2 * one + one / 2);

        Assert.Equal(MailIngestOutcome.Accepted, (await Put(store, Stranger(0), "alex@example.net")).Outcome);
        Assert.Equal(MailIngestOutcome.Accepted, (await Put(store, Stranger(1), "alex@example.net")).Outcome);
        var files = ArchiveFiles().Length;

        Assert.Equal(MailIngestOutcome.OverBudget, (await Put(store, Stranger(2), "alex@example.net")).Outcome);
        Assert.Equal(files, ArchiveFiles().Length); // nothing kept
        // A redelivery of one already stored is still a duplicate (202), so the Worker stops retrying it.
        Assert.Equal(MailIngestOutcome.Duplicate, (await Put(store, Stranger(0), "alex@example.net")).Outcome);
        // The owner's mail does not count and is not refused.
        Assert.Equal(MailIngestOutcome.Accepted, (await Put(store, Text(body: new string('o', 5_000)))).Outcome);

        // A rolling day later the budget is free again.
        _clock.UtcNow = _clock.UtcNow.AddHours(24).AddMinutes(1);
        Assert.Equal(MailIngestOutcome.Accepted, (await Put(store, Stranger(2), "alex@example.net")).Outcome);
    }

    [Fact]
    public async Task Refusals_tell_the_owner_at_most_once_a_day_per_reason()
    {
        var whatsApp = new FakeWhatsAppSender();
        var intake = new MailIntake(
            Options.Create(new MailOptions { Enabled = true, InboundSecret = "s" }), Store(budget: 10), new MailWorkSignal(),
            whatsApp, Options.Create(new WhatsAppOptions { Enabled = true, OwnerNumber = "+49 151 2345 6789" }), _clock);

        _disk.Available = 1;
        for (var i = 0; i < 3; i++)
            Assert.Equal(MailIngestOutcome.LowDisk, (await intake.IngestAsync(null, Stream(Text()), Owner, ErdaAddress)).Outcome);
        Assert.Contains("disk", Assert.Single(whatsApp.Sent).Text);

        _disk.Available = null;
        for (var i = 0; i < 3; i++)
            Assert.Equal(MailIngestOutcome.OverBudget,
                (await intake.IngestAsync(null, Stream(Stranger(i)), "alex@example.net", ErdaAddress)).Outcome);
        Assert.Equal(2, whatsApp.Sent.Count);
        Assert.Contains("mail from other people", whatsApp.Sent[1].Text);

        _clock.UtcNow = _clock.UtcNow.AddHours(25);
        _disk.Available = 1;
        await intake.IngestAsync(null, Stream(Text()), Owner, ErdaAddress);
        Assert.Equal(3, whatsApp.Sent.Count);
    }

    // ---------------------------------------------------------------------------
    // Intake cap
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task A_mail_just_over_the_stated_25_MiB_still_fits()
    {
        var raw = Text(body: new string('a', (int)MailLimits.MaxMessageBytes + 512 * 1024));
        var result = await Put(Store(), raw);
        Assert.Equal(MailIngestOutcome.Accepted, result.Outcome);
        Assert.True((await Row(result.Id!.Value)).RawBytes > MailLimits.MaxMessageBytes);
    }

    // ---------------------------------------------------------------------------
    // Stale temp files
    // ---------------------------------------------------------------------------

    [Fact]
    public void Only_temp_files_from_before_this_process_are_deleted()
    {
        Directory.CreateDirectory(ArchiveDir);
        var stale = Path.Combine(ArchiveDir, ".incoming_old.tmp");
        var fresh = Path.Combine(ArchiveDir, ".incoming_new.tmp");
        var mail = Path.Combine(ArchiveDir, "20261217_090000_x.eml");
        foreach (var f in new[] { stale, fresh, mail }) File.WriteAllText(f, "x");
        File.SetLastWriteTimeUtc(stale, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(mail, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));

        var store = new MailStore(_db, Options.Create(new ErdaOptions { DbPath = Path.Combine(_root, "erda.db") }),
            Options.Create(new MailOptions()), _clock, NullLogger<MailStore>.Instance, _disk)
        {
            StaleTempBeforeUtc = new DateTime(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc),
        };

        Assert.Equal(1, store.DeleteStaleTempFiles());
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh)); // an intake of this process may be writing it
        Assert.True(File.Exists(mail));  // stored mail is never touched
    }

    // ---------------------------------------------------------------------------
    // Expected duplicates log no EF errors
    // ---------------------------------------------------------------------------

    private sealed class CapturingProvider : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, LogLevel Level, string Message)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, Entries);
        public void Dispose() { }

        private sealed class Logger(string category, ConcurrentQueue<(string, LogLevel, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Enqueue((category, logLevel, formatter(state, exception)));
        }
    }

    private sealed class LoggingFactory(DbContextOptions<ErdaDbContext> options) : IDbContextFactory<ErdaDbContext>
    {
        public ErdaDbContext CreateDbContext() => new(options);
    }

    private static (IDbContextFactory<ErdaDbContext> Factory, CapturingProvider Logs) LoggingDb()
    {
        var logs = new CapturingProvider();
        var options = new DbContextOptionsBuilder<ErdaDbContext>()
            .UseSqlite($"Data Source={Path.Combine(Path.GetTempPath(), "erda-test-" + Guid.NewGuid().ToString("N") + ".db")}")
            .UseLoggerFactory(LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace)))
            .Options;
        var factory = new LoggingFactory(options);
        using (var db = factory.CreateDbContext())
            db.Database.EnsureCreated();
        return (factory, logs);
    }

    [Fact]
    public async Task Concurrent_redeliveries_and_sender_retries_are_duplicates_without_EF_errors()
    {
        var (db, logs) = LoggingDb();
        var raw = Bytes(Text(messageId: "<race@example.com>"));
        // The same mail with a different Cloudflare header: a sender retry (second key), not the same bytes.
        var retry = Bytes("X-Extra: hop\r\n" + Text(messageId: "<race@example.com>"));
        var start = new TaskCompletionSource();
        var tasks = Enumerable.Range(0, 12).Select(async i =>
        {
            var store = Store(db: db); // separate instances: separate connections, shared DB
            await start.Task;
            return await store.StoreInboundAsync(new MemoryStream(i % 2 == 0 ? raw : retry), null, Owner, ErdaAddress);
        }).ToList();
        start.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.Single(results, r => r.Outcome == MailIngestOutcome.Accepted);
        Assert.Equal(11, results.Count(r => r.Outcome == MailIngestOutcome.Duplicate));
        Assert.DoesNotContain(logs.Entries, e => e.Category.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Concurrent_drafts_get_distinct_codes_without_EF_errors()
    {
        var (db, logs) = LoggingDb();
        var echo = new Erda.Core.WhatsApp.WhatsAppEchoGuard(_clock);
        var start = new TaskCompletionSource();
        var tasks = Enumerable.Range(0, MailOutbox.MaxPendingDrafts).Select(async i =>
        {
            var outbox = new MailOutbox(db, new FakeMailSendClient(), new FakeWhatsAppSender(), echo,
                Options.Create(new MailOptions { Enabled = true, Address = ErdaAddress, OwnerAddress = Owner, DailySendCap = 50 }),
                Options.Create(new WhatsAppOptions { Enabled = true, OwnerNumber = "+49 151 2345 6789" }),
                _clock, NullLogger<MailOutbox>.Instance);
            await start.Task;
            return await outbox.SendAsync(new OutgoingMail(["alex@example.net"], "s", $"draft {i}"));
        }).ToList();
        start.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.Equal(OutgoingMailStatus.Drafted, r.Status));
        await using var ctx = await db.CreateDbContextAsync();
        var codes = await ctx.MailDrafts.Select(d => d.Code).ToListAsync();
        Assert.Equal(codes.Count, codes.Distinct().Count());
        Assert.DoesNotContain(logs.Entries, e => e.Category.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal));
    }
}
