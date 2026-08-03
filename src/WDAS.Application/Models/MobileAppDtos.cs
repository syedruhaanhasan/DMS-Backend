namespace WDAS.Application.Models;

/// <summary>Lean DTOs for the VeriFlow mobile app (Approval Inbox, Reviewer Inbox, History).</summary>

public record MobileLoginRequest(
    string Username,
    string Password,
    /// <summary>Optional FCM (or Expo) device token — registered on successful login.</summary>
    string? DeviceToken = null,
    /// <summary>Optional platform: android, ios, or expo. Defaults to android when a token is sent.</summary>
    string? Platform = null);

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
    bool CanViewHistory,
    bool CanCreate = false);

/// <summary>Lean option for mobile reviewer / approver dropdown pickers.</summary>
public record MobileUserOptionDto(
    string Id,
    string DisplayName,
    string Email,
    string Title,
    string DepartmentId,
    string DepartmentName,
    IReadOnlyCollection<string> Roles);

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
