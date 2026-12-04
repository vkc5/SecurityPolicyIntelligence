using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using SecurityPolicy.Application.Ai;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.IntegrationTests.Phase2;
using SecurityPolicy.Tests.Shared;

namespace SecurityPolicy.IntegrationTests.Phase4;

/// <summary>
/// Publication identifiers end to end: administrator metadata, search, recognition in questions (focus on the requested
/// publication, other revisions, unavailable and restricted publications) and the validator. Fictional publications
/// in a made-up "SP 900" series; deterministic test providers.
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class PublicationIdentifierTests(PostgresServerFixture postgres) : Phase4TestBase(postgres)
{
    private static JsonNode Input(ChatCompletionRequest request)
    {
        string content = request.Messages[0].Content;
        return JsonNode.Parse(content[(content.IndexOf('\n', StringComparison.Ordinal) + 1)..])!;
    }

    private static async Task<DocumentDetailsResponse> SetIdentifiersAsync(HttpClient admin, DocumentDetailsResponse d, string? identifier, params string[] alternatives)
    {
        using HttpResponseMessage response = await admin.PutAsJsonAsync($"/api/v1/documents/{d.Id}",
            new UpdateDocumentRequest(d.Title, d.Description, d.CategoryId, d.Classification, identifier, alternatives));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<DocumentDetailsResponse>())!;
    }

    [DockerFact]
    public async Task AdministratorsManageIdentifiersAndTheLibrarySearchesThem()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse guide = await IndexedPolicyAsync(admin, category, "Fictional Incident Handling Guide", "Internal",
            "Incident handling has four phases: prepare, detect, respond and recover.");

        DocumentDetailsResponse updated = await SetIdentifiersAsync(admin, guide, " SP 900-61 Rev. 3 ", "SP 900-61r3", "sp 900-61r3", "");
        Assert.Equal("SP 900-61 Rev. 3", updated.PublicationIdentifier);
        Assert.Equal(["SP 900-61r3"], updated.AlternativeIdentifiers);

        var found = await (await admin.GetAsync("/api/v1/documents?search=900-61r3")).ReadAsync<PagedResponse<DocumentSummaryResponse>>();
        Assert.Equal("SP 900-61 Rev. 3", Assert.Single(found.Items).PublicationIdentifier);

        using HttpResponseMessage tooMany = await admin.PutAsJsonAsync($"/api/v1/documents/{guide.Id}",
            new UpdateDocumentRequest(guide.Title, null, guide.CategoryId, guide.Classification, "SP 900-61", [.. Enumerable.Range(1, 11).Select(i => $"Alias {i}")]));
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);

        AuditLog audit = await Factory.WithDbAsync(db => db.AuditLogs.Where(a => a.Action == AuditActions.DocumentUpdated).OrderByDescending(a => a.Id).FirstAsync());
        Assert.Contains("publicationIdentifier", audit.Metadata!["changed"], StringComparison.Ordinal);

        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        using HttpResponseMessage forbidden = await employee.PutAsJsonAsync($"/api/v1/documents/{guide.Id}",
            new UpdateDocumentRequest(guide.Title, null, guide.CategoryId, guide.Classification, "SP 900-99"));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [DockerFact]
    public async Task TheRequestedPublicationIsPreferredOverDocumentsThatOnlyMentionIt()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse guide = await IndexedPolicyAsync(admin, category, "Fictional Incident Handling Guide", "Internal",
            "Incident handling has four phases: prepare, detect, respond and recover.");
        await IndexedPolicyAsync(admin, category, "Fictional Malware Handbook", "Internal",
            "The older SP 900-61 edition described six incident handling phases, according to this handbook.");
        await SetIdentifiersAsync(admin, guide, "SP 900-61 Rev. 3", "SP 900-61r3");
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");

        var requests = new List<ChatCompletionRequest>();
        Chat.Override = request => { requests.Add(request); return null; };
        AskQuestionResponse answer = await AskNewAsync(employee, "What phases does SP 900-61 describe for incident handling?");

        JsonNode input = Input(requests[^1]);
        Assert.Contains("SP 900-61", input["requested_publications"]![0]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("Fictional Incident Handling Guide", input["requested_publications"]![0]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("Fictional Incident Handling Guide", input["evidence"]![0]!["document"]!.GetValue<string>());
        Assert.Equal("SP 900-61 Rev. 3", input["evidence"]![0]!["publication"]!.GetValue<string>());
        Assert.Equal("Answered", answer.Answer.Status);
        Assert.Contains(answer.Answer.Citations, c => c.DocumentTitle == "Fictional Incident Handling Guide" && c.PublicationIdentifier == "SP 900-61 Rev. 3");

        // Asking for another revision: the answer comes from the edition held, with a fixed note first.
        AskQuestionResponse older = await AskNewAsync(employee, "What phases did SP 900-61 Rev. 2 describe for incident handling?");
        Assert.StartsWith("Note: you asked about SP 900-61 Rev. 2. The library holds SP 900-61 Rev. 3", older.Answer.Content, StringComparison.Ordinal);
        Assert.Contains("do not describe revision 2", Input(requests[^1])["requested_publications"]![0]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task UnavailableAndRestrictedPublicationsAreNotAnsweredFromOtherDocuments()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse restricted = await IndexedPolicyAsync(admin, category, "Fictional Contractor Data Requirements", "Restricted",
            "Contractor laptops must use full disk encryption with keys of at least 256 bits.");
        await SetIdentifiersAsync(admin, restricted, "SP 900-171 Rev. 3");
        await IndexedPolicyAsync(admin, category, "Fictional Supplier Briefing", "Internal",
            "Suppliers should read SP 900-171 for contractor requirements; this briefing does not repeat them.");
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");

        int generations = 0;
        Chat.Override = _ => { generations++; return null; };
        AskQuestionResponse unknown = await AskNewAsync(employee, "What does SP 900-999 say about quantum firewalls?");
        Assert.Equal("InsufficientEvidence", unknown.Answer.Status);
        Assert.StartsWith("No document identified as “SP 900-999” is available to you", unknown.Answer.Content, StringComparison.Ordinal);
        Assert.Empty(unknown.Answer.Citations);

        // The employee cannot read the restricted publication: same reply, nothing about it is revealed, and the
        // briefing that merely mentions it is not used as a substitute.
        AskQuestionResponse hidden = await AskNewAsync(employee, "What does SP 900-171 require for contractor laptops?");
        Assert.Equal("InsufficientEvidence", hidden.Answer.Status);
        Assert.StartsWith("No document identified as “SP 900-171” is available to you", hidden.Answer.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("256", hidden.Answer.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("Fictional Contractor Data Requirements", hidden.Answer.Content, StringComparison.Ordinal);
        Assert.Empty(hidden.Answer.Citations);
        Assert.Equal(0, generations);

        // The administrator can read it: the question is answered from the restricted publication.
        AskQuestionResponse allowed = await AskNewAsync(admin, "What does SP 900-171 require for contractor laptops?");
        Assert.Equal("Answered", allowed.Answer.Status);
        Assert.Contains(allowed.Answer.Citations, c => c.DocumentTitle == "Fictional Contractor Data Requirements");
    }

    [DockerFact]
    public async Task SimplifyingAReplyThatFoundNothingDoesNotStartANewUnrelatedAnswer()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        await IndexedPolicyAsync(admin, category, "Fictional Password Policy", "Internal", "The minimum password length is 12 characters.");
        var (_, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");

        Chat.Override = request => request.Messages[0].Content.Contains("\"question\"", StringComparison.Ordinal)
            ? """{"status":"insufficient_evidence","parts":[],"message":"I could not find anything about badge colours."}"""
            : null;
        AskQuestionResponse first = await AskNewAsync(employee, "Which badge colour do visitors wear?");
        Assert.Equal("InsufficientEvidence", first.Answer.Status);

        int generations = 0;
        Chat.Override = _ => { generations++; return null; };
        AskQuestionResponse simpler = await AskAsync(employee, first.ConversationId, "Explain that more simply");
        Assert.Equal("InsufficientEvidence", simpler.Answer.Status);
        Assert.StartsWith("My previous reply did not find supporting information", simpler.Answer.Content, StringComparison.Ordinal);
        Assert.Equal(0, generations);
    }
}
