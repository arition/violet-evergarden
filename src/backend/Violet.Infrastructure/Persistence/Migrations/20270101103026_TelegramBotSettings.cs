using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Violet.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TelegramBotSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "telegram_bot_settings",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    revision = table.Column<long>(type: "bigint", nullable: false),
                    protected_bot_token = table.Column<byte[]>(type: "bytea", nullable: true),
                    bot_id = table.Column<long>(type: "bigint", nullable: true),
                    bot_username = table.Column<string>(type: "text", nullable: true),
                    owner_user_id = table.Column<long>(type: "bigint", nullable: true),
                    owner_display_name = table.Column<string>(type: "text", nullable: true),
                    owner_paired_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    pairing_code_hash = table.Column<byte[]>(type: "bytea", nullable: true),
                    pairing_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_telegram_bot_settings", x => x.id);
                    table.CheckConstraint("ck_telegram_bot_settings_owner", "owner_user_id IS NULL OR (owner_user_id > 0 AND bot_id IS NOT NULL)");
                    table.CheckConstraint("ck_telegram_bot_settings_pairing", "(pairing_code_hash IS NULL) = (pairing_expires_at IS NULL) AND\n(pairing_code_hash IS NULL OR octet_length(pairing_code_hash) = 32) AND\n(pairing_code_hash IS NULL OR bot_id IS NOT NULL)");
                    table.CheckConstraint("ck_telegram_bot_settings_revision", "revision > 0");
                    table.CheckConstraint("ck_telegram_bot_settings_singleton", "id = 1");
                    table.CheckConstraint("ck_telegram_bot_settings_token", "(protected_bot_token IS NULL) = (bot_id IS NULL)");
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "telegram_bot_settings");
        }
    }
}
