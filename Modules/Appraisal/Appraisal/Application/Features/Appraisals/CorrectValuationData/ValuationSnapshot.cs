using System.Text.Json;
using System.Text.Json.Nodes;

namespace Appraisal.Application.Features.Appraisals.CorrectValuationData;

/// <summary>The correctable columns of ValuationAnalyses: everything except the keys and audit stamps.</summary>
internal sealed record ValuationCorrectionData(
    string ValuationApproach,
    DateTime ValuationDate,
    decimal AppraisedValue,
    decimal? ForcedSaleValue,
    decimal? InsuranceValue,
    decimal? MachineryInsuranceValue,
    decimal? ForceSaleRate,
    string Currency,
    string? AppraiserOpinion,
    string? ValuationNotes);

/// <summary>
/// What a valuation correction is diffed on: one <c>Valuation</c> section holding the correctable columns, so
/// <see cref="CorrectPropertyData.SnapshotDiff"/> writes audit keys in the same style as a property correction
/// (<c>Valuation.AppraisedValue</c>, like <c>Land.OwnerName</c>).
/// </summary>
internal static class ValuationSnapshot
{
    private const string Section = "Valuation";

    public static JsonObject Take(ValuationAnalysis valuation) => new()
    {
        [Section] = JsonSerializer.SerializeToNode(new ValuationCorrectionData(
            valuation.ValuationApproach,
            valuation.ValuationDate,
            valuation.AppraisedValue,
            valuation.ForcedSaleValue,
            valuation.InsuranceValue,
            valuation.MachineryInsuranceValue,
            valuation.ForceSaleRate,
            valuation.Currency,
            valuation.AppraiserOpinion,
            valuation.ValuationNotes))
    };

    /// <summary>The stored values as they were when <paramref name="snapshot"/> was taken.</summary>
    public static ValuationCorrectionData Read(JsonObject snapshot) =>
        snapshot[Section].Deserialize<ValuationCorrectionData>()!;

    /// <summary>
    /// The stored values with the fields present in <paramref name="data"/> laid over them: a field that is absent
    /// keeps its stored value, a field sent as null is cleared. This is what lets the page send only the fields it
    /// edits while the endpoint stays able to correct every column.
    /// </summary>
    public static ValuationCorrectionData Overlay(JsonObject snapshot, JsonElement data)
    {
        var fields = snapshot[Section]!.DeepClone().AsObject();

        foreach (var property in data.EnumerateObject())
        {
            // The page sends camelCase; match the stored column name case-insensitively.
            var name = fields.Select(f => f.Key)
                           .FirstOrDefault(k => string.Equals(k, property.Name, StringComparison.OrdinalIgnoreCase))
                       ?? throw new BadRequestException($"'{property.Name}' is not a correctable valuation field.");

            fields[name] = JsonNode.Parse(property.Value.GetRawText());
        }

        try
        {
            return fields.Deserialize<ValuationCorrectionData>()!;
        }
        catch (JsonException ex)
        {
            // Same wording as the global handler uses for a malformed body on the real endpoints.
            throw new BadRequestException($"Invalid value at '{ex.Path}'. Please check the data type and format.");
        }
    }

    /// <summary>
    /// The appraisal date to store. Only the calendar day is corrected, read in the application time zone
    /// whatever form the client sent ("2026-03-01", "...T17:00:00Z", "...+07:00"). The same day as stored
    /// (which includes a date that was not sent) keeps the stored value exactly, time of day included, so an
    /// appointment-synced 10:30 is not rewritten and not logged as a change. A moved day is stored at midnight:
    /// it no longer comes from an appointment, so carrying the old time over would claim a time nobody entered.
    /// </summary>
    public static DateTime ResolveValuationDate(
        DateTime sent, DateTime stored, Func<DateTime, DateTime> toApplicationTime)
    {
        var day = (sent.Kind switch
        {
            DateTimeKind.Utc => toApplicationTime(sent),
            DateTimeKind.Local => toApplicationTime(sent.ToUniversalTime()),
            _ => sent,
        }).Date;

        return day == stored.Date ? stored : DateTime.SpecifyKind(day, DateTimeKind.Unspecified);
    }
}
