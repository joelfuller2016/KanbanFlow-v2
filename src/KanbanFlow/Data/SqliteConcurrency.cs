using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace KanbanFlow.Data;

/// <summary>
/// SQLite write-lock helpers. Concurrent Fleet heartbeats share one database file, so every
/// connection waits on <c>busy_timeout</c> and the board runs in WAL mode.
/// </summary>
public static class SqliteConcurrency
{
    public const int BusyTimeoutMilliseconds = 5000;
    public const int BusyTimeoutSeconds = 5;

    public static bool IsBusy(Exception? error)
    {
        for (var current = error; current != null; current = current.InnerException)
        {
            if (current is SqliteException sqlite && sqlite.SqliteErrorCode is 5 or 6)
                return true;
        }

        return false;
    }

    public static async Task ExecuteWithRetryAsync(Func<Task> work, CancellationToken ct, int attempts = 8)
    {
        await ExecuteWithRetryAsync(async () =>
        {
            await work().ConfigureAwait(false);
            return true;
        }, ct, attempts).ConfigureAwait(false);
    }

    public static async Task<T> ExecuteWithRetryAsync<T>(Func<Task<T>> work, CancellationToken ct, int attempts = 8)
    {
        ArgumentNullException.ThrowIfNull(work);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await work().ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < attempts && IsBusy(ex))
            {
                var delay = Math.Min(250, 15 * attempt * attempt);
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    public static T ExecuteWithRetry<T>(Func<T> work, int attempts = 8)
    {
        ArgumentNullException.ThrowIfNull(work);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return work();
            }
            catch (Exception ex) when (attempt < attempts && IsBusy(ex))
            {
                Thread.Sleep(Math.Min(250, 15 * attempt * attempt));
            }
        }
    }

    public static void Apply(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA busy_timeout={BusyTimeoutMilliseconds}; PRAGMA journal_mode=WAL;";
        command.ExecuteNonQuery();
    }
}

/// <summary>Applies WAL and a 5s busy timeout whenever EF opens a SQLite connection.</summary>
public sealed class SqliteBusyTimeoutInterceptor : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        SqliteConcurrency.Apply(connection);
        base.ConnectionOpened(connection, eventData);
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        SqliteConcurrency.Apply(connection);
        await base.ConnectionOpenedAsync(connection, eventData, cancellationToken).ConfigureAwait(false);
    }
}
