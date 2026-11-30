using Reporting.Application.Providers;

namespace Reporting.Tests;

public class MarketDemandConditionsTests
{
    private static string? Build(bool? available, string? level, string? other)
        => AppraisalSummaryMachineDataProvider.BuildMarketDemandConditions(available, level, other);

    [Theory]
    [InlineData("01", "มีความต้องการของตลาดอยู่ในระดับสูง")]
    [InlineData("02", "มีความต้องการของตลาดอยู่ในระดับปานกลาง")]
    [InlineData("03", "มีความต้องการของตลาดอยู่ในระดับต่ำ")]
    public void Available_with_known_level(string level, string expected)
        => Assert.Equal(expected, Build(true, level, null));

    [Fact]
    public void Other_level_uses_trimmed_text()
        => Assert.Equal("มีความต้องการของตลาดอยู่ในระดับตามฤดูกาล", Build(true, "99", "  ตามฤดูกาล "));

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void Other_level_with_blank_text_says_plain_demand(string? other)
        => Assert.Equal("มีความต้องการของตลาด", Build(true, "99", other));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Available_without_level_says_plain_demand(string? level)
        => Assert.Equal("มีความต้องการของตลาด", Build(true, level, null));

    [Fact]
    public void Available_without_level_or_text_says_plain_demand()
        => Assert.Equal("มีความต้องการของตลาด", Build(true, null, null));

    [Fact]
    public void Unknown_level_says_plain_demand()
        => Assert.Equal("มีความต้องการของตลาด", Build(true, "04", null));

    [Fact]
    public void Level_is_trimmed()
        => Assert.Equal("มีความต้องการของตลาดอยู่ในระดับสูง", Build(true, "01 ", null));

    [Fact]
    public void Not_available()
        => Assert.Equal("ไม่มีความต้องการของตลาด", Build(false, "01", null));

    [Fact]
    public void Unknown_availability_prints_nothing()
        => Assert.Null(Build(null, "01", null));
}
