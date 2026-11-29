using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Identity;

namespace SecurityPolicy.IntegrationTests.Phase2;

/// <summary>Base for tests needing a real API over a private, freshly migrated database.</summary>
public abstract class Phase2Test(PostgresServerFixture postgres) : IAsyncLifetime
{
    protected PortalApiFactory Factory { get; private set; } = null!;

    protected virtual void Configure(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder) { }

    public async Task InitializeAsync()
    {
        string connection = await postgres.CreateDatabaseAsync();
        Factory = new PortalApiFactory(connection, Configure);
        await Factory.MigrateAsync();
    }

    public virtual async Task DisposeAsync() => await Factory.DisposeAsync();
}

[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class AuthenticationTests(PostgresServerFixture postgres) : Phase2Test(postgres)
{
    private const string Admin = "admin@example.test";

    [DockerFact]
    public async Task LoginIssuesSessionThatAuthenticatesApiRequests()
    {
        await Factory.BootstrapAsync(Admin, Api.Password);
        LoginResponse login = await Factory.LoginAsync(Admin);

        Assert.True(login.SessionToken.Length >= 40);
        Assert.Contains(SystemRoles.Administrator, login.User.Roles);
        using HttpClient client = Factory.Client(login.SessionToken);
        CurrentUserResponse session = await (await client.GetAsync("/api/v1/auth/session")).ReadAsync<CurrentUserResponse>();
        Assert.Equal(Admin, session.Email);

        // Only the SHA-256 digest of the token is persisted, never the token itself.
        byte[][] hashes = await Factory.WithDbAsync(db => db.UserSessions.Select(s => s.TokenHash).ToArrayAsync());
        byte[] expected = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(login.SessionToken));
        Assert.Contains(hashes, h => h.AsSpan().SequenceEqual(expected));
    }

    [DockerFact]
    public async Task UnknownAccountAndWrongPasswordReturnTheSameGenericFailure()
    {
        await Factory.BootstrapAsync(Admin, Api.Password);
        using HttpClient client = Factory.Client();
        using HttpResponseMessage unknown = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest("nobody@example.test", Api.Password));
        using HttpResponseMessage wrong = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(Admin, "Wrong-Password-1!"));

        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(Normalize(await unknown.Content.ReadAsStringAsync()), Normalize(await wrong.Content.ReadAsStringAsync()));
        Assert.Equal(ErrorCodes.InvalidCredentials, await wrong.ProblemCodeAsync());

        var failures = await Factory.WithDbAsync(db => db.AuditLogs.Where(a => a.Action == AuditActions.LoginFailed).ToListAsync());
        Assert.Equal(2, failures.Count);
        Assert.Contains(failures, f => f.Metadata!["reason"] == "unknown_account");
        Assert.Contains(failures, f => f.Metadata!["reason"] == "wrong_password");
        Assert.DoesNotContain(failures, f => f.Metadata!.Values.Any(v => v is not null && v.Contains("Wrong-Password", StringComparison.Ordinal)));
    }

    [DockerFact]
    public async Task RepeatedFailuresLockTheAccountEvenForTheCorrectPassword()
    {
        await Factory.BootstrapAsync(Admin, Api.Password);
        using HttpClient client = Factory.Client();
        for (int i = 0; i < 5; i++)
        {
            using HttpResponseMessage failed = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(Admin, "Wrong-Password-1!"));
            Assert.Equal(HttpStatusCode.Unauthorized, failed.StatusCode);
        }

        using HttpResponseMessage locked = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(Admin, Api.Password));
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        Assert.True(await Factory.WithDbAsync(db => db.Users.AnyAsync(u => u.Email == Admin && u.LockoutEnd > DateTimeOffset.UtcNow)));
        Assert.True(await Factory.WithDbAsync(db => db.AuditLogs.AnyAsync(a => a.Action == AuditActions.LoginFailed && a.Outcome == AuditOutcome.Denied)));
    }

    [DockerFact]
    public async Task LogoutRevokesTheSession()
    {
        await Factory.BootstrapAsync(Admin, Api.Password);
        using HttpClient client = Factory.Client((await Factory.LoginAsync(Admin)).SessionToken);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/v1/auth/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/auth/session")).StatusCode);
        Assert.True(await Factory.WithDbAsync(db => db.AuditLogs.AnyAsync(a => a.Action == AuditActions.Logout)));
    }

    [DockerFact]
    public async Task ExpiredAndIdleSessionsAreRejected()
    {
        await Factory.BootstrapAsync(Admin, Api.Password);
        using HttpClient absolute = Factory.Client((await Factory.LoginAsync(Admin)).SessionToken);
        await Factory.WithDbAsync(db => db.Database.ExecuteSqlRawAsync(
            "UPDATE \"UserSessions\" SET \"ExpiresAtUtc\" = now() - interval '1 minute'"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await absolute.GetAsync("/api/v1/auth/session")).StatusCode);

        using HttpClient idle = Factory.Client((await Factory.LoginAsync(Admin)).SessionToken);
        await Factory.WithDbAsync(db => db.Database.ExecuteSqlRawAsync(
            "UPDATE \"UserSessions\" SET \"LastSeenAtUtc\" = now() - interval '31 minutes' WHERE \"ExpiresAtUtc\" > now()"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await idle.GetAsync("/api/v1/auth/session")).StatusCode);
    }

    [DockerFact]
    public async Task PasswordChangeRevokesOtherSessionsAndIssuesAFreshOne()
    {
        await Factory.BootstrapAsync(Admin, Api.Password);
        using HttpClient other = Factory.Client((await Factory.LoginAsync(Admin)).SessionToken);
        using HttpClient current = Factory.Client((await Factory.LoginAsync(Admin)).SessionToken);

        using HttpResponseMessage wrongCurrent = await current.PostAsJsonAsync("/api/v1/profile/change-password",
            new ChangePasswordRequest("Not-The-Password-1!", Api.OtherPassword));
        Assert.Equal(HttpStatusCode.BadRequest, wrongCurrent.StatusCode);

        using HttpResponseMessage weak = await current.PostAsJsonAsync("/api/v1/profile/change-password", new ChangePasswordRequest(Api.Password, "short"));
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);

        using HttpResponseMessage changed = await current.PostAsJsonAsync("/api/v1/profile/change-password",
            new ChangePasswordRequest(Api.Password, Api.OtherPassword));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        ChangePasswordResponse fresh = await changed.ReadAsync<ChangePasswordResponse>();

        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/v1/auth/session")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await current.GetAsync("/api/v1/auth/session")).StatusCode);
        using HttpClient renewed = Factory.Client(fresh.SessionToken);
        Assert.Equal(HttpStatusCode.OK, (await renewed.GetAsync("/api/v1/auth/session")).StatusCode);
        await Factory.LoginAsync(Admin, Api.OtherPassword);
        await Factory.Email.WaitForAsync(Admin, "password-changed");
    }

    [DockerFact]
    public async Task AnonymousForgedAndMalformedCredentialsAreRejected()
    {
        await Factory.BootstrapAsync(Admin, Api.Password);
        Guid adminId = await Factory.WithDbAsync(db => db.Users.Select(u => u.Id).SingleAsync());
        using HttpClient client = Factory.Client();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/users")).StatusCode);

        // Identity headers are never trusted.
        using var forged = new HttpRequestMessage(HttpMethod.Get, "/api/v1/users");
        forged.Headers.Add("X-User-Id", adminId.ToString());
        forged.Headers.Add("X-User-Role", "Administrator");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(forged)).StatusCode);

        using HttpClient bogus = Factory.Client("not-a-real-session-token-but-long-enough-to-check-0123456789");
        using HttpResponseMessage rejected = await bogus.GetAsync("/api/v1/profile");
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType?.MediaType);

        // Health remains public.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
    }

    private static string Normalize(string problemJson) =>
        System.Text.RegularExpressions.Regex.Replace(problemJson, "\"traceId\":\"[^\"]*\"", string.Empty);
}

[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class LoginRateLimitTests(PostgresServerFixture postgres) : Phase2Test(postgres)
{
    protected override void Configure(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder) =>
        builder.UseSetting("RateLimiting:LoginPermitsPerMinute", "3");

    [DockerFact]
    public async Task LoginEndpointIsRateLimited()
    {
        using HttpClient client = Factory.Client();
        var statuses = new List<HttpStatusCode>();
        for (int i = 0; i < 4; i++)
        {
            using HttpResponseMessage response = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest("x@example.test", "Whatever-Pass-1!"));
            statuses.Add(response.StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
    }
}
