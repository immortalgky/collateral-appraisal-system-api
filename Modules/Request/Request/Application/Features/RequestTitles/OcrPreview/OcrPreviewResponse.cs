namespace Request.Application.Features.RequestTitles.OcrPreview;

/// <summary>One value read off a deed. <paramref name="Status"/> is an <see cref="OcrFieldStatus"/>; <paramref name="Crop"/> a small JPEG data URL of where it was read.</summary>
/// <param name="Candidates">titleNumber only: every reading with its source, for the user to pick from. Present when the sources disagree (the value is the majority, even when CrossChecked 2 against 1), and also when the margin's other strips read differently, which can sit on a Read or CrossChecked value.</param>
public record OcrFieldDto(
    string? Value,
    string Status,
    string? Crop,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<OcrCandidateDto>? Candidates = null);

/// <param name="Source">Margin | Box | BackHeader</param>
public record OcrCandidateDto(string Value, string? Crop, string Source);

public record OcrDeedSourceDto(string FileName, int PageNumber);

/// <summary>One possible match from the Land Department master; codes and names mean the same as the fields of <see cref="OcrTitleAddressDto"/>.</summary>
public record OcrAddressCandidateDto(
    string SubDistrict,
    string District,
    string Province,
    string? Postcode,
    string SubDistrictName,
    string DistrictName,
    string ProvinceName);

/// <summary>Address of the land, resolved against the Land Department master. Status: Resolved | NotFound | Ambiguous.</summary>
/// <param name="Candidates">Up to 5 near matches for the user to pick from; present only for Ambiguous, or NotFound when the master offered some.</param>
public record OcrTitleAddressDto(
    string? SubDistrict,
    string? District,
    string? Province,
    string? Postcode,
    string? SubDistrictName,
    string? DistrictName,
    string? ProvinceName,
    string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<OcrAddressCandidateDto>? Candidates = null);

/// <param name="Fields">Keyed by RequestTitleDto field name; every key is always present.</param>
/// <param name="Kind">"Condo" for a condominium unit title (its Fields are the condo ones); absent for a land deed.</param>
/// <param name="Pages">1-based pages of <c>Source.FileName</c> that belong to this deed: the front first, then its paired back pages in page order (a condo: the CondoBack pages right after it).</param>
public record OcrDeedDto(
    OcrDeedSourceDto Source,
    IReadOnlyDictionary<string, OcrFieldDto> Fields,
    OcrTitleAddressDto TitleAddress,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Kind = null,
    IReadOnlyList<int>? Pages = null);

/// <param name="Reason">DeedBack | CondoBack | DuplicateDeed (a front with the same title number, book, page and province as another card; of the scans the one with a paired back, else the first, is kept) | DeedBackUsed (paired with a front: its header gave a second reading of the deed number) | NotADeed | Unreadable</param>
public record OcrSkippedPageDto(string FileName, int PageNumber, string Reason);

public record OcrPreviewResponse(
    IReadOnlyList<OcrDeedDto> Deeds,
    IReadOnlyList<OcrSkippedPageDto> SkippedPages);
