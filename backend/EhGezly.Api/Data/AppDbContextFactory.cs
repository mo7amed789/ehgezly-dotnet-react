using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace EhGezly.Api.Data;

/// <summary>
/// Design-time factory for `dotnet ef` commands (Round 3 Task C). It builds the model against
/// a throwaway SQLite connection string so migration scaffolding never opens or touches the live
/// development database. The SQLite provider is the migration baseline provider.
/// </summary>
public sealed class AppDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("EHGEZLY_DESIGN_CONNECTION")
            ?? "Data Source=ehgezly-design-placeholder.db";
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        return new AppDbContext(options);
    }
}
