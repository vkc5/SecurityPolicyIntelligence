using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Users;
using SecurityPolicy.Contracts.Administration;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Users;
using SecurityPolicy.Domain.Identity;

namespace SecurityPolicy.IntegrationTests.Phase2;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class AuthorizationTests(PostgresServerFixture postgres) : Phase2Test(postgres)
{
    [DockerFact]
    public async Task EmployeesCannotUseAdministratorEndpoints()
    {
        using HttpClient admin = await Factory.AdminAsync();
        var (employeeId, employee) = await Factory.CreateActiveUserAsync(admin, "employee@example.test");
        using (employee)
        {
            (HttpMethod Method, string Path, object? Body)[] adminOnly =
            [
                (HttpMethod.Get, "/api/v1/users", null),
                (HttpMethod.Get, $"/api/v1/users/{employeeId}", null),
                (HttpMethod.Post, "/api/v1/users", new CreateUserRequest("x@example.test", "X", "Y", "Administrator")),
                (HttpMethod.Put, $"/api/v1/users/{employeeId}/role", new ChangeRoleRequest("Administrator")),
                (HttpMethod.Post, $"/api/v1/users/{employeeId}/activate", null),
                (HttpMethod.Get, "/api/v1/roles", null),
                (HttpMethod.Get, "/api/v1/audit-logs", null),
                (HttpMethod.Get, "/api/v1/dashboard/administrator", null),
                (HttpMethod.Post, "/api/v1/categories", new CategoryRequest("Sneaky", null)),
                (HttpMethod.Get, "/api/v1/email-diagnostics", null),
                (HttpMethod.Post, "/api/v1/email-diagnostics", new EmailDiagnosticsRequest(true, "employee@example.test"))
            ];
            foreach (var (method, path, body) in adminOnly)
            {
                using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body, body.GetType()) };
                using HttpResponseMessage response = await employee.SendAsync(request);
                Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{method} {path} returned {(int)response.StatusCode}");
            }

            // Self-service still works, and the employee is still not an administrator.
            Assert.Equal(HttpStatusCode.OK, (await employee.GetAsync("/api/v1/profile")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await employee.GetAsync("/api/v1/dashboard/employee")).StatusCode);
            ProfileResponse profile = await (await employee.GetAsync("/api/v1/profile")).ReadAsync<ProfileResponse>();
            Assert.Equal(SystemRoles.Employee, profile.Role);
        }
    }

    [DockerFact]
    public async Task AdministratorsCannotChangeTheirOwnRoleOrStatus()
    {
        using HttpClient admin = await Factory.AdminAsync();
        Guid adminId = await Factory.WithDbAsync(db => db.Users.Select(u => u.Id).SingleAsync());
        using HttpResponseMessage demote = await admin.PutAsJsonAsync($"/api/v1/users/{adminId}/role", new ChangeRoleRequest("Employee"));
        Assert.Equal(HttpStatusCode.Conflict, demote.StatusCode);
        Assert.Equal(ErrorCodes.SelfModification, await demote.ProblemCodeAsync());
        using HttpResponseMessage deactivate = await admin.PostAsync($"/api/v1/users/{adminId}/deactivate", null);
        Assert.Equal(ErrorCodes.SelfModification, await deactivate.ProblemCodeAsync());
    }

    [DockerFact]
    public async Task LastActiveAdministratorIsProtected()
    {
        await Factory.BootstrapAsync("admin@example.test", Api.Password);
        Guid adminId = await Factory.WithDbAsync(db => db.Users.Select(u => u.Id).SingleAsync());

        // Exercise the rule as an automated caller (not the target itself), which the self-modification rule would not cover.
        await using AsyncServiceScope scope = Factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserManagementService>();
        var deactivate = await users.DeactivateAsync(adminId, CancellationToken.None);
        var demote = await users.ChangeRoleAsync(adminId, SystemRoles.Employee, CancellationToken.None);
        Assert.Equal(ErrorCodes.LastAdministrator, deactivate.Error?.Code);
        Assert.Equal(ErrorCodes.LastAdministrator, demote.Error?.Code);
        await Factory.LoginAsync("admin@example.test");
    }

    [DockerFact]
    public async Task RoleChangeRevokesSessionsAndTakesEffectImmediately()
    {
        using HttpClient admin = await Factory.AdminAsync();
        var (employeeId, employee) = await Factory.CreateActiveUserAsync(admin, "rising@example.test");
        using (employee)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await employee.GetAsync("/api/v1/users")).StatusCode);
            UserDetailsResponse promoted = await (await admin.PutAsJsonAsync($"/api/v1/users/{employeeId}/role",
                new ChangeRoleRequest("Administrator"))).ReadAsync<UserDetailsResponse>();
            Assert.Equal("Administrator", promoted.Role);
            Assert.Equal(0, promoted.ActiveSessionCount);

            // Stale session is gone; a new session carries the new role.
            Assert.Equal(HttpStatusCode.Unauthorized, (await employee.GetAsync("/api/v1/auth/session")).StatusCode);
            using HttpClient fresh = Factory.Client((await Factory.LoginAsync("rising@example.test")).SessionToken);
            Assert.Equal(HttpStatusCode.OK, (await fresh.GetAsync("/api/v1/users")).StatusCode);

            // Demotion also takes effect immediately.
            await admin.PutAsJsonAsync($"/api/v1/users/{employeeId}/role", new ChangeRoleRequest("Employee"));
            Assert.Equal(HttpStatusCode.Unauthorized, (await fresh.GetAsync("/api/v1/users")).StatusCode);
        }
    }

    [DockerFact]
    public async Task DeactivationEndsAccessAndReactivationRestoresIt()
    {
        using HttpClient admin = await Factory.AdminAsync();
        var (employeeId, employee) = await Factory.CreateActiveUserAsync(admin, "leaver@example.test");
        using (employee)
        {
            UserDetailsResponse deactivated = await (await admin.PostAsync($"/api/v1/users/{employeeId}/deactivate", null)).ReadAsync<UserDetailsResponse>();
            Assert.Equal("Deactivated", deactivated.Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await employee.GetAsync("/api/v1/profile")).StatusCode);

            using HttpClient anonymous = Factory.Client();
            using HttpResponseMessage login = await anonymous.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest("leaver@example.test", Api.Password));
            Assert.Equal(HttpStatusCode.Forbidden, login.StatusCode);
            Assert.Equal(ErrorCodes.AccountInactive, await login.ProblemCodeAsync());

            await Factory.Email.WaitForAsync("leaver@example.test", "account-deactivated");
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/v1/users/{employeeId}/activate", null)).StatusCode);
            await Factory.LoginAsync("leaver@example.test");
        }
    }

    [DockerFact]
    public async Task UserListSupportsSearchFilterSortAndPaging()
    {
        using HttpClient admin = await Factory.AdminAsync();
        for (int i = 0; i < 3; i++)
        {
            await admin.PostAsJsonAsync("/api/v1/users", new CreateUserRequest($"person{i}@example.test", $"Person{i}", "Zed", "Employee"));
        }

        PagedResponse<UserSummaryResponse> pending = await (await admin.GetAsync("/api/v1/users?status=PendingActivation&sort=email&direction=desc&pageSize=2"))
            .ReadAsync<PagedResponse<UserSummaryResponse>>();
        Assert.Equal(3, pending.TotalCount);
        Assert.Equal(2, pending.Items.Count);
        Assert.Equal("person2@example.test", pending.Items[0].Email);

        PagedResponse<UserSummaryResponse> search = await (await admin.GetAsync("/api/v1/users?search=PERSON1")).ReadAsync<PagedResponse<UserSummaryResponse>>();
        Assert.Single(search.Items);
        PagedResponse<UserSummaryResponse> admins = await (await admin.GetAsync("/api/v1/users?role=Administrator")).ReadAsync<PagedResponse<UserSummaryResponse>>();
        Assert.Single(admins.Items);
    }

    [DockerFact]
    public async Task EmailDiagnosticsRestrictTestRecipientsAndReportMissingConfiguration()
    {
        using HttpClient admin = await Factory.AdminAsync();
        EmailConfigurationStatusResponse status = await (await admin.GetAsync("/api/v1/email-diagnostics")).ReadAsync<EmailConfigurationStatusResponse>();
        Assert.False(status.IsComplete);
        Assert.False(status.PasswordConfigured);

        using HttpResponseMessage stranger = await admin.PostAsJsonAsync("/api/v1/email-diagnostics", new EmailDiagnosticsRequest(true, "stranger@example.test"));
        Assert.Equal(HttpStatusCode.BadRequest, stranger.StatusCode);

        EmailDiagnosticsResponse run = await (await admin.PostAsJsonAsync("/api/v1/email-diagnostics", new EmailDiagnosticsRequest(false, null)))
            .ReadAsync<EmailDiagnosticsResponse>();
        Assert.False(run.Succeeded);
        Assert.Equal("Failed", run.Steps[0].Status);
        Assert.All(run.Steps.Skip(1), step => Assert.Equal("Skipped", step.Status));
        Assert.Null(run.TestEmailAccepted);
    }
}
