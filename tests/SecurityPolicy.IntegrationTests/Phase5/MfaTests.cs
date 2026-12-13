using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using SecurityPolicy.Application.Auth;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Users;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.IntegrationTests.Phase2;
using TestApi = SecurityPolicy.IntegrationTests.Phase2.Api;

namespace SecurityPolicy.IntegrationTests.Phase5;

/// <summary>
/// Optional TOTP two-factor authentication: activation only after a verified code, a challenge instead of a session
/// until the second factor, replay protection, single-use recovery codes, re-authentication for changes, and an
/// administrator reset that never exposes secrets. Nothing secret is written to the audit log.
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Database")]
public sealed class MfaTests(PostgresServerFixture postgres) : Phase2Test(postgres)
{
    private const string Admin = "admin@example.test";
    private const string Employee = "mfa.employee@example.test";

    private sealed record Enrolled(Guid UserId, HttpClient Client, byte[] Key, IReadOnlyList<string> RecoveryCodes, long ConfirmedStep);

    private static string Code(byte[] key, long step) => Totp.Compute(key, step);

    private static long Now => Totp.TimeStep(DateTimeOffset.UtcNow);

    /// <summary>A code for the step after <paramref name="lastUsedStep"/>, waiting for the clock when that step is not yet accepted (±1 step).</summary>
    private static async Task<string> NextCodeAsync(byte[] key, long lastUsedStep)
    {
        while (lastUsedStep + 1 > Now + Totp.AllowedDriftSteps)
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        return Code(key, lastUsedStep + 1);
    }

    private async Task<Enrolled> EnrollAsync(HttpClient admin, string email = Employee)
    {
        var (id, client) = await Factory.CreateActiveUserAsync(admin, email);
        using HttpResponseMessage wrongPassword = await client.PostAsJsonAsync("/api/v1/profile/mfa/setup", new MfaSetupRequest("wrong"));
        Assert.Equal(HttpStatusCode.BadRequest, wrongPassword.StatusCode);

        using HttpResponseMessage setup = await client.PostAsJsonAsync("/api/v1/profile/mfa/setup", new MfaSetupRequest(TestApi.Password));
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        MfaSetupResponse pending = await setup.ReadAsync<MfaSetupResponse>();
        Assert.StartsWith("otpauth://totp/", pending.AuthenticatorUri);
        byte[] key = Base32.Decode(pending.ManualEntryKey);

        // Not active until a code is verified: a password-only sign-in still works.
        Assert.False((await (await client.GetAsync("/api/v1/profile/mfa")).ReadAsync<MfaStatusResponse>()).Enabled);
        using (HttpResponseMessage wrong = await client.PostAsJsonAsync("/api/v1/profile/mfa/setup/confirm", new MfaConfirmRequest("000000")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        }

        long step = Now;
        using HttpResponseMessage confirmed = await client.PostAsJsonAsync("/api/v1/profile/mfa/setup/confirm", new MfaConfirmRequest(Code(key, step)));
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        MfaRecoveryCodesResponse codes = await confirmed.ReadAsync<MfaRecoveryCodesResponse>();
        Assert.Equal(10, codes.RecoveryCodes.Count);
        return new Enrolled(id, client, key, codes.RecoveryCodes, step);
    }

    private async Task<HttpResponseMessage> PasswordStepAsync(string email)
    {
        using HttpClient anonymous = Factory.Client();
        return await anonymous.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, TestApi.Password));
    }

    private async Task<MfaChallengeResponse> ChallengeAsync(string email)
    {
        using HttpResponseMessage response = await PasswordStepAsync(email);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        string body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("sessionToken", body, StringComparison.OrdinalIgnoreCase); // no session before the second factor
        MfaChallengeResponse challenge = await response.ReadAsync<MfaChallengeResponse>();
        Assert.True(challenge.MfaRequired);
        return challenge;
    }

    private async Task<HttpResponseMessage> SecondStepAsync(string token, string code)
    {
        using HttpClient anonymous = Factory.Client();
        return await anonymous.PostAsJsonAsync("/api/v1/auth/login/mfa", new MfaLoginRequest(token, code));
    }

    [DockerFact]
    public async Task SignInRequiresTheSecondFactorAndRejectsReplayedCodes()
    {
        using HttpClient admin = await Factory.AdminAsync(Admin);
        Enrolled user = await EnrollAsync(admin);

        MfaChallengeResponse challenge = await ChallengeAsync(Employee);
        using (HttpResponseMessage replay = await SecondStepAsync(challenge.ChallengeToken, Code(user.Key, user.ConfirmedStep)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode); // the code used for activation cannot be reused
        }

        string next = Code(user.Key, user.ConfirmedStep + 1);
        using (HttpResponseMessage ok = await SecondStepAsync(challenge.ChallengeToken, next))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            LoginResponse session = await ok.ReadAsync<LoginResponse>();
            Assert.True(session.User.TwoFactorEnabled);
            using HttpClient signedIn = Factory.Client(session.SessionToken);
            Assert.Equal(HttpStatusCode.OK, (await signedIn.GetAsync("/api/v1/profile/mfa")).StatusCode);
        }

        // A completed challenge cannot be used again, and the same code fails on a new challenge (replay).
        Assert.Equal(HttpStatusCode.Unauthorized, (await SecondStepAsync(challenge.ChallengeToken, next)).StatusCode);
        MfaChallengeResponse second = await ChallengeAsync(Employee);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SecondStepAsync(second.ChallengeToken, next)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SecondStepAsync("not-a-real-challenge-token", next)).StatusCode);
    }

    [DockerFact]
    public async Task ChallengeIsLockedAfterRepeatedWrongCodes()
    {
        using HttpClient admin = await Factory.AdminAsync(Admin);
        Enrolled user = await EnrollAsync(admin);
        MfaChallengeResponse challenge = await ChallengeAsync(Employee);
        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SecondStepAsync(challenge.ChallengeToken, "000000")).StatusCode);
        }

        // Even the correct code no longer works on this challenge.
        using HttpResponseMessage late = await SecondStepAsync(challenge.ChallengeToken, Code(user.Key, user.ConfirmedStep + 1));
        Assert.Equal(HttpStatusCode.Unauthorized, late.StatusCode);
        Assert.Equal("mfa_challenge_expired", await late.ProblemCodeAsync());
    }

    [DockerFact]
    public async Task RecoveryCodesWorkOnceAndAreNeverStoredOrAuditedInClear()
    {
        using HttpClient admin = await Factory.AdminAsync(Admin);
        Enrolled user = await EnrollAsync(admin);
        string recovery = user.RecoveryCodes[0];

        MfaChallengeResponse first = await ChallengeAsync(Employee);
        Assert.Equal(HttpStatusCode.OK, (await SecondStepAsync(first.ChallengeToken, recovery.ToLowerInvariant())).StatusCode);
        MfaChallengeResponse second = await ChallengeAsync(Employee);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SecondStepAsync(second.ChallengeToken, recovery)).StatusCode);

        MfaStatusResponse status = await (await user.Client.GetAsync("/api/v1/profile/mfa")).ReadAsync<MfaStatusResponse>();
        Assert.Equal(9, status.RecoveryCodesRemaining);

        string key = Base32.Encode(user.Key);
        List<string> stored = await Factory.WithDbAsync(db => db.UserTokens.Where(t => t.UserId == user.UserId).Select(t => t.Value!).ToListAsync());
        Assert.All(stored, value =>
        {
            Assert.DoesNotContain(key, value, StringComparison.Ordinal); // the authenticator key is stored encrypted
            Assert.All(user.RecoveryCodes, c => Assert.DoesNotContain(c, value, StringComparison.OrdinalIgnoreCase));
        });

        List<AuditLog> audit = await Factory.WithDbAsync(db => db.AuditLogs.AsNoTracking().ToListAsync());
        Assert.Contains(audit, a => a.Action == AuditActions.MfaEnabled && a.Outcome == AuditOutcome.Success);
        Assert.Contains(audit, a => a.Action == AuditActions.MfaRecoveryCodeUsed);
        string everything = string.Join('|', audit.SelectMany(a => (a.Metadata ?? []).Values.Append(a.EntityId).Append(a.ActorEmail)));
        Assert.DoesNotContain(key, everything, StringComparison.Ordinal);
        Assert.All(user.RecoveryCodes, c => Assert.DoesNotContain(c, everything, StringComparison.OrdinalIgnoreCase));
    }

    [DockerFact]
    public async Task DisablingAndRegeneratingRequirePasswordAndCurrentCode()
    {
        using HttpClient admin = await Factory.AdminAsync(Admin);
        Enrolled user = await EnrollAsync(admin);
        string code = Code(user.Key, user.ConfirmedStep + 1);

        Assert.Equal(HttpStatusCode.BadRequest, (await user.Client.PostAsJsonAsync("/api/v1/profile/mfa/disable",
            new MfaVerifyRequest("wrong-password", code))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await user.Client.PostAsJsonAsync("/api/v1/profile/mfa/recovery-codes",
            new MfaVerifyRequest(TestApi.Password, "000000"))).StatusCode);

        using (HttpResponseMessage regenerated = await user.Client.PostAsJsonAsync("/api/v1/profile/mfa/recovery-codes", new MfaVerifyRequest(TestApi.Password, code)))
        {
            Assert.Equal(HttpStatusCode.OK, regenerated.StatusCode);
            IReadOnlyList<string> regeneratedCodes = (await regenerated.ReadAsync<MfaRecoveryCodesResponse>()).RecoveryCodes;
            Assert.Empty(regeneratedCodes.Intersect(user.RecoveryCodes));
        }

        // Old recovery codes are void after regeneration.
        MfaChallengeResponse challenge = await ChallengeAsync(Employee);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SecondStepAsync(challenge.ChallengeToken, user.RecoveryCodes[1])).StatusCode);

        // Four failures so far (setup password, disable password, regenerate code, old recovery code); a fifth would
        // lock the account (Identity lockout, 5 attempts) — replay of the regeneration code is covered by the sign-in test.
        string fresh = await NextCodeAsync(user.Key, lastUsedStep: user.ConfirmedStep + 1);
        Assert.Equal(HttpStatusCode.NoContent, (await user.Client.PostAsJsonAsync("/api/v1/profile/mfa/disable",
            new MfaVerifyRequest(TestApi.Password, fresh))).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await PasswordStepAsync(Employee)).StatusCode); // password-only again
    }

    [DockerFact]
    public async Task AdministratorResetNeverExposesSecretsAndEndsSessions()
    {
        using HttpClient admin = await Factory.AdminAsync(Admin);
        Enrolled user = await EnrollAsync(admin);

        using (HttpResponseMessage details = await admin.GetAsync($"/api/v1/users/{user.UserId}"))
        {
            string body = await details.Content.ReadAsStringAsync();
            Assert.True((await details.ReadAsync<UserDetailsResponse>()).TwoFactorEnabled);
            Assert.DoesNotContain(Base32.Encode(user.Key), body, StringComparison.Ordinal);
            Assert.All(user.RecoveryCodes, c => Assert.DoesNotContain(c, body, StringComparison.Ordinal));
        }

        var (_, other) = await Factory.CreateActiveUserAsync(admin, "other@example.test");
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsJsonAsync($"/api/v1/users/{user.UserId}/mfa/reset",
            new AdminMfaResetRequest(TestApi.Password, null))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/v1/users/{user.UserId}/mfa/reset",
            new AdminMfaResetRequest("wrong-password", null))).StatusCode);

        using HttpResponseMessage reset = await admin.PostAsJsonAsync($"/api/v1/users/{user.UserId}/mfa/reset", new AdminMfaResetRequest(TestApi.Password, "Lost phone"));
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        Assert.Equal(string.Empty, await reset.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Unauthorized, (await user.Client.GetAsync("/api/v1/profile/mfa")).StatusCode); // sessions ended
        Assert.Equal(HttpStatusCode.OK, (await PasswordStepAsync(Employee)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/v1/users/{user.UserId}/mfa/reset",
            new AdminMfaResetRequest(TestApi.Password, null))).StatusCode);
        Assert.True(await Factory.WithDbAsync(db => db.AuditLogs.AnyAsync(a => a.Action == AuditActions.MfaReset && a.EntityId == user.UserId.ToString())));
    }

    [DockerFact]
    public async Task PasswordResetDoesNotTurnOffTheSecondFactor()
    {
        using HttpClient admin = await Factory.AdminAsync(Admin);
        Enrolled user = await EnrollAsync(admin);
        using HttpClient anonymous = Factory.Client();
        Assert.Equal(HttpStatusCode.Accepted, (await anonymous.PostAsJsonAsync("/api/v1/auth/forgot-password", new ForgotPasswordRequest(Employee))).StatusCode);
        var (userId, token) = CapturingEmailSender.ParseLink(await Factory.Email.WaitForAsync(Employee, "password-reset"));
        Assert.Equal(HttpStatusCode.NoContent, (await anonymous.PostAsJsonAsync("/api/v1/auth/reset-password",
            new ResetPasswordRequest(userId, token, TestApi.OtherPassword))).StatusCode);

        // The new password alone is not enough: the second factor is still required.
        using HttpResponseMessage login = await anonymous.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(Employee, TestApi.OtherPassword));
        Assert.Equal(HttpStatusCode.Accepted, login.StatusCode);
        MfaChallengeResponse challenge = await login.ReadAsync<MfaChallengeResponse>();
        Assert.Equal(HttpStatusCode.OK, (await SecondStepAsync(challenge.ChallengeToken, await NextCodeAsync(user.Key, user.ConfirmedStep))).StatusCode);
    }

    [DockerFact]
    public async Task UsersWithoutMfaSignInWithThePasswordAsBefore()
    {
        using HttpClient admin = await Factory.AdminAsync(Admin);
        await Factory.CreateActiveUserAsync(admin, "plain@example.test");
        using HttpResponseMessage login = await PasswordStepAsync("plain@example.test");
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.False((await login.ReadAsync<LoginResponse>()).User.TwoFactorEnabled);
    }
}
