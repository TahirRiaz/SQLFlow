using SqlFlow.ControlPlane.Configuration;
using Xunit;

namespace SqlFlow.ControlPlane.Tests;

/// <summary>The longest a personal access token may live is a year unless a deployment says otherwise, and a setting
/// outside 0 (no limit) to a decade stops the control plane at startup, naming the value.</summary>
public sealed class AuthOptionsTests
{
    [Fact]
    public void A_token_lives_at_most_a_year_by_default()
        => Assert.Equal(365, new AuthOptions().MaxTokenDays);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(365)]
    [InlineData(3650)]
    public void A_limit_from_none_to_a_decade_is_accepted(int days)
        => new AuthOptions { MaxTokenDays = days }.Validate();

    [Theory]
    [InlineData(-1)]
    [InlineData(3651)]
    public void A_limit_outside_none_to_a_decade_stops_the_start(int days)
    {
        var error = Assert.Throws<InvalidOperationException>(new AuthOptions { MaxTokenDays = days }.Validate);
        Assert.Contains("ControlPlane:Auth:MaxTokenDays", error.Message, StringComparison.Ordinal);
        Assert.Contains(days.ToString(System.Globalization.CultureInfo.InvariantCulture), error.Message, StringComparison.Ordinal);
    }
}
