using System.Security.Cryptography;
using System.Text.Json;
using Erda.Core.Configuration;
using Erda.Core.Data;
using Erda.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Erda.Core.Mail;

/// <summary>The outcome of storing an inbound mail, mapped to an HTTP status by the endpoint.</summary>
public enum MailIngestOutcome
{
    /// <summary>Stored durably (file + row) and queued as pending.</summary>
    Accepted,

    /// <summary>The same raw bytes were already stored; nothing new was written.</summary>
    Duplicate,

    /// <summary>The body was empty.</summary>
    Empty,

    /// <summary>The body exceeded <see cref="MailLimits.MaxIntakeBytes"/>.</summary>
    TooLarge,

    /// <summary>
    /// Not stored, for now: the archive's disk has less than <see cref="MailLimits.MinFreeDiskBytes"/> free.
    /// Answered 503, so the Worker keeps the mail and retries.
    /// </summary>
    LowDisk,

    /// <summary>
    /// Not stored, for now: third-party mail is over <see cref="MailLimits.ThirdPartyDailyBudgetBytes"/> in
    /// the rolling window. Answered 503, so the Worker keeps it and retries. Owner mail is exempt.
    /// </summary>
    OverBudget,
}

/// <summary>Free space on the archive's volume. A seam so the disk floor is testable.</summary>
public interface IMailDiskSpace
{
    /// <summary>Bytes available to this process on the volume holding <paramref name="directory"/>, or null if unknown.</summary>
    long? AvailableBytes(string directory);
}

/// <summary><see cref="IMailDiskSpace"/> from <see cref="DriveInfo"/> (on Linux, <c>statvfs</c> of the path itself).</summary>
public sealed class DriveMailDiskSpace : IMailDiskSpace
{
    public long? AvailableBytes(string directory)
    {
        try
        {
            return new DriveInfo(Path.GetFullPath(directory)).AvailableFreeSpace;
        }
        catch (Exception)
        {
            return null;
        }
    }
}

/// <param name="Outcome">What happened.</param>
/// <param name="Id">The stored row: the new one for <see cref="MailIngestOutcome.Accepted"/>, the existing one
/// for <see cref="MailIngestOutcome.Duplicate"/>, else null.</param>
public sealed record MailIngestResult(MailIngestOutcome Outcome, long? Id);

/// <summary>An attachment read back from a stored mail's raw file. The caller disposes <see cref="Content"/>.
/// <see cref="FileName"/> is sender-controlled: sanitise it before using it as a download name.</summary>
public sealed record MailAttachmentContent(Stream Content, string FileName, string ContentType);

/// <summary>
/// The mail archive and work queue. Inbound raw messages are kept byte-for-byte as <c>.eml</c> files in
/// <c>mail-archive/</c> beside the SQLite DB (like <c>voice-archive/</c>; file names are generated, never
/// taken from the mail), with a <see cref="MailRow"/> per mail holding the parsed fields and the owner-check
/// result. The rows are also the processor's durable queue: pending rows survive a restart, a row is
/// claimed (<c>processing</c>) before any agent turn, and a row left <c>processing</c> by a dead process is
/// failed rather than re-run, because the turn may already have had side effects.
/// </summary>
public interface IMailStore
{
    /// <summary>
    /// Read <paramref name="raw"/> (at most <see cref="MailLimits.MaxIntakeBytes"/>; a longer stream is
    /// refused even without a declared length), store it and its row, and return only once both are durable.
    /// Deduplicated on the SHA-256 of the bytes, including between concurrent calls. A message that cannot
    /// be parsed is still stored, as third-party; one with more than <see cref="MailLimits.MaxMimeParts"/>
    /// parts is stored with its headers parsed only. Refused for now (<see cref="MailIngestOutcome.LowDisk"/>,
    /// <see cref="MailIngestOutcome.OverBudget"/>) when the disk or the third-party budget runs short.
    /// <paramref name="envelopeFrom"/> empty or missing means a bounce.
    /// </summary>
    Task<MailIngestResult> StoreInboundAsync(Stream raw, long? declaredLength, string? envelopeFrom, string? envelopeTo, CancellationToken ct = default);

    /// <summary>
    /// Atomically move the oldest pending inbound row to <c>processing</c> and return it, or null when none
    /// is pending. Safe against concurrent claimers: each row is claimed once.
    /// </summary>
    Task<MailRow?> ClaimNextAsync(CancellationToken ct = default);

    /// <summary>
    /// Finish a claimed row as <see cref="MailStatus.Done"/> or <see cref="MailStatus.Skipped"/>, optionally
    /// recording the third-party summary. False when the row is not <c>processing</c> (not claimed, or swept).
    /// </summary>
    Task<bool> CompleteAsync(long id, MailStatus outcome, string? summary = null, CancellationToken ct = default);

    /// <summary>Mark a pending or processing inbound row failed with a short reason (never mail content). False if it was neither.</summary>
    Task<bool> FailAsync(long id, string error, CancellationToken ct = default);

    /// <summary>
    /// Startup sweep: every inbound row still <c>processing</c> belongs to a process that died mid-turn. Mark
    /// them failed (never re-run them: the turn may already have acted) and return their ids, so the caller
    /// can tell the owner. Call once at startup, before the first <see cref="ClaimNextAsync"/>.
    /// </summary>
    Task<IReadOnlyList<long>> SweepInterruptedAsync(CancellationToken ct = default);

    /// <summary>One row, or null.</summary>
    Task<MailRow?> GetAsync(long id, CancellationToken ct = default);

    /// <summary>Open a stored mail's raw <c>.eml</c>, or null if the row or file is gone.</summary>
    Task<Stream?> OpenRawAsync(long id, CancellationToken ct = default);

    /// <summary>Extract attachment <paramref name="index"/> (see <see cref="MailAttachmentInfo.Index"/>) from the raw file,
    /// or null; always null for a mail too complex to parse whole.</summary>
    Task<MailAttachmentContent?> OpenAttachmentAsync(long id, int index, CancellationToken ct = default);

    /// <summary>
    /// Startup: delete <c>.incoming_*.tmp</c> files a previous process left in the archive when it died
    /// mid-intake (a kill skips the cleanup). Only files last written before this process started, so an
    /// intake running right now is never touched. Returns how many were deleted.
    /// </summary>
    int DeleteStaleTempFiles();
}

/// <inheritdoc />
public sealed class MailStore(
    IDbContextFactory<ErdaDbContext> dbFactory,
    IOptions<ErdaOptions> erdaOptions,
    IOptions<MailOptions> mailOptions,
    IClock clock,
    ILogger<MailStore> logger,
    IMailDiskSpace? diskSpace = null) : IMailStore
{
    private readonly IMailDiskSpace _disk = diskSpace ?? new DriveMailDiskSpace();

    /// <summary>See <see cref="MailLimits.MinFreeDiskBytes"/>; lowered by tests.</summary>
    public long MinFreeDiskBytes { get; init; } = MailLimits.MinFreeDiskBytes;

    /// <summary>See <see cref="MailLimits.ThirdPartyDailyBudgetBytes"/>; lowered by tests.</summary>
    public long ThirdPartyBudgetBytes { get; init; } = MailLimits.ThirdPartyDailyBudgetBytes;

    /// <summary>Temp files last written before this are a dead process's (see <see cref="DeleteStaleTempFiles"/>).</summary>
    public DateTime StaleTempBeforeUtc { get; init; } = ProcessStartUtc();

    /// <summary>The reason stored on rows the startup sweep fails.</summary>
    public const string InterruptedError = "interrupted: Erda restarted while this mail was being handled";

    private const int MaxErrorChars = 500;
    private const int MaxEnvelopeChars = 998;

    /// <summary>Beside the SQLite DB (the durable volume), like <c>voice-archive/</c>.</summary>
    public string ArchiveDir
    {
        get
        {
            var dbDir = Path.GetDirectoryName(erdaOptions.Value.DbPath);
            return Path.Combine(string.IsNullOrEmpty(dbDir) ? "." : dbDir, "mail-archive");
        }
    }

    /// <inheritdoc />
    public async Task<MailIngestResult> StoreInboundAsync(
        Stream raw, long? declaredLength, string? envelopeFrom, string? envelopeTo, CancellationToken ct = default)
    {
        if (declaredLength > MailLimits.MaxIntakeBytes)
            return new MailIngestResult(MailIngestOutcome.TooLarge, null);

        var dir = ArchiveDir;
        Directory.CreateDirectory(dir);

        // The archive shares its volume with the DB: never write a mail that could fill it. Checked before
        // a byte is written; unknown free space does not block intake.
        if (_disk.AvailableBytes(dir) is { } free && free < MinFreeDiskBytes)
        {
            logger.LogWarning("Inbound mail refused for now: {Free} bytes free, below the {Floor}-byte floor.", free, MinFreeDiskBytes);
            return new MailIngestResult(MailIngestOutcome.LowDisk, null);
        }

        var tempPath = Path.Combine(dir, $".incoming_{Guid.NewGuid():N}.tmp");
        string? finalPath = null;

        try
        {
            // 1. Bounded copy to a temp file, hashing as we go. The cap is enforced on the bytes read, so a
            //    body without Content-Length (or one that lies) cannot exceed it.
            long total;
            byte[] hash;
            await using (var file = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[81920];
                total = 0;
                int read;
                while ((read = await raw.ReadAsync(buffer, ct)) > 0)
                {
                    total += read;
                    if (total > MailLimits.MaxIntakeBytes)
                        return new MailIngestResult(MailIngestOutcome.TooLarge, null);
                    sha.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                }
                if (total == 0)
                    return new MailIngestResult(MailIngestOutcome.Empty, null);

                await file.FlushAsync(ct);
                file.Flush(flushToDisk: true); // durable before we answer 202
                hash = sha.GetHashAndReset();
            }
            var sha256 = Convert.ToHexStringLower(hash);

            // 2. Cheap duplicate check, before any parsing. The insert below decides it for good.
            var existing = await FindByHashAsync(sha256, ct);
            if (existing is not null)
                return new MailIngestResult(MailIngestOutcome.Duplicate, existing);

            // 3. Parse and run the owner check. Never fatal: an unparseable mail is still stored, as third-party.
            var row = new MailRow
            {
                Direction = MailDirection.Inbound,
                Status = MailStatus.Pending,
                Trust = MailTrust.ThirdParty,
                EnvelopeFrom = CleanEnvelope(envelopeFrom),
                EnvelopeTo = CleanEnvelope(envelopeTo),
                CreatedAtUtc = clock.UtcNow.UtcDateTime,
                RawBytes = total,
                Sha256 = sha256,
            };
            var reason = await ParseIntoAsync(row, tempPath, ct);
            // A bounce (empty envelope sender) is automated whatever its headers say.
            if (row.EnvelopeFrom.Length == 0)
                row.Automated = true;

            // 4. Move into place under a generated name, then commit the row.
            var storedName = $"{clock.UtcNow.UtcDateTime:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.eml";
            finalPath = Path.Combine(dir, storedName);
            File.Move(tempPath, finalPath);
            row.RawFileName = storedName;

            var insert = await InsertAsync(row, ct);
            if (insert.Outcome != MailIngestOutcome.Accepted)
                return insert; // finally drops our file

            logger.LogInformation(
                "Stored inbound mail {Id}: {Bytes} bytes, trust={Trust}, check={Reason}, unverifiedOwner={Unverified}, automated={Automated}, tooComplex={TooComplex}, attachments={Attachments}.",
                row.Id, total, row.Trust.ToWire(), reason, row.UnverifiedOwner, row.Automated, row.TooComplex, row.AttachmentCount);
            finalPath = null; // committed: keep the file
            return insert;
        }
        finally
        {
            TryDelete(tempPath);
            if (finalPath is not null)
                TryDelete(finalPath); // the row was never committed
        }
    }

    /// <summary>
    /// The dedup checks, the third-party budget and the insert, in one <c>BEGIN IMMEDIATE</c> transaction:
    /// concurrent deliveries are serialised here, so the expected race (the same mail twice at once) is a
    /// plain lookup, never a unique-index violation that EF would log as an error. The unique indexes stay as
    /// the backstop.
    /// </summary>
    private async Task<MailIngestResult> InsertAsync(MailRow row, CancellationToken ct)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            var sameBytes = await db.Mail.Where(m => m.Sha256 == row.Sha256).Select(m => (long?)m.Id).FirstOrDefaultAsync(ct);
            if (sameBytes is not null)
                return new MailIngestResult(MailIngestOutcome.Duplicate, sameBytes);

            if (row.RetryKey is not null)
            {
                // A key older than the window no longer counts: release it, so the new row can hold it.
                // Within the window, the earlier mail is the one we keep.
                var cutoff = row.CreatedAtUtc - MailRetryKey.Window;
                await db.Mail
                    .Where(m => m.RetryKey == row.RetryKey && m.CreatedAtUtc <= cutoff)
                    .ExecuteUpdateAsync(set => set.SetProperty(m => m.RetryKey, (string?)null), ct);
                var retryOf = await FindByRetryKeyAsync(db, row.RetryKey, ct);
                if (retryOf is not null)
                {
                    logger.LogInformation("Inbound mail is a sender retry of mail {Id}; not stored again.", retryOf);
                    return new MailIngestResult(MailIngestOutcome.Duplicate, retryOf);
                }
            }

            // A stranger must not be able to fill the disk: third-party mail has a rolling byte budget.
            // Owner mail is exempt (the disk floor still applies to it).
            if (row.Trust != MailTrust.Owner)
            {
                var since = row.CreatedAtUtc - MailLimits.ThirdPartyBudgetWindow;
                var used = await db.Mail
                    .Where(m => m.Direction == MailDirection.Inbound && m.Trust == MailTrust.ThirdParty && m.CreatedAtUtc > since)
                    .SumAsync(m => (long?)m.RawBytes, ct) ?? 0;
                if (used + row.RawBytes > ThirdPartyBudgetBytes)
                {
                    logger.LogWarning("Inbound mail refused for now: third-party mail is over its {Budget}-byte budget ({Used} bytes stored in the window).",
                        ThirdPartyBudgetBytes, used);
                    return new MailIngestResult(MailIngestOutcome.OverBudget, null);
                }
            }

            db.Mail.Add(row);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new MailIngestResult(MailIngestOutcome.Accepted, row.Id);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Not expected (the transaction serialises intake), but if another writer got there first,
            // keep its row and drop ours.
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
            var winner = await FindByHashAsync(row.Sha256!, CancellationToken.None)
                         ?? (row.RetryKey is null ? null : await FindByRetryKeyAsync(db, row.RetryKey, CancellationToken.None));
            return new MailIngestResult(MailIngestOutcome.Duplicate, winner);
        }
    }

    /// <summary>Fills the parsed fields, trust and intake notes on <paramref name="row"/>; returns the
    /// owner-check reason code, for the log line.</summary>
    private async Task<string> ParseIntoAsync(MailRow row, string path, CancellationToken ct)
    {
        MimeMessage message;
        try
        {
            // Count first: a mail with very many parts would cost gigabytes to load whole. Its headers are
            // all the owner check and the stored fields need.
            await using (var counting = File.OpenRead(path))
                row.TooComplex = await MailParser.IsTooComplexAsync(counting, ct);
            await using var stream = File.OpenRead(path);
            message = row.TooComplex
                ? await MailParser.LoadHeadersOnlyAsync(stream, ct)
                : await MailParser.LoadAsync(stream, ct);
            if (row.TooComplex)
                AddNote(row, $"too complex: more than {MailLimits.MaxMimeParts:N0} MIME parts, so only the headers were read");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AddNote(row, $"unparseable: {ex.GetType().Name}");
            return "unparseable";
        }

        // The owner check runs first and on its own, so a failure extracting display fields can never
        // leave a half-evaluated trust value behind.
        string reason;
        try
        {
            var verdict = MailOwnerCheck.Evaluate(message, mailOptions.Value.OwnerAddress);
            row.Trust = verdict.IsOwner ? MailTrust.Owner : MailTrust.ThirdParty;
            row.UnverifiedOwner = verdict.UnverifiedOwner;
            reason = verdict.Reason;
        }
        catch (Exception ex)
        {
            row.Trust = MailTrust.ThirdParty;
            AddNote(row, $"owner check failed: {ex.GetType().Name}");
            reason = "check-error";
        }

        try
        {
            var parsed = MailParser.Extract(message);
            row.FromHeader = parsed.FromHeader;
            row.FromAddress = parsed.FromAddress;
            row.ReplyTo = parsed.ReplyTo;
            row.To = parsed.To;
            row.Subject = parsed.Subject;
            row.TextBody = row.TooComplex ? null : parsed.TextBody;
            row.MessageId = parsed.MessageId;
            row.InReplyTo = parsed.InReplyTo;
            row.References = parsed.References;
            row.DateHeader = parsed.Date;
            row.Automated = parsed.AutomatedHeaders;
            row.AttachmentCount = row.TooComplex ? 0 : parsed.AttachmentCount;
            if (parsed.MessageId is not null)
            {
                await using var raw = File.OpenRead(path);
                row.RetryKey = MailRetryKey.Compute(
                    parsed.MessageId,
                    MailRetryKey.NormalizeFrom(parsed.FromAddress, parsed.FromHeader),
                    row.Trust,
                    await MailRetryKey.BodyHashAsync(raw, ct));
            }
            row.AttachmentsJson = row.TooComplex || parsed.Attachments.Count == 0
                ? null
                : JsonSerializer.Serialize(parsed.Attachments, MailParser.AttachmentJson);
            if (parsed.AttachmentCount > MailLimits.MaxStoredAttachments && !row.TooComplex)
                AddNote(row, $"{parsed.AttachmentCount:N0} attachments; only the first {MailLimits.MaxStoredAttachments} are listed");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Headers we could not read are treated as automated: never answer what we cannot classify.
            row.Automated = true;
            AddNote(row, $"partly unparseable: {ex.GetType().Name}");
        }
        return reason;
    }

    private static void AddNote(MailRow row, string note) =>
        row.Note = Truncate(row.Note is null ? note : $"{row.Note}; {note}");

    /// <inheritdoc />
    public async Task<MailRow?> ClaimNextAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        while (true)
        {
            var candidate = await db.Mail
                .Where(m => m.Direction == MailDirection.Inbound && m.Status == MailStatus.Pending)
                .OrderBy(m => m.Id)
                .Select(m => (long?)m.Id)
                .FirstOrDefaultAsync(ct);
            if (candidate is null)
                return null;

            var now = clock.UtcNow.UtcDateTime;
            var claimed = await db.Mail
                .Where(m => m.Id == candidate && m.Status == MailStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.Status, MailStatus.Processing)
                    .SetProperty(m => m.ProcessingStartedAtUtc, now), ct);
            if (claimed == 1)
                return await db.Mail.AsNoTracking().FirstAsync(m => m.Id == candidate, ct);
            // Someone else claimed it between the read and the update: try the next one.
        }
    }

    /// <inheritdoc />
    public async Task<bool> CompleteAsync(long id, MailStatus outcome, string? summary = null, CancellationToken ct = default)
    {
        if (outcome is not (MailStatus.Done or MailStatus.Skipped))
            throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "A claimed mail completes as Done or Skipped; use FailAsync for failures.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = clock.UtcNow.UtcDateTime;
        return await db.Mail
            .Where(m => m.Id == id && m.Direction == MailDirection.Inbound && m.Status == MailStatus.Processing)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, outcome)
                .SetProperty(m => m.Summary, summary)
                .SetProperty(m => m.CompletedAtUtc, now), ct) == 1;
    }

    /// <inheritdoc />
    public async Task<bool> FailAsync(long id, string error, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = clock.UtcNow.UtcDateTime;
        var reason = Truncate(error);
        return await db.Mail
            .Where(m => m.Id == id && m.Direction == MailDirection.Inbound
                        && (m.Status == MailStatus.Pending || m.Status == MailStatus.Processing))
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, MailStatus.Failed)
                .SetProperty(m => m.Error, reason)
                .SetProperty(m => m.CompletedAtUtc, now), ct) == 1;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<long>> SweepInterruptedAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ids = await db.Mail
            .Where(m => m.Direction == MailDirection.Inbound && m.Status == MailStatus.Processing)
            .OrderBy(m => m.Id)
            .Select(m => m.Id)
            .ToListAsync(ct);
        if (ids.Count == 0)
            return [];

        var now = clock.UtcNow.UtcDateTime;
        await db.Mail
            .Where(m => ids.Contains(m.Id) && m.Status == MailStatus.Processing)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, MailStatus.Failed)
                .SetProperty(m => m.Error, InterruptedError)
                .SetProperty(m => m.CompletedAtUtc, now), ct);

        logger.LogWarning(
            "Marked {Count} inbound mail(s) left processing by a previous process as failed; they are not re-run. Ids: {Ids}.",
            ids.Count, string.Join(", ", ids));
        return ids;
    }

    /// <inheritdoc />
    public async Task<MailRow?> GetAsync(long id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Mail.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id, ct);
    }

    /// <inheritdoc />
    public async Task<Stream?> OpenRawAsync(long id, CancellationToken ct = default)
    {
        var path = await RawPathAsync(id, ct);
        return path is null ? null : File.OpenRead(path);
    }

    /// <inheritdoc />
    public async Task<MailAttachmentContent?> OpenAttachmentAsync(long id, int index, CancellationToken ct = default)
    {
        var path = await RawPathAsync(id, ct);
        if (path is null || index < 0)
            return null;

        if (index >= MailLimits.MaxStoredAttachments)
            return null;

        try
        {
            // The same guard as intake: never load a mail with very many parts whole.
            await using (var counting = File.OpenRead(path))
                if (await MailParser.IsTooComplexAsync(counting, ct))
                    return null;
            await using var file = File.OpenRead(path);
            var message = await MailParser.LoadAsync(file, ct);
            var entity = MailParser.AttachmentAt(message, index);
            if (entity is null)
                return null;

            var content = new MemoryStream();
            switch (entity)
            {
                case MimePart { Content: not null } part:
                    await part.Content.DecodeToAsync(content, ct);
                    break;
                case MessagePart { Message: not null } attached:
                    await attached.Message.WriteToAsync(content, ct);
                    break;
                default:
                    return null;
            }
            content.Position = 0;
            return new MailAttachmentContent(content, MailParser.AttachmentName(entity, index), entity.ContentType.MimeType);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Could not extract attachment {Index} of mail {Id}: {Error}.", index, id, ex.GetType().Name);
            return null;
        }
    }

    /// <inheritdoc />
    public int DeleteStaleTempFiles()
    {
        var dir = ArchiveDir;
        if (!Directory.Exists(dir))
            return 0;
        var deleted = 0;
        foreach (var path in Directory.EnumerateFiles(dir, ".incoming_*.tmp"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(path) >= StaleTempBeforeUtc)
                    continue; // possibly an intake of this process, still running
                File.Delete(path);
                deleted++;
            }
            catch (Exception)
            {
                // best effort; the next start tries again
            }
        }
        if (deleted > 0)
            logger.LogInformation("Deleted {Count} temp file(s) left in the mail archive by a previous process.", deleted);
        return deleted;
    }

    private static DateTime ProcessStartUtc()
    {
        try
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            return self.StartTime.ToUniversalTime();
        }
        catch (Exception)
        {
            return DateTime.MinValue; // unknown: delete nothing
        }
    }

    private async Task<string?> RawPathAsync(long id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var name = await db.Mail.Where(m => m.Id == id).Select(m => m.RawFileName).FirstOrDefaultAsync(ct);
        if (string.IsNullOrEmpty(name))
            return null;
        // Names are generated by us, but never let a row point outside the archive.
        if (name != Path.GetFileName(name))
            return null;
        var path = Path.Combine(ArchiveDir, name);
        return File.Exists(path) ? path : null;
    }

    private async Task<long?> FindByHashAsync(string sha256, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Mail.Where(m => m.Sha256 == sha256).Select(m => (long?)m.Id).FirstOrDefaultAsync(ct);
    }

    private static Task<long?> FindByRetryKeyAsync(ErdaDbContext db, string retryKey, CancellationToken ct) =>
        db.Mail.Where(m => m.RetryKey == retryKey).Select(m => (long?)m.Id).FirstOrDefaultAsync(ct);

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is SqliteException { SqliteErrorCode: 19, SqliteExtendedErrorCode: 2067 };

    /// <summary>Envelope values are untrusted header text: trim, strip <c>&lt;&gt;</c> around a bare address
    /// (so <c>&lt;&gt;</c> reads as the empty bounce sender), drop control characters, and bound the length.</summary>
    private static string CleanEnvelope(string? value)
    {
        var v = new string((value ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (v.StartsWith('<') && v.EndsWith('>'))
            v = v[1..^1].Trim();
        return v.Length > MaxEnvelopeChars ? v[..MaxEnvelopeChars] : v;
    }

    private static string Truncate(string value) => value.Length > MaxErrorChars ? value[..MaxErrorChars] : value;

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // best effort: an orphaned temp or archive file is harmless
        }
    }
}
