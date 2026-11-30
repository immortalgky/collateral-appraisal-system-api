using Appraisal.Application.Services;
using Appraisal.Domain.Appraisals;
using Appraisal.Infrastructure;
using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reporting.Application.Models;
using Reporting.Application.Services;
using AppraisalAggregate = Appraisal.Domain.Appraisals.Appraisal;

namespace Integration.Appraisal.Integration.Tests;

/// <summary>
/// On a mixed appraisal the machine form prints ValuationAnalyses.MachineryInsuranceValue (else, on a row without
/// it, the machine appraisal value) while the other forms keep printing InsuranceValue (buildings + condos).
/// </summary>
[Collection("Integration")]
public class MachineryInsuranceReportingTests(IntegrationTestFixture fixture)
{
    private IServiceScope CreateScope()
        => fixture.IntegrationTestWebApplicationFactory.Services.CreateScope();

    // building 400,000 + condo 300,000; machinery A (typed 900 + FMV 2,000), B (group value 7,000), C (unselected cost method, group value 4,000)
    private const decimal BuildingAndCondo = 700_000m;
    private const decimal Machinery = 900m + 2_000m + 7_000m + 4_000m + 5_000m;

    private async Task<Guid> SeedAsync(CancellationToken ct)
    {
        using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppraisalDbContext>();

        var appraisal = AppraisalAggregate.Create(Guid.NewGuid(), "New", "Normal", DateTime.Now);
        appraisal.SetAppraisalNumber($"MIR-{Guid.NewGuid():N}"[..18]);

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

        var paA = PricingAnalysis.CreateForPropertyGroup(groupA.Id);
        var approachA = paA.AddApproach("Cost");
        var methodA = approachA.AddMethod("MachineryCost");
        methodA.AddMachineCostItem(a1.Id, 1).SetFairMarketValue(1_000m);
        methodA.MachineCostItems[0].SetInsuranceValue(900m);
        methodA.AddMachineCostItem(a2.Id, 2).SetFairMarketValue(2_000m);
        paA.SelectMethod(methodA.Id);
        paA.SelectApproach(approachA.Id);
        paA.SetFinalValues(3_000m);

        var paB = PricingAnalysis.CreateForPropertyGroup(groupB.Id);
        paB.AddApproach("Market").AddMethod("WQS");
        paB.SetFinalValues(7_000m);

        var paC = PricingAnalysis.CreateForPropertyGroup(groupC.Id);
        var methodC = paC.AddApproach("Cost").AddMethod("MachineryCost");
        methodC.AddMachineCostItem(c.Id, 1).SetFairMarketValue(1_111m);
        methodC.MachineCostItems[0].SetInsuranceValue(2_222m);
        paC.SetFinalValues(4_000m);

        // V: a vehicle group, which the machine form prints too: its group value (5,000).
        var paV = PricingAnalysis.CreateForPropertyGroup(groupV.Id);
        paV.AddApproach("Market").AddMethod("WQS");
        paV.SetFinalValues(5_000m);

        db.PricingAnalyses.AddRange(paA, paB, paC, paV);
        await db.SaveChangesAsync(ct);

        // ValuationAnalyses as the app writes it on a pricing save.
        await scope.ServiceProvider.GetRequiredService<IAppraisalRepository>()
            .GetByIdWithPropertiesAsync(appraisal.Id, ct);
        await scope.ServiceProvider.GetRequiredService<AppraisalValuationSummaryService>()
            .RecomputeAsync(appraisal.Id, ct);
        await db.SaveChangesAsync(ct);
        return appraisal.Id;
    }

    private async Task<decimal?> CoverageAsync(string reportKey, Guid appraisalId, CancellationToken ct)
    {
        using var scope = CreateScope();
        var provider = scope.ServiceProvider.GetServices<IReportDataProvider>().Single(p => p.ReportTypeKey == reportKey);
        var model = (AppraisalSummaryModel)await provider.GetModelAsync(appraisalId.ToString(), ct);
        return model.BuildingCoverageAmount;
    }

    [Theory]
    [InlineData(true)]   // saved with MachineryInsuranceValue
    [InlineData(false)]  // old row: MachineryInsuranceValue is null
    public async Task Machinery_lines_read_MachineryInsuranceValue_else_the_machine_appraisal_value_and_building_lines_stay_building_and_condo(bool hasMachineryValue)
    {
        var ct = TestContext.Current.CancellationToken;
        var appraisalId = await SeedAsync(ct);

        using (var scope = CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppraisalDbContext>();
            var row = await db.ValuationAnalyses.AsNoTracking().FirstAsync(v => v.AppraisalId == appraisalId, ct);
            Assert.Equal(BuildingAndCondo, row.InsuranceValue);
            Assert.Equal(Machinery, row.MachineryInsuranceValue);
            if (!hasMachineryValue)
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE appraisal.ValuationAnalyses SET MachineryInsuranceValue = NULL WHERE AppraisalId = {appraisalId}", ct);
        }

        Assert.Equal(BuildingAndCondo, await CoverageAsync("appraisal-summary-land-building", appraisalId, ct));
        Assert.Equal(BuildingAndCondo, await CoverageAsync("appraisal-summary-condo", appraisalId, ct));
        // Fallback = Σ group appraisal values (A 3,000 + B 7,000 + C 4,000 + V 5,000), what the book printed before.
        Assert.Equal(hasMachineryValue ? Machinery : 19_000m, await CoverageAsync("appraisal-summary-machine", appraisalId, ct));
    }
}
