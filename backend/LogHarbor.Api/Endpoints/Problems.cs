using LogHarbor.Core.Events;

namespace LogHarbor.Api.Endpoints;

/// <summary>
/// Shared endpoint responses and request-shaping helpers. Each of these had a private copy in
/// most of the nine endpoint files, in two slightly different shapes — the kind of drift where
/// one handler starts answering 400 with a different body than its neighbour.
/// </summary>
internal static class Problems
{
    public static IResult BadRequest(string title, string detail) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: title, detail: detail);

    public static IResult BadRequest(string detail) => BadRequest("Invalid request", detail);

    public static IResult NotFound(string title) =>
        Results.Problem(statusCode: StatusCodes.Status404NotFound, title: title);
}

internal static class Titles
{
    // above DisplayName's 100: tools/service-probe builds titles out of a host and a service name
    private const int MaxLength = 200;

    /// <summary>
    /// The name a person gives a signal, an alert rule or an API key, as it will be stored.
    /// Invisible characters are removed, not refused: they usually arrive with a paste, and nobody
    /// can find in the form what they cannot see. A title that is too long is refused, because
    /// cutting it would store a name nobody typed. Returns what is wrong, or null.
    /// </summary>
    public static string? Validate(string? input, out string title)
    {
        title = DisplayName.Clean(input ?? "", int.MaxValue).Trim();
        if (title.Length == 0)
        {
            return "Title is required.";
        }
        return title.Length > MaxLength
            ? $"Title must be at most {MaxLength} characters."
            : null;
    }
}

internal static class Timestamps
{
    /// <summary>
    /// Reformats a user-supplied bound to the stored fixed-width UTC format, so string
    /// comparison stays chronological. Null/blank passes through as null (an open bound).
    /// Returns false when the input is not a timestamp at all.
    /// </summary>
    public static bool TryNormalize(string? input, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return true;
        }
        if (!TimestampParsing.TryParseUtc(input, out var parsed))
        {
            return false;
        }
        normalized = ClefParser.FormatTimestamp(parsed);
        return true;
    }
}
