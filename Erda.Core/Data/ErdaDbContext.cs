using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Erda.Core.Data;

/// <summary>
/// The single SQLite database for all of Erda's runtime/machine state: prompt versions, reminders
/// (definitions + run-state), error-watch state, the activity feed, and config overrides. Replaces
/// the old markdown reminder note + JSON sidecars. Consumers are singletons / background services,
/// so they take an <see cref="IDbContextFactory{TContext}"/> and create a short-lived context per
/// operation rather than sharing one instance.
/// </summary>
public sealed class ErdaDbContext(DbContextOptions<ErdaDbContext> options) : DbContext(options)
{
    public DbSet<PromptVersion> PromptVersions => Set<PromptVersion>();
    public DbSet<ReminderRow> Reminders => Set<ReminderRow>();
    public DbSet<ErrorWatchRow> ErrorWatchState => Set<ErrorWatchRow>();
    public DbSet<ActivityEntry> Activity => Set<ActivityEntry>();
    public DbSet<VoiceMemoRow> VoiceMemos => Set<VoiceMemoRow>();
    public DbSet<MailRow> Mail => Set<MailRow>();
    public DbSet<MailDraftRow> MailDrafts => Set<MailDraftRow>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<PromptVersion>(e =>
        {
            e.HasKey(p => p.Id);
            // SQL default backfills any pre-existing rows to the system prompt when the Kind column
            // is added, so an already-saved system prompt is not orphaned (and re-seeded) on upgrade.
            e.Property(p => p.Kind).HasDefaultValue(PromptKind.System);
            e.HasIndex(p => new { p.Kind, p.IsActive }); // active-per-kind lookup
        });
        b.Entity<ReminderRow>().HasKey(r => r.Id);
        b.Entity<ErrorWatchRow>().HasKey(e => e.Id);
        b.Entity<ActivityEntry>(e =>
        {
            e.HasKey(a => a.Id);
            e.HasIndex(a => a.Id); // newest-first paging
        });
        b.Entity<VoiceMemoRow>(e =>
        {
            e.HasKey(v => v.Id);
            e.HasIndex(v => v.Id); // newest-first listing
            // Both enums persist as lowercase-kebab TEXT: the column stays human-readable in SQLite and
            // the values written before these were enums ("pending"/"filed"/…) keep round-tripping.
            e.Property(v => v.Source).HasConversion(
                v => v.ToWire(), s => VoiceMemoWire.ParseSource(s));
            e.Property(v => v.Status).HasConversion(
                v => v.ToWire(), s => VoiceMemoWire.ParseStatus(s));
        });
        b.Entity<MailRow>(e =>
        {
            e.HasKey(m => m.Id);
            e.Property(m => m.Direction).HasConversion(v => v.ToWire(), s => MailWire.ParseDirection(s));
            e.Property(m => m.Status).HasConversion(v => v.ToWire(), s => MailWire.ParseStatus(s));
            e.Property(m => m.Trust).HasConversion(v => v.ToWire(), s => MailWire.ParseTrust(s));
            // Nullable: EF applies the converter to non-null values only.
            e.Property(m => m.SkipReason).HasConversion(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<MailSkipReason, string>(
                v => v.ToWire(), s => MailWire.ParseSkipReason(s)));
            // Dedup on the raw bytes, enforced by the DB so two concurrent deliveries of the same mail
            // store it once. Outbound rows have no hash; SQLite's unique index allows many NULLs.
            e.HasIndex(m => m.Sha256).IsUnique();
            // The sender-retry key (see MailRetryKey), unique for the same reason. Its 7-day window is kept by
            // clearing an aged-out key before the insert, so the index itself still decides every race.
            e.HasIndex(m => m.RetryKey).IsUnique();
            // Claim-next scans pending inbound rows oldest first; the rolling send cap counts by direction+time.
            e.HasIndex(m => new { m.Direction, m.Status, m.Id });
            e.HasIndex(m => new { m.Direction, m.CreatedAtUtc });
            UtcDateTimes(e);
        });
        b.Entity<MailDraftRow>(e =>
        {
            e.HasKey(d => d.Id);
            e.Property(d => d.Status).HasConversion(v => v.ToWire(), s => MailDraftWire.ParseStatus(s));
            // A code is unique among pending drafts only: 10,000 codes cannot be unique for all time.
            e.HasIndex(d => d.Code).IsUnique().HasFilter("\"Status\" = 'pending'");
            UtcDateTimes(e);
        });
    }

    /// <summary>
    /// SQLite returns a stored <see cref="DateTime"/> with <see cref="DateTimeKind.Unspecified"/>; every
    /// mail time is UTC, so read them back as such. A DateTime-to-DateTime conversion keeps range
    /// comparisons translatable, which <see cref="DateTimeOffset"/> columns are not on SQLite.
    /// </summary>
    private static void UtcDateTimes<T>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<T> e)
        where T : class
    {
        foreach (var p in e.Metadata.GetProperties())
        {
            if (p.ClrType == typeof(DateTime))
                p.SetValueConverter(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>(
                    v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc)));
            else if (p.ClrType == typeof(DateTime?))
                p.SetValueConverter(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime?, DateTime?>(
                    v => v, v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v));
        }
    }
}

/// <summary>
/// Design-time factory so <c>dotnet ef migrations</c> can construct the context without the full
/// app host. Points at a throwaway local file; never used at runtime (the app supplies real
/// options via <c>AddDbContextFactory</c>).
/// </summary>
public sealed class ErdaDbContextFactory : IDesignTimeDbContextFactory<ErdaDbContext>
{
    public ErdaDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<ErdaDbContext>()
            .UseSqlite("Data Source=erda-design.db")
            .Options;
        return new ErdaDbContext(options);
    }
}
