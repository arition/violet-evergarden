using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Violet.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OwnerBootstrapCompletion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "owner_bootstrap_completion",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_owner_bootstrap_completion", x => x.id);
                    table.CheckConstraint("ck_owner_bootstrap_completion_singleton", "id = 1");
                });

            migrationBuilder.Sql("INSERT INTO owner_bootstrap_completion (id) SELECT id FROM owner_account");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "owner_bootstrap_completion");
        }
    }
}
