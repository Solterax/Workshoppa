using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Workshoppa.GameData;

internal static class ShoppingPlanExport
{
    public static string Serialize(IEnumerable<Ingredient> materials, Func<uint, uint> getNpcPrice)
    {
        // AutoShoppingTool's compact plan format uses these keys for the item list and its options.
        var entries = materials.Select(item => new
        {
            a = item.ItemId,
            b = (bool?)null,
            c = item.TotalQuantity,
            d = getNpcPrice(item.ItemId),
            e = 0,
            f = 0,
        }).ToArray();
        var empty = new Dictionary<string, object>();
        return JsonSerializer.Serialize(new
        {
            a = "Workshoppa materials",
            b = entries,
            c = Array.Empty<object>(),
            d = empty,
            e = empty,
            f = empty,
            f1 = empty,
            g = true,
            h = 6,
            j = false,
            k = false,
            l = empty,
            m = false,
            o = empty,
            p = false,
            q = false,
            r = false,
            s = 1000000,
            t = false,
            u = 1,
        });
    }
}
