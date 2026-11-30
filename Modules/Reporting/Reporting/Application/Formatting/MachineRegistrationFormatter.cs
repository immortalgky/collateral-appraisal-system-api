using System.Text.RegularExpressions;

namespace Reporting.Application.Formatting;

/// <summary>
/// A DIW machinery registration is NN-NNN-NNN-NNNN; a run of machines under one entry is stored as NN-NNN-NNN-NNNN-NNNN
/// (start-end) and prints "41-310-306-0001 ถึง 0010". A single number and any legacy free text print as entered.
/// </summary>
internal static partial class MachineRegistrationFormatter
{
    [GeneratedRegex(@"^(\d{2}-\d{3}-\d{3}-\d{4})-(\d{4})$", RegexOptions.CultureInvariant)]
    private static partial Regex Range();

    public static bool IsRange(string? value) => value is not null && Range().IsMatch(value);

    public static string? Format(string? value) => value is null ? null : Range().Replace(value, "$1 ถึง $2");
}
