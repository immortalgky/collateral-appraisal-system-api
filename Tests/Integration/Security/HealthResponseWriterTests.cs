using System.Text.Json;
using Api.Health;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Integration.Security;

/// <summary>Pure writer test: needs no database or broker.</summary>
public class HealthResponseWriterTests
{
    private static HealthReport Report() => new(
        new Dictionary<string, HealthReportEntry>
        {
            ["sqlserver"] = new(HealthStatus.Healthy, "Bound to db-host:1433", TimeSpan.FromMilliseconds(12), null, null),
            ["sftp-inbound"] = new(HealthStatus.Healthy, "SFTP inbound disabled (FileSource != Sftp).", TimeSpan.Zero, null,
                new Dictionary<string, object> { ["state"] = "disabled" }),
            ["ldap"] = new(HealthStatus.Degraded, "ldap-host:389 slow", TimeSpan.FromMilliseconds(5), null, null),
            ["smtp"] = new(HealthStatus.Unhealthy, "smtp-host:25", TimeSpan.FromMilliseconds(7),
                new InvalidOperationException("boom smtp-host"), null),
        },
        TimeSpan.FromMilliseconds(30));

    private static async Task<(string Raw, JsonElement Root, string ContentType)> Run(bool detailed)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        await (detailed
            ? HealthResponseWriter.WriteDetailedAsync(context, Report())
            : HealthResponseWriter.WriteAsync(context, Report()));
        var raw = System.Text.Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        return (raw, JsonDocument.Parse(raw).RootElement.Clone(), context.Response.ContentType!);
    }

    [Fact]
    public async Task Anonymous_MapsStatuses_AndLeaksNothing()
    {
        var (raw, root, contentType) = await Run(detailed: false);

        contentType.Should().Be("application/health+json");
        root.GetProperty("status").GetString().Should().Be("fail");
        var checks = root.GetProperty("checks");
        checks.GetProperty("sqlserver")[0].GetProperty("status").GetString().Should().Be("pass");
        checks.GetProperty("sqlserver")[0].GetProperty("componentType").GetString().Should().Be("datastore");
        checks.GetProperty("ldap")[0].GetProperty("status").GetString().Should().Be("warn");
        checks.GetProperty("smtp")[0].GetProperty("status").GetString().Should().Be("fail");
        raw.Should().NotContain("output").And.NotContain("host").And.NotContain("boom")
            .And.NotContain("totalDurationMs").And.NotContain("version").And.NotContain("releaseId")
            .And.NotContain("node");
    }

    [Fact]
    public async Task DisabledCheck_IsFlagged_InTheAnonymousOutput_AndStaysPass()
    {
        var (_, root, _) = await Run(detailed: false);

        var sftp = root.GetProperty("checks").GetProperty("sftp-inbound")[0];
        sftp.GetProperty("disabled").GetBoolean().Should().BeTrue();
        sftp.GetProperty("status").GetString().Should().Be("pass");
        root.GetProperty("checks").GetProperty("sqlserver")[0].TryGetProperty("disabled", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Detailed_AddsOutputAndTotalDuration()
    {
        var (_, root, _) = await Run(detailed: true);

        root.GetProperty("totalDurationMs").GetDouble().Should().Be(30);
        root.GetProperty("version").GetString().Should().NotBeNullOrEmpty();
        root.GetProperty("releaseId").GetString().Should().NotBeNullOrEmpty();
        root.GetProperty("node").GetString().Should().Be(Environment.MachineName);
        root.GetProperty("checks").GetProperty("smtp")[0].GetProperty("output").GetString()
            .Should().Be("smtp-host:25 | boom smtp-host");
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.5.5.5", true)]
    [InlineData("::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("10.1.2.3", false)]
    [InlineData("::ffff:10.1.2.3", false)]
    [InlineData("2001:db8::1", false)]
    public void IsLoopback_RecognisesEveryLoopbackForm(string address, bool expected) =>
        HealthAccess.IsLoopback(System.Net.IPAddress.Parse(address)).Should().Be(expected);

    [Fact]
    public void IsLoopback_IsFalseWithoutAnAddress() => HealthAccess.IsLoopback(null).Should().BeFalse();
}
