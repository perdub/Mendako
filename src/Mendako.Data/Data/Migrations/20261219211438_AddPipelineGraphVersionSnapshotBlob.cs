using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mendako.Data.Data.Migrations;

/// <inheritdoc />
public partial class _20261219211438_AddPipelineGraphVersionSnapshotBlob : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<byte[]>(
            name: "SnapshotCompressed",
            table: "PipelineGraphVersions",
            type: "BLOB",
            nullable: false,
            defaultValue: new byte[0]);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "SnapshotCompressed",
            table: "PipelineGraphVersions");
    }
}
