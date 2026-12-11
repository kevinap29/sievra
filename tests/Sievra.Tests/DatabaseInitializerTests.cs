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

        Assert.Equal(1L, Convert.ToInt64(await ExecuteScalarAsync(conn, "PRAGMA user_version;")));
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

    private static async Task<object?> ExecuteScalarAsync(System.Data.Common.DbConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    public void Dispose() => _workspace.Dispose();
}
