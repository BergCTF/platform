using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Berg.Api.Migrations;

/// <inheritdoc />
public partial class PlayerBan : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "BanReason",
            table: "Players",
            type: "character varying(1024)",
            maxLength: 1024,
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "BannedAt",
            table: "Players",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "IsBanned",
            table: "Players",
            type: "boolean",
            nullable: false,
            defaultValue: false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "BanReason",
            table: "Players");

        migrationBuilder.DropColumn(
            name: "BannedAt",
            table: "Players");

        migrationBuilder.DropColumn(
            name: "IsBanned",
            table: "Players");
    }
}
