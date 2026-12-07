using System.Globalization;
using Reporting.Application.Formatting;
using Reporting.Application.Models;
using Reporting.Infrastructure.Rendering;

namespace Reporting.Application.CustomSections;

/// <summary>One value of the book the editor can insert as plain text (the value picker).</summary>
public sealed record BookValue(string Key, string Label, string Value);

/// <summary>
/// The values the book itself prints (customer, report number, date, address, deed numbers, the value), read from the same model, so the picker can
/// never offer a figure the book does not show. A value the book has no data for is left out.
/// </summary>
public static class BookValues
{
    public static IReadOnlyList<BookValue> From(AppraisalSummaryModel m)
    {
        // an external book prints the collateral value of the letter; an internal one the sum of its summary forms (as the conclusion does)
        var total = m.IsExternal ? m.CollateralValue : m.TotalAppraisalValue is null ? null : m.TotalAppraisalValue + m.ExtraSummaryForms.Sum(f => f.TotalAppraisalValue ?? 0m);

        // several titles on one comma line, in the order of the book's lands, each number once
        // a title with no number prints "-" in the book: it is no number, so it is left out; deeds but no usable number at all = no value
        var deeds = m.AllLands.SelectMany(l => l.Titles).Select(t => t.TitleNumber?.Trim()).ToList();
        var titles = deeds.Where(n => !string.IsNullOrEmpty(n) && n != "-").Select(n => n!).Distinct().ToList();

        var values = new List<BookValue>();
        void Add(string key, string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                values.Add(new BookValue(key, label, value.Trim()));
        }

        Add("reportNumber", "เลขที่รายงาน", m.AppraisalBookNumber);
        Add("customerName", "ชื่อลูกค้า", m.CustomerName);
        Add("appraisalDate", "วันที่ประเมิน", ThaiDateFormatter.Long(m.AppraisalDate));
        Add("collateralAddress", "ที่ตั้งทรัพย์สิน", m.CollateralAddress);
        Add("titleNumbers", "เลขที่เอกสารสิทธิ์", titles.Count > 0 ? string.Join(", ", titles) : deeds.Count > 0 ? null : m.TitleDeedNumbers);
        Add("totalAppraisalValue", "มูลค่าทรัพย์สิน (บาท)", total?.ToString("#,##0", CultureInfo.InvariantCulture));
        Add("totalAppraisalValueText", "มูลค่าทรัพย์สิน (ตัวอักษร)", total is null ? null : ThaiBahtTextConverter.ToText(total));
        Add("forcedSaleValue", "มูลค่าบังคับขาย (บาท)", m.ForcedSaleValue?.ToString("#,##0", CultureInfo.InvariantCulture));
        Add("appraiser", "ผู้ประเมิน", m.Appraiser);
        return values;
    }
}
