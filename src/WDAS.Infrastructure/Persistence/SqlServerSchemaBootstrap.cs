using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;

namespace WDAS.Infrastructure.Persistence;

/// <summary>
/// SQL Server-only schema bootstrap. Avoids PostgreSQL migrations and recovers
/// from partial/broken EnsureCreated attempts that leave an incomplete database.
/// </summary>
public static class SqlServerSchemaBootstrap
{
    private static readonly string[] RequiredTables =
    [
        "Departments",
        "Users",
        "RoleMappings",
        "Workflows",
        "WorkflowVersions",
        "Documents",
        "WorkflowSteps",
        "AuditLogEntries",
        "SecurityRoles",
        "SecurityRolePermissions",
    ];

    public static void ValidateConfiguration(IConfiguration configuration)
    {
        var provider = DatabaseConnection.ResolveProvider(configuration);
        var connectionString = DatabaseConnection.ResolveConnectionString(configuration);
        var detected = DatabaseConnection.Detect(connectionString);

        if (provider == DatabaseProviderKind.SqlServer && detected == DatabaseProviderKind.PostgreSql)
        {
            throw new InvalidOperationException(
                "Database:Provider is SqlServer but the connection string looks like PostgreSQL. " +
                "Set ConnectionStrings:SqlServer to a SQL Server connection string " +
                "(Server=...;Database=...;...).");
        }

        if (provider == DatabaseProviderKind.PostgreSql && detected == DatabaseProviderKind.SqlServer)
        {
            throw new InvalidOperationException(
                "Database:Provider is PostgreSql but the connection string looks like SQL Server. " +
                "Set Database:Provider to SqlServer or fix ConnectionStrings:PostgreSql.");
        }
    }

    public static async Task EnsureAsync(WdasDbContext db)
    {
        if (!db.Database.IsSqlServer())
        {
            return;
        }

        var existing = await ListUserTablesAsync(db);
        var missingRequired = RequiredTables.Where(t => !existing.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();

        if (existing.Count == 0)
        {
            try
            {
                await CreateAllTablesAsync(db);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "Failed to create SQL Server schema on an empty database. " +
                    "Confirm Database:Provider=SqlServer and ConnectionStrings:SqlServer. " +
                    $"Inner error: {ex.Message}",
                    ex);
            }

            return;
        }

        if (missingRequired.Count == 0)
        {
            return;
        }

        // Incomplete schema from a previous failed bootstrap.
        // Safe to wipe only when there is no application user data yet.
        var hasUsers = false;
        if (existing.Contains("Users", StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                hasUsers = await db.Users.AsNoTracking().AnyAsync();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(
                    $"Could not read Users table while recovering schema ({ex.Message}). Treating as empty.");
            }
        }

        if (hasUsers)
        {
            throw new InvalidOperationException(
                "SQL Server schema is incomplete and the database already has users. " +
                $"Missing tables: {string.Join(", ", missingRequired)}. " +
                "Restore a backup or manually create the missing tables.");
        }

        Console.Error.WriteLine(
            $"Incomplete SQL Server schema detected (missing: {string.Join(", ", missingRequired)}). " +
            "Dropping user tables and recreating schema...");

        await DropAllUserObjectsAsync(db);

        try
        {
            await CreateAllTablesAsync(db);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "Failed to create SQL Server tables. " +
                "Confirm Database:Provider=SqlServer and ConnectionStrings:SqlServer, " +
                "then drop and recreate an empty database. " +
                $"Inner error: {ex.Message}",
                ex);
        }

        existing = await ListUserTablesAsync(db);
        missingRequired = RequiredTables.Where(t => !existing.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();
        if (missingRequired.Count > 0)
        {
            throw new InvalidOperationException(
                "Failed to create SQL Server schema. " +
                $"Still missing: {string.Join(", ", missingRequired)}. " +
                "Verify Database:Provider=SqlServer and the SQL Server connection string, " +
                "then drop and recreate an empty database.");
        }
    }

    private static async Task CreateAllTablesAsync(WdasDbContext db)
    {
        var creator = db.GetService<IRelationalDatabaseCreator>();
        await creator.CreateTablesAsync();
    }

    private static async Task<HashSet<string>> ListUserTablesAsync(WdasDbContext db)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await db.Database.OpenConnectionAsync();
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT name
            FROM sys.tables
            WHERE is_ms_shipped = 0
              AND schema_id = SCHEMA_ID(N'dbo')
            """;

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private static async Task DropAllUserObjectsAsync(WdasDbContext db)
    {
        await db.Database.ExecuteSqlRawAsync("""
            DECLARE @sql nvarchar(max) = N'';

            SELECT @sql += N'ALTER TABLE '
                + QUOTENAME(OBJECT_SCHEMA_NAME(parent_object_id)) + N'.'
                + QUOTENAME(OBJECT_NAME(parent_object_id))
                + N' DROP CONSTRAINT ' + QUOTENAME(name) + N';'
            FROM sys.foreign_keys;

            SELECT @sql += N'DROP TABLE '
                + QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name) + N';'
            FROM sys.tables
            WHERE is_ms_shipped = 0;

            SELECT @sql += N'DROP SEQUENCE '
                + QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name) + N';'
            FROM sys.sequences;

            IF LEN(@sql) > 0
                EXEC sp_executesql @sql;
            """);
    }
}
