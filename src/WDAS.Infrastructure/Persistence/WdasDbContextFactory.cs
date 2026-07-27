using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace WDAS.Infrastructure.Persistence;

public class WdasDbContextFactory : IDesignTimeDbContextFactory<WdasDbContext>
{
    public WdasDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("WDAS_CONNECTION_STRING")
            ?? "Server=localhost;Database=DocumentManagementSystem;Trusted_Connection=True;TrustServerCertificate=True;";

        var optionsBuilder = new DbContextOptionsBuilder<WdasDbContext>();
        DatabaseConnection.ConfigureDbContext(
            optionsBuilder,
            connectionString,
            DatabaseConnection.Detect(connectionString));
        return new WdasDbContext(optionsBuilder.Options);
    }
}
