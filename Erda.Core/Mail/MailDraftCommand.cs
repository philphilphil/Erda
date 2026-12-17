using System.Text.RegularExpressions;

namespace Erda.Core.Mail;

/// <summary>What the owner can do with a pending draft from WhatsApp.</summary>
public enum MailDraftVerb
{
    Send,
    Discard,
}

/// <summary>
/// A parsed <c>send 1234</c> / <c>discard 1234</c> WhatsApp command. Only the whole message counts: the verb
/// and four ASCII digits, tolerating what copying from the draft message tends to add around them
/// (whitespace, a leading slash, wrapping backticks, quotes or asterisks, one trailing <c>.</c> or <c>!</c>).
/// <para>
/// A message that only <em>looks</em> like one (the verb followed by a digit, in any other shape) is caught
/// by <see cref="LooksLikeCommand"/> so it is answered by code and never reaches the agent: a code typed
/// slightly wrong must not end up in the model's history.
/// </para>
/// </summary>
public readonly record struct MailDraftCommand(MailDraftVerb Verb, string Code)
{
    private static readonly Regex Exact = new(
        @"^\W{0,4}(?<verb>send|discard)\s+(?<code>[0-9]{4})[`'""*_~]{0,3}[.!]?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly Regex Loose = new(
        @"^\W{0,4}(send|discard)\W+[0-9]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>Parses a whole message as a command.</summary>
    public static bool TryParse(string? text, out MailDraftCommand command)
    {
        command = default;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 64)
            return false;
        var m = Exact.Match(text.Trim());
        if (!m.Success)
            return false;
        var verb = m.Groups["verb"].Value.Equals("send", StringComparison.OrdinalIgnoreCase)
            ? MailDraftVerb.Send
            : MailDraftVerb.Discard;
        command = new MailDraftCommand(verb, m.Groups["code"].Value);
        return true;
    }

    /// <summary>True for a message that starts like a command (<c>send</c>/<c>discard</c>, then a digit) whether or not it parses.</summary>
    public static bool LooksLikeCommand(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= 200 && Loose.IsMatch(text.Trim());
}
