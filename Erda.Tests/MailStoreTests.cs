using System.Text;
using System.Text.Json;
using Erda.Core.Configuration;
using Erda.Core.Data;
using Erda.Core.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using static Erda.Tests.MailTestData;

namespace Erda.Tests;

/// <summary>
/// <see cref="MailStore"/>: raw mail is stored durably in <c>mail-archive/</c> with a parsed row, deduplicated
/// on the raw bytes (also under concurrency), size-capped without trusting Content-Length, kept even when it
/// is not valid MIME, and drained through claim/complete/fail with a startup sweep that never re-runs a
/// row a dead process had claimed.
/// </summary>
public sealed class MailStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "erda-mail-" + Guid.NewGuid().ToString("N"));
    private readonly IDbContextFactory<ErdaDbContext> _db = TestDb.NewFactory();
    private readonly FakeClock _clock = new();

    public MailStoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private MailStore Store(string owner = Owner) => new(
        _db,
        Options.Create(new ErdaOptions { DbPath = Path.Combine(_root, "erda.db") }),
        Options.Create(new MailOptions { Enabled = true, OwnerAddress = owner }),
        _clock,
        NullLogger<MailStore>.Instance,
        _disk);

    private readonly FakeDiskSpace _disk = new();

    private string ArchiveDir => Path.Combine(_root, "mail-archive");

    private string[] ArchiveFiles() =>
        Directory.Exists(ArchiveDir) ? Directory.GetFiles(ArchiveDir) : [];

    private async Task<long> StoreOk(MailStore store, string raw, string envelopeFrom = Owner)
    {
        var result = await store.StoreInboundAsync(Stream(raw), null, envelopeFrom, ErdaAddress);
        Assert.Equal(MailIngestOutcome.Accepted, result.Outcome);
        return result.Id!.Value;
    }

    private async Task<MailRow> Row(long id)
    {
        await using var db = await _db.CreateDbContextAsync();
        return await db.Mail.SingleAsync(m => m.Id == id);
    }

    // ---------------------------------------------------------------------------
    // Intake
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Stores_the_raw_bytes_and_a_pending_parsed_row()
    {
        var store = Store();
        var raw = Text(body: "Please remind me.", subject: "Reminder");

        var id = await StoreOk(store, raw, envelopeFrom: "<sam@example.com>");

        var row = await Row(id);
        Assert.Equal(MailDirection.Inbound, row.Direction);
        Assert.Equal(MailStatus.Pending, row.Status);
        Assert.Equal(MailTrust.Owner, row.Trust);
        Assert.False(row.UnverifiedOwner);
        Assert.False(row.Automated);
        Assert.Equal(Owner, row.EnvelopeFrom); // angle brackets stripped
        Assert.Equal(ErdaAddress, row.EnvelopeTo);
        Assert.Equal(Owner, row.FromAddress);
        Assert.Equal("Reminder", row.Subject);
        Assert.Equal("Please remind me.", row.TextBody?.Trim());
        Assert.Equal("<m1@example.com>", row.MessageId);
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.FromHours(1)), row.DateHeader);
        Assert.Equal(_clock.UtcNow.UtcDateTime, row.CreatedAtUtc);
        Assert.Equal(DateTimeKind.Utc, row.CreatedAtUtc.Kind);
        Assert.Equal(Bytes(raw).Length, row.RawBytes);
        Assert.Equal(64, row.Sha256!.Length);
        Assert.Null(row.Error);

        // Byte-for-byte in mail-archive/ under a generated name, and nothing else left there.
        var file = Assert.Single(ArchiveFiles());
        Assert.Equal(row.RawFileName, Path.GetFileName(file));
        Assert.EndsWith(".eml", file);
        Assert.Equal(Bytes(raw), await File.ReadAllBytesAsync(file));
        await using var opened = await store.OpenRawAsync(id);
        Assert.NotNull(opened);
    }

    [Fact]
    public async Task Spoofed_owner_is_stored_third_party_and_flagged()
    {
        var store = Store();
        var raw = Text(headersTop: [Cloudflare("dmarc=fail header.from=example.com")]);

        var row = await Row(await StoreOk(store, raw));

        Assert.Equal(MailTrust.ThirdParty, row.Trust);
        Assert.True(row.UnverifiedOwner);
    }

    [Fact]
    public async Task A_stranger_is_third_party_and_not_flagged()
    {
        var store = Store();
        var raw = Text(headersTop: [Cloudflare("dmarc=pass header.from=example.net")], from: ["From: alex@example.net"]);

        var row = await Row(await StoreOk(store, raw, envelopeFrom: "alex@example.net"));

        Assert.Equal(MailTrust.ThirdParty, row.Trust);
        Assert.False(row.UnverifiedOwner);
        Assert.False(row.Automated);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<>")]
    [InlineData("  ")]
    [InlineData(null)]
    public async Task Empty_envelope_sender_is_a_bounce_and_automated_even_from_the_owner(string? envelopeFrom)
    {
        var store = Store();
        var result = await store.StoreInboundAsync(Stream(Text()), null, envelopeFrom, ErdaAddress);

        var row = await Row(result.Id!.Value);
        Assert.Equal("", row.EnvelopeFrom);
        Assert.True(row.Automated);
        Assert.Equal(MailTrust.Owner, row.Trust); // trust is about who wrote it; Automated keeps it from a turn
    }

    [Theory]
    [InlineData("Auto-Submitted: auto-replied", true)]
    [InlineData("Auto-Submitted: auto-generated; owner-email=\"x@example.net\"", true)]
    [InlineData("Auto-Submitted: AUTO-NOTIFIED", true)]
    [InlineData("Auto-Submitted:", true)]
    [InlineData("Auto-Submitted: no", false)]
    [InlineData("Auto-Submitted: No (a human wrote this)", false)]
    [InlineData("Precedence: bulk", true)]
    [InlineData("Precedence: LIST", true)]
    [InlineData("Precedence: junk", true)]
    [InlineData("Precedence: first-class", false)]
    public async Task Automated_headers_are_flagged(string header, bool automated)
    {
        var store = Store();
        var row = await Row(await StoreOk(store, Text(extraHeaders: [header])));
        Assert.Equal(automated, row.Automated);
    }

    [Fact]
    public async Task Any_of_several_auto_submitted_headers_counts()
    {
        var store = Store();
        var row = await Row(await StoreOk(store, Text(extraHeaders: ["Auto-Submitted: no", "Auto-Submitted: auto-replied"])));
        Assert.True(row.Automated);
    }

    [Fact]
    public async Task Empty_body_is_refused_and_leaves_nothing()
    {
        var result = await Store().StoreInboundAsync(new MemoryStream(), null, Owner, ErdaAddress);

        Assert.Equal(MailIngestOutcome.Empty, result.Outcome);
        Assert.Empty(ArchiveFiles());
        await using var db = await _db.CreateDbContextAsync();
        Assert.Equal(0, await db.Mail.CountAsync());
    }

    // ---------------------------------------------------------------------------
    // Size cap
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Too_large_without_a_declared_length_is_refused_after_reading_just_past_the_cap()
    {
        var body = new UnknownLengthStream(MailLimits.MaxIntakeBytes + 10 * 1024 * 1024);

        var result = await Store().StoreInboundAsync(body, declaredLength: null, Owner, ErdaAddress);

        Assert.Equal(MailIngestOutcome.TooLarge, result.Outcome);
        Assert.True(body.BytesRead <= MailLimits.MaxIntakeBytes + 81920, $"read {body.BytesRead} bytes");
        Assert.Empty(ArchiveFiles()); // the partial temp file is gone
        await using var db = await _db.CreateDbContextAsync();
        Assert.Equal(0, await db.Mail.CountAsync());
    }

    [Fact]
    public async Task A_declared_length_under_the_cap_is_not_trusted()
    {
        var body = new UnknownLengthStream(MailLimits.MaxIntakeBytes + 1);

        var result = await Store().StoreInboundAsync(body, declaredLength: 100, Owner, ErdaAddress);

        Assert.Equal(MailIngestOutcome.TooLarge, result.Outcome);
        Assert.Empty(ArchiveFiles());
    }

    [Fact]
    public async Task A_declared_length_over_the_cap_is_refused_without_reading()
    {
        var result = await Store().StoreInboundAsync(new UnreadableStream(), MailLimits.MaxIntakeBytes + 1, Owner, ErdaAddress);

        Assert.Equal(MailIngestOutcome.TooLarge, result.Outcome);
    }

    [Fact]
    public async Task Exactly_the_cap_is_accepted()
    {
        var body = new UnknownLengthStream(MailLimits.MaxIntakeBytes);

        var result = await Store().StoreInboundAsync(body, declaredLength: null, Owner, ErdaAddress);

        Assert.Equal(MailIngestOutcome.Accepted, result.Outcome);
        Assert.Equal(MailLimits.MaxIntakeBytes, (await Row(result.Id!.Value)).RawBytes);
    }

    // ---------------------------------------------------------------------------
    // Dedup
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task The_same_bytes_twice_are_a_duplicate_of_the_first_row()
    {
        var store = Store();
        var first = await StoreOk(store, Text());

        var second = await store.StoreInboundAsync(Stream(Text()), null, Owner, ErdaAddress);

        Assert.Equal(MailIngestOutcome.Duplicate, second.Outcome);
        Assert.Equal(first, second.Id);
        Assert.Single(ArchiveFiles());
    }

    [Fact]
    public async Task Same_message_id_with_different_bytes_is_not_a_duplicate()
    {
        var store = Store();
        await StoreOk(store, Text(body: "one"));

        var second = await store.StoreInboundAsync(Stream(Text(body: "two")), null, Owner, ErdaAddress);

        Assert.Equal(MailIngestOutcome.Accepted, second.Outcome);
    }

    [Fact]
    public async Task Concurrent_deliveries_of_the_same_mail_store_it_exactly_once()
    {
        var raw = Bytes(Text(body: new string('x', 200_000)));
        var start = new TaskCompletionSource();
        var tasks = Enumerable.Range(0, 12).Select(async _ =>
        {
            await start.Task;
            return await Store().StoreInboundAsync(new MemoryStream(raw), null, Owner, ErdaAddress); // separate instances, shared DB
        }).ToList();

        start.SetResult();
        var results = await Task.WhenAll(tasks);

        var accepted = Assert.Single(results, r => r.Outcome == MailIngestOutcome.Accepted);
        Assert.All(results.Where(r => r != accepted), r =>
        {
            Assert.Equal(MailIngestOutcome.Duplicate, r.Outcome);
            Assert.Equal(accepted.Id, r.Id);
        });
        await using var db = await _db.CreateDbContextAsync();
        Assert.Equal(1, await db.Mail.CountAsync());
        var file = Assert.Single(ArchiveFiles()); // losers removed their copies; no temp files left
        Assert.Equal((await Row(accepted.Id!.Value)).RawFileName, Path.GetFileName(file));
    }

    // ---------------------------------------------------------------------------
    // Second key: a sender's retry with different headers added on the way in
    // ---------------------------------------------------------------------------

    /// <summary>The same mail as it might arrive on a later SMTP attempt: new Received, ARC and Cloudflare headers.</summary>
    private static string Retry(string authResults = CloudflarePass, string hop = "1") => Text(headersTop:
    [
        $"Received: from mx{hop}.example.com (mx{hop}.example.com [192.0.2.{hop}]) by mx.cloudflare.net; Thu, 17 Dec 2026 10:0{hop}:00 +0000",
        authResults,
        $"ARC-Seal: i=1; a=rsa-sha256; d=example.com; s=arc; cv=none; b=seal{hop}",
        $"ARC-Authentication-Results: i=1; mx.cloudflare.net; dmarc=pass header.from=example.com; hop={hop}",
    ]);

    private async Task<string?> RetryKeyOf(long id) => (await Row(id)).RetryKey;

    [Fact]
    public async Task A_genuine_retry_with_new_transit_headers_is_a_duplicate()
    {
        var store = Store();
        var first = await StoreOk(store, Retry(hop: "1"));

        var retry = await store.StoreInboundAsync(Stream(Retry(hop: "2")), null, Owner, ErdaAddress);

        Assert.Equal(MailIngestOutcome.Duplicate, retry.Outcome);
        Assert.Equal(first, retry.Id);
        Assert.Single(ArchiveFiles());
        Assert.NotNull(await RetryKeyOf(first));
    }

    [Fact]
    public async Task A_forged_third_party_copy_cannot_suppress_the_owners_real_mail()
    {
        var store = Store();
        // Same Message-ID, From and body, but it fails DMARC: it arrives first, as third-party.
        var forged = await StoreOk(store, Retry(authResults: Cloudflare("dmarc=fail header.from=example.com"), hop: "9"),
            envelopeFrom: "mallory@example.net");

        var real = await store.StoreInboundAsync(Stream(Retry(hop: "1")), null, Owner, ErdaAddress);

        Assert.Equal(MailIngestOutcome.Accepted, real.Outcome);
        Assert.Equal(MailTrust.ThirdParty, (await Row(forged)).Trust);
        Assert.Equal(MailTrust.Owner, (await Row(real.Id!.Value)).Trust);
        Assert.NotEqual(await RetryKeyOf(forged), await RetryKeyOf(real.Id!.Value));
    }

    [Fact]
    public async Task The_owners_mail_does_not_suppress_a_later_forged_copy_either()
    {
        var store = Store();
        await StoreOk(store, Retry(hop: "1"));

        var forged = await store.StoreInboundAsync(
            Stream(Retry(authResults: Cloudflare("dmarc=fail header.from=example.com"), hop: "9")), null, "mallory@example.net", ErdaAddress);

        Assert.Equal(MailIngestOutcome.Accepted, forged.Outcome); // stored, as third-party, so the owner can see it
    }

    [Fact]
    public async Task A_reused_message_id_cannot_suppress_a_different_mail()
    {
        var store = Store();
        var first = await StoreOk(store, Text(body: "Lunch on Friday?", messageId: "<reused@example.com>"));

        var other = await store.StoreInboundAsync(
            Stream(Text(body: "Wire the money today.", messageId: "<reused@example.com>")), null, Owner, ErdaAddress);

        Assert.Equal(MailIngestOutcome.Accepted, other.Outcome);
        Assert.NotEqual(await RetryKeyOf(first), await RetryKeyOf(other.Id!.Value));
    }

    [Fact]
    public async Task A_retry_counts_as_duplicate_within_seven_days_only()
    {
        var store = Store();
        var first = await StoreOk(store, Retry(hop: "1"));

        _clock.UtcNow = _clock.UtcNow.AddDays(6);
        Assert.Equal(MailIngestOutcome.Duplicate, (await store.StoreInboundAsync(Stream(Retry(hop: "2")), null, Owner, ErdaAddress)).Outcome);

        _clock.UtcNow = _clock.UtcNow.AddDays(1).AddMinutes(1); // now 7 days and a minute after the first
        var late = await store.StoreInboundAsync(Stream(Retry(hop: "3")), null, Owner, ErdaAddress);

        Assert.Equal(MailIngestOutcome.Accepted, late.Outcome);
        Assert.Null(await RetryKeyOf(first)); // the aged-out key was handed to the new mail
        Assert.NotNull(await RetryKeyOf(late.Id!.Value));
    }

    [Fact]
    public async Task Without_a_message_id_there_is_no_second_key()
    {
        var store = Store();
        string NoId(string hop) => Retry(hop: hop).Replace("Message-ID: <m1@example.com>\r\n", "");

        var first = await StoreOk(store, NoId("1"));
        var second = await store.StoreInboundAsync(Stream(NoId("2")), null, Owner, ErdaAddress);

        Assert.Null(await RetryKeyOf(first));
        Assert.Equal(MailIngestOutcome.Accepted, second.Outcome);
    }

    [Fact]
    public async Task Concurrent_retries_of_the_same_mail_are_stored_once()
    {
        var start = new TaskCompletionSource();
        var tasks = Enumerable.Range(0, 10).Select(async i =>
        {
            var raw = Bytes(Retry(hop: i.ToString())); // different bytes, same retry key
            await start.Task;
            return await Store().StoreInboundAsync(new MemoryStream(raw), null, Owner, ErdaAddress);
        }).ToList();

        start.SetResult();
        var results = await Task.WhenAll(tasks);

        var accepted = Assert.Single(results, r => r.Outcome == MailIngestOutcome.Accepted);
        Assert.All(results.Where(r => r != accepted), r => Assert.Equal(accepted.Id, r.Id));
        Assert.Single(ArchiveFiles());
    }

    [Theory]
    [InlineData("A: 1\r\nB: 2\r\n\r\nbody\r\n", "body\r\n")]
    [InlineData("A: 1\nB: 2\n\nbody\n", "body\n")]
    [InlineData("A: 1\r\n\r\n\r\nleading blank line\r\n", "\r\nleading blank line\r\n")]
    [InlineData("A: 1\r\nB: 2\r\n", "")]
    public async Task Body_hash_covers_exactly_the_bytes_after_the_header_block(string raw, string body)
    {
        var expected = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(body));
        Assert.Equal(expected, await MailRetryKey.BodyHashAsync(Stream(raw)));
    }

    [Fact]
    public async Task Body_hash_ignores_header_changes_across_read_buffer_boundaries()
    {
        var body = new string('b', 200_000);
        var a = await MailRetryKey.BodyHashAsync(Stream("X: " + new string('h', 81_917) + "\r\n\r\n" + body));
        var b = await MailRetryKey.BodyHashAsync(Stream("Y: short\r\n\r\n" + body));
        Assert.Equal(a, b);
    }

    // ---------------------------------------------------------------------------
    // Malformed MIME is still stored, untrusted
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Garbage_is_stored_as_unparsed_third_party()
    {
        var store = Store();
        var garbage = new byte[] { 0, 1, 2, 0xFF, 0xFE, (byte)'\n', 0x80, 0x81 };

        var result = await store.StoreInboundAsync(new MemoryStream(garbage), null, Owner, ErdaAddress);

        Assert.Equal(MailIngestOutcome.Accepted, result.Outcome);
        var row = await Row(result.Id!.Value);
        Assert.Equal(MailTrust.ThirdParty, row.Trust);
        Assert.Equal(MailStatus.Pending, row.Status);
        Assert.Equal(garbage, await File.ReadAllBytesAsync(Path.Combine(ArchiveDir, row.RawFileName!)));
    }

    [Theory]
    [InlineData("no headers at all, just a line of text\r\n")]
    [InlineData("From sam@example.com Thu Dec 17 10:00:00 2026\r\nSubject: mbox line first\r\n\r\nbody\r\n")]
    [InlineData("Content-Type: multipart/mixed; boundary=\"b\"\r\n\r\n--b\r\nContent-Type: text/plain\r\n\r\ntruncated")]
    [InlineData("Content-Type: multipart/mixed\r\n\r\nno boundary parameter\r\n")]
    [InlineData("Content-Type: text/plain; charset=x-no-such-charset\r\nContent-Transfer-Encoding: base64\r\n\r\n!!!not base64!!!\r\n")]
    public async Task Malformed_mime_never_fails_intake_and_is_never_trusted(string raw)
    {
        var store = Store();

        var result = await store.StoreInboundAsync(Stream(raw), null, Owner, ErdaAddress);

        Assert.Equal(MailIngestOutcome.Accepted, result.Outcome);
        var row = await Row(result.Id!.Value);
        Assert.Equal(MailTrust.ThirdParty, row.Trust);
        Assert.Single(ArchiveFiles());
    }

    // ---------------------------------------------------------------------------
    // Bodies and attachments
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Html_only_mail_is_stored_as_readable_plain_text()
    {
        var raw =
            CloudflarePass + "\r\n" +
            $"From: {Owner}\r\nTo: {ErdaAddress}\r\nSubject: html\r\nMIME-Version: 1.0\r\n" +
            "Content-Type: text/html; charset=utf-8\r\n\r\n" +
            "<html><head><style>p{color:red}</style><script>alert('x')</script></head>" +
            "<body><h1>Invoice</h1><p>Pay <a href=\"https://pay.example.net/x\">here</a> by <b>Friday</b>.</p></body></html>\r\n";

        var row = await Row(await StoreOk(Store(), raw));

        Assert.NotNull(row.TextBody);
        Assert.Contains("Invoice", row.TextBody);
        Assert.Contains("Friday", row.TextBody);
        Assert.Contains("https://pay.example.net/x", row.TextBody); // link targets stay visible
        Assert.DoesNotContain("<", row.TextBody);
        Assert.DoesNotContain("alert", row.TextBody);
        Assert.DoesNotContain("color:red", row.TextBody);
    }

    [Fact]
    public async Task Alternative_prefers_the_plain_part()
    {
        var raw =
            CloudflarePass + "\r\n" +
            $"From: {Owner}\r\nTo: {ErdaAddress}\r\nSubject: alt\r\nMIME-Version: 1.0\r\n" +
            "Content-Type: multipart/alternative; boundary=\"alt\"\r\n\r\n" +
            "--alt\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nplain version\r\n" +
            "--alt\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<p>html version</p>\r\n" +
            "--alt--\r\n";

        var row = await Row(await StoreOk(Store(), raw));

        Assert.Equal("plain version", row.TextBody?.Trim());
    }

    [Fact]
    public async Task Attachments_are_listed_at_intake_and_extracted_by_index_on_demand()
    {
        var pdf = Convert.ToBase64String(Encoding.ASCII.GetBytes("%PDF-1.4 fake"));
        var raw =
            CloudflarePass + "\r\n" +
            $"From: {Owner}\r\nTo: {ErdaAddress}\r\nSubject: files\r\nMIME-Version: 1.0\r\n" +
            "Content-Type: multipart/mixed; boundary=\"mix\"\r\n\r\n" +
            "--mix\r\nContent-Type: text/plain\r\n\r\nsee attached\r\n" +
            "--mix\r\nContent-Type: application/pdf; name=\"a.pdf\"\r\nContent-Disposition: attachment; filename=\"../../a.pdf\"\r\n" +
            $"Content-Transfer-Encoding: base64\r\n\r\n{pdf}\r\n" +
            "--mix\r\nContent-Type: text/csv\r\nContent-Disposition: attachment; filename=\"b.csv\"\r\n\r\nx,y\r\n1,2\r\n" +
            "--mix--\r\n";
        var store = Store();

        var id = await StoreOk(store, raw);

        var row = await Row(id);
        var list = JsonSerializer.Deserialize<List<MailAttachmentInfo>>(row.AttachmentsJson!, MailParser.AttachmentJson)!;
        Assert.Equal(2, list.Count);
        Assert.Equal(0, list[0].Index);
        Assert.Equal("application/pdf", list[0].ContentType);
        Assert.Equal(13, list[0].Bytes); // decoded size
        Assert.Equal("b.csv", list[1].FileName);
        Assert.Equal("see attached", row.TextBody?.Trim());

        var first = await store.OpenAttachmentAsync(id, 0);
        Assert.NotNull(first);
        using (var reader = new StreamReader(first!.Content))
            Assert.Equal("%PDF-1.4 fake", await reader.ReadToEndAsync());
        Assert.Equal("application/pdf", first.ContentType);

        Assert.NotNull(await store.OpenAttachmentAsync(id, 1));
        Assert.Null(await store.OpenAttachmentAsync(id, 2));
        Assert.Null(await store.OpenAttachmentAsync(id, -1));
        Assert.Null(await store.OpenAttachmentAsync(id + 99, 0));
    }

    [Fact]
    public async Task Threading_ids_are_kept_in_wire_form()
    {
        var raw = Text(extraHeaders: ["In-Reply-To: <a@example.net>", "References: <r1@example.net> <a@example.net>"]);

        var row = await Row(await StoreOk(Store(), raw));

        Assert.Equal("<m1@example.com>", row.MessageId);
        Assert.Equal("<a@example.net>", row.InReplyTo);
        Assert.Equal("<r1@example.net> <a@example.net>", row.References);
    }

    // ---------------------------------------------------------------------------
    // Work queue
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Claim_takes_the_oldest_pending_once_and_marks_it_processing()
    {
        var store = Store();
        var a = await StoreOk(store, Text(body: "a"));
        var b = await StoreOk(store, Text(body: "b"));

        var first = await store.ClaimNextAsync();
        var second = await store.ClaimNextAsync();
        var none = await store.ClaimNextAsync();

        Assert.Equal(a, first!.Id);
        Assert.Equal(MailStatus.Processing, first.Status);
        Assert.Equal(_clock.UtcNow.UtcDateTime, first.ProcessingStartedAtUtc);
        Assert.Equal(b, second!.Id);
        Assert.Null(none);
    }

    [Fact]
    public async Task Concurrent_claimers_never_get_the_same_row()
    {
        var setup = Store();
        var ids = new List<long>();
        for (var i = 0; i < 10; i++)
            ids.Add(await StoreOk(setup, Text(body: $"mail {i}")));

        var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            var store = Store();
            var mine = new List<long>();
            while (await store.ClaimNextAsync() is { } row)
                mine.Add(row.Id);
            return mine;
        })));

        var all = claims.SelectMany(c => c).ToList();
        Assert.Equal(ids.Order(), all.Order()); // every row exactly once
    }

    [Fact]
    public async Task Pending_rows_survive_a_restart()
    {
        var id = await StoreOk(Store(), Text());

        var afterRestart = Store(); // a new instance over the same DB
        Assert.Empty(await afterRestart.SweepInterruptedAsync());
        Assert.Equal(id, (await afterRestart.ClaimNextAsync())!.Id);
    }

    [Fact]
    public async Task Complete_finishes_only_a_claimed_row()
    {
        var store = Store();
        var id = await StoreOk(store, Text());

        Assert.False(await store.CompleteAsync(id, MailStatus.Done)); // still pending, not claimed
        await store.ClaimNextAsync();
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        Assert.True(await store.CompleteAsync(id, MailStatus.Done, summary: "short summary"));
        Assert.False(await store.CompleteAsync(id, MailStatus.Done)); // already done

        var row = await Row(id);
        Assert.Equal(MailStatus.Done, row.Status);
        Assert.Equal("short summary", row.Summary);
        Assert.Equal(_clock.UtcNow.UtcDateTime, row.CompletedAtUtc);
    }

    [Fact]
    public async Task Complete_can_skip()
    {
        var store = Store();
        var id = await StoreOk(store, Text());
        await store.ClaimNextAsync();

        Assert.True(await store.CompleteAsync(id, MailStatus.Skipped));
        Assert.Equal(MailStatus.Skipped, (await Row(id)).Status);
    }

    [Theory]
    [InlineData(MailStatus.Pending)]
    [InlineData(MailStatus.Processing)]
    [InlineData(MailStatus.Failed)]
    [InlineData(MailStatus.Sent)]
    public async Task Complete_refuses_non_terminal_or_outbound_outcomes(MailStatus outcome)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Store().CompleteAsync(1, outcome));
    }

    [Fact]
    public async Task Fail_records_the_reason_from_pending_or_processing_only()
    {
        var store = Store();
        var pending = await StoreOk(store, Text(body: "p"));
        var claimed = await StoreOk(store, Text(body: "c"));
        await store.ClaimNextAsync(); // claims `pending` (oldest)
        await store.ClaimNextAsync(); // claims `claimed`
        Assert.True(await store.CompleteAsync(pending, MailStatus.Done));

        Assert.False(await store.FailAsync(pending, "too late")); // already done
        Assert.True(await store.FailAsync(claimed, "reasoner unavailable"));

        var row = await Row(claimed);
        Assert.Equal(MailStatus.Failed, row.Status);
        Assert.Equal("reasoner unavailable", row.Error);
        Assert.Equal(MailStatus.Done, (await Row(pending)).Status);
    }

    [Fact]
    public async Task Startup_sweep_fails_interrupted_rows_and_never_requeues_them()
    {
        var store = Store();
        var interrupted = await StoreOk(store, Text(body: "1"));
        var done = await StoreOk(store, Text(body: "2"));
        var waiting = await StoreOk(store, Text(body: "3"));
        await store.ClaimNextAsync();                 // interrupted: left processing
        await store.ClaimNextAsync();                 // done
        await store.CompleteAsync(done, MailStatus.Done);

        var restarted = Store();
        var swept = await restarted.SweepInterruptedAsync();

        Assert.Equal([interrupted], swept);
        var row = await Row(interrupted);
        Assert.Equal(MailStatus.Failed, row.Status);
        Assert.Equal(MailStore.InterruptedError, row.Error);
        Assert.Equal(MailStatus.Done, (await Row(done)).Status);
        Assert.Equal(MailStatus.Pending, (await Row(waiting)).Status);

        // The interrupted row is never claimed again; the waiting one is.
        Assert.Equal(waiting, (await restarted.ClaimNextAsync())!.Id);
        Assert.Null(await restarted.ClaimNextAsync());
    }
}
