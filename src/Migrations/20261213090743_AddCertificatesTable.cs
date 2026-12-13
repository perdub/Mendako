using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mendako.Migrations;

/// <inheritdoc />
public partial class _20261213090743_AddCertificatesTable : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Certificates",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                Domain = table.Column<string>(type: "TEXT", nullable: false),
                Pem = table.Column<string>(type: "TEXT", nullable: false),
                Format = table.Column<string>(type: "TEXT", nullable: false),
                IssuedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                ChallengeType = table.Column<string>(type: "TEXT", nullable: false),
                Environment = table.Column<string>(type: "TEXT", nullable: false),
                AutoRenew = table.Column<bool>(type: "INTEGER", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Certificates", x => x.Id);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Certificates");
    }
}
