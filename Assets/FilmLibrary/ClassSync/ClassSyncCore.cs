using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

// The headset side of class delivery (dancecap docs/REMOTE_AND_HEADSET.md §5 and the HTTP contract in §11): the pure part, without
// UnityEngine networking, so the EditMode tests run it on temp folders. ClassSync (the MonoBehaviour) does the HTTP and calls these.
//
// Layout on the headset (HmData.Classes = Android/data/com.headmovement.viewer/files/hm_classes):
//   sync.json                               {"schema":1,"headset","urls":[...],"token":"hmq_..."} (pair-headset --adb; never logged)
//   <class_id>/manifest.json                the manifest it was installed from (its files' sha256: local blob reuse, the report)
//   <class_id>/<capture>/..., films/..., thumbs/...   the files of the manifest
//   <class_id>/library_entry.json           the menu card, written LAST: a class folder without it is not complete
//   .tmp_<class_id>_<version>/              a download in progress (resumed by the next sync)
//   .old_<class_id>_<ticks>/                the previous version, moved aside for the swap, then deleted

/// <summary>hm_classes/sync.json. <see cref="ToString"/> never shows the token.</summary>
public sealed class ClassSyncConfig
{
    public int Schema = 1;
    public string Headset = "";
    public List<string> Urls = new();
    public string Token = "";

    public static ClassSyncConfig Parse(string json)
    {
        JObject o = JObject.Parse(json);
        ClassSyncConfig c = new()
        {
            Schema = o.Value<int?>("schema") ?? 1, Headset = o.Value<string>("headset") ?? "", Token = o.Value<string>("token") ?? ""
        };
        if (o["urls"] is JArray urls)
        {
            foreach (JToken u in urls)
            {
                string s = u.Type == JTokenType.String ? ((string)u)?.Trim().TrimEnd('/') : null;
                if (!string.IsNullOrEmpty(s)) c.Urls.Add(s);
            }
        }

        if (c.Schema > 1) throw new FormatException($"sync.json schema {c.Schema} is newer than this viewer reads (1)");
        if (string.IsNullOrEmpty(c.Token)) throw new FormatException("sync.json has no token");
        if (c.Urls.Count == 0) throw new FormatException("sync.json lists no urls");
        return c;
    }

    public override string ToString() => $"headset {Headset}, {Urls.Count} url(s): {string.Join(", ", Urls)}";
}

public sealed class ClassCatalogEntry
{
    public string ClassId, Version, Title, Subtitle, Capture, ManifestSha256;
    public long Bytes;
    public bool Wanted;
}

/// <summary>GET /v1/headset/catalog</summary>
public sealed class ClassCatalog
{
    public int Schema = 1;
    public string Headset = "", Tier = "";
    public double GeneratedAt;
    public readonly List<ClassCatalogEntry> Classes = new();

    public ClassCatalogEntry Find(string classId) => Classes.FirstOrDefault(c => c.ClassId == classId);

    public static ClassCatalog Parse(string json)
    {
        JObject o = JObject.Parse(json);
        ClassCatalog c = new()
        {
            Schema = o.Value<int?>("schema") ?? 1, Headset = o.Value<string>("headset") ?? "", Tier = o.Value<string>("tier") ?? "",
            GeneratedAt = o.Value<double?>("generated_at") ?? 0
        };
        if (c.Schema > 1) throw new FormatException($"catalog schema {c.Schema} is newer than this viewer reads (1)");
        if (o["classes"] is JArray arr)
        {
            foreach (JToken t in arr)
            {
                if (t is not JObject e) continue;
                ClassCatalogEntry x = new()
                {
                    ClassId = e.Value<string>("class_id"), Version = e.Value<string>("version"), Title = e.Value<string>("title") ?? "",
                    Subtitle = e.Value<string>("subtitle") ?? "", Capture = e.Value<string>("capture") ?? "",
                    ManifestSha256 = e.Value<string>("manifest_sha256") ?? "", Bytes = e.Value<long?>("bytes") ?? 0, Wanted = e.Value<bool?>("wanted") ?? false
                };
                if (!ClassSyncCore.ValidClassId(x.ClassId) || !ClassSyncCore.ValidVersion(x.Version)) continue; // never a path we would not write
                if (string.IsNullOrEmpty(x.Title)) x.Title = x.ClassId;
                c.Classes.Add(x);
            }
        }

        return c;
    }
}

public sealed class ClassManifestFile
{
    public string Path, Sha256;
    public long Size;
}

/// <summary>GET /v1/headset/manifest/&lt;class_id&gt;/&lt;version&gt; (also kept as hm_classes/&lt;class_id&gt;/manifest.json)</summary>
public sealed class ClassManifest
{
    public int Schema = 1;
    public string ClassId, Version, Capture, Tier;
    public readonly List<ClassManifestFile> Files = new();
    public JObject LibraryEntry;
    public string Raw;

    public long TotalBytes => Files.Sum(f => f.Size);

    /// <summary>parses and validates: every path relative, forward slashes, no "..", no leading "/", every sha256 64 lowercase hex</summary>
    public static ClassManifest Parse(string json)
    {
        JObject o = JObject.Parse(json);
        ClassManifest m = new()
        {
            Schema = o.Value<int?>("schema") ?? 1, ClassId = o.Value<string>("class_id"), Version = o.Value<string>("version"),
            Capture = o.Value<string>("capture") ?? "", Tier = o.Value<string>("tier") ?? "", LibraryEntry = o["library_entry"] as JObject, Raw = json
        };
        if (m.Schema > 1) throw new FormatException($"manifest schema {m.Schema} is newer than this viewer reads (1)");
        if (!ClassSyncCore.ValidClassId(m.ClassId)) throw new FormatException($"bad class_id '{m.ClassId}'");
        if (!ClassSyncCore.ValidVersion(m.Version)) throw new FormatException($"bad version '{m.Version}'");
        if (m.LibraryEntry == null) throw new FormatException("manifest has no library_entry");
        if (o["files"] is not JArray files) throw new FormatException("manifest has no files");
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (JToken t in files)
        {
            if (t is not JObject f) throw new FormatException("bad file entry");
            ClassManifestFile x = new() { Path = f.Value<string>("path"), Sha256 = f.Value<string>("sha256"), Size = f.Value<long?>("size") ?? -1 };
            if (!ClassSyncCore.SafeRelativePath(x.Path)) throw new FormatException($"unsafe path '{x.Path}'");
            if (!ClassSyncCore.ValidSha(x.Sha256)) throw new FormatException($"bad sha256 for {x.Path}");
            if (x.Size < 0) throw new FormatException($"bad size for {x.Path}");
            if (ClassSyncCore.Reserved(x.Path)) throw new FormatException($"reserved path '{x.Path}'");
            if (!seen.Add(x.Path)) throw new FormatException($"duplicate path '{x.Path}'");
            m.Files.Add(x);
        }

        return m;
    }
}

/// <summary>what one manifest file needs before the install</summary>
public enum ClassFileAction
{
    /// <summary>already complete in the .tmp folder (right size; the install verifies its sha256)</summary>
    Have,

    /// <summary>a blob with this sha256 is already on the headset (another installed class, or the old version): copy it</summary>
    Copy,

    /// <summary>download it (from <see cref="ClassFileTask.Existing"/> bytes when a partial file is in the .tmp folder)</summary>
    Fetch
}

public sealed class ClassFileTask
{
    public ClassManifestFile File;
    public ClassFileAction Action;
    public string Destination, CopyFrom;
    public long Existing;

    /// <summary>bytes still to come over the network</summary>
    public long Remaining => Action == ClassFileAction.Fetch ? Math.Max(0, File.Size - Existing) : 0;
}

public static class ClassSyncCore
{
    public const string SyncFile = "sync.json", ManifestFile = "manifest.json";
    public const long SpaceMarginBytes = 64L << 20;

    // ------------------------------------------------------------------ names and paths

    public static bool ValidClassId(string id) => !string.IsNullOrEmpty(id) && id.Length <= 64 && id.All(ch => ch is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-');
    public static bool ValidVersion(string v) => !string.IsNullOrEmpty(v) && v.Length <= 64 && v.All(ch => ch is >= 'a' and <= 'f' or >= '0' and <= '9');
    public static bool ValidSha(string h) => h != null && h.Length == 64 && h.All(ch => ch is >= 'a' and <= 'f' or >= '0' and <= '9');

    /// <summary>a manifest path we may write: relative, forward slashes, no "..", ".", empty segment, drive or backslash</summary>
    public static bool SafeRelativePath(string p)
    {
        if (string.IsNullOrEmpty(p) || p.Length > 512 || p.StartsWith("/", StringComparison.Ordinal) || p.Contains('\\') || p.Contains(':') || p.Contains('\0')) return false;
        foreach (string seg in p.Split('/'))
        {
            if (seg.Length == 0 || seg == "." || seg == "..") return false;
        }

        return true;
    }

    /// <summary>the files the installer writes itself (a manifest never ships them)</summary>
    public static bool Reserved(string p) => p == HmData.LibraryEntryFile || p == ManifestFile;

    public static string TmpDir(string classesRoot, string classId, string version) => Path.Combine(classesRoot, $".tmp_{classId}_{version}");
    public static string ClassDir(string classesRoot, string classId) => Path.Combine(classesRoot, classId);
    public static string Local(string dir, string relative) => Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar));
    public static bool SyncFileExists(string classesRoot) => !string.IsNullOrEmpty(classesRoot) && File.Exists(Path.Combine(classesRoot, SyncFile));

    public static ClassSyncConfig ReadConfig(string classesRoot) => ClassSyncConfig.Parse(File.ReadAllText(Path.Combine(classesRoot, SyncFile)));

    // ------------------------------------------------------------------ URL policy

    /// <summary>https anywhere; plain http only to this device (127.0.0.1 / localhost / [::1]: the USB adb reverse path). Nothing else.</summary>
    public static bool UrlAllowed(string url, out string why)
    {
        why = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri u))
        {
            why = "not an absolute URL";
            return false;
        }

        if (u.Scheme == Uri.UriSchemeHttps) return true;
        if (u.Scheme == Uri.UriSchemeHttp)
        {
            string host = u.Host.Trim('[', ']').ToLowerInvariant();
            if (host == "127.0.0.1" || host == "localhost" || host == "::1") return true;
            why = "plain http is only allowed to 127.0.0.1 (use the https Tailscale address)";
            return false;
        }

        why = $"scheme {u.Scheme} is not allowed";
        return false;
    }

    // ------------------------------------------------------------------ hashing

    public static string Sha256File(string path)
    {
        using SHA256 sha = SHA256.Create();
        using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        return Hex(sha.ComputeHash(fs));
    }

    public static string Sha256Text(string text)
    {
        using SHA256 sha = SHA256.Create();
        return Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(text)));
    }

    static string Hex(byte[] b)
    {
        StringBuilder sb = new(b.Length * 2);
        foreach (byte x in b) sb.Append(x.ToString("x2", CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    // ------------------------------------------------------------------ what is installed

    /// <summary>the installed classes: class_id -> version (from each complete class's manifest.json)</summary>
    public static Dictionary<string, string> Installed(string classesRoot)
    {
        Dictionary<string, string> r = new(StringComparer.Ordinal);
        foreach (string dir in HmData.ClassDirsIn(classesRoot))
        {
            ClassManifest m = TryReadManifest(dir);
            if (m != null && m.ClassId == Path.GetFileName(dir)) r[m.ClassId] = m.Version;
        }

        return r;
    }

    public static ClassManifest TryReadManifest(string classDir)
    {
        try
        {
            string p = Path.Combine(classDir, ManifestFile);
            return File.Exists(p) ? ClassManifest.Parse(File.ReadAllText(p)) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>sha256 -> a file on the headset with that content (the installed classes' manifests; size checked, the content was
    /// verified at their install)</summary>
    public static Dictionary<string, string> LocalBlobs(string classesRoot)
    {
        Dictionary<string, string> r = new(StringComparer.Ordinal);
        foreach (string dir in HmData.ClassDirsIn(classesRoot))
        {
            ClassManifest m = TryReadManifest(dir);
            if (m == null) continue;
            foreach (ClassManifestFile f in m.Files)
            {
                if (r.ContainsKey(f.Sha256)) continue;
                string p = Local(dir, f.Path);
                try
                {
                    if (File.Exists(p) && new FileInfo(p).Length == f.Size) r[f.Sha256] = p;
                }
                catch (Exception)
                {
                    // unreadable: fetch it
                }
            }
        }

        return r;
    }

    // ------------------------------------------------------------------ the diff

    /// <summary>
    /// what each file of the manifest needs, against the .tmp folder of this version and the blobs already on the headset:
    /// Have (complete in .tmp), Copy (same sha256 installed elsewhere), Fetch (with the bytes already there to resume from).
    /// A .tmp file longer than the manifest says is deleted (it can only be wrong).
    /// </summary>
    public static List<ClassFileTask> Plan(string classesRoot, ClassManifest m, IReadOnlyDictionary<string, string> localBlobs)
    {
        string tmp = TmpDir(classesRoot, m.ClassId, m.Version);
        List<ClassFileTask> tasks = new();
        foreach (ClassManifestFile f in m.Files)
        {
            ClassFileTask t = new() { File = f, Destination = Local(tmp, f.Path) };
            long have = File.Exists(t.Destination) ? new FileInfo(t.Destination).Length : -1;
            if (have > f.Size)
            {
                File.Delete(t.Destination);
                have = -1;
            }

            if (have == f.Size) t.Action = ClassFileAction.Have;
            else if (localBlobs != null && localBlobs.TryGetValue(f.Sha256, out string src) && File.Exists(src))
            {
                t.Action = ClassFileAction.Copy;
                t.CopyFrom = src;
            }
            else
            {
                t.Action = ClassFileAction.Fetch;
                t.Existing = Math.Max(0, have);
            }

            tasks.Add(t);
        }

        return tasks;
    }

    /// <summary>bytes the plan still downloads</summary>
    public static long BytesToFetch(IEnumerable<ClassFileTask> plan) => plan.Sum(t => t.Remaining);

    /// <summary>bytes the plan adds to the storage (downloads and copies)</summary>
    public static long BytesToWrite(IEnumerable<ClassFileTask> plan) =>
        plan.Sum(t => t.Action == ClassFileAction.Copy ? t.File.Size : t.Remaining);

    /// <summary>room for <paramref name="needed"/> bytes plus a margin; true when the free space is not known (null)</summary>
    public static bool EnoughSpace(long needed, long? freeBytes, out string why)
    {
        why = null;
        if (freeBytes == null || needed + SpaceMarginBytes <= freeBytes.Value) return true;
        why = $"not enough space on the headset: needs {Mb(needed + SpaceMarginBytes)}, {Mb(freeBytes.Value)} free";
        return false;
    }

    public static string Mb(long b) => (b / 1048576.0).ToString(b < 10L << 20 ? "0.0" : "0", CultureInfo.InvariantCulture) + " MB";

    public static void CopyInto(ClassFileTask t)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(t.Destination)!);
        File.Copy(t.CopyFrom, t.Destination, true);
    }

    // ------------------------------------------------------------------ install

    /// <summary>
    /// checks every file of the manifest in the .tmp folder (size and sha256), writes manifest.json and then library_entry.json (last),
    /// and swaps the folder in: the old version (if any) is moved aside, the .tmp folder moved to hm_classes/&lt;class_id&gt;, the old one
    /// deleted. On a mismatch nothing is installed; the bad files are deleted (the next sync fetches them again) and returned.
    /// </summary>
    public static bool Install(string classesRoot, ClassManifest m, out string error, out List<string> badFiles)
    {
        badFiles = new List<string>();
        error = null;
        string tmp = TmpDir(classesRoot, m.ClassId, m.Version);
        foreach (ClassManifestFile f in m.Files)
        {
            string p = Local(tmp, f.Path);
            if (!File.Exists(p))
            {
                badFiles.Add(f.Path);
                continue;
            }

            if (new FileInfo(p).Length != f.Size || Sha256File(p) != f.Sha256)
            {
                badFiles.Add(f.Path);
                TryDelete(p);
            }
        }

        if (badFiles.Count > 0)
        {
            error = $"{badFiles.Count} file(s) missing or failed the sha256 check: {string.Join(", ", badFiles.Take(3))}";
            return false;
        }

        // the card: the manifest's library_entry, always available once installed
        JObject entry = (JObject)m.LibraryEntry.DeepClone();
        if (string.IsNullOrEmpty(entry.Value<string>("id"))) entry["id"] = m.ClassId;
        if (string.IsNullOrEmpty(entry.Value<string>("capture"))) entry["capture"] = m.Capture;
        entry["available"] = true;
        WriteAtomic(Path.Combine(tmp, ManifestFile), m.Raw ?? "{}");
        WriteAtomic(Path.Combine(tmp, HmData.LibraryEntryFile), entry.ToString(Formatting.Indented));

        string target = ClassDir(classesRoot, m.ClassId);
        string old = null;
        if (Directory.Exists(target))
        {
            old = Path.Combine(classesRoot, $".old_{m.ClassId}_{DateTime.UtcNow.Ticks}");
            Directory.Move(target, old);
        }

        try
        {
            Directory.Move(tmp, target);
        }
        catch (Exception e)
        {
            if (old != null && !Directory.Exists(target)) Directory.Move(old, target); // put the old version back
            error = "install failed: " + e.Message;
            return false;
        }

        if (old != null) TryDeleteDir(old);
        return true;
    }

    static void WriteAtomic(string path, string text)
    {
        string part = path + ".part";
        File.WriteAllText(part, text, new UTF8Encoding(false));
        if (File.Exists(path)) File.Delete(path);
        File.Move(part, path);
    }

    // ------------------------------------------------------------------ removal

    /// <summary>
    /// deletes every installed class that the catalog no longer lists or does not want, and every .tmp / .old folder that is not
    /// a wanted version's download in progress. <paramref name="keep"/> names classes that must stay for now (the one playing).
    /// Returns the deleted class ids.
    /// </summary>
    public static List<string> DeleteUnwanted(string classesRoot, ClassCatalog catalog, ICollection<string> keep = null)
    {
        List<string> removed = new();
        if (!Directory.Exists(classesRoot)) return removed;
        HashSet<string> wanted = new(catalog.Classes.Where(c => c.Wanted).Select(c => c.ClassId), StringComparer.Ordinal);
        HashSet<string> wantedTmp = new(catalog.Classes.Where(c => c.Wanted).Select(c => $".tmp_{c.ClassId}_{c.Version}"), StringComparer.Ordinal);
        foreach (string dir in Directory.GetDirectories(classesRoot))
        {
            string name = Path.GetFileName(dir);
            if (name.StartsWith(".tmp_", StringComparison.Ordinal))
            {
                if (!wantedTmp.Contains(name)) TryDeleteDir(dir);
                continue;
            }

            if (name.StartsWith(".old_", StringComparison.Ordinal))
            {
                TryDeleteDir(dir);
                continue;
            }

            if (name.StartsWith(".", StringComparison.Ordinal) || !ValidClassId(name)) continue; // not ours
            if (wanted.Contains(name) || (keep != null && keep.Contains(name))) continue;
            if (TryDeleteDir(dir)) removed.Add(name);
        }

        return removed;
    }

    /// <summary>removes one class (and its downloads in progress) from the headset</summary>
    public static bool DeleteClass(string classesRoot, string classId)
    {
        if (!ValidClassId(classId)) return false;
        bool ok = true;
        if (Directory.Exists(ClassDir(classesRoot, classId))) ok = TryDeleteDir(ClassDir(classesRoot, classId));
        if (Directory.Exists(classesRoot))
        {
            foreach (string d in Directory.GetDirectories(classesRoot, $".tmp_{classId}_*")) TryDeleteDir(d);
        }

        return ok;
    }

    static bool TryDeleteDir(string dir)
    {
        try
        {
            Directory.Delete(dir, true);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception)
        {
            // the install reports it; the next plan deletes or resumes it
        }
    }

    // ------------------------------------------------------------------ the report

    /// <summary>POST /v1/headset/report body</summary>
    public static string ReportJson(IReadOnlyDictionary<string, string> installed, long? freeBytes, string appVersion)
    {
        JObject o = new()
        {
            ["installed"] = new JArray(installed.OrderBy(k => k.Key, StringComparer.Ordinal)
                .Select(kv => new JObject { ["class_id"] = kv.Key, ["version"] = kv.Value })),
            ["app_version"] = appVersion ?? ""
        };
        if (freeBytes != null) o["free_bytes"] = freeBytes.Value; // unknown: left out, so the PC stores null (not "full")
        return o.ToString(Formatting.None);
    }

    public static string WantJson(string classId, bool wanted) => new JObject { ["class_id"] = classId, ["wanted"] = wanted }.ToString(Formatting.None);

    /// <summary>the error message of a contract error body ({"error":{"code","message"}}), or null</summary>
    public static string ErrorMessage(string body)
    {
        try
        {
            if (JObject.Parse(body)["error"] is JObject e) return $"{e.Value<string>("code")}: {e.Value<string>("message")}";
        }
        catch (Exception)
        {
            // not JSON
        }

        return null;
    }
}
