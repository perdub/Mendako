using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mendako.Data.Migrations;

/// <inheritdoc />
public partial class _20261213132044_AddScriptSourcesAndVersions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ScriptSources",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                ScriptName = table.Column<string>(type: "TEXT", nullable: false),
                Description = table.Column<string>(type: "TEXT", nullable: false),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                ActiveVersionId = table.Column<Guid>(type: "TEXT", nullable: true),
                LastCompileError = table.Column<string>(type: "TEXT", nullable: true),
                Discriminator = table.Column<string>(type: "TEXT", maxLength: 21, nullable: false),
                SourceCode = table.Column<string>(type: "TEXT", nullable: true),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ScriptSources", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "ScriptVersions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                ScriptSourceId = table.Column<Guid>(type: "TEXT", nullable: false),
                VersionNumber = table.Column<int>(type: "INTEGER", nullable: false),
                SourceCode = table.Column<string>(type: "TEXT", nullable: false),
                ContentHash = table.Column<string>(type: "TEXT", nullable: false),
                Note = table.Column<string>(type: "TEXT", nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ScriptVersions", x => x.Id);
                table.ForeignKey(
                    name: "FK_ScriptVersions_ScriptSources_ScriptSourceId",
                    column: x => x.ScriptSourceId,
                    principalTable: "ScriptSources",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ScriptSources_ScriptName",
            table: "ScriptSources",
            column: "ScriptName",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ScriptVersions_ScriptSourceId_VersionNumber",
            table: "ScriptVersions",
            columns: new[] { "ScriptSourceId", "VersionNumber" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ScriptVersions");

        migrationBuilder.DropTable(
            name: "ScriptSources");
    }
}
