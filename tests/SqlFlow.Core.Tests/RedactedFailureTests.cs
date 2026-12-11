using SqlFlow.Catalog;
using Xunit;

namespace SqlFlow.Tests;

/// <summary>
/// An unexpected failure as a log line carries it: the redacted message chain first, then each exception of the chain by
/// its type and its redacted stack, and nothing a logger would write from the exception object unredacted.
/// </summary>
public sealed class RedactedFailureTests
{
    [Fact]
    public void A_failure_names_its_chain_types_and_stacks_with_every_credential_redacted()
    {
        var failure = Catch(() => Wrap(() => throw new InvalidOperationException(
            "login failed for Server=db;Password=hunter2;Encrypt=True at https://user:s3cret@host/x?sig=abc&token=tok")));

        var described = RedactedFailure.Describe(failure);
        var lines = described.Split('\n');

        Assert.Equal(
            "The catalog read failed -> login failed for Server=db;Password=[redacted];Encrypt=True at https://[redacted]@host/x?sig=[redacted]&token=[redacted]",
            lines[0]);
        Assert.Equal("System.IO.IOException", lines[1]);
        Assert.Contains(lines, line => line == " ---> System.InvalidOperationException");
        Assert.Contains(lines, line => line.TrimStart().StartsWith("at ", StringComparison.Ordinal) && line.Contains(nameof(Wrap), StringComparison.Ordinal));
        Assert.DoesNotContain("hunter2", described, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", described, StringComparison.Ordinal);
        Assert.DoesNotContain("sig=abc", described, StringComparison.Ordinal);
        Assert.DoesNotContain("token=tok", described, StringComparison.Ordinal);
    }

    [Fact]
    public void An_aggregate_lists_each_branch_in_its_order()
    {
        var aggregate = new AggregateException(
            new InvalidOperationException("first Bearer eyJhbGciOiJIUzI1NiJ9.e30.c2ln"),
            new TimeoutException("second"));

        var lines = RedactedFailure.Describe(aggregate).Split('\n');

        Assert.Equal("first Bearer [redacted] -> second", lines[0]);
        Assert.Equal(
            ["System.AggregateException", " ---> System.InvalidOperationException", " ---> System.TimeoutException"],
            lines.Skip(1).ToArray());
    }

    [Fact]
    public void A_failure_that_was_never_thrown_has_no_stack()
        => Assert.Equal("nothing thrown\nSystem.InvalidOperationException", RedactedFailure.Describe(new InvalidOperationException("nothing thrown")));

    [Fact]
    public void No_failure_is_refused()
        => Assert.Throws<ArgumentNullException>(() => RedactedFailure.Describe(null!));

    private static void Wrap(Action inner)
    {
        try
        {
            inner();
        }
        catch (InvalidOperationException ex)
        {
            throw new IOException("The catalog read failed", ex);
        }
    }

    private static Exception Catch(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            return ex;
        }

        throw new InvalidOperationException("the action threw nothing");
    }
}
