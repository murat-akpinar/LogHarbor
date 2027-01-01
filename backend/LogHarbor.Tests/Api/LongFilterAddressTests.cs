using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace LogHarbor.Tests.Api;

/// <summary>A filter travels in the address, and the server's own limit on that is not in the
/// in-memory test server: these run on real Kestrel, over both protocols a browser uses.</summary>
public sealed class LongFilterAddressTests
{
    private static async Task<(HttpStatusCode Status, string Body)> SearchAsync(HttpProtocols protocol, string filter)
    {
        using var factory = new LogHarborApiFactory();
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = protocol));
        factory.StartServer();
        using var client = factory.CreateClient();
        client.DefaultRequestVersion = protocol == HttpProtocols.Http2 ? HttpVersion.Version20 : HttpVersion.Version11;
        client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;

        using var response = await client.GetAsync($"/api/events?filter={Uri.EscapeDataString(filter)}");
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(HttpProtocols.Http1, 'a')]
    [InlineData(HttpProtocols.Http2, 'a')]
    // nine bytes in an address, the most one character can take
    [InlineData(HttpProtocols.Http1, '€')]
    [InlineData(HttpProtocols.Http2, '€')]
    public async Task TheLongestFilterAllowed_IsAnswered(HttpProtocols protocol, char letter)
    {
        var (status, _) = await SearchAsync(protocol, $"'{new string(letter, 9_998)}'");

        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Theory]
    [InlineData(HttpProtocols.Http1)]
    [InlineData(HttpProtocols.Http2)]
    public async Task ALongerFilter_IsRefusedWithTheReason(HttpProtocols protocol)
    {
        var (status, body) = await SearchAsync(protocol, $"'{new string('a', 9_999)}'");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("filter is too long (limit 10000 characters)", body);
    }

    // these have no limit of their own, and some cost the square of their length
    [Theory]
    [InlineData("property=", "a", 9_000)]
    [InlineData("property=Service", "&levels", 1_500)]
    public async Task OnlyAFilterMayMakeTheAddressLong(string start, string repeated, int times)
    {
        using var factory = new LogHarborApiFactory();
        using var client = factory.CreateClient();
        var rest = string.Concat(Enumerable.Repeat(repeated, times));

        using var response = await client.GetAsync($"/api/stats/property-values?from=2026-07-01&to=2026-07-02&{start}{rest}");

        Assert.Equal(HttpStatusCode.RequestUriTooLong, response.StatusCode);
        Assert.Contains("Only the filter may be longer", await response.Content.ReadAsStringAsync());
    }
}
