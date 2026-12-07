using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR.Client;
using Remina.Agent.Platform;
using Remina.Shared;

namespace Remina.Agent;

/// <summary>
/// Cœur de l'agent : inscription au premier démarrage, puis boucle de heartbeat.
/// La connexion automatique de session est suspendue tant qu'une session RDP est active.
/// </summary>
public class AgentWorker : BackgroundService
{
    private readonly ILogger<AgentWorker> _log;
    private readonly IConfiguration _cfg;
    private readonly IPlatform _platform;
    private readonly ServerClient _client;
    private readonly AgentStatus _status;
    private readonly string _serverUrl;
    private readonly HashSet<Guid> _handled = new();
    private readonly Outbox _outbox = new();
    private readonly SemaphoreSlim _flushLock = new(1, 1);
    private HubConnection? _hub;
    private AgentState _state;

    public AgentWorker(ILogger<AgentWorker> log, IConfiguration cfg, AgentStatus status)
    {
        _log = log;
        _cfg = cfg;
        _status = status;
        _platform = PlatformFactory.Create();
        _state = AgentState.Load() ?? new AgentState();
        // Priorité à l'URL mémorisée lors de l'inscription, sinon la config.
        _serverUrl = !string.IsNullOrWhiteSpace(_state.ServerUrl)
            ? _state.ServerUrl
            : (cfg["Remina:ServerUrl"] ?? "http://localhost:5080");
        _client = new ServerClient(_serverUrl);
        _status.ServerUrl = _serverUrl;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _log.LogInformation("Agent Remina {Version} — OS {Os}", ReminaVersion.Full, _platform.Os);

        if (_state.IsEnrolled)
        {
            // Détecte une identité copiée depuis une autre machine (install clonée / fichier
            // d'état recopié) : si le poste ne correspond plus, on repart sur une inscription
            // propre pour obtenir un poste distinct (évite deux postes qui partagent un MachineId).
            // La vérification est tolérante à l'ordre/l'état des cartes réseau au démarrage.
            if (!IsStateFromThisMachine())
            {
                _log.LogWarning("Identité provenant d'une autre machine (matériel différent) — nouvelle inscription.");
                _state = new AgentState { ServerUrl = _serverUrl };
            }
            else
            {
                RefreshFingerprint();
                _status.Enrolled = true;
                _status.MachineName = _state.MachineName;
                _status.NotifyChanged();
            }
        }

        // Imprimantes : liste + choix mémorisé, et persistance du choix fait depuis l'UI.
        _status.Printers = _platform.GetPrinters();
        _status.PrinterName = !string.IsNullOrWhiteSpace(_state.PrinterName)
            ? _state.PrinterName : (_cfg["Remina:PrinterName"] ?? "");
        _status.OnPrinterChosen = p =>
        {
            _state.PrinterName = p;
            try { _state.Save(); } catch { }
        };
        // Étapes de récap : toujours écrites dans la file hors ligne d'abord (horodatages
        // d'origine conservés), puis envoyées. true = arrivée au serveur, false = en attente.
        _status.SubmitTimeEntry = async (project, start, end) =>
        {
            var id = Guid.NewGuid();
            _outbox.Enqueue(Outbox.KindTimeEntry, id, new AgentTimeEntryReport
            { EntryId = id, MachineId = _state.MachineId, Project = project, Start = start, End = end });
            await FlushOutboxAsync(CancellationToken.None);
            return _outbox.Snapshot().All(i => i.Id != id);
        };
        _status.Timers = new TimerStore();
        _status.FetchPlanning = FetchPlanningAsync;
        _status.PendingCount = _outbox.Count;
        _outbox.Changed += () => { _status.PendingCount = _outbox.Count; _status.NotifyChanged(); };
        Installer.Timeout = TimeSpan.FromMinutes(Math.Max(5, _cfg.GetValue("Remina:Install:TimeoutMinutes", 60)));

        // Inscription : on réessaie jusqu'à réussir (serveur momentanément injoignable, etc.).
        while (!_state.IsEnrolled && !ct.IsCancellationRequested)
        {
            try
            {
                if (await TryEnrollAsync(ct)) break;
                _log.LogWarning("Inscription impossible (code refusé). Nouvelle tentative dans 30 s.");
                _status.LastError = "Inscription refusée (code d'inscription ?)";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogWarning("Inscription impossible (serveur injoignable : {Msg}). Nouvelle tentative dans 30 s.", ex.Message);
                _status.LastError = "Serveur injoignable";
            }
            _status.NotifyChanged();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        }

        // Connexion temps réel : commandes poussées sans attendre le heartbeat.
        await ConnectHubAsync(ct);

        var idleThreshold = TimeSpan.FromMinutes(
            _cfg.GetValue("Remina:IdleMinutes", 5));
        int nextDelay = 30;

        // Suivi d'activité : boucle dédiée (échantillonnage court, envoi périodique).
        _status.ActivityEnabled = _cfg.GetValue("Remina:Activity:Enabled", true);
        if (_status.ActivityEnabled)
            _ = Task.Run(() => ActivityLoopAsync(idleThreshold, ct), ct);

        var updateEnabled = _cfg.GetValue("Remina:Update:Enabled", true);
        var updateEvery = TimeSpan.FromHours(_cfg.GetValue("Remina:Update:CheckHours", 6));
        var nextUpdateCheck = DateTimeOffset.UtcNow.AddMinutes(1); // première vérif après 1 min

        var inventoryEnabled = _cfg.GetValue("Remina:Inventory:Enabled", true);
        var nextInventory = DateTimeOffset.UtcNow; // inventaire dès le premier passage

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (updateEnabled && DateTimeOffset.UtcNow >= nextUpdateCheck)
                {
                    nextUpdateCheck = DateTimeOffset.UtcNow + updateEvery;
                    await TrySelfUpdateAsync(ct); // ne revient pas si une mise à jour s'applique
                }

                if (inventoryEnabled && _state.IsEnrolled && DateTimeOffset.UtcNow >= nextInventory)
                {
                    nextInventory = DateTimeOffset.UtcNow + TimeSpan.FromHours(24);
                    _ = Task.Run(() => ReportInventoryAsync(ct));
                }

                var remote = _platform.IsRemoteSessionActive();
                var hb = new HeartbeatRequest
                {
                    MachineId = _state.MachineId,
                    CurrentUser = _platform.GetCurrentUser(),
                    RemoteSessionActive = remote,
                    UserIdle = _platform.IsUserIdle(idleThreshold),
                    AgentVersion = ReminaVersion.Semver,
                };

                var (result, resp) = await _client.HeartbeatAsync(_state.AgentToken, hb, ct);
                if (result == HeartbeatResult.Ok && resp is not null)
                {
                    nextDelay = resp.NextHeartbeatSeconds;
                    _status.LastHeartbeatOk = DateTimeOffset.UtcNow;
                    _status.RemoteSessionActive = remote;
                    _status.LastError = null;
                    _status.NotifyChanged();
                    foreach (var cmd in resp.Commands)
                        Dispatch(cmd);
                    // Le serveur répond : on vide la file hors ligne et on relance le temps réel si besoin.
                    if (_outbox.Count > 0) _ = Task.Run(() => FlushOutboxAsync(ct));
                    EnsureHubAlive(ct);
                }
                else if (result == HeartbeatResult.Unauthorized)
                {
                    // Le serveur ne reconnaît plus ce poste (supprimé, base réinitialisée) :
                    // on efface l'identité locale et on se réinscrit.
                    _log.LogWarning("Poste non reconnu par le serveur — réinscription.");
                    _status.LastError = "Réinscription en cours";
                    _status.Enrolled = false;
                    _status.NotifyChanged();
                    await ReEnrollAsync(ct);
                }
                else
                {
                    _log.LogWarning("Serveur injoignable au heartbeat.");
                    _status.LastError = "Serveur injoignable";
                    _status.NotifyChanged();
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Délai dépassé, réseau coupé, serveur arrêté… : on ne sort JAMAIS de la boucle
                // (avant 0.2.3, un délai dépassé arrêtait l'agent jusqu'au redémarrage de l'appli).
                _log.LogWarning("Serveur injoignable ({Msg}), nouvelle tentative.", ex.Message);
                _status.LastError = "Serveur injoignable";
                _status.NotifyChanged();
                nextDelay = 15; // on revient vite dès que le serveur répond à nouveau
            }

            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(nextDelay, 5, 300)), ct);
        }
    }

    private async Task<bool> TryEnrollAsync(CancellationToken ct)
    {
        var code = _cfg["Remina:EnrollmentCode"];
        if (string.IsNullOrWhiteSpace(code))
        {
            _log.LogError("Aucun code d'inscription (Remina:EnrollmentCode) configuré.");
            return false;
        }

        var hwId = _platform.GetHardwareId();
        var req = new EnrollRequest
        {
            EnrollmentCode = code,
            HardwareId = hwId,
            Inventory = _platform.CollectInventory(ReminaVersion.Semver),
        };

        var resp = await _client.EnrollAsync(req, ct);
        if (resp is null) return false;

        _state = new AgentState
        {
            MachineId = resp.MachineId,
            AgentToken = resp.AgentToken,
            MachineName = resp.MachineName,
            HardwareId = hwId,
            ServerUrl = _serverUrl, // mémorise le serveur effectivement utilisé
            PrinterName = _state.PrinterName,
        };
        var fp = _platform.GetFingerprint();
        _state.OsBaseHash = fp.OsBaseHash;
        _state.MacAddresses = fp.Macs.ToList();
        _state.Hostname = fp.Hostname;
        try
        {
            _state.Save();
        }
        catch (Exception ex)
        {
            // L'inscription a réussi côté serveur ; un échec d'écriture ne doit pas tout arrêter.
            // La session continue ; au prochain démarrage, le serveur réutilise le poste (même HardwareId).
            _log.LogWarning(ex, "Inscription OK mais impossible d'enregistrer l'état local.");
        }
        _status.Enrolled = true;
        _status.MachineName = resp.MachineName;
        _status.NotifyChanged();
        _log.LogInformation("Poste inscrit : {Name} ({Id})", resp.MachineName, resp.MachineId);
        return true;
    }

    /// <summary>L'identité locale appartient-elle à ce poste ?</summary>
    private bool IsStateFromThisMachine()
    {
        try
        {
            var fp = _platform.GetFingerprint();
            if (!string.IsNullOrEmpty(_state.OsBaseHash))
                return fp.SameMachineAs(_state.OsBaseHash, _state.MacAddresses, _state.Hostname);
            // État écrit par un agent 0.1.12–0.1.14 (pas encore d'empreinte).
            if (!string.IsNullOrEmpty(_state.HardwareId))
                return string.Equals(_state.HardwareId, _platform.GetHardwareId(), StringComparison.OrdinalIgnoreCase)
                    || _platform.MatchesLegacyHardwareId(_state.HardwareId);
            return true; // état antérieur à l'identifiant matériel : rien à comparer
        }
        catch (Exception ex)
        {
            // Dans le doute, on garde l'inscription : la perdre est bien plus coûteux.
            _log.LogWarning(ex, "Vérification d'identité impossible — identité conservée.");
            return true;
        }
    }

    /// <summary>Met à jour l'empreinte mémorisée (MAC cumulées, bornées) après vérification.</summary>
    private void RefreshFingerprint()
    {
        try
        {
            var fp = _platform.GetFingerprint();
            var macs = fp.Macs.Concat(_state.MacAddresses)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToList();
            if (_state.OsBaseHash == fp.OsBaseHash && _state.Hostname == fp.Hostname
                && macs.Count == _state.MacAddresses.Count) return;
            _state.OsBaseHash = fp.OsBaseHash;
            _state.MacAddresses = macs;
            _state.Hostname = fp.Hostname;
            _state.Save();
        }
        catch (Exception ex) { _log.LogWarning(ex, "Impossible de mettre à jour l'empreinte du poste."); }
    }

    private async Task TrySelfUpdateAsync(CancellationToken ct)
    {
        try
        {
            var (app, binary, service, relaunchExe) = Variant();
            var res = await _client.CheckUpdateAsync(app, Updater.CurrentRid, ReminaVersion.Semver, ct);
            if (res is null || !res.UpdateAvailable || res.DownloadUrl is null) return;

            _log.LogInformation("Mise à jour {App} {Ver} disponible.", app, res.LatestVersion);
            using var http = ServerClient.DownloadClient();
            await Updater.DownloadAndStageAsync(http, res.DownloadUrl,
                AppContext.BaseDirectory, m => _log.LogInformation("{M}", m), ct);
            Updater.LaunchHelperAndExit(AppContext.BaseDirectory, binary, service, relaunchExe,
                m => _log.LogInformation("{M}", m));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "Auto-update : échec de la vérification.");
        }
    }

    /// <summary>
    /// Identité de la variante pour la mise à jour : clé d'app, binaire, service, mode de relance.
    /// L'agent graphique (Remina.Agent.Tray) se relance par l'exécutable ; l'agent service
    /// redémarre son service.
    /// </summary>
    private (string app, string binary, string? service, bool relaunchExe) Variant()
    {
        var exe = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "") ?? "";
        if (exe.Equals("Remina.Agent.Tray", StringComparison.OrdinalIgnoreCase))
            return ("agent-gui", "Remina.Agent.Tray", null, true);
        return ("agent", "Remina.Agent", ServiceName(), false);
    }

    private string? ServiceName() =>
        _cfg["Remina:Update:ServiceName"]
        ?? (OperatingSystem.IsWindows() ? "ReminaAgent"
            : OperatingSystem.IsLinux() ? "remina-agent"
            : OperatingSystem.IsMacOS() ? "fr.nounourscorp.remina.agent" : null);

    /// <summary>
    /// Échantillonne l'appli au premier plan et envoie les cumuls au serveur.
    /// Rien n'est mesuré pendant l'inactivité ni en mode privé.
    /// </summary>
    private async Task ActivityLoopAsync(TimeSpan idleThreshold, CancellationToken ct)
    {
        var sampleSeconds = Math.Max(5, _cfg.GetValue("Remina:Activity:SampleSeconds", 15));
        var uploadEvery = TimeSpan.FromMinutes(_cfg.GetValue("Remina:Activity:UploadMinutes", 2));
        var captureTitles = _cfg.GetValue("Remina:Activity:CaptureTitles", false);
        var sampler = new ActivitySampler(_platform, captureTitles);
        var nextUpload = DateTimeOffset.UtcNow + uploadEvery;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var active = !_status.PrivateMode && !_platform.IsUserIdle(idleThreshold);
                if (active) sampler.Sample(sampleSeconds);

                if (DateTimeOffset.UtcNow >= nextUpload && sampler.HasData && _state.IsEnrolled)
                {
                    nextUpload = DateTimeOffset.UtcNow + uploadEvery;
                    var id = Guid.NewGuid();
                    _outbox.Enqueue(Outbox.KindActivity, id,
                        new ActivityReport { ReportId = id, MachineId = _state.MachineId, Entries = sampler.Drain() });
                    await FlushOutboxAsync(ct);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogWarning(ex, "Suivi d'activité : échec d'un cycle.");
            }

            await Task.Delay(TimeSpan.FromSeconds(sampleSeconds), ct);
        }
    }

    /// <summary>Efface l'identité et réessaie l'inscription (après un refus serveur).</summary>
    private async Task ReEnrollAsync(CancellationToken ct)
    {
        _state = new AgentState();
        if (_hub is not null) { try { await _hub.DisposeAsync(); } catch { } _hub = null; }

        while (!_state.IsEnrolled && !ct.IsCancellationRequested)
        {
            try
            {
                if (await TryEnrollAsync(ct))
                {
                    await ConnectHubAsync(ct);
                    return;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogWarning("Réinscription : serveur injoignable ({Msg}).", ex.Message);
            }
            _log.LogWarning("Réinscription impossible (code épuisé ou serveur injoignable). Nouvel essai dans 30 s.");
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        }
    }

    private async Task ConnectHubAsync(CancellationToken ct)
    {
        try
        {
            if (_hub is not null) { try { await _hub.DisposeAsync(); } catch { } _hub = null; }
            var url = _serverUrl.TrimEnd('/') +
                $"/hubs/agent?machineId={_state.MachineId}&token={Uri.EscapeDataString(_state.AgentToken)}";
            var hub = new HubConnectionBuilder()
                .WithUrl(url)
                // Reconnexion sans limite (la politique par défaut abandonne après 4 essais).
                .WithAutomaticReconnect(new ForeverRetryPolicy())
                .Build();
            hub.On<AgentCommand>("command", Dispatch);
            hub.Reconnected += _connectionId =>
            {
                _log.LogInformation("Temps réel rétabli.");
                _ = Task.Run(() => FlushOutboxAsync(ct));
                return Task.CompletedTask;
            };
            _hub = hub;
            await hub.StartAsync(ct);
            _log.LogInformation("Connecté au serveur en temps réel.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning("Temps réel indisponible ({Msg}), le heartbeat prend le relais.", ex.Message);
        }
    }

    /// <summary>Planning du poste : serveur + saisies encore dans la file hors ligne.</summary>
    private async Task<(PlanningReport, bool)> FetchPlanningAsync(DateOnly from, DateOnly to)
    {
        var tz = TimeZoneInfo.Local;
        var entries = new List<PlanningEntry>();
        var fromServer = false;
        if (_state.IsEnrolled)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var r = await _client.GetPlanningAsync(_state.AgentToken, _state.MachineId, from, to, tz.Id, cts.Token);
                if (r is not null) { entries.AddRange(r.Days.SelectMany(d => d.Entries)); fromServer = true; }
            }
            catch { /* hors ligne : on affiche au moins les saisies locales */ }
        }

        var known = entries.Select(e => e.Id).ToHashSet();
        foreach (var item in _outbox.Snapshot().Where(i => i.Kind == Outbox.KindTimeEntry))
        {
            try
            {
                var t = JsonSerializer.Deserialize<AgentTimeEntryReport>(item.Json);
                if (t is null || known.Contains(t.EntryId)) continue;
                entries.Add(new PlanningEntry
                {
                    Id = t.EntryId, Project = t.Project, Start = t.Start, End = t.End,
                    Source = "en attente d'envoi", Machine = _state.MachineName, Pending = true,
                });
            }
            catch { }
        }
        return (PlanningBuilder.Build(entries, from, to, tz), fromServer);
    }

    private int _hubRestarting;

    /// <summary>
    /// Relance la connexion temps réel si elle est fermée (échec du premier démarrage, serveur
    /// redémarré pendant une longue coupure…). Appelé après chaque heartbeat réussi.
    /// </summary>
    private void EnsureHubAlive(CancellationToken ct)
    {
        if (_hub is { State: not HubConnectionState.Disconnected }) return;
        if (Interlocked.Exchange(ref _hubRestarting, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try { await ConnectHubAsync(ct); }
            finally { Interlocked.Exchange(ref _hubRestarting, 0); }
        }, ct);
    }

    private sealed class ForeverRetryPolicy : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext ctx) => ctx.PreviousRetryCount switch
        {
            0 => TimeSpan.Zero,
            1 => TimeSpan.FromSeconds(2),
            2 => TimeSpan.FromSeconds(10),
            _ => TimeSpan.FromSeconds(30),
        };
    }

    /// <summary>
    /// Envoie les éléments en attente, du plus ancien au plus récent. S'arrête au premier échec
    /// réseau (on réessaiera au prochain heartbeat). Un élément refusé comme invalide (400) est
    /// écarté pour ne pas bloquer la file ; un refus d'authentification (401) le conserve.
    /// </summary>
    private async Task FlushOutboxAsync(CancellationToken ct)
    {
        if (!_state.IsEnrolled || _outbox.Count == 0) return;
        if (!await _flushLock.WaitAsync(0, ct)) return; // un envoi est déjà en cours
        try
        {
            foreach (var item in _outbox.Snapshot())
            {
                var path = item.Kind switch
                {
                    Outbox.KindActivity => "/api/agent/activity",
                    Outbox.KindTimeEntry => "/api/agent/time-entry",
                    Outbox.KindCommandResult => "/api/agent/command-result",
                    _ => null,
                };
                if (path is null) { _outbox.Remove(item.Id); continue; }

                // Le poste a pu être réinscrit entre-temps : on rattache l'élément à l'identité actuelle.
                var json = item.Json;
                try
                {
                    var node = JsonNode.Parse(json)!.AsObject();
                    node["MachineId"] = _state.MachineId;
                    json = node.ToJsonString();
                }
                catch { }

                var code = await _client.PostRawAsync(path, _state.AgentToken, json, ct);
                if (code is null) return; // injoignable
                if ((int)code.Value is >= 200 and < 300 || code == HttpStatusCode.NotFound
                    || code == HttpStatusCode.BadRequest)
                {
                    if ((int)code.Value >= 400)
                        _log.LogWarning("File hors ligne : élément {Kind} refusé ({Code}), écarté.", item.Kind, (int)code.Value);
                    _outbox.Remove(item.Id);
                    continue;
                }
                return; // 401 / 5xx : on garde tout, nouvel essai plus tard
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning("File hors ligne : envoi interrompu ({Msg}).", ex.Message);
        }
        finally { _flushLock.Release(); }
    }

    /// <summary>Exécute une commande en évitant les doublons (push temps réel + heartbeat).</summary>
    private void Dispatch(AgentCommand cmd)
    {
        lock (_handled)
        {
            if (!_handled.Add(cmd.CommandId)) return;
        }
        HandleCommand(cmd, _platform.IsRemoteSessionActive());
    }

    private void HandleCommand(AgentCommand cmd, bool remoteSessionActive)
    {
        switch (cmd.Type)
        {
            case AgentCommandType.ShowMessage:
                _log.LogInformation("Message à afficher : {Msg}", cmd.Payload);
                _platform.ShowMessage(cmd.Payload ?? "");
                break;
            case AgentCommandType.Lock:
                _log.LogInformation("Verrouillage de la session.");
                _platform.Lock();
                break;
            case AgentCommandType.Reboot:
                _log.LogInformation("Redémarrage du poste.");
                _platform.Reboot();
                break;
            case AgentCommandType.PrintSummaryTicket:
                var ticket = cmd.Payload ?? "";
                if (_status.HasPrintHandler)
                {
                    _log.LogInformation("Ticket reçu : demande de confirmation à l'utilisateur.");
                    _status.RequestPrint(ticket); // l'UI affiche le dialogue + compte à rebours
                }
                else
                {
                    _log.LogInformation("Ticket reçu : impression directe (pas d'interface).");
                    Printing.Print(ticket, _status.PrinterName);
                }
                break;
            case AgentCommandType.AutoLogin:
                if (remoteSessionActive)
                {
                    _log.LogInformation("Auto-login ignoré : session RDP active.");
                    break;
                }
                var user = _cfg["Remina:AutoLogin:User"];
                var pass = _cfg["Remina:AutoLogin:Password"];
                var domain = _cfg["Remina:AutoLogin:Domain"];
                if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass))
                {
                    _log.LogWarning("Auto-login demandé mais non configuré (Remina:AutoLogin:User/Password).");
                    break;
                }
                var applied = _platform.ConfigureAutoLogin(user, pass, domain);
                _log.LogInformation(applied
                    ? "Connexion automatique configurée."
                    : "Échec de la configuration auto-login (droits administrateur requis ?).");
                break;
            case AgentCommandType.InstallPackage:
                _ = Task.Run(() => InstallPackageAsync(cmd.CommandId, cmd.Payload));
                break;
        }
    }

    /// <summary>
    /// Télécharge (avec reprise) et installe un paquet en silencieux, puis remonte le résultat.
    /// Le résultat final passe par la file hors ligne : il arrive même après une coupure.
    /// </summary>
    private async Task InstallPackageAsync(Guid commandId, string? payloadJson)
    {
        var ct = CancellationToken.None;
        string? dir = null;
        try
        {
            var p = JsonSerializer.Deserialize<InstallPayload>(payloadJson ?? "");
            if (p is null || p.PackageId == Guid.Empty) return;

            // Dossier stable par paquet : un téléchargement interrompu (coupure, redémarrage de
            // l'agent) reprend là où il s'était arrêté au lieu de tout recommencer.
            dir = Path.Combine(Path.GetTempPath(), "remina-pkg-" + p.PackageId.ToString("N"));
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, Path.GetFileName(p.FileName));

            if (p.SizeBytes > 0)
            {
                var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace;
                if (free < p.SizeBytes * 2)
                {
                    Final(false, -1, $"Espace disque insuffisant ({free / 1048576} Mo libres, {p.SizeBytes * 2 / 1048576} Mo requis)");
                    return;
                }
            }

            _log.LogInformation("Déploiement : téléchargement de {Name} ({Size} Mo)…", p.FileName, p.SizeBytes / 1048576);
            var lastPct = -1;
            var err = await ServerClient.DownloadPackageAsync(_serverUrl, _state.AgentToken, _state.MachineId,
                p.PackageId, file, p.SizeBytes, (done, total) =>
                {
                    if (total <= 0) return;
                    var pct = (int)(done * 100 / total);
                    if (pct / 10 == lastPct / 10) return; // un point d'étape tous les 10 %
                    lastPct = pct;
                    Progress($"Téléchargement {pct} %");
                }, ct);
            if (err is not null)
            {
                _log.LogWarning("Déploiement : {Err}.", err);
                Final(false, -1, err);
                return;
            }

            _log.LogInformation("Déploiement : installation de {Name}…", p.FileName);
            Progress("Installation en cours…");
            var (success, code) = await Task.Run(() => Installer.Install(file, p.SilentArgs));
            if (success) _log.LogInformation("Déploiement réussi : {Name}.", p.FileName);
            else _log.LogWarning("Déploiement échoué ({Name}), code {Code}.", p.FileName, code);
            Final(success, code,
                success ? (code == 3010 ? "Installé (redémarrage requis)" : "Installé")
                : code == Installer.TimeoutExitCode
                    ? $"Installation arrêtée : plus de {Installer.Timeout.TotalMinutes:0} min (Remina:Install:TimeoutMinutes)"
                    : "Échec (droits admin/root ? arguments silencieux ?)");

            try { Directory.Delete(dir, recursive: true); } catch { }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Déploiement : erreur.");
            Final(false, -1, ex.Message);
        }

        void Progress(string msg) => _ = _client.PostRawAsync("/api/agent/command-result", _state.AgentToken,
            JsonSerializer.Serialize(new CommandResult
            { MachineId = _state.MachineId, CommandId = commandId, Message = msg, InProgress = true }), ct);

        void Final(bool success, int code, string msg)
        {
            _outbox.Enqueue(Outbox.KindCommandResult, Guid.NewGuid(), new CommandResult
            { MachineId = _state.MachineId, CommandId = commandId, Success = success, ExitCode = code, Message = msg });
            _ = FlushOutboxAsync(ct);
        }
    }

    private async Task ReportInventoryAsync(CancellationToken ct)
    {
        try
        {
            var items = _platform.GetInstalledSoftware();
            if (items.Count == 0) return;
            await _client.PostInventoryAsync(_state.AgentToken,
                new InventoryReport { MachineId = _state.MachineId, Items = items }, ct);
            _log.LogInformation("Inventaire logiciel envoyé ({N} entrées).", items.Count);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "Inventaire logiciel : échec.");
        }
    }
}
