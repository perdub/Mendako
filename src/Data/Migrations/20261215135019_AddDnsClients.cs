using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mendako.Data.Migrations;

/// <inheritdoc />
public partial class _20261215135019_AddDnsClients : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "DnsClients",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", nullable: false),
                Description = table.Column<string>(type: "TEXT", nullable: false),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                AllowSniProxyAccess = table.Column<bool>(type: "INTEGER", nullable: false),
                TokensJson = table.Column<string>(type: "TEXT", nullable: false),
                DomainsJson = table.Column<string>(type: "TEXT", nullable: false),
                AllowedCidrsJson = table.Column<string>(type: "TEXT", nullable: false),
                TagsJson = table.Column<string>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DnsClients", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_DnsClients_Name",
            table: "DnsClients",
            column: "Name",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "DnsClients");
    }
}
