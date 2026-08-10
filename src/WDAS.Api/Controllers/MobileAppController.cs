using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WDAS.Application.Models;
using WDAS.Application.Services;

namespace WDAS.Api.Controllers;

/// <summary>
/// Dedicated APIs for the VeriFlow mobile app.
/// Screens: Approval Inbox, Reviewer Inbox, History, create pickers.
/// </summary>
[ApiController]
[Route("api/mobile/v1")]
public class MobileAppController : ControllerBase
{
    private readonly MobileAppService _mobileApp;
    private readonly MobileService _mobileService;

    public MobileAppController(MobileAppService mobileApp, MobileService mobileService)
    {
        _mobileApp = mobileApp;
        _mobileService = mobileService;
    }

    /// <summary>
    /// Login — returns JWT + capabilities (approve / review / history / create).
    /// Optional <c>deviceToken</c> + <c>platform</c> register the device for FCM in the same request.
    /// </summary>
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

    /// <summary>Approve the active workflow step. Comment is required. Use <c>activeStepId</c> from the inbox item.</summary>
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
        [FromBody] MobileActionRequest? request,
        CancellationToken cancellationToken)
    {
        return Ok(await _mobileApp.RejectAsync(stepId, request ?? new MobileActionRequest(null), cancellationToken));
    }

    /// <summary>Return the active workflow step for correction. Comment/reason is required.</summary>
    [HttpPost("approvals/{stepId:int}/return")]
    [Authorize]
    public async Task<ActionResult<DocumentDto>> Return(
        int stepId,
        [FromBody] MobileActionRequest? request,
        CancellationToken cancellationToken)
    {
        return Ok(await _mobileApp.ReturnAsync(stepId, request ?? new MobileActionRequest(null), cancellationToken));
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

    /// <summary>Add a reviewer while the document is in approval (current approver only).</summary>
    [HttpPost("documents/{documentId:int}/reviewers")]
    [Authorize]
    public async Task<ActionResult<DocumentDto>> AddReviewer(
        int documentId,
        [FromBody] AddReviewerRequest request,
        CancellationToken cancellationToken)
    {
        return Ok(await _mobileApp.AddReviewerAsync(documentId, request.ReviewerUserId, cancellationToken));
    }

    /// <summary>
    /// Active users for reviewer / approver / download-ACL dropdowns on mobile create/edit.
    /// Same data as <c>GET /api/users/reviewers</c>.
    /// </summary>
    [HttpGet("reviewers")]
    [Authorize]
    public async Task<ActionResult<IReadOnlyList<MobileUserOptionDto>>> Reviewers(
        [FromQuery] string? query,
        [FromQuery] bool excludeSelf = true,
        CancellationToken cancellationToken = default)
    {
        return Ok(await _mobileApp.GetReviewerOptionsAsync(query, excludeSelf, cancellationToken));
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

    /// <summary>Register this device for FCM / Expo push notifications.</summary>
    [HttpPost("devices")]
    [Authorize]
    public async Task<IActionResult> RegisterDevice(
        [FromBody] RegisterPushDeviceRequest request,
        CancellationToken cancellationToken)
    {
        await _mobileService.RegisterDeviceAsync(request, cancellationToken);
        return NoContent();
    }

    /// <summary>Deactivate a previously registered push device token (e.g. on logout).</summary>
    [HttpDelete("devices")]
    [Authorize]
    public async Task<IActionResult> UnregisterDevice(
        [FromBody] UnregisterPushDeviceRequest request,
        CancellationToken cancellationToken)
    {
        await _mobileService.UnregisterDeviceAsync(request, cancellationToken);
        return NoContent();
    }

    /// <summary>Push/FCM status for this user (enabled, FCM configured, device count).</summary>
    [HttpGet("devices/status")]
    [Authorize]
    public async Task<ActionResult<PushDeviceStatusDto>> DeviceStatus(CancellationToken cancellationToken)
    {
        return Ok(await _mobileService.GetDeviceStatusAsync(cancellationToken));
    }

    /// <summary>Send a test FCM/Expo push to this user's registered devices.</summary>
    [HttpPost("devices/test")]
    [Authorize]
    public async Task<ActionResult<TestPushResultDto>> TestPush(CancellationToken cancellationToken)
    {
        return Ok(await _mobileService.SendTestPushAsync(cancellationToken));
    }
}
