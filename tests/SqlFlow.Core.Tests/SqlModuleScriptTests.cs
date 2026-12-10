using SqlFlow.Core;
using SqlFlow.Core.SqlModules;
using SqlFlow.SqlServer.SqlModules;
using Xunit;

namespace SqlFlow.Tests;

/// <summary>
/// A SQL module file (a flow's <c>sqlModules:</c> entry) is read with the T-SQL parser: one procedure, function or view
/// in any layout, with what SQL Server Management Studio scripts around it, and nothing a deploy could not run as one
/// module. The body it yields is what a run compares with the database's definition, so the rewrite SQL Server applies
/// to a stored definition must not make an unchanged module look changed.
/// </summary>
public sealed class SqlModuleScriptTests
{
    private const string Label = "C:/repo/flows/sql/dbo.usp_Load.sql";

    private static SqlModule Parse(string text) => SqlModuleScript.Parse(text, "sql/dbo.usp_Load.sql", Label);

    private static string Refusal(string text) => Assert.Throws<FlowValidationException>(() => Parse(text)).Message;

    [Fact]
    public void The_script_ssms_writes_for_a_procedure_is_read_as_its_procedure()
    {
        var module = Parse("""
            /****** Object:  StoredProcedure [dbo].[usp_Load]    Script Date: 12/10/2026 ******/
            SET ANSI_NULLS ON
            GO
            SET QUOTED_IDENTIFIER ON
            GO
            -- Loads the day.
            CREATE PROCEDURE [dbo].[usp_Load]
            AS
            BEGIN
                SELECT 'GO' AS Word; -- GO
            END
            GO
            """);

        Assert.Equal(SqlModuleKind.Procedure, module.Kind);
        Assert.Equal("P", module.ObjectType);
        Assert.Equal("dbo", module.Schema);
        Assert.Equal("usp_Load", module.Name);
        Assert.Equal("[dbo].[usp_Load]", module.QualifiedName);
        Assert.Equal("sql/dbo.usp_Load.sql", module.File);
        Assert.True(module.QuotedIdentifier);
        Assert.True(module.AnsiNulls);
        Assert.False(module.BindsAtCreate);
        Assert.Equal("PROCEDURE [dbo].[usp_Load]\nAS\nBEGIN\n    SELECT 'GO' AS Word; -- GO\nEND", module.Body);
        Assert.Equal("CREATE OR ALTER " + module.Body, module.Definition);
    }

    [Theory]
    [InlineData("create   proc dbo.usp_Load as select 1", "proc dbo.usp_Load as select 1")]
    [InlineData("ALTER PROCEDURE dbo.usp_Load AS SELECT 1", "PROCEDURE dbo.usp_Load AS SELECT 1")]
    [InlineData("CREATE OR ALTER PROCEDURE dbo.usp_Load AS SELECT 1", "PROCEDURE dbo.usp_Load AS SELECT 1")]
    public void Every_create_form_deploys_as_create_or_alter(string text, string body)
    {
        var module = Parse(text);

        Assert.Equal(body, module.Body);
        Assert.Equal("CREATE OR ALTER " + body, module.Definition);
    }

    [Fact]
    public void A_file_with_windows_line_endings_deploys_the_same_text_as_one_without()
    {
        var crlf = Parse(string.Join("\r\n", "CREATE PROCEDURE dbo.usp_Load", "AS", "    SELECT 1;", "GO", ""));
        var lf = Parse(string.Join("\n", "CREATE PROCEDURE dbo.usp_Load", "AS", "    SELECT 1;", "GO", ""));

        Assert.Equal(lf.Body, crlf.Body);
        Assert.DoesNotContain('\r', crlf.Definition);
    }

    [Fact]
    public void Comments_after_the_module_in_its_batch_are_part_of_it_and_nothing_after_go_is()
    {
        var module = Parse("CREATE VIEW dbo.v_Load AS SELECT 1 AS a -- the last word\nGO\n-- after the batch\n");

        Assert.Equal("VIEW dbo.v_Load AS SELECT 1 AS a -- the last word", module.Body);
    }

    [Fact]
    public void Quoted_identifier_off_is_the_modules_setting_and_reads_double_quotes_as_strings()
    {
        var module = Parse("SET QUOTED_IDENTIFIER OFF\nGO\nSET ANSI_NULLS OFF\nGO\nCREATE PROCEDURE dbo.usp_Load AS SELECT \"it's\" AS a\n");

        Assert.False(module.QuotedIdentifier);
        Assert.False(module.AnsiNulls);
    }

    [Theory]
    [InlineData("CREATE FUNCTION dbo.fn_Load() RETURNS int AS BEGIN RETURN 1 END", "FN", false)]
    [InlineData("CREATE FUNCTION dbo.fn_Load() RETURNS int WITH SCHEMABINDING AS BEGIN RETURN 1 END", "FN", true)]
    [InlineData("CREATE FUNCTION dbo.fn_Load() RETURNS TABLE AS RETURN SELECT 1 AS a", "IF", true)]
    [InlineData("CREATE FUNCTION dbo.fn_Load() RETURNS @t TABLE (a int) AS BEGIN RETURN END", "TF", false)]
    public void A_function_is_typed_by_its_return_and_binds_when_inline_or_schema_bound(string text, string type, bool binds)
    {
        var module = Parse(text);

        Assert.Equal(SqlModuleKind.Function, module.Kind);
        Assert.Equal(type, module.ObjectType);
        Assert.Equal(binds, module.BindsAtCreate);
    }

    [Fact]
    public void A_view_binds_when_created()
    {
        var module = Parse("CREATE VIEW raw.v_Load AS SELECT 1 AS a");

        Assert.Equal(SqlModuleKind.View, module.Kind);
        Assert.Equal("V", module.ObjectType);
        Assert.True(module.BindsAtCreate);
    }

    [Fact]
    public void A_drop_of_the_same_object_before_it_is_accepted_and_never_part_of_the_definition()
    {
        var module = Parse("""
            IF EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[usp_Load]') AND type in (N'P', N'PC'))
            DROP PROCEDURE [dbo].[usp_Load]
            GO
            DROP PROCEDURE IF EXISTS dbo.usp_Load
            GO
            CREATE PROCEDURE dbo.usp_Load AS SELECT 1
            """);

        Assert.Equal("PROCEDURE dbo.usp_Load AS SELECT 1", module.Body);
    }

    [Fact]
    public void A_use_is_refused_because_the_database_differs_between_environments()
        => Assert.Contains("line 1: USE [DW_Test]: remove it", Refusal("USE [DW_Test]\nGO\nCREATE PROCEDURE dbo.usp_Load AS SELECT 1"), StringComparison.Ordinal);

    [Fact]
    public void A_second_object_is_refused()
        => Assert.Contains("line 3: defines a second object", Refusal("CREATE PROCEDURE dbo.a AS SELECT 1\nGO\nCREATE VIEW dbo.v AS SELECT 1 AS a"), StringComparison.Ordinal);

    [Theory]
    [InlineData("CREATE PROCEDURE dbo.usp_Load AS SELECT 1\nGO\nGRANT EXECUTE ON dbo.usp_Load TO public", "GRANT is not part of a module definition")]
    [InlineData("INSERT INTO dbo.t VALUES (1)\nGO\nCREATE PROCEDURE dbo.usp_Load AS SELECT 1", "INSERT is not part of a module definition")]
    [InlineData("CREATE PROCEDURE dbo.usp_Load AS SELECT 1\nGO\nSET ANSI_NULLS ON", "sets a session option after the definition")]
    [InlineData("DROP PROCEDURE dbo.other\nGO\nCREATE PROCEDURE dbo.usp_Load AS SELECT 1", "drops an object other than the one the file defines")]
    [InlineData("DROP VIEW dbo.usp_Load\nGO\nCREATE PROCEDURE dbo.usp_Load AS SELECT 1", "drops an object other than the one the file defines")]
    [InlineData("CREATE PROCEDURE usp_Load AS SELECT 1", "without a schema")]
    [InlineData("CREATE PROCEDURE DW.dbo.usp_Load AS SELECT 1", "does not parse as T-SQL: line 1")]
    [InlineData("CREATE VIEW DW.dbo.v_Load AS SELECT 1 AS a", "does not parse as T-SQL: line 1")]
    [InlineData("CREATE PROCEDURE dbo.usp_Load WITH ENCRYPTION AS SELECT 1", "WITH ENCRYPTION")]
    [InlineData("CREATE VIEW dbo.v_Load WITH ENCRYPTION AS SELECT 1 AS a", "WITH ENCRYPTION")]
    [InlineData("CREATE PROCEDURE dbo.usp_Load;2 AS SELECT 1", "numbered procedure")]
    [InlineData("-- nothing but a comment\nGO\n", "defines no procedure, function or view")]
    [InlineData("   \n\n", "the file is empty")]
    [InlineData("CREATE PROCEDURE dbo.usp_Load AS SELEC 1 FROM", "does not parse as T-SQL: line 1")]
    public void What_is_not_one_module_is_refused_with_the_file_and_the_reason(string text, string reason)
    {
        var message = Refusal(text);

        Assert.StartsWith(Label + ": ", message, StringComparison.Ordinal);
        Assert.Contains(reason, message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_definition_sql_server_stores_after_a_create_or_alter_compares_equal_to_the_file()
    {
        var module = Parse("CREATE OR ALTER PROCEDURE dbo.usp_Load\r\nAS\r\n    SELECT 1;\r\n");

        // What sys.sql_modules holds after CREATE OR ALTER: the keyword rewritten, the rest as sent.
        Assert.Equal(module.Body, SqlModuleScript.BodyOf("CREATE   PROCEDURE dbo.usp_Load\nAS\n    SELECT 1;\n", quotedIdentifier: true));
        // A definition created by hand, with leading comments and Windows line endings, holding the same text.
        Assert.Equal(module.Body, SqlModuleScript.BodyOf("-- made by hand\r\nCREATE PROCEDURE dbo.usp_Load\r\nAS\r\n    SELECT 1;\r\n\r\n", quotedIdentifier: true));
        Assert.NotEqual(module.Body, SqlModuleScript.BodyOf("CREATE PROCEDURE dbo.usp_Load\nAS\n    SELECT 2;\n", quotedIdentifier: true));
    }

    [Fact]
    public void A_stored_text_with_no_module_keyword_has_no_body_to_match()
        => Assert.Null(SqlModuleScript.BodyOf("-- nothing here", quotedIdentifier: true));
}
