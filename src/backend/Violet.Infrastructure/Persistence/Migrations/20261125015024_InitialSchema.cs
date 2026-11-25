using System;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;
using NpgsqlTypes;
using Pgvector;

#nullable disable

namespace Violet.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterDatabase()
                .Annotation("Npgsql:PostgresExtension:vector", ",,");

            migrationBuilder.CreateTable(
                name: "assets",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    sha256 = table.Column<string>(type: "text", nullable: false),
                    mime_type = table.Column<string>(type: "text", nullable: false),
                    width = table.Column<int>(type: "integer", nullable: false),
                    height = table.Column<int>(type: "integer", nullable: false),
                    byte_size = table.Column<long>(type: "bigint", nullable: false),
                    thumbnail_blob = table.Column<string>(type: "text", nullable: true),
                    phash_64 = table.Column<long>(type: "bigint", nullable: true),
                    ocr_text = table.Column<string>(type: "text", nullable: true),
                    vlm_caption = table.Column<string>(type: "text", nullable: true),
                    local_siglip_vec = table.Column<Vector>(type: "vector(768)", nullable: true),
                    search_vector = table.Column<NpgsqlTsVector>(type: "tsvector", nullable: true)
                        .Annotation("Npgsql:TsVectorConfig", "simple")
                        .Annotation("Npgsql:TsVectorProperties", new[] { "ocr_text", "vlm_caption" })
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_assets", x => x.id);
                    table.CheckConstraint("ck_assets_hashes", "sha256 ~ '^[0-9a-f]{64}$' AND (thumbnail_blob IS NULL OR thumbnail_blob ~ '^[0-9a-f]{64}$')");
                    table.CheckConstraint("ck_assets_size", "width > 0 AND height > 0 AND byte_size > 0");
                });

            migrationBuilder.CreateTable(
                name: "collections",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_collections", x => x.id);
                    table.CheckConstraint("ck_collections_name", "btrim(name) <> ''");
                });

            migrationBuilder.CreateTable(
                name: "owner_account",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    password_hash = table.Column<string>(type: "text", nullable: false),
                    protected_totp_secret = table.Column<byte[]>(type: "bytea", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_owner_account", x => x.id);
                    table.CheckConstraint("ck_owner_account_singleton", "id = 1");
                });

            migrationBuilder.CreateTable(
                name: "system_settings",
                columns: table => new
                {
                    key = table.Column<string>(type: "text", nullable: false),
                    value = table.Column<JsonElement>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_system_settings", x => x.key);
                });

            migrationBuilder.CreateTable(
                name: "tags",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    search_vector = table.Column<NpgsqlTsVector>(type: "tsvector", nullable: true)
                        .Annotation("Npgsql:TsVectorConfig", "simple")
                        .Annotation("Npgsql:TsVectorProperties", new[] { "name" })
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tags", x => x.id);
                    table.CheckConstraint("ck_tags_name", "btrim(name) <> ''");
                });

            migrationBuilder.CreateTable(
                name: "items",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    tier = table.Column<string>(type: "text", nullable: false),
                    url = table.Column<string>(type: "text", nullable: true),
                    canonical_url = table.Column<string>(type: "text", nullable: true),
                    domain = table.Column<string>(type: "text", nullable: true),
                    source_page_url = table.Column<string>(type: "text", nullable: true),
                    referrer_url = table.Column<string>(type: "text", nullable: true),
                    title = table.Column<string>(type: "text", nullable: true),
                    readable_markdown = table.Column<string>(type: "text", nullable: true),
                    notes = table.Column<string>(type: "text", nullable: true),
                    primary_asset_id = table.Column<Guid>(type: "uuid", nullable: true),
                    html_snapshot_blob = table.Column<string>(type: "text", nullable: true),
                    visual_snapshot_blob = table.Column<string>(type: "text", nullable: true),
                    is_favorite = table.Column<bool>(type: "boolean", nullable: false),
                    captured_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    search_vector = table.Column<NpgsqlTsVector>(type: "tsvector", nullable: true)
                        .Annotation("Npgsql:TsVectorConfig", "simple")
                        .Annotation("Npgsql:TsVectorProperties", new[] { "title", "url", "canonical_url", "domain", "readable_markdown", "notes" })
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_items", x => x.id);
                    table.CheckConstraint("ck_items_kind", "kind IN ('Webpage', 'Image')");
                    table.CheckConstraint("ck_items_snapshot_hashes", "(html_snapshot_blob IS NULL OR html_snapshot_blob ~ '^[0-9a-f]{64}$') AND\n(visual_snapshot_blob IS NULL OR visual_snapshot_blob ~ '^[0-9a-f]{64}$')");
                    table.CheckConstraint("ck_items_snapshots", "(html_snapshot_blob IS NULL AND visual_snapshot_blob IS NULL) OR (kind = 'Webpage' AND tier = 'Vault')");
                    table.CheckConstraint("ck_items_tier_expiry", "(tier = 'Stream' AND expires_at IS NOT NULL AND expires_at > captured_at)\nOR (tier = 'Vault' AND expires_at IS NULL)");
                    table.ForeignKey(
                        name: "FK_items_assets_primary_asset_id",
                        column: x => x.primary_asset_id,
                        principalTable: "assets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "device_tokens",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    owner_account_id = table.Column<int>(type: "integer", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    token_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    scopes = table.Column<string[]>(type: "text[]", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_device_tokens", x => x.id);
                    table.CheckConstraint("ck_device_tokens_token_hash", "octet_length(token_hash) = 32");
                    table.ForeignKey(
                        name: "FK_device_tokens_owner_account_owner_account_id",
                        column: x => x.owner_account_id,
                        principalTable: "owner_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "sessions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    owner_account_id = table.Column<int>(type: "integer", nullable: false),
                    token_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sessions", x => x.id);
                    table.CheckConstraint("ck_sessions_expiry", "expires_at > created_at");
                    table.CheckConstraint("ck_sessions_token_hash", "octet_length(token_hash) = 32");
                    table.ForeignKey(
                        name: "FK_sessions_owner_account_owner_account_id",
                        column: x => x.owner_account_id,
                        principalTable: "owner_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "collection_items",
                columns: table => new
                {
                    collection_id = table.Column<Guid>(type: "uuid", nullable: false),
                    item_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_collection_items", x => new { x.collection_id, x.item_id });
                    table.ForeignKey(
                        name: "FK_collection_items_collections_collection_id",
                        column: x => x.collection_id,
                        principalTable: "collections",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_collection_items_items_item_id",
                        column: x => x.item_id,
                        principalTable: "items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "enrichment_jobs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    pass = table.Column<string>(type: "text", nullable: false),
                    item_id = table.Column<Guid>(type: "uuid", nullable: true),
                    asset_id = table.Column<Guid>(type: "uuid", nullable: true),
                    state = table.Column<string>(type: "text", nullable: false),
                    attempt_count = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    available_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_error = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_enrichment_jobs", x => x.id);
                    table.CheckConstraint("ck_enrichment_jobs_attempt_count", "attempt_count >= 0");
                    table.CheckConstraint("ck_enrichment_jobs_state", "state IN ('Pending', 'Running', 'Completed', 'Failed')");
                    table.CheckConstraint("ck_enrichment_jobs_target", "(pass = 'Local' AND asset_id IS NOT NULL AND item_id IS NULL) OR\n(pass = 'Deep' AND item_id IS NOT NULL AND asset_id IS NULL)");
                    table.ForeignKey(
                        name: "FK_enrichment_jobs_assets_asset_id",
                        column: x => x.asset_id,
                        principalTable: "assets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_enrichment_jobs_items_item_id",
                        column: x => x.item_id,
                        principalTable: "items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "item_assets",
                columns: table => new
                {
                    item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    asset_id = table.Column<Guid>(type: "uuid", nullable: false),
                    role = table.Column<string>(type: "text", nullable: false),
                    source_url = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_item_assets", x => new { x.item_id, x.asset_id, x.role });
                    table.CheckConstraint("ck_item_assets_role", "role IN ('Primary', 'Embedded', 'Viewport')");
                    table.ForeignKey(
                        name: "FK_item_assets_assets_asset_id",
                        column: x => x.asset_id,
                        principalTable: "assets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_item_assets_items_item_id",
                        column: x => x.item_id,
                        principalTable: "items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "item_tags",
                columns: table => new
                {
                    item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tag_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_item_tags", x => new { x.item_id, x.tag_id, x.source });
                    table.CheckConstraint("ck_item_tags_source", "source IN ('manual', 'ai')");
                    table.ForeignKey(
                        name: "FK_item_tags_items_item_id",
                        column: x => x.item_id,
                        principalTable: "items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_item_tags_tags_tag_id",
                        column: x => x.tag_id,
                        principalTable: "tags",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "text_embeddings",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    chunk_index = table.Column<int>(type: "integer", nullable: false),
                    model_id = table.Column<string>(type: "text", nullable: false),
                    dimensions = table.Column<int>(type: "integer", nullable: false),
                    embedding = table.Column<Vector>(type: "vector", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_text_embeddings", x => x.id);
                    table.CheckConstraint("ck_text_embeddings_chunk_index", "chunk_index >= 0");
                    table.CheckConstraint("ck_text_embeddings_dimensions", "dimensions = vector_dims(embedding)");
                    table.CheckConstraint("ck_text_embeddings_model_id", "btrim(model_id) <> ''");
                    table.ForeignKey(
                        name: "FK_text_embeddings_items_item_id",
                        column: x => x.item_id,
                        principalTable: "items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_assets_local_siglip_vec",
                table: "assets",
                column: "local_siglip_vec")
                .Annotation("Npgsql:IndexMethod", "hnsw")
                .Annotation("Npgsql:IndexOperators", new[] { "vector_cosine_ops" });

            migrationBuilder.CreateIndex(
                name: "IX_assets_search_vector",
                table: "assets",
                column: "search_vector")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "IX_assets_sha256",
                table: "assets",
                column: "sha256",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_collection_items_item_id",
                table: "collection_items",
                column: "item_id");

            migrationBuilder.CreateIndex(
                name: "IX_device_tokens_owner_account_id",
                table: "device_tokens",
                column: "owner_account_id");

            migrationBuilder.CreateIndex(
                name: "IX_device_tokens_token_hash",
                table: "device_tokens",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_enrichment_jobs_asset_id",
                table: "enrichment_jobs",
                column: "asset_id");

            migrationBuilder.CreateIndex(
                name: "IX_enrichment_jobs_item_id",
                table: "enrichment_jobs",
                column: "item_id");

            migrationBuilder.CreateIndex(
                name: "IX_enrichment_jobs_pass_state_available_at",
                table: "enrichment_jobs",
                columns: new[] { "pass", "state", "available_at" });

            migrationBuilder.CreateIndex(
                name: "IX_item_assets_asset_id",
                table: "item_assets",
                column: "asset_id");

            migrationBuilder.CreateIndex(
                name: "IX_item_assets_item_id",
                table: "item_assets",
                column: "item_id",
                unique: true,
                filter: "role = 'Primary'");

            migrationBuilder.CreateIndex(
                name: "IX_item_tags_tag_id",
                table: "item_tags",
                column: "tag_id");

            migrationBuilder.CreateIndex(
                name: "IX_items_canonical_url",
                table: "items",
                column: "canonical_url")
                .Annotation("Npgsql:IndexMethod", "hash");

            migrationBuilder.CreateIndex(
                name: "IX_items_expires_at",
                table: "items",
                column: "expires_at",
                filter: "tier = 'Stream' AND NOT is_favorite");

            migrationBuilder.CreateIndex(
                name: "IX_items_primary_asset_id",
                table: "items",
                column: "primary_asset_id");

            migrationBuilder.CreateIndex(
                name: "IX_items_search_vector",
                table: "items",
                column: "search_vector")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "IX_sessions_owner_account_id",
                table: "sessions",
                column: "owner_account_id");

            migrationBuilder.CreateIndex(
                name: "IX_sessions_token_hash",
                table: "sessions",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_tags_name",
                table: "tags",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_tags_search_vector",
                table: "tags",
                column: "search_vector")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "IX_text_embeddings_item_id_model_id_chunk_index",
                table: "text_embeddings",
                columns: new[] { "item_id", "model_id", "chunk_index" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_text_embeddings_model_id_dimensions",
                table: "text_embeddings",
                columns: new[] { "model_id", "dimensions" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "collection_items");

            migrationBuilder.DropTable(
                name: "device_tokens");

            migrationBuilder.DropTable(
                name: "enrichment_jobs");

            migrationBuilder.DropTable(
                name: "item_assets");

            migrationBuilder.DropTable(
                name: "item_tags");

            migrationBuilder.DropTable(
                name: "sessions");

            migrationBuilder.DropTable(
                name: "system_settings");

            migrationBuilder.DropTable(
                name: "text_embeddings");

            migrationBuilder.DropTable(
                name: "collections");

            migrationBuilder.DropTable(
                name: "tags");

            migrationBuilder.DropTable(
                name: "owner_account");

            migrationBuilder.DropTable(
                name: "items");

            migrationBuilder.DropTable(
                name: "assets");
        }
    }
}
