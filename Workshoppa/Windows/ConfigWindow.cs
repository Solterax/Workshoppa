using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using LLib.ImGui;

namespace Workshoppa.Windows;

internal sealed class ConfigWindow : LWindow, IPersistableWindowConfig
{
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly Configuration _configuration;
    private readonly QueueCompletionNotification _queueNotification;
    private readonly Func<bool> _isCrafting;
    private readonly Func<RetainerPreferences?> _retainerPreferences;

    public ConfigWindow(IDalamudPluginInterface pluginInterface, Configuration configuration,
        QueueCompletionNotification queueNotification, Func<bool> isCrafting,
        Func<RetainerPreferences?> retainerPreferences)
        : base("Workshoppa - Configuration###WorkshoppaConfigWindow")

    {
        _pluginInterface = pluginInterface;
        _configuration = configuration;
        _queueNotification = queueNotification;
        _isCrafting = isCrafting;
        _retainerPreferences = retainerPreferences;

        Position = new Vector2(100, 100);
        PositionCondition = ImGuiCond.FirstUseEver;
        Flags = ImGuiWindowFlags.AlwaysAutoResize;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(270, 50),
        };
    }

    public WindowConfig WindowConfig => _configuration.ConfigWindowConfig;

    public override void DrawContent()
    {
        bool enableRepairKitCalculator = _configuration.EnableRepairKitCalculator;
        if (ImGui.Checkbox("Enable Repair Kit Calculator", ref enableRepairKitCalculator))
        {
            _configuration.EnableRepairKitCalculator = enableRepairKitCalculator;
            _pluginInterface.SavePluginConfig(_configuration);
        }

        bool enableCeruleumTankCalculator = _configuration.EnableCeruleumTankCalculator;
        if (ImGui.Checkbox("Enable Ceruleum Tank Calculator", ref enableCeruleumTankCalculator))
        {
            _configuration.EnableCeruleumTankCalculator = enableCeruleumTankCalculator;
            _pluginInterface.SavePluginConfig(_configuration);
        }

        bool notifyInBackground = _configuration.NotifyOnQueueCompletionInBackground;
        if (ImGui.Checkbox("Desktop alerts for queue completion and failure in the background", ref notifyInBackground))
        {
            _configuration.NotifyOnQueueCompletionInBackground = notifyInBackground;
            _pluginInterface.SavePluginConfig(_configuration);
        }

        bool usePopup = _configuration.UseWorkshoppaDesktopPopup;
        if (ImGui.Checkbox("Use Workshoppa desktop popup", ref usePopup))
        {
            _configuration.UseWorkshoppaDesktopPopup = usePopup;
            _pluginInterface.SavePluginConfig(_configuration);
        }

        if (ImGui.Button("Test desktop alert (3s)"))
            _queueNotification.ScheduleTest(_pluginInterface.UiBuilder.WindowHandlePtr);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Switch away from FFXIV to test the banner and taskbar flash.");
        if (!usePopup)
            ImGui.TextDisabled(_queueNotification.UsesNotificationMaster
                ? "Desktop alerts use NotificationMaster."
                : "Desktop alerts use Windows directly.");
        if (_queueNotification.TestStatus is { } testStatus)
            ImGui.TextWrapped(testStatus);

        ImGui.Separator();
        bool travelToVendors = _configuration.TravelToMaterialVendors;
        if (ImGui.Checkbox("Travel to material vendors", ref travelToVendors))
        {
            _configuration.TravelToMaterialVendors = travelToVendors;
            _pluginInterface.SavePluginConfig(_configuration);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Click a missing material in Check Inventory to travel using Lifestream and vnavmesh.");

        ImGui.BeginDisabled(_isCrafting());
        bool automatic = _configuration.AutomateRetainers;
        if (ImGui.Checkbox("Automate crafting and retainer trips", ref automatic))
        {
            _configuration.AutomateRetainers = automatic;
            _pluginInterface.SavePluginConfig(_configuration);
        }
        if (automatic)
        {
            int batchSize = _configuration.CraftBatchSize;
            ImGui.SetNextItemWidth(115);
            if (ImGui.InputInt("Crafts per batch", ref batchSize))
            {
                _configuration.AutomaticBatchSize = Math.Clamp(batchSize, 1, Configuration.MaximumAutomaticBatchSize);
                _pluginInterface.SavePluginConfig(_configuration);
            }
            DrawRetainerPriorities();
        }
        ImGui.EndDisabled();
    }

    private void DrawRetainerPriorities()
    {
        if (_retainerPreferences() is not { } preferences)
        {
            ImGui.TextWrapped("Open a summoning bell to load this character's retainers.");
            return;
        }

        if (preferences.Materials.Count == 0)
        {
            ImGui.TextDisabled("This character has no retainers.");
            return;
        }

        ImGui.TextWrapped("Click to enable or disable. Drag to set priority, highest first.");
        if (!ImGui.BeginTable("##RetainerPriorities", 2, ImGuiTableFlags.SizingFixedSame))
            return;

        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.TextUnformatted("Materials");
        ImGui.TableSetColumnIndex(1);
        ImGui.TextUnformatted("Submarine parts");

        (ulong Id, int Index)? materialDrop = null;
        (ulong Id, int Index)? partsDrop = null;
        float width = 160 * ImGui.GetIO().FontGlobalScale;
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 2);
        for (int index = 0; index < Math.Max(preferences.Materials.Count, preferences.SubmarineParts.Count); index++)
        {
            ImGui.TableNextRow();
            if (ImGui.TableSetColumnIndex(0) && index < preferences.Materials.Count &&
                DrawRetainerButton(preferences.Materials[index], "WS_MATERIAL_RETAINER", width) is { } materialId)
                materialDrop = (materialId, index);
            if (ImGui.TableSetColumnIndex(1) && index < preferences.SubmarineParts.Count &&
                DrawRetainerButton(preferences.SubmarineParts[index], "WS_PART_RETAINER", width) is { } partId)
                partsDrop = (partId, index);
        }
        ImGui.PopStyleVar();
        ImGui.EndTable();

        ApplyRetainerDrop(preferences.Materials, materialDrop);
        ApplyRetainerDrop(preferences.SubmarineParts, partsDrop);
    }

    private unsafe ulong? DrawRetainerButton(RetainerPreference retainer, string payloadType, float width)
    {
        ImGui.PushID(payloadType);
        Vector4 border = retainer.Enabled ? new(0.30f, 0.78f, 0.40f, 1) : new(0.88f, 0.29f, 0.29f, 1);
        ImGui.PushStyleColor(ImGuiCol.Border, border);
        if (ImGui.Button($"{retainer.Name}##{retainer.Id}", new Vector2(width, 0)))
        {
            retainer.Enabled = !retainer.Enabled;
            _pluginInterface.SavePluginConfig(_configuration);
        }
        ImGui.PopStyleColor();

        if (ImGui.BeginDragDropSource())
        {
            ulong id = retainer.Id;
            ImGui.SetDragDropPayload(payloadType, new ReadOnlySpan<byte>(&id, sizeof(ulong)));
            ImGui.TextUnformatted(retainer.Name);
            ImGui.EndDragDropSource();
        }

        ulong? droppedId = null;
        if (ImGui.BeginDragDropTarget())
        {
            var payload = ImGui.AcceptDragDropPayload(payloadType);
            if (!payload.IsNull && payload.DataSize == sizeof(ulong))
                droppedId = *(ulong*)payload.Data;
            ImGui.EndDragDropTarget();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(retainer.Enabled ? "Enabled" : "Disabled");
        ImGui.PopID();
        return droppedId;
    }

    private void ApplyRetainerDrop(List<RetainerPreference> retainers, (ulong Id, int Index)? drop)
    {
        if (drop is not { } target)
            return;

        int source = retainers.FindIndex(entry => entry.Id == target.Id);
        if (source >= 0 && source != target.Index)
        {
            var moved = retainers[source];
            retainers.RemoveAt(source);
            retainers.Insert(target.Index, moved);
            _pluginInterface.SavePluginConfig(_configuration);
        }
    }

    public void SaveWindowConfig() => _pluginInterface.SavePluginConfig(_configuration);
}
