using Slnmap.Core.Routing;
using Slnmap.Mcp;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// The shared template scanner (Slnmap.Core): the analyzer records [controller]/[action] token
/// segment indexes with it and the query side builds its skeletons with it, so a <c>/</c> inside a
/// parameter (a regex constraint) is one segment on both sides. The analyzer used to split the
/// composed route on every <c>/</c>, so a token after such a parameter got an index one too high
/// and token-transformer tolerance was applied to the wrong segment.
/// </summary>
public sealed class RouteTemplateTextTests
{
    [Theory]
    [InlineData("/api/orders", "api|orders")]
    [InlineData("//api//orders/", "api|orders")]
    [InlineData("", "")]
    [InlineData("/", "")]
    // A '/' inside a parameter never splits it.
    [InlineData("/api/{seller:regex(^acme/\\w+$)}/Files/Latest", "api|{seller:regex(^acme/\\w+$)}|Files|Latest")]
    // '?' and '#' end the path only outside a parameter.
    [InlineData("/api/orders/{id?}?page=2", "api|orders|{id?}")]
    [InlineData("/api/orders/{code:regex(^#\\d+$)}#top", "api|orders|{code:regex(^#\\d+$)}")]
    // '{{' '}}' are escaped braces, inside a parameter too.
    [InlineData("/api/products/{code:regex(^\\d{{3}}/x$)}/details", "api|products|{code:regex(^\\d{{3}}/x$)}|details")]
    // A '{' with no '}' after it is text.
    [InlineData("/api/{orders/latest", "api|{orders|latest")]
    public void PathSegments_SplitsOnlyOutsideParameters(string route, string expected) =>
        Assert.Equal(expected, string.Join('|', RouteTemplateText.PathSegments(route)));

    [Fact]
    public void PathSegments_WritesEachParameterAsTheCallbackSays()
    {
        var seen = new List<string>();
        string[] segments = RouteTemplateText.PathSegments("/api/files/{name}.{ext?}/{*path}", p =>
        {
            seen.Add(p);
            return "#";
        });

        Assert.Equal(["api", "files", "#.#", "#"], segments);
        Assert.Equal(["name", "ext?", "*path"], seen);
    }

    [Theory]
    [InlineData("/api/{seller:regex(^acme/\\w+$)}/\u0001Files/\u0001Latest", 2, 3, "files", "latest")]
    [InlineData("/api/{a}/{b:regex(^x/y/z$)}/\u0001Orders/\u0001List", 3, 4, "orders", "list")]
    [InlineData("/\u0001Reports/\u0001Monthly", 0, 1, "reports", "monthly")]
    public void PathSegments_IndexesAgreeWithTheSkeleton(string marked, int controllerIndex, int actionIndex, string controller, string action)
    {
        // The analyzer marks token values with \u0001 and looks for the segments holding them;
        // those indexes must point at the same segments in the query-side skeleton.
        string[] segments = RouteTemplateText.PathSegments(marked);
        int[] tokenIndexes = [.. Enumerable.Range(0, segments.Length).Where(i => segments[i].Contains('\u0001', StringComparison.Ordinal))];
        Assert.Equal([controllerIndex, actionIndex], tokenIndexes);

        string[] skeleton = RouteTemplate.Normalize(marked.Replace("\u0001", string.Empty, StringComparison.Ordinal)).Split('/');
        Assert.Equal(segments.Length, skeleton.Length);
        Assert.Equal(controller, skeleton[controllerIndex]);
        Assert.Equal(action, skeleton[actionIndex]);
    }
}
