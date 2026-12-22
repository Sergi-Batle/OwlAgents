using System.Text.Json;
using Xunit;
using OwlAgents.Api.Endpoints;

namespace OwlAgents.Tests.Unit;

public sealed class GrokQuotaTests
{
    [Fact]
    public void WeeklyBillingParsesUsageProductsAndReset()
    {
        using var json = JsonDocument.Parse("""
        {"config":{"currentPeriod":{"type":"WEEKLY","start":"2026-10-19T00:00:00Z","end":"2026-10-26T00:00:00Z"},
        "creditUsagePercent":32.5,"productUsage":[{"product":"Build","usagePercent":15.25}]}}
        """);
        var quota = GrokQuotaService.Parse(json.RootElement);
        Assert.NotNull(quota);
        Assert.Equal("ok", quota.Status);
        Assert.Equal("weekly", quota.Window);
        Assert.Equal(32.5m, quota.UsedPercent);
        Assert.Equal(67.5m, quota.RemainingPercent);
        Assert.Equal(new DateTimeOffset(2026, 10, 26, 0, 0, 0, TimeSpan.Zero), quota.ResetsAt);
        Assert.Equal("Build", Assert.Single(quota.ProductUsage).Product);
    }

    [Fact]
    public void WeeklyPeriodWithoutUsageIsPartialNotZero()
    {
        using var json = JsonDocument.Parse("""
        {"config":{"currentPeriod":{"type":"WEEKLY","start":"2026-10-19T00:00:00Z","end":"2026-10-26T00:00:00Z"}}}
        """);
        var quota = GrokQuotaService.Parse(json.RootElement);
        Assert.NotNull(quota);
        Assert.Equal("partial", quota.Status);
        Assert.Null(quota.UsedPercent);
        Assert.Null(quota.RemainingPercent);
    }

    [Fact]
    public void UnifiedBillingIsLabelledMonthly()
    {
        using var json = JsonDocument.Parse("""
        {"config":{"billingPeriodStart":"2026-10-01T00:00:00Z","billingPeriodEnd":"2026-11-01T00:00:00Z",
        "monthlyLimit":{"val":200},"used":{"val":50}}}
        """);
        var quota = GrokQuotaService.Parse(json.RootElement);
        Assert.NotNull(quota);
        Assert.Equal("monthly", quota.Window);
        Assert.Equal(25m, quota.UsedPercent);
        Assert.Equal(75m, quota.RemainingPercent);
    }

    [Fact]
    public void UnknownShapeCannotInventQuota()
    {
        using var json = JsonDocument.Parse("""{"config":{"creditUsagePercent":90}}""");
        Assert.Null(GrokQuotaService.Parse(json.RootElement));
    }
}
