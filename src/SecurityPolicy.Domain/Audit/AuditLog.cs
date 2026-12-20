namespace SecurityPolicy.Domain.Audit;

public enum AuditOutcome
{
    Success = 0,
    Failure = 1,
    Denied = 2
}

/// <summary>
/// Append-only security audit record. Metadata must contain only safe, non-secret values:
/// never passwords, tokens, links containing tokens, SMTP credentials or document contents.
/// Actor identifiers are stored without a foreign key so audit history is never blocked or
/// cascaded by account changes.
/// </summary>
public sealed class AuditLog
{
    private AuditLog() { }

    public AuditLog(string action, AuditOutcome outcome, DateTimeOffset timestampUtc, Guid? actorUserId,
        string? actorEmail, string? entityType, string? entityId, string? ipAddress, string? traceId,
        IReadOnlyDictionary<string, string?>? metadata)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        Action = Truncate(action, 100)!;
        Outcome = outcome;
        TimestampUtc = timestampUtc;
        ActorUserId = actorUserId;
        ActorEmail = Truncate(actorEmail, 256);
        EntityType = Truncate(entityType, 50);
        EntityId = Truncate(entityId, 100);
        IpAddress = Truncate(ipAddress, 45);
        TraceId = Truncate(traceId, 100);
        Metadata = metadata is null || metadata.Count == 0
            ? null
            : metadata.ToDictionary(pair => Truncate(pair.Key, 50)!, pair => Truncate(pair.Value, 500));
    }

    public long Id { get; private set; }
    public DateTimeOffset TimestampUtc { get; private set; }
    public Guid? ActorUserId { get; private set; }
    public string? ActorEmail { get; private set; }
    public string Action { get; private set; } = string.Empty;
    public string? EntityType { get; private set; }
    public string? EntityId { get; private set; }
    public AuditOutcome Outcome { get; private set; }
    public string? IpAddress { get; private set; }
    public string? TraceId { get; private set; }
    public Dictionary<string, string?>? Metadata { get; private set; }

    private static string? Truncate(string? value, int max) =>
        value is null ? null : value.Length <= max ? value : value[..max];
}

/// <summary>Stable action codes. New codes may be added; existing codes must not be renamed.</summary>
public static class AuditActions
{
    public const string LoginSucceeded = "auth.login.succeeded";
    public const string LoginFailed = "auth.login.failed";
    public const string Logout = "auth.logout";
    public const string SessionsRevoked = "auth.sessions.revoked";
    public const string PasswordResetRequested = "auth.password_reset.requested";
    public const string PasswordResetCompleted = "auth.password_reset.completed";
    public const string PasswordChanged = "auth.password.changed";
    public const string EmailVerificationSent = "auth.email_verification.sent";
    public const string EmailVerified = "auth.email.verified";
    public const string InvitationAccepted = "auth.invitation.accepted";
    public const string AdministratorBootstrapped = "auth.administrator.bootstrapped";

    public const string UserCreated = "user.created";
    public const string UserUpdated = "user.updated";
    public const string UserInvited = "user.invitation.sent";
    public const string UserActivated = "user.activated";
    public const string UserDeactivated = "user.deactivated";
    public const string UserRoleChanged = "user.role.changed";
    public const string ProfileUpdated = "user.profile.updated";

    public const string CategoryCreated = "category.created";
    public const string CategoryUpdated = "category.updated";
    public const string CategoryDeleted = "category.deleted";

    public const string DocumentCreated = "document.created";
    public const string DocumentUpdated = "document.metadata.updated";
    public const string DocumentVersionUploaded = "document.version.uploaded";
    public const string DocumentDownloaded = "document.downloaded";
    public const string DocumentAccessDenied = "document.access.denied";
    public const string DocumentArchived = "document.archived";
    public const string DocumentDeleted = "document.deleted";
    public const string DocumentRestored = "document.restored";
    public const string DocumentUploadRejected = "document.upload.rejected";
    public const string PermissionGranted = "document.permission.granted";
    public const string PermissionRevoked = "document.permission.revoked";

    public const string ProcessingScheduled = "processing.scheduled";
    public const string ProcessingStarted = "processing.started";
    public const string ProcessingCompleted = "processing.completed";
    public const string ProcessingFailed = "processing.failed";
    public const string ProcessingOcrRequired = "processing.ocr_required";
    public const string ProcessingRetryRequested = "processing.retry_requested";
    public const string ProcessingReprocessRequested = "processing.reprocess_requested";
    public const string ProcessingCancelled = "processing.cancelled";
    public const string ProcessingBackfillScheduled = "processing.backfill_scheduled";
    public const string ProcessingRecovered = "processing.recovered";

    // Phase 4 (metadata only — never questions, answers, chunk text or provider payloads).
    public const string IndexingRequested = "ai.indexing.requested";
    public const string IndexingCompleted = "ai.indexing.completed";
    public const string IndexingFailed = "ai.indexing.failed";
    public const string IndexingCancelled = "ai.indexing.cancelled";
    public const string IndexingBatchScheduled = "ai.indexing.batch_scheduled";
    public const string IndexingRecovered = "ai.indexing.recovered";
    public const string AssistantAnswered = "ai.assistant.answered";
    public const string AssistantFailed = "ai.assistant.failed";
    public const string AssistantRateLimited = "ai.assistant.rate_limited";
    public const string ConversationDeleted = "ai.conversation.deleted";
    public const string ConversationAccessDenied = "ai.conversation.access_denied";
    public const string RetrievalDiagnosticsRun = "ai.retrieval.diagnostics";

    // Phase 5 (metadata only — never codes, keys, recovery codes, questions, answers or document text).
    public const string MfaChallengeIssued = "auth.mfa.challenge_issued";
    public const string MfaSucceeded = "auth.mfa.succeeded";
    public const string MfaFailed = "auth.mfa.failed";
    public const string MfaRecoveryCodeUsed = "auth.mfa.recovery_code_used";
    public const string MfaEnabled = "auth.mfa.enabled";
    public const string MfaDisabled = "auth.mfa.disabled";
    public const string MfaRecoveryCodesRegenerated = "auth.mfa.recovery_codes_regenerated";
    public const string MfaReset = "auth.mfa.reset_by_administrator";
    public const string UploadMalwareDetected = "document.upload.malware_detected";
    public const string UploadScanUnavailable = "document.upload.scan_unavailable";
    public const string VersionsCompared = "document.versions.compared";
    public const string ChangeSummaryGenerated = "ai.change_summary.generated";
    public const string EvaluationDatasetCreated = "ai.evaluation.dataset_created";
    public const string EvaluationRunRequested = "ai.evaluation.run_requested";
    public const string EvaluationRunFinished = "ai.evaluation.run_finished";
    public const string EvaluationRunCancelled = "ai.evaluation.run_cancelled";
    public const string EvaluationResultReviewed = "ai.evaluation.result_reviewed";
    public const string EvaluationExported = "ai.evaluation.exported";
    public const string AnalyticsExported = "ai.analytics.exported";
    public const string NotificationPreferencesChanged = "notification.preferences.changed";

    // Hybrid AI enhancement (non-secret values only — never the API key, prompts, answers or document text).
    public const string AiModeChanged = "ai.mode.changed";
    public const string AiProviderSettingsChanged = "ai.provider_settings.changed";
    public const string AiProviderSettingsRejected = "ai.provider_settings.rejected";
    public const string AiProviderConnectionTested = "ai.provider.connection_tested";

    public const string EmailDispatched = "email.dispatch";
    public const string EmailDiagnosticsRun = "email.diagnostics.run";
}
