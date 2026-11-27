using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.UI;
using UnityEngine.UI;

namespace MissionSaveState;

internal static class PauseAndExitPatches
{
    private static readonly ConditionalWeakTable<LeaderboardMenu, PauseButtons> Buttons =
        new ConditionalWeakTable<LeaderboardMenu, PauseButtons>();

    [HarmonyPatch(typeof(LeaderboardMenu), nameof(LeaderboardMenu.Open))]
    private static class OpenPause
    {
        private static void Postfix(LeaderboardMenu __instance, MenuMode mode)
        {
            Button save = null;
            Button quickLoad = null;
            try
            {
                bool resumeMode = mode == MenuMode.Leaderboard;
                if (!Buttons.TryGetValue(__instance, out var binding) && resumeMode)
                {
                    var primary = (Button)AccessTools.DeclaredField(typeof(LeaderboardMenu), "primaryActionButton")
                        .GetValue(__instance);
                    int index = primary.transform.GetSiblingIndex() + 1;
                    save = SaveMenuPatches.Clone(primary, "Save Mission", index,
                        () => Plugin.Instance?.RequestSave());
                    quickLoad = SaveMenuPatches.Clone(primary, "Quick Load", index + 1,
                        () => Plugin.Instance?.RequestQuickLoad());
                    binding = new PauseButtons(primary, save, quickLoad);
                    Buttons.Add(__instance, binding);
                    save = quickLoad = null;
                }
                if (binding != null)
                {
                    binding.ResumeMode = resumeMode;
                    binding.Refresh();
                }
            }
            catch (Exception ex)
            {
                if (save != null)
                    UnityEngine.Object.Destroy(save.gameObject);
                if (quickLoad != null)
                    UnityEngine.Object.Destroy(quickLoad.gameObject);
                RestorePatches.Log?.LogWarning($"Could not add save and quick-load buttons to the pause menu: {ex}");
            }
        }
    }

    [HarmonyPatch(typeof(LeaderboardMenu), "Update")]
    private static class RefreshPause
    {
        private static void Postfix(LeaderboardMenu __instance)
        {
            if (!Buttons.TryGetValue(__instance, out var binding) || !binding.ResumeMode)
                return;
            try
            {
                binding.Refresh();
            }
            catch (Exception ex)
            {
                binding.ResumeMode = false;
                RestorePatches.Log?.LogWarning($"Could not update save and quick-load buttons in the pause menu: {ex}");
                CampaignProgress.Try(RestorePatches.Log, "hide the unavailable pause buttons", binding.Refresh);
            }
        }
    }

    private sealed class PauseButtons
    {
        private readonly Button save;
        private readonly SaveMenuPatches.MenuButtons buttons;
        private int appliedRevision = -1;
        private bool showSave;
        private bool showQuickLoad;
        internal bool ResumeMode;

        internal PauseButtons(Button primary, Button save, Button quickLoad)
        {
            this.save = save;
            buttons = new SaveMenuPatches.MenuButtons(primary, save, quickLoad);
        }

        internal void Refresh()
        {
            var plugin = Plugin.Instance;
            int revision = plugin?.PauseMenuSettingsRevision ?? 0;
            if (appliedRevision != revision)
            {
                appliedRevision = revision;
                showSave = plugin?.ShowPauseSaveButton ?? true;
                showQuickLoad = plugin?.ShowPauseQuickLoadButton ?? true;
            }
            buttons.SetVisible(ResumeMode && showSave && plugin?.CanOfferSave() == true,
                ResumeMode && showQuickLoad && plugin?.CanOfferQuickLoad() == true);
            save.interactable = plugin?.SaveInProgress != true;
        }
    }

    [HarmonyPatch]
    private static class BeforeExit
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(QuitMissionButton), "QuitGame");
            yield return AccessTools.DeclaredMethod(typeof(QuitMissionButton), "HostQuit");
            // RestartMission also comes through StopAsync, after validating the mission it will reload.
            yield return AccessTools.DeclaredMethod(typeof(NetworkManagerNuclearOption), nameof(NetworkManagerNuclearOption.StopAsync));
        }

        private static void Prefix() => Plugin.Instance?.SaveBeforeExit();
    }
}
