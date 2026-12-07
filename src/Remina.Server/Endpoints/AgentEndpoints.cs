using Microsoft.EntityFrameworkCore;
using Remina.Server.Data;
using Remina.Server.Services;
using Remina.Shared;

namespace Remina.Server.Endpoints;

public static class AgentEndpoints
{
    public static void MapAgentEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/agent");

        // Inscription d'un poste : l'agent présente un code d'inscription valide.
        g.MapPost("/enroll", async (EnrollRequest req, HttpContext http, ReminaDbContext db, Remina.Server.Services.AuditService audit) =>
        {
            if (string.IsNullOrWhiteSpace(req.EnrollmentCode) ||
                string.IsNullOrWhiteSpace(req.HardwareId))
                return Results.BadRequest(new { error = "Code ou identifiant matériel manquant." });

            var now = DateTimeOffset.UtcNow;
            var code = await db.EnrollmentCodes
                .FirstOrDefaultAsync(c => c.Code == req.EnrollmentCode);

            if (code is null || !code.IsUsable(now))
            {
                await audit.LogAsync(http, "agent.enroll", success: false, username: "agent",
                    details: $"code refusé · {req.Inventory.Hostname}", statusCode: 403);
                return Results.Json(new { error = "Code d'inscription invalide ou expiré." },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            // Réinscription du même matériel : on réémet un jeton au lieu de dupliquer.
            var machine = await db.Machines
                .FirstOrDefaultAsync(m => m.HardwareId == req.HardwareId);

            var token = TokenService.NewAgentToken();

            if (machine is null)
            {
                machine = new Machine
                {
                    HardwareId = req.HardwareId,
                    Name = string.IsNullOrWhiteSpace(req.Inventory.Hostname)
                        ? "poste-" + req.HardwareId[..Math.Min(6, req.HardwareId.Length)]
                        : req.Inventory.Hostname,
                };
                db.Machines.Add(machine);
            }

            ApplyInventory(machine, req.Inventory);
            machine.AgentTokenHash = TokenService.Hash(token);
            machine.LastSeenAt = now;

            // Si le code désigne un bureau, le poste le rejoint (sauf s'il en a déjà un).
            if (code.BureauId is not null && machine.BureauId is null)
                machine.BureauId = code.BureauId;

            code.RemainingUses--;

            await db.SaveChangesAsync();

            await audit.LogAsync(http, "agent.enroll", username: "agent", targetType: "machines",
                targetId: machine.Id.ToString(), details: $"{machine.Name} · code « {code.Label ?? "sans libellé"} »");

            var bureauName = machine.BureauId is null
                ? null
                : await db.Bureaus.Where(bu => bu.Id == machine.BureauId)
                    .Select(bu => bu.Name).FirstOrDefaultAsync();

            return Results.Ok(new EnrollResponse
            {
                MachineId = machine.Id,
                AgentToken = token,
                MachineName = machine.Name,
                BureauName = bureauName,
            });
        });

        // Battement de cœur : authentifié par le jeton d'agent (en-tête X-Agent-Token).
        g.MapPost("/heartbeat", async (HeartbeatRequest req, HttpContext http, ReminaDbContext db) =>
        {
            var token = http.Request.Headers["X-Agent-Token"].ToString();
            if (string.IsNullOrEmpty(token))
                return Results.Unauthorized();

            var machine = await db.Machines
                .Include(m => m.Commands)
                .FirstOrDefaultAsync(m => m.Id == req.MachineId);

            if (machine is null || !TokenService.Verify(token, machine.AgentTokenHash))
                return Results.Unauthorized();

            var now = DateTimeOffset.UtcNow;
            machine.LastSeenAt = now;
            machine.CurrentUser = req.CurrentUser;
            machine.RemoteSessionActive = req.RemoteSessionActive;
            machine.UserIdle = req.UserIdle;
            if (!string.IsNullOrWhiteSpace(req.AgentVersion))
                machine.AgentVersion = req.AgentVersion;

            // Récupère les commandes non encore livrées et les marque livrées.
            var pending = machine.Commands
                .Where(c => c.DeliveredAt is null)
                .OrderBy(c => c.CreatedAt)
                .ToList();

            foreach (var c in pending) c.DeliveredAt = now;

            await db.SaveChangesAsync();

            return Results.Ok(new HeartbeatResponse
            {
                NextHeartbeatSeconds = 30,
                Commands = pending.Select(c => new AgentCommand
                {
                    CommandId = c.Id,
                    Type = c.Type,
                    Payload = c.Payload,
                }).ToList(),
            });
        });

        // Rapport d'activité : cumule les secondes par (jour, appli, titre). Jeton d'agent requis.
        g.MapPost("/activity", async (ActivityReport report, HttpContext http, ReminaDbContext db) =>
        {
            var token = http.Request.Headers["X-Agent-Token"].ToString();
            if (string.IsNullOrEmpty(token)) return Results.Unauthorized();

            var machine = await db.Machines.FirstOrDefaultAsync(m => m.Id == report.MachineId);
            if (machine is null || !TokenService.Verify(token, machine.AgentTokenHash))
                return Results.Unauthorized();

            // Rapport rejoué depuis la file hors ligne de l'agent et déjà compté : on acquitte.
            if (report.ReportId != Guid.Empty)
            {
                if (await db.AgentReceipts.AnyAsync(r => r.Id == report.ReportId)) return Results.Ok();
                db.AgentReceipts.Add(new AgentReceipt
                { Id = report.ReportId, AtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
            }

            foreach (var entry in report.Entries)
            {
                if (string.IsNullOrWhiteSpace(entry.App) || entry.Seconds <= 0) continue;
                var title = entry.Title ?? "";
                var agg = await db.Activity.FirstOrDefaultAsync(a =>
                    a.MachineId == report.MachineId && a.Day == entry.Day &&
                    a.App == entry.App && a.Title == title);
                if (agg is null)
                    db.Activity.Add(new ActivityAggregate
                    {
                        MachineId = report.MachineId, Day = entry.Day,
                        App = entry.App, Title = title, Seconds = entry.Seconds,
                    });
                else
                    agg.Seconds += entry.Seconds;
            }
            await db.SaveChangesAsync();
            return Results.Ok();
        });

        // Inventaire logiciel : remplace la liste existante du poste. Jeton d'agent requis.
        g.MapPost("/inventory", async (InventoryReport report, HttpContext http, ReminaDbContext db) =>
        {
            var token = http.Request.Headers["X-Agent-Token"].ToString();
            var machine = await db.Machines.FirstOrDefaultAsync(m => m.Id == report.MachineId);
            if (machine is null || string.IsNullOrEmpty(token) || !TokenService.Verify(token, machine.AgentTokenHash))
                return Results.Unauthorized();

            var old = db.Inventory.Where(i => i.MachineId == report.MachineId);
            db.Inventory.RemoveRange(old);
            foreach (var it in report.Items.Where(i => !string.IsNullOrWhiteSpace(i.Name)).Take(2000))
                db.Inventory.Add(new InventoryItem { MachineId = report.MachineId, Name = it.Name, Version = it.Version });
            await db.SaveChangesAsync();
            return Results.Ok();
        });

        // Résultat d'une commande (ex : installation) : met à jour l'enregistrement.
        g.MapPost("/command-result", async (CommandResult res, HttpContext http, ReminaDbContext db) =>
        {
            var token = http.Request.Headers["X-Agent-Token"].ToString();
            var machine = await db.Machines.FirstOrDefaultAsync(m => m.Id == res.MachineId);
            if (machine is null || string.IsNullOrEmpty(token) || !TokenService.Verify(token, machine.AgentTokenHash))
                return Results.Unauthorized();

            var cmd = await db.AgentCommands.FirstOrDefaultAsync(c => c.Id == res.CommandId && c.MachineId == res.MachineId);
            if (cmd is null) return Results.NotFound();
            if (res.InProgress)
            {
                // Étape intermédiaire (téléchargement x %, installation…) : jamais après le résultat final.
                if (cmd.CompletedAt is null) { cmd.ResultMessage = res.Message; await db.SaveChangesAsync(); }
                return Results.Ok();
            }
            cmd.Success = res.Success;
            cmd.ExitCode = res.ExitCode;
            cmd.ResultMessage = res.Message;
            cmd.CompletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            return Results.Ok();
        });

        // Entrée de temps envoyée par l'agent (bouton « étape de récap »). Jeton d'agent requis.
        g.MapPost("/time-entry", async (AgentTimeEntryDto dto, HttpContext http, ReminaDbContext db) =>
        {
            var token = http.Request.Headers["X-Agent-Token"].ToString();
            var machine = await db.Machines.FirstOrDefaultAsync(m => m.Id == dto.MachineId);
            if (machine is null || string.IsNullOrEmpty(token) || !TokenService.Verify(token, machine.AgentTokenHash))
                return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(dto.Project) || dto.End <= dto.Start)
                return Results.BadRequest();

            // L'identifiant fourni par l'agent devient celui de l'entrée : un renvoi depuis la
            // file hors ligne (réponse perdue) ne crée pas de doublon.
            var id = dto.EntryId is { } eid && eid != Guid.Empty ? eid : Guid.NewGuid();
            if (await db.TimeEntries.AnyAsync(t => t.Id == id)) return Results.Ok();

            db.TimeEntries.Add(new ManualTimeEntry
            {
                Id = id,
                MachineId = machine.Id,
                Project = dto.Project.Trim(),
                Start = dto.Start, End = dto.End,
                Note = string.IsNullOrWhiteSpace(dto.Note) ? null : dto.Note!.Trim(),
                Source = $"agent · {machine.Name}",
            });
            await db.SaveChangesAsync();
            return Results.Ok();
        });
    }

    public record AgentTimeEntryDto(Guid MachineId, string Project, DateTimeOffset Start, DateTimeOffset End, string? Note,
        Guid? EntryId = null);

    private static void ApplyInventory(Machine m, MachineInventory inv)
    {
        m.Os = inv.Os;
        m.OsVersion = inv.OsVersion;
        m.Hostname = inv.Hostname;
        m.Manufacturer = inv.Manufacturer;
        m.Model = inv.Model;
        m.CpuName = inv.CpuName;
        m.CpuCores = inv.CpuCores;
        m.TotalRamBytes = inv.TotalRamBytes;
        m.PrimaryMacAddress = inv.PrimaryMacAddress;
        m.AgentVersion = inv.AgentVersion;
    }
}
