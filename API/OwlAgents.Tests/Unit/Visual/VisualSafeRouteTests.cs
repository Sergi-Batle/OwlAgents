using OwlAgents.Core.Services.Visual;
using Xunit;

namespace OwlAgents.Tests.Unit.Visual;

public sealed class VisualSafeRouteTests
{
    [Theory]
    [InlineData("public_root")]
    [InlineData("login")]
    [InlineData("dashboard")]
    [InlineData("properties")]
    [InlineData("bookings")]
    [InlineData("tasklist")]
    [InlineData("userlist")]
    public void OnlyExactClosedVocabularyIsAccepted(string label) => Assert.Equal(label, VisualSafeRoute.Classify(label));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Dashboard")]
    [InlineData(" dashboard")]
    [InlineData("dashboard\n")]
    [InlineData("/dashboard")]
    [InlineData("dashboard?token=secret")]
    [InlineData("dashboard#secret")]
    [InlineData("%64ashboard")]
    [InlineData("%2564ashboard")]
    [InlineData("https://app/dashboard")]
    [InlineData("https://app:443/dashboard")]
    [InlineData("https://user:password@app/dashboard")]
    [InlineData("//app/dashboard")]
    [InlineData("ws://localhost:9222/devtools/browser/private")]
    [InlineData("bookings/42")]
    [InlineData("BookingDetail")]
    [InlineData("Chat")]
    [InlineData("dashbоard")]
    public void UrlsCredentialsAliasesAndUnknownLabelsAreRedacted(string? input) =>
        Assert.Null(VisualSafeRoute.Classify(input));
}
