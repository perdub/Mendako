using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mendako.Migrations;

/// <inheritdoc />
public partial class _20261211191941_AddGraphObjectColor : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "graphObject_Color",
            table: "ScriptInstances",
            type: "INTEGER",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "graphObject_Color",
            table: "ScriptInstances");
    }
}
