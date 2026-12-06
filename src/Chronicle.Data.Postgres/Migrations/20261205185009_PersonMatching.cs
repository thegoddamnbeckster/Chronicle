using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Chronicle.Data.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class PersonMatching : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "profile_image_url",
                table: "media_credits",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "person_evidence_records",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    source = table.Column<string>(type: "text", nullable: false),
                    external_id = table.Column<string>(type: "text", nullable: false),
                    record_json = table.Column<string>(type: "text", nullable: false),
                    credits_json = table.Column<string>(type: "text", nullable: false),
                    fetched_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_person_evidence_records", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "person_name_keys",
                columns: table => new
                {
                    person_item_id = table.Column<int>(type: "integer", nullable: false),
                    key = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_person_name_keys", x => new { x.person_item_id, x.key });
                    table.ForeignKey(
                        name: "FK_person_name_keys_media_items_person_item_id",
                        column: x => x.person_item_id,
                        principalTable: "media_items",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "idx_person_evidence_unique",
                table: "person_evidence_records",
                columns: new[] { "source", "external_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "idx_person_name_keys_key",
                table: "person_name_keys",
                column: "key");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "person_evidence_records");

            migrationBuilder.DropTable(
                name: "person_name_keys");

            migrationBuilder.DropColumn(
                name: "profile_image_url",
                table: "media_credits");
        }
    }
}
