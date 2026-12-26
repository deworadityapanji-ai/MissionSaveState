using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.UI;
using UnityEngine;

namespace MissionSaveState;

internal static class CampaignRestorePatches
{
    private static CampaignProgress Current => RestorePatches.StateFor(MissionManager.CurrentMission)?.Campaign;
    private static int Version => RestorePatches.StateFor(MissionManager.CurrentMission)?.Version ?? 2;
    private static readonly ConditionalWeakTable<Player, object> ShownJoinMenus = new ConditionalWeakTable<Player, object>();

    [HarmonyPatch(typeof(MissionManager), nameof(MissionManager.StartMission))]
    private static class StartupPatch
    {
        private static void Postfix()
        {
            CampaignProgress.Try(RestorePatches.Log, "run campaign restore after mission startup", RestoreCampaign);
            CampaignProgress.Try(RestorePatches.Log, "restore hangars after mission startup", () =>
            {
                var mission = MissionManager.CurrentMission;
                HangarProgress.RestoreStartup(RestorePatches.StateFor(mission), mission, RestorePatches.Log);
            });
            CampaignProgress.Try(RestorePatches.Log, "report restored unit state", UnitContinuityPatches.ReportStartup);
            CampaignProgress.Try(RestorePatches.Log, "restore known units", RestoreTracking);
        }
    }

    private static void RestoreTracking()
    {
        var state = RestorePatches.StateFor(MissionManager.CurrentMission);
        var manager = NetworkSceneSingleton<MissionManager>.i;
        if (state?.Tracking == null || manager == null || !manager.IsServer || !MissionManager.IsRunning)
            return;
        var tracking = state.Tracking;
        state.Tracking = null;
        RestorePatches.Log.LogInfo($"Restored {tracking.Apply(RestorePatches.Log)} units known to the factions.");
    }

    private static void RestoreCampaign()
    {
        var campaign = Current;
        var manager = NetworkSceneSingleton<MissionManager>.i;
        if (campaign == null || campaign.StartupFinished || manager == null || !manager.IsServer
            || !MissionManager.IsRunning)
            return;

        var log = RestorePatches.Log;
        int clocks = 0;
        int escalations = 0;
        int factions = 0;
        int factories = 0;
        CampaignProgress.ApplyFloat(log, "elapsed mission time", campaign.ElapsedSeconds, elapsed =>
        {
            if (elapsed < 0f)
                throw new InvalidOperationException("Mission time is negative.");
            if (GameManager.gameState == GameState.SinglePlayer)
                campaign.SceneTimeOffset = elapsed - Time.timeSinceLevelLoad;
            else
                manager.NetworkmultiplayerStartTime = manager.NetworkTime.Time - elapsed;
            clocks++;
        });
        CampaignProgress.ApplyFloat(log, "mission escalation", campaign.Escalation, value =>
        {
            // Assign the sync var directly so crossing a saved threshold does not replay the announcement.
            manager.NetworkcurrentEscalation = value;
            escalations++;
        });
        if (campaign.Factions != null)
        {
            foreach (var entry in campaign.Factions)
            {
                CampaignProgress.Try(log, $"restore faction '{entry.Key}'", () =>
                {
                    var hq = FactionRegistry.HqFromName(entry.Key);
                    if (hq == null || entry.Value == null)
                        throw new InvalidOperationException("No matching faction or saved record.");
                    entry.Value.Apply(entry.Key, hq, log);
                    factions++;
                });
            }
        }
        CampaignProgress.Try(log, "restore factory schedule", () =>
            factories = FactoryProgress.Restore(campaign.Factories, manager, log));
        if (campaign.Ammo?.Count > 0)
            campaign.AmmoWarningAt = Time.realtimeSinceStartup + 60f;
        campaign.StartupFinished = true;
        CampaignProgress.Try(log, "restore the local player ledger", () =>
        {
            if (campaign.Player != null && !ApplyLedger(campaign, campaign.StartedPlayer) && !campaign.MissingPlayerFactionWarned)
                log.LogWarning($"Sidecar player ledger awaiting the local player in saved faction '{campaign.Player.Faction ?? "<none>"}'.");
        });
        log.LogInfo($"Restored sidecar v{Version} campaign for '{MissionManager.CurrentMission.Name}': " +
            $"{factions} faction records, {escalations} escalation values, {factories} factory timers, " +
            $"{(campaign.LedgerApplied ? 1 : 0)} player ledgers, {clocks} mission clocks.");
    }

    [HarmonyPatch]
    private static class ArmedUnitReadyPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(Aircraft), "OnStartClient");
            yield return AccessTools.DeclaredMethod(typeof(GroundVehicle), "OnStartClient");
            yield return AccessTools.DeclaredMethod(typeof(Ship), "OnStartClient");
        }

        private static void Postfix(Unit __instance)
        {
            if (!__instance.IsServer)
                return;

            var log = RestorePatches.Log;
            // The host runs these callbacks too. All onInitialize listeners have finished,
            // and the spawner has assigned UniqueName even if AfterSpawn has not linked the record yet.
            string name = __instance.UniqueName;
            CampaignProgress.Try(log, $"restore ammo for '{name}'", () =>
            {
                var pending = Current?.Ammo;
                if (pending == null || string.IsNullOrEmpty(name) || !pending.TryGetValue(name, out var ammo))
                    return;
                if (ammo == null)
                    throw new InvalidOperationException("Missing saved ammo record.");
                if (!ammo.Apply(name, __instance, log))
                    return;

                pending.Remove(name);
                log.LogInfo($"Restored sidecar v{Version} ammo for '{name}'.");
            });
            CampaignProgress.Try(log, $"restore surviving unit state for '{name}'", () =>
                UnitContinuityPatches.AfterUnitReady(__instance));
        }
    }

    internal static void WarnPendingAmmo()
    {
        var campaign = Current;
        if (campaign?.AmmoWarningAt == null || !MissionManager.IsRunning
            || Time.realtimeSinceStartup < campaign.AmmoWarningAt.Value)
            return;

        campaign.AmmoWarningAt = null;
        var pending = campaign.Ammo;
        if (pending?.Count > 0)
        {
            CampaignProgress.Try(RestorePatches.Log, "report pending ammo entries", () =>
                RestorePatches.Log.LogWarning($"Sidecar ammo still pending after 60 seconds ({pending.Count}): " +
                    string.Join(", ", pending.Keys.OrderBy(name => name, StringComparer.Ordinal)) + "."));
        }
    }

    [HarmonyPatch(typeof(NetworkManagerNuclearOption), "ServerMissionStartPlayer")]
    private static class PlayerStartupPatch
    {
        private static void Postfix(Player player)
        {
            var log = RestorePatches.Log;
            CampaignProgress.Try(log, "restore the local ledger after player startup", () =>
            {
                var campaign = Current;
                if (campaign?.Player == null || !player.IsServer || !player.IsHostPlayer)
                    return;
                campaign.StartedPlayer = player;
                CampaignProgress.Try(log, "join the saved player faction", () => AutoJoinSavedFaction(campaign, player));
                if (campaign.StartupFinished && ApplyLedger(campaign, player))
                    log.LogInfo($"Restored sidecar v{Version} local player ledger after player startup for '{player.HQ?.faction.factionName ?? "<none>"}'.");
            });
        }
    }

    private static FactionHQ ResolveSavedFaction(CampaignProgress campaign)
    {
        string name = campaign?.Player?.Faction;
        if (string.IsNullOrEmpty(name))
            return null;

        var faction = FactionRegistry.FactionFromName(name);
        if (faction != null && FactionRegistry.HQLookup.TryGetValue(faction, out var hq) && hq != null)
            return hq;

        if (!campaign.MissingPlayerFactionWarned)
        {
            campaign.MissingPlayerFactionWarned = true;
            RestorePatches.Log.LogWarning($"Sidecar saved player faction '{name}' was not found. Using vanilla faction selection.");
        }
        return null;
    }

    private static void AutoJoinSavedFaction(CampaignProgress campaign, Player player)
    {
        var hq = ResolveSavedFaction(campaign);
        if (hq == null || player.HQ != null)
            return;

        player.SetFaction(hq, skipPreventJoin: true);
        if (player.HQ != hq)
            return;

        var log = RestorePatches.Log;
        log.LogInfo($"Restored sidecar v{Version} player faction '{hq.faction.factionName}'");
        if (player.IsLocalPlayer && ShownJoinMenus.TryGetValue(player, out _))
        {
            CampaignProgress.Try(log, "set the saved faction's starting camera", () =>
            {
                var camera = SceneSingleton<CameraStateManager>.i;
                if (camera != null && camera.currentState is CameraFreeState
                    && MissionManager.CurrentMission.TryGetFaction(hq.faction.factionName, out var faction)
                    && faction.cameraStartPosition.IsOverride)
                    camera.SetCameraPosition(faction.cameraStartPosition.Value);
            });
            CampaignProgress.Try(log, "start the saved faction's music", () =>
                MusicManager.i.CrossFadeMusic(NetworkSceneSingleton<LevelInfo>.i.LoadedMapSettings.GetStartMusic(hq.faction),
                    2f, 0f, repeat: false, allowReplay: false, replacePlaying: true));
            CampaignProgress.Try(log, "set the map to the saved faction", () => SceneSingleton<DynamicMap>.i.SetFaction(hq));
            CampaignProgress.Try(log, "close the faction join menu", () =>
            {
                var menu = SceneSingleton<LeaderboardMenu>.i;
                if (menu != null && menu.gameObject.activeSelf
                    && (MenuMode)AccessTools.Field(typeof(LeaderboardMenu), "currentMode").GetValue(menu) == MenuMode.Join)
                    menu.Close();
            });
            CampaignProgress.Try(log, "show the faction map", () => SceneSingleton<DynamicMap>.i.Maximize());
        }
    }

    [HarmonyPatch(typeof(GameplayUI), nameof(GameplayUI.ShowJoinMenu))]
    private static class JoinMenuShownPatch
    {
        private static void Postfix()
        {
            if (GameManager.GetLocalPlayer<Player>(out var player) && player.IsServer && player.IsHostPlayer)
                ShownJoinMenus.GetOrCreateValue(player);
        }
    }

    private static bool AllowFactionChoice(Player player, FactionHQ requested)
    {
        if (requested == null || player == null || !player.IsServer || !player.IsHostPlayer)
            return true;
        try
        {
            var saved = ResolveSavedFaction(Current);
            if (saved == null || string.Equals(saved.faction.factionName, requested.faction.factionName, StringComparison.Ordinal))
                return true;

            RestorePatches.Log.LogInfo($"Sidecar blocked joining '{requested.faction.factionName}'. Saved player faction is '{saved.faction.factionName}'.");
            return false;
        }
        catch (Exception ex)
        {
            RestorePatches.Log.LogWarning($"Sidecar could not check the saved faction: {ex.Message}");
            return true;
        }
    }

    [HarmonyPatch(typeof(LeaderboardMenu), nameof(LeaderboardMenu.JoinFactionCallback))]
    private static class JoinButtonPatch
    {
        private static bool Prefix(FactionHQ HQ) =>
            !GameManager.GetLocalPlayer<Player>(out var player) || AllowFactionChoice(player, HQ);
    }

    [HarmonyPatch(typeof(Player), "ValidateFactionChange")]
    private static class FactionValidationPatch
    {
        private static bool Prefix(Player __instance, FactionHQ newHQ, ref bool __result)
        {
            if (AllowFactionChoice(__instance, newHQ))
                return true;
            __result = false;
            return false;
        }
    }

    [HarmonyPatch(typeof(MissionManager), nameof(MissionManager.MissionTime), MethodType.Getter)]
    private static class SceneTimePatch
    {
        private static void Postfix(MissionManager __instance, ref float __result)
        {
            if (GameManager.gameState != GameState.SinglePlayer || !__instance.IsServer)
                return;
            try
            {
                var offset = Current?.SceneTimeOffset;
                if (offset.HasValue)
                    __result += offset.Value;
            }
            catch (Exception ex)
            {
                RestorePatches.Log.LogWarning($"Sidecar could not read the mission clock offset: {ex.Message}");
            }
        }
    }

    [HarmonyPatch(typeof(Player), "ServerApplyFaction")]
    private static class LocalFactionJoinPatch
    {
        private static void Prefix(Player __instance, FactionHQ newHQ, out (float Funds, float? Allocation)? __state)
        {
            __state = null;
            try
            {
                var campaign = Current;
                var allocation = campaign?.Player?.Allocation;
                if (campaign != null && !campaign.LedgerApplied && __instance.IsServer && __instance.IsHostPlayer
                    && newHQ != null && !string.IsNullOrEmpty(campaign.Player?.Faction)
                    && campaign.Player.Faction == newHQ.faction.factionName)
                {
                    // When the optional allocation is missing, also undo the native player credit.
                    float? previousAllocation = allocation.HasValue && CampaignProgress.IsFinite(allocation.Value)
                        ? (float?)null : __instance.Allocation;
                    __state = (newHQ.factionFunds, previousAllocation);
                }
            }
            catch (Exception ex)
            {
                RestorePatches.Log.LogWarning($"Sidecar could not track the local join allowance: {ex.Message}");
            }
        }

        private static void Postfix(Player __instance, FactionHQ newHQ, (float Funds, float? Allocation)? __state)
        {
            var log = RestorePatches.Log;
            var beforeJoin = __state;
            CampaignProgress.Try(log, "offset the restored player's native join debit", () =>
            {
                if (beforeJoin.HasValue)
                    newHQ.SetFunds(beforeJoin.Value.Funds);
            });
            CampaignProgress.Try(log, "offset the native allowance when saved allocation is absent", () =>
            {
                if (beforeJoin?.Allocation is float allocation)
                    __instance.SetAllocation(allocation);
            });
            CampaignProgress.Try(log, "restore the local ledger after faction join", () =>
            {
                var campaign = Current;
                if (campaign?.StartupFinished == true && !campaign.LedgerApplied
                    && __instance.IsServer && __instance.IsHostPlayer && ApplyLedger(campaign, __instance))
                    log.LogInfo($"Restored sidecar v{Version} local player ledger after joining '{newHQ.faction.factionName}'.");
            });
        }
    }

    private static bool ApplyLedger(CampaignProgress campaign, Player player)
    {
        var ledger = campaign.Player;
        if (ledger == null || campaign.LedgerApplied || player == null || campaign.StartedPlayer != player || !player.IsServer
            || ledger.Faction != player.HQ?.faction.factionName)
            return false;
        campaign.LedgerApplied = ledger.Apply(player, RestorePatches.Log);
        return campaign.LedgerApplied;
    }
}
