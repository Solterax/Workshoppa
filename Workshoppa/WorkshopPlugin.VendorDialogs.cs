using System;
using System.Diagnostics;
using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using LLib.GameUI;
using Workshoppa.GameData;

namespace Workshoppa;

partial class WorkshopPlugin
{
    private unsafe void UpdateVendorDialog(VendorTrip trip, VendorShopping shopping)
    {
        if (Environment.TickCount64 < shopping.NextPurchaseAt || HasVendorPurchasePrompt())
            return;

        shopping.NextPurchaseAt = Environment.TickCount64 + 350;
        var addon = GetVisibleInventoryCycleAddon("SelectIconString");
        bool icons = addon != null;
        if (!icons)
            addon = GetVisibleInventoryCycleAddon("SelectString");

        if (addon == null)
        {
            AdvanceVendorTalk(shopping);
            return;
        }

        if (!LAddon.IsAddonReady(addon))
            return;

        var menu = icons
            ? &((AddonSelectIconString*)addon)->PopupMenu.PopupMenu
            : &((AddonSelectString*)addon)->PopupMenu.PopupMenu;
        if (menu->EntryNames == null || menu->EntryCount is <= 0 or > 64)
            return;

        var entries = new string[menu->EntryCount];
        for (int i = 0; i < entries.Length; i++)
        {
            var name = menu->EntryNames[i];
            entries[i] = name.HasValue
                ? VendorMenuRoute.Normalize(MemoryHelper.ReadSeStringNullTerminated(new nint(name)).TextValue)
                : string.Empty;
        }

        // Addon IDs can be reused between pages. Never send a second choice to a
        // page while it is fading, and only back out of menus we entered.
        string page = string.Join("\n", entries);
        if (shopping.Closing)
        {
            if (shopping.SelectedPages.Remove(page))
                addon->FireCallbackInt(-1);
            return;
        }

        if (shopping.SelectedPages.Contains(page))
            return;

        int choice = shopping.Route?.Choose(entries) ?? -1;
        if (choice < 0)
        {
            if (shopping.UnknownPage != page)
            {
                _pluginLog.Warning($"No matching shop option for NPC {trip.Vendor.NpcId}, item {trip.ItemId}. " +
                                   $"Visible options: {string.Join(" | ", entries)}");
                shopping.UnknownPage = page;
            }
            return;
        }

        if (menu->List != null && (choice >= menu->List->ListLength || menu->List->GetItemDisabledState(choice)))
            return;

        _pluginLog.Information($"Selecting '{entries[choice]}' at {trip.Vendor.Name} for item {trip.ItemId}.");
        shopping.SelectedPages.Add(page);
        shopping.UnknownPage = null;
        shopping.LastProgress = Stopwatch.GetTimestamp();
        var value = new AtkValue { Type = AtkValueType.Int, Int = choice };
        addon->FireCallback(1, &value, true);
    }

    private unsafe void AdvanceVendorTalk(VendorShopping shopping)
    {
        var talk = GetVisibleInventoryCycleAddon("Talk");
        if (talk == null || !LAddon.IsAddonReady(talk) || shopping.Route == null || shopping.TalkClicks >= 8)
            return;

        var scene = EventFramework.Instance();
        var stage = AtkStage.Instance();
        if (scene == null || stage == null || scene->SceneGameObjectId.Id != shopping.NpcObjectId)
            return;

        // Advance only this vendor's dialogue, never a choice or confirmation.
        var click = new AtkEvent
        {
            Listener = (AtkEventListener*)talk,
            Target = &stage->AtkEventTarget,
            State = new() { StateFlags = AtkEventStateFlags.Pooled | AtkEventStateFlags.Unk3 },
        };
        AtkEventData data = default;
        shopping.TalkClicks++;
        shopping.NextPurchaseAt = Environment.TickCount64 + 600;
        talk->ReceiveEvent(AtkEventType.MouseDown, 0, &click, &data);
        talk->ReceiveEvent(AtkEventType.MouseClick, 0, &click, &data);
        talk->ReceiveEvent(AtkEventType.MouseUp, 0, &click, &data);
    }
}
