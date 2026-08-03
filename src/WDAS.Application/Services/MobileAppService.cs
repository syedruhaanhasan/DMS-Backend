using Microsoft.EntityFrameworkCore;
using WDAS.Application.Abstractions;
using WDAS.Application.Models;
using WDAS.Domain.Exceptions;

namespace WDAS.Application.Services;

/// <summary>
/// Mobile-app facade: login, dashboard, approval/review inboxes, history, and picker helpers.
/// Delegates to existing Auth / Dashboard / Workflow / Document / Search services.
/// </summary>
public class MobileAppService
{
    private readonly AuthService _authService;
    private readonly DashboardService _dashboardService;
    private readonly WorkflowEngineService _workflowEngine;
    private readonly DocumentService _documentService;
    private readonly SearchService _searchService;
    private readonly MobileService _mobileService;
    private readonly ICurrentUserService _currentUser;
    private readonly IApplicationDbContext _db;

    public MobileAppService(
        AuthService authService,
        DashboardService dashboardService,
        WorkflowEngineService workflowEngine,
        DocumentService documentService,
        SearchService searchService,
        MobileService mobileService,
        ICurrentUserService currentUser,
        IApplicationDbContext db)
    {
        _authService = authService;
        _dashboardService = dashboardService;
        _workflowEngine = workflowEngine;
        _documentService = documentService;
        _searchService = searchService;
        _mobileService = mobileService;
        _currentUser = currentUser;
        _db = db;
    }

    public async Task<MobileLoginResponse> LoginAsync(MobileLoginRequest request, CancellationToken cancellationToken = default)
    {
        var login = await _authService.LoginAsync(new LoginRequest(request.Username, request.Password), cancellationToken);
        var capabilities = BuildCapabilities(login.User);
        EnsureMobileAllowed(capabilities);

        if (!string.IsNullOrWhiteSpace(request.DeviceToken))
        {
            var userId = IdParsing.ParseRequired(login.User.Id, "userId");
            await _mobileService.RegisterDeviceForUserAsync(
                userId,
                new RegisterPushDeviceRequest(
                    string.IsNullOrWhiteSpace(request.Platform) ? "android" : request.Platform,
                    request.DeviceToken),
                cancellationToken);
        }

        return new MobileLoginResponse(
            login.AccessToken,
            login.ExpiresAtUtc,
            MapUser(login.User),
            capabilities);
    }

    public async Task<MobileDashboardDto> GetDashboardAsync(CancellationToken cancellationToken = default)
    {
        var personal = await _dashboardService.GetPersonalDashboardAsync(cancellationToken);
        var reviews = await _dashboardService.GetDocumentsForReviewAsync(cancellationToken);
        var history = await _searchService.SearchAsync(
            new SearchRequest(
                Query: null,
                ArchiveDocumentId: null,
                OwnerUserId: null,
                ApproverUserId: null,
                Status: null,
                MinAmount: null,
                MaxAmount: null,
                FromUtc: null,
                ToUtc: null,
                Skip: 0,
                Take: 100,
                RepositoryOnly: true),
            cancellationToken);

        var approvals = personal.PendingMyApproval
            .Concat(personal.DelegatedPendingApproval)
            .ToList();

        var user = await GetCurrentMobileUserAsync(cancellationToken);
        var capabilities = BuildCapabilitiesFromCurrentUser();

        return new MobileDashboardDto(
            user,
            capabilities,
            approvals.Count,
            reviews.Count,
            history.Items.Count,
            approvals.Take(5).Select(MapDashboardItem).ToList(),
            reviews.Take(5).Select(MapDashboardItem).ToList());
    }

    public async Task<IReadOnlyList<MobileDocumentListItemDto>> GetApprovalInboxAsync(CancellationToken cancellationToken = default)
    {
        var personal = await _dashboardService.GetPersonalDashboardAsync(cancellationToken);
        return personal.PendingMyApproval
            .Concat(personal.DelegatedPendingApproval)
            .Select(MapDashboardItem)
            .ToList();
    }

    public async Task<DocumentDto> ApproveAsync(int stepId, MobileActionRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Comment))
        {
            throw new DomainException("A comment is required before approving.");
        }

        return await _workflowEngine.ApproveAsync(
            stepId,
            new WorkflowActionRequest(request.Comment),
            cancellationToken);
    }

    public async Task<DocumentDto> RejectAsync(int stepId, MobileActionRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Comment))
        {
            throw new DomainException("A comment/reason is required when rejecting.");
        }

        return await _workflowEngine.RejectAsync(
            stepId,
            new WorkflowActionRequest(request.Comment),
            cancellationToken);
    }

    public async Task<DocumentDto> ReturnAsync(int stepId, MobileActionRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Comment))
        {
            throw new DomainException("A comment/reason is required when returning for correction.");
        }

        return await _workflowEngine.ReturnAsync(
            stepId,
            new WorkflowActionRequest(request.Comment),
            cancellationToken);
    }

    public async Task<IReadOnlyList<MobileDocumentListItemDto>> GetReviewInboxAsync(CancellationToken cancellationToken = default)
    {
        var reviews = await _dashboardService.GetDocumentsForReviewAsync(cancellationToken);
        return reviews.Select(MapDashboardItem).ToList();
    }

    public async Task<DocumentDto> CompleteReviewAsync(
        int documentId,
        MobileActionRequest request,
        CancellationToken cancellationToken = default)
    {
        return await _documentService.CompleteReviewerReviewAsync(
            documentId,
            new CompleteReviewerReviewRequest(request.Comment),
            cancellationToken);
    }

    public async Task<DocumentDto> AddReviewerAsync(
        int documentId,
        string reviewerUserId,
        CancellationToken cancellationToken = default)
    {
        return await _documentService.AddReviewerAsync(
            documentId,
            new AddReviewerRequest(reviewerUserId),
            cancellationToken);
    }

    /// <summary>Active users for reviewer / approver dropdowns (aligned with web create form).</summary>
    public async Task<IReadOnlyList<MobileUserOptionDto>> GetReviewerOptionsAsync(
        string? query = null,
        bool excludeSelf = true,
        CancellationToken cancellationToken = default)
    {
        var users = await _authService.GetReviewerOptionsAsync(query, excludeSelf, cancellationToken);
        return users.Select(u => new MobileUserOptionDto(
            u.Id,
            u.DisplayName,
            u.Email,
            u.Title ?? string.Empty,
            u.DepartmentId,
            u.DepartmentName,
            u.Roles.Select(r => r.Code).ToList())).ToList();
    }

    public async Task<MobileHistoryResultDto> GetHistoryAsync(
        string? query,
        int skip = 0,
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        var result = await _searchService.SearchAsync(
            new SearchRequest(
                Query: query,
                ArchiveDocumentId: null,
                OwnerUserId: null,
                ApproverUserId: null,
                Status: null,
                MinAmount: null,
                MaxAmount: null,
                FromUtc: null,
                ToUtc: null,
                Skip: Math.Max(0, skip),
                Take: Math.Clamp(take, 1, 100),
                RepositoryOnly: true),
            cancellationToken);

        return new MobileHistoryResultDto(
            result.TotalCount,
            result.Items.Select(MapSearchItem).ToList());
    }

    private async Task<MobileUserDto> GetCurrentMobileUserAsync(CancellationToken cancellationToken)
    {
        var row = await _db.Users.AsNoTracking()
            .Where(u => u.Id == _currentUser.UserId)
            .Select(u => new
            {
                u.Id,
                u.DisplayName,
                u.Email,
                u.Title,
                u.DepartmentId,
                DepartmentName = u.Department.Name
            })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new DomainException("Current user not found.");

        return new MobileUserDto(
            IdParsing.ToApi(row.Id),
            row.DisplayName,
            row.Email,
            row.Title,
            IdParsing.ToApi(row.DepartmentId),
            row.DepartmentName,
            _currentUser.Roles.ToList());
    }

    private MobileCapabilitiesDto BuildCapabilitiesFromCurrentUser()
    {
        var canApprove = _currentUser.HasPermission(PermissionCatalog.Actions.DocumentsApprove)
                         || _currentUser.IsInRole(RoleNames.Approver)
                         || _currentUser.IsInRole(RoleNames.DepartmentAdmin)
                         || _currentUser.IsInRole(RoleNames.SuperAdmin);
        const bool canReview = true;
        var canViewHistory = _currentUser.HasPermission(PermissionCatalog.Nav.Repository)
                             || _currentUser.IsInRole(RoleNames.Approver)
                             || _currentUser.IsInRole(RoleNames.MakerOwner)
                             || _currentUser.IsInRole(RoleNames.DepartmentAdmin)
                             || _currentUser.IsInRole(RoleNames.Auditor)
                             || _currentUser.IsInRole(RoleNames.SuperAdmin);
        var canCreate = _currentUser.HasPermission(PermissionCatalog.Actions.DocumentsCreate)
                        || _currentUser.HasPermission(PermissionCatalog.Nav.DocumentsNew)
                        || _currentUser.IsInRole(RoleNames.MakerOwner)
                        || _currentUser.IsInRole(RoleNames.DepartmentAdmin)
                        || _currentUser.IsInRole(RoleNames.SuperAdmin);

        return new MobileCapabilitiesDto(canApprove, canReview, canViewHistory, canCreate);
    }

    private static MobileCapabilitiesDto BuildCapabilities(UserSummaryDto user)
    {
        var roles = user.Roles.Select(r => r.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var perms = user.Permissions.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var canApprove = perms.Contains(PermissionCatalog.Actions.DocumentsApprove)
                         || roles.Contains(RoleNames.Approver)
                         || roles.Contains(RoleNames.DepartmentAdmin)
                         || roles.Contains(RoleNames.SuperAdmin);
        const bool canReview = true;
        var canViewHistory = perms.Contains(PermissionCatalog.Nav.Repository)
                             || roles.Contains(RoleNames.Approver)
                             || roles.Contains(RoleNames.MakerOwner)
                             || roles.Contains(RoleNames.DepartmentAdmin)
                             || roles.Contains(RoleNames.Auditor)
                             || roles.Contains(RoleNames.SuperAdmin);
        var canCreate = perms.Contains(PermissionCatalog.Actions.DocumentsCreate)
                        || perms.Contains(PermissionCatalog.Nav.DocumentsNew)
                        || roles.Contains(RoleNames.MakerOwner)
                        || roles.Contains(RoleNames.DepartmentAdmin)
                        || roles.Contains(RoleNames.SuperAdmin);

        return new MobileCapabilitiesDto(canApprove, canReview, canViewHistory, canCreate);
    }

    private static void EnsureMobileAllowed(MobileCapabilitiesDto capabilities)
    {
        if (!capabilities.CanApprove && !capabilities.CanReview && !capabilities.CanCreate)
        {
            throw new DomainException("This account cannot use the mobile app.");
        }
    }

    private static MobileUserDto MapUser(UserSummaryDto user) => new(
        user.Id,
        user.DisplayName,
        user.Email,
        user.Title ?? string.Empty,
        user.DepartmentId,
        user.DepartmentName,
        user.Roles.Select(r => r.Code).ToList());

    private static MobileDocumentListItemDto MapDashboardItem(DashboardDocumentItemDto item) => new(
        item.DocumentId,
        item.RecordNumber,
        ArchiveDocumentId: null,
        item.Subject,
        item.Status,
        item.OwnerUserId,
        OwnerDisplayName: string.Empty,
        item.WorkflowName,
        item.SubmittedAtUtc,
        item.DueAtUtc,
        item.IsSlaBreached,
        item.SlaClassification,
        item.ActiveStepId,
        item.IsDelegated);

    private static MobileDocumentListItemDto MapSearchItem(SearchResultItemDto item) => new(
        item.DocumentId,
        item.RecordNumber,
        item.ArchiveDocumentId,
        item.Subject,
        item.Status,
        item.OwnerUserId,
        item.OwnerDisplayName,
        WorkflowName: null,
        item.SubmittedAtUtc,
        DueAtUtc: null,
        IsSlaBreached: false,
        SlaClassification: null,
        ActiveStepId: null,
        IsDelegated: false);
}
