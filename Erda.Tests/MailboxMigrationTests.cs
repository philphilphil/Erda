using Erda.Core.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Erda.Tests;

/// <summary>
/// The <c>AddMailbox</c> migration on a real migrated DB (the other tests use <c>EnsureCreated</c>): both
/// tables exist, enums round-trip as kebab TEXT, the raw-bytes hash is unique, and a draft code is unique
/// among pending drafts only.
/// </summary>
public class MailboxMigrationTests
{
    private static DbContextOptions<ErdaDbContext> Migrated()
    {
        var path = Path.Combine(Path.GetTempPath(), "erda-mig-" + Guid.NewGuid().ToString("N") + ".db");
        var options = new DbContextOptionsBuilder<ErdaDbContext>().UseSqlite($"Data Source={path}").Options;
        using var db = new ErdaDbContext(options);
        db.Database.Migrate();
        return options;
    }

    private static MailDraftRow Draft(string code, MailDraftStatus status = MailDraftStatus.Pending) => new()
    {
        Code = code, Status = status, Recipients = "alex@example.net", Subject = "s", Body = "b",
        CreatedAtUtc = DateTime.UtcNow, ExpiresAtUtc = DateTime.UtcNow.AddHours(24),
    };

    [Fact]
    public void The_model_has_no_pending_changes_against_the_migrations()
    {
        using var db = new ErdaDbContext(Migrated());
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public void Mail_enums_are_stored_as_kebab_text()
    {
        var options = Migrated();
        using (var db = new ErdaDbContext(options))
        {
            db.Mail.Add(new MailRow
            {
                Direction = MailDirection.Inbound, Status = MailStatus.Processing, Trust = MailTrust.ThirdParty,
                CreatedAtUtc = DateTime.UtcNow, Sha256 = "ab",
            });
            db.SaveChanges();
        }

        using (var db = new ErdaDbContext(options))
        {
            var raw = db.Database.SqlQueryRaw<string>(
                "SELECT Direction || '|' || Status || '|' || Trust AS Value FROM Mail").Single();
            Assert.Equal("inbound|processing|third-party", raw);
        }
    }

    [Fact]
    public void Two_rows_with_the_same_hash_are_refused_but_outbound_rows_without_one_are_fine()
    {
        var options = Migrated();
        using var db = new ErdaDbContext(options);
        db.Mail.Add(new MailRow { Direction = MailDirection.Outbound, Status = MailStatus.Sent, CreatedAtUtc = DateTime.UtcNow });
        db.Mail.Add(new MailRow { Direction = MailDirection.Outbound, Status = MailStatus.Sent, CreatedAtUtc = DateTime.UtcNow });
        db.Mail.Add(new MailRow { Direction = MailDirection.Inbound, CreatedAtUtc = DateTime.UtcNow, Sha256 = "same" });
        db.SaveChanges();

        using var other = new ErdaDbContext(options);
        other.Mail.Add(new MailRow { Direction = MailDirection.Inbound, CreatedAtUtc = DateTime.UtcNow, Sha256 = "same" });
        Assert.Throws<DbUpdateException>(() => other.SaveChanges());
    }

    [Fact]
    public void A_draft_code_is_unique_among_pending_drafts_only()
    {
        var options = Migrated();
        using (var db = new ErdaDbContext(options))
        {
            db.MailDrafts.Add(Draft("4821", MailDraftStatus.Sent));
            db.MailDrafts.Add(Draft("4821", MailDraftStatus.Expired));
            db.MailDrafts.Add(Draft("4821"));
            db.SaveChanges(); // one pending plus any number of finished ones
        }

        using (var db = new ErdaDbContext(options))
        {
            db.MailDrafts.Add(Draft("4821"));
            Assert.Throws<DbUpdateException>(() => db.SaveChanges());
        }
    }

    [Fact]
    public void Mail_times_come_back_as_utc_and_range_queries_translate()
    {
        var options = Migrated();
        var now = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        using (var db = new ErdaDbContext(options))
        {
            db.Mail.Add(new MailRow { Direction = MailDirection.Outbound, Status = MailStatus.Sent, CreatedAtUtc = now.AddHours(-25) });
            db.Mail.Add(new MailRow { Direction = MailDirection.Outbound, Status = MailStatus.Sent, CreatedAtUtc = now.AddHours(-1) });
            db.SaveChanges();
        }

        using (var db = new ErdaDbContext(options))
        {
            var cutoff = now.AddHours(-24);
            Assert.Equal(1, db.Mail.Count(m => m.Direction == MailDirection.Outbound && m.CreatedAtUtc > cutoff));
            Assert.All(db.Mail.ToList(), m => Assert.Equal(DateTimeKind.Utc, m.CreatedAtUtc.Kind));
        }
    }
}
