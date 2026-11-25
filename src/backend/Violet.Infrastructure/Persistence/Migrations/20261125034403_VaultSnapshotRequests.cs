using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Violet.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class VaultSnapshotRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "vault_snapshot_requests",
                columns: table => new
                {
                    item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_html = table.Column<bool>(type: "boolean", nullable: false),
                    request_visual = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vault_snapshot_requests", x => x.item_id);
                    table.CheckConstraint("ck_vault_snapshot_requests_output", "request_html OR request_visual");
                    table.ForeignKey(
                        name: "FK_vault_snapshot_requests_items_item_id",
                        column: x => x.item_id,
                        principalTable: "items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "vault_snapshot_requests");
        }
    }
}
