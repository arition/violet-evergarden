using Microsoft.EntityFrameworkCore;
using NpgsqlTypes;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Infrastructure.Persistence;

/// <summary>Maps Violet's single-owner data to PostgreSQL.</summary>
public sealed class VioletDbContext(DbContextOptions<VioletDbContext> options) : DbContext(options)
{
    /// <summary>Shadow property name for generated PostgreSQL <c>tsvector</c> columns on indexed entities.</summary>
    public const string SearchVectorPropertyName = "SearchVector";

    /// <summary>Fixed vector dimension produced by the bundled local SigLIP encoder.</summary>
    public const int LocalSiglipVectorDimensions = 768;

    private const string FullTextSearchConfig = "simple";

    /// <summary>Splits URL components into words while the original URL contributes host and path lexemes.</summary>
    internal const string UrlWordSeparators = "[^[:alnum:]]+";

    /// <summary>Singleton owner account row (<c>owner_account</c>).</summary>
    public DbSet<OwnerAccount> OwnerAccounts => Set<OwnerAccount>();

    /// <summary>Durable record of completed owner setup.</summary>
    internal DbSet<OwnerBootstrapCompletion> OwnerBootstrapCompletions => Set<OwnerBootstrapCompletion>();

    /// <summary>Issued cookie sessions (<c>sessions</c>).</summary>
    public DbSet<Session> Sessions => Set<Session>();

    /// <summary>Registered WebAuthn credentials (<c>owner_passkeys</c>).</summary>
    public DbSet<OwnerPasskey> OwnerPasskeys => Set<OwnerPasskey>();

    /// <summary>Paired browser extension tokens (<c>device_tokens</c>).</summary>
    public DbSet<DeviceToken> DeviceTokens => Set<DeviceToken>();

    /// <summary>Key-value instance configuration (<c>system_settings</c>).</summary>
    public DbSet<SystemSetting> SystemSettings => Set<SystemSetting>();

    /// <summary>The owner's Telegram bot and pairing state (<c>telegram_bot_settings</c>).</summary>
    internal DbSet<TelegramBotSettings> TelegramBotSettings => Set<TelegramBotSettings>();

    /// <summary>Captured webpages and standalone images (<c>items</c>).</summary>
    public DbSet<Item> Items => Set<Item>();

    /// <summary>Successful outbox deliveries, keyed by the client's capture ID.</summary>
    internal DbSet<CaptureReceipt> CaptureReceipts => Set<CaptureReceipt>();

    /// <summary>Snapshot requests created by Stream-to-Vault promotion (<c>vault_snapshot_requests</c>).</summary>
    public DbSet<VaultSnapshotRequest> VaultSnapshotRequests => Set<VaultSnapshotRequest>();

    /// <summary>Deduplicated media blobs and local visual derivatives (<c>assets</c>).</summary>
    public DbSet<Asset> Assets => Set<Asset>();

    /// <summary>Associations between captures and shared media assets (<c>item_assets</c>).</summary>
    public DbSet<ItemAsset> ItemAssets => Set<ItemAsset>();

    /// <summary>Canonical tag definitions (<c>tags</c>).</summary>
    public DbSet<Tag> Tags => Set<Tag>();

    /// <summary>Item tag assignments with manual vs. AI provenance (<c>item_tags</c>).</summary>
    public DbSet<ItemTag> ItemTags => Set<ItemTag>();

    /// <summary>Owner-defined collections (<c>collections</c>).</summary>
    public DbSet<Collection> Collections => Set<Collection>();

    /// <summary>Many-to-many collection memberships (<c>collection_items</c>).</summary>
    public DbSet<CollectionItem> CollectionItems => Set<CollectionItem>();

    /// <summary>Model-tagged chunk vectors for deep semantic search (<c>text_embeddings</c>).</summary>
    public DbSet<TextEmbedding> TextEmbeddings => Set<TextEmbedding>();

    /// <summary>Persistent local and deep background work queue (<c>enrichment_jobs</c>).</summary>
    public DbSet<EnrichmentJob> EnrichmentJobs => Set<EnrichmentJob>();

    /// <summary>The owner's Deep Enrichment provider choice (<c>deep_provider_settings</c>).</summary>
    internal DbSet<DeepProviderSettings> DeepProviderSettings => Set<DeepProviderSettings>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasPostgresExtension("vector");
        ConfigureOwner(modelBuilder);
        ConfigureTelegramBot(modelBuilder);
        ConfigureCaptures(modelBuilder);
        ConfigureCuration(modelBuilder);
        ConfigureEnrichment(modelBuilder);
    }

    /// <summary>Maps owner credentials, issued tokens and instance settings.</summary>
    private static void ConfigureOwner(ModelBuilder modelBuilder)
    {
        var owner = modelBuilder.Entity<OwnerAccount>();
        owner.ToTable("owner_account", table =>
            table.HasCheckConstraint("ck_owner_account_singleton", $"id = {OwnerAccount.SingletonId}"));
        owner.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        owner.Property(x => x.PasswordHash).HasColumnName("password_hash");
        owner.Property(x => x.ProtectedTotpSecret).HasColumnName("protected_totp_secret");
        owner.Property(x => x.LastTotpStep).HasColumnName("last_totp_step");
        owner.Property(x => x.PasskeyUserHandle).HasColumnName("passkey_user_handle").HasDefaultValueSql("gen_random_uuid()");
        owner.Property(x => x.CreatedAt).HasColumnName("created_at");

        var completion = modelBuilder.Entity<OwnerBootstrapCompletion>();
        completion.ToTable("owner_bootstrap_completion", table =>
            table.HasCheckConstraint("ck_owner_bootstrap_completion_singleton", $"id = {OwnerAccount.SingletonId}"));
        completion.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();

        var session = modelBuilder.Entity<Session>();
        session.ToTable("sessions", table =>
        {
            table.HasCheckConstraint("ck_sessions_token_hash", "octet_length(token_hash) = 32");
            table.HasCheckConstraint("ck_sessions_expiry", "expires_at > created_at");
        });
        session.Property(x => x.Id).HasColumnName("id");
        session.Property(x => x.OwnerAccountId).HasColumnName("owner_account_id");
        session.Property(x => x.TokenHash).HasColumnName("token_hash");
        session.Property(x => x.CreatedAt).HasColumnName("created_at");
        session.Property(x => x.ExpiresAt).HasColumnName("expires_at");
        session.Property(x => x.RevokedAt).HasColumnName("revoked_at");
        session.HasIndex(x => x.TokenHash).IsUnique();
        session.HasOne<OwnerAccount>().WithMany().HasForeignKey(x => x.OwnerAccountId);

        var passkey = modelBuilder.Entity<OwnerPasskey>();
        passkey.ToTable("owner_passkeys", table =>
        {
            table.HasCheckConstraint("ck_owner_passkeys_id_length", "octet_length(credential_id) BETWEEN 1 AND 1023");
            table.HasCheckConstraint("ck_owner_passkeys_counter", "sign_count BETWEEN 0 AND 4294967295");
        });
        passkey.HasKey(x => new { x.RpId, x.CredentialId });
        passkey.Property(x => x.RpId).HasColumnName("rp_id").HasMaxLength(253);
        passkey.Property(x => x.CredentialId).HasColumnName("credential_id");
        passkey.Property(x => x.OwnerAccountId).HasColumnName("owner_account_id");
        passkey.Property(x => x.PublicKey).HasColumnName("public_key");
        passkey.Property(x => x.SignCount).HasColumnName("sign_count");
        passkey.Property(x => x.CreatedAt).HasColumnName("created_at");
        passkey.HasOne<OwnerAccount>().WithMany().HasForeignKey(x => x.OwnerAccountId);

        var device = modelBuilder.Entity<DeviceToken>();
        device.ToTable("device_tokens", table =>
            table.HasCheckConstraint("ck_device_tokens_token_hash", "octet_length(token_hash) = 32"));
        device.Property(x => x.Id).HasColumnName("id");
        device.Property(x => x.OwnerAccountId).HasColumnName("owner_account_id");
        device.Property(x => x.Name).HasColumnName("name");
        device.Property(x => x.TokenHash).HasColumnName("token_hash");
        device.Property(x => x.Scopes).HasColumnName("scopes");
        device.Property(x => x.CreatedAt).HasColumnName("created_at");
        device.Property(x => x.RevokedAt).HasColumnName("revoked_at");
        device.HasIndex(x => x.TokenHash).IsUnique();
        device.HasOne<OwnerAccount>().WithMany().HasForeignKey(x => x.OwnerAccountId);

        var setting = modelBuilder.Entity<SystemSetting>();
        setting.ToTable("system_settings");
        setting.HasKey(x => x.Key);
        setting.Property(x => x.Key).HasColumnName("key");
        setting.Property(x => x.Value).HasColumnName("value").HasColumnType("jsonb");
    }

    /// <summary>Maps the saved bot credentials, paired account and pending pairing challenge.</summary>
    private static void ConfigureTelegramBot(ModelBuilder modelBuilder)
    {
        var settings = modelBuilder.Entity<TelegramBotSettings>();
        settings.ToTable("telegram_bot_settings", table =>
        {
            table.HasCheckConstraint("ck_telegram_bot_settings_singleton", $"id = {Entities.TelegramBotSettings.SingletonId}");
            table.HasCheckConstraint("ck_telegram_bot_settings_revision", "revision > 0");
            table.HasCheckConstraint("ck_telegram_bot_settings_token", "(protected_bot_token IS NULL) = (bot_id IS NULL)");
            table.HasCheckConstraint("ck_telegram_bot_settings_owner", "owner_user_id IS NULL OR (owner_user_id > 0 AND bot_id IS NOT NULL)");
            table.HasCheckConstraint("ck_telegram_bot_settings_pairing", """
                (pairing_code_hash IS NULL) = (pairing_expires_at IS NULL) AND
                (pairing_code_hash IS NULL OR octet_length(pairing_code_hash) = 32) AND
                (pairing_code_hash IS NULL OR bot_id IS NOT NULL)
                """);
        });
        settings.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        settings.Property(x => x.Revision).HasColumnName("revision");
        settings.Property(x => x.ProtectedBotToken).HasColumnName("protected_bot_token");
        settings.Property(x => x.BotId).HasColumnName("bot_id");
        settings.Property(x => x.BotUsername).HasColumnName("bot_username");
        settings.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
        settings.Property(x => x.OwnerDisplayName).HasColumnName("owner_display_name");
        settings.Property(x => x.OwnerPairedAt).HasColumnName("owner_paired_at");
        settings.Property(x => x.PairingCodeHash).HasColumnName("pairing_code_hash");
        settings.Property(x => x.PairingExpiresAt).HasColumnName("pairing_expires_at");
        settings.Property(x => x.UpdatedAt).HasColumnName("updated_at");
    }

    /// <summary>Maps capture metadata and shared assets, including their search indexes.</summary>
    private static void ConfigureCaptures(ModelBuilder modelBuilder)
    {
        var item = modelBuilder.Entity<Item>();
        item.ToTable("items", table =>
        {
            table.HasCheckConstraint("ck_items_kind", "kind IN ('Webpage', 'Image')");
            table.HasCheckConstraint("ck_items_tier_expiry", """
                (tier = 'Stream' AND expires_at IS NOT NULL AND expires_at > captured_at)
                OR (tier = 'Vault' AND expires_at IS NULL)
                """);
            table.HasCheckConstraint("ck_items_snapshots", """
                (html_snapshot_blob IS NULL AND visual_snapshot_blob IS NULL) OR (kind = 'Webpage' AND tier = 'Vault')
                """);
            table.HasCheckConstraint("ck_items_snapshot_hashes", """
                (html_snapshot_blob IS NULL OR html_snapshot_blob ~ '^[0-9a-f]{64}$') AND
                (visual_snapshot_blob IS NULL OR visual_snapshot_blob ~ '^[0-9a-f]{64}$')
                """);
        });
        item.Property(x => x.Id).HasColumnName("id");
        item.Property(x => x.Kind).HasColumnName("kind").HasConversion<string>();
        item.Property(x => x.Tier).HasColumnName("tier").HasConversion<string>();
        item.Property(x => x.Url).HasColumnName("url");
        item.Property(x => x.CanonicalUrl).HasColumnName("canonical_url");
        item.Property(x => x.Domain).HasColumnName("domain");
        item.Property(x => x.SourcePageUrl).HasColumnName("source_page_url");
        item.Property(x => x.ReferrerUrl).HasColumnName("referrer_url");
        item.Property(x => x.Title).HasColumnName("title");
        item.Property(x => x.ReadableMarkdown).HasColumnName("readable_markdown");
        item.Property(x => x.Notes).HasColumnName("notes");
        item.Property(x => x.PrimaryAssetId).HasColumnName("primary_asset_id");
        item.Property(x => x.DeepVisionInput).HasColumnName("deep_vision_input");
        item.Property(x => x.HtmlSnapshotBlob).HasColumnName("html_snapshot_blob");
        item.Property(x => x.VisualSnapshotBlob).HasColumnName("visual_snapshot_blob");
        item.Property(x => x.IsFavorite).HasColumnName("is_favorite");
        item.Property(x => x.CapturedAt).HasColumnName("captured_at");
        item.Property(x => x.ExpiresAt).HasColumnName("expires_at");
        item.HasOne<Asset>().WithMany().HasForeignKey(x => x.PrimaryAssetId).OnDelete(DeleteBehavior.Restrict);
        item.HasIndex(x => x.CanonicalUrl).HasMethod("hash");
        item.HasIndex(x => x.ExpiresAt).HasFilter("tier = 'Stream' AND NOT is_favorite");
        // PostgreSQL's URL parser keeps a path together. Also index its words so a single path segment can match.
        item.Property<NpgsqlTsVector>(SearchVectorPropertyName).HasColumnName("search_vector")
            .HasComputedColumnSql($"""
                to_tsvector('{FullTextSearchConfig}', coalesce(title, '') || ' ' || coalesce(url, '') || ' ' ||
                    coalesce(canonical_url, '') || ' ' || coalesce(domain, '') || ' ' ||
                    regexp_replace(coalesce(url, '') || ' ' || coalesce(canonical_url, ''), '{UrlWordSeparators}', ' ', 'g') || ' ' ||
                    coalesce(readable_markdown, '') || ' ' || coalesce(notes, ''))
                """, stored: true);
        item.HasIndex(SearchVectorPropertyName).HasMethod("gin");

        var receipt = modelBuilder.Entity<CaptureReceipt>();
        receipt.ToTable("capture_receipts");
        receipt.HasKey(x => x.CaptureId);
        receipt.Property(x => x.CaptureId).HasColumnName("capture_id").ValueGeneratedNever();
        receipt.Property(x => x.ItemId).HasColumnName("item_id");
        receipt.Property(x => x.ExpiresAt).HasColumnName("expires_at");
        receipt.Property(x => x.IngestedAt).HasColumnName("ingested_at").HasDefaultValueSql("statement_timestamp()");

        var snapshotRequest = modelBuilder.Entity<VaultSnapshotRequest>();
        snapshotRequest.ToTable("vault_snapshot_requests", table =>
            table.HasCheckConstraint("ck_vault_snapshot_requests_output", "request_html OR request_visual"));
        snapshotRequest.HasKey(x => x.ItemId);
        snapshotRequest.Property(x => x.ItemId).HasColumnName("item_id");
        snapshotRequest.Property(x => x.RequestHtml).HasColumnName("request_html");
        snapshotRequest.Property(x => x.RequestVisual).HasColumnName("request_visual");
        snapshotRequest.HasOne<Item>().WithOne().HasForeignKey<VaultSnapshotRequest>(x => x.ItemId);

        var asset = modelBuilder.Entity<Asset>();
        asset.ToTable("assets", table =>
        {
            table.HasCheckConstraint("ck_assets_hashes", """
                sha256 ~ '^[0-9a-f]{64}$' AND (thumbnail_blob IS NULL OR thumbnail_blob ~ '^[0-9a-f]{64}$')
                """);
            table.HasCheckConstraint("ck_assets_size", "width > 0 AND height > 0 AND byte_size > 0");
        });
        asset.Property(x => x.Id).HasColumnName("id");
        asset.Property(x => x.Sha256).HasColumnName("sha256");
        asset.Property(x => x.MimeType).HasColumnName("mime_type");
        asset.Property(x => x.Width).HasColumnName("width");
        asset.Property(x => x.Height).HasColumnName("height");
        asset.Property(x => x.ByteSize).HasColumnName("byte_size");
        asset.Property(x => x.ThumbnailBlob).HasColumnName("thumbnail_blob");
        asset.Property(x => x.Phash64).HasColumnName("phash_64");
        asset.Property(x => x.OcrText).HasColumnName("ocr_text");
        asset.Property(x => x.VlmCaption).HasColumnName("vlm_caption");
        asset.Property(x => x.VlmModelId).HasColumnName("vlm_model_id");
        asset.Property(x => x.VlmTags).HasColumnName("vlm_tags");
        asset.Property(x => x.LocalSiglipVec).HasColumnName("local_siglip_vec")
            .HasColumnType($"vector({LocalSiglipVectorDimensions})");
        asset.HasIndex(x => x.Sha256).IsUnique();
        asset.HasIndex(x => x.LocalSiglipVec).HasMethod("hnsw").HasOperators("vector_cosine_ops");
        asset.Property<NpgsqlTsVector>(SearchVectorPropertyName).HasColumnName("search_vector")
            .IsGeneratedTsVectorColumn(FullTextSearchConfig, nameof(Asset.OcrText), nameof(Asset.VlmCaption));
        asset.HasIndex(SearchVectorPropertyName).HasMethod("gin");

        var link = modelBuilder.Entity<ItemAsset>();
        link.ToTable("item_assets", table =>
            table.HasCheckConstraint("ck_item_assets_role", "role IN ('Primary', 'Embedded', 'Viewport')"));
        link.HasKey(x => new { x.ItemId, x.AssetId, x.Role });
        link.Property(x => x.ItemId).HasColumnName("item_id");
        link.Property(x => x.AssetId).HasColumnName("asset_id");
        link.Property(x => x.Role).HasColumnName("role").HasConversion<string>();
        link.Property(x => x.SourceUrl).HasColumnName("source_url");
        link.HasIndex(x => x.ItemId).IsUnique().HasFilter("role = 'Primary'");
        link.HasOne<Item>().WithMany().HasForeignKey(x => x.ItemId);
        link.HasOne<Asset>().WithMany().HasForeignKey(x => x.AssetId).OnDelete(DeleteBehavior.Restrict);
    }

    /// <summary>Maps tags and collections with their item memberships.</summary>
    private static void ConfigureCuration(ModelBuilder modelBuilder)
    {
        var tag = modelBuilder.Entity<Tag>();
        tag.ToTable("tags", table => table.HasCheckConstraint("ck_tags_name", "btrim(name) <> ''"));
        tag.Property(x => x.Id).HasColumnName("id");
        tag.Property(x => x.Name).HasColumnName("name");
        tag.HasIndex(x => x.Name).IsUnique();
        tag.Property<NpgsqlTsVector>(SearchVectorPropertyName).HasColumnName("search_vector")
            .IsGeneratedTsVectorColumn(FullTextSearchConfig, nameof(Tag.Name));
        tag.HasIndex(SearchVectorPropertyName).HasMethod("gin");

        var assignment = modelBuilder.Entity<ItemTag>();
        assignment.ToTable("item_tags", table =>
            table.HasCheckConstraint("ck_item_tags_source", "source IN ('manual', 'ai')"));
        assignment.HasKey(x => new { x.ItemId, x.TagId, x.Source });
        assignment.Property(x => x.ItemId).HasColumnName("item_id");
        assignment.Property(x => x.TagId).HasColumnName("tag_id");
        assignment.Property(x => x.Source).HasColumnName("source")
            .HasConversion(
                source => source == TagSource.Ai ? "ai" : "manual",
                source => Enum.Parse<TagSource>(source, ignoreCase: true));
        assignment.HasOne<Item>().WithMany().HasForeignKey(x => x.ItemId);
        assignment.HasOne<Tag>().WithMany().HasForeignKey(x => x.TagId);

        var collection = modelBuilder.Entity<Collection>();
        collection.ToTable("collections", table =>
            table.HasCheckConstraint("ck_collections_name", "btrim(name) <> ''"));
        collection.Property(x => x.Id).HasColumnName("id");
        collection.Property(x => x.Name).HasColumnName("name");
        collection.Property(x => x.CreatedAt).HasColumnName("created_at");

        var membership = modelBuilder.Entity<CollectionItem>();
        membership.ToTable("collection_items");
        membership.HasKey(x => new { x.CollectionId, x.ItemId });
        membership.Property(x => x.CollectionId).HasColumnName("collection_id");
        membership.Property(x => x.ItemId).HasColumnName("item_id");
        membership.HasOne<Collection>().WithMany().HasForeignKey(x => x.CollectionId);
        membership.HasOne<Item>().WithMany().HasForeignKey(x => x.ItemId);
    }

    /// <summary>Maps model-tagged text chunks and persistent enrichment jobs.</summary>
    private static void ConfigureEnrichment(ModelBuilder modelBuilder)
    {
        var state = modelBuilder.Entity<DeepIndexState>();
        state.ToTable("deep_index_state", table =>
        {
            table.HasCheckConstraint("ck_deep_index_state_singleton", $"id = {DeepIndexState.SingletonId}");
            table.HasCheckConstraint("ck_deep_index_state_version", "revision >= 0 AND generation >= 0");
            table.HasCheckConstraint("ck_deep_index_state_model", "(model_id IS NULL) = (dimensions IS NULL) AND (dimensions IS NULL OR dimensions > 0)");
        });
        state.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        state.Property(x => x.Revision).HasColumnName("revision");
        state.Property(x => x.Signature).HasColumnName("signature");
        state.Property(x => x.ModelId).HasColumnName("model_id");
        state.Property(x => x.Dimensions).HasColumnName("dimensions");
        state.Property(x => x.Generation).HasColumnName("generation");
        state.Property(x => x.LastRebuildAt).HasColumnName("last_rebuild_at");
        state.HasData(new DeepIndexState { Id = DeepIndexState.SingletonId, Signature = "" });

        var providers = modelBuilder.Entity<DeepProviderSettings>();
        providers.ToTable("deep_provider_settings", table =>
        {
            table.HasCheckConstraint("ck_deep_provider_settings_singleton", $"id = {Entities.DeepProviderSettings.SingletonId}");
            table.HasCheckConstraint("ck_deep_provider_settings_revision", "revision > 0");
            table.HasCheckConstraint("ck_deep_provider_settings_vision",
                "(vision_base_url IS NULL) = (vision_model IS NULL) AND (vision_api_key IS NULL OR vision_base_url IS NOT NULL)");
            table.HasCheckConstraint("ck_deep_provider_settings_embeddings", """
                (embeddings_base_url IS NULL) = (embeddings_model IS NULL) AND
                (embeddings_base_url IS NULL) = (embeddings_dimensions IS NULL) AND
                (embeddings_api_key IS NULL OR embeddings_base_url IS NOT NULL) AND
                (embeddings_dimensions IS NULL OR embeddings_dimensions BETWEEN 1 AND 4096) AND
                (embeddings_base_url IS NOT NULL OR NOT embeddings_send_dimensions) AND
                (embeddings_base_url IS NOT NULL OR NOT embeddings_send_search_queries)
                """);
        });
        providers.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        providers.Property(x => x.Revision).HasColumnName("revision");
        providers.Property(x => x.VisionBaseUrl).HasColumnName("vision_base_url");
        providers.Property(x => x.VisionModel).HasColumnName("vision_model");
        providers.Property(x => x.VisionApiKey).HasColumnName("vision_api_key");
        providers.Property(x => x.EmbeddingsBaseUrl).HasColumnName("embeddings_base_url");
        providers.Property(x => x.EmbeddingsModel).HasColumnName("embeddings_model");
        providers.Property(x => x.EmbeddingsApiKey).HasColumnName("embeddings_api_key");
        providers.Property(x => x.EmbeddingsDimensions).HasColumnName("embeddings_dimensions");
        providers.Property(x => x.EmbeddingsSendDimensions).HasColumnName("embeddings_send_dimensions");
        providers.Property(x => x.EmbeddingsSendSearchQueries).HasColumnName("embeddings_send_search_queries").HasDefaultValue(false);
        providers.Property(x => x.UpdatedAt).HasColumnName("updated_at");

        var embedding = modelBuilder.Entity<TextEmbedding>();
        embedding.ToTable("text_embeddings", table =>
        {
            table.HasCheckConstraint("ck_text_embeddings_dimensions", "dimensions = vector_dims(embedding)");
            table.HasCheckConstraint("ck_text_embeddings_chunk_index", "chunk_index >= 0");
            table.HasCheckConstraint("ck_text_embeddings_model_id", "btrim(model_id) <> ''");
        });
        embedding.Property(x => x.Id).HasColumnName("id");
        embedding.Property(x => x.ItemId).HasColumnName("item_id");
        embedding.Property(x => x.ChunkIndex).HasColumnName("chunk_index");
        embedding.Property(x => x.ModelId).HasColumnName("model_id");
        embedding.Property(x => x.Dimensions).HasColumnName("dimensions");
        // An HNSW index on this column would need a cast and filter for a specific model and dimension.
        embedding.Property(x => x.Embedding).HasColumnName("embedding").HasColumnType("vector");
        embedding.HasIndex(x => new { x.ItemId, x.ModelId, x.ChunkIndex }).IsUnique();
        embedding.HasIndex(x => new { x.ModelId, x.Dimensions });
        embedding.HasOne<Item>().WithMany().HasForeignKey(x => x.ItemId);

        var job = modelBuilder.Entity<EnrichmentJob>();
        job.ToTable("enrichment_jobs", table =>
        {
            table.HasCheckConstraint("ck_enrichment_jobs_target", """
                (pass = 'Local' AND asset_id IS NOT NULL AND item_id IS NULL) OR
                (pass = 'Deep' AND item_id IS NOT NULL AND asset_id IS NULL)
                """);
            table.HasCheckConstraint("ck_enrichment_jobs_state", "state IN ('Pending', 'Running', 'Completed', 'Failed')");
            table.HasCheckConstraint("ck_enrichment_jobs_attempt_count", "attempt_count >= 0");
            table.HasCheckConstraint("ck_enrichment_jobs_lease", """
                (state = 'Running' AND lease_id IS NOT NULL AND lease_expires_at IS NOT NULL) OR
                (state <> 'Running' AND lease_id IS NULL AND lease_expires_at IS NULL)
                """);
        });
        job.Property(x => x.Id).HasColumnName("id");
        job.Property(x => x.Pass).HasColumnName("pass").HasConversion<string>();
        job.Property(x => x.ItemId).HasColumnName("item_id");
        job.Property(x => x.AssetId).HasColumnName("asset_id");
        job.Property(x => x.State).HasColumnName("state").HasConversion<string>();
        job.Property(x => x.AttemptCount).HasColumnName("attempt_count");
        job.Property(x => x.DeepGeneration).HasColumnName("deep_generation").HasDefaultValue(0L);
        job.Property(x => x.CreatedAt).HasColumnName("created_at");
        job.Property(x => x.AvailableAt).HasColumnName("available_at");
        job.Property(x => x.LastError).HasColumnName("last_error");
        job.Property(x => x.LeaseId).HasColumnName("lease_id");
        job.Property(x => x.LeaseExpiresAt).HasColumnName("lease_expires_at");
        job.HasIndex(x => new { x.Pass, x.AvailableAt }).HasFilter("state = 'Pending'");
        job.HasIndex(x => new { x.Pass, x.LeaseExpiresAt }).HasFilter("state = 'Running'");
        job.HasIndex(x => new { x.DeepGeneration, x.Id }).HasFilter("pass = 'Deep'");
        job.HasIndex(x => x.ItemId).IsUnique();
        job.HasIndex(x => x.AssetId).IsUnique();
        job.HasOne<Item>().WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);
        job.HasOne<Asset>().WithMany().HasForeignKey(x => x.AssetId).OnDelete(DeleteBehavior.Cascade);
    }
}
