using System.Reflection;
using AsyncMonolith.Scheduling;
using AsyncMonolith.Utilities;
using Example.Api.Counter;
using Example.Api.Orders;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Example.Api;

public class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        var connectionString =
            builder.Configuration.GetConnectionString("postgresdb")
            ?? throw new InvalidOperationException("Connection string 'postgresdb' is missing.");
        
        builder.Services.AddDbContext<ApplicationDbContext>(options =>
            options.UseNpgsql(connectionString));

        builder.Services.AddHealthChecks()
            .AddNpgSql(connectionString,
                name: "postgres",
                tags: ["ready"]);

        builder.Services.AddSingleton(TimeProvider.System);

        builder.Services.AddAsyncMonolith<ApplicationDbContext>(settings =>
        {
            settings.RegisterTypesFromAssembly(Assembly.GetExecutingAssembly());
            settings.AttemptDelay = TimeSpan.FromSeconds(10);
            settings.MaxAttempts = 5;
            settings.BusyPollInterval = TimeSpan.FromMilliseconds(10);
            settings.IdlePollInterval = TimeSpan.FromMilliseconds(100);
            settings.BatchSize = 10;
        });
        
        builder.Services.AddOpenTelemetry()
            .WithTracing(tracing =>
            {
                if (builder.Environment.IsDevelopment())
                {
                    tracing.SetSampler<AlwaysOnSampler>();
                }

                tracing.AddSource(AsyncMonolithInstrumentation.ActivitySourceName);
                tracing.AddConsoleExporter();
            })
            .ConfigureResource(r =>
                r.AddService("async_monolith.demo").Build());
        
        builder.Services.AddControllers();
        builder.Services.AddScoped<TotalValueService>();
        builder.Services.AddSingleton<IEmailSender, LoggingEmailSender>();
        builder.Services.AddSingleton<IWarehouseClient, FakeWarehouseClient>();

        // Blazor Server
        builder.Services.AddRazorComponents()
            .AddInteractiveServerComponents();

        var app = builder.Build();

        if (!app.Environment.IsDevelopment())
        {
            app.UseHttpsRedirection();
        }

        app.UseRouting();

        app.MapStaticAssets();
        app.UseAntiforgery();

        app.MapRazorComponents<AsyncMonolith.Web.Components.App>()
            .AddInteractiveServerRenderMode();

        app.MapControllers();

        app.MapHealthChecks("/health");
        app.MapHealthChecks("/ready", new()
        {
            Predicate = check => check.Tags.Contains("ready")
        });
        
        using (var scope = app.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider
                .GetRequiredService<ApplicationDbContext>();

            dbContext.Database.EnsureDeleted();
            dbContext.Database.EnsureCreated();

            var scheduler = scope.ServiceProvider
                .GetRequiredService<IScheduleService>();

            scheduler.Schedule(
                new ValueSubmitted { Value = 1 },
                "*/1 * * * * *",
                "UTC");

            // Safe to run at every startup, on every instance: it creates the schedule once and updates it after.
            scheduler.EnsureSchedule(new DailySalesSummaryDue(), "0 18 * * *", "UTC",
                tag: "daily-sales-summary").GetAwaiter().GetResult();

            dbContext.SaveChanges();
        }

        app.Run();
    }
}
