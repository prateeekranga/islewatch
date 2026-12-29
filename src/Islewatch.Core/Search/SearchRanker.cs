using Islewatch.Core.Contracts;

namespace Islewatch.Core.Search;

public sealed record LaunchStat(string Target, int Uses, DateTimeOffset LastUsedUtc);

/// <summary>
/// Deterministic search ranker implementing PRD §6.4 (SRC-4):
/// Exact name > Start of name > Start of word > Loose/subsequence match,
/// boosted by launch frequency and recency (frecency).
/// </summary>
public static class SearchRanker
{
    public static double Score(
        string query,
        string title,
        SearchHitKind kind,
        LaunchStat? stat = null,
        DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(title))
        {
            return 0;
        }

        var q = query.Trim();
        var t = title.Trim();

        double matchScore = ComputeMatchTier(q, t);
        if (matchScore <= 0)
        {
            return 0;
        }

        // Kind tie-breaker: calculations and applications slightly favored on exact/prefix hits
        double kindBonus = kind switch
        {
            SearchHitKind.Calculation => 500,
            SearchHitKind.TimerCommand => 450,
            SearchHitKind.Application => 45,
            SearchHitKind.OpenWindow => 35,
            SearchHitKind.WindowsSetting => 25,
            SearchHitKind.Note => 20,
            SearchHitKind.File => 15,
            _ => 0
        };

        // Shorter titles win prefix ties ("Excel" beats "Excel Viewer" for "exc")
        double brevityBonus = Math.Max(0, 30.0 - (t.Length * 0.6));

        double frecencyBonus = ComputeFrecencyBonus(stat, nowUtc ?? DateTimeOffset.UtcNow);

        return matchScore + kindBonus + brevityBonus + frecencyBonus;
    }

    public static IReadOnlyList<SearchHit> Rank(
        string query,
        IEnumerable<SearchHit> hits,
        IReadOnlyDictionary<string, LaunchStat>? stats = null,
        DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var scored = new List<(SearchHit Hit, double Score)>();

        foreach (var hit in hits)
        {
            if (hit.Kind is SearchHitKind.Calculation or SearchHitKind.TimerCommand)
            {
                scored.Add((hit, 10_000 + hit.BaseScore));
                continue;
            }

            LaunchStat? stat = null;
            stats?.TryGetValue(hit.Target, out stat);

            var titleScore = Score(query, hit.Title, hit.Kind, stat, now);
            var subScore = string.IsNullOrWhiteSpace(hit.Subtitle)
                ? 0
                : Score(query, hit.Subtitle, hit.Kind, stat, now) * 0.45;
            var best = Math.Max(titleScore, subScore);
            if (best > 0)
            {
                scored.Add((hit, best + hit.BaseScore));
            }
        }

        scored.Sort(static (a, b) =>
        {
            var cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : string.Compare(a.Hit.Title, b.Hit.Title, StringComparison.OrdinalIgnoreCase);
        });

        return scored.Select(static x => x.Hit).ToList();
    }

    private static double ComputeMatchTier(string query, string candidate)
    {
        // Tier 1: exact match
        if (string.Equals(candidate, query, StringComparison.OrdinalIgnoreCase))
        {
            return 1000;
        }

        // Tier 2: start of name (prefix)
        if (candidate.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 750 + (50.0 * query.Length / Math.Max(1, candidate.Length));
        }

        // Tier 3: start of a word
        var wordStartIdx = FindWordStartMatch(candidate, query);
        if (wordStartIdx >= 0)
        {
            return 520 - Math.Min(100, wordStartIdx * 2);
        }

        // Tier 3b: substring match anywhere
        var subIdx = candidate.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (subIdx >= 0)
        {
            return 360 - Math.Min(80, subIdx);
        }

        // Tier 4: loose ordered subsequence match (fuzzy)
        var fuzzy = SubsequenceScore(candidate, query);
        return fuzzy > 0 ? 150 + fuzzy : 0;
    }

    private static int FindWordStartMatch(string candidate, string query)
    {
        for (int i = 0; i < candidate.Length; i++)
        {
            bool isWordStart = i == 0 ||
                !char.IsLetterOrDigit(candidate[i - 1]) ||
                (char.IsUpper(candidate[i]) && char.IsLower(candidate[i - 1]));

            if (isWordStart && candidate.AsSpan(i).StartsWith(query.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    private static double SubsequenceScore(string candidate, string query)
    {
        int qi = 0;
        int consecutive = 0;
        int maxConsecutive = 0;
        int firstMatch = -1;

        for (int ci = 0; ci < candidate.Length && qi < query.Length; ci++)
        {
            if (char.ToLowerInvariant(candidate[ci]) == char.ToLowerInvariant(query[qi]))
            {
                if (firstMatch < 0) firstMatch = ci;
                qi++;
                consecutive++;
                if (consecutive > maxConsecutive) maxConsecutive = consecutive;
            }
            else
            {
                consecutive = 0;
            }
        }

        if (qi != query.Length)
        {
            return 0;
        }

        double density = (double)query.Length / Math.Max(1, candidate.Length - firstMatch);
        return (maxConsecutive * 12.0) + (density * 60.0);
    }

    private static double ComputeFrecencyBonus(LaunchStat? stat, DateTimeOffset nowUtc)
    {
        if (stat is null || stat.Uses <= 0)
        {
            return 0;
        }

        var ageHours = Math.Max(0, (nowUtc - stat.LastUsedUtc).TotalHours);
        double recencyMultiplier = ageHours switch
        {
            < 2 => 1.5,
            < 24 => 1.25,
            < 168 => 1.0,
            < 720 => 0.7,
            _ => 0.4
        };

        return Math.Min(220.0, Math.Log2(stat.Uses + 1) * 35.0 * recencyMultiplier);
    }
}
