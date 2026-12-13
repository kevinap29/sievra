using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sievra.Shared.Kernel.Paths;

namespace Sievra.Infrastructure.Persistence;

public interface IDatabaseInitializer
{
    Task InitializeAsync(CancellationToken ct = default);
}

public sealed class DatabaseInitializer(
    IDbContextFactory<AppDbContext> dbContextFactory,
    AppPaths appPaths,
    ILogger<DatabaseInitializer> logger) : IDatabaseInitializer
{
    private static readonly (int Version, string ScriptFileName)[] SchemaScripts =
    [
        (1, "001_initial_schema.sql"),
        (2, "002_app_settings.sql")
    ];

    private readonly SemaphoreSlim _initLock = new(1, 1);

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _initLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            appPaths.EnsureDirectoriesExist();

            await using var context = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            await context.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
            var connection = context.Database.GetDbConnection();

            // WAL mode and foreign_keys MUST be set outside a transaction
            await ExecuteNonQueryAsync(connection, "PRAGMA journal_mode = WAL;", ct).ConfigureAwait(false);
            await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys = ON;", ct).ConfigureAwait(false);

            var currentVersion = await ReadUserVersionAsync(connection, ct).ConfigureAwait(false);

            foreach (var (version, scriptFileName) in SchemaScripts)
            {
                if (version <= currentVersion)
                {
                    continue;
                }

                var scriptSql = ReadEmbeddedSqlScript(scriptFileName);
                await ApplyVersionedScriptAsync(connection, version, scriptSql, ct).ConfigureAwait(false);
                currentVersion = version;
                logger.LogInformation("Applied SQLite DB-first schema script {Script} (user_version={Version}).", scriptFileName, version);
            }
        }
        finally
        {
            _initLock.Release();
        }
    }

    private static async Task<int> ReadUserVersionAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private static async Task ApplyVersionedScriptAsync(
        DbConnection connection,
        int targetVersion,
        string scriptSql,
        CancellationToken ct)
    {
        // SQLite PRAGMA user_version does not accept bind parameters; targetVersion is a compile-time int from SchemaScripts.
        var setVersionSql = string.Create(CultureInfo.InvariantCulture, $"PRAGMA user_version = {targetVersion};");

        await ExecuteNonQueryAsync(connection, "BEGIN IMMEDIATE;", ct).ConfigureAwait(false);
        try
        {
            await ExecuteNonQueryAsync(connection, scriptSql, ct).ConfigureAwait(false);
            await ExecuteNonQueryAsync(connection, setVersionSql, ct).ConfigureAwait(false);
            await ExecuteNonQueryAsync(connection, "COMMIT;", ct).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await ExecuteNonQueryAsync(connection, "ROLLBACK;", CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Ignore secondary rollback errors so the original exception propagates intact.
            }

            throw;
        }
    }

    private static async Task ExecuteNonQueryAsync(DbConnection connection, string sql, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string ReadEmbeddedSqlScript(string scriptFileName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(scriptFileName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Embedded SQL script '{scriptFileName}' was not found in assembly '{assembly.FullName}'.");

        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Failed to open manifest resource stream '{resourceName}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
