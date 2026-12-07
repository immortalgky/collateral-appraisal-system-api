using Shared.Time;

namespace Appraisal.Application.Features.BlockUnitMaintenance;

/// <summary>
/// Persists planned unit changes: the override rows, the sale status on <c>appraisal.ProjectUnits</c>
/// (through <see cref="ProjectUnit.SetSaleInfo"/>) and one history row per changed field.
/// Runs inside the caller's transactional command, so nothing is saved here.
/// </summary>
public class BlockUnitChangeWriter(
    AppraisalDbContext dbContext,
    ICurrentUserService currentUser,
    IDateTimeProvider clock)
{
    public const string SourceScreen = "Screen";
    public const string SourceUpload = "Upload";
    public const string SourceClear = "Clear";

    public async Task WriteAsync(
        Guid appraisalId, IReadOnlyList<UnitPlan> plans, string source, CancellationToken cancellationToken)
    {
        if (plans.Count == 0) return;

        var ids = plans.Select(p => p.Unit.ProjectUnitId).ToList();
        var units = await dbContext.ProjectUnits
            .Where(u => ids.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, cancellationToken);
        var overrides = await dbContext.ProjectUnitOverrides
            .Where(o => ids.Contains(o.ProjectUnitId))
            .ToDictionaryAsync(o => o.ProjectUnitId, cancellationToken);

        var changedBy = currentUser.UserCode ?? currentUser.Username ?? "anonymous";
        var changedOn = clock.ApplicationNow;

        foreach (var plan in plans)
        {
            var unitId = plan.Unit.ProjectUnitId;

            if (plan.OverrideChanged)
            {
                overrides.TryGetValue(unitId, out var row);
                if (plan.NewOverride == UnitValues.Empty)
                {
                    if (row is not null) dbContext.ProjectUnitOverrides.Remove(row);
                }
                else
                {
                    if (row is null)
                    {
                        row = ProjectUnitOverride.Create(unitId);
                        dbContext.ProjectUnitOverrides.Add(row);
                    }

                    var o = plan.NewOverride;
                    row.Replace(o.ProjectName, o.RoomNumber, o.CondoRegistrationNumber, o.FloorNumber, o.UsableArea,
                        o.BuildingNumber, o.BuildingRegisterNumber, o.BuildingNumberOfFloors,
                        o.PlotNumber, o.HouseNumber, o.LandArea, o.NumberOfFloors);
                }
            }

            if (plan.SaleChanged)
            {
                var sale = plan.NewSale;
                var method = sale.PurchaseBy is null ? (UnitPurchaseMethod?)null : Enum.Parse<UnitPurchaseMethod>(sale.PurchaseBy);
                units[unitId].SetSaleInfo(sale.IsSold, method, sale.LoanBankName);
            }

            foreach (var change in plan.Changes)
                dbContext.ProjectUnitChangeHistories.Add(ProjectUnitChangeHistory.Create(
                    appraisalId, unitId, change.Field, change.From, change.To, source, changedBy, changedOn));
        }
    }
}
