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
//   sync.json                               {"schema":1,"headset","urls":[...],"token":"hmq_...","servers":[{url,token,spki_sha256,phone_id,name}]}
//                                           (urls+token: pair-headset --adb; servers: Pair with phone; tokens never logged)
//   <class_id>/manifest.json                the manifest it was installed from (its files' sha256: local blob reuse, the report)
//   <class_id>/<capture>/..., films/..., thumbs/...   the files of the manifest
//   <class_id>/library_entry.json           the menu card, written LAST: a class folder without it is not complete
//   .tmp_<class_id>_<version>/              a download in progress (resumed by the next sync)
//   .old_<class_id>_<ticks>/                the previous version, moved aside for the swap, then deleted

/// <summary>one phone of sync.json's "servers" (PHONE_CLOUD_JOBS.md §9.9): its https url, its own hmq_ token, and the SPKI pin of its
/// self-signed certificate. <see cref="ToString"/> never shows the token.</summary>
public sealed class ClassSyncServer
{
    public string Url = "", Token = "", Spki = "", PhoneId = "", Name = "";

    public ClassSyncServer Clone() => (ClassSyncServer)MemberwiseClone();

    public override string ToString() => $"{Name} ({PhoneId}) at {Url}";
}

/// <summary>an address to try, in order: a phone (pinned) or a PC url (the token of sync.json, no pin)</summary>
public sealed class ClassSyncEndpoint
{
    public string Url, Token, Spki, PhoneId, Name;

    /// <summary>connections pass only when the leaf certificate's SPKI SHA-256 equals <see cref="Spki"/></summary>
    public bool Pinned => !string.IsNullOrEmpty(Spki);

    public override string ToString() => Pinned ? $"{Name} {Url} (pinned)" : Url;
}

/// <summary>
/// hm_classes/sync.json, schema 1 (additive): {"schema":1,"headset","urls":[...],"token":"hmq_...","servers":[{url,token,spki_sha256,
/// phone_id,name}]}. The PC's pair-headset --adb writes urls + token; pairing with the phone adds a servers entry. Either part may be
/// absent. Keys this viewer does not know are kept on a rewrite (<see cref="ToJson"/>). <see cref="ToString"/> never shows a token.
/// </summary>
public sealed class ClassSyncConfig
{
    public int Schema = 1;
    public string Headset = "";
    public List<string> Urls = new();
    public string Token = "";
    public List<ClassSyncServer> Servers = new();

    /// <summary>the file as read (unknown keys survive a rewrite)</summary>
    JObject raw;

    public static ClassSyncConfig Parse(string json)
    {
        JObject o = ClassSyncCore.ParseRaw(json);
        ClassSyncConfig c = new()
        {
            Schema = o.Value<int?>("schema") ?? 1, Headset = o.Value<string>("headset") ?? "", Token = o.Value<string>("token") ?? "", raw = o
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
        if (o["servers"] != null && o["servers"].Type != JTokenType.Null)
        {
            if (o["servers"] is not JArray servers) throw new FormatException("sync.json servers is not a list");
            HashSet<string> ids = new(StringComparer.Ordinal);
            foreach (JToken t in servers)
            {
                if (t is not JObject so) throw new FormatException("sync.json has a server that is not an object");
                ClassSyncServer s = new()
                {
                    Url = (so.Value<string>("url") ?? "").Trim().TrimEnd('/'), Token = so.Value<string>("token") ?? "",
                    Spki = so.Value<string>("spki_sha256") ?? "", PhoneId = so.Value<string>("phone_id") ?? "", Name = (so.Value<string>("name") ?? "").Trim()
                };
                if (!ClassSyncCore.ValidServer(s, out string why)) throw new FormatException("sync.json server: " + why);
                if (!ids.Add(s.PhoneId)) throw new FormatException($"sync.json lists phone {s.PhoneId} twice");
                if (string.IsNullOrEmpty(s.Name)) s.Name = s.PhoneId;
                c.Servers.Add(s);
            }
        }

        if (c.Servers.Count == 0)
        {
            if (string.IsNullOrEmpty(c.Token)) throw new FormatException("sync.json has no token");
            if (c.Urls.Count == 0) throw new FormatException("sync.json lists no urls");
        }

        return c;
    }

    /// <summary>the addresses in the order they are tried: the phones (each with its token and pin), then the urls with the token</summary>
    public List<ClassSyncEndpoint> Endpoints()
    {
        List<ClassSyncEndpoint> r = Servers.Select(s => new ClassSyncEndpoint { Url = s.Url, Token = s.Token, Spki = s.Spki, PhoneId = s.PhoneId, Name = s.Name }).ToList();
        if (!string.IsNullOrEmpty(Token)) r.AddRange(Urls.Select(u => new ClassSyncEndpoint { Url = u, Token = Token, Name = "PC" }));
        return r;
    }

    /// <summary>neither a phone nor a PC url left (Forget phone on a phone-only file): the file goes</summary>
    public bool Empty => Servers.Count == 0 && (Urls.Count == 0 || string.IsNullOrEmpty(Token));

    /// <summary>adds a phone, or replaces the entry with the same phone_id (a pairing again)</summary>
    public void MergeServer(ClassSyncServer s)
    {
        if (!ClassSyncCore.ValidServer(s, out string why)) throw new ArgumentException(why);
        int i = Servers.FindIndex(x => x.PhoneId == s.PhoneId);
        if (i >= 0) Servers[i] = s.Clone();
        else Servers.Add(s.Clone());
    }

    /// <summary>rediscovery: the phone answered from another address; true when the entry changed</summary>
    public bool RewriteServerUrl(string phoneId, string url)
    {
        ClassSyncServer s = Servers.FirstOrDefault(x => x.PhoneId == phoneId);
        url = url?.Trim().TrimEnd('/');
        if (s == null || string.IsNullOrEmpty(url) || s.Url == url) return false;
        if (!ClassSyncCore.HttpsUrl(url)) throw new ArgumentException("a phone url must be https");
        s.Url = url;
        return true;
    }

    public bool RemoveServer(string phoneId) => Servers.RemoveAll(x => x.PhoneId == phoneId) > 0;

    /// <summary>the file again: the keys read (the PC's urls, token, headset, anything unknown) as they were, schema 1, the servers</summary>
    public string ToJson()
    {
        JObject o = raw != null ? (JObject)raw.DeepClone() : new JObject();
        o["schema"] = 1;
        if (!string.IsNullOrEmpty(Headset) || o["headset"] != null) o["headset"] = Headset ?? "";
        if (Urls.Count > 0 || o["urls"] != null) o["urls"] = new JArray(Urls.Cast<object>().ToArray());
        if (!string.IsNullOrEmpty(Token) || o["token"] != null) o["token"] = Token ?? "";
        if (Servers.Count > 0)
        {
            o["servers"] = new JArray(Servers.Select(s => new JObject
            {
                ["url"] = s.Url, ["token"] = s.Token, ["spki_sha256"] = s.Spki, ["phone_id"] = s.PhoneId, ["name"] = s.Name
            }));
        }
        else o.Remove("servers");

        return o.ToString(Formatting.Indented);
    }

    public override string ToString() =>
        $"headset {Headset}, {Servers.Count} phone(s): {string.Join(", ", Servers)}; {Urls.Count} url(s): {string.Join(", ", Urls)}";
}

/// <summary>a phone's answer to pair? / where? on UDP 8801 (§9.8)</summary>
public sealed class DiscoveryReply
{
    public string PhoneId, Name, Spki;
    public int Port;
    public readonly List<string> Addrs = new();

    /// <summary>{"hm":"here","v":1,"phone_id","name","port","spki_sha256","addrs":[...]}, checked; null (and why) when it is not one</summary>
    public static DiscoveryReply Parse(string json, out string why)
    {
        why = null;
        JObject o;
        try
        {
            o = JObject.Parse(json);
        }
        catch (Exception)
        {
            why = "not JSON";
            return null;
        }

        try
        {
            if (o.Value<string>("hm") != "here") why = "not a here reply";
            else if (o.Value<int?>("v") != 1) why = "unknown version";
            else
            {
                DiscoveryReply r = new()
                {
                    PhoneId = o.Value<string>("phone_id") ?? "", Name = (o.Value<string>("name") ?? "").Trim(), Spki = o.Value<string>("spki_sha256") ?? "",
                    Port = o.Value<int?>("port") ?? 0
                };
                if (!ClassSyncCore.ValidSha(r.Spki)) why = "bad spki_sha256";
                else if (!ClassSyncCore.ValidPhoneId(r.PhoneId) || !r.Spki.StartsWith(r.PhoneId, StringComparison.Ordinal)) why = "phone_id does not match the key";
                else if (r.Port < 1 || r.Port > 65535) why = "bad port";
                else
                {
                    if (r.Name.Length > 64) r.Name = r.Name.Substring(0, 64);
                    if (r.Name.Length == 0) r.Name = r.PhoneId;
                    if (o["addrs"] is JArray a)
                    {
                        foreach (JToken t in a)
                        {
                            string s = t.Type == JTokenType.String ? ((string)t)?.Trim() : null;
                            if (ClassSyncCore.UsableAddress(s) && !r.Addrs.Contains(s)) r.Addrs.Add(s);
                        }
                    }

                    return r;
                }
            }
        }
        catch (Exception e)
        {
            why = "bad reply: " + e.Message;
        }

        return null;
    }

    /// <summary>https://&lt;addr&gt;:&lt;port&gt; for the address the reply came from, then each listed address (each once)</summary>
    public List<string> CandidateUrls(string senderAddress = null)
    {
        List<string> addrs = new();
        if (ClassSyncCore.UsableAddress(senderAddress)) addrs.Add(senderAddress);
        foreach (string a in Addrs)
        {
            if (!addrs.Contains(a)) addrs.Add(a);
        }

        return addrs.Select(a => ClassSyncCore.HttpsUrlFor(a, Port)).ToList();
    }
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

    static readonly object ConfigLock = new();

    public static ClassSyncConfig ReadConfig(string classesRoot)
    {
        lock (ConfigLock)
        {
            return ClassSyncConfig.Parse(File.ReadAllText(Path.Combine(classesRoot, SyncFile)));
        }
    }

    /// <summary>writes sync.json atomically (a .tmp file beside it, then replace): a crash leaves the old file or the new one, never half</summary>
    public static void SaveConfig(string classesRoot, ClassSyncConfig cfg)
    {
        lock (ConfigLock)
        {
            SaveConfigUnlocked(classesRoot, cfg);
        }
    }

    static void SaveConfigUnlocked(string classesRoot, ClassSyncConfig cfg)
    {
        Directory.CreateDirectory(classesRoot);
        string path = Path.Combine(classesRoot, SyncFile), tmp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
        File.WriteAllText(tmp, cfg.ToJson(), new UTF8Encoding(false));
        if (!File.Exists(path))
        {
            File.Move(tmp, path);
            return;
        }

        try
        {
            File.Replace(tmp, path, null);
        }
        catch (Exception)
        {
            // a file system without replace: the closest thing
            File.Delete(path);
            File.Move(tmp, path);
        }
    }

    /// <summary>atomically rewrites a paired phone's url in sync.json (rediscovery)</summary>
    public static bool RewriteServerUrlAtomic(string classesRoot, string phoneId, string url)
    {
        lock (ConfigLock)
        {
            ClassSyncConfig now = ClassSyncConfig.Parse(File.ReadAllText(Path.Combine(classesRoot, SyncFile)));
            if (!now.RewriteServerUrl(phoneId, url)) return false;
            SaveConfigUnlocked(classesRoot, now);
            return true;
        }
    }

    /// <summary>Forget phone: the entry goes; a file with nothing left to reach is deleted (the headset is then not paired)</summary>
    public static bool ForgetServer(string classesRoot, string phoneId)
    {
        lock (ConfigLock)
        {
            ClassSyncConfig cfg = ClassSyncConfig.Parse(File.ReadAllText(Path.Combine(classesRoot, SyncFile)));
            if (!cfg.RemoveServer(phoneId)) return false;
            if (cfg.Empty) File.Delete(Path.Combine(classesRoot, SyncFile));
            else SaveConfigUnlocked(classesRoot, cfg);
            return true;
        }
    }

    /// <summary>adds (or replaces) a paired phone in sync.json, keeping everything else in it (the PC's urls and token)</summary>
    public static ClassSyncConfig AddServer(string classesRoot, ClassSyncServer s, string headset)
    {
        lock (ConfigLock)
        {
            ClassSyncConfig cfg = null;
            string path = Path.Combine(classesRoot, SyncFile);
            if (File.Exists(path))
            {
                try
                {
                    cfg = ClassSyncConfig.Parse(File.ReadAllText(path));
                }
                catch (Exception)
                {
                    cfg = null; // unreadable: a fresh file with the phone only (the PC pairing can be written again)
                }
            }

            cfg ??= new ClassSyncConfig();
            if (string.IsNullOrEmpty(cfg.Headset)) cfg.Headset = headset ?? "";
            cfg.MergeServer(s);
            SaveConfigUnlocked(classesRoot, cfg);
            return cfg;
        }
    }

    // ------------------------------------------------------------------ phones (PHONE_CLOUD_JOBS.md §9.7-9.9)

    public const int PhonePort = 8443, DiscoveryPort = 8801;
    public const string DefaultHeadset = "quest3";

    /// <summary>a JSON object exactly as written: strings stay strings (no date conversion), so a rewrite keeps every value</summary>
    public static JObject ParseRaw(string json)
    {
        using JsonTextReader r = new(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
        return JObject.Load(r);
    }

    public static bool ValidPhoneId(string id) => id != null && id.Length == 16 && id.All(ch => ch is >= 'a' and <= 'f' or >= '0' and <= '9');

    /// <summary>^[a-z0-9][a-z0-9_-]{0,31}$</summary>
    public static bool ValidHeadsetName(string n) =>
        !string.IsNullOrEmpty(n) && n.Length <= 32 && (n[0] is >= 'a' and <= 'z' or >= '0' and <= '9') && n.All(ch => ch is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-');

    public static bool ValidPairCode(string code) => code != null && code.Length == 6 && code.All(ch => ch is >= '0' and <= '9');

    public static bool HttpsUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out Uri u) && u.Scheme == Uri.UriSchemeHttps && !string.IsNullOrEmpty(u.Host);

    /// <summary>a servers entry: https url, an hmq_ token, 64 lowercase hex pin, phone_id = its first 16 hex</summary>
    public static bool ValidServer(ClassSyncServer s, out string why)
    {
        why = null;
        if (s == null) why = "missing";
        else if (!HttpsUrl(s.Url)) why = "the url must be https";
        else if (string.IsNullOrEmpty(s.Token) || !s.Token.StartsWith("hmq_", StringComparison.Ordinal)) why = "no hmq_ token";
        else if (!ValidSha(s.Spki)) why = "spki_sha256 must be 64 lowercase hex";
        else if (!ValidPhoneId(s.PhoneId) || !s.Spki.StartsWith(s.PhoneId, StringComparison.Ordinal)) why = "phone_id must be the first 16 hex of spki_sha256";
        return why == null;
    }

    /// <summary>the 6 digits both screens show: int(spki[0:8], 16) % 1000000, zero-padded</summary>
    public static string KeyCheck(string spkiHex)
    {
        if (!ValidSha(spkiHex)) throw new ArgumentException("not a sha256 hex");
        ulong v = ulong.Parse(spkiHex.Substring(0, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return (v % 1000000UL).ToString("D6", CultureInfo.InvariantCulture);
    }

    public static string PairProbe() => new JObject { ["hm"] = "pair?", ["v"] = 1 }.ToString(Formatting.None);
    public static string WhereProbe(string phoneId) => new JObject { ["hm"] = "where?", ["v"] = 1, ["phone_id"] = phoneId }.ToString(Formatting.None);

    /// <summary>an IP literal the headset may connect to (not loopback, any, multicast or broadcast)</summary>
    public static bool UsableAddress(string a)
    {
        if (string.IsNullOrEmpty(a) || !System.Net.IPAddress.TryParse(a, out System.Net.IPAddress ip)) return false;
        if (System.Net.IPAddress.IsLoopback(ip) || ip.Equals(System.Net.IPAddress.Any) || ip.Equals(System.Net.IPAddress.IPv6Any) ||
            ip.Equals(System.Net.IPAddress.Broadcast)) return false;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && ip.GetAddressBytes()[0] >= 224) return false;
        // an IPv6 link-local address needs the interface's scope to connect: not usable from a reply
        return ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6 || (!ip.IsIPv6Multicast && !ip.IsIPv6LinkLocal);
    }

    public static string HttpsUrlFor(string address, int port)
    {
        System.Net.IPAddress ip = System.Net.IPAddress.Parse(address);
        string host = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[" + ip + "]" : ip.ToString();
        return $"https://{host}:{port}";
    }

    /// <summary>the address typed on the keypad ("192.168.1.23" or "192.168.1.23:8443") as https://addr:port, or null</summary>
    public static string ManualUrl(string typed)
    {
        typed = typed?.Trim();
        if (string.IsNullOrEmpty(typed)) return null;
        int port = PhonePort;
        string host = typed;
        int colon = typed.LastIndexOf(':');
        if (colon > 0 && typed.IndexOf(':') == colon)
        {
            if (!int.TryParse(typed.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535) return null;
            host = typed.Substring(0, colon);
        }

        if (!System.Net.IPAddress.TryParse(host, out System.Net.IPAddress ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return null;
        if (host.Count(ch => ch == '.') != 3 || !UsableAddress(host)) return null; // "10.1" parses too: only a full dotted quad
        return HttpsUrlFor(host, port);
    }

    // ------------------------------------------------------------------ certificates (the SPKI pin)

    /// <summary>
    /// the DER SubjectPublicKeyInfo of an X.509 certificate (DER), walked by hand: Certificate SEQUENCE { tbsCertificate SEQUENCE {
    /// [0] version (optional), serialNumber, signature, issuer, validity, subject, subjectPublicKeyInfo, ... } ... }. Null when it is not one.
    /// </summary>
    public static byte[] SpkiFromCertificate(byte[] der)
    {
        try
        {
            if (der == null) return null;
            if (!ReadTlv(der, 0, der.Length, out byte tag, out int cs, out int cl, out _) || tag != 0x30) return null;
            if (!ReadTlv(der, cs, cs + cl, out tag, out int ts, out int tl, out _) || tag != 0x30) return null;
            int p = ts, end = ts + tl;
            if (!ReadTlv(der, p, end, out tag, out _, out _, out int next)) return null;
            if (tag == 0xA0)
            {
                p = next;
                if (!ReadTlv(der, p, end, out tag, out _, out _, out next)) return null;
            }

            if (tag != 0x02) return null; // serialNumber
            p = next;
            for (int i = 0; i < 4; i++) // signature, issuer, validity, subject
            {
                if (!ReadTlv(der, p, end, out tag, out _, out _, out next) || tag != 0x30) return null;
                p = next;
            }

            if (!ReadTlv(der, p, end, out tag, out _, out _, out next) || tag != 0x30) return null;
            byte[] spki = new byte[next - p];
            Buffer.BlockCopy(der, p, spki, 0, spki.Length);
            return spki;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>one DER element at <paramref name="at"/>: its tag, the start and length of its content, and where the next one starts</summary>
    static bool ReadTlv(byte[] b, int at, int limit, out byte tag, out int contentStart, out int contentLength, out int next)
    {
        tag = 0;
        contentStart = contentLength = next = 0;
        if (at < 0 || at + 2 > limit || limit > b.Length) return false;
        tag = b[at];
        if ((tag & 0x1F) == 0x1F) return false; // multi-byte tags: not in a certificate's top levels
        int len = b[at + 1], p = at + 2;
        if (len >= 0x80)
        {
            int n = len & 0x7F;
            if (n == 0 || n > 4 || p + n > limit) return false;
            len = 0;
            for (int i = 0; i < n; i++) len = (len << 8) | b[p + i];
            p += n;
            if (len < 0) return false;
        }

        if ((long)p + len > limit) return false;
        contentStart = p;
        contentLength = len;
        next = p + len;
        return true;
    }

    /// <summary>lowercase hex SHA-256 of the certificate's DER SubjectPublicKeyInfo, or null</summary>
    public static string SpkiSha256Hex(byte[] certificateDer)
    {
        byte[] spki = SpkiFromCertificate(certificateDer);
        if (spki == null) return null;
        using SHA256 sha = SHA256.Create();
        return Hex(sha.ComputeHash(spki));
    }

    /// <summary>the pin check, in constant time over the 64 hex characters</summary>
    public static bool PinMatches(string pin, string actual)
    {
        if (!ValidSha(pin) || actual == null || actual.Length != pin.Length) return false;
        int diff = 0;
        for (int i = 0; i < pin.Length; i++) diff |= pin[i] ^ actual[i];
        return diff == 0;
    }

    // ------------------------------------------------------------------ pairing (POST /v1/pair)

    public static string PairRequestJson(string code, string headset, string appVersion) =>
        new JObject { ["code"] = code, ["headset"] = headset, ["app_version"] = appVersion ?? "" }.ToString(Formatting.None);

    /// <summary>the headset name sent at pairing: the one sync.json already has (the PC pairing), else quest3</summary>
    public static string PairHeadsetName(string existing) => ValidHeadsetName(existing) ? existing : DefaultHeadset;

    /// <summary>
    /// the 200 reply of POST /v1/pair as a servers entry for <paramref name="url"/>; the phone's spki_sha256 must equal the pin the
    /// connection was made with, its phone_id the first 16 hex of it, the token an hmq_ one. Null (and why) otherwise.
    /// </summary>
    public static ClassSyncServer ParsePairResponse(string body, string url, string pin, string name, out string why)
    {
        why = null;
        try
        {
            JObject o = JObject.Parse(body);
            string spki = o.Value<string>("spki_sha256") ?? "";
            if (!PinMatches(pin, spki))
            {
                why = "the phone's key does not match the connection (pairing refused)";
                return null;
            }

            ClassSyncServer s = new() { Url = url?.TrimEnd('/') ?? "", Token = o.Value<string>("token") ?? "", Spki = spki, PhoneId = o.Value<string>("phone_id") ?? "", Name = name ?? "" };
            if (string.IsNullOrEmpty(s.Name)) s.Name = s.PhoneId;
            if (!ValidServer(s, out string bad))
            {
                why = "bad pairing reply: " + bad;
                return null;
            }

            return s;
        }
        catch (Exception e)
        {
            why = "bad pairing reply: " + e.Message;
            return null;
        }
    }

    /// <summary>what the pairing screen says for a failed POST /v1/pair (code 0 = no connection)</summary>
    public static string PairErrorText(long httpCode, string body)
    {
        string code = null;
        try
        {
            if (body != null && JObject.Parse(body)["error"] is JObject e) code = e.Value<string>("code");
        }
        catch (Exception)
        {
            // not JSON
        }

        return code switch
        {
            "bad_code" => "Wrong code: check the 6 digits on the phone and try again",
            "expired" => "The pairing window on the phone has closed: start Pair headset on the phone again",
            "too_many" => "Too many wrong codes: start Pair headset on the phone again",
            _ => httpCode switch
            {
                401 => "Wrong code: check the 6 digits on the phone and try again",
                410 => "The pairing window on the phone has closed: start Pair headset on the phone again",
                429 => "Too many wrong codes: start Pair headset on the phone again",
                404 => "This phone is not ready to pair: open ClassCap > Pair headset on the phone",
                0 => "Phone not reachable: both must be on the same Wi-Fi (guest or isolated networks keep devices apart)",
                _ => $"Pairing failed (HTTP {httpCode})"
            }
        };
    }

    /// <summary>phone_id of a GET /v1/health reply from ClassCap ({"ok":true,"server":"classcap","phone_id"}), or null</summary>
    public static string HealthPhoneId(string body)
    {
        try
        {
            JObject o = JObject.Parse(body);
            if (o.Value<bool?>("ok") != true || o.Value<string>("server") != "classcap") return null;
            string id = o.Value<string>("phone_id");
            return ValidPhoneId(id) ? id : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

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
