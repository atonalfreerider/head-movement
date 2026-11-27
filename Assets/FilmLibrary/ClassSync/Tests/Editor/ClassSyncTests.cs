using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace HmClassSync.Tests
{
    /// <summary>
    /// The headset side of class delivery (ClassSyncCore, HmData.Classes / CaptureDir, LibraryData's merge of the downloaded classes) on
    /// temp folders, with HM_DATA / HM_CLASSES pointing at them. No network: ClassSync's HTTP is not exercised here.
    /// These live in Assembly-CSharp-Editor (an Editor folder without an asmdef) because HmData, LibraryData and ClassSyncCore are in
    /// Assembly-CSharp, which an asmdef cannot reference.
    /// </summary>
    public class ClassSyncTests
    {
        string tmp, data, classes, oldData, oldClasses;

        [SetUp]
        public void SetUp()
        {
            tmp = Path.Combine(Path.GetTempPath(), "hm_classsync_" + Guid.NewGuid().ToString("N"));
            data = Path.Combine(tmp, "hm_data");
            classes = Path.Combine(tmp, "hm_classes");
            Directory.CreateDirectory(data);
            Directory.CreateDirectory(classes);
            oldData = Environment.GetEnvironmentVariable("HM_DATA");
            oldClasses = Environment.GetEnvironmentVariable("HM_CLASSES");
            Environment.SetEnvironmentVariable("HM_DATA", data);
            Environment.SetEnvironmentVariable("HM_CLASSES", classes);
        }

        [TearDown]
        public void TearDown()
        {
            Environment.SetEnvironmentVariable("HM_DATA", oldData);
            Environment.SetEnvironmentVariable("HM_CLASSES", oldClasses);
            try
            {
                Directory.Delete(tmp, true);
            }
            catch (Exception)
            {
                // the OS's temp cleanup gets it
            }
        }

        // ------------------------------------------------------------------ helpers

        static void Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text, new UTF8Encoding(false));
        }

        static string Sha(string text) => ClassSyncCore.Sha256Text(text);

        /// <summary>a manifest for files (path -> content), with a library entry whose paths are relative to the class folder</summary>
        static ClassManifest Manifest(string id, string version, Dictionary<string, string> files, string capture = "Mono_Test")
        {
            JObject o = new()
            {
                ["schema"] = 1, ["class_id"] = id, ["version"] = version, ["capture"] = capture, ["tier"] = "quest_10k",
                ["files"] = new JArray(files.Select(kv => new JObject { ["path"] = kv.Key, ["sha256"] = Sha(kv.Value), ["size"] = Encoding.UTF8.GetByteCount(kv.Value) })),
                ["library_entry"] = new JObject
                {
                    ["id"] = id, ["title"] = "Class " + id, ["subtitle"] = "sub", ["capture"] = capture, ["thumbnail"] = $"thumbs/{id}.jpg",
                    ["direction"] = $"films/{id}/direction.json", ["available"] = true
                }
            };
            return ClassManifest.Parse(o.ToString());
        }

        static Dictionary<string, string> Files(string id, string capture = "Mono_Test", string salt = "") => new()
        {
            [$"{capture}/capture.json"] = "{\"fps\":30}" + salt,
            [$"{capture}/audio.wav"] = "RIFF-audio-bytes" + salt,
            [$"films/{id}/direction.json"] = "{\"capture\":\"" + capture + "\"}",
            [$"films/{id}/audio/a_mix.wav"] = "mix" + salt,
            [$"thumbs/{id}.jpg"] = "jpg" + salt
        };

        void Stage(ClassManifest m, Dictionary<string, string> files)
        {
            string t = ClassSyncCore.TmpDir(classes, m.ClassId, m.Version);
            foreach (var kv in files) Write(ClassSyncCore.Local(t, kv.Key), kv.Value);
        }

        string InstallClass(string id, string version, string capture = "Mono_Test", string salt = "")
        {
            Dictionary<string, string> f = Files(id, capture, salt);
            ClassManifest m = Manifest(id, version, f, capture);
            Stage(m, f);
            Assert.IsTrue(ClassSyncCore.Install(classes, m, out string err, out _), err);
            return Path.Combine(classes, id);
        }

        // ------------------------------------------------------------------ manifest + diff

        [Test]
        public void Manifest_RejectsUnsafePaths()
        {
            foreach (string bad in new[] { "../x", "/abs", "a/../b", "a\\b", "C:/x", "a//b", "./a", "library_entry.json", "manifest.json" })
            {
                JObject o = new()
                {
                    ["class_id"] = "c1", ["version"] = "abcdef012345", ["library_entry"] = new JObject(),
                    ["files"] = new JArray(new JObject { ["path"] = bad, ["sha256"] = Sha("x"), ["size"] = 1 })
                };
                Assert.Throws<FormatException>(() => ClassManifest.Parse(o.ToString()), bad);
            }
        }

        [Test]
        public void Plan_HaveCopyResumeFetch()
        {
            // another class already on the headset holds one identical blob (audio.wav)
            InstallClass("other", "111111111111");
            Dictionary<string, string> f = Files("c1", salt: "-new");
            f["Mono_Test/audio.wav"] = "RIFF-audio-bytes"; // the same content as other's
            ClassManifest m = Manifest("c1", "222222222222", f);
            string t = ClassSyncCore.TmpDir(classes, "c1", "222222222222");
            Write(ClassSyncCore.Local(t, "Mono_Test/capture.json"), f["Mono_Test/capture.json"]);  // complete
            Write(ClassSyncCore.Local(t, "films/c1/audio/a_mix.wav"), "mi");                       // partial: resume
            Write(ClassSyncCore.Local(t, "thumbs/c1.jpg"), "jpg-new-and-too-long");               // longer than the manifest: deleted

            List<ClassFileTask> plan = ClassSyncCore.Plan(classes, m, ClassSyncCore.LocalBlobs(classes));
            ClassFileTask Of(string p) => plan.Single(x => x.File.Path == p);
            Assert.AreEqual(ClassFileAction.Have, Of("Mono_Test/capture.json").Action);
            Assert.AreEqual(ClassFileAction.Copy, Of("Mono_Test/audio.wav").Action);
            StringAssert.StartsWith(Path.Combine(classes, "other"), Of("Mono_Test/audio.wav").CopyFrom);
            Assert.AreEqual(ClassFileAction.Fetch, Of("films/c1/audio/a_mix.wav").Action);
            Assert.AreEqual(2, Of("films/c1/audio/a_mix.wav").Existing);
            Assert.AreEqual(ClassFileAction.Fetch, Of("thumbs/c1.jpg").Action);
            Assert.AreEqual(0, Of("thumbs/c1.jpg").Existing);
            Assert.IsFalse(File.Exists(ClassSyncCore.Local(t, "thumbs/c1.jpg")));
            // direction.json has the same bytes as other's (same capture name): reused by sha256 whatever its path
            Assert.AreEqual(ClassFileAction.Copy, Of("films/c1/direction.json").Action);
            long expected = "mix-new".Length - 2 + "jpg-new".Length;
            Assert.AreEqual(expected, ClassSyncCore.BytesToFetch(plan));
        }

        [Test]
        public void EnoughSpace_UsesTheMargin()
        {
            Assert.IsTrue(ClassSyncCore.EnoughSpace(10, null, out _));
            Assert.IsTrue(ClassSyncCore.EnoughSpace(10, ClassSyncCore.SpaceMarginBytes + 10, out _));
            Assert.IsFalse(ClassSyncCore.EnoughSpace(10, ClassSyncCore.SpaceMarginBytes + 9, out string why));
            StringAssert.Contains("not enough space", why);
        }

        // ------------------------------------------------------------------ install

        [Test]
        public void Install_ShaMismatch_Rejected()
        {
            Dictionary<string, string> f = Files("c1");
            ClassManifest m = Manifest("c1", "abcdef012345", f);
            Dictionary<string, string> staged = new(f) { ["Mono_Test/audio.wav"] = "RIFF-audio-bytez" }; // same size, other content
            Stage(m, staged);
            Assert.IsFalse(ClassSyncCore.Install(classes, m, out string err, out List<string> bad));
            CollectionAssert.AreEqual(new[] { "Mono_Test/audio.wav" }, bad);
            StringAssert.Contains("sha256", err);
            Assert.IsFalse(Directory.Exists(Path.Combine(classes, "c1")), "nothing installed");
            Assert.IsFalse(File.Exists(ClassSyncCore.Local(ClassSyncCore.TmpDir(classes, "c1", "abcdef012345"), "Mono_Test/audio.wav")), "the bad file is deleted");
            Assert.IsTrue(File.Exists(ClassSyncCore.Local(ClassSyncCore.TmpDir(classes, "c1", "abcdef012345"), "Mono_Test/capture.json")), "the good ones stay");
            Assert.IsEmpty(HmData.ClassDirsIn(classes));
        }

        [Test]
        public void Install_WritesEntryLast_RemovesTmp_ReplacesOldVersion()
        {
            string dir = InstallClass("c1", "aaaaaaaaaaaa");
            Assert.IsFalse(Directory.Exists(ClassSyncCore.TmpDir(classes, "c1", "aaaaaaaaaaaa")));
            string entry = Path.Combine(dir, HmData.LibraryEntryFile);
            Assert.IsTrue(File.Exists(entry));
            DateTime entryTime = File.GetLastWriteTimeUtc(entry);
            foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                Assert.LessOrEqual(File.GetLastWriteTimeUtc(f), entryTime, $"{f} written after library_entry.json");
            }

            JObject e = JObject.Parse(File.ReadAllText(entry));
            Assert.AreEqual("c1", e.Value<string>("id"));
            Assert.IsTrue(e.Value<bool>("available"));
            Assert.AreEqual("aaaaaaaaaaaa", ClassSyncCore.Installed(classes)["c1"]);

            // a new version swaps in; the old one (and its files) is gone
            InstallClass("c1", "bbbbbbbbbbbb", salt: "-v2");
            Assert.AreEqual("bbbbbbbbbbbb", ClassSyncCore.Installed(classes)["c1"]);
            Assert.AreEqual("{\"fps\":30}-v2", File.ReadAllText(Path.Combine(dir, "Mono_Test", "capture.json")));
            Assert.IsEmpty(Directory.GetDirectories(classes, ".*"));
            CollectionAssert.AreEqual(new[] { dir }, HmData.ClassDirsIn(classes));
        }

        [Test]
        public void Report_ListsInstalled()
        {
            InstallClass("c1", "aaaaaaaaaaaa");
            JObject r = JObject.Parse(ClassSyncCore.ReportJson(ClassSyncCore.Installed(classes), 1234, "1.0"));
            Assert.AreEqual("c1", r["installed"]![0]!.Value<string>("class_id"));
            Assert.AreEqual("aaaaaaaaaaaa", r["installed"]![0]!.Value<string>("version"));
            Assert.AreEqual(1234, r.Value<long>("free_bytes"));
            JObject unknown = JObject.Parse(ClassSyncCore.ReportJson(ClassSyncCore.Installed(classes), null, "1.0"));
            Assert.IsFalse(unknown.ContainsKey("free_bytes"), "unknown free space is left out, not sent as 0");
        }

        // ------------------------------------------------------------------ removal

        [Test]
        public void DeleteUnwanted_RemovesUnwantedMissingAndStaleTmp()
        {
            InstallClass("keepme", "aaaaaaaaaaaa", "Cap_A");
            InstallClass("unwanted", "aaaaaaaaaaaa", "Cap_B");
            InstallClass("gone", "aaaaaaaaaaaa", "Cap_C");
            InstallClass("playing", "aaaaaaaaaaaa", "Cap_D");
            Directory.CreateDirectory(Path.Combine(classes, ".tmp_keepme_bbbbbbbbbbbb")); // the wanted version downloading: stays
            Directory.CreateDirectory(Path.Combine(classes, ".tmp_unwanted_cccccccccccc")); // stale
            Directory.CreateDirectory(Path.Combine(classes, ".old_keepme_123"));
            Write(Path.Combine(classes, ClassSyncCore.SyncFile), "{}");
            ClassCatalog cat = ClassCatalog.Parse(new JObject
            {
                ["schema"] = 1, ["headset"] = "quest3", ["tier"] = "quest_10k", ["generated_at"] = 1.0,
                ["classes"] = new JArray(
                    new JObject { ["class_id"] = "keepme", ["version"] = "bbbbbbbbbbbb", ["title"] = "K", ["bytes"] = 10, ["wanted"] = true },
                    new JObject { ["class_id"] = "unwanted", ["version"] = "aaaaaaaaaaaa", ["title"] = "U", ["bytes"] = 10, ["wanted"] = false })
            }.ToString());

            List<string> removed = ClassSyncCore.DeleteUnwanted(classes, cat, new[] { "playing" });
            CollectionAssert.AreEquivalent(new[] { "unwanted", "gone" }, removed);
            Assert.IsTrue(Directory.Exists(Path.Combine(classes, "keepme")));
            Assert.IsTrue(Directory.Exists(Path.Combine(classes, "playing")));
            Assert.IsTrue(Directory.Exists(Path.Combine(classes, ".tmp_keepme_bbbbbbbbbbbb")));
            Assert.IsFalse(Directory.Exists(Path.Combine(classes, ".tmp_unwanted_cccccccccccc")));
            Assert.IsFalse(Directory.Exists(Path.Combine(classes, ".old_keepme_123")));
            Assert.IsTrue(File.Exists(Path.Combine(classes, ClassSyncCore.SyncFile)), "sync.json is never touched");
        }

        // ------------------------------------------------------------------ HmData

        [Test]
        public void CaptureDir_HmDataWins_ThenCompleteClasses()
        {
            Write(Path.Combine(data, "Both", "capture.json"), "{}");
            InstallClass("c1", "aaaaaaaaaaaa", "Both");
            InstallClass("c2", "aaaaaaaaaaaa", "OnlyClass");
            Write(Path.Combine(classes, "half", "Partial", "capture.json"), "{}");               // no library_entry.json: not complete
            Write(Path.Combine(classes, ".tmp_c3_aaaaaaaaaaaa", "Tmp", "capture.json"), "{}");  // a download in progress

            Assert.AreEqual(classes, HmData.Classes);
            Assert.AreEqual(Path.Combine(data, "Both"), HmData.CaptureDir("Both"));
            Assert.AreEqual(Path.Combine(classes, "c2", "OnlyClass"), HmData.CaptureDir("OnlyClass"));
            Assert.AreEqual(Path.Combine(data, "Partial"), HmData.CaptureDir("Partial"));
            Assert.AreEqual(Path.Combine(data, "Tmp"), HmData.CaptureDir("Tmp"));
            Assert.AreEqual(Path.Combine(data, "Nowhere"), HmData.CaptureDir("Nowhere"));
            CollectionAssert.AreEqual(new[] { Path.Combine(classes, "c1"), Path.Combine(classes, "c2") }, HmData.ClassDirs());
        }

        [Test]
        public void CaptureDir_ClassOwnCopyWinsForItsFilm()
        {
            Write(Path.Combine(data, "Both", "capture.json"), "{}");
            InstallClass("c1", "aaaaaaaaaaaa", "Both");
            string c1 = Path.Combine(classes, "c1");
            try
            {
                // a class entry resolves its capture against its own folder first
                Assert.AreEqual(Path.Combine(c1, "Both"), HmData.CaptureDir("Both", c1));
                Assert.AreEqual(Path.Combine(data, "Both"), HmData.CaptureDir("Both", Path.Combine(classes, "nope")));
                // the film of a downloaded class makes that class preferred (FilmDirector.Prepare)
                string cls = HmData.ClassDirOf(Path.Combine(c1, "films", "c1", "direction.json"));
                Assert.IsTrue(HmData.SamePath(c1, cls), cls);
                Assert.IsNull(HmData.ClassDirOf(Path.Combine(data, "library", "films", "x", "direction.json")));
                Assert.IsNull(HmData.ClassDirOf(Path.Combine(classes, ".tmp_c1_aaaaaaaaaaaa", "x.json")));
                HmData.PreferredClassDir = cls;
                Assert.IsTrue(HmData.SamePath(Path.Combine(c1, "Both"), HmData.CaptureDir("Both")));
                HmData.PreferredClassDir = null;
                Assert.AreEqual(Path.Combine(data, "Both"), HmData.CaptureDir("Both"));
            }
            finally
            {
                HmData.PreferredClassDir = null;
            }
        }

        // ------------------------------------------------------------------ LibraryData

        [Test]
        public void LibraryData_MergesClasses_ResolvesAgainstTheClassFolder()
        {
            Assert.IsFalse(LibraryData.Exists);
            InstallClass("c2", "aaaaaaaaaaaa", "OnlyClass");
            Assert.IsTrue(LibraryData.Exists, "a class alone makes a library");
            LibraryData only = LibraryData.Load();
            Assert.IsNull(only.Error);
            Assert.AreEqual(1, only.Films.Count);

            // library.json in hm_data with an id that clashes with a class: library.json wins
            Write(Path.Combine(data, "Mine", "capture.json"), "{}");
            Write(Path.Combine(data, "library", "library.json"), new JObject
            {
                ["version"] = 1,
                ["films"] = new JArray(new JObject { ["id"] = "c1", ["title"] = "From hm_data", ["capture"] = "Mine", ["direction"] = "films/x/direction.json" })
            }.ToString());
            InstallClass("c1", "aaaaaaaaaaaa", "Clash");
            DateTime before = LibraryData.StampOf();

            LibraryData d = LibraryData.Load();
            Assert.IsNull(d.Error);
            CollectionAssert.AreEqual(new[] { "c1", "c2" }, d.Films.Select(f => f.Id).ToArray());
            Assert.AreEqual("From hm_data", d.Films[0].Title);
            Assert.IsFalse(d.Films[0].Downloaded);

            LibraryEntry e = d.Films[1];
            string dir = Path.Combine(classes, "c2");
            Assert.IsTrue(e.Downloaded);
            Assert.AreEqual(Path.GetFullPath(dir), Path.GetFullPath(e.BaseDir));
            Assert.AreEqual(Path.GetFullPath(Path.Combine(dir, "films", "c2", "direction.json")), e.DirectionPath);
            Assert.AreEqual(Path.GetFullPath(Path.Combine(dir, "thumbs", "c2.jpg")), e.ThumbnailPath);
            Assert.IsTrue(e.Ready, e.WhyNot);
            CollectionAssert.Contains(LibraryData.PickerCaptureNames(), "OnlyClass");

            // removing a class changes the stamp (the library screen reloads)
            System.Threading.Thread.Sleep(20);
            Assert.IsTrue(ClassSyncCore.DeleteClass(classes, "c2"));
            Assert.AreNotEqual(before, LibraryData.StampOf());
            Assert.AreEqual(1, LibraryData.Load().Films.Count);
        }

        // ------------------------------------------------------------------ sync.json and the URL policy

        [Test]
        public void UrlPolicy_HttpsAnywhere_HttpOnlyLoopback()
        {
            Assert.IsTrue(ClassSyncCore.UrlAllowed("https://hm-pc.tail1234.ts.net:8443", out _));
            Assert.IsTrue(ClassSyncCore.UrlAllowed("http://127.0.0.1:8800", out _));
            Assert.IsTrue(ClassSyncCore.UrlAllowed("http://localhost:8800", out _));
            Assert.IsFalse(ClassSyncCore.UrlAllowed("http://192.168.1.20:8800", out string why));
            StringAssert.Contains("127.0.0.1", why);
            Assert.IsFalse(ClassSyncCore.UrlAllowed("http://hm-pc.tail1234.ts.net:8800", out _));
            Assert.IsFalse(ClassSyncCore.UrlAllowed("ftp://127.0.0.1/", out _));
            Assert.IsFalse(ClassSyncCore.UrlAllowed("not a url", out _));
        }

        [Test]
        public void SyncConfig_Parses_AndNeverShowsTheToken()
        {
            const string secret = "hmq_TESTONLY_not_a_real_token";
            ClassSyncConfig c = ClassSyncConfig.Parse(new JObject
            {
                ["schema"] = 1, ["headset"] = "quest3", ["urls"] = new JArray("https://hm-pc.x.ts.net:8443/", "http://127.0.0.1:8800"), ["token"] = secret
            }.ToString());
            Assert.AreEqual("quest3", c.Headset);
            CollectionAssert.AreEqual(new[] { "https://hm-pc.x.ts.net:8443", "http://127.0.0.1:8800" }, c.Urls);
            Assert.AreEqual(secret, c.Token);
            StringAssert.DoesNotContain(secret, c.ToString());
            Assert.Throws<FormatException>(() => ClassSyncConfig.Parse("{\"urls\":[\"https://a\"]}"));
        }

        [Test]
        public void Catalog_SkipsBadIds()
        {
            ClassCatalog c = ClassCatalog.Parse(new JObject
            {
                ["schema"] = 1, ["headset"] = "quest3", ["tier"] = "quest_10k", ["generated_at"] = 5.5,
                ["classes"] = new JArray(
                    new JObject { ["class_id"] = "ok_1", ["version"] = "abcdef012345", ["title"] = "", ["bytes"] = 3, ["wanted"] = true, ["manifest_sha256"] = Sha("m") },
                    new JObject { ["class_id"] = "../evil", ["version"] = "abcdef012345" },
                    new JObject { ["class_id"] = "ok_2", ["version"] = "NOTHEX" })
            }.ToString());
            Assert.AreEqual(1, c.Classes.Count);
            Assert.AreEqual("ok_1", c.Classes[0].Title);
            Assert.IsTrue(c.Classes[0].Wanted);
            Assert.AreEqual("quest_10k", c.Tier);
        }
    }
}
