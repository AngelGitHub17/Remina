namespace Remina.Shared;

/// <summary>Une entrée de temps telle qu'affichée dans le planning.</summary>
public record PlanningEntry
{
    public Guid Id { get; init; }
    public string Project { get; init; } = "";
    public DateTimeOffset Start { get; init; }
    public DateTimeOffset End { get; init; }
    public string? Note { get; init; }
    public string Source { get; init; } = "";
    public string? Machine { get; init; }
    /// <summary>Saisie encore dans la file hors ligne du poste (pas encore reçue par le serveur).</summary>
    public bool Pending { get; init; }
    public int Minutes => (int)Math.Max(0, (End - Start).TotalMinutes);
}

/// <summary>Un jour du planning : entrées (découpées à minuit) et totaux.</summary>
public record PlanningDay
{
    public DateOnly Day { get; init; }
    /// <summary>Somme des durées (le multitâche compte chaque projet).</summary>
    public int TotalMinutes { get; init; }
    /// <summary>Temps réellement occupé (union des créneaux, sans double compte).</summary>
    public int BusyMinutes { get; init; }
    public IReadOnlyList<PlanningEntry> Entries { get; init; } = Array.Empty<PlanningEntry>();
}

/// <summary>Statistiques d'un projet sur la période.</summary>
public record PlanningProject
{
    public string Project { get; init; } = "";
    public int TotalMinutes { get; init; }
    public int Sessions { get; init; }
    /// <summary>Plus longue durée d'affilée (créneaux contigus ou chevauchants fusionnés).</summary>
    public int LongestMinutes { get; init; }
    public DateTimeOffset? LongestStart { get; init; }
    public DateTimeOffset? LongestEnd { get; init; }
}

public record PlanningReport
{
    public DateOnly From { get; init; }
    public DateOnly To { get; init; }
    public string TimeZone { get; init; } = "";
    public int TotalMinutes { get; init; }
    public IReadOnlyList<PlanningDay> Days { get; init; } = Array.Empty<PlanningDay>();
    public IReadOnlyList<PlanningProject> Projects { get; init; } = Array.Empty<PlanningProject>();
}

/// <summary>
/// Construit le planning d'une période à partir d'entrées de temps : découpage par jour
/// (dans le fuseau demandé), totaux, et plus longue durée « à la suite » par projet.
/// Deux créneaux d'un même projet séparés de moins de <c>gapMinutes</c> comptent comme
/// une seule session (petite pause, changement de poste…).
/// </summary>
public static class PlanningBuilder
{
    public static TimeZoneInfo ResolveTimeZone(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch { }
        }
        return TimeZoneInfo.Local;
    }

    public static PlanningReport Build(IEnumerable<PlanningEntry> source, DateOnly from, DateOnly to,
        TimeZoneInfo tz, int gapMinutes = 5)
    {
        if (to < from) (from, to) = (to, from);
        var gap = TimeSpan.FromMinutes(Math.Clamp(gapMinutes, 0, 240));

        // Convertit dans le fuseau d'affichage.
        var entries = source
            .Where(e => e.End > e.Start)
            .Select(e => e with
            {
                Start = TimeZoneInfo.ConvertTime(e.Start, tz),
                End = TimeZoneInfo.ConvertTime(e.End, tz),
            })
            .Where(e => DateOnly.FromDateTime(e.End.DateTime) >= from && DateOnly.FromDateTime(e.Start.DateTime) <= to)
            .OrderBy(e => e.Start)
            .ToList();

        // Découpage à minuit : une session de nuit apparaît sur les deux jours.
        var byDay = new SortedDictionary<DateOnly, List<PlanningEntry>>();
        foreach (var e in entries)
        {
            var cur = e.Start;
            while (cur < e.End)
            {
                var day = DateOnly.FromDateTime(cur.DateTime);
                var midnight = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue),
                    tz.GetUtcOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue)));
                var end = e.End < midnight ? e.End : midnight;
                if (day >= from && day <= to && end > cur)
                {
                    if (!byDay.TryGetValue(day, out var list)) byDay[day] = list = new();
                    list.Add(e with { Start = cur, End = end });
                }
                cur = midnight;
            }
        }

        var days = byDay.Select(kv => new PlanningDay
        {
            Day = kv.Key,
            Entries = kv.Value,
            TotalMinutes = kv.Value.Sum(x => x.Minutes),
            BusyMinutes = (int)Merge(kv.Value.Select(x => (x.Start, x.End)), TimeSpan.Zero)
                .Sum(r => (r.End - r.Start).TotalMinutes),
        }).ToList();

        // Statistiques par projet, sur les entrées entières (une session de nuit reste une seule session).
        var projects = entries
            .GroupBy(e => e.Project.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var sessions = Merge(g.Select(x => (x.Start, x.End)), gap);
                var longest = sessions.OrderByDescending(s => s.End - s.Start).First();
                return new PlanningProject
                {
                    Project = g.First().Project.Trim(),
                    TotalMinutes = g.Sum(x => x.Minutes),
                    Sessions = sessions.Count,
                    LongestMinutes = (int)(longest.End - longest.Start).TotalMinutes,
                    LongestStart = longest.Start,
                    LongestEnd = longest.End,
                };
            })
            .OrderByDescending(p => p.LongestMinutes).ThenByDescending(p => p.TotalMinutes)
            .ToList();

        return new PlanningReport
        {
            From = from, To = to, TimeZone = tz.Id,
            TotalMinutes = days.Sum(d => d.TotalMinutes),
            Days = days, Projects = projects,
        };
    }

    /// <summary>Fusionne des intervalles qui se chevauchent ou sont séparés de moins de <paramref name="gap"/>.</summary>
    public static List<(DateTimeOffset Start, DateTimeOffset End)> Merge(
        IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> ranges, TimeSpan gap)
    {
        var result = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        foreach (var r in ranges.OrderBy(r => r.Start))
        {
            if (result.Count > 0 && r.Start <= result[^1].End + gap)
            {
                var last = result[^1];
                result[^1] = (last.Start, r.End > last.End ? r.End : last.End);
            }
            else result.Add(r);
        }
        return result;
    }
}
