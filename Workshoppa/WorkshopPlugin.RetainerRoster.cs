using System.Collections.Generic;
using System.Diagnostics;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace Workshoppa;

partial class WorkshopPlugin
{
    private ulong _retainerRosterCharacter;
    private long _retainerRosterCheckedAt;

    private RetainerPreferences? GetCurrentRetainerPreferences() =>
        _clientState.IsLoggedIn &&
        _configuration.RetainersByCharacter.TryGetValue(_playerState.ContentId, out var preferences)
            ? preferences
            : null;

    private unsafe void RefreshRetainerRoster()
    {
        ulong contentId = _playerState.ContentId;
        if (!_clientState.IsLoggedIn || contentId == 0 || _objectTable.LocalPlayer == null ||
            (contentId == _retainerRosterCharacter && Stopwatch.GetElapsedTime(_retainerRosterCheckedAt).TotalSeconds < 1))
            return;

        _retainerRosterCharacter = contentId;
        _retainerRosterCheckedAt = Stopwatch.GetTimestamp();
        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady)
            return;

        int count = manager->GetRetainerCount();
        if (count == 0 && !_condition[ConditionFlag.OccupiedSummoningBell])
            return;

        List<OwnedRetainer> roster = new(count);
        for (uint i = 0; i < count; i++)
        {
            var retainer = manager->GetRetainerBySortedIndex(i);
            if (retainer == null || retainer->RetainerId == 0 || string.IsNullOrWhiteSpace(retainer->NameString))
                return;

            roster.Add(new OwnedRetainer(retainer->RetainerId, retainer->NameString));
        }

        if (_configuration.RetainersByCharacter.TryGetValue(contentId, out var preferences))
        {
            if (preferences.Sync(roster))
                _pluginInterface.SavePluginConfig(_configuration);
            return;
        }

        var (materials, parts) = _configuration.GetRetainerNames(contentId);
        _configuration.RetainersByCharacter.Add(contentId, RetainerPreferences.FromLegacy(roster, materials, parts));
        _pluginInterface.SavePluginConfig(_configuration);
    }
}
