namespace Reporting.Application.CustomSections;

/// <summary>
/// The stable keys of the book's system parts (the template's part ids are number based and shift when a custom section is added).
/// A custom section is placed AFTER its anchor key; <see cref="Replaceable"/> keys can also be replaced by one.
/// </summary>
public static class BookPartKeys
{
    /// <summary>Print order of the numbered flow of a land + building, condo or machinery book.</summary>
    public static readonly IReadOnlyList<string> Main =
        ["intro", "location", "title", "property", "law", "analysis", "valuation", "conclusion", "comparison"];

    /// <summary>Every part can be replaced by a custom one: the numbered sections, the cover (with the external letter), the summary form(s), the appendix and the attachments (Appraisal's AppraisalReportSection.ReplaceableParts holds the same list).</summary>
    public static readonly IReadOnlyList<string> Replaceable = [.. Main, Cover, Summary, Appendix, Attachments];

    /// <summary>Front matter: the cover (and the external letter) and the summary form. Listed in the outline, never an anchor.</summary>
    public const string Cover = "cover", Summary = "summary";

    public const string Appendix = "appendix";
    public const string Attachments = "attach";

    public const string CustomPrefix = "custom:";

    /// <summary>"appendix-group:{appendixId}": an appendix / attachment group's image pages and merged PDF pages. Not an outline item: only its page range is reported.</summary>
    public const string AppendixGroupPrefix = "appendix-group:";

    /// <summary>"photo-topic:{topicId}": a Photos-tab topic group's image pages; handled like <see cref="AppendixGroupPrefix"/>.</summary>
    public const string PhotoTopicPrefix = "photo-topic:";

    /// <summary>Default heading of each system key (what the outline lists when the part is skipped).</summary>
    public static readonly IReadOnlyDictionary<string, string> Titles = new Dictionary<string, string>
    {
        ["intro"] = "วัตถุประสงค์",
        ["location"] = "ทำเลที่ตั้งทรัพย์สิน",
        ["title"] = "เอกสารสิทธิ์",
        ["property"] = "ทรัพย์สินที่ประเมินมูลค่า",
        ["law"] = "กฎหมายและข้อกำหนดที่เกี่ยวข้อง",
        ["analysis"] = "การวิเคราะห์ทรัพย์สินที่ประเมินมูลค่า",
        ["valuation"] = "การประเมินมูลค่าทรัพย์สิน",
        ["conclusion"] = "สรุปการประเมินมูลค่าทรัพย์สิน",
        ["comparison"] = "ข้อมูลตลาดเปรียบเทียบ",
        [Cover] = "ปก",
        [Summary] = "สรุปรายงาน",
        [Appendix] = "ภาคผนวก",
        [Attachments] = "เอกสารแนบท้าย",
    };

    /// <summary>Position in <see cref="Main"/>; an unknown key sorts last.</summary>
    public static int Order(string? key)
    {
        var i = key is null ? -1 : IndexOf(key);
        return i < 0 ? int.MaxValue : i;
    }

    private static int IndexOf(string key)
    {
        for (var i = 0; i < Main.Count; i++)
            if (Main[i] == key)
                return i;
        return -1;
    }
}
