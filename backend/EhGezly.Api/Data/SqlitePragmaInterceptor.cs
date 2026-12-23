using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace EhGezly.Api.Data;

/// <summary>
/// Applies SQLite integrity/concurrency pragmas on every physical connection the app opens:
/// WAL journal (readers don't block the writer and vice versa), synchronous=NORMAL (safe with WAL),
/// busy_timeout=5000 ms (wait on a locked DB instead of failing immediately with SQLITE_BUSY)
/// and foreign_keys=ON (SQLite disables FK enforcement per connection unless asked).
/// Registered on the DbContext options via AddInterceptors; does not change the provider/connection string.
/// EF Core 10 opens short-lived read-only connections for existence checks (for example before
/// migrations); those are skipped because journal-mode writes are not valid on a read-only handle.
/// </summary>
public sealed class SqlitePragmaInterceptor : DbConnectionInterceptor
{
    public const string PragmaSql =
        "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;";

    private static bool IsReadOnlyConnection(DbConnection connection)
    {
        if (connection is not SqliteConnection sqlite) return false;
        try
        {
            return new SqliteConnectionStringBuilder(sqlite.ConnectionString).Mode == SqliteOpenMode.ReadOnly;
        }
        catch
        {
            return false;
        }
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        if (!IsReadOnlyConnection(connection)) Apply(connection);
        base.ConnectionOpened(connection, eventData);
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (!IsReadOnlyConnection(connection)) await ApplyAsync(connection, cancellationToken);
        await base.ConnectionOpenedAsync(connection, eventData, cancellationToken);
    }

    private static void Apply(DbConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = PragmaSql;
        cmd.ExecuteNonQuery();
    }

    private static async Task ApplyAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = PragmaSql;
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
