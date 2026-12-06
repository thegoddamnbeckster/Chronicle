using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Chronicle.Data.Migrations
{
    /// <inheritdoc />
    public partial class LibraryHierarchy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DetailsJson",
                table: "user_game_ownership",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ImportedRating",
                table: "user_game_ownership",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ItemExternalId",
                table: "user_game_ownership",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "NotReportedSince",
                table: "user_game_ownership",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "WishEndedAt",
                table: "user_game_ownership",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "plugin_account_records",
                columns: table => new
                {
                    id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    plugin_id = table.Column<string>(type: "TEXT", nullable: false),
                    user_id = table.Column<int>(type: "INTEGER", nullable: false),
                    section = table.Column<string>(type: "TEXT", nullable: false),
                    content = table.Column<byte[]>(type: "BLOB", nullable: false),
                    content_hash = table.Column<string>(type: "TEXT", nullable: false),
                    fetched_at = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_plugin_account_records", x => x.id);
                    table.ForeignKey(
                        name: "FK_plugin_account_records_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "idx_plugin_account_records_section",
                table: "plugin_account_records",
                columns: new[] { "plugin_id", "user_id", "section", "fetched_at" });

            migrationBuilder.CreateIndex(
                name: "IX_plugin_account_records_user_id",
                table: "plugin_account_records",
                column: "user_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "plugin_account_records");

            migrationBuilder.DropColumn(
                name: "DetailsJson",
                table: "user_game_ownership");

            migrationBuilder.DropColumn(
                name: "ImportedRating",
                table: "user_game_ownership");

            migrationBuilder.DropColumn(
                name: "ItemExternalId",
                table: "user_game_ownership");

            migrationBuilder.DropColumn(
                name: "NotReportedSince",
                table: "user_game_ownership");

            migrationBuilder.DropColumn(
                name: "WishEndedAt",
                table: "user_game_ownership");
        }
    }
}
