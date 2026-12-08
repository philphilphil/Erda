using Erda.Core.Configuration;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Erda.Server.Mcp;

/// <summary>
/// Authentication for <c>/mcp</c>: validates the JWT Cloudflare Access attaches to every request it
/// forwards (<c>Cf-Access-Jwt-Assertion</c>). Cloudflare Access with Managed OAuth runs the whole OAuth
/// flow in front of Erda; Erda implements none of it and only checks this token — signature against the
/// team's JWKS (<c>{AccessTeamDomain}/cdn-cgi/access/certs</c>), issuer, audience and lifetime.
/// <para>
/// This check is the ONLY thing between <c>/mcp</c> and anyone on the LAN who reaches the published port
/// directly, bypassing Cloudflare, so every path fails closed to a 401: no header, a token in the
/// <c>Authorization</c> header instead (deliberately never read), a bad signature, an unknown key, the
/// wrong <c>aud</c> or <c>iss</c>, an expired token, a non-RS256 algorithm, or a JWKS that can't be fetched.
/// </para>
/// <para>
/// It is a dedicated, named scheme (<see cref="Scheme"/>) reached only through <see cref="Policy"/>; the
/// app's default scheme stays the panel cookie, and the cookie can never satisfy <see cref="Policy"/>.
/// Keys rotate: the JWKS is cached by a <see cref="ConfigurationManager{T}"/>, refreshed on a timer and on
/// demand when a token names an unknown <c>kid</c> (throttled, so junk tokens can't hammer Cloudflare).
/// The JWKS document source is the keyed <see cref="IDocumentRetriever"/> service under
/// <see cref="Scheme"/>, so tests swap in a locally generated RSA key.
/// </para>
/// </summary>
public static class CloudflareAccessAuth
{
    /// <summary>The authentication scheme name (JWT bearer, reading <see cref="HeaderName"/>).</summary>
    public const string Scheme = "CloudflareAccess";

    /// <summary>Authorization policy that requires an authenticated <see cref="Scheme"/> principal.</summary>
    public const string Policy = "CloudflareAccess";

    /// <summary>The request header Cloudflare Access puts its signed application token in.</summary>
    public const string HeaderName = "Cf-Access-Jwt-Assertion";

    /// <summary>Where a Cloudflare Access team publishes its signing keys (a JWKS plus PEM certs).</summary>
    public const string CertsPath = "/cdn-cgi/access/certs";

    /// <summary>Register the scheme, its policy and the production JWKS source. Does not touch the
    /// default scheme.</summary>
    public static IServiceCollection AddCloudflareAccessAuth(this IServiceCollection services)
    {
        services.AddHttpClient(Scheme, client => client.Timeout = TimeSpan.FromSeconds(10));
        services.AddKeyedSingleton<IDocumentRetriever, AccessCertsRetriever>(Scheme);
        services.AddSingleton<IConfigureOptions<JwtBearerOptions>, ConfigureAccessJwtBearer>();

        services.AddAuthentication().AddJwtBearer(Scheme, _ => { });
        services.AddAuthorization(options => options.AddPolicy(Policy, policy => policy
            .AddAuthenticationSchemes(Scheme)
            .RequireAuthenticatedUser()));
        return services;
    }

    /// <summary>Fetches the certs document over HTTPS (never plain HTTP) with a fresh factory client.</summary>
    private sealed class AccessCertsRetriever(IHttpClientFactory httpClientFactory) : IDocumentRetriever
    {
        public Task<string> GetDocumentAsync(string address, CancellationToken cancel) =>
            new HttpDocumentRetriever(httpClientFactory.CreateClient(Scheme)) { RequireHttps = true }
                .GetDocumentAsync(address, cancel);
    }

    /// <summary>
    /// Turns the certs document into the signing keys the JWT handler validates against. Cloudflare's
    /// document is a JWKS (<c>keys</c>) with extra PEM fields (<c>public_cert</c>, <c>public_certs</c>)
    /// that are ignored. A document with no usable key is an error, so it can't become a cached
    /// "valid but empty" key set.
    /// </summary>
    internal sealed class AccessJwksRetriever(string issuer) : IConfigurationRetriever<OpenIdConnectConfiguration>
    {
        public async Task<OpenIdConnectConfiguration> GetConfigurationAsync(
            string address, IDocumentRetriever retriever, CancellationToken cancel)
        {
            var json = await retriever.GetDocumentAsync(address, cancel);
            var jwks = new JsonWebKeySet(json);
            var configuration = new OpenIdConnectConfiguration { Issuer = issuer, JwksUri = address, JsonWebKeySet = jwks };
            foreach (var key in jwks.GetSigningKeys())
                configuration.SigningKeys.Add(key);
            if (configuration.SigningKeys.Count == 0)
                throw new InvalidOperationException($"The Cloudflare Access certs at {address} contain no usable signing key.");
            return configuration;
        }
    }

    /// <summary>Configures the named JWT bearer options from <see cref="McpOptions"/> (resolved lazily, on
    /// the first <c>/mcp</c> request — so a disabled feature with blank settings never builds this).</summary>
    private sealed class ConfigureAccessJwtBearer(
        IOptions<McpOptions> mcpOptions,
        [FromKeyedServices(Scheme)] IDocumentRetriever certsRetriever,
        ILoggerFactory loggerFactory) : IConfigureNamedOptions<JwtBearerOptions>
    {
        public void Configure(JwtBearerOptions options) { }

        public void Configure(string? name, JwtBearerOptions options)
        {
            if (name != Scheme)
                return;

            var mcp = mcpOptions.Value;
            var issuer = mcp.NormalizedTeamDomain;
            var log = loggerFactory.CreateLogger("Mcp.Auth");

            options.MapInboundClaims = false;
            options.ConfigurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(
                issuer + CertsPath, new AccessJwksRetriever(issuer), certsRetriever)
            {
                AutomaticRefreshInterval = TimeSpan.FromHours(1),
                // Floor between on-demand refreshes (unknown kid): fast enough to follow a rotation,
                // slow enough that a stream of junk tokens can't turn into a stream of JWKS fetches.
                RefreshInterval = TimeSpan.FromMinutes(1),
            };
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuers = [issuer, issuer + "/"],
                ValidateAudience = true,
                ValidAudience = mcp.AccessAud,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                RequireSignedTokens = true,
                ValidateIssuerSigningKey = true,
                // Access signs with RS256; pinning it rules out alg-confusion and "none".
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                ClockSkew = TimeSpan.FromSeconds(30),
            };
            options.Events = new JwtBearerEvents
            {
                // Only the Access header counts. Without a token here the handler would fall back to
                // the Authorization header; NoResult() stops that, and the policy then challenges (401).
                OnMessageReceived = context =>
                {
                    var token = context.Request.Headers[HeaderName].ToString().Trim();
                    if (token.Length == 0)
                        context.NoResult();
                    else
                        context.Token = token;
                    return Task.CompletedTask;
                },
                // Any exception the handler meets — today a JWKS fetch failure arrives as a failed validation
                // result, but an exception escaping SetupTokenValidationParameters would be rethrown as a
                // 500 — becomes a plain authentication failure: fail closed, 401.
                OnAuthenticationFailed = context =>
                {
                    log.LogWarning("Rejected /mcp request: {Reason}", context.Exception.Message);
                    context.Fail(context.Exception);
                    return Task.CompletedTask;
                },
            };
        }
    }
}
