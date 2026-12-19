using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using WalttiAnalyzer.Core.Data;
using WalttiAnalyzer.Core.Services;

namespace WalttiAnalyzer.Tests;

/// <summary>
/// Shared helpers for tests that need a seeded database. Uses in-memory SQLite by default.
/// Set the WALTTI_TEST_SQLSERVER environment variable to a SQL Server connection string to run
/// the same tests against the production provider instead: each fixture then creates (and
/// afterwards drops) its own database, so the SQL Server branches of the data access code are
/// exercised too.
/// </summary>
public class TestDbFixture : IDisposable
{
    private readonly SqliteConnection? _keepAliveConnection;
    private readonly bool _dropDatabaseOnDispose;
    public WalttiDbContext Context { get; }
    public DatabaseService Db { get; }

    /// <summary>Counts the SQL commands sent to the database through EF Core.</summary>
    public CommandCounter Commands { get; } = new();

    public TestDbFixture()
    {
        var builder = new DbContextOptionsBuilder<WalttiDbContext>().AddInterceptors(Commands);
        var sqlServer = Environment.GetEnvironmentVariable("WALTTI_TEST_SQLSERVER");
        if (!string.IsNullOrEmpty(sqlServer))
        {
            var connection = new SqlConnectionStringBuilder(sqlServer)
            {
                InitialCatalog = $"waltti_test_{Guid.NewGuid():N}",
            };
            builder.UseSqlServer(connection.ConnectionString);
            _dropDatabaseOnDispose = true;
        }
        else
        {
            // Keep a connection open so the in-memory SQLite DB persists across operations.
            _keepAliveConnection = new SqliteConnection("Data Source=:memory:");
            _keepAliveConnection.Open();
            builder.UseSqlite(_keepAliveConnection);
        }

        Context = new WalttiDbContext(builder.Options);
        Context.Database.EnsureCreated();

        Db = new DatabaseService(Context, NullLogger<DatabaseService>.Instance);

        // Seed default test stop and a default route
        Db.UpsertStopAsync("Vaasa:309392", "Gerbynmäentie", null, 63.14, 21.57).GetAwaiter().GetResult();
        Db.UpsertRouteAsync("Vaasa:3", "3", "Gerby - Keskusta", "BUS").GetAwaiter().GetResult();
        Db.UpsertRouteAsync("Vaasa:9", "9", "Route 9", "BUS").GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        if (_dropDatabaseOnDispose) Context.Database.EnsureDeleted();
        Context.Dispose();
        _keepAliveConnection?.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>EF Core interceptor that counts executed commands, for round-trip regression tests.</summary>
public sealed class CommandCounter : DbCommandInterceptor
{
    public int Count { get; private set; }

    public void Reset() => Count = 0;

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData,
        InterceptionResult<int> result)
    {
        Count++;
        return base.NonQueryExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Count++;
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        Count++;
        return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Count++;
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData,
        InterceptionResult<object> result)
    {
        Count++;
        return base.ScalarExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Count++;
        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }
}
