using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace MissionSaveState;

// This object can be passed to a worker. It contains only paths, text and timings.
internal sealed class PreparedSave
{
    internal readonly string Name;
    internal readonly string PathToMission;
    internal readonly string SidecarSummary;
    internal readonly string CaptureSummary;
    internal readonly TimeSpan CaptureTime;
    internal readonly TimeSpan SerializeTime;
    internal readonly string Folder;
    private readonly Dictionary<string, string> files;

    internal PreparedSave(string name, string folder, Dictionary<string, string> files,
        string sidecarSummary, string captureSummary, TimeSpan captureTime, TimeSpan serializeTime)
    {
        Name = name;
        Folder = folder;
        this.files = files;
        PathToMission = Path.Combine(folder, name + ".json");
        SidecarSummary = sidecarSummary;
        CaptureSummary = captureSummary;
        CaptureTime = captureTime;
        SerializeTime = serializeTime;
    }

    internal TimeSpan Write(bool markForPruning)
    {
        var clock = Stopwatch.StartNew();
        string root = Path.GetDirectoryName(Folder);
        Directory.CreateDirectory(root);
        SavesGroup.RejectReparsePoint(root);
        if (Directory.Exists(Folder) || File.Exists(Folder))
            throw new IOException($"Save folder already exists: {Folder}");

        // Publish only once the mission and sidecar are both complete.
        string temporary = Path.Combine(root, ".pending-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        var created = new List<string>(files.Count);
        try
        {
            SavesGroup.RejectReparsePoint(temporary);
            if (markForPruning)
                files[SaveRetention.PendingMarker] = "";
            foreach (var entry in files)
            {
                string path = Path.Combine(temporary, entry.Key);
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                created.Add(path);
                using var writer = new StreamWriter(stream);
                writer.Write(entry.Value);
            }
            Directory.Move(temporary, Folder);
        }
        catch (Exception writeError)
        {
            try
            {
                SavesGroup.RejectReparsePoint(temporary);
                foreach (var path in created)
                    File.Delete(path);
                Directory.Delete(temporary);
            }
            catch (Exception cleanupError)
            {
                throw new IOException($"Could not remove the unfinished save folder '{temporary}'.",
                    new AggregateException(writeError, cleanupError));
            }
            throw;
        }
        return clock.Elapsed;
    }
}
