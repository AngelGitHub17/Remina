using System.Text.Json;
using Remina.Shared;

namespace Remina.Agent;

/// <summary>
/// File d'attente persistante (hors ligne) : tout ce qui doit partir vers le serveur
/// — activité, étapes de récap, résultats de commande — y est d'abord écrit sur disque,
/// puis envoyé dès que le serveur répond. Rien n'est perdu pendant une coupure, même si
/// l'agent ou le poste redémarre ; les horodatages d'origine sont conservés.
/// Chaque élément porte un identifiant unique : le serveur ignore un renvoi déjà reçu.
/// </summary>
public class Outbox
{
    public const string KindActivity = "activity";
    public const string KindTimeEntry = "time-entry";
    public const string KindCommandResult = "command-result";

    /// <summary>Plafond de sécurité : au-delà, les plus anciens éléments d'activité sont écartés.</summary>
    private const int MaxItems = 5000;

    public record Item(Guid Id, string Kind, string Json, DateTimeOffset QueuedAt);

    private readonly object _lock = new();
    private readonly string _path;
    private List<Item> _items;

    public Outbox(string? path = null)
    {
        // Un fichier par variante (service / graphique) : les deux peuvent tourner sur le même poste.
        var variant = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "")
            .Equals("Remina.Agent.Tray", StringComparison.OrdinalIgnoreCase) ? "-gui" : "";
        _path = path ?? Path.Combine(ReminaPaths.DataDir, $"remina-outbox{variant}.json");
        _items = Load(_path);
    }

    public int Count { get { lock (_lock) return _items.Count; } }

    /// <summary>Déclenché quand le nombre d'éléments en attente change.</summary>
    public event Action? Changed;

    public void Enqueue<T>(string kind, Guid id, T payload)
    {
        lock (_lock)
        {
            _items.Add(new Item(id, kind, JsonSerializer.Serialize(payload), DateTimeOffset.UtcNow));
            if (_items.Count > MaxItems)
            {
                // On sacrifie d'abord l'activité (agrégats), jamais les saisies de temps.
                var drop = _items.FirstOrDefault(i => i.Kind == KindActivity) ?? _items[0];
                _items.Remove(drop);
            }
            Save();
        }
        Changed?.Invoke();
    }

    public IReadOnlyList<Item> Snapshot() { lock (_lock) return _items.ToList(); }

    public void Remove(Guid id)
    {
        lock (_lock)
        {
            if (_items.RemoveAll(i => i.Id == id) == 0) return;
            Save();
        }
        Changed?.Invoke();
    }

    private void Save()
    {
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_items));
            File.Move(tmp, _path, overwrite: true);
        }
        catch { /* disque indisponible : on garde en mémoire, nouvel essai au prochain ajout */ }
    }

    private static List<Item> Load(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<List<Item>>(File.ReadAllText(path)) ?? new();
        }
        catch { }
        return new();
    }
}
