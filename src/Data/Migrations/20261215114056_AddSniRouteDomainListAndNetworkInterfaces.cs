using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mendako.Data.Migrations;

/// <inheritdoc />
public partial class _20261215114056_AddSniRouteDomainListAndNetworkInterfaces : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "DomainListId",
            table: "SniRoutes",
            type: "TEXT",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "NetworkInterfaces",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                NodeName = table.Column<string>(type: "TEXT", nullable: false),
                InterfaceId = table.Column<string>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", nullable: false),
                Description = table.Column<string>(type: "TEXT", nullable: false),
                Type = table.Column<string>(type: "TEXT", nullable: false),
                OperationalStatus = table.Column<string>(type: "TEXT", nullable: false),
                MacAddress = table.Column<string>(type: "TEXT", nullable: true),
                UnicastAddressesJson = table.Column<string>(type: "TEXT", nullable: false),
                GatewayAddressesJson = table.Column<string>(type: "TEXT", nullable: false),
                DnsAddressesJson = table.Column<string>(type: "TEXT", nullable: false),
                LastSeenUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_NetworkInterfaces", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_SniRoutes_DomainListId",
            table: "SniRoutes",
            column: "DomainListId");

        migrationBuilder.CreateIndex(
            name: "IX_NetworkInterfaces_NodeName_InterfaceId",
            table: "NetworkInterfaces",
            columns: new[] { "NodeName", "InterfaceId" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "NetworkInterfaces");

        migrationBuilder.DropIndex(
            name: "IX_SniRoutes_DomainListId",
            table: "SniRoutes");

        migrationBuilder.DropColumn(
            name: "DomainListId",
            table: "SniRoutes");
    }
}
