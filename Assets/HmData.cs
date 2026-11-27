using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

/// <summary>
/// Where the viewer reads its data (the captures, the film library, the films' emoji): StreamingAssets in the editor and in a desktop build;
/// on Android (Quest standalone) StreamingAssets is packed inside the APK and cannot be read with file calls, so the data lives in the app's
/// own storage folder, pushed with adb (docs/QUEST.md): Android/data/&lt;package&gt;/files/hm_data. Environment HM_DATA overrides it anywhere.
///
/// Classes downloaded from the PC shelf (ClassSync, dancecap docs/REMOTE_AND_HEADSET.md) live beside it in <see cref="Classes"/>:
/// hm_classes/&lt;class_id&gt;/ holds one capture folder, its film and poster, manifest.json and library_entry.json (written last: a class
/// folder without it is not complete). hm_data wins over hm_classes when both hold a capture of the same name, except for the class whose
/// film is playing (<see cref="PreferredClassDir"/>): its own copy wins, so updating or removing the class changes what plays.
/// </summary>
public static class HmData
{
    public const string ClassesFolderName = "hm_classes";
    public const string LibraryEntryFile = "library_entry.json";

    public static string Root
    {
        get
        {
            string env = Environment.GetEnvironmentVariable("HM_DATA");
            if (!string.IsNullOrEmpty(env) && Directory.Exists(env)) return env;
#if UNITY_ANDROID && !UNITY_EDITOR
            return Path.Combine(Application.persistentDataPath, "hm_data");
#else
            return Application.streamingAssetsPath;
#endif
        }
    }

    /// <summary>the downloaded classes: HM_CLASSES when set (and existing); Android/data/&lt;package&gt;/files/hm_classes on the headset;
    /// &lt;project&gt;/Builds/classes in the editor and a desktop build</summary>
    public static string Classes
    {
        get
        {
            string env = Environment.GetEnvironmentVariable("HM_CLASSES");
            if (!string.IsNullOrEmpty(env) && Directory.Exists(env)) return env;
#if UNITY_ANDROID && !UNITY_EDITOR
            return Path.Combine(Application.persistentDataPath, ClassesFolderName);
#else
            return Path.Combine(Directory.GetParent(Application.dataPath)!.FullName, "Builds", "classes");
#endif
        }
    }

    /// <summary>the complete class folders (those holding library_entry.json), sorted; partial downloads (.tmp_*) and any other
    /// dot-folder are skipped</summary>
    public static string[] ClassDirs() => ClassDirsIn(Classes);

    public static string[] ClassDirsIn(string classesRoot)
    {
        try
        {
            if (string.IsNullOrEmpty(classesRoot) || !Directory.Exists(classesRoot)) return Array.Empty<string>();
            return Directory.GetDirectories(classesRoot)
                .Where(d => !Path.GetFileName(d).StartsWith(".", StringComparison.Ordinal) && File.Exists(Path.Combine(d, LibraryEntryFile)))
                .OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>the capture folders of one class folder (sub-folders that hold capture.json)</summary>
    public static IEnumerable<string> CaptureDirsOfClass(string classDir)
    {
        string[] subs;
        try
        {
            subs = Directory.GetDirectories(classDir);
        }
        catch (Exception)
        {
            yield break;
        }

        foreach (string s in subs)
        {
            if (File.Exists(Path.Combine(s, "capture.json"))) yield return s;
        }
    }

    /// <summary>the downloaded class folder whose captures win over hm_data's same-named ones: set by FilmDirector.Prepare to the class
    /// of the film it prepares (null for any other film)</summary>
    public static string PreferredClassDir { get; set; }

    /// <summary>hm_classes/&lt;class_id&gt; when <paramref name="path"/> lies inside a downloaded class, else null</summary>
    public static string ClassDirOf(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path)) return null;
            string classes = Path.GetFullPath(Classes).TrimEnd('/', '\\') + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(path);
            if (!full.StartsWith(classes, StringComparison.OrdinalIgnoreCase)) return null;
            string first = full.Substring(classes.Length).Split('/', '\\')[0];
            return string.IsNullOrEmpty(first) || first.StartsWith(".", StringComparison.Ordinal) ? null : Path.Combine(classes, first);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd('/', '\\'), Path.GetFullPath(b).TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>the folder of the capture <paramref name="name"/>: <paramref name="baseDir"/>'s (a downloaded class entry's own folder) when
    /// it holds it, else <see cref="PreferredClassDir"/>'s when it holds it, else hm_data's own when it exists, else the first complete
    /// class that holds it (with a capture.json), else hm_data's path (which does not exist: the caller reports the missing capture as before)</summary>
    public static string CaptureDir(string name, string baseDir = null)
    {
        string root = Root;
        if (string.IsNullOrEmpty(name)) return root;
        foreach (string pref in new[] { baseDir, PreferredClassDir })
        {
            if (string.IsNullOrEmpty(pref)) continue;
            string c = Path.Combine(pref, name);
            if (File.Exists(Path.Combine(c, "capture.json"))) return c;
        }

        string own = Path.Combine(root, name);
        if (Directory.Exists(own)) return own;
        foreach (string cls in ClassDirs())
        {
            string c = Path.Combine(cls, name);
            if (File.Exists(Path.Combine(c, "capture.json"))) return c;
        }

        return own;
    }
}
