using Reporting.Application.CustomSections;
using Reporting.Application.Models.Sections;
using Shared.DDD;

namespace Reporting.Application.Models;

/// <summary>
/// ViewModel for the "ใบสรุปรายงานการประเมิน – ที่ดินและสิ่งปลูกสร้าง"
/// (Appraisal Summary Report – Land and Building), FSD §2.1.3.1.
///
/// All reference types are nullable so partial data renders as blank rather than
/// throwing.  Collections default to empty.
///
/// Section props (LandSection … AppendixSection, AttachmentsBySlot) are only
/// populated by the composite internal-report providers (FSD §2.1.6 / §2.1.7).
/// Standalone summary providers leave them null/empty, so existing reports are
/// completely unaffected.
/// </summary>
public sealed class AppraisalSummaryModel
{
    // ── Header ───────────────────────────────────────────────────────────────────

    /// <summary>
    /// Report title shown in the header band. Set by the provider so it can vary by
    /// collateral type (e.g. land-only "…ราคาที่ดิน" vs "…ราคาทรัพย์สิน").
    /// Templates fall back to their own literal when this is null.
    /// </summary>
    public string? ReportTitle { get; init; }

    /// <summary>Field 1 — Appraisal book number (e.g. "APP-2567-00042").</summary>
    public string? AppraisalBookNumber { get; init; }

    /// <summary>Field 2 — Inspection/appointment date (used as "appraisal date").</summary>
    public DateTime? AppraisalDate { get; init; }

    /// <summary>Field 3 — Customer names joined with " และ ".</summary>
    public string? CustomerName { get; init; }

    /// <summary>
    /// Field 4 — AO (Account Officer) name and department.
    /// No verified source column in the current schema — deferred (null).
    /// </summary>
    public string? AoName { get; init; }

    /// <summary>Field 5 — Appraisal purpose code/description.</summary>
    public string? AppraisalPurpose { get; init; }

    /// <summary>Appraisal criteria / basis of value (หลักเกณฑ์การประเมิน) — fixed wording per FSD.</summary>
    public string? AppraisalCriteria { get; init; }

    /// <summary>Field 6 — Property type (header) — the property's direct type.</summary>
    public string? PropertyType { get; init; }

    /// <summary>
    /// Property type shown in the appraiser-opinion section. Auto-detected from actual
    /// contents (land+building / land / building) for the land-building summary; null for
    /// other variants (opinion falls back to <see cref="PropertyType"/>).
    /// </summary>
    public string? SummaryPropertyType { get; init; }

    /// <summary>
    /// Field 7 — ที่ตั้งทรัพย์สิน, composed from the property (AppraisalSummaryCommonLoader.CollateralLocationSql).
    /// Settable so the internal book can fall back to the machine location for a machine-only appraisal.
    /// </summary>
    public string? CollateralAddress { get; set; }

    /// <summary>
    /// Field 8 — Administrative sub-district (เขตการปกครอง). The property's (block: the project's)
    /// DOPA sub-district — the same one that feeds the ตำบล/แขวง segment of
    /// <see cref="CollateralAddress"/>, so the two header lines always agree. The DOPA master's
    /// name, else the stored code; blank only when there is no code.
    /// </summary>
    public string? AdministrativeDistrict { get; init; }

    /// <summary>Field 9 — Land Office name.</summary>
    public string? LandOffice { get; init; }

    /// <summary>
    /// Field 10 — Old appraisal value: the prior appraisal's live appraised value, resolved
    /// through Appraisals.PrevAppraisalId. Null when there is no prior appraisal, or when the
    /// prior appraisal has no valuation yet (in which case <see cref="HasPrevAppraisal"/> is
    /// still true and the row renders with a dash).
    /// </summary>
    public decimal? OldAppraisalValue { get; init; }

    /// <summary>True when the appraisal has a PrevAppraisalId — gates the ราคาประเมินเดิม row.
    /// Deliberately independent of AppraisalType: any appraisal carrying a prior-appraisal link
    /// has a meaningful previous value to show.</summary>
    public bool HasPrevAppraisal { get; init; }

    /// <summary>True when AppraisalType is ReAppraisal. Still gates the วงเงินสินเชื่อ row
    /// (hidden for reappraisals); no longer gates ราคาประเมินเดิม — see <see cref="HasPrevAppraisal"/>.</summary>
    public bool IsReAppraisal { get; init; }

    /// <summary>
    /// Field 11 — Appraiser line.
    /// Internal: literal bank name.  External: company name.
    /// </summary>
    public string? Appraiser { get; init; }

    /// <summary>
    /// Field 12 — Loan / facility limit (the last-row amount).
    /// Labelled วงเงินสินเชื่อ by default, ขอเพิ่มวงเงิน when <see cref="IsIncreaseLimit"/>.
    /// </summary>
    public decimal? LoanValue { get; init; }

    /// <summary>
    /// True for the "increase credit limit" purpose. Drives BOTH the วงเงินสินเชื่อเดิม
    /// (existing limit) row and the ขอเพิ่มวงเงิน relabel of the loan row. Default false
    /// (space reserved but hidden) until the specific purpose + source are wired.
    /// </summary>
    public bool IsIncreaseLimit { get; init; }

    /// <summary>วงเงินสินเชื่อเดิม — existing credit limit; shown only when <see cref="IsIncreaseLimit"/>.</summary>
    public decimal? ExistingLoanValue { get; init; }

    // ── Collateral detail rows ────────────────────────────────────────────────────

    /// <summary>Fields 13–19 — One row per property group.</summary>
    public IReadOnlyList<SummaryGroupRow> Groups { get; init; } = [];

    // ── Totals ───────────────────────────────────────────────────────────────────

    /// <summary>Field 20 — Total appraisal value (sum of group appraisal values).</summary>
    public decimal? TotalAppraisalValue { get; init; }

    /// <summary>
    /// Field 21 — Building coverage / insurance amount.
    /// Source: ValuationAnalyses.InsuranceValue (buildings + condos, stored at the overall appraisal level, not
    /// per-group). Exception: the machine summary sets it to ทุนประกันภัยเครื่องจักร instead —
    /// ValuationAnalyses.MachineryInsuranceValue, else that form's machinery appraisal total when it is null.
    /// See AppraisalSummaryMachineDataProvider.
    /// </summary>
    public decimal? BuildingCoverageAmount { get; init; }

    /// <summary>Field 22 — Forced sale value (70% of total appraisal value by convention).</summary>
    public decimal? ForcedSaleValue { get; init; }

    /// <summary>The force-sale rate in percent that stands behind <see cref="ForcedSaleValue"/> (appraisal override, else the project's, else the system default); printed as "(70%)" in the conclusion. Null when it is not known.</summary>
    public decimal? ForceSaleRate { get; init; }

    // ── Under-construction split (land & building summary only) ──────────────────
    // When some property carries a construction inspection below 100%, the ราคาประเมิน column
    // splits into เมื่อแล้วเสร็จ 100% (the figures above) and ตามสภาพปัจจุบัน (the two below),
    // and the totals block grows the current-condition rows. Left false/null by every other
    // summary provider, which keeps the single-value layout.

    /// <summary>True when the report renders the 100% / current-condition split.</summary>
    public bool HasUnderConstruction { get; init; }

    /// <summary>รวมมูลค่าทรัพย์สินตามสภาพปัจจุบัน — the sum of each group's
    /// <see cref="SummaryGroupRow.GroupTotalCurrent"/>: land + the current-condition building
    /// subtotal for a group under construction, the appraised value for every other group.</summary>
    public decimal? CurrentConditionTotal { get; init; }

    /// <summary>ราคาบังคับขายตามสภาพปัจจุบัน — <see cref="CurrentConditionTotal"/> x the same
    /// force-sale rate as <see cref="ForcedSaleValue"/>, rounded to the nearest 1,000.</summary>
    public decimal? CurrentConditionForcedSaleValue { get; init; }

    /// <summary>Field 18 — Overall condition (from AppraisalDecisions.Condition).</summary>
    public string? Condition { get; init; }

    /// <summary>Field 19 — Overall remark (from AppraisalDecisions.Remark).</summary>
    public string? Remark { get; init; }

    // ── Property attributes ───────────────────────────────────────────────────────

    /// <summary>Field 23 — Land owner name.</summary>
    public string? LandOwner { get; set; }

    /// <summary>Field 24 — Entry/exit rights description.</summary>
    public string? EntryExitRights { get; init; }

    /// <summary>Field 25 — Building owner name.</summary>
    public string? BuildingOwner { get; set; }

    /// <summary>Field 26 — Land condition / obligation description (joined fallback).</summary>
    public string? LandCondition { get; init; }

    /// <summary>Field 26 — Land condition per group (rendered one line each).</summary>
    public IReadOnlyList<string> LandConditions { get; init; } = [];

    /// <summary>
    /// Text used for <see cref="Obligation"/> when the collateral has no obligation recorded.
    /// Stating it explicitly beats falling through to the generic "-" placeholder
    /// (.kv .v:empty::before in summary-styles), which reads as "unknown".
    /// </summary>
    public const string NoObligationText = "ไม่มีภาระผูกพัน";

    /// <summary>Field 27 — Obligation (encumbrance) details. Machinery only: land, building and condo print the two lines below.</summary>
    public string? Obligation { get; init; }

    /// <summary>Field 27 — ภาระผูกพันการจำนอง ("ไม่มี" when not mortgaged). Land, building and condo.</summary>
    public string? ObligationMortgage { get; set; }

    /// <summary>Field 27 — ภาระผูกพันอื่นๆ ("ไม่มี" when none). Land, building and condo.</summary>
    public string? ObligationOthers { get; set; }

    /// <summary>Field 28 — Urban planning / city plan colour (UrbanPlanningType).</summary>
    public string? CityPlan { get; init; }

    /// <summary>
    /// Field 29 — GPS coordinates as "Lat, Lon" string.
    /// Built from LandAppraisalDetails.Latitude / Longitude value-object columns.
    /// </summary>
    public string? Gps { get; set; }

    /// <summary>
    /// Field 30 — Government assessed value.
    /// Source: GovernmentPrice from LandTitles (first verified title).
    /// </summary>
    public decimal? GovernmentAssessedValue { get; init; }

    /// <summary>
    /// Field 30 — Government price text (per sq.wa), grouped by same price with title-number
    /// detail when prices differ. Preferred over <see cref="GovernmentAssessedValue"/> for display.
    /// </summary>
    public string? GovernmentPriceText { get; init; }

    /// <summary>Field 31 — Utilization / current use description (joined fallback).</summary>
    public string? Utilization { get; init; }

    /// <summary>Field 31 — Utilization per group (rendered one line each).</summary>
    public IReadOnlyList<string> Utilizations { get; init; } = [];

    // ── Machine-variant attributes (§2.1.3.3; null for Land/Condo) ─────────────────

    /// <summary>Machine type (ประเภทเครื่องจักร).</summary>
    public string? MachineType { get; init; }

    /// <summary>Market demand / saleability conditions (สภาพความต้องการของตลาด).</summary>
    public string? MarketDemandConditions { get; init; }

    // ── Construction-variant (§2.1.4 ตรวจงวดก่อสร้าง; null for other variants) ──────

    /// <summary>อ้างอิงรายงานการประเมิน (refer to a prior appraisal book) — checkbox.</summary>
    public bool IsReferAppraisalBook { get; init; }
    /// <summary>Refer appraisal book number (prior appraisal's AppraisalNumber).</summary>
    public string? ReferAppraisalBookNumber { get; init; }
    /// <summary>อ้างอิงรายงานการตรวจงานก่อสร้าง — checkbox.</summary>
    public bool IsReferConstructionBook { get; init; }
    /// <summary>Refer construction-inspection book number.</summary>
    public string? ReferConstructionBookNumber { get; init; }
    /// <summary>ตรวจครั้งที่ in the อ้างอิง row — round of the PREVIOUS inspection being referenced.</summary>
    public string? InspectionRound { get; init; }
    /// <summary>ตรวจครั้งที่ in the value block — round of THIS (current) inspection.</summary>
    public string? CurrentInspectionRound { get; init; }
    /// <summary>งวดงานที่ (installment work no) — no stored source; deferred.</summary>
    public string? InstallmentNumber { get; init; }
    /// <summary>ชื่ออาคาร (building name).</summary>
    public string? BuildingName { get; init; }
    /// <summary>ราคาประเมิน เนื่องจากงานเสร็จ 100% (building value at 100%).</summary>
    public decimal? BuildingValue100 { get; init; }
    /// <summary>ราคาประเมินที่ดิน (land appraisal value).</summary>
    public decimal? LandAppraisalValue { get; init; }
    /// <summary>มูลค่าอาคาร ณ ปัจจุบัน (current building value).</summary>
    public decimal? CurrentBuildingValue { get; init; }
    /// <summary>รวมราคา ที่ดิน+อาคาร (100%).</summary>
    public decimal? TotalLandBuilding100 { get; init; }
    /// <summary>รวมราคา ที่ดิน+อาคาร ณ ปัจจุบัน.</summary>
    public decimal? TotalLandCurrentBuilding { get; init; }
    /// <summary>ผลงานก่อนหน้า/เดิม % (previous progress).</summary>
    public decimal? PreviousProgressPct { get; init; }
    /// <summary>ผลงานที่สร้างเพิ่มขึ้น % (current increment).</summary>
    public decimal? AdditionalProgressPct { get; init; }
    /// <summary>รวมผลการดำเนินงาน % (total progress).</summary>
    public decimal? TotalProgressPct { get; init; }
    /// <summary>สำเนาใบอนุญาตก่อสร้าง uploaded — checkbox (deferred default).</summary>
    public bool HasConstructionLicense { get; init; }
    /// <summary>ตารางแสดงผลงานการก่อสร้าง present — checkbox (CI document attached).</summary>
    public bool HasProgressTable { get; init; }
    /// <summary>ภาพถ่ายการก่อสร้าง present — checkbox (deferred default).</summary>
    public bool HasConstructionPhoto { get; init; }
    /// <summary>Per-building progress breakdown remark (หมายเหตุ).</summary>
    public string? ConstructionRemark { get; init; }

    // ── Block-variant (§2.1.5 Block; null for other variants) ─────────────────────

    /// <summary>ชื่อโครงการ (project name).</summary>
    public string? ProjectName { get; init; }
    /// <summary>ที่ตั้งโครงการ (project address, composed).</summary>
    public string? ProjectAddress { get; init; }
    /// <summary>เจ้าของโครงการ (developer).</summary>
    public string? Developer { get; init; }
    /// <summary>ลักษณะโครงการ (project details + house-model list, composed).</summary>
    public string? ProjectDetails { get; init; }
    /// <summary>วันที่เปิดขายโครงการ — preformatted Thai partial date (year / month-year / day-month-year).</summary>
    public string? ProjectSaleLaunchDate { get; init; }
    /// <summary>สาธารณูปโภค (utilities).</summary>
    public string? Utilities { get; init; }
    /// <summary>สิ่งอำนวยความสะดวก (facilities).</summary>
    public string? Facilities { get; init; }
    /// <summary>Default wording for the block appraisal-value line.</summary>
    public string? AppraisalValueWording { get; init; }
    /// <summary>Summary Table of Assessed Price – Building (LB/L projects).</summary>
    public IReadOnlyList<BlockBuildingUnitRow> BuildingUnits { get; init; } = [];
    /// <summary>Summary Table of Assessed Price – Condo (U projects).</summary>
    public IReadOnlyList<BlockCondoUnitRow> CondoUnits { get; init; } = [];

    // ── Price analysis method flags ───────────────────────────────────────────────

    /// <summary>Field 32 — WQS (Weighted Quantity Survey) method used.</summary>
    public bool IsWqs { get; init; }

    /// <summary>Field 33 — Sale Grid / Direct Comparison method used.</summary>
    public bool IsSaleGrid { get; init; }

    /// <summary>Field 34 — Cost approach method used (BuildingCost).</summary>
    public bool IsCost { get; init; }

    /// <summary>Field 35 — Income approach method used.</summary>
    public bool IsIncome { get; init; }

    /// <summary>Field 36 — Hypothesis (Land+Building or Condo) method used.</summary>
    public bool IsHypothesis { get; init; }

    /// <summary>Field 37 — Leasehold method used.</summary>
    public bool IsLeasehold { get; init; }

    /// <summary>Field 38 — Profit Rent method used.</summary>
    public bool IsProfitRent { get; init; }

    // ── Appraiser comment ─────────────────────────────────────────────────────────

    /// <summary>Field 39 — Appraiser opinion / comment. Sourced uniformly from the bank's internal
    /// opinion (AppraisalDecision.InternalAppraiserOpinion): the book-verifier's opinion on the
    /// external assignment path, the internal appraiser's own opinion on the internal path.</summary>
    public string? AppraiserComment { get; init; }

    /// <summary>Section 5.2 สมมติฐานเพิ่มเติม / พิเศษ — the Decision Summary textarea (AppraisalDecisions.AdditionalAssumptions), line breaks kept.</summary>
    public string? AdditionalAssumptions { get; init; }

    // ── Sign-off ──────────────────────────────────────────────────────────────────

    /// <summary>Field 40 — Staff appraiser full name.</summary>
    public string? AppraisalStaffName { get; init; }

    /// <summary>Field 40a — Staff appraiser position.</summary>
    public string? AppraisalStaffPosition { get; init; }

    /// <summary>
    /// Field 41 — Checker name.
    /// No dedicated checker role column in the current schema — deferred (null).
    /// </summary>
    public string? AppraisalCheckerName { get; init; }

    /// <summary>Field 41a — Checker position (deferred, null).</summary>
    public string? AppraisalCheckerPosition { get; init; }

    /// <summary>
    /// Field 41b — Verify-level name.
    /// No dedicated verify role column in the current schema — deferred (null).
    /// </summary>
    public string? AppraisalVerifyName { get; init; }

    /// <summary>Field 41c — Verify-level position (deferred, null).</summary>
    public string? AppraisalVerifyPosition { get; init; }

    // ── Committee / approver block (fields 42–51) ─────────────────────────────────

    /// <summary>
    /// Field 42 — Meeting number string (e.g. "12/2567").
    /// Only displayed when ShowMeeting = true (FacilityLimit > 30M, group 3).
    /// </summary>
    public string? MeetingNumber { get; init; }

    /// <summary>Field 43 — Meeting date.</summary>
    public DateTime? MeetingDate { get; init; }

    /// <summary>Latest approval-vote date — used for the sub-committee header (no meeting).</summary>
    public DateTime? ApprovalDate { get; init; }

    /// <summary>True when the appraisal status is Completed — gates the committee/approval block.</summary>
    public bool IsCompleted { get; init; }

    /// <summary>
    /// True when the committee/meeting block should be shown.
    /// Gate: FacilityLimit > 30,000,000 (application group 3) AND a review exists.
    /// </summary>
    public bool ShowMeeting { get; init; }

    /// <summary>
    /// Field 44 — Overall approval decision.
    /// Derived: VotesApprove > VotesReject among CommitteeVotes for the review.
    /// </summary>
    public bool? ApproverDecisionApproved { get; init; }

    /// <summary>Fields 45–50 — Individual approver rows.</summary>
    public IReadOnlyList<ApproverRow> Approvers { get; init; } = [];

    /// <summary>Field 51 — Committee summary comment (CommitteeOpinion).</summary>
    public string? ApproverSummaryComment { get; init; }

    /// <summary>Optional override for the ราคาประเมิน row in the committee table (e.g. block → "ตามแนบ").
    /// When null the numeric TotalAppraisalValue is shown.</summary>
    public string? ApprovalValueText { get; init; }

    /// <summary>Optional override for the รายการทรัพย์สิน row in the committee table (e.g. block →
    /// ชื่อโครงการ + ที่ตั้งโครงการ). When null CollateralAddress is shown.</summary>
    public string? ApprovalPropertyText { get; init; }

    // ── Unified appraisal-book discriminators (set by AppraisalBookDataProvider) ──────
    // For the standalone summary forms these stay default (IsExternal=false, BodyType=null)
    // and are simply ignored.

    /// <summary>True when the appraisal was done by an external company (drives external cover/letter).</summary>
    public bool IsExternal { get; set; }

    /// <summary>Internal body variant: "standard" | "construction" | "block". Null for external.</summary>
    public string? BodyType { get; set; }

    /// <summary>The appraiser's choice of book format: "short" (ฉบับย่อ: checkbox pages for sections 2-4 where a short partial exists) or "full" / null (ฉบับเต็ม). Set by AppraisalBookDataProvider from Appraisals.ReportFormat.</summary>
    public string? BookFormat { get; set; }

    /// <summary>Stable keys of the parts the appraiser hid (appraisal.AppraisalReportBooks.HiddenPartKeys): not printed, no number, not in the contents. Honoured by the numbered books (standard / condo / machine) only.</summary>
    public IReadOnlyList<string> HiddenPartKeys { get; set; } = [];

    /// <summary>Appraisal-wide boxes of the short form (key = name), e.g. "LandDocumentValidation": the result of the title check across every land. Empty unless the book is a short form.</summary>
    public IReadOnlyDictionary<string, CheckGroup> ShortRows { get; set; } = new Dictionary<string, CheckGroup>();

    // ── External cover / company-letter fields (set only on the external book branch) ──
    // Populated by ExternalBookBuilder; null for every internal/standalone form.

    /// <summary>External company name (auth.Companies.Name).</summary>
    public string? CompanyName { get; set; }
    /// <summary>External company composed address.</summary>
    public string? CompanyAddress { get; set; }
    /// <summary>External company telephone.</summary>
    public string? CompanyTel { get; set; }
    /// <summary>Literal bank name shown as the "เสนอ" recipient on the external cover/letter.</summary>
    public string? BankName { get; set; }
    /// <summary>Report/verification date used on the company letter.</summary>
    public DateTime? VerifyDate { get; set; }
    /// <summary>Letter subject line (fixed wording).</summary>
    public string? Subject { get; set; }
    /// <summary>Property-type summary string (e.g. "บ้านเดี่ยว จำนวน 1 หลัง เนื้อที่ …").</summary>
    public string? PropertyTypeSummary { get; set; }
    /// <summary>The cover's centred property block (what it is / how big / where), from <c>CoverNarrative</c>. Empty for the body types it does not cover; the cover then keeps its ประเภททรัพย์สิน / ที่ตั้งทรัพย์สิน lines.</summary>
    public IReadOnlyList<string> CoverLines { get; set; } = [];

    // ── external book: the สรุปผลการประเมินมูลค่าทรัพย์สิน page (written by AppraisalBookDataProvider for the external book only) ─────
    /// <summary>"ตั้งอยู่…": the cover's address line, multi-line allowed; null when there is no address.</summary>
    public string? LocationText { get; set; }
    /// <summary>รายละเอียดทรัพย์สิน: one block per part that exists (ที่ดิน, สิ่งปลูกสร้าง, ห้องชุด, เครื่องจักร).</summary>
    public IReadOnlyList<ExternalPropertyBlock> PropertyBlocks { get; set; } = [];
    /// <summary>The condo units' obligation texts, one item per room (ExternalBookBuilder); LetterOwnerRows.Obligations combines them with the lands' into the ภาระผูกพัน rows.</summary>
    public IReadOnlyList<ExternalObligationItem> CondoObligationItems { get; set; } = [];
    /// <summary>การรอนสิทธิ: every deed's text ("ไม่มี" when none), several entries on separate lines; null when there is no land.</summary>
    public string? EvictionText { get; set; }
    /// <summary>The approach(es) the valuation used, in words ("วิธีคิดจากต้นทุน (Cost Approach)"); null when none is known.</summary>
    public string? ApproachMethodsText { get; set; }
    /// <summary>Composed collateral location (ThaiAddressFormatter) for the external cover/letter.</summary>
    public string? CollateralLocation { get; set; }
    /// <summary>Comma-joined land title deed numbers.</summary>
    public string? TitleDeedNumbers { get; set; }
    /// <summary>The summary page's deed text: the same deeds as running Thai text ("โฉนดที่ดินเลขที่ 101, 102 และ 103 และ น.ส.3 ก. เลขที่ 204"; above 10 a count per type).</summary>
    public string? TitleDeedGroups { get; set; }
    /// <summary>Total count of land title deeds.</summary>
    public int? TotalTitleDeeds { get; set; }
    /// <summary>True when <see cref="TitleDeedNumbers"/> is a count per document type (more than 10 numbered deeds) rather than the numbers; the letter then points at the section that lists them.</summary>
    public bool TitleDeedsSummarised { get; set; }
    /// <summary>Deeds with no number: counted in <see cref="TotalTitleDeeds"/> but not listed.</summary>
    public int UnnumberedTitleDeeds { get; set; }
    /// <summary>The company letter's land area formatted "{rai} - {ngan} - {wa} ไร่ หรือ {totalSqWa} ตารางวา".</summary>
    public string? LandAreaText { get; set; }
    /// <summary>The summary page's land area on the title documents in words ("2 ไร่ 2 งาน 66 ตารางวา (หรือ 1,066 ตารางวา)", <c>ThaiLandAreaFormatter.Describe</c>); null when no title carries an area.</summary>
    public string? LandAreaWords { get; set; }
    /// <summary>Building details text ("{type} {floors} ชั้น แบบ {model}").</summary>
    public string? BuildingDetailsText { get; set; }
    /// <summary>Condo owner name.</summary>
    public string? CondoOwner { get; set; }
    /// <summary>The machinery registration numbers, deduplicated, with runs of consecutive numbers collapsed (<c>MachineRegistrationList</c>); one entry per line on the letter.</summary>
    public IReadOnlyList<string> MachineRegistrations { get; set; } = [];
    /// <summary>Comma-joined Thai pricing-method labels.</summary>
    public string? PriceMethod { get; set; }
    /// <summary>
    /// Collateral value for the external company letter (ValuationAnalyses.AppraisedValue).
    /// Distinct from <see cref="TotalAppraisalValue"/> (the internal summary's group-sum total);
    /// the external branch populates this one. Fire-insurance value reuses
    /// <see cref="BuildingCoverageAmount"/> (same ValuationAnalyses.InsuranceValue source).
    /// </summary>
    public decimal? CollateralValue { get; set; }

    // ── book-core: internal front page fan-out + company-letter additions ─────────────
    // Written by AppraisalBookDataProvider / ExternalBookBuilder only.

    /// <summary>
    /// Internal book only. The FURTHER summary forms behind the front page when the appraisal fans out to
    /// several (land-building, then condo, then machine — exactly the forms appraisal-summary renders). The
    /// first form is this model itself; the template swaps `model` for each of these in turn, so every form
    /// reads the same fields it does in the standalone summary. Empty for every other appraisal.
    /// </summary>
    public IReadOnlyList<AppraisalSummaryModel> ExtraSummaryForms { get; set; } = [];

    /// <summary>Company letter: one row per analysed approach (selected one + reference ones), see <see cref="ApproachValueRow"/>.</summary>
    public IReadOnlyList<ApproachValueRow> ApproachValues { get; set; } = [];

    /// <summary>Company letter: เหตุผลการเลือกวิธีประเมิน — PricingAnalysis.Remark (per group when several).</summary>
    public string? SelectionReason { get; set; }

    /// <summary>Company letter: true when the appraisal has more than one property group, so the value table shows a กลุ่มที่ column.</summary>
    public bool ApproachValuesMultiGroup { get; set; }

    /// <summary>Section 5.1 วิธีการประเมินมูลค่า, as paragraphs (see <see cref="Reporting.Application.Providers.PricingNarrative"/>); empty when no approach was analysed.</summary>
    public IReadOnlyList<string> PriceMethodNarrative { get; set; } = [];

    // ── Composite section props (rendered by the unified appraisal-book template) ──
    // Set only by AppraisalBookDataProvider (loaded once for every variant).
    // Standalone summary providers leave all of these null/empty (zero behaviour change).

    /// <summary>
    /// Land + Building details (§2.1.2.4 / §2.1.2.5), grouped by property group and rendered
    /// group-major ("กลุ่มที่ N → its land(s) → its building(s)"). Empty when neither present.
    /// </summary>
    public IReadOnlyList<PropertyGroupDetail> PropertyGroups { get; set; } = [];

    /// <summary>Every land section of every property group, in group order — what the land + building book prints under
    /// ทำเลที่ตั้ง / เอกสารสิทธิ์ / รายละเอียดที่ดิน, which are organised by topic rather than by group.</summary>
    public IReadOnlyList<LandSection> AllLands => PropertyGroups.SelectMany(g => g.Lands).ToList();

    /// <summary>Every building section of every property group, in group order.</summary>
    public IReadOnlyList<BuildingSection> AllBuildings => PropertyGroups.SelectMany(g => g.Buildings).ToList();

    /// <summary>ส่วนพัฒนา items / photos across every group (the construction flow has no per-group pages).</summary>
    public IReadOnlyList<DevelopmentItem> AllDevelopmentItems => PropertyGroups.SelectMany(g => g.DevelopmentItems).ToList();
    public IReadOnlyList<string> AllDevelopmentPhotos => AllBuildings.Where(b => b.IsDevelopmentOnly && b.PhotoSrc != null).Select(b => b.PhotoSrc!).Take(3).ToList();

    /// <summary>
    /// The groups the valuation chapter walks: every property group, plus any group that has a pricing page but no land or
    /// building (a machine-only or lease-only group is left out of <see cref="PropertyGroups"/>), in group order.
    /// </summary>
    public IReadOnlyList<PropertyGroupDetail> PricingGroups
    {
        get
        {
            var pricing = new (int Number, string? Name)[0]
                .Concat(WqsSections.Select(s => (s.GroupNumber, s.GroupName)))
                .Concat(SaleGridSections.Select(s => (s.GroupNumber, s.GroupName)))
                .Concat(CostMachineSections.Select(s => (s.GroupNumber, s.GroupName)))
                .Concat(IncomeSections.Select(s => (s.GroupNumber, s.GroupName)))
                .Concat(ProfitRentSections.Select(s => (s.GroupNumber, s.GroupName)))
                .Concat(LeaseholdSections.Select(s => (s.GroupNumber, s.GroupName)))
                .Concat(HypothesisSections.Select(s => (s.GroupNumber, s.GroupName)));
            var groups = PropertyGroups.ToList();
            foreach (var (number, name) in pricing)
                if (groups.All(g => g.GroupNumber != number))
                    groups.Add(new PropertyGroupDetail { GroupNumber = number, GroupName = name });
            return groups.OrderBy(g => g.GroupNumber).ToList();
        }
    }

    /// <summary>Construction progress section (§2.1.2.6). Null when not included in this report.</summary>
    public ConstructionSection? ConstructionSection { get; set; }

    /// <summary>
    /// Market comparison sections (§2.1.2.8), one per rendering group.
    /// For the comparison section the loader returns a list of 1 (all comparables share one section).
    /// Empty when no comparables exist for this appraisal.
    /// </summary>
    public IReadOnlyList<ComparisonSection> ComparisonSections { get; set; } = [];

    /// <summary>
    /// WQS price-analysis sections (§2.1.2.9), one per property group that uses the WQS method.
    /// Empty when no WQS method exists for this appraisal.
    /// </summary>
    public IReadOnlyList<WqsSection> WqsSections { get; set; } = [];

    /// <summary>
    /// Sale grid / direct comparison sections (§2.1.2.10), one per property group.
    /// Empty when no SaleGrid / DirectComparison method exists.
    /// </summary>
    public IReadOnlyList<SaleGridSection> SaleGridSections { get; set; } = [];

    /// <summary>Condo details section (§2.1.2.3). Null when not included in this report.</summary>
    public CondoSection? CondoSection { get; set; }

    /// <summary>Machine details section (§2.1.2.7). Null when not included in this report.</summary>
    public MachineSection? MachineSection { get; set; }

    /// <summary>The report book's custom sections (appraisal.AppraisalReportSections) in print order, bodies rendered. Empty = the book prints exactly as it did before custom sections existed.</summary>
    public IReadOnlyList<CustomSection> CustomSections { get; set; } = [];

    /// <summary>
    /// The book provider sets this: the template then writes a <c>&lt;!-- KEY: … --&gt;</c> comment after every part marker, so the assembler / outline know each
    /// part by its stable key. A comment only (no visual change); false (the default) leaves the HTML byte for byte as it was.
    /// </summary>
    public bool EmitPartKeys { get; set; }

    /// <summary>The report intro page (1.1, 1.2, 1.4 texts); never null: nothing saved is a section of nulls, printed as dashes.</summary>
    public ReportIntroSection ReportIntro { get; set; } = new();

    /// <summary>
    /// Cost approach – machinery sections (§2.1.2.11), one per rendering group.
    /// For the cost-machine section the loader returns a list of 1 (internal grouping is per MachineCostGroup).
    /// Empty when no MachineryCost items exist.
    /// </summary>
    public IReadOnlyList<CostMachineSection> CostMachineSections { get; set; } = [];

    /// <summary>PropertyGroups.GroupNumber → the AppraisalProperties.PropertyType codes the group holds (L, LB, B, U, MAC ...). Read by ComparisonSubject.</summary>
    public IReadOnlyDictionary<int, IReadOnlyList<string>> GroupPropertyTypes { get; set; } = new Dictionary<int, IReadOnlyList<string>>();

    // ── Part B — new pricing-method sections ─────────────────────────────────────

    /// <summary>
    /// Income (DCF) sections (§2.1.2.xx), one per property group that uses the Income method.
    /// Empty when no Income method exists for this appraisal.
    /// </summary>
    public IReadOnlyList<IncomeSection> IncomeSections { get; set; } = [];

    /// <summary>
    /// Profit Rent sections, one per property group that uses the ProfitRent method.
    /// Empty when no ProfitRent method exists for this appraisal.
    /// </summary>
    public IReadOnlyList<ProfitRentSection> ProfitRentSections { get; set; } = [];

    /// <summary>
    /// Leasehold sections, one per property group that uses the Leasehold method.
    /// Empty when no Leasehold method exists for this appraisal.
    /// </summary>
    public IReadOnlyList<LeaseholdSection> LeaseholdSections { get; set; } = [];

    /// <summary>
    /// Hypothesis (residual) sections, one per property group that uses the Hypothesis method.
    /// Empty when no Hypothesis method exists for this appraisal.
    /// </summary>
    public IReadOnlyList<HypothesisSection> HypothesisSections { get; set; } = [];

    /// <summary>The appraiser's Law &amp; Regulation records (book section 4). Empty -> the numbered book has no section 4 and the sections after it close up.</summary>
    public IReadOnlyList<LawRecord> LawRecords { get; set; } = [];

    /// <summary>Appendix image section (§2.1.2.12+). Null when no image entries exist.</summary>
    public AppendixSection? AppendixSection { get; set; }

    /// <summary>
    /// PDF document IDs keyed by slot name (e.g. "appendix-0", one per appendix group).
    /// Merged at the corresponding &lt;!-- SLOT: name --&gt; marker by PdfSharpAssembler,
    /// so each group's PDFs land under that group's heading.
    /// Defaults to empty; populated by internal-report providers via AppendixSectionLoader.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<Guid>> AttachmentsBySlot { get; set; }
        = new Dictionary<string, IReadOnlyList<Guid>>();

    // ── book-types ──────────────────────────────────────────────────────────────────
    // Block (project) pages of the book; written by AppraisalBookDataProvider via BlockBookSectionLoader.

    /// <summary>Block project pages (project land / detail / per-model / analysis / unit tables). Null for a non-project appraisal.</summary>
    public BlockBookSection? BlockSection { get; set; }
}

/// <summary>
/// One registration/installation set within a machine group: the heading that names the set, and
/// the machines under it. The machine summary prints one table ROW per section, so the sets read as
/// separate blocks rather than stacking inside a single cell.
/// </summary>
public sealed record SummaryMachineSection
{
    /// <summary>Heading line, including its own "จำนวน N เครื่อง" count.</summary>
    public required string Heading { get; init; }

    /// <summary>
    /// The machines under this heading, in the appraiser's sequence; each carries its own remark. The template numbers them,
    /// starting from 1 again in every section, so each set counts itself.
    /// </summary>
    public required List<SummaryItemRow> Items { get; init; }

    /// <summary>
    /// What the machines in this section were appraised at, summed from the selected cost
    /// method's per-machine fair market values. Null when not one machine in the section carries
    /// a value — a section nobody has priced prints no total rather than a misleading 0.00.
    /// </summary>
    public decimal? TotalValue { get; init; }

    /// <summary>Σ Quantity of the machines in this section (a blank quantity counts 1): the พื้นที่ / จำนวน cell of the section's subtotal row.</summary>
    public int QuantityTotal { get; init; }
}

/// <summary>One collateral group row in the per-group valuation table (fields 13–19).</summary>
public sealed class SummaryGroupRow
{
    /// <summary>Group number (1-based sequence).</summary>
    public int GroupNumber { get; init; }

    /// <summary>Group name / description.</summary>
    public string? GroupName { get; init; }

    /// <summary>Property type code for this group.</summary>
    public string? PropertyType { get; init; }

    /// <summary>Collateral details (title number / unit / address snippet).</summary>
    public string? CollateralDetails { get; init; }

    /// <summary>
    /// Machinery only: the group's registration/installation sets, one per printed table row,
    /// replacing both <see cref="CollateralDetails"/> and <see cref="DetailItems"/> for the group.
    /// Other property types leave it null and keep the single-line form.
    /// </summary>
    public List<SummaryMachineSection>? MachineSections { get; init; }

    /// <summary>
    /// Machinery only: what to call this group in print. The provider resolves it so the template
    /// never has to handle a missing name — <see cref="GroupName"/> when it has one, otherwise
    /// "กลุ่มที่ N". The domain requires a group name, so the fallback is defensive only.
    /// </summary>
    public string? GroupLabel { get; init; }

    /// <summary>Land area in rai-ngan-wa format, or unit count for buildings.</summary>
    public string? AreaOrUnit { get; init; }

    /// <summary>Price per unit (from GroupValuations.ValuePerUnit).</summary>
    public decimal? PricePerAreaOrUnit { get; init; }

    /// <summary>Group appraisal value (from GroupValuations.AppraisedValue).</summary>
    public decimal? AppraisalValue { get; init; }

    /// <summary>Condition text for this group.</summary>
    public string? Condition { get; init; }

    /// <summary>Remark text for this group.</summary>
    public string? Remark { get; init; }

    // ── Cost-approach per-item breakdown (land-building standard body) ─────────────
    // Populated only for the land-building summary. Condo/Machine leave these default
    // and keep using the flat fields above.

    /// <summary>
    /// True when the group renders the per-item breakdown — ☑ ที่ดิน / ☑ สิ่งปลูกสร้าง /
    /// ส่วนพัฒนา as separate valued rows — instead of one combined
    /// ☑ ที่ดินพร้อมสิ่งปลูกสร้าง row. Requires the Cost approach (the only one storing
    /// per-component values) on a group NOT entered as a single LandAndBuilding / Leasehold
    /// property. A land-only cost group still uses this layout; it simply has no building rows.
    /// </summary>
    public bool SplitLandAndBuilding { get; init; }

    /// <summary>True when the group contains land (renders ☑ ที่ดิน).</summary>
    public bool HasLand { get; init; }

    /// <summary>
    /// First-column label of the land row in the split layout — normally "ที่ดิน", but a leasehold
    /// group keeps its tenure ("สิทธิการเช่าที่ดิน"). Resolved from the CollateralType parameter map,
    /// never a literal. The split branch used to hardcode the Thai text, so an LSL group silently lost
    /// its tenure the moment a Cost approach was saved: only the combined branch reads
    /// <see cref="PropertyType"/>, and Cost + non-(LB|LS) forces the split.
    /// </summary>
    public string? LandRowLabel { get; init; }

    /// <summary>True when the group contains buildings (renders ☑ สิ่งปลูกสร้าง).</summary>
    public bool HasBuilding { get; init; }

    /// <summary>
    /// First-column label of the building row (and of the ส่วนพัฒนา header row when the group has no
    /// building lines to carry the marker). Resolved from the CollateralType parameter map for the
    /// same reason as <see cref="LandRowLabel"/> — the form must not carry Thai text in markup.
    /// </summary>
    public string? BuildingRowLabel { get; init; }

    /// <summary>
    /// First-column label of the under-construction building block, e.g.
    /// "สิ่งปลูกสร้าง (อยู่ระหว่างก่อสร้าง)". Derived from <see cref="BuildingRowLabel"/> so the noun
    /// still resolves through the CollateralType parameter map — only the qualifier is added.
    /// Read only when the report shows the เมื่อแล้วเสร็จ 100% / ตามสภาพปัจจุบัน split.
    /// </summary>
    public string? BuildingRowLabelUnderConstruction { get; init; }

    /// <summary>Land title description (โฉนด…), without the building clause.</summary>
    public string? LandDescription { get; init; }

    /// <summary>One entry per land title — rendered as separate lines in every land row.</summary>
    public List<string> LandDescriptions { get; init; } = [];

    /// <summary>
    /// One line per land-area deduction, e.g. "แนวสายส่งไฟฟ้าแรงสูง ประมาณ 4-2-50 ไร่" — printed under
    /// the title list after "หักเนื้อที่ประเมินเนื่องจาก". Empty when nothing was deducted, and the
    /// row then prints exactly as before.
    /// </summary>
    public List<string> LandDeductionLines { get; init; } = [];

    /// <summary>What is left after <see cref="LandDeductionLines"/>, e.g. "36-2-89 ไร่ หรือ 14,689 ตารางวา".</summary>
    public string? LandNetAreaText { get; init; }

    /// <summary>Building clauses (พร้อม…), one per building, each with its own remark. Shown after the land
    /// titles in the market/combined land row (separated from the land title list). Excludes
    /// enhancement-only properties — see <see cref="DevelopmentDescriptions"/>.</summary>
    public List<SummaryItemRow> BuildingClauses { get; init; } = [];

    /// <summary>ส่วนพัฒนา lines for the market/combined row — descriptive only, since that layout
    /// carries a single blended figure with no per-line money column. Holds just the rows of
    /// properties whose Building Detail is entirely non-building, which therefore print no
    /// "พร้อม…" clause of their own.</summary>
    public List<SummaryItemRow> DevelopmentDescriptions { get; init; } = [];

    /// <summary>Per-item detail lines (each machine; each unit of a multi-unit condo group, printed with a "- " marker).</summary>
    public List<SummaryItemRow> DetailItems { get; init; } = [];

    /// <summary>Land-building: the remark of each land property in the group that has one, in group order. Printed after the คงเหลือ line.</summary>
    public List<SummaryRemark> LandRemarks { get; init; } = [];

    /// <summary>Total land area in square-wa (rai×400 + ngan×100 + sqwa). Cost approach only.</summary>
    public decimal? TotalSquareWa { get; init; }

    /// <summary>
    /// The appraised land area as the book's section 6 cost summary prints it: "2 ไร่ 2 งาน 66 ตร.ว. (หรือ 1,066 ตารางวา)" (zero leading units dropped, see Describe), carried from
    /// <see cref="TotalSquareWa"/> by <see cref="Reporting.Application.Formatting.ThaiLandAreaFormatter"/> (400 wa = 1 rai, 100 wa = 1 ngan).
    /// Null when there is no area.
    /// </summary>
    public string? LandAreaText => TotalSquareWa is > 0m and var wa
        ? Reporting.Application.Formatting.ThaiLandAreaFormatter.Describe(wa, "ตร.ว.")
        : null;

    // ── Market/combined land columns ──────────────────────────────────────────────
    // Separate from TotalSquareWa/LandUnitPrice above, which the cost branch owns.

    /// <summary>True when the market/combined row should render พื้นที่ + ราคาต่อหน่วย + their
    /// product — a Market method the appraiser tagged Role = Land, priced at a per-area rate
    /// (PerSqWa/PerSqm) with IncludeLandArea on.</summary>
    public bool ShowLandUnitColumns { get; init; }

    /// <summary>Land area in square-wa for the market/combined row.</summary>
    public decimal? MarketLandArea { get; init; }

    /// <summary>Land rate per square-wa / square-metre for the market/combined row
    /// (PricingFinalValues.FinalValueOverride, else PricingAnalysisMethods.ValuePerUnit).</summary>
    public decimal? MarketLandUnitPrice { get; init; }

    /// <summary>ราคาประเมิน of the market/combined row when <see cref="ShowLandUnitColumns"/> holds:
    /// <see cref="MarketLandArea"/> × <see cref="MarketLandUnitPrice"/>, whole baht. Null otherwise,
    /// and the cell falls back to <see cref="AppraisalValue"/>.</summary>
    public decimal? MarketLandValue { get; init; }

    /// <summary>Land price per square-wa (PricingFinalValues.FinalValueOverride). Cost approach only.</summary>
    public decimal? LandUnitPrice { get; init; }

    /// <summary>Land appraised value for the land ROW: <see cref="TotalSquareWa"/> ×
    /// <see cref="LandUnitPrice"/>, so the row reconciles with the two cells printed beside it.
    /// Falls back to PricingFinalValues.LandValue when there is no unit price to multiply by.
    /// The appraiser's own adjusted figure is <see cref="LandSubtotal"/>. Cost approach only.</summary>
    public decimal? LandValue { get; init; }

    /// <summary>Building line items — one per BuildingAppraisalDetail, valued by its IsBuilding=1
    /// depreciation rows. Cost approach only. A property whose Building Detail holds ONLY
    /// non-building rows is excluded: it prints under <see cref="DevelopmentItems"/> instead.</summary>
    public IReadOnlyList<SummaryItemRow> Buildings { get; init; } = [];

    /// <summary>Development/improvement items (ส่วนพัฒนา; IsBuilding=0). Cost approach only.</summary>
    public IReadOnlyList<SummaryItemRow> DevelopmentItems { get; init; } = [];

    // ── Completed / under-construction partition ──────────────────────────────────
    // These four lists PARTITION Buildings and DevelopmentItems above — they hold the same
    // rows, split by whether the owning AppraisalProperty carries a ConstructionInspection
    // below 100%. The form renders them as two separate blocks (each with its own ☑ label and
    // subtotal) so a finished building is not dragged under the เมื่อแล้วเสร็จ 100% /
    // ตามสภาพปัจจุบัน column pair and printed twice.
    //
    // The template reads the flat lists above when AppraisalSummaryModel.HasUnderConstruction
    // is false and this partition when it is true, so an appraisal with nothing under
    // construction renders exactly as it did before the partition existed.

    /// <summary>Building lines whose property is complete — no inspection, or one at 100%.</summary>
    public IReadOnlyList<SummaryItemRow> BuildingsCompleted { get; init; } = [];

    /// <summary>ส่วนพัฒนา lines whose property is complete.</summary>
    public IReadOnlyList<SummaryItemRow> DevelopmentItemsCompleted { get; init; } = [];

    /// <summary>Building lines whose property has an inspection below 100%.</summary>
    public IReadOnlyList<SummaryItemRow> BuildingsUnderConstruction { get; init; } = [];

    /// <summary>ส่วนพัฒนา lines whose property has an inspection below 100%. A ส่วนพัฒนา line
    /// follows its own property, so the same group can print ส่วนพัฒนา in both blocks.</summary>
    public IReadOnlyList<SummaryItemRow> DevelopmentItemsUnderConstruction { get; init; } = [];

    // ── Per-property-type subtotals (รวมมูลค่าที่ดิน / รวมมูลค่าสิ่งปลูกสร้าง) ──────────────
    // Rendered only on a SINGLE-group split report; multi-group keeps the group subtotal instead.

    /// <summary>True when the stored land value is not the system's own figure (area x rate, rounded to the nearest 1,000):
    /// the appraiser typed it over ("แก้เอง"). The book then words the land line "(ผู้ประเมินกำหนด)" instead of "(ปัดเศษ)".</summary>
    public bool LandValueOverridden { get; init; }

    /// <summary>รวมมูลค่าที่ดิน — the land block's subtotal (PricingFinalValues.LandValue).</summary>
    public decimal? LandSubtotal { get; init; }

    /// <summary>รวมมูลค่าสิ่งปลูกสร้าง — building lines PLUS ส่วนพัฒนา lines, matching the
    /// reference form where the two are totalled together. Spans BOTH blocks of the
    /// completed / under-construction partition; it is what the appraisal-level
    /// current-condition figures are derived from, so it must stay whole-group.</summary>
    public decimal? BuildingSubtotal { get; init; }

    /// <summary>The building value the appraiser typed on the Building Cost method (ด้วยตนเอง) — the figure the approach value
    /// actually contains. Null unless that method is manual; <see cref="BuildingSubtotal"/> then stays the calculated rows' total
    /// when the building is under construction.</summary>
    public decimal? BuildingManualValue { get; init; }

    /// <summary>The note on that manual value (PricingAnalysisMethods.Remark); null when empty.</summary>
    public string? BuildingManualRemark { get; init; }

    /// <summary>The system's building total: the Σ of the buildings' rows (each building's keyed cost value, or its depreciation
    /// rows rounded to the thousand) — what the Building Cost screen shows as "Total Building Cost Value". Null when 0.</summary>
    public decimal? BuildingSubtotalComputed { get; init; }

    /// <summary>The building value the appraiser set when it is NOT the computed total (typed on the Building Cost method).
    /// Null when the value used is the computed total.</summary>
    public decimal? BuildingOverrideValue { get; init; }

    /// <summary>รวมมูลค่าสิ่งปลูกสร้าง at the current construction progress. Same as
    /// <see cref="BuildingSubtotal"/> when nothing in the group is under construction.</summary>
    public decimal? BuildingSubtotalCurrent { get; init; }

    /// <summary>รวมมูลค่าสิ่งปลูกสร้าง for the completed block alone. Carries one figure, not a
    /// pair: a completed line's current value IS its 100% value.</summary>
    public decimal? BuildingSubtotalCompleted { get; init; }

    /// <summary>รวมมูลค่าสิ่งปลูกสร้าง (อยู่ระหว่างก่อสร้าง) at 100% completion.</summary>
    public decimal? BuildingSubtotalUnderConstruction { get; init; }

    /// <summary>รวมมูลค่าสิ่งปลูกสร้าง (อยู่ระหว่างก่อสร้าง) at the current progress.</summary>
    public decimal? BuildingSubtotalUnderConstructionCurrent { get; init; }

    /// <summary>Group total value (รวมมูลค่าทรัพย์สินกลุ่ม). Also the combined value for market groups.</summary>
    public decimal? GroupTotal { get; init; }

    /// <summary>Group total at the current construction progress. A split group under construction:
    /// land + the current-condition building subtotal (the stored valuation less the unbuilt portion
    /// when it has no land figure). Any other group: <see cref="GroupTotal"/>.</summary>
    public decimal? GroupTotalCurrent { get; init; }
}

/// <summary>One line item in a cost-approach group breakdown (a building or development item).</summary>
public sealed class SummaryItemRow
{
    /// <summary>Display description, e.g. "อาคารโรงงานชั้นเดียว พื้นที่ใช้สอย 1,800 ตารางเมตร อายุ 9 ปี".</summary>
    public string? Description { get; init; }

    /// <summary>Appraised value (PriceAfterDepreciation) — the value at 100% completion.</summary>
    public decimal? Value { get; init; }

    /// <summary>
    /// Value at the current construction progress = <see cref="Value"/> × the owning property's
    /// inspection percent. Equals <see cref="Value"/> when the property has no inspection (complete),
    /// and null when the work has not started (renders as "-"). Only read when the report shows the
    /// เมื่อแล้วเสร็จ 100% / ตามสภาพปัจจุบัน split.
    /// </summary>
    public decimal? CurrentValue { get; set; }

    /// <summary>The owning property's หมายเหตุ. Set on the property's own line only — its building line, or the single line of a development-only property — never on a normal building's ส่วนพัฒนา rows, and only when that line itself has text.</summary>
    public SummaryRemark? Remark { get; init; }
}

/// <summary>
/// A property's own หมายเหตุ as the summaries print it: the appraiser's bare text, no label. The text keeps the
/// leading spaces of its first non-blank line (the cell is pre-wrap), drops any blank lines before it, and drops
/// the trailing whitespace.
/// </summary>
public sealed record SummaryRemark(string Text)
{
    /// <summary>Null when the remark is blank or only dashes.</summary>
    public static SummaryRemark? From(string? raw) =>
        PlaceholderText.Stated(raw) is null
            ? null
            : new SummaryRemark(WithoutLeadingBlankLines(raw!).TrimEnd());

    // Whole whitespace-only lines at the start; the first typed line keeps its own indentation.
    private static string WithoutLeadingBlankLines(string text)
    {
        var lineStart = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is '\r' or '\n')
                lineStart = i + 1;
            else if (!char.IsWhiteSpace(text[i]))
                break;
        }
        return text[lineStart..];
    }
}

/// <summary>One committee approver row (fields 45–50).</summary>
public sealed class ApproverRow
{
    public string? Name { get; init; }
    public string? Position { get; init; }
    public string? Comment { get; init; }

    /// <summary>This member's own vote — true=Approve, false=Reject, null=other/abstain.
    /// Drives the per-row อนุมัติ/ไม่อนุมัติ checkbox in the committee table.</summary>
    public bool? Approved { get; init; }
}

/// <summary>One row in the Block "Summary Table of Assessed Price – Building" (§2.1.5 fields 39–49).</summary>
public sealed class BlockBuildingUnitRow
{
    public int Sequence { get; init; }
    public string? PlotNumber { get; init; }
    public string? HouseNumber { get; init; }
    public string? ModelType { get; init; }
    public decimal? LandArea { get; init; }
    public decimal? UsableArea { get; init; }
    public decimal? SellingPrice { get; init; }
    public decimal? AppraisalValue { get; init; }
    public decimal? ForcedSaleValue { get; init; }
    public decimal? CoverageAmount { get; init; }
}

/// <summary>One row in the Block "Summary Table of Assessed Price – Condo" (§2.1.5 fields 50–61).</summary>
public sealed class BlockCondoUnitRow
{
    public int Sequence { get; init; }
    public string? FloorNumber { get; init; }
    public string? TowerName { get; init; }

    /// <summary>ห้องชุดเลขที่ (field 54) — the condo registration number on the unit title.</summary>
    public string? CondoRegistrationNumber { get; init; }

    /// <summary>ห้องชุด (field 56) — the room number as marketed/labelled.</summary>
    public string? RoomNumber { get; init; }
    public string? ModelType { get; init; }
    public decimal? UsableArea { get; init; }

    /// <summary>ราคาขายโครงการ — the project's own advertised selling price for the unit.</summary>
    public decimal? SellingPrice { get; init; }
    public decimal? AppraisalValue { get; init; }
    public decimal? PricePerSqm { get; init; }
    public decimal? ForcedSaleValue { get; init; }
    public decimal? CoverageAmount { get; init; }
}
