using System;
using Microsoft.EntityFrameworkCore.Migrations;
using NpgsqlTypes;

#nullable disable

namespace Violet.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DurableEnrichmentAndLexicalSearch : Migration
    {
        private static readonly string[] OriginalSearchColumns = ["title", "url", "canonical_url", "domain", "readable_markdown", "notes"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_enrichment_jobs_asset_id",
                table: "enrichment_jobs");

            migrationBuilder.DropIndex(
                name: "IX_enrichment_jobs_item_id",
                table: "enrichment_jobs");

            migrationBuilder.DropIndex(
                name: "IX_enrichment_jobs_pass_state_available_at",
                table: "enrichment_jobs");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "lease_expires_at",
                table: "enrichment_jobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "lease_id",
                table: "enrichment_jobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AlterColumn<NpgsqlTsVector>(
                name: "search_vector",
                table: "items",
                type: "tsvector",
                nullable: true,
                computedColumnSql: "to_tsvector('simple', coalesce(title, '') || ' ' || coalesce(url, '') || ' ' ||\n    coalesce(canonical_url, '') || ' ' || coalesce(domain, '') || ' ' ||\n    regexp_replace(coalesce(url, '') || ' ' || coalesce(canonical_url, ''), '[^[:alnum:]]+', ' ', 'g') || ' ' ||\n    coalesce(readable_markdown, '') || ' ' || coalesce(notes, ''))",
                stored: true,
                oldClrType: typeof(NpgsqlTsVector),
                oldType: "tsvector",
                oldNullable: true)
                .OldAnnotation("Npgsql:TsVectorConfig", "simple")
                .OldAnnotation("Npgsql:TsVectorProperties", OriginalSearchColumns);

            migrationBuilder.CreateIndex(
                name: "IX_enrichment_jobs_asset_id",
                table: "enrichment_jobs",
                column: "asset_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_enrichment_jobs_item_id",
                table: "enrichment_jobs",
                column: "item_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_enrichment_jobs_pass_available_at",
                table: "enrichment_jobs",
                columns: ["pass", "available_at"],
                filter: "state = 'Pending'");

            migrationBuilder.CreateIndex(
                name: "IX_enrichment_jobs_pass_lease_expires_at",
                table: "enrichment_jobs",
                columns: ["pass", "lease_expires_at"],
                filter: "state = 'Running'");

            // The old schema had no lease, so an old running row has no worker we can fence.
            migrationBuilder.Sql("""
                UPDATE enrichment_jobs SET state = 'Pending', available_at = statement_timestamp() WHERE state = 'Running';

                INSERT INTO enrichment_jobs (id, pass, asset_id, state, attempt_count, created_at, available_at)
                SELECT gen_random_uuid(), 'Local', id, 'Pending', 0, statement_timestamp(), statement_timestamp() FROM assets
                ON CONFLICT (asset_id) DO NOTHING;

                INSERT INTO enrichment_jobs (id, pass, item_id, state, attempt_count, created_at, available_at)
                SELECT gen_random_uuid(), 'Deep', id, 'Pending', 0, statement_timestamp(), statement_timestamp() FROM items WHERE tier = 'Vault'
                ON CONFLICT (item_id) DO NOTHING;
                """);

            migrationBuilder.AddCheckConstraint(
                name: "ck_enrichment_jobs_lease",
                table: "enrichment_jobs",
                sql: "(state = 'Running' AND lease_id IS NOT NULL AND lease_expires_at IS NOT NULL) OR\n(state <> 'Running' AND lease_id IS NULL AND lease_expires_at IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_enrichment_jobs_asset_id",
                table: "enrichment_jobs");

            migrationBuilder.DropIndex(
                name: "IX_enrichment_jobs_item_id",
                table: "enrichment_jobs");

            migrationBuilder.DropIndex(
                name: "IX_enrichment_jobs_pass_available_at",
                table: "enrichment_jobs");

            migrationBuilder.DropIndex(
                name: "IX_enrichment_jobs_pass_lease_expires_at",
                table: "enrichment_jobs");

            migrationBuilder.DropCheckConstraint(
                name: "ck_enrichment_jobs_lease",
                table: "enrichment_jobs");

            migrationBuilder.DropColumn(
                name: "lease_expires_at",
                table: "enrichment_jobs");

            migrationBuilder.DropColumn(
                name: "lease_id",
                table: "enrichment_jobs");

            migrationBuilder.AlterColumn<NpgsqlTsVector>(
                name: "search_vector",
                table: "items",
                type: "tsvector",
                nullable: true,
                oldClrType: typeof(NpgsqlTsVector),
                oldType: "tsvector",
                oldNullable: true,
                oldComputedColumnSql: "to_tsvector('simple', coalesce(title, '') || ' ' || coalesce(url, '') || ' ' ||\n    coalesce(canonical_url, '') || ' ' || coalesce(domain, '') || ' ' ||\n    regexp_replace(coalesce(url, '') || ' ' || coalesce(canonical_url, ''), '[^[:alnum:]]+', ' ', 'g') || ' ' ||\n    coalesce(readable_markdown, '') || ' ' || coalesce(notes, ''))")
                .Annotation("Npgsql:TsVectorConfig", "simple")
                .Annotation("Npgsql:TsVectorProperties", OriginalSearchColumns);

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
                columns: ["pass", "state", "available_at"]);
        }
    }
}
