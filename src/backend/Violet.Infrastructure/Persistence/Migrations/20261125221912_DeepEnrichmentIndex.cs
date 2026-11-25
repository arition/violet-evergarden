using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Violet.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DeepEnrichmentIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "deep_vision_input",
                table: "items",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "deep_generation",
                table: "enrichment_jobs",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "vlm_model_id",
                table: "assets",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string[]>(
                name: "vlm_tags",
                table: "assets",
                type: "text[]",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "deep_index_state",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    signature = table.Column<string>(type: "text", nullable: false),
                    model_id = table.Column<string>(type: "text", nullable: true),
                    dimensions = table.Column<int>(type: "integer", nullable: true),
                    generation = table.Column<long>(type: "bigint", nullable: false),
                    last_rebuild_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_deep_index_state", x => x.id);
                    table.CheckConstraint("ck_deep_index_state_model", "(model_id IS NULL) = (dimensions IS NULL) AND (dimensions IS NULL OR dimensions > 0)");
                    table.CheckConstraint("ck_deep_index_state_singleton", "id = 1");
                    table.CheckConstraint("ck_deep_index_state_version", "revision >= 0 AND generation >= 0");
                });

            migrationBuilder.InsertData(
                table: "deep_index_state",
                columns: ["id", "dimensions", "generation", "last_rebuild_at", "model_id", "revision", "signature"],
                values: [1, null, 0L, null, null, 0L, ""]);

            migrationBuilder.CreateIndex(
                name: "IX_enrichment_jobs_deep_generation_id",
                table: "enrichment_jobs",
                columns: ["deep_generation", "id"],
                filter: "pass = 'Deep'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "deep_index_state");

            migrationBuilder.DropIndex(
                name: "IX_enrichment_jobs_deep_generation_id",
                table: "enrichment_jobs");

            migrationBuilder.DropColumn(
                name: "deep_vision_input",
                table: "items");

            migrationBuilder.DropColumn(
                name: "deep_generation",
                table: "enrichment_jobs");

            migrationBuilder.DropColumn(
                name: "vlm_model_id",
                table: "assets");

            migrationBuilder.DropColumn(
                name: "vlm_tags",
                table: "assets");
        }
    }
}
