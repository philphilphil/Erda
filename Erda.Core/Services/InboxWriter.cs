using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Erda.Core.Services;

/// <summary>
/// Files content handed over from Claude (the MCP <c>send_to_inbox</c> tool) as a NEW note in the vault's
/// <c>1 Inbox/</c>. Deterministic — no LLM: the note is the caller's markdown under a frontmatter block
/// recording where it came from. Everything it gets is untrusted input, so the title is reduced to a safe
/// file name, the frontmatter values are YAML-escaped, sizes are capped, and an existing note is never
/// overwritten (a taken name gets a <c>-2</c>, <c>-3</c>, … suffix, the same scheme
/// <c>MemoProcessor</c> uses for voice memos in the same folder). Validation failures throw
/// <see cref="ArgumentException"/> with a message meant to be read by the caller.
/// </summary>
public sealed partial class InboxWriter(
    VaultService vault,
    IClock clock,
    IActivityRecorder recorder,
    ILogger<InboxWriter> logger)
{
    public const string InboxFolder = "1 Inbox";

    /// <summary>The <c>source:</c> frontmatter value: every note this writes came in through Claude.</summary>
    public const string Source = "claude";

    /// <summary>Largest accepted markdown body, in UTF-8 bytes. Generous for any note, small enough that a
    /// runaway paste cannot fill the vault (or Obsidian Sync's quota) in one call.</summary>
    public const int MaxContentBytes = 500 * 1024;

    /// <summary>Longest accepted title; it is a note name, not content.</summary>
    public const int MaxTitleChars = 300;

    /// <summary>The file name (before <c>.md</c>) is cut to this many characters …</summary>
    public const int MaxFileNameChars = 80;

    /// <summary>… and this many UTF-8 bytes, leaving room under the usual 255-byte file-name limit for a
    /// collision suffix (up to <c>-</c> + 32 hex) and the extension even when the title is all CJK/emoji.</summary>
    private const int MaxFileNameBytes = 180;

    private const int MaxUrlChars = 2048;

    /// <summary>How many suffixed names to try before falling back to a random one.</summary>
    private const int MaxSuffixAttempts = 100;

    /// <summary>Frontmatter keys this writer owns; a caller's own value for any of them is dropped.</summary>
    private static readonly string[] OwnKeys = ["title", "source", "created", "source_url"];

    /// <summary>Illegal in a file name on some platform, or breaks an Obsidian <c>[[link]]</c> to the note.</summary>
    private static readonly HashSet<Rune> IllegalNameChars =
        [.. "/\\:*?\"<>|#^[]".EnumerateRunes()];

    /// <summary>
    /// Writes the note and returns the vault-relative path it landed at. <paramref name="title"/> may be
    /// blank (the note then gets a dated name); <paramref name="markdown"/> may not.
    /// </summary>
    public string Write(string? title, string? markdown, string? sourceUrl)
    {
        title = (title ?? "").Trim();
        if (title.Length > MaxTitleChars)
            throw new ArgumentException(
                $"The title is {title.Length} characters long; the limit is {MaxTitleChars}. Use a shorter title.");

        // Normalise once, up front: a leading BOM would hide frontmatter, and CRLF would leave '\r' in
        // every frontmatter line we parse and keep.
        var text = (markdown ?? "").TrimStart('\uFEFF').ReplaceLineEndings("\n");
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("The note is empty: markdown must contain some text.");

        var bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes > MaxContentBytes)
            throw new ArgumentException(
                $"The note is too large ({bytes / 1024} KB); the limit is {MaxContentBytes / 1024} KB. Shorten it or split it into several notes.");

        var url = NormalizeUrl(sourceUrl);

        var (callerFrontmatter, body) = SplitFrontmatter(text);
        if (string.IsNullOrWhiteSpace(body))
            throw new ArgumentException("The note is empty: markdown has no text besides its frontmatter.");

        var now = clock.UtcNow.ToLocalTime();
        var content = BuildFrontmatter(title, now, url, callerFrontmatter) + body.TrimStart('\n');
        if (!content.EndsWith('\n'))
            content += "\n";

        // Same stamp format as MemoProcessor's inbox notes, for the (rare) title that sanitises to nothing.
        var baseName = FileNameFrom(title) ?? $"{now:yyyy-MM-dd_HHmm}_{Source}";
        var relative = CreateUnique($"{InboxFolder}/{baseName}", content);

        logger.LogInformation("InboxWriter: saved {Bytes}-byte note from {Source} to {Path}.", bytes, Source, relative);
        recorder.Record("mcp", $"send_to_inbox → {relative}", new { tool = "send_to_inbox", path = relative, bytes, sourceUrl = url });
        return relative;
    }

    /// <summary>A trimmed absolute http(s) URL, or null when none was given. Anything else is refused
    /// rather than silently dropped, so the caller learns its value went nowhere.</summary>
    private static string? NormalizeUrl(string? sourceUrl)
    {
        var url = sourceUrl?.Trim();
        if (string.IsNullOrEmpty(url))
            return null;
        if (url.Length > MaxUrlChars
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException(
                $"source_url must be an absolute http(s) URL of at most {MaxUrlChars} characters; omit it if there is none.");
        return url;
    }

    /// <summary>
    /// Splits a leading YAML frontmatter block (<c>---</c> … <c>---</c>/<c>...</c>) off the markdown.
    /// Returns its inner lines (null when there is none — including an unterminated <c>---</c>, which is
    /// then just body text) and the remaining body.
    /// </summary>
    private static (List<string>? Frontmatter, string Body) SplitFrontmatter(string text)
    {
        var lines = text.Split('\n');
        if (lines.Length < 2 || lines[0].TrimEnd() != "---")
            return (null, text);

        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            if (line is "---" or "...")
                return (lines[1..i].ToList(), string.Join('\n', lines[(i + 1)..]));
        }
        return (null, text);
    }

    /// <summary>
    /// Our frontmatter block: the keys this writer owns first, then the caller's own frontmatter lines
    /// (if their markdown had any) minus any of those keys — one block, never two, and provenance can't be
    /// overridden by the content.
    /// </summary>
    private static string BuildFrontmatter(string title, DateTimeOffset now, string? url, List<string>? callerLines)
    {
        var sb = new StringBuilder("---\n");
        if (title.Length > 0)
            sb.Append("title: ").Append(YamlQuote(title)).Append('\n');
        sb.Append("source: ").Append(Source).Append('\n');
        sb.Append("created: ").Append(now.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture)).Append('\n');
        if (url is not null)
            sb.Append("source_url: ").Append(YamlQuote(url)).Append('\n');
        foreach (var line in WithoutOwnKeys(callerLines ?? []))
            sb.Append(line).Append('\n');
        sb.Append("---\n");
        return sb.ToString();
    }

    /// <summary>
    /// Drops every top-level entry whose key is one we write, together with its continuation lines
    /// (indented lines, a column-0 <c>- item</c> sequence, blank lines) up to the next top-level line.
    /// </summary>
    private static IEnumerable<string> WithoutOwnKeys(List<string> lines)
    {
        var skipping = false;
        foreach (var line in lines)
        {
            var match = TopLevelKey().Match(line);
            if (match.Success)
                skipping = OwnKeys.Contains(match.Groups["key"].Value.Trim(), StringComparer.OrdinalIgnoreCase);
            else if (skipping && (line.Length == 0 || char.IsWhiteSpace(line[0]) || line[0] == '-'))
                continue;
            else
                skipping = false;

            if (!skipping)
                yield return line;
        }
    }

    /// <summary>A column-0 mapping key (optionally quoted) followed by a colon.</summary>
    [GeneratedRegex("""^["']?(?<key>[^\s"':#\-][^"':]*?)["']?\s*:(?:\s|$)""")]
    private static partial Regex TopLevelKey();

    /// <summary>
    /// A YAML double-quoted scalar. Quoting everything untrusted (rather than deciding when plain is
    /// safe) means no value can start a new key, a comment, an anchor or a document marker; inside the
    /// quotes only <c>\</c>, <c>"</c> and non-printables need escaping.
    /// </summary>
    private static string YamlQuote(string value)
    {
        var sb = new StringBuilder("\"");
        foreach (var rune in value.EnumerateRunes()) // an unpaired surrogate arrives as U+FFFD
        {
            switch (rune.Value)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (Rune.IsControl(rune) || rune.Value is 0x85 or 0x2028 or 0x2029 or 0xFEFF)
                        sb.Append($"\\u{rune.Value:X4}");
                    else
                        sb.Append(rune.ToString());
                    break;
            }
        }
        return sb.Append('"').ToString();
    }

    /// <summary>
    /// A file name (without extension) derived from the title, or null when nothing usable is left:
    /// characters that are illegal in file names or break Obsidian links become spaces, whitespace runs
    /// collapse, leading dots go (a dot-file is hidden from the vault tools), trailing dots/spaces go,
    /// a stray <c>.md</c> is dropped, and the rest is cut to length on a grapheme boundary.
    /// </summary>
    private static string? FileNameFrom(string title)
    {
        var sb = new StringBuilder();
        foreach (var rune in title.Normalize(NormalizationForm.FormC).EnumerateRunes())
            sb.Append(Rune.IsControl(rune) || IllegalNameChars.Contains(rune) ? " " : rune.ToString());

        var name = Whitespace().Replace(sb.ToString(), " ").Trim();
        if (name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            name = name[..^3];
        name = name.TrimStart('.', ' ').TrimEnd('.', ' ');

        var cut = new StringBuilder();
        var bytes = 0;
        var elements = StringInfo.GetTextElementEnumerator(name);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            var elementBytes = Encoding.UTF8.GetByteCount(element);
            if (cut.Length + element.Length > MaxFileNameChars || bytes + elementBytes > MaxFileNameBytes)
                break;
            cut.Append(element);
            bytes += elementBytes;
        }

        name = cut.ToString().TrimEnd('.', ' ');
        return name.Length > 0 ? name : null;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    /// <summary>
    /// Creates <c>{basePath}.md</c>, else <c>{basePath}-2.md</c>, <c>-3</c>, … — each attempt an atomic
    /// create-if-absent, so neither an existing note nor a concurrent call's note is ever overwritten.
    /// After <see cref="MaxSuffixAttempts"/> taken names it falls back to a random suffix.
    /// </summary>
    private string CreateUnique(string basePath, string content)
    {
        var relative = $"{basePath}.md";
        if (vault.TryCreateNote(relative, content))
            return relative;
        for (var n = 2; n <= MaxSuffixAttempts; n++)
        {
            relative = $"{basePath}-{n}.md";
            if (vault.TryCreateNote(relative, content))
                return relative;
        }
        relative = $"{basePath}-{Guid.NewGuid():N}.md";
        if (vault.TryCreateNote(relative, content))
            return relative;
        throw new IOException($"Could not find a free file name for '{basePath}.md' in the vault.");
    }
}
