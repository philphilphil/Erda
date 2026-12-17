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
/// A short message that is only the verb plus digits and punctuation (<c>send 48 21</c>, <c>send 4821!!</c>)
/// is caught by <see cref="LooksLikeCommand"/>, so it is answered by code and a code typed slightly wrong
/// never ends up in the model's history. Anything with words in it (<c>send 3 ideas for dinner</c>) is not:
/// it goes to the agent, with any pending draft's code redacted (see <see cref="CodeTokens"/>).
/// </para>
/// </summary>
public readonly record struct MailDraftCommand(MailDraftVerb Verb, string Code)
{
    private static readonly Regex Exact = new(
        @"^\W{0,4}(?<verb>send|discard)\s+(?<code>[0-9]{4})[`'""*_~]{0,3}[.!]?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly Regex NearMiss = new(
        @"^\W{0,4}(send|discard)\W+[0-9][0-9\W]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly Regex VerbWord = new(
        @"\b(send|discard)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>A standalone run of exactly four ASCII digits: not part of a longer number or a word.</summary>
    private static readonly Regex Token = new(
        @"(?<![\p{L}\p{N}_])[0-9]{4}(?![\p{L}\p{N}_])",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    /// <summary>The longest message treated as a command, or as a near-miss of one.</summary>
    public const int MaxCommandChars = 64;

    /// <summary>Parses a whole message as a command.</summary>
    public static bool TryParse(string? text, out MailDraftCommand command)
    {
        command = default;
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxCommandChars)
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

    /// <summary>True for a short message that is only the verb plus digits and punctuation, whether or not it parses.</summary>
    public static bool LooksLikeCommand(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= MaxCommandChars && NearMiss.IsMatch(text.Trim());

    /// <summary>True for a short message (at most <see cref="MaxCommandChars"/>) that mentions <c>send</c> or <c>discard</c> as a word.</summary>
    public static bool IsShortWithVerb(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= MaxCommandChars && VerbWord.IsMatch(text);

    /// <summary>The standalone 4-digit tokens in <paramref name="text"/>: the candidates for a draft code.</summary>
    public static IReadOnlyList<string> CodeTokens(string? text) =>
        string.IsNullOrEmpty(text) ? [] : Token.Matches(text).Select(m => m.Value).Distinct().ToList();

    /// <summary>Replaces every standalone occurrence of the given codes with <paramref name="replacement"/>.</summary>
    public static string Redact(string text, IReadOnlyCollection<string> codes, string replacement) =>
        codes.Count == 0 ? text : Token.Replace(text, m => codes.Contains(m.Value) ? replacement : m.Value);
}
