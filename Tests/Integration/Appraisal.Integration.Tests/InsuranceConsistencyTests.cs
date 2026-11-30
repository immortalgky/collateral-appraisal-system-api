using Appraisal.Application.Features.DecisionSummary;
using Appraisal.Application.Services;
using Appraisal.Domain.Appraisals;
using Appraisal.Infrastructure;
using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shared.Data;
using AppraisalAggregate = Appraisal.Domain.Appraisals.Appraisal;

namespace Integration.Appraisal.Integration.Tests;

/// <summary>
/// Consistency guard for the appraisal-level INSURANCE total, which is computed by two independent
/// implementations that deliberately cannot be collapsed into one:
///   • EF/LINQ over tracked entities inside AppraisalValuationSummaryService.RecomputeAsync — the
///     pre-save write path, which must see uncommitted values in the same transaction, so it cannot
///     use a separate Dapper connection;
///   • the Dapper SQL in BuildingInsuranceCalculator — the read/save path.
/// Both files carry KEEP-IN-SYNC comments. This test fails the day one formula changes and the other
/// does not (e.g. a new insurable structure type, or a change to the IsBuilding / land-exclusion
/// rule) — the divergence that the comment notes "is what caused condo to report 0".
/// </summary>
[Collection("Integration")]
public class InsuranceConsistencyTests(IntegrationTestFixture fixture)
{
    private IServiceScope CreateScope()
        => fixture.IntegrationTestWebApplicationFactory.Services.CreateScope();

    [Fact]
    public async Task Insurance_total_EF_summary_path_matches_Dapper_read_path()
    {
        var ct = TestContext.Current.CancellationToken;

        // ── Arrange: a non-block appraisal with a building (one insurable + one non-insurable
        //    depreciation row) and a condo carrying a building-insurance price. ──
        Guid appraisalId;
        using (var scope = CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppraisalDbContext>();

            var appraisal = AppraisalAggregate.Create(Guid.NewGuid(), "New", "Normal", DateTime.Now);
            appraisal.SetAppraisalNumber($"INS-{Guid.NewGuid():N}"[..18]);
            // CompletedAt has a private setter and no domain path sets it here; the schema is
            // permissive but we mirror the proven appraisal-seed helper for safety.
            typeof(AppraisalAggregate).GetProperty(nameof(AppraisalAggregate.CompletedAt))!
                .SetValue(appraisal, DateTime.Now);

            var building = appraisal.AddBuildingProperty();
            // Insurable structure — counts toward the total.
            building.BuildingDetail!.AddDepreciationDetail(
                "Gross", isBuilding: true, priceAfterDepreciation: 700_000m);
            // Non-building row (e.g. fence / pool) — MUST be excluded by BOTH paths.
            building.BuildingDetail!.AddDepreciationDetail(
                "Gross", isBuilding: false, priceAfterDepreciation: 999_999m);

            var condo = appraisal.AddCondoProperty();
            condo.CondoDetail!.Update(
                ownerName: "Test Owner", // required NOT NULL by DB schema
                address: Address.Create("Sub", "Dist", "Prov"),
                landOffice: "LO");
            // BuildingInsurancePrice is server-derived (private setter); set it directly for the fixture.
            typeof(CondoAppraisalDetail).GetProperty(nameof(CondoAppraisalDetail.BuildingInsurancePrice))!
                .SetValue(condo.CondoDetail, 300_000m);

            db.Appraisals.Add(appraisal);
            await db.SaveChangesAsync(ct);
            appraisalId = appraisal.Id;
        }

        // Building-insurable 700k + condo 300k; the non-building 999_999 must be excluded.
        const decimal expected = 700_000m + 300_000m;

        // ── Act: EF write path — RecomputeAsync stamps ValuationAnalyses.InsuranceValue. ──
        decimal efInsurance;
        using (var scope = CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppraisalDbContext>();
            var summaryService = scope.ServiceProvider.GetRequiredService<AppraisalValuationSummaryService>();

            // Callers load the properties through the repository; RecomputeAsync reuses them.
            await scope.ServiceProvider.GetRequiredService<IAppraisalRepository>()
                .GetByIdWithPropertiesAsync(appraisalId, ct);
            await summaryService.RecomputeAsync(appraisalId, ct);
            await db.SaveChangesAsync(ct);

            var row = await db.ValuationAnalyses.AsNoTracking()
                .FirstAsync(v => v.AppraisalId == appraisalId, ct);
            efInsurance = row.InsuranceValue ?? 0m;
        }

        // ── Act: Dapper read path. ──
        decimal dapperInsurance;
        using (var scope = CreateScope())
        {
            var sqlFactory = scope.ServiceProvider.GetRequiredService<ISqlConnectionFactory>();
            dapperInsurance = await BuildingInsuranceCalculator.ComputeAsync(sqlFactory, appraisalId);
        }

        // ── Assert: both paths agree with each other and with the expected total (IsBuilding filter applied). ──
        Assert.Equal(expected, efInsurance);
        Assert.Equal(expected, dapperInsurance);
        Assert.Equal(efInsurance, dapperInsurance);

        // No machinery on this appraisal: no machinery figure on either path.
        using (var scope = CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppraisalDbContext>();
            Assert.Null((await db.ValuationAnalyses.AsNoTracking()
                .FirstAsync(v => v.AppraisalId == appraisalId, ct)).MachineryInsuranceValue);
            Assert.Null(await MachineryInsuranceCalculator.ComputeAsync(
                scope.ServiceProvider.GetRequiredService<ISqlConnectionFactory>(), appraisalId));
        }
    }

    [Fact]
    public async Task Building_insurance_uses_the_stored_value_typed_or_computed_on_both_paths()
    {
        var ct = TestContext.Current.CancellationToken;

        Guid appraisalId;
        using (var scope = CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppraisalDbContext>();

            var appraisal = AppraisalAggregate.Create(Guid.NewGuid(), "New", "Normal", DateTime.Now);
            appraisal.SetAppraisalNumber($"INS-{Guid.NewGuid():N}"[..18]);

            // Keyed coverage wins over the depreciated value (700k here).
            var keyed = appraisal.AddBuildingProperty();
            keyed.BuildingDetail!.Update(ownerName: "Test Owner", buildingInsurancePrice: 400_000m);
            keyed.BuildingDetail.AddDepreciationDetail("Gross", isBuilding: true, priceAfterDepreciation: 700_000m);

            // Nothing typed: the save path stores the value computed from the IsBuilding rows, rounded to 1,000.
            var derived = appraisal.AddBuildingProperty();
            derived.BuildingDetail!.Update(ownerName: "Test Owner");
            derived.BuildingDetail.AddDepreciationDetail("Gross", isBuilding: true, priceAfterDepreciation: 250_400m);
            derived.BuildingDetail.ResolveDerivedValues();

            db.Appraisals.Add(appraisal);
            await db.SaveChangesAsync(ct);
            appraisalId = appraisal.Id;
        }

        const decimal expected = 400_000m + 250_000m;

        using (var scope = CreateScope())
        {
            var saved = await scope.ServiceProvider.GetRequiredService<IAppraisalRepository>()
                .GetByIdWithPropertiesAsync(appraisalId, ct);
            Assert.Contains(saved!.Properties, p => p.BuildingDetail!.BuildingInsurancePrice == 400_000m);
            Assert.Contains(saved.Properties, p => p.BuildingDetail!.BuildingInsurancePrice == 250_000m);
        }

        decimal efInsurance;
        using (var scope = CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppraisalDbContext>();
            await scope.ServiceProvider.GetRequiredService<IAppraisalRepository>()
                .GetByIdWithPropertiesAsync(appraisalId, ct);
            await scope.ServiceProvider.GetRequiredService<AppraisalValuationSummaryService>()
                .RecomputeAsync(appraisalId, ct);
            await db.SaveChangesAsync(ct);
            efInsurance = (await db.ValuationAnalyses.AsNoTracking()
                .FirstAsync(v => v.AppraisalId == appraisalId, ct)).InsuranceValue ?? 0m;
        }

        decimal dapperInsurance;
        using (var scope = CreateScope())
            dapperInsurance = await BuildingInsuranceCalculator.ComputeAsync(
                scope.ServiceProvider.GetRequiredService<ISqlConnectionFactory>(), appraisalId);

        Assert.Equal(expected, efInsurance);
        Assert.Equal(expected, dapperInsurance);
    }

    [Fact]
    public async Task Machinery_insurance_is_its_own_figure_and_agrees_on_both_paths_while_InsuranceValue_stays_building_and_condo()
    {
        var ct = TestContext.Current.CancellationToken;

        Guid appraisalId;
        using (var scope = CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppraisalDbContext>();

            var appraisal = AppraisalAggregate.Create(Guid.NewGuid(), "New", "Normal", DateTime.Now);
            appraisal.SetAppraisalNumber($"INS-{Guid.NewGuid():N}"[..18]);

            var building = appraisal.AddBuildingProperty();
            building.BuildingDetail!.Update(ownerName: "Test Owner", buildingInsurancePrice: 400_000m);

            var condo = appraisal.AddCondoProperty();
            condo.CondoDetail!.Update(
                ownerName: "Test Owner", address: Address.Create("Sub", "Dist", "Prov"), landOffice: "LO");
            typeof(CondoAppraisalDetail).GetProperty(nameof(CondoAppraisalDetail.BuildingInsurancePrice))!
                .SetValue(condo.CondoDetail, 300_000m);

            var a1 = appraisal.AddMachineryProperty();
            var a2 = appraisal.AddMachineryProperty();
            var b = appraisal.AddMachineryProperty();
            var c = appraisal.AddMachineryProperty();
            var v = appraisal.AddVehicleProperty();
            var groupA = appraisal.CreateGroup("A");
            var groupB = appraisal.CreateGroup("B");
            var groupC = appraisal.CreateGroup("C");
            var groupV = appraisal.CreateGroup("V");
            db.Appraisals.Add(appraisal);
            await db.SaveChangesAsync(ct);
            appraisal.AddPropertyToGroup(groupA.Id, a1.Id);
            appraisal.AddPropertyToGroup(groupA.Id, a2.Id);
            appraisal.AddPropertyToGroup(groupB.Id, b.Id);
            appraisal.AddPropertyToGroup(groupC.Id, c.Id);
            appraisal.AddPropertyToGroup(groupV.Id, v.Id);

            // A: selected machinery cost method. One machine typed 900 (FMV 1,000), one not typed (FMV 2,000).
            var paA = PricingAnalysis.CreateForPropertyGroup(groupA.Id);
            var approachA = paA.AddApproach("Cost");
            var methodA = approachA.AddMethod("MachineryCost");
            methodA.AddMachineCostItem(a1.Id, 1).SetFairMarketValue(1_000m);
            methodA.MachineCostItems[0].SetInsuranceValue(900m);
            methodA.AddMachineCostItem(a2.Id, 2).SetFairMarketValue(2_000m);
            paA.SelectMethod(methodA.Id);
            paA.SelectApproach(approachA.Id);
            paA.SetFinalValues(3_000m);

            // B: no machinery cost method: insured at the group's appraisal value (7,000).
            var paB = PricingAnalysis.CreateForPropertyGroup(groupB.Id);
            paB.AddApproach("Market").AddMethod("WQS");
            paB.SetFinalValues(7_000m);

            // C: a machinery cost method that is NOT selected must not count; the group value (4,000) does.
            var paC = PricingAnalysis.CreateForPropertyGroup(groupC.Id);
            var methodC = paC.AddApproach("Cost").AddMethod("MachineryCost");
            methodC.AddMachineCostItem(c.Id, 1).SetFairMarketValue(1_111m);
            methodC.MachineCostItems[0].SetInsuranceValue(2_222m);
            paC.SetFinalValues(4_000m);

            // V: a vehicle group sits next to the machinery ones (the machine form prints it): its group value, 5,000.
            var paV = PricingAnalysis.CreateForPropertyGroup(groupV.Id);
            paV.AddApproach("Market").AddMethod("WQS");
            paV.SetFinalValues(5_000m);

            db.PricingAnalyses.AddRange(paA, paB, paC, paV);
            await db.SaveChangesAsync(ct);
            appraisalId = appraisal.Id;
        }

        const decimal buildingAndCondo = 400_000m + 300_000m;
        // A: typed 900 + FMV 2,000; B: group value 7,000; C: unselected cost method -> group value 4,000.
        const decimal machinery = (900m + 2_000m) + 7_000m + 4_000m + 5_000m; // + V

        decimal efInsurance;
        decimal? efMachinery;
        using (var scope = CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppraisalDbContext>();
            await scope.ServiceProvider.GetRequiredService<IAppraisalRepository>()
                .GetByIdWithPropertiesAsync(appraisalId, ct);
            await scope.ServiceProvider.GetRequiredService<AppraisalValuationSummaryService>()
                .RecomputeAsync(appraisalId, ct);
            await db.SaveChangesAsync(ct);
            var row = await db.ValuationAnalyses.AsNoTracking().FirstAsync(v => v.AppraisalId == appraisalId, ct);
            efInsurance = row.InsuranceValue ?? 0m;
            efMachinery = row.MachineryInsuranceValue;
        }

        decimal dapperInsurance;
        decimal? dapperMachinery;
        using (var scope = CreateScope())
        {
            var sql = scope.ServiceProvider.GetRequiredService<ISqlConnectionFactory>();
            dapperInsurance = await BuildingInsuranceCalculator.ComputeAsync(sql, appraisalId);
            dapperMachinery = await MachineryInsuranceCalculator.ComputeAsync(sql, appraisalId);
        }

        // InsuranceValue is exactly what it was before machinery existed.
        Assert.Equal(buildingAndCondo, efInsurance);
        Assert.Equal(buildingAndCondo, dapperInsurance);
        Assert.Equal(machinery, efMachinery);
        Assert.Equal(machinery, dapperMachinery);
    }
}
