namespace Workflow.Workflow.Features;

/// <summary>
/// Authorization policy shared by every workflow-builder route (definitions, versions, publish,
/// migrate, activity-type catalog). Registered in AuthModule against the existing
/// WORKFLOW_MANAGE permission — the same code that gates the builder menu entries.
/// </summary>
public static class WorkflowBuilderPolicy
{
    public const string Manage = "workflow-builder.manage";
}
