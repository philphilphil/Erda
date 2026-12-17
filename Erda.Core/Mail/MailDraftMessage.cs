using System.Globalization;
using System.Text;

namespace Erda.Core.Mail;

/// <summary>
/// The two WhatsApp messages that put a draft in front of the owner. The owner approves exactly what they
/// read, so both are built to be unambiguous:
/// <list type="bullet">
/// <item>Every character that could hide or reorder text is shown as a visible <c>⟨U+XXXX⟩</c> token:
/// control characters (except line feed and tab), bidirectional overrides and isolates, zero-width and other
/// invisible format characters, line/paragraph separators, and a lone carriage return.</item>
/// <item>Every body line is prefixed with <see cref="BodyMarker"/>, so the body can never produce an unmarked
/// line that imitates the header (<c>To:</c>, <c>Subject:</c>) or the instructions.</item>
/// <item>The code and the instructions go in a SECOND message, sent after the draft. Body text cannot reach
/// into another message, so nothing in it can pose as the instructions; the recipients are repeated there.</item>
/// </list>
/// </summary>
public static class MailDraftMessage
{
    /// <summary>Prefix on every body line.</summary>
    public const string BodyMarker = "┃ ";

    /// <summary>The first message: header and the full, fenced body. Contains no code.</summary>
    public static string Draft(long draftId, IReadOnlyList<string> recipients, string subject, string body, string? inReplyTo)
    {
        var sb = new StringBuilder();
        sb.Append("✉️ Email draft #").Append(draftId).Append(" — needs your OK before it is sent\n\n");
        sb.Append("To: ").Append(string.Join(", ", recipients.Select(Visible))).Append('\n');
        sb.Append("Subject: ").Append(Visible(subject)).Append('\n');
        if (inReplyTo is not null)
            sb.Append("(a reply in an existing thread)\n");
        var lines = Visible(body.Replace("\r\n", "\n")).Split('\n');
        sb.Append("Body (").Append(lines.Length).Append(lines.Length == 1 ? " line" : " lines").Append(", every line marked ").Append(BodyMarker.Trim()).Append("):\n");
        foreach (var line in lines)
            sb.Append(BodyMarker).Append(line).Append('\n');
        sb.Append("— end of draft #").Append(draftId).Append(" —");
        return sb.ToString();
    }

    /// <summary>The second message: the code, the recipients again, and how to answer.</summary>
    public static string Instructions(long draftId, IReadOnlyList<string> recipients, string code, DateTimeOffset expiresAt) =>
        $"Draft #{draftId} goes to: {string.Join(", ", recipients.Select(Visible))}\n" +
        $"Reply  send {code}  to send it, or  discard {code}  to drop it.\n" +
        $"Expires {expiresAt:yyyy-MM-dd HH:mm} UTC. Nothing is sent without this code.";

    /// <summary>Replaces every hiding or reordering character with a visible <c>⟨U+XXXX⟩</c> token. Line feeds and tabs stay.</summary>
    public static string Visible(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                continue; // CRLF → LF
            var cp = CodePointAt(text, i, out var width);
            if (c is '\n' or '\t' || !IsHiding(text, i))
            {
                sb.Append(text, i, width); // a surrogate pair stays whole
                i += width - 1;
                continue;
            }
            sb.Append("⟨U+").Append(cp.ToString("X4", CultureInfo.InvariantCulture)).Append('⟩');
            i += width - 1;
        }
        return sb.ToString();
    }

    private static bool IsHiding(string text, int i)
    {
        var c = text[i];
        if (char.IsControl(c))
            return true; // C0/C1 controls, including a lone CR
        if (char.IsSurrogate(c))
            return char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])
                ? CharUnicodeInfo.GetUnicodeCategory(text, i) == UnicodeCategory.Format // e.g. tag characters
                : true; // an unpaired surrogate
        return CharUnicodeInfo.GetUnicodeCategory(c) switch
        {
            // Bidi embeddings/overrides/isolates and marks, zero-width (non-)joiners and spaces, word joiner,
            // BOM, soft hyphen, invisible operators: all Cf.
            UnicodeCategory.Format => true,
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator => true,
            _ => false,
        };
    }

    private static int CodePointAt(string text, int i, out int width)
    {
        if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
        {
            width = 2;
            return char.ConvertToUtf32(text[i], text[i + 1]);
        }
        width = 1;
        return text[i];
    }
}
