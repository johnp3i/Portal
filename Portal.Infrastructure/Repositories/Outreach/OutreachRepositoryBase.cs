using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>
/// Shared helpers for the [outreach] repositories. Outreach entities have no tenant query filter,
/// so every method of a derived repository takes an explicit businessId and filters on it (the
/// dispatcher runs without a tenant). Statements run on the context connection and join the
/// context transaction when one is open, so a service can group several calls atomically.
/// </summary>
public abstract class OutreachRepositoryBase<T> : GenericStoredProcedureRepository<T> where T : class
{
    protected OutreachRepositoryBase(DbContext context) : base(context) { }

    /// <summary>
    /// Materialises <typeparamref name="T"/> rows without change tracking. Outreach code updates
    /// rows with SQL and re-reads them in the same scope; a tracked instance would be returned
    /// unchanged by EF identity resolution and show stale status.
    /// </summary>
    protected async Task<List<T>> QueryListAsync(string sql, params SqlParameter[] parameters)
        => await _context.Set<T>().FromSqlRaw(sql, parameters).AsNoTracking().ToListAsync();

    /// <summary>First row without change tracking, or null.</summary>
    protected async Task<T?> QuerySingleAsync(string sql, params SqlParameter[] parameters)
        => (await QueryListAsync(sql, parameters)).FirstOrDefault();

    /// <summary>Null-safe parameter value.</summary>
    protected static object Db(object? value) => value ?? DBNull.Value;

    protected static SqlParameter DateParam(string name, DateOnly? value) =>
        new(name, SqlDbType.Date) { Value = value.HasValue ? value.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value };

    protected static SqlParameter TimeParam(string name, TimeOnly value) =>
        new(name, SqlDbType.Time) { Value = value.ToTimeSpan() };

    protected static SqlParameter DateTimeParam(string name, DateTime? value) =>
        new(name, SqlDbType.DateTime) { Value = value.HasValue ? value.Value : DBNull.Value };

    protected static SqlParameter RowVersionParam(string name, byte[] value) =>
        new(name, SqlDbType.Timestamp) { Value = value };

    /// <summary>Runs a non-query statement and returns the affected row count.</summary>
    protected Task<int> ExecuteAsync(string sql, params SqlParameter[] parameters)
        => _context.Database.ExecuteSqlRawAsync(sql, parameters);

    /// <summary>Runs a statement and returns the first column of the first row, or default.</summary>
    protected async Task<TResult?> ScalarAsync<TResult>(string sql, params SqlParameter[] parameters)
    {
        var connection = _context.Database.GetDbConnection();
        var openedHere = false;
        try
        {
            if (connection.State != ConnectionState.Open)
            {
                await connection.OpenAsync();
                openedHere = true;
            }

            using var command = CreateCommand(connection, sql, parameters);
            var result = await command.ExecuteScalarAsync();
            if (result == null || result == DBNull.Value)
                return default;

            var target = Nullable.GetUnderlyingType(typeof(TResult)) ?? typeof(TResult);
            return (TResult)Convert.ChangeType(result, target);
        }
        finally
        {
            if (openedHere && _context.Database.CurrentTransaction == null)
                await connection.CloseAsync();
        }
    }

    /// <summary>Runs a query and maps each row with <paramref name="map"/>.</summary>
    protected async Task<List<TRow>> ReadAsync<TRow>(string sql, Func<DbDataReader, TRow> map, params SqlParameter[] parameters)
    {
        var rows = new List<TRow>();
        var connection = _context.Database.GetDbConnection();
        var openedHere = false;
        try
        {
            if (connection.State != ConnectionState.Open)
            {
                await connection.OpenAsync();
                openedHere = true;
            }

            using var command = CreateCommand(connection, sql, parameters);
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows.Add(map(reader));
            return rows;
        }
        finally
        {
            if (openedHere && _context.Database.CurrentTransaction == null)
                await connection.CloseAsync();
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> in the current context transaction when one is open, otherwise
    /// in a new READ COMMITTED transaction that is committed on success and rolled back on error.
    /// </summary>
    protected async Task<TResult> InTransactionAsync<TResult>(Func<Task<TResult>> work)
    {
        if (_context.Database.CurrentTransaction != null)
            return await work();

        await using var transaction = await _context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        try
        {
            var result = await work();
            await transaction.CommitAsync();
            return result;
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    private DbCommand CreateCommand(DbConnection connection, string sql, SqlParameter[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        var transaction = _context.Database.CurrentTransaction;
        if (transaction != null)
            command.Transaction = transaction.GetDbTransaction();
        foreach (var parameter in parameters)
            command.Parameters.Add(parameter);
        return command;
    }

    protected static string? GetStringOrNull(DbDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }
}
