using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace Workshoppa.External;

internal sealed class ItemVendorLocationIpc(IDalamudPluginInterface pluginInterface, IDataManager dataManager,
    IChatGui chatGui, IGameGui gameGui, IPluginLog log)
{
    private readonly ICallGateSubscriber<uint, bool, HashSet<(uint NpcId, uint Territory, (float X, float Y) Position)>?> _itemVendors =
        pluginInterface.GetIpcSubscriber<uint, bool, HashSet<(uint, uint, (float, float))>?>(
            "ItemVendorLocation.GetItemVendors");
    private readonly ICallGateSubscriber<uint, (uint Territory, (float X, float Y) Position)?> _vendorLocation =
        pluginInterface.GetIpcSubscriber<uint, (uint, (float, float))?>("ItemVendorLocation.GetVendorLocation");

    private readonly Dictionary<uint, Vendor?> _vendors = new();
    private long _refreshAt;

    public bool IsAvailable => _itemVendors.HasFunction && _vendorLocation.HasFunction;

    public Vendor? FindVendor(uint itemId)
    {
        if (!IsAvailable)
        {
            _vendors.Clear();
            return null;
        }

        long now = Environment.TickCount64;
        if (now >= _refreshAt)
        {
            _vendors.Clear();
            _refreshAt = now + 30_000;
        }

        if (!_vendors.TryGetValue(itemId, out var vendor))
        {
            vendor = LookupVendor(itemId);
            _vendors[itemId] = vendor;
        }

        return vendor;
    }

    public void ShowOnMap(uint itemId, Vendor vendor)
    {
        var mapLink = SeString.CreateMapLink(vendor.Territory, vendor.Map, vendor.X, vendor.Y, 0);
        var message = new SeStringBuilder();
        message.Append(SeString.CreateItemLink(itemId, false));
        message.AddText($" can be purchased from {vendor.Name} at ");
        message.Append(mapLink);
        chatGui.Print(message.BuiltString);

        if (mapLink.Payloads.OfType<MapLinkPayload>().FirstOrDefault() is { } location)
            gameGui.OpenMapWithMapLink(location);
    }

    public Vendor? FindVendorInTerritory(uint itemId, uint territory) =>
        IsAvailable ? LookupVendor(itemId, territory) : null;

    private Vendor? LookupVendor(uint itemId, uint? requiredTerritory = null)
    {
        try
        {
            var candidates = _itemVendors.InvokeFunc(itemId, true);
            if (candidates == null)
                return null;

            var residents = dataManager.GetExcelSheet<ENpcResident>();
            var territories = dataManager.GetExcelSheet<TerritoryType>();
            foreach (uint npcId in candidates.Select(candidate => candidate.NpcId).Distinct())
            {
                // The vendor list IPC can return X in both coordinate fields.
                if (_vendorLocation.InvokeFunc(npcId) is not { } location ||
                    (requiredTerritory.HasValue && location.Territory != requiredTerritory.Value) ||
                    !territories.TryGetRow(location.Territory, out var territory) || !territory.Map.IsValid ||
                    !residents.TryGetRow(npcId, out var resident))
                    continue;

                string name = resident.Singular.ExtractText();
                if (!string.IsNullOrWhiteSpace(name))
                    return new Vendor(npcId, name, location.Territory, territory.Map.RowId, location.Position.X,
                        location.Position.Y);
            }
        }
        catch (IpcNotReadyError)
        {
            return null;
        }
        catch (Exception exception)
        {
            log.Warning(exception, $"Item Vendor Location could not look up item {itemId}.");
        }

        return null;
    }

    internal readonly record struct Vendor(uint NpcId, string Name, uint Territory, uint Map, float X, float Y);
}
