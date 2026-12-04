using System.ComponentModel.DataAnnotations;
using SecurityPolicy.Contracts.Ai;
using SecurityPolicy.Contracts.Common;

namespace SecurityPolicy.Web.ViewModels;

public sealed class AskFormModel
{
    public Guid? ConversationId { get; set; }

    [Required(ErrorMessage = "Enter a question.")]
    [StringLength(1000, ErrorMessage = "Questions can be at most 1,000 characters.")]
    [Display(Name = "Your question")]
    public string Question { get; set; } = string.Empty;
}

public sealed record AssistantPageViewModel(
    IReadOnlyList<ConversationSummaryResponse> Conversations,
    ConversationResponse? Current,
    AiAvailabilityResponse Availability,
    AskFormModel Form)
{
    /// <summary>Example questions only (no policy content is invented): they show the kinds of questions that work well.</summary>
    public static readonly IReadOnlyList<string> Examples =
    [
        "What is the minimum password length?",
        "How do I report a security incident, and how quickly?",
        "What does NIST control AC-2 require?",
        "ما هي متطلبات كلمات المرور؟"
    ];
}

public sealed record EvidencePageViewModel(EvidencePreviewResponse Evidence, Guid? ConversationId);

public sealed record AiAdminViewModel(
    AiStatusResponse Status,
    IndexingSummaryResponse Summary,
    PagedResponse<IndexingVersionResponse> Versions,
    PagedResponse<IndexingJobResponse> Jobs,
    string? State,
    string? Search,
    string? JobStatus)
{
    public static readonly IReadOnlyList<string> States = ["NotIndexed", "Pending", "Running", "Indexed", "Outdated", "Failed", "Cancelled", "NotProcessed"];
    public static readonly IReadOnlyList<string> JobStatuses = ["Pending", "Running", "Completed", "Failed", "Cancelled"];
}

public sealed class DiagnosticsFormModel
{
    [Required(ErrorMessage = "Enter a question.")]
    [StringLength(1000)]
    public string Question { get; set; } = string.Empty;

    /// <summary>Interpret the question with the local model first, as the assistant does.</summary>
    public bool UseQueryUnderstanding { get; set; } = true;
}

public sealed record DiagnosticsViewModel(DiagnosticsFormModel Form, RetrievalDiagnosticsResponse? Result);
