using SqlFlow.Cli.Remote;
using Xunit;

namespace SqlFlow.Tests;

/// <summary>
/// The key match line of <c>sqlflow runs show</c> (sqlflow/docs/reference/flow/ing-match-keys-threshold.md): what the run's key
/// match found gone of the rows it weighed and what it did with them, or that it held them, why, and where they are approved.
/// </summary>
public sealed class CliRunKeyMatchTests
{
    [Fact]
    public void A_key_match_that_acted_says_what_it_found_and_marked()
    {
        var line = RemoteVerbs.KeyMatchLine(
            """{"action":"tag","thresholdPercent":20,"flowThresholdPercent":20,"sourceKeys":22,"totalRows":24,"candidateRows":2,"affectedRows":2,"resurrectedRows":0}""");
        Assert.Equal("2 of 24 row(s) (8.3%) gone from the source, 2 marked deleted", line);

        var deleted = RemoteVerbs.KeyMatchLine(
            """{"action":"delete","thresholdPercent":20,"flowThresholdPercent":20,"sourceKeys":9,"totalRows":10,"candidateRows":1,"affectedRows":1,"resurrectedRows":0}""");
        Assert.Equal("1 of 10 row(s) (10%) gone from the source, 1 deleted", deleted);
    }

    [Fact]
    public void A_key_match_that_held_says_why_and_where_it_is_approved()
    {
        var byShare = RemoteVerbs.KeyMatchLine(
            """{"action":"tag","thresholdPercent":20,"flowThresholdPercent":20,"sourceKeys":29,"totalRows":277,"candidateRows":248,"affectedRows":0,"resurrectedRows":0,"withheld":"threshold"}""");
        Assert.Equal("248 of 277 row(s) (89.5%) gone from the source, held for approval, above its 20% threshold: approve them on the run's page (Approve)", byShare);

        var byRows = RemoteVerbs.KeyMatchLine(
            """{"action":"tag","thresholdPercent":100,"flowThresholdPercent":20,"thresholdFromRun":true,"thresholdRows":248,"sourceKeys":20,"totalRows":277,"candidateRows":257,"affectedRows":0,"resurrectedRows":0,"withheld":"threshold"}""");
        Assert.Contains("above the 248 row(s) the run allowed", byRows, StringComparison.Ordinal);

        var empty = RemoteVerbs.KeyMatchLine(
            """{"action":"tag","thresholdPercent":100,"flowThresholdPercent":20,"thresholdFromRun":true,"sourceKeys":0,"totalRows":3,"candidateRows":3,"affectedRows":0,"resurrectedRows":0,"withheld":"empty-source"}""");
        Assert.Equal("the source's key read landed no key, so it marked nothing (withheld: empty-source)", empty);
    }

    [Fact]
    public void A_run_without_a_key_match_says_nothing_and_one_that_does_not_read_says_so()
    {
        Assert.Null(RemoteVerbs.KeyMatchLine(null));
        Assert.Null(RemoteVerbs.KeyMatchLine(""));
        Assert.StartsWith("The run's key match outcome is not one this engine reads", RemoteVerbs.KeyMatchLine("""{"action":"tag"}"""), StringComparison.Ordinal);
    }
}
