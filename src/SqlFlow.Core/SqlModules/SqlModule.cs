namespace SqlFlow.Core.SqlModules;

/// <summary>The kind of object a SQL module file defines.</summary>
public enum SqlModuleKind
{
    Procedure,
    Function,
    View,
}

/// <summary>
/// One object a flow keeps on its own SQL target, read from a <c>.sql</c> file in the flow's repository (the
/// document's <c>sqlModules:</c> list): a procedure, a function or a view, parsed from the file and ready to deploy.
/// The run creates it when the database lacks it, replaces it when the database holds another definition, and leaves it
/// alone when the database already holds this one, so the repository is the one place a module is written.
/// </summary>
public sealed record SqlModule
{
    /// <summary>The file as the document names it, relative to the document's folder with <c>/</c> separators.</summary>
    public required string File { get; init; }

    public required SqlModuleKind Kind { get; init; }

    /// <summary>The object's schema, as the file names it (a module file always schema-qualifies its object).</summary>
    public required string Schema { get; init; }

    public required string Name { get; init; }

    /// <summary>The <c>sys.objects</c> type the object has once created: <c>P</c> (procedure), <c>FN</c> (scalar
    /// function), <c>IF</c> (inline table-valued function), <c>TF</c> (multi-statement table-valued function) or
    /// <c>V</c> (view). <c>CREATE OR ALTER</c> cannot turn one into another, so an object of another type under the
    /// same name is refused rather than replaced.</summary>
    public required string ObjectType { get; init; }

    /// <summary>The statement a deploy executes: <c>CREATE OR ALTER</c> followed by <see cref="Body"/>.</summary>
    public required string Definition { get; init; }

    /// <summary>The definition from its object keyword (<c>PROCEDURE</c>, <c>FUNCTION</c> or <c>VIEW</c>) to the end of
    /// its batch, line endings LF. SQL Server keeps the text it is sent but rewrites <c>ALTER</c> and
    /// <c>CREATE OR ALTER</c> to <c>CREATE</c>, so this part is what a run compares with the database's definition.</summary>
    public required string Body { get; init; }

    /// <summary>The <c>QUOTED_IDENTIFIER</c> setting the module is created under (the file's <c>SET</c>, ON by default).
    /// SQL Server stores it with the module, so a run compares it as well.</summary>
    public bool QuotedIdentifier { get; init; } = true;

    /// <summary>The <c>ANSI_NULLS</c> setting the module is created under (the file's <c>SET</c>, ON by default).</summary>
    public bool AnsiNulls { get; init; } = true;

    /// <summary>True for an object SQL Server binds to the tables it names when it is created: a view, an inline
    /// table-valued function, and anything <c>WITH SCHEMABINDING</c> or natively compiled. Such an object cannot be
    /// created before those tables exist, so an ingestion flow deploys it once its target exists; a procedure or a
    /// non-binding function may name a table that does not exist yet and is deployed before the flow's pre-process
    /// hook.</summary>
    public bool BindsAtCreate { get; init; }

    /// <summary>The object's bracketed two-part name, <c>[schema].[name]</c>.</summary>
    public string QualifiedName => $"{Bracket(Schema)}.{Bracket(Name)}";

    /// <summary>The kind as a lower-case word for messages: procedure, function or view.</summary>
    public string KindWord => Kind switch
    {
        SqlModuleKind.Procedure => "procedure",
        SqlModuleKind.Function => "function",
        _ => "view",
    };

    private static string Bracket(string identifier) => "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";
}
