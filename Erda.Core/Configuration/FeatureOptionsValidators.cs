using Erda.Core.Mail;
using Microsoft.Extensions.Options;

namespace Erda.Core.Configuration;

/// <summary>
/// Startup validators for feature options whose required settings only matter when the feature is
/// switched on. A disabled feature contributes nothing to validation, so <c>make dev</c> without a
/// feature need not supply its settings. When a feature IS enabled, every listed value must be
/// present (non-blank string, positive interval/count) or the host refuses to start (wired with
/// <c>ValidateOnStart</c> in <see cref="ServiceCollectionExtensions"/>), reporting all at once.
/// </summary>
internal static class RequiredWhenEnabled
{
    /// <summary>Fails listing every key whose <c>Ok</c> is false (env-var form), else succeeds.</summary>
    public static ValidateOptionsResult Check(string section, params (string Key, bool Ok)[] checks)
    {
        var missing = checks.Where(c => !c.Ok).Select(c => $"{section}__{c.Key}").ToList();
        return missing.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                $"Missing/invalid required configuration (set in .env): {string.Join(", ", missing)}.");
    }

    public static bool Str(string? v) => !string.IsNullOrWhiteSpace(v);
    public static bool Pos(TimeSpan v) => v > TimeSpan.Zero;
    public static bool Pos(int v) => v > 0;
}

/// <summary>Requires the bridge/owner settings whenever the WhatsApp channel is enabled.</summary>
public sealed class WhatsAppOptionsValidator : IValidateOptions<WhatsAppOptions>
{
    public ValidateOptionsResult Validate(string? name, WhatsAppOptions o)
    {
        if (!o.Enabled) return ValidateOptionsResult.Success;
        return RequiredWhenEnabled.Check(WhatsAppOptions.SectionName,
            (nameof(o.OwnerNumber), RequiredWhenEnabled.Str(o.OwnerNumber)),
            (nameof(o.BridgeUrl), RequiredWhenEnabled.Str(o.BridgeUrl)),
            (nameof(o.SharedSecret), RequiredWhenEnabled.Str(o.SharedSecret)),
            (nameof(o.MediaTempDir), RequiredWhenEnabled.Str(o.MediaTempDir)));
    }
}

/// <summary>Requires the bearer key (and a sane size cap) whenever the upload endpoint is enabled. The
/// cross-feature requirement that WhatsApp also be enabled is enforced where the route is mapped, to
/// avoid options-validating-options ordering.</summary>
public sealed class UploadOptionsValidator : IValidateOptions<UploadOptions>
{
    public ValidateOptionsResult Validate(string? name, UploadOptions o)
    {
        if (!o.Enabled) return ValidateOptionsResult.Success;
        return RequiredWhenEnabled.Check(UploadOptions.SectionName,
            (nameof(o.ApiKey), RequiredWhenEnabled.Str(o.ApiKey)),
            (nameof(o.MaxUploadMb), RequiredWhenEnabled.Pos(o.MaxUploadMb)));
    }
}

/// <summary>Requires the Cloudflare Access team domain + audience tag whenever the MCP endpoint is enabled.
/// The team domain must be an absolute <c>https</c> URL: it is the JWT issuer and the JWKS origin, so a
/// bare host name (<c>myteam.cloudflareaccess.com</c>) would otherwise boot fine and then 401 every call.</summary>
public sealed class McpOptionsValidator : IValidateOptions<McpOptions>
{
    public ValidateOptionsResult Validate(string? name, McpOptions o)
    {
        if (!o.Enabled) return ValidateOptionsResult.Success;
        return RequiredWhenEnabled.Check(McpOptions.SectionName,
            (nameof(o.AccessTeamDomain), IsHttpsUrl(o.AccessTeamDomain)),
            (nameof(o.AccessAud), RequiredWhenEnabled.Str(o.AccessAud)));
    }

    private static bool IsHttpsUrl(string? v) =>
        Uri.TryCreate(v?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
}

/// <summary>Requires the poll interval / level / cap whenever the error-watch scheduler is enabled.</summary>
public sealed class ErrorWatchOptionsValidator : IValidateOptions<ErrorWatchOptions>
{
    public ValidateOptionsResult Validate(string? name, ErrorWatchOptions o)
    {
        if (!o.Enabled) return ValidateOptionsResult.Success;
        return RequiredWhenEnabled.Check(ErrorWatchOptions.SectionName,
            (nameof(o.PollInterval), RequiredWhenEnabled.Pos(o.PollInterval)),
            (nameof(o.MinLevel), RequiredWhenEnabled.Str(o.MinLevel)),
            (nameof(o.MaxAlertsPerPoll), RequiredWhenEnabled.Pos(o.MaxAlertsPerPoll)));
    }
}

/// <summary>Requires the bridge URL / API key / timeout whenever the Apple Reminders bridge is enabled.</summary>
public sealed class AppleBridgeOptionsValidator : IValidateOptions<AppleBridgeOptions>
{
    public ValidateOptionsResult Validate(string? name, AppleBridgeOptions o)
    {
        if (!o.Enabled) return ValidateOptionsResult.Success;
        return RequiredWhenEnabled.Check(AppleBridgeOptions.SectionName,
            (nameof(o.BaseUrl), RequiredWhenEnabled.Str(o.BaseUrl)),
            (nameof(o.ApiKey), RequiredWhenEnabled.Str(o.ApiKey)),
            (nameof(o.TimeoutSeconds), RequiredWhenEnabled.Pos(o.TimeoutSeconds)));
    }
}

/// <summary>Requires the timezone / intervals when reminders are enabled (and the
/// pre-script limits when pre-run scripts are enabled).</summary>
public sealed class ReminderOptionsValidator : IValidateOptions<ReminderOptions>
{
    public ValidateOptionsResult Validate(string? name, ReminderOptions o)
    {
        if (!o.Enabled) return ValidateOptionsResult.Success;

        var checks = new List<(string, bool)>
        {
            (nameof(o.TimeZone), RequiredWhenEnabled.Str(o.TimeZone)),
            (nameof(o.PollInterval), RequiredWhenEnabled.Pos(o.PollInterval)),
            (nameof(o.OverdueGrace), RequiredWhenEnabled.Pos(o.OverdueGrace)),
        };
        if (o.PreScriptEnabled)
        {
            checks.Add((nameof(o.PreScriptTimeout), RequiredWhenEnabled.Pos(o.PreScriptTimeout)));
            checks.Add((nameof(o.PreScriptMaxOutputChars), RequiredWhenEnabled.Pos(o.PreScriptMaxOutputChars)));
        }
        return RequiredWhenEnabled.Check(ReminderOptions.SectionName, checks.ToArray());
    }
}

/// <summary>Requires every mailbox setting whenever the mailbox is enabled. Both addresses must be single
/// plain ASCII addresses (see <see cref="Erda.Core.MailAddresses.IsPlain"/>): the owner address is the
/// key to the full tool set, so a value with a display name, a second address or a non-ASCII lookalike
/// letter must stop the app rather than quietly never match. Erda's own address may not be the owner's,
/// or Erda would treat its own sent mail as the owner's. The cross-feature requirement that WhatsApp also
/// be enabled is enforced where the route is mapped, like Upload.</summary>
public sealed class MailOptionsValidator : IValidateOptions<MailOptions>
{
    public ValidateOptionsResult Validate(string? name, MailOptions o)
    {
        if (!o.Enabled) return ValidateOptionsResult.Success;
        var result = RequiredWhenEnabled.Check(MailOptions.SectionName,
            (nameof(o.Address), MailAddresses.IsPlain(o.Address)),
            (nameof(o.OwnerAddress), MailAddresses.IsPlain(o.OwnerAddress)),
            (nameof(o.InboundSecret), RequiredWhenEnabled.Str(o.InboundSecret)),
            (nameof(o.CloudflareAccountId), RequiredWhenEnabled.Str(o.CloudflareAccountId)),
            (nameof(o.SendApiToken), RequiredWhenEnabled.Str(o.SendApiToken)),
            (nameof(o.DailySendCap), RequiredWhenEnabled.Pos(o.DailySendCap)));
        if (result.Failed) return result;

        return MailAddresses.SameAddress(o.Address, o.OwnerAddress)
            ? ValidateOptionsResult.Fail(
                $"{MailOptions.SectionName}__{nameof(o.Address)} and {MailOptions.SectionName}__{nameof(o.OwnerAddress)} must differ: Erda's own address cannot be the owner's.")
            : ValidateOptionsResult.Success;
    }
}
