using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mendako.Data.Data.Migrations;

/// <inheritdoc />
public partial class _20261219215553_AddScheduledJobs : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ScheduledJobs",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", nullable: false),
                Description = table.Column<string>(type: "TEXT", nullable: false),
                ScriptName = table.Column<string>(type: "TEXT", nullable: false),
                CronExpression = table.Column<string>(type: "TEXT", nullable: false),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                TimeoutSeconds = table.Column<int>(type: "INTEGER", nullable: false),
                LastRunAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                NextRunAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                LastDurationMs = table.Column<long>(type: "INTEGER", nullable: true),
                LastStatus = table.Column<string>(type: "TEXT", nullable: true),
                LastError = table.Column<string>(type: "TEXT", nullable: true),
                RunCount = table.Column<int>(type: "INTEGER", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ScheduledJobs", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ScheduledJobs_Name",
            table: "ScheduledJobs",
            column: "Name",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ScheduledJobs");
    }
}
