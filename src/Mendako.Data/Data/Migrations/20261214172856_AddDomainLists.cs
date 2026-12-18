using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mendako.Data.Migrations;

/// <inheritdoc />
public partial class _20261214172856_AddDomainLists : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "DomainLists",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", nullable: false),
                Description = table.Column<string>(type: "TEXT", nullable: false),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                MatchSubdomains = table.Column<bool>(type: "INTEGER", nullable: false),
                RefreshIntervalHours = table.Column<int>(type: "INTEGER", nullable: false),
                AutoRefreshEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                UrlsJson = table.Column<string>(type: "TEXT", nullable: false),
                DomainsJson = table.Column<string>(type: "TEXT", nullable: false),
                ExcludeDomainsJson = table.Column<string>(type: "TEXT", nullable: false),
                ReferencedListIdsJson = table.Column<string>(type: "TEXT", nullable: false),
                LastDomainCount = table.Column<int>(type: "INTEGER", nullable: false),
                LastRefreshedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                LastError = table.Column<string>(type: "TEXT", nullable: true),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DomainLists", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_DomainLists_Name",
            table: "DomainLists",
            column: "Name",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "DomainLists");
    }
}
