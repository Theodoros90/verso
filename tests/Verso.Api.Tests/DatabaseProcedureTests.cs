using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Connections;
using Verso.Domain.Connections;
using Verso.Infrastructure.Connections;
using Verso.Infrastructure.Persistence;
using Verso.Infrastructure.Security;

namespace Verso.Api.Tests;

/// <summary>
/// The Call stored procedure step's services and the SQL Server runners against a throwaway LocalDB database (ADR 0039; VERSO_TEST_SQL_SERVER to override).
/// Synthetic table, procedures and login (EXECUTE only, no table rights: a procedure runs with its owner's rights); all dropped at the end.
/// </summary>
public sealed class DatabaseProcedureTests : IAsyncLifetime
{
    private static readonly string Server =
        Environment.GetEnvironmentVariable("VERSO_TEST_SQL_SERVER") is { Length: > 0 } s ? s : @"(localdb)\MSSQLLocalDB";

    private const string Seeded = "1|Ada|a;2|Bo|b";

    private readonly TestDatabase _database = new("proc");
    private readonly string _suffix = Guid.NewGuid().ToString("N")[..10];
    private readonly string _password = "Vp!" + Guid.NewGuid().ToString("N");
    private readonly AesGcmSecretProtector _secrets = new(AesGcmSecretProtector.GenerateKey());
    private string Login => "verso_sp_" + _suffix;

    public async Task InitializeAsync()
    {
        await _database.MigrateAsync();
        await ExecAsync("CREATE TABLE dbo.VersoProcTest (id int NOT NULL PRIMARY KEY, holder nvarchar(200) NOT NULL, note nvarchar(400) NULL); INSERT dbo.VersoProcTest VALUES (1, N'Ada', N'a'), (2, N'Bo', N'b');");
        await ExecAsync("CREATE PROCEDURE dbo.GetHolder @id int AS SELECT id, holder FROM dbo.VersoProcTest WHERE id = @id;");
        await ExecAsync("CREATE PROCEDURE dbo.ReadButWrite @id int AS BEGIN UPDATE dbo.VersoProcTest SET note = N'changed' WHERE id = @id; SELECT id, note FROM dbo.VersoProcTest WHERE id = @id; END");
        await ExecAsync("CREATE PROCEDURE dbo.NoResult AS SET NOCOUNT ON;");
        await ExecAsync("CREATE PROCEDURE dbo.SetNote @id int, @note nvarchar(400) AS UPDATE dbo.VersoProcTest SET note = @note WHERE id = @id;");
        await ExecAsync("CREATE PROCEDURE dbo.SetNoteQuietly @id int, @note nvarchar(400) AS BEGIN SET NOCOUNT ON; UPDATE dbo.VersoProcTest SET note = @note WHERE id = @id; END");
        await ExecAsync($@"
            CREATE LOGIN [{Login}] WITH PASSWORD = '{_password}', CHECK_POLICY = OFF;
            CREATE USER [{Login}] FOR LOGIN [{Login}];
            GRANT EXECUTE ON dbo.GetHolder TO [{Login}];
            GRANT EXECUTE ON dbo.ReadButWrite TO [{Login}];
            GRANT EXECUTE ON dbo.NoResult TO [{Login}];
            GRANT EXECUTE ON dbo.SetNote TO [{Login}];
            GRANT EXECUTE ON dbo.SetNoteQuietly TO [{Login}];");
    }

    public async Task DisposeAsync()
    {
        await _database.DropAsync();
        await using var master = new SqlConnection(new SqlConnectionStringBuilder(_database.ConnectionString) { InitialCatalog = "master" }.ConnectionString);
        await master.OpenAsync();
        await using var command = master.CreateCommand();
        command.CommandText = $"DROP LOGIN [{Login}];";
        await command.ExecuteNonQueryAsync();
    }

    private async Task ExecAsync(string sql)
    {
        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string> RowsAsync()
    {
        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, holder, ISNULL(note, N'<null>') FROM dbo.VersoProcTest ORDER BY id";
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            rows.Add($"{reader.GetInt32(0)}|{reader.GetString(1)}|{reader.GetString(2)}");
        }

        return string.Join(";", rows);
    }

    private VersoDbContext NewContext() => new(new DbContextOptionsBuilder<VersoDbContext>().UseSqlServer(_database.ConnectionString).Options);

    private async Task<string> AddConnectionAsync(bool allowProcedures = true, bool allowWrites = true, string provider = DatabaseProviders.SqlServer)
    {
        var key = "p" + Guid.NewGuid().ToString("N")[..12];
        var now = DateTimeOffset.UtcNow;
        var connection = DatabaseConnection.Create(key, provider, "Proc " + key, provider == DatabaseProviders.SqlServer ? Server : "db.example.test", 0, _database.Name, Login, false, true, 15, "test", now);
        connection.SetPassword(_secrets.Protect(_password, DatabaseConnectionContexts.For(key)), "test", now);
        connection.SetAllowWrites(allowWrites, "test", now);
        connection.SetAllowProcedures(allowProcedures, "test", now);

        await using var db = NewContext();
        db.DatabaseConnections.Add(connection);
        await db.SaveChangesAsync();
        return key;
    }

    private async Task<DatabaseQueryResult> ReadAsync(string key, string procedure, Dictionary<string, object?>? parameters = null)
    {
        await using var db = NewContext();
        var service = new DatabaseQueryService(db, _secrets, [new SqlServerQueryRunner()], new DatabaseConnectionOptions());
        return await service.RunAsync(new DatabaseQueryRequest(key, procedure, parameters ?? [], 10, TimeSpan.FromSeconds(10), Procedure: true), CancellationToken.None);
    }

    private async Task<DatabaseWriteResult> ChangeAsync(string key, string procedure, Dictionary<string, object?>? parameters = null)
    {
        await using var db = NewContext();
        var service = new DatabaseWriteService(new DatabaseConnectionResolver(db, _secrets, new DatabaseConnectionOptions()), [new SqlServerWriteRunner()]);
        return await service.RunAsync(new DatabaseWriteRequest(key, procedure, parameters ?? [], 1, TimeSpan.FromSeconds(10), Procedure: true), CancellationToken.None);
    }

    [Fact]
    public async Task A_reading_procedure_returns_its_first_result_with_only_EXECUTE_rights()
    {
        var result = await ReadAsync(await AddConnectionAsync(allowWrites: false), "dbo.GetHolder", new() { ["id"] = 2 });

        Assert.True(result.Ok, result.Code);
        Assert.Equal(["id", "holder"], result.Columns);
        var row = Assert.Single(result.Rows);
        Assert.Equal("Bo", row["holder"]);
    }

    [Fact]
    public async Task A_reading_procedure_that_changes_data_is_rolled_back()
    {
        var result = await ReadAsync(await AddConnectionAsync(allowWrites: false), "dbo.ReadButWrite", new() { ["id"] = 1 });

        Assert.True(result.Ok, result.Code);
        Assert.Equal("changed", Assert.Single(result.Rows)["note"]); // what the procedure saw inside its transaction
        Assert.Equal(Seeded, await RowsAsync()); // nothing kept
    }

    [Fact]
    public async Task A_reading_procedure_without_a_result_set_returns_no_rows()
    {
        var result = await ReadAsync(await AddConnectionAsync(), "dbo.NoResult");

        Assert.True(result.Ok, result.Code);
        Assert.Empty(result.Rows);
    }

    [Fact]
    public async Task A_changing_procedure_commits()
    {
        var key = await AddConnectionAsync();

        var result = await ChangeAsync(key, "dbo.SetNote", new() { ["id"] = 2, ["note"] = "sent" });
        var quiet = await ChangeAsync(key, "dbo.SetNoteQuietly", new() { ["id"] = 1, ["note"] = "quiet" });

        Assert.True(result.Ok, result.Code);
        Assert.True(quiet.Ok, quiet.Code); // SET NOCOUNT ON: no row count, still a success (no row cap for a procedure)
        Assert.Equal(0, quiet.RowsAffected);
        Assert.Equal("1|Ada|quiet;2|Bo|sent", await RowsAsync());
    }

    [Fact]
    public async Task Procedures_switched_off_refuse_before_any_connection()
    {
        var key = await AddConnectionAsync(allowProcedures: false);

        var read = await ReadAsync(key, "dbo.GetHolder", new() { ["id"] = 1 });
        var change = await ChangeAsync(key, "dbo.SetNote", new() { ["id"] = 1, ["note"] = "x" });

        Assert.Equal("db.procedures_not_allowed", read.Code);
        Assert.Equal("db.procedures_not_allowed", change.Code);
        Assert.Equal(DatabaseQueryMessages.ForProcedure("db.procedures_not_allowed"), read.Message);
        Assert.Equal(Seeded, await RowsAsync());
    }

    [Fact]
    public async Task A_changing_procedure_also_needs_writes()
    {
        var change = await ChangeAsync(await AddConnectionAsync(allowWrites: false), "dbo.SetNote", new() { ["id"] = 1, ["note"] = "x" });

        Assert.Equal("db.writes_not_allowed", change.Code);
        Assert.Equal(Seeded, await RowsAsync());
    }

    [Theory]
    [InlineData("dbo.GetHolder; DROP TABLE x", "procedure.bad_name")]
    [InlineData("[dbo].[GetHolder]", "procedure.bad_name")]
    [InlineData("a.b.c", "procedure.bad_name")]
    [InlineData("sys.sp_who", "procedure.system_not_allowed")]
    [InlineData("dbo.sp_executesql", "procedure.system_not_allowed")]
    [InlineData("xp_cmdshell", "procedure.system_not_allowed")]
    public async Task Names_are_checked_again_at_run_time(string name, string code)
    {
        var key = await AddConnectionAsync();

        Assert.Equal(code, (await ReadAsync(key, name)).Code);
        Assert.Equal(code, (await ChangeAsync(key, name)).Code);
    }

    [Fact]
    public async Task PostgreSql_and_Oracle_connections_are_refused()
    {
        foreach (var provider in new[] { DatabaseProviders.PostgreSql, DatabaseProviders.Oracle })
        {
            var key = await AddConnectionAsync(provider: provider);
            Assert.Equal("procedure.provider_unsupported", (await ReadAsync(key, "dbo.GetHolder")).Code);
            Assert.Equal("procedure.provider_unsupported", (await ChangeAsync(key, "dbo.SetNote")).Code);
        }
    }

    [Fact]
    public async Task A_procedure_the_login_may_not_execute_fails_with_the_procedure_wording()
    {
        await ExecAsync("CREATE PROCEDURE dbo.NotGranted AS SELECT 1 AS x;");

        var result = await ReadAsync(await AddConnectionAsync(), "dbo.NotGranted");

        Assert.False(result.Ok);
        Assert.Equal("db.query_failed", result.Code);
        Assert.Equal(DatabaseQueryMessages.ForProcedure("db.query_failed"), result.Message);
    }
}
