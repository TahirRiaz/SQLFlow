using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlFlow.Catalog.Migrations
{
    /// <summary>
    /// Adds the bound on rows a run gave its key match (<c>Run.MatchKeysThresholdRows</c>: the most rows an ingestion flow's key
    /// match was allowed to mark or delete on that run, whatever their share), which an approval of a withheld key match sets to
    /// the rows the person was shown, so what was approved, by whom (<c>RequestedBy</c>), is read from the run history. Null for
    /// every run before, given no such bound.
    /// </summary>
    public partial class RunMatchKeysThresholdRows : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "MatchKeysThresholdRows",
                schema: "catalog",
                table: "Run",
                type: "bigint",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MatchKeysThresholdRows",
                schema: "catalog",
                table: "Run");
        }
    }
}
