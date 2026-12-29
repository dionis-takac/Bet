using System.Collections.Concurrent;

namespace OddsWatcher.Services;

/// <summary>Stanje u memoriji za prikaz u interfejsu (poslednji ciklusi, log).</summary>
public class WatcherState
{
    readonly ConcurrentQueue<string> _log = new();
    readonly SemaphoreSlim _trigger = new(0, 1);

    public DateTime? LastCycleUtc { get; set; }
    /// <summary>Poslednja upisana strana kvota, i usred ciklusa (samo kad je stvarno bilo poziva).</summary>
    public DateTime? LastUpdateUtc { get; set; }
    public string LastCycleSummary { get; set; } = "Još nije bilo ciklusa.";
    public DateTime? NextCycleUtc { get; set; }
    public bool Running { get; set; }

    public IReadOnlyList<string> Log => _log.Reverse().ToList();

    public void Add(string line)
    {
        _log.Enqueue($"{DateTime.Now:dd.MM HH:mm:ss}  {line}");
        while (_log.Count > 200 && _log.TryDequeue(out _)) { }
    }

    /// <summary>Ručno pokretanje ciklusa iz interfejsa.</summary>
    public void TriggerNow()
    {
        if (_trigger.CurrentCount == 0) _trigger.Release();
    }

    public Task<bool> WaitForTriggerAsync(TimeSpan timeout, CancellationToken ct) => _trigger.WaitAsync(timeout, ct);
}
