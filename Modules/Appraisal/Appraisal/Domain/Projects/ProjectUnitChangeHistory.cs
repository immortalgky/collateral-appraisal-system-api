namespace Appraisal.Domain.Projects;

/// <summary>
/// One row per changed field of a block unit — overrides and sale status alike — so the
/// maintenance screen can answer "who changed this, from what, and when".
/// </summary>
public class ProjectUnitChangeHistory : Entity<Guid>
{
    public Guid AppraisalId { get; private set; }
    public Guid ProjectUnitId { get; private set; }

    /// <summary>Wire key of the field, e.g. "roomNumber", "isSold".</summary>
    public string Field { get; private set; } = string.Empty;

    public string? OldValue { get; private set; }
    public string? NewValue { get; private set; }

    /// <summary>"Screen", "Upload" or "Clear".</summary>
    public string Source { get; private set; } = string.Empty;

    /// <summary>Bank user code of the actor.</summary>
    public string ChangedBy { get; private set; } = string.Empty;

    public DateTime ChangedOn { get; private set; }

    private ProjectUnitChangeHistory()
    {
    }

    public static ProjectUnitChangeHistory Create(
        Guid appraisalId, Guid projectUnitId, string field, string? oldValue, string? newValue,
        string source, string changedBy, DateTime changedOn) => new()
    {
        Id = Guid.CreateVersion7(),
        AppraisalId = appraisalId,
        ProjectUnitId = projectUnitId,
        Field = field,
        OldValue = oldValue,
        NewValue = newValue,
        Source = source,
        ChangedBy = changedBy,
        ChangedOn = changedOn
    };
}
