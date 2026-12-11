using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mendako.Migrations;

/// <inheritdoc />
public partial class _20261211150235_AddPipelineGraphs : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "PipelineGraphId",
            table: "ScriptInstances",
            type: "TEXT",
            nullable: false,
            defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

        migrationBuilder.CreateTable(
            name: "PipelineGraphs",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", nullable: false),
                ScriptType = table.Column<string>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PipelineGraphs", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ScriptInstances_PipelineGraphId",
            table: "ScriptInstances",
            column: "PipelineGraphId");

        migrationBuilder.CreateIndex(
            name: "IX_PipelineGraphs_Name",
            table: "PipelineGraphs",
            column: "Name",
            unique: true);

        migrationBuilder.Sql("""
            INSERT INTO "PipelineGraphs" ("Id", "Name", "ScriptType", "UpdatedAtUtc", "IsDeleted")
            SELECT '00000000-0000-0000-0000-000000000001', 'dns', 'Mendako.Scripts.Interfaces.DnsScript', CURRENT_TIMESTAMP, 0
            WHERE EXISTS (SELECT 1 FROM "ScriptInstances");

            UPDATE "ScriptInstances"
            SET "PipelineGraphId" = '00000000-0000-0000-0000-000000000001'
            WHERE EXISTS (SELECT 1 FROM "PipelineGraphs" WHERE "Id" = '00000000-0000-0000-0000-000000000001');
            """);

        migrationBuilder.AddForeignKey(
            name: "FK_ScriptInstances_PipelineGraphs_PipelineGraphId",
            table: "ScriptInstances",
            column: "PipelineGraphId",
            principalTable: "PipelineGraphs",
            principalColumn: "Id",
            onDelete: ReferentialAction.Cascade);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_ScriptInstances_PipelineGraphs_PipelineGraphId",
            table: "ScriptInstances");

        migrationBuilder.DropTable(
            name: "PipelineGraphs");

        migrationBuilder.DropIndex(
            name: "IX_ScriptInstances_PipelineGraphId",
            table: "ScriptInstances");

        migrationBuilder.DropColumn(
            name: "PipelineGraphId",
            table: "ScriptInstances");
    }
}
