using Reporting.Application.Models.Sections;

namespace Reporting.Application.Formatting;

/// <summary>
/// "12 รายการ" for the machine rows; when the quantities add up to something else (a registration range row can hold 10 machines)
/// "3 รายการ (12 เครื่อง)". A blank quantity counts 1, as in the machinery summary paragraph.
/// </summary>
internal static class MachineCountText
{
    public static string Describe(IReadOnlyCollection<MachineRow> machines)
    {
        var units = machines.Sum(m => m.Quantity ?? 1);
        return units == machines.Count ? $"{machines.Count} รายการ" : $"{machines.Count} รายการ ({units} เครื่อง)";
    }
}
