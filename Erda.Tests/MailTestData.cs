using System.Text;

namespace Erda.Tests;

/// <summary>Raw RFC 5322 messages for the mailbox tests. Example addresses only.</summary>
public static class MailTestData
{
    public const string Owner = "sam@example.com";
    public const string OwnerDomain = "example.com";
    public const string ErdaAddress = "erda@example.org";

    /// <summary>Cloudflare's own header, as Email Routing prepends it, with a DMARC pass for the owner's domain.</summary>
    public const string CloudflarePass =
        "Authentication-Results: mx.cloudflare.net;\r\n" +
        "\tdkim=pass header.d=example.com header.s=sel1 header.b=AbCdEf;\r\n" +
        "\tdmarc=pass header.from=example.com policy.dmarc=reject;\r\n" +
        "\tspf=pass (mx.cloudflare.net: domain of sam@example.com designates 192.0.2.1 as permitted sender) smtp.mailfrom=sam@example.com";

    /// <summary>A Cloudflare header with the given dmarc clause (or none at all when null).</summary>
    public static string Cloudflare(string? dmarc, string authServId = "mx.cloudflare.net") =>
        $"Authentication-Results: {authServId};\r\n" +
        "\tdkim=pass header.d=example.com header.s=sel1 header.b=AbCdEf;\r\n" +
        (dmarc is null ? "" : $"\t{dmarc};\r\n") +
        "\tspf=pass smtp.mailfrom=sam@example.com";

    /// <summary>
    /// A simple text mail. <paramref name="headersTop"/> go first (where Cloudflare's own header sits),
    /// <paramref name="from"/> lines are written as given (null for no From header), and
    /// <paramref name="extraHeaders"/> follow the standard ones (where a sender's forgeries sit).
    /// </summary>
    public static string Text(
        string body = "Hello Erda.",
        string[]? headersTop = null,
        string[]? from = null,
        string[]? extraHeaders = null,
        string subject = "Test subject",
        string messageId = "<m1@example.com>")
    {
        var sb = new StringBuilder();
        foreach (var h in headersTop ?? [CloudflarePass]) sb.Append(h).Append("\r\n");
        foreach (var f in from ?? [$"From: Sam <{Owner}>"]) sb.Append(f).Append("\r\n");
        sb.Append($"To: {ErdaAddress}\r\n");
        sb.Append($"Subject: {subject}\r\n");
        sb.Append("Date: Wed, 16 Dec 2026 10:00:00 +0100\r\n");
        sb.Append($"Message-ID: {messageId}\r\n");
        sb.Append("MIME-Version: 1.0\r\n");
        foreach (var h in extraHeaders ?? []) sb.Append(h).Append("\r\n");
        sb.Append("Content-Type: text/plain; charset=utf-8\r\n\r\n");
        sb.Append(body).Append("\r\n");
        return sb.ToString();
    }

    public static byte[] Bytes(string raw) => Encoding.UTF8.GetBytes(raw);

    public static Stream Stream(string raw) => new MemoryStream(Bytes(raw));

    /// <summary>A non-seekable stream of <paramref name="length"/> bytes with no known Length, like a
    /// chunked request body without Content-Length. Counts the bytes handed out.</summary>
    public sealed class UnknownLengthStream(long length, byte fill = (byte)'a') : System.IO.Stream
    {
        private long _remaining = length;
        public long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, _remaining);
            Array.Fill(buffer, fill, offset, n);
            _remaining -= n;
            BytesRead += n;
            return n;
        }
    }

    /// <summary>A stream that fails the test if anything reads it.</summary>
    public sealed class UnreadableStream : System.IO.Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("the body must not be read");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>An <see cref="Erda.Core.Mail.IMailDiskSpace"/> with a settable answer; plenty of space by default.</summary>
public sealed class FakeDiskSpace : Erda.Core.Mail.IMailDiskSpace
{
    public long? Available { get; set; } = 1L << 40;
    public long? AvailableBytes(string directory) => Available;
}
