using System.Net;
using System.Text.Json;
using Erda.Core.Configuration;
using Erda.Core.Mail;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Erda.Tests;

/// <summary>
/// The Cloudflare Email Sending client: the request on the wire, and a pessimistic reading of the answer.
/// It never throws; anything that might have reached Cloudflare without a clear yes is "unknown".
/// </summary>
public class CloudflareMailClientTests
{
    private static readonly string[] To = ["alex@example.net"];

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return await respond(request);
        }
    }

    private static (CloudflareMailClient Client, Handler Handler) Make(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond, TimeSpan? timeout = null)
    {
        var handler = new Handler(respond);
        var http = new HttpClient(handler) { Timeout = timeout ?? TimeSpan.FromSeconds(10) };
        var options = Options.Create(new MailOptions { CloudflareAccountId = "acct-1", SendApiToken = "tok-secret" });
        return (new CloudflareMailClient(http, options, NullLogger<CloudflareMailClient>.Instance), handler);
    }

    private static Func<HttpRequestMessage, Task<HttpResponseMessage>> Json(HttpStatusCode status, string body) =>
        _ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });

    private static ProviderSendRequest Request(Dictionary<string, string>? headers = null) =>
        new("erda@example.org", To, "Hi", "Line 1\n<b>not html</b> & more", headers ?? []);

    private const string Delivered = """{"success":true,"errors":[],"messages":[],"result":{"message_id":"<x@example.org>","delivered":["alex@example.net"],"permanent_bounces":[],"queued":[],"suppressed_recipients":[]}}""";

    [Fact]
    public async Task Posts_the_documented_request()
    {
        var (client, handler) = Make(Json(HttpStatusCode.OK, Delivered));

        var result = await client.SendAsync(Request(new() { ["In-Reply-To"] = "<q@example.com>", ["References"] = "<r@example.com> <q@example.com>" }));

        Assert.Equal(ProviderSendOutcome.Sent, result.Outcome);
        Assert.Equal("<x@example.org>", result.MessageId);
        Assert.Equal(HttpMethod.Post, handler.Request!.Method);
        Assert.Equal("https://api.cloudflare.com/client/v4/accounts/acct-1/email/sending/send", handler.Request.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.Request.Headers.Authorization!.Scheme);
        Assert.Equal("tok-secret", handler.Request.Headers.Authorization.Parameter);

        var json = JsonDocument.Parse(handler.Body!).RootElement;
        Assert.Equal("erda@example.org", json.GetProperty("from").GetProperty("address").GetString());
        Assert.Equal("Erda", json.GetProperty("from").GetProperty("name").GetString());
        Assert.Equal("alex@example.net", json.GetProperty("to")[0].GetString());
        Assert.Equal("Hi", json.GetProperty("subject").GetString());
        Assert.Equal("Line 1\n<b>not html</b> & more", json.GetProperty("text").GetString());
        var html = json.GetProperty("html").GetString()!;
        Assert.Contains("&lt;b&gt;not html&lt;/b&gt; &amp; more", html);
        Assert.DoesNotContain("<b>", html);
        // Header names keep their exact spelling (no camel-casing of dictionary keys).
        Assert.Equal("<q@example.com>", json.GetProperty("headers").GetProperty("In-Reply-To").GetString());
        Assert.Equal("<r@example.com> <q@example.com>", json.GetProperty("headers").GetProperty("References").GetString());
        Assert.False(json.TryGetProperty("cc", out _));
        Assert.False(json.TryGetProperty("bcc", out _));
    }

    [Fact]
    public async Task No_headers_means_no_headers_field()
    {
        var (client, handler) = Make(Json(HttpStatusCode.OK, Delivered));
        await client.SendAsync(Request());
        Assert.False(JsonDocument.Parse(handler.Body!).RootElement.TryGetProperty("headers", out _));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"success":true,"result":{"delivered":[],"queued":["ALEX@example.net"]}}""", ProviderSendOutcome.Sent)]
    [InlineData(HttpStatusCode.OK, """{"success":true,"result":{"delivered":[],"queued":[],"permanent_bounces":["alex@example.net"]}}""", ProviderSendOutcome.Failed)]
    [InlineData(HttpStatusCode.OK, """{"success":true,"result":{"suppressed_recipients":["alex@example.net"]}}""", ProviderSendOutcome.Failed)]
    [InlineData(HttpStatusCode.OK, """{"success":true,"result":{"delivered":[]}}""", ProviderSendOutcome.Unknown)]
    [InlineData(HttpStatusCode.OK, """{"success":false,"errors":[{"code":10002,"message":"x"}]}""", ProviderSendOutcome.Unknown)]
    [InlineData(HttpStatusCode.OK, """{"success":true}""", ProviderSendOutcome.Unknown)]
    [InlineData(HttpStatusCode.OK, "<html>proxy</html>", ProviderSendOutcome.Unknown)]
    [InlineData(HttpStatusCode.OK, "", ProviderSendOutcome.Unknown)]
    [InlineData(HttpStatusCode.Accepted, Delivered, ProviderSendOutcome.Sent)]
    [InlineData(HttpStatusCode.BadRequest, """{"success":false,"errors":[{"code":10001,"message":"email.sending.error.invalid_request_schema"}]}""", ProviderSendOutcome.Failed)]
    [InlineData(HttpStatusCode.Unauthorized, "{}", ProviderSendOutcome.Failed)]
    [InlineData(HttpStatusCode.Forbidden, "", ProviderSendOutcome.Failed)]
    [InlineData(HttpStatusCode.Conflict, "", ProviderSendOutcome.Failed)]
    [InlineData(HttpStatusCode.TooManyRequests, "", ProviderSendOutcome.Failed)]
    [InlineData(HttpStatusCode.InternalServerError, "", ProviderSendOutcome.Unknown)]
    [InlineData(HttpStatusCode.BadGateway, "<html/>", ProviderSendOutcome.Unknown)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", ProviderSendOutcome.Unknown)]
    [InlineData(HttpStatusCode.MovedPermanently, "", ProviderSendOutcome.Unknown)]
    public void Answers_are_read_pessimistically(HttpStatusCode status, string body, ProviderSendOutcome expected)
    {
        Assert.Equal(expected, CloudflareMailClient.Classify(status, body, To).Outcome);
    }

    [Fact]
    public void Partial_delivery_is_unknown_not_sent()
    {
        var result = CloudflareMailClient.Classify(HttpStatusCode.OK,
            """{"success":true,"result":{"delivered":["a@example.net"],"permanent_bounces":["b@example.net"]}}""",
            ["a@example.net", "b@example.net"]);
        Assert.Equal(ProviderSendOutcome.Unknown, result.Outcome);
        Assert.Contains("1 of 2", result.Detail);
    }

    [Fact]
    public void Error_detail_carries_cloudflares_code()
    {
        var result = CloudflareMailClient.Classify(HttpStatusCode.Forbidden,
            """{"success":false,"errors":[{"code":10204,"message":"email.sending.error.email.sender_not_configured"}]}""", To);
        Assert.Contains("10204", result.Detail);
        Assert.Contains("403", result.Detail);
    }

    [Fact]
    public async Task A_timeout_is_unknown_and_does_not_throw()
    {
        var (client, _) = Make(async _ => { await Task.Delay(TimeSpan.FromSeconds(5)); return new HttpResponseMessage(); },
            timeout: TimeSpan.FromMilliseconds(50));

        var result = await client.SendAsync(Request());

        Assert.Equal(ProviderSendOutcome.Unknown, result.Outcome);
        Assert.Contains("timed out", result.Detail);
    }

    [Fact]
    public async Task Shutdown_mid_send_is_unknown_and_does_not_throw()
    {
        using var cts = new CancellationTokenSource();
        var (client, _) = Make(async r => { cts.Cancel(); await Task.Delay(1000, cts.Token); return new HttpResponseMessage(); });

        var result = await client.SendAsync(Request(), cts.Token);

        Assert.Equal(ProviderSendOutcome.Unknown, result.Outcome);
    }

    [Theory]
    [InlineData(HttpRequestError.NameResolutionError, ProviderSendOutcome.Failed)]
    [InlineData(HttpRequestError.SecureConnectionError, ProviderSendOutcome.Failed)]
    [InlineData(HttpRequestError.ConnectionError, ProviderSendOutcome.Unknown)]
    [InlineData(HttpRequestError.ResponseEnded, ProviderSendOutcome.Unknown)]
    [InlineData(HttpRequestError.Unknown, ProviderSendOutcome.Unknown)]
    public async Task Transport_errors_are_failed_only_when_nothing_left_this_host(HttpRequestError error, ProviderSendOutcome expected)
    {
        var (client, _) = Make(_ => throw new HttpRequestException(error, "boom"));
        Assert.Equal(expected, (await client.SendAsync(Request())).Outcome);
    }

    [Fact]
    public async Task Missing_configuration_fails_without_a_request()
    {
        var handler = new Handler(Json(HttpStatusCode.OK, Delivered));
        var client = new CloudflareMailClient(new HttpClient(handler), Options.Create(new MailOptions()), NullLogger<CloudflareMailClient>.Instance);

        Assert.Equal(ProviderSendOutcome.Failed, (await client.SendAsync(Request())).Outcome);
        Assert.Null(handler.Request);
    }
}
