using System;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace HmClassSync.Tests
{
    /// <summary>
    /// Pairing with the phone (dancecap docs/PHONE_CLOUD_JOBS.md §9.7-9.9): sync.json's "servers", the endpoint order, the key check,
    /// the SPKI pin of a fixed test certificate, the UDP discovery replies, the merge and the rediscovery rewrite, the pairing reply.
    /// No network. Fixtures/phone_cert_test.der.bytes: a self-signed EC P-256 test certificate (CN classcap-testfixture, made once with
    /// openssl; its key exists nowhere else); its SPKI SHA-256 below is openssl's (x509 -pubkey | pkey -pubin -outform DER | sha256sum).
    /// </summary>
    public class ClassSyncPhoneTests
    {
        const string FixtureSpki = "95cf86d07386288e555e8c746ace2b5e78ef3133c858320411736705073edae6";
        const string FixturePhoneId = "95cf86d07386288e";
        const string PhoneToken = "hmq_TESTONLY_phone_token", PcToken = "hmq_TESTONLY_pc_token";

        string tmp;

        [SetUp]
        public void SetUp()
        {
            tmp = Path.Combine(Path.GetTempPath(), "hm_classsync_phone_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                Directory.Delete(tmp, true);
            }
            catch (Exception)
            {
                // the OS's temp cleanup gets it
            }
        }

        static string Spki(char c) => new(c, 64);

        static JObject Server(string url = "https://192.168.1.23:8443", string spki = FixtureSpki, string phoneId = FixturePhoneId, string token = PhoneToken, string name = "Pixel 10") =>
            new() { ["url"] = url, ["token"] = token, ["spki_sha256"] = spki, ["phone_id"] = phoneId, ["name"] = name };

        static ClassSyncServer ServerObj(string url = "https://192.168.1.23:8443", string spki = FixtureSpki, string name = "Pixel 10") =>
            new() { Url = url, Token = PhoneToken, Spki = spki, PhoneId = spki.Substring(0, 16), Name = name };

        /// <summary>what `pair-headset --adb` writes (plus a key this viewer does not know)</summary>
        static string PcFile() => new JObject
        {
            ["schema"] = 1, ["headset"] = "quest3", ["urls"] = new JArray("https://hm-pc.x.ts.net:8443", "http://127.0.0.1:8800"), ["token"] = PcToken,
            ["paired_at"] = "2026-11-20T10:00:00Z"
        }.ToString();

        static byte[] FixtureCert() => File.ReadAllBytes(Path.Combine(Application.dataPath, "FilmLibrary/ClassSync/Tests/Editor/Fixtures/phone_cert_test.der.bytes"));

        // ------------------------------------------------------------------ sync.json with servers

        [Test]
        public void Config_ServersOnly_IsValid_AndNeverShowsTheToken()
        {
            ClassSyncConfig c = ClassSyncConfig.Parse(new JObject { ["schema"] = 1, ["servers"] = new JArray(Server(url: "https://192.168.1.23:8443/")) }.ToString());
            Assert.AreEqual(1, c.Servers.Count);
            Assert.AreEqual("https://192.168.1.23:8443", c.Servers[0].Url);
            Assert.AreEqual("Pixel 10", c.Servers[0].Name);
            Assert.AreEqual(0, c.Urls.Count);
            StringAssert.DoesNotContain(PhoneToken, c.ToString());
        }

        [Test]
        public void Config_PcOnly_StillValid_AndNeitherPartIsInvalid()
        {
            ClassSyncConfig c = ClassSyncConfig.Parse(PcFile());
            Assert.AreEqual(0, c.Servers.Count);
            Assert.AreEqual(2, c.Urls.Count);
            Assert.Throws<FormatException>(() => ClassSyncConfig.Parse("{\"schema\":1}"));
            Assert.Throws<FormatException>(() => ClassSyncConfig.Parse("{\"schema\":1,\"servers\":[]}"));
            Assert.Throws<FormatException>(() => ClassSyncConfig.Parse("{\"schema\":2,\"servers\":[" + Server() + "]}"));
        }

        [Test]
        public void Config_BadServers_AreRefused()
        {
            string F(JToken servers) => new JObject { ["schema"] = 1, ["servers"] = servers }.ToString();
            Assert.Throws<FormatException>(() => ClassSyncConfig.Parse(F(new JArray(Server(url: "http://192.168.1.23:8443")))), "http");
            Assert.Throws<FormatException>(() => ClassSyncConfig.Parse(F(new JArray(Server(url: "not a url")))));
            Assert.Throws<FormatException>(() => ClassSyncConfig.Parse(F(new JArray(Server(spki: FixtureSpki.ToUpperInvariant(), phoneId: FixturePhoneId.ToUpperInvariant())))), "uppercase");
            Assert.Throws<FormatException>(() => ClassSyncConfig.Parse(F(new JArray(Server(spki: FixtureSpki.Substring(0, 62), phoneId: FixturePhoneId)))), "short");
            Assert.Throws<FormatException>(() => ClassSyncConfig.Parse(F(new JArray(Server(phoneId: "0000000000000000")))), "phone_id not from the key");
            Assert.Throws<FormatException>(() => ClassSyncConfig.Parse(F(new JArray(Server(token: "")))), "no token");
            Assert.Throws<FormatException>(() => ClassSyncConfig.Parse(F(new JArray(Server(token: "abc")))), "not hmq_");
            Assert.Throws<FormatException>(() => ClassSyncConfig.Parse(F(new JArray(Server(), Server(url: "https://10.0.0.2:8443")))), "same phone twice");
            Assert.Throws<FormatException>(() => ClassSyncConfig.Parse(F(new JObject())), "not a list");
            Assert.Throws<FormatException>(() => ClassSyncConfig.Parse(F(new JArray("https://x"))), "not an object");
        }

        [Test]
        public void Endpoints_PhonesFirst_ThenPcUrls_EachWithItsTokenAndPin()
        {
            JObject o = JObject.Parse(PcFile());
            o["servers"] = new JArray(Server(), Server(url: "https://10.42.0.1:8443", spki: Spki('a'), phoneId: new string('a', 16), name: "Old phone"));
            ClassSyncConfig c = ClassSyncConfig.Parse(o.ToString());
            var eps = c.Endpoints();
            CollectionAssert.AreEqual(new[] { "https://192.168.1.23:8443", "https://10.42.0.1:8443", "https://hm-pc.x.ts.net:8443", "http://127.0.0.1:8800" }, eps.Select(e => e.Url));
            Assert.IsTrue(eps[0].Pinned);
            Assert.AreEqual(FixtureSpki, eps[0].Spki);
            Assert.AreEqual(PhoneToken, eps[0].Token);
            Assert.AreEqual(Spki('a'), eps[1].Spki);
            Assert.IsFalse(eps[2].Pinned);
            Assert.IsFalse(eps[3].Pinned);
            Assert.AreEqual(PcToken, eps[2].Token);
            Assert.AreEqual(PcToken, eps[3].Token);
            foreach (ClassSyncEndpoint e in eps) StringAssert.DoesNotContain("hmq_", e.ToString());
        }

        [Test]
        public void Endpoints_UrlsWithoutToken_AreSkippedWhenPhonesExist()
        {
            ClassSyncConfig c = ClassSyncConfig.Parse(new JObject { ["urls"] = new JArray("https://a.example"), ["servers"] = new JArray(Server()) }.ToString());
            Assert.AreEqual(1, c.Endpoints().Count);
            Assert.IsTrue(c.Endpoints()[0].Pinned);
        }

        [Test]
        public void UrlPolicy_ForUrls_IsUnchanged_LanHttpStillRefused()
        {
            Assert.IsFalse(ClassSyncCore.UrlAllowed("http://192.168.1.23:8443", out _));
            Assert.IsTrue(ClassSyncCore.UrlAllowed("http://127.0.0.1:8800", out _));
        }

        // ------------------------------------------------------------------ key check, SPKI, pin

        [Test]
        public void KeyCheck_IsTheFirst32BitsMod1e6_ZeroPadded()
        {
            Assert.AreEqual("405648", ClassSyncCore.KeyCheck(FixtureSpki)); // 0x95cf86d0 = 2513536720
            Assert.AreEqual("000000", ClassSyncCore.KeyCheck(Spki('0')));
            Assert.AreEqual("967295", ClassSyncCore.KeyCheck(Spki('f'))); // 4294967295
            Assert.AreEqual("000001", ClassSyncCore.KeyCheck("00000001" + new string('0', 56)));
            Assert.Throws<ArgumentException>(() => ClassSyncCore.KeyCheck("xyz"));
        }

        [Test]
        public void Spki_OfTheFixtureCertificate_MatchesOpenssl()
        {
            byte[] der = FixtureCert();
            Assert.AreEqual(FixtureSpki, ClassSyncCore.SpkiSha256Hex(der));
            byte[] spki = ClassSyncCore.SpkiFromCertificate(der);
            Assert.AreEqual(0x30, spki[0]);
            Assert.AreEqual(91, spki.Length, "an EC P-256 SubjectPublicKeyInfo is 91 bytes");
        }

        [Test]
        public void Spki_OfGarbage_IsNull()
        {
            Assert.IsNull(ClassSyncCore.SpkiSha256Hex(null));
            Assert.IsNull(ClassSyncCore.SpkiSha256Hex(new byte[0]));
            Assert.IsNull(ClassSyncCore.SpkiSha256Hex(Encoding.ASCII.GetBytes("-----BEGIN CERTIFICATE-----")));
            byte[] der = FixtureCert();
            Assert.IsNull(ClassSyncCore.SpkiSha256Hex(der.Take(120).ToArray()), "truncated");
            byte[] wrongTag = (byte[])der.Clone();
            wrongTag[0] = 0x31;
            Assert.IsNull(ClassSyncCore.SpkiSha256Hex(wrongTag));
        }

        [Test]
        public void PinCompare_ExactOnly()
        {
            Assert.IsTrue(ClassSyncCore.PinMatches(FixtureSpki, FixtureSpki));
            char[] one = FixtureSpki.ToCharArray();
            one[63] = one[63] == '0' ? '1' : '0';
            Assert.IsFalse(ClassSyncCore.PinMatches(FixtureSpki, new string(one)));
            Assert.IsFalse(ClassSyncCore.PinMatches(FixtureSpki, FixtureSpki.ToUpperInvariant()));
            Assert.IsFalse(ClassSyncCore.PinMatches(FixtureSpki, null));
            Assert.IsFalse(ClassSyncCore.PinMatches(FixtureSpki, FixtureSpki.Substring(1)));
            Assert.IsFalse(ClassSyncCore.PinMatches(null, FixtureSpki));
            Assert.IsFalse(ClassSyncCore.PinMatches("", ""));
        }

        // ------------------------------------------------------------------ discovery

        [Test]
        public void Probes_AreTheContractJson()
        {
            JObject p = JObject.Parse(ClassSyncCore.PairProbe());
            Assert.AreEqual("pair?", (string)p["hm"]);
            Assert.AreEqual(1, (int)p["v"]);
            JObject w = JObject.Parse(ClassSyncCore.WhereProbe(FixturePhoneId));
            Assert.AreEqual("where?", (string)w["hm"]);
            Assert.AreEqual(1, (int)w["v"]);
            Assert.AreEqual(FixturePhoneId, (string)w["phone_id"]);
        }

        static string Here(Action<JObject> change = null)
        {
            JObject o = new()
            {
                ["hm"] = "here", ["v"] = 1, ["phone_id"] = FixturePhoneId, ["name"] = "Pixel 10", ["port"] = 8443, ["spki_sha256"] = FixtureSpki,
                ["addrs"] = new JArray("192.168.1.23", "10.42.0.1", "127.0.0.1", "224.0.0.1", "nonsense", "192.168.1.23", "fe80::1", "fd00::23")
            };
            change?.Invoke(o);
            return o.ToString();
        }

        [Test]
        public void Reply_Parses_AndListsTheSenderFirst()
        {
            DiscoveryReply r = DiscoveryReply.Parse(Here(), out string why);
            Assert.IsNotNull(r, why);
            Assert.AreEqual(FixturePhoneId, r.PhoneId);
            Assert.AreEqual("Pixel 10", r.Name);
            Assert.AreEqual(8443, r.Port);
            CollectionAssert.AreEqual(new[] { "192.168.1.23", "10.42.0.1", "fd00::23" }, r.Addrs, "loopback, multicast, link-local, garbage and repeats dropped");
            CollectionAssert.AreEqual(new[] { "https://192.168.1.50:8443", "https://192.168.1.23:8443", "https://10.42.0.1:8443", "https://[fd00::23]:8443" },
                r.CandidateUrls("192.168.1.50"));
            CollectionAssert.AreEqual(new[] { "https://192.168.1.23:8443", "https://10.42.0.1:8443", "https://[fd00::23]:8443" }, r.CandidateUrls("192.168.1.23"));
        }

        [Test]
        public void Reply_Invalid_IsRefused()
        {
            Assert.IsNull(DiscoveryReply.Parse("not json", out _));
            Assert.IsNull(DiscoveryReply.Parse(Here(o => o["hm"] = "pair?"), out _), "a probe, not a reply");
            Assert.IsNull(DiscoveryReply.Parse(Here(o => o["v"] = 2), out _));
            Assert.IsNull(DiscoveryReply.Parse(Here(o => o["phone_id"] = "0000000000000000"), out string why));
            StringAssert.Contains("phone_id", why);
            Assert.IsNull(DiscoveryReply.Parse(Here(o => o["spki_sha256"] = "abc"), out _));
            Assert.IsNull(DiscoveryReply.Parse(Here(o => o["port"] = 0), out _));
            Assert.IsNull(DiscoveryReply.Parse(Here(o => o["port"] = 70000), out _));
            DiscoveryReply noName = DiscoveryReply.Parse(Here(o => o.Remove("name")), out _);
            Assert.AreEqual(FixturePhoneId, noName.Name);
        }

        [Test]
        public void ManualAddress_IsADottedQuad_WithAnOptionalPort()
        {
            Assert.AreEqual("https://192.168.1.23:8443", ClassSyncCore.ManualUrl("192.168.1.23"));
            Assert.AreEqual("https://192.168.1.23:9443", ClassSyncCore.ManualUrl(" 192.168.1.23:9443 "));
            Assert.IsNull(ClassSyncCore.ManualUrl("10.1"));
            Assert.IsNull(ClassSyncCore.ManualUrl("127.0.0.1"));
            Assert.IsNull(ClassSyncCore.ManualUrl("192.168.1.23:0"));
            Assert.IsNull(ClassSyncCore.ManualUrl("192.168.1.256"));
            Assert.IsNull(ClassSyncCore.ManualUrl(""));
        }

        // ------------------------------------------------------------------ merge, rediscovery, files

        [Test]
        public void Merge_AddsOrReplacesByPhoneId()
        {
            ClassSyncConfig c = ClassSyncConfig.Parse(PcFile());
            c.MergeServer(ServerObj());
            c.MergeServer(ServerObj(spki: Spki('b'), name: "Second"));
            Assert.AreEqual(2, c.Servers.Count);
            c.MergeServer(ServerObj(url: "https://10.0.0.9:8443", name: "Pixel 10 again"));
            Assert.AreEqual(2, c.Servers.Count, "the same phone_id replaces");
            Assert.AreEqual("https://10.0.0.9:8443", c.Servers[0].Url);
            Assert.AreEqual("Pixel 10 again", c.Servers[0].Name);
            Assert.Throws<ArgumentException>(() => c.MergeServer(ServerObj(url: "http://10.0.0.9:8443")));
        }

        [Test]
        public void Rediscovery_RewritesOnlyThatPhonesUrl()
        {
            ClassSyncConfig c = ClassSyncConfig.Parse(PcFile());
            c.MergeServer(ServerObj());
            c.MergeServer(ServerObj(url: "https://10.0.0.2:8443", spki: Spki('b'), name: "Other"));
            Assert.IsTrue(c.RewriteServerUrl(FixturePhoneId, "https://192.168.1.77:8443/"));
            Assert.AreEqual("https://192.168.1.77:8443", c.Servers[0].Url);
            Assert.AreEqual("https://10.0.0.2:8443", c.Servers[1].Url);
            Assert.IsFalse(c.RewriteServerUrl(FixturePhoneId, "https://192.168.1.77:8443"), "unchanged");
            Assert.IsFalse(c.RewriteServerUrl("0123456789abcdef", "https://1.2.3.4:8443"), "unknown phone");
            Assert.Throws<ArgumentException>(() => c.RewriteServerUrl(FixturePhoneId, "http://192.168.1.77:8443"));
            CollectionAssert.AreEqual(new[] { "https://hm-pc.x.ts.net:8443", "http://127.0.0.1:8800" }, c.Urls);
        }

        [Test]
        public void PcFile_PlusPhonePairing_KeepsBoth_ThroughTheFile()
        {
            File.WriteAllText(Path.Combine(tmp, ClassSyncCore.SyncFile), PcFile());
            ClassSyncCore.AddServer(tmp, ServerObj(), "quest3");
            Assert.IsFalse(File.Exists(Path.Combine(tmp, ClassSyncCore.SyncFile + ".tmp")), "no tmp file left");

            JObject raw = ClassSyncCore.ParseRaw(File.ReadAllText(Path.Combine(tmp, ClassSyncCore.SyncFile)));
            Assert.AreEqual(1, (int)raw["schema"]);
            Assert.AreEqual("quest3", (string)raw["headset"]);
            Assert.AreEqual(PcToken, (string)raw["token"]);
            Assert.AreEqual("2026-11-20T10:00:00Z", (string)raw["paired_at"], "unknown keys survive");
            CollectionAssert.AreEqual(new[] { "https://hm-pc.x.ts.net:8443", "http://127.0.0.1:8800" }, raw["urls"]!.Select(u => (string)u));
            JObject s = (JObject)raw["servers"]![0];
            Assert.AreEqual("https://192.168.1.23:8443", (string)s["url"]);
            Assert.AreEqual(PhoneToken, (string)s["token"]);
            Assert.AreEqual(FixtureSpki, (string)s["spki_sha256"]);
            Assert.AreEqual(FixturePhoneId, (string)s["phone_id"]);
            Assert.AreEqual("Pixel 10", (string)s["name"]);

            ClassSyncConfig c = ClassSyncCore.ReadConfig(tmp);
            Assert.AreEqual(3, c.Endpoints().Count, "the phone, then the two PC urls");
            Assert.AreEqual("https://192.168.1.23:8443", c.Endpoints()[0].Url);

            // pairing again with the same phone replaces it; the PC part is untouched
            ClassSyncCore.AddServer(tmp, ServerObj(url: "https://10.42.0.1:8443"), "ignored");
            c = ClassSyncCore.ReadConfig(tmp);
            Assert.AreEqual(1, c.Servers.Count);
            Assert.AreEqual("https://10.42.0.1:8443", c.Servers[0].Url);
            Assert.AreEqual("quest3", c.Headset);
            Assert.AreEqual(PcToken, c.Token);

            // Forget phone: back to the PC file
            Assert.IsTrue(ClassSyncCore.ForgetServer(tmp, FixturePhoneId));
            raw = ClassSyncCore.ParseRaw(File.ReadAllText(Path.Combine(tmp, ClassSyncCore.SyncFile)));
            Assert.IsNull(raw["servers"]);
            Assert.AreEqual(PcToken, (string)raw["token"]);
            Assert.AreEqual(2, ClassSyncCore.ReadConfig(tmp).Endpoints().Count);
            Assert.IsFalse(ClassSyncCore.ForgetServer(tmp, FixturePhoneId));
        }

        [Test]
        public void PhoneOnly_Pairing_ThenForget_LeavesNoFile()
        {
            ClassSyncCore.AddServer(tmp, ServerObj(), ClassSyncCore.PairHeadsetName(null));
            ClassSyncConfig c = ClassSyncCore.ReadConfig(tmp);
            Assert.AreEqual("quest3", c.Headset);
            Assert.AreEqual(0, c.Urls.Count);
            JObject raw = ClassSyncCore.ParseRaw(File.ReadAllText(Path.Combine(tmp, ClassSyncCore.SyncFile)));
            Assert.IsNull(raw["urls"], "no empty PC keys are invented");
            Assert.IsNull(raw["token"]);
            Assert.IsTrue(ClassSyncCore.ForgetServer(tmp, FixturePhoneId));
            Assert.IsFalse(ClassSyncCore.SyncFileExists(tmp));
        }

        [Test]
        public void SaveConfig_ReplacesTheFile()
        {
            ClassSyncCore.AddServer(tmp, ServerObj(), "quest3");
            ClassSyncConfig c = ClassSyncCore.ReadConfig(tmp);
            c.RewriteServerUrl(FixturePhoneId, "https://10.1.1.1:8443");
            ClassSyncCore.SaveConfig(tmp, c);
            Assert.AreEqual("https://10.1.1.1:8443", ClassSyncCore.ReadConfig(tmp).Servers[0].Url);
            Assert.AreEqual(1, Directory.GetFiles(tmp).Length, "only sync.json");
        }

        // ------------------------------------------------------------------ the pairing exchange

        [Test]
        public void PairRequest_AndHeadsetName()
        {
            JObject o = JObject.Parse(ClassSyncCore.PairRequestJson("012345", "quest3", "1.2.3"));
            Assert.AreEqual("012345", (string)o["code"]);
            Assert.AreEqual("quest3", (string)o["headset"]);
            Assert.AreEqual("1.2.3", (string)o["app_version"]);
            Assert.AreEqual("quest3", ClassSyncCore.PairHeadsetName(""));
            Assert.AreEqual("quest3", ClassSyncCore.PairHeadsetName("Bad Name"));
            Assert.AreEqual("studio_q3", ClassSyncCore.PairHeadsetName("studio_q3"));
            Assert.IsTrue(ClassSyncCore.ValidHeadsetName("q"));
            Assert.IsFalse(ClassSyncCore.ValidHeadsetName("-q"));
            Assert.IsFalse(ClassSyncCore.ValidHeadsetName(new string('a', 33)));
            Assert.IsTrue(ClassSyncCore.ValidPairCode("000123"));
            Assert.IsFalse(ClassSyncCore.ValidPairCode("12345"));
            Assert.IsFalse(ClassSyncCore.ValidPairCode("12345a"));
        }

        static string PairReply(string spki = FixtureSpki, string phoneId = FixturePhoneId, string token = PhoneToken) => new JObject
        {
            ["token"] = token, ["headset"] = "quest3", ["tier"] = "quest_10k", ["phone_id"] = phoneId, ["spki_sha256"] = spki
        }.ToString();

        [Test]
        public void PairReply_MustCarryThePinnedKey()
        {
            ClassSyncServer s = ClassSyncCore.ParsePairResponse(PairReply(), "https://192.168.1.23:8443/", FixtureSpki, "Pixel 10", out string why);
            Assert.IsNotNull(s, why);
            Assert.AreEqual("https://192.168.1.23:8443", s.Url);
            Assert.AreEqual(PhoneToken, s.Token);
            Assert.AreEqual(FixturePhoneId, s.PhoneId);
            Assert.AreEqual("Pixel 10", s.Name);

            Assert.IsNull(ClassSyncCore.ParsePairResponse(PairReply(spki: Spki('c'), phoneId: new string('c', 16)), "https://192.168.1.23:8443", FixtureSpki, "x", out why));
            StringAssert.Contains("key", why);
            Assert.IsNull(ClassSyncCore.ParsePairResponse(PairReply(phoneId: "0000000000000000"), "https://192.168.1.23:8443", FixtureSpki, "x", out _));
            Assert.IsNull(ClassSyncCore.ParsePairResponse(PairReply(token: "nope"), "https://192.168.1.23:8443", FixtureSpki, "x", out _));
            Assert.IsNull(ClassSyncCore.ParsePairResponse("<html>", "https://192.168.1.23:8443", FixtureSpki, "x", out _));
            Assert.AreEqual(FixturePhoneId, ClassSyncCore.ParsePairResponse(PairReply(), "https://192.168.1.23:8443", FixtureSpki, "", out _).Name);
        }

        [Test]
        public void PairErrors_AreSaidPlainly()
        {
            StringAssert.Contains("Wrong code", ClassSyncCore.PairErrorText(401, "{\"error\":{\"code\":\"bad_code\",\"message\":\"x\"}}"));
            StringAssert.Contains("closed", ClassSyncCore.PairErrorText(410, "{\"error\":{\"code\":\"expired\"}}"));
            StringAssert.Contains("Too many", ClassSyncCore.PairErrorText(429, "{\"error\":{\"code\":\"too_many\"}}"));
            StringAssert.Contains("not ready", ClassSyncCore.PairErrorText(404, null));
            StringAssert.Contains("isolated", ClassSyncCore.PairErrorText(0, null));
            StringAssert.Contains("500", ClassSyncCore.PairErrorText(500, "oops"));
        }

        [Test]
        public void Health_OfClassCap_GivesItsPhoneId()
        {
            Assert.AreEqual(FixturePhoneId, ClassSyncCore.HealthPhoneId("{\"ok\":true,\"version\":1,\"server\":\"classcap\",\"phone_id\":\"" + FixturePhoneId + "\",\"server_time\":1}"));
            Assert.IsNull(ClassSyncCore.HealthPhoneId("{\"ok\":true,\"server\":\"dancecap\"}"), "the PC's health");
            Assert.IsNull(ClassSyncCore.HealthPhoneId("{\"ok\":false,\"server\":\"classcap\",\"phone_id\":\"" + FixturePhoneId + "\"}"));
            Assert.IsNull(ClassSyncCore.HealthPhoneId("nope"));
        }
    }
}
