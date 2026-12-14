using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Persistence.Migrations;

/// <inheritdoc />
public partial class _20261214221730_AddPaymentProcessing : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Gateway",
            columns: table => new
            {
                PaymentId = table.Column<Guid>(type: "uuid", nullable: false),
                Operation = table.Column<string>(type: "text", nullable: false),
                Success = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Gateway", x => new { x.PaymentId, x.Operation });
                table.ForeignKey(
                    name: "FK_Gateway_Payments_PaymentId",
                    column: x => x.PaymentId,
                    principalTable: "Payments",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Inbox",
            columns: table => new
            {
                Consumer = table.Column<string>(type: "text", nullable: false),
                EventId = table.Column<Guid>(type: "uuid", nullable: false),
                PaymentId = table.Column<Guid>(type: "uuid", nullable: false),
                Operation = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Inbox", x => new { x.Consumer, x.EventId });
                table.ForeignKey(
                    name: "FK_Inbox_Payments_PaymentId",
                    column: x => x.PaymentId,
                    principalTable: "Payments",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Posting",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                PaymentId = table.Column<Guid>(type: "uuid", nullable: false),
                Operation = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Posting", x => x.Id);
                table.ForeignKey(
                    name: "FK_Posting_Payments_PaymentId",
                    column: x => x.PaymentId,
                    principalTable: "Payments",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Trace",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                EventId = table.Column<Guid>(type: "uuid", nullable: false),
                Stage = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Trace", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Entry",
            columns: table => new
            {
                PostingId = table.Column<Guid>(type: "uuid", nullable: false),
                Side = table.Column<string>(type: "text", nullable: false),
                Account = table.Column<string>(type: "text", nullable: false),
                Amount = table.Column<long>(type: "bigint", nullable: false),
                Currency = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Entry", x => new { x.PostingId, x.Side });
                table.CheckConstraint("valid_entry", " \"Side\" IN ('Debit','Credit') AND \"Amount\">0 AND \"Currency\"='USD' ");
                table.ForeignKey(
                    name: "FK_Entry_Posting_PostingId",
                    column: x => x.PostingId,
                    principalTable: "Posting",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Entry_PostingId_Account",
            table: "Entry",
            columns: new[] { "PostingId", "Account" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Inbox_PaymentId",
            table: "Inbox",
            column: "PaymentId");

        migrationBuilder.CreateIndex(
            name: "IX_Posting_PaymentId_Operation",
            table: "Posting",
            columns: new[] { "PaymentId", "Operation" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Entry");

        migrationBuilder.DropTable(
            name: "Gateway");

        migrationBuilder.DropTable(
            name: "Inbox");

        migrationBuilder.DropTable(
            name: "Trace");

        migrationBuilder.DropTable(
            name: "Posting");
    }
}
