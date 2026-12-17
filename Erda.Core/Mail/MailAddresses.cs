namespace Erda.Core.Mail;

/// <summary>
/// Strict, ASCII-only handling of bare mail addresses (<c>local@domain</c>, no display name, no angle
/// brackets). Used for the configured addresses, the owner check and, later, recipient checks.
///
/// ASCII-only on purpose: an address with any non-ASCII character (a Cyrillic <c>а</c>, a long <c>ſ</c>, a
/// zero-width space) is refused outright, so equality is plain ASCII case-insensitive comparison and never
/// depends on how a runtime folds the case of other scripts. An internationalised owner address is not
/// supported.
/// </summary>
public static class MailAddresses
{
    /// <summary>
    /// True when <paramref name="value"/> is a single plain address: printable ASCII, exactly one <c>@</c>,
    /// a non-empty local part and a dotted domain, and none of the characters that would let it carry a
    /// display name, a second address, a header break or a route (whitespace, CR/LF, <c>&lt;&gt;()[]",;:\</c>).
    /// </summary>
    public static bool IsPlain(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 254)
            return false;

        var at = -1;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c <= ' ' || c >= 0x7F)
                return false;
            if (c is '<' or '>' or '(' or ')' or '[' or ']' or '"' or ',' or ';' or ':' or '\\')
                return false;
            if (c == '@')
            {
                if (at >= 0) return false;
                at = i;
            }
        }

        if (at <= 0 || at == value.Length - 1)
            return false;
        var domain = value[(at + 1)..];
        return domain.Contains('.') && !domain.StartsWith('.') && !domain.EndsWith('.') && !domain.Contains("..");
    }

    /// <summary>
    /// Whether two addresses are the same mailbox: both must be <see cref="IsPlain"/> and equal ignoring
    /// ASCII case. Any non-plain value (non-ASCII, quoted, with a display name) is never equal to anything.
    /// </summary>
    public static bool SameAddress(string? a, string? b) =>
        IsPlain(a) && IsPlain(b) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The domain part of a plain address, or null when <paramref name="address"/> is not plain.</summary>
    public static string? DomainOf(string? address) =>
        IsPlain(address) ? address![(address!.IndexOf('@') + 1)..] : null;
}
