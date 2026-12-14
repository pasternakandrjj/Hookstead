using Hookstead.Api;
using Hookstead.Api.Data;
using Hookstead.Api.Processing;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOptions<HooksteadOptions>()
    .Bind(builder.Configuration.GetSection(HooksteadOptions.Section))
    .Validate(o => o.StripeWebhookSecrets.Count > 0 && o.StripeWebhookSecrets.All(s => s.Length >= 16),
        "Set Hookstead:StripeWebhookSecrets (at least one secret of 16+ characters).")
    .ValidateOnStart();

builder.Services.AddDbContext<HooksteadDb>(o => o
    .UseNpgsql(builder.Configuration.GetConnectionString("Hookstead"))
    .UseSnakeCaseNamingConvention());

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpClient(OutboxDispatcher.HttpClientName);
builder.Services.AddSingleton<InboxProcessor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<InboxProcessor>());
builder.Services.AddSingleton<OutboxDispatcher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<OutboxDispatcher>());
builder.Services.AddProblemDetails();
builder.Services.AddHealthChecks().AddDbContextCheck<HooksteadDb>();

var app = builder.Build();

if (app.Configuration.GetValue<bool>("Hookstead:MigrateOnStartup"))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<HooksteadDb>().Database.MigrateAsync();
}

app.UseExceptionHandler();
app.MapHealthChecks("/health");
Endpoints.Map(app);

await app.RunAsync();

public partial class Program;
