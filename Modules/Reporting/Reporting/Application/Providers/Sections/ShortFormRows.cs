using System.Data;
using Reporting.Application.Models;
using Reporting.Application.Models.Sections;

namespace Reporting.Application.Providers.Sections;

/// <summary>
/// The data side of the short form (ฉบับย่อ): loads the active TH option list of every group its checkbox pages print (once per
/// render, one query) and turns each property's stored codes into the rows of boxes the short partials read
/// (<c>ShortRows</c> on the land, building, floor, condo and machine rows).
/// </summary>
internal static class ShortFormRows
{
    internal static readonly string[] LandGroups =
    [
        "Location", "Environment", "UrbanPlanningColor", "TypeOfUrbanPlanning", "AnticipationOfProsperity", "DevelopmentSuitability", "LandUse",
        "RoadSurface", "LandEntranceExit", "LandAccessibility", "Transportation", "PublicUtility", "Pollution", "CheckBy", "BoundaryMarker",
        "DocumentValidation", "Eviction", "LandShape", "PlotLocation", "Landfill"
    ];

    internal static readonly string[] BuildingGroups =
    [
        "BuildingCondition", "BuildingStyle", "BuildingMaterial", "BuildingMaintenance", "Decoration", "ConstructionType", "GeneralStructure",
        "RoofFrame", "Roof", "Ceiling", "Exterior", "Interior", "Door", "Window", "Sanitary", "BuildingSystem", "Utilization"
    ];

    internal static readonly string[] FloorGroups = ["FloorType", "FloorStructure", "FloorSurface"];

    internal static readonly string[] CondoGroups =
    [
        "Environment", "UrbanPlanningColor", "TypeOfUrbanPlanning", "LandUse", "Transportation", "PublicUtility", "Pollution", "DocumentValidation",
        "RoadSurface", "LandEntranceExit", "BuildingForm", "ConstructionMaterials", "Roof", "Facilities", "RoomLayout", "BuildingCondition",
        "Decoration", "GroundFlooringMaterials", "UpperFlooringMaterials", "BathroomFlooringMaterials"
    ];

    internal static readonly string[] MachineGroups = ["ConditionUse"];

    /// <summary>The market-demand level has no parameter group: its four options are fixed in the form and in the summary report (BuildMarketDemandConditions).</summary>
    internal static readonly IReadOnlyList<ParamOption> MarketDemandLevels =
        [new("01", "สูง", 1), new("02", "ปานกลาง", 2), new("03", "ต่ำ", 3), new("99", "อื่นๆ", 99)];

    private static readonly string[] AllGroups = LandGroups.Concat(BuildingGroups).Concat(FloorGroups).Concat(CondoGroups).Concat(MachineGroups).Distinct().ToArray();

    /// <summary>The active TH options of every group the short pages print, by group name.</summary>
    public static async Task<IReadOnlyDictionary<string, IReadOnlyList<ParamOption>>> LoadOptionsAsync(IDbConnection connection, CancellationToken ct)
    {
        var rows = await connection.QueryAsync<OptionRow>(new CommandDefinition(
            "SELECT [Group], [Code], [Description], [SeqNo] FROM parameter.Parameters WHERE [Language] = 'TH' AND IsActive = 1 AND [Group] IN @Groups",
            new { Groups = AllGroups }, cancellationToken: ct));

        return rows
            .Where(r => !string.IsNullOrWhiteSpace(r.Group) && !string.IsNullOrWhiteSpace(r.Code))
            .GroupBy(r => r.Group!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ParamOption>)g.Select(r => new ParamOption(r.Code!.Trim(), r.Description?.Trim() ?? r.Code.Trim(), r.SeqNo)).ToList(),
                StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Fills <c>ShortRows</c> on every land, building (and its floors), the condo and each machine of the model.</summary>
    public static void Apply(AppraisalSummaryModel model, IReadOnlyDictionary<string, IReadOnlyList<ParamOption>> options)
    {
        foreach (var land in model.AllLands)
            land.ShortRows = CheckboxRows.BuildAll(LandGroups, options, land.Choices);

        foreach (var building in model.AllBuildings)
        {
            building.ShortRows = CheckboxRows.BuildAll(BuildingGroups, options, building.Choices);
            foreach (var floor in building.Floors)
                floor.ShortRows = CheckboxRows.BuildAll(FloorGroups, options, floor.Choices);
        }

        // The title check is one row for all lands (as the full book's 2.1 narrative is): a code ticked on any title of any land.
        model.ShortRows = new Dictionary<string, CheckGroup>
        {
            ["LandDocumentValidation"] = CheckboxRows.Build(options.GetValueOrDefault("DocumentValidation"),
                StoredChoice.Union(model.AllLands.Select(l => l.Choices.GetValueOrDefault("DocumentValidation") ?? StoredChoice.None)))
        };

        if (model.CondoSection is { } condo)
            condo.ShortRows = CheckboxRows.BuildAll(CondoGroups, options, condo.Choices);

        if (model.MachineSection is { } machine)
        {
            machine.ShortRows = new Dictionary<string, CheckGroup> { ["MarketDemandLevel"] = CheckboxRows.Build(MarketDemandLevels, machine.MarketDemandLevel) };
            foreach (var m in machine.Machines)
                m.ShortRows = CheckboxRows.BuildAll(MachineGroups, options, m.Choices);
        }
    }

    private sealed class OptionRow
    {
        public string? Group { get; init; }
        public string? Code { get; init; }
        public string? Description { get; init; }
        public int SeqNo { get; init; }
    }
}
