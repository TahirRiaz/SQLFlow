using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using SqlFlow.Assistant;
using SqlFlow.Catalog;
using SqlFlow.ControlPlane.Api;
using SqlFlow.ControlPlane.Security;
using Xunit;
using static SqlFlow.ControlPlane.Tests.ChatTesting;

namespace SqlFlow.ControlPlane.Tests;

/// <summary>
/// A diagram the assistant draws reaches the chat through the control plane: a chat run names its conversation to the
/// provider's MCP connector, the MCP server stores what <c>render_diagram</c> drew there with the run's delegated token,
/// and the chat reads it by the id the answer's <c>diagram</c> block names. Only the conversation's owner stores into
/// it and reads from it, a body that is not a drawing is refused, and a diagram goes with its conversation.
/// </summary>
public sealed class ChatDiagramTests
{
    /// <summary>The variable the test's key reference names: this suite's alone, so setting it touches no other test.</summary>
    private const string UnusedKeyVariable = "SQLFLOW_TEST_CHAT_DIAGRAM_UNUSED_KEY";

    private const string Svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 10 10\"><rect width=\"10\" height=\"10\"/></svg>";

    [SkippableFact]
    [Trait("Category", "Integration")]
    public async Task ADiagramDrawnInAConversation_IsStoredByTheRun_ReadByItsOwner_AndGoesWithTheConversation()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);

        var gateway = new ScriptedGateway();
        Environment.SetEnvironmentVariable(UnusedKeyVariable, "not-a-key");
        await using var factory = new ControlPlaneAppFactory()
            .WithCatalog(cs)
            .WithSetting("ControlPlane:Assistant:Enabled", "true")
            .WithSetting("ControlPlane:Assistant:Provider", "Anthropic")
            .WithSetting("ControlPlane:Assistant:Mcp:ServerUrl", "http://127.0.0.1:1/mcp")
            .WithSetting("ControlPlane:Assistant:Anthropic:ApiKey", $"${{env:{UnusedKeyVariable}}}")
            .WithSetting("ControlPlane:Assistant:Anthropic:Model", "claude-test-model")
            .WithServices(services => services.AddSingleton<IAssistantGateway>(gateway));
        using var client = factory.CreateClient();
        var issuer = factory.Services.GetRequiredService<TokenIssuer>();
        // A session acts with its account as the catalog holds it, so the owner and the stranger are accounts there.
        var owner = await factory.AddAccountAsync("chat-diagram-owner", RoleNames.Operator);
        var stranger = await factory.AddAccountAsync("chat-diagram-stranger", RoleNames.Operator);
        var nowUtc = DateTime.UtcNow;
        var session = issuer.Issue("chat-diagram-owner", ["read", "operate"], nowUtc, RoleNames.Operator, owner, nowUtc).Token;
        var strangerSession = issuer.Issue("chat-diagram-stranger", ["read", "operate"], nowUtc, RoleNames.Operator, stranger, nowUtc).Token;
        var run = issuer.IssueAssistantDelegation(Caller("chat-diagram-owner", owner), TimeSpan.FromMinutes(4), nowUtc).Token;
        var strangerRun = issuer.IssueAssistantDelegation(Caller("chat-diagram-stranger", stranger), TimeSpan.FromMinutes(4), nowUtc).Token;
        await using var db = CatalogDatabase.Create(cs);

        try
        {
            gateway.Next(new AssistantEvent.TextDelta("Drawn."), new AssistantEvent.Completed("Drawn."));
            var asked = await AskAsync(client, session, null, "draw how the files reach the warehouse");
            // The run names its conversation, so its MCP address names it and the drawing can be stored there.
            Assert.Equal(asked.ConversationId, Assert.Single(gateway.Requests).ChatConversationId);

            // The MCP server stores the drawing with the run's delegated token.
            var diagrams = $"/api/v1/chat/conversations/{asked.ConversationId}/diagrams";
            using var saved = await SendAsync(client, run, HttpMethod.Post, diagrams,
                new SaveChatDiagramRequest(Svg, "  Where the files go ", "flowchart"));
            Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
            var diagramId = (await saved.Content.ReadFromJsonAsync<ChatDiagramSavedDto>())!.DiagramId;
            Assert.Equal($"/api/v1/chat/diagrams/{diagramId}", saved.Headers.Location?.OriginalString);

            // The owner's chat reads it by the id the answer names; nobody else reads it, or stores into the conversation.
            using var read = await SendAsync(client, session, HttpMethod.Get, $"/api/v1/chat/diagrams/{diagramId}");
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            var diagram = (await read.Content.ReadFromJsonAsync<ChatDiagramDto>())!;
            Assert.Equal((diagramId, asked.ConversationId, "Where the files go", "flowchart", Svg),
                (diagram.DiagramId, diagram.ConversationId, diagram.Title, diagram.Kind, diagram.Svg));
            using var strangerRead = await SendAsync(client, strangerSession, HttpMethod.Get, $"/api/v1/chat/diagrams/{diagramId}");
            Assert.Equal(HttpStatusCode.NotFound, strangerRead.StatusCode);
            using var strangerSave = await SendAsync(client, strangerRun, HttpMethod.Post, diagrams,
                new SaveChatDiagramRequest(Svg, null, "flowchart"));
            Assert.Equal(HttpStatusCode.NotFound, strangerSave.StatusCode);

            // What is not a drawing is refused, with what would be.
            foreach (var bad in new[]
            {
                new SaveChatDiagramRequest("<html><script>alert(1)</script></html>", null, "flowchart"),
                new SaveChatDiagramRequest(Svg, null, " "),
                new SaveChatDiagramRequest(Svg, new string('t', CatalogChatDiagram.MaxTitleLength + 1), "flowchart"),
            })
            {
                using var refused = await SendAsync(client, run, HttpMethod.Post, diagrams, bad);
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            }
            using var tooLarge = await SendAsync(client, run, HttpMethod.Post, diagrams,
                new SaveChatDiagramRequest("<svg>" + new string(' ', CatalogChatDiagram.MaxSvgLength), null, "flowchart"));
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);

            // A diagram goes with its conversation.
            using var deleted = await SendAsync(client, session, HttpMethod.Delete, $"/api/v1/chat/conversations/{asked.ConversationId}");
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            using var gone = await SendAsync(client, session, HttpMethod.Get, $"/api/v1/chat/diagrams/{diagramId}");
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
            Assert.False(await db.ChatDiagrams.AsNoTracking().AnyAsync(d => d.ConversationId == asked.ConversationId));
        }
        finally
        {
            var conversations = db.ChatConversations.Where(c => c.UserId == owner).Select(c => c.Id);
            await db.ChatMessages.Where(m => conversations.Contains(m.ConversationId)).ExecuteDeleteAsync();
            await db.ChatDiagrams.Where(d => conversations.Contains(d.ConversationId)).ExecuteDeleteAsync();
            await db.ChatConversations.Where(c => c.UserId == owner).ExecuteDeleteAsync();
        }
    }

    [SkippableFact]
    [Trait("Category", "Integration")]
    public async Task DeletingEveryConversation_TakesTheirDiagrams()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);
        await using var factory = new ControlPlaneAppFactory().WithCatalog(cs);
        using var client = factory.CreateClient();
        var owner = await factory.AddAccountAsync("chat-diagram-purge", RoleNames.Operator);
        var nowUtc = DateTime.UtcNow;
        var session = factory.Services.GetRequiredService<TokenIssuer>()
            .Issue("chat-diagram-purge", ["read", "operate"], nowUtc, RoleNames.Operator, owner, nowUtc).Token;
        await using var db = CatalogDatabase.Create(cs);
        var conversation = new CatalogChatConversation
        {
            Id = Guid.NewGuid(), UserId = owner, Title = "drawn", CreatedUtc = nowUtc, UpdatedUtc = nowUtc,
        };

        try
        {
            db.ChatConversations.Add(conversation);
            db.ChatDiagrams.Add(new CatalogChatDiagram
            {
                DiagramId = Guid.NewGuid(), ConversationId = conversation.Id, Kind = "flowchart", Svg = Svg, CreatedUtc = nowUtc,
            });
            await db.SaveChangesAsync();

            using var purged = await SendAsync(client, session, HttpMethod.Delete, "/api/v1/chat/conversations");

            Assert.Equal(HttpStatusCode.OK, purged.StatusCode);
            Assert.False(await db.ChatDiagrams.AsNoTracking().AnyAsync(d => d.ConversationId == conversation.Id));
        }
        finally
        {
            await db.ChatDiagrams.Where(d => d.ConversationId == conversation.Id).ExecuteDeleteAsync();
            await db.ChatConversations.Where(c => c.Id == conversation.Id).ExecuteDeleteAsync();
        }
    }

    private static ClaimsPrincipal Caller(string subject, Guid userId)
        => new(new ClaimsIdentity(
        [
            new Claim(JwtRegisteredClaimNames.Sub, subject),
            new Claim("uid", userId.ToString("D")),
            new Claim("role", "Operator"),
            new Claim("scope", "read operate"),
        ], "test"));

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, string token, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        return await client.SendAsync(request);
    }
}
