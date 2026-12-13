using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Sievra.Infrastructure.Persistence;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    private static readonly ValueConverter<DateTime, string> UtcDateTimeConverter = new(
        v => NormalizeToUtc(v).ToString("O", CultureInfo.InvariantCulture),
        v => ParseUtc(v));

    private static readonly ValueConverter<DateTime?, string?> NullableUtcDateTimeConverter = new(
        v => v.HasValue ? NormalizeToUtc(v.Value).ToString("O", CultureInfo.InvariantCulture) : null,
        v => string.IsNullOrWhiteSpace(v) ? null : ParseUtc(v));

    public DbSet<StorageRemote> StorageRemotes => Set<StorageRemote>();
    public DbSet<SyncPair> SyncPairs => Set<SyncPair>();
    public DbSet<IgnoreRule> IgnoreRules => Set<IgnoreRule>();
    public DbSet<SyncLog> SyncLogs => Set<SyncLog>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<StorageRemote>(entity =>
        {
            entity.ToTable("StorageRemotes");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();

            entity.Property(e => e.DisplayName).IsRequired();
            entity.Property(e => e.RcloneRemoteName).IsRequired();
            entity.Property(e => e.ProviderType).IsRequired();
            entity.Property(e => e.SupportsQuota).HasDefaultValue(true);
            entity.Property(e => e.IsEncrypted).HasDefaultValue(false);
            entity.Property(e => e.Status).IsRequired().HasDefaultValue("Connected");
            entity.Property(e => e.LastCheckedUtc).HasConversion(NullableUtcDateTimeConverter);
            entity.Property(e => e.CreatedUtc).IsRequired().HasConversion(UtcDateTimeConverter);

            entity.HasIndex(e => e.RcloneRemoteName)
                .IsUnique()
                .HasDatabaseName("IX_StorageRemotes_RcloneRemoteName");
        });

        modelBuilder.Entity<SyncPair>(entity =>
        {
            entity.ToTable("SyncPairs");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();

            entity.Property(e => e.Name).IsRequired();
            entity.Property(e => e.LocalPath)
                .IsRequired()
                .UseCollation("NOCASE");
            entity.Property(e => e.RemoteSubPath).IsRequired().HasDefaultValue(string.Empty);
            entity.Property(e => e.Direction).IsRequired().HasDefaultValue("bisync");
            entity.Property(e => e.ConflictPolicy).IsRequired().HasDefaultValue("none");
            entity.Property(e => e.InitialResyncMode).IsRequired().HasDefaultValue("newer");
            entity.Property(e => e.AutoWatchIgnoreFiles).HasDefaultValue(true);
            entity.Property(e => e.EnabledIgnoreTypesJson).IsRequired();
            entity.Property(e => e.SyncIntervalMinutes).HasDefaultValue(15);
            entity.Property(e => e.IsEnabled).HasDefaultValue(true);
            entity.Property(e => e.IsPaused).HasDefaultValue(false);
            entity.Property(e => e.RequiresResync).HasDefaultValue(true);
            entity.Property(e => e.LastStatus).IsRequired().HasDefaultValue("Pending");
            entity.Property(e => e.LastSyncedUtc).HasConversion(NullableUtcDateTimeConverter);
            entity.Property(e => e.CreatedUtc).IsRequired().HasConversion(UtcDateTimeConverter);

            entity.HasIndex(e => e.LocalPath)
                .IsUnique()
                .HasDatabaseName("IX_SyncPairs_LocalPath");

            entity.HasIndex(e => e.StorageRemoteId)
                .HasDatabaseName("IX_SyncPairs_StorageRemoteId");

            entity.HasOne(e => e.StorageRemote)
                .WithMany(r => r.SyncPairs)
                .HasForeignKey(e => e.StorageRemoteId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<IgnoreRule>(entity =>
        {
            entity.ToTable("IgnoreRules");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();

            entity.Property(e => e.Pattern).IsRequired();
            entity.Property(e => e.Source).IsRequired().HasDefaultValue("Manual");
            entity.Property(e => e.IsActive).HasDefaultValue(true);

            entity.HasIndex(e => e.SyncPairId)
                .HasDatabaseName("IX_IgnoreRules_SyncPairId");

            entity.HasOne(e => e.SyncPair)
                .WithMany(p => p.IgnoreRules)
                .HasForeignKey(e => e.SyncPairId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SyncLog>(entity =>
        {
            entity.ToTable("SyncLogs");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();

            entity.Property(e => e.Direction).IsRequired();
            entity.Property(e => e.IsResync).HasDefaultValue(false);
            entity.Property(e => e.StartedUtc).IsRequired().HasConversion(UtcDateTimeConverter);
            entity.Property(e => e.FinishedUtc).HasConversion(NullableUtcDateTimeConverter);
            entity.Property(e => e.Status).IsRequired();
            entity.Property(e => e.FilesTransferred).HasDefaultValue(0);
            entity.Property(e => e.BytesTransferred).HasDefaultValue(0L);

            entity.HasIndex(e => new { e.SyncPairId, e.StartedUtc })
                .IsDescending(false, true)
                .HasDatabaseName("IX_SyncLogs_SyncPairId_StartedUtc");

            entity.HasOne(e => e.SyncPair)
                .WithMany(p => p.Logs)
                .HasForeignKey(e => e.SyncPairId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AppSetting>(entity =>
        {
            entity.ToTable("AppSettings");
            entity.HasKey(e => e.Key);
            entity.Property(e => e.Key).ValueGeneratedNever().IsRequired();
            entity.Property(e => e.Value).IsRequired();
            entity.Property(e => e.UpdatedUtc).IsRequired().HasConversion(UtcDateTimeConverter);
        });
    }

    private static DateTime NormalizeToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    private static DateTime ParseUtc(string value)
    {
        var parsed = DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        return NormalizeToUtc(parsed);
    }
}
