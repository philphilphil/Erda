using System.Globalization;
using System.Text;

namespace Erda.Server.Api;

/// <summary>
/// Serving stored mail bytes (attachments and raw <c>.eml</c>) to the browser. Both are hostile input from an
/// arbitrary sender, so every download is forced to be a download: <c>Content-Disposition: attachment</c>,
/// <c>application/octet-stream</c> whatever the sender claimed, <c>X-Content-Type-Options: nosniff</c>, and a
/// sandboxing CSP in case anything renders it anyway. An HTML or SVG attachment must never run in the panel's
/// origin. The file name is sender-controlled and is sanitised before it goes into the header.
/// </summary>
public static class MailDownload
{
    /// <summary>Longest sanitised name, in UTF-16 units; the extension is kept when the stem is cut.</summary>
    public const int MaxFileNameChars = 120;

    private const string OctetStream = "application/octet-stream";

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// Stream <paramref name="content"/> as a forced download named <paramref name="fileName"/> (sanitised
    /// here, falling back to <paramref name="fallbackName"/>). The stream is disposed once sent.
    /// </summary>
    public static IResult Send(HttpResponse response, Stream content, string? fileName, string fallbackName)
    {
        var name = SanitizeFileName(fileName, fallbackName);
        var headers = response.Headers;
        headers.ContentDisposition = ContentDisposition(name);
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        headers.CacheControl = "no-store";
        return Results.Stream(content, OctetStream);
    }

    /// <summary>
    /// A safe single-segment file name: path parts, control and invisible formatting characters (bidi
    /// overrides that would disguise an extension), unpaired surrogates and characters illegal on common file
    /// systems are removed or replaced, leading/trailing dots and spaces trimmed, Windows device names
    /// defused, and the length bounded. Empty results become <paramref name="fallback"/>.
    /// </summary>
    public static string SanitizeFileName(string? name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name))
            return fallback;

        // Only the last path segment: "../../etc/passwd" and "C:\x\evil.exe" lose their directories.
        var segment = name.Replace('\\', '/');
        segment = segment[(segment.LastIndexOf('/') + 1)..];

        var sb = new StringBuilder(segment.Length);
        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < segment.Length && char.IsLowSurrogate(segment[i + 1]))
                {
                    sb.Append(c).Append(segment[++i]);
                }
                continue; // unpaired: drop
            }
            if (char.IsLowSurrogate(c))
                continue;

            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                continue;
            if (c is '"' or '*' or ':' or '<' or '>' or '?' or '|' or '/' or '\\')
            {
                sb.Append('_');
                continue;
            }
            sb.Append(char.IsWhiteSpace(c) ? ' ' : c);
        }

        var cleaned = sb.ToString().Trim(' ', '.');
        if (cleaned.Length == 0)
            return fallback;

        var dot = cleaned.IndexOf('.');
        var stem = dot < 0 ? cleaned : cleaned[..dot];
        if (WindowsReservedNames.Contains(stem.TrimEnd(' ')))
            cleaned = "_" + cleaned;

        return Truncate(cleaned);
    }

    /// <summary>
    /// The RFC 6266 header value: <c>attachment; filename="ascii"; filename*=UTF-8''pct-encoded</c>. The quoted
    /// ASCII fallback has every non-ASCII, quote, backslash and percent character replaced, so it can neither
    /// break out of the quoted-string nor be percent-decoded by a lenient client; <c>filename*</c> carries the
    /// exact name as RFC 8187 UTF-8.
    /// </summary>
    public static string ContentDisposition(string sanitizedName)
    {
        var ascii = new StringBuilder(sanitizedName.Length);
        foreach (var c in sanitizedName)
            ascii.Append(c is >= ' ' and <= '~' and not ('"' or '\\' or '%') ? c : '_');

        var encoded = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(sanitizedName))
        {
            var c = (char)b;
            if (IsAttrChar(c))
                encoded.Append(c);
            else
                encoded.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }

        return $"attachment; filename=\"{ascii}\"; filename*=UTF-8''{encoded}";
    }

    /// <summary>RFC 8187 attr-char: ALPHA / DIGIT / "!#$&amp;+-.^_`|~".</summary>
    private static bool IsAttrChar(char c) =>
        c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9'
        || c is '!' or '#' or '$' or '&' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';

    /// <summary>Bound the length, keeping a short extension and never splitting a surrogate pair.</summary>
    private static string Truncate(string name)
    {
        if (name.Length <= MaxFileNameChars)
            return name;

        var dot = name.LastIndexOf('.');
        var ext = dot > 0 && name.Length - dot <= 16 ? name[dot..] : "";
        var keep = MaxFileNameChars - ext.Length;
        if (char.IsHighSurrogate(name[keep - 1]))
            keep--;
        return name[..keep].TrimEnd(' ', '.') + ext;
    }
}
