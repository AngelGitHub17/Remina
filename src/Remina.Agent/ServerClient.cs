using System.Net;
using System.Net.Http.Json;
using Remina.Shared;

namespace Remina.Agent;

/// <summary>Issue d'un heartbeat : OK, rejeté (poste inconnu/jeton invalide), ou serveur injoignable.</summary>
public enum HeartbeatResult { Ok, Unauthorized, Unreachable }

/// <summary>Appels HTTP de l'agent vers le serveur Remina.</summary>
public class ServerClient
{
    private readonly HttpClient _http;

    public ServerClient(string baseUrl, TimeSpan? timeout = null)
    {
        _http = new HttpClient(NewHandler())
        {
            BaseAddress = new Uri(baseUrl),
            Timeout = timeout ?? TimeSpan.FromSeconds(15),
        };
    }

    /// <summary>
    /// Gestionnaire HTTP robuste aux changements de réseau (veille, Wi-Fi, VPN, IP du serveur) :
    /// les connexions sont renouvelées régulièrement (DNS relu) et une connexion morte est
    /// abandonnée rapidement au lieu d'être réutilisée indéfiniment.
    /// </summary>
    public static SocketsHttpHandler NewHandler() => new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
        ConnectTimeout = TimeSpan.FromSeconds(10),
        KeepAlivePingDelay = TimeSpan.FromSeconds(30),
        KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
    };

    /// <summary>
    /// Envoie un JSON déjà sérialisé (élément de la file hors ligne). Retourne le code HTTP,
    /// ou null si le serveur est injoignable.
    /// </summary>
    public async Task<HttpStatusCode?> PostRawAsync(string path, string token, string json, CancellationToken ct)
    {
        try
        {
            using var msg = new HttpRequestMessage(HttpMethod.Post, path)
            { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
            msg.Headers.Add("X-Agent-Token", token);
            using var resp = await _http.SendAsync(msg, ct);
            return resp.StatusCode;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    public async Task<EnrollResponse?> EnrollAsync(EnrollRequest req, CancellationToken ct)
    {
        var resp = await _http.PostAsJsonAsync("/api/agent/enroll", req, ct);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<EnrollResponse>(ct);
    }

    public async Task<(HeartbeatResult Result, HeartbeatResponse? Response)> HeartbeatAsync(
        string token, HeartbeatRequest req, CancellationToken ct)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Post, "/api/agent/heartbeat")
        {
            Content = JsonContent.Create(req),
        };
        msg.Headers.Add("X-Agent-Token", token);
        var resp = await _http.SendAsync(msg, ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
            return (HeartbeatResult.Unauthorized, null);
        if (!resp.IsSuccessStatusCode)
            return (HeartbeatResult.Unreachable, null);
        return (HeartbeatResult.Ok, await resp.Content.ReadFromJsonAsync<HeartbeatResponse>(ct));
    }

    /// <summary>Demande au serveur si une version plus récente est disponible pour cette variante.</summary>
    public async Task<UpdateCheckResult?> CheckUpdateAsync(string app, string rid, string current, CancellationToken ct)
    {
        var url = $"/api/update?app={Uri.EscapeDataString(app)}&rid={Uri.EscapeDataString(rid)}&current={Uri.EscapeDataString(current)}";
        var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<UpdateCheckResult>(ct);
    }

    /// <summary>
    /// Télécharge un installeur vers <paramref name="destPath"/>, avec reprise (en-tête Range)
    /// en cas de coupure : adapté aux gros fichiers et aux liaisons lentes. Pas de durée
    /// totale maximale ; seule une absence de données pendant <paramref name="stall"/> fait
    /// échouer une tentative. Retourne null si OK, sinon un message d'erreur.
    /// </summary>
    public static async Task<string?> DownloadPackageAsync(string baseUrl, string token, Guid machineId,
        Guid packageId, string destPath, long expectedSize, Action<long, long>? progress,
        CancellationToken ct, int attempts = 8, TimeSpan? stall = null)
    {
        var idle = stall ?? TimeSpan.FromMinutes(2);
        using var http = new HttpClient(NewHandler())
        { BaseAddress = new Uri(baseUrl), Timeout = Timeout.InfiniteTimeSpan };
        string? lastError = null;

        for (var attempt = 1; attempt <= attempts && !ct.IsCancellationRequested; attempt++)
        {
            var have = File.Exists(destPath) ? new FileInfo(destPath).Length : 0;
            if (expectedSize > 0 && have == expectedSize) return null;
            if (expectedSize > 0 && have > expectedSize) { File.Delete(destPath); have = 0; }
            try
            {
                using var msg = new HttpRequestMessage(HttpMethod.Get,
                    $"/api/agent/package/{packageId}?machineId={machineId}");
                msg.Headers.Add("X-Agent-Token", token);
                if (have > 0) msg.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);

                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headerCts.CancelAfter(TimeSpan.FromMinutes(1));
                using var resp = await http.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);
                if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound)
                    return $"Refusé par le serveur ({(int)resp.StatusCode})";
                if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                { File.Delete(destPath); lastError = "Reprise refusée, nouveau départ"; continue; }
                resp.EnsureSuccessStatusCode(); // 5xx, proxy… : nouvelle tentative

                // 206 : on reprend à la suite ; 200 : le serveur renvoie tout, on repart de zéro.
                var append = resp.StatusCode == HttpStatusCode.PartialContent && have > 0;
                var total = expectedSize > 0 ? expectedSize
                    : (resp.Content.Headers.ContentLength ?? 0) + (append ? have : 0);
                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using (var dst = new FileStream(destPath, append ? FileMode.Append : FileMode.Create,
                                 FileAccess.Write, FileShare.None, 1 << 16))
                {
                    var buf = new byte[1 << 16];
                    var done = append ? have : 0;
                    var lastReport = DateTime.UtcNow;
                    while (true)
                    {
                        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        readCts.CancelAfter(idle);
                        var n = await src.ReadAsync(buf, readCts.Token);
                        if (n == 0) break;
                        await dst.WriteAsync(buf.AsMemory(0, n), ct);
                        done += n;
                        if (progress is not null && DateTime.UtcNow - lastReport > TimeSpan.FromSeconds(5))
                        { progress(done, total); lastReport = DateTime.UtcNow; }
                    }
                }
                var final = new FileInfo(destPath).Length;
                if (expectedSize <= 0 || final == expectedSize) { progress?.Invoke(final, total); return null; }
                lastError = $"Fichier incomplet ({final}/{expectedSize} octets)";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastError = ex is OperationCanceledException ? "Plus de données reçues (délai dépassé)" : ex.Message;
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 5 * attempt)), ct);
        }
        return "Téléchargement échoué : " + (lastError ?? "annulé");
    }

    /// <summary>Envoie l'inventaire logiciel (remplace l'existant côté serveur).</summary>
    public async Task<bool> PostInventoryAsync(string token, InventoryReport report, CancellationToken ct)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Post, "/api/agent/inventory")
        { Content = JsonContent.Create(report) };
        msg.Headers.Add("X-Agent-Token", token);
        var resp = await _http.SendAsync(msg, ct);
        return resp.IsSuccessStatusCode;
    }

    /// <summary>Planning du poste (ses propres saisies) sur une période, dans le fuseau donné.</summary>
    public async Task<PlanningReport?> GetPlanningAsync(string token, Guid machineId, DateOnly from, DateOnly to,
        string tz, CancellationToken ct)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Get,
            $"/api/agent/planning?machineId={machineId}&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}&tz={Uri.EscapeDataString(tz)}");
        msg.Headers.Add("X-Agent-Token", token);
        using var resp = await _http.SendAsync(msg, ct);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<PlanningReport>(ct);
    }

    /// <summary>HttpClient dédié aux téléchargements (timeout long).</summary>
    public static HttpClient DownloadClient() => new(NewHandler()) { Timeout = TimeSpan.FromMinutes(30) };
}
