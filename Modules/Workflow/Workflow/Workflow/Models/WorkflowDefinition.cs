namespace Workflow.Workflow.Models;

public class WorkflowDefinition : Entity<Guid>
{
    public string Name { get; private set; } = default!;
    public string Description { get; private set; } = default!;
    public int Version { get; private set; }
    public bool IsActive { get; private set; }
    public string JsonDefinition { get; private set; } = default!;
    public string Category { get; private set; } = default!;
    public DateTime CreatedOn { get; private set; }
    public new string CreatedBy { get; private set; } = default!;
    public DateTime? UpdatedOn { get; private set; }
    public new string? UpdatedBy { get; private set; }

    private WorkflowDefinition()
    {
        // For EF Core
    }

    public static WorkflowDefinition Create(
        string name,
        string description,
        string jsonDefinition,
        string category,
        string createdBy)
    {
        return new WorkflowDefinition
        {
            Id = Guid.CreateVersion7(),
            Name = name,
            Description = description,
            Version = 1,
            IsActive = true,
            JsonDefinition = jsonDefinition,
            Category = category,
            CreatedOn = DateTime.Now,
            CreatedBy = createdBy
        };
    }

    /// <summary>
    /// Name is immutable: the engine looks the definition up by Name when starting a workflow for a new
    /// request, so renaming a live definition breaks workflow start for every request that follows.
    /// </summary>
    public void UpdateDefinition(
        string description,
        string jsonDefinition,
        string category,
        string updatedBy)
    {
        Description = description;
        JsonDefinition = jsonDefinition;
        Category = category;
        UpdatedOn = DateTime.Now;
        UpdatedBy = updatedBy;
        Version++;
    }

    /// <summary>Stamps the audit fields like <see cref="UpdateDefinition"/>, but never bumps Version.</summary>
    public void SetActive(bool isActive, string updatedBy)
    {
        if (IsActive == isActive) return;
        IsActive = isActive;
        UpdatedOn = DateTime.Now;
        UpdatedBy = updatedBy;
    }
}