using System.Data;
using System.Data.Common;
using KanbanFlow.Services;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Data;

/// <summary>
/// KF-44 startup schema for organizations. Additive and idempotent, like every patcher here: it
/// creates the <c>Organizations</c> table, adds the nullable <c>Projects.OrganizationId</c> column and
/// its index, and links projects to organizations from the company names they already carry. It
/// never drops, rebuilds or rewrites a table, so a build from before KF-44 still runs on a database
/// this has patched, and nothing a project holds is lost.
/// </summary>
/// <remarks>
/// <para><see cref="AppDbContext"/>.EnsureCreated() builds the same table, column, foreign key
/// (<c>ON DELETE SET NULL</c>) and indexes for a fresh database, so a patched database and a fresh
/// one converge.</para>
/// <para>The link step runs at every start. A project's <c>Company</c> is a copy of its
/// organization's name, which every KF-44 writer keeps in step, so after the first start the two
/// only disagree when a build from before KF-44 changed the company. Then the company wins: the
/// project moves to the organization with that name, which is created when none has it. A company
/// an older build cleared leaves the organization in place and the copy is restored, so a link is
/// never dropped by this step. No <c>UpdatedAt</c> changes: linking is not an edit of the
/// project.</para>
/// </remarks>
public static class OrganizationSchema
{
    public static void EnsureSchema(AppDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!db.Database.IsSqlite())
            return;
        var wasOpen = db.Database.GetDbConnection().State == ConnectionState.Open;
        if (!wasOpen)
            db.Database.OpenConnection();
        try
        {
            EnsureSchema(db.Database.GetDbConnection());
        }
        finally
        {
            if (!wasOpen)
                db.Database.CloseConnection();
        }
    }

    public static void EnsureSchema(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var transaction = connection.BeginTransaction();

        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS Organizations (
                Id INTEGER NOT NULL CONSTRAINT PK_Organizations PRIMARY KEY AUTOINCREMENT,
                Name TEXT NOT NULL,
                NameKey TEXT NOT NULL,
                Description TEXT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            )
            """);
        Execute(connection, transaction, "CREATE UNIQUE INDEX IF NOT EXISTS IX_Organizations_NameKey ON Organizations (NameKey)");

        if (!ColumnExists(connection, transaction, "Projects", "OrganizationId"))
        {
            Execute(connection, transaction,
                "ALTER TABLE Projects ADD COLUMN OrganizationId INTEGER NULL REFERENCES Organizations (Id) ON DELETE SET NULL");
        }
        Execute(connection, transaction, "CREATE INDEX IF NOT EXISTS IX_Projects_OrganizationId ON Projects (OrganizationId)");

        // Databases from before the company column (#644) get it from EnsureProjectSyncColumns,
        // which runs earlier; without it there is nothing to link from.
        if (ColumnExists(connection, transaction, "Projects", "Company"))
            LinkProjectsFromCompany(connection, transaction);

        transaction.Commit();
    }

    /// <summary>Links each project to the organization its company copy names; see the class remarks.</summary>
    private static void LinkProjectsFromCompany(DbConnection connection, DbTransaction transaction)
    {
        var organizations = new Dictionary<string, (long Id, string Name)>(StringComparer.Ordinal);
        var organizationsById = new Dictionary<long, (string Name, string Key)>();
        using (var read = Command(connection, transaction, "SELECT Id, Name, NameKey FROM Organizations ORDER BY Id"))
        using (var reader = read.ExecuteReader())
        {
            while (reader.Read())
            {
                var id = reader.GetInt64(0);
                var name = reader.GetString(1);
                var key = reader.GetString(2);
                organizations.TryAdd(key, (id, name));
                organizationsById[id] = (name, key);
            }
        }

        var projects = new List<(long Id, string? Company, long? OrganizationId)>();
        using (var read = Command(connection, transaction, "SELECT Id, Company, OrganizationId FROM Projects ORDER BY Id"))
        using (var reader = read.ExecuteReader())
        {
            while (reader.Read())
            {
                projects.Add((
                    reader.GetInt64(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetInt64(2)));
            }
        }

        // Projects whose company names an organization that does not exist yet, by key. The new
        // organization takes the spelling most of its projects use (the first one on a tie), the
        // same label the Home page has always shown for the group.
        var pending = new Dictionary<string, List<(long ProjectId, string Label)>>(StringComparer.Ordinal);
        var updates = new List<(long ProjectId, string? Key, long? OrganizationId, string? Company)>();

        foreach (var project in projects)
        {
            var company = string.IsNullOrWhiteSpace(project.Company) ? null : project.Company.Trim();
            var current = project.OrganizationId is long currentId && organizationsById.TryGetValue(currentId, out var linked)
                ? linked
                : ((string Name, string Key)?)null;

            if (company is null)
            {
                if (current is { } kept)
                {
                    // An older build cleared the copy; keep the link and restore the copy.
                    updates.Add((project.Id, null, project.OrganizationId, kept.Name));
                }
                else if (project.OrganizationId is not null)
                {
                    // Points at an organization that no longer exists (foreign keys were off).
                    updates.Add((project.Id, null, null, null));
                }
                continue;
            }

            var key = OrganizationService.NameKey(company);
            if (current is { } same && string.Equals(same.Key, key, StringComparison.Ordinal))
            {
                if (!string.Equals(project.Company, same.Name, StringComparison.Ordinal))
                    updates.Add((project.Id, null, project.OrganizationId, same.Name));
                continue;
            }

            if (organizations.TryGetValue(key, out var existing))
            {
                updates.Add((project.Id, null, existing.Id, existing.Name));
                continue;
            }

            if (!pending.TryGetValue(key, out var group))
                pending[key] = group = [];
            group.Add((project.Id, company));
            updates.Add((project.Id, key, null, null));
        }

        if (updates.Count == 0)
            return;

        var now = DateTime.UtcNow;
        foreach (var (key, members) in pending)
        {
            var label = members
                .GroupBy(m => m.Label, StringComparer.Ordinal)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Min(m => m.ProjectId))
                .First()
                .Key;
            using var insert = Command(connection, transaction, """
                INSERT INTO Organizations (Name, NameKey, Description, CreatedAt, UpdatedAt)
                VALUES ($name, $key, NULL, $now, $now)
                """);
            AddParameter(insert, "$name", label);
            AddParameter(insert, "$key", key);
            AddParameter(insert, "$now", now);
            insert.ExecuteNonQuery();

            using var lastId = Command(connection, transaction, "SELECT last_insert_rowid()");
            organizations[key] = ((long)lastId.ExecuteScalar()!, label);
        }

        foreach (var update in updates)
        {
            var (organizationId, company) = update.Key is null
                ? (update.OrganizationId, update.Company)
                : (organizations[update.Key].Id, organizations[update.Key].Name);
            using var write = Command(connection, transaction,
                "UPDATE Projects SET OrganizationId = $organizationId, Company = $company WHERE Id = $id");
            AddParameter(write, "$organizationId", organizationId);
            AddParameter(write, "$company", company);
            AddParameter(write, "$id", update.ProjectId);
            write.ExecuteNonQuery();
        }
    }

    private static bool ColumnExists(DbConnection connection, DbTransaction transaction, string table, string column)
    {
        using var probe = Command(connection, transaction, $"PRAGMA table_info('{table}')");
        using var reader = probe.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static DbCommand Command(DbConnection connection, DbTransaction transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private static void AddParameter(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    private static void Execute(DbConnection connection, DbTransaction transaction, string sql)
    {
        using var command = Command(connection, transaction, sql);
        command.ExecuteNonQuery();
    }
}
