using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mendako.Data.Migrations;

/// <inheritdoc />
public partial class _20261214102932_AddDnsZonesAndRecords : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "DnsZones",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", nullable: false),
                PrimaryNs = table.Column<string>(type: "TEXT", nullable: false),
                AdminEmail = table.Column<string>(type: "TEXT", nullable: false),
                Serial = table.Column<uint>(type: "INTEGER", nullable: false),
                Refresh = table.Column<int>(type: "INTEGER", nullable: false),
                Retry = table.Column<int>(type: "INTEGER", nullable: false),
                Expire = table.Column<int>(type: "INTEGER", nullable: false),
                MinimumTtl = table.Column<int>(type: "INTEGER", nullable: false),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DnsZones", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "DnsRecords",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                DnsZoneId = table.Column<Guid>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", nullable: false),
                Type = table.Column<int>(type: "INTEGER", nullable: false),
                Value = table.Column<string>(type: "TEXT", nullable: false),
                Ttl = table.Column<int>(type: "INTEGER", nullable: false),
                Priority = table.Column<ushort>(type: "INTEGER", nullable: false),
                Weight = table.Column<ushort>(type: "INTEGER", nullable: false),
                Port = table.Column<ushort>(type: "INTEGER", nullable: false),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                IsSystemManaged = table.Column<bool>(type: "INTEGER", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DnsRecords", x => x.Id);
                table.ForeignKey(
                    name: "FK_DnsRecords_DnsZones_DnsZoneId",
                    column: x => x.DnsZoneId,
                    principalTable: "DnsZones",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_DnsRecords_DnsZoneId_Name_Type",
            table: "DnsRecords",
            columns: new[] { "DnsZoneId", "Name", "Type" });

        migrationBuilder.CreateIndex(
            name: "IX_DnsZones_Name",
            table: "DnsZones",
            column: "Name",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "DnsRecords");

        migrationBuilder.DropTable(
            name: "DnsZones");
    }
}
