using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Microsoft.Extensions.DependencyInjection;
using Remina.Agent;
using Remina.Shared;

namespace Remina.Agent.Tray;

/// <summary>
/// Planning de l'utilisateur du poste : jours du mois ayant des entrées, détail d'un jour
/// (créneaux « 10:00 – 12:00 · Projet »), et plus longue durée d'affilée par projet.
/// Les saisies encore en attente d'envoi (hors ligne) sont incluses et signalées.
/// </summary>
public partial class PlanningWindow : Window
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly IBrush Txt = new SolidColorBrush(Color.Parse("#e6e8ee"));
    private static readonly IBrush Muted = new SolidColorBrush(Color.Parse("#9aa3b2"));
    private static readonly IBrush Accent = new SolidColorBrush(Color.Parse("#5b8cff"));
    private static readonly IBrush Warn = new SolidColorBrush(Color.Parse("#f5a623"));

    private readonly AgentStatus? _status;
    private DateOnly _month;
    private DateOnly _selected;
    private PlanningReport? _report;

    public PlanningWindow()
    {
        InitializeComponent();
        _status = Program.AppHost?.Services.GetService<AgentStatus>();
        _selected = DateOnly.FromDateTime(DateTime.Today);
        _month = new DateOnly(_selected.Year, _selected.Month, 1);
        _ = LoadAsync();
    }

    private void OnPrev(object? s, RoutedEventArgs e) { _month = _month.AddMonths(-1); _ = LoadAsync(); }
    private void OnNext(object? s, RoutedEventArgs e) { _month = _month.AddMonths(1); _ = LoadAsync(); }
    private void OnToday(object? s, RoutedEventArgs e)
    {
        _selected = DateOnly.FromDateTime(DateTime.Today);
        _month = new DateOnly(_selected.Year, _selected.Month, 1);
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        MonthText.Text = Fr.TextInfo.ToTitleCase(_month.ToString("MMMM yyyy", Fr));
        SourceText.Text = "Chargement…";
        if (_status?.FetchPlanning is null) { SourceText.Text = "Agent non démarré."; return; }
        var (report, fromServer) = await _status.FetchPlanning(_month, _month.AddMonths(1).AddDays(-1));
        _report = report;
        var pending = report.Days.SelectMany(d => d.Entries).Count(x => x.Pending);
        SourceText.Text = (fromServer ? "Données du serveur" : "Serveur injoignable : seules les saisies locales sont affichées")
            + (pending > 0 ? $" · {pending} saisie(s) en attente d'envoi" : "")
            + $" · total du mois : {MainWindow.FormatDuration(TimeSpan.FromMinutes(report.TotalMinutes))}";
        if (_selected.Year != _month.Year || _selected.Month != _month.Month)
            _selected = report.Days.LastOrDefault()?.Day ?? _month;
        Render();
    }

    private void Render()
    {
        if (_report is null) return;

        DaysPanel.Children.Clear();
        if (_report.Days.Count == 0)
            DaysPanel.Children.Add(new TextBlock { Text = "Aucune entrée ce mois-ci.", Foreground = Muted });
        foreach (var d in _report.Days)
        {
            var day = d.Day;
            var b = new Button
            {
                Margin = new Avalonia.Thickness(0, 0, 6, 6),
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = day.ToString("ddd dd", Fr), FontWeight = FontWeight.SemiBold },
                        new TextBlock { Text = MainWindow.FormatDuration(TimeSpan.FromMinutes(d.TotalMinutes)), FontSize = 11, Foreground = Muted },
                    },
                },
                BorderBrush = day == _selected ? Accent : null,
                BorderThickness = new Avalonia.Thickness(day == _selected ? 2 : 0),
            };
            b.Click += (_, _) => { _selected = day; Render(); };
            DaysPanel.Children.Add(b);
        }

        var sel = _report.Days.FirstOrDefault(x => x.Day == _selected);
        DayTitle.Text = Fr.TextInfo.ToTitleCase(_selected.ToString("dddd d MMMM", Fr))
            + (sel is null ? "" : $" — {MainWindow.FormatDuration(TimeSpan.FromMinutes(sel.TotalMinutes))}"
               + (sel.BusyMinutes < sel.TotalMinutes ? $" (dont multitâche ; occupé {MainWindow.FormatDuration(TimeSpan.FromMinutes(sel.BusyMinutes))})" : ""));
        EntriesPanel.Children.Clear();
        if (sel is null)
            EntriesPanel.Children.Add(new TextBlock { Text = "Rien ce jour-là.", Foreground = Muted });
        else
            foreach (var x in sel.Entries.OrderBy(x => x.Start))
                EntriesPanel.Children.Add(new TextBlock
                {
                    Text = $"{x.Start:HH:mm} – {x.End:HH:mm}  ·  {x.Project}  ({MainWindow.FormatDuration(x.End - x.Start)})"
                           + (x.Pending ? "  ⏳ en attente" : ""),
                    Foreground = x.Pending ? Warn : Txt,
                    TextWrapping = TextWrapping.Wrap,
                });

        ProjectsPanel.Children.Clear();
        if (_report.Projects.Count == 0)
            ProjectsPanel.Children.Add(new TextBlock { Text = "—", Foreground = Muted });
        var max = Math.Max(1, _report.Projects.Select(p => p.LongestMinutes).DefaultIfEmpty(1).Max());
        foreach (var p in _report.Projects)
        {
            var panel = new StackPanel { Spacing = 2 };
            panel.Children.Add(new TextBlock
            {
                Text = $"{p.Project} — {MainWindow.FormatDuration(TimeSpan.FromMinutes(p.LongestMinutes))} d'affilée",
                Foreground = Txt, FontWeight = FontWeight.SemiBold,
            });
            panel.Children.Add(new Border
            {
                Height = 6, CornerRadius = new Avalonia.CornerRadius(3), Background = Accent,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                Width = Math.Max(4, 480.0 * p.LongestMinutes / max),
            });
            panel.Children.Add(new TextBlock
            {
                Text = (p.LongestStart is { } s && p.LongestEnd is { } e ? $"{s.ToString("ddd dd HH:mm", Fr)} → {e.ToString("ddd dd HH:mm", Fr)} · " : "")
                       + $"total {MainWindow.FormatDuration(TimeSpan.FromMinutes(p.TotalMinutes))} · {p.Sessions} session(s)",
                Foreground = Muted, FontSize = 11,
            });
            ProjectsPanel.Children.Add(panel);
        }
    }
}
