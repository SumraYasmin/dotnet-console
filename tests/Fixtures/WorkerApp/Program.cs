using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WorkerApp;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton<IClock, FixedClock>();
builder.Services.AddHostedService<Ticker>();

var host = builder.Build();
host.Run();
