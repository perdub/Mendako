using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mendako.Data.Migrations;

/// <inheritdoc />
public partial class _20261214100513_AddGraphObjectDescription : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "graphObject_Description",
            table: "ScriptInstances",
            type: "TEXT",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "graphObject_Description",
            table: "ScriptInstances");
    }
}
