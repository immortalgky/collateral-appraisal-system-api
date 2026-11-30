namespace Reporting.Application.Providers.Sections;

/// <summary>
/// The opening paragraph of the book's machinery description, built by the system (nothing is stored):
/// "เครื่องจักรที่ประเมินมูลค่า คือ เครื่องจักรใช้ในอุตสาหกรรม{x} จำนวน N เครื่อง สำรวจพบ M เครื่อง", then, when two or more property
/// groups hold machines, one line per group. Count = sum of Quantity (a blank one counts 1); found = the same sum without the
/// machines whose สภาพการใช้งาน is <see cref="NotFoundConditionUse"/> (สำรวจไม่พบ). Registration year is not stored, so there is no
/// per-year split.
/// </summary>
internal static class MachineSummaryText
{
    /// <summary>ConditionUse code 03 = สำรวจไม่พบ.</summary>
    internal const string NotFoundConditionUse = "03";

    /// <summary>One machine row: the group it sits in (null = not in a group), its quantity and the raw ConditionUse code.</summary>
    internal readonly record struct Row(int? GroupNumber, string? GroupName, int? Quantity, string? ConditionUse);

    /// <summary>The paragraph, or null when there is no machine to count.</summary>
    internal static string? Build(string? inIndustrial, IReadOnlyCollection<Row> rows)
    {
        if (rows.Count == 0)
            return null;

        var industry = Industry(inIndustrial);
        var kind = string.IsNullOrEmpty(industry) ? "เครื่องจักร" : "เครื่องจักรใช้ในอุตสาหกรรม" + industry;
        var text = $"เครื่องจักรที่ประเมินมูลค่า คือ {kind} {Counts(rows)}";

        // Group 0 stands for a machine that sits in no group (the book's own label for it is ทรัพย์สินที่ไม่ได้จัดกลุ่ม); it sorts first.
        var groups = rows
            .GroupBy(r => r.GroupNumber ?? 0)
            .OrderBy(g => g.Key)
            .ToList();
        if (groups.Count < 2)
            return text;

        var lines = groups.Select((g, i) =>
        {
            var name = g.Select(r => r.GroupName?.Trim()).FirstOrDefault(n => !string.IsNullOrEmpty(n))
                       ?? (g.Key == 0 ? "ทรัพย์สินที่ไม่ได้จัดกลุ่ม" : $"กลุ่มที่ {g.Key}");
            return $"({i + 1})  {name} {Counts(g.ToList())}";
        });
        return text + " ประกอบด้วย\n" + string.Join("\n", lines);
    }

    /// <summary>The typed industry without a leading "ในอุตสาหกรรม" / "อุตสาหกรรม" (the sentence already says it); empty when nothing is left.</summary>
    private static string Industry(string? typed)
    {
        var industry = typed?.Trim() ?? "";
        foreach (var lead in new[] { "ในอุตสาหกรรม", "อุตสาหกรรม" })
            if (industry.StartsWith(lead, StringComparison.Ordinal))
            {
                industry = industry[lead.Length..].Trim();
                break;
            }
        return industry;
    }

    private static string Counts(IReadOnlyCollection<Row> rows)
    {
        var count = rows.Sum(r => r.Quantity ?? 1);
        var found = rows.Where(r => r.ConditionUse != NotFoundConditionUse).Sum(r => r.Quantity ?? 1);
        return $"จำนวน {count} เครื่อง สำรวจพบ {found} เครื่อง";
    }
}
