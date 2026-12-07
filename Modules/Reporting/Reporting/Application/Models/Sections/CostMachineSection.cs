namespace Reporting.Application.Models.Sections;

/// <summary>
/// Sub-model for the "วิธีคิดจากต้นทุน (เครื่องจักร)" (Cost Approach – Machinery) section — FSD §2.1.2.11.
///
/// Layout (per FSD): a full-page methodology cover (rendered statically in the template),
/// followed by ONE calculation table per machine <b>property group</b>. Each table is headed
/// by its group name and carries its own totals row. Machines that belong to no property
/// group fall into a single ungrouped table (GroupNumber 0, no header).
///
/// The section is absent from the report when
/// <see cref="CostMachineSectionLoader.LoadAsync"/> returns <see langword="null"/>
/// (no MachineryCost method exists, or the method has no MachineCostItems).
/// </summary>
public sealed class CostMachineSection
{
    // ── Property group routing ────────────────────────────────────────────────────

    /// <summary>
    /// PropertyGroups.GroupNumber of the group this section prints (0 = machines in no group).
    /// The loader emits one section per property group, so this equals the single
    /// <see cref="Groups"/> entry's GroupNumber.
    /// </summary>
    public int GroupNumber { get; init; }

    /// <summary>PropertyGroups.GroupName, or null when not set.</summary>
    public string? GroupName { get; init; }

    /// <summary>Which approach / role this page belongs to and whether it is a reference (printed in the page banner).</summary>
    public PricingMethodContext? Context { get; init; }

    /// <summary>
    /// One block per machine property group, ordered by GroupNumber ascending.
    /// Each group renders as a separate table with its own header and totals.
    /// </summary>
    public IReadOnlyList<MachineCostGroup> Groups { get; init; } = [];

    /// <summary>Registered / unregistered split of the machines in this section (the numbered book prints it under the heading).</summary>
    public MachineValueSummary Summary { get; init; } = new();
}

/// <summary>
/// Machines split by ownership registration: count (Σ Quantity) and value (Σ FMV, null when no machine in the bucket has an FMV).
/// A machine with no registration flag counts as unregistered. The totals equal the group's SurveyedCount and TotalFmv.
/// </summary>
public sealed class MachineValueSummary
{
    public int RegisteredCount { get; init; }
    public decimal? RegisteredValue { get; init; }
    public int UnregisteredCount { get; init; }
    public decimal? UnregisteredValue { get; init; }

    public int TotalCount => RegisteredCount + UnregisteredCount;
    public decimal? TotalValue => RegisteredValue is null && UnregisteredValue is null ? null : (RegisteredValue ?? 0m) + (UnregisteredValue ?? 0m);
}

/// <summary>
/// One machine property group = one rendered cost table.
/// Grouping source: <c>appraisal.PropertyGroups</c> / <c>appraisal.PropertyGroupItems</c>.
/// </summary>
public sealed class MachineCostGroup
{
    /// <summary>กลุ่มที่ — PropertyGroups.GroupNumber (0 = ungrouped fallback, renders without a header).</summary>
    public int GroupNumber { get; init; }

    /// <summary>ชื่อกลุ่ม — PropertyGroups.GroupName. Used as the table header.</summary>
    public string? GroupName { get; init; }

    /// <summary>Per-machine calculation rows, ordered by DisplaySequence within the group.</summary>
    public IReadOnlyList<MachineCostRow> Rows { get; init; } = [];

    /// <summary>
    /// จำนวน X เครื่อง — number of machine rows listed in this group (the totals-row narrative).
    /// </summary>
    public int MachineCount { get; init; }

    /// <summary>
    /// สำรวจพบ Y เครื่อง — SUM(Quantity) across the group's rows (machines actually found on survey).
    /// Also the value printed in the totals row's จำนวน column.
    /// </summary>
    public int SurveyedCount { get; init; }

    /// <summary>รวมมูลค่าทดแทน RCN (บาท) — SUM(Rcn) for the group. Null when all RCN values are null.</summary>
    public decimal? TotalRcn { get; init; }

    /// <summary>รวมมูลค่าตามสภาพ FMV (บาท) — SUM(Fmv) for the group. Null when all FMV values are null.</summary>
    public decimal? TotalFmv { get; init; }

    /// <summary>ที่มาของราคาทดแทนใหม่ (RCN) — the MachineryCostRef sub-analyses of this group's machines (SubjectType 2).</summary>
    public IReadOnlyList<PricingSubAnalysis> RcnSources { get; init; } = [];

    /// <summary>หมายเหตุและสมมติฐาน — PricingAnalysisMethods.Remark of the MachineryCost method(s) of this group.</summary>
    public string? Remark { get; init; }

    /// <summary>(1) เครื่องจักรที่จดทะเบียนกรรมสิทธิ์แล้ว — subtotal of the registered rows (printed first; the rows are sorted registered-first).</summary>
    public MachineBucketTotal Registered => MachineBucketTotal.Of(Rows.Where(r => r.IsRegistered).Select(r => (r.Quantity, r.Rcn, r.Fmv)));

    /// <summary>(2) เครื่องจักรที่ยังไม่จดทะเบียนกรรมสิทธิ์ — subtotal of the rest (a missing flag counts as unregistered).</summary>
    public MachineBucketTotal Unregistered => MachineBucketTotal.Of(Rows.Where(r => !r.IsRegistered).Select(r => (r.Quantity, r.Rcn, r.Fmv)));
}

/// <summary>One registration bucket of a group: rows, Σ Quantity (a blank one counting 1), Σ RCN and Σ FMV (each null when no row has one).</summary>
public sealed class MachineBucketTotal
{
    public int RowCount { get; init; }
    public int Count { get; init; }
    public decimal? Rcn { get; init; }
    public decimal? Fmv { get; init; }

    public static MachineBucketTotal Of(IEnumerable<(int? Quantity, decimal? Rcn, decimal? Fmv)> rows)
    {
        var list = rows.ToList();
        return new MachineBucketTotal
        {
            RowCount = list.Count,
            Count = list.Sum(r => r.Quantity ?? 1),   // a blank Quantity is one machine, as in the book's other counts
            Rcn = list.Any(r => r.Rcn.HasValue) ? list.Sum(r => r.Rcn ?? 0m) : null,
            Fmv = list.Any(r => r.Fmv.HasValue) ? list.Sum(r => r.Fmv ?? 0m) : null
        };
    }
}

/// <summary>
/// One row in a Cost Approach – Machinery calculation table.
///
/// Primary source: <c>appraisal.MachineCostItems</c> joined to
/// <c>appraisal.MachineryAppraisalDetails</c> (via AppraisalPropertyId).
/// Formula (FSD): FMV = RCN × P × F × E, where P = (1 − n/N) × C and R = N − n.
/// RCN and FMV are stored (FMV computed client-side on save); P and R are derived here for display.
/// </summary>
public sealed class MachineCostRow
{
    /// <summary>ลำดับที่ — 1-based row number within the group, counted down the printed table (registered machines first).</summary>
    public int Sequence { get; init; }

    /// <summary>The machine's name alone (PropertyName, else the legacy MachineName) — the machine list prints it; <see cref="MachineDetail"/> adds brand and model.</summary>
    public string? MachineName { get; init; }

    /// <summary>Not found on survey (สภาพการใช้งาน 03) or price certification withdrawn: the row prints in red with RCN / FMV merged into one "not valued" cell. Its figures still count in the sums.</summary>
    public bool NotValued { get; init; }

    /// <summary>Ownership registered (MachineryAppraisalDetails.RegistrationStatus); a missing flag is false.</summary>
    public bool IsRegistered { get; init; }

    /// <summary>จำนวน — Source: MachineryAppraisalDetails.Quantity (int?).</summary>
    public int? Quantity { get; init; }

    /// <summary>
    /// ชื่อและรายละเอียดเครื่องจักรพร้อมอุปกรณ์ — composed as "{MachineName} {Brand} {Model}".
    /// Null when the MachineryAppraisalDetail row is absent.
    /// </summary>
    public string? MachineDetail { get; init; }

    /// <summary>หมายเลขทะเบียนเครื่องจักร — Source: MachineryAppraisalDetails.RegistrationNumber.</summary>
    public string? RegistrationNumber { get; init; }

    /// <summary>ประเทศผู้ผลิตผู้ประกอบ — Source: MachineryAppraisalDetails.Manufacturer (holds the maker/country).</summary>
    public string? ManufacturerCountry { get; init; }

    /// <summary>สภาพการใช้งาน — Source: MachineryAppraisalDetails.ConditionUse.</summary>
    public string? ConditionUse { get; init; }

    /// <summary>
    /// ปีที่เริ่มใช้งาน (พ.ศ.) — Source: MachineryAppraisalDetails.YearOfManufacture (int?).
    /// Rendered as stored (the FSD column is labelled พ.ศ. and the value is captured in Buddhist era).
    /// </summary>
    public int? YearOfUse { get; init; }

    /// <summary>N (ปี) อายุใช้งานทางกายภาพ — Source: MachineCostItems.LifeSpanYears (decimal(5,1)).</summary>
    public decimal? LifeSpanN { get; init; }

    /// <summary>n (ปี) อายุตามระยะเวลาที่ใช้งาน — the screen's n: this year (พ.ศ.) − year of manufacture (0 without a year). Null when N is missing.</summary>
    public decimal? AgeN { get; init; }

    /// <summary>R (ปี) อายุคงเหลือ — the screen's R: N − n, floored at 5 (except a machine not found). Null when N is missing.</summary>
    public decimal? RemainingR { get; init; }

    /// <summary>C ปัจจัยทางสภาพ — Source: MachineCostItems.ConditionFactor (decimal(5,2)).</summary>
    public decimal? ConditionFactorC { get; init; }

    /// <summary>P การเสื่อมราคาทางกายภาพ — the screen's P: round((1 − (N − R)/N) × C, 2). Null when N is missing.</summary>
    public decimal? PhysicalP { get; init; }

    /// <summary>F การเสื่อมราคาทางประโยชน์ใช้สอย — Source: MachineCostItems.FunctionalObsolescence (decimal(5,2)).</summary>
    public decimal? FunctionalF { get; init; }

    /// <summary>E การเสื่อมราคาทางเศรษฐกิจ/ปัจจัยภายนอก — Source: MachineCostItems.EconomicObsolescence (decimal(5,2)).</summary>
    public decimal? EconomicE { get; init; }

    /// <summary>มูลค่าทดแทน RCN (บาท) — Source: MachineCostItems.RcnReplacementCost (decimal(18,2)).</summary>
    public decimal? Rcn { get; init; }

    /// <summary>มูลค่าตามสภาพ FMV (บาท) — Source: MachineCostItems.FairMarketValue (decimal(18,2)).</summary>
    public decimal? Fmv { get; init; }

    /// <summary>
    /// ความต้องการตลาด ใช้งานได้/ใช้งานไม่ได้ — Source: MachineCostItems.MarketDemandAvailable (bit).
    /// Surfaced as "ใช้งานได้" / "ใช้งานไม่ได้" by the loader.
    /// </summary>
    public string? MarketDemand { get; init; }

    /// <summary>หมายเหตุ — Source: MachineCostItems.Notes (nvarchar, nullable).</summary>
    public string? Notes { get; init; }
}
