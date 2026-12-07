using Appraisal.Application.Features.BlockUnitMaintenance;
using ClosedXML.Excel;

namespace Appraisal.Tests.Application.Features.BlockUnitMaintenance;

/// <summary>
/// The rules behind block-unit maintenance: a value equal to the book is not an override, an empty
/// override has no row, the effective lookup key stays unique, and the Excel reads the same way.
/// </summary>
public class BlockUnitMaintenanceTests
{
    private static UnitValues CondoBook(string room, string floor = "5", string? reg = null) =>
        new("Project X", room, reg, floor, 35m, "A", "1/2567", 20, null, null, null, null);

    private static BlockUnitDto Condo(
        int seq, string room, string floor = "5", UnitValues? ov = null,
        bool sold = false, string? by = null, string? bank = null) =>
        new(Guid.NewGuid(), seq, "A", "M1", CondoBook(room, floor), ov ?? UnitValues.Empty, sold, by, bank);

    private static BlockUnitDto Plot(int seq, string plot, UnitValues? ov = null) =>
        new(Guid.NewGuid(), seq, null, null,
            new UnitValues("Village", null, null, null, 120m, null, null, null, plot, "9/" + seq, 50m, 2),
            ov ?? UnitValues.Empty, false, null, null);

    private static UnitEdit Edit(BlockUnitDto unit, UnitValues ov, UnitSale? sale = null, int? row = null) =>
        new(unit.ProjectUnitId, ov, sale, row);

    // ----- Normalisation -----

    [Fact]
    public void ValueEqualToBook_IsNotStoredAndChangesNothing()
    {
        var unit = Condo(1, "101");

        var plan = BlockUnitEditPlanner.Plan(true, [unit],
            [Edit(unit, UnitValues.Empty with { RoomNumber = "101", UsableArea = 35.00m, FloorNumber = " 5 " })]);

        Assert.Empty(plan.Errors);
        Assert.Empty(plan.Plans);
    }

    [Fact]
    public void DifferentValue_IsStoredAndOnlyThatFieldIsAnOverride()
    {
        var unit = Condo(1, "101");

        var plan = BlockUnitEditPlanner.Plan(true, [unit],
            [Edit(unit, UnitValues.Empty with { RoomNumber = "202", FloorNumber = "5" })]);

        var p = Assert.Single(plan.Plans);
        Assert.Equal(UnitValues.Empty with { RoomNumber = "202" }, p.NewOverride);
        var change = Assert.Single(p.Changes);
        Assert.Equal(new FieldChange("RoomNumber", "101", "202"), change);
    }

    [Fact]
    public void OverrideSetBackToBook_EmptiesTheRowAndHistoryShowsEffectiveValues()
    {
        var unit = Condo(1, "101", ov: UnitValues.Empty with { RoomNumber = "202" });

        var plan = BlockUnitEditPlanner.Plan(true, [unit], [Edit(unit, UnitValues.Empty with { RoomNumber = "101" })]);

        var p = Assert.Single(plan.Plans);
        Assert.Equal(UnitValues.Empty, p.NewOverride); // all null: the writer deletes the row
        Assert.True(p.OverrideChanged);
        Assert.Equal(new FieldChange("RoomNumber", "202", "101"), Assert.Single(p.Changes));
    }

    [Fact]
    public void FieldThatDoesNotApplyToTheProjectType_IsRejected()
    {
        var unit = Condo(1, "101");

        var plan = BlockUnitEditPlanner.Plan(true, [unit], [Edit(unit, UnitValues.Empty with { PlotNumber = "P1" })]);

        Assert.Contains("plotNumber does not apply", Assert.Single(plan.Errors).Message);
    }

    // ----- Effective-key uniqueness -----

    [Fact]
    public void Condo_DuplicateRoomOnTheSameEffectiveFloor_IsRejected()
    {
        var a = Condo(1, "101");
        var b = Condo(2, "102");

        var plan = BlockUnitEditPlanner.Plan(true, [a, b], [Edit(b, UnitValues.Empty with { RoomNumber = "101" })]);

        var error = Assert.Single(plan.Errors);
        Assert.Equal("Unit 2: the room and floor would duplicate unit 1.", error.Message);
    }

    [Fact]
    public void Condo_SameRoomOnAnotherFloor_IsAllowed()
    {
        var a = Condo(1, "101", floor: "5");
        var b = Condo(2, "102", floor: "6");

        var plan = BlockUnitEditPlanner.Plan(true, [a, b], [Edit(b, UnitValues.Empty with { RoomNumber = "101" })]);

        Assert.Empty(plan.Errors);
    }

    [Fact]
    public void Condo_FloorOverrideMakesTwoUnitsCollide()
    {
        var a = Condo(1, "101", floor: "5");
        var b = Condo(2, "101", floor: "6");

        var plan = BlockUnitEditPlanner.Plan(true, [a, b], [Edit(b, UnitValues.Empty with { FloorNumber = "5" })]);

        Assert.Single(plan.Errors);
    }

    [Fact]
    public void Condo_TwoUnitsSwappingRoomsInOneRequest_IsAllowed()
    {
        var a = Condo(1, "101");
        var b = Condo(2, "102");

        var plan = BlockUnitEditPlanner.Plan(true, [a, b],
        [
            Edit(a, UnitValues.Empty with { RoomNumber = "102" }),
            Edit(b, UnitValues.Empty with { RoomNumber = "101" })
        ]);

        Assert.Empty(plan.Errors);
        Assert.Equal(2, plan.Plans.Count);
    }

    [Fact]
    public void Land_DuplicatePlot_IsRejectedCaseInsensitively()
    {
        var a = Plot(1, "A-1");
        var b = Plot(2, "B-2");

        var plan = BlockUnitEditPlanner.Plan(false, [a, b], [Edit(b, UnitValues.Empty with { PlotNumber = "a-1" })]);

        Assert.Single(plan.Errors);
    }

    [Fact]
    public void ADuplicateThatWasAlreadyThere_DoesNotBlockAnUnrelatedEdit()
    {
        var a = Condo(1, "101");
        var b = Condo(2, "101"); // legacy duplicate in the book

        var plan = BlockUnitEditPlanner.Plan(true, [a, b], [Edit(b, UnitValues.Empty with { ProjectName = "Renamed" })]);

        Assert.Empty(plan.Errors);
        Assert.Single(plan.Plans);
    }

    [Fact]
    public void Condo_UnitAnswersToBothItsRoomAndRegistrationSpelling_SoEitherCollides()
    {
        // A: RoomNumber "32", CondoRegistrationNumber "630/32", floor 5 -> LOS finds it by either.
        var a = new BlockUnitDto(Guid.NewGuid(), 1, "A", "M1", CondoBook("32", reg: "630/32"), UnitValues.Empty, false, null, null);
        var b = Condo(2, "7");

        var byRoomSpelling = BlockUnitEditPlanner.Plan(true, [a, b], [Edit(b, UnitValues.Empty with { RoomNumber = "32" })]);
        var byRegSpelling = BlockUnitEditPlanner.Plan(true, [a, b], [Edit(b, UnitValues.Empty with { CondoRegistrationNumber = "630/32" })]);
        var crossSpelling = BlockUnitEditPlanner.Plan(true, [a, b], [Edit(b, UnitValues.Empty with { RoomNumber = "630/32" })]);
        var otherFloor = BlockUnitEditPlanner.Plan(true, [a, b], [Edit(b, UnitValues.Empty with { RoomNumber = "32", FloorNumber = "6" })]);

        Assert.Single(byRoomSpelling.Errors);
        Assert.Single(byRegSpelling.Errors);
        Assert.Single(crossSpelling.Errors);
        Assert.Empty(otherFloor.Errors);
    }

    [Fact]
    public void Condo_OverridingOneSpelling_LeavesTheOthersBookValueAnswering()
    {
        // A's RoomNumber is overridden to X1; its book CondoRegistrationNumber 630/32 still answers, "32" is free.
        var a = new BlockUnitDto(Guid.NewGuid(), 1, "A", "M1", CondoBook("32", reg: "630/32"),
            UnitValues.Empty with { RoomNumber = "X1" }, false, null, null);
        var b = Condo(2, "7");

        var freed = BlockUnitEditPlanner.Plan(true, [a, b], [Edit(b, UnitValues.Empty with { RoomNumber = "32" })]);
        var stillAnswering = BlockUnitEditPlanner.Plan(true, [a, b], [Edit(b, UnitValues.Empty with { RoomNumber = "630/32" })]);

        Assert.Empty(freed.Errors);
        Assert.Single(stillAnswering.Errors);
    }

    [Fact]
    public void Condo_BuildingNumberIsAnOverride_ButNotPartOfTheKey()
    {
        var a = Condo(1, "101");
        var b = Condo(2, "102");

        // Both units moved to the same building: still unique, they differ by room.
        var plan = BlockUnitEditPlanner.Plan(true, [a, b],
            [Edit(a, UnitValues.Empty with { BuildingNumber = "Building 7" }),
             Edit(b, UnitValues.Empty with { BuildingNumber = "Building 7" })]);

        Assert.Empty(plan.Errors);
        Assert.All(plan.Plans, p => Assert.Equal(new FieldChange("BuildingNumber", "A", "Building 7"), Assert.Single(p.Changes)));
    }

    [Fact]
    public void Condo_ClearingAnOverrideThatWouldRestoreADuplicateKey_IsAnError()
    {
        // A was moved to 999; B has since taken A's old book room 101. Clearing A would give two units room 101.
        var a = Condo(1, "101", ov: UnitValues.Empty with { RoomNumber = "999" });
        var b = Condo(2, "102", ov: UnitValues.Empty with { RoomNumber = "101" });

        var plan = BlockUnitEditPlanner.Plan(true, [a, b], [Edit(a, UnitValues.Empty)]);

        Assert.Equal("Unit 1: the room and floor would duplicate unit 2.", Assert.Single(plan.Errors).Message);
    }

    [Fact]
    public void RoomAndRegistrationOverrides_AreCappedAtTheirOwnBookColumnLength()
    {
        var unit = Condo(1, "101");

        var room = BlockUnitEditPlanner.Plan(true, [unit], [Edit(unit, UnitValues.Empty with { RoomNumber = new string('9', 51) })]);
        var reg = BlockUnitEditPlanner.Plan(true, [unit], [Edit(unit, UnitValues.Empty with { CondoRegistrationNumber = new string('9', 100) })]);
        var building = BlockUnitEditPlanner.Plan(true, [unit], [Edit(unit, UnitValues.Empty with { BuildingNumber = new string('9', 201) })]);

        Assert.Contains("roomNumber must be at most 50", Assert.Single(room.Errors).Message);
        Assert.Empty(reg.Errors);
        Assert.Contains("buildingNumber must be at most 200", Assert.Single(building.Errors).Message);
    }

    [Fact]
    public void Land_HouseAndPlotShareOneKeySpace_ACollisionAcrossThemIsRejected()
    {
        var a = Plot(1, "A-1"); // house 9/1
        var b = Plot(2, "B-2"); // house 9/2

        var house = BlockUnitEditPlanner.Plan(false, [a, b], [Edit(b, UnitValues.Empty with { HouseNumber = "9/1" })]);
        Assert.Equal("Unit 2: the plot or house number would duplicate unit 1.", Assert.Single(house.Errors).Message);

        // The export views match the ticket token on key text alone, so a plot equal to another unit's house collides...
        var plotVsHouse = BlockUnitEditPlanner.Plan(false, [a, b], [Edit(b, UnitValues.Empty with { PlotNumber = "9/1" })]);
        Assert.Equal("Unit 2: the plot or house number would duplicate unit 1.", Assert.Single(plotVsHouse.Errors).Message);

        // ...and so does a house equal to another unit's plot.
        var houseVsPlot = BlockUnitEditPlanner.Plan(false, [a, b], [Edit(b, UnitValues.Empty with { HouseNumber = "A-1" })]);
        Assert.Single(houseVsPlot.Errors);

        // The same unit may carry one value as both its house and its plot.
        var sameUnit = BlockUnitEditPlanner.Plan(false, [a, b], [Edit(b, UnitValues.Empty with { PlotNumber = "9/2" })]);
        Assert.Empty(sameUnit.Errors);
    }

    [Fact]
    public void Condo_CommaListIsSplitIntoKeys_EachPartIsChecked()
    {
        var a = Condo(1, "101, 102");
        var b = Condo(2, "103");

        var clash = BlockUnitEditPlanner.Plan(true, [a, b], [Edit(b, UnitValues.Empty with { RoomNumber = "102" })]);
        Assert.Equal("Unit 2: the room and floor would duplicate unit 1.", Assert.Single(clash.Errors).Message);

        var listClash = BlockUnitEditPlanner.Plan(true, [a, b], [Edit(b, UnitValues.Empty with { RoomNumber = "104,101" })]);
        Assert.Single(listClash.Errors);

        // A comma list itself stays legal.
        var fine = BlockUnitEditPlanner.Plan(true, [a, b], [Edit(b, UnitValues.Empty with { RoomNumber = "103,104" })]);
        Assert.Empty(fine.Errors);
    }

    [Fact]
    public void ADuplicateAlreadyInTheBook_DoesNotBlockEditsThatDoNotIntroduceKeys()
    {
        var a = Condo(1, "101");
        var b = Condo(2, "101"); // already a duplicate of a
        var c = Condo(3, "103");

        var other = BlockUnitEditPlanner.Plan(true, [a, b, c], [Edit(c, UnitValues.Empty with { ProjectName = "Renamed" })]);
        var sameUnit = BlockUnitEditPlanner.Plan(true, [a, b, c], [Edit(a, UnitValues.Empty with { UsableArea = 40m })]);

        Assert.Empty(other.Errors);
        Assert.Empty(sameUnit.Errors);
    }

    // ----- Sale status -----

    [Fact]
    public void Sale_LoanNeedsABank_AndCashDropsIt()
    {
        var unit = Condo(1, "101");

        var noBank = BlockUnitEditPlanner.Plan(true, [unit], [Edit(unit, UnitValues.Empty, new UnitSale(true, "loan", " "))]);
        Assert.Contains("loanBankName is required", Assert.Single(noBank.Errors).Message);

        var cash = BlockUnitEditPlanner.Plan(true, [unit], [Edit(unit, UnitValues.Empty, new UnitSale(true, "Cash", "Some Bank"))]);
        Assert.Equal(new UnitSale(true, "Cash", null), Assert.Single(cash.Plans).NewSale);
    }

    [Fact]
    public void Sale_UnsellingClearsPurchaseDetails_AndWritesOneHistoryRowPerField()
    {
        var unit = Condo(1, "101", sold: true, by: "Loan", bank: "KBank");

        var plan = BlockUnitEditPlanner.Plan(true, [unit], [Edit(unit, UnitValues.Empty, new UnitSale(false, "Loan", "KBank"))]);

        var p = Assert.Single(plan.Plans);
        Assert.Equal(new UnitSale(false, null, null), p.NewSale);
        Assert.Equal(["IsSold", "PurchaseBy", "LoanBankName"], p.Changes.Select(c => c.Field));
    }

    [Fact]
    public void Sale_LegacySoldUnitWithNoMethod_CanBeResavedUnchanged_ButNotChangedToAnotherUnknown()
    {
        var unit = Condo(1, "101", sold: true); // marked sold by a reappraisal re-match: no purchase method

        var same = BlockUnitEditPlanner.Plan(true, [unit], [Edit(unit, UnitValues.Empty, new UnitSale(true, null, null))]);
        Assert.Empty(same.Errors);
        Assert.Empty(same.Plans);

        var other = Condo(2, "102");
        var invalid = BlockUnitEditPlanner.Plan(true, [other], [Edit(other, UnitValues.Empty, new UnitSale(true, null, null))]);
        Assert.Contains("purchaseBy is required", Assert.Single(invalid.Errors).Message);
    }

    [Fact]
    public void Sale_LegacyLoanDetailsOnACashSale_EchoedBackUnchanged_IsNoChange()
    {
        var unit = Condo(1, "101", sold: true, by: "Cash", bank: "KBank"); // stored before the rule dropped the bank

        var echo = BlockUnitEditPlanner.Plan(true, [unit], [Edit(unit, UnitValues.Empty, new UnitSale(true, "Cash", "KBank"))]);
        Assert.Empty(echo.Errors);
        Assert.Empty(echo.Plans);

        // With a real override change next to it, the sale still records nothing.
        var withOverride = BlockUnitEditPlanner.Plan(true, [unit],
            [Edit(unit, UnitValues.Empty with { RoomNumber = "202" }, new UnitSale(true, "cash", "KBank"))]);
        var p = Assert.Single(withOverride.Plans);
        Assert.False(p.SaleChanged);
        Assert.Equal(["RoomNumber"], p.Changes.Select(c => c.Field));
    }

    // ----- Excel -----

    private static (BlockBookDto Book, BlockUnitDto A, BlockUnitDto B, BlockUnitDto C) CondoBook3()
    {
        var a = Condo(1, "101");
        var b = Condo(2, "102", ov: UnitValues.Empty with { FloorNumber = "7" }); // book floor 5, overridden to 7
        var c = Condo(3, "103");
        var book = new BlockBookDto(Guid.NewGuid(), "69000001", "U", "Project X", "Dev", "Completed", 3, 0, [a, b, c]);
        return (book, a, b, c);
    }

    private static MemoryStream Reopen(byte[] template, Action<IXLWorksheet> edit)
    {
        using var workbook = new XLWorkbook(new MemoryStream(template));
        edit(workbook.Worksheets.First());
        var stream = new MemoryStream();
        workbook.SaveAs(stream);
        stream.Position = 0;
        return stream;
    }

    [Fact]
    public void Excel_TemplateIsPrefilledWithEffectiveValues_AndAnUntouchedUploadChangesNothing()
    {
        var (book, _, _, _) = CondoBook3();
        var template = BlockUnitExcel.BuildTemplate(true, book.Units, book.AppraisalNumber);

        using var ws = new XLWorkbook(new MemoryStream(template));
        var sheet = ws.Worksheets.First();
        Assert.Equal("Room No", sheet.Cell(1, 3).GetString());
        Assert.Equal("7", sheet.Cell(3, 5).GetString()); // unit 2: the overridden floor, not the book's 5

        var (plan, errors) = BlockUnitExcel.ReadAndPlan(new MemoryStream(template), book);
        Assert.Empty(errors);
        Assert.Empty(plan.Plans);
    }

    [Fact]
    public void Excel_TextColumnsAreFormattedAsText_SoRetypedValuesStayText()
    {
        var (book, _, _, _) = CondoBook3();
        var template = BlockUnitExcel.BuildTemplate(true, book.Units, book.AppraisalNumber);

        using var ws = new XLWorkbook(new MemoryStream(template));
        var sheet = ws.Worksheets.First();
        Assert.Equal("@", sheet.Cell(2, 3).Style.NumberFormat.Format); // Room No
        Assert.Equal("@", sheet.Cell(2, 4).Style.NumberFormat.Format); // Condo Unit No. (registered)
        Assert.Equal("@", sheet.Cell(4, 5).Style.NumberFormat.Format); // Floor, last row
        Assert.Equal("@", sheet.Cell(2, 12).Style.NumberFormat.Format); // Purchase By
        Assert.NotEqual("@", sheet.Cell(2, 9).Style.NumberFormat.Format); // Area Utilize stays numeric
    }

    [Fact]
    public void Excel_ADateCell_IsARowError_NotADateString()
    {
        var (book, _, _, _) = CondoBook3();
        var template = BlockUnitExcel.BuildTemplate(true, book.Units, book.AppraisalNumber);

        // A file not made from the template (or with its format cleared): Excel turned the typed "1/12" into a date.
        using var file = Reopen(template, ws =>
        {
            ws.Cell(2, 4).Value = new DateTime(2026, 12, 1);
            ws.Cell(2, 4).Style.NumberFormat.Format = "d/m/yyyy"; // what Excel stamps on a typed date
        });
        var (_, errors) = BlockUnitExcel.ReadAndPlan(file, book);

        var error = Assert.Single(errors);
        Assert.Equal(2, error.Row);
        Assert.Contains("Condo Unit No. (registered) was read as a date", error.Message);
    }

    [Fact]
    public void Excel_ATimeCell_IsARowError_NotATimeString()
    {
        var (book, _, _, _) = CondoBook3();
        var template = BlockUnitExcel.BuildTemplate(true, book.Units, book.AppraisalNumber);

        using var file = Reopen(template, ws =>
        {
            ws.Cell(3, 3).Value = TimeSpan.FromHours(9.5); // "9:30" retyped
            ws.Cell(3, 3).Style.NumberFormat.Format = "h:mm";
        });
        var (_, errors) = BlockUnitExcel.ReadAndPlan(file, book);

        var error = Assert.Single(errors);
        Assert.Equal(3, error.Row);
        Assert.Contains("Room No was read as a time", error.Message);
    }

    [Fact]
    public void Excel_EqualToBookMeansNoOverride_DifferentMeansOverride_BlankClears()
    {
        var (book, a, b, c) = CondoBook3();
        var template = BlockUnitExcel.BuildTemplate(true, book.Units, book.AppraisalNumber);

        using var file = Reopen(template, ws =>
        {
            ws.Cell(2, 3).Value = "999";   // unit 1 room: different from the book -> override
            ws.Cell(3, 5).Value = "";      // unit 2 floor: blank -> clears the override of 7
            ws.Cell(4, 9).Value = 35;      // unit 3 area: equal to the book -> no override
        });

        var (plan, errors) = BlockUnitExcel.ReadAndPlan(file, book);

        Assert.Empty(errors);
        Assert.Equal(2, plan.Plans.Count);

        var first = plan.Plans.Single(p => p.Unit.ProjectUnitId == a.ProjectUnitId);
        Assert.Equal(UnitValues.Empty with { RoomNumber = "999" }, first.NewOverride);

        var second = plan.Plans.Single(p => p.Unit.ProjectUnitId == b.ProjectUnitId);
        Assert.Equal(UnitValues.Empty, second.NewOverride);
        Assert.Equal(new FieldChange("FloorNumber", "7", "5"), Assert.Single(second.Changes));

        Assert.DoesNotContain(plan.Plans, p => p.Unit.ProjectUnitId == c.ProjectUnitId);
    }

    [Fact]
    public void Excel_RoomRegistrationAndBuildingNumberAreSeparateColumns()
    {
        var (book, a, _, _) = CondoBook3();
        var template = BlockUnitExcel.BuildTemplate(true, book.Units, book.AppraisalNumber);

        using var ws = new XLWorkbook(new MemoryStream(template));
        var sheet = ws.Worksheets.First();
        Assert.Equal("Condo Unit No. (registered)", sheet.Cell(1, 4).GetString());
        Assert.Equal("Building No", sheet.Cell(1, 6).GetString());
        Assert.Equal("A", sheet.Cell(2, 6).GetString()); // the book's building (tower) name

        using var file = Reopen(template, w =>
        {
            w.Cell(2, 4).Value = "CR-9";
            w.Cell(2, 6).Value = "Building 9";
        });
        var (plan, errors) = BlockUnitExcel.ReadAndPlan(file, book);

        Assert.Empty(errors);
        var p = Assert.Single(plan.Plans);
        Assert.Equal(a.ProjectUnitId, p.Unit.ProjectUnitId);
        Assert.Equal(UnitValues.Empty with { CondoRegistrationNumber = "CR-9", BuildingNumber = "Building 9" }, p.NewOverride);
        Assert.Equal(["CondoRegistrationNumber", "BuildingNumber"], p.Changes.Select(c => c.Field));
    }

    [Fact]
    public void Excel_ColumnsAreFoundByHeader_SoAMovedColumnStillParses()
    {
        var (book, a, _, _) = CondoBook3();
        var template = BlockUnitExcel.BuildTemplate(true, book.Units, book.AppraisalNumber);

        // Swap the Room No (C) and Condo Unit No. (D) columns, header and values, then change unit 1's room.
        using var file = Reopen(template, w =>
        {
            foreach (var r in Enumerable.Range(1, w.LastRowUsed()!.RowNumber()))
            {
                var room = w.Cell(r, 3).Value;
                w.Cell(r, 3).Value = w.Cell(r, 4).Value;
                w.Cell(r, 4).Value = room;
            }
            w.Cell(2, 4).Value = "999"; // now the Room No column
        });
        var (plan, errors) = BlockUnitExcel.ReadAndPlan(file, book);

        Assert.Empty(errors);
        var p = Assert.Single(plan.Plans);
        Assert.Equal(a.ProjectUnitId, p.Unit.ProjectUnitId);
        Assert.Equal(UnitValues.Empty with { RoomNumber = "999" }, p.NewOverride);
    }

    [Fact]
    public void Excel_ErrorsAreRowNumbered_AndNothingIsPlannedForABadRow()
    {
        var (book, _, _, _) = CondoBook3();
        var template = BlockUnitExcel.BuildTemplate(true, book.Units, book.AppraisalNumber);

        using var file = Reopen(template, ws =>
        {
            ws.Cell(2, 9).Value = "wide";          // Area Utilize is not a number
            ws.Cell(3, 1).Value = 99;              // Seq No. not in the book
            ws.Cell(4, 3).Value = "101";           // unit 3 would duplicate unit 1 (room 101, floor 5)
        });

        var (plan, errors) = BlockUnitExcel.ReadAndPlan(file, book);

        Assert.Equal([2, 3, 4], errors.Select(e => e.Row!.Value));
        Assert.Contains("Row 2: Area Utilize must be a number.", errors[0].Message);
        Assert.Contains("Row 3:", errors[1].Message);
        Assert.Contains("Row 4: the room and floor would duplicate unit 1", errors[2].Message);
        // The apply endpoint rejects the whole file on any error; the rows that failed never get a plan.
        Assert.DoesNotContain(plan.Plans, p => p.Unit.SequenceNumber is 1 or 2);
    }

    [Fact]
    public void Excel_BlankSoldLeavesSaleAlone_YesWithLoanNeedsABank()
    {
        var (book, _, _, _) = CondoBook3();
        var template = BlockUnitExcel.BuildTemplate(true, book.Units, book.AppraisalNumber);

        using var file = Reopen(template, ws =>
        {
            ws.Cell(2, 11).Value = "Yes";
            ws.Cell(2, 12).Value = "Loan";   // no bank
            ws.Cell(3, 11).Value = "";       // blank Sold -> untouched
            ws.Cell(3, 12).Value = "Cash";
        });

        var (_, errors) = BlockUnitExcel.ReadAndPlan(file, book);

        var error = Assert.Single(errors);
        Assert.Equal("Row 2: loanBankName is required when purchaseBy is Loan.", error.Message);
    }

    [Fact]
    public void Excel_FileFromAnotherBook_IsRejected()
    {
        var (book, _, _, _) = CondoBook3();
        var otherBook = book with { AppraisalNumber = "69000099" };
        var template = BlockUnitExcel.BuildTemplate(true, otherBook.Units, otherBook.AppraisalNumber);

        var (plan, errors) = BlockUnitExcel.ReadAndPlan(new MemoryStream(template), book);

        Assert.Equal("This file belongs to appraisal 69000099, not 69000001.", Assert.Single(errors).Message);
        Assert.Empty(plan.Plans);
    }

    [Fact]
    public void Excel_FileWithoutAnAppraisalNumber_IsRejected()
    {
        var (book, _, _, _) = CondoBook3();
        var template = BlockUnitExcel.BuildTemplate(true, book.Units, book.AppraisalNumber);
        using var file = Reopen(template, ws => ws.Workbook.Worksheet("Book").Delete());

        var (_, errors) = BlockUnitExcel.ReadAndPlan(file, book);

        Assert.Equal("The file has no appraisal number. Download a new template.", Assert.Single(errors).Message);
    }

    [Fact]
    public void Excel_LandTemplateUsesPlotColumns()
    {
        var a = Plot(1, "P-1");
        var book = new BlockBookDto(Guid.NewGuid(), "69000002", "LB", "Village", null, "Completed", 1, 0, [a]);
        var template = BlockUnitExcel.BuildTemplate(false, book.Units, book.AppraisalNumber);

        using var file = Reopen(template, ws => ws.Cell(2, 3).Value = "P-9");
        var (plan, errors) = BlockUnitExcel.ReadAndPlan(file, book);

        Assert.Empty(errors);
        Assert.Equal("P-9", Assert.Single(plan.Plans).NewOverride.PlotNumber);
    }
}
