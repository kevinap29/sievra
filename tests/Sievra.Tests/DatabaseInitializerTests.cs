using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sievra.Infrastructure.Persistence;

namespace Sievra.Tests;

public sealed class DatabaseInitializerTests : IDisposable
{
    private readonly TempTestWorkspace _workspace = new();

    [Fact]
    public async Task TC01_DatabaseInitializer_IsIdempotent_SetsWalAndPragmas_AndEnforcesConstraints()
    {
        // Double initialization must be completely idempotent
        await _workspace.DatabaseInitializer.InitializeAsync();
        await _workspace.DatabaseInitializer.InitializeAsync();

        await using var db = await _workspace.DbContextFactory.CreateDbContextAsync();
        await db.Database.OpenConnectionAsync();
        var conn = db.Database.GetDbConnection();

        Assert.Equal(2L, Convert.ToInt64(await ExecuteScalarAsync(conn, "PRAGMA user_version;")));
        Assert.Equal("wal", Convert.ToString(await ExecuteScalarAsync(conn, "PRAGMA journal_mode;"))?.ToLowerInvariant());
        Assert.Equal(1L, Convert.ToInt64(await ExecuteScalarAsync(conn, "PRAGMA foreign_keys;")));
        Assert.Equal(5000L, Convert.ToInt64(await ExecuteScalarAsync(conn, "PRAGMA busy_timeout;")));

        // Seed remote + pair + rule + log
        var remote = new StorageRemote
        {
            DisplayName = "GDrive Test",
            RcloneRemoteName = "gdrive-test",
            ProviderType = "drive"
        };
        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "Sievra",
            LocalPath = @"D:\Projects\Sievra",
            RemoteSubPath = "Backup/Sievra"
        };
        var rule = new IgnoreRule
        {
            SyncPairId = pair.Id,
            Pattern = "*.tmp",
            Source = "Preset"
        };
        var log = new SyncLog
        {
            SyncPairId = pair.Id,
            Direction = "bisync",
            StartedUtc = DateTime.UtcNow,
            Status = "Success"
        };

        db.StorageRemotes.Add(remote);
        db.SyncPairs.Add(pair);
        db.IgnoreRules.Add(rule);
        db.SyncLogs.Add(log);
        await db.SaveChangesAsync();

        // 1. COLLATE NOCASE uniqueness on SyncPairs.LocalPath
        await using (var dupDb = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            dupDb.SyncPairs.Add(new SyncPair
            {
                StorageRemoteId = remote.Id,
                Name = "SievraLower",
                LocalPath = @"d:\projects\sievra",
                RemoteSubPath = "Backup/Other"
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => dupDb.SaveChangesAsync());
        }

        // 2. FK ON DELETE RESTRICT prevents deleting StorageRemote while SyncPair references it
        await using (var restrictDb = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var r = await restrictDb.StorageRemotes.FirstAsync(x => x.Id == remote.Id);
            restrictDb.StorageRemotes.Remove(r);
            await Assert.ThrowsAsync<DbUpdateException>(() => restrictDb.SaveChangesAsync());
        }

        // 3. FK ON DELETE CASCADE removes IgnoreRules & SyncLogs when SyncPair is deleted
        await using (var cascadeDb = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var p = await cascadeDb.SyncPairs.FirstAsync(x => x.Id == pair.Id);
            cascadeDb.SyncPairs.Remove(p);
            await cascadeDb.SaveChangesAsync();

            Assert.Equal(0, await cascadeDb.IgnoreRules.CountAsync());
            Assert.Equal(0, await cascadeDb.SyncLogs.CountAsync());
        }
    }

    [Fact]
    public async Task DatabaseInitializer_SchemaV2_FreshInit_CreatesAppSettings_AndEnforcesCheckConstraints()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            await db.Database.OpenConnectionAsync();
            var conn = db.Database.GetDbConnection();

            Assert.Equal(2L, Convert.ToInt64(await ExecuteScalarAsync(conn, "PRAGMA user_version;")));
            Assert.Equal(
                1L,
                Convert.ToInt64(await ExecuteScalarAsync(
                    conn,
                    "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'AppSettings';")));

            var expectedUpdatedUtc = new DateTime(2026, 12, 13, 14, 30, 0, DateTimeKind.Utc);
            db.AppSettings.Add(new AppSetting
            {
                Key = "minimize_to_tray",
                Value = "true",
                UpdatedUtc = expectedUpdatedUtc
            });
            await db.SaveChangesAsync();

            // Verify SQLite DEFAULT populates UpdatedUtc when omitted
            await ExecuteNonQueryAsync(
                conn,
                "INSERT INTO AppSettings (Key, Value) VALUES ('start_maximized', 'true');");
        }

        // Read back with AsNoTracking to confirm EF Core UtcDateTimeConverter round-trip
        await using (var readDb = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var minimize = await readDb.AppSettings.AsNoTracking().SingleAsync(x => x.Key == "minimize_to_tray");
            Assert.Equal("true", minimize.Value);
            Assert.Equal(DateTimeKind.Utc, minimize.UpdatedUtc.Kind);
            Assert.Equal(new DateTime(2026, 12, 13, 14, 30, 0, DateTimeKind.Utc), minimize.UpdatedUtc);

            var startMax = await readDb.AppSettings.AsNoTracking().SingleAsync(x => x.Key == "start_maximized");
            Assert.Equal("true", startMax.Value);
            Assert.Equal(DateTimeKind.Utc, startMax.UpdatedUtc.Kind);
        }

        // CHECK constraint rejects empty Key
        await using (var emptyKeyDb = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            emptyKeyDb.AppSettings.Add(new AppSetting
            {
                Key = string.Empty,
                Value = "true"
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => emptyKeyDb.SaveChangesAsync());
        }

        // CHECK constraint rejects whitespace-only Key (SQLite trim() strips ASCII spaces)
        await using (var whitespaceKeyDb = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            whitespaceKeyDb.AppSettings.Add(new AppSetting
            {
                Key = "   ",
                Value = "true"
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => whitespaceKeyDb.SaveChangesAsync());
        }

        // CHECK constraint rejects whitespace-only UpdatedUtc
        await using (var blankUtcDb = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            await blankUtcDb.Database.OpenConnectionAsync();
            var conn = blankUtcDb.Database.GetDbConnection();
            await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(
                conn,
                "INSERT INTO AppSettings (Key, Value, UpdatedUtc) VALUES ('invalid_ts', 'true', '   ');"));
        }
    }

    [Fact]
    public async Task DatabaseInitializer_SchemaV2_UpgradeFromV1_PreservesExistingRows_AndCreatesAppSettingsIdempotently()
    {
        using var v1Workspace = new TempTestWorkspace();

        // 1. Simulate a pre-existing v1 database (001_initial_schema.sql + PRAGMA user_version = 1)
        var v1ScriptSql = ReadEmbeddedSqlScript("001_initial_schema.sql");
        await using (var setupDb = await v1Workspace.DbContextFactory.CreateDbContextAsync())
        {
            await setupDb.Database.OpenConnectionAsync();
            var conn = setupDb.Database.GetDbConnection();

            await ExecuteNonQueryAsync(conn, "PRAGMA journal_mode = WAL;");
            await ExecuteNonQueryAsync(conn, "PRAGMA foreign_keys = ON;");
            await ExecuteNonQueryAsync(conn, "BEGIN IMMEDIATE;");
            try
            {
                await ExecuteNonQueryAsync(conn, v1ScriptSql);
                await ExecuteNonQueryAsync(conn, "PRAGMA user_version = 1;");
                await ExecuteNonQueryAsync(conn, "COMMIT;");
            }
            catch
            {
                await ExecuteNonQueryAsync(conn, "ROLLBACK;");
                throw;
            }

            Assert.Equal(1L, Convert.ToInt64(await ExecuteScalarAsync(conn, "PRAGMA user_version;")));
            Assert.Equal(
                0L,
                Convert.ToInt64(await ExecuteScalarAsync(
                    conn,
                    "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'AppSettings';")));
        }

        // Seed existing v1 rows
        var seededRemote = new StorageRemote
        {
            DisplayName = "Existing Drive",
            RcloneRemoteName = "existing-drive",
            ProviderType = "drive"
        };
        var seededPair = new SyncPair
        {
            StorageRemoteId = seededRemote.Id,
            Name = "Existing Pair",
            LocalPath = @"D:\Projects\Existing",
            RemoteSubPath = "Backup/Existing"
        };

        await using (var seedDb = await v1Workspace.DbContextFactory.CreateDbContextAsync())
        {
            seedDb.StorageRemotes.Add(seededRemote);
            seedDb.SyncPairs.Add(seededPair);
            await seedDb.SaveChangesAsync();
        }

        // 2. Upgrade v1 -> v2 and verify idempotency on repeated InitializeAsync calls
        await v1Workspace.DatabaseInitializer.InitializeAsync();
        await v1Workspace.DatabaseInitializer.InitializeAsync();

        // 3. Assert user_version = 2, AppSettings table created, and existing v1 rows preserved
        await using (var verifyDb = await v1Workspace.DbContextFactory.CreateDbContextAsync())
        {
            await verifyDb.Database.OpenConnectionAsync();
            var conn = verifyDb.Database.GetDbConnection();

            Assert.Equal(2L, Convert.ToInt64(await ExecuteScalarAsync(conn, "PRAGMA user_version;")));
            Assert.Equal(
                1L,
                Convert.ToInt64(await ExecuteScalarAsync(
                    conn,
                    "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'AppSettings';")));

            var remote = await verifyDb.StorageRemotes.AsNoTracking().SingleAsync(x => x.Id == seededRemote.Id);
            Assert.Equal("Existing Drive", remote.DisplayName);
            Assert.Equal("existing-drive", remote.RcloneRemoteName);

            var pair = await verifyDb.SyncPairs.AsNoTracking().SingleAsync(x => x.Id == seededPair.Id);
            Assert.Equal("Existing Pair", pair.Name);
            Assert.Equal(@"D:\Projects\Existing", pair.LocalPath);

            verifyDb.AppSettings.Add(new AppSetting
            {
                Key = "start_with_windows",
                Value = "false"
            });
            await verifyDb.SaveChangesAsync();
        }

        // 4. Re-running InitializeAsync after data exists in AppSettings must remain idempotent and non-destructive
        await v1Workspace.DatabaseInitializer.InitializeAsync();

        await using (var postDb = await v1Workspace.DbContextFactory.CreateDbContextAsync())
        {
            var setting = await postDb.AppSettings.AsNoTracking().SingleAsync(x => x.Key == "start_with_windows");
            Assert.Equal("false", setting.Value);
            Assert.Equal(1, await postDb.StorageRemotes.CountAsync());
            Assert.Equal(1, await postDb.SyncPairs.CountAsync());
        }
    }

    private static string ReadEmbeddedSqlScript(string scriptFileName)
    {
        var assembly = typeof(DatabaseInitializer).Assembly;
        var resourceName = assembly.GetManifestResourceNames()
            .Single(n => n.EndsWith(scriptFileName, StringComparison.OrdinalIgnoreCase));

        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded resource '{resourceName}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static async Task<object?> ExecuteScalarAsync(DbConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    private static async Task ExecuteNonQueryAsync(DbConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    public void Dispose() => _workspace.Dispose();
}
