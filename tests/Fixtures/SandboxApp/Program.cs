// Fixture for --sandbox edge cases: a retrying execution strategy (in Production), a service
// that manages its own transaction, and a context factory registered next to the DbContext
// (scoped, like real apps that register both).
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

var builder = WebApplication.CreateBuilder(args);
var retry = builder.Configuration.GetValue<bool>("Retry");
void Configure(DbContextOptionsBuilder o) => o.UseSqlite(builder.Configuration.GetConnectionString("Default"),
    sqlite => { if (retry) sqlite.ExecutionStrategy(d => new RetryingStrategy(d)); });
builder.Services.AddDbContext<ShopDb>(Configure);
builder.Services.AddDbContextFactory<ShopDb>(Configure, ServiceLifetime.Scoped);
builder.Services.AddScoped<ItemImporter>();
builder.Services.AddScoped<FactoryImporter>();

var app = builder.Build();
app.Run();

public class Item
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}

public class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
{
    public DbSet<Item> Items => Set<Item>();
}

/// <summary>Like EnableRetryOnFailure on SQL Server.</summary>
public class RetryingStrategy(ExecutionStrategyDependencies dependencies) : ExecutionStrategy(dependencies, 3, TimeSpan.FromSeconds(1))
{
    protected override bool ShouldRetryOn(Exception exception) => false;
}

/// <summary>Like services that make their own short-lived context with IDbContextFactory.</summary>
public class FactoryImporter(IDbContextFactory<ShopDb> factory)
{
    public int Import(string name)
    {
        using var db = factory.CreateDbContext();
        db.Items.Add(new Item { Name = name });
        return db.SaveChanges();
    }
}

public class ItemImporter(ShopDb db)
{
    public int Import(string name)
    {
        using var transaction = db.Database.BeginTransaction();
        db.Items.Add(new Item { Name = name });
        var saved = db.SaveChanges();
        transaction.Commit();
        return saved;
    }
}
