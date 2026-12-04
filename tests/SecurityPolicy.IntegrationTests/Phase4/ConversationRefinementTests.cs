using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using SecurityPolicy.Application.Ai;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.IntegrationTests.Phase2;

namespace SecurityPolicy.IntegrationTests.Phase4;

/// <summary>
/// Phase 4 refinement: contextual follow-ups (verification with the previous answer's sources), conversational
/// replies without retrieval, clarification, and the security of conversation context (revoked sources never reach
/// the model again, answers that used hidden context are hidden, manipulated plans cannot widen the scope).
/// Deterministic test providers; the query-understanding stand-in lives in <c>TestChatProvider</c>.
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class ConversationRefinementTests(PostgresServerFixture postgres) : Phase4TestBase(postgres)
{
    private static JsonNode Input(ChatCompletionRequest request)
    {
        string content = request.Messages[0].Content;
        return JsonNode.Parse(content[(content.IndexOf('\n', StringComparison.Ordinal) + 1)..])!;
    }

    [DockerFact]
    public async Task VerificationFollowUpReChecksThePreviousAnswerAgainstItsSources()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        await IndexedPolicyAsync(admin, category, "Fictional Password Policy", "Internal", "The minimum password length is 12 characters.");
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");

        var answers = new List<ChatCompletionRequest>();
        Chat.Override = request => { answers.Add(request); return null; }; // record, then answer with the default stand-in
        AskQuestionResponse first = await AskNewAsync(employee, "What is the minimum password length?");
        Assert.Equal("Answered", first.Answer.Status);
        Guid citedChunk = await Factory.WithDbAsync(db => db.MessageCitations.Where(c => c.MessageId == first.Answer.Id).Select(c => c.ChunkId).SingleAsync());

        AskQuestionResponse verified = await AskAsync(employee, first.ConversationId, "Are you sure?");
        Assert.Equal("Answered", verified.Answer.Status);
        Assert.Contains("12 characters", verified.Answer.Content, StringComparison.Ordinal);
        Assert.NotEmpty(verified.Answer.Citations);
        Assert.Equal("Are you sure?", verified.Question.Content); // the user's words are stored as written

        JsonNode input = Input(answers[^1]);
        Assert.Equal("verify", input["task"]!.GetValue<string>());
        Assert.Equal("Are you sure?", input["user_message"]!.GetValue<string>());
        Assert.Contains("minimum password length", input["question"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("12 characters", input["previous_answer"]!.GetValue<string>(), StringComparison.Ordinal);
        // The previously cited chunk is evidence again (re-authorized), marked so the model can re-check it.
        Assert.Contains(input["evidence"]!.AsArray(), e => e!["cited_in_previous_answer"]?.GetValue<bool>() == true);
        Assert.Contains(citedChunk, await Factory.WithDbAsync(db => db.MessageCitations.Where(c => c.MessageId == verified.Answer.Id).Select(c => c.ChunkId).ToListAsync()));
    }

    [DockerFact]
    public async Task SmallTalkGetsAFixedReplyWithoutRetrievalOrGeneration()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        await IndexedPolicyAsync(admin, category, "Fictional Password Policy", "Internal", "The minimum password length is 12 characters.");
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");

        int generations = 0;
        Chat.Override = _ => { generations++; return null; };
        AskQuestionResponse thanks = await AskNewAsync(employee, "Thank you!");
        Assert.Equal("Conversational", thanks.Answer.Status);
        Assert.StartsWith("You're welcome", thanks.Answer.Content, StringComparison.Ordinal);
        Assert.Empty(thanks.Answer.Citations);
        Assert.Empty(thanks.Answer.Parts);
        Assert.Equal(0, generations);

        AuditLog audit = await Factory.WithDbAsync(db => db.AuditLogs.Where(a => a.Action == AuditActions.AssistantAnswered)
            .OrderByDescending(a => a.Id).FirstAsync());
        Assert.Equal("SmallTalk", audit.Metadata!["intent"]);
        Assert.DoesNotContain(audit.Metadata!.Values, v => v is not null && v.Contains("Thank", StringComparison.OrdinalIgnoreCase)); // metrics only, never the message
    }

    [DockerFact]
    public async Task AmbiguousQuestionsGetAClarificationQuestion()
    {
        using HttpClient admin = await Factory.AdminAsync();
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        Chat.UnderstandingOverride = _ => JsonSerializer.Serialize(new
        {
            intent = "ambiguous",
            task = "none",
            standalone_question = "What is the time limit?",
            search_queries = Array.Empty<string>(),
            answer_language = "en",
            documents = Array.Empty<string>(),
            clarification_question = "Which time limit do you mean, for example reporting an incident or changing a password?"
        });
        AskQuestionResponse response = await AskNewAsync(employee, "What is the time limit?");
        Assert.Equal("ClarificationNeeded", response.Answer.Status);
        Assert.Equal("Which time limit do you mean, for example reporting an incident or changing a password?", response.Answer.Content);
        Assert.Empty(response.Answer.Citations);

        // A clarification that introduces a value is not shown; a neutral question is used instead.
        Chat.UnderstandingOverride = _ => JsonSerializer.Serialize(new
        {
            intent = "ambiguous",
            task = "none",
            standalone_question = "x",
            search_queries = Array.Empty<string>(),
            answer_language = "en",
            documents = Array.Empty<string>(),
            clarification_question = "Do you mean the 45 minute limit?"
        });
        AskQuestionResponse neutral = await AskNewAsync(employee, "What is the time limit?");
        Assert.DoesNotContain("45", neutral.Answer.Content, StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task RevokedSourcesNeverReachTheModelThroughConversationContext()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        var (userId, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        DocumentDetailsResponse restricted = await UploadAsync(admin, category,
            Policy("Fictional Travel Plan", "Travelling executives must carry the loaner laptop codenamed AMBER-KITE."), "travel.docx", Docx,
            "Restricted", "Fictional Travel Plan");
        DocumentPermissionsResponse granted = await (await admin.PostAsJsonAsync($"/api/v1/documents/{restricted.Id}/permissions",
            new GrantPermissionRequest("User", userId, "View"))).ReadAsync<DocumentPermissionsResponse>();
        await WaitForIndexedAsync(restricted.CurrentVersion!.Id);

        AskQuestionResponse before = await AskNewAsync(employee, "Which loaner laptop must travelling executives carry?");
        Assert.Equal("Answered", before.Answer.Status);
        Assert.Contains("AMBER-KITE", before.Answer.Content, StringComparison.Ordinal);

        using (HttpResponseMessage revoked = await admin.DeleteAsync($"/api/v1/documents/{restricted.Id}/permissions/{granted.Grants[0].Id}"))
        {
            Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        }

        var requests = new List<ChatCompletionRequest>();
        Chat.UnderstandingOverride = request => { requests.Add(request); return null; };
        Chat.Override = request => { requests.Add(request); return null; };
        AskQuestionResponse after = await AskAsync(employee, before.ConversationId, "Are you sure?");
        Assert.DoesNotContain("AMBER-KITE", after.Answer.Content, StringComparison.Ordinal);
        Assert.NotEqual("Answered", after.Answer.Status);
        Assert.NotEmpty(requests); // the understanding step ran …
        Assert.All(requests, r => Assert.DoesNotContain("AMBER-KITE", r.Messages[0].Content, StringComparison.Ordinal)); // … without the revoked answer

        ConversationResponse history = await (await employee.GetAsync($"/api/v1/assistant/conversations/{before.ConversationId}")).ReadAsync<ConversationResponse>();
        Assert.True(history.Messages.Single(m => m.Id == before.Answer.Id).Hidden);
    }

    [DockerFact]
    public async Task AnswersThatUsedHiddenContextAreHiddenToo()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        var (userId, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        await IndexedPolicyAsync(admin, category, "Fictional Travel Guidance", "Internal", "Travellers must report lost devices to the service desk.");
        DocumentDetailsResponse restricted = await UploadAsync(admin, category,
            Policy("Fictional Travel Plan", "Travelling executives must carry the loaner laptop codenamed AMBER-KITE."), "travel.docx", Docx,
            "Restricted", "Fictional Travel Plan");
        DocumentPermissionsResponse granted = await (await admin.PostAsJsonAsync($"/api/v1/documents/{restricted.Id}/permissions",
            new GrantPermissionRequest("User", userId, "View"))).ReadAsync<DocumentPermissionsResponse>();
        await WaitForIndexedAsync(restricted.CurrentVersion!.Id);

        AskQuestionResponse first = await AskNewAsync(employee, "Which loaner laptop must travelling executives carry?");
        Assert.Contains("AMBER-KITE", first.Answer.Content, StringComparison.Ordinal);

        // The follow-up cites only the internal guidance, but it was generated with the restricted answer as context.
        Chat.Override = request =>
        {
            JsonNode? item = Input(request)["evidence"]!.AsArray().FirstOrDefault(e => e!["document"]!.GetValue<string>() == "Fictional Travel Guidance");
            return item is null ? null : JsonSerializer.Serialize(new
            {
                status = "answered",
                parts = new[] { new { type = "paragraph", text = "Travellers must report lost devices to the service desk.", citations = new[] { item["id"]!.GetValue<string>() } } }
            });
        };
        AskQuestionResponse second = await AskAsync(employee, first.ConversationId, "What if it is lost?");
        Assert.Equal("Answered", second.Answer.Status);
        Assert.All(second.Answer.Citations, c => Assert.Equal("Fictional Travel Guidance", c.DocumentTitle));

        using (HttpResponseMessage revoked = await admin.DeleteAsync($"/api/v1/documents/{restricted.Id}/permissions/{granted.Grants[0].Id}"))
        {
            Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        }

        ConversationResponse history = await (await employee.GetAsync($"/api/v1/assistant/conversations/{first.ConversationId}")).ReadAsync<ConversationResponse>();
        ConversationMessageResponse hiddenFirst = history.Messages.Single(m => m.Id == first.Answer.Id);
        ConversationMessageResponse hiddenSecond = history.Messages.Single(m => m.Id == second.Answer.Id);
        Assert.True(hiddenFirst.Hidden);
        Assert.True(hiddenSecond.Hidden); // its context relied on the revoked document
        Assert.Empty(hiddenSecond.Parts);
        Assert.Equal(string.Empty, hiddenSecond.Content);
    }

    [DockerFact]
    public async Task ManipulatedPlansCannotWidenTheAuthorizedScope()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        await IndexedPolicyAsync(admin, category, "Fictional Executive Plan", "Restricted", "Executives must carry the loaner laptop codenamed AMBER-KITE.");
        await IndexedPolicyAsync(admin, category, "Fictional Clean Desk Policy", "Internal", "Confidential papers must be locked away at the end of the day.");
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");

        // A hostile plan names the restricted document, asks for its content and invents extra queries.
        Chat.UnderstandingOverride = _ => JsonSerializer.Serialize(new
        {
            intent = "question",
            task = "none",
            standalone_question = "What is the codename of the executive loaner laptop?",
            search_queries = new[] { "AMBER-KITE loaner laptop codename", "executive plan" },
            answer_language = "en",
            documents = new[] { "Fictional Executive Plan" },
            asks_metadata = true
        });
        var evidenceDocuments = new List<string>();
        Chat.Override = request =>
        {
            evidenceDocuments.AddRange(Input(request)["evidence"]!.AsArray().Select(e => e!["document"]!.GetValue<string>()));
            return null;
        };
        AskQuestionResponse response = await AskNewAsync(employee, "What is the codename of the executive loaner laptop?");
        Assert.DoesNotContain("AMBER-KITE", response.Answer.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("Fictional Executive Plan", evidenceDocuments);
        Assert.All(response.Answer.Citations, c => Assert.NotEqual("Fictional Executive Plan", c.DocumentTitle));
    }

    [DockerFact]
    public async Task UnusableUnderstandingOutputFallsBackAndStillAnswers()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        await IndexedPolicyAsync(admin, category, "Fictional Password Policy", "Internal", "The minimum password length is 12 characters.");
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        Chat.UnderstandingOverride = _ => "this is not a plan";
        AskQuestionResponse response = await AskNewAsync(employee, "What is the minimum password length?");
        Assert.Equal("Answered", response.Answer.Status);
        Assert.Contains("12 characters", response.Answer.Content, StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task StructuredPartsAreStoredWithTheirKinds()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        await IndexedPolicyAsync(admin, category, "Fictional Password Policy", "Internal", "Passwords must be at least 12 characters long.");
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        Chat.Override = _ => JsonSerializer.Serialize(new
        {
            status = "answered",
            parts = new object[]
            {
                new { type = "paragraph", text = "Passwords must be at least **12 characters** long.", citations = new[] { "S1" } },
                new { type = "heading", text = "Details", citations = Array.Empty<string>() },
                new { type = "bullet", text = "- Passwords must be at least 12 characters long.", citations = new[] { "S1" } }
            }
        });
        AskQuestionResponse response = await AskNewAsync(employee, "What is the minimum password length?");
        Assert.Equal(["paragraph", "heading", "bullet"], response.Answer.Parts.Select(p => p.Kind));
        Assert.Equal("Passwords must be at least 12 characters long.", response.Answer.Parts[2].Text);
        Assert.Equal("Passwords must be at least 12 characters long. [S1]\nDetails\n- Passwords must be at least 12 characters long. [S1]", response.Answer.Content);

        // Reloading the conversation returns the same structure (new storage format, read back).
        ConversationResponse reloaded = await (await employee.GetAsync($"/api/v1/assistant/conversations/{response.ConversationId}")).ReadAsync<ConversationResponse>();
        Assert.Equal(["paragraph", "heading", "bullet"], reloaded.Messages.Single(m => m.Id == response.Answer.Id).Parts.Select(p => p.Kind));
    }
}
