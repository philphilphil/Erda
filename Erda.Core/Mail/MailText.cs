using System.Globalization;
using System.Text;
using System.Text.Json;
using Erda.Core.Data;

namespace Erda.Core.Mail;

/// <summary>
/// Turning stored mail into text for the owner (WhatsApp), the model (agent turns, tool results) and outgoing
/// replies. Every header-derived value is sender-controlled, so everything here is bounded, and anything that
/// could hide or reorder text is made visible with <see cref="MailDraftMessage.Visible"/>.
/// </summary>
public static class MailText
{
    /// <summary>Opening and closing marks around an untrusted one-line value (a third party's sender or subject).</summary>
    public const string UntrustedOpen = "⟦";

    /// <inheritdoc cref="UntrustedOpen"/>
    public const string UntrustedClose = "⟧";

    /// <summary>
    /// One line of display text: hiding characters made visible, line breaks and tabs folded to spaces,
    /// capped at <paramref name="max"/> characters with an ellipsis. Null or blank gives "".
    /// </summary>
    public static string OneLine(string? value, int max)
    {
        var visible = MailDraftMessage.Visible(value);
        var sb = new StringBuilder(Math.Min(visible.Length, max + 1));
        var lastSpace = false;
        foreach (var c in visible)
        {
            var space = c is '\n' or '\t' || char.IsWhiteSpace(c);
            if (space)
            {
                if (!lastSpace) sb.Append(' ');
                lastSpace = true;
                continue;
            }
            lastSpace = false;
            sb.Append(c);
        }
        return Cap(sb.ToString().Trim(), max);
    }

    /// <summary>
    /// An untrusted one-line value, wrapped in <see cref="UntrustedOpen"/>…<see cref="UntrustedClose"/> so a
    /// reader can always tell where the sender's text starts and ends. The marks themselves are replaced inside
    /// the value, so it cannot close its own wrapper. Empty values read as <c>⟦(none)⟧</c>.
    /// </summary>
    public static string Untrusted(string? value, int max)
    {
        var line = OneLine(value, max).Replace(UntrustedOpen, "[").Replace(UntrustedClose, "]");
        return UntrustedOpen + (line.Length == 0 ? "(none)" : line) + UntrustedClose;
    }

    /// <summary>Multi-line text with hiding characters made visible and every line prefixed with
    /// <see cref="MailDraftMessage.BodyMarker"/>, capped at <paramref name="max"/> characters first.</summary>
    public static string Fenced(string? text, int max)
    {
        var lines = MailDraftMessage.Visible(Cap((text ?? "").Trim(), max)).Split('\n');
        return string.Join('\n', lines.Select(l => MailDraftMessage.BodyMarker + l));
    }

    /// <summary>Cut <paramref name="text"/> to at most <paramref name="max"/> characters, ending in an ellipsis when cut.
    /// Never splits a surrogate pair.</summary>
    public static string Cap(string text, int max)
    {
        if (text.Length <= max)
            return text;
        var cut = Math.Max(0, max - 1);
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
            cut--;
        return string.Concat(text.AsSpan(0, cut), "…");
    }

    /// <summary>
    /// The subject of a reply: the original's subject with control and invisible format characters removed,
    /// whitespace folded, and <c>Re: </c> added unless it already starts with <c>Re:</c>. Capped so it always
    /// passes <see cref="MailOutbox"/>'s subject checks; a blank original gives <c>Re: your mail</c>.
    /// </summary>
    public static string ReplySubject(string? subject)
    {
        var text = subject ?? "";
        var sb = new StringBuilder();
        var lastSpace = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                if (!lastSpace && sb.Length > 0) sb.Append(' ');
                lastSpace = true;
                continue;
            }
            if (char.IsSurrogate(c))
            {
                // Keep a well-formed pair unless it is an invisible format character (tag characters); drop a lone half.
                if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    if (CharUnicodeInfo.GetUnicodeCategory(text, i) != UnicodeCategory.Format)
                        sb.Append(c).Append(text[i + 1]);
                    lastSpace = false;
                    i++;
                }
                continue;
            }
            if (CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                continue;
            lastSpace = false;
            sb.Append(c);
        }
        var clean = sb.ToString().Trim();
        if (clean.Length == 0)
            return "Re: your mail";
        if (!clean.StartsWith("re:", StringComparison.OrdinalIgnoreCase))
            clean = "Re: " + clean;
        return Cap(clean, MailOutbox.MaxSubjectChars);
    }

    /// <summary>The attachments listed at intake, or an empty list (also for unreadable JSON).</summary>
    public static IReadOnlyList<MailAttachmentInfo> Attachments(MailRow row)
    {
        if (string.IsNullOrEmpty(row.AttachmentsJson))
            return [];
        try
        {
            return JsonSerializer.Deserialize<List<MailAttachmentInfo>>(row.AttachmentsJson, MailParser.AttachmentJson) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>A readable size: <c>812 B</c>, <c>14 KB</c>, <c>2.3 MB</c>, or <c>size unknown</c>.</summary>
    public static string Size(long bytes) => bytes switch
    {
        < 0 => "size unknown",
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024} KB",
        _ => (bytes / (1024.0 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
    };
}
