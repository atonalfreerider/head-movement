using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;
using Object = UnityEngine.Object;

/// <summary>
/// Downloads the classes the PC shelf has for this headset (dancecap docs/REMOTE_AND_HEADSET.md §5, contract §11) into HmData.Classes.
/// hm_classes/sync.json (written once by `python -m dancecap.intake_server pair-headset ... --adb`) lists the PC's addresses (the
/// Tailscale https one, then http://127.0.0.1:8800 through adb reverse) and the headset's hmq_ token; the token is sent as a Bearer
/// header and never logged or shown.
///
/// A sync: the first address whose /v1/health answers within 3 s; the catalog; for every wanted class whose installed version differs,
/// its manifest, the missing files (a blob already on the headset is copied; a partial file is resumed with Range), the sha256 check
/// and the install (ClassSyncCore.Install: library_entry.json last, then the folder swap); the classes no longer wanted are deleted;
/// then the report. One sync at a time. Runs at start (when paired), from the menu's Sync button, and every 5 minutes while the VR
/// menu is open. The film library notices the new folder (LibraryData.StampOf) and shows its card.
/// </summary>
[DefaultExecutionOrder(-70)]
[AddComponentMenu("")]
public sealed class ClassSync : MonoBehaviour
{
    public enum Status { Available, Queued, Downloading, OnHeadset, Failed }

    public sealed class ClassState
    {
        public string ClassId, Title, Subtitle, Version, InstalledVersion, Reason;
        public long Bytes;
        public bool Wanted;
        public Status Status;
        public float Progress;

        public string StateText => Status switch
        {
            Status.Downloading => $"Downloading {Mathf.RoundToInt(Progress * 100f)}%",
            Status.OnHeadset => InstalledVersion != null && InstalledVersion != Version && Wanted ? "On headset (update queued)" : "On headset",
            Status.Queued => "Queued",
            Status.Failed => "Failed: " + (Reason ?? "?"),
            _ => InstalledVersion != null ? "On headset" : "Available"
        };
    }

    public static ClassSync Instance { get; private set; }

    public const int HealthTimeoutS = 3, RequestTimeoutS = 30, StallSeconds = 45;
    public const float MenuIntervalS = 300f;

    /// <summary>"" while idle; what the sync is doing, or how the last one ended</summary>
    public string StatusLine { get; private set; } = "";
    public bool Busy => routine != null;
    public bool Paired => ClassSyncCore.SyncFileExists(root);

    /// <summary>why the headset looks unpaired: hm_classes exists but the app cannot list it (a folder the adb shell made, mode 770), or
    /// simply no sync.json. Refreshed whenever a sync is refused, not every frame.</summary>
    public string NotPairedLine { get; private set; } = NotPairedText;

    string RefreshNotPaired()
    {
        NotPairedLine = UnreadableProblem() ?? NotPairedText;
        return NotPairedLine;
    }

    /// <summary>hm_classes exists and the app cannot list it (null when it can, or when it does not exist)</summary>
    string UnreadableProblem()
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return null;
        try
        {
            using var e = Directory.EnumerateFileSystemEntries(root).GetEnumerator();
            e.MoveNext();
            return null;
        }
        catch (Exception ex)
        {
            return $"{HeadsetClassesPath()} is not readable by the app ({ex.GetType().Name}); on the PC: adb shell chmod 777 {HeadsetClassesPath()}, then pair-headset again";
        }
    }
    public DateTime LastSync { get; private set; } = DateTime.MinValue;
    public string ActiveUrl { get; private set; }

    /// <summary>bumped whenever the list of classes or a state changes (the menu rebuilds its rows on a change)</summary>
    public int Revision { get; private set; }

    public IReadOnlyList<ClassState> Classes => classes;

    readonly List<ClassState> classes = new();
    readonly Queue<(string id, bool wanted)> pendingWants = new();
    Coroutine routine;
    string root;
    float nextMenuSync;
    bool syncAgain;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() => Instance = null;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        if (Application.isBatchMode || Instance != null) return;
        if (Object.FindAnyObjectByType<HeadMovement>() == null) return; // not the viewer scene
        GameObject go = new("Class Sync");
        DontDestroyOnLoad(go);
        go.AddComponent<ClassSync>();
    }

    void Awake()
    {
        Instance = this;
        root = HmData.Classes;
#if UNITY_ANDROID && !UNITY_EDITOR
        // created by the app itself, the folder is the app's own: a folder the adb shell makes first is owned by the shell (mode 770 under
        // scoped storage) and the app could neither list nor write it (docs/QUEST.md, deploy_data); pair-headset then only adds sync.json
        try
        {
            Directory.CreateDirectory(root);
        }
        catch (Exception e)
        {
            Debug.LogWarning($"ClassSync: cannot create {root}: {e.Message}");
        }
#endif
    }

    /// <summary>the app can create and delete in hm_classes (null) or why not</summary>
    string WritableProblem()
    {
        try
        {
            string probe = Path.Combine(root, ".probe_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(probe);
            Directory.Delete(probe);
            return null;
        }
        catch (Exception e)
        {
            return $"{HeadsetClassesPath()} is not writable by the app ({e.GetType().Name}); on the PC: adb shell chmod 777 {HeadsetClassesPath()}";
        }
    }

    static string HeadsetClassesPath() => "/sdcard/Android/data/" + Application.identifier + "/files/" + HmData.ClassesFolderName;

    void Start()
    {
        ShowInstalledOnly();
        if (Paired) Sync();
        else StatusLine = RefreshNotPaired();
        nextMenuSync = Time.unscaledTime + MenuIntervalS;
    }

    void OnDestroy()
    {
        if (Instance == this) Instance = null;
    }

    public const string NotPairedText = "Not paired: plug into the PC and run pair-headset";

    void Update()
    {
        HmVr.VrMenu menu = HmVr.VrMenu.Instance;
        bool menuOpen = menu != null && menu.IsOpen;
        if (!menuOpen) nextMenuSync = Mathf.Max(nextMenuSync, Time.unscaledTime + 30f); // the 5-minute cadence counts only while the menu is open
        else if (Time.unscaledTime >= nextMenuSync)
        {
            nextMenuSync = Time.unscaledTime + MenuIntervalS;
            if (Paired) Sync();
        }
    }

    // ------------------------------------------------------------------ public actions (the VR menu, the CLI)

    /// <summary>starts a sync (or asks the running one to go again when it ends)</summary>
    public void Sync()
    {
        if (!Paired)
        {
            StatusLine = RefreshNotPaired();
            return;
        }

        if (routine != null)
        {
            syncAgain = true;
            return;
        }

        routine = StartCoroutine(Run());
    }

    /// <summary>Download (true) or Remove (false): tells the PC (POST /v1/headset/want), then syncs. Remove deletes the local copy at once.</summary>
    public void SetWanted(string classId, bool wanted)
    {
        ClassState s = classes.FirstOrDefault(c => c.ClassId == classId);
        if (s != null)
        {
            s.Wanted = wanted;
            s.Status = wanted ? (s.InstalledVersion != null && s.InstalledVersion == s.Version ? Status.OnHeadset : Status.Queued) : Status.Available;
            s.Reason = null;
            if (!wanted) s.InstalledVersion = null;
            Revision++;
        }

        if (!wanted && !IsPlaying(classId)) ClassSyncCore.DeleteClass(root, classId);
        pendingWants.Enqueue((classId, wanted));
        Sync();
    }

    // ------------------------------------------------------------------ the sync

    IEnumerator Run()
    {
        try
        {
            do
            {
                syncAgain = false;
                yield return RunOnce();
            } while (syncAgain);
        }
        finally
        {
            routine = null;
        }
    }

    IEnumerator RunOnce()
    {
        ClassSyncConfig cfg;
        try
        {
            cfg = ClassSyncCore.ReadConfig(root);
        }
        catch (Exception e)
        {
            StatusLine = "sync.json unreadable: " + e.Message;
            Debug.LogWarning("ClassSync: " + StatusLine);
            yield break;
        }

        string notWritable = WritableProblem();
        if (notWritable != null)
        {
            StatusLine = notWritable;
            Debug.LogWarning("ClassSync: " + StatusLine);
            yield break;
        }

        // 1. the first address that answers
        StatusLine = "Looking for the PC...";
        string baseUrl = null;
        foreach (string url in cfg.Urls)
        {
            if (!ClassSyncCore.UrlAllowed(url, out string why))
            {
                Debug.LogWarning($"ClassSync: skipping {url}: {why}");
                continue;
            }

            using UnityWebRequest h = UnityWebRequest.Get(url + "/v1/health");
            h.timeout = HealthTimeoutS;
            yield return h.SendWebRequest();
            if (h.result == UnityWebRequest.Result.Success)
            {
                baseUrl = url;
                break;
            }
        }

        ActiveUrl = baseUrl;
        if (baseUrl == null)
        {
            StatusLine = "PC not reachable (Tailscale off, or not plugged in with adb reverse)";
            Debug.Log("ClassSync: " + StatusLine);
            yield break;
        }

        Debug.Log($"ClassSync: using {baseUrl} ({cfg.Headset})");

        // 2. the Download / Remove taps made since the last sync
        while (pendingWants.Count > 0)
        {
            (string id, bool wanted) = pendingWants.Peek();
            Req want = new();
            yield return Send(baseUrl, cfg, "POST", "/v1/headset/want", ClassSyncCore.WantJson(id, wanted), want);
            if (!want.Ok && want.Code != 404)
            {
                StatusLine = "Could not tell the PC: " + want.Error;
                yield break;
            }

            pendingWants.Dequeue();
        }

        // 3. the catalog
        Req cat = new();
        yield return Send(baseUrl, cfg, "GET", "/v1/headset/catalog", null, cat);
        if (!cat.Ok)
        {
            StatusLine = "Catalog: " + cat.Error;
            yield break;
        }

        ClassCatalog catalog;
        try
        {
            catalog = ClassCatalog.Parse(cat.Text);
        }
        catch (Exception e)
        {
            StatusLine = "Catalog unreadable: " + e.Message;
            yield break;
        }

        Dictionary<string, string> installed = ClassSyncCore.Installed(root);
        MergeStates(catalog, installed);

        // 4. the classes no longer wanted (not the one playing: it goes at the next sync)
        List<string> keep = PlayingClasses();
        List<string> removed = ClassSyncCore.DeleteUnwanted(root, catalog, keep);
        if (removed.Count > 0) Debug.Log($"ClassSync: removed {string.Join(", ", removed)}");

        // 5. every wanted class whose installed version differs
        int done = 0, failed = 0;
        foreach (ClassCatalogEntry c in catalog.Classes.Where(c => c.Wanted))
        {
            if (installed.TryGetValue(c.ClassId, out string v) && v == c.Version) continue;
            ClassState st = State(c.ClassId);
            Outcome o = new();
            yield return Fetch(baseUrl, cfg, c, st, o);
            if (o.Ok) done++;
            else failed++;
            Revision++;
        }

        // 6. the report
        installed = ClassSyncCore.Installed(root);
        foreach (ClassState s in classes) s.InstalledVersion = installed.TryGetValue(s.ClassId, out string iv) ? iv : null;
        Req rep = new();
        yield return Send(baseUrl, cfg, "POST", "/v1/headset/report", ClassSyncCore.ReportJson(installed, FreeBytes(), Application.version), rep);
        LastSync = DateTime.Now;
        StatusLine = failed > 0 ? $"Synced {DateTime.Now:HH:mm}: {failed} class(es) failed" :
            done > 0 ? $"Synced {DateTime.Now:HH:mm}: {done} new class(es)" : $"Up to date ({DateTime.Now:HH:mm})";
        if (!rep.Ok) Debug.LogWarning("ClassSync: report failed: " + rep.Error);
        if (done > 0 || removed.Count > 0) FilmLibrary.EnsureInstance();
        Revision++;
    }

    sealed class Outcome
    {
        public bool Ok;
    }

    IEnumerator Fetch(string baseUrl, ClassSyncConfig cfg, ClassCatalogEntry c, ClassState st, Outcome outcome)
    {
        st.Status = Status.Downloading;
        st.Progress = 0f;
        st.Reason = null;
        Revision++;
        StatusLine = $"Downloading {c.Title}...";

        Req mr = new();
        yield return Send(baseUrl, cfg, "GET", $"/v1/headset/manifest/{c.ClassId}/{c.Version}", null, mr);
        if (!mr.Ok)
        {
            Fail(st, "manifest: " + mr.Error);
            yield break;
        }

        ClassManifest m;
        List<ClassFileTask> plan;
        try
        {
            m = ClassManifest.Parse(mr.Text);
            if (m.ClassId != c.ClassId || m.Version != c.Version) throw new FormatException("the manifest is for another class or version");
            plan = ClassSyncCore.Plan(root, m, ClassSyncCore.LocalBlobs(root));
        }
        catch (Exception e)
        {
            Fail(st, "manifest: " + e.Message);
            yield break;
        }

        if (!ClassSyncCore.EnoughSpace(ClassSyncCore.BytesToWrite(plan), FreeBytes(), out string space))
        {
            Fail(st, space);
            yield break;
        }

        long total = Math.Max(1, m.TotalBytes), have = plan.Where(t => t.Action == ClassFileAction.Have).Sum(t => t.File.Size);
        foreach (ClassFileTask t in plan)
        {
            if (t.Action == ClassFileAction.Have) continue;
            if (t.Action == ClassFileAction.Copy)
            {
                Task copy = Task.Run(() => ClassSyncCore.CopyInto(t));
                while (!copy.IsCompleted) yield return null;
                if (copy.IsFaulted)
                {
                    Fail(st, "copy failed: " + copy.Exception?.GetBaseException().Message);
                    yield break;
                }

                have += t.File.Size;
                st.Progress = have / (float)total;
                continue;
            }

            Req br = new();
            long before = have;
            yield return Download(baseUrl, cfg, t, br, got => st.Progress = (before + got) / (float)total);
            if (!br.Ok)
            {
                Fail(st, br.Error);
                yield break;
            }

            have += t.File.Size;
            st.Progress = have / (float)total;
        }

        StatusLine = $"Checking {c.Title}...";
        string err = null;
        bool ok = false;
        Task install = Task.Run(() => ok = ClassSyncCore.Install(root, m, out err, out _));
        while (!install.IsCompleted) yield return null;
        if (install.IsFaulted) err = install.Exception?.GetBaseException().Message;
        if (!ok)
        {
            Fail(st, err ?? "install failed");
            yield break;
        }

        st.InstalledVersion = m.Version;
        st.Status = Status.OnHeadset;
        st.Progress = 1f;
        Debug.Log($"ClassSync: installed {c.ClassId} {c.Version} ({ClassSyncCore.Mb(m.TotalBytes)})");
        outcome.Ok = true;
    }

    void Fail(ClassState st, string why)
    {
        st.Status = Status.Failed;
        st.Reason = why;
        Revision++;
        Debug.LogWarning($"ClassSync: {st.ClassId}: {why}");
    }

    // ------------------------------------------------------------------ HTTP

    sealed class Req
    {
        public bool Ok;
        public long Code;
        public string Text, Error;
    }

    static void Auth(UnityWebRequest r, ClassSyncConfig cfg) => r.SetRequestHeader("Authorization", "Bearer " + cfg.Token);

    static IEnumerator Send(string baseUrl, ClassSyncConfig cfg, string method, string path, string jsonBody, Req res)
    {
        using UnityWebRequest r = new(baseUrl + path, method) { downloadHandler = new DownloadHandlerBuffer(), timeout = RequestTimeoutS };
        if (jsonBody != null)
        {
            r.uploadHandler = new UploadHandlerRaw(System.Text.Encoding.UTF8.GetBytes(jsonBody)) { contentType = "application/json" };
            r.SetRequestHeader("Content-Type", "application/json");
        }

        Auth(r, cfg);
        yield return r.SendWebRequest();
        res.Code = r.responseCode;
        res.Text = r.downloadHandler?.text;
        res.Ok = r.result == UnityWebRequest.Result.Success && r.responseCode >= 200 && r.responseCode < 300;
        if (!res.Ok) res.Error = HttpError(r, res.Text);
    }

    static string HttpError(UnityWebRequest r, string body)
    {
        string api = body != null ? ClassSyncCore.ErrorMessage(body) : null;
        if (r.responseCode == 401) return "the headset's pairing was revoked or is unknown (pair again)";
        if (api != null) return $"HTTP {r.responseCode} {api}";
        return r.responseCode > 0 ? $"HTTP {r.responseCode}" : r.error ?? "network error";
    }

    /// <summary>one blob into its .tmp file, resuming a partial one with Range: bytes=&lt;existing&gt;-</summary>
    static IEnumerator Download(string baseUrl, ClassSyncConfig cfg, ClassFileTask t, Req res, Action<long> progress)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(t.Destination)!);
            long existing = File.Exists(t.Destination) ? new FileInfo(t.Destination).Length : 0;
            if (existing > t.File.Size)
            {
                File.Delete(t.Destination);
                existing = 0;
            }

            if (existing == t.File.Size)
            {
                res.Ok = true;
                yield break;
            }

            using UnityWebRequest r = new($"{baseUrl}/v1/headset/blob/{t.File.Sha256}", UnityWebRequest.kHttpVerbGET,
                new DownloadHandlerFile(t.Destination, existing > 0) { removeFileOnAbort = false }, null);
            r.timeout = 0; // a big file over a slow line: the stall check below aborts a dead transfer instead
            Auth(r, cfg);
            if (existing > 0) r.SetRequestHeader("Range", $"bytes={existing}-");
            UnityWebRequestAsyncOperation op = r.SendWebRequest();
            ulong last = 0;
            float lastMove = Time.unscaledTime;
            while (!op.isDone)
            {
                if (r.downloadedBytes != last)
                {
                    last = r.downloadedBytes;
                    lastMove = Time.unscaledTime;
                }
                else if (Time.unscaledTime - lastMove > StallSeconds)
                {
                    r.Abort();
                    break;
                }

                progress(existing + (long)r.downloadedBytes);
                yield return null;
            }

            long code = r.responseCode;
            if (existing > 0 && (code == 200 || code == 416))
            {
                // the server sent the whole file (or the partial one is stale): start the file again
                File.Delete(t.Destination);
                if (attempt == 0) continue;
            }

            res.Code = code;
            res.Ok = r.result == UnityWebRequest.Result.Success && (code == 200 || code == 206);
            if (!res.Ok)
            {
                res.Error = r.result == UnityWebRequest.Result.ConnectionError && code == 0 ? "download interrupted (resumes at the next sync)" : HttpError(r, null);
                yield break;
            }

            if (new FileInfo(t.Destination).Length != t.File.Size)
            {
                res.Ok = false;
                res.Error = "download incomplete (resumes at the next sync)";
            }

            yield break;
        }
    }

    // ------------------------------------------------------------------ state

    ClassState State(string id)
    {
        ClassState s = classes.FirstOrDefault(c => c.ClassId == id);
        if (s != null) return s;
        s = new ClassState { ClassId = id, Title = id };
        classes.Add(s);
        return s;
    }

    /// <summary>before the first catalog: the classes already on the headset</summary>
    void ShowInstalledOnly()
    {
        foreach (KeyValuePair<string, string> kv in ClassSyncCore.Installed(root))
        {
            ClassState s = State(kv.Key);
            s.InstalledVersion = kv.Value;
            s.Version = kv.Value;
            s.Wanted = true;
            s.Status = Status.OnHeadset;
            try
            {
                Newtonsoft.Json.Linq.JObject e = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(Path.Combine(ClassSyncCore.ClassDir(root, kv.Key), HmData.LibraryEntryFile)));
                s.Title = e.Value<string>("title") ?? kv.Key;
                s.Subtitle = e.Value<string>("subtitle") ?? "";
            }
            catch (Exception)
            {
                // the id stays the title
            }
        }

        Revision++;
    }

    void MergeStates(ClassCatalog catalog, Dictionary<string, string> installed)
    {
        Dictionary<string, ClassState> old = classes.ToDictionary(c => c.ClassId);
        classes.Clear();
        foreach (ClassCatalogEntry c in catalog.Classes)
        {
            ClassState s = old.TryGetValue(c.ClassId, out ClassState o) ? o : new ClassState { ClassId = c.ClassId };
            s.Title = c.Title;
            s.Subtitle = c.Subtitle;
            s.Version = c.Version;
            s.Bytes = c.Bytes;
            s.Wanted = c.Wanted;
            s.InstalledVersion = installed.TryGetValue(c.ClassId, out string v) ? v : null;
            if (!c.Wanted) s.Status = Status.Available;
            else if (s.InstalledVersion == c.Version) s.Status = Status.OnHeadset;
            else if (s.Status != Status.Failed) s.Status = Status.Queued;
            classes.Add(s);
        }

        Revision++;
    }

    /// <summary>the class whose capture is loaded right now (never deleted under the player)</summary>
    List<string> PlayingClasses()
    {
        List<string> r = new();
        string folder = HeadMovement.Instance != null ? HeadMovement.Instance.Manifest?.Folder : null;
        if (string.IsNullOrEmpty(folder)) return r;
        try
        {
            string full = Path.GetFullPath(folder);
            string rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (full.StartsWith(rootFull, StringComparison.Ordinal)) r.Add(full.Substring(rootFull.Length).Split(Path.DirectorySeparatorChar)[0]);
        }
        catch (Exception)
        {
            // not a class
        }

        return r;
    }

    bool IsPlaying(string classId) => PlayingClasses().Contains(classId);

    /// <summary>free bytes where the classes go (null = unknown)</summary>
    long? FreeBytes()
    {
        try
        {
            Directory.CreateDirectory(root);
#if UNITY_ANDROID && !UNITY_EDITOR
            using AndroidJavaObject stat = new("android.os.StatFs", root);
            return stat.Call<long>("getAvailableBytes");
#else
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!).AvailableFreeSpace;
#endif
        }
        catch (Exception)
        {
            return null;
        }
    }

    public Dictionary<string, object> StateDict() => new()
    {
        ["paired"] = Paired, ["busy"] = Busy, ["status"] = StatusLine, ["url"] = ActiveUrl, ["classesRoot"] = root,
        ["classes"] = classes.Select(c => new Dictionary<string, object>
        {
            ["id"] = c.ClassId, ["title"] = c.Title, ["state"] = c.StateText, ["wanted"] = c.Wanted, ["version"] = c.Version, ["installed"] = c.InstalledVersion
        }).ToList()
    };
}
