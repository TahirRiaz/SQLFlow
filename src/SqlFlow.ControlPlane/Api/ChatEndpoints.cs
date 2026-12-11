using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SqlFlow.Assistant;
using SqlFlow.Catalog;
using SqlFlow.ControlPlane.Configuration;
using SqlFlow.ControlPlane.Security;

namespace SqlFlow.ControlPlane.Api;

/// <summary>What the chat feature can do under the current deployment, so the GUI shows exactly
/// the affordances that work: the feature switch itself, whether questions may carry images,
/// whether voice recordings can be transcribed, and whether an answer can be confirmed into the
/// PowerAI example store.</summary>
/// <param name="Enabled">Whether the assistant is configured at all; everything else is moot when false.</param>
/// <param name="Provider">Which model provider answers (an <c>AssistantProvider</c> name).</param>
/// <param name="Model">The model that answers, which every answer records as its author; empty when the assistant is off.</param>
/// <param name="Disclosure">The sentence the chat shows where a conversation starts: an AI language model writes the
/// answers, which one, and that they can be wrong (<see cref="AssistantDisclosure.Sentence"/>); empty when the assistant
/// is off.</param>
/// <param name="Images">Whether a question may carry image attachments.</param>
/// <param name="Transcription">Whether a voice recording can be transcribed server-side.</param>
/// <param name="MaxImages">The most images one question may carry.</param>
/// <param name="MaxImageBytes">The largest single image the host accepts.</param>
/// <param name="QuestionConfirmation">Whether <c>/powerai/questions/confirm</c> would accept a
/// confirmation. False when AI context is off (<c>ControlPlane:AiContext:Enabled</c>), in which case
/// the GUI hides the save affordance rather than offering a button whose only possible answer is 501.</param>
/// <param name="RunQuery">Whether a SQL block the assistant hands back can be run from the
/// chat thread itself, through the <c>/dataops/queries/prepare</c> + <c>/dataops/queries/{id}/run</c>
/// pair (the same human-in-the-loop path <c>prepare_query</c>/<c>run_query</c> use over MCP). False
/// when AI context is off, in which case the GUI hides the Run affordance rather than offering a
/// button that can only answer 403.</param>
public sealed record ChatCapabilitiesDto(
    bool Enabled, string Provider, string Model, string Disclosure, bool Images, bool Transcription, int MaxImages,
    long MaxImageBytes, bool QuestionConfirmation, bool RunQuery);

/// <summary>The model that wrote an answer: its provider (an <c>AssistantProvider</c> name), its name, and both as a person
/// reads them (<c>gpt-5.1 on Azure AI Foundry</c>).</summary>
public sealed record ChatModelDto(string Provider, string Model, string Label);

/// <summary>One chat conversation in the owner's list (newest activity first).</summary>
public sealed record ChatConversationDto(Guid Id, string Title, DateTime CreatedUtc, DateTime UpdatedUtc);

/// <summary>One tool call an answer made (in call order), for the transcript's tool-activity display.</summary>
public sealed record ChatToolCallDto(string Name, string Status);

/// <summary>One message of a conversation transcript: the DTO twin of <see cref="CatalogChatMessage"/>. An answer carries
/// the <paramref name="Model"/> that wrote it; a person's message, and an answer stored before answers recorded it, carry
/// none.</summary>
public sealed record ChatMessageDto(
    long Id, int Ordinal, string Role, string Text, IReadOnlyList<string> Images,
    IReadOnlyList<ChatToolCallDto> ToolCalls, DateTime CreatedUtc, ChatModelDto? Model);

/// <summary>What a purge removed: every conversation of the caller and every message in them.</summary>
public sealed record ChatConversationsPurgedDto(int Conversations, int Messages);

/// <summary>A diagram the MCP server's <c>render_diagram</c> drew in a conversation, to store so the chat can draw it.</summary>
/// <param name="Svg">The drawn SVG document.</param>
/// <param name="Title">The title the model gave it, if any.</param>
/// <param name="Kind">The diagram's type, as the renderer names it.</param>
public sealed record SaveChatDiagramRequest(string Svg, string? Title, string Kind);

/// <summary>The id an answer names a stored diagram by, in its <c>diagram</c> fenced block.</summary>
public sealed record ChatDiagramSavedDto(Guid DiagramId);

/// <summary>A stored diagram, as the chat draws it.</summary>
public sealed record ChatDiagramDto(
    Guid DiagramId, Guid ConversationId, string? Title, string Kind, string Svg, DateTime CreatedUtc);

/// <summary>A rename request for a conversation.</summary>
public sealed record RenameChatConversationRequest(string Title);

/// <summary>One question for the assistant: into an existing conversation, or a new one when
/// <see cref="ConversationId"/> is null. Images are <c>data:&lt;mime&gt;;base64,...</c> URIs.</summary>
public sealed record ChatAskRequest(Guid? ConversationId, string? Question, IReadOnlyList<string>? Images);

/// <summary>The stream's first event: which conversation the answer belongs to (echoed for an
/// existing conversation, minted for a new one).</summary>
public sealed record ChatStreamConversationDto(Guid Id, string Title, long UserMessageId, int UserMessageOrdinal);

/// <summary>One streamed fragment of the answer text (a delta, not the accumulated text).</summary>
public sealed record ChatStreamDeltaDto(string Text);

/// <summary>The stream's terminal event: the persisted assistant message and the model that wrote it.</summary>
public sealed record ChatStreamDoneDto(
    long MessageId, int Ordinal, string Text, IReadOnlyList<ChatToolCallDto> ToolCalls, ChatModelDto Model);

/// <summary>A mid-stream failure, delivered as an event because the response status is already
/// committed once streaming begins.</summary>
public sealed record ChatStreamErrorDto(string Message);

/// <summary>The transcription of one recorded voice message.</summary>
public sealed record ChatTranscriptionDto(string Text);

/// <summary>
/// The GUI chat assistant: the same SqlFlow.Assistant core the Slack bot runs, streamed over SSE
/// with conversations persisted in the catalog (the durable transcript the provider-side state is
/// only a cache of). Every agent run presents a token delegated from the calling user to the SQLFlow
/// MCP server (<see cref="AssistantDelegation"/>): the assistant reads only what that user may read,
/// for one run, and the model host never holds the user's own session. Conversations are strictly
/// per-user. The whole surface stays mapped when the feature is disabled: the handlers
/// answer with a clear problem and <c>/chat/capabilities</c> reports the switch, so the GUI can
/// explain instead of erroring.
/// </summary>
public static class ChatEndpoints
{
    /// <summary>A question's text cap: far beyond anything typed, small enough that a runaway
    /// client cannot park megabytes in the transcript.</summary>
    private const int MaxQuestionLength = 32_000;

    private const int MaxTitleLength = 200;

    /// <summary>How many characters of the first question become the derived conversation title.</summary>
    private const int DerivedTitleLength = 80;

    /// <summary>The most conversations one listing returns; older ones age out of view (they are
    /// kept, a rename or new message surfaces them again).</summary>
    private const int MaxListedConversations = 200;

    public static RouteGroupBuilder MapChatEndpoints(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);
        var chat = group.MapGroup("/chat").WithTags("Chat");
        chat.MapGet("/capabilities", GetCapabilities).WithName("GetChatCapabilities");
        chat.MapGet("/conversations", ListConversationsAsync).WithName("ListChatConversations");
        chat.MapPut("/conversations/{id:guid}", RenameConversationAsync).WithName("RenameChatConversation");
        chat.MapDelete("/conversations/{id:guid}", DeleteConversationAsync).WithName("DeleteChatConversation");
        chat.MapDelete("/conversations", DeleteAllConversationsAsync).WithName("DeleteAllChatConversations");
        chat.MapGet("/conversations/{id:guid}/messages", ListMessagesAsync).WithName("ListChatMessages");
        // The MCP server stores what render_diagram drew in the run's conversation, with the run's delegated token.
        chat.MapPost("/conversations/{id:guid}/diagrams", SaveDiagramAsync).WithName("SaveChatDiagram")
            .AllowAssistantWrite();
        chat.MapGet("/diagrams/{diagramId:guid}", GetDiagramAsync).WithName("GetChatDiagram");
        chat.MapPost("/ask", AskAsync).WithName("AskChatAssistant");
        chat.MapPost("/transcribe", TranscribeAsync).WithName("TranscribeChatAudio");
        return group;
    }

    private static Ok<ChatCapabilitiesDto> GetCapabilities(IOptions<ControlPlaneOptions> options, HttpContext http)
    {
        var assistant = options.Value.Assistant;
        var transcription = http.RequestServices.GetService<TranscriptionGateway>()?.Enabled == true;
        var model = assistant.Enabled ? assistant.Model : "";
        return TypedResults.Ok(new ChatCapabilitiesDto(
            assistant.Enabled,
            assistant.Provider.ToString(),
            model,
            model.Length > 0 ? AssistantDisclosure.Sentence(assistant.Provider, model) : "",
            assistant.Enabled && assistant.MaxImages > 0,
            assistant.Enabled && transcription,
            assistant.MaxImages,
            assistant.MaxImageBytes,
            // The gate the confirm and prepare/run endpoints answer on, read from the same options, so each
            // affordance appears exactly when pressing it would do something.
            options.Value.AiContext.Enabled,
            options.Value.AiContext.Enabled));
    }

    private static async Task<Results<Ok<IReadOnlyList<ChatConversationDto>>, ProblemHttpResult>> ListConversationsAsync(
        CatalogDbContext db, HttpContext http, CancellationToken ct)
    {
        if (!TryGetUserId(http, out var userId, out var noUser))
        {
            return noUser;
        }

        IReadOnlyList<ChatConversationDto> conversations = await db.ChatConversations.AsNoTracking()
            .Where(c => c.UserId == userId)
            .OrderByDescending(c => c.UpdatedUtc)
            .Take(MaxListedConversations)
            .Select(c => new ChatConversationDto(c.Id, c.Title, c.CreatedUtc, c.UpdatedUtc))
            .ToListAsync(ct).ConfigureAwait(false);
        return TypedResults.Ok(conversations);
    }

    private static async Task<Results<Ok<ChatConversationDto>, ProblemHttpResult>> RenameConversationAsync(
        Guid id, RenameChatConversationRequest request, CatalogDbContext db, TimeProvider clock, HttpContext http,
        CancellationToken ct)
    {
        if (!TryGetUserId(http, out var userId, out var noUser))
        {
            return noUser;
        }

        var title = request?.Title?.Trim() ?? "";
        if (title.Length is 0 or > MaxTitleLength)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid title", detail: $"A title must be 1 to {MaxTitleLength} characters.");
        }

        // The pooled context reads no-tracking by default; this mutation must be tracked to persist.
        var conversation = await db.ChatConversations.AsTracking()
            .FirstOrDefaultAsync(c => c.Id == id && c.UserId == userId, ct).ConfigureAwait(false);
        if (conversation is null)
        {
            return NotFoundConversation();
        }

        conversation.Title = title;
        conversation.UpdatedUtc = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return TypedResults.Ok(new ChatConversationDto(
            conversation.Id, conversation.Title, conversation.CreatedUtc, conversation.UpdatedUtc));
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteConversationAsync(
        Guid id, CatalogDbContext db, HttpContext http, CancellationToken ct)
    {
        if (!TryGetUserId(http, out var userId, out var noUser))
        {
            return noUser;
        }

        var deleted = await db.ChatConversations
            .Where(c => c.Id == id && c.UserId == userId)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        if (deleted == 0)
        {
            return NotFoundConversation();
        }

        await db.ChatMessages.Where(m => m.ConversationId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.ChatDiagrams.Where(d => d.ConversationId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// Empties the caller's whole chat history in one call: every conversation they own and every
    /// message in it. Only the caller's own rows are touched, and the count of each comes back so
    /// the GUI can say what it removed. Deleting one conversation at a time is the common case; this
    /// is the escape hatch for a rail that has grown to hundreds of entries.
    /// </summary>
    private static async Task<Results<Ok<ChatConversationsPurgedDto>, ProblemHttpResult>> DeleteAllConversationsAsync(
        CatalogDbContext db, HttpContext http, CancellationToken ct)
    {
        if (!TryGetUserId(http, out var userId, out var noUser))
        {
            return noUser;
        }

        // Messages first, keyed off the caller's conversations, so a failure between the two
        // statements can only leave empty conversations behind, never orphaned transcripts.
        var messages = await db.ChatMessages
            .Where(m => db.ChatConversations.Any(c => c.Id == m.ConversationId && c.UserId == userId))
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.ChatDiagrams
            .Where(d => db.ChatConversations.Any(c => c.Id == d.ConversationId && c.UserId == userId))
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        var conversations = await db.ChatConversations
            .Where(c => c.UserId == userId)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        return TypedResults.Ok(new ChatConversationsPurgedDto(conversations, messages));
    }

    private static async Task<Results<Ok<IReadOnlyList<ChatMessageDto>>, ProblemHttpResult>> ListMessagesAsync(
        Guid id, CatalogDbContext db, HttpContext http, CancellationToken ct)
    {
        if (!TryGetUserId(http, out var userId, out var noUser))
        {
            return noUser;
        }

        var owned = await db.ChatConversations.AsNoTracking()
            .AnyAsync(c => c.Id == id && c.UserId == userId, ct).ConfigureAwait(false);
        if (!owned)
        {
            return NotFoundConversation();
        }

        var rows = await db.ChatMessages.AsNoTracking()
            .Where(m => m.ConversationId == id)
            .OrderBy(m => m.Ordinal)
            .ToListAsync(ct).ConfigureAwait(false);
        IReadOnlyList<ChatMessageDto> messages = rows.Select(ToDto).ToList();
        return TypedResults.Ok(messages);
    }

    /// <summary>
    /// Stores a diagram the MCP server's <c>render_diagram</c> drew in conversation <paramref name="id"/>, and answers
    /// the id the answer names it by. The model's provider runs the tool, so the chat never sees the tool's answer:
    /// the server stores the drawing here with the run's delegated token, and the answer places it with a
    /// <c>diagram</c> block the chat draws from <see cref="GetDiagramAsync"/>. Only the conversation's owner stores
    /// into it.
    /// </summary>
    private static async Task<Results<Created<ChatDiagramSavedDto>, ProblemHttpResult>> SaveDiagramAsync(
        Guid id, SaveChatDiagramRequest? request, CatalogDbContext db, HttpContext http, TimeProvider clock,
        CancellationToken ct)
    {
        if (!TryGetUserId(http, out var userId, out var noUser))
        {
            return noUser;
        }
        if (request is null)
        {
            return BadDiagram("The body must be a diagram: svg, kind and an optional title.");
        }
        if (request.Svg is not { Length: > 0 } svg || !svg.TrimStart().StartsWith("<svg", StringComparison.Ordinal))
        {
            return BadDiagram("svg must be an SVG document, starting with <svg.");
        }
        if (svg.Length > CatalogChatDiagram.MaxSvgLength)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Diagram too large",
                detail: $"A diagram's svg may be at most {CatalogChatDiagram.MaxSvgLength} characters; this one is {svg.Length}.");
        }
        var kind = request.Kind?.Trim() ?? string.Empty;
        if (kind.Length is 0 or > CatalogChatDiagram.MaxKindLength)
        {
            return BadDiagram($"kind must name the diagram's type in 1 to {CatalogChatDiagram.MaxKindLength} characters.");
        }
        var title = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim();
        if (title is { Length: > CatalogChatDiagram.MaxTitleLength })
        {
            return BadDiagram($"title may be at most {CatalogChatDiagram.MaxTitleLength} characters.");
        }

        var owned = await db.ChatConversations.AsNoTracking()
            .AnyAsync(c => c.Id == id && c.UserId == userId, ct).ConfigureAwait(false);
        if (!owned)
        {
            return NotFoundConversation();
        }

        var diagram = new CatalogChatDiagram
        {
            DiagramId = Guid.NewGuid(),
            ConversationId = id,
            Title = title,
            Kind = kind,
            Svg = svg,
            CreatedUtc = clock.GetUtcNow().UtcDateTime,
        };
        db.ChatDiagrams.Add(diagram);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return TypedResults.Created(
            $"/api/v1/chat/diagrams/{diagram.DiagramId}", new ChatDiagramSavedDto(diagram.DiagramId));
    }

    /// <summary>A stored diagram, to the owner of the conversation it was drawn in. Served as JSON, never as
    /// <c>image/svg+xml</c>, so a browser never renders the markup straight from the API; the chat draws it as an
    /// image.</summary>
    private static async Task<Results<Ok<ChatDiagramDto>, ProblemHttpResult>> GetDiagramAsync(
        Guid diagramId, CatalogDbContext db, HttpContext http, CancellationToken ct)
    {
        if (!TryGetUserId(http, out var userId, out var noUser))
        {
            return noUser;
        }

        var diagram = await db.ChatDiagrams.AsNoTracking()
            .Where(d => d.DiagramId == diagramId
                && db.ChatConversations.Any(c => c.Id == d.ConversationId && c.UserId == userId))
            .Select(d => new ChatDiagramDto(d.DiagramId, d.ConversationId, d.Title, d.Kind, d.Svg, d.CreatedUtc))
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return diagram is null
            ? TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found",
                detail: "No diagram with that id was drawn in a conversation of yours; it goes when its conversation does.")
            : TypedResults.Ok(diagram);
    }

    private static ProblemHttpResult BadDiagram(string detail)
        => TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Not a diagram", detail: detail);

    /// <summary>
    /// One question, answered as Server-Sent Events: a <c>conversation</c> event first (which
    /// conversation the turn landed in, minted when the request named none), then <c>tool</c> and
    /// <c>delta</c> events as the model works, and a terminal <c>done</c> carrying the persisted
    /// assistant message. A failure after streaming begins arrives as an <c>error</c> event, since
    /// the status code is already committed. The user message is persisted before the model runs,
    /// so nothing typed is ever lost; a question the client aborts mid-answer persists the partial
    /// answer, exactly as ChatGPT-style UIs keep a stopped reply.
    /// </summary>
    private static async Task<IResult> AskAsync(
        ChatAskRequest request, CatalogDbContext db, TimeProvider clock, HttpContext http, TokenIssuer issuer,
        IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> json,
        ILoggerFactory loggerFactory, CancellationToken ct)
    {
        if (!TryGetUserId(http, out var userId, out var noUser))
        {
            return noUser;
        }

        var gateway = http.RequestServices.GetService<IAssistantGateway>();
        var options = http.RequestServices.GetRequiredService<IOptions<ControlPlaneOptions>>().Value.Assistant;
        if (gateway is null || !options.Enabled)
        {
            return NotConfigured();
        }

        if (request is null)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "Empty request", detail: "The request body must carry a question.");
        }

        var question = request.Question?.Trim() ?? "";
        var images = request?.Images ?? [];
        if (question.Length > MaxQuestionLength)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "Question too long", detail: $"A question may be at most {MaxQuestionLength} characters.");
        }
        if (question.Length == 0 && images.Count == 0)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "Empty question", detail: "Type a question, or attach an image to ask about.");
        }
        if (ValidateImages(images, options) is { } imageProblem)
        {
            return imageProblem;
        }
        // An image with no words is still a question ("what is this error?"): give the model a prompt.
        if (question.Length == 0)
        {
            question = "Look at the attached image and help me understand or resolve what it shows.";
        }

        var nowUtc = clock.GetUtcNow().UtcDateTime;
        CatalogChatConversation? conversation;
        if (request!.ConversationId is { } conversationId)
        {
            // Tracked deliberately (the pooled context reads no-tracking by default): the turn
            // bumps UpdatedUtc on this row, both when the user message lands and when the answer does.
            conversation = await db.ChatConversations.AsTracking()
                .FirstOrDefaultAsync(c => c.Id == conversationId && c.UserId == userId, ct).ConfigureAwait(false);
            if (conversation is null)
            {
                return NotFoundConversation();
            }
        }
        else
        {
            conversation = new CatalogChatConversation
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                Title = DeriveTitle(question),
                CreatedUtc = nowUtc,
                UpdatedUtc = nowUtc,
            };
            db.ChatConversations.Add(conversation);
        }

        // The prior transcript (for the model's context rebuild) and the next ordinal come from the
        // persisted messages; the new question is persisted BEFORE the model runs, so nothing typed
        // is lost to a model failure.
        var prior = await db.ChatMessages.AsNoTracking()
            .Where(m => m.ConversationId == conversation.Id)
            .OrderBy(m => m.Ordinal)
            .Select(m => new { m.Ordinal, m.Role, m.Text, m.AssistantMode })
            .ToListAsync(ct).ConfigureAwait(false);
        var priorTurns = prior
            .Select(m => new ConversationTurn(
                m.Role == ChatMessageRoles.Assistant, m.Text, ParseAssistantMode(m.AssistantMode)))
            .ToList();

        var userMessage = new CatalogChatMessage
        {
            ConversationId = conversation.Id,
            Ordinal = (prior.Count > 0 ? prior[^1].Ordinal : 0) + 1,
            Role = ChatMessageRoles.User,
            Text = question,
            ImagesJson = images.Count > 0 ? JsonSerializer.Serialize(images) : null,
            CreatedUtc = nowUtc,
        };
        db.ChatMessages.Add(userMessage);
        conversation.UpdatedUtc = nowUtc;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        // The run gets its own delegated token, never the caller's session. The model host presents it to the MCP
        // server and can therefore read what this user may read for as long as one run can last, and nothing more:
        // it cannot renew it, mint a credential with it, approve a sign-in, or start work. Issued before streaming
        // starts, so a failure here is still an ordinary error response rather than a broken stream.
        var mcpBearer = issuer.IssueAssistantDelegation(
            http.User,
            TimeSpan.FromSeconds(options.RunTimeoutSeconds) + AssistantDelegation.LifetimeGrace,
            clock.GetUtcNow().UtcDateTime).Token;

        var response = http.Response;
        response.Headers.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        // Tell buffering reverse proxies (nginx) to pass frames through as they are written.
        response.Headers["X-Accel-Buffering"] = "no";

        var serializer = json.Value.SerializerOptions;
        await WriteSseAsync(response, "conversation", JsonSerializer.Serialize(new ChatStreamConversationDto(
            conversation.Id, conversation.Title, userMessage.Id, userMessage.Ordinal), serializer), ct)
            .ConfigureAwait(false);

        var logger = loggerFactory.CreateLogger("SqlFlow.ControlPlane.Api.ChatEndpoints");
        var toolCalls = new List<ChatToolCallDto>();
        var streamedText = new System.Text.StringBuilder();
        string? completedText = null;
        // The mode the answer is in, saved with it (a stopped or failed partial answer too) so the next question starts
        // there: the conversation's, read from the person's commands before the run, the same the gateway opens the run's
        // MCP session in. Nothing in the run moves it, so what a provider reports back is not consulted.
        var answerMode = AssistantQuestions.ModeOf(question, priorTurns);
        try
        {
            var assistantRequest = new AssistantRequest
            {
                ConversationKey = conversation.Id.ToString("N"),
                ChatConversationId = conversation.Id,
                PriorTurns = priorTurns,
                Question = question,
                ImageDataUris = images,
                McpBearer = mcpBearer,
            };
            await foreach (var evt in gateway.StreamAsync(assistantRequest, ct).ConfigureAwait(false))
            {
                switch (evt)
                {
                    case AssistantEvent.TextDelta delta:
                        streamedText.Append(delta.Text);
                        await WriteSseAsync(response, "delta",
                            JsonSerializer.Serialize(new ChatStreamDeltaDto(delta.Text), serializer), ct)
                            .ConfigureAwait(false);
                        break;
                    case AssistantEvent.ToolCall tool:
                    {
                        var dto = RecordToolCall(toolCalls, tool);
                        await WriteSseAsync(response, "tool", JsonSerializer.Serialize(dto, serializer), ct)
                            .ConfigureAwait(false);
                        break;
                    }
                    case AssistantEvent.Completed completed:
                        completedText = completed.Text;
                        break;
                }
            }

            if (completedText is null)
            {
                throw new InvalidOperationException("The assistant stream ended without a completed answer.");
            }

            var saved = await PersistAssistantMessageAsync(
                db, clock, conversation, userMessage.Ordinal, completedText, toolCalls, answerMode, options, ct)
                .ConfigureAwait(false);
            await WriteSseAsync(response, "done", JsonSerializer.Serialize(
                new ChatStreamDoneDto(saved.Id, saved.Ordinal, completedText, toolCalls, AuthorOf(saved, options)),
                serializer), ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The user stopped the answer (or closed the tab). Keep what was already produced, so a
            // long answer stopped near the end is not thrown away; nothing is written to the dead
            // connection, and the next open of the conversation shows the partial answer.
            if (streamedText.Length > 0)
            {
                await PersistAssistantMessageAsync(
                    db, clock, conversation, userMessage.Ordinal, streamedText.ToString(), toolCalls, answerMode, options,
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Every failure of a started answer ends here, whatever the provider threw. The status
            // code is long since committed, so an escaping exception would just drop the connection:
            // the browser would see a stream that stopped after the conversation event and render an
            // answer that never came, with nothing in the log to explain it. An error event says what
            // happened, and the partial text survives exactly as a user-stopped answer does.
            logger.LogError("Chat answer failed for conversation {ConversationId}: {Failure}", conversation.Id, RedactedFailure.Describe(ex));
            if (streamedText.Length > 0)
            {
                await PersistAssistantMessageAsync(
                    db, clock, conversation, userMessage.Ordinal, streamedText.ToString(), toolCalls, answerMode, options,
                    CancellationToken.None).ConfigureAwait(false);
            }

            // A cancellation that is not the caller's is the run's own timeout ceiling firing.
            var detail = ex is OperationCanceledException
                ? $"The assistant did not finish within {options.RunTimeoutSeconds} seconds."
                : ex.Message;
            await WriteSseAsync(response, "error", JsonSerializer.Serialize(
                new ChatStreamErrorDto(detail), serializer), ct).ConfigureAwait(false);
        }

        return TypedResults.Empty;
    }

    private static async Task<Results<Ok<ChatTranscriptionDto>, ProblemHttpResult>> TranscribeAsync(
        HttpContext http, string? fileName, CancellationToken ct)
    {
        if (!TryGetUserId(http, out _, out var noUser))
        {
            return noUser;
        }

        var transcription = http.RequestServices.GetService<TranscriptionGateway>();
        if (transcription is null || !transcription.Enabled)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "Transcription is not configured",
                detail: "Set ControlPlane:Assistant:Foundry:TranscriptionDeploymentName (AzureFoundry) or "
                    + "ControlPlane:Assistant:OpenAI:TranscriptionModel (OpenAI) to enable voice input.");
        }

        // The recording arrives as the raw request body (audio/webm etc.), bounded before it is
        // buffered: the providers reject anything above 25 MB anyway.
        if (http.Request.ContentLength is { } declared && declared > TranscriptionGateway.MaxAudioBytes)
        {
            return TooLargeRecording();
        }

        using var buffer = new MemoryStream();
        await CopyBoundedAsync(http.Request.Body, buffer, TranscriptionGateway.MaxAudioBytes + 1, ct).ConfigureAwait(false);
        if (buffer.Length > TranscriptionGateway.MaxAudioBytes)
        {
            return TooLargeRecording();
        }
        if (buffer.Length == 0)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "Empty recording", detail: "The request body carried no audio.");
        }
        buffer.Position = 0;

        var contentType = string.IsNullOrWhiteSpace(http.Request.ContentType) ? "audio/webm" : http.Request.ContentType;
        var name = string.IsNullOrWhiteSpace(fileName) ? "recording.webm" : Path.GetFileName(fileName);
        try
        {
            var text = await transcription.TranscribeAsync(buffer, name, contentType, ct).ConfigureAwait(false);
            return TypedResults.Ok(new ChatTranscriptionDto(text));
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status502BadGateway,
                title: "Transcription failed", detail: ex.Message);
        }
    }

    /// <summary>Appends or upgrades the tool-call record for one streamed transition: a Started
    /// event appends, a Completed/Failed upgrades the newest still-running entry of that tool (tool
    /// runs never interleave the same name concurrently in practice; if one ever did, the newest
    /// entry is the one still open).</summary>
    private static ChatToolCallDto RecordToolCall(List<ChatToolCallDto> toolCalls, AssistantEvent.ToolCall tool)
    {
        var status = tool.Status.ToString().ToLowerInvariant();
        if (tool.Status == AssistantToolCallStatus.Started)
        {
            var started = new ChatToolCallDto(tool.Name, status);
            toolCalls.Add(started);
            return started;
        }

        for (var i = toolCalls.Count - 1; i >= 0; i--)
        {
            if (toolCalls[i].Name == tool.Name && toolCalls[i].Status == "started")
            {
                toolCalls[i] = new ChatToolCallDto(tool.Name, status);
                return toolCalls[i];
            }
        }
        var unmatched = new ChatToolCallDto(tool.Name, status);
        toolCalls.Add(unmatched);
        return unmatched;
    }

    /// <summary>Stores an answer with the model that wrote it, a partial one (stopped or failed) included, so every
    /// answer the transcript shows says it was generated and by what.</summary>
    private static async Task<CatalogChatMessage> PersistAssistantMessageAsync(
        CatalogDbContext db, TimeProvider clock, CatalogChatConversation conversation, int userOrdinal,
        string text, IReadOnlyList<ChatToolCallDto> toolCalls, AssistantMode mode, AssistantChatOptions options,
        CancellationToken ct)
    {
        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var model = options.Model;
        var message = new CatalogChatMessage
        {
            ConversationId = conversation.Id,
            Ordinal = userOrdinal + 1,
            Role = ChatMessageRoles.Assistant,
            Text = text,
            ToolCallsJson = toolCalls.Count > 0 ? JsonSerializer.Serialize(toolCalls) : null,
            AssistantMode = FormatAssistantMode(mode),
            ModelProvider = options.Provider.ToString(),
            Model = model.Length <= CatalogChatMessage.MaxModelLength ? model : model[..CatalogChatMessage.MaxModelLength],
            CreatedUtc = nowUtc,
        };
        db.ChatMessages.Add(message);
        conversation.UpdatedUtc = nowUtc;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return message;
    }

    /// <summary>The stored spelling of a mode, the MCP server's own (<c>data</c>, <c>estate</c>).</summary>
    internal static string FormatAssistantMode(AssistantMode mode) => mode switch
    {
        AssistantMode.Data => "data",
        AssistantMode.Estate => "estate",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Not an assistant mode."),
    };

    /// <summary>A stored mode, or null for a message without one (a question, or an answer saved before modes were
    /// recorded); a value this build does not know is treated as none, so the earlier turns decide.</summary>
    internal static AssistantMode? ParseAssistantMode(string? stored) => stored switch
    {
        "data" => AssistantMode.Data,
        "estate" => AssistantMode.Estate,
        _ => null,
    };

    private static ProblemHttpResult? ValidateImages(IReadOnlyList<string> images, AssistantChatOptions options)
    {
        if (images.Count == 0)
        {
            return null;
        }
        if (options.MaxImages <= 0)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "Images are disabled", detail: "This deployment does not accept image attachments.");
        }
        if (images.Count > options.MaxImages)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "Too many images", detail: $"A question may carry at most {options.MaxImages} images.");
        }
        foreach (var image in images)
        {
            if (!AnthropicGateway.TryParseDataUri(image, out var mediaType, out var base64)
                || !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest,
                    title: "Invalid image", detail: "Each image must be a data:<image mime>;base64,... URI.");
            }
            // Estimated decoded size: 3 bytes per 4 base64 characters.
            if ((long)base64.Length * 3 / 4 > options.MaxImageBytes)
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest,
                    title: "Image too large", detail: $"Each image may be at most {options.MaxImageBytes} bytes.");
            }
        }
        return null;
    }

    /// <summary>The conversation title derived from the first question: its first line's opening
    /// words, whitespace-collapsed.</summary>
    private static string DeriveTitle(string question)
    {
        var collapsed = string.Join(' ', question.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length == 0)
        {
            return "New chat";
        }
        return collapsed.Length <= DerivedTitleLength ? collapsed : collapsed[..DerivedTitleLength].TrimEnd() + "...";
    }

    private static ChatMessageDto ToDto(CatalogChatMessage message)
    {
        var images = message.ImagesJson is { Length: > 0 } imagesJson
            ? JsonSerializer.Deserialize<List<string>>(imagesJson) ?? []
            : [];
        var toolCalls = message.ToolCallsJson is { Length: > 0 } toolsJson
            ? JsonSerializer.Deserialize<List<ChatToolCallDto>>(toolsJson) ?? []
            : [];
        return new ChatMessageDto(
            message.Id, message.Ordinal, message.Role, message.Text, images, toolCalls, message.CreatedUtc,
            ModelOf(message));
    }

    /// <summary>The model a stored answer records, as the API serves it; null for a person's message and for an answer
    /// stored before answers recorded their model. A provider this build does not know is labelled by the model alone.</summary>
    internal static ChatModelDto? ModelOf(CatalogChatMessage message)
    {
        if (message.Role != ChatMessageRoles.Assistant || string.IsNullOrWhiteSpace(message.Model)
            || string.IsNullOrWhiteSpace(message.ModelProvider))
        {
            return null;
        }

        var label = Enum.TryParse<AssistantProvider>(message.ModelProvider, ignoreCase: false, out var provider)
            && Enum.IsDefined(provider)
                ? AssistantDisclosure.ModelLabel(provider, message.Model)
                : message.Model;
        return new ChatModelDto(message.ModelProvider, message.Model, label);
    }

    /// <summary>The model the answer just stored records: the deployment's own, since it was stored by this run.</summary>
    private static ChatModelDto AuthorOf(CatalogChatMessage saved, AssistantChatOptions options)
        => ModelOf(saved) ?? throw new InvalidOperationException(
            $"The answer was stored without its model; ControlPlane:Assistant names no model for provider {options.Provider}.");

    /// <summary>Reads the request body into <paramref name="destination"/>, stopping once
    /// <paramref name="limit"/> bytes have been copied (the caller then rejects the oversized body
    /// without buffering the rest).</summary>
    private static async Task CopyBoundedAsync(Stream source, MemoryStream destination, long limit, CancellationToken ct)
    {
        var rented = new byte[64 * 1024];
        while (destination.Length < limit)
        {
            var read = await source.ReadAsync(rented.AsMemory(0, (int)Math.Min(rented.Length, limit - destination.Length)), ct)
                .ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }
            destination.Write(rented, 0, read);
        }
    }

    /// <summary>The caller's catalog user id from the <c>uid</c> claim. A bootstrap-secret session
    /// has no user behind it, so it cannot own conversations.</summary>
    private static bool TryGetUserId(HttpContext http, out Guid userId, out ProblemHttpResult problem)
    {
        if (Guid.TryParse(http.User.FindFirst("uid")?.Value, out userId))
        {
            problem = null!;
            return true;
        }
        problem = TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest,
            title: "No user account",
            detail: "Chat conversations belong to a user account; this session is not backed by one.");
        return false;
    }

    private static ProblemHttpResult TooLargeRecording()
        => TypedResults.Problem(statusCode: StatusCodes.Status413PayloadTooLarge,
            title: "Recording too large",
            detail: $"A recording may be at most {TranscriptionGateway.MaxAudioBytes} bytes.");

    private static ProblemHttpResult NotFoundConversation()
        => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found",
            detail: "No conversation with that id belongs to you.");

    private static ProblemHttpResult NotConfigured()
        => TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
            title: "The chat assistant is not configured",
            detail: "Set ControlPlane:Assistant:Enabled=true with a provider, a model, and the SQLFlow MCP server URL.");

    private static async Task WriteSseAsync(HttpResponse response, string eventName, string data, CancellationToken ct)
    {
        await response.WriteAsync($"event: {eventName}\ndata: {data}\n\n", ct).ConfigureAwait(false);
        await response.Body.FlushAsync(ct).ConfigureAwait(false);
    }
}
