using System.Globalization;
using SqlFlow.Core.Model;
using Xunit;

namespace SqlFlow.Tests.Integration;

/// <summary>
/// Two files loaded into one date and time column, one writing its times with an offset and one without, against the real
/// sink: no time is moved by the time zone of the machine that runs the load. A time with no offset goes into a
/// <c>datetimeoffset</c> column at <c>+00:00</c>, and a time at another offset never goes into a column that keeps none.
/// On a machine in UTC the old conversion gave the same instants, so these say the most where the zone is another one.
/// </summary>
[Trait("Category", "Integration")]
public sealed class OffsetLoadIntegrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sqlflow_offset_" + Guid.NewGuid().ToString("N"));

    public OffsetLoadIntegrationTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task<FlowResult> LoadAsync(string cs, string table, string type, int id, string at)
    {
        var path = Path.Combine(_dir, id.ToString(CultureInfo.InvariantCulture) + ".csv");
        await File.WriteAllTextAsync(path, $"Id,At\n{id},{at}\n");
        return await IntegrationDb.RealRunner().RunAsync(new FlowDefinition
        {
            Name = table,
            Source = new SourceSpec { Type = type, Location = path, Options = new Dictionary<string, string?>() },
            Target = new TargetSpec { Connection = cs, Schema = IntegrationDb.Schema, Table = table },
            Schema = new SchemaPolicy { Evolve = SchemaEvolution.Widen },
        });
    }

    private static Task<string?> AtAsync(string cs, string table, int id)
        => IntegrationDb.ScalarAsync<string?>(cs, $"SELECT CONVERT(varchar(40), [At], 126) FROM [dbo].[{table}] WHERE [Id] = {id}");

    [SkippableTheory]
    [InlineData("datetimeoffset(7)", "2026-06-01T12:00:00+05:00", "2026-06-01T12:00:00+05:00")]
    [InlineData("datetimeoffset(7)", "2026-06-01T12:00:00", "2026-06-01T12:00:00+00:00")]
    [InlineData("datetimeoffset(7)", "2026-06-01T12:00:00Z", "2026-06-01T12:00:00+00:00")]
    [InlineData("datetime2(7)", "2026-06-01T12:00:00", "2026-06-01T12:00:00")]
    [InlineData("datetime2(7)", "2026-06-01T12:00:00Z", "2026-06-01T12:00:00")]
    [InlineData("datetime", "2026-06-01T12:00:00+00:00", "2026-06-01T12:00:00")]
    [InlineData("date", "2026-06-01T23:30:00Z", "2026-06-01")]
    public async Task A_time_in_a_file_reaches_its_column_as_written(string columnType, string written, string stored)
    {
        var cs = IntegrationDb.Require();
        var table = "IT_Offset_" + Guid.NewGuid().ToString("N")[..8];
        await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{table}] ([Id] varchar(255) NULL, [At] {columnType} NULL);");
        try
        {
            var result = await LoadAsync(cs, table, "csv", 1, written);
            Assert.True(result.Status == FlowStatus.Success, result.Error);
            Assert.Equal(stored, await AtAsync(cs, table, 1));
        }
        finally
        {
            await IntegrationDb.DropTableAsync(cs, table);
        }
    }

    [SkippableFact]
    public async Task A_time_at_another_offset_stops_the_load_into_a_column_that_keeps_none()
    {
        var cs = IntegrationDb.Require();
        var table = "IT_Offset_" + Guid.NewGuid().ToString("N")[..8];
        await IntegrationDb.ExecuteAsync(cs, $"CREATE TABLE [dbo].[{table}] ([Id] varchar(255) NULL, [At] datetime2(7) NULL);");
        try
        {
            var plain = await LoadAsync(cs, table, "csv", 1, "2026-06-01T12:00:00");
            Assert.True(plain.Status == FlowStatus.Success, plain.Error);

            var offset = await LoadAsync(cs, table, "csv", 2, "2026-06-01T12:00:00+05:00");
            Assert.Equal(FlowStatus.Failed, offset.Status);
            Assert.Contains("holds '2026-06-01T12:00:00+05:00' for column [At], which is datetime2 and keeps no offset", offset.Error, StringComparison.Ordinal);
            Assert.Equal(1, await IntegrationDb.RowCountAsync(cs, table));
        }
        finally
        {
            await IntegrationDb.DropTableAsync(cs, table);
        }
    }

    // A typed reader creates the column from its first file: datetimeoffset from times with an offset, datetime2 without.
    [SkippableTheory]
    [InlineData("2026-06-01T12:00:00+05:00", "2026-06-01T12:00:00", "datetimeoffset", "2026-06-01T07:00:00+00:00", "2026-06-01T12:00:00+00:00")]
    [InlineData("2026-06-01T12:00:00", "2026-06-01T12:00:00+05:00", "datetime2", "2026-06-01T12:00:00", "2026-06-01T07:00:00")]
    public async Task A_typed_reader_keeps_the_instant_whichever_file_came_first(string first, string second, string type, string firstStored, string secondStored)
    {
        var cs = IntegrationDb.Require();
        var table = "IT_Offset_" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var one = await LoadAsync(cs, table, "duckdb", 1, first);
            Assert.True(one.Status == FlowStatus.Success, one.Error);
            var two = await LoadAsync(cs, table, "duckdb", 2, second);
            Assert.True(two.Status == FlowStatus.Success, two.Error);

            Assert.Equal(type, await IntegrationDb.ColumnTypeAsync(cs, table, "At"));
            Assert.Equal(firstStored, await AtAsync(cs, table, 1));
            Assert.Equal(secondStored, await AtAsync(cs, table, 2));
        }
        finally
        {
            await IntegrationDb.ExecuteAsync(cs, $"DROP VIEW IF EXISTS [dbo].[v_{table}];");
            await IntegrationDb.DropTableAsync(cs, table);
        }
    }
}
