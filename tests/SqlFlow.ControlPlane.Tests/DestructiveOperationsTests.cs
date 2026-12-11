using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using SqlFlow.ControlPlane.Api;
using SqlFlow.ControlPlane.Security;
using SqlFlow.Core;
using SqlFlow.Core.Runs;
using SqlFlow.Yaml;
using Xunit;

namespace SqlFlow.ControlPlane.Tests;

/// <summary>
/// The rule that an AI client starts no destructive operation, without a host: which run a kind's operations and default
/// make destructive, and the fence refusing an AI client (either marker, or an assistant run's token) on an endpoint
/// marked as starting one while a person, and an AI client on any other endpoint, pass. The trigger and the node scope,
/// and a schedule's run-now, which is never refused, are exercised through the host in
/// <c>DestructiveOperationApiTests</c>.
/// </summary>
public sealed class DestructiveOperationsTests
{
    private static readonly YamlDocumentLoader Documents = YamlDocumentLoader.CreateDefault([new WipeKind(), new SendKind()]);

    [Theory]
    [InlineData("wipe", null, "purge")]
    [InlineData("wipe", "purge", "purge")]
    [InlineData("wipe", " purge ", "purge")]
    [InlineData("wipe", "check", "check")]
    [InlineData("send", null, "send")]
    public void PerformedOperation_IsTheOneNamed_OrTheKindsDefault(string kind, string? operation, string expected)
        => Assert.Equal(expected, Documents.PerformedOperation(kind, operation)?.Name);

    [Theory]
    [InlineData("ing", null)]
    [InlineData("wipe", "unknown")]
    [InlineData(null, null)]
    public void PerformedOperation_IsNone_ForABuiltInKind_OrAnOperationTheKindDoesNotDeclare(string? kind, string? operation)
        => Assert.Null(Documents.PerformedOperation(kind, operation));

    [Fact]
    public void FirstDestructive_ResolvesEachRunsDefault_AndNamesTheFirstThatDestroys()
    {
        Assert.Null(DestructiveOperations.FirstDestructive(Documents, [("orders", "ing", null), ("w", "wipe", "check"), ("s", "send", null)]));

        // A run naming no operation performs its kind's default, which for a wipe flow is the purge.
        var refused = DestructiveOperations.FirstDestructive(Documents, [("orders", "ing", null), ("w", "wipe", null), ("x", "wipe", "purge")]);
        Assert.NotNull(refused);
        Assert.Equal("w", refused.Value.FlowName);
        Assert.Equal("purge", refused.Value.Operation.Name);
        Assert.True(refused.Value.Operation.Destructive);
    }

    [Fact]
    public void TheRefusal_NamesTheRunAndSaysWhereAPersonStartsIt()
    {
        var operation = Documents.PerformedOperation("wipe", null)!;
        var refusal = DestructiveOperations.Refusal("w", operation);

        Assert.Equal(StatusCodes.Status403Forbidden, refusal.StatusCode);
        Assert.Equal(DestructiveOperations.RefusedTitle, refusal.ProblemDetails.Title);
        Assert.Contains("A run of 'w' performing 'purge' (Purge)", refusal.ProblemDetails.Detail, StringComparison.Ordinal);
        Assert.Contains("in the GUI or with the sqlflow CLI", refusal.ProblemDetails.Detail, StringComparison.Ordinal);
        Assert.Equal(DestructiveOperations.Explain(DestructiveOperations.RunOf("w", operation)), refusal.ProblemDetails.Detail);
    }

    [Theory]
    [InlineData(AssistantScope.McpValue, false)]
    [InlineData(AssistantScope.AssistantValue, false)]
    [InlineData(null, true)]
    public async Task AMarkedEndpoint_RefusesAnAiClient_BeforeItRuns(string? marker, bool delegated)
    {
        var (context, reached) = await InvokeAsync(destructive: true, marker, delegated);

        Assert.False(reached);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        var problem = await ProblemOf(context);
        Assert.Equal(DestructiveOperations.RefusedTitle, problem.GetProperty("title").GetString());
        Assert.Contains("POST /api/v1/things/remove destroys or reverses", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMarkedEndpoint_AdmitsAPersonsOwnCall()
    {
        var (context, reached) = await InvokeAsync(destructive: true, marker: null, delegated: false);

        Assert.True(reached);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Fact]
    public async Task AnEndpointNotMarked_AdmitsAnMcpServersCall_WhichKeepsWhatItsTokenAllows()
    {
        var (context, reached) = await InvokeAsync(destructive: false, AssistantScope.McpValue, delegated: false);

        Assert.True(reached);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    private static async Task<(HttpContext Context, bool Reached)> InvokeAsync(bool destructive, string? marker, bool delegated)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/api/v1/things/remove";
        context.Response.Body = new MemoryStream();
        if (marker is not null)
        {
            context.Request.Headers[AssistantScope.HeaderName] = marker;
        }

        if (delegated)
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(AssistantDelegation.ClaimType, AssistantDelegation.ClaimValue)], "Bearer"));
        }

        // Opened to assistant runs whatever the method, so only the destructive mark can refuse it.
        var metadata = destructive
            ? new EndpointMetadataCollection(AssistantAccess.AnyMethod, DestructiveEndpoint.Instance)
            : new EndpointMetadataCollection(AssistantAccess.AnyMethod);
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, metadata, "things"));

        var reached = false;
        var middleware = new AssistantDelegationMiddleware(_ =>
        {
            reached = true;
            return Task.CompletedTask;
        });
        await middleware.InvokeAsync(context);
        return (context, reached);
    }

    private static async Task<JsonElement> ProblemOf(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        return document.RootElement.Clone();
    }

    /// <summary>A test-only kind whose default operation destroys what earlier runs wrote.</summary>
    private sealed class WipeKind : IFlowDocumentKind
    {
        public string FlowType => "wipe";

        public string Description => "a test-only flow whose default purges";

        public IReadOnlyList<FlowKindOperation> Operations { get; } =
        [
            new("purge", "Purge", "Removes what the flow wrote to its target.", WritesTarget: true, Destructive: true),
            new("check", "Check", "Reads what the flow wrote to its target.", WritesTarget: false),
        ];

        public RegisteredFlowDocument Parse(string yaml, string source)
            => throw new FlowValidationException($"{source}: the wipe kind parses no documents in these tests.");

        public void ValidateParameters(RunParameters parameters) => ArgumentNullException.ThrowIfNull(parameters);
    }

    /// <summary>A test-only kind whose only operation writes and destroys nothing.</summary>
    private sealed class SendKind : IFlowDocumentKind
    {
        public string FlowType => "send";

        public string Description => "a test-only flow that sends";

        public IReadOnlyList<FlowKindOperation> Operations { get; } =
            [new("send", "Send", "Sends the flow's records.", WritesTarget: true)];

        public RegisteredFlowDocument Parse(string yaml, string source)
            => throw new FlowValidationException($"{source}: the send kind parses no documents in these tests.");

        public void ValidateParameters(RunParameters parameters) => ArgumentNullException.ThrowIfNull(parameters);
    }
}
