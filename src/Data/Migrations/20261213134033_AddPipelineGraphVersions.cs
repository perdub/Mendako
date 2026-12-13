using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mendako.Data.Migrations;

/// <inheritdoc />
public partial class _20261213134033_AddPipelineGraphVersions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "ActiveVersionId",
            table: "PipelineGraphs",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "DraftJson",
            table: "PipelineGraphs",
            type: "TEXT",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "PipelineGraphVersions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                PipelineGraphId = table.Column<Guid>(type: "TEXT", nullable: false),
                VersionNumber = table.Column<int>(type: "INTEGER", nullable: false),
                GraphHash = table.Column<string>(type: "TEXT", nullable: false),
                SnapshotJson = table.Column<string>(type: "TEXT", nullable: false),
                Note = table.Column<string>(type: "TEXT", nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PipelineGraphVersions", x => x.Id);
                table.ForeignKey(
                    name: "FK_PipelineGraphVersions_PipelineGraphs_PipelineGraphId",
                    column: x => x.PipelineGraphId,
                    principalTable: "PipelineGraphs",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_PipelineGraphVersions_PipelineGraphId_VersionNumber",
            table: "PipelineGraphVersions",
            columns: new[] { "PipelineGraphId", "VersionNumber" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "PipelineGraphVersions");

        migrationBuilder.DropColumn(
            name: "ActiveVersionId",
            table: "PipelineGraphs");

        migrationBuilder.DropColumn(
            name: "DraftJson",
            table: "PipelineGraphs");
    }
}
