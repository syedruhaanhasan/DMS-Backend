using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using WDAS.Application;
using WDAS.Application.Abstractions;
using WDAS.Application.Models;
using WDAS.Domain.Entities;
using WDAS.Domain.Enums;
using WDAS.Domain.Exceptions;
using WDAS.Domain.Services;

namespace WDAS.Application.Services;

public class DocumentService
{
    private readonly IApplicationDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IClock _clock;
    private readonly ApprovalChainResolver _chainResolver = new();
    private readonly IDocumentSearchIndexer _searchIndexer;
    private readonly INotificationDispatcher _notifications;

    public DocumentService(
        IApplicationDbContext db,
        ICurrentUserService currentUser,
        IClock clock,
        IDocumentSearchIndexer searchIndexer,
        INotificationDispatcher notifications)
    {
        _db = db;
        _currentUser = currentUser;
        _clock = clock;
        _searchIndexer = searchIndexer;
        _notifications = notifications;
    }

    public async Task<DocumentDto> CreateDocumentAsync(CreateDocumentRequest request, CancellationToken cancellationToken = default)
    {
        var owner = await GetCurrentUserEntityAsync(cancellationToken);
        var workflowId = IdParsing.ParseRequired(request.WorkflowId, "Workflow id");
        var workflow = await _db.Workflows
            .Include(w => w.Versions)
            .FirstOrDefaultAsync(w => w.Id == workflowId, cancellationToken)
            ?? throw new DomainException("Workflow not found.");

        if (!workflow.IsActive)
        {
            throw new DomainException("This workflow is inactive. Activate it under Configuration → Workflows or choose another workflow.");
        }

        var activeVersion = workflow.Versions
            .Where(v => v.State == WorkflowVersionState.Active)
            .OrderByDescending(v => v.VersionNumber)
            .FirstOrDefault()
            ?? throw new DomainException(
                $"Workflow '{workflow.Name}' has no published version. Open Configuration → Workflows and publish the workflow before creating documents.");

        var adHocIds = ParseAdHocFromRequest(request.AdHocApproverUserIds);
        ValidateAdHocRequirements(activeVersion, adHocIds);

        var now = _clock.UtcNow;
        var document = new Document
        {
            OwnerUserId = owner.Id,
            DepartmentId = owner.DepartmentId,
            WorkflowId = workflow.Id,
            WorkflowVersionId = null,
            ToRecipients = request.ToRecipients,
            FromDisplay = $"{owner.DisplayName} <{owner.Email}>",
            Subject = request.Subject,
            BodyHtml = request.BodyHtml,
            Amount = request.Amount,
            Priority = request.Priority,
            Status = DocumentStatus.Draft,
            RevisionNumber = 1,
            AdHocApproverUserIdsJson = adHocIds is null
                ? null
                : JsonSerializer.Serialize(adHocIds),
            CreatorReviewerUserIdsJson = SerializeCreatorReviewerIds(request.Recipients),
            DownloadAllowedUserIdsJson = SerializeDownloadAllowedIds(request.DownloadAllowedUserIds),
            CreatedAtUtc = now
        };

        foreach (var recipient in request.Recipients)
        {
            var reviewerUserId = ParseReviewerUserId(recipient.ReviewerUserId);
            document.Recipients.Add(new DocumentRecipient
            {
                RecipientName = recipient.RecipientName,
                RecipientEmail = recipient.RecipientEmail,
                // Reviewers added by the creator are informational recipients tied to a known user.
                ReviewerUserId = reviewerUserId,
                AddedByUserId = reviewerUserId is null ? null : owner.Id,
                CreatedAtUtc = now
            });
        }

        _db.Add(document);

        // Persist the document first so identity DocumentId exists before workflow steps are inserted.
        await SaveAsync(cancellationToken);

        if (request.Submit)
        {
            await EnsureCreatorReviewersMaterializedAsync(document, cancellationToken);
            await ApplySubmitAsync(document, request.IdempotencyKey, cancellationToken);
            await SaveAsync(cancellationToken);
        }

        return await GetDocumentDtoAsync(document.Id, cancellationToken);
    }

    public async Task<DocumentDto> UpdateDocumentAsync(int documentId, UpdateDocumentRequest request, CancellationToken cancellationToken = default)
    {
        // Avoid loading recipients when submitting — tracked recipient rows were causing
        // DELETE+UPDATE concurrency conflicts in the same SaveChanges batch.
        IQueryable<Document> query = _db.Documents.Include(d => d.Owner);
        if (!request.Submit && request.Recipients is not null)
        {
            query = query.Include(d => d.Recipients);
        }
        else if (request.Submit)
        {
            query = query.Include(d => d.Recipients);
        }

        var document = await query.FirstOrDefaultAsync(d => d.Id == documentId, cancellationToken)
            ?? throw new DomainException("Document not found.");
        EnsureOwner(document);

        if (document.Status is DocumentStatus.Finalized or DocumentStatus.Cancelled)
        {
            throw new DomainException("Document cannot be edited in its current state.");
        }

        if (document.IsBodyLocked && document.Status is not DocumentStatus.ReturnedForCorrection)
        {
            throw new DomainException("Document body is locked and cannot be edited.");
        }

        if (document.Status is not (DocumentStatus.Draft or DocumentStatus.ReturnedForCorrection))
        {
            throw new DomainException("Only draft or returned documents can be edited.");
        }

        document.Subject = request.Subject;
        document.BodyHtml = request.BodyHtml;
        document.Amount = request.Amount;
        document.Priority = request.Priority;
        if (!string.IsNullOrWhiteSpace(request.ToRecipients))
        {
            document.ToRecipients = request.ToRecipients;
        }

        if (request.AdHocApproverUserIds is not null)
        {
            var adHocIds = ParseAdHocFromRequest(request.AdHocApproverUserIds) ?? [];
            document.AdHocApproverUserIdsJson = adHocIds.Count == 0
                ? null
                : JsonSerializer.Serialize(adHocIds);
        }

        if (request.DownloadAllowedUserIds is not null)
        {
            document.DownloadAllowedUserIdsJson = SerializeDownloadAllowedIds(request.DownloadAllowedUserIds);
        }

        document.UpdatedAtUtc = _clock.UtcNow;

        // Never mutate recipients during submit — only when explicitly editing without submit.
        if (!request.Submit && request.Recipients is not null)
        {
            var previousRecipients = document.Recipients.ToList();
            foreach (var previous in previousRecipients)
            {
                document.Recipients.Remove(previous);
            }

            foreach (var recipient in request.Recipients)
            {
                var reviewerUserId = ParseReviewerUserId(recipient.ReviewerUserId);
                document.Recipients.Add(new DocumentRecipient
                {
                    DocumentId = document.Id,
                    RecipientName = recipient.RecipientName,
                    RecipientEmail = recipient.RecipientEmail,
                    ReviewerUserId = reviewerUserId,
                    AddedByUserId = reviewerUserId is null ? null : document.OwnerUserId,
                    CreatedAtUtc = _clock.UtcNow
                });
            }

            document.CreatorReviewerUserIdsJson = SerializeCreatorReviewerIds(request.Recipients);
        }

        if (request.Submit)
        {
            await EnsureCreatorReviewersMaterializedAsync(document, cancellationToken);
            await ApplySubmitAsync(document, request.IdempotencyKey, cancellationToken);
            await SaveAsync(cancellationToken);
            return await GetDocumentDtoAsync(document.Id, cancellationToken);
        }

        await SaveAsync(cancellationToken);
        return await GetDocumentDtoAsync(document.Id, cancellationToken);
    }

    public async Task<DocumentDto> GetDocumentAsync(int documentId, CancellationToken cancellationToken = default)
    {
        var document = await LoadDocumentAsync(documentId, cancellationToken);
        EnsureCanView(document);
        await MarkSeenByApproverIfApplicableAsync(document, cancellationToken);
        return MapDocument(document);
    }

    public async Task<IReadOnlyList<DocumentRevisionSummaryDto>> ListRevisionsAsync(
        int documentId,
        CancellationToken cancellationToken = default)
    {
        var document = await LoadDocumentAsync(documentId, cancellationToken);
        EnsureCanView(document);

        var currentRev = document.RevisionNumber < 1 ? 1 : document.RevisionNumber;
        var snapshots = await _db.DocumentRevisions.AsNoTracking()
            .Where(r => r.DocumentId == documentId)
            .OrderBy(r => r.RevisionNumber)
            .ToListAsync(cancellationToken);

        var byNumber = snapshots.ToDictionary(r => r.RevisionNumber);
        var maxRev = Math.Max(currentRev, byNumber.Keys.DefaultIfEmpty(0).Max());
        var maxCycle = document.WorkflowSteps.Select(s => s.ApprovalCycle).DefaultIfEmpty(1).Max();

        var list = new List<DocumentRevisionSummaryDto>();
        for (var n = 1; n <= maxRev; n++)
        {
            byNumber.TryGetValue(n, out var snap);
            var isCurrent = n == currentRev;
            var cycle = snap?.ApprovalCycle
                ?? (document.WorkflowSteps.Any(s => s.ApprovalCycle == n) ? n : (int?)null)
                ?? (isCurrent ? maxCycle : null);
            list.Add(new DocumentRevisionSummaryDto(
                n,
                snap?.Subject ?? (isCurrent ? document.Subject : $"Version {n}"),
                snap?.SubmittedAtUtc ?? (isCurrent ? document.SubmittedAtUtc : null),
                cycle,
                isCurrent));
        }

        return list;
    }

    public async Task<DocumentRevisionDetailDto> GetRevisionAsync(
        int documentId,
        int revisionNumber,
        CancellationToken cancellationToken = default)
    {
        if (revisionNumber < 1)
        {
            throw new DomainException("Revision number must be at least 1.");
        }

        var document = await LoadDocumentAsync(documentId, cancellationToken);
        EnsureCanView(document);

        var currentRev = document.RevisionNumber < 1 ? 1 : document.RevisionNumber;
        var snapshot = await _db.DocumentRevisions.AsNoTracking()
            .FirstOrDefaultAsync(r => r.DocumentId == documentId && r.RevisionNumber == revisionNumber, cancellationToken);

        var isCurrent = revisionNumber == currentRev;
        var approvalCycle = snapshot?.ApprovalCycle
            ?? (document.WorkflowSteps.Any(s => s.ApprovalCycle == revisionNumber) ? revisionNumber : (int?)null)
            ?? (isCurrent ? document.WorkflowSteps.Select(s => s.ApprovalCycle).DefaultIfEmpty(1).Max() : revisionNumber);

        var cycleSteps = document.WorkflowSteps
            .Where(s => s.ApprovalCycle == approvalCycle)
            .OrderBy(s => s.StepOrder)
            .ToList();
        var stepIds = cycleSteps.Select(s => s.Id).ToHashSet();

        var recipients = document.Recipients
            .Where(r => r.ReviewerUserId != null && (
                (r.ReturnWorkflowStepId.HasValue && stepIds.Contains(r.ReturnWorkflowStepId.Value)) ||
                (!r.ReturnWorkflowStepId.HasValue && (isCurrent || revisionNumber == 1))))
            .ToList();

        // If this is an older revision with no creator-gated match, still include approver-added
        // reviewers whose return step is in this cycle (already covered). For cycle-only history
        // without ReturnWorkflowStepId match, include reviewers added by approvers of this cycle.
        if (recipients.Count == 0)
        {
            var cycleApproverIds = cycleSteps
                .Where(s => s.ApproverUserId.HasValue)
                .Select(s => s.ApproverUserId!.Value)
                .ToHashSet();
            recipients = document.Recipients
                .Where(r => r.ReviewerUserId != null &&
                            r.AddedByUserId.HasValue &&
                            cycleApproverIds.Contains(r.AddedByUserId.Value))
                .ToList();
        }

        var subject = snapshot?.Subject ?? (isCurrent ? document.Subject : $"Version {revisionNumber}");
        var body = snapshot?.BodyHtml ?? (isCurrent ? document.BodyHtml : "<p><em>Content was not archived for this version.</em></p>");
        var amount = snapshot?.Amount ?? (isCurrent ? document.Amount : null);
        var priority = snapshot?.Priority ?? (isCurrent ? document.Priority : DocumentPriority.Normal);

        return new DocumentRevisionDetailDto(
            revisionNumber,
            isCurrent,
            subject,
            body,
            amount,
            priority,
            snapshot?.SubmittedAtUtc ?? (isCurrent ? document.SubmittedAtUtc : null),
            approvalCycle,
            recipients.Select(r => new DocumentRecipientDto(
                IdParsing.ToApi(r.Id),
                r.RecipientName,
                r.RecipientEmail,
                r.ReviewerUserId is int ru ? IdParsing.ToApi(ru) : null,
                r.AddedByUserId is int ab ? IdParsing.ToApi(ab) : null,
                r.ReviewedAtUtc,
                r.ReviewComment,
                r.ReturnWorkflowStepId is int rs ? IdParsing.ToApi(rs) : null)).ToList(),
            cycleSteps.Select(s => new WorkflowStepDto(
                IdParsing.ToApi(s.Id),
                s.StepOrder,
                s.ApprovalCycle < 1 ? 1 : s.ApprovalCycle,
                s.ApproverUserId is int au ? IdParsing.ToApi(au) : null,
                s.ApproverUser?.DisplayName,
                s.GroupName,
                s.Status,
                s.ActivatedAtUtc,
                s.CompletedAtUtc,
                s.SlaDueAtUtc,
                s.IsSlaBreached,
                s.Actions.OrderBy(a => a.ActionAtUtc).Select(a => new WorkflowStepActionDto(
                    IdParsing.ToApi(a.Id),
                    IdParsing.ToApi(a.ActorUserId),
                    a.Actor?.DisplayName ?? "Unknown",
                    a.ActionType,
                    a.Comment,
                    a.ActionAtUtc)).ToList())).ToList());
    }

    /// <summary>
    /// The first time the assigned approver of the active step opens a document, record it as
    /// "read" so the owner can see their document has been viewed by the approver.
    /// </summary>
    private async Task MarkSeenByApproverIfApplicableAsync(Document document, CancellationToken cancellationToken)
    {
        var activeStep = document.WorkflowSteps
            .Where(s => s.Status == WorkflowStepStatus.Active && s.ApproverUserId == _currentUser.UserId)
            .OrderBy(s => s.StepOrder)
            .FirstOrDefault();

        if (activeStep is null || activeStep.SeenByApproverAtUtc is not null)
        {
            return;
        }

        activeStep.SeenByApproverAtUtc = _clock.UtcNow;
        await SaveAsync(cancellationToken);
    }

    /// <summary>
    /// Lets the current approver attach a reviewer while it is their turn. The document is sent
    /// to the reviewer first; when they finish, it returns to this approver to approve/reject.
    /// </summary>
    public async Task<DocumentDto> AddReviewerAsync(int documentId, AddReviewerRequest request, CancellationToken cancellationToken = default)
    {
        var reviewerId = IdParsing.ParseRequired(request.ReviewerUserId, "Reviewer user id");

        var document = await _db.Documents
            .Include(d => d.Recipients)
            .Include(d => d.WorkflowSteps)
            .FirstOrDefaultAsync(d => d.Id == documentId, cancellationToken)
            ?? throw new DomainException("Document not found.");

        if (document.Status != DocumentStatus.InApproval)
        {
            throw new DomainException("Reviewers can only be added while the document is in approval.");
        }

        var activeStep = document.WorkflowSteps
            .FirstOrDefault(s => s.Status == WorkflowStepStatus.Active && s.ApproverUserId == _currentUser.UserId)
            ?? throw new DomainException("Only the current approver can add a reviewer.");

        // Each approver may add at most one reviewer.
        if (document.Recipients.Any(r => r.AddedByUserId == _currentUser.UserId))
        {
            throw new DomainException("You have already added a reviewer to this document.");
        }

        if (reviewerId == _currentUser.UserId)
        {
            throw new DomainException("You cannot add yourself as a reviewer.");
        }

        if (document.Recipients.Any(r => r.ReviewerUserId == reviewerId))
        {
            throw new DomainException("This user is already a reviewer on this document.");
        }

        var reviewer = await _db.Users.FirstOrDefaultAsync(u => u.Id == reviewerId, cancellationToken)
            ?? throw new DomainException("Reviewer not found.");
        if (reviewer.IsDisabledInApp || !reviewer.IsEnabledInAd)
        {
            throw new DomainException("Reviewer is not an active user.");
        }

        var now = _clock.UtcNow;
        document.Recipients.Add(new DocumentRecipient
        {
            DocumentId = document.Id,
            RecipientName = reviewer.DisplayName,
            RecipientEmail = reviewer.Email,
            ReviewerUserId = reviewer.Id,
            AddedByUserId = _currentUser.UserId,
            ReturnWorkflowStepId = activeStep.Id,
            CreatedAtUtc = now
        });

        activeStep.Status = WorkflowStepStatus.Paused;
        document.Status = DocumentStatus.PendingReviewerReview;
        document.ToRecipients = string.IsNullOrWhiteSpace(document.ToRecipients)
            ? reviewer.DisplayName
            : $"{document.ToRecipients}, {reviewer.DisplayName}";
        document.UpdatedAtUtc = now;

        await SaveAsync(cancellationToken);

        try
        {
            await _notifications.DispatchAsync(new NotificationRequest(
                NotificationEventType.AddedAsReviewer,
                reviewer.Id,
                null,
                document.Id,
                null,
                $"Document to review: {document.Subject}",
                "An approver has sent this document to you for review. Complete your review before they can approve it."),
                cancellationToken);
        }
        catch
        {
            // Never fail adding a reviewer because a notification could not be sent.
        }

        return await GetDocumentDtoAsync(document.Id, cancellationToken);
    }

    /// <summary>
    /// Reviewer marks review complete. Creator-gated reviews return to the owner; approver-gated
    /// reviews return to the approver who requested them.
    /// </summary>
    public async Task<DocumentDto> CompleteReviewerReviewAsync(
        int documentId,
        CompleteReviewerReviewRequest request,
        CancellationToken cancellationToken = default)
    {
        var document = await _db.Documents
            .Include(d => d.Recipients)
            .Include(d => d.WorkflowSteps)
            .FirstOrDefaultAsync(d => d.Id == documentId, cancellationToken)
            ?? throw new DomainException("Document not found.");

        if (document.Status != DocumentStatus.PendingReviewerReview)
        {
            throw new DomainException("Document is not awaiting reviewer review.");
        }

        var recipient = document.Recipients.FirstOrDefault(r =>
            r.ReviewerUserId == _currentUser.UserId &&
            r.ReviewedAtUtc == null)
            ?? throw new DomainException("You are not an assigned reviewer on this document, or you have already completed your review.");

        var now = _clock.UtcNow;
        recipient.ReviewedAtUtc = now;
        recipient.ReviewComment = string.IsNullOrWhiteSpace(request.Comment) ? null : request.Comment.Trim();
        recipient.UpdatedAtUtc = now;

        if (recipient.ReturnWorkflowStepId is int returnStepId)
        {
            var step = document.WorkflowSteps.FirstOrDefault(s => s.Id == returnStepId)
                ?? throw new DomainException("Approval step for this review could not be found.");

            step.Status = WorkflowStepStatus.Active;
            document.Status = DocumentStatus.InApproval;
            document.UpdatedAtUtc = now;

            await SaveAsync(cancellationToken);

            if (recipient.AddedByUserId is int approverUserId)
            {
                try
                {
                    await _notifications.DispatchAsync(new NotificationRequest(
                        NotificationEventType.ReviewCompleted,
                        approverUserId,
                        null,
                        document.Id,
                        step.Id,
                        $"Review complete: {document.Subject}",
                        "Your reviewer has finished. You can now approve or reject the document."),
                        cancellationToken);
                }
                catch
                {
                    // Never fail completing review because notification delivery failed.
                }
            }

            return await GetDocumentDtoAsync(document.Id, cancellationToken);
        }

        var creatorReviewerIds = ParseCreatorReviewerIds(document.CreatorReviewerUserIdsJson);
        var allCreatorReviewed = creatorReviewerIds.Count > 0
            ? creatorReviewerIds.All(id =>
                document.Recipients.Any(r => r.ReviewerUserId == id && r.ReviewedAtUtc != null))
            : document.Recipients
                .Where(r => r.ReviewerUserId != null && r.ReturnWorkflowStepId == null)
                .All(r => r.ReviewedAtUtc != null);

        if (allCreatorReviewed)
        {
            document.Status = DocumentStatus.PendingCreatorApproval;
            document.UpdatedAtUtc = now;
        }

        await SaveAsync(cancellationToken);

        if (allCreatorReviewed)
        {
            try
            {
                await _notifications.DispatchAsync(new NotificationRequest(
                    NotificationEventType.ReviewCompleted,
                    document.OwnerUserId,
                    null,
                    document.Id,
                    null,
                    $"Review complete: {document.Subject}",
                    "Your reviewer has finished reviewing the document. Send it for approval when you are ready."),
                    cancellationToken);
            }
            catch
            {
                // Never fail completing review because notification delivery failed.
            }
        }

        return await GetDocumentDtoAsync(document.Id, cancellationToken);
    }

    /// <summary>
    /// Owner reopens a rejected document for correction. Bumps revision (v2, v3, …)
    /// and unlocks the body so the same document can be edited and resubmitted.
    /// </summary>
    public async Task<DocumentDto> ReviseRejectedDocumentAsync(int documentId, CancellationToken cancellationToken = default)
    {
        var document = await _db.Documents
            .Include(d => d.Owner)
            .Include(d => d.Recipients)
            .FirstOrDefaultAsync(d => d.Id == documentId, cancellationToken)
            ?? throw new DomainException("Document not found.");
        EnsureOwner(document);

        if (document.Status == DocumentStatus.ReturnedForCorrection && !document.IsBodyLocked)
        {
            // Idempotent: already opened for correction (e.g. prior Update click succeeded).
            // Keep completed review history; only drop incomplete reviewers / creator gate.
            ClearPendingAssignedReviewers(document);
            document.CreatorReviewerUserIdsJson = null;
            await SaveAsync(cancellationToken);
            return await GetDocumentDtoAsync(document.Id, cancellationToken);
        }

        if (document.Status != DocumentStatus.Rejected)
        {
            throw new DomainException("Only rejected documents can be revised for a new version.");
        }

        // Freeze the rejected revision's content before opening a new version number.
        var priorCycle = await _db.WorkflowSteps.AsNoTracking()
            .Where(s => s.DocumentId == document.Id)
            .Select(s => (int?)s.ApprovalCycle)
            .MaxAsync(cancellationToken) ?? 1;
        await UpsertRevisionSnapshotAsync(document, priorCycle, cancellationToken);

        var now = _clock.UtcNow;
        document.RevisionNumber = document.RevisionNumber < 1 ? 2 : document.RevisionNumber + 1;
        document.Status = DocumentStatus.ReturnedForCorrection;
        document.IsBodyLocked = false;
        document.UpdatedAtUtc = now;

        // Preserve completed reviewer history (incl. approver-added reviews) for the workflow chart.
        // Clear only unfinished reviewers and the creator gate so resubmit starts fresh with approvers.
        ClearPendingAssignedReviewers(document);
        document.CreatorReviewerUserIdsJson = null;

        await SaveAsync(cancellationToken);
        return await GetDocumentDtoAsync(document.Id, cancellationToken);
    }

    /// <summary>
    /// Removes unfinished reviewers only. Completed reviews stay for workflow history display.
    /// </summary>
    internal static void ClearPendingAssignedReviewers(Document document)
    {
        var pending = document.Recipients
            .Where(r => r.ReviewerUserId != null && r.ReviewedAtUtc == null)
            .ToList();

        foreach (var reviewer in pending)
        {
            document.Recipients.Remove(reviewer);
        }
    }

    /// <summary>
    /// Removes all assigned reviewers from a document while keeping approver routing intact.
    /// </summary>
    internal static void ClearAssignedReviewers(Document document)
    {
        var reviewers = document.Recipients.Where(r => r.ReviewerUserId != null).ToList();
        if (reviewers.Count == 0 && string.IsNullOrWhiteSpace(document.CreatorReviewerUserIdsJson))
        {
            return;
        }

        foreach (var reviewer in reviewers)
        {
            document.Recipients.Remove(reviewer);
        }

        document.CreatorReviewerUserIdsJson = null;

        var remainingNames = document.Recipients
            .Where(r => r.ReviewerUserId is null)
            .Select(r => r.RecipientName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (remainingNames.Count > 0)
        {
            document.ToRecipients = string.Join(", ", remainingNames);
        }
    }

    public async Task DeleteDocumentAsync(int documentId, CancellationToken cancellationToken = default)
    {
        var document = await _db.Documents
            .Include(d => d.Recipients)
            .Include(d => d.Attachments)
            .Include(d => d.WorkflowSteps)
                .ThenInclude(s => s.Actions)
            .FirstOrDefaultAsync(d => d.Id == documentId, cancellationToken)
            ?? throw new DomainException("Document not found.");

        if (document.OwnerUserId != _currentUser.UserId)
        {
            throw new DomainException("Only the document owner can delete this document.");
        }

        if (document.Status is not (DocumentStatus.Draft or DocumentStatus.Cancelled))
        {
            throw new DomainException("Only draft or cancelled documents can be deleted.");
        }

        if (await _db.RepositoryDocuments.AnyAsync(r => r.SourceDocumentId == document.Id, cancellationToken))
        {
            throw new DomainException("Finalized documents cannot be deleted.");
        }

        var notifications = await _db.Notifications.Where(n => n.DocumentId == document.Id).ToListAsync(cancellationToken);
        _db.RemoveRange(notifications);

        var stepIds = document.WorkflowSteps.Select(s => s.Id).ToList();
        if (stepIds.Count > 0)
        {
            var externalSessions = await _db.ExternalApproverSessions
                .Where(s => stepIds.Contains(s.WorkflowStepId))
                .ToListAsync(cancellationToken);
            _db.RemoveRange(externalSessions);
        }

        foreach (var step in document.WorkflowSteps)
        {
            _db.RemoveRange(step.Actions);
        }

        _db.RemoveRange(document.WorkflowSteps);
        _db.RemoveRange(document.Attachments);
        _db.RemoveRange(document.Recipients);

        var searchIndex = await _db.DocumentSearchIndexes.FirstOrDefaultAsync(i => i.DocumentId == document.Id, cancellationToken);
        if (searchIndex is not null)
        {
            _db.RemoveRange(new[] { searchIndex });
        }

        _db.RemoveRange(new[] { document });
        await SaveAsync(cancellationToken);
    }

    public Task<DocumentDto> SubmitDocumentAsync(int documentId, string? idempotencyKey, CancellationToken cancellationToken = default) =>
        SubmitDocumentInternalAsync(documentId, idempotencyKey, cancellationToken);

    private async Task<DocumentDto> SubmitDocumentInternalAsync(int documentId, string? idempotencyKey, CancellationToken cancellationToken)
    {
        var document = await LoadDocumentForSubmitAsync(documentId, cancellationToken);
        EnsureOwner(document);

        if (!string.IsNullOrWhiteSpace(document.SubmitIdempotencyKey) &&
            !string.IsNullOrWhiteSpace(idempotencyKey) &&
            document.SubmitIdempotencyKey == idempotencyKey &&
            document.Status is not DocumentStatus.Draft
                and not DocumentStatus.ReturnedForCorrection
                and not DocumentStatus.PendingCreatorApproval)
        {
            return MapDocument(await LoadDocumentAsync(documentId, cancellationToken));
        }

        await EnsureCreatorReviewersMaterializedAsync(document, cancellationToken);
        await ApplySubmitAsync(document, idempotencyKey, cancellationToken);
        await SaveAsync(cancellationToken);
        return await GetDocumentDtoAsync(document.Id, cancellationToken);
    }

    public Task RunPostSubmitSideEffectsAsync(int documentId, CancellationToken cancellationToken = default) =>
        FinalizeSubmissionSideEffectsAsync(documentId, cancellationToken);

    /// <summary>
    /// Search index + notifications must not block the submit https response.
    /// Email/SMTP failures (e.g. Mailpit down) previously stalled "Submit for approval".
    /// </summary>
    private async Task FinalizeSubmissionSideEffectsAsync(int documentId, CancellationToken cancellationToken)
    {
        try
        {
            await _searchIndexer.IndexDocumentAsync(documentId, cancellationToken);
        }
        catch (Exception)
        {
            // Indexing can catch up later; submission already succeeded.
        }

        try
        {
            using var notifyCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            notifyCts.CancelAfter(TimeSpan.FromSeconds(4));
            await NotifySubmittedAsync(documentId, notifyCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Timed out — in-app/email can retry via jobs; don't fail submit.
        }
        catch (Exception)
        {
            // Notification failures must never fail document submission.
        }
    }

    private async Task ApplySubmitAsync(Document document, string? idempotencyKey, CancellationToken cancellationToken)
    {
        if (document.Status == DocumentStatus.PendingCreatorApproval)
        {
            await StartApprovalWorkflowAsync(document, idempotencyKey, cancellationToken);
            return;
        }

        if (document.Status is not (DocumentStatus.Draft or DocumentStatus.ReturnedForCorrection))
        {
            throw new DomainException("Document has already been submitted.");
        }

        var workflowVersion = await LoadActiveWorkflowVersionAsync(document.WorkflowId, cancellationToken);
        ValidateAdHocRequirements(workflowVersion, ParseAdHocIds(document.AdHocApproverUserIdsJson));

        if (document.Status == DocumentStatus.ReturnedForCorrection)
        {
            // Keep prior cycle steps/actions (through reject/return) visible on the document.
            await ArchivePriorApprovalCycleAsync(document, cancellationToken);
        }

        if (await RequiresReviewerGateAsync(document, cancellationToken))
        {
            await ArchivePriorApprovalCycleAsync(document, cancellationToken);
            // Only reset creator-gated reviewers — never wipe approver-added completed history.
            await ResetCreatorGatedReviewStateAsync(document.Id, cancellationToken);

            var now = _clock.UtcNow;
            foreach (var reviewer in document.Recipients.Where(r =>
                         r.ReviewerUserId != null && r.ReturnWorkflowStepId == null))
            {
                reviewer.ReviewedAtUtc = null;
                reviewer.ReviewComment = null;
                reviewer.UpdatedAtUtc = now;
            }

            document.IsBodyLocked = true;
            document.Status = DocumentStatus.PendingReviewerReview;
            document.WorkflowVersionId = null;
            document.SubmittedAtUtc = now;
            document.SubmitIdempotencyKey = idempotencyKey ?? Guid.NewGuid().ToString();
            document.UpdatedAtUtc = now;
            await UpsertRevisionSnapshotAsync(document, approvalCycle: null, cancellationToken);
            return;
        }

        if (await DocumentHasPendingReviewersAsync(document.Id, document.CreatorReviewerUserIdsJson, cancellationToken))
        {
            throw new DomainException("Document has reviewers who have not finished review. It cannot be sent for approval yet.");
        }

        await StartApprovalWorkflowAsync(document, idempotencyKey, cancellationToken);
    }

    private async Task EnsureCreatorReviewersMaterializedAsync(Document document, CancellationToken cancellationToken)
    {
        var creatorReviewerIds = ParseCreatorReviewerIds(document.CreatorReviewerUserIdsJson);
        if (creatorReviewerIds.Count == 0)
        {
            // Do not resurrect historical completed reviews into a new creator gate.
            return;
        }

        var now = _clock.UtcNow;
        var changed = false;
        foreach (var reviewerId in creatorReviewerIds)
        {
            if (document.Recipients.Any(r => r.ReviewerUserId == reviewerId))
            {
                continue;
            }

            var reviewer = await _db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == reviewerId, cancellationToken);

            document.Recipients.Add(new DocumentRecipient
            {
                DocumentId = document.Id,
                RecipientName = reviewer?.DisplayName ?? $"User {reviewerId}",
                RecipientEmail = reviewer?.Email,
                ReviewerUserId = reviewerId,
                AddedByUserId = document.OwnerUserId,
                CreatedAtUtc = now
            });
            changed = true;
        }

        if (changed)
        {
            await SaveAsync(cancellationToken);
        }
    }

    /// <summary>
    /// True when the document has at least one directory-linked reviewer (persisted in DB).
    /// </summary>
    private Task<bool> DocumentHasAssignedReviewersAsync(int documentId, CancellationToken cancellationToken) =>
        _db.DocumentRecipients.AsNoTracking()
            .AnyAsync(r => r.DocumentId == documentId && r.ReviewerUserId != null, cancellationToken);

    private async Task<bool> DocumentHasPendingReviewersAsync(
        int documentId,
        string? creatorReviewerUserIdsJson,
        CancellationToken cancellationToken)
    {
        var creatorReviewerIds = ParseCreatorReviewerIds(creatorReviewerUserIdsJson);
        if (creatorReviewerIds.Count > 0)
        {
            var reviewedIds = await _db.DocumentRecipients.AsNoTracking()
                .Where(r => r.DocumentId == documentId &&
                            r.ReviewerUserId != null &&
                            r.ReviewedAtUtc != null)
                .Select(r => r.ReviewerUserId!.Value)
                .ToListAsync(cancellationToken);

            if (creatorReviewerIds.Any(id => !reviewedIds.Contains(id)))
            {
                return true;
            }
        }

        return await _db.DocumentRecipients.AsNoTracking()
            .AnyAsync(r => r.DocumentId == documentId &&
                           r.ReviewerUserId != null &&
                           r.ReviewedAtUtc == null &&
                           r.ReturnWorkflowStepId == null,
                cancellationToken);
    }

    private async Task ResetRecipientReviewStateAsync(int documentId, CancellationToken cancellationToken)
    {
        var now = _clock.UtcNow;
        await _db.DocumentRecipients
            .Where(r => r.DocumentId == documentId && r.ReviewerUserId != null)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(r => r.ReviewedAtUtc, (DateTime?)null)
                    .SetProperty(r => r.ReviewComment, (string?)null)
                    .SetProperty(r => r.UpdatedAtUtc, now),
                cancellationToken);
    }

    /// <summary>
    /// Clears review completion only for creator-gated reviewers (not approver-added history).
    /// </summary>
    private async Task ResetCreatorGatedReviewStateAsync(int documentId, CancellationToken cancellationToken)
    {
        var now = _clock.UtcNow;
        await _db.DocumentRecipients
            .Where(r => r.DocumentId == documentId &&
                        r.ReviewerUserId != null &&
                        r.ReturnWorkflowStepId == null)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(r => r.ReviewedAtUtc, (DateTime?)null)
                    .SetProperty(r => r.ReviewComment, (string?)null)
                    .SetProperty(r => r.UpdatedAtUtc, now),
                cancellationToken);
    }

    /// <summary>
    /// Initial submit with any linked reviewer must gate approval until review completes.
    /// Completed historical reviews (e.g. after reject) must not re-trigger the gate.
    /// </summary>
    private async Task<bool> RequiresReviewerGateAsync(Document document, CancellationToken cancellationToken)
    {
        if (document.Status is not (DocumentStatus.Draft or DocumentStatus.ReturnedForCorrection))
        {
            return false;
        }

        if (ParseCreatorReviewerIds(document.CreatorReviewerUserIdsJson).Count > 0)
        {
            return true;
        }

        // Only unfinished creator-gated reviewers (no return step) force a new review gate.
        if (document.Recipients.Any(r =>
                r.ReviewerUserId != null &&
                r.ReviewedAtUtc == null &&
                r.ReturnWorkflowStepId == null))
        {
            return true;
        }

        return await _db.DocumentRecipients.AsNoTracking()
            .AnyAsync(r => r.DocumentId == document.Id &&
                           r.ReviewerUserId != null &&
                           r.ReviewedAtUtc == null &&
                           r.ReturnWorkflowStepId == null,
                cancellationToken);
    }

    private async Task<WorkflowVersion> LoadActiveWorkflowVersionAsync(int workflowId, CancellationToken cancellationToken) =>
        await _db.WorkflowVersions
            .Include(v => v.MatrixTiers)
            .Include(v => v.ApproverGroups)
                .ThenInclude(g => g.Members)
            .FirstOrDefaultAsync(v => v.WorkflowId == workflowId && v.State == WorkflowVersionState.Active, cancellationToken)
            ?? throw new DomainException("Active workflow version not found.");

    /// <summary>
    /// Closes any still-open steps from the previous approval attempt without deleting history.
    /// Prior Approve / Reject / Return / Comment actions remain attached for display.
    /// </summary>
    private async Task ArchivePriorApprovalCycleAsync(Document document, CancellationToken cancellationToken)
    {
        var now = _clock.UtcNow;

        if (document.WorkflowSteps.Count > 0)
        {
            foreach (var step in document.WorkflowSteps.Where(s =>
                         s.Status is WorkflowStepStatus.Active
                             or WorkflowStepStatus.Pending
                             or WorkflowStepStatus.Paused))
            {
                step.Status = WorkflowStepStatus.Skipped;
                step.UpdatedAtUtc = now;
            }

            return;
        }

        await _db.WorkflowSteps
            .Where(s => s.DocumentId == document.Id &&
                        (s.Status == WorkflowStepStatus.Active ||
                         s.Status == WorkflowStepStatus.Pending ||
                         s.Status == WorkflowStepStatus.Paused))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(s => s.Status, WorkflowStepStatus.Skipped)
                    .SetProperty(s => s.UpdatedAtUtc, now),
                cancellationToken);
    }

    private async Task ClearWorkflowStepsAsync(int documentId, CancellationToken cancellationToken)
    {
        var stepIds = await _db.WorkflowSteps
            .AsNoTracking()
            .Where(s => s.DocumentId == documentId)
            .Select(s => s.Id)
            .ToListAsync(cancellationToken);

        if (stepIds.Count == 0)
        {
            return;
        }

        var actionIds = await _db.WorkflowStepActions
            .AsNoTracking()
            .Where(a => stepIds.Contains(a.WorkflowStepId))
            .Select(a => a.Id)
            .ToListAsync(cancellationToken);

        if (actionIds.Count > 0)
        {
            await _db.Attachments
                .Where(a => a.WorkflowStepActionId != null && actionIds.Contains(a.WorkflowStepActionId.Value))
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(a => a.WorkflowStepActionId, (int?)null),
                    cancellationToken);
        }

        await _db.ExternalApproverSessions
            .Where(s => stepIds.Contains(s.WorkflowStepId))
            .ExecuteDeleteAsync(cancellationToken);

        await _db.WorkflowStepActions
            .Where(a => stepIds.Contains(a.WorkflowStepId))
            .ExecuteDeleteAsync(cancellationToken);

        await _db.WorkflowSteps
            .Where(s => s.DocumentId == documentId)
            .ExecuteDeleteAsync(cancellationToken);
    }

    private async Task StartApprovalWorkflowAsync(
        Document document,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (document.Status != DocumentStatus.PendingCreatorApproval)
        {
            var awaitingReviewer = await DocumentHasPendingReviewersAsync(
                document.Id,
                document.CreatorReviewerUserIdsJson,
                cancellationToken);

            if (awaitingReviewer || document.Status == DocumentStatus.PendingReviewerReview)
            {
                throw new DomainException("Document must complete reviewer review before it can be sent for approval.");
            }
        }

        var workflowVersion = await LoadActiveWorkflowVersionAsync(document.WorkflowId, cancellationToken);
        ValidateAdHocRequirements(workflowVersion, ParseAdHocIds(document.AdHocApproverUserIdsJson));

        var resolvedSteps = _chainResolver.Resolve(workflowVersion, document.Amount, ParseAdHocIds(document.AdHocApproverUserIdsJson));
        if (resolvedSteps.Count == 0)
        {
            throw new DomainException("Resolved approval chain is empty.");
        }

        var trackedMaxCycle = document.WorkflowSteps.Select(s => s.ApprovalCycle).DefaultIfEmpty(0).Max();
        var dbMaxCycle = await _db.WorkflowSteps.AsNoTracking()
            .Where(s => s.DocumentId == document.Id)
            .Select(s => (int?)s.ApprovalCycle)
            .MaxAsync(cancellationToken) ?? 0;
        var approvalCycle = Math.Max(trackedMaxCycle, dbMaxCycle) + 1;

        var now = _clock.UtcNow;
        document.WorkflowVersionId = workflowVersion.Id;
        document.IsBodyLocked = true;
        document.Status = DocumentStatus.InApproval;
        document.SubmittedAtUtc ??= now;
        document.SubmitIdempotencyKey = idempotencyKey ?? Guid.NewGuid().ToString();
        document.UpdatedAtUtc = now;

        for (var i = 0; i < resolvedSteps.Count; i++)
        {
            var resolved = resolvedSteps[i];
            var activateNow = workflowVersion.ApprovalSequence == ApprovalSequence.Parallel || i == 0;
            document.WorkflowSteps.Add(new WorkflowStep
            {
                DocumentId = document.Id,
                WorkflowVersionId = workflowVersion.Id,
                StepOrder = resolved.StepOrder,
                ApprovalCycle = approvalCycle,
                ApproverUserId = resolved.ApproverUserId,
                ApproverGroupId = resolved.ApproverGroupId,
                GroupName = resolved.GroupName,
                GroupRequirement = resolved.GroupRequirement,
                Status = activateNow ? WorkflowStepStatus.Active : WorkflowStepStatus.Pending,
                ActivatedAtUtc = activateNow ? now : null,
                SlaDueAtUtc = workflowVersion.SlaThresholdHours.HasValue && activateNow
                    ? now.AddHours(workflowVersion.SlaThresholdHours.Value)
                    : null,
                CreatedAtUtc = now
            });
        }

        await UpsertRevisionSnapshotAsync(document, approvalCycle, cancellationToken);
    }

    /// <summary>
    /// Persists (or refreshes) a content snapshot for the document's current revision number.
    /// </summary>
    private async Task UpsertRevisionSnapshotAsync(
        Document document,
        int? approvalCycle,
        CancellationToken cancellationToken)
    {
        var revNo = document.RevisionNumber < 1 ? 1 : document.RevisionNumber;
        var existing = await _db.DocumentRevisions
            .FirstOrDefaultAsync(r => r.DocumentId == document.Id && r.RevisionNumber == revNo, cancellationToken);

        var now = _clock.UtcNow;
        if (existing is null)
        {
            _db.Add(new DocumentRevision
            {
                DocumentId = document.Id,
                RevisionNumber = revNo,
                Subject = document.Subject,
                BodyHtml = document.BodyHtml,
                Amount = document.Amount,
                Priority = document.Priority,
                ApprovalCycle = approvalCycle,
                SubmittedAtUtc = document.SubmittedAtUtc ?? now,
                CreatedAtUtc = now,
            });
            return;
        }

        existing.Subject = document.Subject;
        existing.BodyHtml = document.BodyHtml;
        existing.Amount = document.Amount;
        existing.Priority = document.Priority;
        existing.SubmittedAtUtc = document.SubmittedAtUtc ?? existing.SubmittedAtUtc ?? now;
        if (approvalCycle.HasValue)
        {
            existing.ApprovalCycle = approvalCycle;
        }

        existing.UpdatedAtUtc = now;
    }

    private async Task<Document> LoadDocumentAsync(int documentId, CancellationToken cancellationToken)
    {
        return await _db.Documents
            .Include(d => d.Owner)
            .Include(d => d.Recipients)
            .Include(d => d.WorkflowSteps)
                .ThenInclude(s => s.ApproverUser)
            .Include(d => d.WorkflowSteps)
                .ThenInclude(s => s.Actions)
                    .ThenInclude(a => a.Actor)
            .FirstOrDefaultAsync(d => d.Id == documentId, cancellationToken)
            ?? throw new DomainException("Document not found.");
    }

    private async Task<Document> LoadDocumentForSubmitAsync(int documentId, CancellationToken cancellationToken)
    {
        return await _db.Documents
            .Include(d => d.Recipients)
            .Include(d => d.WorkflowSteps)
                .ThenInclude(s => s.Actions)
            .FirstOrDefaultAsync(d => d.Id == documentId, cancellationToken)
            ?? throw new DomainException("Document not found.");
    }

    private async Task<DocumentDto> GetDocumentDtoAsync(int documentId, CancellationToken cancellationToken)
    {
        var document = await LoadDocumentAsync(documentId, cancellationToken);
        return MapDocument(document);
    }

    private async Task<User> GetCurrentUserEntityAsync(CancellationToken cancellationToken)
    {
        return await _db.Users.FirstOrDefaultAsync(u => u.Id == _currentUser.UserId, cancellationToken)
            ?? throw new DomainException("Current user not found.");
    }

    private void EnsureOwner(Document document)
    {
        if (document.OwnerUserId != _currentUser.UserId && !_currentUser.IsInRole(RoleNames.SuperAdmin))
        {
            throw new DomainException("Only the document owner can perform this action.");
        }
    }

    private void EnsureCanView(Document document)
    {
        if (document.OwnerUserId == _currentUser.UserId ||
            _currentUser.IsInRole(RoleNames.SuperAdmin) ||
            _currentUser.IsInRole(RoleNames.Auditor))
        {
            return;
        }

        if (_currentUser.IsInRole(RoleNames.DepartmentAdmin) &&
            _currentUser.DepartmentId.HasValue &&
            (document.DepartmentId == _currentUser.DepartmentId.Value ||
             (document.Owner != null && document.Owner.DepartmentId == _currentUser.DepartmentId.Value)))
        {
            return;
        }

        var visibleStep = document.Status == DocumentStatus.InApproval &&
            document.WorkflowSteps
                .Where(s => s.Status == WorkflowStepStatus.Active)
                .Any(s => s.ApproverUserId == _currentUser.UserId);

        // Any prior action (approve/reject/return/comment/reassign) grants history access.
        var priorAction = document.WorkflowSteps
            .Any(s => s.Actions.Any(a => a.ActorUserId == _currentUser.UserId));

        // Reviewers (informational recipients) may view the document they were added to,
        // but never while it is still a private draft.
        var isReviewer = document.Recipients.Any(r => r.ReviewerUserId == _currentUser.UserId) &&
            document.Status != DocumentStatus.Draft;

        var isApproverWaitingForReviewer = document.Status == DocumentStatus.PendingReviewerReview &&
            (document.WorkflowSteps.Any(s =>
                s.Status == WorkflowStepStatus.Paused &&
                s.ApproverUserId == _currentUser.UserId) ||
            document.Recipients.Any(r =>
                r.AddedByUserId == _currentUser.UserId &&
                r.ReviewerUserId != null &&
                r.ReviewedAtUtc == null));

        if (visibleStep || priorAction || isReviewer || isApproverWaitingForReviewer)
        {
            return;
        }

        if (document.Status == DocumentStatus.Draft)
        {
            throw new DomainException("Draft documents are visible to the owner only.");
        }

        throw new DomainException("You are not authorized to view this document.");
    }

    private static void ValidateAdHocRequirements(WorkflowVersion version, IReadOnlyCollection<int>? adHocApproverUserIds)
    {
        var needsSelectedApprovers = version.ApprovalMode switch
        {
            ApprovalMode.AdHoc => true,
            ApprovalMode.Group => version.ApproverGroups.Count == 0,
            ApprovalMode.Hybrid => version.MatrixTiers.Count == 0 && version.ApproverGroups.Count == 0,
            _ => false,
        };

        if (needsSelectedApprovers && (adHocApproverUserIds is null || adHocApproverUserIds.Count == 0))
        {
            throw new DomainException("At least one approver is required.");
        }
    }

    private static List<int>? ParseAdHocFromRequest(IReadOnlyCollection<string>? values)
    {
        if (values is null)
        {
            return null;
        }

        return values.Select(v => IdParsing.ParseRequired(v, "Ad-hoc approver user id")).ToList();
    }

    private static List<int>? ParseAdHocIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        return JsonSerializer.Deserialize<List<int>>(json);
    }

    /// <summary>
    /// Reviewer routing depends on a resolvable directory user id — reject silently-invalid ids.
    /// </summary>
    private static string? SerializeCreatorReviewerIds(IReadOnlyCollection<DocumentRecipientInput> recipients)
    {
        var ids = recipients
            .Select(r => ParseReviewerUserId(r.ReviewerUserId))
            .Where(id => id != null)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();

        return ids.Count == 0 ? null : JsonSerializer.Serialize(ids);
    }

    private static string? SerializeDownloadAllowedIds(IReadOnlyCollection<string>? values)
    {
        if (values is null)
        {
            return null;
        }

        var ids = values
            .Select(IdParsing.ParseOptional)
            .Where(id => id != null)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();

        return ids.Count == 0 ? null : JsonSerializer.Serialize(ids);
    }

    private static List<int> ParseCreatorReviewerIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        return JsonSerializer.Deserialize<List<int>>(json) ?? [];
    }

    private static int? ParseReviewerUserId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var id = IdParsing.ParseOptional(raw);
        if (id is null)
        {
            throw new DomainException("Reviewer user id is invalid.");
        }

        return id;
    }

    private static DocumentDto MapDocument(Document document) =>
        new(
            IdParsing.ToApi(document.Id),
            document.RecordNumber,
            document.RevisionNumber < 1 ? 1 : document.RevisionNumber,
            IdParsing.ToApi(document.OwnerUserId),
            document.Owner?.DisplayName ?? "Unknown",
            IdParsing.ToApi(document.DepartmentId),
            IdParsing.ToApi(document.WorkflowId),
            document.WorkflowVersionId is int wv ? IdParsing.ToApi(wv) : null,
            document.ToRecipients,
            document.FromDisplay,
            document.Subject,
            document.BodyHtml,
            document.Amount,
            document.Priority,
            document.Status,
            document.IsBodyLocked,
            document.SubmittedAtUtc,
            document.ArchiveDocumentId,
            document.FinalizedAtUtc,
            document.CancellationReason,
            ParseAdHocIds(document.AdHocApproverUserIdsJson)?.Select(IdParsing.ToApi).ToList(),
            ParseAdHocIds(document.DownloadAllowedUserIdsJson)?.Select(IdParsing.ToApi).ToList(),
            document.Recipients.Select(r => new DocumentRecipientDto(
                IdParsing.ToApi(r.Id),
                r.RecipientName,
                r.RecipientEmail,
                r.ReviewerUserId is int ru ? IdParsing.ToApi(ru) : null,
                r.AddedByUserId is int ab ? IdParsing.ToApi(ab) : null,
                r.ReviewedAtUtc,
                r.ReviewComment,
                r.ReturnWorkflowStepId is int rs ? IdParsing.ToApi(rs) : null)).ToList(),
            document.WorkflowSteps
                .OrderBy(s => s.ApprovalCycle)
                .ThenBy(s => s.StepOrder)
                .Select(s => new WorkflowStepDto(
                    IdParsing.ToApi(s.Id),
                    s.StepOrder,
                    s.ApprovalCycle < 1 ? 1 : s.ApprovalCycle,
                    s.ApproverUserId is int au ? IdParsing.ToApi(au) : null,
                    s.ApproverUser?.DisplayName,
                    s.GroupName,
                    s.Status,
                    s.ActivatedAtUtc,
                    s.CompletedAtUtc,
                    s.SlaDueAtUtc,
                    s.IsSlaBreached,
                    s.Actions.OrderBy(a => a.ActionAtUtc).Select(a => new WorkflowStepActionDto(
                        IdParsing.ToApi(a.Id),
                        IdParsing.ToApi(a.ActorUserId),
                        a.Actor?.DisplayName ?? "Unknown",
                        a.ActionType,
                        a.Comment,
                        a.ActionAtUtc)).ToList()))
                .ToList());

    private async Task NotifySubmittedAsync(int documentId, CancellationToken cancellationToken)
    {
        var document = await _db.Documents.AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new { d.Id, d.Subject, d.OwnerUserId, d.Status })
            .FirstOrDefaultAsync(cancellationToken);

        if (document is null)
        {
            return;
        }

        if (document.Status == DocumentStatus.PendingReviewerReview)
        {
            var creatorReviewerIds = await _db.DocumentRecipients.AsNoTracking()
                .Where(r => r.DocumentId == documentId &&
                            r.ReviewerUserId != null &&
                            r.ReviewedAtUtc == null)
                .Select(r => r.ReviewerUserId!.Value)
                .Distinct()
                .ToListAsync(cancellationToken);

            if (creatorReviewerIds.Count == 0)
            {
                var creatorIdsJson = await _db.Documents.AsNoTracking()
                    .Where(d => d.Id == documentId)
                    .Select(d => d.CreatorReviewerUserIdsJson)
                    .FirstOrDefaultAsync(cancellationToken);
                creatorReviewerIds = ParseCreatorReviewerIds(creatorIdsJson);
            }

            foreach (var reviewerId in creatorReviewerIds)
            {
                await _notifications.DispatchAsync(new NotificationRequest(
                    NotificationEventType.AddedAsReviewer,
                    reviewerId,
                    null,
                    document.Id,
                    null,
                    $"Document to review: {document.Subject}",
                    "A document has been sent to you for review. Complete your review before it can go to the approver."),
                    cancellationToken);
            }

            return;
        }

        if (document.Status != DocumentStatus.InApproval)
        {
            return;
        }

        var activeStep = await _db.WorkflowSteps.AsNoTracking()
            .Where(s => s.DocumentId == documentId && s.Status == WorkflowStepStatus.Active)
            .OrderBy(s => s.StepOrder)
            .Select(s => new { s.Id, s.ApproverUserId, s.ApproverGroupId })
            .FirstOrDefaultAsync(cancellationToken);

        if (activeStep is null)
        {
            return;
        }

        var recipientIds = new List<int>();
        if (activeStep.ApproverUserId.HasValue)
        {
            recipientIds.Add(activeStep.ApproverUserId.Value);
        }
        else if (activeStep.ApproverGroupId.HasValue)
        {
            recipientIds.AddRange(await _db.ApproverGroupMembers.AsNoTracking()
                .Where(m => m.ApproverGroupId == activeStep.ApproverGroupId.Value)
                .Select(m => m.UserId)
                .ToListAsync(cancellationToken));
        }

        foreach (var userId in recipientIds.Distinct())
        {
            await _notifications.DispatchAsync(new NotificationRequest(
                NotificationEventType.SubmittedForApproval,
                userId,
                null,
                document.Id,
                activeStep.Id,
                $"Approval required: {document.Subject}",
                "A document has been submitted and requires your approval."),
                cancellationToken);
        }
    }

    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        if (_db is IUnitOfWork unitOfWork)
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
    }
}
