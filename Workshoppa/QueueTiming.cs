using System;
using System.Collections.Generic;
using System.Linq;

namespace Workshoppa;

// Measure the gaps between timed crafts independently so a long deposit doesn't
// inflate every subsequent craft of the same type.
internal sealed class QueueTiming(Configuration config, TimeProvider? clock = null)
{
    internal enum Interval { Inventory, Batch, FinalStorage, ExtraTrip }

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private Interval? _interval;
    private long? _runStart;
    private long? _visitorStart;
    private double _visitorSeconds;
    private double _intervalStart;

    public double Elapsed => _runStart is { } start
        ? _clock.GetElapsedTime(start, _visitorStart ?? _clock.GetTimestamp()).TotalSeconds - _visitorSeconds
        : 0;

    public void StartRun() => _runStart ??= _clock.GetTimestamp();

    public void Stop()
    {
        _interval = null;
        _runStart = _visitorStart = null;
        _visitorSeconds = 0;
    }

    public void Suspend()
    {
        if (_runStart != null)
            _visitorStart ??= _clock.GetTimestamp();
    }

    public void Resume()
    {
        if (_visitorStart is { } start)
            _visitorSeconds += _clock.GetElapsedTime(start).TotalSeconds;
        _visitorStart = null;
    }

    public void Begin(Interval interval)
    {
        StartRun();
        _interval = interval;
        _intervalStart = Elapsed;
    }

    public void Complete()
    {
        if (_interval is not { } interval)
            return;

        double seconds = Elapsed - _intervalStart;
        _interval = null;
        if (seconds <= 0)
            return;

        var samples = Samples(interval);
        samples.Add(seconds);
        if (samples.Count > 100)
            samples.RemoveRange(0, samples.Count - 100);
    }

    private List<double> Samples(Interval interval) => interval switch
    {
        Interval.Inventory => config.InventoryCycleSeconds,
        Interval.Batch => config.BatchChangeSeconds,
        Interval.FinalStorage => config.FinalStorageSeconds,
        _ => config.ExtraTripSeconds,
    };

    // Initial estimates from observed inventory cycles and complete bell trips.
    private double Estimate(Interval interval) => Samples(interval) is { Count: > 0 } samples
        ? WeightedAverage(samples)
        : interval == Interval.Inventory ? 1.4 : 39.3;

    public double Remaining(bool pendingStorage, bool pendingInventory)
    {
        bool automatic = config.AutomateRetainers;
        long crafts = (automatic ? config.ItemQueue.Where(row => row.Quantity > 0) : config.RunnableQueue)
            .Sum(row => (long)row.Quantity) + (config.CurrentlyCraftedItem == null ? 0 : 1);
        long batches = automatic ? config.CountPlannedStorageTrips() : 0;
        // A batch boundary replaces the usual inventory cycle.
        long cycles = Math.Max(0, crafts - Math.Max(1, batches));
        double seconds = cycles * Estimate(Interval.Inventory);
        if (batches > 0)
            seconds += (batches - 1) * Estimate(Interval.Batch) + Estimate(Interval.FinalStorage);

        if (_interval is { } active)
            seconds += Math.Max(0, Estimate(active) - (Elapsed - _intervalStart));
        else if (pendingStorage && automatic)
            seconds += Estimate(crafts > 0 ? Interval.Batch : Interval.FinalStorage);
        else if (pendingInventory && crafts > 0)
            seconds += Estimate(Interval.Inventory);

        return seconds;
    }

    internal static double WeightedAverage(List<double> samples, int legacyCount = 0, double adjustment = 0)
    {
        double sum = 0;
        double weights = 0;
        for (int i = 0; i < samples.Count; i++)
        {
            double weight = i + 1;
            sum += weight * (samples[i] + (i < legacyCount ? adjustment : 0));
            weights += weight;
        }
        return sum / weights;
    }
}
