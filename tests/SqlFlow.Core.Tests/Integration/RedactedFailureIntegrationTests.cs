using Microsoft.Data.SqlClient;
using SqlFlow.Catalog;
using Xunit;

namespace SqlFlow.Tests.Integration;

/// <summary>
/// A SQL Server error as a log line carries it: its error number, state and client connection id beside its redacted
/// message, so the line ties to the server's own log without quoting the connection that raised it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RedactedFailureIntegrationTests
{
    [SkippableFact]
    public async Task A_sql_error_names_its_number_state_and_client_connection()
    {
        var cs = IntegrationDb.Require();
        SqlException? failure = null;
        await using (var connection = new SqlConnection(cs))
        {
            await connection.OpenAsync();
            await using var command = new SqlCommand("SELECT 1 / 0;", connection);
            try
            {
                await command.ExecuteScalarAsync();
            }
            catch (SqlException ex)
            {
                failure = ex;
            }
        }

        Assert.NotNull(failure);
        var lines = RedactedFailure.Describe(new InvalidOperationException("The catalog query failed", failure)).Split('\n');

        Assert.StartsWith("The catalog query failed -> Divide by zero error encountered.", lines[0], StringComparison.Ordinal);
        var sql = Assert.Single(lines, line => line.StartsWith(" ---> Microsoft.Data.SqlClient.SqlException", StringComparison.Ordinal));
        Assert.Equal(
            $" ---> Microsoft.Data.SqlClient.SqlException (SQL error 8134, state {failure.State}, client connection id {failure.ClientConnectionId})",
            sql);
        Assert.NotEqual(Guid.Empty, failure.ClientConnectionId);
    }
}
