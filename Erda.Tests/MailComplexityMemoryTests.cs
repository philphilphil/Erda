using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Erda.Core.Configuration;
using Erda.Core.Data;
using Erda.Core.Mail;
using Erda.Core.Services;
using Erda.Core.WhatsApp;
using Erda.Server.Mail;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using static Erda.Tests.MailTestData;

namespace Erda.Tests;

/// <summary>Runs alone, so the process-wide allocation counter measures only this test.</summary>
[CollectionDefinition(nameof(MailMemoryCollection), DisableParallelization = true)]
public sealed class MailMemoryCollection;

/// <summary>
/// The review's high finding, end to end at full size: a 25 MiB mail of millions of tiny parts (with and
/// without <c>Content-Disposition: attachment</c>) used to cost gigabytes while the Worker waited. Now the
/// part count stops at the limit, only the headers are parsed, and the 202 comes back promptly with
/// allocation bounded by a small multiple of the mail's size.
/// </summary>
[Collection(nameof(MailMemoryCollection))]
public sealed class MailComplexityMemoryTests(ITestOutputHelper output) : IAsyncDisposable
{
    private const string Secret = "inbound-secret-0123456789";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "erda-mailmem-" + Guid.NewGuid().ToString("N"));
    private readonly IDbContextFactory<ErdaDbContext> _db = TestDb.NewFactory();
    private WebApplication? _app;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private async Task<HttpClient> StartAsync()
    {
        Directory.CreateDirectory(_root);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(Options.Create(new MailOptions
        {
            Enabled = true, OwnerAddress = Owner, Address = ErdaAddress, InboundSecret = Secret,
            CloudflareAccountId = "acct", SendApiToken = "token", DailySendCap = 20,
        }));
        builder.Services.AddSingleton(Options.Create(new WhatsAppOptions { Enabled = true }));
        builder.Services.AddSingleton(Options.Create(new ErdaOptions { DbPath = Path.Combine(_root, "erda.db") }));
        builder.Services.AddSingleton(_db);
        builder.Services.AddSingleton<IClock>(new FakeClock());
        builder.Services.AddSingleton<IMailDiskSpace>(new FakeDiskSpace());
        builder.Services.AddSingleton<IWhatsAppSender>(new FakeWhatsAppSender());
        builder.Services.AddSingleton<IMailStore, MailStore>();
        builder.Services.AddSingleton<MailWorkSignal>();
        builder.Services.AddSingleton<MailIntake>();
        _app = builder.Build();
        _app.MapMailInbound();
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)] // from the verified owner: still headers only, still trusted
    public async Task The_reviewers_25_MiB_mails_are_accepted_promptly_with_bounded_allocation(bool attachment, bool owner)
    {
        var client = await StartAsync();
        var mail = MimeBuilder.ReviewerMail(MailLimits.MaxMessageBytes - 1000, attachment, owner);
        Assert.True(mail.Length > 25_000_000);

        // Warm up the pipeline (JIT, DB) with a small mail so the measurement is the big one.
        using (var warm = Request(Bytes(Text(messageId: "<warm@example.com>"))))
            Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(warm)).StatusCode);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();
        using var request = Request(mail);
        var response = await client.SendAsync(request);
        sw.Stop();
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        output.WriteLine($"bytes={mail.Length} elapsed={sw.Elapsed.TotalMilliseconds:0}ms allocated={allocated / (1024 * 1024)}MB");
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"202 after {sw.Elapsed}");
        // Before the fix: about 8.7 GB allocated and 2-8 GB live. The body itself is ~25 MB.
        Assert.True(allocated < 150L * 1024 * 1024, $"allocated {allocated / (1024 * 1024)} MB");

        await using var db = await _db.CreateDbContextAsync();
        var row = await db.Mail.OrderByDescending(m => m.Id).FirstAsync();
        Assert.True(row.TooComplex);
        Assert.Null(row.TextBody);
        Assert.Null(row.AttachmentsJson);
        Assert.Equal(owner ? MailTrust.Owner : MailTrust.ThirdParty, row.Trust);
    }

    private static HttpRequestMessage Request(byte[] body)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("message/rfc822");
        var request = new HttpRequestMessage(HttpMethod.Post, MailEndpoints.InboundPath) { Content = content };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Secret);
        request.Headers.TryAddWithoutValidation("X-Envelope-From", "alex@example.net");
        request.Headers.TryAddWithoutValidation("X-Envelope-To", ErdaAddress);
        return request;
    }
}
