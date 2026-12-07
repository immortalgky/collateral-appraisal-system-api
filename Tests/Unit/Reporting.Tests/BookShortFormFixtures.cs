using Reporting.Application.Models;
using Reporting.Application.Models.Sections;
using Reporting.Application.Providers.Sections;

namespace Reporting.Tests;

/// <summary>Fictional land-building, condo and machinery books for the short-form render tests.</summary>
internal static class BookShortFormFixtures
{
    public static LandSection Land(bool? flood = false, string? floodRemark = null, string docCheck = "01", bool? pollution = false) => new()
    {
        GroupNumber = 1, LandOffice = "สำนักงานที่ดินจังหวัดสมุทรปราการ", SubDistrict = "บางจาก", District = "พระประแดง", Province = "สมุทรปราการ",
        Latitude = 13.64021m, Longitude = 100.53487m, DistanceFromMainRoad = 180m,
        LandZoneType = "ในเขตเทศบาล", EnvironmentType = "ย่านที่อยู่อาศัยหนาแน่นน้อย", UrbanPlanningColor = "สีเหลือง", UrbanPlanningType = "ย่านที่อยู่อาศัยหนาแน่นปานกลาง",
        PropertyAnticipationType = "ปานกลาง", LandUseType = "ที่อยู่อาศัย", RoadPassInFrontOfLand = "ถนนสุขสวัสดิ์", RoadSurfaceType = "ลาดยาง", NumberOfLanes = 2,
        CarriagewayWidth = 7m, RightOfWayWidth = 20m, RoadFrontage = 32m, NumberOfSidesFacingRoad = 1, LandEntranceExitType = "ทางสาธารณประโยชน์",
        TransportationAccessType = "รถยนต์ส่วนตัว", PublicUtilityType = "ไฟฟ้า, ประปา", HasFloodProblem = flood, FloodProblemRemark = floodRemark, HasPollutionProblem = pollution, HasOtherEnvironmentProblem = false,
        IsLandLocationVerified = true, CheckedFrom = "แผนที่", BoundaryMarker = "พบหลักเขต", LandDescription = "สี่เหลี่ยมผืนผ้า", PlotLocationType = "ติดถนนเมน",
        Choices = new Dictionary<string, StoredChoice>
        {
            ["Location"] = StoredChoice.Of("02"), ["Environment"] = StoredChoice.Of("[\"03\",\"99\"]", "ย่านจำลอง"), ["UrbanPlanningColor"] = StoredChoice.Of("03"),
            ["TypeOfUrbanPlanning"] = StoredChoice.Of("02"), ["AnticipationOfProsperity"] = StoredChoice.Of("02"), ["LandUse"] = StoredChoice.Of("01"),
            ["RoadSurface"] = StoredChoice.Of("02"), ["LandEntranceExit"] = StoredChoice.Of("01"), ["Transportation"] = StoredChoice.Of("[\"01\",\"02\"]"),
            ["PublicUtility"] = StoredChoice.Of("[\"01\",\"02\"]"), ["CheckBy"] = StoredChoice.Of("01"), ["LandShape"] = StoredChoice.Of("02"), ["PlotLocation"] = StoredChoice.Of("03"),
            ["Landfill"] = StoredChoice.Of("03"), ["Eviction"] = StoredChoice.Of("02"), ["BoundaryMarker"] = StoredChoice.Of("01"), ["DocumentValidation"] = StoredChoice.Of(docCheck), ["Pollution"] = StoredChoice.Of("02"),
        },
        LandFill = "ถมบางส่วน", LandFillPercent = 60m, SoilLevel = 0.3m, PondArea = 25m, PondDepth = 2.5m, LandDescriptionText = "ที่ดินรูปสี่เหลี่ยมผืนผ้า",
        IsInExpropriationLine = false, IsForestBoundary = false, EvictionType = "ตกเป็นทางภาระจำยอม", TotalRai = 0, TotalNgan = 2, TotalSquareWa = 12.5m, TotalAreaInWa = 212.5m,
        Boundaries = [new LandBoundaryRow { Direction = "ทิศเหนือ", Adjacent = "ที่ดินเอกชน", Distance = 32m }, new LandBoundaryRow { Direction = "ทิศใต้", Adjacent = "ถนนสุขสวัสดิ์", Distance = 32m }],
        Titles =
        [
            new LandTitleRow { Sequence = 1, TitleTypeDisplay = "โฉนดที่ดิน", TitleNumber = "48215", LandParcelNumber = "312", SurveyNumber = "7421", AreaNgan = 1, AreaSquareWa = 50m, OwnerName = "นายพิชัย รุ่งเรืองกิจ", GovernmentPrice = 2700000m, GovernmentPricePerSqWa = 18000m, DocumentValidationResult = "01" },
            new LandTitleRow { Sequence = 2, TitleTypeDisplay = "โฉนดที่ดิน", TitleNumber = "48216", LandParcelNumber = "313", SurveyNumber = "7422", AreaSquareWa = 62.5m, OwnerName = "นายพิชัย รุ่งเรืองกิจ", GovernmentPrice = 1125000m, GovernmentPricePerSqWa = 18000m, DocumentValidationResult = "01" }
        ]
    };

    public static BuildingSection Building() => new()
    {
        GroupNumber = 1, HouseNumber = "88/17", BuildingTypeText = "บ้านเดี่ยว", NumberOfFloors = 2, OwnerName = "นายพิชัย รุ่งเรืองกิจ", BuiltOnTitleNumber = "48215", UsableArea = 215m,
        SizeText = "12.5 x 9", SpaceDivision = "ชั้นล่าง: ห้องรับแขก", BuildingAge = 12, BuildingCondition = "ปานกลาง", Maintenance = "ปานกลาง", MaterialQuality = "ปานกลาง", BuildingForm = "ดี",
        Utilization = "ที่อยู่อาศัย", MainStructure = "คอนกรีตเสริมเหล็ก", RoofFrame = "เหล็ก", RoofMaterial = "กระเบื้อง", Wall = "ก่ออิฐฉาบปูน", Ceiling = "ยิปซัม", Painting = "ตกแต่งบางส่วน", Decoration = "ปลูกสร้างเอง",
        BuildingWidth = 12.5m, BuildingLength = 9m,
        Choices = new Dictionary<string, StoredChoice>
        {
            ["BuildingCondition"] = StoredChoice.Of("02"), ["BuildingStyle"] = StoredChoice.Of("02"), ["BuildingMaterial"] = StoredChoice.Of("03"),
            ["BuildingMaintenance"] = StoredChoice.Of("02"), ["Decoration"] = StoredChoice.Of("02"), ["ConstructionType"] = StoredChoice.Of("02"),
            ["GeneralStructure"] = StoredChoice.Of("01"), ["Roof"] = StoredChoice.Of("02"), ["Door"] = StoredChoice.Of("[\"01\",\"03\"]"), ["Utilization"] = StoredChoice.Of("01"),
        },
        Door = "ไม้", Window = "อลูมิเนียม", Sanitary = "ชักโครก", BuildingSystems = "ไฟฟ้า",
        Floors = [new BuildingFloorRow { FromFloor = 1, ToFloor = 1, FloorType = "พื้นปกติ", FloorStructure = "คอนกรีต", FloorSurface = "กระเบื้อง",
            Choices = new Dictionary<string, StoredChoice> { ["FloorType"] = StoredChoice.Of("01"), ["FloorStructure"] = StoredChoice.Of("01"), ["FloorSurface"] = StoredChoice.Of("02") } }]
    };

    public static AppraisalSummaryModel LandBuildingBook(string? format = null, bool? flood = false, string? floodRemark = null, bool? pollution = false) => new()
    {
        BodyType = "standard", BookFormat = format,
        PropertyGroups = [new PropertyGroupDetail { GroupNumber = 1, Lands = [Land(flood, floodRemark, pollution: pollution)], Buildings = [Building()] }]
    };

    /// <summary>One group with two lands, the second one's deed check not matching.</summary>
    public static AppraisalSummaryModel TwoLandBook() => new()
    {
        BodyType = "standard",
        PropertyGroups = [new PropertyGroupDetail { GroupNumber = 0, Lands = [Land(), Land(docCheck: "02")] }]
    };

    public static CondoSection Condo() => new()
    {
        CondoName = "ซันไรส์ เรสซิเดนซ์", BuildingNumber = "A", RegistrationNumber = "245/2552", BuiltOnTitleNumber = "61870", SubDistrict = "พระโขนงเหนือ", District = "วัฒนา", Province = "กรุงเทพมหานคร",
        LocatedOnRoad = "ถนนสุขุมวิท", Soi = "สุขุมวิท 71", DistanceText = "450 เมตร", LandOffice = "สำนักงานที่ดินกรุงเทพมหานคร สาขาพระโขนง", DocumentValidationResult = "01", PositionCorrect = true,
        Latitude = 13.70612m, Longitude = 100.60154m, Environment = "ย่านพาณิชยกรรม", UrbanPlanningColor = "สีส้ม", LandType = "ย่านพาณิชยกรรม", Utilization = "ที่อยู่อาศัย", TransportationAccessType = "รถไฟฟ้า",
        PublicUtility = "ไฟฟ้า", HasFloodProblem = false, HasPollutionProblem = false, HasOtherEnvironmentProblem = false, BuildingAge = 8, BuildingHeightFloors = 24, BuildingForm = "ดี",
        ConstructionMaterial = "คอนกรีตเสริมเหล็ก", RoofType = "ดาดฟ้า", Facilities = "สระว่ายน้ำ", RoadSurfaceType = "ลาดยาง", NumberOfLanes = 4, CarriagewayWidth = 14m, RightOfWayWidth = 30m,
        EntryExitRights = "ทางสาธารณประโยชน์", RoomLayout = "1 ห้องนอน", BuildingCondition = "ปานกลาง", Decoration = "พร้อมอยู่", GroundFloorMaterial = "กระเบื้อง", UpperFloorMaterial = "ไม้ลามิเนต", BathroomFloorMaterial = "กระเบื้อง",
        Choices = new Dictionary<string, StoredChoice>
        {
            ["Environment"] = StoredChoice.Of("02"), ["UrbanPlanningColor"] = StoredChoice.Of("03"), ["LandUse"] = StoredChoice.Of("01"), ["Transportation"] = StoredChoice.Of("02"),
            ["PublicUtility"] = StoredChoice.Of("01"), ["DocumentValidation"] = StoredChoice.Of("02"), ["BuildingForm"] = StoredChoice.Of("02"), ["Facilities"] = StoredChoice.Of("[\"01\",\"03\"]"),
            ["RoomLayout"] = StoredChoice.Of("03"), ["Decoration"] = StoredChoice.Of("01"), ["GroundFlooringMaterials"] = StoredChoice.Of("99", "หินขัดจำลอง"),
        },
        IsInExpropriationLine = false, IsForestBoundary = false, UsableArea = 40.7m,
        Units = [new CondoUnitAreaRow { Sequence = 1, RoomNumber = "1205", FloorNumber = "12", OwnerName = "นางสาวกานดา ศรีสุข", InteriorArea = 36.5m, BalconyArea = 4.2m, TotalArea = 40.7m }],
        Valuation = new CondoValuationDetail { RegistrationPricePerSqm = 42000m, RegistrationAmount = 1709400m }
    };

    public static AppraisalSummaryModel CondoBook(string? format = null) => new() { BodyType = "condo", BookFormat = format, CondoSection = Condo() };

    public static AppraisalSummaryModel LandBuildingMachineBook(string? format = null)
    {
        var m = LandBuildingBook(format);
        m.MachineSection = new MachineSection
        {
            MarketDemandAvailable = true, MarketDemand = "เป็นเครื่องจักรมาตรฐาน", MarketDemandLevel = StoredChoice.Of("02"), Proprietor = "บริษัท เอ จำกัด", OwnerName = "บริษัท บี จำกัด", Obligation = "ไม่มี", MachineLocation = "เลขที่ 1 ต.ตัวอย่าง",
            Machines = [new MachineRow { Sequence = 1, Quantity = 1, MachineName = "เครื่องฉีด 160 ตัน", Model = "MA1600", YearOfManufacture = 2562, Choices = new Dictionary<string, StoredChoice> { ["ConditionUse"] = StoredChoice.Of("02") } }]
        };
        return m;
    }

    /// <summary>Four options per group (01 .. 03 and 99), labelled "{group} 01" ...: enough to see which box a stored code ticks.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<ParamOption>> Options()
    {
        var groups = new[] { "Location", "Environment", "UrbanPlanningColor", "TypeOfUrbanPlanning", "AnticipationOfProsperity", "DevelopmentSuitability", "LandUse", "RoadSurface", "LandEntranceExit",
            "LandAccessibility", "Transportation", "PublicUtility", "Pollution", "CheckBy", "BoundaryMarker", "DocumentValidation", "Eviction", "LandShape", "PlotLocation", "Landfill",
            "BuildingCondition", "BuildingStyle", "BuildingMaterial", "BuildingMaintenance", "Decoration", "ConstructionType", "GeneralStructure", "RoofFrame", "Roof", "Ceiling", "Exterior", "Interior",
            "Door", "Window", "Sanitary", "BuildingSystem", "Utilization", "FloorType", "FloorStructure", "FloorSurface", "BuildingForm", "ConstructionMaterials", "Facilities", "RoomLayout",
            "GroundFlooringMaterials", "UpperFlooringMaterials", "BathroomFlooringMaterials", "ConditionUse" };
        return groups.ToDictionary(g => g, g => (IReadOnlyList<ParamOption>)
            [new ParamOption("01", g + " 01", 1), new ParamOption("02", g + " 02", 2), new ParamOption("03", g + " 03", 3), new ParamOption("99", "Other", 99)]);
    }

    /// <summary>The books above with the short form's rows built the way the provider does, over <see cref="Options"/>.</summary>
    public static AppraisalSummaryModel Short(AppraisalSummaryModel model)
    {
        model.BookFormat = "short";
        ShortFormRows.Apply(model, Options());
        return model;
    }
}
