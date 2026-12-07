using Appraisal.Domain.Projects.Events;
using Appraisal.Domain.Projects.Exceptions;

namespace Appraisal.Domain.Projects;

/// <summary>
/// Aggregate root for a Block-Condo or Block-Village (LandAndBuilding) project.
/// Replaces the dual CondoProject/VillageProject entities previously owned by the Appraisal aggregate.
/// 1:1 with Appraisal via AppraisalId (FK, cascade-delete from Appraisal).
/// ProjectType discriminates between the two project flavours; mutators enforce type guards.
/// </summary>
public class Project : Aggregate<Guid>
{
    // ----- Identity -----
    public Guid AppraisalId { get; private set; }
    public ProjectType ProjectType { get; private set; }

    // ----- Shared Project Info -----
    public string? ProjectName { get; private set; }
    public string? ProjectDescription { get; private set; }
    public string? Developer { get; private set; }
    /// <summary>
    /// Partial-precision launch date stored as a CE-canonical string. Allowed shapes:
    /// "YYYY", "YYYY-MM", "YYYY-MM-DD", or null. See <see cref="PartialDate.IsValid"/>.
    /// Display in BE/CE is a locale concern — converted at the UI boundary.
    /// </summary>
    public string? ProjectSaleLaunchDate { get; private set; }

    // Land Area
    public decimal? LandAreaRai { get; private set; }
    public decimal? LandAreaNgan { get; private set; }
    public decimal? LandAreaSquareWa { get; private set; }

    // Project Details
    public int? UnitForSaleCount { get; private set; }
    public int? NumberOfPhase { get; private set; }
    public string? LandOffice { get; private set; }

    // Location (value objects)
    public GpsCoordinate? Coordinates { get; private set; }
    public Address? Address { get; private set; }
    public string? Postcode { get; private set; }
    public string? HouseNumber { get; private set; }
    public string? Road { get; private set; }
    public string? Soi { get; private set; }

    // Utilities & Facilities (JSON lists)
    public List<string>? Utilities { get; private set; }
    public string? UtilitiesOther { get; private set; }
    public List<string>? Facilities { get; private set; }
    public string? FacilitiesOther { get; private set; }

    // Other
    public string? Remark { get; private set; }

    // ----- Construction Progress -----

    /// <summary>
    /// Whether the project is still being built. Only meaningful on a type that can carry a
    /// structure -- Create/Update drop it on bare Land, which is a subdivision of empty plots.
    /// <para>
    /// <see cref="Update"/> full-replaces this pair whenever the payload MENTIONS it, exactly as it
    /// does every other field — Save and Save-draft persist the same way, they only validate
    /// differently. The one exception is a payload that omits the flag entirely: a cleared flag is
    /// not read back as a blank (GetAppraisalResult reports an unset flag on a completed appraisal
    /// as 100% complete), so treating an omission as "clear it" would turn a recorded 45% into a
    /// reported 100% the moment an older client saved anything at all.
    /// </para>
    /// </summary>
    public bool? IsUnderConstruction { get; private set; }

    /// <summary>
    /// Overall construction progress of the whole project, 0-100. One figure for the project, not
    /// per tower/model/unit -- every unit of the project reports it. Fixed for the life of this
    /// appraisal; a later round of progress is captured by a new (re)appraisal, not by editing this.
    /// Only ever set while <see cref="IsUnderConstruction"/> is true and the type has structures:
    /// Create/Update drop it otherwise, so the two columns can never disagree.
    /// </summary>
    public decimal? ConstructionProgressPercent { get; private set; }

    // ----- Unit Price Source -----

    /// <summary>Whether the unit prices were calculated or imported from an Excel price list.</summary>
    public UnitPriceSource UnitPriceSource { get; private set; } = UnitPriceSource.Calculated;

    /// <summary>
    /// Last price-list import. Kept (not cleared) when the source goes back to Calculated, so the
    /// UI can still say what was imported before.
    /// </summary>
    public string? UnitPriceImportFileName { get; private set; }
    public DateTime? UnitPriceImportedAt { get; private set; }

    /// <summary>Username (code) of whoever ran the last import — not a user Guid.</summary>
    public string? UnitPriceImportedBy { get; private set; }

    // ----- Type-Specific Nullable Fields -----

    /// <summary>Condo only — built-on title deed number.</summary>
    public string? BuiltOnTitleDeedNumber { get; private set; }

    /// <summary>LandAndBuilding only — project license expiration date.</summary>
    public DateTime? LicenseExpirationDate { get; private set; }

    /// <summary>LandAndBuilding only — project construction license number.</summary>
    public string? LicenseNumber { get; private set; }

    // ----- Private Collections -----

    private readonly List<ProjectTower> _towers = [];
    private readonly List<ProjectModel> _models = [];
    private readonly List<ProjectUnit> _units = [];
    private readonly List<ProjectUnitUpload> _unitUploads = [];

    // ----- Read-Only Exposures -----

    public IReadOnlyList<ProjectTower> Towers => _towers.AsReadOnly();
    public IReadOnlyList<ProjectModel> Models => _models.AsReadOnly();
    public IReadOnlyList<ProjectUnit> Units => _units.AsReadOnly();
    public IReadOnlyList<ProjectUnitUpload> UnitUploads => _unitUploads.AsReadOnly();
    // UnitPrices are NOT a navigation on this aggregate; query via dbContext.ProjectUnitPrices.Where(p => unitIds.Contains(p.ProjectUnitId))

    // ----- 1:1 Children -----
    public ProjectPricingAssumption? PricingAssumption { get; private set; }
    public ProjectLand? Land { get; private set; }

    private Project()
    {
    }

    // =========================================================================
    // Factory
    // =========================================================================

    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S107:Methods should not have too many parameters")]
    public static Project Create(
        Guid appraisalId,
        ProjectType projectType,
        // Project Info
        string? projectName = null,
        string? projectDescription = null,
        string? developer = null,
        string? projectSaleLaunchDate = null,
        // Land Area
        decimal? landAreaRai = null,
        decimal? landAreaNgan = null,
        decimal? landAreaSquareWa = null,
        // Project Details
        int? unitForSaleCount = null,
        int? numberOfPhase = null,
        string? landOffice = null,
        // Location
        GpsCoordinate? coordinates = null,
        Address? address = null,
        string? postcode = null,
        string? houseNumber = null,
        string? road = null,
        string? soi = null,
        // Utilities & Facilities
        List<string>? utilities = null,
        string? utilitiesOther = null,
        List<string>? facilities = null,
        string? facilitiesOther = null,
        // Other
        string? remark = null,
        // Construction Progress
        bool? isUnderConstruction = null,
        decimal? constructionProgressPercent = null,
        // Type-specific
        string? builtOnTitleDeedNumber = null,
        DateTime? licenseExpirationDate = null,
        string? licenseNumber = null)
    {
        ValidateSharedFields(landAreaRai, landAreaNgan, landAreaSquareWa, unitForSaleCount, numberOfPhase,
            constructionProgressPercent);
        ValidateProjectSaleLaunchDate(projectSaleLaunchDate);
        ValidateTypeSpecificFields(projectType, builtOnTitleDeedNumber, licenseExpirationDate, licenseNumber);

        var project = new Project
        {
            Id = Guid.CreateVersion7(),
            AppraisalId = appraisalId,
            ProjectType = projectType,
            ProjectName = projectName,
            ProjectDescription = projectDescription,
            Developer = developer,
            ProjectSaleLaunchDate = projectSaleLaunchDate,
            LandAreaRai = landAreaRai,
            LandAreaNgan = landAreaNgan,
            LandAreaSquareWa = landAreaSquareWa,
            UnitForSaleCount = unitForSaleCount,
            NumberOfPhase = numberOfPhase,
            LandOffice = landOffice,
            Coordinates = coordinates,
            Address = address,
            Postcode = postcode,
            HouseNumber = houseNumber,
            Road = road,
            Soi = soi,
            Utilities = utilities,
            UtilitiesOther = utilitiesOther,
            Facilities = facilities,
            FacilitiesOther = facilitiesOther,
            Remark = remark,
            // Dropped on bare Land, and the percent dropped again unless the flag is ticked --
            // the same shape as the type-specific fields below. Keeps the pair from ever reading
            // "finished, 72% done", which a consumer that skipped the flag would take at face
            // value, and keeps construction data off a project that has nothing built on it.
            IsUnderConstruction = projectType.HasStructures() ? isUnderConstruction : null,
            ConstructionProgressPercent =
                projectType.HasStructures() && isUnderConstruction == true
                    ? constructionProgressPercent
                    : null,
            BuiltOnTitleDeedNumber = projectType == ProjectType.Condo ? builtOnTitleDeedNumber : null,
            LicenseExpirationDate = projectType.IsLandAndBuildingLike() ? licenseExpirationDate : null,
            LicenseNumber = projectType.IsLandAndBuildingLike() ? licenseNumber : null
        };

        project.AddDomainEvent(new ProjectCreatedEvent(project));
        return project;
    }

    // =========================================================================
    // Update shared fields
    // =========================================================================

    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S107:Methods should not have too many parameters")]
    public void Update(
        // Project Info
        string? projectName = null,
        string? projectDescription = null,
        string? developer = null,
        string? projectSaleLaunchDate = null,
        // Land Area
        decimal? landAreaRai = null,
        decimal? landAreaNgan = null,
        decimal? landAreaSquareWa = null,
        // Project Details
        int? unitForSaleCount = null,
        int? numberOfPhase = null,
        string? landOffice = null,
        // Location
        GpsCoordinate? coordinates = null,
        Address? address = null,
        string? postcode = null,
        string? houseNumber = null,
        string? road = null,
        string? soi = null,
        // Utilities & Facilities
        List<string>? utilities = null,
        string? utilitiesOther = null,
        List<string>? facilities = null,
        string? facilitiesOther = null,
        // Other
        string? remark = null,
        // Construction Progress
        bool? isUnderConstruction = null,
        decimal? constructionProgressPercent = null,
        // Type-specific
        string? builtOnTitleDeedNumber = null,
        DateTime? licenseExpirationDate = null,
        string? licenseNumber = null)
    {
        ValidateSharedFields(landAreaRai, landAreaNgan, landAreaSquareWa, unitForSaleCount, numberOfPhase,
            constructionProgressPercent);
        ValidateProjectSaleLaunchDate(projectSaleLaunchDate);
        ValidateTypeSpecificFields(ProjectType, builtOnTitleDeedNumber, licenseExpirationDate, licenseNumber);

        ProjectName = projectName;
        ProjectDescription = projectDescription;
        Developer = developer;
        ProjectSaleLaunchDate = projectSaleLaunchDate;
        LandAreaRai = landAreaRai;
        LandAreaNgan = landAreaNgan;
        LandAreaSquareWa = landAreaSquareWa;
        UnitForSaleCount = unitForSaleCount;
        NumberOfPhase = numberOfPhase;
        LandOffice = landOffice;
        Coordinates = coordinates;
        Address = address;
        Postcode = postcode;
        HouseNumber = houseNumber;
        Road = road;
        Soi = soi;
        Utilities = utilities;
        UtilitiesOther = utilitiesOther;
        Facilities = facilities;
        FacilitiesOther = facilitiesOther;
        Remark = remark;
        // The one pair that is NOT full-replaced. Every other field here degrades to a blank when a
        // payload omits it; this one degrades to a confident wrong number, because a cleared value
        // is stored as NULL and NULL on a completed appraisal is read downstream as 100% complete.
        // Both arriving null therefore means "this writer had nothing to say", not "clear it": the
        // API and the form release from separate repos, so during a rolling deploy an older bundle
        // that never learned these fields would otherwise wipe a recorded 45% into a reported 100%.
        // Nothing can set either back to null once set, and nothing needs to -- unticking the box
        // stores an explicit false, which nulls the percent through the arm below.
        //
        // The FLAG alone opens the gate, never the percent: a payload carrying a stray percent with
        // no flag is exactly the "clamp lost a race" case the final validator anticipates, and
        // letting it in would assign the missing flag as null and wipe a stored true -- the precise
        // failure this guard exists to stop.
        if (isUnderConstruction is not null)
        {
            var applicable = ProjectType.HasStructures();

            // A type that carries no structures DISCARDS the pair, exactly as Create does. Throwing
            // instead was tried twice and is wrong twice over: the throw lands after this method has
            // already assigned name, land area, address and the rest, and TransactionalBehavior
            // rolls the whole save back -- so a rejected checkbox silently takes every other edit
            // on the page with it, naming a type ("L") the screen never showed. And Create accepts
            // and drops the identical input, so the two halves of the same aggregate would answer
            // the same payload in opposite ways. The UI path is closed on the form instead:
            // ProjectInfoForm hides these fields when the LOADED project type is "L", rather than
            // the route's, which always says "LB".
            // Save and Save-draft persist identically; the ONLY difference between them is how
            // strict the validator was. So a payload that ticks the flag and sends no percent
            // stores exactly that -- it does not keep the number that was there before. Clearing
            // the input and pressing Save draft is a real edit, not an accident to be undone.
            //
            // A (true, null) row is therefore reachable and can survive to completion, since the
            // final validator demands a percent only when the REQUEST ticks the flag and this
            // block is skipped entirely when the request's flag is null. GetAppraisalResult then
            // reports null rather than a number -- absent, not invented, which is the safe way to
            // be wrong. Closing that needs the validator to read the STORED flag: the
            // DB-read-in-validator change deferred in SaveProjectCommandValidator's KNOWN GAP.
            IsUnderConstruction = applicable ? isUnderConstruction : null;
            ConstructionProgressPercent =
                applicable && isUnderConstruction == true ? constructionProgressPercent : null;
        }
        BuiltOnTitleDeedNumber = ProjectType == ProjectType.Condo ? builtOnTitleDeedNumber : null;
        LicenseExpirationDate = ProjectType.IsLandAndBuildingLike() ? licenseExpirationDate : null;
        LicenseNumber = ProjectType.IsLandAndBuildingLike() ? licenseNumber : null;
    }

    // =========================================================================
    // Tower management (Condo only)
    // =========================================================================

    public ProjectTower AddTower()
    {
        RequireCondo(nameof(AddTower));
        var tower = ProjectTower.Create(Id);
        _towers.Add(tower);
        return tower;
    }

    public ProjectTower AddTower(string towerName)
    {
        RequireCondo(nameof(AddTower));
        var tower = ProjectTower.Create(Id, towerName);
        _towers.Add(tower);
        return tower;
    }

    public ProjectTower UpdateTower(Guid towerId)
    {
        RequireCondo(nameof(UpdateTower));
        return _towers.FirstOrDefault(t => t.Id == towerId)
               ?? throw new InvalidProjectStateException($"Project tower {towerId} not found");
    }

    public void RemoveTower(Guid towerId)
    {
        RequireCondo(nameof(RemoveTower));
        var tower = _towers.FirstOrDefault(t => t.Id == towerId)
                    ?? throw new InvalidProjectStateException($"Project tower {towerId} not found");

        // Guard against the FK constraint: ProjectModels.ProjectTowerId is OnDelete=Restrict,
        // so SaveChanges would throw if any model still points at this tower. Surface a clear
        // domain error instead of letting the constraint violation bubble up.
        if (_models.Any(m => m.ProjectTowerId == towerId))
            throw new InvalidProjectStateException(
                $"Cannot remove tower {towerId} — one or more models still reference it. " +
                "Reassign or delete those models first.");

        _towers.Remove(tower);
    }

    // =========================================================================
    // Model management (both types)
    // =========================================================================

    /// <summary>
    /// Adds a new model to this project.
    /// <para>
    /// Condo: <paramref name="projectTowerId"/> must be non-null and must reference an existing tower in this project.
    /// Uniqueness is enforced on <c>(ProjectTowerId, ModelName)</c> within the project.
    /// </para>
    /// <para>
    /// LandAndBuilding: <paramref name="projectTowerId"/> must be null.
    /// Uniqueness is enforced on <c>ModelName</c> within the project.
    /// </para>
    /// </summary>
    public ProjectModel AddModel(Guid? projectTowerId = null, string? modelName = null)
    {
        RequireStructures(nameof(AddModel));
        ValidateModelTowerInvariant(projectTowerId, modelName, excludeModelId: null);

        // Use the name factory so ModelName is set immediately for future uniqueness checks
        // within the same unit of work (e.g. bulk import adding multiple models in one call).
        var model = string.IsNullOrWhiteSpace(modelName)
            ? ProjectModel.Create(Id)
            : ProjectModel.Create(Id, modelName);
        model.SetProjectTowerId(projectTowerId);
        _models.Add(model);
        return model;
    }

    /// <summary>Retrieves an existing model for mutation and re-validates tower/uniqueness invariants.</summary>
    /// <param name="modelId">The ID of the model to update.</param>
    /// <param name="projectTowerId">The new tower ID (Condo) or null (LandAndBuilding).</param>
    /// <param name="modelName">The new model name (used for uniqueness check).</param>
    public ProjectModel UpdateModel(Guid modelId, Guid? projectTowerId = null, string? modelName = null)
    {
        RequireStructures(nameof(UpdateModel));
        var model = _models.FirstOrDefault(m => m.Id == modelId)
                    ?? throw new InvalidProjectStateException($"Project model {modelId} not found");

        ValidateModelTowerInvariant(projectTowerId, modelName, excludeModelId: modelId);

        model.SetProjectTowerId(projectTowerId);
        return model;
    }

    public void RemoveModel(Guid modelId)
    {
        var model = _models.FirstOrDefault(m => m.Id == modelId)
                    ?? throw new InvalidProjectStateException($"Project model {modelId} not found");
        _models.Remove(model);
    }

    /// <summary>Drops every tower and model image showing a deleted gallery photo (see the tower / model).</summary>
    public void RemoveImagesOfPhoto(Guid galleryPhotoId)
    {
        foreach (var tower in _towers)
            tower.RemoveImagesOfPhoto(galleryPhotoId);
        foreach (var model in _models)
            model.RemoveImagesOfPhoto(galleryPhotoId);
    }

    // =========================================================================
    // Unit import (branches internally on ProjectType)
    // =========================================================================

    /// <summary>
    /// Imports a batch of project units from a CSV upload without destroying previously-calculated
    /// unit prices. Units are appended; duplicates are detected by UploadBatchId (a second call
    /// with the same batchId throws <see cref="InvalidProjectStateException"/>).
    /// To explicitly replace all units (and lose existing prices), call <see cref="ReplaceUnits"/> instead.
    /// </summary>
    public ProjectUnitUpload ImportUnits(
        string fileName, Guid? documentId, List<ProjectUnit> units, bool isSystemGenerated = false)
    {
        var upload = ProjectUnitUpload.Create(Id, fileName, documentId, isSystemGenerated);
        upload.RecordAdded(units.Count);
        _unitUploads.Add(upload);

        // Guard against re-importing the same batch
        if (_units.Any(u => u.UploadBatchId == upload.Id))
            throw new InvalidProjectStateException(
                $"Upload batch '{upload.Id}' has already been imported for this project.");

        // Mark previous uploads as unused; mark this one as used
        foreach (var existing in _unitUploads.Where(u => u.IsUsed && u.Id != upload.Id))
            existing.MarkAsUnused();
        upload.MarkAsUsed();

        foreach (var unit in units)
        {
            unit.SetUploadBatchId(upload.Id);
            _units.Add(unit);
        }

        if (ProjectType == ProjectType.Condo)
        {
            AutoCreateCondoTowersAndModels();
            LinkCondoUnitsToTowersAndModels();
        }
        else if (ProjectType.HasStructures()) // Land has no models: its units carry no ModelType
        {
            AutoCreateLandAndBuildingModels();
            LinkLandAndBuildingUnitsToModels();
        }

        return upload;
    }

    /// <summary>
    /// Replaces ALL existing units with the new batch, clearing any previously-calculated or imported unit
    /// prices (cascade via FK) and the last price-import metadata. Use this only for an explicit "reset units" action.
    /// </summary>
    public ProjectUnitUpload ReplaceUnits(string fileName, Guid? documentId, List<ProjectUnit> units)
    {
        var upload = ProjectUnitUpload.Create(Id, fileName, documentId);
        upload.RecordAdded(units.Count);
        _unitUploads.Add(upload);

        // Mark previous uploads as unused; mark this one as used
        foreach (var existing in _unitUploads.Where(u => u.IsUsed && u.Id != upload.Id))
            existing.MarkAsUnused();
        upload.MarkAsUsed();

        // Destructive clear — cascade FK will remove associated ProjectUnitPrice rows
        _units.Clear();

        // The imported price list went with those rows; the source flag itself is left as it is.
        UnitPriceImportFileName = null;
        UnitPriceImportedAt = null;
        UnitPriceImportedBy = null;

        foreach (var unit in units)
        {
            unit.SetUploadBatchId(upload.Id);
            _units.Add(unit);
        }

        if (ProjectType == ProjectType.Condo)
        {
            AutoCreateCondoTowersAndModels();
            LinkCondoUnitsToTowersAndModels();
        }
        else if (ProjectType.HasStructures()) // Land has no models: its units carry no ModelType
        {
            AutoCreateLandAndBuildingModels();
            LinkLandAndBuildingUnitsToModels();
        }

        return upload;
    }

    /// <summary>
    /// Records an upload-history row WITHOUT touching units. Used by the block-reappraisal
    /// re-match flow (which reconciles existing seeded units rather than replacing them), so the
    /// revised Excel still appears in the Unit Listing "Upload History". Marks this upload as the
    /// current "Used" one and the previous uploads as unused, mirroring <see cref="ReplaceUnits"/>.
    /// </summary>
    public ProjectUnitUpload RecordReappraisalUpload(
        string fileName,
        Guid? documentId,
        List<ProjectUnit>? addedUnits = null,
        int matchedUnsold = 0,
        int autoSold = 0,
        int updated = 0)
    {
        var upload = ProjectUnitUpload.Create(Id, fileName, documentId);
        upload.RecordRematchOutcome(matchedUnsold, autoSold, addedUnits?.Count ?? 0, updated);
        _unitUploads.Add(upload);

        foreach (var existing in _unitUploads.Where(u => u.IsUsed && u.Id != upload.Id))
            existing.MarkAsUnused();
        upload.MarkAsUsed();

        if (addedUnits is { Count: > 0 })
        {
            // New inventory is APPENDED. Sequence numbers continue from the highest in use rather
            // than being re-derived across the whole list, so the units already on screen — and
            // already numbered — keep the positions the appraiser has been working with.
            var nextSequence = _units.Count == 0 ? 1 : _units.Max(u => u.SequenceNumber) + 1;

            foreach (var unit in addedUnits)
            {
                unit.SetUploadBatchId(upload.Id);
                unit.SetSequenceNumber(nextSequence++);
                _units.Add(unit);
            }

            LinkUnitsToTowersAndModels(addedUnits);
        }

        return upload;
    }

    // =========================================================================
    // Pricing assumption (type-aware)
    // =========================================================================

    /// <summary>
    /// Returns the existing PricingAssumption or creates a new one.
    /// Caller must subsequently call UpdateCondo/UpdateLandAndBuilding on the returned entity.
    /// </summary>
    public ProjectPricingAssumption GetOrCreatePricingAssumption()
    {
        if (PricingAssumption is null)
        {
            PricingAssumption = ProjectPricingAssumption.Create(Id);
        }

        return PricingAssumption;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S107:Methods should not have too many parameters")]
    public ProjectPricingAssumption SetCondoPricingAssumption(
        string? locationMethod,
        decimal? cornerAdjustment,
        decimal? edgeAdjustment,
        decimal? poolViewAdjustment,
        decimal? southAdjustment,
        decimal? otherAdjustment,
        int? floorIncrementEveryXFloor,
        decimal? floorIncrementAmount,
        decimal? forceSalePercentage)
    {
        RequireCondo(nameof(SetCondoPricingAssumption));

        if (PricingAssumption is null)
            PricingAssumption = ProjectPricingAssumption.Create(Id);

        PricingAssumption.UpdateCondo(
            locationMethod, cornerAdjustment, edgeAdjustment,
            poolViewAdjustment, southAdjustment, otherAdjustment,
            floorIncrementEveryXFloor, floorIncrementAmount, forceSalePercentage);

        return PricingAssumption;
    }

    public ProjectPricingAssumption SetLandAndBuildingPricingAssumption(
        string? locationMethod,
        decimal? cornerAdjustment,
        decimal? edgeAdjustment,
        decimal? nearGardenAdjustment,
        decimal? otherAdjustment,
        decimal? landIncreaseDecreaseRate,
        decimal? forceSalePercentage)
    {
        RequireLandAndBuildingLike(nameof(SetLandAndBuildingPricingAssumption));

        if (PricingAssumption is null)
            PricingAssumption = ProjectPricingAssumption.Create(Id);

        PricingAssumption.UpdateLandAndBuilding(
            locationMethod, cornerAdjustment, edgeAdjustment,
            nearGardenAdjustment, otherAdjustment, landIncreaseDecreaseRate, forceSalePercentage);

        return PricingAssumption;
    }

    // =========================================================================
    // Land (LandAndBuilding only)
    // =========================================================================

    public ProjectLand SetLand(ProjectLand land)
    {
        RequireLandAndBuildingLike(nameof(SetLand));
        Land = land;
        return Land;
    }

    public ProjectLand GetOrCreateLand()
    {
        RequireLandAndBuildingLike(nameof(GetOrCreateLand));
        if (Land is null)
            Land = ProjectLand.Create(Id);
        return Land;
    }

    // =========================================================================
    // Unit price calculation (pure domain logic; handler upserts the results)
    // =========================================================================

    /// <summary>
    /// Calculates unit prices for all units in this project.
    /// Returns a list of (unitId, updatedPrice) pairs. The handler upserts these against
    /// the database, decoupling the business rules from persistence concerns.
    /// Throws <see cref="InvalidProjectStateException"/> if PricingAssumption is not set.
    /// </summary>
    /// <param name="existingPriceMap">Existing unit price rows keyed by ProjectUnitId (for upsert).</param>
    /// <param name="standardPriceByModelId">
    ///   PricingAnalysis.FinalAppraisedValue per ProjectModel.Id — fetched by the handler from
    ///   <c>IPricingAnalysisRepository.GetProjectModelPricingSummariesAsync</c>. PricingAnalysis is a
    ///   separate aggregate; the domain must not navigate to it directly.
    /// </param>
    /// <param name="ratesByCode">
    ///   Fire-insurance coverage rate (Baht/sq.m.) keyed by <c>FireInsuranceCode</c> — fetched by the
    ///   handler from <c>Appraisal.Application.Features.FireInsuranceRates.GetFireInsuranceRates.GetFireInsuranceRatesQuery</c>. Coverage
    ///   rates are Parameter-module reference data; the domain must not navigate to it directly.
    /// </param>
    /// <param name="forceSalePercentage">
    ///   Force-sale % applied to every unit, resolved by the handler (project assumption, else the system
    ///   default, else 70). Always supplied so a block's forced-sale total (the sum of the units' prices)
    ///   is never zero just because the assumption left the % blank. The per-appraisal Decision Summary
    ///   override is deliberately not part of it.
    /// </param>
    public IReadOnlyList<ProjectUnitPrice> CalculateUnitPrices(
        IReadOnlyDictionary<Guid, ProjectUnitPrice> existingPriceMap,
        IReadOnlyDictionary<Guid, decimal?> standardPriceByModelId,
        IReadOnlyDictionary<string, decimal> ratesByCode,
        decimal forceSalePercentage)
    {
        if (PricingAssumption is null)
            throw new InvalidProjectStateException(
                "Pricing assumptions must be set before calculating prices.");

        // TODO(Land): LandAndBuildingLike path — both LB and Land use the same calculation in v1
        return ProjectType == ProjectType.Condo
            ? CalculateCondoUnitPrices(existingPriceMap, standardPriceByModelId, ratesByCode, forceSalePercentage)
            : CalculateLandAndBuildingUnitPrices(existingPriceMap, standardPriceByModelId, ratesByCode, forceSalePercentage);
    }

    private const decimal FallbackForceSalePercentage = 70m;

    private static bool IsValidForceSalePercentage(decimal? percent) => percent is >= 0 and <= 100;

    /// <summary>The system default if it is within 0..100, else 70.</summary>
    public static decimal SystemDefaultOrFallback(decimal? systemDefault) =>
        IsValidForceSalePercentage(systemDefault) ? systemDefault!.Value : FallbackForceSalePercentage;

    /// <summary>
    /// Force-sale % every calculated unit price uses: the assumption's own when within 0..100 (0% is a real
    /// value), else the system default, else 70. Ignores the per-appraisal Decision Summary override.
    /// </summary>
    public static decimal ResolveForceSalePercentage(decimal? own, decimal? systemDefault) =>
        IsValidForceSalePercentage(own) ? own!.Value : SystemDefaultOrFallback(systemDefault);

    public decimal EffectiveForceSalePercentage(decimal? systemDefault) =>
        ResolveForceSalePercentage(PricingAssumption?.ForceSalePercentage, systemDefault);

    /// <summary>Records that the unit prices now come from an imported price list.</summary>
    public void MarkUnitPricesImported(string fileName, DateTime importedAt, string? importedBy)
    {
        UnitPriceSource = UnitPriceSource.Imported;
        UnitPriceImportFileName = fileName;
        UnitPriceImportedAt = importedAt;
        UnitPriceImportedBy = importedBy;
    }

    /// <summary>Records that the unit prices were (re)calculated. Import metadata is kept.</summary>
    public void MarkUnitPricesCalculated() => UnitPriceSource = UnitPriceSource.Calculated;

    /// <summary>
    /// Returns the coverage rate for a fire-insurance condition, or null if the condition is
    /// null/empty or has no matching rate. Callers rely on null (not zero) to trigger their
    /// own <c>??</c> fallback to a manually-entered CoverageAmount.
    /// </summary>
    private static decimal? LookupRate(IReadOnlyDictionary<string, decimal> ratesByCode, string? condition)
    {
        if (string.IsNullOrEmpty(condition)) return null;
        return ratesByCode.TryGetValue(condition, out var rate) ? rate : null;
    }

    private IReadOnlyList<ProjectUnitPrice> CalculateCondoUnitPrices(
        IReadOnlyDictionary<Guid, ProjectUnitPrice> existingPriceMap,
        IReadOnlyDictionary<Guid, decimal?> standardPriceByModelId,
        IReadOnlyDictionary<string, decimal> ratesByCode,
        decimal forceSalePercentage)
    {
        var assumption = PricingAssumption!;
        var hasPersistedAssumptions = assumption.ModelAssumptions.Count > 0;

        var modelLookup = hasPersistedAssumptions
            ? assumption.ModelAssumptions
                .GroupBy(ma => ma.ProjectModelId)
                .ToDictionary(g => g.Key, g =>
                {
                    var ma = g.First();
                    // StandardPrice comes from PricingAnalysis.FinalAppraisedValue (supplied by handler).
                    var model = _models.FirstOrDefault(m => m.Id == ma.ProjectModelId);
                    var stdPrice = model is not null && standardPriceByModelId.TryGetValue(model.Id, out var p) ? p : null;
                    return (
                        StandardPrice: stdPrice ?? 0m,
                        CoverageAmount: LookupRate(ratesByCode, model?.FireInsuranceCode) ?? ma.CoverageAmount);
                })
            : _models
                .GroupBy(m => m.Id)
                .ToDictionary(g => g.Key, g =>
                {
                    var first = g.First();
                    var stdPrice = standardPriceByModelId.TryGetValue(first.Id, out var p) ? p : null;
                    return (
                        StandardPrice: stdPrice ?? 0m,
                        CoverageAmount: LookupRate(ratesByCode, first.FireInsuranceCode));
                });

        var results = new List<ProjectUnitPrice>();

        foreach (var unit in _units)
        {
            var unitPrice = existingPriceMap.TryGetValue(unit.Id, out var existing)
                ? existing
                : ProjectUnitPrice.Create(unit.Id);

            decimal standardPrice = 0m;
            decimal? coverageAmount = null;
            if (unit.ProjectModelId is Guid unitModelId && modelLookup.TryGetValue(unitModelId, out var matched))
            {
                standardPrice = matched.StandardPrice;
                coverageAmount = Math.Round(
                    (matched.CoverageAmount * unit.UsableArea ?? 0m) / 1000, MidpointRounding.AwayFromZero) * 1000;
            }

            var rawLocationAdjustment = 0m;
            if (unitPrice.IsCorner) rawLocationAdjustment += assumption.CornerAdjustment ?? 0m;
            if (unitPrice.IsEdge) rawLocationAdjustment += assumption.EdgeAdjustment ?? 0m;
            if (unitPrice.IsPoolView) rawLocationAdjustment += assumption.PoolViewAdjustment ?? 0m;
            if (unitPrice.IsSouth) rawLocationAdjustment += assumption.SouthAdjustment ?? 0m;
            if (unitPrice.IsOther) rawLocationAdjustment += assumption.OtherAdjustment ?? 0m;

            // adjustPriceLocation is stored as the raw flag-adjustment total (no method scaling).
            // The configured LocationMethod only kicks in when folding it into totalAppraisalValue.
            var adjustPriceLocation = rawLocationAdjustment;

            var usableAreaForCondo = unit.UsableArea ?? 0m;
            var standardPriceTotal = standardPrice * usableAreaForCondo;
            var locationContribution = ApplyLocationMethod(
                adjustPriceLocation,
                assumption.LocationMethod,
                standardPriceTotal,
                usableAreaForCondo);

            var priceIncrementPerFloor = 0m;
            if (unit.FloorLevel.HasValue
                && assumption.FloorIncrementEveryXFloor.HasValue
                && assumption.FloorIncrementEveryXFloor.Value > 0
                && assumption.FloorIncrementAmount.HasValue)
            {
                var floorGroups = (unit.FloorLevel.Value - 1) / assumption.FloorIncrementEveryXFloor.Value;
                priceIncrementPerFloor = floorGroups * assumption.FloorIncrementAmount.Value;
            }

            var totalAppraisalValue = standardPriceTotal + locationContribution + priceIncrementPerFloor;
            var totalAppraisalValueRounded = Math.Round(totalAppraisalValue, 0, MidpointRounding.AwayFromZero);
            var forceSellingPrice =
                Math.Round(totalAppraisalValueRounded * forceSalePercentage / 100m / 1000, 0, MidpointRounding.AwayFromZero) * 1000;

            unitPrice.UpdateCondoCalculatedValues(
                adjustPriceLocation, standardPrice, priceIncrementPerFloor,
                totalAppraisalValue, totalAppraisalValueRounded, forceSellingPrice, coverageAmount);

            results.Add(unitPrice);
        }

        return results.AsReadOnly();
    }

    private IReadOnlyList<ProjectUnitPrice> CalculateLandAndBuildingUnitPrices(
        IReadOnlyDictionary<Guid, ProjectUnitPrice> existingPriceMap,
        IReadOnlyDictionary<Guid, decimal?> standardPriceByModelId,
        IReadOnlyDictionary<string, decimal> ratesByCode,
        decimal forceSalePercentage)
    {
        var assumption = PricingAssumption!;

        // Land-only has no models: ignore any left over from before the type had none, so their
        // standard price, standard land area and fire code cannot reach a unit.
        var hasModels = ProjectType.HasStructures();

        var modelAssumptionMap = hasModels
            ? assumption.ModelAssumptions
                .Where(ma => ma.ModelType != null)
                .GroupBy(ma => ma.ModelType!)
                .ToDictionary(g => g.Key, g => g.First())
            : [];

        var projectModelMap = hasModels
            ? _models
                .Where(m => m.ModelName != null)
                .GroupBy(m => m.ModelName!)
                .ToDictionary(g => g.Key, g => g.First())
            : [];

        var results = new List<ProjectUnitPrice>();

        foreach (var unit in _units)
        {
            var unitPrice = existingPriceMap.TryGetValue(unit.Id, out var existing)
                ? existing
                : ProjectUnitPrice.Create(unit.Id);

            ProjectModelAssumption? modelAssumption = null;
            if (unit.ModelType != null && modelAssumptionMap.TryGetValue(unit.ModelType, out var matchedAssumption))
                modelAssumption = matchedAssumption;

            var standardLandArea = 0m;
            var standardPrice = 0m;
            string? fireInsuranceCode = null;
            if (unit.ModelType != null && projectModelMap.TryGetValue(unit.ModelType, out var projectModel))
            {
                standardLandArea = projectModel.StandardLandArea ?? 0m;
                // StandardPrice is the model's total appraised value (Baht) — NOT per sq.m.
                // Do not multiply by usable area for LB.
                // FinalAppraisedValue is supplied by the handler from IPricingAnalysisRepository.
                standardPrice = standardPriceByModelId.TryGetValue(projectModel.Id, out var sp) ? sp ?? 0m : 0m;
                fireInsuranceCode = projectModel.FireInsuranceCode;

            }

            var usableArea = unit.UsableArea ?? 0m;
            var rawCoverageAmount = (LookupRate(ratesByCode, fireInsuranceCode) ?? modelAssumption?.CoverageAmount) * usableArea;
            var coverageAmount = rawCoverageAmount.HasValue
                ? Math.Round(rawCoverageAmount.Value / 1000, MidpointRounding.AwayFromZero) * 1000
                : (decimal?)null;

            var landArea = unit.LandArea ?? 0m;
            var landIncreaseDecreaseRate = assumption.LandIncreaseDecreaseRate ?? 0m;
            var landIncreaseDecreaseAmount = (landArea - standardLandArea) * landIncreaseDecreaseRate;

            // adjustPriceLocation is stored as the raw flag-adjustment total (no method scaling).
            // The configured LocationMethod only kicks in when folding it into totalAppraisalValue.
            // LB scales by LandArea (sq.wa) — not UsableArea (sq.m).
            var adjustPriceLocation = SumLBLocationAdjustments(assumption, unitPrice);
            // Land has no model standard price: the percentage applies to the land value instead.
            var percentageBase = hasModels ? standardPrice : landArea * landIncreaseDecreaseRate;
            var locationContribution = ApplyLocationMethod(
                adjustPriceLocation,
                assumption.LocationMethod,
                percentageBase,
                landArea);

            var totalAppraisalValue = standardPrice + landIncreaseDecreaseAmount + locationContribution;
            var totalAppraisalValueRounded = RoundToNearest10000(totalAppraisalValue);
            var forceSellingPrice =
                Math.Round(totalAppraisalValueRounded * forceSalePercentage / 100m / 1000, 0, MidpointRounding.AwayFromZero) * 1000;

            unitPrice.UpdateLandAndBuildingCalculatedValues(
                landIncreaseDecreaseAmount, adjustPriceLocation, standardPrice,
                totalAppraisalValue, totalAppraisalValueRounded, forceSellingPrice, coverageAmount);

            results.Add(unitPrice);
        }

        return results.AsReadOnly();
    }

    private static decimal SumLBLocationAdjustments(
        ProjectPricingAssumption assumption,
        ProjectUnitPrice unitPrice)
    {
        var rawAdjustment = 0m;
        if (unitPrice.IsCorner) rawAdjustment += assumption.CornerAdjustment ?? 0m;
        if (unitPrice.IsEdge) rawAdjustment += assumption.EdgeAdjustment ?? 0m;
        if (unitPrice.IsNearGarden) rawAdjustment += assumption.NearGardenAdjustment ?? 0m;
        if (unitPrice.IsOther) rawAdjustment += assumption.OtherAdjustment ?? 0m;
        return rawAdjustment;
    }

    /// <summary>
    /// Applies the configured LocationMethod to a raw per-attribute adjustment.
    /// "AdjustPriceSqm"        → scales by area (Condo: UsableArea sq.m; LB: LandArea sq.wa).
    /// "AdjustPricePercentage" → percent of the area-based standard price.
    /// "Lumpsum"               → flat baht amount, applied as-is (no area / percentage multiplier).
    /// otherwise               → treated as a flat baht amount (legacy default).
    /// </summary>
    private static decimal ApplyLocationMethod(
        decimal rawAdjustment,
        string? locationMethod,
        decimal standardPriceTotal,
        decimal areaMultiplier) => locationMethod switch
        {
            "AdjustPriceSqm" => rawAdjustment * areaMultiplier,
            "AdjustPricePercentage" => standardPriceTotal * rawAdjustment / 100m,
            "Lumpsum" => rawAdjustment,
            _ => rawAdjustment,
        };

    private static decimal RoundToNearest10000(decimal value)
        => Math.Round(value / 10000m, MidpointRounding.AwayFromZero) * 10000m;

    // =========================================================================
    // Type guards
    // =========================================================================

    private void RequireCondo(string operationName)
    {
        if (ProjectType != ProjectType.Condo)
            throw new InvalidProjectStateException(
                $"Operation '{operationName}' is only valid for Condo projects. Current type: {ProjectType}.");
    }

    private void RequireStructures(string operationName)
    {
        if (!ProjectType.HasStructures())
            throw new InvalidProjectStateException(
                $"Operation '{operationName}' is only valid for projects with structures (Condo or LandAndBuilding). Current type: {ProjectType}.");
    }

    private void RequireLandAndBuildingLike(string operationName)
    {
        // TODO(Land): Both LandAndBuilding and Land are accepted here in v1.
        if (!ProjectType.IsLandAndBuildingLike())
            throw new InvalidProjectStateException(
                $"Operation '{operationName}' is only valid for LandAndBuilding or Land projects. Current type: {ProjectType}.");
    }

    // =========================================================================
    // Private helpers
    // =========================================================================

    private void ValidateModelTowerInvariant(Guid? projectTowerId, string? modelName, Guid? excludeModelId)
    {
        if (ProjectType == ProjectType.Condo)
        {
            if (projectTowerId is null)
                throw new InvalidProjectStateException(
                    "A Condo model must be linked to a tower. ProjectTowerId is required.");

            if (!_towers.Any(t => t.Id == projectTowerId))
                throw new InvalidProjectStateException(
                    $"Tower {projectTowerId} does not exist in this project.");

            // Uniqueness: (ProjectTowerId, ModelName) within project
            if (!string.IsNullOrWhiteSpace(modelName))
            {
                var duplicate = _models.Any(m =>
                    m.Id != excludeModelId &&
                    m.ProjectTowerId == projectTowerId &&
                    string.Equals(m.ModelName, modelName, StringComparison.OrdinalIgnoreCase));

                if (duplicate)
                    throw new InvalidProjectStateException(
                        $"A model named '{modelName}' already exists in tower {projectTowerId}.");
            }
        }
        else // TODO(Land): LandAndBuildingLike — both LB and Land share tower-less model rules in v1
        {
            if (projectTowerId is not null)
                throw new InvalidProjectStateException(
                    "A LandAndBuilding model must not be linked to a tower. ProjectTowerId must be null.");

            // Uniqueness: ModelName within project
            if (!string.IsNullOrWhiteSpace(modelName))
            {
                var duplicate = _models.Any(m =>
                    m.Id != excludeModelId &&
                    string.Equals(m.ModelName, modelName, StringComparison.OrdinalIgnoreCase));

                if (duplicate)
                    throw new InvalidProjectStateException(
                        $"A model named '{modelName}' already exists in this project.");
            }
        }
    }

    /// <summary>
    /// Wires newly appended units to a tower and model, creating either only when the unit names
    /// one that does not exist yet.
    ///
    /// Deliberately NOT AutoCreate*/Link*, which the import paths use. Those walk every unit and
    /// every model and finish by calling <c>ProjectModel.StampStats</c>, which overwrites the price
    /// and area figures on every model in the project — figures an appraiser may have entered by
    /// hand through UpdateProjectModel, and which the Condo call would additionally null out for
    /// land area because it passes only four of the seven arguments. Appending one unit during a
    /// re-match must not rewrite the rest of the project.
    ///
    /// The model statistics are left as they stand. They describe the models, not the unit list,
    /// and the re-match flow is explicitly non-destructive.
    /// </summary>
    /// <summary>
    /// Points each unit at the tower and model its own ModelType / TowerName name, creating either
    /// if the name is new to the project. Idempotent — a unit already linked to a model of that name
    /// keeps it — so it serves both units being appended and units whose model was just renamed by a
    /// re-match.
    ///
    /// It deliberately does NOT touch model statistics. The whole-project routines end by stamping
    /// price and area ranges over every model, which erased figures an appraiser had entered by hand
    /// (and, on the condo side, nulled the land-area range as well).
    /// </summary>
    internal void LinkUnitsToTowersAndModels(List<ProjectUnit> units)
    {
        foreach (var unit in units)
        {
            Guid? towerIdForUnit = null;

            if (ProjectType == ProjectType.Condo && !string.IsNullOrWhiteSpace(unit.TowerName))
            {
                var tower = _towers.FirstOrDefault(t =>
                    string.Equals(t.TowerName, unit.TowerName, StringComparison.OrdinalIgnoreCase));

                if (tower is null)
                {
                    tower = ProjectTower.Create(Id, unit.TowerName!);
                    _towers.Add(tower);
                }

                unit.SetProjectTowerId(tower.Id);
                towerIdForUnit = tower.Id;
            }

            if (!ProjectType.HasStructures() || string.IsNullOrWhiteSpace(unit.ModelType))
                continue;

            // Condo models are per-tower; LandAndBuilding models are per-project (tower id null).
            var model = _models.FirstOrDefault(m =>
                m.ProjectTowerId == towerIdForUnit &&
                string.Equals(m.ModelName, unit.ModelType, StringComparison.OrdinalIgnoreCase));

            if (model is null)
            {
                model = ProjectModel.Create(Id, unit.ModelType!);
                if (towerIdForUnit is not null)
                    model.SetProjectTowerId(towerIdForUnit.Value);
                _models.Add(model);
            }

            unit.SetProjectModelId(model.Id);
        }
    }

    private void AutoCreateCondoTowersAndModels()
    {
        // Auto-create placeholder towers from unique names in uploaded units
        var towerNames = _units
            .Where(u => !string.IsNullOrWhiteSpace(u.TowerName))
            .Select(u => u.TowerName!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var name in towerNames)
        {
            if (!_towers.Any(t => string.Equals(t.TowerName, name, StringComparison.OrdinalIgnoreCase)))
                _towers.Add(ProjectTower.Create(Id, name));
        }

        // Auto-create placeholder models keyed by (TowerName, ModelType) — one model per tower+type pair.
        var towerModelPairs = _units
            .Where(u => !string.IsNullOrWhiteSpace(u.ModelType))
            .Select(u => (TowerName: u.TowerName ?? string.Empty, ModelType: u.ModelType!))
            .Distinct()
            .ToList();

        foreach (var (towerName, modelType) in towerModelPairs)
        {
            var tower = _towers.FirstOrDefault(t =>
                string.Equals(t.TowerName, towerName, StringComparison.OrdinalIgnoreCase));

            if (tower is null) continue;

            var alreadyExists = _models.Any(m =>
                m.ProjectTowerId == tower.Id &&
                string.Equals(m.ModelName, modelType, StringComparison.OrdinalIgnoreCase));

            if (!alreadyExists)
            {
                var model = ProjectModel.Create(Id, modelType);
                model.SetProjectTowerId(tower.Id);
                _models.Add(model);
            }
        }

        // Stamp unit counts per tower
        var unitCountByTower = _units
            .Where(u => !string.IsNullOrWhiteSpace(u.TowerName))
            .GroupBy(u => u.TowerName!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        foreach (var tower in _towers)
        {
            if (tower.TowerName is not null && unitCountByTower.TryGetValue(tower.TowerName, out var count))
                tower.StampUnitCount(count);
        }

        // Stamp price/area stats per model, grouped by (TowerName, ModelType)
        var statsByTowerModel = _units
            .Where(u => !string.IsNullOrWhiteSpace(u.ModelType))
            .GroupBy(u => new
            {
                TowerName = (u.TowerName ?? string.Empty).ToUpperInvariant(),
                ModelType = u.ModelType!.ToUpperInvariant(),
            });

        foreach (var group in statsByTowerModel)
        {
            var tower = _towers.FirstOrDefault(t =>
                string.Equals(t.TowerName, group.Key.TowerName, StringComparison.OrdinalIgnoreCase));
            if (tower is null) continue;

            var model = _models.FirstOrDefault(m =>
                m.ProjectTowerId == tower.Id &&
                string.Equals(m.ModelName, group.Key.ModelType, StringComparison.OrdinalIgnoreCase));
            if (model is null) continue;

            var units = group.ToList();
            model.StampStats(
                startingPriceMin: units.Min(u => u.SellingPrice),
                startingPriceMax: units.Max(u => u.SellingPrice),
                usableAreaMin: units.Min(u => u.UsableArea),
                usableAreaMax: units.Max(u => u.UsableArea));
        }
    }

    private void LinkCondoUnitsToTowersAndModels()
    {
        foreach (var unit in _units)
        {
            Guid? towerIdForUnit = null;

            if (!string.IsNullOrWhiteSpace(unit.TowerName))
            {
                var tower = _towers.First(t =>
                    string.Equals(t.TowerName, unit.TowerName, StringComparison.OrdinalIgnoreCase));
                unit.SetProjectTowerId(tower.Id);
                towerIdForUnit = tower.Id;
            }

            if (!string.IsNullOrWhiteSpace(unit.ModelType))
            {
                // Match by (TowerId, ModelName) — models are now per-tower for Condo.
                var model = _models.FirstOrDefault(m =>
                    m.ProjectTowerId == towerIdForUnit &&
                    string.Equals(m.ModelName, unit.ModelType, StringComparison.OrdinalIgnoreCase));
                if (model is not null)
                    unit.SetProjectModelId(model.Id);
            }
        }
    }

    private void AutoCreateLandAndBuildingModels()
    {
        // VillageUnit uses ModelName for its model type reference
        var modelNames = _units
            .Where(u => !string.IsNullOrWhiteSpace(u.ModelType))
            .Select(u => u.ModelType!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var name in modelNames)
        {
            if (!_models.Any(m => string.Equals(m.ModelName, name, StringComparison.OrdinalIgnoreCase)))
                _models.Add(ProjectModel.Create(Id, name));
        }

        // Stamp price/area stats per model
        var statsByModel = _units
            .Where(u => !string.IsNullOrWhiteSpace(u.ModelType))
            .GroupBy(u => u.ModelType!, StringComparer.OrdinalIgnoreCase);

        foreach (var group in statsByModel)
        {
            var model = _models.FirstOrDefault(m =>
                string.Equals(m.ModelName, group.Key, StringComparison.OrdinalIgnoreCase));
            if (model is null) continue;

            var units = group.ToList();
            model.StampStats(
                startingPriceMin: units.Min(u => u.SellingPrice),
                startingPriceMax: units.Max(u => u.SellingPrice),
                usableAreaMin: units.Min(u => u.UsableArea),
                usableAreaMax: units.Max(u => u.UsableArea),
                landAreaMin: units.Min(u => u.LandArea),
                landAreaMax: units.Max(u => u.LandArea),
                numberOfHouse: units.Count);
        }
    }

    private void LinkLandAndBuildingUnitsToModels()
    {
        foreach (var unit in _units)
        {
            if (!string.IsNullOrWhiteSpace(unit.ModelType))
            {
                var model = _models.First(m =>
                    string.Equals(m.ModelName, unit.ModelType, StringComparison.OrdinalIgnoreCase));
                unit.SetProjectModelId(model.Id);
            }
        }
    }

    // =========================================================================
    // Shared validation helpers
    // =========================================================================

    private static void ValidateProjectSaleLaunchDate(string? projectSaleLaunchDate)
    {
        if (!PartialDate.IsValid(projectSaleLaunchDate))
            throw new ArgumentException(
                "Project sale launch date must be 'YYYY', 'YYYY-MM', or 'YYYY-MM-DD'",
                nameof(projectSaleLaunchDate));
    }

    private static void ValidateSharedFields(
        decimal? landAreaRai, decimal? landAreaNgan, decimal? landAreaSquareWa,
        int? unitForSaleCount, int? numberOfPhase, decimal? constructionProgressPercent)
    {
        if (landAreaRai is < 0)
            throw new ArgumentException("Land area (Rai) cannot be negative", nameof(landAreaRai));
        if (landAreaNgan is < 0)
            throw new ArgumentException("Land area (Ngan) cannot be negative", nameof(landAreaNgan));
        if (landAreaSquareWa is < 0)
            throw new ArgumentException("Land area (Wa) cannot be negative", nameof(landAreaSquareWa));
        if (unitForSaleCount is < 0)
            throw new ArgumentException("Unit for sale count cannot be negative", nameof(unitForSaleCount));
        if (numberOfPhase is < 0)
            throw new ArgumentException("Number of phases cannot be negative", nameof(numberOfPhase));
        if (constructionProgressPercent is < 0 or > 100)
            throw new ArgumentException(
                "Construction progress percent must be between 0 and 100",
                nameof(constructionProgressPercent));
    }

    private static void ValidateTypeSpecificFields(
        ProjectType projectType,
        string? builtOnTitleDeedNumber,
        DateTime? licenseExpirationDate,
        string? licenseNumber)
    {
        if (projectType.IsLandAndBuildingLike() && builtOnTitleDeedNumber != null)
            throw new ArgumentException(
                "BuiltOnTitleDeedNumber is only applicable to Condo projects.",
                nameof(builtOnTitleDeedNumber));

        if (projectType == ProjectType.Condo && licenseExpirationDate != null)
            throw new ArgumentException(
                "LicenseExpirationDate is only applicable to LandAndBuilding projects.",
                nameof(licenseExpirationDate));

        if (projectType == ProjectType.Condo && licenseNumber != null)
            throw new ArgumentException(
                "LicenseNumber is only applicable to LandAndBuilding projects.",
                nameof(licenseNumber));
    }
}
