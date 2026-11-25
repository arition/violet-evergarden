using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Violet.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OwnerWebAuthentication : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "last_totp_step",
                table: "owner_account",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "passkey_user_handle",
                table: "owner_account",
                type: "uuid",
                nullable: false,
                defaultValueSql: "gen_random_uuid()");

            migrationBuilder.CreateTable(
                name: "owner_passkeys",
                columns: table => new
                {
                    rp_id = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                    credential_id = table.Column<byte[]>(type: "bytea", nullable: false),
                    owner_account_id = table.Column<int>(type: "integer", nullable: false),
                    public_key = table.Column<byte[]>(type: "bytea", nullable: false),
                    sign_count = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_owner_passkeys", x => new { x.rp_id, x.credential_id });
                    table.CheckConstraint("ck_owner_passkeys_counter", "sign_count BETWEEN 0 AND 4294967295");
                    table.CheckConstraint("ck_owner_passkeys_id_length", "octet_length(credential_id) BETWEEN 1 AND 1023");
                    table.ForeignKey(
                        name: "FK_owner_passkeys_owner_account_owner_account_id",
                        column: x => x.owner_account_id,
                        principalTable: "owner_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_owner_passkeys_owner_account_id",
                table: "owner_passkeys",
                column: "owner_account_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "owner_passkeys");

            migrationBuilder.DropColumn(
                name: "last_totp_step",
                table: "owner_account");

            migrationBuilder.DropColumn(
                name: "passkey_user_handle",
                table: "owner_account");
        }
    }
}
