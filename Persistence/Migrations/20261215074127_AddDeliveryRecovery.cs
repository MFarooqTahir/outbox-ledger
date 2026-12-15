using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Persistence.Migrations;

/// <inheritdoc />
public partial class _20261215074127_AddDeliveryRecovery : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Recovery",
            columns: table => new
            {
                EventId = table.Column<Guid>(type: "uuid", nullable: false),
                Cycle = table.Column<int>(type: "integer", nullable: false),
                Attempts = table.Column<int>(type: "integer", nullable: false),
                Status = table.Column<string>(type: "text", nullable: false),
                Reason = table.Column<string>(type: "text", nullable: false),
                Due = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Uncertain = table.Column<bool>(type: "boolean", nullable: false),
                Started = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Recovery", x => new { x.EventId, x.Cycle });
            });

        migrationBuilder.CreateTable(
            name: "Rejected",
            columns: table => new
            {
                Fingerprint = table.Column<string>(type: "text", nullable: false),
                EventId = table.Column<Guid>(type: "uuid", nullable: true),
                Reason = table.Column<string>(type: "text", nullable: false),
                At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Rejected", x => x.Fingerprint);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Recovery");

        migrationBuilder.DropTable(
            name: "Rejected");
    }
}
