using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.UI;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace MissionSaveState;

internal static class PauseAndExitPatches
{
    private static readonly ConditionalWeakTable<LeaderboardMenu, PauseButton> Buttons =
        new ConditionalWeakTable<LeaderboardMenu, PauseButton>();

    [HarmonyPatch(typeof(LeaderboardMenu), nameof(LeaderboardMenu.Open))]
    private static class OpenPause
    {
        private static void Postfix(LeaderboardMenu __instance, MenuMode mode)
        {
            try
            {
                bool eligible = mode == MenuMode.Leaderboard && Plugin.Instance?.CanOfferSave() == true;
                if (!Buttons.TryGetValue(__instance, out var binding) && eligible)
                {
                    var primary = (Button)AccessTools.DeclaredField(typeof(LeaderboardMenu), "primaryActionButton")
                        .GetValue(__instance);
                    var save = SaveMenuPatches.Clone(primary, "Save Mission", primary.transform.GetSiblingIndex() + 1,
                        () => Plugin.Instance?.RequestSave());
                    binding = new PauseButton(primary, save);
                    Buttons.Add(__instance, binding);
                }
                if (binding != null)
                {
                    binding.ResumeMode = mode == MenuMode.Leaderboard;
                    binding.SetVisible(eligible);
                    binding.SetInteractable(Plugin.Instance?.SaveInProgress != true);
                }
            }
            catch (Exception ex)
            {
                RestorePatches.Log?.LogWarning($"Could not add Save Mission to the pause menu: {ex}");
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
                binding.SetVisible(Plugin.Instance?.CanOfferSave() == true);
                binding.SetInteractable(Plugin.Instance?.SaveInProgress != true);
            }
            catch (Exception ex)
            {
                binding.ResumeMode = false;
                RestorePatches.Log?.LogWarning($"Could not update Save Mission in the pause menu: {ex}");
                CampaignProgress.Try(RestorePatches.Log, "hide the unavailable Save Mission button", () => binding.SetVisible(false));
            }
        }
    }

    private sealed class PauseButton
    {
        private readonly Button primary;
        private readonly Button save;
        private bool shown;
        private Action restoreNavigation;
        internal bool ResumeMode;

        internal PauseButton(Button primary, Button save)
        {
            this.primary = primary;
            this.save = save;
            save.gameObject.SetActive(false);
        }

        internal void SetVisible(bool visible)
        {
            if (shown == visible)
                return;
            if (visible)
                LinkNavigation();
            else
            {
                if (EventSystem.current != null && EventSystem.current.currentSelectedGameObject == save.gameObject)
                    primary.Select();
                restoreNavigation?.Invoke();
                restoreNavigation = null;
            }
            save.gameObject.SetActive(visible);
            shown = visible;
        }

        internal void SetInteractable(bool interactable) => save.interactable = interactable;

        private void LinkNavigation()
        {
            var original = primary.navigation;
            if (original.mode != Navigation.Mode.Explicit)
                return;
            bool horizontal = primary.transform.parent.GetComponent<HorizontalLayoutGroup>() != null
                || (original.selectOnDown == null && original.selectOnRight != null);
            var next = horizontal ? original.selectOnRight : original.selectOnDown;
            SaveMenuPatches.SetLinks(save, original, horizontal, primary, next);

            var updated = original;
            if (horizontal)
                updated.selectOnRight = save;
            else
                updated.selectOnDown = save;
            restoreNavigation = () => primary.navigation = original;
            primary.navigation = updated;

            if (next == null || next == primary || next.navigation.mode != Navigation.Mode.Explicit)
                return;
            var previous = next.navigation;
            var linked = previous;
            if (horizontal && previous.selectOnLeft == primary)
                linked.selectOnLeft = save;
            else if (!horizontal && previous.selectOnUp == primary)
                linked.selectOnUp = save;
            else
                return;

            restoreNavigation = () =>
            {
                primary.navigation = original;
                if (next != null)
                    next.navigation = previous;
            };
            next.navigation = linked;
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
