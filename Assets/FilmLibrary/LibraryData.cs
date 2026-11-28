using HmVr;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

/// <summary>one chapter of a film, in FILM seconds (the film clock, the playback bar's scale)</summary>
public class LibraryChapter
{
    public string Title;
    public float StartS, EndS;
    public float Duration => EndS - StartS;
}

/// <summary>
/// One film of the library (docs/FILM_LIBRARY.md): the card on the library screen and everything the playback bar needs.
/// Data only; the file is StreamingAssets/library/library.json (git-ignored: it may hold names and paths).
/// </summary>
public class LibraryEntry
{
    public string Id, Title, Subtitle, Capture, Thumbnail, Direction, ChaptersFile, Note;

    /// <summary>Library organization metadata (optional in library.json):
    /// Category: "course" | "jack_and_jill" | "performance".
    /// Course / CourseRole / CourseOrder: groups teaching lessons (e.g. Recap -> Demo -> Principles).
    /// Level: Jack &amp; Jill competitive rank ("Novice" | "Intermediate" | "Advanced" | "All-Star").</summary>
    public string Category, Course, CourseRole, Level;
    public int CourseOrder;

    public string CanonicalCategory => NormalizeCategory(Category);
    public string CanonicalLevel => NormalizeLevel(Level);
    public int LevelRank => RankOfLevel(CanonicalLevel);
    public int CategoryOrder => CanonicalCategory switch
    {
        "course" => 1,
        "jack_and_jill" => 2,
        "performance" => 3,
        _ => 4
    };

    public string BadgeText
    {
        get
        {
            string cat = CanonicalCategory;
            if (cat == "course")
            {
                return !string.IsNullOrEmpty(CourseRole) ? $"Course · {CourseRole}" : "Teaching Course";
            }
            if (cat == "jack_and_jill")
            {
                string lv = CanonicalLevel;
                return !string.IsNullOrEmpty(lv) ? $"Jack & Jill · {lv}" : "Jack & Jill";
            }
            if (cat == "performance") return "Performance";
            return "";
        }
    }

    public static string NormalizeCategory(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
        return s switch
        {
            "course" or "courses" or "teaching" or "teaching_course" or "lesson" or "class" => "course",
            "jack_and_jill" or "jack&jill" or "jnj" or "j&j" or "competition" => "jack_and_jill",
            "performance" or "performances" or "demo" or "show" => "performance",
            _ => s
        };
    }

    public static string NormalizeLevel(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim().ToLowerInvariant().Replace('_', ' ').Replace('-', ' ');
        return s switch
        {
            "novice" or "beginner" => "Novice",
            "intermediate" or "intermediary" or "inter" => "Intermediate",
            "advanced" or "adv" => "Advanced",
            "all star" or "allstar" or "pro" or "professional" or "champion" => "All-Star",
            _ => raw.Trim()
        };
    }

    public static int RankOfLevel(string canonicalLevel) => canonicalLevel switch
    {
        "Novice" => 1,
        "Intermediate" => 2,
        "Advanced" => 3,
        "All-Star" => 4,
        _ => 99
    };

    /// <summary>the folder this entry's relative paths start from: its class folder (hm_classes/&lt;class_id&gt;) for a downloaded class
    /// (library_entry.json), null for an entry of hm_data's library.json (relative to the library folder, then the project, then the workspace)</summary>
    public string BaseDir;

    /// <summary>a class downloaded from the PC (ClassSync), not part of the pushed hm_data library</summary>
    public bool Downloaded => BaseDir != null;
    public float DurationS = float.NaN;
    public bool AvailableFlag = true;

    /// <summary>the film's soundtrack carries speech (library.json "dialogue", default false): it is never heard in slow motion, the captions stay</summary>
    public bool Dialogue;

    /// <summary>"pitch" (default) | "mute": what a film WITHOUT dialogue does with its sound in slow motion (library.json "slowmoAudio" or "slowmo_audio")</summary>
    public string SlowmoAudio = "pitch";

    /// <summary>the sound's behaviour below 1x: dialogue always fades out; music follows slowmo_audio (pitch = it slows with the picture)</summary>
    public SlowAudioMode SlowAudio => Dialogue || string.Equals(SlowmoAudio, "mute", StringComparison.OrdinalIgnoreCase) ? SlowAudioMode.Mute : SlowAudioMode.Pitch;

    /// <summary>the small note the bar and the VR panel show while the sound is faded out for slow motion</summary>
    public string SlowAudioHint => Dialogue ? "dialogue paused" : "sound paused";
    public readonly List<LibraryChapter> Chapters = new();

    // resolved by Probe() (absolute paths; null = not resolvable)
    public string ThumbnailPath, DirectionPath;
    public bool Ready;
    public string WhyNot;

    /// <summary>the film's length: the direction's own (once the film exists) is authoritative at play time</summary>
    public string DurationText => float.IsFinite(DurationS) && DurationS > 0f ? LibraryData.Clock(DurationS) : "";

    /// <summary>"Ready" when the capture folder, the film direction and the film's mix exist; otherwise the reason it does not
    /// (the card shows "Processing" with a disabled Play button and flips by itself when the files appear)</summary>
    public void Probe()
    {
        DirectionPath = LibraryData.Resolve(Direction, BaseDir);
        ThumbnailPath = LibraryData.Resolve(Thumbnail, BaseDir);
        WhyNot = null;
        if (!AvailableFlag) WhyNot = "not released yet";
        else if (string.IsNullOrEmpty(Capture)) WhyNot = "no capture named";
        else if (!File.Exists(Path.Combine(HmData.CaptureDir(Capture, BaseDir), "capture.json"))) WhyNot = $"capture {Capture} is not exported yet";
        else if (DirectionPath == null || !File.Exists(DirectionPath)) WhyNot = "the film is not built yet";
        else if (!HasMix(DirectionPath)) WhyNot = "the film's soundtrack is not mixed yet";
        Ready = WhyNot == null;
    }

    static bool HasMix(string directionPath)
    {
        try
        {
            string audio = Path.Combine(Path.GetDirectoryName(directionPath) ?? "", "audio");
            return Directory.Exists(audio) && Directory.GetFiles(audio, "*_mix.wav").Length > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>chapters sorted, with the last one ending at the film's end</summary>
    public void NormaliseChapters(float filmDuration)
    {
        Chapters.Sort((a, b) => a.StartS.CompareTo(b.StartS));
        float end = float.IsFinite(filmDuration) && filmDuration > 0f ? filmDuration : float.IsFinite(DurationS) ? DurationS : float.NaN;
        for (int i = 0; i < Chapters.Count; i++)
        {
            // chapters are contiguous: each ends where the next begins, the last at the film's end (an explicit endS is kept only
            // for the last one when the film's length is not known yet)
            float next = i + 1 < Chapters.Count ? Chapters[i + 1].StartS : end;
            if (float.IsFinite(next)) Chapters[i].EndS = next;
            else if (!float.IsFinite(Chapters[i].EndS)) Chapters[i].EndS = Chapters[i].StartS;
        }
    }

    public int ChapterIndexAt(float t)
    {
        int idx = -1;
        for (int i = 0; i < Chapters.Count; i++)
        {
            if (Chapters[i].StartS <= t + 1e-3f) idx = i;
        }

        return idx;
    }
}

/// <summary>StreamingAssets/library/library.json: {"version": 1, "films": [ {id, title, subtitle, capture, thumbnail, direction,
/// durationS, chapters | chaptersFile, available} ]}. Missing fields are tolerated; a file that does not parse leaves its list
/// empty and says why in <see cref="Error"/> (the viewer then shows that, and still hides every other capture).
/// The downloaded classes (HmData.Classes: hm_classes/&lt;class_id&gt;/library_entry.json, one entry of the same shape whose paths are
/// relative to the class folder) are merged after library.json's films; an id library.json already has wins.</summary>
public class LibraryData
{
    public const string FolderName = "library";
    public const int SupportedVersion = 1;

    public string Path { get; private set; }
    public DateTime Stamp { get; private set; }
    public string Error { get; private set; }
    public int Version { get; private set; }
    public readonly List<LibraryEntry> Films = new();

    public static string Dir => System.IO.Path.Combine(HmData.Root, FolderName);
    public static string FilePath => System.IO.Path.Combine(Dir, "library.json");
    public static string ProjectRoot => Directory.GetParent(Application.dataPath)!.FullName;
    public static string WorkspaceRoot => Directory.GetParent(ProjectRoot)!.FullName;

    /// <summary>there is a library to show: library.json, or at least one complete downloaded class</summary>
    public static bool Exists => File.Exists(FilePath) || HmData.ClassDirs().Length > 0;

    /// <summary>changes whenever library.json, a class's library_entry.json, or the set of classes (the hm_classes folder) changes</summary>
    public static DateTime StampOf()
    {
        DateTime t = File.Exists(FilePath) ? File.GetLastWriteTimeUtc(FilePath) : DateTime.MinValue;
        try
        {
            string classes = HmData.Classes;
            if (Directory.Exists(classes))
            {
                DateTime dir = Directory.GetLastWriteTimeUtc(classes);
                if (dir > t) t = dir;
                foreach (string c in HmData.ClassDirsIn(classes))
                {
                    DateTime e = File.GetLastWriteTimeUtc(System.IO.Path.Combine(c, HmData.LibraryEntryFile));
                    if (e > t) t = e;
                }
            }
        }
        catch (Exception)
        {
            // a class folder vanishing mid-scan: the next stamp sees the new state
        }

        return t;
    }

    public static LibraryData Load()
    {
        LibraryData d = new() { Path = FilePath, Stamp = StampOf() };
        string[] classDirs = HmData.ClassDirs();
        try
        {
            if (!File.Exists(FilePath))
            {
                if (classDirs.Length == 0) d.Error = "library.json not found";
            }
            else
            {
                JObject root = JObject.Parse(File.ReadAllText(FilePath));
                d.Version = root.Value<int?>("version") ?? 1;
                if (d.Version > SupportedVersion) d.Error = $"library.json version {d.Version} is newer than this viewer reads ({SupportedVersion})";
                JArray films = root["films"] as JArray ?? root["entries"] as JArray;
                if (films == null) d.Error ??= "library.json has no \"films\" list";
                else
                {
                    foreach (JToken t in films)
                    {
                        if (t is JObject o) d.Films.Add(ParseEntry(o, null, d.Films.Count));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            d.Films.Clear();
            d.Error = $"library.json unreadable: {ex.Message}";
        }

        // the downloaded classes, after library.json (its ids win)
        HashSet<string> ids = new(d.Films.Select(f => f.Id), StringComparer.OrdinalIgnoreCase);
        foreach (string dir in classDirs)
        {
            try
            {
                if (JToken.Parse(File.ReadAllText(System.IO.Path.Combine(dir, HmData.LibraryEntryFile))) is not JObject o) continue;
                if (string.IsNullOrEmpty(o.Value<string>("id"))) o["id"] = System.IO.Path.GetFileName(dir);
                LibraryEntry e = ParseEntry(o, dir, d.Films.Count);
                if (!ids.Add(e.Id)) continue;
                d.Films.Add(e);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"LibraryData: class {System.IO.Path.GetFileName(dir)} skipped: {ex.Message}");
            }
        }

        return d;
    }

    /// <summary>one film of library.json or of a class's library_entry.json (baseDir = the class folder; null for library.json)</summary>
    static LibraryEntry ParseEntry(JObject o, string baseDir, int index)
    {
        LibraryEntry e = new()
        {
            Id = o.Value<string>("id"), Title = o.Value<string>("title"), Subtitle = o.Value<string>("subtitle"),
            Capture = o.Value<string>("capture"), Thumbnail = o.Value<string>("thumbnail"), Direction = o.Value<string>("direction"),
            ChaptersFile = o.Value<string>("chaptersFile"), Note = o.Value<string>("note"), BaseDir = baseDir,
            Category = o.Value<string>("category"),
            Course = o.Value<string>("course"),
            CourseRole = o.Value<string>("courseRole") ?? o.Value<string>("course_role"),
            Level = o.Value<string>("level")
        };
        if (o["courseOrder"] is JToken co1 && (co1.Type == JTokenType.Integer || co1.Type == JTokenType.Float)) e.CourseOrder = co1.Value<int>();
        else if (o["course_order"] is JToken co2 && (co2.Type == JTokenType.Integer || co2.Type == JTokenType.Float)) e.CourseOrder = co2.Value<int>();
        if (string.IsNullOrEmpty(e.Id)) e.Id = e.Capture ?? $"film{index + 1}";
        if (string.IsNullOrEmpty(e.Title)) e.Title = e.Id;
        if (o["durationS"] is JToken dur && (dur.Type == JTokenType.Float || dur.Type == JTokenType.Integer)) e.DurationS = dur.Value<float>();
        if (o["available"] is JToken av && av.Type == JTokenType.Boolean) e.AvailableFlag = av.Value<bool>();
        if (o["dialogue"] is JToken dl && dl.Type == JTokenType.Boolean) e.Dialogue = dl.Value<bool>();
        string slowmo = o.Value<string>("slowmoAudio") ?? o.Value<string>("slowmo_audio");
        if (!string.IsNullOrWhiteSpace(slowmo)) e.SlowmoAudio = slowmo.Trim().ToLowerInvariant();
        ReadChapters(o["chapters"] as JArray, e);
        if (e.Chapters.Count == 0 && !string.IsNullOrEmpty(e.ChaptersFile)) ReadChaptersFile(e);
        e.NormaliseChapters(e.DurationS);
        e.Probe();
        return e;
    }

    static void ReadChapters(JArray arr, LibraryEntry e)
    {
        if (arr == null) return;
        foreach (JToken c in arr)
        {
            if (c is not JObject co) continue;
            float start = Num(co["startS"], float.NaN);
            if (!float.IsFinite(start)) continue;
            e.Chapters.Add(new LibraryChapter { Title = co.Value<string>("title") ?? "", StartS = start, EndS = Num(co["endS"], float.NaN) });
        }
    }

    static void ReadChaptersFile(LibraryEntry e)
    {
        string p = Resolve(e.ChaptersFile, e.BaseDir);
        if (p == null || !File.Exists(p)) return;
        try
        {
            JToken root = JToken.Parse(File.ReadAllText(p));
            ReadChapters(root as JArray ?? (root as JObject)?["chapters"] as JArray, e);
        }
        catch (Exception)
        {
            // a bad chapters file: no chapters (the bar still seeks)
        }
    }

    static float Num(JToken t, float fallback) => t != null && (t.Type == JTokenType.Float || t.Type == JTokenType.Integer) ? t.Value<float>() : fallback;

    /// <summary>an absolute path stays; a relative one is looked up beside library.json, then in the project, then in the workspace
    /// (the folder that holds the project); null for an empty path</summary>
    public static string Resolve(string path) => Resolve(path, null);

    /// <summary>as <see cref="Resolve(string)"/>, but a relative path is looked up in <paramref name="baseDir"/> (a downloaded class's
    /// folder) first, and falls back to it when it exists nowhere</summary>
    public static string Resolve(string path, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string p = path.Trim().Replace('\\', '/');
        if (System.IO.Path.IsPathRooted(p)) return System.IO.Path.GetFullPath(p);
        string[] roots = string.IsNullOrEmpty(baseDir) ? new[] { Dir, ProjectRoot, WorkspaceRoot } : new[] { baseDir, Dir, ProjectRoot, WorkspaceRoot };
        foreach (string root in roots)
        {
            string full = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, p));
            if (File.Exists(full) || Directory.Exists(full)) return full;
        }

        return System.IO.Path.GetFullPath(System.IO.Path.Combine(string.IsNullOrEmpty(baseDir) ? Dir : baseDir, p));
    }

    /// <summary>m:ss (h:mm:ss from an hour)</summary>
    public static string Clock(float seconds)
    {
        if (!float.IsFinite(seconds)) return "-:--";
        int s = Mathf.Max(0, Mathf.FloorToInt(seconds + 1e-4f));
        return s >= 3600
            ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", s / 3600, s / 60 % 60, s % 60)
            : string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", s / 60, s % 60);
    }

    // ------------------------------------------------------------------ the capture pickers

    static LibraryData pickerCache;

    /// <summary>the capture folders the viewer's own pickers (the HUD list, the digit keys) may offer: the library's films that
    /// are playable. null = there is no library file at all (a plain checkout: every capture, as before). Developer commands
    /// (hm_load, hm_film_show) never go through this.</summary>
    public static string[] PickerCaptureNames()
    {
        if (!Exists) return null;
        DateTime stamp = StampOf();
        if (pickerCache == null || pickerCache.Stamp != stamp) pickerCache = Load();
        return pickerCache.Films.Where(f => !string.IsNullOrEmpty(f.Capture) && Directory.Exists(HmData.CaptureDir(f.Capture)))
            .Select(f => f.Capture).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Filter and sort library films by category ("all" | "course" | "jack_and_jill" | "performance")
    /// and optional Jack &amp; Jill competitive level ("All" | "Novice" | "Intermediate" | "Advanced" | "All-Star").</summary>
    public static List<LibraryEntry> FilterAndSort(IReadOnlyList<LibraryEntry> films, string category, string level = null)
    {
        List<LibraryEntry> list = new();
        if (films == null) return list;
        string cat = string.IsNullOrWhiteSpace(category) ? "all" : LibraryEntry.NormalizeCategory(category);
        if (cat == "all") cat = "all";
        string lv = string.IsNullOrWhiteSpace(level) || string.Equals(level, "all", StringComparison.OrdinalIgnoreCase)
            ? ""
            : LibraryEntry.NormalizeLevel(level);

        for (int i = 0; i < films.Count; i++)
        {
            LibraryEntry f = films[i];
            if (f == null) continue;
            if (cat != "all" && !string.Equals(f.CanonicalCategory, cat, StringComparison.OrdinalIgnoreCase)) continue;
            if (cat == "jack_and_jill" && !string.IsNullOrEmpty(lv) &&
                !string.Equals(f.CanonicalLevel, lv, StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(f);
        }

        list.Sort((a, b) =>
        {
            int c = a.CategoryOrder.CompareTo(b.CategoryOrder);
            if (c != 0) return c;
            if (a.CanonicalCategory == "course")
            {
                int cg = string.Compare(a.Course ?? "", b.Course ?? "", StringComparison.OrdinalIgnoreCase);
                if (cg != 0) return cg;
                int co = a.CourseOrder.CompareTo(b.CourseOrder);
                if (co != 0) return co;
            }
            else if (a.CanonicalCategory == "jack_and_jill")
            {
                int lr = a.LevelRank.CompareTo(b.LevelRank);
                if (lr != 0) return lr;
            }
            return string.Compare(a.Title ?? "", b.Title ?? "", StringComparison.OrdinalIgnoreCase);
        });

        return list;
    }
}
