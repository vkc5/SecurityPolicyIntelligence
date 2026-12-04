using Microsoft.EntityFrameworkCore;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Domain.Processing;
using SecurityPolicy.IntegrationTests.Phase2;
using SecurityPolicy.Tests.Shared;
using static SecurityPolicy.Tests.Shared.TestDocuments;

namespace SecurityPolicy.IntegrationTests.Phase3;

/// <summary>
/// Documents with supplementary-plane characters (mathematical letters, emoji) are processed and their chunks are
/// accepted by CK_DocumentChunks_Text (PostgreSQL counts code points). Before the fix these documents failed with
/// DatabaseFailure after every attempt.
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class SupplementaryCharacterTests(PostgresServerFixture postgres) : ProcessingTestBase(postgres)
{
    [DockerFact]
    public async Task DocumentsWithMathematicalLettersAreProcessedAndStoredExactly()
    {
        using HttpClient admin = await Factory.AdminAsync();
        const string formula = "The pseudonym is computed as 𝑃 = 𝐻(𝑘, 𝑥) with a secret key 𝑘 🔒.";
        DocumentDetailsResponse document = await UploadAsync(admin, await CategoryAsync(admin),
            TestDocuments.Docx(DH1("Fictional Pseudonymisation Note"), DP(formula)), "formula.docx", Docx, title: "Fictional Pseudonymisation Note");

        DocumentProcessingJob job = await WaitForTerminalAsync(document.CurrentVersion!.Id);
        Assert.Equal(ProcessingJobStatus.Completed, job.Status);

        DocumentChunk chunk = await Factory.WithDbAsync(db => db.DocumentChunks.SingleAsync(c => c.Text.Contains(formula)));
        Assert.Equal(chunk.Text.EnumerateRunes().Count(), chunk.CharacterCount);
        Assert.True(chunk.CharacterCount < chunk.Text.Length); // supplementary characters are present
        Assert.Contains(formula, chunk.Text, StringComparison.Ordinal); // stored exactly, nothing altered
    }
}
