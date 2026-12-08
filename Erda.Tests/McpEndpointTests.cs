using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erda.Core.Configuration;
using Erda.Server.Api;
using Erda.Server.Mcp;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Erda.Tests;

/// <summary>
/// The <c>/mcp</c> endpoint end to end on an in-memory <see cref="TestServer"/>: the real
/// <see cref="McpEndpoint"/> + <see cref="CloudflareAccessAuth"/> wiring, with only the JWKS source swapped
/// for a locally generated RSA key. The Access check is the endpoint's only protection from LAN callers
/// who bypass Cloudflare, so every failure mode is pinned to a 401 — and never to the SPA's HTML.
/// </summary>
public sealed class McpEndpointTests : IAsyncDisposable
{
    private const string Team = "https://erda-test.cloudflareaccess.com";
    private const string Aud = "aud-tag-1234567890";
    private const string SpaHtml = "<html>spa</html>";

    private readonly RsaSecurityKey _key = NewKey("kid-a");
    private readonly FakeCerts _certs = new();
    private WebApplication? _app;

    public McpEndpointTests() => _certs.Document = () => Jwks(_key);

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
    }

    // ---------------------------------------------------------------------------
    // Happy path
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Valid_access_token_reaches_the_mcp_server_which_lists_exactly_the_two_tools()
    {
        var client = await StartAsync();

        var response = await client.SendAsync(McpPost(Token(_key)));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var names = ToolNames(body);
        Assert.Equal(["ask_erda", "send_to_inbox"], names.Order());
        // The argument names Claude sees (source_url is snake_case and optional).
        Assert.Equal(["markdown", "title"], RequiredArgs(body, "send_to_inbox").Order());
        Assert.Contains("\"source_url\"", body);
        Assert.Equal(["message"], RequiredArgs(body, "ask_erda"));
    }

    [Fact]
    public async Task Certs_are_fetched_from_the_team_domain_and_a_trailing_slash_is_ignored()
    {
        var client = await StartAsync(new McpOptions { Enabled = true, AccessTeamDomain = Team + "/", AccessAud = Aud });

        var response = await client.SendAsync(McpPost(Token(_key, issuer: Team)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Team + "/cdn-cgi/access/certs", _certs.LastAddress);
    }

    [Fact]
    public async Task A_rotated_key_is_picked_up_by_refetching_the_certs()
    {
        var rotated = NewKey("kid-b");
        var client = await StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(McpPost(Token(_key)))).StatusCode); // caches kid-a only

        _certs.Document = () => Jwks(_key, rotated); // Cloudflare publishes the new key
        var status = HttpStatusCode.Unauthorized;
        for (var attempt = 0; attempt < 50 && status != HttpStatusCode.OK; attempt++)
        {
            status = (await client.SendAsync(McpPost(Token(rotated)))).StatusCode;
            if (status != HttpStatusCode.OK)
                await Task.Delay(100); // the unknown kid triggers a background refresh
        }

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(_certs.Calls >= 2);
    }

    // ---------------------------------------------------------------------------
    // Fail closed: every rejection is a 401, never HTML, never a login redirect
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Missing_header_is_401_not_the_spa_and_not_a_redirect()
    {
        var client = await StartAsync();

        var response = await client.SendAsync(McpPost(token: null));

        await AssertUnauthorized(response);
    }

    [Fact]
    public async Task Token_in_the_authorization_header_is_ignored()
    {
        var client = await StartAsync();
        var request = McpPost(token: null);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(_key));

        await AssertUnauthorized(await client.SendAsync(request));
    }

    [Fact]
    public async Task Bad_signature_is_401()
    {
        var client = await StartAsync();
        var impostor = NewKey(_key.KeyId); // same kid, different key — not the one Cloudflare published

        await AssertUnauthorized(await client.SendAsync(McpPost(Token(impostor))));
    }

    [Fact]
    public async Task Unknown_key_is_401()
    {
        var client = await StartAsync();

        await AssertUnauthorized(await client.SendAsync(McpPost(Token(NewKey("kid-unknown")))));
    }

    [Fact]
    public async Task Unsigned_token_is_401()
    {
        var client = await StartAsync();
        var unsigned = new JsonWebTokenHandler().CreateToken(Descriptor(signing: null));

        await AssertUnauthorized(await client.SendAsync(McpPost(unsigned)));
    }

    [Fact]
    public async Task Wrong_audience_is_401()
    {
        var client = await StartAsync();

        await AssertUnauthorized(await client.SendAsync(McpPost(Token(_key, audience: "another-access-app"))));
    }

    [Fact]
    public async Task Wrong_issuer_is_401()
    {
        var client = await StartAsync();

        await AssertUnauthorized(await client.SendAsync(McpPost(Token(_key, issuer: "https://evil.cloudflareaccess.com"))));
    }

    [Fact]
    public async Task Expired_token_is_401()
    {
        var client = await StartAsync();
        var now = DateTime.UtcNow;

        var expired = Token(_key, notBefore: now.AddHours(-2), expires: now.AddHours(-1));

        await AssertUnauthorized(await client.SendAsync(McpPost(expired)));
    }

    [Fact]
    public async Task Unreachable_certs_endpoint_is_401_not_500()
    {
        _certs.Document = () => throw new IOException("certs endpoint unreachable");
        var client = await StartAsync();

        await AssertUnauthorized(await client.SendAsync(McpPost(Token(_key))));
    }

    [Fact]
    public async Task Certs_without_any_key_are_401()
    {
        _certs.Document = () => """{"keys":[]}""";
        var client = await StartAsync();

        await AssertUnauthorized(await client.SendAsync(McpPost(Token(_key))));
    }

    [Fact]
    public async Task Get_is_401_unauthenticated_and_405_authenticated_never_the_spa()
    {
        var client = await StartAsync();

        await AssertUnauthorized(await client.GetAsync(McpEndpoint.Path));

        var authed = new HttpRequestMessage(HttpMethod.Get, McpEndpoint.Path);
        authed.Headers.Add(CloudflareAccessAuth.HeaderName, Token(_key));
        var response = await client.SendAsync(authed);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.DoesNotContain(SpaHtml, await response.Content.ReadAsStringAsync());
    }

    // ---------------------------------------------------------------------------
    // Disabled + panel untouched
    // ---------------------------------------------------------------------------

    [Fact]
    public async Task Disabled_endpoint_is_not_mapped_and_falls_through_to_the_spa()
    {
        var client = await StartAsync(new McpOptions { Enabled = false });

        var response = await client.SendAsync(McpPost(Token(_key)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(SpaHtml, await response.Content.ReadAsStringAsync());
        Assert.Equal(0, _certs.Calls);
    }

    [Fact]
    public async Task The_panel_cookie_stays_the_default_scheme()
    {
        await StartAsync();
        var schemes = _app!.Services.GetRequiredService<IAuthenticationSchemeProvider>();

        Assert.Equal(CookieAuthenticationDefaults.AuthenticationScheme, (await schemes.GetDefaultAuthenticateSchemeAsync())?.Name);
        Assert.Equal(CookieAuthenticationDefaults.AuthenticationScheme, (await schemes.GetDefaultChallengeSchemeAsync())?.Name);
    }

    // ---------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------

    private async Task<HttpClient> StartAsync(McpOptions? options = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        builder.Services.AddSingleton(Options.Create(options ?? new McpOptions { Enabled = true, AccessTeamDomain = Team, AccessAud = Aud }));
        builder.Services.AddPanelApi();   // the real app's default scheme: the panel cookie
        builder.Services.AddMcpEndpoint();
        builder.Services.AddKeyedSingleton<IDocumentRetriever>(CloudflareAccessAuth.Scheme, _certs);

        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapMcpEndpoint();
        // Stands in for Program.cs's MapFallbackToFile("index.html").
        _app.MapFallback(() => Results.Content(SpaHtml, "text/html"));
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    private static async Task AssertUnauthorized(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.DoesNotContain(SpaHtml, await response.Content.ReadAsStringAsync());
    }

    private static HttpRequestMessage McpPost(string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, McpEndpoint.Path)
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (token is not null)
            request.Headers.Add(CloudflareAccessAuth.HeaderName, token);
        return request;
    }

    /// <summary>The <c>tools</c> array of a <c>tools/list</c> response, plain JSON or a single SSE <c>data:</c> event.</summary>
    private static List<JsonElement> Tools(string body)
    {
        var json = body.TrimStart().StartsWith('{')
            ? body
            : body.Split('\n').Select(l => l.TrimEnd('\r')).First(l => l.StartsWith("data:"))["data:".Length..];
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.Clone()).ToList();
    }

    private static List<string> ToolNames(string body) =>
        Tools(body).Select(t => t.GetProperty("name").GetString()!).ToList();

    private static List<string> RequiredArgs(string body, string tool) =>
        Tools(body).Single(t => t.GetProperty("name").GetString() == tool)
            .GetProperty("inputSchema").GetProperty("required").EnumerateArray()
            .Select(r => r.GetString()!).ToList();

    private static RsaSecurityKey NewKey(string kid) => new(RSA.Create(2048)) { KeyId = kid };

    private static string Token(RsaSecurityKey key, string issuer = Team, string audience = Aud,
        DateTime? notBefore = null, DateTime? expires = null) =>
        new JsonWebTokenHandler().CreateToken(Descriptor(
            new SigningCredentials(key, SecurityAlgorithms.RsaSha256), issuer, audience, notBefore, expires));

    /// <summary>Shaped like an Access application token: <c>aud</c> is an array, plus email/sub/type.</summary>
    private static SecurityTokenDescriptor Descriptor(SigningCredentials? signing, string issuer = Team,
        string audience = Aud, DateTime? notBefore = null, DateTime? expires = null)
    {
        var now = DateTime.UtcNow;
        return new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Claims = new Dictionary<string, object> { ["aud"] = new[] { audience }, ["type"] = "app" },
            Subject = new ClaimsIdentity([new Claim("sub", "user-1"), new Claim("email", "owner@example.com")]),
            IssuedAt = notBefore ?? now,
            NotBefore = notBefore ?? now,
            Expires = expires ?? now.AddMinutes(10),
            SigningCredentials = signing,
        };
    }

    /// <summary>A Cloudflare-shaped certs document: the JWKS plus the PEM fields the parser must ignore.</summary>
    private static string Jwks(params RsaSecurityKey[] keys) => JsonSerializer.Serialize(new
    {
        keys = keys.Select(k =>
        {
            var p = k.Rsa.ExportParameters(includePrivateParameters: false);
            return new
            {
                kid = k.KeyId, kty = "RSA", alg = "RS256", use = "sig",
                e = Base64UrlEncoder.Encode(p.Exponent), n = Base64UrlEncoder.Encode(p.Modulus),
            };
        }),
        public_cert = new { kid = keys.FirstOrDefault()?.KeyId, cert = "-----BEGIN CERTIFICATE-----\n…\n-----END CERTIFICATE-----" },
        public_certs = Array.Empty<object>(),
    });

    private sealed class FakeCerts : IDocumentRetriever
    {
        private int _calls;
        public Func<string> Document { get; set; } = () => "{}";
        public int Calls => Volatile.Read(ref _calls);
        public string? LastAddress { get; private set; }

        public Task<string> GetDocumentAsync(string address, CancellationToken cancel)
        {
            Interlocked.Increment(ref _calls);
            LastAddress = address;
            return Task.FromResult(Document());
        }
    }
}
