using Islewatch.Core.Contracts;
using Islewatch.Core.Events;

namespace Islewatch.Core.Hosting;

/// <summary>
/// Hosts background IIslandFeature instances with fault isolation and up to 3 automatic restarts (PRD §8.4).
/// One feature failing never takes down the island shell.
/// </summary>
public sealed class FeatureHost : IAsyncDisposable
{
    public const int MaxRestartsPerFeature = 3;

    private readonly IEventSink _sink;
    private readonly IIslandLogger _logger;
    private readonly List<FeatureEntry> _entries = [];
    private readonly CancellationTokenSource _cts = new();

    public FeatureHost(IEventSink sink, IIslandLogger logger)
    {
        _sink = sink;
        _logger = logger;
    }

    public IReadOnlyList<FeatureStatus> GetStatuses() =>
        _entries.Select(e => new FeatureStatus(e.Feature.Name, e.State, e.RestartCount)).ToList();

    public void Register(IIslandFeature feature)
    {
        ArgumentNullException.ThrowIfNull(feature);
        _entries.Add(new FeatureEntry(feature));
    }

    public void StartAll()
    {
        foreach (var entry in _entries)
        {
            entry.Runner = RunWithIsolationAsync(entry, _cts.Token);
        }
    }

    private async Task RunWithIsolationAsync(FeatureEntry entry, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                entry.State = FeatureRunState.Running;
                _logger.Info(entry.Feature.Name, "feature_start");
                await entry.Feature.StartAsync(_sink, ct).ConfigureAwait(false);
                entry.State = FeatureRunState.Stopped;
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                entry.State = FeatureRunState.Stopped;
                return;
            }
            catch (Exception ex)
            {
                entry.RestartCount++;
                _logger.Error(entry.Feature.Name, $"feature_fault_attempt_{entry.RestartCount}", ex);

                if (entry.RestartCount > MaxRestartsPerFeature)
                {
                    entry.State = FeatureRunState.Faulted;
                    _logger.Warn(entry.Feature.Name, "feature_disabled_after_max_restarts");
                    return;
                }

                entry.State = FeatureRunState.Restarting;
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * entry.RestartCount), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    entry.State = FeatureRunState.Stopped;
                    return;
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);

        foreach (var entry in _entries)
        {
            if (entry.Runner is not null)
            {
                try { await entry.Runner.ConfigureAwait(false); } catch { /* isolated */ }
            }
            try { await entry.Feature.DisposeAsync().ConfigureAwait(false); } catch { /* isolated */ }
        }

        _cts.Dispose();
    }

    private sealed class FeatureEntry(IIslandFeature feature)
    {
        public IIslandFeature Feature { get; } = feature;
        public FeatureRunState State { get; set; } = FeatureRunState.NotStarted;
        public int RestartCount { get; set; }
        public Task? Runner { get; set; }
    }
}

public enum FeatureRunState
{
    NotStarted,
    Running,
    Restarting,
    Stopped,
    Faulted
}

public sealed record FeatureStatus(string Name, FeatureRunState State, int RestartCount);
