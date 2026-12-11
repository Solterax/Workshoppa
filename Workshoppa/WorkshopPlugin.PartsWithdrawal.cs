using System;
using System.Collections.Generic;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;
using LLib.GameUI;
using Workshoppa.GameData;
using Workshoppa.Windows;

namespace Workshoppa;

partial class WorkshopPlugin
{
    internal bool IsWithdrawingParts => _retainerTrip?.Withdrawal != null;
    internal bool CanStartPartsWithdrawal => _clientState.IsLoggedIn && CurrentStage == Stage.Stopped &&
        _mainWindow.State == MainWindow.ButtonState.None && !_retainerTransfer.IsBusy && !IsTravellingToVendor;

    internal unsafe void StartPartsWithdrawal(IReadOnlyList<Ingredient> requested)
    {
        if (!CanStartPartsWithdrawal || requested.Count == 0)
            return;

        _withdrawWindow.Report = null;
        if (_condition[ConditionFlag.BoundByDuty] || _condition[ConditionFlag.BetweenAreas] ||
            _condition[ConditionFlag.BetweenAreas51])
        {
            _withdrawWindow.Status = "Start the withdrawal near a summoning bell outside of a duty.";
            return;
        }

        if (!RetainerTransfer.PlayerInventoryReady)
        {
            _withdrawWindow.Status = "Your inventory is still loading. Try again when it's ready.";
            return;
        }

        var withdrawal = new PartsWithdrawal(requested);
        withdrawal.RefreshInventory(RetainerTransfer.CountInInventory);
        if (withdrawal.IsComplete)
        {
            _withdrawWindow.ShowReport(withdrawal.GetReport(), "You already have the requested parts in your bags.", true);
            return;
        }

        var list = GetVisibleInventoryCycleAddon("RetainerList");
        bool listOpen = list != null && LAddon.IsAddonReady(list) &&
                        GetVisibleInventoryCycleAddon("SelectString") == null && !_retainerTransfer.IsOpen;
        if (!listOpen && (_condition[ConditionFlag.OccupiedSummoningBell] || _condition[ConditionFlag.OccupiedInEvent]))
        {
            _withdrawWindow.Status = "Close the open game menu or return to the retainer list, then try again.";
            return;
        }

        var trip = new RetainerTrip(TripReason.WithdrawParts)
        {
            Withdrawal = withdrawal,
            WithdrawalTerritory = _clientState.TerritoryType,
            WithdrawalCharacter = _playerState.ContentId,
            WithdrawalListAlreadyOpen = listOpen,
        };
        _retainerTrip = trip;
        CurrentStage = Stage.RetainerTrip;
        _continueAt = DateTime.MinValue;
        _withdrawWindow.Status = null;
    }

    internal void StopPartsWithdrawal() => StopPartsWithdrawal("Withdrawal stopped.");

    private static unsafe bool LoadWithdrawalRetainers(RetainerTrip trip, ReadOnlySpan<AtkValue> values)
    {
        var names = RetainerListSelection.GetNames(values);
        var manager = RetainerManager.Instance();
        if (names.Count == 0 && (manager == null || !manager->IsReady || manager->GetRetainerCount() != 0))
            return false;

        AddRetainerActions(trip, names, RetainerTransfer.TransferKind.WithdrawSubmarineParts);
        trip.WithdrawalRosterLoaded = true;
        return true;
    }

    private void StopPartsWithdrawal(string reason)
    {
        if (_retainerTrip is not { Withdrawal: not null } trip)
            return;

        trip.WithdrawalStopReason ??= reason;
        _mainWindow.State = MainWindow.ButtonState.None;
        if (trip.Step == TripStep.Transfer && _retainerTransfer.IsBusy)
            _retainerTransfer.Stop();
    }

    private void FinishPartsWithdrawal(RetainerTrip trip, string? reason = null)
    {
        bool sameCharacter = _clientState.IsLoggedIn && trip.WithdrawalCharacter == _playerState.ContentId;
        var withdrawal = trip.Withdrawal!;
        if (sameCharacter && RetainerTransfer.PlayerInventoryReady && !_condition[ConditionFlag.BetweenAreas] &&
            !_condition[ConditionFlag.BetweenAreas51])
            withdrawal.RefreshInventory(RetainerTransfer.CountInInventory);

        var report = withdrawal.GetReport();
        EndRetainerTrip();
        CurrentStage = Stage.Stopped;
        _mainWindow.State = MainWindow.ButtonState.None;
        _continueAt = DateTime.MinValue;
        WaitingForWorkshopVisitors = false;
        _workshopEmptySince = null;
        _withdrawWindow.ShowReport(report, reason, sameCharacter);
        if (_clientState.IsLoggedIn)
            _chatGui.Print("[Workshoppa] See the Withdraw window for the withdrawal report.");
    }
}
