using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DesktopPilot.Core.Memory;

namespace DesktopPilot.App.UI;

public partial class MemoryViewerWindow : Window
{
    private readonly AppMemoryStore _memory;
    private string? _currentApp;

    public MemoryViewerWindow(AppMemoryStore memory)
    {
        _memory = memory;
        InitializeComponent();
        RefreshApps();
    }

    private void RefreshApps(string? selectApp = null)
    {
        var apps = _memory.ListApps();
        AppsList.ItemsSource = apps;
        if (!string.IsNullOrWhiteSpace(selectApp))
        {
            var match = apps.FirstOrDefault(a => a.Equals(selectApp, StringComparison.OrdinalIgnoreCase));
            if (match is not null) AppsList.SelectedItem = match;
        }
        else if (apps.Count > 0 && AppsList.SelectedItem is null)
        {
            AppsList.SelectedIndex = 0;
        }
    }

    private void RefreshWorkflows(string app, string? selectWorkflow = null)
    {
        _currentApp = app;
        SelectedAppTitle.Text = $"{app.ToUpperInvariant()} — Workflows";
        var sections = _memory.GetSections(app);
        WorkflowsList.ItemsSource = sections.Select(s => $"[{s.Provenance}] {s.WorkflowName} (v{s.AppVersion} · {s.LastVerifiedDate})").ToList();
        WorkflowsList.Tag = sections;

        if (sections.Count == 0)
        {
            ClearEditor();
            return;
        }

        int idx = 0;
        if (!string.IsNullOrWhiteSpace(selectWorkflow))
        {
            for (int i = 0; i < sections.Count; i++)
            {
                if (sections[i].WorkflowName.Equals(selectWorkflow, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
        }
        WorkflowsList.SelectedIndex = idx;
    }

    private void AppsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AppsList.SelectedItem is string app)
            RefreshWorkflows(app);
    }

    private void WorkflowsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WorkflowsList.Tag is not IReadOnlyList<AppMemorySection> sections) return;
        int idx = WorkflowsList.SelectedIndex;
        if (idx < 0 || idx >= sections.Count) return;

        var sec = sections[idx];
        WorkflowNameBox.Text = sec.WorkflowName;
        VersionBox.Text = sec.AppVersion;
        BodyBox.Text = sec.Body;
        foreach (ComboBoxItem item in ProvenanceBox.Items)
        {
            if (string.Equals(item.Content?.ToString(), sec.Provenance.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                ProvenanceBox.SelectedItem = item;
                break;
            }
        }
        SetStatus($"Loaded '{sec.WorkflowName}'.", isError: false);
    }

    private void AddAppBtn_Click(object sender, RoutedEventArgs e)
    {
        var name = NewAppBox.Text.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(name)) return;
        NewAppBox.Clear();
        _currentApp = name;
        SelectedAppTitle.Text = $"{name.ToUpperInvariant()} — Workflows";
        ClearEditor();
        WorkflowNameBox.Focus();
        SetStatus($"Enter a workflow for '{name}' and click Save.", isError: false);
    }

    private void NewWorkflowBtn_Click(object sender, RoutedEventArgs e)
    {
        WorkflowsList.SelectedIndex = -1;
        ClearEditor();
        WorkflowNameBox.Focus();
        SetStatus("Creating new workflow.", isError: false);
    }

    private void SaveBtn_Click(object sender, RoutedEventArgs e)
    {
        var app = _currentApp ?? (AppsList.SelectedItem as string);
        var wf = WorkflowNameBox.Text.Trim();
        var body = BodyBox.Text.Trim();
        var ver = string.IsNullOrWhiteSpace(VersionBox.Text) ? "Win11" : VersionBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(app) || string.IsNullOrWhiteSpace(wf) || string.IsNullOrWhiteSpace(body))
        {
            SetStatus("App, workflow name, and body are required.", isError: true);
            return;
        }

        var provText = (ProvenanceBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "VerifiedPc";
        if (!Enum.TryParse<MemoryProvenance>(provText, out var prov)) prov = MemoryProvenance.VerifiedPc;

        try
        {
            _memory.SaveSection(app, new AppMemorySection(wf, prov, ver, DateTime.UtcNow.ToString("yyyy-MM-dd"), null, body));
            RefreshApps(app);
            RefreshWorkflows(app, wf);
            SetStatus($"Saved '{wf}' for '{app}'.", isError: false);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
        }
    }

    private void DeleteBtn_Click(object sender, RoutedEventArgs e)
    {
        var app = _currentApp ?? (AppsList.SelectedItem as string);
        var wf = WorkflowNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(app) || string.IsNullOrWhiteSpace(wf)) return;

        if (_memory.DeleteSection(app, wf))
        {
            RefreshWorkflows(app);
            SetStatus($"Deleted '{wf}' from '{app}'.", isError: false);
        }
    }

    private void ClearEditor()
    {
        WorkflowNameBox.Text = "";
        VersionBox.Text = "Win11";
        BodyBox.Text = "";
        ProvenanceBox.SelectedIndex = 0;
    }

    private void SetStatus(string msg, bool isError)
    {
        StatusText.Text = msg;
        StatusText.Foreground = new SolidColorBrush(isError
            ? System.Windows.Media.Color.FromRgb(248, 113, 113)
            : System.Windows.Media.Color.FromRgb(148, 163, 184));
    }
}
