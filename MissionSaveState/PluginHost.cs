using System;
using UnityEngine;

namespace MissionSaveState;

// The BepInEx component may lose its Unity object. Keep its managed state and run it here.
internal sealed class PluginHost : MonoBehaviour
{
    private Plugin plugin;

    internal void Initialize(Plugin owner) => plugin = owner;

    private void Update()
    {
        try
        {
            plugin?.HostUpdate();
        }
        catch (Exception ex)
        {
            RestorePatches.Log?.LogWarning($"Mission Save State host update failed: {ex}");
        }
    }

    private void OnGUI()
    {
        try
        {
            plugin?.HostOnGUI();
        }
        catch (Exception ex)
        {
            RestorePatches.Log?.LogWarning($"Mission Save State host overlay failed: {ex}");
        }
    }

    private void OnApplicationQuit() => plugin?.Shutdown();

    private void OnDestroy() => plugin?.HostDestroyed(this);
}
