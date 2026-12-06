using CougarConnect.Data;
using CougarConnect.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CougarConnect.Tests.IntegrationTests;

/// <summary>Collects log entries so a test can assert what the app logged while starting.</summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public List<(LogLevel Level, string Message)> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(CapturingLoggerProvider owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (owner.Entries)
            {
                owner.Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}

/// <summary>Real Npgsql provider pointed at a port nothing listens on, so Migrate() throws.</summary>
public class UnreachableDatabaseFactory : CustomWebApplicationFactory
{
    internal CapturingLoggerProvider Logs { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<ILoggerProvider>(Logs);

            var descriptor = services.Single(d => d.ServiceType == typeof(DbContextOptions<ApplicationDbContext>));
            services.Remove(descriptor);
            services.AddDbContext<ApplicationDbContext>(options =>
                options.UseNpgsql("Host=127.0.0.1;Port=1;Database=x;Username=u;Password=p;Timeout=2"));
        });
    }
}

/// <summary>Migrations are skipped (in-memory), but demo seeding is on and cannot run.</summary>
public class FailingSeedFactory : CustomWebApplicationFactory
{
    internal CapturingLoggerProvider Logs { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["DemoData:Seed"] = "true" }));
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<ILoggerProvider>(Logs);

            // The seeder resolves SupabaseService; without it SeedAsync throws before touching anything.
            foreach (var d in services.Where(d => d.ServiceType == typeof(SupabaseService)).ToList())
            {
                services.Remove(d);
            }
        });
    }
}

public class StartupResilienceTests
{
    [Fact]
    public async Task UnreachableDatabase_AppStillStarts_AndLogsMigrationFailure()
    {
        using var factory = new UnreachableDatabaseFactory();
        var client = factory.CreateClient();

        var response = await client.GetAsync("/Account/Login");

        Assert.True(response.IsSuccessStatusCode, $"App should serve pages without a database, got {(int)response.StatusCode}.");
        var critical = Assert.Single(factory.Logs.Entries, e => e.Level == LogLevel.Critical);
        Assert.Contains("migrations failed", critical.Message);
    }

    [Fact]
    public async Task FailingDemoSeed_AppStillStarts_AndLogsSeedingFailure()
    {
        using var factory = new FailingSeedFactory();
        var client = factory.CreateClient();

        var response = await client.GetAsync("/Account/Login");

        Assert.True(response.IsSuccessStatusCode, $"App should start when seeding fails, got {(int)response.StatusCode}.");
        var critical = Assert.Single(factory.Logs.Entries, e => e.Level == LogLevel.Critical);
        Assert.Contains("seeding failed", critical.Message);
    }
}

public class NotFoundPageTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public NotFoundPageTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task UnknownUrl_Returns404_WithFriendlyPage()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/nope");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("Page not found", body);
    }

    [Fact]
    public async Task PostToUnknownUrl_Stays404()
    {
        var client = _factory.CreateClient();

        // Re-executing a POST against /not-found would be rejected by antiforgery (400).
        var response = await client.PostAsync("/nope", new FormUrlEncodedContent(new Dictionary<string, string>()));

        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task ProtectedPage_StillRedirectsAnonymousUsers()
    {
        var client = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        var response = await client.GetAsync("/Account/Manage");

        Assert.True((int)response.StatusCode is >= 300 and < 400,
            $"Expected a redirect to login for an anonymous user, got {(int)response.StatusCode}.");
    }

    [Fact]
    public async Task Non404ErrorStatus_IsNotRewrittenToTheNotFoundPage()
    {
        var client = _factory.CreateClient();

        // This endpoint only accepts POST, so a GET is answered with 405 and an empty body:
        // exactly the response a "re-execute every error" rule would wrongly turn into the
        // 404 page (the re-executed request is also a GET, which /not-found does serve).
        var response = await client.GetAsync("/Account/Manage/DownloadPersonalData");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(System.Net.HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.DoesNotContain("Page not found", body);
    }
}
