using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;

namespace WDAS.Infrastructure.Persistence;

public enum DatabaseProviderKind
{
    Sqlite,
    PostgreSql,
    SqlServer
}

public static class DatabaseConnection
{
    public static string ResolveConnectionString(IConfiguration configuration)
    {
        var provider = configuration.GetValue<string>("Database:Provider");
        if (!string.IsNullOrWhiteSpace(provider))
        {
            var key = NormalizeProviderKey(provider);
            var named = configuration.GetConnectionString(key);
            if (!string.IsNullOrWhiteSpace(named))
            {
                return named;
            }
        }

        return configuration.GetConnectionString("DefaultConnection")
            ?? configuration.GetConnectionString("SqlServer")
            ?? configuration.GetConnectionString("PostgreSql")
            ?? "Server=localhost;Database=DocumentManagementSystem;Trusted_Connection=True;TrustServerCertificate=True;";
    }

    public static DatabaseProviderKind ResolveProvider(IConfiguration configuration)
    {
        var configured = configuration.GetValue<string>("Database:Provider");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return ParseProviderKey(NormalizeProviderKey(configured))
                ?? Detect(ResolveConnectionString(configuration));
        }

        return Detect(ResolveConnectionString(configuration));
    }

    private static string NormalizeProviderKey(string provider) =>
        provider.Trim() switch
        {
            "PostgreSql" or "Postgres" or "postgresql" or "pgsql" => "PostgreSql",
            "SqlServer" or "MSSQL" or "sqlserver" or "mssql" => "SqlServer",
            "Sqlite" or "SQLite" or "sqlite" => "Sqlite",
            _ => provider.Trim()
        };

    private static DatabaseProviderKind? ParseProviderKey(string key) =>
        key switch
        {
            "PostgreSql" => DatabaseProviderKind.PostgreSql,
            "SqlServer" => DatabaseProviderKind.SqlServer,
            "Sqlite" => DatabaseProviderKind.Sqlite,
            _ => null
        };

    public static DatabaseProviderKind Detect(string connectionString)
    {
        var cs = connectionString.Trim();

        if (LooksLikeSqlite(cs))
        {
            return DatabaseProviderKind.Sqlite;
        }

        if (LooksLikeSqlServer(cs))
        {
            return DatabaseProviderKind.SqlServer;
        }

        if (LooksLikePostgreSql(cs))
        {
            return DatabaseProviderKind.PostgreSql;
        }

        return DatabaseProviderKind.SqlServer;
    }

    public static void ConfigureDbContext(
        DbContextOptionsBuilder options,
        string connectionString,
        DatabaseProviderKind? provider = null)
    {
        switch (provider ?? Detect(connectionString))
        {
            case DatabaseProviderKind.Sqlite:
                options.UseSqlite(connectionString);
                break;
            case DatabaseProviderKind.PostgreSql:
                options.UseNpgsql(connectionString);
                break;
            default:
                options.UseSqlServer(connectionString);
                break;
        }

        // Incremental schema changes are applied via raw-SQL "ensure" patches in the
        // seeder rather than EF migrations, so ignore the pending-model-changes guard.
        options.ConfigureWarnings(warnings => warnings.Ignore(RelationalEventId.PendingModelChangesWarning));
    }

    private static bool LooksLikeSqlite(string connectionString)
    {
        var hasDataSource =
            connectionString.Contains("Data Source=", StringComparison.OrdinalIgnoreCase) ||
            connectionString.Contains("Filename=", StringComparison.OrdinalIgnoreCase);

        if (!hasDataSource || LooksLikeSqlServer(connectionString))
        {
            return false;
        }

        return connectionString.Contains(":memory:", StringComparison.OrdinalIgnoreCase)
            || connectionString.Contains(".db", StringComparison.OrdinalIgnoreCase)
            || connectionString.Contains("Mode=", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeSqlServer(string connectionString) =>
        connectionString.Contains("Initial Catalog=", StringComparison.OrdinalIgnoreCase)
        || connectionString.Contains("Server=", StringComparison.OrdinalIgnoreCase)
        || connectionString.Contains("Trusted_Connection=", StringComparison.OrdinalIgnoreCase)
        || connectionString.Contains("TrustServerCertificate=", StringComparison.OrdinalIgnoreCase)
        || connectionString.Contains("Integrated Security=", StringComparison.OrdinalIgnoreCase)
        || (connectionString.Contains("Data Source=", StringComparison.OrdinalIgnoreCase)
            && (connectionString.Contains("Database=", StringComparison.OrdinalIgnoreCase)
                || connectionString.Contains("User Id=", StringComparison.OrdinalIgnoreCase)
                || connectionString.Contains("User ID=", StringComparison.OrdinalIgnoreCase)));

    private static bool LooksLikePostgreSql(string connectionString) =>
        connectionString.Contains("Host=", StringComparison.OrdinalIgnoreCase)
        || (connectionString.Contains("Port=5432", StringComparison.OrdinalIgnoreCase)
            && connectionString.Contains("Username=", StringComparison.OrdinalIgnoreCase));
}
