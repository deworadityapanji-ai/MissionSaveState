using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Cysharp.Threading.Tasks;
using BepInEx.Logging;
using HarmonyLib;
using NuclearOption.DedicatedServer;
using NuclearOption.SavedMission;
using UnityEngine;

namespace MissionSaveState;

internal sealed class SavesGroup : MissionGroup
{
    internal static readonly SavesGroup Instance = new SavesGroup();
    internal static readonly Regex SaveNameSuffix = new Regex(
        @"(?: - save [0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{4}(?: \([0-9]+\))?)+\z");
    private static readonly Regex MigratedSuffix = new Regex(@" \(migrated [0-9]+\)\z");
    private const string MigrationMarker = ".legacy-migration-v1";

    private readonly Dictionary<string, Sprite> previews = new Dictionary<string, Sprite>();

    private SavesGroup() : base("Saves") { }

    internal static string Root => Path.Combine(Application.persistentDataPath, "MissionSaves");
    internal static bool IsPendingFolder(string name) => name.StartsWith(".pending-", StringComparison.OrdinalIgnoreCase);

    internal static void Register()
    {
        MissionGroup.Init();
        var tabs = MissionGroup.MissionSelectGroups;
        var groups = MissionKeySaveable.TypeNameToGroup;
        if (tabs.Any(group => group.Name == Instance.Name && group != Instance)
            || (groups.TryGetValue(Instance.Name, out var registered) && registered != Instance))
            throw new InvalidOperationException("The Saves mission group name is already registered.");

        if (!tabs.Contains(Instance))
        {
            // AllGroups is a different array. Leave it alone so All keeps its existing contents.
            var holder = AccessTools.Field(typeof(MissionGroup), "i").GetValue(null);
            AccessTools.Field(holder.GetType(), "_missionSelectGroups")
                .SetValue(holder, tabs.Concat(new MissionGroup[] { Instance }).ToArray());
        }
        groups[Instance.Name] = Instance;
    }

    internal static string GetFolder(string name)
    {
        if (string.IsNullOrEmpty(name) || name == "." || name == ".."
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Path.IsPathRooted(name))
            throw new ArgumentException("Invalid save folder name.", nameof(name));

        string folder = Path.GetFullPath(Path.Combine(Root, name));
        if (!string.Equals(Path.GetDirectoryName(folder), Path.GetFullPath(Root), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Save folder is outside MissionSaves.");
        return folder;
    }

    internal PreparedSave Prepare(string name, Mission mission, SaveState state, string summary,
        Stopwatch timer, TimeSpan capture, ManualLogSource log)
    {
        mission.Name = name;
        mission.LoadKey = new MissionKey(name, this);
        var files = new Dictionary<string, string>
        {
            [name + ".json"] = NewtonsoftHelper.ToJson(mission, prettyPrint: true),
            [SaveState.FileName] = state.Serialize()
        };
        try
        {
            // Native metadata and layout use Unity's serializer, so prepare both on the main thread.
            files["meta.json"] = JsonUtility.ToJson(new MissionMetaData { FileName = name });
            if (mission.ObjectiveGraphLayout != null)
            {
                mission.ObjectiveGraphLayout.SyncLayout?.Invoke();
                files["objective-graph.layout.json"] = JsonUtility.ToJson(mission.ObjectiveGraphLayout, prettyPrint: true);
            }
        }
        catch (Exception ex)
        {
            log.LogWarning($"Save '{name}' will omit optional metadata or objective layout: {ex.Message}");
        }
        return new PreparedSave(name, GetFolder(name), files, state.WriteSummary(), summary, capture, timer.Elapsed - capture);
    }

    public override IEnumerable<MissionKey> GetMissions()
    {
        var missions = new List<MissionKey>();
        try
        {
            if (!Directory.Exists(Root))
                return missions;
            RejectReparsePoint(Root);
            foreach (string folder in Directory.GetDirectories(Root))
            {
                var key = new MissionKey(Path.GetFileName(folder), this);
                if (TryGetFilePath(key, out _))
                    missions.Add(key);
            }
        }
        catch (Exception ex)
        {
            RestorePatches.Log?.LogWarning($"Could not list mission saves: {ex.Message}");
        }
        return missions;
    }

    internal MissionKey? Newest(string sourceMissionName = null)
    {
        string source = sourceMissionName == null ? null : NormalizeSourceName(sourceMissionName);
        MissionKey? newest = null;
        DateTime latest = DateTime.MinValue;
        foreach (var key in GetMissions())
        {
            try
            {
                if (!TryGetFilePath(key, out var path))
                    continue;
                if (source != null && !string.Equals(source, NormalizeSourceName(Path.GetFileNameWithoutExtension(path)),
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                var written = File.GetLastWriteTimeUtc(path);
                if (!newest.HasValue || written > latest
                    || (written == latest && string.CompareOrdinal(key.Key, newest.Value.Key) > 0))
                {
                    newest = key;
                    latest = written;
                }
            }
            catch (Exception ex)
            {
                RestorePatches.Log?.LogWarning($"Could not date save '{key.Key}': {ex.Message}");
            }
        }
        return newest;
    }

    private static string NormalizeSourceName(string name)
    {
        string withoutMigration = MigratedSuffix.Replace(name, "");
        string stem = SaveNameSuffix.Replace(withoutMigration, "");
        if (stem == withoutMigration)
            stem = name;
        if (string.IsNullOrWhiteSpace(stem))
            stem = MissionSaveLoad.UNTITLED_NAME;
        // Snapshot names are sanitized as file names. Apply the same character rules to both sides.
        FileUtils.CheckOsSafeName(ref stem);
        return stem;
    }

    public override bool TryGetFilePath(MissionKey key, out string path)
    {
        path = null;
        try
        {
            if (key.Group != this || string.IsNullOrEmpty(key.Key) || IsPendingFolder(key.Key))
                return false;
            string folder = GetFolder(key.Key);
            if (!Directory.Exists(folder))
                return false;
            RejectReparsePoint(Root);
            RejectReparsePoint(folder);
            string json = FindMissionJson(folder, key.Key);
            if (json == null)
                return false;
            RejectReparsePoint(json);
            path = json;
            return true;
        }
        catch (Exception ex)
        {
            RestorePatches.Log?.LogWarning($"Could not locate save '{key.Key}': {ex.Message}");
            return false;
        }
    }

    internal static string FindMissionJson(string folder, string name)
    {
        string json = Path.Combine(folder, name + ".json");
        if (File.Exists(json))
            return json;

        // A migration collision renames only the folder and retains the original JSON filename.
        string originalName = MigratedSuffix.Replace(name, "");
        if (originalName == name)
            return null;
        json = Path.Combine(folder, originalName + ".json");
        return File.Exists(json) ? json : null;
    }

    public override bool TryGetJson(MissionKey key, out string json)
    {
        json = null;
        try
        {
            if (!TryGetFilePath(key, out var path))
                return false;
            json = File.ReadAllText(path);
            return true;
        }
        catch (Exception ex)
        {
            RestorePatches.Log?.LogWarning($"Could not read save '{key.Key}': {ex.Message}");
            return false;
        }
    }

    public override UniTask<Sprite> GetPreview(string key, CancellationToken token)
    {
        Texture2D texture = null;
        try
        {
            if (token.IsCancellationRequested || !TryGetFilePath(new MissionKey(key, this), out var json))
                return UniTask.FromResult<Sprite>(null);
            string folder = Path.GetDirectoryName(json);
            foreach (string file in new[] { "preview.png", "preview.jpg" })
            {
                string path = Path.Combine(folder, file);
                if (!File.Exists(path))
                    continue;
                RejectReparsePoint(path);
                if (previews.TryGetValue(path, out var cached))
                    return UniTask.FromResult(cached);
                texture = new Texture2D(2, 2);
                if (!ImageConversion.LoadImage(texture, File.ReadAllBytes(path), markNonReadable: true))
                    throw new IOException("Preview is not a readable image.");
                var sprite = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), new Vector2(0.5f, 0.5f));
                previews[path] = sprite;
                return UniTask.FromResult(sprite);
            }
        }
        catch (Exception ex)
        {
            if (texture != null)
                UnityEngine.Object.Destroy(texture);
            RestorePatches.Log?.LogWarning($"Could not read preview for '{key}': {ex.Message}");
        }
        return UniTask.FromResult<Sprite>(null);
    }

    internal static void MigrateLegacy()
    {
        string source = MissionGroup.UserGroup.UserMissionDirectory;
        string expected = Path.Combine(Application.persistentDataPath, "Missions");
        if (string.IsNullOrEmpty(source) || !string.Equals(Path.GetFullPath(source), Path.GetFullPath(expected),
                StringComparison.OrdinalIgnoreCase))
            return;
        if (!Directory.Exists(source))
            return;

        RejectReparsePoint(source);
        Directory.CreateDirectory(Root);
        RejectReparsePoint(Root);
        string marker = Path.Combine(Root, MigrationMarker);
        if (File.Exists(marker))
            return;

        bool failed = false;
        foreach (string folder in Directory.GetDirectories(source))
        {
            string name = Path.GetFileName(folder);
            try
            {
                if (!SaveNameSuffix.IsMatch(name) && !File.Exists(Path.Combine(folder, SaveState.FileName)))
                    continue;
                RejectReparsePoint(folder);
                string json = Path.Combine(folder, name + ".json");
                if (!File.Exists(json))
                    throw new IOException("The matching mission JSON is missing.");
                RejectReparsePoint(json);

                string destination = GetFolder(name);
                for (int suffix = 2; Directory.Exists(destination) || File.Exists(destination); suffix++)
                    destination = GetFolder($"{name} (migrated {suffix})");

                // Both paths are direct children of sibling folders. A single move preserves every file.
                if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(folder)), Path.GetFullPath(source),
                        StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Legacy save is outside the User mission folder.");
                Directory.Move(folder, destination);
                RestorePatches.Log?.LogInfo($"Migrated mission save '{name}' to '{destination}'.");
            }
            catch (Exception ex)
            {
                failed = true;
                RestorePatches.Log?.LogWarning($"Could not migrate mission save '{name}': {ex.Message}");
            }
        }

        if (!failed)
        {
            using (File.Open(marker, FileMode.CreateNew)) { }
        }
    }

    internal static void RejectReparsePoint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Linked path is outside the save workflow: {path}");
    }
}
