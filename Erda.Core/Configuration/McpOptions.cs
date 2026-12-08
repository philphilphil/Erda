namespace Erda.Core.Configuration;

/// <summary>
/// Settings for the remote MCP endpoint (bound from the "Mcp" config section): <c>/mcp</c>, which lets
/// the owner add Erda as a connector in Claude and say "send this to Erda". The endpoint sits behind
/// Cloudflare Access with Managed OAuth — Cloudflare runs the whole OAuth flow and forwards each request
/// with a signed JWT in <c>Cf-Access-Jwt-Assertion</c>. Erda implements no OAuth itself; it only
/// validates that JWT against these two values. That check is the only thing guarding the endpoint
/// from LAN callers who reach the published port directly, so it fails closed.
/// </summary>
public sealed class McpOptions
{
    public const string SectionName = "Mcp";

    /// <summary>Master switch. When false, <c>/mcp</c> is not mapped. The two Access values are required
    /// (validated at startup) only when this is true.</summary>
    public bool Enabled { get; set; }

    /// <summary>The Cloudflare Access team domain, e.g. <c>https://myteam.cloudflareaccess.com</c>. It is
    /// both the expected JWT issuer (a trailing slash is ignored) and where the signing keys are fetched
    /// from (<c>{AccessTeamDomain}/cdn-cgi/access/certs</c>). Required (an absolute https URL) when
    /// <see cref="Enabled"/>.</summary>
    public string AccessTeamDomain { get; set; } = "";

    /// <summary>The Access application's Audience (AUD) tag; the JWT's <c>aud</c> must contain it, so a
    /// token Access minted for a different application on the same team is refused. Required when
    /// <see cref="Enabled"/>.</summary>
    public string AccessAud { get; set; } = "";

    /// <summary><see cref="AccessTeamDomain"/> without a trailing slash — the canonical issuer form.</summary>
    public string NormalizedTeamDomain => AccessTeamDomain.Trim().TrimEnd('/');
}
