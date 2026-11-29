using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using SecurityPolicy.Api.Bootstrap;
using SecurityPolicy.Application.Users;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Identity;

namespace SecurityPolicy.IntegrationTests.Phase2;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class BootstrapTests(PostgresServerFixture postgres) : IAsyncLifetime
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "spi-tests", Guid.NewGuid().ToString("N"));
    private string connection = string.Empty;
    private PortalApiFactory factory = null!;

    public async Task InitializeAsync()
    {
        connection = await postgres.CreateDatabaseAsync();
        factory = new PortalApiFactory(connection);
        await factory.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        await factory.DisposeAsync();
        TestFolders.TryDelete(scratch);
    }

    [DockerFact]
    public async Task BootstrapIsIdempotentAndNeverResetsAnExistingPassword()
    {
        BootstrapResult first = await factory.BootstrapAsync("first.admin@example.test", Api.Password);
        Assert.Equal(BootstrapOutcome.Created, first.Outcome);

        BootstrapResult again = await factory.BootstrapAsync("first.admin@example.test", Api.OtherPassword);
        Assert.Equal(BootstrapOutcome.AlreadyExists, again.Outcome);
        await factory.LoginAsync("first.admin@example.test", Api.Password);

        BootstrapResult second = await factory.BootstrapAsync("second.admin@example.test", Api.Password);
        Assert.Equal(BootstrapOutcome.Rejected, second.Outcome);
        Assert.Equal(1, await factory.WithDbAsync(db => db.Users.CountAsync()));
        Assert.True(await factory.WithDbAsync(db => db.AuditLogs.AnyAsync(a => a.Action == AuditActions.AdministratorBootstrapped)));
    }

    [DockerFact]
    public async Task BootstrapRejectsWeakPasswordsInvalidEmailsAndPrivilegeEscalation()
    {
        Assert.Equal(BootstrapOutcome.Rejected, (await factory.BootstrapAsync("weak@example.test", "password")).Outcome);
        Assert.Equal(BootstrapOutcome.Rejected, (await factory.BootstrapAsync("not-an-email", Api.Password)).Outcome);
        Assert.Equal(0, await factory.WithDbAsync(db => db.Users.CountAsync()));

        using HttpClient admin = await factory.AdminAsync();
        await factory.CreateActiveUserAsync(admin, "employee@example.test");
        BootstrapResult promote = await factory.BootstrapAsync("employee@example.test", Api.Password);
        Assert.Equal(BootstrapOutcome.Rejected, promote.Outcome);
        Assert.False(await factory.WithDbAsync(db => (
            from u in db.Users
            join ur in db.UserRoles on u.Id equals ur.UserId
            join r in db.Roles on ur.RoleId equals r.Id
            where u.Email == "employee@example.test" && r.Name == SystemRoles.Administrator
            select u).AnyAsync()));
    }

    [DockerFact]
    public async Task CommandLineBootstrapReadsPasswordFromStdinAndVerifiesTheResult()
    {
        var (code, output, error) = await RunCommandAsync(["--email", "cli.admin@example.test", "--password-stdin"], Api.Password + "\n");
        Assert.Equal(0, code);
        Assert.Contains("CREATED", output, StringComparison.Ordinal);
        Assert.Contains("VERIFIED", output, StringComparison.Ordinal);
        Assert.DoesNotContain(Api.Password, output + error, StringComparison.Ordinal);

        var (rerun, rerunOutput, _) = await RunCommandAsync(["--email", "cli.admin@example.test", "--password-stdin"], Api.OtherPassword + "\n");
        Assert.Equal(0, rerun);
        Assert.Contains("NO CHANGE", rerunOutput, StringComparison.Ordinal);
        await factory.LoginAsync("cli.admin@example.test", Api.Password);
    }

    [DockerFact]
    public async Task CommandLineRejectsPasswordArgumentsAndReportsRuleFailures()
    {
        var (argCode, _, argError) = await RunCommandAsync(["--email", "x@example.test", "--password", Api.Password], string.Empty);
        Assert.Equal(2, argCode);
        Assert.Contains("never accepted as arguments", argError, StringComparison.Ordinal);

        var (weakCode, _, weakError) = await RunCommandAsync(["--email", "x@example.test", "--password-stdin"], "short\n");
        Assert.Equal(4, weakCode);
        Assert.Contains("password does not meet the policy", weakError, StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task DevelopmentEnvironmentRegistersUserSecretsAndProductionDoesNot()
    {
        // Development: the User Secrets provider is part of the configuration pipeline (the previous failure mode
        // was a command run outside Development, where secrets silently were not loaded).
        var (devCode, devOutput, _) = await RunCommandAsync(["--check-only"], string.Empty, "Development");
        Assert.Equal(0, devCode);
        Assert.Contains("User Secrets source:      registered", devOutput, StringComparison.Ordinal);
        Assert.Contains("Pending migrations:       none", devOutput, StringComparison.Ordinal);

        // Production without a connection string: fails fast with an actionable explanation, touching no database.
        var (prodCode, prodOutput, prodError) = await RunCommandAsync(["--check-only"], string.Empty, "Production", connectionOverride: "");
        Assert.Equal(3, prodCode);
        Assert.Contains("NOT registered", prodOutput, StringComparison.Ordinal);
        Assert.Contains("'Development'", prodError, StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task UnmigratedDatabaseIsReportedBeforeAnyAccountIsCreated()
    {
        string empty = await postgres.CreateDatabaseAsync();
        var (code, _, error) = await RunCommandAsync(["--email", "a@example.test", "--password-stdin"], Api.Password + "\n", connectionOverride: empty);
        Assert.Equal(3, code);
        Assert.Contains("Apply migrations first", error, StringComparison.Ordinal);
    }

    private async Task<(int Code, string Output, string Error)> RunCommandAsync(string[] args, string stdin,
        string environment = "Testing", string? connectionOverride = null)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        int code = await BootstrapCommand.RunAsync(args, new StringReader(stdin), output, error, builder =>
        {
            // Always point at the isolated test database, never the developer's database.
            builder.Configuration["ConnectionStrings:Database"] = connectionOverride ?? connection;
            builder.Configuration["DataProtection:KeysPath"] = Path.Combine(scratch, "keys");
            builder.Configuration["DocumentStorage:RootPath"] = Path.Combine(scratch, "documents");
            builder.Configuration["App:PublicBaseUrl"] = "https://localhost:7001";
        }, environment);
        return (code, output.ToString(), error.ToString());
    }
}
