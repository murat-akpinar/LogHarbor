using LogHarbor.Core.Analysis;

namespace LogHarbor.Tests.Analysis;

/// <summary>The same rows and the same text as the frontend's lib/filter.test.ts and
/// lib/operations.test.ts: a finding opens what the row of that name opens.</summary>
public class FindingFiltersTests
{
    [Fact]
    public void AnExceptionTypeIsNotTheTypesItsNameBegins() =>
        Assert.Equal(
            "(@Exception = 'Foo' or @Exception like 'Foo:%' or @Exception like 'Foo\n%' or @Exception like 'Foo\r\n%')",
            FindingFilters.ExceptionType("Foo"));

    [Theory]
    [InlineData("/articles", "GET", false, "Path = '/articles' and Method = 'GET'")]
    [InlineData("/articles", null, false, "Path = '/articles' and Method = null and StatusCode >= 400")]
    [InlineData("/api/orders/{id}", "GET", true,
        "Path like '/api/orders/%' and not Path like '%/%/%/%/%' and Method = 'GET'")]
    public void ARouteIsNotTheDeeperPathsNorTheOtherVerbs(string route, string? method, bool folded, string expected) =>
        Assert.Equal(expected, FindingFilters.Operation("t", route, method, folded, "Path", "Method"));
}
