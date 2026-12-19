using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlFlow.Catalog.Migrations
{
    /// <summary>
    /// Adds the key match threshold a run gave itself (<c>Run.MatchKeysThresholdPercent</c>: the share of the target an
    /// ingestion flow's key match was allowed to mark or delete on that run, in place of its document's), so who loosened a key
    /// match, and to what, is read from the run history beside <c>RequestedBy</c>. Null for every run before, held to its
    /// document's threshold.
    /// </summary>
    public partial class RunMatchKeysThreshold : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MatchKeysThresholdPercent",
                schema: "catalog",
                table: "Run",
                type: "int",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MatchKeysThresholdPercent",
                schema: "catalog",
                table: "Run");
        }
    }
}
