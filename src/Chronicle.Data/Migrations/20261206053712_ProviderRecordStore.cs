using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Chronicle.Data.Migrations
{
    /// <inheritdoc />
    public partial class ProviderRecordStore : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "provider_record_groups",
                columns: table => new
                {
                    id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    plugin_id = table.Column<string>(type: "TEXT", nullable: false),
                    group_key = table.Column<string>(type: "TEXT", nullable: false),
                    subject_key = table.Column<string>(type: "TEXT", nullable: true),
                    state = table.Column<string>(type: "TEXT", nullable: false),
                    attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    last_error = table.Column<string>(type: "TEXT", nullable: true),
                    shared_keys_json = table.Column<string>(type: "TEXT", nullable: true),
                    composed_at = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_provider_record_groups", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "provider_records",
                columns: table => new
                {
                    id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    plugin_id = table.Column<string>(type: "TEXT", nullable: false),
                    key = table.Column<string>(type: "TEXT", nullable: false),
                    kind = table.Column<string>(type: "TEXT", nullable: false),
                    subject_key = table.Column<string>(type: "TEXT", nullable: true),
                    owner_user_id = table.Column<int>(type: "INTEGER", nullable: true),
                    state = table.Column<string>(type: "TEXT", nullable: false),
                    priority = table.Column<int>(type: "INTEGER", nullable: false),
                    due_at = table.Column<DateTime>(type: "TEXT", nullable: false),
                    attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    last_error = table.Column<string>(type: "TEXT", nullable: true),
                    refresh_after_seconds = table.Column<int>(type: "INTEGER", nullable: true),
                    group_key = table.Column<string>(type: "TEXT", nullable: true),
                    title = table.Column<string>(type: "TEXT", nullable: true),
                    url = table.Column<string>(type: "TEXT", nullable: true),
                    summary_json = table.Column<string>(type: "TEXT", nullable: true),
                    search_text = table.Column<string>(type: "TEXT", nullable: true),
                    references_json = table.Column<string>(type: "TEXT", nullable: true),
                    requested_at = table.Column<DateTime>(type: "TEXT", nullable: false),
                    fetched_at = table.Column<DateTime>(type: "TEXT", nullable: true),
                    confirmed_at = table.Column<DateTime>(type: "TEXT", nullable: true),
                    gone_at = table.Column<DateTime>(type: "TEXT", nullable: true),
                    delisted_at = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_provider_records", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "provider_record_group_members",
                columns: table => new
                {
                    group_id = table.Column<int>(type: "INTEGER", nullable: false),
                    record_id = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_provider_record_group_members", x => new { x.group_id, x.record_id });
                    table.ForeignKey(
                        name: "FK_provider_record_group_members_provider_record_groups_group_id",
                        column: x => x.group_id,
                        principalTable: "provider_record_groups",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_provider_record_group_members_provider_records_record_id",
                        column: x => x.record_id,
                        principalTable: "provider_records",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "provider_record_versions",
                columns: table => new
                {
                    id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    record_id = table.Column<int>(type: "INTEGER", nullable: false),
                    content = table.Column<byte[]>(type: "BLOB", nullable: false),
                    content_hash = table.Column<string>(type: "TEXT", nullable: false),
                    fetched_at = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_provider_record_versions", x => x.id);
                    table.ForeignKey(
                        name: "FK_provider_record_versions_provider_records_record_id",
                        column: x => x.record_id,
                        principalTable: "provider_records",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "idx_provider_record_group_members_record",
                table: "provider_record_group_members",
                column: "record_id");

            migrationBuilder.CreateIndex(
                name: "idx_provider_record_groups_key",
                table: "provider_record_groups",
                columns: new[] { "plugin_id", "group_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "idx_provider_record_groups_state",
                table: "provider_record_groups",
                columns: new[] { "plugin_id", "state" });

            migrationBuilder.CreateIndex(
                name: "idx_provider_record_versions",
                table: "provider_record_versions",
                columns: new[] { "record_id", "fetched_at" });

            migrationBuilder.CreateIndex(
                name: "idx_provider_records_key",
                table: "provider_records",
                columns: new[] { "plugin_id", "key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "idx_provider_records_queue",
                table: "provider_records",
                columns: new[] { "plugin_id", "state", "priority", "due_at" });

            migrationBuilder.CreateIndex(
                name: "idx_provider_records_subject",
                table: "provider_records",
                columns: new[] { "plugin_id", "subject_key", "kind" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "provider_record_group_members");

            migrationBuilder.DropTable(
                name: "provider_record_versions");

            migrationBuilder.DropTable(
                name: "provider_record_groups");

            migrationBuilder.DropTable(
                name: "provider_records");
        }
    }
}
