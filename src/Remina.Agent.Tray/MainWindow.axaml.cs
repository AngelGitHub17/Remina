using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Remina.Agent;

namespace Remina.Agent.Tray;

public partial class MainWindow : Window
{
    private readonly AgentStatus? _status;
    private readonly DispatcherTimer _timer;

    public MainWindow()
    {
        InitializeComponent();
        _status = Program.AppHost?.Services.GetService<AgentStatus>();

        // Fermer = réduire dans la barre des tâches, pas quitter.
        Closing += (s, e) => { e.Cancel = true; Hide(); };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Refresh();
    }

    private void Refresh()
    {
        if (_status is null) return;
        VersionText.Text = _status.Version;
        ServerText.Text = string.IsNullOrEmpty(_status.ServerUrl) ? "—" : _status.ServerUrl;
        MachineText.Text = _status.Enrolled ? _status.MachineName : "non inscrit";
        RdpText.Text = _status.RemoteSessionActive ? "oui (auto-login en pause)" : "non";

        if (_status.LastHeartbeatOk is { } hb)
        {
            var s = (int)(DateTimeOffset.UtcNow - hb).TotalSeconds;
            HeartbeatText.Text = s < 5 ? "à l'instant" : $"il y a {s} s";
        }
        else HeartbeatText.Text = "jamais";

        var online = _status.Online;
        StateText.Text = online ? "en ligne" : (_status.Enrolled ? "hors ligne" : "en attente d'inscription");
        StatusDot.Fill = new SolidColorBrush(online ? Color.Parse("#3ecf8e") : Color.Parse("#6b7280"));
        ErrorText.Text = (_status.LastError ?? "")
            + (_status.PendingCount > 0 ? (_status.LastError is null ? "" : " · ")
               + $"{_status.PendingCount} envoi(s) en attente (hors ligne)" : "");

        if (!_status.ActivityEnabled) ActivityText.Text = "désactivé";
        else if (_status.PrivateMode) ActivityText.Text = "en pause (mode privé)";
        else ActivityText.Text = "actif";
        PrivateToggle.IsChecked = _status.PrivateMode;
        PrivateToggle.IsEnabled = _status.ActivityEnabled;
        RefreshTimers();
    }

    private void OnTogglePrivate(object? sender, RoutedEventArgs e)
    {
        if (_status is null) return;
        _status.PrivateMode = PrivateToggle.IsChecked ?? false;
        _status.NotifyChanged();
    }

    private readonly Dictionary<Guid, TextBlock> _timerLabels = new();
    private int _timersVersion = -1;

    private void OnStepKey(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key == Avalonia.Input.Key.Enter) OnStepStart(sender, new RoutedEventArgs());
    }

    private void OnStepStart(object? sender, RoutedEventArgs e)
    {
        if (_status?.Timers is null) return;
        var name = StepName.Text?.Trim() ?? "";
        if (name.Length == 0) { StepStatus.Text = "Indique d'abord ce que tu fais."; return; }
        if (_status.Timers.Start(name) is null) { StepStatus.Text = $"« {name} » est déjà en cours."; return; }
        StepName.Text = "";
        StepStatus.Text = $"« {name} » démarré à {DateTime.Now:HH:mm}.";
        RefreshTimers(force: true);
    }

    private async void OnStepStop(Guid id)
    {
        if (_status?.Timers is null) return;
        var t = _status.Timers.Stop(id);
        RefreshTimers(force: true);
        if (t is null) return;
        var end = DateTimeOffset.Now;
        var label = $"{t.Project} : {t.Start:HH:mm} – {end:HH:mm} ({FormatDuration(end - t.Start)})";
        if ((end - t.Start).TotalSeconds < 30 || _status.SubmitTimeEntry is null)
        {
            StepStatus.Text = "Trop court (ignoré) : " + t.Project;
            return;
        }
        var ok = await _status.SubmitTimeEntry(t.Project, t.Start, end);
        StepStatus.Text = ok ? "Envoyé — " + label
            : "Enregistré hors ligne — " + label + ". Envoi automatique au retour du serveur.";
    }

    /// <summary>Reconstruit la liste des chronos si elle a changé, sinon met à jour les durées.</summary>
    private void RefreshTimers(bool force = false)
    {
        if (_status?.Timers is null) return;
        var running = _status.Timers.Running;
        var version = running.Aggregate(running.Count, (h, t) => HashCode.Combine(h, t.Id));
        if (force || version != _timersVersion)
        {
            _timersVersion = version;
            TimersPanel.Children.Clear();
            _timerLabels.Clear();
            foreach (var t in running)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };
                var dot = new Avalonia.Controls.Shapes.Ellipse
                { Width = 8, Height = 8, Fill = new SolidColorBrush(Color.Parse("#3ecf8e")),
                  Margin = new Avalonia.Thickness(0, 0, 8, 0), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
                var name = new TextBlock
                { Text = t.Project, Foreground = new SolidColorBrush(Color.Parse("#e6e8ee")),
                  TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
                var time = new TextBlock
                { Foreground = new SolidColorBrush(Color.Parse("#9aa3b2")), FontFamily = new FontFamily("Consolas,Menlo,monospace"),
                  Margin = new Avalonia.Thickness(8, 0), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
                var stop = new Button { Content = "Arrêter" };
                var id = t.Id;
                stop.Click += (_, _) => OnStepStop(id);
                ToolTip.SetTip(name, $"Depuis {t.Start:dd/MM HH:mm}");
                Grid.SetColumn(name, 1); Grid.SetColumn(time, 2); Grid.SetColumn(stop, 3);
                row.Children.Add(dot); row.Children.Add(name); row.Children.Add(time); row.Children.Add(stop);
                TimersPanel.Children.Add(row);
                _timerLabels[t.Id] = time;
            }
        }
        foreach (var t in running)
            if (_timerLabels.TryGetValue(t.Id, out var lbl))
                lbl.Text = Elapsed(DateTimeOffset.Now - t.Start);
    }

    private static string Elapsed(TimeSpan d) => $"{(int)d.TotalHours:00}:{d.Minutes:00}:{d.Seconds:00}";

    public static string FormatDuration(TimeSpan d) =>
        d.TotalHours >= 1 ? $"{(int)d.TotalHours} h {d.Minutes:00}" : $"{Math.Max(0, (int)d.TotalMinutes)} min";

    private PlanningWindow? _planning;
    private void OnOpenPlanning(object? sender, RoutedEventArgs e)
    {
        if (_planning is null || !_planning.IsVisible) { _planning = new PlanningWindow(); _planning.Show(); }
        else _planning.Activate();
    }

    private void OnHide(object? sender, RoutedEventArgs e) => Hide();
}
