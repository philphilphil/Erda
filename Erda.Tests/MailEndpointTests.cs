using System.Net;
using System.Net.Http.Headers;
using Erda.Core.Configuration;
using Erda.Core.Data;
using Erda.Core.Mail;
using Erda.Core.Services;
using Erda.Core.WhatsApp;
using Erda.Server.Mail;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using static Erda.Tests.MailTestData;

namespace Erda.Tests;

/// <summary>
/// <c>POST /email/inbound</c> on an in-memory <see cref="TestServer"/> with the real intake and store: the
/// wire contract the Worker relies on (exactly 202 + JSON status only once stored, 401/400/413/503
/// otherwise), authentication before any body byte is read, and the route being absent when disabled.
/// </summary>
public sealed class MailEndpointTests : IAsyncDisposable
{
    private const string Secret = "inbound-secret-0123456789";
    private const string SpaHtml = "<html>spa</html>";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "erda-mailep-" + Guid.NewGuid().ToString("N"));
    private readonly IDbContextFactory<ErdaDbContext> _db = TestDb.NewFactory();
    private WebApplication? _app;
    private readonly FakeDiskSpace _disk = new();
    private readonly FakeWhatsAppSender _whatsApp = new();

    /// <summary>Wraps every request body so a test can see whether the endpoint read any of it.</summary>
    private readonly List<ReadTrackingStream> _bodies = [];

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private async Task<HttpClient> StartAsync(
        bool mailEnabled = true, bool whatsAppEnabled = true, IMailStore? store = null)
    {
        Directory.CreateDirectory(_root);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        builder.Services.AddSingleton(Options.Create(new MailOptions
        {
            Enabled = mailEnabled, OwnerAddress = Owner, Address = ErdaAddress, InboundSecret = Secret,
            CloudflareAccountId = "acct", SendApiToken = "token", DailySendCap = 20,
        }));
        builder.Services.AddSingleton(Options.Create(new WhatsAppOptions { Enabled = whatsAppEnabled, OwnerNumber = "+49 151 2345 6789" }));
        builder.Services.AddSingleton(Options.Create(new ErdaOptions { DbPath = Path.Combine(_root, "erda.db") }));
        builder.Services.AddSingleton(_db);
        builder.Services.AddSingleton<IClock>(new FakeClock());
        if (store is not null)
            builder.Services.AddSingleton(store);
        else
            builder.Services.AddSingleton<IMailStore, MailStore>();
        builder.Services.AddSingleton<IMailDiskSpace>(_disk);
        builder.Services.AddSingleton<IWhatsAppSender>(_whatsApp);
        builder.Services.AddSingleton<MailWorkSignal>();
        builder.Services.AddSingleton<MailIntake>();

        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            var tracked = new ReadTrackingStream(context.Request.Body);
            lock (_bodies) _bodies.Add(tracked);
            context.Request.Body = tracked;
            await next();
        });
        _app.MapMailInbound();
        // Stands in for Program.cs's MapFallbackToFile("index.html").
        _app.MapFallback(() => Results.Content(SpaHtml, "text/html"));
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    private static HttpRequestMessage Post(HttpContent? content, string? auth = "Bearer " + Secret,
        string envelopeFrom = Owner, string envelopeTo = ErdaAddress, string? encoding = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, MailEndpoints.InboundPath) { Content = content };
        if (auth is not null) request.Headers.TryAddWithoutValidation("Authorization", auth);
        request.Headers.TryAddWithoutValidation("X-Envelope-From", envelopeFrom);
        request.Headers.TryAddWithoutValidation("X-Envelope-To", envelopeTo);
        if (encoding is not null) request.Headers.TryAddWithoutValidation("X-Envelope-Encoding", encoding);
        request.Headers.Add("CF-Access-Client-Id", "ignored.access");
        request.Headers.Add("CF-Access-Client-Secret", "ignored");
        return request;
    }

    private static HttpContent Rfc822(string raw)
    {
        var content = new ByteArrayContent(Bytes(raw));
        content.Headers.ContentType = new MediaTypeHeaderValue("message/rfc822");
        return content;
    }

    private async Task<int> MailCount()
    {
        await using var db = await _db.CreateDbContextAsync();
        return await db.Mail.CountAsync();
    }

    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Accepted_is_exactly_202_with_status_json_and_the_mail_is_stored()
    {
        var client = await StartAsync();

        var response = await client.SendAsync(Post(Rfc822(Text()), envelopeFrom: "", envelopeTo: ErdaAddress));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("""{"status":"accepted"}""", await response.Content.ReadAsStringAsync());

        await using var db = await _db.CreateDbContextAsync();
        var row = await db.Mail.SingleAsync();
        Assert.Equal(MailStatus.Pending, row.Status);
        Assert.Equal("", row.EnvelopeFrom);
        Assert.True(row.Automated); // the empty envelope sender made it a bounce
        Assert.Equal(ErdaAddress, row.EnvelopeTo);
        Assert.True(File.Exists(Path.Combine(_root, "mail-archive", row.RawFileName!)));
    }

    [Fact]
    public async Task A_redelivery_is_202_duplicate()
    {
        var client = await StartAsync();
        await client.SendAsync(Post(Rfc822(Text())));

        var response = await client.SendAsync(Post(Rfc822(Text())));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("""{"status":"duplicate"}""", await response.Content.ReadAsStringAsync());
        Assert.Equal(1, await MailCount());
    }

    [Fact]
    public async Task Accepting_wakes_the_processor()
    {
        var client = await StartAsync();
        var signal = _app!.Services.GetRequiredService<MailWorkSignal>();

        await client.SendAsync(Post(Rfc822(Text())));

        Assert.True(await signal.WaitAsync(TimeSpan.Zero, CancellationToken.None));
    }

    private async Task<MailRow> OnlyRow()
    {
        await using var db = await _db.CreateDbContextAsync();
        return await db.Mail.SingleAsync();
    }

    [Fact]
    public async Task Percent_encoded_envelope_is_decoded_both_ways()
    {
        var client = await StartAsync();

        var response = await client.SendAsync(Post(Rfc822(Text()),
            envelopeFrom: "j%C3%B6rg%40b%C3%BCcher.example.net", envelopeTo: "erda%2Btag%40example.org", encoding: "percent"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var row = await OnlyRow();
        Assert.Equal("j\u00f6rg@b\u00fccher.example.net", row.EnvelopeFrom);
        Assert.Equal("erda+tag@example.org", row.EnvelopeTo);
        Assert.False(row.Automated);
        Assert.Equal(MailTrust.Owner, row.Trust); // envelope values never feed the owner check
    }

    [Fact]
    public async Task Without_the_encoding_header_the_envelope_is_verbatim()
    {
        var client = await StartAsync();

        await client.SendAsync(Post(Rfc822(Text()), envelopeFrom: "a%40example.net", envelopeTo: "b%2Bc@example.org"));

        var row = await OnlyRow();
        Assert.Equal("a%40example.net", row.EnvelopeFrom);
        Assert.Equal("b%2Bc@example.org", row.EnvelopeTo);
    }

    [Theory]
    [InlineData("%E0%A4%A")]          // truncated UTF-8 sequence
    [InlineData("%zz@example.net")]   // not hex
    [InlineData("100%")]              // dangling percent
    [InlineData("%FF%FE@example.net")] // not UTF-8 at all
    [InlineData("%C0%80@example.net")] // overlong encoding
    public async Task A_malformed_percent_sequence_is_still_accepted(string envelopeFrom)
    {
        var client = await StartAsync();

        var response = await client.SendAsync(Post(Rfc822(Text()), envelopeFrom: envelopeFrom, encoding: "percent"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(MailTrust.Owner, (await OnlyRow()).Trust);
    }

    [Fact]
    public async Task Decoded_control_characters_are_stripped()
    {
        var client = await StartAsync();

        await client.SendAsync(Post(Rfc822(Text()), envelopeFrom: "a%0D%0Ab%00%07@example.net", encoding: "percent"));

        Assert.Equal("ab@example.net", (await OnlyRow()).EnvelopeFrom);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("", "percent")]
    [InlineData("%3C%3E", "percent")] // "<>" encoded
    [InlineData("<>", null)]
    public async Task Empty_envelope_from_is_a_bounce_with_or_without_the_encoding_header(string envelopeFrom, string? encoding)
    {
        var client = await StartAsync();

        var response = await client.SendAsync(Post(Rfc822(Text()), envelopeFrom: envelopeFrom, encoding: encoding));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var row = await OnlyRow();
        Assert.Equal("", row.EnvelopeFrom);
        Assert.True(row.Automated);
    }

    [Theory]
    [InlineData("base64", "a%40example.net")] // an unknown encoding: verbatim, never a 400
    [InlineData("PERCENT", "a@example.net")]
    [InlineData(" percent ", "a@example.net")]
    public async Task Only_the_percent_encoding_decodes(string encoding, string expected)
    {
        var client = await StartAsync();

        var response = await client.SendAsync(Post(Rfc822(Text()), envelopeFrom: "a%40example.net", encoding: encoding));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(expected, (await OnlyRow()).EnvelopeFrom);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Bearer ")]
    [InlineData("Bearer wrong-secret")]
    [InlineData("Bearer inbound-secret-0123456789x")]
    [InlineData("bearer inbound-secret-0123456789")]
    [InlineData("Basic aW5ib3VuZC1zZWNyZXQ=")]
    [InlineData("inbound-secret-0123456789")]
    public async Task Bad_or_missing_secret_is_401_and_not_a_byte_of_the_body_is_read(string? auth)
    {
        var client = await StartAsync();

        var response = await client.SendAsync(Post(Rfc822(Text()), auth));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain(SpaHtml, await response.Content.ReadAsStringAsync());
        Assert.Equal(0, Assert.Single(_bodies).BytesRead);
        Assert.Equal(0, await MailCount());
    }

    [Fact]
    public async Task Empty_body_is_400()
    {
        var client = await StartAsync();

        var response = await client.SendAsync(Post(new ByteArrayContent([])));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await MailCount());
    }

    [Fact]
    public async Task Oversize_body_without_content_length_is_413()
    {
        var client = await StartAsync();
        var content = new StreamContent(new UnknownLengthStream(MailLimits.MaxIntakeBytes + 1));
        Assert.Null(content.Headers.ContentLength); // genuinely no Content-Length on the wire

        var response = await client.SendAsync(Post(content));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(0, await MailCount());
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "mail-archive")));
    }

    [Fact]
    public async Task Oversize_declared_content_length_is_413()
    {
        var client = await StartAsync();
        var content = new ByteArrayContent(new byte[MailLimits.MaxIntakeBytes + 1]);

        var response = await client.SendAsync(Post(content));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(0, await MailCount());
    }

    [Fact]
    public async Task A_mail_slightly_over_25_MiB_is_202_not_a_permanent_413()
    {
        var client = await StartAsync();
        // Cloudflare may count its 25 MiB before adding its own headers; a 413 would make the Worker drop it.
        var raw = Text(body: new string('a', (int)MailLimits.MaxMessageBytes + 100 * 1024));

        var response = await client.SendAsync(Post(Rfc822(raw)));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(1, await MailCount());
    }

    [Fact]
    public async Task Low_disk_is_503_json_so_the_Worker_keeps_the_mail_and_the_owner_hears_once()
    {
        var client = await StartAsync(whatsAppEnabled: true);
        _disk.Available = 1024;

        for (var i = 0; i < 3; i++)
        {
            var response = await client.SendAsync(Post(Rfc822(Text(messageId: $"<d{i}@example.com>"))));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains("low disk space", await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(0, await MailCount());
        Assert.Single(_whatsApp.Sent);
    }

    [Fact]
    public async Task Storage_failure_is_503_json_never_202()
    {
        var client = await StartAsync(store: new ThrowingStore());

        var response = await client.SendAsync(Post(Rfc822(Text())));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Disabled_mailbox_does_not_map_the_route()
    {
        var client = await StartAsync(mailEnabled: false);

        var response = await client.SendAsync(Post(Rfc822(Text())));

        Assert.NotEqual(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(SpaHtml, await response.Content.ReadAsStringAsync()); // fell through to the SPA
        Assert.Equal(0, await MailCount());
    }

    [Fact]
    public async Task Mail_without_whatsapp_fails_at_startup()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(whatsAppEnabled: false));
        Assert.Contains("WhatsApp:Enabled", ex.Message);
    }

    private sealed class ThrowingStore : IMailStore
    {
        public Task<MailIngestResult> StoreInboundAsync(Stream raw, long? declaredLength, string? envelopeFrom, string? envelopeTo, CancellationToken ct = default)
            => throw new IOException("disk full");
        public Task<MailRow?> ClaimNextAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> CompleteAsync(long id, MailStatus outcome, string? summary = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> FailAsync(long id, string error, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<long>> SweepInterruptedAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MailRow?> GetAsync(long id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Stream?> OpenRawAsync(long id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MailAttachmentContent?> OpenAttachmentAsync(long id, int index, CancellationToken ct = default) => throw new NotSupportedException();
        public int DeleteStaleTempFiles() => 0;
    }

    private sealed class ReadTrackingStream(Stream inner) : Stream
    {
        public long BytesRead { get; private set; }
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            BytesRead += n;
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await inner.ReadAsync(buffer, cancellationToken);
            BytesRead += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
