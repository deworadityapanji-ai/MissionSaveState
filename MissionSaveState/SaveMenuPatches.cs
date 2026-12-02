using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using NuclearOption.DedicatedServer;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using NuclearOption.SceneLoading;

namespace MissionSaveState;

internal static class SaveMenuPatches
{
    private sealed class MenuState
    {
        internal MenuButtons Buttons;

        private int appliedRevision = -1;

        internal void Refresh()
        {
            if (Buttons == null)
                return;
            var plugin = Plugin.Instance;
            int revision = plugin?.MainMenuSettingsRevision ?? 0;
            if (appliedRevision == revision)
                return;
            appliedRevision = revision;
            Buttons.SetVisible((plugin?.ShowContinueButton ?? true) && SavesGroup.Instance.Newest().HasValue,
                plugin?.ShowLoadSaveButton ?? true);
        }
    }

    internal sealed class MenuButtons
    {
        private readonly Button anchor;
        private readonly Button firstButton;
        private readonly Button secondButton;
        private readonly Navigation original;
        private readonly bool horizontal;
        private readonly Selectable next;
        private readonly Navigation nextOriginal;
        private readonly bool hasBackLink;
        private (bool First, bool Second)? visibility;

        internal MenuButtons(Button anchor, Button firstButton, Button secondButton)
        {
            this.anchor = anchor;
            this.firstButton = firstButton;
            this.secondButton = secondButton;
            original = anchor.navigation;
            horizontal = anchor.transform.parent.GetComponent<HorizontalLayoutGroup>() != null
                || (original.selectOnDown == null && original.selectOnRight != null);
            next = horizontal ? original.selectOnRight : original.selectOnDown;
            if (original.mode == Navigation.Mode.Explicit && next != null && next != anchor)
            {
                nextOriginal = next.navigation;
                hasBackLink = nextOriginal.mode == Navigation.Mode.Explicit
                    && (horizontal ? nextOriginal.selectOnLeft : nextOriginal.selectOnUp) == anchor;
            }
        }

        internal void SetVisible(bool showFirst, bool showSecond)
        {
            if (visibility == (showFirst, showSecond))
                return;

            var eventSystem = EventSystem.current;
            var selected = eventSystem != null ? eventSystem.currentSelectedGameObject : null;
            firstButton.gameObject.SetActive(showFirst);
            secondButton.gameObject.SetActive(showSecond);

            if (original.mode == Navigation.Mode.Explicit)
            {
                if (showFirst)
                    SetLinks(firstButton, original, horizontal, anchor, showSecond ? secondButton : next);
                if (showSecond)
                    SetLinks(secondButton, original, horizontal, showFirst ? firstButton : anchor, next);

                var navigation = original;
                Selectable first = showFirst ? firstButton : showSecond ? secondButton : next;
                if (horizontal)
                    navigation.selectOnRight = first;
                else
                    navigation.selectOnDown = first;
                anchor.navigation = navigation;
                if (hasBackLink && next != null)
                {
                    var back = nextOriginal;
                    Selectable last = showSecond ? secondButton : showFirst ? firstButton : anchor;
                    if (horizontal)
                        back.selectOnLeft = last;
                    else
                        back.selectOnUp = last;
                    next.navigation = back;
                }
            }

            if ((!showFirst && selected == firstButton.gameObject) || (!showSecond && selected == secondButton.gameObject))
                (showFirst ? firstButton : showSecond ? secondButton : anchor).Select();
            visibility = (showFirst, showSecond);
        }
    }
    private sealed class OpenRequest
    {
        internal MissionKey? Selection;
        internal MissionPicker Picker;
    }

    private static readonly ConditionalWeakTable<MainMenu, MenuState> Menus =
        new ConditionalWeakTable<MainMenu, MenuState>();
    private static bool migrationAttempted;
    private static bool continuing;
    private static OpenRequest request;

    [HarmonyPatch(typeof(MainMenu), "Update")]
    private static class MainMenuUpdate
    {
        private static void Postfix(MainMenu __instance)
        {
            try
            {
                Plugin.Instance?.EnsureHost();
            }
            catch (Exception ex)
            {
                RestorePatches.Log?.LogWarning($"Could not recreate the Mission Save State host: {ex}");
            }
            if (MainMenu.State != MainMenu.LoadingState.Loaded || GameManager.gameState != GameState.Menu
                || DedicatedServerManager.AutoRun)
                return;

            if (Menus.TryGetValue(__instance, out var existing))
            {
                try
                {
                    existing.Refresh();
                }
                catch (Exception ex)
                {
                    RestorePatches.Log?.LogWarning($"Could not update main-menu save buttons: {ex}");
                }
                return;
            }

            var state = new MenuState();
            Menus.Add(__instance, state);
            Button load = null;
            Button resume = null;
            try
            {
                SavesGroup.Register();
                if (!migrationAttempted)
                {
                    migrationAttempted = true;
                    try
                    {
                        SavesGroup.MigrateLegacy();
                    }
                    catch (Exception ex)
                    {
                        RestorePatches.Log?.LogWarning($"Legacy mission save migration could not finish: {ex}");
                    }
                    Plugin.Instance?.ResumeSaveRetention();
                }

                var missions = ReadField<Button>(__instance, "missionsButton");
                int index = missions.transform.GetSiblingIndex();
                resume = Clone(missions, "Continue", index + 1, () => ContinueLatest(__instance).Forget());
                load = Clone(missions, "Load Save", index + 2, () =>
                {
                    if (!continuing)
                        Open(__instance);
                });
                state.Buttons = new MenuButtons(missions, resume, load);
                state.Refresh();
            }
            catch (Exception ex)
            {
                state.Buttons = null;
                if (resume != null)
                    UnityEngine.Object.Destroy(resume.gameObject);
                if (load != null)
                    UnityEngine.Object.Destroy(load.gameObject);
                RestorePatches.Log?.LogWarning($"Could not add save buttons to the main menu: {ex}");
            }
        }
    }

    [HarmonyPatch(typeof(MissionPicker), "ConfirmPressed")]
    private static class ConfirmExistingSave
    {
        private static bool Prefix(MissionPicker __instance)
        {
            var key = __instance.Mission?.LoadKey;
            if (!key.HasValue || key.Value.Group != SavesGroup.Instance
                || SavesGroup.Instance.TryGetFilePath(key.Value, out _))
                return true;
            try
            {
                __instance.SetMissionWithoutNotify(null);
                __instance.SelectMission(default);
                var panel = ReadField<MissionSelectPanel>(__instance, "missionSelect");
                AccessTools.PropertySetter(typeof(MissionSelectPanel), nameof(MissionSelectPanel.SelectedMission))
                    .Invoke(panel, new object[] { default(MissionKey) });
                var activeGroup = ReadField<MissionGroup>(panel, "activeGroup");
                if (activeGroup != null)
                    panel.SetActiveGroup(activeGroup);
            }
            catch (Exception ex)
            {
                RestorePatches.Log?.LogWarning($"Could not refresh the picker after save '{key.Value.Name}' disappeared: {ex}");
            }
            Plugin.Instance?.NotifySaveMissing();
            return false;
        }
    }

    internal static Button Clone(Button original, string title, int index, UnityEngine.Events.UnityAction action)
    {
        var button = UnityEngine.Object.Instantiate(original, original.transform.parent, false);
        try
        {
            button.name = title;
            button.transform.SetSiblingIndex(index);
            var label = button.GetComponentInChildren<TMP_Text>(true);
            if (label != null)
                label.text = title;
            else
                button.GetComponentInChildren<Text>(true).text = title;

            // A fresh event removes the cloned prefab's persistent Missions listener too.
            button.onClick = new Button.ButtonClickedEvent();
            button.onClick.AddListener(action);
            return button;
        }
        catch
        {
            UnityEngine.Object.Destroy(button.gameObject);
            throw;
        }
    }

    internal static void SetLinks(Button button, Navigation navigation, bool horizontal,
        Selectable previous, Selectable next)
    {
        if (horizontal)
        {
            navigation.selectOnLeft = previous;
            navigation.selectOnRight = next;
        }
        else
        {
            navigation.selectOnUp = previous;
            navigation.selectOnDown = next;
        }
        button.navigation = navigation;
    }

    private static async UniTask ContinueLatest(MainMenu menu)
    {
        if (request != null || continuing)
            return;
        continuing = true;
        MissionKey? key = null;
        NetworkManagerNuclearOption network = null;
        bool attemptedHost = false;
        bool started = false;
        string reason = "The game could not start the save. See LogOutput.log.";
        try
        {
            key = SavesGroup.Instance.Newest();
            if (!key.HasValue)
            {
                reason = "No mission saves were found.";
            }
            else if (!key.Value.TryLoad(out var mission, out var error))
            {
                RestorePatches.Log?.LogWarning($"Continue could not read '{key.Value.Name}': {error}");
                reason = ShortReason(error, "The newest save could not be read.");
            }
            else
            {
                network = NetworkManagerNuclearOption.i;
                var mapLoader = ReadField<MapLoader>(network, "mapLoader");
                MissionTag.AddAutoTags(mission, mapLoader);
                if (!mission.missionSettings.Tags.Contains(MissionTag.SinglePlayer))
                {
                    reason = "The newest save does not support single-player.";
                }
                else if (network.Server.Active || network.Client.Active)
                {
                    reason = "The game is already starting or running a session.";
                }
                else
                {
                    PlayerSettings.LoadPrefs();
                    RecentGroup.AddRecent(key.Value);
                    MissionManager.SetMission(mission, checkIfSame: false);
                    RestorePatches.Log?.LogInfo($"Continuing mission save '{key.Value.Name}'.");
                    attemptedHost = true;
                    // Let native startup resolve default maps and validate the resolved key before falling back.
                    await network.StartHostAsync(new HostOptions(SocketType.Offline, GameState.SinglePlayer, mission.MapKey));
                    if (network.Server.Active)
                    {
                        started = true;
                        return;
                    }
                }
                RestorePatches.Log?.LogWarning($"Could not continue mission save '{key.Value.Name}': {reason}");
            }
        }
        catch (Exception ex)
        {
            RestorePatches.Log?.LogWarning($"Could not continue mission save '{key?.Name}': {ex}");
            reason = ShortReason(ex.GetBaseException().Message, "The game could not start the save.");
        }
        finally
        {
            // Keep the launch locked through the native transition and any fallback.
            try
            {
                if (!started)
                    await OpenAfterFailure(menu, key, attemptedHost ? network : null, reason);
            }
            finally
            {
                continuing = false;
            }
        }
    }

    private static string ShortReason(string detail, string fallback)
    {
        var line = detail?.Split('\r', '\n').FirstOrDefault()?.Trim();
        return string.IsNullOrEmpty(line) || line.Length > 140 ? fallback + " See LogOutput.log." : line;
    }

    private static async UniTask OpenAfterFailure(MainMenu menu, MissionKey? key, NetworkManagerNuclearOption network, string reason)
    {
        try
        {
            if (network != null)
            {
                if (network.Server.Active || network.Client.Active)
                    await network.StopAsync(setDisconnectReason: false);
                // A native map-load failure stops the server and begins a main-menu transition.
                float deadline = Time.realtimeSinceStartup + 10f;
                while ((GameManager.gameState != GameState.Menu || NetworkManagerNuclearOption.IsLoadingScene
                        || SceneManager.GetActiveScene().path != MapLoader.MainMenu)
                    && Time.realtimeSinceStartup < deadline)
                    await UniTask.NextFrame();
            }
            Plugin.Instance?.NotifyContinueFailure(reason);
            if (menu == null)
                menu = UnityEngine.Object.FindFirstObjectByType<MainMenu>();
            if (menu != null && GameManager.gameState == GameState.Menu && !NetworkManagerNuclearOption.IsLoadingScene)
                Open(menu, key);
        }
        catch (Exception ex)
        {
            RestorePatches.Log?.LogWarning($"Could not return to the Saves picker: {ex}");
            Plugin.Instance?.NotifyContinueFailure(reason);
        }
    }

    private static void Open(MainMenu menu, MissionKey? selection = null)
    {
        try
        {
            if (request != null)
                return;
            request = new OpenRequest { Selection = selection };
            menu.SelectMissions();
        }
        catch (Exception ex)
        {
            request = null;
            RestorePatches.Log?.LogWarning($"Could not open the Saves tab: {ex}");
        }
    }

    [HarmonyPatch(typeof(SinglePlayerMenu), "Awake")]
    private static class BindSinglePlayerPicker
    {
        private static void Postfix(SinglePlayerMenu __instance)
        {
            if (request == null)
                return;
            try
            {
                request.Picker = ReadField<MissionPicker>(__instance, "picker");
            }
            catch (Exception ex)
            {
                request = null;
                RestorePatches.Log?.LogWarning($"Could not find the single-player save picker: {ex}");
            }
        }
    }

    [HarmonyPatch(typeof(MissionPicker), "Start")]
    private static class OpenSavePicker
    {
        private static void Postfix(MissionPicker __instance)
        {
            if (request?.Picker != __instance)
                return;
            var opening = request;
            request = null;
            try
            {
                var groups = ReadField<MissionSelectGroupButtons>(__instance, "missionSelectGroups");
                var buttons = ReadField<Dictionary<MissionGroup, Button>>(groups, "buttons");
                if (!buttons.TryGetValue(SavesGroup.Instance, out var tab) || !tab.gameObject.activeInHierarchy)
                    throw new InvalidOperationException("The Saves tab is unavailable.");

                tab.onClick.Invoke();
                RestorePatches.Log?.LogInfo("Opened the Saves mission tab.");
                if (!opening.Selection.HasValue)
                    return;

                var key = opening.Selection.Value;
                var panel = ReadField<MissionSelectPanel>(__instance, "missionSelect");
                var visible = ReadField<List<(MissionKey key, MissionQuickLoad mission)>>(panel, "filteredMissions");
                if (!visible.Exists(item => item.key.Equals(key)))
                {
                    RestorePatches.Log?.LogWarning($"Continue could not select '{key.Name}' in the single-player Saves tab.");
                    return;
                }
                // SetSelectedMission redraws rows immediately, including rows still being populated by InstantiateAsync.
                AccessTools.PropertySetter(typeof(MissionSelectPanel), nameof(MissionSelectPanel.SelectedMission))
                    .Invoke(panel, new object[] { key });
                __instance.SelectMission(key);
                panel.SetActiveGroup(SavesGroup.Instance);
            }
            catch (Exception ex)
            {
                RestorePatches.Log?.LogWarning($"Could not select the requested save in the Saves tab: {ex}");
            }
        }
    }

    [HarmonyPatch(typeof(MissionSaveLoad), nameof(MissionSaveLoad.TryGetObjectiveGraphLayoutPath))]
    private static class SaveGraphPath
    {
        private static bool Prefix(ref MissionKey key, ref string path, ref bool __result)
        {
            if (key.Group != SavesGroup.Instance)
                return true;
            try
            {
                if (SavesGroup.Instance.TryGetFilePath(key, out var json))
                {
                    path = Path.Combine(Path.GetDirectoryName(json), "objective-graph.layout.json");
                    __result = true;
                    return false;
                }
            }
            catch (Exception ex)
            {
                RestorePatches.Log?.LogWarning($"Could not locate the saved objective graph for '{key.Key}': {ex}");
            }
            return true;
        }
    }

    private static T ReadField<T>(object instance, string name) =>
        (T)AccessTools.Field(instance.GetType(), name).GetValue(instance);
}
