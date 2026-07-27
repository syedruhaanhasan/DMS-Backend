namespace WDAS.Application.Models;

/// <summary>Lean DTOs for the VeriFlow mobile app (Approval Inbox, Reviewer Inbox, History).</summary>

public record MobileLoginRequest(string Username, string Password);

public record MobileLoginResponse(
    string AccessToken,
    DateTime ExpiresAtUtc,
    MobileUserDto User,
    MobileCapabilitiesDto Capabilities);

public record MobileUserDto(
    string Id,
    string DisplayName,
    string Email,
    string Title,
    string DepartmentId,
    string DepartmentName,
    IReadOnlyCollection<string> Roles);

public record MobileCapabilitiesDto(
    bool CanApprove,
    bool CanReview,
    bool CanViewHistory);

public record MobileDashboardDto(
    MobileUserDto User,
    MobileCapabilitiesDto Capabilities,
    int ApprovalCount,
    int ReviewCount,
    int HistoryCount,
    IReadOnlyList<MobileDocumentListItemDto> RecentApprovals,
    IReadOnlyList<MobileDocumentListItemDto> RecentReviews);

public record MobileDocumentListItemDto(
    string DocumentId,
    long RecordNumber,
    string? ArchiveDocumentId,
    string Subject,
    string Status,
    string OwnerUserId,
    string OwnerDisplayName,
    string? WorkflowName,
    DateTime? SubmittedAtUtc,
    DateTime? DueAtUtc,
    bool IsSlaBreached,
    string? SlaClassification,
    /// <summary>Active workflow step id — required for approve/reject.</summary>
    string? ActiveStepId,
    bool IsDelegated);

public record MobileActionRequest(string? Comment);

public record MobileHistoryResultDto(
    int Total,
    IReadOnlyList<MobileDocumentListItemDto> Items);
