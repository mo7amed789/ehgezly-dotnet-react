using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace EhGezly.Api.Data;

/// <summary>
/// Design-time factory for `dotnet ef` commands. Builds the model against a throwaway
/// SQLite file in the temp directory so migration scaffolding never opens or touches the
/// live database. EHGEZLY_DESIGN_CONNECTION may override it for explicit migrate scripts
/// (scripts\migrate-db.ps1), which is the only sanctioned way to point design-time tooling
/// at a real file; the override is echoed to stderr so it is never silent.
/// </summary>
public sealed class AppDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var overrideConnection = Environment.GetEnvironmentVariable("EHGEZLY_DESIGN_CONNECTION");
        string connection;
        if (!string.IsNullOrWhiteSpace(overrideConnection))
        {
            Console.Error.WriteLine(
                "EHGEZLY_DESIGN_CONNECTION is set: design-time tooling will use that database. " +
                "Unset it for pure model scaffolding.");
            connection = overrideConnection;
        }
        else
        {
            var placeholder = Path.Combine(Path.GetTempPath(),
                $"ehgezly-design-{Environment.ProcessId}.db");
            connection = $"Data Source={placeholder}";
        }
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        return new AppDbContext(options);
    }
}
