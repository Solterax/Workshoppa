using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Lumina.Excel.Sheets;

namespace Workshoppa;

partial class WorkshopPlugin
{
    private VendorPreparation? _vendorPreparation;

    private sealed record VendorPreparation(VendorBuyingRun Run, HashSet<uint> Items, string[] Retainers);

    private int MissingVendorSlots(VendorBuyingRun run)
    {
        int free = RetainerTransfer.FreePlayerSlots;
        int required = 0;
        var targets = _mainWindow.GetMaterialList().ToDictionary(item => item.ItemId, item => item.TotalQuantity);
        var items = _dataManager.GetExcelSheet<Item>();
        foreach (var stop in run.Stops)
        {
            int missing = targets.GetValueOrDefault(stop.ItemId) - RetainerTransfer.CountInInventory(stop.ItemId);
            if (missing <= 0)
                continue;

            int limit = Math.Max(1, (int)items.GetRow(stop.ItemId).StackSize);
            // Capacity includes every empty slot for each item. Only existing compatible
            // stacks are unique to that item. Share the empty slots across the whole run.
            int capacity = RetainerTransfer.GetInventoryCapacity(stop.ItemId, limit);
            required += VendorSlotsNeeded(missing, limit, capacity, free);
        }

        return Math.Max(0, required - free);
    }

    internal static int VendorSlotsNeeded(int missing, int limit, int capacity, int free)
    {
        int partial = Math.Max(0, capacity - free * limit);
        return missing <= partial ? 0 : 1 + (missing - partial - 1) / limit;
    }

    private void PrepareVendorStorage(VendorBuyingRun run, int shortage)
    {
        var retainers = _configuration.GetRetainerNames(run.ContentId).Materials;
        if (retainers.Length == 0)
        {
            _chatGui.PrintError($"[Workshoppa] NPC purchases need {shortage} more slots. Set a materials retainer first.");
            return;
        }

        var items = _workshopCache.Crafts.SelectMany(craft => craft.Phases).SelectMany(phase => phase.Items)
            .Select(item => item.ItemId).ToHashSet();
        items.ExceptWith(_dataManager.GetSubrowExcelSheet<GilShopItem>().Flatten().Select(row => row.Item.RowId));
        items.ExceptWith(run.Stops.Select(stop => stop.ItemId));
        items.RemoveWhere(id => RetainerTransfer.CountInInventory(id) == 0 || IsSubmersibleFrame(id) ||
                                _itemVendors.FindVendor(id) != null);
        if (!_retainerTransfer.HasItemsToDeposit(RetainerTransfer.TransferKind.DepositMaterials, items))
        {
            _chatGui.PrintError($"[Workshoppa] NPC purchases need {shortage} more slots. No non-vendor workshop materials can be stored.");
            return;
        }

        _chatGui.Print($"[Workshoppa] NPC purchases need {shortage} more slots. Storing non-vendor materials first.");
        _vendorPreparation = new VendorPreparation(run, items, retainers);
        if (_objectTable.LocalPlayer is { } player && FindSummoningBell(player.Position) is { } bell &&
            Vector3.DistanceSquared(player.Position, bell.Position) <= 30 * 30)
            StartVendorStorageTrip(_vendorPreparation);
        else
            BeginWorkshopTravel();
    }

    private void StartVendorStorageTrip(VendorPreparation preparation)
    {
        var trip = new RetainerTrip(TripReason.VendorStorage)
        {
            WithdrawalTerritory = _clientState.TerritoryType,
            WithdrawalCharacter = preparation.Run.ContentId,
        };
        AddRetainerActions(trip, preparation.Retainers, RetainerTransfer.TransferKind.DepositMaterials,
            depositItems: preparation.Items);
        _retainerTrip = trip;
        _continueAt = DateTime.MinValue;
        CurrentStage = Stage.RetainerTrip;
    }

    private void FinishVendorStorage()
    {
        if (!RetainerTransfer.PlayerInventoryReady || IsVendorUiOpen())
            return;

        var run = _vendorPreparation!.Run;
        int shortage = MissingVendorSlots(run);
        if (shortage > 0)
        {
            FailCraft($"NPC purchases still need {shortage} more inventory slots after visiting your materials retainers.");
            return;
        }

        EndRetainerTrip();
        _vendorPreparation = null;
        CurrentStage = Stage.Stopped;
        run.WaitUntil = Environment.TickCount64 + 15000;
        _vendorBuyingRun = run;
        _chatGui.Print("[Workshoppa] There is enough space now. Starting NPC purchases.");
    }
}
