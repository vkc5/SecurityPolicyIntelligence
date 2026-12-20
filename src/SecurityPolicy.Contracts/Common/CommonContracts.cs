namespace SecurityPolicy.Contracts.Common;

public sealed record PagedResponse<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount)
{
    public int TotalPages => PageSize <= 0 ? 0 : (int)Math.Ceiling(TotalCount / (double)PageSize);
}

/// <summary>
/// Honest email outcome. "Sent" means the SMTP server accepted the message for delivery;
/// it does not confirm that the message reached the recipient's inbox.
/// </summary>
public sealed record EmailDispatchResponse(string Status, string Message)
{
    public const string Sent = "Sent";
    public const string Queued = "Queued";
    public const string Failed = "Failed";
    public const string NotConfigured = "NotConfigured";

    public bool Accepted => Status is Sent;
}

/// <summary>Stable machine-readable error codes placed in ProblemDetails "code".</summary>
public static class ErrorCodes
{
    public const string Validation = "validation_failed";
    public const string NotFound = "not_found";
    public const string Conflict = "conflict";
    public const string Forbidden = "forbidden";
    public const string InvalidCredentials = "invalid_credentials";
    public const string AccountInactive = "account_inactive";
    public const string InvalidToken = "invalid_token";
    public const string InvitationUsed = "invitation_already_used";
    public const string LastAdministrator = "last_administrator";
    public const string SelfModification = "self_modification";
    public const string EmailUnavailable = "email_unavailable";
    public const string InvalidFile = "invalid_file";
    public const string FileTooLarge = "file_too_large";
    public const string DocumentArchived = "document_archived";
    public const string RateLimited = "rate_limited";
    public const string ProcessingState = "processing_state_conflict";
    public const string ProcessingNotAvailable = "processing_result_unavailable";
    public const string AiUnavailable = "ai_unavailable";
    public const string ConversationLimit = "conversation_limit";
    public const string DocumentNotDeletable = "document_not_deletable";
    public const string CategoryNotDeletable = "category_not_deletable";

    // Phase 5
    public const string InvalidMfaCode = "invalid_mfa_code";
    public const string MfaChallengeExpired = "mfa_challenge_expired";
    public const string MfaState = "mfa_state_conflict";
    public const string MalwareDetected = "malware_detected";
    public const string ScanUnavailable = "malware_scan_unavailable";
    public const string ComparisonUnavailable = "comparison_unavailable";
    public const string EvaluationState = "evaluation_state_conflict";
    public const string DatasetContamination = "dataset_contamination";
    public const string ConcurrencyConflict = "concurrency_conflict";
    public const string AiBudgetExhausted = "ai_budget_exhausted";
    public const string CostConfirmationRequired = "cost_confirmation_required";
}
