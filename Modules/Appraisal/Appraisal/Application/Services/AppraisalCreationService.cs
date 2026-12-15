using Appraisal.Contracts.Appraisals;
using Appraisal.Domain.Appraisals;
using Appraisal.Domain.Projects;
using MediatR;
using Request.Contracts.Requests.Dtos;
using Shared.Identity;
using Shared.Time;
using Workflow;

namespace Appraisal.Application.Services;

/// <summary>
/// Service implementation for creating appraisals from request submissions.
/// Creates the appraisal aggregate with properties, groups, an initial assignment, fee, and appointment.
/// </summary>
public class AppraisalCreationService(
    IAppraisalRepository appraisalRepository,
    IAppraisalUnitOfWork unitOfWork,
    AppraisalDbContext dbContext,
    ICurrentUserService currentUserService,
    ILogger<AppraisalCreationService> logger,
    ISlaCalculatorClient slaCalculatorClient,
    IDateTimeProvider dateTimeProvider,
    AppraisalValuationSummaryService valuationSummaryService,
    ISender sender) : IAppraisalCreationService
{
    public async Task<Guid> CreateAppraisalFromRequest(
        Guid requestId,
        List<RequestTitleDto> requestTitles,
        List<RequestPropertyDto> requestProperties,
        AppointmentDto? appointment = null,
        FeeDto? fee = null,
        ContactDto? contact = null,
        string? createdBy = null,
        string? priority = null,
        bool isPma = false,
        string? purpose = null,
        string? channel = null,
        string? bankingSegment = null,
        decimal? facilityLimit = null,
        bool hasAppraisalBook = false,
        string? requestedBy = null,
        DateTime? requestedAt = null,
        Guid? prevAppraisalId = null,
        string? appraisalType = null,
        Guid? workflowDefinitionId = null,
        string? groupTag = null,
        string? prevAppraisalNumber = null,
        CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Creating appraisal from request {RequestId} with {TitleCount} titles",
            requestId, requestTitles.Count);

        // Step 1: Check idempotency - does an appraisal already exist for this request?
        var existingAppraisal = await appraisalRepository.GetByRequestIdAsync(requestId, cancellationToken);
        if (existingAppraisal is not null)
        {
            var existingId = existingAppraisal.Id;
            logger.LogInformation("Appraisal already exists for request {RequestId}: {AppraisalId}",
                requestId, existingId);
            return existingId;
        }

        // Step 2: Filter for supported collateral types via new 33-code parameter table
        var titlesToProcess = requestTitles
            .Where(t => CodeToAppraisalFamily.ContainsKey(t.CollateralType ?? ""))
            .ToList();

        var skipped = requestTitles.Except(titlesToProcess).ToList();
        foreach (var s in skipped)
            logger.LogWarning(
                "Skipping title {TitleNumber} with unsupported collateral type {Code} on request {RequestId}",
                s.TitleNumber, s.CollateralType, requestId);

        if (!titlesToProcess.Any())
            logger.LogWarning(
                "No supported titles found for request {RequestId}. Creating appraisal with no properties.",
                requestId);

        logger.LogInformation("Processing {TitleCount} titles for request {RequestId}",
            titlesToProcess.Count, requestId);

        var isProgressive = appraisalType == AppraisalTypes.Progressive
                            && prevAppraisalId.HasValue;
        var isBlock = titlesToProcess.Any(t => ProjectCodes.Contains(t.CollateralType ?? ""));

        // Step 3: Resolve workflow-level SLA budget. The publish paths now carry WorkflowDefinitionId,
        // so this is normally non-null. Kept optional as a defensive guard: when null (e.g. a future
        // caller without workflow context), SLA stays null rather than using a hardcoded fallback.
        // Use the snapshot's business-hours-aware DueAt (already in application-local time) rather
        // than recomputing a naive calendar delta, and anchor it to the same base time the appraisal
        // records below (requestedAt ?? ApplicationNow) so SLAHours, SLADueDate and the base agree.
        // Resolve the effective appraisal type up-front so the SLA umbrella can be matched per
        // (bankingSegment, appraisalType). The SLA "loan type" axis carries banking-segment values.
        var resolvedAppraisalType =
            isProgressive ? AppraisalTypes.Progressive
            : appraisalType == AppraisalTypes.ReAppraisal ? AppraisalTypes.ReAppraisal
            : isBlock ? AppraisalTypes.PreAppraisal
            : AppraisalTypes.New;

        int? appraisalSlaHours = null;
        DateTime? appraisalSlaDueDate = null;
        if (workflowDefinitionId.HasValue)
        {
            var slaBase = requestedAt ?? dateTimeProvider.ApplicationNow;
            var slaSnapshot = await slaCalculatorClient.GetWorkflowSlaAsync(
                workflowDefinitionId.Value,
                loanType: string.IsNullOrWhiteSpace(bankingSegment) ? null : bankingSegment,
                appraisalType: resolvedAppraisalType,
                startedAt: slaBase,
                cancellationToken);
            appraisalSlaHours = slaSnapshot?.DurationHours;
            appraisalSlaDueDate = slaSnapshot?.DueAt;
        }

        // Step 4: Create Appraisal aggregate
        var appraisal = Domain.Appraisals.Appraisal.Create(
            requestId,
            resolvedAppraisalType,
            priority,
            dateTimeProvider.ApplicationNow,
            appraisalSlaHours,
            appraisalSlaDueDate,
            requestedBy ?? createdBy,
            isPma,
            purpose,
            channel,
            bankingSegment,
            facilityLimit,
            hasAppraisalBook,
            requestedAt,
            prevAppraisalId,
            appointment?.AppointmentDateTime);

        // Stamp the reappraisal batch tag when provided (system-only; no user edit path).
        if (!string.IsNullOrWhiteSpace(groupTag))
            appraisal.SetGroupTag(groupTag);

        if (prevAppraisalId is null && !string.IsNullOrWhiteSpace(prevAppraisalNumber))
            appraisal.SetPrevAppraisalNumber(prevAppraisalNumber);

        // Track prior→new property mapping so we can duplicate PropertyPhotoMapping rows
        // AFTER Phase 1 SaveChanges (which is where DB-generated IDs land on the new properties).
        List<(Guid PriorPropertyId, AppraisalProperty NewProperty)> priorToNewProperties = [];

        if (isProgressive)
        {
            // Stamp which inspection round this is (1st, 2nd, ...). Count basis = the inspections the
            // appraisal chain already holds, walked over appraisal.Appraisals.PrevAppraisalId, + 1.
            // The new appraisal is not saved until line ~240, so the walk cannot count it against
            // itself. Chain-sourced rather than engagement-sourced: an engagement appears only after
            // the prior inspection completes AND its collateral master resolves, so a chain rooted in
            // un-backfilled data used to return 0 here and stamp every round as the 1st.
            var chain = await sender.Send(
                new ResolveLatestInAppraisalChainQuery(prevAppraisalId!.Value),
                cancellationToken);
            appraisal.SetInspectionNumber((chain?.ProgressiveCount ?? 0) + 1);

            // Step 4 (Progressive path): Deep-copy properties from the prior appraisal, including each
            // property's ConstructionInspection (CopyForNextInspection: prior current % becomes the new previous %, and current starts equal to it).
            priorToNewProperties = await CopyPropertiesFromPriorAppraisalAsync(
                appraisal, prevAppraisalId!.Value, cancellationToken);
        }
        else
        {
            // Step 4 (normal path): Partition titles and create properties.
            //   - Land family (L, LB): collapse into ONE property; promote to LB if any LB present.
            //     All land titles merge into the single LandDetail.
            //   - Lease land family (LSL, LS): same rule, independent from non-lease family.
            //   - B, LSB: not auto-created (appraiser adds manually).
            //   - U, VEH, VES, MAC: one property per title.
            // Block/project codes (32, 33) only create the Project aggregate header (below),
            // never individual property rows — exclude them from property partitioning.
            var propertyTitles = titlesToProcess
                .Where(t => !ProjectCodes.Contains(t.CollateralType ?? ""))
                .ToList();

            var landFamily = propertyTitles.Where(t => GetAppraisalFamily(t) is "L" or "LB").ToList();
            var leaseLandFamily = propertyTitles.Where(t => GetAppraisalFamily(t) is "LSL" or "LS").ToList();
            var notAutoCreated = propertyTitles.Where(t => GetAppraisalFamily(t) is "B" or "LSB").ToList();

            foreach (var t in notAutoCreated)
                logger.LogInformation(
                    "Title {TitleNumber} ({Code}) will not be auto-created as a property; appraiser will add manually.",
                    t.TitleNumber, t.CollateralType);

            // PMA: seed each new property's SellingPrice from the request property record whose
            // PropertyType matches that property's family (e.g. "L"/"LB" for land, "U" for condo)
            // instead of always the first record — a request with more than one property family
            // (e.g. land + condo) would otherwise leak one family's price into another's.
            // Within the same family, records are consumed in the order they were submitted, so
            // duplicate families (e.g. two condo titles) are paired with their matching PMA row
            // positionally — the request payload carries no stronger correlation key than order.
            // If a family has fewer property records than titles (e.g. 1 "U" record for 3 condo
            // titles), the last record for that family is reused for the remaining titles instead
            // of leaving them without a price.
            var pmaPriceQueuesByFamily = isPma
                ? requestProperties
                    .GroupBy(p => p.PropertyType ?? "", StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(
                        g => g.Key,
                        g => new Queue<decimal?>(g.Select(p => p.SellingPrice)),
                        StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, Queue<decimal?>>(StringComparer.OrdinalIgnoreCase);

            var lastPmaPriceByFamily = new Dictionary<string, decimal?>(StringComparer.OrdinalIgnoreCase);

            decimal? NextPmaPrice(string family)
            {
                if (pmaPriceQueuesByFamily.TryGetValue(family, out var queue) && queue.Count > 0)
                    return lastPmaPriceByFamily[family] = queue.Dequeue();

                return lastPmaPriceByFamily.GetValueOrDefault(family);
            }

            if (landFamily.Any())
            {
                var landFamilyCode = landFamily.Any(t => GetAppraisalFamily(t) == "LB") ? "LB" : "L";
                CreateLandFamilyProperty(appraisal, landFamily, NextPmaPrice(landFamilyCode));
            }

            if (leaseLandFamily.Any())
                CreateLeaseLandFamilyProperty(appraisal, leaseLandFamily);

            foreach (var title in propertyTitles)
                switch (GetAppraisalFamily(title))
                {
                    case "U": CreateCondoProperty(appraisal, title, NextPmaPrice("U")); break;
                    case "LSU": CreateLeaseAgreementCondoProperty(appraisal, title); break;
                    case "VEH": CreateVehicleProperty(appraisal, title); break;
                    case "VES": CreateVesselProperty(appraisal, title); break;
                    case "MAC": CreateMachineryProperty(appraisal, title); break;
                }
        }

        // Wrap all saves in an explicit transaction to prevent partial success.
        // Three phases: (1) appraisal + properties, (2) group + assignment, (3) fee + appointment.
        // Owned entities need a save to get DB-generated IDs; the assignment must exist in DB
        // before entities with FK references to it (Appointment, AppraisalFee) can be inserted.
        await unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            // Phase 1: Save appraisal + properties to get real IDs from NEWSEQUENTIALID()
            await appraisalRepository.AddAsync(appraisal, cancellationToken);
            await unitOfWork.SaveChangesAsync(cancellationToken);

            logger.LogInformation("Saved appraisal {AppraisalId} with {PropertyCount} properties (IDs assigned by DB)",
                appraisal.Id, appraisal.Properties.Count);

            // CI: duplicate PropertyPhotoMapping rows from prior properties onto new properties.
            // Reuses the same GalleryPhotoId (mapping is a join row, not a blob copy).
            // Done after Phase 1 SaveChanges so newProperty.Id is populated.
            if (priorToNewProperties.Count > 0)
                await CopyPhotoMappingsFromPriorAsync(priorToNewProperties, cancellationToken);

            // Pre-generate appendices from active AppendixType configuration
            var activeAppendixTypes = await dbContext.AppendixTypes
                .Where(t => t.IsActive)
                .OrderBy(t => t.SortOrder)
                .ToListAsync(cancellationToken);

            foreach (var appendixType in activeAppendixTypes)
            {
                var appendix = AppraisalAppendix.Create(
                    appraisal.Id, appendixType.Id, appendixType.SortOrder);
                dbContext.AppraisalAppendices.Add(appendix);
            }

            await unitOfWork.SaveChangesAsync(cancellationToken);

            logger.LogInformation("Pre-generated {Count} appendices for appraisal {AppraisalId}",
                activeAppendixTypes.Count, appraisal.Id);

            // Initialize Project for BlockLand (32) and BlockCondo (33). These external
            // CollateralType codes signal a block/project deal — we only create the Project
            // aggregate header, not individual property rows. ProjectType.Land has no
            // external code: it is reachable only via the in-app ChangeProjectType flow.
            var projectTitles = titlesToProcess.Where(t => ProjectCodes.Contains(t.CollateralType ?? "")).ToList();
            if (projectTitles.Any())
            {
                var projectCode = projectTitles.First().CollateralType;
                var projectType = projectCode == "32" ? ProjectType.LandAndBuilding : ProjectType.Condo;
                var project = Project.Create(appraisal.Id, projectType);
                dbContext.Projects.Add(project);
                await unitOfWork.SaveChangesAsync(cancellationToken);
                logger.LogInformation(
                    "Initialized Project {ProjectId} (type={ProjectType}) for appraisal {AppraisalId}",
                    project.Id, projectType, appraisal.Id);

                // Block reappraisal: seed unsold units from the prior project so the appraiser
                // starts from the remaining inventory rather than an empty sheet.
                // Parity with CI's null-prior handling: if prior project is missing, log and skip.
                if (prevAppraisalId.HasValue)
                    await SeedProjectUnitsFromPriorAsync(project, prevAppraisalId.Value, cancellationToken);
            }

            // Phase 2: Create group(s) + assignment, then save so the assignment row exists in DB
            // before we create entities (Appointment, AppraisalFee) that FK-reference it.
            //
            // For CI we mirror the prior appraisal's group structure so PricingAnalysis can be
            // cloned per-group with stable PropertyGroupId mapping. Otherwise default to "Group 1".
            Dictionary<Guid, Guid> priorToNewGroupIds = new();
            if (isProgressive && priorToNewProperties.Count > 0)
            {
                priorToNewGroupIds = await MirrorPriorGroupsFromPriorAsync(
                    appraisal, prevAppraisalId!.Value, priorToNewProperties, cancellationToken);
            }
            else
            {
                CreateDefaultGroupsByFamily(appraisal);
            }

            var assignment = appraisal.AssignAdmin();

            // Explicitly add assignment via DbSet so EF Core traverses the entity graph
            // (including OwnsOne value objects like AssignmentType/AssignmentStatus) and marks
            // everything as Added. Without this, DetectChanges discovers the assignment through
            // the aggregate's HasMany collection with a non-sentinel key + ValueGeneratedOnAdd,
            // causing EF Core to assume it already exists (UPDATE instead of INSERT).
            dbContext.AppraisalAssignments.Add(assignment);

            await unitOfWork.SaveChangesAsync(cancellationToken);

            logger.LogInformation(
                "Saved group and assignment {AssignmentId} for appraisal {AppraisalId}",
                assignment.Id, appraisal.Id);

            // CI: clone pricing analysis from prior appraisal — per-group PA + Approaches/Methods
            // chain + 1:1 method analyses + AppraisalComparable rows. Status reset to "Draft".
            // Property-id map carries through for MachineCostItems whose AppraisalPropertyId must
            // be remapped to the new appraisal's property ids.
            if (isProgressive && priorToNewGroupIds.Count > 0)
            {
                var propertyIdMap = priorToNewProperties.ToDictionary(t => t.PriorPropertyId, t => t.NewProperty.Id);

                await ClonePricingFromPriorAsync(
                    prevAppraisalId!.Value, priorToNewGroupIds, propertyIdMap, cancellationToken);

                await CloneAppraisalComparablesFromPriorAsync(
                    prevAppraisalId!.Value, appraisal.Id, cancellationToken);

                await unitOfWork.SaveChangesAsync(cancellationToken);

                // Clones are now real rows, so the summary service's SQL reads see them. Doing this
                // here rather than via a per-clone domain event is deliberate: the event dispatches
                // PRE-save, when the clones are still Added and invisible to a query — that is what
                // wrote AppraisedValue = 0. The staged ValuationAnalyses upsert + outbox message are
                // flushed by CommitTransactionAsync below (which SaveChangesAsync before committing),
                // so the recompute stays inside this CI transaction.
                //
                // Pass the appointment date explicitly: the Appointment row is only created in Phase 3
                // (below), so RecomputeAsync's appointment-derived fallback would see no rows here and
                // stamp DateTime.Now. This mirrors the non-CI path, where ValuationDate is the
                // appointment date.
                //
                // The aggregate was added and saved by this context, and EF does not mark its Properties
                // as loaded (verified), which RecomputeAsync requires for the insurance sum — so load them
                // through the repository first (a fix-up onto the tracked instances).
                await appraisalRepository.GetByIdWithPropertiesAsync(appraisal.Id, cancellationToken);
                await valuationSummaryService.RecomputeAsync(
                    appraisal.Id, cancellationToken, appointment?.AppointmentDateTime);
            }

            // Phase 3: Create fee shell + appointment (both FK to assignment, which now exists in DB)
            // The shell captures the 4 fee-context fields from the request.
            // Fee items (the calculated amount) are added later by IAssignmentFeeService
            // when the real assignee is known (internal/external/quotation event handler).
            if (fee is not null)
            {
                var appraisalFee = AppraisalFee.Create(
                    assignment.Id,
                    fee.FeePaymentType,
                    fee.FeeNotes,
                    fee.TotalSellingPrice);
                if (fee.AbsorbedAmount is > 0m)
                    appraisalFee.SetBankAbsorb(fee.AbsorbedAmount.Value);
                dbContext.AppraisalFees.Add(appraisalFee);

                logger.LogInformation(
                    "Appraisal fee created: shell fee {FeeId} for assignment {AssignmentId} (TotalSellingPrice={TotalSellingPrice})",
                    appraisalFee.Id, assignment.Id, fee.TotalSellingPrice);
            }

            if (appointment?.AppointmentDateTime.HasValue == true)
            {
                var appt = Appointment.Create(
                    assignment.Id,
                    appointment.AppointmentDateTime.Value,
                    createdBy ?? "",
                    appointment.AppointmentLocation,
                    contact?.ContactPersonName,
                    contact?.ContactPersonPhone);

                dbContext.Appointments.Add(appt);

                // Note: appointmentDate reaches the Workflow module via AppraisalCreatedIntegrationEvent
                // (field AppointmentDateTime), written atomically into WorkflowInstance.Variables by
                // AppraisalCreatedIntegrationEventConsumer. A separate AppointmentDateChangedIntegrationEvent
                // is NOT published here to avoid a concurrent-write race on the RowVersion token.

                logger.LogInformation("Created appointment {AppointmentId} for assignment {AssignmentId}",
                    appt.Id, assignment.Id);
            }

            // Commit — saves fee + appointment then commits the entire transaction
            await unitOfWork.CommitTransactionAsync(cancellationToken);
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync(cancellationToken);
            throw;
        }

        logger.LogInformation(
            "Successfully created appraisal {AppraisalId} ({AppraisalNumber}) with {PropertyCount} properties for request {RequestId}",
            appraisal.Id, appraisal.AppraisalNumber, appraisal.Properties.Count, requestId);

        return appraisal.Id;
    }

    // Maps new 33-code parameter table codes to the appraisal family they belong to.
    // Family codes mirror the old letter codes used internally in the Appraisal domain.
    private static readonly Dictionary<string, string> CodeToAppraisalFamily = new()
    {
        ["01"] = "L", ["13"] = "L", ["14"] = "L", ["17"] = "L",
        ["19"] = "L", ["21"] = "L", ["26"] = "L", ["27"] = "L",
        ["02"] = "LB", ["03"] = "LB", ["04"] = "LB", ["23"] = "LB",
        ["24"] = "LB", ["32"] = "LB",
        ["05"] = "B", ["06"] = "B", ["07"] = "B", ["15"] = "B",
        ["16"] = "B", ["18"] = "B", ["20"] = "B", ["22"] = "B",
        ["08"] = "U", ["33"] = "U",
        ["09"] = "LS", ["25"] = "LS", ["30"] = "LS", ["31"] = "LS",
        ["10"] = "VEH",
        ["11"] = "MAC",
        ["12"] = "VES",
        ["28"] = "LSU",
        ["29"] = "LSL"
    };

    // Codes that require Project aggregate initialization alongside the Appraisal
    private static readonly HashSet<string> ProjectCodes = ["32", "33"];

    private static string GetAppraisalFamily(RequestTitleDto t)
    {
        return CodeToAppraisalFamily.TryGetValue(t.CollateralType ?? "", out var family) ? family : "";
    }

    private void CreateLandFamilyProperty(
        Domain.Appraisals.Appraisal appraisal, List<RequestTitleDto> titles, decimal? pmaSellingPrice)
    {
        // Promote to LB family if any LB-mapped code exists; otherwise plain L. All land titles merge into one LandDetail.
        var hasLandAndBuilding = titles.Any(t => GetAppraisalFamily(t) == "LB");
        var property = hasLandAndBuilding
            ? appraisal.AddLandAndBuildingProperty(pmaSellingPrice)
            : appraisal.AddLandProperty();

        logger.LogInformation(
            "Added {PropertyKind} property {PropertyId} grouping {TitleCount} title(s)",
            hasLandAndBuilding ? "land+building" : "land", property.Id, titles.Count);

        var landDetail = property.LandDetail;
        if (landDetail == null) return;

        // Primary title supplies property-level fields (project/owner/address); prefer an LB-family title if any.
        var primary = titles.FirstOrDefault(t => GetAppraisalFamily(t) == "LB") ?? titles.First();
        UpdateLandDetailTopFields(landDetail, primary);

        // LB: the title's DOPA house number belongs to the building (the summary's เลขที่ reads it there).
        property.BuildingDetail?.SetHouseNumber(primary.DopaAddress?.HouseNumber);

        foreach (var t in titles) AddLandTitleFromRequest(landDetail, t);
    }

    private void CreateLeaseLandFamilyProperty(Domain.Appraisals.Appraisal appraisal, List<RequestTitleDto> titles)
    {
        // Promote to LS if any LS-mapped code exists; otherwise plain LSL. Mirrors the non-lease rule.
        var hasLandAndBuilding = titles.Any(t => GetAppraisalFamily(t) == "LS");
        var property = hasLandAndBuilding
            ? appraisal.AddLeaseAgreementLandAndBuildingProperty()
            : appraisal.AddLeaseAgreementLandProperty();

        logger.LogInformation(
            "Added lease-agreement {PropertyKind} property {PropertyId} grouping {TitleCount} title(s)",
            hasLandAndBuilding ? "land+building" : "land", property.Id, titles.Count);

        var landDetail = property.LandDetail;
        if (landDetail == null) return;

        var primary = titles.FirstOrDefault(t => GetAppraisalFamily(t) == "LS") ?? titles.First();
        UpdateLandDetailTopFields(landDetail, primary);

        // LS: same as LB — the title's DOPA house number belongs to the building.
        property.BuildingDetail?.SetHouseNumber(primary.DopaAddress?.HouseNumber);

        foreach (var t in titles) AddLandTitleFromRequest(landDetail, t);
        // The rest of BuildingDetail / LeaseAgreementDetail / RentalInfo stays empty — populated later by appraiser
    }

    private void CreateCondoProperty(
        Domain.Appraisals.Appraisal appraisal, RequestTitleDto requestTitle, decimal? pmaSellingPrice)
    {
        var property = appraisal.AddCondoProperty(pmaSellingPrice);

        logger.LogInformation("Added condo property {PropertyId} for title {TitleNumber}",
            property.Id, requestTitle.TitleNumber);

        var condoDetail = property.CondoDetail;
        if (condoDetail == null) return;

        var adminAddress = Address.Create(
            requestTitle.TitleAddress?.SubDistrict,
            requestTitle.TitleAddress?.District,
            requestTitle.TitleAddress?.Province);

        var dopaAddress = Address.Create(
            requestTitle.DopaAddress?.SubDistrict,
            requestTitle.DopaAddress?.District,
            requestTitle.DopaAddress?.Province);

        condoDetail.Update(
            requestTitle.TitleAddress?.ProjectName,
            requestTitle.CondoName,
            requestTitle.BuildingNumber,
            roomNumber: requestTitle.RoomNumber,
            titleNumber: requestTitle.TitleNumber,
            condoRegistrationNumber: requestTitle.CondoRegistrationNumber,
            floorNumber: requestTitle.FloorNumber,
            usableArea: requestTitle.UsableArea,
            address: adminAddress,
            ownerName: requestTitle.OwnerName,
            // Street-level parts come from the DOPA address, the same one the summary's
            // ตำบล/อำเภอ/จังหวัด come from, so ที่ตั้งทรัพย์สิน reads as one address.
            street: requestTitle.DopaAddress?.Road,
            soi: requestTitle.DopaAddress?.Soi,
            dopaAddress: dopaAddress);
    }

    private void CreateLeaseAgreementCondoProperty(Domain.Appraisals.Appraisal appraisal, RequestTitleDto requestTitle)
    {
        var property = appraisal.AddLeaseAgreementCondoProperty();

        logger.LogInformation("Added lease agreement condo property {PropertyId} for title {RoomNumber}",
            property.Id, requestTitle.RoomNumber);

        var condoDetail = property.CondoDetail;
        if (condoDetail == null) return;

        var adminAddress = Address.Create(
            requestTitle.TitleAddress?.SubDistrict,
            requestTitle.TitleAddress?.District,
            requestTitle.TitleAddress?.Province);

        var dopaAddress = Address.Create(
            requestTitle.DopaAddress?.SubDistrict,
            requestTitle.DopaAddress?.District,
            requestTitle.DopaAddress?.Province);

        condoDetail.Update(
            requestTitle.TitleAddress?.ProjectName,
            requestTitle.CondoName,
            requestTitle.BuildingNumber,
            roomNumber: requestTitle.RoomNumber,
            titleNumber: requestTitle.TitleNumber,
            condoRegistrationNumber: requestTitle.CondoRegistrationNumber,
            floorNumber: requestTitle.FloorNumber,
            usableArea: requestTitle.UsableArea,
            address: adminAddress,
            ownerName: requestTitle.OwnerName,
            // Street-level parts come from the DOPA address, the same one the summary's
            // ตำบล/อำเภอ/จังหวัด come from, so ที่ตั้งทรัพย์สิน reads as one address.
            street: requestTitle.DopaAddress?.Road,
            soi: requestTitle.DopaAddress?.Soi,
            dopaAddress: dopaAddress);
    }

    private void AddLandTitleFromRequest(LandAppraisalDetail landDetail, RequestTitleDto requestTitle)
    {
        var title = LandTitle.Create(
            landDetail.Id,
            requestTitle.TitleNumber ?? "N/A",
            requestTitle.TitleType ?? "Unknown");

        var landArea = LandArea.Create(
            requestTitle.AreaRai,
            requestTitle.AreaNgan,
            requestTitle.AreaSquareWa);

        title.Update(
            requestTitle.BookNumber,
            requestTitle.PageNumber,
            requestTitle.LandParcelNumber,
            requestTitle.SurveyNumber,
            requestTitle.MapSheetNumber,
            requestTitle.Rawang,
            requestTitle.AerialMapName,
            requestTitle.AerialMapNumber,
            landArea,
            null, null, null, null, null, null, null);

        landDetail.AddTitle(title);

        logger.LogInformation("Added land title {TitleDeedNumber} to land detail {LandDetailId}",
            title.TitleNumber, landDetail.Id);
    }

    private void UpdateLandDetailTopFields(LandAppraisalDetail landDetail, RequestTitleDto requestTitle)
    {
        var adminAddress = Address.Create(
            requestTitle.TitleAddress?.SubDistrict,
            requestTitle.TitleAddress?.District,
            requestTitle.TitleAddress?.Province);

        var dopaAddress = Address.Create(
            requestTitle.DopaAddress?.SubDistrict,
            requestTitle.DopaAddress?.District,
            requestTitle.DopaAddress?.Province);

        landDetail.Update(
            requestTitle.TitleAddress?.ProjectName,
            address: adminAddress,
            ownerName: requestTitle.OwnerName,
            // Street-level parts come from the DOPA address, the same one the summary's
            // ตำบล/อำเภอ/จังหวัด come from, so ที่ตั้งทรัพย์สิน reads as one address.
            // ProjectName is the "Village/Building" field; Moo has no property column.
            street: requestTitle.DopaAddress?.Road,
            soi: requestTitle.DopaAddress?.Soi,
            village: requestTitle.DopaAddress?.ProjectName,
            addressLocation: requestTitle.DopaAddress?.HouseNumber,
            dopaAddress: dopaAddress);
    }

    private void CreateVehicleProperty(Domain.Appraisals.Appraisal appraisal, RequestTitleDto requestTitle)
    {
        var property = appraisal.AddVehicleProperty();

        logger.LogInformation("Added vehicle property {PropertyId} for title {TitleNumber}",
            property.Id, requestTitle.TitleNumber);

        var vehicleDetail = property.VehicleDetail;
        if (vehicleDetail == null) return;

        vehicleDetail.Update(
            chassisNo: requestTitle.VIN,
            registrationNumber: requestTitle.VehicleRegistrationNumber,
            licensePlateNumber: requestTitle.LicensePlateNumber,
            location: requestTitle.VehicleLocation,
            ownerName: requestTitle.OwnerName,
            vehicleType: requestTitle.VehicleType);
    }

    private void CreateVesselProperty(Domain.Appraisals.Appraisal appraisal, RequestTitleDto requestTitle)
    {
        var property = appraisal.AddVesselProperty();

        logger.LogInformation("Added vessel property {PropertyId} for title {TitleNumber}",
            property.Id, requestTitle.TitleNumber);

        var vesselDetail = property.VesselDetail;
        if (vesselDetail == null) return;

        vesselDetail.Update(
            registrationNumber: requestTitle.VesselRegistrationNumber,
            vesselType: requestTitle.VesselType,
            location: requestTitle.VesselLocation,
            ownerName: requestTitle.OwnerName,
            hullNumber: requestTitle.HIN);
    }

    private void CreateMachineryProperty(Domain.Appraisals.Appraisal appraisal, RequestTitleDto requestTitle)
    {
        var property = appraisal.AddMachineryProperty();

        logger.LogInformation("Added machinery property {PropertyId} for title {TitleNumber}",
            property.Id, requestTitle.TitleNumber);

        var machineryDetail = property.MachineryDetail;
        if (machineryDetail == null) return;

        // These used to be concatenated into `other` as a "RegistrationStatus=...; Invoice=..."
        // blob, which nothing downstream could query or group by. They are real columns now.
        // MachineName is deliberately NOT seeded from MachineType: the latter is a parameter code
        // ("1".."3"), not a machine name, and writing it into MachineName corrupted the field.
        machineryDetail.Update(
            registrationNumber: requestTitle.RegistrationNumber,
            quantity: requestTitle.NumberOfMachine,
            ownerName: requestTitle.OwnerName,
            registrationStatus: requestTitle.RegistrationStatus,
            installationStatus: requestTitle.InstallationStatus,
            machineType: requestTitle.MachineType,
            invoiceNumber: requestTitle.InvoiceNumber);
    }

    /// <summary>
    /// Loads properties from the prior appraisal and deep-copies them into the new CI appraisal.
    /// Uses the same CopyFrom static factories as Appraisal.CopyProperty().
    /// A property's ConstructionInspection is carried over via ConstructionInspection.CopyForNextInspection: the
    /// prior round's current progress becomes the new round's previous progress, and the new round's current starts
    /// equal to it (no progress yet; the inspector raises it). A condo's 100% base is pinned to 0, not inherited.
    /// </summary>
    private async Task<List<(Guid PriorPropertyId, AppraisalProperty NewProperty)>>
        CopyPropertiesFromPriorAppraisalAsync(
            Domain.Appraisals.Appraisal appraisal,
            Guid prevAppraisalId,
            CancellationToken cancellationToken)
    {
        var priorToNew = new List<(Guid, AppraisalProperty)>();
        var priorAppraisal = await dbContext.Appraisals
            .AsNoTracking()
            .AsSplitQuery()
            .Include(a => a.Properties)
            .ThenInclude(p => p.LandDetail)
            .ThenInclude(l => l!.Titles)
            .Include(a => a.Properties)
            .ThenInclude(p => p.BuildingDetail)
            .Include(a => a.Properties)
            .ThenInclude(p => p.CondoDetail)
            .Include(a => a.Properties)
            .ThenInclude(p => p.VehicleDetail)
            .Include(a => a.Properties)
            .ThenInclude(p => p.VesselDetail)
            .Include(a => a.Properties)
            .ThenInclude(p => p.MachineryDetail)
            .Include(a => a.Properties)
            .ThenInclude(p => p.LeaseAgreementDetail)
            .Include(a => a.Properties)
            .ThenInclude(p => p.RentalInfo)
            .Include(a => a.Properties)
            .ThenInclude(p => p.ConstructionInspection)
            .ThenInclude(ci => ci!.WorkDetails)
            .FirstOrDefaultAsync(a => a.Id == prevAppraisalId, cancellationToken);

        if (priorAppraisal is null)
        {
            logger.LogWarning(
                "CI copy: prior appraisal {PrevAppraisalId} not found. Appraisal will have no properties.",
                prevAppraisalId);
            return priorToNew;
        }

        foreach (var prior in priorAppraisal.Properties)
        {
            var pt = prior.PropertyType;
            AppraisalProperty? newProp = null;

            if (pt == PropertyType.Land)
            {
                newProp = appraisal.AddLandProperty();
                if (prior.LandDetail is not null)
                    newProp.SetLandDetail(LandAppraisalDetail.CopyFrom(prior.LandDetail, newProp.Id));
            }
            else if (pt == PropertyType.Building)
            {
                newProp = appraisal.AddBuildingProperty();
                if (prior.BuildingDetail is not null)
                    newProp.SetBuildingDetail(BuildingAppraisalDetail.CopyFrom(prior.BuildingDetail, newProp.Id));
            }
            else if (pt == PropertyType.LandAndBuilding)
            {
                newProp = appraisal.AddLandAndBuildingProperty();
                if (prior.LandDetail is not null && prior.BuildingDetail is not null)
                    newProp.SetLandAndBuildingDetails(
                        LandAppraisalDetail.CopyFrom(prior.LandDetail, newProp.Id),
                        BuildingAppraisalDetail.CopyFrom(prior.BuildingDetail, newProp.Id));
                else if (prior.LandDetail is not null)
                    newProp.SetLandDetail(LandAppraisalDetail.CopyFrom(prior.LandDetail, newProp.Id));
            }
            else if (pt == PropertyType.Condo)
            {
                newProp = appraisal.AddCondoProperty();
                if (prior.CondoDetail is not null)
                    newProp.SetCondoDetail(CondoAppraisalDetail.CopyFrom(prior.CondoDetail, newProp.Id));
            }
            else if (pt == PropertyType.Vehicle)
            {
                newProp = appraisal.AddVehicleProperty();
                if (prior.VehicleDetail is not null)
                    newProp.SetVehicleDetail(VehicleAppraisalDetail.CopyFrom(prior.VehicleDetail, newProp.Id));
            }
            else if (pt == PropertyType.Vessel)
            {
                newProp = appraisal.AddVesselProperty();
                if (prior.VesselDetail is not null)
                    newProp.SetVesselDetail(VesselAppraisalDetail.CopyFrom(prior.VesselDetail, newProp.Id));
            }
            else if (pt == PropertyType.Machinery)
            {
                newProp = appraisal.AddMachineryProperty();
                if (prior.MachineryDetail is not null)
                    newProp.SetMachineryDetail(MachineryAppraisalDetail.CopyFrom(prior.MachineryDetail, newProp.Id));
            }
            else if (pt == PropertyType.LeaseAgreementLand)
            {
                newProp = appraisal.AddLeaseAgreementLandProperty();
                if (prior.LandDetail is not null)
                    newProp.SetLandDetail(LandAppraisalDetail.CopyFrom(prior.LandDetail, newProp.Id));
                if (prior.LeaseAgreementDetail is not null)
                    newProp.SetLeaseAgreementDetail(LeaseAgreementDetail.CopyFrom(prior.LeaseAgreementDetail,
                        newProp.Id));
                if (prior.RentalInfo is not null)
                    newProp.SetRentalInfo(RentalInfo.CopyFrom(prior.RentalInfo, newProp.Id));
            }
            else if (pt == PropertyType.LeaseAgreementBuilding)
            {
                newProp = appraisal.AddLeaseAgreementBuildingProperty();
                if (prior.BuildingDetail is not null)
                    newProp.SetBuildingDetail(BuildingAppraisalDetail.CopyFrom(prior.BuildingDetail, newProp.Id));
                if (prior.LeaseAgreementDetail is not null)
                    newProp.SetLeaseAgreementDetail(LeaseAgreementDetail.CopyFrom(prior.LeaseAgreementDetail,
                        newProp.Id));
                if (prior.RentalInfo is not null)
                    newProp.SetRentalInfo(RentalInfo.CopyFrom(prior.RentalInfo, newProp.Id));
            }
            else if (pt == PropertyType.LeaseAgreementLandAndBuilding)
            {
                newProp = appraisal.AddLeaseAgreementLandAndBuildingProperty();
                if (prior.LandDetail is not null && prior.BuildingDetail is not null)
                    newProp.SetLandAndBuildingDetails(
                        LandAppraisalDetail.CopyFrom(prior.LandDetail, newProp.Id),
                        BuildingAppraisalDetail.CopyFrom(prior.BuildingDetail, newProp.Id));
                if (prior.LeaseAgreementDetail is not null)
                    newProp.SetLeaseAgreementDetail(LeaseAgreementDetail.CopyFrom(prior.LeaseAgreementDetail,
                        newProp.Id));
                if (prior.RentalInfo is not null)
                    newProp.SetRentalInfo(RentalInfo.CopyFrom(prior.RentalInfo, newProp.Id));
            }
            else
            {
                logger.LogWarning(
                    "CI copy: skipping property {PropertyId} with unsupported type {PropertyType} from prior appraisal {PrevAppraisalId}",
                    prior.Id, pt.Code, prevAppraisalId);
                continue;
            }

            // Prior current progress → new previous progress; the new current starts equal to it. A condo unit has no
            // server-derived base (pinned to 0 on every write), so a legacy non-zero one is not carried over.
            if (prior.ConstructionInspection is not null)
                newProp.SetConstructionInspection(
                    ConstructionInspection.CopyForNextInspection(
                        prior.ConstructionInspection, newProp.Id, pt.HasCondoDetail ? 0m : null));

            priorToNew.Add((prior.Id, newProp));

            logger.LogInformation(
                "CI copy: copied property {SourcePropertyId} ({PropertyType}) from prior appraisal {PrevAppraisalId}",
                prior.Id, pt.Code, prevAppraisalId);
        }

        return priorToNew;
    }

    /// <summary>
    /// Duplicates PropertyPhotoMapping rows from prior properties onto their new copies so the
    /// new appraisal carries forward the source's photos. Reuses the same GalleryPhotoId — the
    /// mapping is a join row pointing at the same gallery photo, not a blob copy.
    /// Must be called AFTER Phase 1 SaveChanges so newProperty.Id is populated.
    /// </summary>
    private async Task CopyPhotoMappingsFromPriorAsync(
        List<(Guid PriorPropertyId, AppraisalProperty NewProperty)> priorToNew,
        CancellationToken cancellationToken)
    {
        var priorPropertyIds = priorToNew.Select(t => t.PriorPropertyId).ToList();

        var sourceMappings = await dbContext.PropertyPhotoMappings
            .AsNoTracking()
            .Where(m => priorPropertyIds.Contains(m.AppraisalPropertyId))
            .ToListAsync(cancellationToken);

        if (sourceMappings.Count == 0)
            return;

        var newPropertyByPriorId = priorToNew.ToDictionary(t => t.PriorPropertyId, t => t.NewProperty);
        var linkedBy = currentUserService.Username
                       ?? currentUserService.UserId?.ToString()
                       ?? "System";

        foreach (var src in sourceMappings)
        {
            if (!newPropertyByPriorId.TryGetValue(src.AppraisalPropertyId, out var newProp))
                continue;

            var copy = PropertyPhotoMapping.Create(
                src.GalleryPhotoId,
                newProp.Id,
                src.PhotoPurpose,
                linkedBy);
            copy.SetSection(src.SectionReference);
            copy.SetSequence(src.SequenceNumber);
            if (src.IsThumbnail)
                copy.SetAsThumbnail();
            dbContext.PropertyPhotoMappings.Add(copy);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "CI copy: duplicated {Count} PropertyPhotoMapping rows from prior properties.",
            sourceMappings.Count);
    }

    /// <summary>
    /// Default grouping for a fresh appraisal: one PropertyGroup per collateral family present
    /// among its properties (see PropertyType.Family), since a group may not mix families. When
    /// only one family is present this reproduces the old behaviour exactly — a single group named
    /// "Group 1" holding every property.
    /// </summary>
    private static void CreateDefaultGroupsByFamily(Domain.Appraisals.Appraisal appraisal)
    {
        var families = appraisal.Properties.Select(p => p.PropertyType.Family).Distinct().ToList();

        if (families.Count <= 1)
        {
            var group = appraisal.CreateGroup("Group 1", "Auto-generated group for all properties");
            foreach (var property in appraisal.Properties)
                appraisal.AddPropertyToGroup(group.Id, property.Id);
            return;
        }

        var groupNumber = 1;
        foreach (var family in families)
        {
            var group = appraisal.CreateGroup($"Group {groupNumber}", "Auto-generated group for all properties");
            foreach (var property in appraisal.Properties.Where(p => p.PropertyType.Family == family))
                appraisal.AddPropertyToGroup(group.Id, property.Id);
            groupNumber++;
        }
    }

    /// <summary>
    /// Mirrors the prior appraisal's PropertyGroups (including names, descriptions, group numbers,
    /// and property→group mapping) onto the new CI appraisal. Replaces the default "Group 1" path
    /// so each cloned PricingAnalysis can attach to a corresponding new group via FK.
    /// Returns prior PropertyGroupId → new PropertyGroupId map for the pricing-clone phase.
    /// </summary>
    private async Task<Dictionary<Guid, Guid>> MirrorPriorGroupsFromPriorAsync(
        Domain.Appraisals.Appraisal appraisal,
        Guid prevAppraisalId,
        List<(Guid PriorPropertyId, AppraisalProperty NewProperty)> priorToNewProperties,
        CancellationToken cancellationToken)
    {
        var priorAppraisal = await dbContext.Appraisals
            .AsNoTracking()
            .Include(a => a.Groups)
            .FirstOrDefaultAsync(a => a.Id == prevAppraisalId, cancellationToken);

        var map = new Dictionary<Guid, Guid>();
        if (priorAppraisal is null)
        {
            logger.LogWarning(
                "CI mirror groups: prior appraisal {PrevAppraisalId} not found; falling back to default Group 1.",
                prevAppraisalId);
            CreateDefaultGroupsByFamily(appraisal);
            return map;
        }

        var newPropertyByPriorId = priorToNewProperties.ToDictionary(t => t.PriorPropertyId, t => t.NewProperty);

        foreach (var priorGroup in priorAppraisal.Groups.OrderBy(g => g.GroupNumber))
        {
            var newGroup = appraisal.CreateGroup(priorGroup.GroupName, priorGroup.Description);
            map[priorGroup.Id] = newGroup.Id;

            foreach (var item in priorGroup.Items.OrderBy(i => i.SequenceInGroup))
            {
                if (!newPropertyByPriorId.TryGetValue(item.AppraisalPropertyId, out var newProp))
                    continue; // prior property not copied (unsupported type) — skip
                // Prior groups may predate the one-family rule — mirror them verbatim.
                appraisal.AddPropertyToGroup(newGroup.Id, newProp.Id, enforceFamily: false);
            }
        }

        // Safety net — if no groups mirrored (e.g. prior appraisal had none), still attach properties
        // to a default group so downstream pricing/valuation flows have somewhere to live.
        if (map.Count == 0)
        {
            CreateDefaultGroupsByFamily(appraisal);
        }

        logger.LogInformation(
            "CI mirror groups: created {Count} group(s) on appraisal {AppraisalId} from prior {PrevAppraisalId}.",
            map.Count, appraisal.Id, prevAppraisalId);

        return map;
    }

    /// <summary>
    /// Clones every PricingAnalysis from the prior appraisal onto the new CI appraisal.
    /// Loads the full Approaches → Methods → children chain (incl. 1:1 method analyses with their
    /// nested collections) AsNoTracking, then constructs new aggregates via the domain Clone* factories.
    /// Status is reset to "Draft"; FinalAppraisedValue carries forward verbatim. The ValuationAnalyses
    /// summary is NOT re-derived via a domain event here — the clones are Added and invisible to the
    /// summary's SQL sum until they are saved — the caller recomputes it once POST-save via
    /// AppraisalValuationSummaryService.RecomputeAsync.
    /// </summary>
    private async Task ClonePricingFromPriorAsync(
        Guid prevAppraisalId,
        IReadOnlyDictionary<Guid, Guid> priorToNewGroupIds,
        IReadOnlyDictionary<Guid, Guid> priorToNewPropertyIds,
        CancellationToken cancellationToken)
    {
        var priorGroupIds = priorToNewGroupIds.Keys.ToList();
        if (priorGroupIds.Count == 0) return;

        var priorPricingAnalyses = await dbContext.PricingAnalyses
            .AsNoTracking()
            .AsSplitQuery()
            .Include(p => p.Approaches)
            .ThenInclude(a => a.Methods)
            .ThenInclude(m => m.ComparableLinks)
            .Include(p => p.Approaches)
            .ThenInclude(a => a.Methods)
            .ThenInclude(m => m.Calculations)
            .Include(p => p.Approaches)
            .ThenInclude(a => a.Methods)
            .ThenInclude(m => m.ComparativeFactors)
            .Include(p => p.Approaches)
            .ThenInclude(a => a.Methods)
            .ThenInclude(m => m.FactorScores)
            .Include(p => p.Approaches)
            .ThenInclude(a => a.Methods)
            .ThenInclude(m => m.MachineCostItems)
            .Include(p => p.Approaches)
            .ThenInclude(a => a.Methods)
            .ThenInclude(m => m.FinalValue)
            .Include(p => p.Approaches)
            .ThenInclude(a => a.Methods)
            .ThenInclude(m => m.RsqResult)
            .Include(p => p.Approaches)
            .ThenInclude(a => a.Methods)
            .ThenInclude(m => m.LeaseholdAnalysis!)
            .ThenInclude(l => l.LandGrowthPeriods)
            .Include(p => p.Approaches)
            .ThenInclude(a => a.Methods)
            .ThenInclude(m => m.LeaseholdAnalysis!)
            .ThenInclude(l => l.TableRows)
            .Include(p => p.Approaches)
            .ThenInclude(a => a.Methods)
            .ThenInclude(m => m.ProfitRentAnalysis!)
            .ThenInclude(pr => pr.GrowthPeriods)
            .Include(p => p.Approaches)
            .ThenInclude(a => a.Methods)
            .ThenInclude(m => m.ProfitRentAnalysis!)
            .ThenInclude(pr => pr.TableRows)
            .Include(p => p.Approaches)
            .ThenInclude(a => a.Methods)
            .ThenInclude(m => m.IncomeAnalysis!)
            .ThenInclude(i => i.Sections)
            .ThenInclude(s => s.Categories)
            .ThenInclude(c => c.Assumptions)
            .Include(p => p.Approaches)
            .ThenInclude(a => a.Methods)
            .ThenInclude(m => m.HypothesisAnalysis!)
            .ThenInclude(h => h.Uploads)
            .Include(p => p.Approaches)
            .ThenInclude(a => a.Methods)
            .ThenInclude(m => m.HypothesisAnalysis!)
            .ThenInclude(h => h.LandBuildingUnitRows)
            .Include(p => p.Approaches)
            .ThenInclude(a => a.Methods)
            .ThenInclude(m => m.HypothesisAnalysis!)
            .ThenInclude(h => h.CondominiumUnitRows)
            .Include(p => p.Approaches)
            .ThenInclude(a => a.Methods)
            .ThenInclude(m => m.HypothesisAnalysis!)
            .ThenInclude(h => h.CostItems)
            .ThenInclude(ci => ci.DepreciationPeriods)
            .Include(p => p.Approaches)
            .ThenInclude(a => a.Methods)
            .ThenInclude(m => m.HypothesisAnalysis!)
            .ThenInclude(h => h.ModelBuildingMappings)
            .Where(p => p.SubjectType == PricingAnalysisSubjectType.PropertyGroup
                        && p.AnchorId != null
                        && priorGroupIds.Contains(p.AnchorId.Value))
            .ToListAsync(cancellationToken);

        foreach (var prior in priorPricingAnalyses)
        {
            if (!priorToNewGroupIds.TryGetValue(prior.AnchorId!.Value, out var newGroupId))
                continue;

            var clone = PricingAnalysis.CloneForGroup(prior, newGroupId, priorToNewPropertyIds);
            dbContext.PricingAnalyses.Add(clone);
        }

        logger.LogInformation(
            "CI pricing clone: cloned {Count} PricingAnalysis row(s) from prior {PrevAppraisalId}.",
            priorPricingAnalyses.Count, prevAppraisalId);
    }

    /// <summary>
    /// Clones the prior appraisal's per-appraisal AppraisalComparable rows (and their
    /// ComparableAdjustment children) onto the new CI appraisal. MarketComparableId references
    /// carry forward unchanged — comparables are global.
    /// </summary>
    private async Task CloneAppraisalComparablesFromPriorAsync(
        Guid prevAppraisalId,
        Guid newAppraisalId,
        CancellationToken cancellationToken)
    {
        var priorComparables = await dbContext.AppraisalComparables
            .AsNoTracking()
            .Include(c => c.Adjustments)
            .Where(c => c.AppraisalId == prevAppraisalId)
            .ToListAsync(cancellationToken);

        foreach (var prior in priorComparables)
        {
            var clone = AppraisalComparable.CloneForAppraisal(prior, newAppraisalId);
            dbContext.AppraisalComparables.Add(clone);
        }

        logger.LogInformation(
            "CI comparables clone: cloned {Count} AppraisalComparable row(s) from prior {PrevAppraisalId}.",
            priorComparables.Count, prevAppraisalId);
    }

    /// <summary>
    /// Seeds the new block Project from the previous appraisal's own book: every unit (sold and
    /// unsold, so the reconcile popup can compare against the full list), with its sale status and
    /// its unit-level override rows copied as they are (the book values stay untouched).
    /// The collateral master is no longer read — sale status
    /// and corrections live in the book now (block unit maintenance).
    ///
    /// Tower- and project-level overrides are not seeded: the project header and towers are not
    /// seeded either.
    ///
    /// Fallback: if the prior appraisal has no project (or one of another shape), log a warning and
    /// leave the new project empty — parity with CI's null-prior handling.
    /// </summary>
    internal async Task SeedProjectUnitsFromPriorAsync(
        Project project,
        Guid prevAppraisalId,
        CancellationToken cancellationToken)
    {
        var prior = await dbContext.Projects
            .AsNoTracking()
            .Where(p => p.AppraisalId == prevAppraisalId)
            .Select(p => new { p.Id, p.ProjectType })
            .FirstOrDefaultAsync(cancellationToken);

        if (prior is null)
        {
            logger.LogWarning(
                "Block reappraisal seed: prior appraisal {PrevAppraisalId} has no project. " +
                "New project {ProjectId} will start with an empty unit list.",
                prevAppraisalId, project.Id);
            return;
        }

        var priorUnits = await dbContext.ProjectUnits
            .AsNoTracking()
            .Where(u => u.ProjectId == prior.Id)
            .OrderBy(u => u.SequenceNumber).ThenBy(u => u.Id)
            .ToListAsync(cancellationToken);

        var overrides = await dbContext.ProjectUnitOverrides
            .AsNoTracking()
            .Where(o => dbContext.ProjectUnits.Any(u => u.Id == o.ProjectUnitId && u.ProjectId == prior.Id))
            .ToDictionaryAsync(o => o.ProjectUnitId, cancellationToken);

        await SeedProjectUnitsAsync(project, prior.ProjectType, priorUnits, overrides, prevAppraisalId, cancellationToken);
    }

    /// <summary>The mapping half of the seed, separate so it can be tested without a database.</summary>
    internal async Task SeedProjectUnitsAsync(
        Project project,
        ProjectType priorProjectType,
        IReadOnlyList<ProjectUnit> priorUnits,
        IReadOnlyDictionary<Guid, ProjectUnitOverride> overrides,
        Guid prevAppraisalId,
        CancellationToken cancellationToken)
    {
        if (priorUnits.Count == 0)
        {
            logger.LogInformation(
                "Block reappraisal seed: prior appraisal {PrevAppraisalId} has no units. " +
                "New project {ProjectId} will start with an empty unit list.",
                prevAppraisalId, project.Id);
            return;
        }

        // Condo vs non-condo is a different unit shape, so don't seed it into this project.
        // LB and L share one shape, so they seed into each other.
        if (priorProjectType.Code is not ("U" or "LB" or "L")
            || (priorProjectType == ProjectType.Condo) != (project.ProjectType == ProjectType.Condo))
        {
            logger.LogWarning(
                "Block reappraisal seed: prior project type {PriorProjectType} differs from new project " +
                "{ProjectId} type {ProjectType} (prior appraisal {PrevAppraisalId}). Project will start with an empty unit list.",
                priorProjectType.Code, project.Id, project.ProjectType.Code, prevAppraisalId);
            return;
        }

        // The unit factory follows the project's type (the discriminator ImportUnits branches on),
        // so the units built here always match the branch ImportUnits takes.
        var isCondo = project.ProjectType == ProjectType.Condo;
        var hasStructures = project.ProjectType.HasStructures();

        var seededUnits = new List<ProjectUnit>(priorUnits.Count);

        foreach (var (src, idx) in priorUnits.Select((u, i) => (u, i)))
        {
            ProjectUnit unit;

            if (isCondo)
            {
                unit = ProjectUnit.CreateCondo(
                    projectId: project.Id,
                    uploadBatchId: Guid.Empty,       // ImportUnits sets the real batchId
                    sequenceNumber: idx + 1,
                    floorNumber: src.FloorNumber,
                    floorLevel: src.FloorLevel,
                    towerName: src.TowerName,
                    condoRegistrationNumber: src.CondoRegistrationNumber,
                    roomNumber: src.RoomNumber,
                    modelType: src.ModelType,
                    usableArea: src.UsableArea,
                    sellingPrice: src.SellingPrice);
            }
            else
            {
                unit = ProjectUnit.CreateLandAndBuilding(
                    projectId: project.Id,
                    uploadBatchId: Guid.Empty,       // ImportUnits sets the real batchId
                    sequenceNumber: idx + 1,
                    plotNumber: src.PlotNumber,
                    houseNumber: src.HouseNumber,
                    // Land has no models or buildings: a LB book must not leak them into an L project.
                    modelType: hasStructures ? src.ModelType : null,
                    numberOfFloors: hasStructures ? src.NumberOfFloors : null,
                    landArea: src.LandArea,
                    usableArea: hasStructures ? src.UsableArea : null,
                    sellingPrice: src.SellingPrice);
            }

            // Preserve sale state from the prior book.
            if (src.IsSold)
            {
                // Sold with an unknown purchase method (marked by a reappraisal re-match) or a Loan whose
                // bank was never recorded cannot satisfy SetSaleInfo's invariant; keep it as sold only.
                if (src.PurchaseBy is { } method
                    && !(method == UnitPurchaseMethod.Loan && string.IsNullOrWhiteSpace(src.LoanBankName)))
                    unit.SetSaleInfo(isSold: true, method, src.LoanBankName);
                else
                    unit.MarkSoldByReappraisal();
            }

            // The book is copied as it is; an override is copied as an override row, not applied to the
            // columns. Copying it is not a user edit, so no history row is written.
            if (overrides.TryGetValue(src.Id, out var ov))
            {
                var copy = ProjectUnitOverride.Create(unit.Id);
                copy.Replace(ov.ProjectName, ov.RoomNumber, ov.CondoRegistrationNumber, ov.FloorNumber, ov.UsableArea,
                    ov.BuildingNumber, ov.BuildingRegisterNumber, ov.BuildingNumberOfFloors, ov.PlotNumber,
                    ov.HouseNumber, ov.LandArea, ov.NumberOfFloors);
                dbContext.ProjectUnitOverrides.Add(copy);
            }

            seededUnits.Add(unit);
        }

        project.ImportUnits(
            "Seeded from previous appraisal", documentId: null, seededUnits, isSystemGenerated: true);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        var soldCount = seededUnits.Count(u => u.IsSold);
        logger.LogInformation(
            "Block reappraisal seed: seeded {Total} unit(s) ({Sold} sold, {Unsold} unsold) from the previous " +
            "appraisal {PrevAppraisalId} into new project {ProjectId}.",
            seededUnits.Count, soldCount, seededUnits.Count - soldCount, prevAppraisalId, project.Id);
    }
}
