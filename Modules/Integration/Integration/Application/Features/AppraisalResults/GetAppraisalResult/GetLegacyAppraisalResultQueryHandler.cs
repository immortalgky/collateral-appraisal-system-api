using System.Data;
using System.Globalization;
using Appraisal.Domain.Appraisals;
using Appraisal.Domain.Projects;
using Dapper;
using Microsoft.Extensions.Logging;
using Shared.CQRS;
using Shared.Data;

namespace Integration.Application.Features.AppraisalResults.GetAppraisalResult;

// Serves the legacy (AS400) flat { ResultCode, ResultValue } contract for ONE collateral, selected by
// ApplicationNo (= AppraisalNumber) + Filter1/Filter2. Any miss (not found / no matching collateral /
// error) returns ResultCode = 0 with an empty ResultValue rather than throwing.
public class GetLegacyAppraisalResultQueryHandler(
    ISqlConnectionFactory connectionFactory,
    ILogger<GetLegacyAppraisalResultQueryHandler> logger
) : IQueryHandler<GetLegacyAppraisalResultQuery, LegacyAppraisalResultEnvelope>
{
    private const int Success = 1;
    private const int NotFoundOrError = 0;

    public async Task<LegacyAppraisalResultEnvelope> Handle(
        GetLegacyAppraisalResultQuery query,
        CancellationToken cancellationToken)
    {
        try
        {
            var conn = connectionFactory.GetOpenConnection();

            var headerParams = new DynamicParameters();
            headerParams.Add("AppraisalNumber", query.ApplicationNo);
            var header = await conn.QuerySingleOrDefaultAsync<LegacyAppraisalRow>(
                new CommandDefinition(GetAppraisalResultSql.LegacyByAppraisalNumber, headerParams,
                    cancellationToken: cancellationToken));

            if (header is null) return Empty();

            if (header.IsSuspended)
            {
                logger.LogInformation(
                    "Legacy appraisal result withheld: appraisal {AppraisalNumber} is suspended",
                    query.ApplicationNo);
                return Empty();
            }

            var assignmentParams = new DynamicParameters();
            assignmentParams.Add("AppraisalId", header.Id);
            var assignment = await conn.QueryFirstOrDefaultAsync<AssignmentRow>(
                new CommandDefinition(GetAppraisalResultSql.ActiveAssignment, assignmentParams,
                    cancellationToken: cancellationToken));

            decimal? fee = null;
            if (assignment is not null)
            {
                var feeParams = new DynamicParameters();
                feeParams.Add("AssignmentId", assignment.AssignmentId);
                fee = await conn.QueryFirstOrDefaultAsync<decimal?>(
                    new CommandDefinition(GetAppraisalResultSql.Fee, feeParams, cancellationToken: cancellationToken));
            }

            var valParams = new DynamicParameters();
            valParams.Add("AppraisalId", header.Id);
            var valuation = await conn.QueryFirstOrDefaultAsync<ValuationRow>(
                new CommandDefinition(GetAppraisalResultSql.ValuationTotals, valParams,
                    cancellationToken: cancellationToken));

            // Block/project appraisal? (1:1 row in appraisal.Projects — has no AppraisalProperty rows.)
            var projParams = new DynamicParameters();
            projParams.Add("AppraisalId", header.Id);
            var project = await conn.QueryFirstOrDefaultAsync<ProjectRow>(
                new CommandDefinition(GetAppraisalResultSql.ProjectByAppraisalId, projParams,
                    cancellationToken: cancellationToken));

            LegacyAppraisalResult? result;
            if (project is not null)
            {
                // Condo block selects by Room(Filter1)+Floor(Filter2); land/building block by Plot(Filter2).
                var selector = new UnitSelector(
                    PlotNumber: query.Filter2,
                    RoomNumber: query.Filter1,
                    FloorNumber: query.Filter2);
                // v1 is being retired and never issues a ticket. It stays single-unit: its response
                // shape holds one collateral and its callers are not being changed. Taking the first
                // resolved row preserves exactly what it returned before the resolver went plural.
                var units = await AppraisalResultBuilder.ResolveBlockUnitsAsync(
                    conn, project, selector, strict: false, cancellationToken);
                if (units.Count == 0) return Empty();
                result = LegacyResultMapper.MapBlock(header, assignment, fee, valuation, project, units[0]);
            }
            else
            {
                var groupParams = new DynamicParameters();
                groupParams.Add("AppraisalId", header.Id);
                var rows = (await conn.QueryAsync<CollateralRow>(
                    new CommandDefinition(GetAppraisalResultSql.GroupsAndCollaterals, groupParams,
                        cancellationToken: cancellationToken))).ToList();

                // Condo: single-row match on Room(Filter1)+Floor(Filter2).
                var condo = LegacyResultMapper.SelectCondo(rows, query.Filter1, query.Filter2);
                if (condo is not null)
                {
                    result = LegacyResultMapper.MapCondo(header, assignment, fee, valuation, condo);
                }
                else
                {
                    // Non-condo: House(Filter1) is on the building row, Title(Filter2) on the land row —
                    // possibly two rows in the same group — so match at group level and combine.
                    var group = LegacyResultMapper.SelectNonCondoGroup(rows, query.Filter1, query.Filter2);
                    if (group is null) return Empty();
                    result = LegacyResultMapper.MapNonCondoCombined(
                        header, assignment, fee, valuation, group.Value.Land, group.Value.Building, group.Value.GroupLandValue);
                }
            }

            return new LegacyAppraisalResultEnvelope(Success, result);
        }
        catch (Exception ex)
        {
            // Legacy contract: never surface a 500 — any failure is an empty ResultCode = 0 result.
            // Log it though: without this, a broken query is indistinguishable from a genuine miss,
            // which is exactly how a dropped column went unnoticed through a release.
            logger.LogError(ex,
                "Legacy appraisal result lookup failed for ApplicationNo {ApplicationNo} " +
                "(Filter1 {Filter1}, Filter2 {Filter2}); returning ResultCode 0",
                query.ApplicationNo, query.Filter1, query.Filter2);
            return Empty();
        }
    }

    private static LegacyAppraisalResultEnvelope Empty() =>
        new(NotFoundOrError, new LegacyAppraisalResult());
}

internal static class LegacyResultMapper
{
    private static readonly string[] CondoCodes = ["U", "LSU"];
    private static readonly string[] LandCodes = ["L", "LB", "LSL", "LS"];
    private static readonly string[] BuildingCodes = ["B", "LB", "LSB", "LS"];

    // Condo: single collateral row matched by Room(Filter1) + Floor(Filter2).
    public static CollateralRow? SelectCondo(IEnumerable<CollateralRow> rows, string? filter1, string? filter2)
    {
        foreach (var r in rows)
        {
            if (IsCondo(r.PropertyType) && Eq(r.RoomNo, filter1) && Eq(r.FloorNo, filter2))
                return r;
        }

        return null;
    }

    // Non-condo: House(Filter1) lives on the building row, Title(Filter2) on the land row. A collateral
    // may be one combined LB row OR a separate L + B pair sharing a PropertyGroup, so match at group
    // level and return the land-bearing and building-bearing rows (either may be null for pure L / B).
    public static (CollateralRow? Land, CollateralRow? Building, decimal? GroupLandValue)? SelectNonCondoGroup(
        IEnumerable<CollateralRow> rows, string? filter1, string? filter2)
    {
        var wantHouse = !string.IsNullOrWhiteSpace(filter1);
        var wantTitle = !string.IsNullOrWhiteSpace(filter2);

        foreach (var group in rows.Where(r => !IsCondo(r.PropertyType)).GroupBy(r => r.GroupId))
        {
            var landRow = group.FirstOrDefault(r => HasLand(r.PropertyType) && (!wantTitle || Eq(r.TitleNo, filter2)));
            var buildingRow = group.FirstOrDefault(r => HasBuilding(r.PropertyType) && (!wantHouse || Eq(r.HouseNo, filter1)));

            var titleOk = !wantTitle || landRow is not null;
            var houseOk = !wantHouse || buildingRow is not null;
            var anyMatched = (wantTitle && landRow is not null) || (wantHouse && buildingRow is not null);

            if (titleOk && houseOk && anyMatched)
                return (landRow, buildingRow, group.First().GroupLandValue);
        }

        return null;
    }

    public static LegacyAppraisalResult MapCondo(
        LegacyAppraisalRow header, AssignmentRow? assignment, decimal? fee, ValuationRow? valuation, CollateralRow row)
    {
        // Completed → use ValuationAnalyses (same as every other appraisal). Before completion (e.g. PMA)
        // there is no real valuation yet, so use the keyed-in property prices.
        var completed = IsCompleted(header.Status);
        var appraisalValue = completed ? (valuation?.AppraisedValue ?? 0m) : (row.PropSellingPrice ?? 0m);
        // Internal/External valuer fields are only meaningful once completed; leave them empty before that.
        var valuer = completed ? SplitValuer(assignment, appraisalValue, valuation?.ValuationDate) : new ValuerSplit();

        return BaseResult(header, assignment, fee, valuation, valuer) with
        {
            AppraisalValue = appraisalValue,
            ForceSaleValue = completed ? (valuation?.ForcedSaleValue ?? 0m) : (row.PropForcedSalePrice ?? 0m),
            BuildingValue = completed ? (valuation?.InsuranceValue ?? 0m) : (row.PropBuildingInsurancePrice ?? 0m),
            MarketValue = completed ? (header.MarketValue ?? 0m) : (row.PropSellingPrice ?? header.MarketValue ?? 0m),
            MethodOfAppraisal = MapMethod(row.AppraisalMethod),
            AppraisalValueWaOrM = row.GroupValuePerUnit ?? 0m,  // selected method's per-Wa/Sqm rate (usually cost only)
            // Title address from the condo detail (falls back to the land detail on the same property).
            Province = Str(row.CadProvinceName ?? row.ProvinceName),
            District = Str(row.CadDistrictName ?? row.DistrictName),
            SubDistrict = Str(row.CadSubDistrictName ?? row.SubDistrictName),
            LandOffice = Str(row.LandOfficeName ?? row.CadLandOfficeName),
            LandValue = row.GroupLandValue ?? 0m,
            LandNo = Str(row.LandNo),
            TitleNo = Str(row.CondoBuiltOnTitleNo),   // condo title = the land title it is built on
            Rawang = Str(row.Rawang),
            SurveyNo = Str(row.SurveyNo),
            BookNo = Str(row.BookNo),
            PageNo = Str(row.PageNo),
            Rai = row.Rai ?? 0m,
            Ngan = row.Ngan ?? 0m,
            Wah = row.Wa ?? 0m,
            RoomNo = Str(row.RoomNo),
            FloorNo = Str(row.FloorNo),                 // the unit's own floor
            FloorNumber = FloorNumberStr(row.CondoTotalFloor, Str(row.FloorNo)),  // total floors (default from FloorNo)
            BuildingNo = Str(row.BuildingNo),
            BuildingAge = row.CondoBuildingAge ?? row.BuildingAge ?? 0,
            AreaUtilize = row.AreaUtilize ?? 0m,
            BuildingDetails = Str(row.CondoName),
            BuildingRegisterNo = Str(row.CondoRegistrationNumber),
            Decorate = AppraisalResultBuilder.ParseDecorate(row.CondoDecorationType),
        };
    }

    // Combines a group's land-bearing row (title/land/area) and building-bearing row (house/building/
    // decorate). A combined LB row is passed as both `land` and `building`.
    public static LegacyAppraisalResult MapNonCondoCombined(
        LegacyAppraisalRow header, AssignmentRow? assignment, decimal? fee, ValuationRow? valuation,
        CollateralRow? land, CollateralRow? building, decimal? groupLandValue)
    {
        // Completed → use ValuationAnalyses (same as others). Before completion (e.g. PMA), no real
        // valuation yet → use the keyed-in property prices (land row first, then building).
        var propSelling = land?.PropSellingPrice ?? building?.PropSellingPrice;
        var propForced = land?.PropForcedSalePrice ?? building?.PropForcedSalePrice;
        var propInsurance = land?.PropBuildingInsurancePrice ?? building?.PropBuildingInsurancePrice;
        var completed = IsCompleted(header.Status);
        var appraisalValue = completed ? (valuation?.AppraisedValue ?? 0m) : (propSelling ?? 0m);
        // Internal/External valuer fields are only meaningful once completed; leave them empty before that.
        var valuer = completed ? SplitValuer(assignment, appraisalValue, valuation?.ValuationDate) : new ValuerSplit();

        return BaseResult(header, assignment, fee, valuation, valuer) with
        {
            AppraisalValue = appraisalValue,
            ForceSaleValue = completed ? (valuation?.ForcedSaleValue ?? 0m) : (propForced ?? 0m),
            BuildingValue = completed ? (valuation?.InsuranceValue ?? 0m) : (propInsurance ?? 0m),
            MarketValue = completed ? (header.MarketValue ?? 0m) : (propSelling ?? header.MarketValue ?? 0m),
            MethodOfAppraisal = MapMethod(land?.AppraisalMethod ?? building?.AppraisalMethod),
            AppraisalValueWaOrM = (land?.GroupValuePerUnit ?? building?.GroupValuePerUnit) ?? 0m,
            // Title address from the land detail (the building detail carries no address).
            Province = Str(land?.ProvinceName ?? building?.ProvinceName),
            District = Str(land?.DistrictName ?? building?.DistrictName),
            SubDistrict = Str(land?.SubDistrictName ?? building?.SubDistrictName),
            LandOffice = Str(land?.LandOfficeName ?? building?.LandOfficeName),
            LandValue = groupLandValue ?? 0m,
            // Land row
            LandNo = Str(land?.LandNo),
            TitleNo = Str(land?.TitleNo),
            Rawang = Str(land?.Rawang),
            SurveyNo = Str(land?.SurveyNo),
            BookNo = Str(land?.BookNo),
            PageNo = Str(land?.PageNo),
            Rai = land?.Rai ?? 0m,
            Ngan = land?.Ngan ?? 0m,
            Wah = land?.Wa ?? 0m,
            // Building row
            HouseNo = Str(building?.HouseNo),
            BuildingNo = Str(building?.BuildingNo),
            BuildingAge = building?.BuildingAge ?? 0,
            FloorNumber = FloorNumberStr(building?.TotalFloor, ""),   // non-condo has no unit floor → default 1
            AreaUtilize = building?.TotalBuildingArea ?? 0m,
            Decorate = AppraisalResultBuilder.ParseDecorate(building?.BuildingDecorationType),
            BuildingDetails = Str(FirstNonEmpty(land?.Village, building?.CondoName)),
        };
    }

    public static LegacyAppraisalResult MapBlock(
        LegacyAppraisalRow header, AssignmentRow? assignment, decimal? fee, ValuationRow? valuation,
        ProjectRow project, BlockUnitRow unit)
    {
        var isCondo = ProjectType.IsCondoCode(project.ProjectType);
        var (rai, ngan, wa) = SqWaToRaiNganWa(unit.LandArea);
        var completed = IsCompleted(header.Status);
        var appraisalValue = unit.TotalAppraisalValueRounded ?? valuation?.AppraisedValue ?? 0m;
        // Internal/External valuer fields are only meaningful once completed; leave them empty before that.
        var valuer = completed ? SplitValuer(assignment, appraisalValue, valuation?.ValuationDate) : new ValuerSplit();

        return BaseResult(header, assignment, fee, valuation, valuer) with
        {
            AppraisalValue = appraisalValue,
            ForceSaleValue = unit.ForceSellingPrice ?? valuation?.ForcedSaleValue ?? 0m,
            // Block insurance = the unit's coverage amount (falls back to appraisal-level fire insurance).
            BuildingValue = unit.CoverageAmount ?? valuation?.InsuranceValue ?? 0m,
            // Block market value = the unit's own selling price (falls back to the request-level total).
            MarketValue = unit.SellingPrice ?? header.MarketValue ?? 0m,
            // Block method = the selected approach of the unit's model (defaults to Market when none).
            MethodOfAppraisal = MapMethod(unit.ModelApproachType),
            // Project-level descriptors.
            BuildingDetails = Str(project.ProjectName),
            Developer = Str(project.Developer),
            TitleNo = Str(project.BuiltOnTitleDeedNumber),
            LandOffice = Str(project.LandOfficeName),
            // Title address from the project (block has no per-property detail address).
            Province = Str(project.ProvinceName),
            District = Str(project.DistrictName),
            SubDistrict = Str(project.SubDistrictName),
            // Per-unit identity.
            LandNo = isCondo ? "" : Str(unit.PlotNumber),
            HouseNo = isCondo ? "" : Str(unit.HouseNumber),
            RoomNo = isCondo ? Str(unit.UnitRoomNo ?? unit.RoomNumber) : "",
            FloorNo = isCondo ? IntStr(unit.Floor) : "",                       // the unit's own floor
            FloorNumber = FloorNumberStr(unit.TowerFloors ?? unit.NumberOfFloors, isCondo ? IntStr(unit.Floor) : ""),   // total floors from tower (default from FloorNo)
            BuildingAge = unit.TowerBuildingAge ?? 0,
            BuildingNo = isCondo ? Str(unit.TowerName) : "",
            BuildingRegisterNo = isCondo ? Str(unit.CondoRegistrationNumber) : "",
            Decorate = AppraisalResultBuilder.ParseDecorate(unit.DecorationType),
            AreaUtilize = unit.UsableArea ?? 0m,
            Rai = rai,
            Ngan = ngan,
            Wah = wa,
        };
    }

    // Thai land area split, shared with v2 (AppraisalResultBuilder.SplitSqWa). The legacy contract
    // has no nulls, so an absent area reports 0/0/0 here rather than the nulls v2 returns.
    private static (decimal Rai, decimal Ngan, decimal Wa) SqWaToRaiNganWa(decimal? totalSqWa)
    {
        var (rai, ngan, wa) = AppraisalResultBuilder.SplitSqWa(totalSqWa);
        return (rai ?? 0m, ngan ?? 0m, wa ?? 0m);
    }

    // Appraisal-level fields shared by both paths (identity, fee, dates, address, valuer, type).
    private static LegacyAppraisalResult BaseResult(
        LegacyAppraisalRow header, AssignmentRow? assignment, decimal? fee, ValuationRow? valuation, ValuerSplit valuer)
    {
        // AppraisalDate = the valuation date: ValuationAnalyses.ValuationDate, falling back to the
        // appointment (same value as Internal/ExternalValuationDate below). It previously led with
        // the appointment date, which is blank for an off-system external engagement — that case
        // has no Appointment row and only the hand-keyed book date is correct.
        //
        // header.CompletedAt is the last resort, not decoration: a legacy/migrated appraisal can
        // have neither of the first two, and AS400 would then receive a blank appraisal date for a
        // completed appraisal. This feed only ever serves completed work, so it resolves.
        var appraisalDate = IsoDate(
            valuation?.ValuationDate ?? assignment?.AppointmentDateTime ?? header.CompletedAt);

        return new LegacyAppraisalResult
        {
            AppraisalReportNo = Str(header.AppraisalNumber),
            AppraisalFee = fee ?? 0m,
            SequenceOfApprove = Str(header.SequenceOfApprove),
            AppraisalType = AppraisalResultBuilder.MapAppraisalType(header.AppraisalType),
            // MethodOfAppraisal + AppraisalValueWaOrM are set per selected collateral by the callers.
            MarketValue = header.MarketValue ?? 0m,
            BuildingValue = valuation?.InsuranceValue ?? 0m, // legacy BuildingValue = fire-insurance value
            // Province/District/SubDistrict = the TITLE address, set per collateral by each caller below
            // (land/condo detail, or the project for a block) — never the request-level DOPA address.
            AppraisalDate = appraisalDate,
            InternalValuerCode = valuer.InternalCode,
            InternalValuerName = valuer.InternalName,
            InternalValuation = valuer.InternalValue,
            InternalValuationDate = valuer.InternalDate,
            ExternalValuerCode = valuer.ExternalCode,
            ExternalValuerName = valuer.ExternalName,
            ExternalValuation = valuer.ExternalValue,
            ExternalValuationDate = valuer.ExternalDate,
        };
    }

    // The internal/external valuation amount mirrors the result's AppraisalValue (per-unit for block),
    // so the caller passes the resolved appraisal value rather than reading ValuationAnalyses directly.
    private static ValuerSplit SplitValuer(AssignmentRow? assignment, decimal appraisalValue, DateTime? valuationDate)
    {
        if (assignment is null) return new ValuerSplit();

        var value = appraisalValue;
        var date = IsoDate(valuationDate);

        if (string.Equals(assignment.AssignmentType, AssignmentType.External.Code, StringComparison.OrdinalIgnoreCase))
        {
            return new ValuerSplit
            {
                ExternalCode = Str(assignment.CompanyCode),
                ExternalName = Str(assignment.CompanyName),
                ExternalValue = value,
                ExternalDate = date,
            };
        }

        if (string.Equals(assignment.AssignmentType, AssignmentType.Internal.Code, StringComparison.OrdinalIgnoreCase))
        {
            var fullName = $"{assignment.UserFirstName} {assignment.UserLastName}".Trim();
            return new ValuerSplit
            {
                InternalCode = Str(assignment.EmployeeId),
                InternalName = fullName,
                InternalValue = value,
                InternalDate = date,
            };
        }

        return new ValuerSplit();
    }

    // Legacy MethodOfAppraisal ← our pricing ApproachType: 1 = Cost, 2 = Income, 3 = Market.
    // The Market fallback for an absent approach lives in NormalizeApproach, shared with v2.
    private static int MapMethod(string? approachType) =>
        AppraisalResultBuilder.NormalizeApproach(approachType) switch
        {
            "Cost" => 1,
            "Income" => 2,
            _ => 3,
        };

    private static bool IsCondo(string? propertyType) =>
        propertyType is not null && CondoCodes.Contains(propertyType, StringComparer.OrdinalIgnoreCase);

    private static bool HasLand(string? propertyType) =>
        propertyType is not null && LandCodes.Contains(propertyType, StringComparer.OrdinalIgnoreCase);

    private static bool HasBuilding(string? propertyType) =>
        propertyType is not null && BuildingCodes.Contains(propertyType, StringComparer.OrdinalIgnoreCase);

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static bool Eq(string? a, string? b) =>
        string.Equals((a ?? string.Empty).Trim(), (b ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool IsCompleted(string? status) =>
        string.Equals(status, "Completed", StringComparison.OrdinalIgnoreCase);

    private static string Str(string? value) => value ?? string.Empty;

    private static string IntStr(int? value) =>
        value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    // Formats a numeric count as a string, dropping the decimal part when it is a whole number.
    private static string NumStr(decimal? value) =>
        value is null
            ? string.Empty
            : (value.Value == Math.Truncate(value.Value)
                ? ((long)value.Value).ToString(CultureInfo.InvariantCulture)
                : value.Value.ToString(CultureInfo.InvariantCulture));

    // Total floors as a string. Uses the real value when present; otherwise derives from the unit's own
    // floor (FloorNo): empty → "1"; contains a non-digit char (e.g. "25A") → floor + 1; else → the floor.
    private static string FloorNumberStr(decimal? totalFloors, string floorNo)
    {
        if (totalFloors is > 0m) return NumStr(totalFloors);

        floorNo = floorNo?.Trim() ?? string.Empty;
        if (floorNo.Length == 0) return "1";

        var leadingDigits = new string(floorNo.TakeWhile(char.IsDigit).ToArray());
        if (!int.TryParse(leadingDigits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var floor))
            return "1";

        var hasNonDigit = floorNo.Any(c => !char.IsDigit(c));
        return (hasNonDigit ? floor + 1 : floor).ToString(CultureInfo.InvariantCulture);
    }

    private static string IsoDate(DateTime? value) =>
        value?.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty;

    private sealed record ValuerSplit
    {
        public string InternalCode { get; init; } = "";
        public string InternalName { get; init; } = "";
        public decimal InternalValue { get; init; }
        public string InternalDate { get; init; } = "";
        public string ExternalCode { get; init; } = "";
        public string ExternalName { get; init; } = "";
        public decimal ExternalValue { get; init; }
        public string ExternalDate { get; init; } = "";
    }
}
