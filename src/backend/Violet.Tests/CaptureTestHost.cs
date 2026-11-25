using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;
using Xunit;

namespace Violet.Tests;

/// <summary>Hosts the API on an ephemeral loopback port and cleans up the test's committed rows and files.</summary>
internal sealed class CaptureTestHost : IAsyncDisposable
{
    private readonly TestBlobDirectory directory;
    private readonly WebApplicationFactory<Program> factory;
    private readonly HttpClient client;
    private readonly List<string> hashes = [];
    private readonly List<Guid> collectionIds = [];
    private readonly Dictionary<string, SystemSetting> settings = [];

    /// <summary>Starts an opt-in local host against the explicitly selected test database.</summary>
    internal CaptureTestHost(Action<IServiceCollection>? configureServices = null)
    {
        Db = PostgresTestDatabase.CreateContext();
        directory = new TestBlobDirectory();
        factory = DevelopmentIngestionEndpointsTests.CreateFactory("Development", isEnabled: true,
            blobRoot: directory.Path, connectionString: Environment.GetEnvironmentVariable("VIOLET_TEST_POSTGRES"));
        if (configureServices is not null)
        {
            factory = factory.WithWebHostBuilder(builder => builder.ConfigureServices(configureServices));
        }
        factory.UseKestrel(0);
        client = factory.CreateClient();
    }

    /// <summary>Observes committed metadata through an independent connection.</summary>
    internal VioletDbContext Db { get; }

    /// <summary>Unique URL prefix for this test's item identities.</summary>
    internal string BaseUrl { get; } = $"https://example.test/{Guid.NewGuid():N}";

    /// <summary>Stops the test on cancellation.</summary>
    internal CancellationToken Token { get; } = TestContext.Current.CancellationToken;

    /// <summary>The private blob store shared by this host and retention tests.</summary>
    internal ContentAddressedBlobStore Blobs => directory.OpenStore();

    /// <summary>Starts a host with the worker enabled against this host's database and blob root.</summary>
    internal WebApplicationFactory<Program> CreateWorkerHost() => DevelopmentIngestionEndpointsTests.CreateFactory("Development", isEnabled: true,
        blobRoot: directory.Path, connectionString: Environment.GetEnvironmentVariable("VIOLET_TEST_POSTGRES"), isRetentionEnabled: true);

    /// <summary>Sends a request to an API route and checks its response status.</summary>
    internal async Task VerifyAsync(HttpMethod method, string path, HttpStatusCode status, object? value = null)
    {
        using var response = await SendAsync(method, path, value);
        Assert.True(status == response.StatusCode, $"Expected {status}; received {response.StatusCode}: {await response.Content.ReadAsStringAsync(Token)}");
    }

    /// <summary>Reads a response from an API route, optionally sending JSON.</summary>
    internal async Task<T> ReadAsync<T>(HttpMethod method, string path, HttpStatusCode status, object? value = null)
    {
        using var response = await SendAsync(method, path, value);
        Assert.True(status == response.StatusCode, $"Expected {status}; received {response.StatusCode}: {await response.Content.ReadAsStringAsync(Token)}");
        return Assert.IsType<T>(await response.Content.ReadFromJsonAsync<T>(Token));
    }

    /// <summary>Registers a created collection for cleanup.</summary>
    internal void TrackCollection(Guid id) => collectionIds.Add(id);

    /// <summary>Sends an HTTP request with an optional JSON body.</summary>
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? value)
    {
        using var request = new HttpRequestMessage(method, path) { Content = value is null ? null : JsonContent.Create(value) };
        return await client.SendAsync(request, Token);
    }

    /// <summary>Posts JSON and reads the successful response.</summary>
    internal async Task<T> PostAsync<T>(string route, object request)
    {
        return await ReadAsync<T>(HttpMethod.Post, $"/api/ingest/{route}", HttpStatusCode.OK, request);
    }

    /// <summary>Posts JSON and checks the rejection status.</summary>
    internal async Task ExpectAsync(string route, object request, HttpStatusCode status)
    {
        await VerifyAsync(HttpMethod.Post, $"/api/ingest/{route}", status, request);
    }

    /// <summary>Commits a setting for the test HTTP host to read.</summary>
    internal async Task SetSettingAsync<T>(string key, T value)
    {
        if (!settings.TryGetValue(key, out var setting))
        {
            setting = new SystemSetting { Key = key, Value = JsonSerializer.SerializeToElement(value) };
            Db.SystemSettings.Add(setting);
            settings.Add(key, setting);
        }
        else
        {
            setting.Value = JsonSerializer.SerializeToElement(value);
        }
        await Db.SaveChangesAsync(Token);
    }

    /// <summary>Creates an image whose pixels and digest are private to this test.</summary>
    internal async Task<(byte[] Bytes, string Sha256)> MakePngAsync()
    {
        using var image = new Image<Rgba32>(48, 24);
        var salt = RandomNumberGenerator.GetBytes(48);
        image.ProcessPixelRows(accessor =>
        {
            for (var y = 0; y < accessor.Height; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (var x = 0; x < row.Length; x++)
                {
                    row[x] = new Rgba32(salt[x], (byte)(y * 10), salt[(x + y) % salt.Length]);
                }
            }
        });
        using var stream = new MemoryStream();
        await image.SaveAsync(stream, new PngEncoder(), Token);
        var bytes = stream.ToArray();
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        hashes.Add(hash);
        return (bytes, hash);
    }

    /// <summary>Reads item metadata fresh after an HTTP write.</summary>
    internal Task<Item> ItemAsync(Guid id) => Db.Items.AsNoTracking().SingleAsync(item => item.Id == id, Token);

    /// <summary>Checks which shared assets the capture links.</summary>
    internal Task<ItemAsset[]> LinksAsync(Guid id) => Db.ItemAssets.AsNoTracking().Where(link => link.ItemId == id).ToArrayAsync(Token);

    /// <summary>Lists the files stored by this test host.</summary>
    internal string[] Files() => Directory.GetFiles(directory.Path, "*", SearchOption.AllDirectories);

    /// <summary>Reads a stored blob through the public verification API.</summary>
    internal async Task<byte[]> ReadBlobAsync(string hash, BlobEncoding encoding = BlobEncoding.Raw)
    {
        using var content = new MemoryStream();
        await directory.OpenStore().CopyToAsync(hash, content, encoding, Token);
        return content.ToArray();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        await factory.DisposeAsync();
        await using var db = Db;
        using (directory)
        {
            await db.Items.Where(item => item.CanonicalUrl!.StartsWith(BaseUrl)).ExecuteDeleteAsync();
            await db.Assets.Where(asset => hashes.Contains(asset.Sha256)).ExecuteDeleteAsync();
            await db.Collections.Where(collection => collectionIds.Contains(collection.Id)).ExecuteDeleteAsync();
            await db.Tags.Where(tag => tag.Name.StartsWith(BaseUrl)).ExecuteDeleteAsync();
            var keys = settings.Keys.ToArray();
            await db.SystemSettings.Where(setting => keys.Contains(setting.Key)).ExecuteDeleteAsync();
        }
    }
}
