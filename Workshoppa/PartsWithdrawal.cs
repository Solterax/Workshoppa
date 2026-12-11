using System.Collections.Generic;
using System.Linq;
using Workshoppa.GameData;

namespace Workshoppa;

internal sealed class PartsWithdrawal(IReadOnlyList<Ingredient> requested)
{
    private readonly Dictionary<uint, int> _withdrawn = new();

    public bool IsComplete => requested.All(item => Remaining(item) == 0);

    public void Record(IReadOnlyDictionary<uint, int> amounts)
    {
        foreach (var (itemId, amount) in amounts)
            _withdrawn[itemId] = _withdrawn.GetValueOrDefault(itemId) + amount;
    }

    public Ingredient[] GetRemaining() => requested.Where(item => Remaining(item) > 0)
        .Select(item => new Ingredient
        {
            ItemId = item.ItemId,
            Name = item.Name,
            IconId = item.IconId,
            Type = item.Type,
            TotalQuantity = Remaining(item),
        }).ToArray();

    public Result[] GetReport() => requested.Select(item => new Result(item.ItemId, item.Name, item.TotalQuantity - Remaining(item),
        Remaining(item))).ToArray();

    private int Remaining(Ingredient item) => item.TotalQuantity - _withdrawn.GetValueOrDefault(item.ItemId);

    internal sealed record Result(uint ItemId, string Name, int Withdrawn, int Missing);
}
