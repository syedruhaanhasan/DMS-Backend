using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WDAS.Application.Models;
using WDAS.Application.Services;

namespace WDAS.Api.Controllers;

/// <summary>
/// Dedicated APIs for the VeriFlow mobile app.
/// Screens: Approval Inbox, Reviewer Inbox, History.
/// </summary>
[ApiController]
[Route("api/mobile/v1")]
public class MobileAppController : ControllerBase
{
    private readonly MobileAppService _mobileApp;

    public MobileAppController(MobileAppService mobileApp)
    {
        _mobileApp = mobileApp;
    }

    /// <summary>Login — returns JWT + capabilities (approve / review / history).</summary>
    [HttpPost("auth/login")]
    [AllowAnonymous]
    public async Task<ActionResult<MobileLoginResponse>> Login(
        [FromBody] MobileLoginRequest request,
        CancellationToken cancellationToken)
    {
        return Ok(await _mobileApp.LoginAsync(request, cancellationToken));
    }

    /// <summary>User-based dashboard counts + recent approval/review items.</summary>
    [HttpGet("dashboard")]
    [Authorize]
    public async Task<ActionResult<MobileDashboardDto>> Dashboard(CancellationToken cancellationToken)
    {
        return Ok(await _mobileApp.GetDashboardAsync(cancellationToken));
    }

    /// <summary>Approval Inbox — documents awaiting this user's approval (incl. delegated).</summary>
    [HttpGet("approvals")]
    [Authorize]
    public async Task<ActionResult<IReadOnlyList<MobileDocumentListItemDto>>> ApprovalInbox(
        CancellationToken cancellationToken)
    {
        return Ok(await _mobileApp.GetApprovalInboxAsync(cancellationToken));
    }

    /// <summary>Approve the active workflow step. Use <c>activeStepId</c> from the inbox item.</summary>
    [HttpPost("approvals/{stepId:int}/approve")]
    [Authorize]
    public async Task<ActionResult<DocumentDto>> Approve(
        int stepId,
        [FromBody] MobileActionRequest? request,
        CancellationToken cancellationToken)
    {
        return Ok(await _mobileApp.ApproveAsync(stepId, request ?? new MobileActionRequest(null), cancellationToken));
    }

    /// <summary>Reject the active workflow step. Comment/reason is required.</summary>
    [HttpPost("approvals/{stepId:int}/reject")]
    [Authorize]
    public async Task<ActionResult<DocumentDto>> Reject(
        int stepId,
        [FromBody] MobileActionRequest request,
        CancellationToken cancellationToken)
    {
        return Ok(await _mobileApp.RejectAsync(stepId, request, cancellationToken));
    }

    /// <summary>Reviewer Inbox — documents waiting for this user's review.</summary>
    [HttpGet("reviews")]
    [Authorize]
    public async Task<ActionResult<IReadOnlyList<MobileDocumentListItemDto>>> ReviewInbox(
        CancellationToken cancellationToken)
    {
        return Ok(await _mobileApp.GetReviewInboxAsync(cancellationToken));
    }

    /// <summary>Complete reviewer review for a document.</summary>
    [HttpPost("reviews/{documentId:int}/complete")]
    [Authorize]
    public async Task<ActionResult<DocumentDto>> CompleteReview(
        int documentId,
        [FromBody] MobileActionRequest? request,
        CancellationToken cancellationToken)
    {
        return Ok(await _mobileApp.CompleteReviewAsync(
            documentId,
            request ?? new MobileActionRequest(null),
            cancellationToken));
    }

    /// <summary>
    /// History — completed/terminal documents visible to this user
    /// (own history; department admins see their department).
    /// </summary>
    [HttpGet("history")]
    [Authorize]
    public async Task<ActionResult<MobileHistoryResultDto>> History(
        [FromQuery] string? query,
        [FromQuery] int skip = 0,
        [FromQuery] int take = 50,
        CancellationToken cancellationToken = default)
    {
        return Ok(await _mobileApp.GetHistoryAsync(query, skip, take, cancellationToken));
    }
}
