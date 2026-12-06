using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Chronicle.Data.Postgres.Migrations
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
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ImportedRating",
                table: "user_game_ownership",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ItemExternalId",
                table: "user_game_ownership",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "NotReportedSince",
                table: "user_game_ownership",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "WishEndedAt",
                table: "user_game_ownership",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "plugin_account_records",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    plugin_id = table.Column<string>(type: "text", nullable: false),
                    user_id = table.Column<int>(type: "integer", nullable: false),
                    section = table.Column<string>(type: "text", nullable: false),
                    content = table.Column<byte[]>(type: "bytea", nullable: false),
                    content_hash = table.Column<string>(type: "text", nullable: false),
                    fetched_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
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
