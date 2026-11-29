using Appraisal.Application.Services;
using Appraisal.Domain.Appraisals;
using Appraisal.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shared.Configuration;
using Shared.Data;
using Shared.Data.Interceptors;
using Shared.Data.Outbox;
using Shared.Identity;
using Shared.Time;
using AppraisalAggregate = Appraisal.Domain.Appraisals.Appraisal;

namespace Appraisal.Tests.Application.Services;

/// <summary>
/// RecomputeAsync runs BEFORE the save (from AppraisalFinalValuesChangedEvent), so the machinery insurance it writes must be built from the
/// unit of work's own cost items: an Added item is not in the database yet, a Deleted one still is.
/// </summary>
public class MachineryInsuranceRecomputeTests
{
    private readonly AppraisalDbContext _db;
    private readonly AppraisalAggregate _appraisal = AppraisalAggregate.Create(Guid.NewGuid(), "Initial", "Normal", DateTime.Now);
    private readonly PricingAnalysisMethod _method;
    private readonly List<(Guid Property, MachineCostItem Item)> _saved = [];

    public MachineryInsuranceRecomputeTests()
    {
        var clock = Substitute.For<IDateTimeProvider>();
        clock.ApplicationNow.Returns(new DateTime(2026, 11, 29, 10, 0, 0));
        var user = Substitute.For<ICurrentUserService>();
        user.UserCode.Returns("EMP042");
        _db = new AppraisalDbContext(new DbContextOptionsBuilder<AppraisalDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(new AuditableEntityInterceptor(clock, user))
            .Options);

        // one machinery group (MAC) with a selected machinery cost method holding one saved machine worth 1,000
        // saved step by step: the entities' ids are generated when EF first tracks them
        _db.Appraisals.Add(_appraisal);
        _db.SaveChanges();
        var machine = _appraisal.AddProperty("MAC");
        var group = _appraisal.CreateGroup("Group 1");
        _db.SaveChanges();
        _appraisal.AddPropertyToGroup(group.Id, machine.Id);
        _db.SaveChanges();

        var pa = PricingAnalysis.CreateForPropertyGroup(group.Id);
        var approach = pa.AddApproach("Cost");
        _method = approach.AddMethod("MachineryCost");
        pa.SelectMethod(_method.Id);
        pa.SelectApproach(approach.Id);
        _saved.Add((machine.Id, AddMachine(machine.Id, 1_000m)));
        _db.PricingAnalyses.Add(pa);
        // a stored force-sale override, so the rate resolver needs no database (this test is about the insurance column)
        var row = ValuationAnalysis.Create(_appraisal.Id, "Cost", DateTime.Now);
        row.SetForceSaleRate(70m);
        _db.ValuationAnalyses.Add(row);
        _db.SaveChanges();
    }

    private MachineCostItem AddMachine(Guid propertyId, decimal fmv)
    {
        var item = _method.AddMachineCostItem(propertyId, 1);
        item.SetFairMarketValue(fmv);
        return item;
    }

    private async Task<decimal?> RecomputeAsync()
    {
        _db.Entry(_appraisal).Collection(a => a.Properties).Load();   // the callers load the properties first
        var service = new AppraisalValuationSummaryService(
            _db, Substitute.For<IIntegrationEventOutbox>(), Substitute.For<IDateTimeProvider>(),
            new ForceSaleRateResolver(Substitute.For<ISqlConnectionFactory>(), Substitute.For<ISystemConfigurationReader>(), Substitute.For<ILogger<ForceSaleRateResolver>>()),
            Substitute.For<ILogger<AppraisalValuationSummaryService>>());
        await service.RecomputeAsync(_appraisal.Id, CancellationToken.None, appraisal: _appraisal, isBlock: false);
        return _db.ValuationAnalyses.Local.Single().MachineryInsuranceValue;
    }

    [Fact]
    public async Task A_machine_added_in_this_unit_of_work_counts_before_it_is_saved()
    {
        AddMachine(Guid.NewGuid(), 2_500m);   // Added, not in the database yet

        Assert.Equal(3_500m, await RecomputeAsync());   // the saved 1,000 + the new 2,500 (before the fix: 1,000)
    }

    [Fact]
    public async Task A_machine_deleted_in_this_unit_of_work_drops_out_before_it_is_saved()
    {
        AddMachine(Guid.NewGuid(), 2_500m);
        await _db.SaveChangesAsync();

        _method.RemoveMachineCostItem(_saved[0].Item.Id);   // Deleted, its row still in the database

        Assert.Equal(2_500m, await RecomputeAsync());   // only the other machine (before the fix: 3,500)
    }
}
