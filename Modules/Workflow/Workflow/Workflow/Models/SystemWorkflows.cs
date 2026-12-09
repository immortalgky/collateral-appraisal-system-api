using Workflow.DocumentFollowups.Infrastructure;
using Workflow.FeeAppointmentApprovals.Infrastructure;
using Workflow.Workflow.Infrastructure.Seed;

namespace Workflow.Workflow.Models;

/// <summary>
/// Workflows that code starts by name (request submit, quotation, document follow-up, fee appointment
/// approval). They can't be deactivated or deleted: the matching start path would fail for every new request.
/// </summary>
public static class SystemWorkflows
{
    private static readonly string[] Names =
    [
        AppraisalWorkflowDefinitionSeeder.WorkflowName,
        QuotationWorkflowDefinitionSeeder.WorkflowName,
        DocumentFollowupWorkflowDefinitionSeeder.WorkflowName,
        FeeAppointmentApprovalWorkflowDefinitionSeeder.WorkflowName
    ];

    public static bool IsSystem(string name) => Names.Contains(name, StringComparer.OrdinalIgnoreCase);
}
