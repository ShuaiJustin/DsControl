using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace DsControl.Infrastructure.Persistence;

public sealed class DsControlDbContextFactory : IDesignTimeDbContextFactory<DsControlDbContext>
{
    public DsControlDbContext CreateDbContext(string[] args)
    {
        var designDirectory = Path.Combine(Path.GetTempPath(), "DsControl");
        Directory.CreateDirectory(designDirectory);
        var databasePath = Path.Combine(designDirectory, "design.db");
        var options = new DbContextOptionsBuilder<DsControlDbContext>()
            .UseSqlite($"Data Source={databasePath}")
            .Options;
        return new DsControlDbContext(options);
    }
}
