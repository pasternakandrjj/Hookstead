using System.Collections.Concurrent;
using System.Net;
using Hookstead.Api.Processing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Hookstead.Tests;

/// <summary>One PostgreSQL container for the whole test run; every API instance gets its own database unless told to share.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public string NewDatabase() =>
        new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = "hookstead_" + Guid.NewGuid().ToString("N")[..10] }.ConnectionString;

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}

[CollectionDefinition("postgres")]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>;

/// <summary>Records outgoing notifications and can fail the first N calls.</summary>
public sealed class FakeReceiver : HttpMessageHandler
{
    public ConcurrentQueue<(string Id, string Signature, string Body)> Received { get; } = new();
    public int FailFirst { get; set; }
    private int _calls;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _calls) <= FailFirst) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        Received.Enqueue((request.Headers.GetValues("Webhook-Id").Single(), request.Headers.GetValues("Hookstead-Signature").Single(), await request.Content!.ReadAsStringAsync(ct)));
        return new HttpResponseMessage(HttpStatusCode.OK);
    }
}

public sealed class ApiFactory(string connectionString, FakeReceiver? receiver = null, bool processing = true) : WebApplicationFactory<Program>
{
    public const string Secret = "whsec_test_secret_1234567890";
    public const string NotifySecret = "notify_secret_0987654321";
    public const string AdminKey = "admin-key-for-tests";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:Hookstead", connectionString);
        builder.UseSetting("Hookstead:StripeWebhookSecrets:0", Secret);
        builder.UseSetting("Hookstead:AdminApiKey", AdminKey);
        builder.UseSetting("Hookstead:MigrateOnStartup", "true");
        builder.UseSetting("Hookstead:Processing:Enabled", processing ? "true" : "false");
        builder.UseSetting("Hookstead:Processing:IdleDelay", "00:00:00.050");
        builder.UseSetting("Hookstead:Processing:BaseRetryDelay", "00:00:00.100");
        builder.UseSetting("Hookstead:Processing:MaxRetryDelay", "00:00:00.500");
        builder.UseSetting("Hookstead:Processing:MaxAttempts", "6");
        if (receiver is not null)
        {
            builder.UseSetting("Hookstead:Notifications:Url", "http://receiver.test/hooks");
            builder.UseSetting("Hookstead:Notifications:Secret", NotifySecret);
            builder.UseSetting("Hookstead:Notifications:MaxAttempts", "4");
            builder.ConfigureServices(s => s.AddHttpClient(OutboxDispatcher.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => receiver));
        }
    }
}
