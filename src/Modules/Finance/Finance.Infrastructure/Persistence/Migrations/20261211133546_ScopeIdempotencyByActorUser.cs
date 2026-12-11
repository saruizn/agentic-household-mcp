using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Finance.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ScopeIdempotencyByActorUser : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_idempotency_records_IdempotencyKey_RequestName",
                schema: "finance",
                table: "idempotency_records");

            migrationBuilder.AddColumn<string>(
                name: "ActorUserId",
                schema: "finance",
                table: "idempotency_records",
                type: "character varying(256)",
                maxLength: 256,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "IX_idempotency_records_ActorUserId_IdempotencyKey_RequestName",
                schema: "finance",
                table: "idempotency_records",
                columns: new[] { "ActorUserId", "IdempotencyKey", "RequestName" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_idempotency_records_ActorUserId_IdempotencyKey_RequestName",
                schema: "finance",
                table: "idempotency_records");

            migrationBuilder.DropColumn(
                name: "ActorUserId",
                schema: "finance",
                table: "idempotency_records");

            migrationBuilder.CreateIndex(
                name: "IX_idempotency_records_IdempotencyKey_RequestName",
                schema: "finance",
                table: "idempotency_records",
                columns: new[] { "IdempotencyKey", "RequestName" },
                unique: true);
        }
    }
}
