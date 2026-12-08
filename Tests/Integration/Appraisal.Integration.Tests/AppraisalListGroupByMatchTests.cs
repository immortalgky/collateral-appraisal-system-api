using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Appraisal.Application.Features.Appraisals.ExportAppraisals;
using Appraisal.Application.Features.Appraisals.GetAppraisals;
using Appraisal.Application.Features.Appraisals.Shared;
using Appraisal.Infrastructure;
using Dapper;
using Integration.Auth.Integration.Tests.Bff;
using Integration.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shared.Data;
using Shared.Identity;
using Shared.Time;
using AppraisalAggregate = Appraisal.Domain.Appraisals.Appraisal;

namespace Integration.Appraisal.Integration.Tests;

/// <summary>
/// <c>groupByMatch=true</c> on the all-fields search: each appraisal is listed once, under the
/// highest-priority field it matched, groups in priority order and the user's sort inside a group.
///
/// Every test searches a token unique to it (the database is shared and never cleaned), so the
/// result holds exactly the rows the test seeded. A seeded row matches the token on the columns it
/// is given and carries unrelated values everywhere else.
/// </summary>
[Collection("Integration")]
public class AppraisalListGroupByMatchTests(IntegrationTestFixture fixture)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Match(string Field, string Value);

    private sealed record Row(
        Guid Id,
        List<Match>? MatchedOn,
        string? MatchGroup,
        int? MatchGroupCount,
        bool? MatchGroupContinued);

    private sealed record Page(List<Row> Items, int Count);

    private sealed record Response(Page Result);

    /// <summary>Which columns of one seeded appraisal carry the search token (null = an unrelated value).</summary>
    private sealed record Spec(
        string? AppraisalNumber = null,
        string? RequestNumber = null,
        string? Customer = null,
        string? ContactPerson = null,
        string? Requestor = null,
        string? Title = null,
        string? Condo = null,
        string? Owner = null,
        DateTime? CreatedAt = null);

    private static readonly DateTime Baseline = new(2030, 1, 1, 8, 0, 0);

    private static string Unique() => Guid.NewGuid().ToString("N")[..8];

    private async Task<Guid> SeedAsync(Spec spec)
    {
        var requestId = Guid.CreateVersion7();
        var salt = Unique();

        using var scope = fixture.IntegrationTestWebApplicationFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppraisalDbContext>();
        var appraisal = AppraisalAggregate.Create(
            requestId: requestId, appraisalType: "New", priority: "Normal", now: DateTime.Now);
        appraisal.SetAppraisalNumber(spec.AppraisalNumber ?? $"ZZ{salt}");
        db.Appraisals.Add(appraisal);
        await db.SaveChangesAsync();

        var connection = scope.ServiceProvider.GetRequiredService<ISqlConnectionFactory>().GetOpenConnection();
        await connection.ExecuteAsync(
            """
            INSERT INTO request.Requests
                (Id, RequestNumber, Status, Requestor, RequestorName, Creator, CreatorName,
                 IsPma, IsDeleted, CreatedAt)
            VALUES
                (@RequestId, @RequestNumber, 'Draft', 'P0000', @Requestor, 'P0000', 'Creator',
                 0, 0, SYSDATETIME());

            INSERT INTO request.RequestDetails (RequestId, HasAppraisalBook, ContactPersonName)
            VALUES (@RequestId, 0, @ContactPerson);

            INSERT INTO request.RequestCustomers (RequestId, Name, ContactNumber)
            VALUES (@RequestId, @Customer, '0800000000');

            INSERT INTO request.RequestTitles
                (Id, RequestId, TitleFamily, SequenceNumber, TitleNumber, CondoName, OwnerName)
            VALUES (NEWID(), @RequestId, 'L', 0, @Title, @Condo, @Owner);

            UPDATE appraisal.Appraisals SET CreatedAt = @CreatedAt WHERE Id = @AppraisalId;
            """,
            new
            {
                RequestId = requestId,
                AppraisalId = appraisal.Id,
                RequestNumber = spec.RequestNumber ?? $"RQ{salt}",
                Requestor = spec.Requestor ?? $"Rq{salt}",
                ContactPerson = spec.ContactPerson ?? $"Cp{salt}",
                Customer = spec.Customer ?? $"Cu{salt}",
                Title = spec.Title ?? $"Ti{salt}",
                Condo = spec.Condo ?? $"Co{salt}",
                Owner = spec.Owner ?? $"Ow{salt}",
                CreatedAt = spec.CreatedAt ?? Baseline,
            });

        return appraisal.Id;
    }

    private async Task<string> GetBodyAsync(string url)
    {
        // /api/v1 is LOS's route and wants a real "integration" token, which only the factory that
        // keeps the real authentication schemes can mint; the browser route takes the bypass user.
        // Both hosts share the one database the rows were seeded into.
        using var client = url.StartsWith("/api/v1/", StringComparison.Ordinal)
            ? await LosClientAsync()
            : BrowserClient();
        var response = await client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"GET {url} -> {(int)response.StatusCode}: {body}");
        return body;
    }

    private HttpClient BrowserClient()
    {
        var client = fixture.IntegrationTestWebApplicationFactory.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(5);   // a fresh host's first request can outlast the 100 s default
        return client;
    }

    private async Task<HttpClient> LosClientAsync()
    {
        var client = fixture.BffWebApplicationFactory.CreateBrowser(handleCookies: false);
        client.Timeout = TimeSpan.FromMinutes(5);   // a fresh host's first request can outlast the 100 s default
        var token = await BffTestSupport.ClientCredentialsTokenAsync(client, "integration");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<Page> ListAsync(string query, string path = "/appraisals") =>
        JsonSerializer.Deserialize<Response>(await GetBodyAsync($"{path}?{query}"), Json)!.Result;

    private static string Term(string token) => Uri.EscapeDataString(token);

    // ── grouping ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Each_appraisal_lands_in_its_highest_priority_group_and_groups_follow_the_priority_order()
    {
        var t = $"GM{Unique()}";

        // Seeded out of priority order on purpose, newest first, so neither insertion order nor
        // CreatedAt can pass for the group order.
        var owner = await SeedAsync(new Spec(Owner: $"{t}o", CreatedAt: Baseline.AddHours(9)));
        var condo = await SeedAsync(new Spec(Condo: $"{t}c", CreatedAt: Baseline.AddHours(8)));
        var title = await SeedAsync(new Spec(Title: $"{t}t", CreatedAt: Baseline.AddHours(7)));
        var requestor = await SeedAsync(new Spec(Requestor: $"{t}q", CreatedAt: Baseline.AddHours(6)));
        var contactPerson = await SeedAsync(new Spec(ContactPerson: $"{t}p", CreatedAt: Baseline.AddHours(5)));
        // Matches customer, requestor, title and owner: the customer name outranks the rest.
        var multi = await SeedAsync(new Spec(
            Customer: $"{t}m", Requestor: $"{t}m", Title: $"{t}m", Owner: $"{t}m", CreatedAt: Baseline.AddHours(4)));
        var customer = await SeedAsync(new Spec(Customer: $"{t}u", CreatedAt: Baseline.AddHours(3)));
        var request = await SeedAsync(new Spec(RequestNumber: $"{t}r", CreatedAt: Baseline.AddHours(2)));
        var number = await SeedAsync(new Spec(AppraisalNumber: $"{t}n", CreatedAt: Baseline.AddHours(1)));

        var page = await ListAsync($"pageSize=50&groupByMatch=true&search={Term(t)}");

        Assert.Equal(9, page.Count);
        Assert.Equal(
            [
                (number, "appraisalNumber", 1), (request, "requestNumber", 1),
                // Inside the group the default sort (newest first) applies: multi is newer than customer.
                (multi, "customerName", 2), (customer, "customerName", 2),
                (contactPerson, "contactPersonName", 1), (requestor, "requestorName", 1),
                (title, "titleNumber", 1), (owner, "ownerName", 1), (condo, "condoName", 1)
            ],
            page.Items.Select(r => (r.Id, r.MatchGroup!, r.MatchGroupCount!.Value)).ToList());
        Assert.All(page.Items, r => Assert.False(r.MatchGroupContinued));

        // matchedOn is unchanged: all matched fields, not just the winning one.
        var multiRow = page.Items.Single(r => r.Id == multi);
        Assert.Equal(
            ["customerName", "ownerName", "requestorName", "titleNumber"],
            multiRow.MatchedOn!.Select(m => m.Field).Order().ToList());
    }

    [Fact]
    public async Task The_users_sort_applies_inside_each_group_and_leaves_the_group_order_alone()
    {
        var t = $"GS{Unique()}";
        var newer = await SeedAsync(new Spec(Customer: $"{t}1", CreatedAt: Baseline.AddDays(2)));
        var older = await SeedAsync(new Spec(Customer: $"{t}2", CreatedAt: Baseline.AddDays(1)));
        var byNumber = await SeedAsync(new Spec(AppraisalNumber: $"{t}n", CreatedAt: Baseline.AddDays(3)));
        var owner = await SeedAsync(new Spec(Owner: $"{t}o", CreatedAt: Baseline.AddDays(4)));
        var ownerOlder = await SeedAsync(new Spec(Owner: $"{t}p", CreatedAt: Baseline));

        var desc = await ListAsync($"pageSize=50&groupByMatch=true&search={Term(t)}");
        var asc = await ListAsync($"pageSize=50&groupByMatch=true&sortBy=CreatedAt&sortDir=asc&search={Term(t)}");

        Assert.Equal([byNumber, newer, older, owner, ownerOlder], desc.Items.Select(r => r.Id));
        Assert.Equal([byNumber, older, newer, ownerOlder, owner], asc.Items.Select(r => r.Id));
    }

    [Fact]
    public async Task Group_count_covers_the_whole_group_and_continued_flags_a_page_that_opens_mid_group()
    {
        var t = $"GP{Unique()}";
        // 2 appraisalNumber + 5 customerName + 3 titleNumber, at 4 per page:
        //   page 0: n n c c   page 1: c c c t   page 2: t t
        for (var i = 0; i < 2; i++)
            await SeedAsync(new Spec(AppraisalNumber: $"{t}n{i}", CreatedAt: Baseline.AddMinutes(i)));
        for (var i = 0; i < 5; i++)
            await SeedAsync(new Spec(Customer: $"{t}c{i}", CreatedAt: Baseline.AddMinutes(i)));
        for (var i = 0; i < 3; i++)
            await SeedAsync(new Spec(Title: $"{t}t{i}", CreatedAt: Baseline.AddMinutes(i)));

        var pages = new List<Page>();
        for (var n = 0; n < 3; n++)
            pages.Add(await ListAsync($"pageSize=4&pageNumber={n}&groupByMatch=true&search={Term(t)}"));

        Assert.All(pages, p => Assert.Equal(10, p.Count));
        Assert.Equal(
            [
                [("appraisalNumber", 2), ("appraisalNumber", 2), ("customerName", 5), ("customerName", 5)],
                [("customerName", 5), ("customerName", 5), ("customerName", 5), ("titleNumber", 3)],
                [("titleNumber", 3), ("titleNumber", 3)]
            ],
            pages.Select(p => p.Items.Select(r => (r.MatchGroup!, r.MatchGroupCount!.Value)).ToList()));

        // Page 0 starts a group; pages 1 and 2 open on the tail of customerName and titleNumber.
        Assert.False(pages[0].Items[0].MatchGroupContinued);
        Assert.True(pages[1].Items[0].MatchGroupContinued);
        Assert.True(pages[2].Items[0].MatchGroupContinued);
        // Page 1's last group starts on that page.
        Assert.False(pages[1].Items[^1].MatchGroupContinued);
    }

    [Fact]
    public async Task A_page_past_the_end_is_empty_but_still_reports_the_total()
    {
        var t = $"GE{Unique()}";
        await SeedAsync(new Spec(Customer: $"{t}1"));
        await SeedAsync(new Spec(Customer: $"{t}2"));

        var page = await ListAsync($"pageSize=4&pageNumber=3&groupByMatch=true&search={Term(t)}");

        Assert.Empty(page.Items);
        Assert.Equal(2, page.Count);
    }

    // ── customerName, requestNumber, appraisalNumber match mid-word ───────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task All_fields_finds_a_customer_a_request_number_and_an_appraisal_number_by_a_middle_part(bool grouped)
    {
        var t = $"MW{Unique()}";
        var customer = await SeedAsync(new Spec(Customer: $"คุณสมชาย{t}นามสกุล"));
        var request = await SeedAsync(new Spec(RequestNumber: $"REQ-{t}-001"));
        var number = await SeedAsync(new Spec(AppraisalNumber: $"69{t}01"));
        // A prefix-only field must not match mid-word: the contact person stays prefix.
        var contactPerson = await SeedAsync(new Spec(ContactPerson: $"X{t}"));

        var page = await ListAsync($"pageSize=50&groupByMatch={grouped.ToString().ToLowerInvariant()}&search={Term(t)}");

        Assert.Equal(3, page.Count);
        Assert.Equivalent(new[] { customer, request, number }, page.Items.Select(r => r.Id));
        Assert.DoesNotContain(page.Items, r => r.Id == contactPerson);
        Assert.Equal("customerName", page.Items.Single(r => r.Id == customer).MatchedOn!.Single().Field);
        Assert.Equal("requestNumber", page.Items.Single(r => r.Id == request).MatchedOn!.Single().Field);
        Assert.Equal("appraisalNumber", page.Items.Single(r => r.Id == number).MatchedOn!.Single().Field);
    }

    [Fact]
    public async Task A_customer_name_with_thai_digits_is_found_by_those_digits()
    {
        // Digit folding is for the number arms; a free-text name keeps its Thai digits.
        var id = await SeedAsync(new Spec(Customer: $"หจก. ๑๒๓ ก่อสร้าง {Unique()}"));

        // Newest first (Baseline is 2030), so the row is on page 1 however many others match.
        var page = await ListAsync("pageSize=200&search=" + Term("๑๒๓"));

        Assert.Contains(page.Items, r => r.Id == id && r.MatchedOn!.Any(m => m.Field == "customerName"));
    }

    [Fact]
    public async Task The_first_matched_on_reason_is_the_one_the_group_header_names()
    {
        var t = $"MO{Unique()}";
        // contactPersonName sorts before customerName alphabetically, but customerName is the group.
        var id = await SeedAsync(new Spec(Customer: $"{t}u", ContactPerson: $"{t}p"));

        var page = await ListAsync($"pageSize=50&groupByMatch=true&search={Term(t)}");

        var row = page.Items.Single(r => r.Id == id);
        Assert.Equal("customerName", row.MatchGroup);
        Assert.Equal(["customerName", "contactPersonName"], row.MatchedOn!.Select(m => m.Field));
    }

    [Fact]
    public async Task A_star_term_still_finds_the_substring_arms_and_a_literal_percent_matches_nothing_extra()
    {
        var t = $"MS{Unique()}";
        var customer = await SeedAsync(new Spec(Customer: $"abc{t}xyz"));

        var star = await ListAsync($"pageSize=50&search={Term($"*{t}*")}");
        var percent = await ListAsync($"pageSize=50&search={Term($"{t}%")}");

        Assert.Equal([customer], star.Items.Select(r => r.Id));
        Assert.Empty(percent.Items);
    }

    // ── nothing changes without the flag ─────────────────────────────────────

    [Theory]
    [InlineData("/appraisals")]
    [InlineData("/api/v1/appraisals")]
    public async Task Without_groupByMatch_the_order_and_total_are_unchanged_and_no_group_is_returned(string path)
    {
        var t = $"GN{Unique()}";
        // Newest first overall; with grouping the appraisalNumber row would jump to the top.
        var owner = await SeedAsync(new Spec(Owner: $"{t}o", CreatedAt: Baseline.AddDays(3)));
        var customer = await SeedAsync(new Spec(Customer: $"{t}c", CreatedAt: Baseline.AddDays(2)));
        var number = await SeedAsync(new Spec(AppraisalNumber: $"{t}n", CreatedAt: Baseline.AddDays(1)));

        var plain = await ListAsync($"pageSize=50&search={Term(t)}", path);
        var off = await ListAsync($"pageSize=50&groupByMatch=false&search={Term(t)}", path);

        Assert.Equal(3, plain.Count);
        Assert.Equal([owner, customer, number], plain.Items.Select(r => r.Id));
        Assert.Equal(plain.Items.Select(r => r.Id), off.Items.Select(r => r.Id));
        Assert.All(plain.Items.Concat(off.Items), r =>
        {
            Assert.Null(r.MatchGroup);
            Assert.Null(r.MatchGroupCount);
            Assert.Null(r.MatchGroupContinued);
            Assert.NotNull(r.MatchedOn);
        });
    }

    [Theory]
    [InlineData("/appraisals")]
    [InlineData("/api/v1/appraisals")]
    public async Task groupByMatch_has_no_effect_without_the_all_fields_search(string path)
    {
        var t = $"GO{Unique()}";
        var newer = await SeedAsync(new Spec(AppraisalNumber: $"{t}a", CreatedAt: Baseline.AddDays(2)));
        var older = await SeedAsync(new Spec(AppraisalNumber: $"{t}b", CreatedAt: Baseline.AddDays(1)));

        // The pinned single-column search, and a term shorter than the minimum that matches nothing.
        var pinned = await ListAsync($"pageSize=50&groupByMatch=true&appraisalNumber={Term(t)}", path);
        var tooShort = await ListAsync("pageSize=50&groupByMatch=true&search=ab", path);
        var empty = await ListAsync("pageSize=1&groupByMatch=true", path);

        Assert.Equal([newer, older], pinned.Items.Select(r => r.Id));
        Assert.Empty(tooShort.Items);
        Assert.Equal(0, tooShort.Count);
        Assert.All(pinned.Items.Concat(empty.Items), r =>
        {
            Assert.Null(r.MatchGroup);
            Assert.Null(r.MatchGroupCount);
            Assert.Null(r.MatchGroupContinued);
        });
    }

    [Fact]
    public async Task The_integration_mirror_groups_when_asked()
    {
        var t = $"GI{Unique()}";
        var owner = await SeedAsync(new Spec(Owner: $"{t}o", CreatedAt: Baseline.AddDays(2)));
        var number = await SeedAsync(new Spec(AppraisalNumber: $"{t}n", CreatedAt: Baseline.AddDays(1)));

        var page = await ListAsync($"pageSize=50&groupByMatch=true&search={Term(t)}", "/api/v1/appraisals");

        Assert.Equal([number, owner], page.Items.Select(r => r.Id));
        Assert.Equal(["appraisalNumber", "ownerName"], page.Items.Select(r => r.MatchGroup));
    }

    // ── export ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Export_follows_the_group_order_and_adds_a_matched_on_column()
    {
        var t = $"GX{Unique()}";
        await SeedAsync(new Spec(Owner: $"{t}o", CreatedAt: Baseline.AddDays(3)));
        await SeedAsync(new Spec(Customer: $"{t}c", CreatedAt: Baseline.AddDays(2)));
        await SeedAsync(new Spec(AppraisalNumber: $"{t}n", CreatedAt: Baseline.AddDays(1)));

        // The fixture's bypass user cannot open the workspace, which the export requires, so the
        // handler is driven directly with a caller that can. Everything else is the real thing.
        using var scope = fixture.IntegrationTestWebApplicationFactory.Services.CreateScope();
        var user = Substitute.For<ICurrentUserService>();
        user.HasPermission("APPRAISAL_VIEW").Returns(true);
        var handler = new ExportAppraisalsQueryHandler(
            scope.ServiceProvider.GetRequiredService<ISqlConnectionFactory>(),
            scope.ServiceProvider.GetRequiredService<IDateTimeProvider>(),
            user,
            scope.ServiceProvider.GetRequiredService<IAddressNameSearch>());

        async Task<List<string>> ExportAsync(bool grouped)
        {
            var result = await handler.Handle(
                new ExportAppraisalsQuery(new GetAppraisalsFilterRequest(Search: t) { GroupByMatch = grouped }, "csv"),
                CancellationToken.None);
            return Encoding.UTF8.GetString(result.FileBytes).TrimStart((char)0xFEFF)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).ToList();
        }

        var grouped = await ExportAsync(true);
        var plain = await ExportAsync(false);

        Assert.EndsWith(",Property Count,Matched On", grouped[0]);
        Assert.EndsWith(",Property Count", plain[0]);

        string Cell(string line) => line.Split(',')[^1].Trim('"');
        Assert.Equal(["Appraisal Number", "Customer Name", "Owner Name"], grouped.Skip(1).Select(Cell));
        Assert.StartsWith($"\"{t}n\"", grouped[1]);

        // Without the flag: no extra column, newest first (the appraisal-number row is the oldest).
        Assert.Equal(4, plain.Count);
        Assert.StartsWith($"\"{t}n\"", plain[3]);
    }
}
