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
/// Downloads the classes the shelf has for this headset (dancecap docs/REMOTE_AND_HEADSET.md §5, contract §11) into HmData.Classes.
/// The shelf is the phone (ClassCap serves it at https://&lt;phone-ip&gt;:8443, PHONE_CLOUD_JOBS.md §9.7-9.9) or the PC.
/// hm_classes/sync.json lists the paired phones ("servers": url, its own hmq_ token, the SPKI pin of its self-signed certificate;
/// written by "Pair with phone" in the Classes panel) and the PC's addresses ("urls" + "token": the Tailscale https one, then
/// http://127.0.0.1:8800 through adb reverse; written by `python -m dancecap.intake_server pair-headset ... --adb`). Tokens are sent as
/// Bearer headers and never logged or shown. Every connection to a phone passes only when its certificate's key matches the pin.
///
/// A sync: the first address whose /v1/health answers within 3 s (the phones first, then the PC urls); when none does and phones are
/// paired, a UDP where? for each (port 8801) and a pinned health probe of the addresses it answers from (sync.json is rewritten with the
/// new url); the catalog; for every wanted class whose installed version differs,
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

    public const string NotPairedText = "Not paired: tap Pair with phone (ClassCap > Pair headset on the phone), or run pair-headset on the PC";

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

        // 1. the first address that answers: the phones (pinned), then the PC urls
        StatusLine = cfg.Servers.Count > 0 ? "Looking for the phone..." : "Looking for the PC...";
        ClassSyncEndpoint ep = null;
        foreach (ClassSyncEndpoint e in cfg.Endpoints())
        {
            if (!EndpointAllowed(e, out string why))
            {
                Debug.LogWarning($"ClassSync: skipping {e.Url}: {why}");
                continue;
            }

            Probe h = new();
            yield return Health(e.Url, e.Spki, false, h);
            if (h.Ok)
            {
                ep = e;
                break;
            }
        }

        // 2. every address failed: ask the paired phones where they are now (UDP where?), accept an address only through the pin
        if (ep == null && cfg.Servers.Count > 0)
        {
            StatusLine = "Looking for the phone on the network...";
            Found moved = new();
            yield return Rediscover(cfg, moved);
            ep = moved.Endpoint;
        }

        ActiveUrl = ep?.Url;
        if (ep == null)
        {
            StatusLine = cfg.Servers.Count > 0
                ? "Phone not found: ClassCap open on the phone, both on the same Wi-Fi (a guest or isolated network keeps devices apart)"
                : "PC not reachable (Tailscale off, or not plugged in with adb reverse)";
            Debug.Log("ClassSync: " + StatusLine);
            yield break;
        }

        Debug.Log($"ClassSync: using {ep} ({cfg.Headset})");

        // 3. the Download / Remove taps made since the last sync
        while (pendingWants.Count > 0)
        {
            (string id, bool wanted) = pendingWants.Peek();
            Req want = new();
            yield return Send(ep, "POST", "/v1/headset/want", ClassSyncCore.WantJson(id, wanted), want);
            if (!want.Ok && want.Code != 404)
            {
                StatusLine = "Could not tell the shelf: " + want.Error;
                yield break;
            }

            pendingWants.Dequeue();
        }

        // 4. the catalog
        Req cat = new();
        yield return Send(ep, "GET", "/v1/headset/catalog", null, cat);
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

        // 5. the classes no longer wanted (not the one playing: it goes at the next sync)
        List<string> keep = PlayingClasses();
        List<string> removed = ClassSyncCore.DeleteUnwanted(root, catalog, keep);
        if (removed.Count > 0) Debug.Log($"ClassSync: removed {string.Join(", ", removed)}");

        // 6. every wanted class whose installed version differs
        int done = 0, failed = 0;
        foreach (ClassCatalogEntry c in catalog.Classes.Where(c => c.Wanted))
        {
            if (installed.TryGetValue(c.ClassId, out string v) && v == c.Version) continue;
            ClassState st = State(c.ClassId);
            Outcome o = new();
            yield return Fetch(ep, c, st, o);
            if (o.Ok) done++;
            else failed++;
            Revision++;
        }

        // 7. the report
        installed = ClassSyncCore.Installed(root);
        foreach (ClassState s in classes) s.InstalledVersion = installed.TryGetValue(s.ClassId, out string iv) ? iv : null;
        Req rep = new();
        yield return Send(ep, "POST", "/v1/headset/report", ClassSyncCore.ReportJson(installed, FreeBytes(), Application.version), rep);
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

    IEnumerator Fetch(ClassSyncEndpoint ep, ClassCatalogEntry c, ClassState st, Outcome outcome)
    {
        st.Status = Status.Downloading;
        st.Progress = 0f;
        st.Reason = null;
        Revision++;
        StatusLine = $"Downloading {c.Title}...";

        Req mr = new();
        yield return Send(ep, "GET", $"/v1/headset/manifest/{c.ClassId}/{c.Version}", null, mr);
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
            yield return Download(ep, t, br, got => st.Progress = (before + got) / (float)total);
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

    // ------------------------------------------------------------------ endpoints: health, pin, rediscovery

    /// <summary>a phone url must be https (and is pinned); a PC url follows UrlAllowed (https anywhere, http only to loopback)</summary>
    static bool EndpointAllowed(ClassSyncEndpoint e, out string why)
    {
        why = null;
        if (!e.Pinned) return ClassSyncCore.UrlAllowed(e.Url, out why);
        if (ClassSyncCore.HttpsUrl(e.Url)) return true;
        why = "a phone url must be https";
        return false;
    }

    sealed class Probe
    {
        public bool Ok;
        public long Code;
        public string Text, SeenSpki, Error;
    }

    /// <summary>
    /// GET &lt;url&gt;/v1/health within 3 s. With a pin, the TLS handshake must show that key. <paramref name="firstUse"/> (no pin): any
    /// certificate is accepted and its key recorded in <see cref="Probe.SeenSpki"/> (pairing with a typed address; the key check digits
    /// confirm it). Neither: the platform's TLS checks (a PC url).
    /// </summary>
    static IEnumerator Health(string url, string pin, bool firstUse, Probe res)
    {
        using UnityWebRequest h = UnityWebRequest.Get(url + "/v1/health");
        h.timeout = HealthTimeoutS;
        h.redirectLimit = 0;
        PinnedCertHandler cert = !string.IsNullOrEmpty(pin) ? new PinnedCertHandler(pin) : firstUse ? new PinnedCertHandler(null) : null;
        if (cert != null) h.certificateHandler = cert;
        yield return h.SendWebRequest();
        res.Code = h.responseCode;
        res.Text = h.downloadHandler?.text;
        res.SeenSpki = cert?.SeenSpki;
        res.Ok = h.result == UnityWebRequest.Result.Success;
        if (!res.Ok) res.Error = h.error ?? $"HTTP {h.responseCode}";
    }

    sealed class Found
    {
        public ClassSyncEndpoint Endpoint;
    }

    /// <summary>
    /// UDP where? for each paired phone (2 s each, off the main thread); a reply counts only when its key is the pinned one AND a pinned
    /// TLS health probe of https://&lt;addr&gt;:&lt;port&gt; passes. The phone's url in sync.json is then rewritten (atomically).
    /// </summary>
    IEnumerator Rediscover(ClassSyncConfig cfg, Found result)
    {
        foreach (ClassSyncServer s in cfg.Servers.ToList())
        {
            string probe = ClassSyncCore.WhereProbe(s.PhoneId);
            Task<List<PhoneDiscovery.Found>> t = Task.Run(() => PhoneDiscovery.Probe(probe, 2000));
            while (!t.IsCompleted) yield return null;
            if (t.IsFaulted)
            {
                Debug.LogWarning("ClassSync: discovery failed: " + t.Exception?.GetBaseException().Message);
                continue;
            }

            foreach (PhoneDiscovery.Found f in t.Result)
            {
                if (f.Reply.PhoneId != s.PhoneId || !ClassSyncCore.PinMatches(s.Spki, f.Reply.Spki)) continue;
                foreach (string url in f.Urls)
                {
                    if (url == s.Url) continue; // already tried
                    Probe h = new();
                    yield return Health(url, s.Spki, false, h);
                    if (!h.Ok) continue;
                    string phoneId = s.PhoneId;
                    Task save = Task.Run(() => ClassSyncCore.RewriteServerUrlAtomic(root, phoneId, url));
                    while (!save.IsCompleted) yield return null;
                    if (save.IsFaulted) Debug.LogWarning("ClassSync: could not save the phone's new address: " + save.Exception?.GetBaseException().Message);
                    Debug.Log($"ClassSync: {s.Name} moved to {url}");
                    result.Endpoint = new ClassSyncEndpoint { Url = url, Token = s.Token, Spki = s.Spki, PhoneId = s.PhoneId, Name = s.Name };
                    yield break;
                }
            }
        }
    }

    // ------------------------------------------------------------------ pairing with a phone (the Classes panel's "Pair with phone")

    public enum PairStep { Idle, Searching, Choose, Manual, Connecting, Code, Sending, Confirm, Saving, Error }

    public sealed class PairCandidate
    {
        public string Name, PhoneId, Spki;
        public List<string> Urls = new();

        /// <summary>the address shown on the button</summary>
        public string Address => Urls.Count > 0 ? new Uri(Urls[0]).Host : "";
    }

    public PairStep Pairing { get; private set; } = PairStep.Idle;

    /// <summary>what the pairing screen says under its title (an error, a hint)</summary>
    public string PairMessage { get; private set; } = "";

    public IReadOnlyList<PairCandidate> PairCandidates => pairCandidates;

    /// <summary>the phone being paired (its name) and, in the Confirm step, the 6 key check digits the phone must show too</summary>
    public string PairPhoneName { get; private set; } = "";
    public string PairKeyCheck { get; private set; } = "";

    readonly List<PairCandidate> pairCandidates = new();
    Coroutine pairRoutine;
    string pairUrl, pairPin;
    ClassSyncServer pairResult;
    int pairGeneration;

    void SetPair(PairStep step, string message = "")
    {
        Pairing = step;
        PairMessage = message ?? "";
        Revision++;
    }

    void StartPairRoutine(IEnumerator r)
    {
        if (pairRoutine != null) StopCoroutine(pairRoutine);
        pairGeneration++;
        pairRoutine = StartCoroutine(r);
    }

    /// <summary>step 1: UDP pair? (the phone answers only while its Pair headset window is open); the replies are listed</summary>
    public void PairSearch()
    {
        pairResult = null;
        PairKeyCheck = "";
        pairCandidates.Clear();
        SetPair(PairStep.Searching, "Looking for phones on this Wi-Fi...");
        StartPairRoutine(SearchRoutine(pairGeneration + 1));
    }

    IEnumerator SearchRoutine(int gen)
    {
        string probe = ClassSyncCore.PairProbe();
        Task<List<PhoneDiscovery.Found>> t = Task.Run(() => PhoneDiscovery.Probe(probe, 2500));
        while (!t.IsCompleted) yield return null;
        if (gen != pairGeneration) yield break;
        pairCandidates.Clear();
        if (!t.IsFaulted)
        {
            foreach (PhoneDiscovery.Found f in t.Result)
            {
                pairCandidates.Add(new PairCandidate { Name = f.Reply.Name, PhoneId = f.Reply.PhoneId, Spki = f.Reply.Spki, Urls = f.Urls });
            }
        }

        SetPair(PairStep.Choose, pairCandidates.Count > 0 ? "Choose your phone"
            : "No phone answered. On the phone: ClassCap > Pair headset. Both must be on the same Wi-Fi (a guest or isolated network keeps devices apart). Or enter the phone's address.");
        pairRoutine = null;
    }

    /// <summary>a phone from the list: connect to it pinned to the key of its reply</summary>
    public void PairChoose(int index)
    {
        if (Pairing != PairStep.Choose || index < 0 || index >= pairCandidates.Count) return;
        PairCandidate c = pairCandidates[index];
        PairPhoneName = c.Name;
        SetPair(PairStep.Connecting, $"Connecting to {c.Name}...");
        StartPairRoutine(ConnectRoutine(pairGeneration + 1, c));
    }

    IEnumerator ConnectRoutine(int gen, PairCandidate c)
    {
        foreach (string url in c.Urls)
        {
            Probe h = new();
            yield return Health(url, c.Spki, false, h);
            if (gen != pairGeneration) yield break;
            if (!h.Ok) continue;
            pairUrl = url;
            pairPin = c.Spki;
            PairKeyCheck = ClassSyncCore.KeyCheck(pairPin);
            SetPair(PairStep.Confirm, $"Does {c.Name} show the same key check digits?");
            pairRoutine = null;
            yield break;
        }

        SetPair(PairStep.Error, $"{c.Name} answered but its secure connection failed (or its key changed). Try again, or enter its address.");
        pairRoutine = null;
    }

    /// <summary>the keypad for a typed address (when discovery finds nothing: a network that drops broadcasts)</summary>
    public void PairManualEntry() => SetPair(PairStep.Manual, "Type the phone's address (ClassCap > Pair headset shows it)");

    /// <summary>a typed address: the key comes from the TLS handshake of GET /v1/health (trust on first use, confirmed by the key check)</summary>
    public void PairManual(string typed)
    {
        string url = ClassSyncCore.ManualUrl(typed);
        if (url == null)
        {
            SetPair(PairStep.Manual, "Not an address: four numbers with dots, like 192.168.1.23");
            return;
        }

        PairPhoneName = "Phone at " + new Uri(url).Host;
        SetPair(PairStep.Connecting, $"Connecting to {new Uri(url).Host}...");
        StartPairRoutine(ManualRoutine(pairGeneration + 1, url));
    }

    IEnumerator ManualRoutine(int gen, string url)
    {
        Probe h = new();
        yield return Health(url, null, true, h);
        if (gen != pairGeneration) yield break;
        pairRoutine = null;
        string id = h.Ok ? ClassSyncCore.HealthPhoneId(h.Text) : null;
        if (!h.Ok || h.SeenSpki == null)
        {
            SetPair(PairStep.Error, "No ClassCap at that address. Check the address on the phone; both must be on the same Wi-Fi.");
            yield break;
        }

        if (id == null || !h.SeenSpki.StartsWith(id, StringComparison.Ordinal))
        {
            SetPair(PairStep.Error, "That address is not a ClassCap phone (its key does not match its id).");
            yield break;
        }

        pairUrl = url;
        pairPin = h.SeenSpki;
        PairKeyCheck = ClassSyncCore.KeyCheck(pairPin);
        SetPair(PairStep.Confirm, $"Does {PairPhoneName} show the same key check digits?");
    }

    /// <summary>step 2: the key check digits match the phone's screen; now ask for the 6-digit pairing code (never send the code before the TLS key is verified)</summary>
    public void PairConfirm()
    {
        if (Pairing != PairStep.Confirm || string.IsNullOrEmpty(pairUrl) || string.IsNullOrEmpty(pairPin)) return;
        SetPair(PairStep.Code, $"Type the 6-digit code {PairPhoneName} shows");
    }

    /// <summary>step 3: POST /v1/pair with the code over the verified pinned TLS key, then save into sync.json</summary>
    public void PairSubmitCode(string code)
    {
        if (Pairing != PairStep.Code) return;
        if (!ClassSyncCore.ValidPairCode(code))
        {
            SetPair(PairStep.Code, "The code has 6 digits");
            return;
        }

        SetPair(PairStep.Sending, "Pairing...");
        StartPairRoutine(SendCodeRoutine(pairGeneration + 1, code));
    }

    string HeadsetName()
    {
        try
        {
            return ClassSyncCore.PairHeadsetName(Paired ? ClassSyncCore.ReadConfig(root).Headset : null);
        }
        catch (Exception)
        {
            return ClassSyncCore.DefaultHeadset;
        }
    }

    IEnumerator SendCodeRoutine(int gen, string code)
    {
        string headset = HeadsetName();
        using UnityWebRequest r = new(pairUrl + "/v1/pair", UnityWebRequest.kHttpVerbPOST)
        {
            downloadHandler = new DownloadHandlerBuffer(), timeout = RequestTimeoutS, redirectLimit = 0,
            uploadHandler = new UploadHandlerRaw(System.Text.Encoding.UTF8.GetBytes(ClassSyncCore.PairRequestJson(code, headset, Application.version))) { contentType = "application/json" },
            certificateHandler = new PinnedCertHandler(pairPin)
        };
        r.SetRequestHeader("Content-Type", "application/json");
        yield return r.SendWebRequest();
        if (gen != pairGeneration) yield break;
        pairRoutine = null;
        string body = r.downloadHandler?.text;
        if (r.result != UnityWebRequest.Result.Success || r.responseCode != 200)
        {
            long http = r.result == UnityWebRequest.Result.ConnectionError ? 0 : r.responseCode;
            string why = ClassSyncCore.PairErrorText(http, body);
            string errCode = ClassSyncCore.ErrorMessage(body ?? "") ?? "";
            bool retry = r.responseCode == 401 || errCode.StartsWith("bad_code", StringComparison.Ordinal);
            SetPair(retry ? PairStep.Code : PairStep.Error, why);
            yield break;
        }

        ClassSyncServer s = ClassSyncCore.ParsePairResponse(body, pairUrl, pairPin, PairPhoneName, out string bad);
        if (s == null)
        {
            SetPair(PairStep.Error, bad);
            yield break;
        }

        SetPair(PairStep.Saving, "Saving...");
        StartPairRoutine(SaveRoutine(pairGeneration + 1, s));
    }

    IEnumerator SaveRoutine(int gen, ClassSyncServer s)
    {
        string headset = HeadsetName();
        Task t = Task.Run(() => ClassSyncCore.AddServer(root, s, headset));
        while (!t.IsCompleted) yield return null;
        pairRoutine = null;
        if (t.IsFaulted)
        {
            SetPair(PairStep.Error, "Could not save the pairing: " + t.Exception?.GetBaseException().Message);
            yield break;
        }

        Debug.Log($"ClassSync: paired with {s}");
        PairKeyCheck = "";
        SetPair(PairStep.Idle);
        StatusLine = $"Paired with {s.Name}";
        Sync();
    }

    /// <summary>leaves the pairing screens; nothing is saved</summary>
    public void PairCancel()
    {
        if (pairRoutine != null) StopCoroutine(pairRoutine);
        pairRoutine = null;
        pairGeneration++;
        pairResult = null;
        pairUrl = pairPin = null;
        PairKeyCheck = "";
        pairCandidates.Clear();
        SetPair(PairStep.Idle);
    }

    /// <summary>the paired phones in sync.json (tokens left out), for the panel</summary>
    public List<ClassSyncServer> PairedPhones()
    {
        try
        {
            if (!Paired) return new List<ClassSyncServer>();
            return ClassSyncCore.ReadConfig(root).Servers.Select(x =>
            {
                ClassSyncServer c = x.Clone();
                c.Token = "";
                return c;
            }).ToList();
        }
        catch (Exception)
        {
            return new List<ClassSyncServer>();
        }
    }

    /// <summary>Forget phone: its entry leaves sync.json (the PC pairing stays; a file with nothing left goes)</summary>
    public void ForgetPhone(string phoneId)
    {
        try
        {
            if (ClassSyncCore.ForgetServer(root, phoneId)) StatusLine = "Phone forgotten";
        }
        catch (Exception e)
        {
            StatusLine = "Could not forget the phone: " + e.Message;
        }

        if (!Paired)
        {
            classes.Clear();
            ShowInstalledOnly();
        }

        Revision++;
    }

    // ------------------------------------------------------------------ HTTP

    sealed class Req
    {
        public bool Ok;
        public long Code;
        public string Text, Error;
    }

    /// <summary>the Bearer token of the endpoint and, for a phone, its certificate pin</summary>
    static void Auth(UnityWebRequest r, ClassSyncEndpoint ep)
    {
        r.SetRequestHeader("Authorization", "Bearer " + ep.Token);
        PinnedCertHandler.Attach(r, ep);
    }

    static IEnumerator Send(ClassSyncEndpoint ep, string method, string path, string jsonBody, Req res)
    {
        using UnityWebRequest r = new(ep.Url + path, method) { downloadHandler = new DownloadHandlerBuffer(), timeout = RequestTimeoutS, redirectLimit = 0 };
        if (jsonBody != null)
        {
            r.uploadHandler = new UploadHandlerRaw(System.Text.Encoding.UTF8.GetBytes(jsonBody)) { contentType = "application/json" };
            r.SetRequestHeader("Content-Type", "application/json");
        }

        Auth(r, ep);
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
    static IEnumerator Download(ClassSyncEndpoint ep, ClassFileTask t, Req res, Action<long> progress)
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

            long code;
            UnityWebRequest.Result reqResult;
            string reqErr;
            using (UnityWebRequest r = new($"{ep.Url}/v1/headset/blob/{t.File.Sha256}", UnityWebRequest.kHttpVerbGET,
                new DownloadHandlerFile(t.Destination, existing > 0) { removeFileOnAbort = false }, null))
            {
                r.timeout = 0; // a big file over a slow line: the stall check below aborts a dead transfer instead
                r.redirectLimit = 0;
                Auth(r, ep);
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

                code = r.responseCode;
                reqResult = r.result;
                reqErr = HttpError(r, null);
            }

            if (existing > 0 && (code == 200 || code == 416))
            {
                // the server sent the whole file (or the partial one is stale): start the file again
                File.Delete(t.Destination);
                if (attempt == 0) continue;
            }

            if (code >= 400 && File.Exists(t.Destination))
            {
                // DownloadHandlerFile may have written an error response body into the partial file: strip it before any resume
                try
                {
                    if (existing == 0) File.Delete(t.Destination);
                    else if (new FileInfo(t.Destination).Length > existing)
                    {
                        using FileStream fs = new(t.Destination, FileMode.Open, FileAccess.Write, FileShare.None);
                        fs.SetLength(existing);
                    }
                }
                catch (Exception)
                {
                    // best effort
                }
            }

            res.Code = code;
            res.Ok = reqResult == UnityWebRequest.Result.Success && (code == 200 || code == 206);
            if (!res.Ok)
            {
                res.Error = reqResult == UnityWebRequest.Result.ConnectionError && code == 0 ? "download interrupted (resumes at the next sync)" : reqErr;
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
        ["pairing"] = Pairing.ToString(), ["pairMessage"] = PairMessage,
        ["phones"] = PairedPhones().Select(p => new Dictionary<string, object> { ["name"] = p.Name, ["phone_id"] = p.PhoneId, ["url"] = p.Url }).ToList(),
        ["classes"] = classes.Select(c => new Dictionary<string, object>
        {
            ["id"] = c.ClassId, ["title"] = c.Title, ["state"] = c.StateText, ["wanted"] = c.Wanted, ["version"] = c.Version, ["installed"] = c.InstalledVersion
        }).ToList()
    };
}
