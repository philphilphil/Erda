using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erda.Core.Data;

namespace Erda.Core.Mail;

/// <summary>
/// The second dedup key, for a sender's SMTP retry. A retry carries the same message but can come back
/// with different headers added on the way in (Received, ARC, Cloudflare's own Authentication-Results),
/// so the raw-bytes hash misses it and the mail would get a second agent turn. This key is the SHA-256
/// over (Message-ID, normalized From, trust result, SHA-256 of the body bytes after the header block),
/// counted as a duplicate within <see cref="Window"/>, and only when there is a Message-ID.
/// <list type="bullet">
/// <item>Trust is part of it so a forged third-party copy (same Message-ID, From and body, failing DMARC)
/// can never suppress the owner's real mail.</item>
/// <item>The body hash is part of it so a reused Message-ID can never suppress a different mail.</item>
/// </list>
/// The raw-bytes hash stays the primary key; this one only adds duplicates, never removes any.
/// </summary>
public static class MailRetryKey
{
    /// <summary>How long a key suppresses a retry. After that, the same mail is accepted as new.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);

    /// <summary>
    /// The key as lowercase hex, or null when there is no Message-ID. The fields are JSON-encoded as one
    /// array before hashing, so no choice of values can make two different tuples collide by concatenation.
    /// </summary>
    public static string? Compute(string? messageId, string? normalizedFrom, MailTrust trust, byte[] bodyHash)
    {
        if (string.IsNullOrEmpty(messageId))
            return null;
        var tuple = JsonSerializer.Serialize(new[] { messageId, normalizedFrom ?? "", trust.ToWire(), Convert.ToHexStringLower(bodyHash) });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tuple)));
    }

    /// <summary>
    /// The From side of the key: the single plain address lowercased when there is one, else the From
    /// header text as parsed (trimmed), else empty.
    /// </summary>
    public static string NormalizeFrom(string? fromAddress, string? fromHeader) =>
        fromAddress is not null ? fromAddress.ToLowerInvariant() : fromHeader?.Trim() ?? "";

    /// <summary>
    /// SHA-256 of the raw bytes after the header block: everything after the first empty line (<c>CRLF CRLF</c>
    /// or a bare <c>LF LF</c>). A message with no empty line has an empty body.
    /// </summary>
    public static async Task<byte[]> BodyHashAsync(Stream raw, CancellationToken ct = default)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        var inBody = false;
        var state = 0; // 0: mid-line, 1: just after LF, 2: after LF CR
        int read;
        while ((read = await raw.ReadAsync(buffer, ct)) > 0)
        {
            var start = 0;
            if (!inBody)
            {
                for (; start < read; start++)
                {
                    var b = buffer[start];
                    if (b == (byte)'\n')
                    {
                        if (state is 1 or 2) { inBody = true; start++; break; }
                        state = 1;
                    }
                    else
                    {
                        state = b == (byte)'\r' && state == 1 ? 2 : 0;
                    }
                }
            }
            if (inBody && start < read)
                sha.AppendData(buffer, start, read - start);
        }
        return sha.GetHashAndReset();
    }
}
