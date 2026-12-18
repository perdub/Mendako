using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mendako.Data.Migrations;

/// <inheritdoc />
public partial class _20261214182758_AddIngressRoutesAndTunnels : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "NetworkTunnels",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", nullable: false),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                Protocol = table.Column<string>(type: "TEXT", nullable: false),
                ListenAddress = table.Column<string>(type: "TEXT", nullable: false),
                ListenPort = table.Column<int>(type: "INTEGER", nullable: false),
                Target = table.Column<string>(type: "TEXT", nullable: false),
                OutboundBind = table.Column<string>(type: "TEXT", nullable: true),
                ProxyProtocol = table.Column<string>(type: "TEXT", nullable: false),
                ConnectTimeoutSecs = table.Column<int>(type: "INTEGER", nullable: false),
                IdleTimeoutSecs = table.Column<int>(type: "INTEGER", nullable: false),
                TcpNoDelay = table.Column<bool>(type: "INTEGER", nullable: false),
                TcpKeepAlive = table.Column<bool>(type: "INTEGER", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_NetworkTunnels", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "SniRoutes",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", nullable: false),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                Priority = table.Column<int>(type: "INTEGER", nullable: false),
                Pattern = table.Column<string>(type: "TEXT", nullable: false),
                Protocols = table.Column<string>(type: "TEXT", nullable: false),
                Target = table.Column<string>(type: "TEXT", nullable: true),
                Mode = table.Column<string>(type: "TEXT", nullable: false),
                ProxyProtocol = table.Column<string>(type: "TEXT", nullable: false),
                OutboundBind = table.Column<string>(type: "TEXT", nullable: true),
                ConnectTimeoutSecs = table.Column<int>(type: "INTEGER", nullable: false),
                IdleTimeoutSecs = table.Column<int>(type: "INTEGER", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SniRoutes", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_NetworkTunnels_ListenAddress_ListenPort",
            table: "NetworkTunnels",
            columns: new[] { "ListenAddress", "ListenPort" });

        migrationBuilder.CreateIndex(
            name: "IX_SniRoutes_Priority",
            table: "SniRoutes",
            column: "Priority");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "NetworkTunnels");

        migrationBuilder.DropTable(
            name: "SniRoutes");
    }
}
