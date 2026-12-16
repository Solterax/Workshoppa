using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using Workshoppa.External;
using Workshoppa.Windows;

namespace Workshoppa;

partial class WorkshopPlugin
{
    private VendorBuyingRun? _vendorBuyingRun;

    internal bool IsBuyingVendorMaterials => _vendorBuyingRun != null;

    internal bool CanBuyVendorMaterials => _clientState.IsLoggedIn && CurrentStage == Stage.Stopped &&
        !IsTravellingToVendor && !_retainerTransfer.IsBusy && _mainWindow.State == MainWindow.ButtonState.None &&
        !_condition[ConditionFlag.BoundByDuty] && !_condition[ConditionFlag.BetweenAreas] &&
        !_condition[ConditionFlag.BetweenAreas51];

    internal void StartVendorBuyingRun()
    {
        if (!CanBuyVendorMaterials)
            return;

        if (!_itemVendors.IsAvailable)
        {
            _chatGui.PrintError("[Workshoppa] Enable Item Vendor Location to find NPC shops.");
            return;
        }

        if (!RetainerTransfer.PlayerInventoryReady || IsVendorUiOpen() ||
            _condition[ConditionFlag.OccupiedSummoningBell])
        {
            _chatGui.PrintError("[Workshoppa] Wait for your inventory to load and close any open game menus first.");
            return;
        }

        List<VendorStop> stops = new();
        foreach (var item in _mainWindow.GetMaterialList())
            if (RetainerTransfer.CountInInventory(item.ItemId) < item.TotalQuantity &&
                _itemVendors.FindVendor(item.ItemId) is { } vendor)
                stops.Add(new VendorStop(item.ItemId, vendor));

        var run = new VendorBuyingRun(_playerState.ContentId, stops);
        int shortage = MissingVendorSlots(run);
        if (shortage > 0)
            PrepareVendorStorage(run, shortage);
        else
            _vendorBuyingRun = run;
    }

    private bool ContinueVendorBuyingRun()
    {
        if (_vendorBuyingRun is not { } run)
            return false;

        if (!_clientState.IsLoggedIn || _playerState.ContentId != run.ContentId ||
            CurrentStage != Stage.Stopped || _mainWindow.State != MainWindow.ButtonState.None ||
            _retainerTransfer.IsBusy || _condition[ConditionFlag.BoundByDuty])
        {
            StopVendorTravel();
            return false;
        }

        if (_condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51] ||
            IsVendorUiOpen() || !RetainerTransfer.PlayerInventoryReady)
        {
            if (Environment.TickCount64 < run.WaitUntil)
                return true;

            StopVendorTravel();
            _chatGui.PrintError("[Workshoppa] NPC buying stopped because the game is still busy.");
            return false;
        }

        var targets = _mainWindow.GetMaterialList().ToDictionary(item => item.ItemId, item => item.TotalQuantity);
        while (run.NextStop < run.Stops.Count)
        {
            var stop = run.Stops[run.NextStop++];
            if (run.CheckedItems.Contains((stop.ItemId, VendorPurchaseLocation(stop.ItemId, stop.Vendor.NpcId))) ||
                RetainerTransfer.CountInInventory(stop.ItemId) >= targets.GetValueOrDefault(stop.ItemId))
                continue;

            _vendorTrip = new VendorTrip(stop.ItemId, stop.Vendor, run.ContentId);
            return true;
        }

        CompleteVendorBuyingRun();
        return false;
    }

    private void CompleteVendorBuyingRun()
    {
        var stored = _vendorBuyingRun!.Stored;
        StopVendorTravel();
        // The vendor stops omit materials that cannot be purchased and items already owned
        // when shopping started. Recheck the entire live list, including exchange costs spent.
        var materials = _mainWindow.GetMaterialList();
        var missing = materials.Select(item => (item.Name,
                Count: item.TotalQuantity - RetainerTransfer.CountInInventory(item.ItemId) - stored.GetValueOrDefault(item.ItemId)))
            .Where(item => item.Count > 0).Select(item => $"{item.Count:N0}× {item.Name}").ToArray();

        if (missing.Length > 0)
        {
            _chatGui.Print($"[Workshoppa] NPC buying finished. Still needed: {string.Join(", ", missing)}.");
            return;
        }

        string? blocked = !_configuration.AutomateRetainers ? "Retainer automation is disabled."
            : _configuration.CurrentlyCraftedItem != null ? "Resume the current project at the fabrication station."
            : materials.Count == 0 || NextAutomaticBatch() is not { IsRunnable: true } ? "The first queue row is paused or empty."
            : !_mainWindow.IsDiscipleOfHand ? "Switch to a crafting job to begin operations."
            : null;
        if (blocked != null)
        {
            _chatGui.Print($"[Workshoppa] NPC buying finished. {blocked}");
            return;
        }

        _chatGui.Print("[Workshoppa] All required materials are available. Beginning crafting operations.");
        _mainWindow.BeginOperations();
    }

    private static uint VendorPurchaseLocation(uint itemId, uint npcId) => IsSubmersibleFrame(itemId) ? 0 : npcId;

    private sealed record VendorStop(uint ItemId, ItemVendorLocationIpc.Vendor Vendor);

    private sealed class VendorBuyingRun(ulong contentId, List<VendorStop> stops)
    {
        public ulong ContentId { get; } = contentId;
        public List<VendorStop> Stops { get; } = stops;
        public Dictionary<uint, int> Stored { get; } = new();
        public HashSet<(uint ItemId, uint NpcId)> CheckedItems { get; } = new();
        public int NextStop { get; set; }
        public long WaitUntil { get; set; } = Environment.TickCount64 + 15000;
    }
}
