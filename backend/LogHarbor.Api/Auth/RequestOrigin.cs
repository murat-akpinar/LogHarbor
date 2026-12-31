namespace LogHarbor.Api.Auth;

/// <summary>Whether a request was sent by a page of some other application.</summary>
/// <remarks>
/// The session cookie is SameSite=Strict, but a site has no port: another application on this host
/// is the same site, and its pages send the cookie. For fetch, CORS still keeps the answer from
/// them. Nothing does for a WebSocket, so the server has to look.
/// </remarks>
public static class RequestOrigin
{
    public static bool IsForeign(HttpRequest request)
    {
        // the browser's own verdict, which a proxy that rewrites Host does not upset. Browsers
        // leave it out on plain HTTP, hence the comparison below
        var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
        if (fetchSite.Length > 0)
        {
            return fetchSite is not ("same-origin" or "none");
        }

        var origin = request.Headers.Origin.ToString();
        if (origin.Length == 0)
        {
            return false; // not a browser, so nobody's cookie is being borrowed
        }
        // the scheme is left out: behind a proxy that ends TLS the page is https and this request is not
        return !Uri.TryCreate(origin, UriKind.Absolute, out var page)
            || !string.Equals(page.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }
}
