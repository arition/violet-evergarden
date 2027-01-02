using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Violet.Infrastructure.Persistence.Migrations
{
    /// <summary>Requires owner consent before Violet sends search queries to the embedding provider.</summary>
    public partial class AddDeepProviderSendSearchQueries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_deep_provider_settings_embeddings",
                table: "deep_provider_settings");

            migrationBuilder.AddColumn<bool>(
                name: "embeddings_send_search_queries",
                table: "deep_provider_settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddCheckConstraint(
                name: "ck_deep_provider_settings_embeddings",
                table: "deep_provider_settings",
                sql: "(embeddings_base_url IS NULL) = (embeddings_model IS NULL) AND\n(embeddings_base_url IS NULL) = (embeddings_dimensions IS NULL) AND\n(embeddings_api_key IS NULL OR embeddings_base_url IS NOT NULL) AND\n(embeddings_dimensions IS NULL OR embeddings_dimensions BETWEEN 1 AND 4096) AND\n(embeddings_base_url IS NOT NULL OR NOT embeddings_send_dimensions) AND\n(embeddings_base_url IS NOT NULL OR NOT embeddings_send_search_queries)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_deep_provider_settings_embeddings",
                table: "deep_provider_settings");

            migrationBuilder.DropColumn(
                name: "embeddings_send_search_queries",
                table: "deep_provider_settings");

            migrationBuilder.AddCheckConstraint(
                name: "ck_deep_provider_settings_embeddings",
                table: "deep_provider_settings",
                sql: "(embeddings_base_url IS NULL) = (embeddings_model IS NULL) AND\n(embeddings_base_url IS NULL) = (embeddings_dimensions IS NULL) AND\n(embeddings_api_key IS NULL OR embeddings_base_url IS NOT NULL) AND\n(embeddings_dimensions IS NULL OR embeddings_dimensions BETWEEN 1 AND 4096) AND\n(embeddings_base_url IS NOT NULL OR NOT embeddings_send_dimensions)");
        }
    }
}
