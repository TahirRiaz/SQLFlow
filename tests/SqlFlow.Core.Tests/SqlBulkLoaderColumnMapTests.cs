using SqlFlow.SqlServer;
using Xunit;

namespace SqlFlow.Tests;

/// <summary>
/// The target column each source column of a file load is written to. The schema step compares names ignoring case,
/// and SqlBulkCopy matches a destination name case-sensitively, so the load names each column as the table spells it.
/// </summary>
public sealed class SqlBulkLoaderColumnMapTests
{
    private const string Target = "[dbo].[T]";

    [Fact]
    public void A_source_column_loads_into_the_target_column_of_the_same_name_in_whatever_order_the_table_holds_them()
    {
        var destinations = SqlBulkLoader.MapColumns(["b", "a"], ["a", "b", "FileName_DW"], Target);

        Assert.Equal(["b", "a"], destinations);
    }

    [Fact]
    public void A_source_column_loads_into_the_one_target_column_whose_name_differs_from_it_only_in_case()
    {
        var destinations = SqlBulkLoader.MapColumns(["OrderId", "NewValue2"], ["OrderId", "Newvalue2"], Target);

        Assert.Equal(["OrderId", "Newvalue2"], destinations);
    }

    [Fact]
    public void A_target_column_spelled_exactly_as_the_source_wins_over_one_that_differs_only_in_case()
    {
        var destinations = SqlBulkLoader.MapColumns(["value"], ["Value", "value"], Target);

        Assert.Equal(["value"], destinations);
    }

    [Fact]
    public void A_source_column_the_target_lacks_stops_the_load_naming_the_column_and_the_target()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => SqlBulkLoader.MapColumns(["OrderId", "Country"], ["OrderId"], Target));

        Assert.Equal("Source column 'Country' has no column in target [dbo].[T] to load into.", ex.Message);
    }

    [Fact]
    public void A_source_column_matching_several_target_columns_only_by_case_stops_the_load_naming_each()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => SqlBulkLoader.MapColumns(["value"], ["Value", "VALUE"], Target));

        Assert.Equal(
            "Source column 'value' matches 2 columns of target [dbo].[T] that differ only in case ('Value', 'VALUE') and none exactly, so the load cannot tell which one it fills.",
            ex.Message);
    }

    [Fact]
    public void Two_source_columns_that_would_load_into_one_target_column_stop_the_load()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => SqlBulkLoader.MapColumns(["newValue", "NewValue"], ["newValue"], Target));

        Assert.Equal(
            "Source columns 'newValue' and 'NewValue' both load into column 'newValue' of target [dbo].[T]: a source's column names must differ by more than case.",
            ex.Message);
    }

    [Fact]
    public void A_target_that_shows_no_columns_stops_the_load_before_it_starts()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => SqlBulkLoader.MapColumns(["OrderId"], [], Target));

        Assert.Equal(
            "Target [dbo].[T] shows no columns to load into: the table does not exist, or the load's login cannot see its definition.",
            ex.Message);
    }
}
