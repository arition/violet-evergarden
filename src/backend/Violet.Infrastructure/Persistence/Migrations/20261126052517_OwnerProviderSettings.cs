using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Violet.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OwnerProviderSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "deep_provider_settings",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    vision_base_url = table.Column<string>(type: "text", nullable: true),
                    vision_model = table.Column<string>(type: "text", nullable: true),
                    vision_api_key = table.Column<byte[]>(type: "bytea", nullable: true),
                    embeddings_base_url = table.Column<string>(type: "text", nullable: true),
                    embeddings_model = table.Column<string>(type: "text", nullable: true),
                    embeddings_api_key = table.Column<byte[]>(type: "bytea", nullable: true),
                    embeddings_dimensions = table.Column<int>(type: "integer", nullable: true),
                    embeddings_send_dimensions = table.Column<bool>(type: "boolean", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_deep_provider_settings", x => x.id);
                    table.CheckConstraint("ck_deep_provider_settings_embeddings", "(embeddings_base_url IS NULL) = (embeddings_model IS NULL) AND\n(embeddings_base_url IS NULL) = (embeddings_dimensions IS NULL) AND\n(embeddings_api_key IS NULL OR embeddings_base_url IS NOT NULL) AND\n(embeddings_dimensions IS NULL OR embeddings_dimensions BETWEEN 1 AND 4096) AND\n(embeddings_base_url IS NOT NULL OR NOT embeddings_send_dimensions)");
                    table.CheckConstraint("ck_deep_provider_settings_revision", "revision > 0");
                    table.CheckConstraint("ck_deep_provider_settings_singleton", "id = 1");
                    table.CheckConstraint("ck_deep_provider_settings_vision", "(vision_base_url IS NULL) = (vision_model IS NULL) AND (vision_api_key IS NULL OR vision_base_url IS NOT NULL)");
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "deep_provider_settings");
        }
    }
}
