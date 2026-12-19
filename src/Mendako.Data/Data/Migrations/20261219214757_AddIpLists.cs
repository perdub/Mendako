using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mendako.Data.Data.Migrations;

/// <inheritdoc />
public partial class _20261219214757_AddIpLists : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "IpLists",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                UrlsJson = table.Column<string>(type: "TEXT", nullable: false),
                EntriesJson = table.Column<string>(type: "TEXT", nullable: false),
                ExcludeEntriesJson = table.Column<string>(type: "TEXT", nullable: false),
                ReferencedListIdsJson = table.Column<string>(type: "TEXT", nullable: false),
                LastEntryCount = table.Column<int>(type: "INTEGER", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false),
                Name = table.Column<string>(type: "TEXT", nullable: false),
                Description = table.Column<string>(type: "TEXT", nullable: false),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                RefreshIntervalHours = table.Column<int>(type: "INTEGER", nullable: false),
                AutoRefreshEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                RawContent = table.Column<string>(type: "TEXT", nullable: false),
                LastRefreshedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                LastError = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IpLists", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_IpLists_Name",
            table: "IpLists",
            column: "Name",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "IpLists");
    }
}
