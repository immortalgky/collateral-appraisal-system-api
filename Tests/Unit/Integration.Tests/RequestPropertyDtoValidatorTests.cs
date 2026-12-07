using FluentAssertions;
using Integration.Application.Validation;
using Request.Contracts.Requests.Dtos;

namespace Integration.Tests;

public class RequestPropertyDtoValidatorTests
{
    private static RequestPropertyDto DtoFor(string? buildingTypeOther) =>
        new("L", "B", buildingTypeOther, null);

    [Theory]
    [InlineData(null)]
    [InlineData(100)]
    public void BuildingTypeOther_NullOrAtLimit_IsValid(int? length)
    {
        var other = length is null ? null : new string('x', length.Value);

        new RequestPropertyDtoValidator().Validate(DtoFor(other)).IsValid.Should().BeTrue();
    }

    [Fact]
    public void BuildingTypeOther_OverLimit_IsInvalid()
    {
        var result = new RequestPropertyDtoValidator().Validate(DtoFor(new string('x', 101)));

        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.PropertyName == "BuildingTypeOther");
    }
}
