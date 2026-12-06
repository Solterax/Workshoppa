using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Configuration;
using LLib.ImGui;
using Workshoppa.GameData;

namespace Workshoppa;

internal sealed class Configuration : IPluginConfiguration
{
    internal const int DefaultAutomaticBatchSize = 20;
    internal const int MaximumAutomaticBatchSize = 99999;

    public int Version { get; set; } = 1;

    public CurrentItem? CurrentlyCraftedItem { get; set; }
    public List<QueuedItem> ItemQueue { get; set; } = new();
    internal IEnumerable<QueuedItem> RunnableQueue => ItemQueue.Where(item => item.IsRunnable);
    public bool EnableRepairKitCalculator { get; set; } = true;
    public bool EnableCeruleumTankCalculator { get; set; } = true;
    public bool NotifyOnQueueCompletionInBackground { get; set; }
    public bool UseWorkshoppaDesktopPopup { get; set; }
    public bool AutomateRetainers { get; set; }
    public bool TravelToMaterialVendors { get; set; }
    public int AutomaticBatchSize { get; set; } = DefaultAutomaticBatchSize;
    public string MaterialsRetainer { get; set; } = string.Empty;
    public string SubmarinePartsRetainer { get; set; } = string.Empty;
    public Dictionary<ulong, RetainerPreferences> RetainersByCharacter { get; set; } = new();
    public ulong PendingWorkshopStorageFor { get; set; }
    public ulong PendingCraftingOperationsFor { get; set; }
    public List<Preset> Presets { get; set; } = new();
    public Dictionary<uint, CraftTimingStats> CraftTimes { get; set; } = new();
    public TravelTimingStats ToRetainerTravel { get; set; } = new();
    public TravelTimingStats FromRetainerTravel { get; set; } = new();

    public WindowConfig MainWindowConfig { get; } = new();
    public WindowConfig ConfigWindowConfig { get; } = new();

    internal (string[] Materials, string[] SubmarineParts) GetRetainerNames(ulong contentId)
    {
        if (RetainersByCharacter.TryGetValue(contentId, out var preferences))
            return (EnabledRetainerNames(preferences.Materials), EnabledRetainerNames(preferences.SubmarineParts));

        return (ReadRetainerNames(MaterialsRetainer), ReadRetainerNames(SubmarinePartsRetainer));
    }

    private static string[] EnabledRetainerNames(IEnumerable<RetainerPreference> preferences) =>
        preferences.Where(retainer => retainer.Enabled).Select(retainer => retainer.Name).ToArray();

    private static string[] ReadRetainerNames(string? names) =>
        names?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];

    internal uint? TakeNextQueuedItem()
    {
        for (int index = 0; index < ItemQueue.Count;)
        {
            var item = ItemQueue[index];
            if (item.IsPaused)
            {
                index++;
                continue;
            }

            if (!item.IsRunnable)
            {
                ItemQueue.RemoveAt(index);
                continue;
            }

            if (--item.Quantity == 0)
                ItemQueue.RemoveAt(index);
            return item.WorkshopItemId;
        }

        return null;
    }

    internal bool CompleteAutomaticCraft(CurrentItem current)
    {
        var row = current.QueueBatchId is { } id
            ? ItemQueue.FirstOrDefault(item => item.BatchId == id)
            : null;
        if (row == null)
            return true;

        int remaining = row.IsRunnable ? row.AutomaticBatchRemaining.GetValueOrDefault() - 1 : 0;
        row.AutomaticBatchRemaining = remaining > 0 ? remaining : null;
        return remaining <= 0;
    }

    internal int CraftBatchSize => Math.Clamp(AutomaticBatchSize, 1, MaximumAutomaticBatchSize);

    internal int GetAutomaticBatchQuantity(QueuedItem row) =>
        Math.Min(row.Quantity, row.AutomaticBatchRemaining ?? CraftBatchSize);

    internal long CountPlannedStorageTrips()
    {
        var current = CurrentlyCraftedItem;
        var legacyCurrentRow = current is { QueueBatchId: null } ? RunnableQueue.FirstOrDefault() : null;
        long trips = current == null ? 0 : 1;
        int batchSize = CraftBatchSize;
        foreach (var row in ItemQueue)
        {
            int remaining = row.Quantity;
            if (remaining <= 0)
                continue;

            bool sharesCurrentBatch = row.IsRunnable && current != null &&
                (current.QueueBatchId is { } id ? row.BatchId == id
                    : ReferenceEquals(row, legacyCurrentRow) && row.WorkshopItemId == current.WorkshopItemId);
            if (sharesCurrentBatch)
                remaining -= Math.Min(remaining, Math.Max(0, (row.AutomaticBatchRemaining ?? batchSize) - 1));
            else if (current == null && row.IsRunnable && row.AutomaticBatchRemaining is > 0)
            {
                remaining -= GetAutomaticBatchQuantity(row);
                trips++;
            }

            trips += ((long)remaining + batchSize - 1) / batchSize;
        }
        return trips;
    }

    internal sealed class QueuedItem
    {
        public Guid? BatchId { get; set; }
        public int? AutomaticBatchRemaining { get; set; }
        public uint WorkshopItemId { get; set; }
        public int Quantity { get; set; }
        public bool IsPaused { get; set; }
        internal bool IsRunnable => !IsPaused && Quantity > 0;
    }

    internal sealed class CurrentItem
    {
        public uint WorkshopItemId { get; set; }
        public bool StartedCrafting { get; set; }
        public Guid? QueueBatchId { get; set; }
        public double? ActiveCraftSeconds { get; set; }
        public bool CraftTimerRunning { get; set; }
        public bool IncludesPhaseTiming { get; set; }

        public uint PhasesComplete { get; set; }
        public List<PhaseItem> ContributedItemsInCurrentPhase { get; set; } = new();

        public bool UpdateFromCraftState(CraftState craftState)
        {
            bool changed = false;
            if (PhasesComplete != craftState.StepsComplete)
            {
                PhasesComplete = craftState.StepsComplete;
                changed = true;
            }

            if (ContributedItemsInCurrentPhase.Count != craftState.Items.Count)
            {
                ContributedItemsInCurrentPhase = craftState.Items.Select(x => new PhaseItem
                {
                    ItemId = x.ItemId,
                    QuantityComplete = x.QuantityComplete,
                }).ToList();
                changed = true;
            }
            else
            {
                for (int i = 0; i < ContributedItemsInCurrentPhase.Count; ++i)
                {
                    var contributedItem = ContributedItemsInCurrentPhase[i];
                    var craftItem = craftState.Items[i];
                    if (contributedItem.ItemId != craftItem.ItemId)
                    {
                        contributedItem.ItemId = craftItem.ItemId;
                        changed = true;
                    }

                    if (contributedItem.QuantityComplete != craftItem.QuantityComplete)
                    {
                        contributedItem.QuantityComplete = craftItem.QuantityComplete;
                        changed = true;
                    }
                }
            }

            return changed;
        }
    }

    internal sealed class CraftTimingStats
    {
        private const int RecentSampleLimit = 100;

        public long CompletedCrafts { get; set; }
        public double TotalActiveSeconds { get; set; }
        public List<double> RecentActiveSeconds { get; set; } = [];
        public int RecentSamplesWithPhaseTiming { get; set; }

        internal void Record(double seconds)
        {
            CompletedCrafts++;
            TotalActiveSeconds += seconds;
            RecentActiveSeconds ??= [];
            RecentActiveSeconds.Add(seconds);
            int excess = RecentActiveSeconds.Count - RecentSampleLimit;
            if (excess > 0)
                RecentActiveSeconds.RemoveRange(0, excess);
            RecentSamplesWithPhaseTiming = Math.Min(RecentActiveSeconds.Count, RecentSamplesWithPhaseTiming + 1);
        }

        internal (double Average, long Samples)? GetEstimate(int phaseCount)
        {
            double legacyAdjustment = CraftTiming.EstimatedLegacyPhaseSeconds(phaseCount);
            if (RecentActiveSeconds is { Count: > 0 } recent)
            {
                int legacySamples = recent.Count - Math.Clamp(RecentSamplesWithPhaseTiming, 0, recent.Count);
                return ((recent.Sum() + legacySamples * legacyAdjustment) / recent.Count, recent.Count);
            }

            if (CompletedCrafts > 0 && double.IsFinite(TotalActiveSeconds) && TotalActiveSeconds > 0)
                return (TotalActiveSeconds / CompletedCrafts + legacyAdjustment, CompletedCrafts);

            return null;
        }
    }

    internal sealed class TravelTimingStats
    {
        public long Trips { get; set; }
        public double TotalSeconds { get; set; }
        internal double? AverageSeconds => Trips > 0 && double.IsFinite(TotalSeconds) && TotalSeconds > 0
            ? TotalSeconds / Trips
            : null;
    }

    internal sealed class PhaseItem
    {
        public uint ItemId { get; set; }
        public uint QuantityComplete { get; set; }
    }

    internal sealed class Preset
    {
        public required Guid Id { get; set; }
        public required string Name { get; set; }
        public List<QueuedItem> ItemQueue { get; set; } = new();
    }
}
