using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using LLib.GameUI;
using Lumina.Excel.Sheets;
using Workshoppa.GameData;

namespace Workshoppa;

partial class WorkshopPlugin
{
    private IGameObject? FindVendorNpc(VendorTrip trip) =>
        _objectTable.Where(obj => obj.ObjectKind == ObjectKind.EventNpc && obj.BaseId == trip.Vendor.NpcId && obj.IsTargetable)
            .MinBy(obj => Vector2.DistanceSquared(new(obj.Position.X, obj.Position.Z), new(trip.Marker.X, trip.Marker.Z)));

    private unsafe void UpdateVendorShopping(VendorTrip trip)
    {
        if (trip.Shopping == null)
        {
            if (IsVendorUiOpen() || _repairKitWindow.AutoBuyEnabled || _ceruleumTankWindow.AutoBuyEnabled ||
                FindVendorNpc(trip) is not { } npc || _objectTable.LocalPlayer is not { } player ||
                Vector3.DistanceSquared(player.Position, npc.Position) > 4.5f * 4.5f)
            {
                if (Stopwatch.GetElapsedTime(trip.ArrivedAt!.Value) > TimeSpan.FromSeconds(15))
                    FailVendorTravel($"Could not open {trip.Vendor.Name}'s shop. Check your distance and any open game menus.");
                return;
            }

            trip.Shopping = new VendorShopping(npc.GameObjectId,
                VendorMenuRoute.Find(_dataManager.Excel, trip.Vendor.NpcId, trip.ItemId));
            InteractWithTarget(npc);
            return;
        }

        var shopping = trip.Shopping;
        if (shopping.Closing)
        {
            CloseVendorShop(trip, shopping);
            return;
        }

        if (Stopwatch.GetElapsedTime(shopping.LastProgress) > TimeSpan.FromSeconds(15))
        {
            FinishVendorShopping(trip, shopping.Pending != null
                ? "The last purchase did not confirm."
                : shopping.UnknownPage != null ? "No matching shop option. The choices were logged."
                : "The shop did not open or respond.");
            return;
        }

        var addon = GetVisibleVendorShop(out bool exchange);
        if (addon == null)
        {
            if (shopping.AddonId != 0)
                FinishVendorShopping(trip, "The shop closed.");
            else if (GetVisibleInventoryCycleAddon("InclusionShop") != null ||
                     GetVisibleInventoryCycleAddon("ShopExchangeCurrency") != null ||
                     GetVisibleInventoryCycleAddon("GrandCompanyExchange") != null)
                FinishVendorShopping(trip, "This shop uses a purchase window that Workshoppa cannot automate.");
            else
                UpdateVendorDialog(trip, shopping);
            return;
        }

        if (!LAddon.IsAddonReady(addon))
            return;

        if (shopping.AddonId == 0)
        {
            if (shopping.Route is { } route && route.Exchange != exchange)
            {
                FinishVendorShopping(trip, "A different type of shop opened. No purchase was made.");
                return;
            }

            shopping.UnknownPage = null;
            shopping.AddonId = addon->Id;
            shopping.IsExchange = exchange;
            shopping.LastProgress = Stopwatch.GetTimestamp();
        }
        else if (shopping.AddonId != addon->Id || shopping.IsExchange != exchange)
        {
            FinishVendorShopping(trip, "The open shop changed.");
            return;
        }

        if (shopping.Pending is { } pending)
        {
            UpdatePendingVendorPurchase(shopping, pending, addon);
            return;
        }

        if (HasVendorPurchasePrompt() || !RetainerTransfer.PlayerInventoryReady ||
            Environment.TickCount64 < shopping.NextPurchaseAt)
            return;

        var targets = _mainWindow.GetMaterialList().ToDictionary(item => item.ItemId, item => item.TotalQuantity);
        bool frameShop = exchange && trip.ViaFreeCompany;
        if (frameShop && !FrameExchangeReady(addon))
            return;

        VendorPurchase? purchase = frameShop ? FindFramePurchase(targets, shopping)
            : exchange ? FindExchangePurchase(targets) : FindGilPurchase(addon, targets);
        if (purchase == null)
        {
            if (frameShop || IsVendorShopReady(addon, exchange))
            {
                RememberVendorStock(trip, addon, exchange);
                shopping.Closing = true;
                shopping.LastProgress = Stopwatch.GetTimestamp();
            }
            return;
        }

        shopping.Pending = purchase;
        shopping.LastProgress = Stopwatch.GetTimestamp();
        var values = stackalloc AtkValue[]
        {
            new() { Type = AtkValueType.Int, Int = 0 },
            new() { Type = AtkValueType.Int, Int = purchase.Row },
            new() { Type = AtkValueType.Int, Int = purchase.Transactions },
            default,
        };
        addon->FireCallback(exchange ? 3u : 4u, values, exchange);
    }

    private unsafe AtkUnitBase* GetVisibleVendorShop(out bool exchange)
    {
        var addon = GetVisibleInventoryCycleAddon("ShopExchangeItem");
        exchange = addon != null;
        return exchange ? addon : GetVisibleInventoryCycleAddon("Shop");
    }

    private unsafe bool HasVendorPurchasePrompt() =>
        GetVisibleInventoryCycleAddon("SelectYesno") != null ||
        GetVisibleInventoryCycleAddon("ShopExchangeItemDialog") != null ||
        GetVisibleInventoryCycleAddon("SelectOk") != null;

    private unsafe bool IsVendorUiOpen() => _condition[ConditionFlag.OccupiedInEvent] ||
        GetVisibleVendorShop(out _) != null || HasVendorPurchasePrompt() ||
        GetVisibleInventoryCycleAddon("SelectString") != null ||
        GetVisibleInventoryCycleAddon("SelectIconString") != null ||
        GetVisibleInventoryCycleAddon("Talk") != null ||
        GetVisibleInventoryCycleAddon("InclusionShop") != null ||
        GetVisibleInventoryCycleAddon("ShopExchangeCurrency") != null ||
        GetVisibleInventoryCycleAddon("GrandCompanyExchange") != null;

    private unsafe void CloseVendorShop(VendorTrip trip, VendorShopping shopping)
    {
        if (Stopwatch.GetElapsedTime(shopping.LastProgress) > TimeSpan.FromSeconds(10))
        {
            FinishVendorShopping(trip, "The NPC shop did not close.");
            return;
        }

        if (HasVendorPurchasePrompt())
            return;

        var addon = GetVisibleVendorShop(out bool exchange);
        if (addon != null)
        {
            if (addon->Id != shopping.AddonId || exchange != shopping.IsExchange)
            {
                FinishVendorShopping(trip, "The open shop changed.");
                return;
            }

            if (shopping.CloseSent || !LAddon.IsAddonReady(addon))
                return;

            if (exchange)
                addon->FireCallbackInt(-1);
            else
            {
                var handler = GetGilShop(addon);
                var agent = AgentShop.Instance();
                if (handler == null || agent == null || handler->StartingBuy || handler->WaitingForTransactionToFinish)
                    return;

                handler->CancelInteraction();
                var cancel = new AtkValue { Type = AtkValueType.Int, Int = -1 };
                AtkValue result = default;
                agent->ReceiveEvent(&result, &cancel, 1, 0);
            }
            shopping.CloseSent = true;
            return;
        }

        if (IsVendorUiOpen())
        {
            shopping.UiClearAt = null;
            UpdateVendorDialog(trip, shopping);
            return;
        }

        // A parent menu may return a few frames after the shop disappears.
        shopping.UiClearAt ??= Environment.TickCount64 + 500;
        if (Environment.TickCount64 >= shopping.UiClearAt)
            FinishVendorShopping(trip);
    }

    private unsafe void RememberVendorStock(VendorTrip trip, AtkUnitBase* addon, bool exchange)
    {
        if (_vendorBuyingRun is not { } run)
            return;

        if (exchange)
        {
            foreach (var item in AgentShop.Instance()->ItemReceiveSpan)
                run.CheckedItems.Add((item.ItemId, VendorPurchaseLocation(item.ItemId, trip.Vendor.NpcId)));
        }
        else
        {
            var shop = GetGilShop(addon);
            var items = shop->Items;
            var visible = shop->VisibleItems;
            for (int i = 0; i < Math.Min(shop->VisibleItemsCount, visible.Length); i++)
            {
                int index = visible[i];
                if (index >= 0 && index < items.Length && index < shop->ItemsCount)
                {
                    uint itemId = items[index].ItemId;
                    run.CheckedItems.Add((itemId, VendorPurchaseLocation(itemId, trip.Vendor.NpcId)));
                }
            }
        }
    }

    private static unsafe ShopEventHandler* GetGilShop(AtkUnitBase* addon)
    {
        var proxy = ShopEventHandler.AgentProxy.Instance();
        return proxy != null && proxy->AddonId == addon->Id ? proxy->Handler : null;
    }

    private static unsafe bool IsVendorShopReady(AtkUnitBase* addon, bool exchange)
    {
        if (exchange)
        {
            var agent = AgentShop.Instance();
            if (agent == null || !agent->IsAgentActive() || !agent->IsAddonReady() ||
                agent->ItemReceiveCount is <= 0 or > 1000 || agent->ItemCostCount is <= 0 or > 3000)
                return false;

            foreach (var cost in agent->ItemCostSpan)
                if (cost.ItemId != 0 && cost.ItemCount > 0)
                    return true;
            return false;
        }

        var shop = GetGilShop(addon);
        return shop != null && shop->CurrentMode == 1 && shop->VisibleItemsCount > 0 &&
               !shop->StartingBuy && !shop->WaitingForTransactionToFinish;
    }

    private unsafe VendorPurchase? FindGilPurchase(AtkUnitBase* addon, Dictionary<uint, int> targets)
    {
        if (!IsVendorShopReady(addon, exchange: false))
            return null;

        var shop = GetGilShop(addon);
        var inventory = InventoryManager.Instance();
        if (inventory == null)
            return null;

        var items = shop->Items;
        var visible = shop->VisibleItems;
        for (int row = 0; row < Math.Min(shop->VisibleItemsCount, visible.Length); row++)
        {
            int index = visible[row];
            if (index < 0 || index >= items.Length || index >= shop->ItemsCount)
                continue;

            ref var item = ref items[index];
            if (item.PriceBuy <= 0 || item.IsHQ)
                continue;

            int amount = GetVendorPurchaseCount(targets, item.ItemId, 1, inventory->GetGil() / (long)item.PriceBuy,
                out int inBags);
            if (amount > 0)
                return new VendorPurchase(row, item.ItemId, inBags, amount, 1);
        }

        return null;
    }

    private static unsafe bool FrameExchangeReady(AtkUnitBase* addon)
    {
        var agent = AgentShop.Instance();
        return agent != null && agent->GetAddonId() == addon->Id && agent->ItemReceiveCount is > 0 and <= 1000 &&
               agent->ItemReceiveSpan.Length > 0 && IsSubmersibleFrame(agent->ItemReceiveSpan[0].ItemId);
    }

    private unsafe VendorPurchase? FindFramePurchase(Dictionary<uint, int> targets, VendorShopping shopping)
    {
        // The supplier trades one matching submarine part for one frame. Use the
        // published shop prices and the visible reward IDs to resolve the actual row.
        var prices = shopping.FramePrices ??= GetFramePrices();
        var rows = AgentShop.Instance()->ItemReceiveSpan;
        for (int row = 0; row < rows.Length; row++)
        {
            uint frame = rows[row].ItemId;
            if (!targets.ContainsKey(frame) || !prices.TryGetValue(frame, out uint part))
                continue;

            var inventory = InventoryManager.Instance();
            if (inventory == null)
                return null;
            int available = inventory->GetInventoryItemCount(part, false, false, false);
            int spare = Math.Max(0, available - targets.GetValueOrDefault(part));
            int amount = GetVendorPurchaseCount(targets, frame, 1, Math.Min(1, spare), out int inBags);
            if (amount > 0)
                return new VendorPurchase(row, frame, inBags, 1, 1) { PaymentPart = part, PartsBefore = available };
            if (spare == 0 && RetainerTransfer.CountInInventory(frame) < targets[frame] &&
                shopping.ReportedFrameShortages.Add(frame))
                _chatGui.Print($"[Workshoppa] Need spare {_dataManager.GetExcelSheet<Item>().GetRow(part).Name.ExtractText()} in your bags to exchange for frames.");
        }
        return null;
    }

    private Dictionary<uint, uint> GetFramePrices()
    {
        var prices = new Dictionary<uint, uint>();
        foreach (var row in _dataManager.GetExcelSheet<SpecialShop>().GetRow(1769994).Item)
        {
            var rewards = row.ReceiveItems.Where(x => x.Item.RowId != 0).ToArray();
            var costs = row.ItemCosts.Where(x => x.ItemCost.RowId != 0).ToArray();
            if (rewards.Length == 1 && IsSubmersibleFrame(rewards[0].Item.RowId) &&
                costs.Length == 1 && costs[0].CurrencyCost == 1)
                prices[rewards[0].Item.RowId] = costs[0].ItemCost.RowId;
        }
        return prices;
    }

    private unsafe VendorPurchase? FindExchangePurchase(Dictionary<uint, int> targets)
    {
        var agent = AgentShop.Instance();
        if (agent == null || !agent->IsAgentActive() || !agent->IsAddonReady() ||
            agent->ItemReceiveCount is <= 0 or > 1000)
            return null;

        var receives = agent->ItemReceiveSpan;
        if (receives.Length == 0 || agent->ItemCostCount < receives.Length || agent->ItemCostCount > receives.Length * 3)
            return null;
        var costs = agent->ItemCostSpan;
        if (costs.Length == 0 || costs.Length % receives.Length != 0)
            return null;

        int costsPerRow = costs.Length / receives.Length;
        var inventory = InventoryManager.Instance();
        if (inventory == null)
            return null;

        for (int row = 0; row < receives.Length; row++)
        {
            var receive = receives[row];
            if (receive.ItemCount is 0 or > int.MaxValue || !targets.ContainsKey(receive.ItemId))
                continue;

            var rowCosts = new Dictionary<uint, long>();
            foreach (var cost in costs.Slice(row * costsPerRow, costsPerRow))
            {
                if (cost.ItemId == 0 && cost.ItemCount == 0)
                    continue;

                if (cost.ItemId <= 19 || cost.ItemCount == 0)
                {
                    rowCosts.Clear();
                    break;
                }

                rowCosts[cost.ItemId] = rowCosts.GetValueOrDefault(cost.ItemId) + cost.ItemCount;
            }

            if (rowCosts.Count == 0)
                continue;

            long affordable = 99;
            foreach (var (currency, cost) in rowCosts)
            {
                int available = inventory->GetInventoryItemCount(currency, false, false, false);
                affordable = Math.Min(affordable, Math.Max(0, available - targets.GetValueOrDefault(currency)) / cost);
            }
            int units = (int)receive.ItemCount;
            int amount = GetVendorPurchaseCount(targets, receive.ItemId, units, affordable, out int inBags);
            if (amount > 0)
                return new VendorPurchase(row, receive.ItemId, inBags, amount, units);
        }

        return null;
    }

    private int GetVendorPurchaseCount(Dictionary<uint, int> targets, uint itemId, int units,
        long affordable, out int inBags)
    {
        inBags = 0;
        if (affordable <= 0 || !targets.TryGetValue(itemId, out int target) ||
            !_dataManager.GetExcelSheet<Item>().TryGetRow(itemId, out var item))
            return 0;

        inBags = RetainerTransfer.CountInInventory(itemId);
        int needed = Math.Max(0, target - inBags) / units;
        int capacity = RetainerTransfer.GetInventoryCapacity(itemId, (int)item.StackSize) / units;
        return (int)Math.Min(Math.Min(99, affordable), Math.Min(needed, capacity));
    }

    private unsafe void UpdatePendingVendorPurchase(VendorShopping shopping, VendorPurchase purchase, AtkUnitBase* addon)
    {
        int gained = RetainerTransfer.CountInInventory(purchase.ItemId) - purchase.Before;
        bool paid = purchase.PaymentPart == 0 || (InventoryManager.Instance() is var inventory && inventory != null &&
            inventory->GetInventoryItemCount(purchase.PaymentPart, false, false, false) == purchase.PartsBefore - 1);
        if (paid && gained >= purchase.Transactions * purchase.Units)
        {
            shopping.Bought[purchase.ItemId] = shopping.Bought.GetValueOrDefault(purchase.ItemId) +
                                              purchase.Transactions * purchase.Units;
            shopping.Pending = null;
            shopping.LastProgress = Stopwatch.GetTimestamp();
            shopping.NextPurchaseAt = Environment.TickCount64 + 350;
            return;
        }

        if (purchase.ConfirmationSent)
            return;

        if (shopping.IsExchange)
        {
            var dialog = GetVisibleInventoryCycleAddon("ShopExchangeItemDialog");
            var agent = AgentShop.Instance();
            if (dialog == null || !LAddon.IsAddonReady(dialog) || agent == null ||
                (agent->DialogAddonId != dialog->Id && dialog->ParentId != addon->Id && dialog->HostId != addon->Id) ||
                agent->SelectedItemIndex != purchase.Row || agent->SelectedItemStackSize != purchase.Transactions ||
                !StillNeedsVendorPurchase(purchase))
                return;

            purchase.ConfirmationSent = true;
            var confirm = new AtkValue { Type = AtkValueType.Int, Int = 0 };
            dialog->FireCallback(1, &confirm, true);
        }
        else
        {
            var shop = GetGilShop(addon);
            if (shop == null || shop->TransactionType != 1 || shop->TransactionItemId != purchase.ItemId ||
                shop->TransactionItemCount != purchase.Transactions)
                return;

            purchase.ConfirmationSent = SelectSelectYesno(0, text =>
                _gameStrings.PurchaseItemForGil.IsMatch(text) && StillNeedsVendorPurchase(purchase));
        }

        if (purchase.ConfirmationSent)
            shopping.LastProgress = Stopwatch.GetTimestamp();
    }

    private bool StillNeedsVendorPurchase(VendorPurchase purchase)
    {
        int target = _mainWindow.GetMaterialList().FirstOrDefault(item => item.ItemId == purchase.ItemId)?.TotalQuantity ?? 0;
        return target - RetainerTransfer.CountInInventory(purchase.ItemId) >= purchase.Transactions * purchase.Units;
    }

    private void FinishVendorShopping(VendorTrip trip, string? reason = null)
    {
        var items = _dataManager.GetExcelSheet<Item>();
        var bought = trip.Shopping!.Bought.Select(entry => $"{entry.Value:N0}× {items.GetRow(entry.Key).Name.ExtractText()}").ToArray();
        EndVendorTrip();
        if (bought.Length > 0)
            _chatGui.Print($"[Workshoppa] Bought {string.Join(", ", bought)} from {trip.Vendor.Name}.");
        else if (reason == null)
            _chatGui.Print($"[Workshoppa] No remaining workshop materials could be bought from {trip.Vendor.Name}.");
        if (reason != null)
            _pluginLog.Warning($"Vendor {trip.Vendor.NpcId}, item {trip.ItemId}: {reason}");
        if (reason != null)
            _chatGui.PrintError($"[Workshoppa] {trip.Vendor.Name}. {reason}");
    }

    private sealed class VendorShopping(ulong npcObjectId, VendorMenuRoute? route)
    {
        public long LastProgress { get; set; } = Stopwatch.GetTimestamp();
        public long NextPurchaseAt { get; set; }
        public ulong NpcObjectId { get; } = npcObjectId;
        public VendorMenuRoute? Route { get; } = route;
        public HashSet<string> SelectedPages { get; } = new();
        public string? UnknownPage { get; set; }
        public int TalkClicks { get; set; }
        public uint AddonId { get; set; }
        public bool IsExchange { get; set; }
        public Dictionary<uint, uint>? FramePrices { get; set; }
        public HashSet<uint> ReportedFrameShortages { get; } = new();
        public bool Closing { get; set; }
        public bool CloseSent { get; set; }
        public long? UiClearAt { get; set; }
        public VendorPurchase? Pending { get; set; }
        public Dictionary<uint, int> Bought { get; } = new();
    }

    private sealed record VendorPurchase(int Row, uint ItemId, int Before, int Transactions, int Units)
    {
        public uint PaymentPart { get; init; }
        public int PartsBefore { get; init; }
        public bool ConfirmationSent { get; set; }
    }
}
