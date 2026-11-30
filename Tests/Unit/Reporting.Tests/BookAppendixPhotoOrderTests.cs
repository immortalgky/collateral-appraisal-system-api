using System.Data;
using FluentAssertions;
using Reporting.Application.Providers.Sections;
using Reporting.Tests.Infrastructure;

namespace Reporting.Tests;

public class BookAppendixPhotoOrderTests
{
    [Fact]
    public async Task Photos_tab_topics_come_first_in_the_appendix_and_slot_names_follow_the_final_order()
    {
        var pdfDoc = Guid.NewGuid();
        var appendix = new DataTable();
        foreach (var (n, t) in new[] { ("AppendixTypeCode", typeof(string)), ("AppendixTypeName", typeof(string)), ("SortOrder", typeof(int)), ("LayoutColumns", typeof(int)),
                                       ("DisplaySequence", typeof(int)), ("DocumentId", typeof(Guid)), ("FilePath", typeof(string)), ("MimeType", typeof(string)), ("Caption", typeof(string)) })
            appendix.Columns.Add(n, t);
        appendix.Rows.Add("BRIEF_MAP", "Brief map", 1, 1, 1, pdfDoc, "/f/map.pdf", "application/pdf", DBNull.Value);

        var topics = new DataTable();
        foreach (var (n, t) in new[] { ("TopicId", typeof(Guid)), ("TopicName", typeof(string)), ("SortOrder", typeof(int)), ("DisplayColumns", typeof(int)),
                                       ("DocumentId", typeof(Guid)), ("PhotoNumber", typeof(int)), ("Caption", typeof(string)), ("FilePath", typeof(string)), ("MimeType", typeof(string)) })
            topics.Columns.Add(n, t);
        topics.Rows.Add(Guid.NewGuid(), "รูปถ่ายหลักประกัน", 1, 2, Guid.NewGuid(), 1, DBNull.Value, "/f/p1.jpg", "image/jpeg");

        var f = new FakeSqlConnectionFactory();
        f.EnqueueResult(appendix);   // the formal appendix query runs first, then the Photos-tab query
        f.EnqueueResult(topics);

        var (section, slots) = await AppendixSectionLoader.LoadAsync(f.GetOpenConnection(), Guid.NewGuid());

        section!.Groups.Select(g => g.TypeNameThai).Should().Equal("รูปถ่ายหลักประกัน", "แผนที่สังเขป");   // photos first, then the formal groups
        section.Groups.Select(g => g.SlotName).Should().Equal("appendix-0", "appendix-1");
        slots.Should().ContainKey("appendix-1").WhoseValue.Should().Equal(pdfDoc);   // the map's PDF slot is the map group's final name
        slots.Should().NotContainKey("appendix-0");
    }
}
