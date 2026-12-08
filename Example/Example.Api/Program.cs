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
        // The message browser in AsyncMonolith.Web works with any DbContext that maps AsyncMonolith's tables.
        builder.Services.AddScoped<DbContext>(sp => sp.GetRequiredService<ApplicationDbContext>());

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

        // Demo only: the message browser shows every payload in full and has no authentication, so it is only
        // mapped in Development. Payloads often hold personal data; an admin view in a real app needs
        // authentication (for example .RequireAuthorization()).
        if (app.Environment.IsDevelopment())
        {
            app.MapRazorComponents<AsyncMonolith.Web.Components.App>()
                .AddInteractiveServerRenderMode();
        }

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

            // Applies the migrations in Migrations/, as you would with AsyncMonolith's tables in your own app
            // (add a migration when you upgrade AsyncMonolith). It never deletes data.
            dbContext.Database.Migrate();

            var scheduler = scope.ServiceProvider
                .GetRequiredService<IScheduleService>();

            // EnsureSchedule, not Schedule: the database is kept between runs, and Schedule would add another
            // schedule every time the app starts.
            scheduler.EnsureSchedule(new ValueSubmitted { Value = 1 }, "*/1 * * * * *", "UTC",
                tag: "submit-value-every-second").GetAwaiter().GetResult();

            // Safe to run at every startup, on every instance: it creates the schedule once and updates it after.
            scheduler.EnsureSchedule(new DailySalesSummaryDue(), "0 18 * * *", "UTC",
                tag: "daily-sales-summary").GetAwaiter().GetResult();

            dbContext.SaveChanges();
        }

        app.Run();
    }
}
