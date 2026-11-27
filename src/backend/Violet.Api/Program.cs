using Microsoft.EntityFrameworkCore;
using Violet.Api;
using Violet.Infrastructure.Authentication;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Curation;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.Library;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;
using Violet.Infrastructure.Retention;
using Violet.Infrastructure.Search;
using Violet.Infrastructure.UrlCapture;

var builder = WebApplication.CreateBuilder(args);
// The built-in request start and finish messages include the full query string.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Services.AddHealthChecks();
builder.Services.AddDbContext<VioletDbContext>(options => options.UseNpgsql(
    builder.Configuration.GetConnectionString("Violet"), postgres => postgres.UseVector()));
builder.Services.AddSingleton(services => new OwnerBootstrapAccess(services.GetRequiredService<IConfiguration>()));
builder.Services.AddScoped<OwnerBootstrapService>();
builder.Services.AddHostedService<OwnerBootstrapSeeder>();
builder.Services.AddOwnerAuth();
builder.Services.AddSingleton<SignedResourceLinks>();
builder.Services.AddSingleton(services => new ContentAddressedBlobStore(
    services.GetRequiredService<IConfiguration>()["Ingestion:BlobRoot"] is { } root && Path.IsPathFullyQualified(root)
        ? root : throw new InvalidOperationException("Set Ingestion:BlobRoot to an absolute path to a trusted blob directory.")));
builder.Services.AddScoped<BlobReferenceStore>();
builder.Services.AddScoped<CaptureMediaStore>();
builder.Services.AddScoped<CaptureService>();
builder.Services.AddScoped<CaptureSettingsStore>();
builder.Services.AddBareUrlCapture(builder.Configuration["Renderer:BaseUrl"]);
builder.Services.AddScoped<CurationService>();
builder.Services.AddScoped<LexicalSearch>();
builder.Services.AddScoped<HybridSearch>();
builder.Services.AddScoped<ImageSearch>();
builder.Services.AddScoped<LibraryBrowser>();
builder.Services.AddScoped<DeepTextSearch>();
builder.Services.AddSingleton(services => new HybridSearchOptions(key => services.GetRequiredService<IConfiguration>()[$"HybridSearch:{key}"]));
builder.Services.AddSingleton(services => new LocalEnrichmentModels(
    services.GetRequiredService<IConfiguration>()["LocalEnrichment:ModelDirectory"],
    services.GetRequiredService<ILogger<LocalEnrichmentModels>>()));
builder.Services.AddScoped<LocalVisualSearch>();
builder.Services.AddKeyedScoped<IEnrichmentPassHandler>(EnrichmentPass.Local, (services, _) => new LocalEnrichmentPass(
    services.GetRequiredService<VioletDbContext>(),
    services.ResolveConfiguredBlobStore(),
    services.GetRequiredService<LocalEnrichmentModels>()));
builder.Services.AddDeepEnrichment();
builder.Services.AddSingleton<LibraryEvents>();
builder.Services.AddScoped<EnrichmentQueue>();
builder.Services.AddHostedService<EnrichmentWorker>();
builder.Services.AddScoped<ItemDeletion>();
builder.Services.AddScoped<StreamRetentionReaper>();
builder.Services.AddHostedService<StreamRetentionWorker>();
builder.Services.AddTelegramBot();

var app = builder.Build();
_ = app.Services.GetRequiredService<DeepEnrichmentSettings>();
_ = app.Services.GetRequiredService<HybridSearchOptions>();
app.MapOwnerBootstrap();
app.MapOwnerAuth();
app.MapSignedResourceReads();
app.MapWorkspaceReads();
app.MapLocalDevelopmentEndpoints();
app.MapDeviceCapture();
// Liveness only. Database startup and migrations are checked separately by Compose.
app.MapHealthChecks("/api/health");
app.UseSpa();
app.Run();

/// <summary>
/// Exposes the minimal API entry point so <c>WebApplicationFactory</c> can host it in tests.
/// </summary>
public partial class Program;
