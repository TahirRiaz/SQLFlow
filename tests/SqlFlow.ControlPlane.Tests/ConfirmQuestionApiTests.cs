using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using SqlFlow.Catalog;
using SqlFlow.ControlPlane.Api;
using SqlFlow.ControlPlane.Security;
using Xunit;

namespace SqlFlow.ControlPlane.Tests;

/// <summary>
/// The write half of PowerAI retrieval at the HTTP boundary: the confirm endpoint that grows the
/// confirmed-example store (POWERAI.md Section 6). What matters here is the contract a caller acts on rather
/// than the ranking (covered by <see cref="QuestionSearchTests"/>): a rejection stores NOTHING and says so, an
/// acceptance stores exactly one example, a query that would write is refused before it can become precedent
/// later answers are adapted from, and confirming the same pair twice refreshes one row instead of stacking
/// duplicates that would each score identically in every later search.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ConfirmQuestionApiTests
{
    [SkippableFact]
    public async Task WhenRetrievalIsDisabled_SaysNotConfigured_RatherThanSilentlyStoring()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);

        // AI context is off in the shipped defaults. A confirmation accepted here would accumulate knowledge
        // nobody could ever retrieve, which is worse than refusing it with the key that turns it on.
        await using var factory = new ControlPlaneAppFactory().WithCatalog(cs);
        using var client = factory.CreateClient();
        var token = await IssueOperateTokenAsync(client);

        using var response = await ConfirmAsync(client, token, new ConfirmQuestionRequest(
            "What is our revenue by region?", "SELECT Region FROM Sales", QuestionConfirmationOutcome.Accepted));

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
        Assert.Contains(
            "ControlPlane__AiContext__Enabled", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    /// <summary>
    /// A GUI chat run's delegated token carries the person's own id, so a confirmation the model made with it would be
    /// stored as the person's verdict: it is refused with the endpoint's own reason, before anything is read or stored,
    /// whatever the outcome it claims. The fence admits the call (the Slack bot confirms through it under its own
    /// credential), so the refusal is the endpoint's.
    /// </summary>
    [SkippableFact]
    public async Task AConfirmationFromAChatRunsDelegatedToken_IsRefused_AndStoresNothing()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);

        var question = $"Which depot shipped the most on {Guid.NewGuid():N}?";
        var sql = "SELECT Depot FROM Shipments";
        var hash = SemanticExampleHash.Compute(question, sql);
        await using var factory = Enabled(cs);
        using var client = factory.CreateClient();
        // The run acts for an account the catalog holds, as a chat run's delegation does.
        var personId = await factory.AddAccountAsync("chat-person", RoleNames.Operator);
        var person = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(JwtRegisteredClaimNames.Sub, "chat-person"),
            new Claim("uid", personId.ToString("D")),
            new Claim("role", RoleNames.Operator),
            new Claim("scope", "read operate"),
        ], "test"));
        var delegated = factory.Services.GetRequiredService<TokenIssuer>()
            .IssueAssistantDelegation(person, TimeSpan.FromMinutes(4), DateTime.UtcNow).Token;
        await using var db = CatalogDatabase.Create(cs);

        foreach (var outcome in new[] { QuestionConfirmationOutcome.Accepted, QuestionConfirmationOutcome.Corrected })
        {
            using var response = await ConfirmAsync(client, delegated, new ConfirmQuestionRequest(question, sql, outcome));

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains(QuestionExampleEndpoints.ConfirmationIsThePersonsTitle, body, StringComparison.Ordinal);
            Assert.DoesNotContain(AssistantDelegationMiddleware.DeniedTitle, body, StringComparison.Ordinal);
        }

        Assert.False(await db.SemanticExamples.AnyAsync(e => e.ContentHash == hash));
    }

    [SkippableFact]
    public async Task ARejection_StoresNothing()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);

        var question = $"Which depot missed its SLA on {Guid.NewGuid():N}?";
        await using var factory = Enabled(cs);
        using var client = factory.CreateClient();
        var token = await IssueOperateTokenAsync(client);

        // Deliberately a statement that would NOT survive the read-only guard: a rejection is answered before
        // the SQL is parsed, since nothing is stored either way, so this proves that path does not quietly
        // demand a valid SELECT before it will accept a rejection.
        using var response = await ConfirmAsync(client, token, new ConfirmQuestionRequest(
            question, "DELETE FROM Depots", QuestionConfirmationOutcome.Rejected));

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<ConfirmedQuestionDto>();
        Assert.NotNull(body);
        Assert.False(body.Stored);
        Assert.Null(body.ExampleId);
        Assert.Null(body.Provenance);

        await using var db = CatalogDatabase.Create(cs);
        Assert.False(await db.SemanticExamples.AnyAsync(e => e.Question == question));
    }

    [SkippableFact]
    public async Task AnAcceptance_StoresOneExample_AndConfirmingItAgainRefreshesTheSameRow()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var question = $"How many parcels shipped on {suffix}?";
        var table = "Parcels_" + suffix;
        var objectKey = $"${{env:SQLFLOW_CONFIRM_{suffix}}}|dw|dbo|{table}".ToLowerInvariant();
        var sql = $"SELECT COUNT(*) FROM {table}";
        var hash = SemanticExampleHash.Compute(question, sql);

        await using var factory = Enabled(cs);
        using var client = factory.CreateClient();
        var token = await IssueOperateTokenAsync(client);
        await using var db = CatalogDatabase.Create(cs);

        try
        {
            // The table is catalogued: the column guard refuses a statement over an object the catalog has no record of.
            var now = DateTime.UtcNow;
            db.Objects.Add(new CatalogObject
            {
                Key = objectKey, ServerRef = objectKey.Split('|')[0], Database = "dw", Schema = "dbo", Name = table,
                Kind = "Table", FirstSeenUtc = now, LastSeenUtc = now,
            });
            await db.SaveChangesAsync();

            using (var first = await ConfirmAsync(client, token, new ConfirmQuestionRequest(
                question, sql, QuestionConfirmationOutcome.Accepted, ["[Dw].[arc].[Parcels]"], Confidence: 4)))
            {
                first.EnsureSuccessStatusCode();
                var body = await first.Content.ReadFromJsonAsync<ConfirmedQuestionDto>();
                Assert.NotNull(body);
                Assert.True(body.Stored);
                Assert.Equal(SemanticExampleProvenance.UserConfirmed, body.Provenance);
            }

            var stored = await db.SemanticExamples.AsNoTracking().SingleAsync(e => e.ContentHash == hash);
            Assert.Equal(sql, stored.Sql);
            Assert.Equal("[Dw].[arc].[Parcels]", stored.ObjectKeys);
            Assert.Equal(4, stored.Confidence);
            Assert.Equal(SemanticExampleProvenance.UserConfirmed, stored.Provenance);

            // The same pair again, differently spaced and capitalized: the hash normalizes both away, so this
            // is the same fact being reaffirmed rather than a second one to store.
            using (var second = await ConfirmAsync(client, token, new ConfirmQuestionRequest(
                question.ToUpperInvariant(), $"SELECT  COUNT(*)  FROM {table}",
                QuestionConfirmationOutcome.Corrected)))
            {
                second.EnsureSuccessStatusCode();
                var body = await second.Content.ReadFromJsonAsync<ConfirmedQuestionDto>();
                Assert.NotNull(body);
                Assert.True(body.Stored);
                Assert.Equal(stored.Id, body.ExampleId);
            }

            Assert.Equal(1, await db.SemanticExamples.CountAsync(e => e.ContentHash == hash));
        }
        finally
        {
            await db.SemanticExamples.Where(e => e.ContentHash == hash).ExecuteDeleteAsync();
            await db.Objects.Where(o => o.Key == objectKey).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// An example confirmed without a datasource is stored with the one its data lives on, so a later auto-run
    /// needs nobody to pick a connection: from the object keys when the caller supplies them (the lineage
    /// identity, whose first segment is the connection reference), otherwise from the tables the SQL reads. The
    /// keys decide even where the SQL alone could not: a table both datasources hold.
    /// </summary>
    [SkippableFact]
    public async Task AnExampleConfirmedWithoutADatasource_IsStoredWithTheOneItsDataLivesOn()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var reference = "${env:SQLFLOW_CONFIRM_INFER_" + suffix + "}";
        var other = "${env:SQLFLOW_CONFIRM_OTHER_" + suffix + "}";
        var table = "Parcels_" + suffix;
        var shared = "Depots_" + suffix;
        var objectKey = $"{reference}|dw|edw|{table}".ToLowerInvariant();
        var sharedKey = $"{reference}|dw|edw|{shared}".ToLowerInvariant();
        var sharedElsewhere = $"{other}|dw|edw|{shared}".ToLowerInvariant();
        var repoId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        var fromSqlQuestion = $"How many parcels are there ({suffix})?";
        var fromSql = $"SELECT COUNT(*) AS N FROM edw.{table}";
        var fromKeysQuestion = $"How many depots did the report count ({suffix})?";
        var fromKeysSql = $"SELECT COUNT(*) AS N FROM edw.{shared}";
        var hashes = new[]
        {
            SemanticExampleHash.Compute(fromSqlQuestion, fromSql),
            SemanticExampleHash.Compute(fromKeysQuestion, fromKeysSql),
        };

        await using var factory = Enabled(cs);
        using var client = factory.CreateClient();
        var token = await IssueOperateTokenAsync(client);
        await using var db = CatalogDatabase.Create(cs);

        try
        {
            db.Repos.Add(new CatalogRepo { Id = repoId, Name = "confirm_infer_" + suffix, FirstSeenUtc = now, LastSyncUtc = now });
            foreach (var declared in new[] { reference, other })
            {
                db.Pipelines.Add(new CatalogPipeline
                {
                    Id = Guid.NewGuid(), RepoId = repoId, Name = "confirm_infer_flow_" + Guid.NewGuid().ToString("N")[..8],
                    Kind = "ing", RelativePath = "infer/flow.yaml", Active = true, SourceServer = declared,
                    TargetServer = declared, DefinitionJson = "{}", FirstSeenUtc = now, LastSeenUtc = now,
                });
            }

            foreach (var (key, server, name) in new[] { (objectKey, reference, table), (sharedKey, reference, shared), (sharedElsewhere, other, shared) })
            {
                db.Objects.Add(new CatalogObject
                {
                    Key = key, ServerRef = server, Database = "dw", Schema = "edw", Name = name, Kind = "Table",
                    FirstSeenUtc = now, LastSeenUtc = now,
                });
            }

            await db.SaveChangesAsync();

            using (var response = await ConfirmAsync(client, token, new ConfirmQuestionRequest(
                fromSqlQuestion, fromSql, QuestionConfirmationOutcome.Accepted)))
            {
                response.EnsureSuccessStatusCode();
            }

            // The SQL reads a table both datasources hold, so it cannot tell; the object keys carry the reference.
            using (var response = await ConfirmAsync(client, token, new ConfirmQuestionRequest(
                fromKeysQuestion, fromKeysSql, QuestionConfirmationOutcome.Accepted, [sharedKey])))
            {
                response.EnsureSuccessStatusCode();
            }

            var stored = await db.SemanticExamples.AsNoTracking()
                .Where(e => hashes.Contains(e.ContentHash))
                .ToDictionaryAsync(e => e.Question, e => e.SourceRef);
            Assert.Equal(reference, stored[fromSqlQuestion]);
            Assert.Equal(reference, stored[fromKeysQuestion]);
        }
        finally
        {
            await db.SemanticExamples.Where(e => hashes.Contains(e.ContentHash)).ExecuteDeleteAsync();
            await db.Objects.Where(o => o.Key == objectKey || o.Key == sharedKey || o.Key == sharedElsewhere).ExecuteDeleteAsync();
            await db.Pipelines.Where(p => p.RepoId == repoId).ExecuteDeleteAsync();
            await db.Repos.Where(r => r.Id == repoId).ExecuteDeleteAsync();
        }
    }

    [SkippableFact]
    public async Task AQueryThatWouldWrite_IsRefused_RatherThanStoredAsPrecedent()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);

        var question = $"How do we clear the staging table on {Guid.NewGuid():N}?";
        await using var factory = Enabled(cs);
        using var client = factory.CreateClient();
        var token = await IssueOperateTokenAsync(client);

        using var response = await ConfirmAsync(client, token, new ConfirmQuestionRequest(
            question, "TRUNCATE TABLE Staging", QuestionConfirmationOutcome.Accepted));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        await using var db = CatalogDatabase.Create(cs);
        Assert.False(await db.SemanticExamples.AnyAsync(e => e.Question == question));
    }

    [SkippableFact]
    public async Task AnUnknownOutcome_IsRejected_NamingTheValidValues()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);

        await using var factory = Enabled(cs);
        using var client = factory.CreateClient();
        var token = await IssueOperateTokenAsync(client);

        using var response = await ConfirmAsync(client, token, new ConfirmQuestionRequest(
            "Anything at all?", "SELECT 1", "maybe"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(QuestionConfirmationOutcome.Accepted, body, StringComparison.Ordinal);
        Assert.Contains(QuestionConfirmationOutcome.Rejected, body, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task AQuestionConfirmedWithTheDataCommand_IsStoredWithoutIt()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);

        // The GUI row sends the message as typed ("!data ..."); an assistant strips the command. Both must land the
        // same stored question, or one question saved from two surfaces becomes two examples.
        var question = $"How many depots are open ({Guid.NewGuid():N})?";
        const string Sql = "SELECT 1 AS Depots";
        await using var factory = Enabled(cs);
        using var client = factory.CreateClient();
        var token = await IssueOperateTokenAsync(client);
        await using var db = CatalogDatabase.Create(cs);

        try
        {
            using (var response = await ConfirmAsync(client, token, new ConfirmQuestionRequest(
                $"!data   {question}", Sql, QuestionConfirmationOutcome.Accepted)))
            {
                response.EnsureSuccessStatusCode();
            }

            var stored = await db.SemanticExamples.AsNoTracking().SingleAsync(e => e.Question.Contains(question));
            Assert.Equal(question, stored.Question);
            Assert.Equal(SemanticExampleHash.Compute(question, Sql), stored.ContentHash);
        }
        finally
        {
            await db.SemanticExamples.Where(e => e.Question.Contains(question)).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// The hash an example is deduplicated by folds case and spacing, string literals included, so a correction that
    /// changed only a literal's case reaches the same row: what is kept is the text the person just confirmed. Blank
    /// object keys are no keys and never replace the stored ones, and an outcome is read with its surrounding space
    /// trimmed, as the endpoint has always meant to.
    /// </summary>
    [SkippableFact]
    public async Task AReaffirmation_KeepsTheTextJustConfirmed_AndBlankKeysChangeNothing()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var table = "Orders_" + suffix;
        var objectKey = $"${{env:SQLFLOW_REAFFIRM_{suffix}}}|dw|dbo|{table}".ToLowerInvariant();
        var question = $"How many open orders ({suffix})?";
        var first = $"SELECT COUNT(*) FROM dbo.{table} WHERE Status = 'OPEN'";
        var corrected = $"SELECT COUNT(*) FROM dbo.{table} WHERE Status = 'Open'";
        var hash = SemanticExampleHash.Compute(question, first);
        Assert.Equal(hash, SemanticExampleHash.Compute(question, corrected));

        await using var factory = Enabled(cs);
        using var client = factory.CreateClient();
        var token = await IssueOperateTokenAsync(client);
        await using var db = CatalogDatabase.Create(cs);
        try
        {
            var now = DateTime.UtcNow;
            db.Objects.Add(new CatalogObject
            {
                Key = objectKey, ServerRef = objectKey.Split('|')[0], Database = "dw", Schema = "dbo", Name = table,
                Kind = "Table", FirstSeenUtc = now, LastSeenUtc = now,
            });
            db.ObjectColumns.Add(new CatalogObjectColumn
            {
                ObjectKey = objectKey, Ordinal = 1, Name = "Status", DataType = "varchar(10)", Nullable = false, Tier = "Observed",
            });
            db.ColumnPolicies.Add(new CatalogColumnPolicy { ObjectKey = objectKey, ColumnName = "Status", IsAllowed = true, UpdatedUtc = now });
            await db.SaveChangesAsync();

            using (var response = await ConfirmAsync(client, token, new ConfirmQuestionRequest(
                question, first, " Accepted ", ["k|one"])))
            {
                response.EnsureSuccessStatusCode();
            }

            using (var response = await ConfirmAsync(client, token, new ConfirmQuestionRequest(
                question, corrected, QuestionConfirmationOutcome.Corrected, [" ", ""])))
            {
                response.EnsureSuccessStatusCode();
            }

            var stored = await db.SemanticExamples.AsNoTracking().SingleAsync(e => e.ContentHash == hash);
            Assert.Equal(corrected, stored.Sql);
            Assert.Equal("k|one", stored.ObjectKeys);
        }
        finally
        {
            await db.SemanticExamples.Where(e => e.ContentHash == hash).ExecuteDeleteAsync();
            await db.ColumnPolicies.Where(p => p.ObjectKey == objectKey).ExecuteDeleteAsync();
            await db.ObjectColumns.Where(c => c.ObjectKey == objectKey).ExecuteDeleteAsync();
            await db.Objects.Where(o => o.Key == objectKey).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// Auto-run applies the known-reference gate prepare and confirm apply to the datasource an example carries: one
    /// whose declaring pipeline was retired since it was confirmed (or whose row was edited outside the endpoint) is
    /// refused before anything is enqueued.
    /// </summary>
    [SkippableFact]
    public async Task AutoRun_RefusesAStoredDatasourceNoActivePipelineDeclares()
    {
        var cs = CatalogTestDb.Require();
        await CatalogDatabase.MigrateAsync(cs);

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var retired = "${env:SQLFLOW_AUTORUN_RETIRED_" + suffix + "}";
        var question = $"How many retired things ({suffix})?";
        const string Sql = "SELECT 1 AS One";
        var hash = SemanticExampleHash.Compute(question, Sql);

        await using var factory = Enabled(cs)
            .WithSetting("ControlPlane:AiContext:AutoRun:Enabled", "true");
        using var client = factory.CreateClient();
        var token = await IssueOperateTokenAsync(client);
        await using var db = CatalogDatabase.Create(cs);
        try
        {
            var example = new CatalogSemanticExample
            {
                Question = question, Sql = Sql, ObjectKeys = string.Empty, Provenance = SemanticExampleProvenance.UserConfirmed,
                ConfirmedUtc = DateTime.UtcNow, ContentHash = hash, SourceRef = retired,
            };
            db.SemanticExamples.Add(example);
            await db.SaveChangesAsync();

            using var request = new HttpRequestMessage(
                HttpMethod.Post, new Uri($"/api/v1/powerai/questions/{example.Id}/auto-run", UriKind.Relative))
            {
                Content = JsonContent.Create(new { }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Contains("No active pipeline", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.False(await db.ComputeTasks.AnyAsync(t => t.SourceRef == retired));
        }
        finally
        {
            await db.SemanticExamples.Where(e => e.ContentHash == hash).ExecuteDeleteAsync();
        }
    }

    /// <summary>A host with AI context turned on, which is what makes the example store writable at all. Synonym
    /// expansion is switched off: this file tests the write path and its storage semantics, not the LLM
    /// expansion (covered by <see cref="QuestionSearchTests"/>), and turning it on would require an Anthropic
    /// key that need not exist in a test environment for this file's assertions to hold.</summary>
    private static ControlPlaneAppFactory Enabled(string catalogConnection)
        => new ControlPlaneAppFactory()
            .WithCatalog(catalogConnection)
            .WithSetting("ControlPlane:AiContext:Enabled", "true")
            .WithSetting("ControlPlane:AiContext:ExpandSynonyms", "false");

    private static async Task<string> IssueOperateTokenAsync(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri("/api/v1/auth/token", UriKind.Relative),
            new TokenRequest(ControlPlaneAppFactory.BootstrapSecret, null, ["read", "operate"]));
        response.EnsureSuccessStatusCode();
        var token = await response.Content.ReadFromJsonAsync<TokenResponse>();
        Assert.NotNull(token);
        return token.AccessToken;
    }

    private static async Task<HttpResponseMessage> ConfirmAsync(
        HttpClient client, string token, ConfirmQuestionRequest body)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post, new Uri("/api/v1/powerai/questions/confirm", UriKind.Relative))
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }
}
