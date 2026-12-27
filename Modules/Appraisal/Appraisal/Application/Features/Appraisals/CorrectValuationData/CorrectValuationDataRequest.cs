using System.Text.Json;

namespace Appraisal.Application.Features.Appraisals.CorrectValuationData;

/// <summary>
/// Wire contract: <c>data</c> holds only the valuation columns to change (camelCase). An absent column keeps
/// its stored value; a column sent as null is cleared.
/// </summary>
public record CorrectValuationDataRequest(string Reason, JsonElement Data);
