using System;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using Workshoppa.External;
using Workshoppa.Windows;
using GamePlayerState = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState;

namespace Workshoppa;

partial class WorkshopPlugin
{
    private const float VendorArrivalDistance = 3;
    private const float VendorApproachDistance = 2.5f;
    private const float VendorApproachTolerance = 1.25f;
    private const uint MountRouletteAction = 9;
    private const uint CityTerritoryUse = 0;
    private readonly IAetheryteList _aetherytes;
    private VendorTrip? _vendorTrip;

    internal bool IsTravellingToVendor => _vendorTrip != null;

    internal void RequestVendorTravel(uint itemId, ItemVendorLocationIpc.Vendor vendor)
    {
        if (_vendorTrip != null || !_configuration.TravelToMaterialVendors || !_clientState.IsLoggedIn)
            return;

        if (CurrentStage != Stage.Stopped || _retainerTransfer.IsBusy || _condition[ConditionFlag.BoundByDuty])
        {
            _chatGui.PrintError("[Workshoppa] Finish the current activity before travelling to a material vendor.");
            return;
        }

        _vendorTrip = new VendorTrip(itemId, vendor, _playerState.ContentId);
    }

    internal void StopVendorTravel()
    {
        var trip = _vendorTrip;
        _vendorTrip = null;
        if (trip?.Destination != null)
            _workshopNavigation.Stop();

        if (trip?.TeleportName != null && IsLifestreamBusy())
        {
            var abort = _pluginInterface.GetIpcSubscriber<object>("Lifestream.Abort");
            if (abort.HasAction)
                abort.InvokeAction();
        }
    }

    private bool UpdateVendorTravel()
    {
        if (_vendorTrip is not { } trip)
            return false;

        try
        {
            if (!_configuration.TravelToMaterialVendors || !_clientState.IsLoggedIn ||
                _condition[ConditionFlag.BoundByDuty] ||
                _retainerTransfer.IsBusy || _mainWindow.State != MainWindow.ButtonState.None)
            {
                StopVendorTravel();
                return false;
            }

            if (Stopwatch.GetElapsedTime(trip.Started) > TimeSpan.FromMinutes(5))
            {
                FailVendorTravel(trip.TeleportName is { } pending
                    ? $"Timed out waiting for Lifestream to reach {trip.Vendor.Name}'s map ({trip.Vendor.Map}) via {pending}."
                    : $"Timed out travelling to {trip.Vendor.Name}.");
                return true;
            }

            if (_condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51])
            {
                if (trip.TeleportName != null)
                    trip.SawTeleportActivity = true;
                return true;
            }

            if (_objectTable.LocalPlayer is not { } player)
                return true;

            if (trip.ContentId != _playerState.ContentId)
            {
                StopVendorTravel();
                return true;
            }

            if (Environment.TickCount64 >= trip.RecheckAt)
            {
                trip.RecheckAt = Environment.TickCount64 + 1000;
                var needed = _mainWindow.GetMaterialList().FirstOrDefault(item => item.ItemId == trip.ItemId);
                if (needed == null || RetainerTransfer.CountInInventory(trip.ItemId) >= needed.TotalQuantity)
                {
                    StopVendorTravel();
                    return true;
                }
            }

            if (!_workshopNavigation.IsAvailable)
            {
                FailVendorTravel("Enable vnavmesh to travel to the material vendor.");
                return true;
            }

            if (!trip.RouteSelected)
            {
                if (_workshopNavigation.IsBusy || IsLifestreamBusy())
                {
                    FailVendorTravel("Wait for the current travel to finish before starting vendor travel.");
                    return true;
                }

                string? aetheryte = FindVendorAetheryte(trip.Vendor, trip.Marker);
                if (aetheryte == null)
                {
                    FailVendorTravel($"No unlocked aetheryte route was found for {trip.Vendor.Name}.");
                    return true;
                }

                trip.StartedOnVendorMap = IsOnVendorMap(trip.Vendor);
                if (_lifestreamBusy?.HasFunction != true || !_commandManager.ProcessCommand($"/li {aetheryte}"))
                {
                    FailVendorTravel("Enable Lifestream to teleport to the material vendor.");
                    return true;
                }

                trip.RouteSelected = true;
                trip.TeleportName = aetheryte;
                trip.TeleportStarted = Stopwatch.GetTimestamp();
                return true;
            }

            if (trip.TeleportName is { } name)
            {
                bool busy = IsLifestreamBusy();
                trip.SawTeleportActivity |= busy;
                if (busy || !IsOnVendorMap(trip.Vendor))
                    return true;

                // A teleport within the vendor map may keep the same map ID.
                if (trip.StartedOnVendorMap && !trip.SawTeleportActivity)
                {
                    if (Stopwatch.GetElapsedTime(trip.TeleportStarted) > TimeSpan.FromSeconds(15))
                        FailVendorTravel($"Lifestream did not start the teleport through {name}.");
                    return true;
                }

                trip.TeleportName = null;
            }

            if (!IsOnVendorMap(trip.Vendor))
                FailVendorTravel($"You left {trip.Vendor.Name}'s map during vendor travel.");
            else if (_workshopNavigation.IsReady)
                NavigateToVendor(trip, player.Position);
        }
        catch (Exception exception)
        {
            _pluginLog.Warning(exception, "Material vendor travel failed.");
            FailVendorTravel("Material vendor travel failed. Check Lifestream and vnavmesh.");
        }

        return true;
    }

    private unsafe void NavigateToVendor(VendorTrip trip, Vector3 position)
    {
        if (!trip.ApproachingNpc && FindVendorApproach(trip) is { } approach)
        {
            if (trip.Destination != null)
                _workshopNavigation.Stop();

            trip.Destination = approach;
            trip.ApproachingNpc = true;
        }

        if (trip.Destination == null)
        {
            trip.Destination = _workshopNavigation.FindFloor(trip.Marker);
            if (trip.Destination == null)
            {
                FailVendorTravel($"vnavmesh could not find a walkable point near {trip.Vendor.Name}'s map marker.");
                return;
            }
        }

        Vector3 destination = trip.Destination.Value;
        float tolerance = trip.ApproachingNpc ? VendorApproachTolerance : VendorArrivalDistance;
        if (Vector3.DistanceSquared(position, destination) <= tolerance * tolerance)
        {
            if (trip.ApproachingNpc)
                StopVendorTravel();
            else
                FailVendorTravel($"Could not find a walkable spot in front of {trip.Vendor.Name}.");
            return;
        }

        bool mounted = _condition[ConditionFlag.Mounted];
        var territory = _dataManager.GetExcelSheet<TerritoryType>().GetRow(trip.Vendor.Territory);
        if (!mounted && territory.Mount)
        {
            trip.MountStarted ??= Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(trip.MountStarted.Value) < TimeSpan.FromSeconds(12))
            {
                var actions = ActionManager.Instance();
                if (Environment.TickCount64 >= trip.TryMountAt && !_condition[ConditionFlag.Casting] &&
                    actions->GetActionStatus(ActionType.GeneralAction, MountRouletteAction) == 0)
                {
                    trip.TryMountAt = Environment.TickCount64 + 2000;
                    actions->UseAction(ActionType.GeneralAction, MountRouletteAction);
                }

                return;
            }
        }

        bool fly = mounted && territory.TerritoryIntendedUse.RowId != CityTerritoryUse && GamePlayerState.Instance()->CanFly;
        string? error = _workshopNavigation.Update(position, destination, out _,
            canUseEndpoint: endpoint => Vector3.DistanceSquared(endpoint, destination) <= tolerance * tolerance,
            fly: fly);
        if (error != null)
            FailVendorTravel(error);
    }

    private Vector3? FindVendorApproach(VendorTrip trip)
    {
        var vendor = _objectTable.Where(obj => obj.ObjectKind == ObjectKind.EventNpc && obj.BaseId == trip.Vendor.NpcId)
            .MinBy(obj => Vector2.DistanceSquared(new(obj.Position.X, obj.Position.Z), new(trip.Marker.X, trip.Marker.Z)));
        if (vendor == null)
            return null;

        var facing = new Vector3(MathF.Sin(vendor.Rotation), 0, MathF.Cos(vendor.Rotation));
        Vector3 approach = vendor.Position + facing * VendorApproachDistance;
        return _workshopNavigation.FindNearestGroundPoint(approach, 1, 2)
            ?? _workshopNavigation.FindNearestGroundPoint(approach + facing * 1.5f, 1, 2);
    }

    private bool IsOnVendorMap(ItemVendorLocationIpc.Vendor vendor) =>
        _clientState.TerritoryType == vendor.Territory && _clientState.MapId == vendor.Map;

    private void FailVendorTravel(string message)
    {
        try
        {
            StopVendorTravel();
        }
        catch (Exception exception)
        {
            _pluginLog.Warning(exception, "Could not stop material vendor travel.");
        }

        _chatGui.PrintError($"[Workshoppa] {message}");
    }

    private string? FindVendorAetheryte(ItemVendorLocationIpc.Vendor vendor, Vector3 marker)
    {
        var unlocked = _aetherytes.Select(entry => entry.AetheryteId).ToHashSet();
        var sheet = _dataManager.GetExcelSheet<Aetheryte>();
        var available = sheet.Where(aetheryte => aetheryte.IsAetheryte && unlocked.Contains(aetheryte.RowId)).ToArray();
        var map = _dataManager.GetExcelSheet<Map>().GetRow(vendor.Map);
        var mapMarkers = _dataManager.GetSubrowExcelSheet<MapMarker>().GetRowOrDefault(map.MapMarkerRange);

        var primary = available.Where(aetheryte => aetheryte.Territory.RowId == vendor.Territory &&
                                                   (!aetheryte.Map.IsValid || aetheryte.Map.RowId == vendor.Map))
            .OrderBy(aetheryte => DistanceFromMarker(aetheryte, map, marker))
            .Select(aetheryte => aetheryte.PlaceName.Value.Name.ExtractText())
            .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));
        if (primary != null)
            return primary;

        // Lifestream can reach a city's satellite map through its main crystal when given the shard name.
        if (mapMarkers is not { } markers)
            return null;

        var destination = new Vector2(marker.X, marker.Z);
        var groups = available.Where(crystal => crystal.AethernetGroup != 0)
            .Select(crystal => crystal.AethernetGroup).ToHashSet();
        var shards = sheet.Where(shard => !shard.IsAetheryte && shard.Territory.RowId == vendor.Territory &&
                                          groups.Contains(shard.AethernetGroup));
        return (from pin in markers
                where pin.DataType == 4
                join shard in shards on pin.DataKey.RowId equals shard.AethernetName.RowId
                orderby Vector2.DistanceSquared(MapMarkerPosition(pin, map), destination)
                select shard.AethernetName.Value.Name.ExtractText())
            .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));
    }

    private float DistanceFromMarker(Aetheryte aetheryte, Map map, Vector3 destination)
    {
        if (aetheryte.Level[0].ValueNullable is { } level)
            return Vector2.DistanceSquared(new(level.X, level.Z), new(destination.X, destination.Z));

        if (_dataManager.GetSubrowExcelSheet<MapMarker>().GetRowOrDefault(map.MapMarkerRange) is { } markers)
        {
            foreach (var marker in markers)
            {
                if (marker.DataType != 3 || marker.DataKey.RowId != aetheryte.RowId)
                    continue;

                return Vector2.DistanceSquared(MapMarkerPosition(marker, map), new(destination.X, destination.Z));
            }
        }

        return float.PositiveInfinity;
    }

    private static Vector2 MapMarkerPosition(MapMarker marker, Map map)
    {
        float scale = map.SizeFactor / 100f;
        return new((marker.X - 1024f) / scale - map.OffsetX, (marker.Y - 1024f) / scale - map.OffsetY);
    }

    private sealed class VendorTrip(uint itemId, ItemVendorLocationIpc.Vendor vendor, ulong contentId)
    {
        public uint ItemId { get; } = itemId;
        public ulong ContentId { get; } = contentId;
        public ItemVendorLocationIpc.Vendor Vendor { get; } = vendor;
        public Vector3 Marker { get; } = GetWorldMarker(vendor);
        public long Started { get; } = Stopwatch.GetTimestamp();
        public long RecheckAt { get; set; }
        public bool RouteSelected { get; set; }
        public string? TeleportName { get; set; }
        public bool StartedOnVendorMap { get; set; }
        public bool SawTeleportActivity { get; set; }
        public long TeleportStarted { get; set; }
        public Vector3? Destination { get; set; }
        public bool ApproachingNpc { get; set; }
        public long? MountStarted { get; set; }
        public long TryMountAt { get; set; }

        private static Vector3 GetWorldMarker(ItemVendorLocationIpc.Vendor vendor)
        {
            var link = new MapLinkPayload(vendor.Territory, vendor.Map, vendor.X, vendor.Y, 0);
            return new Vector3(link.RawX / 1000f, 0, link.RawY / 1000f);
        }
    }
}
