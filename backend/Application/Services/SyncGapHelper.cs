using Dashboard.Application.DTOs;
using System.Text.Json;

namespace Dashboard.Application.Services;

/// <summary>
/// Parses, serializes, deduplicates, and merges unrecovered sync date gaps
/// stored in <c>Platform.UnrecoveredSyncGapsJson</c>.
/// </summary>
public static class SyncGapHelper
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static List<UnrecoveredDateGapDto> ParseGaps(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new List<UnrecoveredDateGapDto>();

        try
        {
            var parsed = JsonSerializer.Deserialize<List<UnrecoveredDateGapDto>>(json, JsonOptions);
            return parsed is { Count: > 0 }
                ? NormalizeIntervals(parsed)
                : new List<UnrecoveredDateGapDto>();
        }
        catch (JsonException)
        {
            return new List<UnrecoveredDateGapDto>();
        }
    }

    public static string? SerializeGaps(IReadOnlyCollection<UnrecoveredDateGapDto>? gaps)
    {
        if (gaps is null || gaps.Count == 0)
            return null;

        var normalized = NormalizeIntervals(gaps);
        return normalized.Count == 0 ? null : JsonSerializer.Serialize(normalized, JsonOptions);
    }

    /// <summary>
    /// Adds newly detected unrecovered date ranges, ignoring exact duplicates and sorting by <see cref="UnrecoveredDateGapDto.StartDate"/>.
    /// </summary>
    public static List<UnrecoveredDateGapDto> AddAndMergeGaps(
        string? existingJson,
        IEnumerable<(DateOnly StartDate, DateOnly EndDate)> newGapRanges,
        DateTimeOffset detectedAt)
    {
        var existing = ParseGaps(existingJson);
        var combined = new List<UnrecoveredDateGapDto>(existing);

        foreach (var (start, end) in newGapRanges)
        {
            if (start > end)
                continue;

            if (combined.Any(g => g.StartDate == start && g.EndDate == end))
                continue;

            combined.Add(new UnrecoveredDateGapDto
            {
                StartDate = start,
                EndDate = end,
                MissingDays = end.DayNumber - start.DayNumber + 1,
                DetectedAt = detectedAt
            });
        }

        return NormalizeIntervals(combined);
    }

    private static List<UnrecoveredDateGapDto> NormalizeIntervals(IEnumerable<UnrecoveredDateGapDto> gaps)
    {
        return gaps
            .Where(g => g is not null && g.StartDate <= g.EndDate)
            .GroupBy(g => (g.StartDate, g.EndDate))
            .Select(grp =>
            {
                var first = grp.OrderBy(x => x.DetectedAt).First();
                return new UnrecoveredDateGapDto
                {
                    StartDate = first.StartDate,
                    EndDate = first.EndDate,
                    MissingDays = first.EndDate.DayNumber - first.StartDate.DayNumber + 1,
                    DetectedAt = first.DetectedAt
                };
            })
            .OrderBy(g => g.StartDate)
            .ThenBy(g => g.EndDate)
            .ToList();
    }
}
