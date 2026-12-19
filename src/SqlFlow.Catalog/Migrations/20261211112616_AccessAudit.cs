using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlFlow.Catalog.Migrations
{
    /// <inheritdoc />
    public partial class AccessAudit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AccessAuditEvent",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    OccurredUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Action = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Outcome = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Actor = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    Subject = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    Method = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    ClientIp = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    UserAgent = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: true),
                    Detail = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccessAuditEvent", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AccessAuditEvent_Action_OccurredUtc",
                schema: "catalog",
                table: "AccessAuditEvent",
                columns: new[] { "Action", "OccurredUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_AccessAuditEvent_Actor_OccurredUtc",
                schema: "catalog",
                table: "AccessAuditEvent",
                columns: new[] { "Actor", "OccurredUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_AccessAuditEvent_OccurredUtc",
                schema: "catalog",
                table: "AccessAuditEvent",
                column: "OccurredUtc");

            migrationBuilder.CreateIndex(
                name: "IX_AccessAuditEvent_Subject_OccurredUtc",
                schema: "catalog",
                table: "AccessAuditEvent",
                columns: new[] { "Subject", "OccurredUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AccessAuditEvent",
                schema: "catalog");
        }
    }
}
