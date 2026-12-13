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
            var fulfilled = report.Where(row => row.Missing == 0).Select(row => row.ItemId).ToHashSet();
            _queue.RemoveAll(item => fulfilled.Contains(item.ItemId));
        }

        if (!IsOpen)
            IsOpenAndUncollapsed = true;
    }

    public override void DrawContent()
    {
        ImGui.TextWrapped("Enter the total you want in your bags, then start near a summoning bell.");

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
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Target quantity in your inventory.");
            ImGui.SameLine();
            ImGui.TextWrapped(part.Name);
            ImGui.PopID();
        }

        if (remove != null)
            _queue.Remove(remove);
        if (ImGui.Button("Import from clipboard"))
            ImportClipboard();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("One part per line, for example 32x Shark-class Stern. Adds to the current queue.");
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
                AddQuantity(part, 1);
                _search = string.Empty;
            }
        }

        ImGui.EndCombo();
    }

    private void ImportClipboard()
    {
        string? clipboard = QueueClipboard.GetText();
        if (string.IsNullOrWhiteSpace(clipboard))
        {
            Status = "The clipboard does not contain a withdrawal list.";
            return;
        }

        int imported = 0;
        int skipped = 0;
        foreach (string line in clipboard.ReplaceLineEndings().Split(Environment.NewLine,
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (QueueClipboard.TryParseLine(line, out int quantity, out string name) && quantity > 0 &&
                _parts.Value.FirstOrDefault(part => part.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } part &&
                AddQuantity(part, quantity))
                imported++;
            else
                skipped++;
        }

        Status = $"Imported {imported:N0} line(s)." +
                 (skipped > 0 ? $" Skipped {skipped:N0} with an invalid part name or quantity." : string.Empty);
    }

    private bool AddQuantity(Ingredient part, int quantity)
    {
        var queued = _queue.FirstOrDefault(item => item.ItemId == part.ItemId);
        if (queued != null)
        {
            if (quantity > Configuration.MaximumAutomaticBatchSize - queued.TotalQuantity)
                return false;
            queued.TotalQuantity += quantity;
        }
        else
        {
            _queue.Add(new Ingredient
            {
                ItemId = part.ItemId, Name = part.Name, IconId = part.IconId, Type = part.Type, TotalQuantity = quantity,
            });
        }

        return true;
    }

    private static void DrawReport(IReadOnlyList<PartsWithdrawal.Result> report)
    {
        ImGui.Separator();
        ImGui.TextUnformatted("Withdrawal report");
        if (!ImGui.BeginTable("##WithdrawalReport", 4, ImGuiTableFlags.RowBg))
            return;

        ImGui.TableSetupColumn("Submarine part", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Withdrawn", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("In bags", ImGuiTableColumnFlags.WidthFixed);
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
            ImGui.TextUnformatted($"{result.InBags:N0}");
            ImGui.TableSetColumnIndex(3);
            ImGui.TextUnformatted($"{result.Missing:N0}");
        }
        ImGui.EndTable();
    }
}
