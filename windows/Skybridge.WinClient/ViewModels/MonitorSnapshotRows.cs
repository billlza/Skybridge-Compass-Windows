using System.Collections.ObjectModel;
using System.ComponentModel;
using Skybridge.WinClient.Services;

namespace Skybridge.WinClient.ViewModels;

public abstract class MonitorSnapshotRow<T>(T sample, string key) : INotifyPropertyChanged where T : class
{
    public string Key { get; } = key;
    protected T Sample { get; private set; } = sample;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update(T next)
    {
        if (EqualityComparer<T>.Default.Equals(Sample, next)) return;
        T previous = Sample;
        Sample = next;
        PublishChanges(previous, next);
    }

    protected abstract void PublishChanges(T previous, T next);
    protected void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected void NotifyChange(string before, string after, string name)
    {
        if (before != after) Notify(name);
    }
}

public sealed class SystemMonitorMetricView(SystemMonitorMetric metric) : MonitorSnapshotRow<SystemMonitorMetric>(metric, metric.Label)
{
    public string Label => Key;
    public string Value => Sample.Value;
    public string Detail => Sample.Detail;
    public string Caption => CaptionOf(Sample);
    public string ValueAutomationId => "Skybridge.Monitor.Value." + Key;
    public string CaptionAutomationId => "Skybridge.Monitor.Source." + Key;
    public static SystemMonitorMetricView FromMetric(SystemMonitorMetric metric) => new(metric);
    internal void RefreshVisibility() => Notify(nameof(Label));

    private static string CaptionOf(SystemMonitorMetric metric) => metric.Caption ?? metric.Label switch
    {
        "Memory" => "System physical memory", "Disk" => "Storage", "Bandwidth" => "Live traffic", _ => metric.Label
    };

    protected override void PublishChanges(SystemMonitorMetric previous, SystemMonitorMetric next)
    {
        NotifyChange(previous.Value, next.Value, nameof(Value));
        NotifyChange(previous.Detail, next.Detail, nameof(Detail));
        NotifyChange(CaptionOf(previous), CaptionOf(next), nameof(Caption));
    }
}

public sealed class SystemMonitorIndicatorView(SystemMonitorIndicator indicator) : MonitorSnapshotRow<SystemMonitorIndicator>(indicator, indicator.Label)
{
    public string Label => Key;
    public string State => Sample.State;
    public string StateAutomationId => "Skybridge.Monitor.State." + Key;
    public string Detail => Sample.Detail;
    public static SystemMonitorIndicatorView FromIndicator(SystemMonitorIndicator indicator) => new(indicator);

    protected override void PublishChanges(SystemMonitorIndicator previous, SystemMonitorIndicator next)
    {
        NotifyChange(previous.State, next.State, nameof(State));
        NotifyChange(previous.Detail, next.Detail, nameof(Detail));
    }
}

public sealed class SystemMonitorInsightView(SystemMonitorInsight insight) : MonitorSnapshotRow<SystemMonitorInsight>(insight, insight.Title)
{
    public string Title => Key;
    public string Value => Sample.Value;
    public string Caption => Sample.Caption;
    public static SystemMonitorInsightView FromInsight(SystemMonitorInsight insight) => new(insight);

    protected override void PublishChanges(SystemMonitorInsight previous, SystemMonitorInsight next)
    {
        NotifyChange(previous.Value, next.Value, nameof(Value));
        NotifyChange(previous.Caption, next.Caption, nameof(Caption));
    }
}

internal static class MonitorSnapshotRows
{
    // A manual refresh, a dashboard read and the polling worker can all finish
    // after a command. Keep measured values but publish the current control rows.
    internal static SystemMonitorWorkspaceSnapshot ReconcileControls(
        ISystemMonitorWorkspaceClient client, SystemMonitorWorkspaceSnapshot snapshot)
    {
        if (client is not ISystemMonitorControlSource source) return snapshot;
        var controls = source.ReadControls();
        if (snapshot.Indicators.Contains(controls.Monitoring) && snapshot.Indicators.Contains(controls.Advanced)
            && snapshot.Details.Contains(controls.Detail)) return snapshot;
        return snapshot with
        {
            Indicators = snapshot.Indicators.Select(row => row.Label switch
            {
                "Monitoring" => controls.Monitoring,
                "Advanced" => controls.Advanced,
                _ => row
            }).ToArray(),
            Details = snapshot.Details.Select(row => row.Label == "Advanced" ? controls.Detail : row).ToArray()
        };
    }

    internal static void PublishControls(ISystemMonitorWorkspaceClient client,
        ObservableCollection<SystemMonitorIndicatorView> indicators,
        ObservableCollection<SystemMonitorMetricView> details)
    {
        if (client is not ISystemMonitorControlSource source) return;
        var controls = source.ReadControls();
        // A command can precede the first full snapshot. Only create the rows
        // the provider already knows, without synthesizing hardware readings.
        foreach (var control in new[] { controls.Monitoring, controls.Advanced })
        {
            var row = indicators.SingleOrDefault(item => item.Label == control.Label);
            if (row == null) indicators.Add(SystemMonitorIndicatorView.FromIndicator(control));
            else row.Update(control);
        }
        var detail = details.SingleOrDefault(item => item.Label == controls.Detail.Label);
        if (detail == null) details.Add(SystemMonitorMetricView.FromMetric(controls.Detail));
        else detail.Update(controls.Detail);
    }

    // Keep WinUI containers and registered glass surfaces alive while a rate changes.
    internal static void Apply<T, TRow>(ObservableCollection<TRow> target, IReadOnlyList<T> samples,
        Func<T, string> keyOf, Func<T, TRow> create) where T : class where TRow : MonitorSnapshotRow<T>
    {
        for (int i = 0; i < samples.Count; i++)
        {
            var sample = samples[i];
            if (i == target.Count) target.Add(create(sample));
            else if (target[i].Key != keyOf(sample)) target[i] = create(sample);
            else target[i].Update(sample);
        }
        while (target.Count > samples.Count) target.RemoveAt(target.Count - 1);
    }
}
