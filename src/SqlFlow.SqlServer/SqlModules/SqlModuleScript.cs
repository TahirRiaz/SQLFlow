using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlFlow.Core;
using SqlFlow.Core.SqlModules;

namespace SqlFlow.SqlServer.SqlModules;

/// <summary>
/// Reads a SQL module file: one <c>CREATE</c>, <c>ALTER</c> or <c>CREATE OR ALTER</c> of a procedure, function or view,
/// parsed with the T-SQL parser, so a file is accepted however it is laid out (any case, spacing, comments, <c>GO</c>
/// separators, a <c>GO</c> inside a string or a comment) and refused, with its line, when it holds anything a deploy
/// could not run as one module. What SQL Server Management Studio scripts around a module is accepted too:
/// <c>SET ANSI_NULLS</c> and <c>SET QUOTED_IDENTIFIER</c> before it (their values are the module's settings), the
/// object banner comments, and a <c>DROP</c> of the same object before it, which is never executed (a deploy uses
/// <c>CREATE OR ALTER</c>, which keeps the object's permissions). A <c>USE</c> is refused: a module is created in the
/// flow's own target database, whose name differs from one environment to the next.
/// </summary>
public static class SqlModuleScript
{
    private const string Shape =
        "A sqlModules file holds one CREATE, ALTER or CREATE OR ALTER of a procedure, function or view, after at most " +
        "SET ANSI_NULLS, SET QUOTED_IDENTIFIER and a DROP of the same object.";

    /// <summary>Parses the module file <paramref name="text"/>.</summary>
    /// <param name="text">The file's text.</param>
    /// <param name="path">The file as the flow document names it; becomes <see cref="SqlModule.File"/>.</param>
    /// <param name="label">What a refusal names the file as (its full path).</param>
    /// <exception cref="FlowValidationException">The file is empty, does not parse, or is not one module.</exception>
    public static SqlModule Parse(string text, string path, string label)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);

        var normalized = NormalizeLineEndings(text.TrimStart((char)0xFEFF));
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new FlowValidationException($"{label}: the file is empty. {Shape}");
        }

        // The parser reads a double-quoted text as an identifier or as a string by QUOTED_IDENTIFIER; a file that turns
        // it off before its module is parsed again the way SQL Server will read it.
        var script = ParseScript(normalized, quotedIdentifiers: true, label);
        var shape = Read(script, label);
        if (!shape.QuotedIdentifier)
        {
            script = ParseScript(normalized, quotedIdentifiers: false, label);
            shape = Read(script, label);
        }

        return Build(shape, normalized, path, label);
    }

    /// <summary>
    /// The part of a stored module definition (<c>sys.sql_modules.definition</c>) a run compares with
    /// <see cref="SqlModule.Body"/>: the text from the object keyword after the first <c>CREATE</c> or <c>ALTER</c> to
    /// the end, line endings LF, trailing white space trimmed. SQL Server keeps the text a module was sent with but
    /// rewrites its leading <c>ALTER</c> or <c>CREATE OR ALTER</c> to <c>CREATE</c>, and keeps comments sent before
    /// it, which is why the comparison starts at the object keyword. Null when the definition has no such keyword
    /// (it cannot then match).
    /// </summary>
    public static string? BodyOf(string definition, bool quotedIdentifier)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var normalized = NormalizeLineEndings(definition);
        var tokens = new TSql160Parser(quotedIdentifier).GetTokenStream(new StringReader(normalized), out var errors);
        if (errors.Count > 0)
        {
            return null;
        }

        var start = tokens.ToList().FindIndex(t => t.TokenType is TSqlTokenType.Create or TSqlTokenType.Alter);
        if (start < 0)
        {
            return null;
        }

        for (var i = start + 1; i < tokens.Count; i++)
        {
            if (IsObjectKeyword(tokens[i]))
            {
                return normalized[tokens[i].Offset..].TrimEnd();
            }
        }

        return null;
    }

    /// <summary>Line endings as git stores the file (LF), so a node on any system deploys and compares the same text.</summary>
    public static string NormalizeLineEndings(string text)
        => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static TSqlScript ParseScript(string text, bool quotedIdentifiers, string label)
    {
        var parser = new TSql160Parser(initialQuotedIdentifiers: quotedIdentifiers);
        var fragment = parser.Parse(new StringReader(text), out var errors);
        if (errors.Count > 0)
        {
            var detail = string.Join("; ", errors.Take(3).Select(e => $"line {e.Line}, column {e.Column}: {e.Message}"));
            var more = errors.Count > 3 ? $" ({errors.Count - 3} more)" : string.Empty;
            throw new FlowValidationException($"{label}: the file does not parse as T-SQL: {detail}{more}");
        }

        return (TSqlScript)fragment;
    }

    private sealed record ScriptShape(TSqlStatement Module, bool QuotedIdentifier, bool AnsiNulls, IReadOnlyList<DropObjectsStatement> Drops);

    /// <summary>Walks the file's statements: the module, the settings before it, and the drops that may precede it.</summary>
    private static ScriptShape Read(TSqlScript script, string label)
    {
        TSqlStatement? module = null;
        var quoted = true;
        var ansiNulls = true;
        var drops = new List<DropObjectsStatement>();
        foreach (var statement in script.Batches.SelectMany(b => b.Statements))
        {
            switch (statement)
            {
                case PredicateSetStatement set when (set.Options & ~(SetOptions.QuotedIdentifier | SetOptions.AnsiNulls)) == 0:
                    if (module is not null)
                    {
                        throw Refuse(label, statement,
                            "sets a session option after the definition, where it has no effect; put SET ANSI_NULLS and SET QUOTED_IDENTIFIER before it.");
                    }

                    if (set.Options.HasFlag(SetOptions.QuotedIdentifier))
                    {
                        quoted = set.IsOn;
                    }

                    if (set.Options.HasFlag(SetOptions.AnsiNulls))
                    {
                        ansiNulls = set.IsOn;
                    }

                    break;

                case UseStatement use:
                    throw Refuse(label, statement,
                        $"USE [{use.DatabaseName.Value}]: remove it. A module is created in the flow's own target database, " +
                        "whose name differs from one environment to the next.");

                case ProcedureStatementBody or FunctionStatementBody or ViewStatementBody:
                    if (module is not null)
                    {
                        throw Refuse(label, statement,
                            $"defines a second object; a sqlModules file defines exactly one (the first is on line {module.StartLine}).");
                    }

                    module = statement;
                    break;

                default:
                    if (module is null && DropOf(statement) is { } drop)
                    {
                        drops.Add(drop);
                        break;
                    }

                    throw Refuse(label, statement, $"{FirstWord(statement)} is not part of a module definition. {Shape}");
            }
        }

        return module is null
            ? throw new FlowValidationException($"{label}: the file defines no procedure, function or view. {Shape}")
            : new ScriptShape(module, quoted, ansiNulls, drops);
    }

    /// <summary>A <c>DROP PROCEDURE/FUNCTION/VIEW</c>, bare, <c>IF EXISTS</c>, or under an <c>IF</c> with no
    /// <c>ELSE</c> (alone or in a <c>BEGIN ... END</c>), as SQL Server Management Studio scripts one; null otherwise.</summary>
    private static DropObjectsStatement? DropOf(TSqlStatement statement)
        => statement switch
        {
            DropProcedureStatement or DropFunctionStatement or DropViewStatement => (DropObjectsStatement)statement,
            IfStatement { ElseStatement: null, ThenStatement: var then } => then switch
            {
                BeginEndBlockStatement { StatementList.Statements: [var only] } => DropOf(only),
                _ => DropOf(then),
            },
            _ => null,
        };

    private static SqlModule Build(ScriptShape shape, string text, string path, string label)
    {
        var (kind, objectType, name, bindsAtCreate) = Describe(shape.Module, label);
        if (name.SchemaIdentifier is null)
        {
            throw Refuse(label, shape.Module,
                $"names [{name.BaseIdentifier.Value}] without a schema; write [dbo].[{name.BaseIdentifier.Value}] or its own schema. " +
                "An unqualified name lands in the default schema of whoever runs the flow, which differs between environments.");
        }

        var schema = name.SchemaIdentifier.Value;
        var objectName = name.BaseIdentifier.Value;
        foreach (var drop in shape.Drops)
        {
            var dropsTheModule = SameKind(drop, kind) && drop.Objects.All(o =>
                o.ServerIdentifier is null && o.DatabaseIdentifier is null
                && string.Equals(o.SchemaIdentifier?.Value, schema, StringComparison.OrdinalIgnoreCase)
                && string.Equals(o.BaseIdentifier.Value, objectName, StringComparison.OrdinalIgnoreCase));
            if (!dropsTheModule)
            {
                throw Refuse(label, drop,
                    "drops an object other than the one the file defines. A DROP before the definition is accepted only for " +
                    "the same object, and is never run: a deploy replaces the object with CREATE OR ALTER.");
            }
        }

        var tokens = shape.Module.ScriptTokenStream;
        var keyword = -1;
        for (var i = shape.Module.FirstTokenIndex; i <= shape.Module.LastTokenIndex; i++)
        {
            if (IsObjectKeyword(tokens[i]))
            {
                keyword = i;
                break;
            }
        }

        if (keyword < 0)
        {
            throw Refuse(label, shape.Module, $"has no PROCEDURE, FUNCTION or VIEW keyword the parser could place. {Shape}");
        }

        // The module runs to the end of its batch, as SQL Server stores it: comments after its last statement and before
        // the next GO are part of it.
        var end = text.Length;
        for (var i = shape.Module.LastTokenIndex + 1; i < tokens.Count; i++)
        {
            if (tokens[i].TokenType == TSqlTokenType.Go)
            {
                end = tokens[i].Offset;
                break;
            }
        }

        var body = text[tokens[keyword].Offset..end].TrimEnd();
        return new SqlModule
        {
            File = path,
            Kind = kind,
            Schema = schema,
            Name = objectName,
            ObjectType = objectType,
            Definition = "CREATE OR ALTER " + body,
            Body = body,
            QuotedIdentifier = shape.QuotedIdentifier,
            AnsiNulls = shape.AnsiNulls,
            BindsAtCreate = bindsAtCreate,
        };
    }

    /// <summary>The module's kind, its <c>sys.objects</c> type, its name, and whether SQL Server binds it to the tables it
    /// names when it is created. An encrypted module (its definition cannot be read back, so it can never be compared), a
    /// CLR module and a numbered procedure are refused.</summary>
    private static (SqlModuleKind Kind, string ObjectType, SchemaObjectName Name, bool BindsAtCreate) Describe(
        TSqlStatement module, string label)
    {
        switch (module)
        {
            case ProcedureStatementBody procedure:
            {
                var options = procedure.Options.Select(o => o.OptionKind).ToList();
                RefuseUnsupported(label, module, procedure.MethodSpecifier is not null, options.Contains(ProcedureOptionKind.Encryption));
                if (procedure.ProcedureReference.Number is not null)
                {
                    throw Refuse(label, module, "is a numbered procedure (;N), which a deploy cannot compare or replace on its own.");
                }

                var binds = options.Contains(ProcedureOptionKind.SchemaBinding) || options.Contains(ProcedureOptionKind.NativeCompilation);
                return (SqlModuleKind.Procedure, "P", procedure.ProcedureReference.Name, binds);
            }

            case FunctionStatementBody function:
            {
                var options = function.Options.Select(o => o.OptionKind).ToList();
                RefuseUnsupported(label, module, function.MethodSpecifier is not null, options.Contains(FunctionOptionKind.Encryption));
                var schemaBound = options.Contains(FunctionOptionKind.SchemaBinding) || options.Contains(FunctionOptionKind.NativeCompilation);
                return function.ReturnType switch
                {
                    ScalarFunctionReturnType => (SqlModuleKind.Function, "FN", function.Name, schemaBound),
                    SelectFunctionReturnType => (SqlModuleKind.Function, "IF", function.Name, true),
                    TableValuedFunctionReturnType => (SqlModuleKind.Function, "TF", function.Name, schemaBound),
                    _ => throw Refuse(label, module, $"is a function whose return type the deploy does not handle. {Shape}"),
                };
            }

            case ViewStatementBody view:
            {
                var encrypted = view.ViewOptions.Any(o => o.OptionKind == ViewOptionKind.Encryption);
                RefuseUnsupported(label, module, clr: false, encrypted);
                return (SqlModuleKind.View, "V", view.SchemaObjectName, true);
            }

            default:
                throw Refuse(label, module, Shape);
        }
    }

    private static void RefuseUnsupported(string label, TSqlStatement module, bool clr, bool encrypted)
    {
        if (clr)
        {
            throw Refuse(label, module, "is a CLR module (EXTERNAL NAME); a sqlModules file defines a T-SQL module.");
        }

        if (encrypted)
        {
            throw Refuse(label, module,
                "is WITH ENCRYPTION, so its definition cannot be read back to tell whether the database already holds it; remove the option.");
        }
    }

    private static bool SameKind(DropObjectsStatement drop, SqlModuleKind kind)
        => (drop, kind) switch
        {
            (DropProcedureStatement, SqlModuleKind.Procedure) => true,
            (DropFunctionStatement, SqlModuleKind.Function) => true,
            (DropViewStatement, SqlModuleKind.View) => true,
            _ => false,
        };

    private static bool IsObjectKeyword(TSqlParserToken token)
        => token.TokenType is TSqlTokenType.Procedure or TSqlTokenType.Proc or TSqlTokenType.Function or TSqlTokenType.View;

    /// <summary>The statement's first word, upper-cased, to name it in a refusal (INSERT, GRANT, EXEC, ...).</summary>
    private static string FirstWord(TSqlStatement statement)
    {
        var tokens = statement.ScriptTokenStream;
        for (var i = statement.FirstTokenIndex; i <= statement.LastTokenIndex && i < tokens.Count; i++)
        {
            if (tokens[i].TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment)
                && !string.IsNullOrWhiteSpace(tokens[i].Text))
            {
                return tokens[i].Text.ToUpperInvariant();
            }
        }

        return "A statement";
    }

    private static FlowValidationException Refuse(string label, TSqlFragment fragment, string message)
        => new($"{label}: line {fragment.StartLine}: {message}");
}
