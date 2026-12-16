using System;
using System.Collections.Generic;
using System.Linq;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Workshoppa.GameData;

internal sealed record VendorMenuRoute(bool Exchange, string[] Options)
{
    public static VendorMenuRoute? Find(ExcelModule excel, uint npcId, uint itemId)
    {
        if (itemId == 0 || !excel.GetSheet<ENpcBase>().TryGetRow(npcId, out var npc))
            return null;

        // Only follow handlers belonging to this NPC. A material may also be offered
        // for tokens on another page of the same menu, so prefer the gil shop.
        VendorMenuRoute? route = null;
        foreach (var handler in npc.ENpcData)
        {
            Visit(handler.RowId, [], 0);
            if (route is { Exchange: false })
                break;
        }

        return route;

        void Visit(uint id, string[] parents, int depth)
        {
            if (id == 0 || depth > 5 || route is { Exchange: false })
                return;

            if (excel.GetSheet<GilShop>().TryGetRow(id, out var gil))
            {
                if (excel.GetSubrowSheet<GilShopItem>().GetRowOrDefault(id) is { } rows &&
                    rows.Any(row => row.Item.RowId == itemId))
                    route = new(false, Append(parents, gil.Name.ExtractText()));
            }
            else if (excel.GetSheet<SpecialShop>().TryGetRow(id, out var exchange))
            {
                if (route == null && exchange.Item.Any(row => row.ReceiveItems.Any(i => i.Item.RowId == itemId)))
                    route = new(true, Append(parents, exchange.Name.ExtractText()));
            }
            else if (excel.GetSheet<PreHandler>().TryGetRow(id, out var pre))
                Visit(pre.Target.RowId, parents, depth + 1);
            else if (excel.GetSheet<TopicSelect>().TryGetRow(id, out var topic))
            {
                var path = Append(parents, topic.Name.ExtractText());
                foreach (var child in topic.Shop)
                    Visit(child.RowId, path, depth + 1);
            }
            else if (excel.GetSheet<CustomTalk>().TryGetRow(id, out var talk))
            {
                var path = Append(parents, talk.MainOption.ExtractText());
                if (talk.SpecialLinks.RowId != 0 &&
                    excel.GetSubrowSheet<CustomTalkNestHandlers>().GetRowOrDefault(talk.SpecialLinks.RowId) is { } links)
                    foreach (var link in links)
                        Visit(link.NestHandler.RowId, path, depth + 1);

                foreach (var arg in talk.Script)
                    if (arg.ScriptArg >> 16 is 4 or 27) // GilShop or SpecialShop
                        Visit(arg.ScriptArg, path, depth + 1);
            }
        }
    }

    private static string[] Append(string[] path, string name) =>
        string.IsNullOrWhiteSpace(name) ? path : [.. path, Normalize(name)];

    internal static string Normalize(string text) => string.Join(" ", text.Split((char[]?)null,
        StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.', '。');

    public int Choose(string[] entries)
    {
        // Some handlers skip the parent menu. Match the most specific visible option.
        for (int i = Options.Length - 1; i >= 0; --i)
        {
            int index = Array.FindIndex(entries, text => Options[i].Equals(text, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
                return index;
        }

        // Unnamed gil shops usually open directly.
        return !Exchange && Options.Length == 0
            ? Array.FindIndex(entries, text => text is "Purchase Items" or "Purchase Materials")
            : -1;
    }
}
