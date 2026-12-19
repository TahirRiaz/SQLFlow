using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlFlow.Catalog.Migrations
{
    /// <summary>
    /// Adds what a run's key match came to (<c>Run.MatchKeysJson</c>: <c>result.matchKeys</c> of its run.json, the rows it
    /// weighed, found gone and marked, or withheld and why), kept for every kind. The built-in ingestion kind keeps no result on
    /// its row, so until now an approval of a withheld key match had nothing to read. Null for every run before, which kept none.
    /// </summary>
    public partial class RunMatchKeysOutcome : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MatchKeysJson",
                schema: "catalog",
                table: "Run",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MatchKeysJson",
                schema: "catalog",
                table: "Run");
        }
    }
}
