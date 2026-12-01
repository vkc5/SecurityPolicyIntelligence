using System.ComponentModel.DataAnnotations;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Processing;

namespace SecurityPolicy.Web.ViewModels;

public sealed class ProcessingFilter
{
    public string? Search { get; set; }
    public string? Status { get; set; }
    public string? FileType { get; set; }
    public Guid? CategoryId { get; set; }
    public string? Scope { get; set; }
    public string? Sort { get; set; }
    public string? Direction { get; set; }
    public int Page { get; set; } = 1;

    public bool HasFilters => !string.IsNullOrWhiteSpace(Search) || !string.IsNullOrWhiteSpace(Status) ||
        !string.IsNullOrWhiteSpace(FileType) || CategoryId is not null || string.Equals(Scope, "all", StringComparison.OrdinalIgnoreCase);
}

public sealed class BackfillFormViewModel
{
    [Range(1, 500, ErrorMessage = "Choose a batch size between 1 and 500.")]
    [Display(Name = "Batch size")]
    public int BatchSize { get; set; } = 25;

    [Display(Name = "Current versions only")]
    public bool CurrentVersionsOnly { get; set; } = true;

    /// <summary>Reprocess versions processed with an older pipeline instead of scheduling unprocessed ones.</summary>
    public bool ReprocessOutdated { get; set; }
}

public sealed record ProcessingDashboardViewModel(
    ProcessingSummaryResponse Summary,
    PagedResponse<ProcessingVersionRowResponse> Versions,
    IReadOnlyList<CategoryResponse> Categories,
    BackfillPreviewResponse Backfill,
    ProcessingFilter Filter);

public sealed record ProcessingContentViewModel(
    ProcessingVersionDetailsResponse Details,
    TextPreviewResponse? Preview,
    ProcessingContentPageResponse<ContentBlockResponse>? Blocks,
    int? Generation);

public sealed record ProcessingChunksViewModel(
    ProcessingVersionDetailsResponse Details,
    ProcessingContentPageResponse<ChunkResponse>? Chunks,
    int? Generation);

/// <summary>Row of processing action buttons; <see cref="ReturnUrl"/> must be a local URL (validated again on POST).</summary>
public sealed record ProcessingActionsModel(ProcessingVersionRowResponse Row, string ReturnUrl, bool Compact = true);
