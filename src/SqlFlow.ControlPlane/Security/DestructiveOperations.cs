using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using SqlFlow.ControlPlane.Api;
using SqlFlow.Core.Runs;
using SqlFlow.Yaml;

namespace SqlFlow.ControlPlane.Security;

/// <summary>
/// The rule that an AI client never starts work that destroys or reverses what earlier runs wrote: an operation a kind
/// declares <see cref="FlowKindOperation.Destructive"/>, or an endpoint marked with
/// <see cref="StartsDestructiveOperation{TBuilder}"/>. An AI client is a call an MCP server marked as its own (either
/// surface, <see cref="AssistantScope.IsAiClient"/>) or one made with an assistant run's delegated token. The MCP server
/// sets the marker on every call from how its session was opened, never from a tool's argument, so a model cannot drop
/// it; the person's own credential is unchanged, and the person starts the same work in the GUI or with the
/// <c>sqlflow</c> CLI, which send no marker.
/// <para>A run's operation is checked once it is resolved, so a run naming no operation is checked against the default
/// its kind performs (<see cref="YamlDocumentLoader.PerformedOperation"/>): a flow whose default destroys is refused as
/// one naming it would be. The run trigger checks a single flow's run and every member of a node scope.</para>
/// <para>A schedule's fire is never refused, whoever asks for it (<c>ScheduleFire.EnqueueAsync</c>): what its members
/// run, and with which operation and values, is the schedule's definition, reviewed where the repository is, and a
/// run-now decides only when it runs and which batches. So removing what a schedule removes is an everyday operation,
/// for a person and an AI client alike.</para>
/// </summary>
public static class DestructiveOperations
{
    /// <summary>The problem title a refused call answers with, so clients and tests can tell it apart from another
    /// 403.</summary>
    public const string RefusedTitle = "Not available to an AI client";

    /// <summary>Whether <paramref name="http"/> is refused a destructive operation: it comes from an AI client.</summary>
    public static bool IsRefusedTo(HttpContext http) => AssistantScope.IsAiClient(http);

    /// <summary>The sentence a refusal gives, for what <paramref name="what"/> names (a run of a flow's operation, an
    /// endpoint's action).</summary>
    public static string Explain(string what)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(what);
        return $"{what} destroys or reverses what earlier runs wrote, so an AI assistant or an MCP client does not start it, "
               + "through this call or any other way. Tell the person: they start it themselves, in the GUI or with the "
               + "sqlflow CLI.";
    }

    /// <summary>What a refused run of <paramref name="flowName"/> performing <paramref name="operation"/> is called.</summary>
    public static string RunOf(string flowName, FlowKindOperation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return $"A run of '{flowName}' performing '{operation.Name}' ({operation.Label})";
    }

    /// <summary>The 403 answering an AI client's run of <paramref name="flowName"/> performing
    /// <paramref name="operation"/>.</summary>
    public static ProblemHttpResult Refusal(string flowName, FlowKindOperation operation)
        => TypedResults.Problem(
            detail: Explain(RunOf(flowName, operation)), statusCode: StatusCodes.Status403Forbidden, title: RefusedTitle);

    /// <summary>
    /// The first of <paramref name="runs"/> whose resolved operation is destructive, with that operation, or null when
    /// none is. Each run is a flow, its kind and the operation it was given (null for its kind's default).
    /// </summary>
    public static (string FlowName, FlowKindOperation Operation)? FirstDestructive(
        YamlDocumentLoader documents, IEnumerable<(string FlowName, string? FlowKind, string? Operation)> runs)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(runs);
        foreach (var (flowName, flowKind, operation) in runs)
        {
            if (documents.PerformedOperation(flowKind, operation) is { Destructive: true } performed)
            {
                return (flowName, performed);
            }
        }

        return null;
    }

    /// <summary>
    /// Marks an endpoint that starts a destructive operation whatever its request says (a module's route that removes
    /// what runs wrote to a target, takes a run back or deletes the history kept of it):
    /// <see cref="AssistantDelegationMiddleware"/> refuses an AI client on it before the endpoint runs.
    /// </summary>
    public static TBuilder StartsDestructiveOperation<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(DestructiveEndpoint.Instance);
    }
}

/// <summary>Endpoint metadata marking a route that starts a destructive operation
/// (<see cref="DestructiveOperations.StartsDestructiveOperation{TBuilder}"/>).</summary>
public sealed class DestructiveEndpoint
{
    private DestructiveEndpoint()
    {
    }

    /// <summary>The one instance a marked endpoint carries.</summary>
    public static DestructiveEndpoint Instance { get; } = new();
}
