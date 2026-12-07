using System.Data;
using Reporting.Application.Formatting;
using Reporting.Application.Models.Sections;

namespace Reporting.Application.Providers.Sections;

/// <summary>
/// Loads the "วิธีคิดจากต้นทุน (เครื่องจักร)" (Cost Approach – Machinery) section model
/// for the external appraisal report — FSD §2.1.2.11.
///
/// One calculation table is produced per machine <b>property group</b> (FSD: tables split by
/// machine grouping, headed by the group name). Machines with no property group fall into a
/// single ungrouped table (GroupNumber 0).
///
/// Data sources (Dapper read-only, no EF tracking):
///   appraisal.MachineCostItems          — depreciation inputs + FMV per machine.
///   appraisal.MachineryAppraisalDetails  — name / registration / manufacturer / quantity / age.
///   appraisal.AppraisalProperties        — join anchor; carries AppraisalId.
///   appraisal.PropertyGroupItems / PropertyGroups — group bucketing + group name.
///   appraisal.PricingAnalysisMethods (MethodType = 'MachineryCost').
///
/// Derived display columns (not stored): n, R and P are the pricing screen's own figures (<see cref="ScreenAgeFactors"/>),
/// where N = LifeSpanYears, C = ConditionFactor, and n comes from the year of manufacture, not from MachineAge.
///
/// Returns <see langword="null"/> when no MachineryCost item rows exist for the appraisal.
/// </summary>
internal static class CostMachineSectionLoader
{
    /// <summary>
    /// Loads all <see cref="CostMachineSection"/>s for the given <paramref name="appraisalId"/>.
    /// Returns a list of one section (internal splitting is per <see cref="MachineCostGroup"/>).
    /// Returns an empty list when no MachineryCost method / MachineCostItems exist.
    /// </summary>
    /// <param name="connection">An open Dapper <see cref="IDbConnection"/>.</param>
    /// <param name="appraisalId">The appraisal to load cost-machine data for.</param>
    /// <param name="currentYearBe">This year in พ.ศ. — the screen's n is this minus the machine's year of manufacture.</param>
    /// <param name="toApplicationTime">UTC → the application's time zone (for the Date factors of the RCN sub-analyses).</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<CostMachineSection>> LoadAllAsync(
        IDbConnection connection,
        Guid appraisalId,
        int currentYearBe,
        Func<DateTime, DateTime> toApplicationTime,
        CancellationToken ct = default)
    {
        var p = new DynamicParameters();
        p.Add("AppraisalId", appraisalId);

        // ── Query: MachineCostItems joined to detail + property group ────────────
        //
        // Join path:
        //   PricingAnalysisMethods (MethodType='MachineryCost')
        //     → MachineCostItems       (PricingMethodId)
        //       → AppraisalProperties  (AppraisalPropertyId; scopes to @AppraisalId)
        //         LEFT JOIN MachineryAppraisalDetails (AppraisalPropertyId)
        //         LEFT JOIN PropertyGroupItems (AppraisalPropertyId)
        //           LEFT JOIN PropertyGroups   (Id) — GroupNumber / GroupName
        //
        // Ordering: group first (COALESCE GroupNumber 0 = ungrouped), then the machine's place in the group
        // (SequenceInGroup: the order the machinery section 2.3 and the summary page list them in), then
        // DisplaySequence for a stable printed sequence within each table.
        const string sql = """
            SELECT
                COALESCE(pg.GroupNumber, 0) AS GroupNumber,
                pg.GroupName,
                mci.DisplaySequence,
                -- The form writes PropertyName and no longer writes MachineName, while rows
                -- created before that carry the name in MachineName only. Resolve here so the
                -- printed name never comes back empty. Same rule as the summary report.
                COALESCE(NULLIF(mad.PropertyName, ''), NULLIF(mad.MachineName, '')) AS MachineName,
                mad.Brand,
                mad.Model,
                mad.Quantity,
                mad.RegistrationNumber,
                mad.RegistrationStatus,
                mad.Manufacturer,
                mad.ConditionUse,
                mad.IsPriceCertified,
                mad.YearOfManufacture,
                mci.LifeSpanYears,
                mci.ConditionFactor,
                mci.FunctionalObsolescence,
                mci.EconomicObsolescence,
                mci.RcnReplacementCost,
                mci.FairMarketValue,
                mci.MarketDemandAvailable,
                mci.Notes,
                mci.AppraisalPropertyId,
                mci.PricingMethodId,
                pam.Remark AS MethodRemark
            FROM appraisal.MachineCostItems mci
            JOIN appraisal.PricingAnalysisMethods pam
                ON pam.Id = mci.PricingMethodId
               AND pam.MethodType = 'MachineryCost'
            JOIN appraisal.AppraisalProperties ap
                ON ap.Id = mci.AppraisalPropertyId
               AND ap.AppraisalId = @AppraisalId
            LEFT JOIN appraisal.MachineryAppraisalDetails mad
                ON mad.AppraisalPropertyId = mci.AppraisalPropertyId
            LEFT JOIN appraisal.PropertyGroupItems pgi
                ON pgi.AppraisalPropertyId = ap.Id
            LEFT JOIN appraisal.PropertyGroups pg
                ON pg.Id = pgi.PropertyGroupId
            ORDER BY COALESCE(pg.GroupNumber, 0), pgi.SequenceInGroup, mci.DisplaySequence, ap.SequenceNumber, ap.Id
            """;

        var rawRows = (await connection.QueryAsync<RawRow>(sql, p)).ToList();

        if (rawRows.Count == 0)
            return [];

        // สภาพการใช้งาน code -> Thai (01 = ใช้งานอยู่), the same group the machinery page resolves.
        var conditionNames = await LoadParameterNamesAsync(connection, "ConditionUse", ct);
        // ประเทศผู้ผลิต: MachineryAppraisalDetails.Manufacturer holds a code of the Country group (DE -> เยอรมนี); an unknown code prints as is.
        var countryNames = await LoadParameterNamesAsync(connection, "Country", ct);

        // ONE MachineryCost method per group. The picker can return several for a group (none selected, or a reference approach next
        // to the used one), and their items would print as one merged, doubled table. Take the non-reference method first, then the
        // selected one, then one that carries a value; ties keep the picker's (creation) order. Its approach / role gives the page banner.
        var picked = await PricingMethodPicker.LoadAsync(connection, appraisalId, ["MachineryCost"], ct);
        var contexts = OnePerGroup(picked).ToDictionary(m => m.PricingMethodId, m => m.Context);

        // Only that method's items: an unselected alternative keeps its MachineCostItems rows, and they must not print.
        rawRows = rawRows.Where(r => contexts.ContainsKey(r.PricingMethodId)).ToList();
        if (rawRows.Count == 0)
            return [];

        // ── ที่มาของราคาทดแทนใหม่ (RCN): the MachineryCostRef sub-analyses, anchored to each machine ──
        var rcnSources = await PricingSubAnalysisLoader.LoadForHostsAsync(
            connection, rawRows.Select(r => r.PricingMethodId).Distinct().ToList(), toApplicationTime, ct);

        // n / R / P as the screen computes them; blank when N (the life span) is missing, so no fake 0 is printed.
        (decimal AgeN, decimal RemainingR, decimal PhysicalP)? Age(RawRow r) =>
            r.LifeSpanYears is null ? null : ScreenAgeFactors(r.LifeSpanYears, r.YearOfManufacture, r.ConditionUse, r.ConditionFactor, currentYearBe);

        // ── Bucket rows into groups (preserving GroupNumber order from the query) ──
        var groups = rawRows
            .GroupBy(r => r.GroupNumber)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                // Registered machines first, SequenceInGroup order kept inside each bucket (OrderBy is stable): Sequence then runs 1..N down the table.
                var groupRows = RegisteredFirst(g, r => r.RegistrationStatus);

                var rows = groupRows
                    .Select((r, i) => new MachineCostRow
                    {
                        Sequence            = i + 1,
                        MachineName         = r.MachineName,
                        IsRegistered        = r.RegistrationStatus == true,
                        NotValued           = IsNotValued(r.ConditionUse, r.IsPriceCertified),
                        Quantity            = r.Quantity,
                        MachineDetail       = ComposeMachineDetail(r.MachineName, r.Brand, r.Model),
                        RegistrationNumber  = MachineRegistrationFormatter.Format(r.RegistrationNumber),
                        ManufacturerCountry = ParameterCodeFormatter.Translate(r.Manufacturer, countryNames),
                        ConditionUse        = ParameterCodeFormatter.Translate(r.ConditionUse, conditionNames),
                        YearOfUse           = r.YearOfManufacture,
                        LifeSpanN           = r.LifeSpanYears,
                        AgeN                = Age(r)?.AgeN,
                        RemainingR          = Age(r)?.RemainingR,
                        ConditionFactorC    = r.ConditionFactor,
                        PhysicalP           = Age(r)?.PhysicalP,
                        FunctionalF         = r.FunctionalObsolescence,
                        EconomicE           = r.EconomicObsolescence,
                        Rcn                 = r.RcnReplacementCost,
                        Fmv                 = r.FairMarketValue,
                        // Derived like the screen (RCN x P x F x E > 0), not the flag saved with the row:
                        // the screen recomputes from the live inputs every time it opens.
                        MarketDemand        = ScreenMarketDemand(r.ConditionUse, r.IsPriceCertified, r.YearOfManufacture,
                                                  r.LifeSpanYears, r.RcnReplacementCost, r.ConditionFactor,
                                                  r.FunctionalObsolescence, r.EconomicObsolescence, currentYearBe)
                                              ? "ใช้งานได้" : "ใช้งานไม่ได้",
                        Notes               = string.IsNullOrWhiteSpace(r.Notes) ? null : r.Notes.Trim()
                    })
                    .ToList();

                // Each machine's RCN analysis, captioned with the machine it priced, in table order.
                var sources = groupRows
                    .Select((r, i) => (r, Seq: i + 1))
                    .SelectMany(x => rcnSources.Where(s => s.AnchorId == x.r.AppraisalPropertyId).Select(s => new PricingSubAnalysis
                    {
                        Heading     = s.Sub.Heading,
                        Caption     = $"ลำดับที่ {x.Seq}" + (rows[x.Seq - 1].MachineDetail is { } d ? $" {d}" : ""),
                        MethodLabel = s.Sub.MethodLabel,
                        Wqs         = s.Sub.Wqs,
                        SaleGrid    = s.Sub.SaleGrid
                    }))
                    .ToList();
                var remarks = groupRows.Select(r => r.MethodRemark?.Trim()).Where(x => !string.IsNullOrEmpty(x)).Distinct().ToList();

                return new MachineCostGroup
                {
                    GroupNumber   = g.Key,
                    GroupName     = groupRows
                        .Select(r => r.GroupName)
                        .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)),
                    Rows          = rows,
                    MachineCount  = groupRows.Count,
                    SurveyedCount = groupRows.Sum(r => r.Quantity ?? 1),   // a blank Quantity is one machine
                    TotalRcn      = groupRows.Any(r => r.RcnReplacementCost.HasValue)
                        ? groupRows.Sum(r => r.RcnReplacementCost ?? 0m)
                        : (decimal?)null,
                    TotalFmv      = groupRows.Any(r => r.FairMarketValue.HasValue)
                        ? groupRows.Sum(r => r.FairMarketValue ?? 0m)
                        : (decimal?)null,
                    RcnSources    = sources,
                    Remark        = remarks.Count == 0 ? null : string.Join("\n", remarks)
                };
            })
            .ToList();

        // One section per property group, carrying the group's own number / name and the method's
        // approach context, so the book places it under that group's heading (a single section with
        // GroupNumber 0 printed every group under "ทรัพย์สินที่ไม่ได้จัดกลุ่ม").
        return groups
            .Select(g => new CostMachineSection
            {
                GroupNumber = g.GroupNumber,
                GroupName   = g.GroupName,
                Context     = rawRows.Where(r => r.GroupNumber == g.GroupNumber)
                                     .Select(r => contexts.GetValueOrDefault(r.PricingMethodId))
                                     .FirstOrDefault(c => c is not null),
                Groups      = [g],
                Summary     = Summarize(rawRows.Where(r => r.GroupNumber == g.GroupNumber).Select(r => (r.RegistrationStatus, r.Quantity, r.FairMarketValue)))
            })
            .ToList();
    }

    // ── Private helpers ───────────────────────────────────────────────────────────

    /// <summary>Registered machines first; the rows keep their incoming (SequenceInGroup) order inside each bucket. A missing flag counts as unregistered.</summary>
    internal static List<T> RegisteredFirst<T>(IEnumerable<T> rows, Func<T, bool?> registered) => rows.OrderByDescending(r => registered(r) == true).ToList();

    /// <summary>Splits machines into registered / unregistered (a missing flag counts as unregistered): Σ Quantity (blank = 1) and Σ FMV (null when none has one).</summary>
    internal static MachineValueSummary Summarize(IEnumerable<(bool? Registered, int? Quantity, decimal? Fmv)> machines)
    {
        var list = machines.ToList();
        var reg = MachineBucketTotal.Of(list.Where(m => m.Registered == true).Select(m => (m.Quantity, (decimal?)null, m.Fmv)));
        var unreg = MachineBucketTotal.Of(list.Where(m => m.Registered != true).Select(m => (m.Quantity, (decimal?)null, m.Fmv)));
        return new MachineValueSummary { RegisteredCount = reg.Count, RegisteredValue = reg.Fmv, UnregisteredCount = unreg.Count, UnregisteredValue = unreg.Fmv };
    }

    /// <summary>Active Thai descriptions of one parameter group, by code (case-insensitive).</summary>
    internal static async Task<Dictionary<string, string?>> LoadParameterNamesAsync(IDbConnection connection, string group, CancellationToken ct) =>
        NameMap(await connection.QueryAsync<(string Code, string? Description)>(new CommandDefinition(
            "SELECT [code] AS Code, [description] AS Description FROM parameter.Parameters WHERE [group] = @Group AND [language] = 'TH' AND [isactive] = 1",
            new { Group = group }, cancellationToken: ct)));

    /// <summary>Code -> description; a code listed twice keeps its first description.</summary>
    internal static Dictionary<string, string?> NameMap(IEnumerable<(string Code, string? Description)> rows) =>
        rows.GroupBy(r => r.Code, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Description, StringComparer.OrdinalIgnoreCase);

    private const string NotFoundConditionCode = "03";

    /// <summary>
    /// ONE MachineryCost method per group: the non-reference one first, then the selected one, then one that carries a value; ties keep
    /// the picker's (creation) order. Several methods of a group would print as one merged, doubled table.
    /// </summary>
    internal static IEnumerable<PickedMethod> OnePerGroup(IEnumerable<PickedMethod> picked) =>
        picked.GroupBy(m => m.GroupNumber)
            .Select(g => g.OrderBy(m => m.Context.IsReference)
                          .ThenByDescending(m => m.MethodSelected)
                          .ThenByDescending(m => PricingMethodPicker.HasValue(m.MethodValue))
                          .First());

    /// <summary>A machine not found on survey (code 03) or whose price certification was withdrawn: a locked row on the screen, worth nothing.</summary>
    internal static bool IsNotValued(string? conditionUse, bool? isPriceCertified) =>
        conditionUse == NotFoundConditionCode || isPriceCertified == false;

    /// <summary>
    /// The screen's "ความต้องการตลาด" (CostMachineSection.tsx useRowComputedValues): FMV = RCN x P x F x E and the
    /// demand is Y when FMV &gt; 0. n = this year (พ.ศ.) − year of manufacture, R = N − n floored at 5 years
    /// (except for a machine not found, code 03), P = round((1 − (N − R)/N) x C, 2). A locked row — not found,
    /// or the price certification withdrawn — is worth nothing.
    /// </summary>
    internal static bool ScreenMarketDemand(
        string? conditionUse, bool? isPriceCertified, int? yearOfManufacture, decimal? lifeSpan, decimal? rcn,
        decimal conditionFactor, decimal functionalObsolescence, decimal economicObsolescence, int currentYearBe)
    {
        if (IsNotValued(conditionUse, isPriceCertified))
            return false;

        var physical = ScreenAgeFactors(lifeSpan, yearOfManufacture, conditionUse, conditionFactor, currentYearBe).PhysicalP;
        return (rcn ?? 0m) * physical * functionalObsolescence * economicObsolescence > 0m;
    }

    /// <summary>
    /// n, R and P as the pricing screen computes them (CostMachineSection.tsx useRowComputedValues, MACHINE_NOT_FOUND in
    /// schemas/costMachineForm.ts; both sides use the same rule, so the printed figures multiply out to the stored FMV): n = this year
    /// (พ.ศ.) − year of manufacture (0 when there is no year; the screen reads today's year, so the book passes the application clock's
    /// year), R = N − n floored at 5 years but never above N (a life span under 5 years floors R to N, so P = C), except for a machine
    /// not found (code 03: no floor), P = round((1 − (N − R)/N) × C, 2) and 0 when N is 0. A missing N counts as 0,
    /// as on the screen. The screen rounds with JS toFixed (binary doubles), this with half-away-from-zero decimals: they can differ
    /// only on an exact third-decimal 5 that a double cannot represent.
    /// </summary>
    internal static (decimal AgeN, decimal RemainingR, decimal PhysicalP) ScreenAgeFactors(
        decimal? lifeSpan, int? yearOfManufacture, string? conditionUse, decimal conditionFactor, int currentYearBe)
    {
        var n = yearOfManufacture is > 0 ? currentYearBe - yearOfManufacture.Value : 0;
        var life = lifeSpan ?? 0m;
        var diff = life - n;
        var r = diff < 5m && conditionUse != NotFoundConditionCode ? Math.Min(5m, life) : diff;
        var p = life != 0m ? Math.Round((1m - (life - r) / life) * conditionFactor, 2, MidpointRounding.AwayFromZero) : 0m;
        return (n, r, p);
    }

    private static string? ComposeMachineDetail(string? machineName, string? brand, string? model)
    {
        var parts = new[] { machineName, brand, model }
            .Where(s => !string.IsNullOrWhiteSpace(s));
        var composed = string.Join(" ", parts);
        return string.IsNullOrWhiteSpace(composed) ? null : composed;
    }

    // ── Private flat DTO for Dapper mapping ──────────────────────────────────────

    private sealed class RawRow
    {
        public int GroupNumber { get; init; }
        public string? GroupName { get; init; }
        public int DisplaySequence { get; init; }

        // From MachineryAppraisalDetails (LEFT JOIN — may be null)
        public string? MachineName { get; init; }
        public string? Brand { get; init; }
        public string? Model { get; init; }
        public int? Quantity { get; init; }
        public string? RegistrationNumber { get; init; }
        public bool? RegistrationStatus { get; init; }
        public string? Manufacturer { get; init; }
        public string? ConditionUse { get; init; }
        public bool? IsPriceCertified { get; init; }
        public int? YearOfManufacture { get; init; }

        // From MachineCostItems
        public decimal? LifeSpanYears { get; init; }
        public decimal ConditionFactor { get; init; }
        public decimal FunctionalObsolescence { get; init; }
        public decimal EconomicObsolescence { get; init; }
        public decimal? RcnReplacementCost { get; init; }
        public decimal? FairMarketValue { get; init; }
        public bool MarketDemandAvailable { get; init; }
        public string? Notes { get; init; }
        public Guid AppraisalPropertyId { get; init; }
        public Guid PricingMethodId { get; init; }
        public string? MethodRemark { get; init; }
    }
}
