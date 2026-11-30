using FluentAssertions;
using Reporting.Application.Providers.Sections;

namespace Reporting.Tests;

/// <summary>A condo area row is counted once, in the bucket its free-text description names; "ห้องชุด" is room area.</summary>
public class CondoAreaKindTests
{
    [Theory]
    [InlineData("ห้องชุด", "Interior")]
    [InlineData("พื้นที่ภายใน", "Interior")]
    [InlineData("interior", "Interior")]
    [InlineData("ระเบียง", "Balcony")]
    [InlineData("ระเบียงห้องชุด", "Balcony")]
    [InlineData("แอร์ห้องชุด", "AirCon")]
    [InlineData("AirCond", "AirCon")]
    [InlineData("ห้องน้ำรวม", "Other")]
    [InlineData(null, "Other")]
    public void A_description_lands_in_one_bucket(string? description, string expected) =>
        CondoSectionLoader.Classify(description).ToString().Should().Be(expected);

    [Fact]
    public void The_buckets_add_up_to_the_rows_with_nothing_counted_twice()
    {
        var (interior, balcony, airCon, other) = CondoSectionLoader.SumByKind(
        [
            ("ห้องชุด", 30m), ("พื้นที่ภายในห้องชุด", 5m), ("ระเบียงห้องชุด", 4m), ("แอร์", 2m), ("ห้องน้ำรวม", 1m), ("ห้องชุด", null)
        ]);

        (interior, balcony, airCon, other).Should().Be((35m, 4m, 2m, 1m));
        (interior + balcony + airCon + other).Should().Be(42m);
    }
}
