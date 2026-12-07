using System.Text.Json;
using Remina.Shared;

namespace Remina.Agent;

/// <summary>
/// Chronos d'étapes de récap en cours. Plusieurs peuvent tourner en même temps (multitâche).
/// Persistés sur disque : un redémarrage de l'appli ou du poste ne perd pas une étape lancée.
/// À l'arrêt, l'étape part dans la file hors ligne (envoi dès que le serveur répond).
/// </summary>
public class TimerStore
{
    public record RunningTimer(Guid Id, string Project, DateTimeOffset Start);

    private readonly object _lock = new();
    private readonly string _path;
    private List<RunningTimer> _timers;

    public TimerStore(string? path = null)
    {
        _path = path ?? Path.Combine(ReminaPaths.DataDir, "remina-timers.json");
        _timers = Load(_path);
    }

    public event Action? Changed;

    public IReadOnlyList<RunningTimer> Running { get { lock (_lock) return _timers.ToList(); } }

    /// <summary>Démarre un chrono. Retourne null si une étape du même nom tourne déjà.</summary>
    public RunningTimer? Start(string project)
    {
        project = project.Trim();
        if (project.Length == 0) return null;
        RunningTimer t;
        lock (_lock)
        {
            if (_timers.Any(x => string.Equals(x.Project, project, StringComparison.OrdinalIgnoreCase)))
                return null;
            t = new RunningTimer(Guid.NewGuid(), project, DateTimeOffset.Now);
            _timers.Add(t);
            Save();
        }
        Changed?.Invoke();
        return t;
    }

    /// <summary>Arrête un chrono et le retire de la liste.</summary>
    public RunningTimer? Stop(Guid id)
    {
        RunningTimer? t;
        lock (_lock)
        {
            t = _timers.FirstOrDefault(x => x.Id == id);
            if (t is null) return null;
            _timers.Remove(t);
            Save();
        }
        Changed?.Invoke();
        return t;
    }

    private void Save()
    {
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_timers));
            File.Move(tmp, _path, overwrite: true);
        }
        catch { }
    }

    private static List<RunningTimer> Load(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<List<RunningTimer>>(File.ReadAllText(path)) ?? new();
        }
        catch { }
        return new();
    }
}
