using System.Data;
using Reporting.Application.Formatting;
using Reporting.Application.Models.Sections;

namespace Reporting.Application.Providers.Sections;

/// <summary>
/// Loads the "รายละเอียดเครื่องจักร" (Machine Details) section model — FSD §2.1.2.7.
///
/// Data sources (Dapper read-only, no EF tracking):
///   QS1  appraisal.MachineryAppraisalSummaries (1:1 AppraisalId)
///        → summary header counts and condition ratings.
///   QS2  appraisal.MachineryAppraisalDetails joined via appraisal.AppraisalProperties
///        and appraisal.PropertyGroupItems
///        → one row per machine, ordered for display.
///
/// Column sources are confirmed against MachineryAppraisalSummaryConfiguration.cs and
/// MachineryAppraisalDetailConfiguration.cs. No HasColumnName overrides exist on either
/// config, so all DB column names match C# property names exactly.
///
/// Returns <see langword="null"/> when neither a summary row nor any machinery detail
/// rows exist for the appraisal, allowing the caller / orchestrator to omit the section.
/// </summary>
internal static class MachineSectionLoader
{
    /// <summary>
    /// Loads the <see cref="MachineSection"/> for the given <paramref name="appraisalId"/>.
    /// Returns <see langword="null"/> when no machinery summary or detail rows exist.
    /// </summary>
    /// <param name="connection">An open Dapper <see cref="IDbConnection"/>.</param>
    /// <param name="appraisalId">The appraisal to load machine details for.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<MachineSection?> LoadAsync(
        IDbConnection connection,
        Guid appraisalId,
        CancellationToken ct = default)
    {
        var p = new DynamicParameters();
        p.Add("AppraisalId", appraisalId);

        // ── Batch: 2 result sets, single round-trip ───────────────────────────────
        //
        // QS1 (RS01) — MachineryAppraisalSummaries (appraisal-level 1:1).
        // QS2 (RS02) — MachineryAppraisalDetails per machine, ordered by group then sequence.
        // Both statements are parameterised only on @AppraisalId.
        //
        // QS1 column notes (MachineryAppraisalSummaryConfiguration.cs, no HasColumnName):
        //   InIndustrial,
        //   SurveyedNumber→SurveyedCount, AppraisalNumber→EvaluatedCount (count of
        //   evaluated machines, not the book number), InstalledAndUseCount→InstalledInUseCount,
        //   AppraisalScrapCount→WreckageCount, AppraisedByDocumentCount,
        //   NotInstalledCount→NotInstalledCount,
        //   Maintenance→MaintenanceCondition, Exterior→ExteriorCondition,
        //   Performance→Efficiency, MarketDemandAvailable, MarketDemand,
        //   Proprietor, Owner→OwnerName,
        //   MachineAddress→MachineLocation, Obligation, Other.
        //   Deferred: CollateralDetailNarrative (no column).
        //
        // QS2 column notes (MachineryAppraisalDetailConfiguration.cs, no HasColumnName):
        //   MachineName, RegistrationNumber, Brand, Model, Series (→แบบ/Type), SerialNo,
        //   Manufacturer, YearOfManufacture, MachineAge, Quantity, Location,
        //   MachineDimensions, EnergyUse, UsagePurpose, Capacity, MachineParts,
        //   ConditionUse, MachineCondition, Remark, Other, AppraiserOpinion.
        //   (ReplacementValue/ConditionValue live in the cost-machine table, not this card.)
        const string batchSql = """
            -- RS01: QS1 — Machinery appraisal summary (appraisal-level, 1:1)
            SELECT
                mas.InIndustrial             AS InIndustrial,
                mas.SurveyedNumber           AS SurveyedCount,
                mas.AppraisalNumber          AS EvaluatedCount,
                mas.InstalledAndUseCount     AS InstalledInUseCount,
                mas.AppraisalScrapCount      AS WreckageCount,
                mas.AppraisedByDocumentCount AS AppraisedByDocumentCount,
                mas.NotInstalledCount        AS NotInstalledCount,
                mas.Maintenance              AS MaintenanceCondition,
                mas.Exterior                 AS ExteriorCondition,
                mas.Performance              AS Efficiency,
                mas.MarketDemandAvailable    AS MarketDemandAvailable,
                mas.MarketDemand             AS MarketDemand,
                mas.MarketDemandLevel        AS MarketDemandLevel,
                mas.MarketDemandLevelOther   AS MarketDemandLevelOther,
                mas.Proprietor               AS Proprietor,
                mas.Owner                    AS OwnerName,
                mas.MachineAddress           AS MachineLocation,
                mas.Obligation               AS Obligation,
                mas.Other                    AS Other
            FROM appraisal.MachineryAppraisalSummaries mas
            WHERE mas.AppraisalId = @AppraisalId;

            -- RS02: QS2 — Per-machine detail rows
            -- Ordered by the group's number (not its Guid), registered machines first, then SequenceInGroup: the same group and registration order as the cost tables (CostMachineSectionLoader). Those break a remaining tie by the cost item's own DisplaySequence, which needs the selected cost method's item; this list has no such join, so it ends on the property's sequence.
            SELECT
                -- The form writes PropertyName and no longer writes MachineName, while rows
                -- created before that carry the name in MachineName only. Resolve here so the
                -- printed name never comes back empty. Same rule as the summary report.
                COALESCE(NULLIF(mad.PropertyName, ''), NULLIF(mad.MachineName, '')) AS MachineName,
                mad.RegistrationNumber,
                mad.Brand,
                mad.Model,
                mad.Series,
                mad.SerialNo,
                mad.Manufacturer,
                mad.YearOfManufacture,
                mad.MachineAge,
                mad.Quantity,
                mad.Location,
                mad.MachineDimensions,
                mad.EnergyUse,
                mad.UsagePurpose,
                mad.Capacity,
                mad.MachineParts,
                mad.ConditionUse,
                mad.MachineCondition,
                mad.Remark,
                mad.Other,
                mad.AppraiserOpinion,
                -- The property group the machine sits in (the summary paragraph counts per group).
                pg.GroupNumber,
                pg.GroupName
            FROM appraisal.MachineryAppraisalDetails mad
            JOIN appraisal.AppraisalProperties ap ON ap.Id = mad.AppraisalPropertyId
            LEFT JOIN appraisal.PropertyGroupItems pgi ON pgi.AppraisalPropertyId = ap.Id
            LEFT JOIN appraisal.PropertyGroups pg ON pg.Id = pgi.PropertyGroupId
            WHERE ap.AppraisalId = @AppraisalId
            ORDER BY COALESCE(pg.GroupNumber, 0), CASE WHEN mad.RegistrationStatus = 1 THEN 0 ELSE 1 END, pgi.SequenceInGroup, ap.SequenceNumber, ap.Id;

            -- RS03: สภาพการใช้งาน — ConditionUse code -> Thai (01 = ใช้งานอยู่)
            SELECT [code] AS Code, [description] AS Description
            FROM parameter.Parameters
            WHERE [group] = 'ConditionUse' AND [language] = 'TH' AND [isactive] = 1;
            """;

        SummaryRow? summary;
        List<DetailRow> detailRows;
        Dictionary<string, string?> conditionUse;

        using (var multi = await connection.QueryMultipleAsync(batchSql, p))
        {
            // RS01: QS1 — machinery summary
            summary = await multi.ReadFirstOrDefaultAsync<SummaryRow>();

            // RS02: QS2 — per-machine detail rows
            detailRows = (await multi.ReadAsync<DetailRow>()).ToList();

            // RS03: ConditionUse code -> Thai
            conditionUse = (await multi.ReadAsync<(string Code, string? Description)>())
                .ToDictionary(r => r.Code, r => r.Description, StringComparer.OrdinalIgnoreCase);
        }

        // Return null when neither summary nor detail data exists (machinery not applicable)
        if (summary is null && detailRows.Count == 0)
            return null;

        // ประเทศผู้ผลิต: Manufacturer holds a code of the Country group; an unknown code prints as is.
        var countryNames = await CostMachineSectionLoader.LoadParameterNamesAsync(connection, "Country", ct);

        // ── Build MachineRow list (1-based Sequence) ─────────────────────────────
        var machines = detailRows
            .Select((r, i) => new MachineRow
            {
                Sequence          = i + 1,
                Quantity          = r.Quantity,
                MachineName       = r.MachineName,
                RegistrationNumber = MachineRegistrationFormatter.Format(r.RegistrationNumber),
                Brand             = r.Brand,
                Model             = r.Model,
                Series            = r.Series,
                Type              = r.Series,
                SerialNo          = r.SerialNo,
                Manufacturer      = ParameterCodeFormatter.Translate(r.Manufacturer, countryNames),
                YearOfManufacture = r.YearOfManufacture,
                MachineAge        = r.MachineAge,
                Location          = r.Location,
                MachineDimensions = r.MachineDimensions,
                EnergyUse         = r.EnergyUse,
                UsagePurpose      = r.UsagePurpose,
                Capacity          = r.Capacity,
                MachineParts      = r.MachineParts,
                ConditionUse      = ParameterCodeFormatter.Translate(r.ConditionUse, conditionUse),
                Choices           = new Dictionary<string, StoredChoice> { ["ConditionUse"] = StoredChoice.Of(r.ConditionUse) },
                MachineCondition  = r.MachineCondition,
                Remark            = r.Remark,
                Other             = r.Other,
                AppraiserOpinion  = r.AppraiserOpinion
            })
            .ToList();

        // ── Build section ─────────────────────────────────────────────────────────
        return new MachineSection
        {
            InIndustrial              = summary?.InIndustrial,
            SurveyedCount             = summary?.SurveyedCount,
            EvaluatedCount            = summary?.EvaluatedCount,
            InstalledInUseCount       = summary?.InstalledInUseCount,
            WreckageCount             = summary?.WreckageCount,
            AppraisedByDocumentCount  = summary?.AppraisedByDocumentCount,
            NotInstalledCount         = summary?.NotInstalledCount,
            MaintenanceCondition      = summary?.MaintenanceCondition,
            ExteriorCondition         = summary?.ExteriorCondition,
            Efficiency                = summary?.Efficiency,
            MarketDemandAvailable     = summary?.MarketDemandAvailable,
            MarketDemand              = summary?.MarketDemand,
            MarketDemandLevel         = StoredChoice.Of(summary?.MarketDemandLevel, summary?.MarketDemandLevelOther),
            Proprietor                = summary?.Proprietor,
            OwnerName                 = summary?.OwnerName,
            MachineLocation           = summary?.MachineLocation,
            Obligation                = summary?.Obligation,
            Other                     = summary?.Other,
            SummaryText               = MachineSummaryText.Build(
                summary?.InIndustrial,
                detailRows.Select(r => new MachineSummaryText.Row(r.GroupNumber, r.GroupName, r.Quantity, r.ConditionUse)).ToList()),
            Machines                  = machines
        };
    }

    // ── Private flat DTOs for Dapper mapping ─────────────────────────────────────

    private sealed class SummaryRow
    {
        public string? InIndustrial { get; init; }
        public int? SurveyedCount { get; init; }
        public int? EvaluatedCount { get; init; }
        public int? InstalledInUseCount { get; init; }
        public int? WreckageCount { get; init; }
        public int? AppraisedByDocumentCount { get; init; }
        public int? NotInstalledCount { get; init; }
        public string? MaintenanceCondition { get; init; }
        public string? ExteriorCondition { get; init; }
        public string? Efficiency { get; init; }
        public bool? MarketDemandAvailable { get; init; }
        public string? MarketDemand { get; init; }
        public string? MarketDemandLevel { get; init; }
        public string? MarketDemandLevelOther { get; init; }
        public string? Proprietor { get; init; }
        public string? OwnerName { get; init; }
        public string? MachineLocation { get; init; }
        public string? Obligation { get; init; }
        public string? Other { get; init; }
    }

    private sealed class DetailRow
    {
        public string? MachineName { get; init; }
        public string? RegistrationNumber { get; init; }
        public string? Brand { get; init; }
        public string? Model { get; init; }
        public string? Series { get; init; }
        public string? SerialNo { get; init; }
        public string? Manufacturer { get; init; }
        public int? YearOfManufacture { get; init; }
        public decimal? MachineAge { get; init; }
        public int? Quantity { get; init; }
        public string? Location { get; init; }
        public string? MachineDimensions { get; init; }
        public string? EnergyUse { get; init; }
        public string? UsagePurpose { get; init; }
        public string? Capacity { get; init; }
        public string? MachineParts { get; init; }
        public string? ConditionUse { get; init; }
        public string? MachineCondition { get; init; }
        public string? Remark { get; init; }
        public string? Other { get; init; }
        public string? AppraiserOpinion { get; init; }
        public int? GroupNumber { get; init; }
        public string? GroupName { get; init; }
    }
}
