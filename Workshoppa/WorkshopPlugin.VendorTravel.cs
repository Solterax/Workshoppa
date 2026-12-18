using System;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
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
    private const uint DismountAction = 23;
    private static readonly TimeSpan VendorLandingDelay = TimeSpan.FromSeconds(1);
    private const uint CityTerritoryUse = 0;
    private const uint ResidentialDistrictUse = 13;
    private const uint MistTerritory = 339;
    private const float MistPlotArrivalRadius = 45;
    private const float WaypointArrivalDistance = 2;
    // World X/Z at the front of Mist plot 5, shared by every ward.
    private static readonly Vector2 MistPlotFiveEntrance = new(-123.68f, 13.83f);
    private static readonly (float X, float Y, float GroundHeight)[] MistSupplierWaypoints =
        [(9.9f, 11.8f, 10.25f), (10.8f, 11.9f, 6.25f), (11.1f, 11.4f, 6.25f)];
    private readonly IAetheryteList _aetherytes;
    private VendorTrip? _vendorTrip;

    internal bool IsTravellingToVendor => _vendorTrip != null || _vendorBuyingRun != null;

    internal static bool IsSubmersibleFrame(uint itemId) => itemId is >= 26508 and <= 26527;

    internal bool RequestVendorTravel(uint itemId, ItemVendorLocationIpc.Vendor vendor)
    {
        if (IsTravellingToVendor || !_configuration.TravelToMaterialVendors || !_clientState.IsLoggedIn)
            return false;

        if (CurrentStage != Stage.Stopped || _retainerTransfer.IsBusy || _condition[ConditionFlag.BoundByDuty])
        {
            _chatGui.PrintError("[Workshoppa] Finish the current activity before travelling to a material vendor.");
            return false;
        }

        _vendorTrip = new VendorTrip(itemId, vendor, _playerState.ContentId);
        return true;
    }

    internal void StopVendorTravel()
    {
        _vendorBuyingRun = null;
        EndVendorTrip();
    }

    private void EndVendorTrip()
    {
        var trip = _vendorTrip;
        _vendorTrip = null;
        if (_vendorBuyingRun is { } run)
            run.WaitUntil = Environment.TickCount64 + 15000;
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
        try
        {
            if (_vendorTrip is not { } trip)
                return ContinueVendorBuyingRun();

            if ((_vendorBuyingRun == null && !_configuration.TravelToMaterialVendors) || !_clientState.IsLoggedIn ||
                _condition[ConditionFlag.BoundByDuty] ||
                _retainerTransfer.IsBusy || _mainWindow.State != MainWindow.ButtonState.None)
            {
                StopVendorTravel();
                return false;
            }

            if (Stopwatch.GetElapsedTime(trip.Started) > TimeSpan.FromMinutes(5))
            {
                FailVendorTravel(trip.TeleportName is { } pending
                    ? $"Timed out waiting for Lifestream to finish /li {pending}."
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

            if (trip.ArrivedAt == null && Environment.TickCount64 >= trip.RecheckAt)
            {
                trip.RecheckAt = Environment.TickCount64 + 1000;
                var needed = _mainWindow.GetMaterialList().FirstOrDefault(item => item.ItemId == trip.ItemId);
                if (needed == null || RetainerTransfer.CountInInventory(trip.ItemId) >= needed.TotalQuantity)
                {
                    EndVendorTrip();
                    return true;
                }
            }

            if (trip.ArrivedAt == null && !_workshopNavigation.IsAvailable)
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

                if (_vendorBuyingRun != null && !trip.ViaFreeCompany && IsOnVendorMap(trip.Vendor) &&
                    FindVendorNpc(trip) is { } nearby && Vector3.DistanceSquared(player.Position, nearby.Position) <= 30 * 30)
                {
                    trip.RouteSelected = true;
                    return true;
                }

                string? teleport = trip.ViaFreeCompany ? "fc" : FindVendorAetheryte(trip.Vendor, trip.Marker);
                if (teleport == null)
                {
                    FailVendorTravel($"No unlocked aetheryte route was found for {trip.Vendor.Name}.");
                    return true;
                }

                trip.StartedOnVendorMap = IsOnVendorMap(trip.Vendor);
                if (_lifestreamBusy?.HasFunction != true || !_commandManager.ProcessCommand($"/li {teleport}"))
                {
                    FailVendorTravel("Enable Lifestream to teleport to the material vendor.");
                    return true;
                }

                trip.RouteSelected = true;
                trip.TeleportName = teleport;
                trip.TeleportStarted = Stopwatch.GetTimestamp();
                return true;
            }

            if (trip.TeleportName is { } name)
            {
                bool busy = IsLifestreamBusy();
                trip.SawTeleportActivity |= busy;
                if (busy)
                    return true;

                if (trip.ViaFreeCompany)
                {
                    if (!SelectFreeCompanyVendor(trip, player.Position))
                        return true;
                }
                else if (!IsOnVendorMap(trip.Vendor))
                {
                    return true;
                }
                else if (trip.StartedOnVendorMap && !trip.SawTeleportActivity)
                {
                    if (Stopwatch.GetElapsedTime(trip.TeleportStarted) > TimeSpan.FromSeconds(15))
                        FailVendorTravel($"Lifestream did not start the teleport through {name}.");
                    return true;
                }

                trip.TeleportName = null;
            }

            if (!IsOnVendorMap(trip.Vendor))
                FailVendorTravel($"You left {trip.Vendor.Name}'s map during vendor travel.");
            else if (trip.ArrivedAt != null)
                FinishVendorArrival(trip);
            else if (trip.UseMistSupplierWaypoints)
                NavigateMistSupplierWaypoints(trip, player.Position);
            else if (_workshopNavigation.IsReady)
                NavigateToVendor(trip, player.Position);
        }
        catch (Exception exception)
        {
            _pluginLog.Warning(exception, "Material vendor travel failed.");
            if (_vendorTrip == null)
                StopVendorTravel();
            FailVendorTravel("Material vendor travel failed. Check Lifestream and vnavmesh.");
        }

        return true;
    }

    private bool SelectFreeCompanyVendor(VendorTrip trip, Vector3 position)
    {
        if (!trip.SawTeleportActivity ||
            !_dataManager.GetExcelSheet<TerritoryType>().TryGetRow(_clientState.TerritoryType, out var territory) ||
            territory.TerritoryIntendedUse.RowId != ResidentialDistrictUse ||
            !_dataManager.GetExcelSheet<Map>().TryGetRow(_clientState.MapId, out var map))
        {
            if (Stopwatch.GetElapsedTime(trip.TeleportStarted) > TimeSpan.FromSeconds(15))
                FailVendorTravel("Lifestream did not finish outside the free company estate. Check your /li fc settings.");
            return false;
        }

        if (_itemVendors.FindVendorInTerritory(trip.ItemId, territory.RowId) is not { } vendor)
        {
            FailVendorTravel("Item Vendor Location could not find a submersible frame supplier in this housing district.");
            return false;
        }

        trip.Marker = FindHousingVendorSpawn(territory, vendor.NpcId, position) ?? GetWorldMarker(vendor);
        Vector2 coordinates = MapUtil.WorldToMap(new Vector2(trip.Marker.X, trip.Marker.Z), map);
        trip.Vendor = vendor with { Map = map.RowId, X = coordinates.X, Y = coordinates.Y };
        trip.UseMistSupplierWaypoints = territory.RowId == MistTerritory &&
            Vector2.DistanceSquared(new(position.X, position.Z), MistPlotFiveEntrance) <=
            MistPlotArrivalRadius * MistPlotArrivalRadius;
        _itemVendors.ShowOnMap(trip.ItemId, trip.Vendor);
        if (trip.UseMistSupplierWaypoints)
        {
            trip.WaypointStarted = Stopwatch.GetTimestamp();
            _chatGui.Print("[Workshoppa] Following the three Mist supplier waypoints.");
        }

        return true;
    }

    private void NavigateMistSupplierWaypoints(VendorTrip trip, Vector3 position)
    {
        var waypoint = MistSupplierWaypoints[trip.WaypointIndex];
        string waypointLabel = $"Mist waypoint ({waypoint.X:F1}, {waypoint.Y:F1})";
        if (Stopwatch.GetElapsedTime(trip.WaypointStarted) > TimeSpan.FromSeconds(60))
        {
            FailVendorTravel($"{waypointLabel}: timed out waiting for vnavmesh to reach the waypoint.");
            return;
        }

        if (IsWaitingForVendorMount(trip) || !_workshopNavigation.IsReady)
            return;

        if (trip.Destination == null)
        {
            var marker = GetWorldMarker(trip.Vendor with { X = waypoint.X, Y = waypoint.Y });
            trip.Destination = _workshopNavigation.FindNearestGroundPoint(marker with { Y = waypoint.GroundHeight }, 5, 3);
            if (trip.Destination == null)
            {
                FailVendorTravel($"{waypointLabel}: vnavmesh could not find the ground near the waypoint.");
                return;
            }

            _pluginLog.Information($"Mist supplier waypoint {trip.WaypointIndex + 1}/{MistSupplierWaypoints.Length} " +
                                   $"({waypoint.X:F1}, {waypoint.Y:F1}) resolved to {trip.Destination.Value}.");
        }

        Vector3 destination = trip.Destination.Value;
        const float arrivalDistanceSquared = WaypointArrivalDistance * WaypointArrivalDistance;
        if (Vector3.DistanceSquared(position, destination) <= arrivalDistanceSquared)
        {
            if (++trip.WaypointIndex == MistSupplierWaypoints.Length)
            {
                FinishVendorArrival(trip);
                return;
            }

            _workshopNavigation.Stop();
            trip.Destination = null;
            trip.WaypointStarted = Stopwatch.GetTimestamp();
            return;
        }

        string? error = _workshopNavigation.Update(position, destination, out _,
            canUseEndpoint: endpoint => Vector3.DistanceSquared(endpoint, destination) <= arrivalDistanceSquared);
        if (error != null)
            FailVendorTravel($"{waypointLabel}: {error}");
    }

    private Vector3? FindHousingVendorSpawn(TerritoryType territory, uint npcId, Vector3 position)
    {
        string background = territory.Bg.ExtractText();
        int level = background.IndexOf("/level/", StringComparison.Ordinal);
        if (level < 0 ||
            _dataManager.GetFile<LgbFile>($"bg/{background[..(level + 1)]}level/planevent.lgb") is not { } events)
            return null;

        // The ward and subdivision can each have a copy of the supplier.
        return events.Layers.SelectMany(layer => layer.InstanceObjects)
            .Where(entry => entry.AssetType == LayerEntryType.EventNPC &&
                            entry.Object is LayerCommon.ENPCInstanceObject npc && npc.ParentData.ParentData.BaseId == npcId)
            .Select(entry =>
            {
                var location = entry.Transform.Translation;
                return (Vector3?)new Vector3(location.X, location.Y, location.Z);
            })
            .MinBy(location => Vector3.DistanceSquared(location!.Value, position));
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
            trip.Destination = trip.ViaFreeCompany
                ? _workshopNavigation.FindNearestGroundPoint(trip.Marker, 3, 3) ?? _workshopNavigation.FindFloor(trip.Marker)
                : _workshopNavigation.FindFloor(trip.Marker);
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
                FinishVendorArrival(trip);
            else
                FailVendorTravel($"Could not find a walkable spot in front of {trip.Vendor.Name}.");
            return;
        }

        if (IsWaitingForVendorMount(trip))
            return;

        var territory = _dataManager.GetExcelSheet<TerritoryType>().GetRow(trip.Vendor.Territory);
        bool fly = _condition[ConditionFlag.Mounted] && territory.TerritoryIntendedUse.RowId != CityTerritoryUse &&
                   GamePlayerState.Instance()->CanFly;
        string? error = _workshopNavigation.Update(position, destination, out _,
            canUseEndpoint: endpoint => Vector3.DistanceSquared(endpoint, destination) <= tolerance * tolerance,
            fly: fly);
        if (error != null)
            FailVendorTravel(error);
    }

    private unsafe void FinishVendorArrival(VendorTrip trip)
    {
        if (trip.ArrivedAt == null)
        {
            _workshopNavigation.Stop();
            trip.Destination = null;
            trip.ArrivedAt = Stopwatch.GetTimestamp();
        }

        bool jumping = _condition[ConditionFlag.Jumping] || _condition[ConditionFlag.Jumping61];
        if (!_condition[ConditionFlag.Mounted])
        {
            if (trip.Shopping == null)
            {
                if (jumping || _condition[ConditionFlag.InFlight])
                {
                    trip.WaitForLanding = true;
                    trip.LandedAt = null;
                    if (Stopwatch.GetElapsedTime(trip.ArrivedAt.Value) >= TimeSpan.FromSeconds(15))
                        FailVendorTravel($"Arrived at {trip.Vendor.Name}, but could not land before opening the shop.");
                    return;
                }

                if (trip.WaitForLanding)
                {
                    trip.LandedAt ??= Stopwatch.GetTimestamp();
                    if (Stopwatch.GetElapsedTime(trip.LandedAt.Value) < VendorLandingDelay)
                        return;

                    trip.WaitForLanding = false;
                    trip.ArrivedAt = Stopwatch.GetTimestamp();
                }
            }

            UpdateVendorShopping(trip);
            return;
        }

        trip.WaitForLanding = true;
        trip.LandedAt = null;
        if (Stopwatch.GetElapsedTime(trip.ArrivedAt.Value) >= TimeSpan.FromSeconds(10))
        {
            FailVendorTravel($"Arrived at {trip.Vendor.Name}, but could not dismount.");
            return;
        }

        if (jumping || Environment.TickCount64 < trip.TryDismountAt)
            return;

        trip.TryDismountAt = Environment.TickCount64 + 1000;
        var actions = ActionManager.Instance();
        if (actions->GetActionStatus(ActionType.GeneralAction, DismountAction) == 0)
            actions->UseAction(ActionType.GeneralAction, DismountAction);
    }

    private unsafe bool IsWaitingForVendorMount(VendorTrip trip)
    {
        if (_condition[ConditionFlag.Mounted] ||
            !_dataManager.GetExcelSheet<TerritoryType>().GetRow(trip.Vendor.Territory).Mount)
            return false;

        trip.MountStarted ??= Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(trip.MountStarted.Value) >= TimeSpan.FromSeconds(12))
            return false;

        if (Environment.TickCount64 >= trip.TryMountAt && !_condition[ConditionFlag.Casting])
        {
            var actions = ActionManager.Instance();
            if (actions->GetActionStatus(ActionType.GeneralAction, MountRouletteAction) == 0)
            {
                trip.TryMountAt = Environment.TickCount64 + 2000;
                actions->UseAction(ActionType.GeneralAction, MountRouletteAction);
            }
        }

        return true;
    }

    private Vector3? FindVendorApproach(VendorTrip trip)
    {
        var vendor = FindVendorNpc(trip);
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
        _pluginLog.Warning($"Vendor travel for item {_vendorTrip?.ItemId}: {message}");
        try
        {
            EndVendorTrip();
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

    private static Vector3 GetWorldMarker(ItemVendorLocationIpc.Vendor vendor)
    {
        var link = new MapLinkPayload(vendor.Territory, vendor.Map, vendor.X, vendor.Y, 0);
        return new Vector3(link.RawX / 1000f, 0, link.RawY / 1000f);
    }

    private sealed class VendorTrip(uint itemId, ItemVendorLocationIpc.Vendor vendor, ulong contentId)
    {
        public uint ItemId { get; } = itemId;
        public ulong ContentId { get; } = contentId;
        public bool ViaFreeCompany { get; } = IsSubmersibleFrame(itemId);
        public ItemVendorLocationIpc.Vendor Vendor { get; set; } = vendor;
        public Vector3 Marker { get; set; } = GetWorldMarker(vendor);
        public long Started { get; } = Stopwatch.GetTimestamp();
        public long RecheckAt { get; set; }
        public bool RouteSelected { get; set; }
        public string? TeleportName { get; set; }
        public bool StartedOnVendorMap { get; set; }
        public bool SawTeleportActivity { get; set; }
        public long TeleportStarted { get; set; }
        public Vector3? Destination { get; set; }
        public bool UseMistSupplierWaypoints { get; set; }
        public int WaypointIndex { get; set; }
        public long WaypointStarted { get; set; }
        public bool ApproachingNpc { get; set; }
        public VendorShopping? Shopping { get; set; }
        public long? ArrivedAt { get; set; }
        public bool WaitForLanding { get; set; }
        public long? LandedAt { get; set; }
        public long TryDismountAt { get; set; }
        public long? MountStarted { get; set; }
        public long TryMountAt { get; set; }
    }
}
