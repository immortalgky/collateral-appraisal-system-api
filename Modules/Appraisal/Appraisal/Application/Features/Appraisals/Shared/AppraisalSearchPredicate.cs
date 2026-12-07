using Dapper;
using Shared.Data;

namespace Appraisal.Application.Features.Appraisals.Shared;

/// <summary>
/// The one place that decides what a free-text search term matches.
///
/// Two callers share it so the navbar quick-search and the appraisal list's search box can never
/// disagree about what a term finds: <see cref="GetAppraisals.AppraisalFilterBuilder"/> for the
/// list, and the QuickSearch handler for the dropdown.
///
/// Shape: one arm per searchable column, unioned, each producing
/// <c>(AppraisalId, Rnk, Fld, Val)</c>. Grouping to one row per appraisal and ranking happens in
/// the caller. The list pages on the ids alone, then runs the arms again over the page's ids so
/// each row can say *why* it matched (<c>AppraisalDto.MatchedOn</c>); the dropdown does both at once.
/// Fld and Val are therefore read by both screens, and the client labels rows by Fld.
///
/// Why it reads base tables and never <c>vw_AppraisalList</c>: the view resolves the latest
/// assignment, first land location, customer and latest appointment per row. Filtering it by a text
/// column means every one of those APPLYs runs before the predicate can reject anything. Measured on
/// 105k appraisals, the same count went 738 ms through the view's own columns versus 39 ms through
/// <c>Id IN (this)</c>.
/// </summary>
internal static class AppraisalSearchPredicate
{
    /// <summary>
    /// Below this a term is not selective enough to be worth running. Every appraisal number in the
    /// system shares its first two digits, so a 2-character query matches essentially every row.
    /// </summary>
    public const int MinTermLength = 3;

    /// <summary>
    /// Rows each arm may contribute in the dropdown. A term like <c>"690"</c> is a prefix of nearly
    /// every appraisal number, and without a cap the union materialises the whole table before the
    /// caller's TOP can discard it.
    ///
    /// It is <b>only</b> for the dropdown, which shows a handful of rows and is re-issued on every
    /// keystroke. Anything that presents a complete result set — the appraisal list, its export, the
    /// quotation-eligible query — must run uncapped: a cap there silently drops rows, and because
    /// the count and the page are separate executions of the same union with no ORDER BY inside the
    /// TOP, each could keep a different subset.
    /// </summary>
    public const int DropdownArmCap = 200;

    // Rank orders the groups a user sees. Document numbers are what people paste, so they come
    // first; property identifiers last because a title deed is usually a deliberate lookup rather
    // than a guess. Exactness is layered on top by the caller (an exact hit beats a prefix hit).
    private const int RankDocument = 10;
    private const int RankCustomer = 20;
    private const int RankProperty = 30;

    /// <summary>
    /// The groups of "group by match", highest priority first. The position is the priority (1-based,
    /// see <see cref="GroupPriority"/>). Explicit rather than derived from the arm array, whose order
    /// is incidental (condoName is declared after the address arms) and from <c>Rank</c>, which only
    /// separates three bands. The keys are the <c>matchedOn</c> field keys; all six address arms
    /// share the last one.
    /// </summary>
    public static readonly IReadOnlyList<string> GroupOrder =
    [
        "appraisalNumber", "requestNumber", "loanApplicationNumber", "prevAppraisalNumber", "externalCaseKey",
        "customerName", "contactNumber", "contactPersonName", "contactPersonPhone", "requestorName",
        "titleNumber", "landParcelNumber", "roomNumber", "licensePlateNumber", "ownerName", "projectName",
        "condoName", AddressGroup
    ];

    public const string AddressGroup = "address";

    private static readonly HashSet<string> AddressFields = new(StringComparer.Ordinal)
    {
        "province", "district", "subDistrict", "dopaProvince", "dopaDistrict", "dopaSubDistrict"
    };

    /// <summary>The group key a matched field falls in: the field itself, or <c>address</c> for the six address arms.</summary>
    public static string GroupKey(string field) => AddressFields.Contains(field) ? AddressGroup : field;

    /// <summary>1-based position of the field's group in <see cref="GroupOrder"/>.</summary>
    /// <exception cref="ArgumentException">The field belongs to no group, so a new arm cannot silently rank 0.</exception>
    public static int GroupPriority(string field) =>
        PriorityByKey.TryGetValue(GroupKey(field), out var p)
            ? p
            : throw new ArgumentException($"Search field '{field}' has no match group.", nameof(field));

    private static readonly IReadOnlyDictionary<string, int> PriorityByKey =
        GroupOrder.Select((key, i) => (key, i)).ToDictionary(x => x.key, x => x.i + 1);

    /// <summary>The group key for a 1-based priority, or null when out of range.</summary>
    public static string? GroupKeyOf(int priority) =>
        priority >= 1 && priority <= GroupOrder.Count ? GroupOrder[priority - 1] : null;

    /// <summary>
    /// Whether a scope can reach the address arms at all. Callers use this to skip the
    /// <see cref="IAddressNameSearch"/> round trip whose answer the scope filter would discard —
    /// this change exists to cut per-keystroke cost, so paying for a probe that cannot matter
    /// would work against its own point.
    /// </summary>
    public static bool ScopeCanMatchAddress(string? scope) =>
        string.IsNullOrEmpty(scope)
        || scope.Equals("all", StringComparison.OrdinalIgnoreCase)
        || scope.Equals("properties", StringComparison.OrdinalIgnoreCase);

    /// <summary>Field groups the caller can restrict the search to.</summary>
    public static readonly IReadOnlySet<string> Scopes =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "all", "documents", "customers", "properties" };

    /// <summary>
    /// Which address master an arm resolves names against, or <see cref="AddressLevel.None"/> for
    /// an arm that is always in play. Only the levels the term actually names are emitted — see
    /// the remarks on <see cref="Build"/>.
    /// </summary>
    private sealed record Arm(string Scope, int Rank, string Field, string Sql,
        AddressLevel Level = AddressLevel.None);

    /// <summary>
    /// Every arm. <c>{P}</c> is replaced by the parameter name so the same text can be reused with
    /// a different pattern; <c>@Cap</c> bounds each arm.
    ///
    /// Placeholders: <c>{P}</c> prefix/glob (<c>@SearchPattern</c>); <c>{PS}</c> substring
    /// (<c>@SubstringPattern</c>), used only by customerName; <c>{PN}</c> (<c>@NumberPattern</c>,
    /// digit-folded), used by appraisalNumber and requestNumber. These three match mid-word so that
    /// "All fields" finds everything the customer name / request number / appraisal number filters
    /// find. They scan instead of seeking; the other arms keep the seekable prefix.
    ///
    /// All of these join back through <c>RequestId</c>, which every table here is indexed on, and
    /// filter <b>both</b> <c>a.IsDeleted = 0</c> and <c>r.IsDeleted = 0</c>. Both are needed: an
    /// appraisal can be soft-deleted on its own, and a soft-deleted request whose appraisal row is
    /// still live would otherwise leak its customer names, phone numbers and title deeds back into
    /// search results.
    /// </summary>
    private static readonly Arm[] AllArms =
    [
        // ── Document numbers ────────────────────────────────────────────────────────────────
        new("documents", RankDocument, "appraisalNumber", """
            SELECT {TOP}a.Id AS AppraisalId, {R} AS Rnk, 'appraisalNumber' AS Fld, a.AppraisalNumber AS Val
            FROM appraisal.Appraisals a
            WHERE a.IsDeleted = 0 AND a.AppraisalNumber LIKE {PN} ESCAPE '\'
            """),
        new("documents", RankDocument, "requestNumber", """
            SELECT {TOP}a.Id AS AppraisalId, {R} AS Rnk, 'requestNumber' AS Fld, r.RequestNumber AS Val
            FROM request.Requests r
            JOIN appraisal.Appraisals a ON a.RequestId = r.Id AND a.IsDeleted = 0
            WHERE r.IsDeleted = 0 AND r.RequestNumber LIKE {PN} ESCAPE '\'
            """),
        new("documents", RankDocument, "loanApplicationNumber", """
            SELECT {TOP}a.Id AS AppraisalId, {R} AS Rnk, 'loanApplicationNumber' AS Fld, d.LoanApplicationNumber AS Val
            FROM request.RequestDetails d
            JOIN request.Requests r ON r.Id = d.RequestId AND r.IsDeleted = 0
            JOIN appraisal.Appraisals a ON a.RequestId = d.RequestId AND a.IsDeleted = 0
            WHERE d.LoanApplicationNumber LIKE {P} ESCAPE '\'
            """),
        new("documents", RankDocument, "prevAppraisalNumber", """
            SELECT {TOP}a.Id AS AppraisalId, {R} AS Rnk, 'prevAppraisalNumber' AS Fld, d.PrevAppraisalNumber AS Val
            FROM request.RequestDetails d
            JOIN request.Requests r ON r.Id = d.RequestId AND r.IsDeleted = 0
            JOIN appraisal.Appraisals a ON a.RequestId = d.RequestId AND a.IsDeleted = 0
            WHERE d.PrevAppraisalNumber LIKE {P} ESCAPE '\'
            """),
        // The key is read through a derived table, not filtered on r directly. IX_Request_ExternalCaseKey
        // is filtered (IS NOT NULL) and does not carry IsDeleted, so with `r.IsDeleted = 0 AND
        // r.ExternalCaseKey LIKE …` on the same alias the optimizer prices a bookmark lookup per
        // match against an estimate it cannot make small, and scans request.Requests instead:
        // 5,565 logical reads for ANY prefix on 105k rows where 89 carry a key at all. Seeking the
        // key first and checking IsDeleted on the way back is 3 reads. The IS NOT NULL is what lets
        // the filtered index qualify under a parameterised pattern.
        new("documents", RankDocument, "externalCaseKey", """
            SELECT {TOP}a.Id AS AppraisalId, {R} AS Rnk, 'externalCaseKey' AS Fld, k.ExternalCaseKey AS Val
            FROM (SELECT Id, ExternalCaseKey FROM request.Requests
                  WHERE ExternalCaseKey IS NOT NULL AND ExternalCaseKey LIKE {P} ESCAPE '\') k
            JOIN request.Requests r ON r.Id = k.Id AND r.IsDeleted = 0
            JOIN appraisal.Appraisals a ON a.RequestId = r.Id AND a.IsDeleted = 0
            """),

        // ── People ──────────────────────────────────────────────────────────────────────────
        // Deliberately not vw_AppraisalList.CustomerName: the view exposes only the FIRST customer
        // per request (TOP 1), so a second customer on the same request would be unfindable.
        new("customers", RankCustomer, "customerName", """
            SELECT {TOP}a.Id AS AppraisalId, {R} AS Rnk, 'customerName' AS Fld, c.Name AS Val
            FROM request.RequestCustomers c
            JOIN request.Requests r ON r.Id = c.RequestId AND r.IsDeleted = 0
            JOIN appraisal.Appraisals a ON a.RequestId = c.RequestId AND a.IsDeleted = 0
            WHERE c.Name LIKE {PS} ESCAPE '\'
            """),
        new("customers", RankCustomer, "contactNumber", """
            SELECT {TOP}a.Id AS AppraisalId, {R} AS Rnk, 'contactNumber' AS Fld, c.ContactNumber AS Val
            FROM request.RequestCustomers c
            JOIN request.Requests r ON r.Id = c.RequestId AND r.IsDeleted = 0
            JOIN appraisal.Appraisals a ON a.RequestId = c.RequestId AND a.IsDeleted = 0
            WHERE c.ContactNumber LIKE {P} ESCAPE '\'
            """),
        new("customers", RankCustomer, "contactPersonName", """
            SELECT {TOP}a.Id AS AppraisalId, {R} AS Rnk, 'contactPersonName' AS Fld, d.ContactPersonName AS Val
            FROM request.RequestDetails d
            JOIN request.Requests r ON r.Id = d.RequestId AND r.IsDeleted = 0
            JOIN appraisal.Appraisals a ON a.RequestId = d.RequestId AND a.IsDeleted = 0
            WHERE d.ContactPersonName LIKE {P} ESCAPE '\'
            """),
        new("customers", RankCustomer, "contactPersonPhone", """
            SELECT {TOP}a.Id AS AppraisalId, {R} AS Rnk, 'contactPersonPhone' AS Fld, d.ContactPersonPhone AS Val
            FROM request.RequestDetails d
            JOIN request.Requests r ON r.Id = d.RequestId AND r.IsDeleted = 0
            JOIN appraisal.Appraisals a ON a.RequestId = d.RequestId AND a.IsDeleted = 0
            WHERE d.ContactPersonPhone LIKE {P} ESCAPE '\'
            """),
        new("customers", RankCustomer, "requestorName", """
            SELECT {TOP}a.Id AS AppraisalId, {R} AS Rnk, 'requestorName' AS Fld, r.RequestorName AS Val
            FROM request.Requests r
            JOIN appraisal.Appraisals a ON a.RequestId = r.Id AND a.IsDeleted = 0
            WHERE r.IsDeleted = 0 AND r.RequestorName LIKE {P} ESCAPE '\'
            """),

        // ── Collateral ──────────────────────────────────────────────────────────────────────
        // request.RequestTitles is table-per-hierarchy: one row populates only its own branch's
        // columns, which is why each of these has its own filtered index rather than one wide one.
        new("properties", RankProperty, "titleNumber", """
            SELECT {TOP}a.Id AS AppraisalId, {R} AS Rnk, 'titleNumber' AS Fld, t.TitleNumber AS Val
            FROM request.RequestTitles t
            JOIN request.Requests r ON r.Id = t.RequestId AND r.IsDeleted = 0
            JOIN appraisal.Appraisals a ON a.RequestId = t.RequestId AND a.IsDeleted = 0
            WHERE t.TitleNumber LIKE {P} ESCAPE '\'
            """),
        new("properties", RankProperty, "landParcelNumber", """
            SELECT {TOP}a.Id AS AppraisalId, {R} AS Rnk, 'landParcelNumber' AS Fld, t.LandParcelNumber AS Val
            FROM request.RequestTitles t
            JOIN request.Requests r ON r.Id = t.RequestId AND r.IsDeleted = 0
            JOIN appraisal.Appraisals a ON a.RequestId = t.RequestId AND a.IsDeleted = 0
            WHERE t.LandParcelNumber LIKE {P} ESCAPE '\'
            """),
        new("properties", RankProperty, "roomNumber", """
            SELECT {TOP}a.Id AS AppraisalId, {R} AS Rnk, 'roomNumber' AS Fld, t.RoomNumber AS Val
            FROM request.RequestTitles t
            JOIN request.Requests r ON r.Id = t.RequestId AND r.IsDeleted = 0
            JOIN appraisal.Appraisals a ON a.RequestId = t.RequestId AND a.IsDeleted = 0
            WHERE t.RoomNumber LIKE {P} ESCAPE '\'
            """),
        new("properties", RankProperty, "licensePlateNumber", """
            SELECT {TOP}a.Id AS AppraisalId, {R} AS Rnk, 'licensePlateNumber' AS Fld, t.LicensePlateNumber AS Val
            FROM request.RequestTitles t
            JOIN request.Requests r ON r.Id = t.RequestId AND r.IsDeleted = 0
            JOIN appraisal.Appraisals a ON a.RequestId = t.RequestId AND a.IsDeleted = 0
            WHERE t.LicensePlateNumber LIKE {P} ESCAPE '\'
            """),
        new("properties", RankProperty, "ownerName", """
            SELECT {TOP}a.Id AS AppraisalId, {R} AS Rnk, 'ownerName' AS Fld, t.OwnerName AS Val
            FROM request.RequestTitles t
            JOIN request.Requests r ON r.Id = t.RequestId AND r.IsDeleted = 0
            JOIN appraisal.Appraisals a ON a.RequestId = t.RequestId AND a.IsDeleted = 0
            WHERE t.OwnerName LIKE {P} ESCAPE '\'
            """),
        new("properties", RankProperty, "projectName", """
            SELECT {TOP}a.Id AS AppraisalId, {R} AS Rnk, 'projectName' AS Fld, t.ProjectName AS Val
            FROM request.RequestTitles t
            JOIN request.Requests r ON r.Id = t.RequestId AND r.IsDeleted = 0
            JOIN appraisal.Appraisals a ON a.RequestId = t.RequestId AND a.IsDeleted = 0
            WHERE t.ProjectName LIKE {P} ESCAPE '\'
            """),
        // ── Property location ───────────────────────────────────────────────────────────────
        // Typed as a NAME ("กาญจนบุรี", "Kanchanaburi"), matched against a CODE column. The
        // address columns hold TIS-1099 geocodes, so the name is resolved to codes inside a
        // subquery over the master and the outer predicate stays an equality the optimizer can
        // seek — a LIKE joined straight onto the master costs 3.3x more (552 ms vs 168 ms
        // uncapped on 105k appraisals). It also means a term that is not an address name at all,
        // which is nearly every term, resolves to an empty code list and the arm returns in 0 ms
        // without touching the appraisal tables.
        //
        // Both master families are searched. They have genuinely diverged: 3,715 sub-district
        // codes exist only in Title, 7 only in Dopa, and 6 Thai sub-district names are Dopa-only —
        // searching one family alone would make those unfindable.
        //
        // Read from the appraisal's own detail rows, not request.RequestTitles, so that what is
        // searched is what the result row displays. Thai names only — nobody searches these by
        // their English name.
        //
        // Three sources, unioned inside one arm rather than split into three arms, because the
        // arm count is what the statement size — and therefore the per-execution compile cost —
        // tracks:
        // UNION, not UNION ALL: the pair (appraisal, geocode) is deduped, so an appraisal with
        // several parcels in the SAME area contributes one row instead of one per parcel —
        // duplicate badges on the client, and that many slots eaten out of TOP(@Cap). Parcels in
        // DIFFERENT areas that both match a prefix term still contribute a row each, which is
        // wanted: they are genuinely distinct matches and deserve distinct badges. So this is
        // one row per (appraisal, matched area), NOT one row per appraisal.
        //
        //   • LandAppraisalDetails  — land parcels; the overwhelming majority.
        //   • CondoAppraisalDetails — condo units carry their OWN address and are NOT reachable
        //     through the land table. A condo-only appraisal has no land row at all, so before
        //     this it could not be found by address name.
        //
        // NOT covered yet: block/project appraisals, which hold their address on
        // appraisal.Projects and appraisal.ProjectLands and have ZERO AppraisalProperties. Those
        // are Title-mastered too (the block form captures them with addressSource 'title', and
        // ProjectLands holds code 100907, which exists in parameter.TitleSubDistricts and in no
        // DOPA table) and neither table has Dopa* columns, so they would join the deed arms only.
        // Deliberately deferred — the header address is frequently NULL while the parcel carries
        // one, so covering them properly means reading both tables, and that is its own change.
        //
        // Building/Machinery/Vehicle/Vessel details carry no address columns: a building's
        // location is the parcel it stands on, which the land arm already covers.
        // Deed address (Title-mastered) and DOPA address (Dopa-mastered), three levels each.
        // Built from one template: the six differ only in field name, column, master pair and
        // which family resolves the display label — writing them out six times is how the
        // deed/DOPA COALESCE order drifted apart in the first place.
        AddressArm("province",        "Province",        "Provinces",    AddressLevel.Province,    dopaSourced: false),
        AddressArm("district",        "District",        "Districts",    AddressLevel.District,    dopaSourced: false),
        AddressArm("subDistrict",     "SubDistrict",     "SubDistricts", AddressLevel.SubDistrict, dopaSourced: false),
        AddressArm("dopaProvince",    "DopaProvince",    "Provinces",    AddressLevel.Province,    dopaSourced: true),
        AddressArm("dopaDistrict",    "DopaDistrict",    "Districts",    AddressLevel.District,    dopaSourced: true),
        AddressArm("dopaSubDistrict", "DopaSubDistrict", "SubDistricts", AddressLevel.SubDistrict, dopaSourced: true),



        new("properties", RankProperty, "condoName", """
            SELECT {TOP}a.Id AS AppraisalId, {R} AS Rnk, 'condoName' AS Fld, t.CondoName AS Val
            FROM request.RequestTitles t
            JOIN request.Requests r ON r.Id = t.RequestId AND r.IsDeleted = 0
            JOIN appraisal.Appraisals a ON a.RequestId = t.RequestId AND a.IsDeleted = 0
            WHERE t.CondoName LIKE {P} ESCAPE '\'
            """),
    ];

    /// <summary>
    /// One address arm. The six are structurally identical — same sources, same join, same
    /// predicate shape — and differ only in which column they read, which master pair resolves the
    /// name, and which family wins the display label. Emitting them from a template keeps that last
    /// difference explicit: a geocode is resolved against the master the capturing form used, so
    /// the deed columns read Title-first and the DOPA columns read Dopa-first. 102 district and 31
    /// sub-district codes present in the data carry a different NameTh in each family, so getting
    /// this backwards badges an address with a name no other consumer of it uses.
    ///
    /// The WHERE resolves the typed name to codes through a subquery rather than joining the
    /// master directly: the code list is tiny and the IN turns into a seek, where a LIKE joined
    /// onto the master costs 3.3x more (552 ms vs 168 ms uncapped on 105k appraisals). It also
    /// means a term that is not an address name at all resolves to an empty list and the arm
    /// returns without touching the appraisal tables — though Build now drops such arms outright.
    ///
    /// Both master families are searched in the WHERE regardless of which one owns the column.
    /// They have diverged: 3,715 sub-district codes exist only in Title, 7 only in Dopa, and a
    /// handful of Thai names are Dopa-only, so a prefix search for a name like 'นบพิตำ' reaches
    /// its deed rows only through the DOPA spelling.
    /// </summary>
    private static Arm AddressArm(
        string field, string column, string master, AddressLevel level, bool dopaSourced)
    {
        var (first, second) = dopaSourced ? ("Dopa", "Title") : ("Title", "Dopa");

        // $$ so that {TOP}/{R}/{P} stay literal placeholders for Build to substitute, and {{...}}
        // is the interpolation. A raw literal also leaves ESCAPE '\' alone — in a regular literal
        // that backslash would need doubling, and getting it wrong silently produces ESCAPE ''.
        return new Arm("properties", RankProperty, field, $$"""
            SELECT {TOP}a.Id AS AppraisalId, {R} AS Rnk, '{{field}}' AS Fld,
                   COALESCE((SELECT TOP 1 NameTh FROM parameter.{{first}}{{master}} WHERE Code = lad.{{column}}),
                            (SELECT TOP 1 NameTh FROM parameter.{{second}}{{master}} WHERE Code = lad.{{column}}),
                            lad.{{column}}) AS Val
            FROM (SELECT ap.AppraisalId, l.{{column}}
                  FROM appraisal.LandAppraisalDetails l
                  JOIN appraisal.AppraisalProperties ap ON ap.Id = l.AppraisalPropertyId
                  UNION
                  SELECT ap.AppraisalId, c.{{column}}
                  FROM appraisal.CondoAppraisalDetails c
                  JOIN appraisal.AppraisalProperties ap ON ap.Id = c.AppraisalPropertyId
                  ) lad
            JOIN appraisal.Appraisals a ON a.Id = lad.AppraisalId AND a.IsDeleted = 0
            JOIN request.Requests r ON r.Id = a.RequestId AND r.IsDeleted = 0
            WHERE lad.{{column}} IN (
                SELECT Code FROM parameter.Title{{master}} WHERE NameTh LIKE {P} ESCAPE '\'
                UNION
                SELECT Code FROM parameter.Dopa{{master}} WHERE NameTh LIKE {P} ESCAPE '\')
            """, level);
    }

    /// <summary>
    /// The UNION ALL of every arm in <paramref name="scope"/>, and the parameters it binds.
    /// Returns <c>null</c> when the term is too short to search on.
    /// </summary>
    /// <param name="armCap">
    /// Rows each arm may contribute, or <c>null</c> for no cap. Pass <see cref="DropdownArmCap"/>
    /// from the quick-search only; every caller that presents a complete result set must leave it
    /// null. See the remarks on <see cref="DropdownArmCap"/>.
    /// </param>
    /// <param name="address">
    /// Which address levels the term names, from <see cref="IAddressNameSearch"/>. Defaults to
    /// "none", which drops all six address arms — so a caller that does not resolve gets exactly
    /// the pre-address behaviour rather than a silent half-search.
    /// </param>
    /// <param name="groupPriority">
    /// Emit <see cref="GroupPriority"/> as each arm's <c>Rnk</c> instead of its band, so
    /// <c>MIN(Rnk)</c> per appraisal is the group it belongs to.
    /// </param>
    public static (string Sql, DynamicParameters Parameters)? Build(
        string? term, string scope = "all", int? armCap = null, AddressNameMatch address = default,
        bool groupPriority = false)
    {
        var trimmed = term?.Trim();
        if (string.IsNullOrEmpty(trimmed) || EffectiveLength(trimmed) < MinTermLength) return null;

        var arms = AllArms
            .Where(a => scope.Equals("all", StringComparison.OrdinalIgnoreCase)
                        || a.Scope.Equals(scope, StringComparison.OrdinalIgnoreCase))
            // Address arms are emitted only when the term actually names a province/district/
            // sub-district. Every statement here carries OPTION (RECOMPILE), so it is re-compiled
            // on each keystroke and compilation cost tracks the size of the text: leaving all six
            // arms in unconditionally cost +86..119 ms on EVERY search, including "REQ-105" and
            // "691054", which can never match an address name. Measured three ways side by side
            // (7 arms / 10 / 13) on the same host, interleaved.
            .Where(a => address.Includes(a.Level))
            .ToList();
        if (arms.Count == 0) return null;

        var top = armCap.HasValue ? "TOP(@Cap) " : "";
        var sql = string.Join("\n            UNION ALL\n",
            arms.Select(a => a.Sql
                .Replace("{TOP}", top)
                .Replace("{PN}", "@NumberPattern")
                .Replace("{PS}", "@SubstringPattern")
                .Replace("{P}", "@SearchPattern")
                .Replace("{R}", (groupPriority ? GroupPriority(a.Field) : a.Rank).ToString())));

        var parameters = new DynamicParameters();
        if (armCap.HasValue) parameters.Add("Cap", armCap.Value);
        // Prefix by default (term%), substring only when the user types '*'. This is what lets the
        // filtered indexes on RequestTitles and RequestCustomers seek instead of scan. Exceptions:
        // customerName, requestNumber and appraisalNumber are always substring (SubstringPattern,
        // NumberPattern), matching their single-field filters.
        parameters.Add("SearchPattern", LikePattern.Build(trimmed));
        parameters.Add("SubstringPattern", SubstringPattern(trimmed));
        parameters.Add("NumberPattern", NumberPattern(trimmed));
        return (sql, parameters);
    }

    /// <summary>
    /// Length of the term without its <c>*</c> wildcards, which is what has to reach
    /// <see cref="MinTermLength"/>: "***" and "*ab" would otherwise build a pattern that matches
    /// every row. The single-field filters apply the same rule (<c>StripWidenMarker</c>).
    /// </summary>
    internal static int EffectiveLength(string term) => term.Replace("*", "").Trim().Length;

    /// <summary>
    /// Substring pattern (<c>%term%</c>) for free text (customerName), never digit-folded: a customer
    /// "หจก. ๑๒๓ ก่อสร้าง" must be found by "๑๒๓". It mirrors the single-field filter
    /// (<c>AppraisalFilterBuilder</c>: <c>LIKE '%' + escaped + '%'</c>) for terms without <c>*</c>
    /// and for a leading <c>*</c>. Elsewhere in the term a <c>*</c> is the wildcard the other arms use,
    /// where the filter searches it literally, so such terms can match more than the filter does,
    /// and a term under <see cref="MinTermLength"/> without its stars matches nothing (see
    /// <see cref="EffectiveLength"/>). Only <c>% _ [ \</c> are escaped.
    /// </summary>
    internal static string SubstringPattern(string trimmed) =>
        $"%{LikePattern.Escape(trimmed).Replace('*', '%')}%";

    /// <summary>
    /// <see cref="SubstringPattern"/> for the appraisal and request numbers, which are ASCII: a
    /// digits-only term has its Unicode digits (Thai ๐-๙, full-width) folded to ASCII first.
    /// </summary>
    internal static string NumberPattern(string trimmed)
    {
        var ascii = FoldDigits(trimmed);
        return ascii.All(char.IsAsciiDigit) ? $"%{ascii}%" : SubstringPattern(trimmed);
    }

    private static string FoldDigits(string trimmed) =>
        string.Create(trimmed.Length, trimmed, static (span, t) =>
        {
            for (var i = 0; i < t.Length; i++)
                span[i] = char.IsDigit(t[i]) ? (char)('0' + (int)char.GetNumericValue(t[i])) : t[i];
        });

    /// <summary>
    /// The matching appraisal ids as a derived table, for the caller to place <b>first</b> in its
    /// FROM and join <c>appraisal.Appraisals</c> or <c>appraisal.vw_AppraisalList</c> onto — both
    /// expose <c>Id</c>. It exposes one column, <c>AppraisalId</c>, so unqualified column names in
    /// the caller's WHERE and ORDER BY still resolve to the joined relation.
    ///
    /// Deliberately <b>not</b> <c>Id IN (…)</c> any more. As a sub-predicate against the view the
    /// optimizer is free to treat the union as a probe and re-run it per outer row, and against
    /// the default <c>ORDER BY CreatedAt DESC</c> — a column it can walk in order on the base
    /// table — that is exactly what it chose: a leading-wildcard term cost 10 s, with 711k scans
    /// of <c>request.RequestTitles</c> and 5.19M logical reads of <c>appraisal.Appraisals</c> for
    /// a 25-row page. Joined from the front, with FORCE ORDER on the statement, the same page is
    /// ~300 ms. See <c>AppraisalFilterSql.ViewFrom</c>.
    ///
    /// A UNION ALL of independent arms is still right over a correlated EXISTS: the union already
    /// produces distinct appraisal ids, and an EXISTS body would need every arm correlated
    /// separately.
    /// </summary>
    public static (string Sql, DynamicParameters Parameters)? BuildIdSource(
        string? term, string scope = "all", AddressNameMatch address = default)
    {
        // Uncapped on purpose — see DropdownArmCap.
        var built = Build(term, scope, armCap: null, address);
        if (built is null) return null;
        var (sql, parameters) = built.Value;
        return ($"(SELECT DISTINCT m.AppraisalId FROM (\n{sql}\n) m)", parameters);
    }

    /// <summary>
    /// <see cref="BuildIdSource"/> for "group by match": one row per appraisal carrying
    /// <c>Pri</c>, the <see cref="GroupPriority"/> of its best-matching field. Same placement rules
    /// (first in the FROM, FORCE ORDER at the call site). The GROUP BY replaces the DISTINCT, so it
    /// costs the same dedupe, not an extra pass.
    /// </summary>
    public static (string Sql, DynamicParameters Parameters)? BuildGroupedIdSource(
        string? term, AddressNameMatch address = default)
    {
        var built = Build(term, "all", armCap: null, address, groupPriority: true);
        if (built is null) return null;
        var (sql, parameters) = built.Value;
        return ($"(SELECT m.AppraisalId, MIN(m.Rnk) AS Pri FROM (\n{sql}\n) m GROUP BY m.AppraisalId)", parameters);
    }
}
