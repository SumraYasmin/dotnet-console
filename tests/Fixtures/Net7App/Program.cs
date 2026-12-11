using Microsoft.EntityFrameworkCore;
using SampleApp.Data;
using SampleApp.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<AppDbContext>(o =>
    o.UseSqlite(builder.Configuration.GetConnectionString("Default")));
builder.Services.AddScoped<IGreeter, Greeter>();

var app = builder.Build();

// `dotnet console` stops Main at Build() above, so nothing below runs inside the console.
using (var scope = app.Services.CreateScope())
{
    scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
}

app.MapGet("/", (AppDbContext db) => db.Users.Select(u => new { u.Id, u.Name }).ToList());

app.Run();
