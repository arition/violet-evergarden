using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Pgvector;
using Pgvector.EntityFrameworkCore;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;
using Xunit;

namespace Violet.Tests;

/// <summary>Tests the migrated schema on an explicitly selected disposable database.</summary>
public sealed class VioletDbContextTests
{
    /// <summary>Round-trips initial credentials and settings while rejecting a second owner.</summary>
    [Fact]
    public async Task StoresOwnerCredentialsAndSettingsForOneOwner()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = PostgresTestDatabase.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var owner = new OwnerAccount { PasswordHash = "test-password-hash", CreatedAt = now };
        var session = new Session
        {
            TokenHash = new byte[32],
            CreatedAt = now,
            ExpiresAt = now.AddHours(1),
        };
        var device = new DeviceToken
        {
            Name = "Test browser",
            TokenHash = new byte[32],
            Scopes = ["capture"],
            CreatedAt = now,
        };
        db.AddRange(owner, session, device, new SystemSetting { Key = "stream_ttl_days", Value = JsonSerializer.SerializeToElement(14) });
        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();

        Assert.Equal(owner.PasswordHash, (await db.OwnerAccounts.SingleAsync(cancellationToken)).PasswordHash);
        Assert.Equal(session.TokenHash, (await db.Sessions.SingleAsync(row => row.Id == session.Id, cancellationToken)).TokenHash);
        Assert.Equal(device.Scopes, (await db.DeviceTokens.SingleAsync(row => row.Id == device.Id, cancellationToken)).Scopes);
        Assert.Equal(14, (await db.SystemSettings.SingleAsync(row => row.Key == "stream_ttl_days", cancellationToken)).Value.GetInt32());

        db.Add(new OwnerAccount { Id = 2, PasswordHash = "another-test-hash", CreatedAt = now });
        await AssertRejectedAsync(db, PostgresErrorCodes.CheckViolation, cancellationToken);
    }

    /// <summary>Defaults search query sharing to off and requires a configured embedding provider when enabled.</summary>
    [Fact]
    public async Task SendingSearchQueriesRequiresAnEmbeddingProvider()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = PostgresTestDatabase.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var settings = new DeepProviderSettings
        {
            Revision = 1,
            UpdatedAt = DateTimeOffset.UnixEpoch,
            EmbeddingsBaseUrl = "https://embeddings.example/v1",
            EmbeddingsModel = "test-model",
            EmbeddingsDimensions = 768,
        };
        db.DeepProviderSettings.Add(settings);
        await db.SaveChangesAsync(cancellationToken);
        Assert.False((await db.DeepProviderSettings.AsNoTracking().SingleAsync(cancellationToken)).EmbeddingsSendSearchQueries);

        settings.EmbeddingsSendSearchQueries = true;
        await db.SaveChangesAsync(cancellationToken);
        Assert.True((await db.DeepProviderSettings.AsNoTracking().SingleAsync(cancellationToken)).EmbeddingsSendSearchQueries);

        settings.EmbeddingsBaseUrl = null;
        settings.EmbeddingsModel = null;
        settings.EmbeddingsDimensions = null;
        await AssertRejectedAsync(db, PostgresErrorCodes.CheckViolation, cancellationToken);
    }

    /// <summary>Round-trips a pending pairing challenge and paired owner while rejecting a second row.</summary>
    [Fact]
    public async Task StoresTelegramBotPairingForOneBot()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = PostgresTestDatabase.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = DateTimeOffset.UnixEpoch;
        var settings = new TelegramBotSettings { Revision = 1, UpdatedAt = now };
        db.TelegramBotSettings.Add(settings);
        await db.SaveChangesAsync(cancellationToken);

        settings.ProtectedBotToken = [1, 2, 3];
        settings.BotId = 5_000_000_001;
        settings.BotUsername = "violet_test_bot";
        settings.PairingCodeHash = RandomNumberGenerator.GetBytes(SHA256.HashSizeInBytes);
        settings.PairingExpiresAt = now.AddMinutes(5);
        settings.Revision++;
        settings.UpdatedAt = now.AddSeconds(1);
        await db.SaveChangesAsync(cancellationToken);

        var pending = await db.TelegramBotSettings.AsNoTracking().SingleAsync(cancellationToken);
        Assert.Equal(TelegramBotSettings.SingletonId, pending.Id);
        Assert.Equal(settings.ProtectedBotToken, pending.ProtectedBotToken);
        Assert.Equal(settings.BotId, pending.BotId);
        Assert.Equal(settings.BotUsername, pending.BotUsername);
        Assert.Equal(settings.PairingCodeHash, pending.PairingCodeHash);
        Assert.Equal(settings.PairingExpiresAt, pending.PairingExpiresAt);
        Assert.Null(pending.OwnerUserId);

        settings.OwnerUserId = 6_000_000_002;
        settings.OwnerDisplayName = "@owner";
        settings.OwnerPairedAt = now.AddMinutes(1);
        settings.PairingCodeHash = null;
        settings.PairingExpiresAt = null;
        settings.Revision++;
        settings.UpdatedAt = now.AddMinutes(1);
        await db.SaveChangesAsync(cancellationToken);

        var paired = await db.TelegramBotSettings.AsNoTracking().SingleAsync(cancellationToken);
        Assert.Equal(settings.BotId, paired.BotId);
        Assert.Equal(settings.OwnerUserId, paired.OwnerUserId);
        Assert.Equal(settings.OwnerDisplayName, paired.OwnerDisplayName);
        Assert.Equal(settings.OwnerPairedAt, paired.OwnerPairedAt);
        Assert.Null(paired.PairingCodeHash);
        Assert.Null(paired.PairingExpiresAt);
        Assert.Equal(3, paired.Revision);
        Assert.Equal(settings.UpdatedAt, paired.UpdatedAt);

        db.ChangeTracker.Clear();
        db.Add(new TelegramBotSettings { Revision = 1, UpdatedAt = now });
        await AssertRejectedAsync(db, PostgresErrorCodes.UniqueViolation, cancellationToken);
    }

    /// <summary>Rejects a non-singleton ID, nonpositive revisions, incomplete bot credentials, and invalid owners.</summary>
    [Theory]
    [InlineData(2, 1, false, null, null)]
    [InlineData(1, 0, false, null, null)]
    [InlineData(1, -1, false, null, null)]
    [InlineData(1, 1, true, null, null)]
    [InlineData(1, 1, false, 42L, null)]
    [InlineData(1, 1, false, null, 7L)]
    [InlineData(1, 1, true, 42L, 0L)]
    [InlineData(1, 1, true, 42L, -1L)]
    public Task RejectsInvalidTelegramBotSettings(int id, long revision, bool hasProtectedToken, long? botId, long? ownerUserId) =>
        AssertCheckViolationAsync(new TelegramBotSettings
        {
            Id = id,
            Revision = revision,
            ProtectedBotToken = hasProtectedToken ? [1] : null,
            BotId = botId,
            OwnerUserId = ownerUserId,
            UpdatedAt = DateTimeOffset.UnixEpoch,
        });

    /// <summary>Requires a configured bot, a 32-byte code digest, and an expiry on pending pairing challenges.</summary>
    [Theory]
    [InlineData(false, SHA256.HashSizeInBytes, true)]
    [InlineData(true, null, true)]
    [InlineData(true, SHA256.HashSizeInBytes, false)]
    [InlineData(true, SHA256.HashSizeInBytes - 1, true)]
    [InlineData(true, SHA256.HashSizeInBytes + 1, true)]
    public Task RejectsInvalidTelegramPairingChallenge(bool hasBot, int? codeHashLengthBytes, bool hasExpiry) =>
        AssertCheckViolationAsync(new TelegramBotSettings
        {
            Revision = 1,
            ProtectedBotToken = hasBot ? [1] : null,
            BotId = hasBot ? 42 : null,
            PairingCodeHash = codeHashLengthBytes is int length ? new byte[length] : null,
            PairingExpiresAt = hasExpiry ? DateTimeOffset.UnixEpoch.AddMinutes(5) : null,
            UpdatedAt = DateTimeOffset.UnixEpoch,
        });

    /// <summary>Checks capture expiry, asset reuse, and protection of media still in use.</summary>
    [Fact]
    public async Task KeepsSharedAssetAfterDeletingStreamCapture()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = PostgresTestDatabase.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var asset = CreateAsset();
        var page = new Item
        {
            Id = Guid.NewGuid(),
            Kind = ItemKind.Webpage,
            Tier = StorageTier.Stream,
            CapturedAt = now,
            ExpiresAt = now.AddDays(1),
            Url = "https://example.org/article",
        };
        var image = new Item
        {
            Id = Guid.NewGuid(),
            Kind = ItemKind.Image,
            Tier = StorageTier.Vault,
            CapturedAt = now,
            SourcePageUrl = page.Url,
            PrimaryAssetId = asset.Id,
        };
        var localJob = new EnrichmentJob
        {
            Pass = EnrichmentPass.Local,
            AssetId = asset.Id,
            CreatedAt = now,
            AvailableAt = now,
        };
        db.AddRange(asset, page, image, localJob,
            new ItemAsset { ItemId = page.Id, AssetId = asset.Id, Role = AssetRole.Embedded },
            new ItemAsset { ItemId = image.Id, AssetId = asset.Id, Role = AssetRole.Primary });
        await db.SaveChangesAsync(cancellationToken);

        db.Add(new Item { Kind = ItemKind.Webpage, Tier = StorageTier.Stream, CapturedAt = now });
        await AssertRejectedAsync(db, PostgresErrorCodes.CheckViolation, cancellationToken);
        db.ChangeTracker.Clear();

        db.Remove(page);
        await db.SaveChangesAsync(cancellationToken);
        Assert.False(await db.ItemAssets.AnyAsync(link => link.ItemId == page.Id, cancellationToken));
        Assert.Equal(asset.Id, (await db.Items.SingleAsync(item => item.Id == image.Id, cancellationToken)).PrimaryAssetId);
        Assert.True(await db.ItemAssets.AnyAsync(link => link.ItemId == image.Id && link.AssetId == asset.Id, cancellationToken));
        Assert.True(await db.Assets.AnyAsync(row => row.Id == asset.Id, cancellationToken));
        Assert.True(await db.EnrichmentJobs.AnyAsync(row => row.Id == localJob.Id && row.AssetId == asset.Id, cancellationToken));

        db.ChangeTracker.Clear();
        db.Remove(asset);
        await AssertRejectedAsync(db, PostgresErrorCodes.ForeignKeyViolation, cancellationToken);
    }

    /// <summary>Queues existing assets and Vault items on upgrade without replacing an existing job identity.</summary>
    [Fact]
    public async Task DurableEnrichmentMigrationBackfillsExistingCapturesAndRecoversLegacyJobs()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await OwnerBootstrapTestDatabase.CreateAsync("20261125072634_OwnerWebAuthentication");
        await using var db = fixture.CreateContext();
        var asset = CreateAsset();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var existingJob = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO assets (id, sha256, mime_type, width, height, byte_size)
            VALUES ({asset.Id}, {asset.Sha256}, {asset.MimeType}, {asset.Width}, {asset.Height}, {asset.ByteSize});
            INSERT INTO items (id, kind, tier, is_favorite, captured_at) VALUES
                ({first}, 'Webpage', 'Vault', false, statement_timestamp()),
                ({second}, 'Webpage', 'Vault', false, statement_timestamp());
            INSERT INTO enrichment_jobs (id, pass, item_id, state, attempt_count, created_at, available_at)
            VALUES ({existingJob}, 'Deep', {first}, 'Running', 1, statement_timestamp(), statement_timestamp());
            """, cancellationToken);

        await db.Database.MigrateAsync(cancellationToken);
        var jobs = await db.EnrichmentJobs.ToArrayAsync(cancellationToken);
        Assert.Equal(3, jobs.Length);
        Assert.All(jobs, job => Assert.Equal(EnrichmentJobState.Pending, job.State));
        Assert.Equal(asset.Id, Assert.Single(jobs, job => job.Pass == EnrichmentPass.Local).AssetId);
        Assert.Equal(existingJob, Assert.Single(jobs, job => job.ItemId == first).Id);
        Assert.Single(jobs, job => job.ItemId == second);
    }

    /// <summary>Checks that accepting an AI tag can retain its origin and that collections share item identities.</summary>
    [Fact]
    public async Task KeepsTagProvenanceDistinctAcrossCollectionMemberships()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = PostgresTestDatabase.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var item = CreateVaultPage();
        var tag = new Tag { Id = Guid.NewGuid(), Name = $"tag-{Guid.NewGuid():N}" };
        var reference = new Collection { Id = Guid.NewGuid(), Name = "Reference", CreatedAt = item.CapturedAt };
        var inspiration = new Collection { Id = Guid.NewGuid(), Name = "Inspiration", CreatedAt = item.CapturedAt };
        db.AddRange(item, tag, reference, inspiration,
            new ItemTag { ItemId = item.Id, TagId = tag.Id, Source = TagSource.Ai },
            new ItemTag { ItemId = item.Id, TagId = tag.Id, Source = TagSource.Manual },
            new CollectionItem { ItemId = item.Id, CollectionId = reference.Id },
            new CollectionItem { ItemId = item.Id, CollectionId = inspiration.Id });
        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();

        var sources = await db.ItemTags.Where(row => row.ItemId == item.Id && row.TagId == tag.Id)
            .Select(row => row.Source).ToListAsync(cancellationToken);
        Assert.Contains(TagSource.Manual, sources);
        Assert.Contains(TagSource.Ai, sources);
        var collectionIds = await db.CollectionItems.Where(row => row.ItemId == item.Id)
            .Select(row => row.CollectionId).ToListAsync(cancellationToken);
        Assert.Contains(reference.Id, collectionIds);
        Assert.Contains(inspiration.Id, collectionIds);
    }

    /// <summary>Finds fresh metadata and derived text with PostgreSQL full-text queries.</summary>
    [Fact]
    public async Task FindsCaptureMetadataAndEnrichedTextWhenSaved()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = PostgresTestDatabase.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var item = CreateVaultPage();
        item.Title = "Iridescent architecture";
        item.Notes = "Glass texture";
        var asset = CreateAsset();
        var tag = new Tag { Name = $"inspiration {Guid.NewGuid():N}" };
        db.AddRange(item, asset, tag);
        await db.SaveChangesAsync(cancellationToken);
        asset.OcrText = "Exhibition catalogue";
        asset.VlmCaption = "A drawing of a pavilion";
        await db.SaveChangesAsync(cancellationToken);

        Assert.True(await db.Items.AnyAsync(row => row.Id == item.Id &&
            EF.Property<NpgsqlTsVector>(row, VioletDbContext.SearchVectorPropertyName)
                .Matches(EF.Functions.WebSearchToTsQuery("simple", "iridescent texture")), cancellationToken));
        Assert.True(await db.Assets.AnyAsync(row => row.Id == asset.Id &&
            EF.Property<NpgsqlTsVector>(row, VioletDbContext.SearchVectorPropertyName)
                .Matches(EF.Functions.WebSearchToTsQuery("simple", "exhibition pavilion")), cancellationToken));
        Assert.True(await db.Tags.AnyAsync(row => row.Id == tag.Id &&
            EF.Property<NpgsqlTsVector>(row, VioletDbContext.SearchVectorPropertyName)
                .Matches(EF.Functions.WebSearchToTsQuery("simple", "inspiration")), cancellationToken));
    }

    /// <summary>Queries a local visual vector and stores differently sized vectors for the same chunk.</summary>
    [Fact]
    public async Task PersistsFixedLocalVectorAndVariableModelEmbeddings()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = PostgresTestDatabase.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var local = CreateAsset();
        var other = CreateAsset();
        local.LocalSiglipVec = CreateUnitVector(VioletDbContext.LocalSiglipVectorDimensions, 0);
        other.LocalSiglipVec = CreateUnitVector(VioletDbContext.LocalSiglipVectorDimensions, 1);
        var item = CreateVaultPage();
        var first = new TextEmbedding { ItemId = item.Id, ModelId = "first-model", Dimensions = 1024, Embedding = CreateUnitVector(1024, 0) };
        var second = new TextEmbedding { ItemId = item.Id, ModelId = "second-model", Dimensions = 3072, Embedding = CreateUnitVector(3072, 0) };
        db.AddRange(local, other, item, first, second);
        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();

        var probe = CreateUnitVector(VioletDbContext.LocalSiglipVectorDimensions, 0);
        var nearest = await db.Assets.Where(row => row.Id == local.Id || row.Id == other.Id)
            .OrderBy(row => row.LocalSiglipVec!.CosineDistance(probe)).Select(row => row.Id).FirstAsync(cancellationToken);
        Assert.Equal(local.Id, nearest);
        var embeddings = await db.TextEmbeddings.Where(row => row.ItemId == item.Id).ToListAsync(cancellationToken);
        Assert.Contains(embeddings, row => row.ModelId == first.ModelId && row.Embedding.Memory.Length == first.Dimensions);
        Assert.Contains(embeddings, row => row.ModelId == second.ModelId && row.Embedding.Memory.Length == second.Dimensions);

        var invalid = CreateAsset();
        invalid.LocalSiglipVec = CreateUnitVector(VioletDbContext.LocalSiglipVectorDimensions - 1, 0);
        db.Add(invalid);
        await AssertRejectedAsync(db, PostgresErrorCodes.DataException, cancellationToken);
        db.ChangeTracker.Clear();
        db.Add(new TextEmbedding { ItemId = item.Id, ModelId = "bad-metadata", Dimensions = 4, Embedding = CreateUnitVector(3, 0) });
        await AssertRejectedAsync(db, PostgresErrorCodes.CheckViolation, cancellationToken);
    }

    /// <summary>Builds a minimal captured webpage without optional metadata.</summary>
    private static Item CreateVaultPage() => new()
    {
        Id = Guid.NewGuid(),
        Kind = ItemKind.Webpage,
        Tier = StorageTier.Vault,
        Url = "https://example.org/article",
        CapturedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>Builds image metadata with an isolated SHA-256 identity.</summary>
    private static Asset CreateAsset() => new()
    {
        Id = Guid.NewGuid(),
        Sha256 = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
        MimeType = "image/webp",
        Width = 640,
        Height = 480,
        ByteSize = 1024,
    };

    /// <summary>Builds a nonzero vector for a cosine distance query.</summary>
    private static Vector CreateUnitVector(int dimensions, int axis)
    {
        var values = new float[dimensions];
        values[axis] = 1;
        return new Vector(values);
    }

    /// <summary>Checks that PostgreSQL rejects the settings row under a check constraint inside a rolled-back transaction.</summary>
    private static async Task AssertCheckViolationAsync(TelegramBotSettings settings)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = PostgresTestDatabase.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.Add(settings);
        await AssertRejectedAsync(db, PostgresErrorCodes.CheckViolation, cancellationToken);
    }

    /// <summary>Checks that PostgreSQL rejected the write for the expected reason.</summary>
    private static async Task AssertRejectedAsync(VioletDbContext db, string sqlState, CancellationToken cancellationToken)
    {
        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(cancellationToken));
        Assert.Equal(sqlState, Assert.IsType<PostgresException>(exception.InnerException).SqlState);
    }
}
