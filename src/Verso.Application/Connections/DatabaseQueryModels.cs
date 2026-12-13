namespace Verso.Application.Connections;

/// <summary>
/// One read-only query for the Query database step. <see cref="Parameters"/> are keyed by the placeholder name without the <c>@</c>; their values are only
/// ever bound as driver parameters, never joined into <see cref="Sql"/>. With <see cref="Procedure"/> (the Call stored procedure step, ADR 0039)
/// <see cref="Sql"/> is a procedure's name, called as a stored-procedure command, and the parameters are the procedure's.
/// </summary>
public sealed record DatabaseQueryRequest(string ConnectionKey, string Sql, IReadOnlyDictionary<string, object?> Parameters, int MaxRows, TimeSpan Timeout, bool Procedure = false);

/// <summary>
/// The outcome of a query: either a failure (<see cref="Code"/> and Verso's own <see cref="Message"/>, never the driver's text, the server, the login or a parameter value)
/// or the columns and rows read. <see cref="Truncated"/> is true when more rows existed than <c>MaxRows</c> or the result reached the size cap.
/// </summary>
public sealed record DatabaseQueryResult(
    string? Code, string? Message, bool Retryable, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows, bool Truncated, long DurationMs)
{
    public bool Ok => Code is null;

    public static DatabaseQueryResult Failure(string code, bool retryable) =>
        new(code, DatabaseQueryMessages.For(code), retryable, [], [], false, 0);

    public static DatabaseQueryResult Success(IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, bool truncated, long durationMs) =>
        new(null, null, false, columns, rows, truncated, durationMs);
}

/// <summary>Runs one query on a saved database connection. Implemented in Application, registered in the Worker only.</summary>
public interface IDatabaseQuery
{
    Task<DatabaseQueryResult> RunAsync(DatabaseQueryRequest request, CancellationToken ct);
}

/// <summary>One provider's query runner, found by <see cref="Provider"/> (a <see cref="DatabaseProviders"/> value). Always read-only and rolled back.</summary>
public interface IProviderQueryRunner
{
    string Provider { get; }

    Task<DatabaseQueryResult> RunAsync(DatabaseConnectionSettings settings, DatabaseQueryRequest request, CancellationToken ct);
}

/// <summary>Verso's own wording for each failure code of a query.</summary>
public static class DatabaseQueryMessages
{
    /// <summary>A write that may or may not have changed data (the code of the failure stays the real one: db.timeout, db.unreachable, db.query_failed, ...).</summary>
    public const string OutcomeUnknown =
        "The outcome is unknown: the statement may or may not have changed data. Check the database before running this step again.";

    public static string For(string code) => code switch
    {
        "db.writes_not_allowed" => "Writes are switched off for this connection. An administrator can switch them on in Configuration, Connections.",
        "db.procedures_not_allowed" => "Stored procedures are switched off for this connection. An administrator can switch them on in Configuration, Connections.",
        "procedure.bad_name" => "The procedure's name isn't valid: write name or schema.name, with letters, digits and _ only.",
        "procedure.system_not_allowed" => "The database's own system procedures (sp_, xp_, the sys schema) can't be called.",
        "procedure.provider_unsupported" => "Stored procedures can be called on SQL Server and MySQL / MariaDB connections only. On PostgreSQL, read a set-returning function with Query database.",
        "db.too_many_rows_affected" => "The statement would change more rows than the step allows, so nothing was changed.",
        "db.rows_affected_unknown" => "The server did not report how many rows changed (for example because of SET NOCOUNT), so nothing was kept.",
        "db.connection_unavailable" => "The connection no longer exists or is switched off.",
        "db.server_not_allowed" => "The administrator has not allowed the Worker to connect to this server (DatabaseConnections:AllowedServers).",
        "db.password_unreadable" => "The stored password can't be read: the Worker's Secrets:MasterKey is missing or differs from the API's.",
        "db.query_failed" => "The database could not run the query. Check the query, the table and column names and the login's permissions.",
        "db.result_too_large" => "The result is larger than the 256 KB limit. Select fewer or shorter columns.",
        "db.bad_column" => "Every column needs a unique name. Give each column an alias with AS.",
        "sql.empty" => "Type a SELECT query.",
        "sql.too_long" => "The query is too long.",
        "sql.multiple_statements" => "Only one statement is allowed.",
        "sql.not_select" => "Only a SELECT query is allowed (a WITH ... SELECT is fine).",
        "sql.select_into" => "SELECT ... INTO is not allowed.",
        "sql.not_write" => "Only an INSERT, UPDATE or DELETE statement is allowed.",
        "sql.no_where" => "UPDATE and DELETE need a WHERE condition, so a statement can never change a whole table by accident.",
        "sql.unterminated" => "The query has an unclosed quote or comment.",
        "sql.bad_parameter" => "A parameter is missing or its name is not valid.",
        "sql.unsupported_syntax" => "This SQL syntax is not supported by the Query database step.",
        _ => DatabaseProbeMessages.For(code),
    };

    /// <summary>Verso's own wording for each failure code of a write (Write to database step): the query wording where it fits, a statement's where it doesn't.</summary>
    public static string ForWrite(string code) => code switch
    {
        "db.query_failed" => "The database could not run the statement. Check the statement, the table and column names and the login's permissions.",
        "sql.empty" => "Type an INSERT, UPDATE or DELETE statement.",
        "sql.too_long" => "The statement is too long.",
        "sql.select_into" => "INTO is allowed only right after INSERT (SELECT ... INTO and OUTPUT ... INTO are not).",
        "sql.unterminated" => "The statement has an unclosed quote or comment.",
        "sql.unsupported_syntax" => "This SQL syntax is not supported by the Write to database step.",
        _ => For(code),
    };

    /// <summary>Verso's own wording for each failure code of a stored procedure call (Call stored procedure step, ADR 0039).</summary>
    public static string ForProcedure(string code) => code switch
    {
        "db.query_failed" => "The database could not run the procedure. Check its name, its parameters and that the login may execute it.",
        "db.result_too_large" => "The procedure's first result is larger than the 256 KB limit.",
        "db.bad_column" => "Every column of the procedure's first result needs a unique name.",
        "sql.bad_parameter" => "A parameter is missing or its name is not valid.",
        _ => For(code),
    };
}
