using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using LLib.ImGui;
using Lumina.Excel.Sheets;
using Workshoppa.GameData;

namespace Workshoppa.Windows;

internal sealed class WithdrawWindow : LWindow
{
    private readonly WorkshopPlugin _plugin;
    private readonly Lazy<Ingredient[]> _parts;
    private readonly List<Ingredient> _queue = new();
    private string _search = string.Empty;

    public WithdrawWindow(WorkshopPlugin plugin, IDataManager dataManager)
        : base("Workshoppa - Withdraw###WorkshoppaWithdrawWindow")
    {
        _plugin = plugin;
        _parts = new(() => dataManager.GetExcelSheet<Item>().Where(RetainerTransfer.IsSubmarinePart)
            .Select(item => new Ingredient
            {
                ItemId = item.RowId,
                IconId = item.Icon,
                Name = item.Name.ExtractText(),
                Type = Ingredient.EType.Other,
                TotalQuantity = 1,
            }).Where(item => !string.IsNullOrWhiteSpace(item.Name)).OrderBy(item => item.Name).ToArray());
        Size = new Vector2(460, 340);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public string? Status { get; set; }
    public IReadOnlyList<PartsWithdrawal.Result>? Report { get; set; }

    public void ShowReport(IReadOnlyList<PartsWithdrawal.Result> report, string? reason, bool updateQueue)
    {
        Report = report;
        Status = reason;
        if (updateQueue)
        {
            var remaining = report.ToDictionary(row => row.ItemId, row => row.Missing);
            foreach (var part in _queue)
                part.TotalQuantity = remaining[part.ItemId];
            _queue.RemoveAll(item => item.TotalQuantity == 0);
        }

        IsOpenAndUncollapsed = true;
    }

    public override void DrawContent()
    {
        ImGui.TextWrapped("Queue submarine parts, then start near a summoning bell.");

        bool active = _plugin.IsWithdrawingParts;
        ImGui.BeginDisabled(active);
        Ingredient? remove = null;
        foreach (var part in _queue)
        {
            ImGui.PushID((int)part.ItemId);
            if (ImGui.SmallButton("×"))
                remove = part;
            ImGui.SameLine();
            ImGui.SetNextItemWidth(105);
            int quantity = part.TotalQuantity;
            if (ImGui.InputInt("##Quantity", ref quantity))
                part.TotalQuantity = Math.Clamp(quantity, 1, Configuration.MaximumAutomaticBatchSize);
            ImGui.SameLine();
            ImGui.TextWrapped(part.Name);
            ImGui.PopID();
        }

        if (remove != null)
            _queue.Remove(remove);
        DrawPartPicker();
        ImGui.EndDisabled();

        if (active)
        {
            if (ImGui.Button("Stop withdrawal"))
                _plugin.StopPartsWithdrawal();
            if (_plugin.RetainerTripStatus is { } progress)
                ImGui.TextWrapped(progress);
        }
        else
        {
            ImGui.BeginDisabled(_queue.Count == 0 || !_plugin.CanStartPartsWithdrawal);
            if (ImGui.Button("Start withdrawal"))
                _plugin.StartPartsWithdrawal(_queue.ToArray());
            ImGui.EndDisabled();
        }

        if (Status != null)
            ImGui.TextWrapped(Status);
        if (Report != null)
            DrawReport(Report);
    }

    private void DrawPartPicker()
    {
        ImGui.SetNextItemWidth(-1);
        if (!ImGui.BeginCombo("##AddPart", "Add submarine part…"))
            return;

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##SearchParts", "Search parts…", ref _search, 100);
        foreach (var part in _parts.Value)
        {
            if (!part.Name.Contains(_search, StringComparison.OrdinalIgnoreCase) ||
                _queue.Any(existing => existing.ItemId == part.ItemId))
                continue;

            if (ImGui.Selectable($"{part.Name}##{part.ItemId}"))
            {
                _queue.Add(new Ingredient
                {
                    ItemId = part.ItemId, Name = part.Name, IconId = part.IconId, Type = part.Type, TotalQuantity = 1,
                });
                _search = string.Empty;
            }
        }

        ImGui.EndCombo();
    }

    private static void DrawReport(IReadOnlyList<PartsWithdrawal.Result> report)
    {
        ImGui.Separator();
        ImGui.TextUnformatted("Withdrawal report");
        if (!ImGui.BeginTable("##WithdrawalReport", 3, ImGuiTableFlags.RowBg))
            return;

        ImGui.TableSetupColumn("Submarine part", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Withdrawn", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("Missing", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableHeadersRow();
        foreach (var result in report)
        {
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            ImGui.TextWrapped(result.Name);
            ImGui.TableSetColumnIndex(1);
            ImGui.TextUnformatted($"{result.Withdrawn:N0}");
            ImGui.TableSetColumnIndex(2);
            ImGui.TextUnformatted($"{result.Missing:N0}");
        }
        ImGui.EndTable();
    }
}
