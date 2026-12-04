using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.IntegrationTests.Phase2;

namespace SecurityPolicy.IntegrationTests.Phase4;

/// <summary>
/// Permanent deletion of archived documents: only administrators, only archived documents, typed title confirmation;
/// everything derived from the document is removed in one transaction (including assistant answers that cited it or
/// used such an answer as context), stored files are deleted, and the audit keeps metadata only.
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class DocumentDeletionTests(PostgresServerFixture postgres) : Phase4TestBase(postgres)
{
    private const string Title = "Fictional Visitor Policy";

    private static Task<HttpResponseMessage> DeleteAsync(HttpClient client, Guid id, string confirm) =>
        client.PostAsJsonAsync($"/api/v1/documents/{id}/delete", new DeleteDocumentRequest(confirm));

    private Task<int> RowsAsync(Guid id) => Factory.WithDbAsync(async db =>
        await db.DocumentVersions.CountAsync(v => v.DocumentId == id) + await db.DocumentChunks.CountAsync(c => c.DocumentId == id) +
        await db.ChunkEmbeddings.CountAsync(e => e.DocumentId == id) + await db.EmbeddingJobs.CountAsync(j => j.DocumentId == id) +
        await db.ProcessingJobs.CountAsync(j => j.DocumentId == id) + await db.ProcessingResults.CountAsync(r => r.DocumentId == id) +
        await db.DocumentPermissions.CountAsync(p => p.DocumentId == id) + await db.MessageCitations.CountAsync(c => c.DocumentId == id) +
        await db.Documents.CountAsync(d => d.Id == id));

    [DockerFact]
    public async Task OnlyArchivedDocumentsCanBeDeletedAndOnlyWithTheExactTitle()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse document = await IndexedPolicyAsync(admin, category, Title, "Internal", "Visitors must wear a badge at all times.");
        int before = await RowsAsync(document.Id);

        DocumentDeletionImpactResponse active = await (await admin.GetAsync($"/api/v1/documents/{document.Id}/deletion-impact")).ReadAsync<DocumentDeletionImpactResponse>();
        Assert.False(active.CanDelete);
        Assert.Contains("archived", active.BlockedReason!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.Conflict, (await DeleteAsync(admin, document.Id, Title)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/v1/documents/{document.Id}/archive", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await DeleteAsync(admin, document.Id, "fictional visitor policy")).StatusCode); // exact title only
        Assert.Equal(HttpStatusCode.BadRequest, (await DeleteAsync(admin, document.Id, string.Empty)).StatusCode);

        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        Assert.Equal(HttpStatusCode.Forbidden, (await employee.GetAsync($"/api/v1/documents/{document.Id}/deletion-impact")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await DeleteAsync(employee, document.Id, Title)).StatusCode);
        Assert.Equal(before, await RowsAsync(document.Id)); // nothing was removed by any refused request
        Assert.Equal(HttpStatusCode.NotFound, (await DeleteAsync(admin, Guid.NewGuid(), Title)).StatusCode);
    }

    [DockerFact]
    public async Task DeletionRemovesEverythingDerivedFromTheDocumentIncludingFilesAndAnswers()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        await IndexedPolicyAsync(admin, category, "Fictional Desk Policy", "Internal", "Desks must be cleared at the end of every working day.");
        DocumentDetailsResponse document = await IndexedPolicyAsync(admin, category, Title, "Internal", "Visitors must wear a badge at all times.");
        DocumentDetailsResponse v2 = await UploadVersionAsync(admin, document.Id, Policy(Title, "Visitors must wear a visible badge at all times."),
            "visitors-v2.docx", Docx);
        await WaitForIndexedAsync(v2.CurrentVersion!.Id);
        var (userId, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/v1/documents/{document.Id}/permissions",
            new GrantPermissionRequest("User", userId, "Download"))).StatusCode);
        string[] filesBefore = Directory.GetFiles(Factory.StorageRoot, "*", SearchOption.AllDirectories);

        AskQuestionResponse cited = await AskNewAsync(employee, "Must visitors wear a visible badge at all times?");
        Assert.Equal("Answered", cited.Answer.Status);
        Assert.Contains(cited.Answer.Citations, c => c.DocumentTitle == Title);
        // A follow-up that cites only the other policy but used the first answer as conversation context.
        Chat.Override = request =>
        {
            string content = request.Messages[0].Content;
            JsonNode input = JsonNode.Parse(content[(content.IndexOf('\n', StringComparison.Ordinal) + 1)..])!;
            JsonNode? item = input["evidence"]!.AsArray().FirstOrDefault(e => e!["document"]!.GetValue<string>() == "Fictional Desk Policy");
            return item is null ? null : JsonSerializer.Serialize(new
            {
                status = "answered",
                parts = new[] { new { type = "paragraph", text = "Desks must be cleared at the end of every working day.", citations = new[] { item["id"]!.GetValue<string>() } } }
            });
        };
        AskQuestionResponse context = await AskAsync(employee, cited.ConversationId, "And desks?");
        Chat.Override = null;
        Assert.All(context.Answer.Citations, c => Assert.Equal("Fictional Desk Policy", c.DocumentTitle));
        AskQuestionResponse unrelated = await AskNewAsync(employee, "Must desks be cleared at the end of every working day?");

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/v1/documents/{document.Id}/archive", null)).StatusCode);
        DocumentDeletionImpactResponse impact = await (await admin.GetAsync($"/api/v1/documents/{document.Id}/deletion-impact")).ReadAsync<DocumentDeletionImpactResponse>();
        Assert.True(impact.CanDelete);
        Assert.Equal(2, impact.Versions);
        Assert.Equal(2, impact.AnswersRemoved);
        Assert.Equal(1, impact.ConversationsAffected);
        Assert.Equal(1, impact.Permissions);

        DocumentDeletedResponse deleted = await (await DeleteAsync(admin, document.Id, "  " + Title + " ")).ReadAsync<DocumentDeletedResponse>();
        Assert.Equal(2, deleted.VersionsDeleted);
        Assert.Equal(2, deleted.AnswersRemoved);
        Assert.Equal(2, deleted.FilesDeleted);
        Assert.Equal(0, deleted.FilesNotDeleted);

        Assert.Equal(0, await RowsAsync(document.Id));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/v1/documents/{document.Id}")).StatusCode);
        Assert.Equal(filesBefore.Length - 2, Directory.GetFiles(Factory.StorageRoot, "*", SearchOption.AllDirectories).Length);

        // The conversation stays; both derived answers are replaced by the notice, with no parts or citations.
        ConversationResponse conversation = await (await employee.GetAsync($"/api/v1/assistant/conversations/{cited.ConversationId}")).ReadAsync<ConversationResponse>();
        foreach (Guid answerId in new[] { cited.Answer.Id, context.Answer.Id })
        {
            ConversationMessageResponse answer = conversation.Messages.Single(m => m.Id == answerId);
            Assert.Equal(ConversationMessage.RemovedForDeletedSourceText, answer.Content);
            Assert.Empty(answer.Parts);
            Assert.Empty(answer.Citations);
            Assert.False(answer.Hidden);
        }

        // An answer from another document in another conversation is untouched; the other document still works.
        ConversationResponse other = await (await employee.GetAsync($"/api/v1/assistant/conversations/{unrelated.ConversationId}")).ReadAsync<ConversationResponse>();
        Assert.NotEmpty(other.Messages.Single(m => m.Id == unrelated.Answer.Id).Citations);
        Assert.Equal("Answered", (await AskNewAsync(employee, "Must desks be cleared at the end of every working day?")).Answer.Status);

        AuditLog audit = await Factory.WithDbAsync(db => db.AuditLogs.SingleAsync(a => a.Action == AuditActions.DocumentDeleted));
        Assert.Equal(document.Id.ToString(), audit.EntityId);
        Assert.Equal(Title, audit.Metadata!["title"]);
        Assert.DoesNotContain(audit.Metadata.Values, v => v is not null && v.Contains("badge", StringComparison.OrdinalIgnoreCase)); // no content
    }
}
