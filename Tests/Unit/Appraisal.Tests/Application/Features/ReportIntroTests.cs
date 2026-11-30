using Appraisal.Application.Features.Appraisals.GetReportIntro;
using Appraisal.Application.Features.Appraisals.UpdateReportIntro;
using Appraisal.Domain.Appraisals;
using Appraisal.Domain.Appraisals.Exceptions;
using Appraisal.Infrastructure;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Shared.Data.Interceptors;
using Shared.Identity;
using Shared.Time;
using AppraisalAggregate = Appraisal.Domain.Appraisals.Appraisal;

namespace Appraisal.Tests.Application.Features;

public class ReportIntroTests
{
    private readonly AppraisalDbContext _db;

    public ReportIntroTests()
    {
        // The audit columns are required; production fills them in an interceptor, so the test does too.
        var clock = Substitute.For<IDateTimeProvider>();
        clock.ApplicationNow.Returns(new DateTime(2026, 11, 29, 10, 0, 0));
        var user = Substitute.For<ICurrentUserService>();
        user.UserCode.Returns("EMP042");
        _db = new AppraisalDbContext(new DbContextOptionsBuilder<AppraisalDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(new AuditableEntityInterceptor(clock, user))
            .Options);
    }

    private async Task<Guid> GivenAppraisalAsync()
    {
        var appraisal = AppraisalAggregate.Create(Guid.NewGuid(), "New", "Normal", new DateTime(2026, 1, 1));
        _db.Appraisals.Add(appraisal);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return appraisal.Id;
    }

    private Task<UpdateReportIntroResult> SaveAsync(Guid id, string? assignment = null, string? purpose = null, string? characteristics = null) =>
        new UpdateReportIntroCommandHandler(_db).Handle(new UpdateReportIntroCommand(id, assignment, purpose, characteristics), TestContext.Current.CancellationToken);

    [Fact]
    public void Update_patches_the_three_texts_null_keeps_and_empty_clears()
    {
        var intro = AppraisalReportIntro.Create(Guid.NewGuid());

        intro.Update("มอบหมาย", "วัตถุประสงค์", "ลักษณะ");
        intro.Update(null, "ใหม่", null);
        Assert.Equal("มอบหมาย", intro.Assignment);        // null keeps
        Assert.Equal("ใหม่", intro.ValuationPurpose);
        Assert.Equal("ลักษณะ", intro.PropertyCharacteristics);

        intro.Update("", "", "");
        Assert.Equal("", intro.Assignment);                // "" clears
        Assert.Equal("", intro.ValuationPurpose);
        Assert.Equal("", intro.PropertyCharacteristics);
    }

    [Fact]
    public async Task Get_returns_all_nulls_when_nothing_is_saved()
    {
        var id = await GivenAppraisalAsync();

        var result = await new GetReportIntroQueryHandler(_db).Handle(new GetReportIntroQuery(id), TestContext.Current.CancellationToken);

        Assert.Equal(new GetReportIntroResult(null, null, null), result);
    }

    [Fact]
    public async Task Put_creates_the_row_then_updates_the_same_one_with_the_patch_rule()
    {
        var id = await GivenAppraisalAsync();

        await SaveAsync(id, "ก", "ข", "ค");
        var second = await SaveAsync(id, purpose: "ข2");   // the other two stay

        Assert.Equal(new UpdateReportIntroResult("ก", "ข2", "ค"), second);
        Assert.Equal(1, await _db.AppraisalReportIntros.CountAsync(i => i.AppraisalId == id, TestContext.Current.CancellationToken));

        var cleared = await SaveAsync(id, assignment: "");
        Assert.Equal("", cleared.Assignment);

        var read = await new GetReportIntroQueryHandler(_db).Handle(new GetReportIntroQuery(id), TestContext.Current.CancellationToken);
        Assert.Equal(new GetReportIntroResult("", "ข2", "ค"), read);
    }

    [Fact]
    public async Task An_unknown_appraisal_is_a_404_for_both_get_and_put()
    {
        var unknown = Guid.NewGuid();

        await Assert.ThrowsAsync<AppraisalNotFoundException>(() =>
            new GetReportIntroQueryHandler(_db).Handle(new GetReportIntroQuery(unknown), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<AppraisalNotFoundException>(() => SaveAsync(unknown, "x"));
    }

    [Fact]
    public void The_validator_caps_each_text_at_4000_characters()
    {
        var validator = new UpdateReportIntroCommandValidator();
        var id = Guid.NewGuid();

        Assert.True(validator.Validate(new UpdateReportIntroCommand(id, new string('ก', 4000))).IsValid);
        Assert.False(validator.Validate(new UpdateReportIntroCommand(id, new string('ก', 4001))).IsValid);
        Assert.False(validator.Validate(new UpdateReportIntroCommand(id, ValuationPurpose: new string('ก', 4001))).IsValid);
        Assert.False(validator.Validate(new UpdateReportIntroCommand(id, PropertyCharacteristics: new string('ก', 4001))).IsValid);
    }
}
