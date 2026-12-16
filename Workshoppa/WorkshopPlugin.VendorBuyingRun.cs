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
                stops.Add(new VendorStop(item.ItemId, item.Name, vendor));

        if (stops.Count == 0)
        {
            _chatGui.Print("[Workshoppa] No missing materials with a known NPC shop.");
            return;
        }

        _vendorBuyingRun = new VendorBuyingRun(_playerState.ContentId, stops);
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

            CompleteVendorBuyingRun("The next trip could not start because the game is still busy.");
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

    private void CompleteVendorBuyingRun(string? reason = null)
    {
        var run = _vendorBuyingRun!;
        StopVendorTravel();
        var targets = _mainWindow.GetMaterialList().ToDictionary(item => item.ItemId, item => item.TotalQuantity);
        var missing = run.Stops.Select(stop => (stop.Name,
                Count: targets.GetValueOrDefault(stop.ItemId) - RetainerTransfer.CountInInventory(stop.ItemId)))
            .Where(item => item.Count > 0).Select(item => $"{item.Count:N0}× {item.Name}").ToArray();

        if (reason != null)
            _chatGui.PrintError($"[Workshoppa] {reason}");
        _chatGui.Print(missing.Length == 0
            ? "[Workshoppa] NPC buying run complete."
            : $"[Workshoppa] NPC buying run finished. Still needed: {string.Join(", ", missing)}.");
    }

    private static uint VendorPurchaseLocation(uint itemId, uint npcId) => IsSubmersibleFrame(itemId) ? 0 : npcId;

    private sealed record VendorStop(uint ItemId, string Name, ItemVendorLocationIpc.Vendor Vendor);

    private sealed class VendorBuyingRun(ulong contentId, List<VendorStop> stops)
    {
        public ulong ContentId { get; } = contentId;
        public List<VendorStop> Stops { get; } = stops;
        public HashSet<(uint ItemId, uint NpcId)> CheckedItems { get; } = new();
        public int NextStop { get; set; }
        public long WaitUntil { get; set; } = Environment.TickCount64 + 15000;
    }
}
