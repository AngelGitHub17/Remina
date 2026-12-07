using Microsoft.EntityFrameworkCore;
using Remina.Server.Data;
using Remina.Server.Services;
using Remina.Shared;

namespace Remina.Server.Endpoints;

/// <summary>
/// Planning des saisies de temps : par jour, jours ayant des entrées, plus longue durée
/// d'affilée par projet. Version console (tous les postes ou un seul) et version agent
/// (le poste ne voit que ses propres saisies).
/// </summary>
public static class PlanningEndpoints
{
    /// <summary>Période maximale d'une requête (évite de tout charger par erreur).</summary>
    private const int MaxDays = 400;

    public static void MapPlanningEndpoints(this IEndpointRouteBuilder app)
    {
        // Console : ?from=yyyy-MM-dd&to=yyyy-MM-dd&tz=Europe/Paris&machineId=…&gap=5
        app.MapGet("/api/admin/planning", async (string? from, string? to, string? tz, Guid? machineId,
            int? gap, ReminaDbContext db) =>
        {
            var (f, t) = Range(from, to);
            var zone = PlanningBuilder.ResolveTimeZone(tz);
            var names = await db.Machines.ToDictionaryAsync(m => m.Id, m => m.Name);

            var entries = await LoadAsync(db, f, t, machineId);
            var report = PlanningBuilder.Build(entries.Select(e => ToPlanning(e, names)), f, t, zone, gap ?? 5);

            // Jours où l'activité automatique a été enregistrée (complète le calendrier).
            var acts = await db.Activity
                .Where(a => a.Day >= f && a.Day <= t && (machineId == null || a.MachineId == machineId))
                .GroupBy(a => a.Day)
                .Select(g => new { Day = g.Key, Seconds = g.Sum(x => x.Seconds) })
                .ToListAsync();

            return Results.Ok(new
            {
                report,
                activityDays = acts.OrderBy(a => a.Day)
                    .Select(a => new { day = a.Day.ToString("yyyy-MM-dd"), a.Seconds }),
            });
        });

        // Agent : le poste consulte son propre planning (jeton d'agent).
        app.MapGet("/api/agent/planning", async (Guid machineId, string? from, string? to, string? tz,
            HttpContext http, ReminaDbContext db) =>
        {
            var token = http.Request.Headers["X-Agent-Token"].ToString();
            var machine = await db.Machines.FirstOrDefaultAsync(m => m.Id == machineId);
            if (machine is null || string.IsNullOrEmpty(token) || !TokenService.Verify(token, machine.AgentTokenHash))
                return Results.Unauthorized();

            var (f, t) = Range(from, to);
            var names = new Dictionary<Guid, string> { [machine.Id] = machine.Name };
            var entries = await LoadAsync(db, f, t, machine.Id);
            return Results.Ok(PlanningBuilder.Build(entries.Select(e => ToPlanning(e, names)), f, t,
                PlanningBuilder.ResolveTimeZone(tz)));
        });
    }

    private static (DateOnly, DateOnly) Range(string? from, string? to)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var f = DateOnly.TryParse(from, out var a) ? a : today.AddDays(-6);
        var t = DateOnly.TryParse(to, out var b) ? b : today;
        if (t < f) (f, t) = (t, f);
        if (t.DayNumber - f.DayNumber > MaxDays) f = t.AddDays(-MaxDays);
        return (f, t);
    }

    /// <summary>
    /// SQLite ne compare pas les DateTimeOffset : on matérialise puis on filtre en mémoire,
    /// avec une marge d'un jour de chaque côté pour les fuseaux et les sessions de nuit.
    /// </summary>
    private static async Task<List<ManualTimeEntry>> LoadAsync(ReminaDbContext db, DateOnly f, DateOnly t, Guid? machineId)
    {
        var q = db.TimeEntries.AsNoTracking();
        if (machineId is not null) q = q.Where(e => e.MachineId == machineId);
        var lo = new DateTimeOffset(f.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var hi = new DateTimeOffset(t.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        return (await q.ToListAsync()).Where(e => e.End >= lo && e.Start <= hi).ToList();
    }

    private static PlanningEntry ToPlanning(ManualTimeEntry e, IReadOnlyDictionary<Guid, string> names) => new()
    {
        Id = e.Id, Project = e.Project, Start = e.Start, End = e.End, Note = e.Note, Source = e.Source,
        Machine = e.MachineId is { } id ? names.GetValueOrDefault(id) : null,
    };
}
