using System;
using System.Collections.Generic;
using System.Linq;

namespace Workshoppa;

internal sealed class RetainerPreferences
{
    public List<RetainerPreference> Materials { get; set; } = [];
    public List<RetainerPreference> SubmarineParts { get; set; } = [];

    public static RetainerPreferences FromLegacy(IReadOnlyList<OwnedRetainer> roster,
        string[] materials, string[] submarineParts)
    {
        var byName = roster.ToDictionary(retainer => retainer.Name, StringComparer.OrdinalIgnoreCase);
        var baseOrder = materials.Concat(submarineParts)
            .Where(byName.ContainsKey)
            .Select(name => byName[name])
            .Concat(roster)
            .DistinctBy(retainer => retainer.Id)
            .ToArray();

        return new RetainerPreferences
        {
            Materials = CreateList(baseOrder, byName, materials),
            SubmarineParts = CreateList(baseOrder, byName, submarineParts),
        };
    }

    public bool Sync(IReadOnlyList<OwnedRetainer> roster) =>
        SyncList(Materials, roster) | SyncList(SubmarineParts, roster);

    private static List<RetainerPreference> CreateList(OwnedRetainer[] order,
        Dictionary<string, OwnedRetainer> byName, IEnumerable<string> enabledNames)
    {
        var enabled = new Queue<OwnedRetainer>(enabledNames.Where(byName.ContainsKey).Select(name => byName[name]));
        var enabledIds = enabled.Select(retainer => retainer.Id).ToHashSet();
        var list = new List<RetainerPreference>(order.Length);
        foreach (var retainer in order)
        {
            bool isEnabled = enabledIds.Contains(retainer.Id);
            list.Add(new RetainerPreference(isEnabled ? enabled.Dequeue() : retainer, isEnabled));
        }
        return list;
    }

    private static bool SyncList(List<RetainerPreference> list, IReadOnlyList<OwnedRetainer> roster)
    {
        var byId = roster.ToDictionary(retainer => retainer.Id);
        bool changed = list.RemoveAll(preference => !byId.ContainsKey(preference.Id)) > 0;
        foreach (var preference in list)
        {
            string name = byId[preference.Id].Name;
            if (preference.Name != name)
            {
                preference.Name = name;
                changed = true;
            }
            byId.Remove(preference.Id);
        }

        foreach (var retainer in roster)
        {
            if (!byId.ContainsKey(retainer.Id))
                continue;
            list.Add(new RetainerPreference(retainer, enabled: false));
            changed = true;
        }
        return changed;
    }
}

internal readonly record struct OwnedRetainer(ulong Id, string Name);

internal sealed class RetainerPreference
{
    public RetainerPreference() { }

    public RetainerPreference(OwnedRetainer retainer, bool enabled)
    {
        Id = retainer.Id;
        Name = retainer.Name;
        Enabled = enabled;
    }

    public ulong Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; }
}
