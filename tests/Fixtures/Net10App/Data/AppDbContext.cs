using Microsoft.EntityFrameworkCore;
using SampleApp.Models;

namespace SampleApp.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Post> Posts => Set<Post>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        model.Entity<User>().HasData(
            new User { Id = 1, Email = "ada@example.com", Name = "Ada", CreatedAt = at },
            new User { Id = 2, Email = "linus@example.com", Name = "Linus", CreatedAt = at });
        model.Entity<Post>().HasData(
            new Post { Id = 1, Title = "Hello world", Published = true, UserId = 1 },
            new Post { Id = 2, Title = "Draft", Published = false, UserId = 1 });
    }
}
