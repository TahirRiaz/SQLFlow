namespace SqlFlow.Core.SqlModules;

/// <summary>What a run did with one module.</summary>
public enum SqlModuleOutcome
{
    /// <summary>The database already held the file's definition, under the same settings; nothing was executed.</summary>
    Unchanged,

    /// <summary>The database had no object of that name; the module was created.</summary>
    Created,

    /// <summary>The database held another definition (the file changed, or the object was edited outside the
    /// repository); the file's definition replaced it.</summary>
    Replaced,
}

/// <summary>One module a run deployed, or found already deployed.</summary>
public sealed record SqlModuleDeployment
{
    public required SqlModule Module { get; init; }

    public required SqlModuleOutcome Outcome { get; init; }

    /// <summary>The trace step that holds the definition a replace overwrote.</summary>
    public const string ReplacedStep = "modules.replaced";

    /// <summary>The trace step of the statements a deploy executes.</summary>
    public const string DeployStep = "modules.deploy";

    /// <summary>True when the run should say so as a warning: a replace overwrote a definition the database held, which
    /// is a change to the file or an edit made outside the repository, and the two cannot be told apart.</summary>
    public bool IsWarning => Outcome == SqlModuleOutcome.Replaced;

    /// <summary>The line a run logs for this module.</summary>
    public string Message => Outcome switch
    {
        SqlModuleOutcome.Created => $"created {Module.KindWord} {Module.QualifiedName} from {Module.File}",
        SqlModuleOutcome.Replaced =>
            $"replaced {Module.KindWord} {Module.QualifiedName}: the database held a definition other than {Module.File}'s; " +
            $"the replaced one is in the run's SQL trace (step {ReplacedStep})",
        _ => $"{Module.KindWord} {Module.QualifiedName} already matches {Module.File}",
    };
}
