using System;
using System.Linq;
using BepInEx.Logging;
using HarmonyLib;
using NuclearOption.Networking;
using TMPro;
using UnityEngine;

namespace MissionSaveState;

internal sealed class SaveFeedback
{
    private readonly GameObject owner;
    private readonly ManualLogSource log;
    private AudioSource audio;
    private AudioClip rankUpClip;
    private bool missingClipLogged;
    private string toast;
    private float toastUntil;
    private GUIStyle label;

    internal SaveFeedback(GameObject owner, ManualLogSource log)
    {
        this.owner = owner;
        this.log = log;
    }

    internal void Show(string text, bool overlay = false, bool sound = false)
    {
        if (GameManager.IsHeadless)
            return;
        try
        {
            if (!overlay && TryNativeMessage(text))
                toast = null;
            else
                ShowOverlay(text);
        }
        catch (Exception ex)
        {
            log.LogWarning($"Could not show the native save notification: {ex.Message}");
            ShowOverlay(text);
        }

        if (!sound)
            return;
        try
        {
            var clip = GetSaveClip();
            if (clip == null)
                return;
            if (!AudioListener.pause)
            {
                SoundManager.PlayInterfaceOneShot(clip);
                return;
            }
            // The single-player pause menu pauses the listener, not just the time scale.
            if (audio == null)
            {
                var mixer = SoundManager.i.InterfaceMixer;
                if (mixer == null)
                    return;
                audio = owner.AddComponent<AudioSource>();
                audio.playOnAwake = false;
                audio.ignoreListenerPause = true;
                audio.outputAudioMixerGroup = mixer;
            }
            audio.PlayOneShot(clip);
        }
        catch (Exception ex)
        {
            log.LogWarning($"Could not play the save notification sound: {ex.Message}");
        }
    }

    private AudioClip GetSaveClip()
    {
        if (rankUpClip != null)
            return rankUpClip;
        string detail = null;
        try
        {
            var field = AccessTools.DeclaredField(typeof(KillDisplay), "rankIncreaseClip");
            var display = SceneSingleton<KillDisplay>.i;
            if (display != null)
                rankUpClip = field?.GetValue(display) as AudioClip;
            if (rankUpClip == null && GameAssets.i.killDisplay != null)
            {
                // The prefab is already loaded even if the HUD has never shown a rank or kill notification.
                display = GameAssets.i.killDisplay.GetComponentInChildren<KillDisplay>(true);
                if (display != null)
                    rankUpClip = field?.GetValue(display) as AudioClip;
            }
        }
        catch (Exception ex)
        {
            detail = $" ({ex.Message})";
        }
        if (rankUpClip != null)
            return rankUpClip;
        if (!missingClipLogged)
        {
            missingClipLogged = true;
            log.LogWarning($"Rank-up chime unavailable{detail}. Using the radio notification for saves.");
        }
        return GameAssets.i.radioStatic;
    }

    private static bool TryNativeMessage(string text)
    {
        if (GameManager.gameState != GameState.SinglePlayer && GameManager.gameState != GameState.Multiplayer)
            return false;
        if (GameplayUI.GameIsPaused || DynamicMap.mapMaximized || PlayerSettings.cinematicMode
            || NetworkManagerNuclearOption.IsLoadingScene)
            return false;
        var gameplay = SceneSingleton<GameplayUI>.i;
        var feed = gameplay != null ? gameplay.MessageUI : null;
        if (gameplay == null || gameplay.gameplayCanvas == null || !gameplay.gameplayCanvas.isActiveAndEnabled
            || feed == null || !feed.isActiveAndEnabled)
            return false;
        var messageText = AccessTools.DeclaredField(typeof(MessageUI), "messageText")?.GetValue(feed) as TMP_Text;
        if (messageText == null || !messageText.isActiveAndEnabled
            || messageText.GetComponentsInParent<Canvas>(true).Any(canvas => !canvas.isActiveAndEnabled))
            return false;
        gameplay.GameMessage(text);
        return true;
    }

    private void ShowOverlay(string text)
    {
        toast = text;
        toastUntil = Time.realtimeSinceStartup + 3f;
    }

    internal void Draw()
    {
        if (toast == null || Event.current.type != EventType.Repaint)
            return;
        float remaining = toastUntil - Time.realtimeSinceStartup;
        if (remaining <= 0f)
        {
            toast = null;
            return;
        }

        var original = GUI.color;
        try
        {
            if (label == null)
                label = new GUIStyle(GUI.skin.label)
                {
                    alignment = TextAnchor.MiddleCenter,
                    wordWrap = true,
                    richText = false,
                    fontSize = 16
                };
            float width = Mathf.Min(Screen.width - 32f, 620f);
            float height = Mathf.Max(38f, label.CalcHeight(new GUIContent(toast), width - 28f) + 14f);
            var bounds = new Rect((Screen.width - width) * 0.5f, 24f, width, height);
            GUI.color = new Color(original.r, original.g, original.b, original.a * Mathf.Clamp01(remaining / 0.4f));
            GUI.Box(bounds, GUIContent.none);
            GUI.Label(new Rect(bounds.x + 14f, bounds.y, bounds.width - 28f, bounds.height), toast, label);
        }
        catch (Exception ex)
        {
            toast = null;
            log.LogWarning($"Could not draw the save notification: {ex.Message}");
        }
        finally
        {
            GUI.color = original;
        }
    }
}
