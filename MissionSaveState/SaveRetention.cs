using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BepInEx.Logging;
using Newtonsoft.Json;

namespace MissionSaveState;

internal sealed class SaveRetention
{
    internal const string PendingMarker = ".retention-pending";
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    private readonly ManualLogSource log;
    private readonly object pruneGate = new object();
    private volatile string writing;
    private volatile string latestWritten;

    internal SaveRetention(ManualLogSource log) => this.log = log;

    internal TimeSpan Write(PreparedSave save, int limit)
    {
        writing = save.Folder;
        try
        {
            var elapsed = save.Write(markForPruning: limit > 0);
            latestWritten = save.Folder;
            return elapsed;
        }
        finally
        {
            writing = null;
        }
    }

    internal void Schedule(string root, string keepFolder, int limit)
    {
        if (limit <= 0)
            return;
        _ = Task.Run(() =>
        {
            lock (pruneGate)
            {
                try
                {
                    Prune(root, keepFolder, limit);
                }
                catch (Exception ex)
                {
                    log.LogWarning($"Could not prune old mission saves: {ex.Message}");
                }
            }
        });
    }

    // A null keepFolder resumes work interrupted by application exit.
    private void Prune(string root, string keepFolder, int limit)
    {
        root = Path.GetFullPath(root);
        if (!Directory.Exists(root))
            return;
        for (var directory = new DirectoryInfo(root); directory != null; directory = directory.Parent)
            SavesGroup.RejectReparsePoint(directory.FullName);

        var candidates = new List<DirectoryInfo>();
        var markers = new List<DirectoryInfo>();
        foreach (var folder in new DirectoryInfo(root).EnumerateDirectories())
        {
            if (SavesGroup.IsPendingFolder(folder.Name) || (folder.Attributes & FileAttributes.ReparsePoint) != 0)
                continue;
            if (!IsOwned(folder))
                continue;
            if (IsRegularFile(Path.Combine(folder.FullName, PendingMarker)))
                markers.Add(folder);
            candidates.Add(folder);
        }

        if (keepFolder == null)
        {
            var mostRecentRequest = markers.OrderByDescending(folder =>
                File.GetLastWriteTimeUtc(Path.Combine(folder.FullName, PendingMarker))).FirstOrDefault();
            if (mostRecentRequest == null)
                return;
            keepFolder = mostRecentRequest.FullName;
        }
        else
        {
            // A later scheduled pass handles its own marker.
            markers.RemoveAll(folder => !Paths.Equals(folder.FullName, keepFolder));
        }

        var protectedPaths = new HashSet<string>(Paths) { keepFolder, latestWritten, writing };
        int protectedCount = candidates.Count(folder => protectedPaths.Contains(folder.FullName));
        int remainingSlots = Math.Max(0, limit - protectedCount);
        bool completed = protectedCount <= limit;
        var expired = candidates.Where(folder => !protectedPaths.Contains(folder.FullName))
            .OrderByDescending(ReadSaveTime).ThenByDescending(folder => folder.Name, Paths)
            .Skip(remainingSlots).Reverse();
        foreach (var folder in expired)
        {
            string path = folder.FullName;
            try
            {
                if (!Paths.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), root))
                    throw new IOException("The save is outside MissionSaves.");
                if (!folder.Exists)
                    continue;
                CheckTree(folder);
                if (Paths.Equals(path, latestWritten) || Paths.Equals(path, writing))
                {
                    completed = false;
                    continue;
                }
                if (!IsOwned(folder))
                    continue;
                Directory.Delete(path, recursive: true);
                log.LogInfo($"Deleted old save '{folder.Name}' (MaxSaves = {limit})");
            }
            catch (Exception ex)
            {
                completed = false;
                log.LogWarning($"Could not delete old save '{folder.Name}': {ex.Message}");
            }
        }

        if (completed)
        {
            foreach (var folder in markers)
            {
                if (!Directory.Exists(folder.FullName))
                    continue;
                SavesGroup.RejectReparsePoint(folder.FullName);
                string marker = Path.Combine(folder.FullName, PendingMarker);
                if (IsRegularFile(marker))
                    File.Delete(marker);
            }
        }
    }

    private static bool IsOwned(DirectoryInfo folder)
    {
        if (IsRegularFile(Path.Combine(folder.FullName, SaveState.FileName)))
            return true;
        string mission = SavesGroup.FindMissionJson(folder.FullName, folder.Name);
        return mission != null && SavesGroup.SaveNameSuffix.IsMatch(Path.GetFileNameWithoutExtension(mission))
            && IsRegularFile(mission);
    }

    private static bool IsRegularFile(string path) =>
        File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    private static DateTime ReadSaveTime(DirectoryInfo folder)
    {
        try
        {
            string sidecar = Path.Combine(folder.FullName, SaveState.FileName);
            if (IsRegularFile(sidecar))
            {
                using var stream = File.OpenText(sidecar);
                using var json = new JsonTextReader(stream) { DateParseHandling = DateParseHandling.None };
                if (json.Read() && json.TokenType == JsonToken.StartObject)
                {
                    while (json.Read() && json.TokenType == JsonToken.PropertyName)
                    {
                        bool timestamp = string.Equals((string)json.Value, "savedAtUtc", StringComparison.OrdinalIgnoreCase);
                        if (!json.Read())
                            break;
                        if (timestamp && json.TokenType == JsonToken.String
                            && DateTimeOffset.TryParse((string)json.Value, CultureInfo.InvariantCulture,
                                DateTimeStyles.AssumeUniversal, out var saved))
                            return saved.UtcDateTime;
                        json.Skip();
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
        {
            // Legacy or unreadable sidecars can still be ordered by the save folder's write time.
        }
        return folder.LastWriteTimeUtc;
    }

    private static void CheckTree(DirectoryInfo folder)
    {
        SavesGroup.RejectReparsePoint(folder.FullName);
        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            SavesGroup.RejectReparsePoint(entry.FullName);
            if (entry is DirectoryInfo child)
                CheckTree(child);
        }
    }
}
