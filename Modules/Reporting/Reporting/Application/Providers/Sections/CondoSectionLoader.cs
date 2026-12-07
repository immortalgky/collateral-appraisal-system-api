using System.Data;
using System.Text.Json;
using Reporting.Application.Models.Sections;

namespace Reporting.Application.Providers.Sections;

/// <summary>
/// Loads the <see cref="CondoSection"/> for FSD §2.1.2.3 "รายละเอียดห้องชุด".
///
/// Read-only Dapper queries only; no EF Core tracking.
/// Returns <see langword="null"/> when the appraisal has no condo properties.
///
/// Queries:
///   QCond1  appraisal.CondoAppraisalDetails + AppraisalProperties
///           — first-property header fields + code columns
///   QCond2  appraisal.CondoAppraisalAreaDetails per CondoAppraisalDetail
///           — pivoted into InteriorArea / BalconyArea / AirConArea / OtherArea
///   QParam  parameter.Parameters (group 'TH', relevant material/type groups)
///           — code→Thai translation for display strings
/// </summary>
internal static class CondoSectionLoader
{
    // ── Area-description keyword matching ─────────────────────────────────────────

    internal enum AreaKind { Interior, Balcony, AirCon, Other }

    /// <summary>
    /// The one bucket a row's free-text description belongs to, checked in this order: balcony, aircon, interior
    /// (ภายใน, Interior, ห้องชุด), otherwise other. A row is counted once, so "ระเบียงห้องชุด" is a balcony only.
    /// </summary>
    internal static AreaKind Classify(string? d)
    {
        if (d is null) return AreaKind.Other;
        if (Has(d, "ระเบียง", "Balcony")) return AreaKind.Balcony;
        if (Has(d, "แอร์", "AirCond")) return AreaKind.AirCon;
        if (Has(d, "ภายใน", "Interior", "ห้องชุด")) return AreaKind.Interior;
        return AreaKind.Other;
    }

    private static bool Has(string d, params string[] keywords) =>
        keywords.Any(k => d.Contains(k, StringComparison.OrdinalIgnoreCase));

    /// <summary>Σ area per bucket; every row lands in exactly one, so the four sums add up to the sum of the rows.</summary>
    internal static (decimal Interior, decimal Balcony, decimal AirCon, decimal Other) SumByKind(IEnumerable<(string? Description, decimal? Size)> rows)
    {
        decimal interior = 0m, balcony = 0m, airCon = 0m, other = 0m;
        foreach (var (description, size) in rows)
        {
            var a = size ?? 0m;
            switch (Classify(description))
            {
                case AreaKind.Interior: interior += a; break;
                case AreaKind.Balcony: balcony += a; break;
                case AreaKind.AirCon: airCon += a; break;
                default: other += a; break;
            }
        }
        return (interior, balcony, airCon, other);
    }

    /// <summary>
    /// The market row of the valuation table: (rate, amount). The rate (ตร.ม. ละ) prints when exactly one group is priced, its selected
    /// method is PerSqm and a rate is stored; the amount is then round(rate x area, 2), the real per-sqm line (the total row below keeps
    /// the rounded group value). Otherwise (lump sum / PerUnit, PerSqWa, an unknown unit type, several groups, no stored rate or area)
    /// there is no rate and the amount is the groups' stored value (Σ GroupValue). Nothing is ever derived as value ÷ area.
    /// </summary>
    internal static (decimal? Rate, decimal? Amount) MarketRow(
        IReadOnlyList<(decimal? GroupValue, string? UnitType, decimal? ValuePerUnit)> pricedGroups, decimal marketArea)
    {
        var stored = pricedGroups.Sum(g => g.GroupValue ?? 0m);
        decimal? storedAmount = stored > 0 ? stored : null;
        if (pricedGroups.Count != 1 || marketArea <= 0)
            return (null, storedAmount);

        var (_, unitType, rate) = pricedGroups[0];
        return rate.HasValue && string.Equals(unitType, "PerSqm", StringComparison.OrdinalIgnoreCase)
            ? (rate, Math.Round(rate.Value * marketArea, 2, MidpointRounding.AwayFromZero))
            : (null, storedAmount);
    }

    // ── Public entry point ────────────────────────────────────────────────────────

    /// <summary>
    /// Loads the condo section for <paramref name="appraisalId"/>.
    /// Returns <see langword="null"/> when the appraisal has no condo properties.
    /// </summary>
    public static async Task<CondoSection?> LoadAsync(
        IDbConnection connection,
        Guid appraisalId,
        CancellationToken ct = default)
    {
        var appraisalParams = new DynamicParameters();
        appraisalParams.Add("AppraisalId", appraisalId);

        // ── Batch: 3 result sets, single round-trip ───────────────────────────────
        //
        // QParam (RS01) — parameter.Parameters for code→display translation.
        //   Groups: FloorMaterial, BuildingForm, ConstructionMaterial, RoofType,
        //           RoadSurface, PublicUtility, BathroomMaterial, Landfill,
        //           TypeOfUrbanPlanning, LandEntranceExit, LandUse.
        //   Not scoped to @AppraisalId — fetches all relevant param rows once.
        //
        // QCond1 (RS02) — all CondoAppraisalDetails rows for the appraisal.
        //   Ordered by ap.SequenceNumber.
        //   No source (the template prints a red "-"): wall, ceiling, door, window, sanitary
        //   ware, ownership ratio, common fee, road-zone width, urban-planning colour.
        //
        // QCond2 (RS03) — all CondoAppraisalAreaDetails rows for the appraisal.
        //   FK column: "CondoAppraisalDetailsId"
        //   (CondoAppraisalDetailConfiguration HasForeignKey("CondoAppraisalDetailsId"))
        //
        // All three statements compile without @AppraisalId being used by RS01 —
        // DynamicParameters ignores unused parameters.
        const string batchSql = """
            -- RS01: QParam — parameter translations
            SELECT [Group], [Code], [Description]
            FROM parameter.Parameters
            WHERE [Language] = 'TH'
              AND IsActive = 1
              AND [Group] IN (
                  'GroundFlooringMaterials',
                  'BuildingForm',
                  'ConstructionMaterials',
                  'Roof',
                  'RoadSurface',
                  'PublicUtility',
                  'BathroomFlooringMaterials',
                  'Landfill',
                  'TypeOfUrbanPlanning',
                  'UrbanPlanningColor',
                  'LandEntranceExit',
                  'LandUse',
                  'UpperFlooringMaterials',
                  'Decoration',
                  'RoomLayout',
                  'LocationView',
                  'Facilities',
                  'Environment',
                  'Pollution',
                  'Transportation',
                  'LandOffice',
                  'BuildingCondition',
                  'Obligation'
              );

            -- RS02: QCond1 — condo detail rows (all properties, ordered by sequence)
            SELECT
                cad.Id,
                ap.SequenceNumber,
                pgn.GroupNumber,
                pgn.SequenceInGroup,
                cad.RoomNumber,
                cad.FloorNumber,
                cad.NumberOfFloors,
                cad.CondoName,
                cad.BuildingNumber,
                -- Condo deed number moved to cad.TitleNumber; BuiltOnTitleNumber is the pre-rename fallback.
                COALESCE(NULLIF(LTRIM(RTRIM(cad.TitleNumber)), ''), cad.BuiltOnTitleNumber) AS BuiltOnTitleNumber,
                cad.CondoRegistrationNumber,
                cad.UsableArea,
                cad.OwnerName,
                cad.ObligationDetails,
                cad.LocationType,
                cad.LocationRemark,
                cad.Street                   AS Road,
                cad.Soi,
                cad.DistanceFromMainRoad,
                cad.CarriagewayWidth,
                cad.RoadSurfaceType,
                cad.RoadSurfaceTypeOther,
                cad.PublicUtilityType,
                cad.PublicUtilityTypeOther,
                COALESCE(tsub.NameTh,  cad.SubDistrict) AS SubDistrict,
                COALESCE(tdist.NameTh, cad.District)    AS District,
                COALESCE(tprov.NameTh, cad.Province)    AS Province,
                cad.GroundFloorMaterialType,
                cad.GroundFloorMaterialTypeOther,
                cad.BathroomFloorMaterialType,
                cad.BathroomFloorMaterialTypeOther,
                cad.BuildingFormType,
                cad.ConstructionMaterialType,
                cad.RoofType,
                cad.RoofTypeOther,
                cad.BuildingAge,
                cad.IsInExpropriationLine,
                cad.ExpropriationLineRemark,
                cad.RoyalDecree,
                cad.OtherLegalLimitations,
                cad.ForestBoundaryRemark,
                cad.LandOffice,
                cad.DocumentValidationResultType,
                cad.IsOwnerVerified,
                cad.BuildingConditionType,
                cad.BuildingConditionTypeOther,
                cad.ObligationType,
                cad.MortgageDetails,
                cad.IsRentedOut,
                cad.RightOfWayWidth,
                cad.NumberOfLanes,
                cad.Latitude,
                cad.Longitude,
                cad.Remark,
                cad.LandFillType,
                cad.LandFillTypeOther,
                cad.UrbanPlanningType,
                cad.UrbanPlanningColor,
                cad.UrbanPlanningColorOther,
                cad.LandEntranceExitType,
                cad.LandEntranceExitTypeOther,
                cad.LandUseType,
                cad.LandUseTypeOther,
                cad.UpperFloorMaterialType,
                cad.UpperFloorMaterialTypeOther,
                cad.DecorationType,
                cad.DecorationTypeOther,
                cad.RoomLayoutType,
                cad.RoomLayoutTypeOther,
                cad.LocationViewType,
                cad.LocationViewTypeOther,
                cad.FacilityType,
                cad.FacilityTypeOther,
                cad.EnvironmentType,
                cad.EnvironmentTypeOther,
                cad.IsForestBoundary,
                cad.HasFloodProblem,
                cad.FloodProblemRemark,
                cad.HasPollutionProblem,
                cad.PollutionType,
                cad.PollutionTypeOther,
                cad.PollutionProblemRemark,
                cad.HasOtherEnvironmentProblem,
                cad.OtherEnvironmentProblemRemark,
                cad.RoadPassInFrontOfLand,
                cad.TransportationAccessType,
                cad.TransportationAccessTypeOther,
                cad.GovernmentPricePerSqm,
                cad.GovernmentPrice
            FROM appraisal.CondoAppraisalDetails cad
            JOIN appraisal.AppraisalProperties ap ON ap.Id = cad.AppraisalPropertyId
            -- the group the unit sits in (OUTER APPLY, so a unit listed twice can never repeat its row)
            OUTER APPLY (SELECT TOP 1 pg.GroupNumber, pgi.SequenceInGroup
                         FROM appraisal.PropertyGroupItems pgi
                         JOIN appraisal.PropertyGroups pg ON pg.Id = pgi.PropertyGroupId
                         WHERE pgi.AppraisalPropertyId = ap.Id
                         ORDER BY pg.GroupNumber, pgi.SequenceInGroup) pgn
            LEFT JOIN parameter.TitleProvinces    tprov ON tprov.Code = cad.Province
            LEFT JOIN parameter.TitleDistricts    tdist ON tdist.Code = cad.District
            LEFT JOIN parameter.TitleSubDistricts tsub  ON tsub.Code  = cad.SubDistrict
            WHERE ap.AppraisalId = @AppraisalId
            ORDER BY ap.SequenceNumber;

            -- RS03: QCond2 — area detail rows for all condo units
            SELECT
                cada.CondoAppraisalDetailsId,
                cada.AreaDescription,
                cada.AreaSize
            FROM appraisal.CondoAppraisalAreaDetails cada
            JOIN appraisal.CondoAppraisalDetails cad ON cad.Id = cada.CondoAppraisalDetailsId
            JOIN appraisal.AppraisalProperties ap ON ap.Id = cad.AppraisalPropertyId
            WHERE ap.AppraisalId = @AppraisalId
            -- Sequence is the order the appraiser arranged the rows in on the property screen.
            -- Rows saved before that column existed carry NULL and sort first, matching the screen.
            -- The Guid v7 Id's text form breaks ties by creation time (native uniqueidentifier sort
            -- does not). The rows below are pivoted by keyword, so this only keeps the two condo
            -- readers consistent — it does not move anything in this section's output.
            ORDER BY cad.Id, cada.Sequence, CONVERT(char(36), cada.Id);

            -- RS04: QPrice — selected pricing for the property GROUP(S) the condo belongs to.
            --   The condo appraisal price comes from its group's value, NOT the application total.
            --   Scope: only groups linked to a CondoAppraisalDetails row (via PropertyGroupItems).
            --   Mirrors the Q9 join in AppraisalSummaryCommonLoader: selected
            --   PricingAnalysis → selected Approach → selected Method → PricingFinalValue.
            --   UnitType drives the per-unit-vs-per-sqm display rule.
            SELECT DISTINCT
                pg.Id AS GroupId,
                m.UnitType,
                m.ValuePerUnit,
                m.MethodValue,
                -- IndicatedValue (the appraiser's typed-over figure) outranks FinalValue, as in Q9.
                COALESCE(pa.FinalAppraisedValue, m.IndicatedValue, m.FinalValue) AS GroupValue,
                pa.Remark AS PricingRemark
            FROM appraisal.PropertyGroups pg
            JOIN appraisal.PropertyGroupItems pgi
                ON pgi.PropertyGroupId = pg.Id
            JOIN appraisal.CondoAppraisalDetails cad
                ON cad.AppraisalPropertyId = pgi.AppraisalPropertyId
            LEFT JOIN appraisal.PricingAnalysis pa
                ON pa.AnchorId = pg.Id AND pa.SubjectType = 0
            OUTER APPLY (
                SELECT TOP 1
                    pm.UnitType, pm.ValuePerUnit, pm.MethodValue,
                    fv.FinalValue, fv.IndicatedValue
                FROM appraisal.PricingAnalysisApproaches pap
                JOIN appraisal.PricingAnalysisMethods pm
                    ON pm.ApproachId = pap.Id AND pm.IsSelected = 1
                LEFT JOIN appraisal.PricingFinalValues fv
                    ON fv.PricingMethodId = pm.Id
                WHERE pap.PricingAnalysisId = pa.Id AND pap.IsSelected = 1
            ) m
            WHERE pg.AppraisalId = @AppraisalId;
            """;

        List<ParamRow> paramRows;
        List<CondoDetailRow> detailRows;
        List<AreaDetailRow> areaRows;
        List<PricingRow> pricingRows;

        using (var multi = await connection.QueryMultipleAsync(batchSql, appraisalParams))
        {
            // RS01: QParam — parameter translations
            paramRows = (await multi.ReadAsync<ParamRow>()).ToList();

            // RS02: QCond1 — condo detail rows
            detailRows = (await multi.ReadAsync<CondoDetailRow>()).ToList();

            // RS03: QCond2 — area detail rows
            areaRows = (await multi.ReadAsync<AreaDetailRow>()).ToList();

            // RS04: QPrice — selected pricing per group
            pricingRows = (await multi.ReadAsync<PricingRow>()).ToList();
        }

        if (detailRows.Count == 0)
            return null;

        // Build lookup: group → (code → description)
        var paramMap = paramRows
            .Where(p => p.Group is not null && p.Code is not null)
            .GroupBy(p => p.Group!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g
                    .GroupBy(p => p.Code!, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(inner => inner.Key, inner => inner.First().Description,
                        StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase);

        var areaByDetailId = areaRows
            .GroupBy(r => r.CondoAppraisalDetailsId)
            .ToDictionary(g => g.Key, g => g.ToList());

        // ── Build unit rows ───────────────────────────────────────────────────────
        var units = new List<CondoUnitAreaRow>(detailRows.Count);
        int seq = 0;

        foreach (var d in detailRows)
        {
            seq++;
            areaByDetailId.TryGetValue(d.Id, out var areas);
            areas ??= [];

            var (interior, balcony, airCon, other) = SumByKind(areas.Select(a => (a.AreaDescription, a.AreaSize)));

            decimal total = interior + balcony + airCon + other;

            // Fall back to UsableArea when no area-detail rows exist
            if (areas.Count == 0 && d.UsableArea.HasValue)
                total = d.UsableArea.Value;

            units.Add(new CondoUnitAreaRow
            {
                Sequence     = seq,
                RoomNumber   = d.RoomNumber,
                FloorNumber  = d.FloorNumber,
                OwnerName       = d.OwnerName,
                IsOwnerVerified = d.IsOwnerVerified,
                ObligationMortgage = ObligationText.Mortgage(d.ObligationType, d.MortgageDetails),
                ObligationOthers   = ObligationText.Others(d.ObligationType, d.ObligationDetails, paramMap.GetValueOrDefault(ObligationText.ParameterGroup) ?? []),
                InteriorArea = areas.Count > 0 && interior > 0 ? interior : null,
                BalconyArea  = areas.Count > 0 && balcony  > 0 ? balcony  : null,
                AirConArea   = areas.Count > 0 && airCon   > 0 ? airCon   : null,
                OtherArea    = areas.Count > 0 && other    > 0 ? other    : null,
                TotalArea    = total > 0 ? total : null
            });
        }

        // ── Header fields from first condo detail ──────────────────────────────────
        var first = detailRows[0];

        // เนื้อที่ (FSD §2.1.2.3 field 15) = underlying LAND-plot area in ไร่-งาน-ตารางวา,
        // NOT the condo unit's usable m². CondoAppraisalDetails has no land-area column,
        // so render this empty until a proper source exists (do not fall back to unit area).
        string? landAreaText = null;

        // Distance display
        string? distanceText = first.DistanceFromMainRoad.HasValue
            ? $"{first.DistanceFromMainRoad:#,##0.##} เมตร"
            : null;

        // PublicUtilityType is a JSON-serialised List<string> of codes → translate each.
        string? publicUtility = DecodeJsonArrayWithTranslation(
            first.PublicUtilityType, first.PublicUtilityTypeOther, paramMap, "PublicUtility");

        // RoofType is a JSON-serialised List<string>
        string? roofType = DecodeJsonArrayWithTranslation(
            first.RoofType, first.RoofTypeOther, paramMap, "Roof");

        // Code → display translations for scalar code columns
        // วัสดุพื้น: the unit's own floor (ground, and upper when it has a different one) — kept for the legacy page; the book prints the three rows below.
        string? groundFloorMaterial = TranslateWithOther(first.GroundFloorMaterialType, first.GroundFloorMaterialTypeOther, paramMap, "GroundFlooringMaterials");
        string? upperFloorMaterial = TranslateWithOther(first.UpperFloorMaterialType, first.UpperFloorMaterialTypeOther, paramMap, "UpperFlooringMaterials");
        var floorMaterial = string.Join(" / ", new[] { groundFloorMaterial, upperFloorMaterial }
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct());
        if (floorMaterial.Length == 0) floorMaterial = null;

        string? bathroomFloorMaterial = TranslateWithOther(
            first.BathroomFloorMaterialType, first.BathroomFloorMaterialTypeOther, paramMap, "BathroomFlooringMaterials");

        string? decoration = TranslateWithOther(first.DecorationType, first.DecorationTypeOther, paramMap, "Decoration");
        string? roomLayout = TranslateWithOther(first.RoomLayoutType, first.RoomLayoutTypeOther, paramMap, "RoomLayout");
        string? locationView = DecodeJsonArrayWithTranslation(first.LocationViewType, first.LocationViewTypeOther, paramMap, "LocationView");
        string? facilities = DecodeJsonArrayWithTranslation(first.FacilityType, first.FacilityTypeOther, paramMap, "Facilities");
        string? environment = DecodeJsonArrayWithTranslation(first.EnvironmentType, first.EnvironmentTypeOther, paramMap, "Environment");

        string? buildingForm = TranslateCode(first.BuildingFormType, paramMap, "BuildingForm");

        string? constructionMaterial = TranslateCode(first.ConstructionMaterialType, paramMap, "ConstructionMaterials");

        string? roadSurfaceType = TranslateWithOther(
            first.RoadSurfaceType, first.RoadSurfaceTypeOther, paramMap, "RoadSurface");

        // ที่ดินประเภท = the urban-planning type; the colour zone (เป็นพื้นที่สี) is UrbanPlanningColor.
        string? urbanPlanningDisplay = TranslateCode(first.UrbanPlanningType, paramMap, "TypeOfUrbanPlanning");

        // สิทธิทางเข้า-ออก / สภาพการใช้ประโยชน์ — JSON-serialised List<string> of codes
        string? entryExitRights = DecodeJsonArrayWithTranslation(
            first.LandEntranceExitType, first.LandEntranceExitTypeOther, paramMap, "LandEntranceExit");
        string? utilization = DecodeJsonArrayWithTranslation(
            first.LandUseType, first.LandUseTypeOther, paramMap, "LandUse");

        // ── Valuation table (รายละเอียดการประเมินมูลค่าทรัพย์สิน ห้องชุด) ──────────────
        // Part A area components = sums across all units; the registration rate comes from
        // the first condo detail's GovernmentPricePerSqm.
        decimal interiorTotal = units.Sum(u => u.InteriorArea ?? 0m);
        decimal balconyTotal  = units.Sum(u => u.BalconyArea ?? 0m);
        decimal airConTotal   = units.Sum(u => u.AirConArea ?? 0m);
        decimal otherTotal    = units.Sum(u => u.OtherArea ?? 0m);

        // Part B market area = interior + balcony (รวมระเบียง); fall back to total unit area.
        decimal marketArea = interiorTotal + balconyTotal;
        if (marketArea <= 0)
            marketArea = units.Sum(u => u.TotalArea ?? 0m);

        // Aggregate the selected pricing across the appraisal's property groups. The amount is always the stored value
        // (Σ GroupValue); the per-sqm rate is printed only for one PerSqm group with a stored rate, and the row is then rate x area (MarketRow).
        var pricedRows = pricingRows.Where(p => p.GroupValue.HasValue).ToList();
        decimal marketValue = pricedRows.Sum(p => p.GroupValue!.Value);
        var (marketPricePerSqm, marketAmount) = MarketRow(pricedRows.Select(p => (p.GroupValue, p.UnitType, p.ValuePerUnit)).ToList(), marketArea);

        // ราคาประเมินทุนทรัพย์ per area = the rate x that area; the stored GovernmentPrice (rate x
        // usable area, locked on the property form) is the total, summed over the listed units.
        decimal? rate = first.GovernmentPricePerSqm;
        decimal? AreaAmount(decimal total) =>
            rate.HasValue && total > 0 ? Math.Round(rate.Value * total, 2, MidpointRounding.AwayFromZero) : null;
        decimal? registrationTotal = detailRows.Any(d => d.GovernmentPrice.HasValue)
            ? detailRows.Sum(d => d.GovernmentPrice ?? 0m)
            : null;

        var valuation = new CondoValuationDetail
        {
            InteriorArea      = interiorTotal > 0 ? interiorTotal : null,
            BalconyArea       = balconyTotal  > 0 ? balconyTotal  : null,
            AirConArea        = airConTotal   > 0 ? airConTotal   : null,
            OtherArea         = otherTotal    > 0 ? otherTotal    : null,
            RegistrationPricePerSqm = rate,
            RegistrationAmount      = registrationTotal,
            InteriorAmount          = AreaAmount(interiorTotal),
            BalconyAmount           = AreaAmount(balconyTotal),
            AirConAmount            = AreaAmount(airConTotal),
            OtherAmount             = AreaAmount(otherTotal),
            MarketArea        = marketArea    > 0 ? marketArea    : null,
            MarketPricePerSqm = marketPricePerSqm,
            MarketAmount      = marketAmount,
            TotalRoundedValue = marketValue   > 0 ? marketValue   : null,
            // หมายเหตุ of the valuation box = the group's PricingAnalysis.Remark (several groups: one per line)
            Remark            = string.Join("\n", pricingRows
                .Select(p => p.PricingRemark?.Trim())
                .Where(r => !string.IsNullOrEmpty(r))
                .Distinct()) is { Length: > 0 } pricingRemark ? pricingRemark : null
        };

        return new CondoSection
        {
            // The raw codes behind the Thai text below: the short form prints every option of the group and ticks these.
            Choices = new Dictionary<string, StoredChoice>
            {
                ["Environment"] = StoredChoice.Of(first.EnvironmentType, first.EnvironmentTypeOther),
                ["UrbanPlanningColor"] = StoredChoice.Of(first.UrbanPlanningColor, first.UrbanPlanningColorOther),
                ["TypeOfUrbanPlanning"] = StoredChoice.Of(first.UrbanPlanningType),
                ["LandUse"] = StoredChoice.Of(first.LandUseType, first.LandUseTypeOther),
                ["Transportation"] = StoredChoice.Of(first.TransportationAccessType, first.TransportationAccessTypeOther),
                ["PublicUtility"] = StoredChoice.Of(first.PublicUtilityType, first.PublicUtilityTypeOther),
                ["Pollution"] = StoredChoice.Of(first.PollutionType, first.PollutionTypeOther),
                ["DocumentValidation"] = StoredChoice.Of(first.DocumentValidationResultType),
                ["RoadSurface"] = StoredChoice.Of(first.RoadSurfaceType, first.RoadSurfaceTypeOther),
                ["LandEntranceExit"] = StoredChoice.Of(first.LandEntranceExitType, first.LandEntranceExitTypeOther),
                ["BuildingForm"] = StoredChoice.Of(first.BuildingFormType),
                ["ConstructionMaterials"] = StoredChoice.Of(first.ConstructionMaterialType),
                ["Roof"] = StoredChoice.Of(first.RoofType, first.RoofTypeOther),
                ["Facilities"] = StoredChoice.Of(first.FacilityType, first.FacilityTypeOther),
                ["RoomLayout"] = StoredChoice.Of(first.RoomLayoutType, first.RoomLayoutTypeOther),
                ["BuildingCondition"] = StoredChoice.Of(first.BuildingConditionType, first.BuildingConditionTypeOther),
                ["Decoration"] = StoredChoice.Of(first.DecorationType, first.DecorationTypeOther),
                ["GroundFlooringMaterials"] = StoredChoice.Of(first.GroundFloorMaterialType, first.GroundFloorMaterialTypeOther),
                ["UpperFlooringMaterials"] = StoredChoice.Of(first.UpperFloorMaterialType, first.UpperFloorMaterialTypeOther),
                ["BathroomFlooringMaterials"] = StoredChoice.Of(first.BathroomFloorMaterialType, first.BathroomFloorMaterialTypeOther),
            },
            Units                 = units,
            CondoName             = first.CondoName,
            BuildingNumber        = first.BuildingNumber,
            RegistrationNumber    = first.CondoRegistrationNumber,
            BuiltOnTitleNumber    = first.BuiltOnTitleNumber,
            SubDistrict           = first.SubDistrict,
            District              = first.District,
            Province              = first.Province,
            LandAreaText          = landAreaText,
            LocatedOnRoad         = first.Road,
            Soi                   = first.Soi,
            DistanceText          = distanceText,
            OwnerName             = first.OwnerName,
            IsRentedOut           = first.IsRentedOut,
            ObligationMortgage    = ObligationText.Mortgage(first.ObligationType, first.MortgageDetails),
            ObligationOthers      = ObligationText.Others(first.ObligationType, first.ObligationDetails,
                                        paramMap.GetValueOrDefault(ObligationText.ParameterGroup) ?? []),
            LandOffice            = TranslateCode(first.LandOffice, paramMap, "LandOffice"),
            DocumentValidationResult = DocumentCheck.Result(first.DocumentValidationResultType),
            UsableArea            = detailRows.Any(d => d.UsableArea.HasValue) ? detailRows.Sum(d => d.UsableArea ?? 0m) : null,
            GroupFigures          = detailRows.Where(d => d.GroupNumber.HasValue).GroupBy(d => d.GroupNumber!.Value)
                .ToDictionary(g => g.Key, g => GroupFiguresOf(g.OrderBy(d => d.SequenceInGroup ?? int.MaxValue).ThenBy(d => d.SequenceNumber).ToList(), paramMap)),
            IsOwnerVerified       = first.IsOwnerVerified,
            BuildingCondition     = TranslateWithOther(first.BuildingConditionType, first.BuildingConditionTypeOther, paramMap, "BuildingCondition"),
            NumberOfLanes             = first.NumberOfLanes,
            RightOfWayWidth            = first.RightOfWayWidth,
            Latitude              = first.Latitude,
            Longitude             = first.Longitude,
            ExpropriationRemark   = AppraisalSummaryCommonLoader.FirstNonBlank(first.ExpropriationLineRemark),
            RoyalDecree           = AppraisalSummaryCommonLoader.FirstNonBlank(first.RoyalDecree),
            OtherLegalLimitations = AppraisalSummaryCommonLoader.FirstNonBlank(first.OtherLegalLimitations),
            ForestBoundaryRemark  = AppraisalSummaryCommonLoader.FirstNonBlank(first.ForestBoundaryRemark),
            HasFloodProblem       = first.HasFloodProblem,
            FloodProblemRemark    = AppraisalSummaryCommonLoader.FirstNonBlank(first.FloodProblemRemark),
            HasPollutionProblem   = first.HasPollutionProblem,
            PollutionType         = DecodeJsonArrayWithTranslation(first.PollutionType, first.PollutionTypeOther, paramMap, "Pollution", " / "),
            PollutionProblemRemark = AppraisalSummaryCommonLoader.FirstNonBlank(first.PollutionProblemRemark),
            HasOtherEnvironmentProblem = first.HasOtherEnvironmentProblem,
            OtherEnvironmentProblemRemark = AppraisalSummaryCommonLoader.FirstNonBlank(first.OtherEnvironmentProblemRemark),
            RoadPassInFrontOfLand = AppraisalSummaryCommonLoader.FirstNonBlank(first.RoadPassInFrontOfLand),
            TransportationAccessType = DecodeJsonArrayWithTranslation(first.TransportationAccessType, first.TransportationAccessTypeOther, paramMap, "Transportation"),
            // ตำแหน่งห้องชุด: LocationType "1" = ถูกต้อง (correct), "2" = ไม่ถูกต้อง; else unset
            PositionCorrect       = first.LocationType switch
            {
                "1" => true,
                "2" => false,
                _   => null
            },
            PositionRemark        = AppraisalSummaryCommonLoader.FirstNonBlank(first.LocationRemark),
            FloorMaterial         = floorMaterial,
            GroundFloorMaterial   = groundFloorMaterial,
            UpperFloorMaterial    = upperFloorMaterial,
            BathroomFloorMaterial = bathroomFloorMaterial,
            Decoration            = decoration,
            RoomLayout            = roomLayout,
            LocationView          = locationView,
            Facilities            = facilities,
            Environment           = environment,
            CarriagewayWidth      = first.CarriagewayWidth,
            RoadSurfaceType       = roadSurfaceType,
            PublicUtility         = publicUtility,
            BuildingAge           = first.BuildingAge,
            BuildingHeightFloors  = first.NumberOfFloors,
            BuildingForm          = buildingForm,
            ConstructionMaterial  = constructionMaterial,
            RoofType              = roofType,
            IsInExpropriationLine = first.IsInExpropriationLine,
            IsForestBoundary      = first.IsForestBoundary,
            LandType              = urbanPlanningDisplay,
            UrbanPlanningColor    = TranslateWithOther(first.UrbanPlanningColor, first.UrbanPlanningColorOther, paramMap, "UrbanPlanningColor"),
            EntryExitRights       = entryExitRights,
            Utilization           = utilization,
            Remark                = first.Remark,
            Valuation             = valuation
        };
    }

    // ── Private helpers ───────────────────────────────────────────────────────────

    /// <summary>Parameter code that means "other" — its paired *Other free text is shown
    /// instead of the generic "อื่นๆ" description.</summary>
    private const string OtherCode = "99";

    /// <summary>
    /// Translates a code column to Thai display, appending *Other free text when set.
    /// For code 99 ("other") the free-text remark REPLACES the "อื่นๆ" label (falling
    /// back to the resolved 99 description when the remark is blank).
    /// Falls back to the raw code if no translation found.
    /// </summary>
    private static string? TranslateWithOther(
        string? code, string? other,
        Dictionary<string, Dictionary<string, string?>> paramMap, string group)
    {
        var display = TranslateCode(code, paramMap, group);
        if (string.IsNullOrWhiteSpace(other))
            return display;
        if (code == OtherCode)
            return other;
        return string.IsNullOrWhiteSpace(display) ? other : $"{display} ({other})";
    }

    /// <summary>Translates a code to the Thai label; returns the raw code when not found.</summary>
    private static string? TranslateCode(
        string? code,
        Dictionary<string, Dictionary<string, string?>> paramMap, string group)
    {
        if (string.IsNullOrWhiteSpace(code))
            return null;
        if (paramMap.TryGetValue(group, out var codeMap) &&
            codeMap.TryGetValue(code, out var desc) &&
            !string.IsNullOrWhiteSpace(desc))
            return desc;
        return code;
    }

    /// <summary>
    /// Decodes a JSON array of codes, joins with comma.
    /// Other free text is appended at the end when set.
    /// </summary>
    private static string? DecodeJsonArray(string? json, string? other = null)
    {
        var trimmedOther = string.IsNullOrWhiteSpace(other) ? null : other!.Trim();

        if (string.IsNullOrWhiteSpace(json))
            return trimmedOther;

        try
        {
            var items = JsonSerializer.Deserialize<List<string>>(json);
            if (items is null or { Count: 0 })
                return trimmedOther;

            var parts = items.Where(i => !string.IsNullOrWhiteSpace(i)).ToList();
            var hasOtherCode = parts.Any(c => c == OtherCode);
            if (trimmedOther != null)
            {
                // Code 99 = "other": swap the remark in place of the "99" entry.
                for (var i = 0; i < parts.Count; i++)
                    if (parts[i] == OtherCode) parts[i] = trimmedOther;
                if (!hasOtherCode)
                    parts.Add(trimmedOther);
            }
            return parts.Count > 0 ? string.Join(", ", parts) : null;
        }
        catch (JsonException)
        {
            // Stored value is a plain string rather than JSON array
            var plain = json.Trim();
            if (trimmedOther == null)
                return plain;
            return plain == OtherCode ? trimmedOther : $"{plain} ({trimmedOther})";
        }
    }

    /// <summary>
    /// Decodes a JSON array of codes, translates each code, then joins with comma.
    /// Other free text is appended at the end when set.
    /// </summary>
    private static string? DecodeJsonArrayWithTranslation(
        string? json, string? other,
        Dictionary<string, Dictionary<string, string?>> paramMap, string group, string separator = ", ")
    {
        if (string.IsNullOrWhiteSpace(json))
            return string.IsNullOrWhiteSpace(other) ? null : other;

        List<string>? codes;
        try
        {
            codes = JsonSerializer.Deserialize<List<string>>(json);
        }
        catch (JsonException)
        {
            return DecodeJsonArray(json, other);
        }

        var trimmedOther = string.IsNullOrWhiteSpace(other) ? null : other!.Trim();

        if (codes is null or { Count: 0 })
            return trimmedOther;

        var present = AppraisalSummaryCommonLoader.OrderCodes(codes.Where(c => !string.IsNullOrWhiteSpace(c)));
        var hasOtherCode = present.Any(c => c == OtherCode);
        var labels = present
            // Code 99 = "other": show the remark instead of the "อื่นๆ" description.
            .Select(c => c == OtherCode && trimmedOther != null ? trimmedOther : (TranslateCode(c, paramMap, group) ?? c))
            .ToList();

        if (trimmedOther != null && !hasOtherCode)
            labels.Add(trimmedOther);

        return labels.Count > 0 ? string.Join(separator, labels) : null;
    }

    // ── Private Dapper flat DTOs ──────────────────────────────────────────────────

    /// <summary>One group's figures: its units' usable area summed, and the name / condition / facilities of its first unit (rows come in the group's own order, SequenceInGroup).</summary>
    private static CondoGroupFigures GroupFiguresOf(IReadOnlyList<CondoDetailRow> units, Dictionary<string, Dictionary<string, string?>> paramMap)
    {
        var first = units[0];
        return new CondoGroupFigures
        {
            UsableArea = units.Any(d => d.UsableArea.HasValue) ? units.Sum(d => d.UsableArea ?? 0m) : null,
            CondoName = first.CondoName,
            BuildingCondition = TranslateWithOther(first.BuildingConditionType, first.BuildingConditionTypeOther, paramMap, "BuildingCondition"),
            Facilities = DecodeJsonArrayWithTranslation(first.FacilityType, first.FacilityTypeOther, paramMap, "Facilities")
        };
    }

    private sealed class CondoDetailRow
    {
        public Guid    Id                           { get; init; }
        public int     SequenceNumber               { get; init; }
        public int?    GroupNumber                  { get; init; }
        public int?    SequenceInGroup              { get; init; }
        public string? RoomNumber                   { get; init; }
        public string? FloorNumber                  { get; init; }
        public decimal? NumberOfFloors              { get; init; }
        public string? CondoName                    { get; init; }
        public string? BuildingNumber               { get; init; }
        public string? BuiltOnTitleNumber           { get; init; }
        public string? CondoRegistrationNumber      { get; init; }
        public decimal? UsableArea                  { get; init; }
        public string? OwnerName                    { get; init; }
        public string? ObligationDetails            { get; init; }
        public string? LocationType                 { get; init; }
        public string? LocationRemark               { get; init; }
        public string? Road                         { get; init; }
        public string? Soi                          { get; init; }
        public decimal? DistanceFromMainRoad        { get; init; }
        public decimal? CarriagewayWidth            { get; init; }
        public string? RoadSurfaceType              { get; init; }
        public string? RoadSurfaceTypeOther         { get; init; }
        public string? PublicUtilityType            { get; init; }
        public string? PublicUtilityTypeOther       { get; init; }
        public string? SubDistrict                  { get; init; }
        public string? District                     { get; init; }
        public string? Province                     { get; init; }
        public string? GroundFloorMaterialType      { get; init; }
        public string? GroundFloorMaterialTypeOther { get; init; }
        public string? BathroomFloorMaterialType    { get; init; }
        public string? BathroomFloorMaterialTypeOther { get; init; }
        public string? BuildingFormType             { get; init; }
        public string? ConstructionMaterialType     { get; init; }
        public string? RoofType                     { get; init; }
        public string? RoofTypeOther                { get; init; }
        public int?    BuildingAge                  { get; init; }
        public bool?   IsInExpropriationLine        { get; init; }
        public string? Remark                       { get; init; }
        public string? LandFillType                  { get; init; }
        public string? LandFillTypeOther              { get; init; }
        public string? UrbanPlanningType              { get; init; }
        public string? UrbanPlanningColor             { get; init; }
        public string? UrbanPlanningColorOther        { get; init; }
        public string? LandEntranceExitType           { get; init; }
        public string? LandEntranceExitTypeOther      { get; init; }
        public string? LandUseType                    { get; init; }
        public string? LandUseTypeOther               { get; init; }
        public string? UpperFloorMaterialType         { get; init; }
        public string? UpperFloorMaterialTypeOther    { get; init; }
        public string? DecorationType                 { get; init; }
        public string? DecorationTypeOther            { get; init; }
        public string? RoomLayoutType                 { get; init; }
        public string? RoomLayoutTypeOther            { get; init; }
        public string? LocationViewType               { get; init; }
        public string? LocationViewTypeOther          { get; init; }
        public string? FacilityType                   { get; init; }
        public string? FacilityTypeOther              { get; init; }
        public string? EnvironmentType                { get; init; }
        public string? EnvironmentTypeOther           { get; init; }
        public bool?   IsForestBoundary               { get; init; }
        public string? ExpropriationLineRemark        { get; init; }
        public string? RoyalDecree                    { get; init; }
        public string? OtherLegalLimitations          { get; init; }
        public string? ForestBoundaryRemark           { get; init; }
        public bool?   HasFloodProblem                { get; init; }
        public string? FloodProblemRemark             { get; init; }
        public bool?   HasPollutionProblem            { get; init; }
        public string? PollutionType                  { get; init; }
        public string? PollutionTypeOther             { get; init; }
        public string? PollutionProblemRemark         { get; init; }
        public bool?   HasOtherEnvironmentProblem     { get; init; }
        public string? OtherEnvironmentProblemRemark  { get; init; }
        public string? RoadPassInFrontOfLand          { get; init; }
        public string? TransportationAccessType       { get; init; }
        public string? TransportationAccessTypeOther  { get; init; }
        public string? LandOffice                     { get; init; }
        public string? DocumentValidationResultType   { get; init; }
        public bool?   IsOwnerVerified                { get; init; }
        public string? BuildingConditionType          { get; init; }
        public string? BuildingConditionTypeOther     { get; init; }
        public string? ObligationType                 { get; init; }
        public string? MortgageDetails                { get; init; }
        public bool?   IsRentedOut                    { get; init; }
        public decimal? RightOfWayWidth                    { get; init; }
        public short?  NumberOfLanes                      { get; init; }
        public decimal? Latitude                      { get; init; }
        public decimal? Longitude                     { get; init; }
        public decimal? GovernmentPricePerSqm         { get; init; }
        public decimal? GovernmentPrice               { get; init; }
    }

    private sealed class AreaDetailRow
    {
        public Guid    CondoAppraisalDetailsId { get; init; }
        public string? AreaDescription         { get; init; }
        public decimal? AreaSize               { get; init; }
    }

    private sealed class ParamRow
    {
        public string? Group       { get; init; }
        public string? Code        { get; init; }
        public string? Description { get; init; }
    }

    private sealed class PricingRow
    {
        public Guid     GroupId      { get; init; }
        public string?  UnitType     { get; init; }
        public decimal? ValuePerUnit { get; init; }
        public decimal? MethodValue  { get; init; }
        public decimal? GroupValue   { get; init; }
        public string?  PricingRemark { get; init; }
    }
}
