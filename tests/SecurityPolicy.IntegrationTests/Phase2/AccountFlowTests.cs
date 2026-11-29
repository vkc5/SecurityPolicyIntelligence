using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Users;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Identity;
using SecurityPolicy.Infrastructure.Services;

namespace SecurityPolicy.IntegrationTests.Phase2;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class InvitationTests(PostgresServerFixture postgres) : Phase2Test(postgres)
{
    [DockerFact]
    public async Task InvitedEmployeeActivatesAccountThroughEmailedLink()
    {
        using HttpClient admin = await Factory.AdminAsync();
        using HttpResponseMessage created = await admin.PostAsJsonAsync("/api/v1/users",
            new CreateUserRequest("new.hire@example.test", "Nadia", "Hassan", "Employee"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        CreateUserResponse body = await created.ReadAsync<CreateUserResponse>();
        Assert.Equal("PendingActivation", body.User.Status);
        Assert.Equal(EmailDispatchResponse.Sent, body.Invitation.Status);
        Assert.Contains("inbox delivery is not confirmed", body.Invitation.Message, StringComparison.Ordinal);

        EmailMessage email = await Factory.Email.WaitForAsync("new.hire@example.test", "invitation");
        Assert.Contains("Nadia", email.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain(Api.Password, email.TextBody, StringComparison.Ordinal);
        var (userId, token) = CapturingEmailSender.ParseLink(email);

        // Pending accounts cannot sign in yet.
        using HttpClient anonymous = Factory.Client();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest("new.hire@example.test", Api.Password))).StatusCode);

        InvitationInfoResponse info = await (await anonymous.PostAsJsonAsync("/api/v1/auth/invitations/validate",
            new TokenValidationRequest(userId, token))).ReadAsync<InvitationInfoResponse>();
        Assert.Equal("Nadia", info.FirstName);

        using HttpResponseMessage weak = await anonymous.PostAsJsonAsync("/api/v1/auth/invitations/accept", new AcceptInvitationRequest(userId, token, "weakpass"));
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);

        Assert.Equal(HttpStatusCode.NoContent,
            (await anonymous.PostAsJsonAsync("/api/v1/auth/invitations/accept", new AcceptInvitationRequest(userId, token, Api.Password))).StatusCode);
        LoginResponse login = await Factory.LoginAsync("new.hire@example.test");
        Assert.True(login.User.EmailConfirmed);
        Assert.Equal(new[] { SystemRoles.Employee }, login.User.Roles);

        // The same link cannot be used twice.
        using HttpResponseMessage reused = await anonymous.PostAsJsonAsync("/api/v1/auth/invitations/accept", new AcceptInvitationRequest(userId, token, Api.OtherPassword));
        Assert.Equal(HttpStatusCode.Conflict, reused.StatusCode);
        Assert.Equal(ErrorCodes.InvitationUsed, await reused.ProblemCodeAsync());
        await Factory.LoginAsync("new.hire@example.test");
    }

    [DockerFact]
    public async Task InvalidTamperedAndReplacedInvitationsAreRejected()
    {
        using HttpClient admin = await Factory.AdminAsync();
        CreateUserResponse created = await (await admin.PostAsJsonAsync("/api/v1/users",
            new CreateUserRequest("pending@example.test", "Pat", "Pending", "Employee"))).ReadAsync<CreateUserResponse>();
        var (userId, firstToken) = CapturingEmailSender.ParseLink(await Factory.Email.WaitForAsync("pending@example.test", "invitation"));
        using HttpClient anonymous = Factory.Client();

        using HttpResponseMessage tampered = await anonymous.PostAsJsonAsync("/api/v1/auth/invitations/accept",
            new AcceptInvitationRequest(userId, firstToken[..^4] + "AAAA", Api.Password));
        Assert.Equal(HttpStatusCode.BadRequest, tampered.StatusCode);
        Assert.Equal(ErrorCodes.InvalidToken, await tampered.ProblemCodeAsync());

        using HttpResponseMessage wrongUser = await anonymous.PostAsJsonAsync("/api/v1/auth/invitations/accept",
            new AcceptInvitationRequest(Guid.NewGuid(), firstToken, Api.Password));
        Assert.Equal(HttpStatusCode.BadRequest, wrongUser.StatusCode);

        // Resending rotates the security stamp: the first link stops working, the new one works.
        Factory.Email.FailWith = null;
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/v1/users/{created.User.Id}/invitation", null)).StatusCode);
        await Task.Delay(50);
        var (_, secondToken) = CapturingEmailSender.ParseLink(Factory.Email.Sent.Last(m => m.ToAddress == "pending@example.test"));
        Assert.NotEqual(firstToken, secondToken);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await anonymous.PostAsJsonAsync("/api/v1/auth/invitations/accept", new AcceptInvitationRequest(userId, firstToken, Api.Password))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await anonymous.PostAsJsonAsync("/api/v1/auth/invitations/accept", new AcceptInvitationRequest(userId, secondToken, Api.Password))).StatusCode);
    }

    [DockerFact]
    public async Task FailedInvitationEmailIsReportedHonestlyAndCanBeResent()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Factory.Email.FailWith = EmailFailureKind.AuthenticationFailed;
        using HttpResponseMessage response = await admin.PostAsJsonAsync("/api/v1/users",
            new CreateUserRequest("unlucky@example.test", "Una", "Lucky", "Employee"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        CreateUserResponse body = await response.ReadAsync<CreateUserResponse>();
        Assert.Equal(EmailDispatchResponse.Failed, body.Invitation.Status);
        Assert.False(body.Invitation.Accepted);
        Assert.Null(body.User.InvitationSentAtUtc);
        Assert.Equal("PendingActivation", body.User.Status);
        Assert.True(await Factory.WithDbAsync(db => db.AuditLogs.AnyAsync(a =>
            a.Action == AuditActions.UserInvited && a.Outcome == AuditOutcome.Failure && a.EntityId == body.User.Id.ToString())));

        Factory.Email.FailWith = null;
        EmailDispatchResponse resent = await (await admin.PostAsync($"/api/v1/users/{body.User.Id}/invitation", null)).ReadAsync<EmailDispatchResponse>();
        Assert.Equal(EmailDispatchResponse.Sent, resent.Status);
        await Factory.Email.WaitForAsync("unlucky@example.test", "invitation");
    }

    [DockerFact]
    public async Task DuplicateEmailAndUnknownRoleAreRejected()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/v1/users", new CreateUserRequest("dup@example.test", "A", "B", "Employee"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/v1/users", new CreateUserRequest("DUP@example.test", "A", "B", "Employee"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/v1/users", new CreateUserRequest("other@example.test", "A", "B", "SuperUser"))).StatusCode);
    }
}

[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class PasswordResetTests(PostgresServerFixture postgres) : Phase2Test(postgres)
{
    private const string Admin = "admin@example.test";

    [DockerFact]
    public async Task ResetFlowChangesPasswordRevokesSessionsAndCannotBeReplayed()
    {
        await Factory.BootstrapAsync(Admin, Api.Password);
        using HttpClient existing = Factory.Client((await Factory.LoginAsync(Admin)).SessionToken);
        using HttpClient anonymous = Factory.Client();

        Assert.Equal(HttpStatusCode.Accepted, (await anonymous.PostAsJsonAsync("/api/v1/auth/forgot-password", new ForgotPasswordRequest(Admin))).StatusCode);
        var (userId, token) = CapturingEmailSender.ParseLink(await Factory.Email.WaitForAsync(Admin, "password-reset"));

        Assert.Equal(HttpStatusCode.NoContent,
            (await anonymous.PostAsJsonAsync("/api/v1/auth/reset-password", new ResetPasswordRequest(userId, token, Api.OtherPassword))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await existing.GetAsync("/api/v1/auth/session")).StatusCode);
        await Factory.LoginAsync(Admin, Api.OtherPassword);
        await Factory.Email.WaitForAsync(Admin, "password-changed");

        using HttpResponseMessage replay = await anonymous.PostAsJsonAsync("/api/v1/auth/reset-password", new ResetPasswordRequest(userId, token, Api.Password));
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Equal(ErrorCodes.InvalidToken, await replay.ProblemCodeAsync());
    }

    [DockerFact]
    public async Task UnknownAccountsGetTheSameResponseAndNoEmail()
    {
        using HttpClient anonymous = Factory.Client();
        using HttpResponseMessage response = await anonymous.PostAsJsonAsync("/api/v1/auth/forgot-password", new ForgotPasswordRequest("ghost@example.test"));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
        await Task.Delay(300);
        Assert.DoesNotContain(Factory.Email.Sent, m => m.ToAddress == "ghost@example.test");
    }

    [DockerFact]
    public async Task InvalidResetTokenIsRejected()
    {
        await Factory.BootstrapAsync(Admin, Api.Password);
        Guid userId = await Factory.WithDbAsync(db => db.Users.Select(u => u.Id).SingleAsync());
        using HttpClient anonymous = Factory.Client();
        using HttpResponseMessage response = await anonymous.PostAsJsonAsync("/api/v1/auth/reset-password",
            new ResetPasswordRequest(userId, "CfDJ8-not-a-valid-token", Api.OtherPassword));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await Factory.LoginAsync(Admin);
    }

    [DockerFact]
    public async Task AdministratorCanSendResetAndEmailVerificationWorks()
    {
        using HttpClient admin = await Factory.AdminAsync(Admin);
        var (employeeId, _) = await Factory.CreateActiveUserAsync(admin, "emp@example.test");
        EmailDispatchResponse dispatch = await (await admin.PostAsync($"/api/v1/users/{employeeId}/password-reset", null)).ReadAsync<EmailDispatchResponse>();
        Assert.Equal(EmailDispatchResponse.Sent, dispatch.Status);
        await Factory.Email.WaitForAsync("emp@example.test", "password-reset");

        // The bootstrap administrator starts unverified and verifies through an emailed link.
        Assert.False((await (await admin.GetAsync("/api/v1/profile")).ReadAsync<ProfileResponse>()).EmailConfirmed);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/v1/profile/email-verification", null)).StatusCode);
        var (userId, token) = CapturingEmailSender.ParseLink(await Factory.Email.WaitForAsync(Admin, "email-verification"));
        using HttpClient anonymous = Factory.Client();
        Assert.Equal(HttpStatusCode.BadRequest,
            (await anonymous.PostAsJsonAsync("/api/v1/auth/confirm-email", new ConfirmEmailRequest(userId, "tampered"))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await anonymous.PostAsJsonAsync("/api/v1/auth/confirm-email", new ConfirmEmailRequest(userId, token))).StatusCode);
        Assert.True((await (await admin.GetAsync("/api/v1/profile")).ReadAsync<ProfileResponse>()).EmailConfirmed);
    }
}

/// <summary>Token lifetimes shortened to one second so expiry is exercised for real (no clock mocking).</summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class TokenExpiryTests(PostgresServerFixture postgres) : Phase2Test(postgres)
{
    protected override void Configure(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder) =>
        builder.ConfigureTestServices(services =>
        {
            services.Configure<DataProtectionTokenProviderOptions>(o => o.TokenLifespan = TimeSpan.FromSeconds(1));
            services.Configure<InvitationTokenProviderOptions>(o => o.TokenLifespan = TimeSpan.FromSeconds(1));
        });

    [DockerFact]
    public async Task ExpiredInvitationAndResetTokensAreRejected()
    {
        using HttpClient admin = await Factory.AdminAsync();
        await admin.PostAsJsonAsync("/api/v1/users", new CreateUserRequest("late@example.test", "Lee", "Late", "Employee"));
        var (userId, invitation) = CapturingEmailSender.ParseLink(await Factory.Email.WaitForAsync("late@example.test", "invitation"));
        using HttpClient anonymous = Factory.Client();
        await anonymous.PostAsJsonAsync("/api/v1/auth/forgot-password", new ForgotPasswordRequest("admin@example.test"));
        var (adminId, reset) = CapturingEmailSender.ParseLink(await Factory.Email.WaitForAsync("admin@example.test", "password-reset"));

        await Task.Delay(TimeSpan.FromSeconds(2.5));

        using HttpResponseMessage expiredInvite = await anonymous.PostAsJsonAsync("/api/v1/auth/invitations/accept", new AcceptInvitationRequest(userId, invitation, Api.Password));
        Assert.Equal(HttpStatusCode.BadRequest, expiredInvite.StatusCode);
        Assert.Equal(ErrorCodes.InvalidToken, await expiredInvite.ProblemCodeAsync());
        using HttpResponseMessage expiredReset = await anonymous.PostAsJsonAsync("/api/v1/auth/reset-password", new ResetPasswordRequest(adminId, reset, Api.OtherPassword));
        Assert.Equal(HttpStatusCode.BadRequest, expiredReset.StatusCode);
        await Factory.LoginAsync("admin@example.test");
    }
}
