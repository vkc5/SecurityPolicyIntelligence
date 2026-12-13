using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Domain.Documents;
using SecurityPolicy.IntegrationTests.Phase2;
using SecurityPolicy.IntegrationTests.Phase3;

namespace SecurityPolicy.IntegrationTests.Phase5;

/// <summary>
/// The Phase 5 migration is additive: rolling it back and applying it again on a database with existing documents
/// keeps every document and version, and existing versions are marked NotScanned (no scan is claimed retroactively).
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class MigrationTests(PostgresServerFixture postgres) : ProcessingTestBase(postgres)
{
    private const string Phase4 = "20261203110957_Phase4PublicationIdentifiersAndOcr";
    private const string Phase5 = "20261204150934_Phase5SecurityAndFeatures";

    protected override bool WorkerEnabled => false;

    [DockerFact]
    public async Task Phase5MigrationRollsBackAndReappliesWithoutLosingData()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid category = await CategoryAsync(admin);
        DocumentDetailsResponse document = await UploadAsync(admin, category, PolicyDocx("Migration"), "migration.docx", Docx, "Internal", "Fictional Migration Policy");
        await UploadVersionAsync(admin, document.Id, PolicyDocx("Migration v2"), "migration-v2.docx", Docx);
        Assert.Contains(Phase5, await Factory.WithDbAsync(db => db.Database.GetAppliedMigrationsAsync()));

        await Factory.WithDbAsync(async db =>
        {
            await db.GetService<IMigrator>().MigrateAsync(Phase4);
            return true;
        });
        Assert.DoesNotContain(Phase5, await Factory.WithDbAsync(db => db.Database.GetAppliedMigrationsAsync()));
        Assert.Equal(0, await Factory.WithDbAsync(db => db.Database.SqlQueryRaw<int>(
            "SELECT count(*)::int AS \"Value\" FROM information_schema.tables WHERE table_name IN ('Notifications','EvaluationRuns','DocumentBookmarks','MfaLoginChallenges')").SingleAsync()));
        Assert.Equal(2, await Factory.WithDbAsync(db => db.Database.SqlQuery<int>(
            $"SELECT count(*)::int AS \"Value\" FROM \"DocumentVersions\" WHERE \"DocumentId\" = {document.Id}").SingleAsync()));

        await Factory.MigrateAsync();
        Assert.Empty(await Factory.WithDbAsync(db => db.Database.GetPendingMigrationsAsync()));
        List<MalwareScanStatus> statuses = await Factory.WithDbAsync(db => db.DocumentVersions.Where(v => v.DocumentId == document.Id)
            .Select(v => v.MalwareScanStatus).ToListAsync());
        Assert.Equal([MalwareScanStatus.NotScanned, MalwareScanStatus.NotScanned], statuses);
        Assert.Equal(1, await Factory.WithDbAsync(db => db.Documents.CountAsync(d => d.Id == document.Id)));
        Assert.False(await Factory.WithDbAsync(db => Task.FromResult(db.Database.HasPendingModelChanges())));
    }
}
