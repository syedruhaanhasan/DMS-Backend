using WDAS.Domain.Common;
using WDAS.Domain.Enums;

namespace WDAS.Domain.Entities;

/// <summary>
/// Frozen snapshot of a document revision (content + linked approval cycle).
/// Created/updated on submit; previous revision is frozen when owner revises after reject.
/// </summary>
public class DocumentRevision : Entity
{
    public int DocumentId { get; set; }
    public int RevisionNumber { get; set; }
    public string Subject { get; set; } = string.Empty;
    public string BodyHtml { get; set; } = string.Empty;
    public decimal? Amount { get; set; }
    public DocumentPriority Priority { get; set; } = DocumentPriority.Normal;
    /// <summary>Approval cycle that ran (or is running) for this content revision.</summary>
    public int? ApprovalCycle { get; set; }
    public DateTime? SubmittedAtUtc { get; set; }

    public Document Document { get; set; } = null!;
}
