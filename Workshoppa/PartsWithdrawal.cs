using System;
using System.Collections.Generic;
using System.Linq;
using Workshoppa.GameData;

namespace Workshoppa;

internal sealed class PartsWithdrawal(IReadOnlyList<Ingredient> requested)
{
    private readonly Dictionary<uint, int> _withdrawn = new();
    private readonly Dictionary<uint, int> _inBags = new();

    public IReadOnlyList<Ingredient> Targets => requested;
    public bool IsComplete => Targets.All(item => _inBags.GetValueOrDefault(item.ItemId) >= item.TotalQuantity);

    public void RefreshInventory(Func<uint, int> countInInventory)
    {
        foreach (var item in Targets)
            _inBags[item.ItemId] = countInInventory(item.ItemId);
    }

    public void Record(IReadOnlyDictionary<uint, int> amounts)
    {
        foreach (var (itemId, amount) in amounts)
        {
            _withdrawn[itemId] = _withdrawn.GetValueOrDefault(itemId) + amount;
            _inBags[itemId] = _inBags.GetValueOrDefault(itemId) + amount;
        }
    }

    public Result[] GetReport() => Targets.Select(item =>
    {
        int inBags = _inBags.GetValueOrDefault(item.ItemId);
        return new Result(item.ItemId, item.Name, _withdrawn.GetValueOrDefault(item.ItemId), inBags,
            Math.Max(0, item.TotalQuantity - inBags));
    }).ToArray();

    internal sealed record Result(uint ItemId, string Name, int Withdrawn, int InBags, int Missing);
}
