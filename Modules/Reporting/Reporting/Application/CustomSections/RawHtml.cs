namespace Reporting.Application.CustomSections;

/// <summary>
/// HTML that is already safe to print: only <see cref="TipTapHtmlRenderer"/> makes one. The template renderer HTML-encodes every string of the
/// model, so a plain string holding markup would print as text; a <see cref="RawHtml"/> is passed through untouched.
/// </summary>
public sealed class RawHtml
{
    internal RawHtml(string value) => Value = value;

    internal string Value { get; }
}
