using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mendako.Data.Migrations;

/// <inheritdoc />
public partial class _20261214205407_AddDomainListRawContent : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "RawContent",
            table: "DomainLists",
            type: "TEXT",
            nullable: false,
            defaultValue: "");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "RawContent",
            table: "DomainLists");
    }
}
