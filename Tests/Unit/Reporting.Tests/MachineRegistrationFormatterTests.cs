using FluentAssertions;
using Reporting.Application.Formatting;
using Reporting.Application.Providers;

namespace Reporting.Tests;

/// <summary>A stored DIW range NN-NNN-NNN-NNNN-NNNN prints "… ถึง NNNN"; a single number and legacy free text print as entered.</summary>
public class MachineRegistrationFormatterTests
{
    [Theory]
    [InlineData("41-310-306-0001-0010", "41-310-306-0001 ถึง 0010")]
    [InlineData("41-310-306-0001", "41-310-306-0001")]
    [InlineData("11-0518/2559", "11-0518/2559")]
    [InlineData("สบ-0214/2564", "สบ-0214/2564")]
    [InlineData("R-1000-2569", "R-1000-2569")]
    [InlineData("57-314-701-0026/2569-ABCDE", "57-314-701-0026/2569-ABCDE")]
    [InlineData("41-310-306-0001-0010-0020", "41-310-306-0001-0010-0020")]
    [InlineData("", "")]
    [InlineData("  ", "  ")]
    public void Format_prints_a_range_in_DIW_wording_and_anything_else_unchanged(string input, string expected)
        => MachineRegistrationFormatter.Format(input).Should().Be(expected);

    [Fact]
    public void Format_keeps_null_null() => MachineRegistrationFormatter.Format(null).Should().BeNull();

    [Fact]
    public void A_range_among_singles_is_its_own_entry_and_never_merges_with_neighbours()
    {
        MachineRegistrationList.Build(["41-310-306-0001-0010", "41-310-306-0011", "41-310-306-0012", "AB-77"])
            .Should().Equal("41-310-306-0001 ถึง 0010", "41-310-306-0011 ถึง 0012", "AB-77");

        // the single just before a range does not swallow it, and the singles around it still collapse
        MachineRegistrationList.Build(["41-310-306-0001", "41-310-306-0002", "41-310-306-0002-0009"])
            .Should().Equal("41-310-306-0001 ถึง 0002", "41-310-306-0002 ถึง 0009");
    }
}
