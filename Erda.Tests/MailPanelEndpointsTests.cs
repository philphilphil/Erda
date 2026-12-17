using System.Net;
using System.Text;
using System.Text.Json;
using Erda.Core.Configuration;
using Erda.Core.Data;
using Erda.Core.Mail;
using Erda.Core.Services;
using Erda.Server.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using static Erda.Tests.MailTestData;

namespace Erda.Tests;

/// <summary>
/// The panel's read-only Mailbox API on a <see cref="TestServer"/> with the real <see cref="MailStore"/> and
/// <see cref="MailReader"/>: listing and paging, the detail view, forced-download headers for hostile
/// attachments and raw mail, the disabled state, GET-only routes, and that no draft code ever leaves.
/// </summary>
public sealed class MailPanelEndpointsTests : IAsyncDisposable
{
    private const string DraftCodeA = "7391";
    private const string DraftCodeB = "8264";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "erda-mailpanel-" + Guid.NewGuid().ToString("N"));
    private readonly IDbContextFactory<ErdaDbContext> _db = TestDb.NewFactory();
    private WebApplication? _app;
    private MailStore? _store;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private async Task<HttpClient> StartAsync(bool mailEnabled = true)
    {
        Directory.CreateDirectory(_root);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        var mailOptions = Options.Create(new MailOptions
        {
            Enabled = mailEnabled, OwnerAddress = Owner, Address = ErdaAddress, InboundSecret = "s",
            CloudflareAccountId = "acct", SendApiToken = "token", DailySendCap = 20,
        });
        var erdaOptions = Options.Create(new ErdaOptions { DbPath = Path.Combine(_root, "erda.db") });
        _store = new MailStore(_db, erdaOptions, mailOptions, new FakeClock(), NullLogger<MailStore>.Instance, new FakeDiskSpace());

        builder.Services.AddSingleton(mailOptions);
        builder.Services.AddSingleton<IMailStore>(_store);
        builder.Services.AddSingleton<IMailbox>(new MailReader(_db));

        _app = builder.Build();
        _app.MapGroup("/api").AddEndpointFilter<CsrfEndpointFilter>().MapMailPanelEndpoints();
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    private async Task<long> StoreAsync(string raw)
    {
        var result = await _store!.StoreInboundAsync(Stream(raw), null, "sender@example.net", ErdaAddress);
        Assert.Equal(MailIngestOutcome.Accepted, result.Outcome);
        return result.Id!.Value;
    }

    private async Task<long> AddOutboundAsync(string subject)
    {
        await using var db = await _db.CreateDbContextAsync();
        var row = new MailRow
        {
            Direction = MailDirection.Outbound, Status = MailStatus.Sent, FromHeader = $"Erda <{ErdaAddress}>",
            To = Owner, Subject = subject, TextBody = "Sent body.", CreatedAtUtc = DateTime.UtcNow, SentAtUtc = DateTime.UtcNow,
        };
        db.Mail.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private async Task AddDraftsAsync()
    {
        await using var db = await _db.CreateDbContextAsync();
        db.MailDrafts.Add(new MailDraftRow
        {
            Code = DraftCodeA, Status = MailDraftStatus.Pending, Recipients = "alex@example.net, kim@example.net",
            Subject = "Lunch", Body = "Does Friday work?", CreatedAtUtc = DateTime.UtcNow, ExpiresAtUtc = DateTime.UtcNow.AddHours(24),
        });
        db.MailDrafts.Add(new MailDraftRow
        {
            Code = DraftCodeB, Status = MailDraftStatus.Discarded, Recipients = "alex@example.net",
            Subject = "Old", Body = "Never mind.", CreatedAtUtc = DateTime.UtcNow, ExpiresAtUtc = DateTime.UtcNow.AddHours(24),
            DecidedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static string ThirdParty(string subject = "Hello", string body = "Hi there.", string messageId = "<t1@example.net>") =>
        Text(body: body, from: ["From: Alex <alex@example.net>"], subject: subject, messageId: messageId);

    /// <summary>A multipart mail with the given attachments (each a ready MIME part header block + body).</summary>
    private static string WithAttachments(params (string Headers, string Body)[] parts)
    {
        var sb = new StringBuilder();
        sb.Append(CloudflarePass).Append("\r\n");
        sb.Append("From: Alex <alex@example.net>\r\n");
        sb.Append($"To: {ErdaAddress}\r\n");
        sb.Append("Subject: Files\r\n");
        sb.Append("Date: Wed, 16 Dec 2026 10:00:00 +0100\r\n");
        sb.Append($"Message-ID: <att{Guid.NewGuid():N}@example.net>\r\n");
        sb.Append("MIME-Version: 1.0\r\n");
        sb.Append("Content-Type: multipart/mixed; boundary=\"BOUND\"\r\n\r\n");
        sb.Append("--BOUND\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nSee attached.\r\n");
        foreach (var (headers, body) in parts)
            sb.Append("--BOUND\r\n").Append(headers).Append("\r\n\r\n").Append(body).Append("\r\n");
        sb.Append("--BOUND--\r\n");
        return sb.ToString();
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    [Fact]
    public async Task Hidden_and_bidi_characters_in_sender_fields_are_made_visible_and_notes_are_not_errors()
    {
        var client = await StartAsync();
        var raw = Text(
            headersTop: [Cloudflare("dmarc=pass header.from=example.net")],
            from: ["From: \"Bank \u202Emoc.elpmaxe\u202C\" <alex@example.net>"],
            extraHeaders: ["Reply-To: kim@example.net", "Auto-Submitted: auto-generated"],
            subject: "Invoice \u200B\u2066paid\u2069",
            messageId: "<bidi@example.net>");
        // An unparseable part is a note at intake, never an error.
        var id = await StoreAsync(raw);
        await using (var db = await _db.CreateDbContextAsync())
            await db.Mail.Where(m => m.Id == id).ExecuteUpdateAsync(s => s.SetProperty(m => m.Note, "partly unparseable: FormatException"));

        var detail = await Json(await client.GetAsync($"/api/mail/{id}"));
        var from = detail.GetProperty("from").GetString()!;
        Assert.DoesNotContain('\u202E', from);
        Assert.Contains("⟨U+202E⟩", from);
        var subject = detail.GetProperty("subject").GetString()!;
        Assert.Equal("Invoice ⟨U+200B⟩⟨U+2066⟩paid⟨U+2069⟩", subject);
        Assert.Equal("partly unparseable: FormatException", detail.GetProperty("note").GetString());
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("error").ValueKind);

        var list = await Json(await client.GetAsync("/api/mail"));
        var item = list.GetProperty("items").EnumerateArray().Single(m => m.GetProperty("id").GetInt64() == id);
        Assert.Contains("⟨U+202E⟩", item.GetProperty("from").GetString());
        Assert.Equal(subject, item.GetProperty("subject").GetString());
        Assert.Equal("partly unparseable: FormatException", item.GetProperty("note").GetString());
    }

    private static void AssertForcedDownload(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Contains("sandbox", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.StartsWith("attachment;", Assert.Single(response.Content.Headers.GetValues("Content-Disposition")));
    }

    // ---- listing ----------------------------------------------------------------

    [Fact]
    public async Task Lists_received_and_sent_newest_first_with_keyset_paging()
    {
        var client = await StartAsync();
        var owner = await StoreAsync(Text(subject: "From me"));
        var third = await StoreAsync(ThirdParty());
        var sent = await AddOutboundAsync("Reply");

        var all = await Json(await client.GetAsync("/api/mail"));
        Assert.True(all.GetProperty("enabled").GetBoolean());
        Assert.Equal([sent, third, owner], all.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt64()));

        var received = await Json(await client.GetAsync("/api/mail?direction=inbound&limit=1"));
        var first = Assert.Single(received.GetProperty("items").EnumerateArray());
        Assert.Equal(third, first.GetProperty("id").GetInt64());
        Assert.Equal("third-party", first.GetProperty("trust").GetString());
        Assert.Equal(third, received.GetProperty("nextBeforeId").GetInt64());

        var next = await Json(await client.GetAsync($"/api/mail?direction=inbound&limit=1&before={third}"));
        var second = Assert.Single(next.GetProperty("items").EnumerateArray());
        Assert.Equal(owner, second.GetProperty("id").GetInt64());
        Assert.Equal("owner", second.GetProperty("trust").GetString());
        Assert.Equal(JsonValueKind.Null, next.GetProperty("nextBeforeId").ValueKind);

        var outbound = await Json(await client.GetAsync("/api/mail?direction=outbound"));
        var o = Assert.Single(outbound.GetProperty("items").EnumerateArray());
        Assert.Equal("sent", o.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, o.GetProperty("trust").ValueKind); // trust means nothing on sent mail
    }

    [Theory]
    [InlineData("/api/mail?direction=sideways")]
    [InlineData("/api/mail?direction=Inbound")]
    [InlineData("/api/mail?before=0")]
    [InlineData("/api/mail/drafts?status=approved")]
    [InlineData("/api/mail/drafts?before=-3")]
    public async Task Bad_filters_are_400_with_a_json_error(string url)
    {
        var client = await StartAsync();
        var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task Disabled_mailbox_is_reported_and_stored_mail_stays_readable()
    {
        var client = await StartAsync(mailEnabled: false);
        var id = await StoreAsync(ThirdParty());

        var mail = await Json(await client.GetAsync("/api/mail"));
        Assert.False(mail.GetProperty("enabled").GetBoolean());
        Assert.Equal(id, Assert.Single(mail.GetProperty("items").EnumerateArray()).GetProperty("id").GetInt64());

        var drafts = await Json(await client.GetAsync("/api/mail/drafts"));
        Assert.False(drafts.GetProperty("enabled").GetBoolean());
        Assert.Empty(drafts.GetProperty("items").EnumerateArray());
    }

    // ---- detail -----------------------------------------------------------------

    [Fact]
    public async Task Detail_has_the_text_body_the_summary_and_the_attachments()
    {
        var client = await StartAsync();
        var id = await StoreAsync(WithAttachments(
            ("Content-Type: application/pdf; name=\"report.pdf\"\r\nContent-Disposition: attachment; filename=\"report.pdf\"\r\nContent-Transfer-Encoding: base64",
             Convert.ToBase64String(Encoding.ASCII.GetBytes("%PDF-1.4 fake")))));
        Assert.NotNull(await _store!.ClaimNextAsync());
        Assert.True(await _store.CompleteAsync(id, MailStatus.Done, "Alex sent a report."));

        var m = await Json(await client.GetAsync($"/api/mail/{id}"));
        Assert.Equal("inbound", m.GetProperty("direction").GetString());
        Assert.Equal("done", m.GetProperty("status").GetString());
        Assert.Equal("third-party", m.GetProperty("trust").GetString());
        Assert.Contains("See attached.", m.GetProperty("textBody").GetString());
        Assert.Equal("Alex sent a report.", m.GetProperty("summary").GetString());
        Assert.True(m.GetProperty("hasRaw").GetBoolean());
        var att = Assert.Single(m.GetProperty("attachments").EnumerateArray());
        Assert.Equal(0, att.GetProperty("index").GetInt32());
        Assert.Equal("report.pdf", att.GetProperty("fileName").GetString());
        Assert.Equal("application/pdf", att.GetProperty("contentType").GetString());

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/mail/99999")).StatusCode);
    }

    [Fact]
    public async Task Unverified_owner_claim_is_flagged_third_party()
    {
        var client = await StartAsync();
        // Claims the owner's address but carries no Cloudflare DMARC pass.
        var id = await StoreAsync(Text(headersTop: [Cloudflare(dmarc: "dmarc=fail header.from=example.com")]));

        var m = await Json(await client.GetAsync($"/api/mail/{id}"));
        Assert.Equal("third-party", m.GetProperty("trust").GetString());
        Assert.True(m.GetProperty("unverifiedOwner").GetBoolean());
    }

    [Fact]
    public async Task Sent_mail_has_no_raw_file_and_no_trust()
    {
        var client = await StartAsync();
        var id = await AddOutboundAsync("Reply");

        var m = await Json(await client.GetAsync($"/api/mail/{id}"));
        Assert.Equal("outbound", m.GetProperty("direction").GetString());
        Assert.False(m.GetProperty("hasRaw").GetBoolean());
        Assert.Equal(JsonValueKind.Null, m.GetProperty("trust").ValueKind);
        Assert.Equal("Sent body.", m.GetProperty("textBody").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/mail/{id}/raw")).StatusCode);
    }

    // ---- downloads (hostile input) ----------------------------------------------------

    [Theory]
    [InlineData("text/html", "page.html", "<html><script>alert(document.cookie)</script></html>")]
    [InlineData("image/svg+xml", "logo.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\" onload=\"alert(1)\"/>")]
    public async Task Html_and_svg_attachments_are_forced_downloads_never_rendered(string type, string name, string content)
    {
        var client = await StartAsync();
        var id = await StoreAsync(WithAttachments(
            ($"Content-Type: {type}\r\nContent-Disposition: attachment; filename=\"{name}\"", content)));

        var response = await client.GetAsync($"/api/mail/{id}/attachments/0");

        AssertForcedDownload(response);
        Assert.Equal(
            $"attachment; filename=\"{name}\"; filename*=UTF-8''{name}",
            Assert.Single(response.Content.Headers.GetValues("Content-Disposition")));
        Assert.Equal(content, (await response.Content.ReadAsStringAsync()).TrimEnd('\r', '\n'));
    }

    [Fact]
    public async Task A_hostile_attachment_name_is_sanitised_in_the_header()
    {
        var client = await StartAsync();
        // RFC 2231 encoded: a path, a quote, a CRLF header injection attempt, a bidi override, non-ASCII.
        var id = await StoreAsync(WithAttachments(
            ("Content-Type: application/octet-stream\r\nContent-Disposition: attachment;\r\n filename*=UTF-8''..%2F..%2Fr%C3%A9sum%C3%A9%22%0D%0ASet-Cookie%3A%20x%3Dy%E2%80%AEfdp.exe",
             "MZ")));

        // The listed name is the sanitised one, so a bidi override cannot make "fdp.exe" read as "exe.pdf".
        var detail = await Json(await client.GetAsync($"/api/mail/{id}"));
        Assert.Equal("résumé_Set-Cookie_ x=yfdp.exe",
            Assert.Single(detail.GetProperty("attachments").EnumerateArray()).GetProperty("fileName").GetString());

        var response = await client.GetAsync($"/api/mail/{id}/attachments/0");

        AssertForcedDownload(response);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.Equal(
            "attachment; filename=\"r_sum__Set-Cookie_ x=yfdp.exe\"; filename*=UTF-8''r%C3%A9sum%C3%A9_Set-Cookie_%20x%3Dyfdp.exe",
            Assert.Single(response.Content.Headers.GetValues("Content-Disposition")));
    }

    [Fact]
    public async Task Raw_mail_is_a_forced_download_of_the_exact_bytes()
    {
        var client = await StartAsync();
        var raw = ThirdParty(body: "<html><body onload=alert(1)>x</body></html>");
        var id = await StoreAsync(raw);

        var response = await client.GetAsync($"/api/mail/{id}/raw");

        AssertForcedDownload(response);
        Assert.Equal($"attachment; filename=\"mail-{id}.eml\"; filename*=UTF-8''mail-{id}.eml",
            Assert.Single(response.Content.Headers.GetValues("Content-Disposition")));
        Assert.Equal(Bytes(raw), await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Missing_attachment_or_mail_is_404()
    {
        var client = await StartAsync();
        var id = await StoreAsync(ThirdParty());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/mail/{id}/attachments/0")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/mail/{id}/attachments/-1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/mail/424242/raw")).StatusCode);
    }

    // ---- read-only guarantees ---------------------------------------------------------

    [Fact]
    public async Task Every_mail_route_is_get_only()
    {
        var client = await StartAsync();
        var routes = _app!.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith("/api/mail", StringComparison.Ordinal) == true)
            .ToList();

        Assert.Equal(6, routes.Count);
        foreach (var route in routes)
        {
            var methods = route.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods;
            Assert.Equal(["GET"], methods);
        }

        await AddDraftsAsync();
        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete, HttpMethod.Patch })
        foreach (var url in new[] { "/api/mail/drafts/1", "/api/mail/drafts", "/api/mail/1", "/api/mail" })
        {
            var request = new HttpRequestMessage(method, url);
            request.Headers.Add(CsrfEndpointFilter.HeaderName, CsrfEndpointFilter.ExpectedValue);
            var response = await client.SendAsync(request);
            Assert.False(response.IsSuccessStatusCode, $"{method} {url} -> {(int)response.StatusCode}");
        }
        await using var db = await _db.CreateDbContextAsync();
        Assert.Equal(MailDraftStatus.Pending, (await db.MailDrafts.SingleAsync(d => d.Code == DraftCodeA)).Status);
    }

    [Fact]
    public async Task No_response_ever_includes_a_draft_code()
    {
        var client = await StartAsync();
        await AddDraftsAsync();
        await StoreAsync(ThirdParty());
        long[] ids;
        await using (var db = await _db.CreateDbContextAsync())
            ids = await db.MailDrafts.Select(d => d.Id).ToArrayAsync();

        var urls = new List<string> { "/api/mail", "/api/mail/drafts", "/api/mail/drafts?status=pending", "/api/mail/1" };
        urls.AddRange(ids.Select(id => $"/api/mail/drafts/{id}"));

        var pending = await Json(await client.GetAsync("/api/mail/drafts?status=pending"));
        var draft = Assert.Single(pending.GetProperty("items").EnumerateArray());
        Assert.Equal(["alex@example.net", "kim@example.net"], draft.GetProperty("recipients").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal("Does Friday work?", draft.GetProperty("body").GetString());

        foreach (var url in urls)
        {
            var response = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(DraftCodeA, body);
            Assert.DoesNotContain(DraftCodeB, body);
            Assert.DoesNotContain("\"code\"", body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Draft_dto_has_no_code_property()
    {
        Assert.DoesNotContain(typeof(MailDraftDto).GetProperties(), p => p.Name.Contains("Code", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(typeof(MailDraftListResponse).GetProperties(), p => p.Name.Contains("Code", StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary><see cref="MailDownload"/>: sender-controlled file names into a safe RFC 6266 header.</summary>
public class MailDownloadTests
{
    [Theory]
    [InlineData(null, "fallback")]
    [InlineData("", "fallback")]
    [InlineData("   ", "fallback")]
    [InlineData("...", "fallback")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("C:\\Users\\x\\evil.exe", "evil.exe")]
    [InlineData(".bashrc", "bashrc")]
    [InlineData("trailing. ", "trailing")]
    [InlineData("a\"b<c>d|e?f*g:h.txt", "a_b_c_d_e_f_g_h.txt")]
    [InlineData("line\r\nbreak.txt", "linebreak.txt")]
    [InlineData("tab\there.txt", "tabhere.txt")]
    [InlineData("invoice\u202Egpj.exe", "invoicegpj.exe")]
    [InlineData("zero\u200Bwidth.pdf", "zerowidth.pdf")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("nul", "_nul")]
    [InlineData("résumé.pdf", "résumé.pdf")]
    [InlineData("50% off.pdf", "50% off.pdf")]
    [InlineData("photo 📷.jpg", "photo 📷.jpg")]
    public void Sanitizes_file_names(string? input, string expected) =>
        Assert.Equal(expected, MailDownload.SanitizeFileName(input, "fallback"));

    [Fact]
    public void Drops_unpaired_surrogates() =>
        Assert.Equal("ab.txt", MailDownload.SanitizeFileName("a\uD800b\uDC00.txt", "f"));

    [Fact]
    public void Bounds_the_length_and_keeps_the_extension()
    {
        var name = MailDownload.SanitizeFileName(new string('x', 500) + ".pdf", "f");
        Assert.Equal(MailDownload.MaxFileNameChars, name.Length);
        Assert.EndsWith("x.pdf", name);

        // Never cuts an emoji in half.
        var emoji = MailDownload.SanitizeFileName(new string('x', 114) + "📷📷📷.pdf", "f");
        Assert.True(emoji.Length <= MailDownload.MaxFileNameChars);
        Assert.Equal(emoji, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(emoji)));
    }

    [Theory]
    [InlineData("report.pdf", "attachment; filename=\"report.pdf\"; filename*=UTF-8''report.pdf")]
    [InlineData("résumé.pdf", "attachment; filename=\"r_sum_.pdf\"; filename*=UTF-8''r%C3%A9sum%C3%A9.pdf")]
    [InlineData("50% off;x=y.pdf", "attachment; filename=\"50_ off;x=y.pdf\"; filename*=UTF-8''50%25%20off%3Bx%3Dy.pdf")]
    [InlineData("a'b (1).txt", "attachment; filename=\"a'b (1).txt\"; filename*=UTF-8''a%27b%20%281%29.txt")]
    public void Builds_an_rfc6266_header(string name, string expected) =>
        Assert.Equal(expected, MailDownload.ContentDisposition(name));

    [Fact]
    public void Header_values_always_parse_and_round_trip()
    {
        foreach (var raw in new[] { "a\"b.txt", "x\\y.txt", "日本語.txt", "photo 📷.jpg", "50% off.pdf", "a;b=c.txt" })
        {
            var name = MailDownload.SanitizeFileName(raw, "f");
            var header = MailDownload.ContentDisposition(name);
            Assert.True(System.Net.Http.Headers.ContentDispositionHeaderValue.TryParse(header, out var parsed), header);
            Assert.Equal("attachment", parsed!.DispositionType);
            Assert.Equal(name, parsed.FileNameStar);
            Assert.DoesNotContain(header, c => c > '~' || c < ' ');
        }
    }
}
