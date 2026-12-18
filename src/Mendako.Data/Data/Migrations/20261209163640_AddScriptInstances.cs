using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mendako.Migrations;

/// <inheritdoc />
public partial class _20261209163640_AddScriptInstances : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ScriptInstances",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                SerializedValues = table.Column<string>(type: "TEXT", nullable: false),
                FullName = table.Column<string>(type: "TEXT", nullable: false),
                IsEnter = table.Column<bool>(type: "INTEGER", nullable: false),
                graphObject_VisibleName = table.Column<string>(type: "TEXT", nullable: true),
                graphObject_Position_X = table.Column<int>(type: "INTEGER", nullable: false),
                graphObject_Position_Y = table.Column<int>(type: "INTEGER", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ScriptInstances", x => x.Id);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ScriptInstances");
    }
}
