using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;

namespace HmVr
{
    /// <summary>
    /// The lesson menu in VR: one big card per film of the library (the same library.json as the flat screen: poster, title, subtitle,
    /// length, chapter count, a Play button; a film whose files are missing says Processing and cannot be started), on an arc at arm's
    /// length in front of the user, a footer for the mode switches, and a loading panel while a lesson loads. Targets are 5-6 cm high with
    /// 3 cm between them; the cards are poked or pointed at and pinched. Seated or standing: the arc follows the user's gaze when they turn
    /// away from it. Opened over a lesson (the wrist button) it adds Resume and Back to library. The footer's Classes button swaps the
    /// cards for the Classes panel: the classes on the shelf (ClassSync: the paired phone, or the PC) with Download / Remove and a Sync
    /// button, the paired phone with Forget phone, and Pair with phone (find the phone, type its code, compare the key check digits).
    /// </summary>
    [DefaultExecutionOrder(160)]
    [AddComponentMenu("")]
    public sealed class VrMenu : MonoBehaviour
    {
        public static VrMenu Instance { get; private set; }

        public const float Radius = 0.78f, CardW = 320f, CardH = 520f, CardStepMm = 355f, FooterW = 1100f, FooterH = 200f;

        public bool IsOpen { get; private set; }
        public bool OverLesson { get; private set; }
        public Action OnExitVr = () => { };
        public Func<bool> LeftHanded = () => false;
        public Action ToggleHanded = () => { };

        sealed class Card
        {
            public LibraryEntry Entry;
            public VrPanel Panel;
            public VrWidget Play;
        }

        readonly List<Card> cards = new();
        VrPanel header, footer, loading;
        VrWidget footerNote, loadTitle, loadStatus, loadBar, handedBtn, resumeBtn, libraryBtn, exitBtn, viewBtn, hairBtn, classesBtn;

        // Category & J&J level filter tabs + pagination (max 5 cards per comfortable front arc)
        const int MaxCardsPerPage = 5;
        const float HeaderW = 1040f, HeaderH = 185f, HeaderHWithLevels = 248f;
        static readonly (string id, string label)[] CategoryTabs =
        {
            ("all", "All"),
            ("course", "Courses"),
            ("jack_and_jill", "Jack & Jill"),
            ("performance", "Performances")
        };
        static readonly (string id, string label)[] LevelTabs =
        {
            ("all", "All Levels"),
            ("Novice", "Novice"),
            ("Intermediate", "Intermediate"),
            ("Advanced", "Advanced"),
            ("All-Star", "All-Star")
        };
        string selectedCategory = "all";
        string selectedLevel = "all";
        int cardPage;
        int totalCardPages = 1;
        readonly List<(string id, VrWidget btn)> categoryBtns = new();
        readonly List<(string id, VrWidget btn)> levelBtns = new();
        VrWidget prevPageBtn, nextPageBtn, pageStatusLabel;

        // the Classes panel (ClassSync): one row per class of the PC shelf
        public const float ClassesW = 900f, ClassesH = 600f;
        const int ClassRows = 5;
        VrPanel classesPanel;
        VrWidget classesStatus;
        readonly List<(ClassSync.ClassState state, VrWidget stateLabel, VrWidget action)> classRows = new();
        int classesRevision = -1, classesPage;
        bool classesPaired;
        // the pairing screens: what was typed on the keypads, the phone whose Forget was tapped once (a second tap forgets it)
        string pairTyped = "", pairCode = "", forgetArmed;
        ClassSync.PairStep lastPairStep = ClassSync.PairStep.Idle;
        public bool ClassesOpen { get; private set; }
        string signature;
        float menuYawDeg;
        bool placed, loadPlaced, wasFacing;
        float menuY;
        Vector3 menuHead, menuShift;
        public int Recalls { get; private set; }
        public Vector3 AnchorPosition => cards.Count > 0 ? cards[cards.Count / 2].Panel.transform.position : Vector3.zero;
        float nextRefresh;
        bool pausedByOverlay;
        readonly Dictionary<string, (DateTime stamp, Texture2D tex)> thumbs = new();
        public string Message = "";
        /// <summary>a standing remark under the buttons (the session sets it: hand tracking is not available)</summary>
        public string Notice = "";

        public IReadOnlyList<VrPanel> CardPanels => cards.Select(c => c.Panel).ToList();

        void Awake()
        {
            Instance = this;
            header = VrPanel.Create("VR menu header", new Vector2(HeaderW, HeaderH), transform);
            header.Background.color = new Color(0.04f, 0.047f, 0.07f, 0.92f);
            BuildHeader();

            footer = VrPanel.Create("VR menu footer", new Vector2(FooterW, FooterH), transform);
            footer.Background.color = new Color(0.04f, 0.047f, 0.07f, 0.9f);
            BuildFooter();

            loading = VrPanel.Create("VR loading", new Vector2(640f, 230f), transform);
            loading.Interactive = false;
            loadTitle = loading.AddLabel("title", "", new Rect(-290f, 50f, 580f, 90f), 36f, VrStyle.Text, TextAnchor.MiddleCenter, true, true);
            loadStatus = loading.AddLabel("status", "", new Rect(-290f, -30f, 580f, 50f), 24f, VrStyle.Muted, TextAnchor.MiddleCenter, false, true);
            loadBar = loading.AddBox("bar back", new Rect(-250f, -78f, 500f, 10f), new Color(1f, 1f, 1f, 0.15f));
            loading.AddBox("bar fill", new Rect(-250f, -78f, 140f, 10f), VrStyle.Accent);
            classesPanel = VrPanel.Create("VR classes", new Vector2(ClassesW, ClassesH), transform);
            classesPanel.Background.color = new Color(0.082f, 0.094f, 0.129f, 0.97f);
            classesPanel.Alpha = 0f;
            SetAll(false);
        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            foreach (var kv in thumbs)
            {
                if (kv.Value.tex != null) Destroy(kv.Value.tex);
            }
        }

        void BuildFooter()
        {
            VrPanel.ClearWidgets(footer);
            float w = FooterW;
            // two rows of four buttons, kept narrow so the pointing ray to a corner button does not pass behind the outer cards
            const float bw = 250f, gap = 16f, rowA = 42f, rowB = -30f;
            float x0 = -1.5f * (bw + gap);
            resumeBtn = footer.AddButton("resume", "Resume lesson", VrPanel.R(x0, rowA, bw, 58f), () => Close(), 24f);
            libraryBtn = footer.AddButton("back to library", "Back to library", VrPanel.R(x0 + bw + gap, rowA, bw, 58f), () => VrFilm.BackToLibrary(), 24f);
            // passthrough is always on (owner 2026-11-16): the view button only reports it
            viewBtn = footer.AddButton("view mode", "", VrPanel.R(x0 + 2f * (bw + gap), rowA, bw, 58f), () => { }, 22f);
            viewBtn.LabelFunc = ViewLabel;
            viewBtn.Enabled = () => false;
            classesBtn = footer.AddButton("classes", "Classes", VrPanel.R(x0 + 3f * (bw + gap), rowA, bw, 58f), ToggleClasses, 24f);
            classesBtn.LabelFunc = () => ClassesOpen ? "Back to films" : "Classes";
            hairBtn = footer.AddButton("hair level", "", VrPanel.R(x0, rowB, bw, 58f), () => VrQuality.SetHair(VrQuality.NextHairLevel(VrQuality.Hair)), 22f);
            hairBtn.LabelFunc = () => VrQuality.Current == VrQuality.Tier.Quest ? "Hair: " + VrQuality.Hair : "Hair: PC";
            hairBtn.Enabled = () => VrQuality.Current == VrQuality.Tier.Quest;
            handedBtn = footer.AddButton("handedness", "", VrPanel.R(x0 + bw + gap, rowB, bw, 58f), () => ToggleHanded(), 20f);
            handedBtn.LabelFunc = () => LeftHanded() ? "Pointing: left" : "Pointing: right";
            exitBtn = footer.AddButton("exit vr", Application.platform == RuntimePlatform.Android ? "Quit" : "Exit VR", VrPanel.R(x0 + 2f * (bw + gap), rowB, bw, 58f), () => OnExitVr(), 24f);
            VrWidget syncBtn = footer.AddButton("sync", "Sync", VrPanel.R(x0 + 3f * (bw + gap), rowB, bw, 58f), SyncClasses, 24f);
            syncBtn.LabelFunc = () => ClassSync.Instance != null && ClassSync.Instance.Busy ? "Syncing..." : "Sync classes";
            syncBtn.Enabled = () => ClassSync.Instance != null && ClassSync.Instance.Paired;
            footerNote = footer.AddLabel("note", "", VrPanel.R(0f, -80f, w - 40f, 30f), 20f, VrStyle.Amber, TextAnchor.MiddleCenter);
        }

        void BuildHeader()
        {
            VrPanel.ClearWidgets(header);
            categoryBtns.Clear();
            levelBtns.Clear();

            bool showLevels = selectedCategory == "jack_and_jill";
            float h = showLevels ? HeaderHWithLevels : HeaderH;
            header.SizeMm = new Vector2(HeaderW, h);
            header.Content.sizeDelta = header.SizeMm;

            float topY = h * 0.5f;
            header.AddLabel("title", "Head Movement", VrPanel.R(0f, topY - 34f, 520f, 48f), 40f, VrStyle.Text, TextAnchor.MiddleCenter, true);
            pageStatusLabel = header.AddLabel("page status", "", VrPanel.R(0f, topY - 72f, 520f, 28f), 21f, VrStyle.Muted, TextAnchor.MiddleCenter);

            // Prev / Next arc page buttons flanking title when > 5 cards match
            prevPageBtn = header.AddButton("cards prev", "< Prev", VrPanel.R(-HeaderW * 0.5f + 95f, topY - 46f, 140f, 50f), () =>
            {
                if (cardPage > 0) { cardPage--; RebuildCards(true); }
            }, 22f);
            nextPageBtn = header.AddButton("cards next", "Next >", VrPanel.R(HeaderW * 0.5f - 95f, topY - 46f, 140f, 50f), () =>
            {
                if (cardPage < totalCardPages - 1) { cardPage++; RebuildCards(true); }
            }, 22f);
            prevPageBtn.Enabled = () => !ClassesOpen && totalCardPages > 1 && cardPage > 0;
            nextPageBtn.Enabled = () => !ClassesOpen && totalCardPages > 1 && cardPage < totalCardPages - 1;

            // Row 1: Main category tabs (All | Courses | Jack & Jill | Performances)
            float catY = topY - 122f;
            const float catW = 228f, catGap = 16f;
            float catX0 = -1.5f * (catW + catGap);
            for (int i = 0; i < CategoryTabs.Length; i++)
            {
                string id = CategoryTabs[i].id;
                string label = CategoryTabs[i].label;
                VrWidget btn = header.AddButton("cat:" + id, label, VrPanel.R(catX0 + i * (catW + catGap), catY, catW, 54f), () => SelectCategory(id), 24f);
                btn.Toggled = id == selectedCategory;
                categoryBtns.Add((id, btn));
            }

            // Row 2 (only under Jack & Jill): competitive rank tabs (All Levels | Novice | Intermediate | Advanced | All-Star)
            if (showLevels)
            {
                float lvY = catY - 66f;
                const float lvW = 186f, lvGap = 12f;
                float lvX0 = -2f * (lvW + lvGap);
                for (int i = 0; i < LevelTabs.Length; i++)
                {
                    string id = LevelTabs[i].id;
                    string label = LevelTabs[i].label;
                    VrWidget btn = header.AddButton("level:" + id, label, VrPanel.R(lvX0 + i * (lvW + lvGap), lvY, lvW, 48f), () => SelectLevel(id), 21f);
                    btn.Toggled = string.Equals(id, selectedLevel, StringComparison.OrdinalIgnoreCase);
                    levelBtns.Add((id, btn));
                }
            }

            UpdateHeaderStatus();
        }

        void SelectCategory(string category)
        {
            if (selectedCategory == category) return;
            selectedCategory = category;
            if (selectedCategory != "jack_and_jill") selectedLevel = "all";
            cardPage = 0;
            BuildHeader();
            RebuildCards(true);
        }

        void SelectLevel(string level)
        {
            if (string.Equals(selectedLevel, level, StringComparison.OrdinalIgnoreCase)) return;
            selectedLevel = level;
            cardPage = 0;
            BuildHeader();
            RebuildCards(true);
        }

        void UpdateHeaderStatus()
        {
            if (pageStatusLabel?.Label == null) return;
            string catLabel = selectedCategory switch
            {
                "course" => "Teaching Courses (Recap → Demo → Principles)",
                "jack_and_jill" => selectedLevel == "all" ? "Jack & Jill — All Levels" : $"Jack & Jill — {selectedLevel}",
                "performance" => "Performances",
                _ => "Choose a dance"
            };
            pageStatusLabel.Label.text = totalCardPages > 1 ? $"{catLabel}   ·   Page {cardPage + 1}/{totalCardPages}" : catLabel;
        }

        static string ViewLabel()
        {
            VrDisplay d = VrDisplay.Instance;
            if (d == null) return "View";
            if (d.Current == VrDisplay.State.Failed) return "No passthrough";
            return d.Current == VrDisplay.State.Starting ? "Passthrough..." : "Passthrough";
        }

        // ------------------------------------------------------------------ open / close

        public void Open(bool overLesson)
        {
            OverLesson = overLesson;
            IsOpen = true;
            placed = false;
            if (overLesson && VrFilm.InLesson && !VrFilm.Paused)
            {
                VrFilm.Pause();
                pausedByOverlay = true;
            }

            RebuildCards(true);
        }

        public void Close()
        {
            IsOpen = false;
            CloseClasses();
            if (pausedByOverlay)
            {
                pausedByOverlay = false;
                if (VrFilm.InLesson) VrFilm.Resume();
            }

            OverLesson = false;
        }

        void CloseClasses()
        {
            if (!ClassesOpen) return;
            ClassesOpen = false;
            classesRevision = -1;
            forgetArmed = null;
            if (ClassSync.Instance != null && ClassSync.Instance.Pairing != ClassSync.PairStep.Idle) ClassSync.Instance.PairCancel();
        }

        void SetAll(bool on)
        {
            header.Alpha = on ? 1f : 0f;
            footer.Alpha = on ? 1f : 0f;
            foreach (Card c in cards) c.Panel.Alpha = on ? 1f : 0f;
            if (classesPanel != null) classesPanel.Alpha = on && ClassesOpen ? 1f : 0f;
        }

        // ------------------------------------------------------------------ the Classes panel (ClassSync)

        public void ToggleClasses()
        {
            if (ClassesOpen)
            {
                CloseClasses();
                return;
            }

            ClassesOpen = true;
            classesRevision = -1;
            forgetArmed = null;
            if (ClassSync.Instance != null && ClassSync.Instance.Paired && !ClassSync.Instance.Busy &&
                ClassSync.Instance.LastSync < DateTime.Now.AddMinutes(-1)) ClassSync.Instance.Sync();
        }

        void SyncClasses()
        {
            ClassSync sync = ClassSync.Instance;
            if (sync == null) return;
            sync.Sync();
            Message = sync.Paired ? "Syncing classes..." : sync.NotPairedLine;
        }

        void RebuildClasses(bool force)
        {
            ClassSync sync = ClassSync.Instance;
            bool paired = sync != null && sync.Paired;
            int rev = sync != null ? sync.Revision : -2;
            if (!force && rev == classesRevision && paired == classesPaired) return;
            classesRevision = rev;
            classesPaired = paired;
            VrPanel.ClearWidgets(classesPanel);
            classRows.Clear();
            const float w = ClassesW, h = ClassesH;
            ClassSync.PairStep step = sync != null ? sync.Pairing : ClassSync.PairStep.Idle;
            if (step != lastPairStep && step == ClassSync.PairStep.Code) pairCode = "";
            lastPairStep = step;
            classesPanel.AddLabel("title", step != ClassSync.PairStep.Idle ? "Pair with phone" : "Classes", VrPanel.R(-w * 0.5f + 190f, h * 0.5f - 42f, 340f, 50f), 38f, VrStyle.Text, TextAnchor.MiddleLeft, true);
            VrWidget syncBtn = classesPanel.AddButton("classes sync", "Sync", VrPanel.R(w * 0.5f - 230f, h * 0.5f - 42f, 160f, 52f), SyncClasses, 24f);
            syncBtn.LabelFunc = () => ClassSync.Instance != null && ClassSync.Instance.Busy ? "Syncing..." : "Sync";
            syncBtn.Enabled = () => ClassSync.Instance != null && ClassSync.Instance.Paired;
            classesPanel.AddButton("classes close", "Close", VrPanel.R(w * 0.5f - 80f, h * 0.5f - 42f, 120f, 52f), ToggleClasses, 24f);
            classesStatus = classesPanel.AddLabel("classes status", "", VrPanel.R(0f, -h * 0.5f + 15f, w - 60f, 28f), 20f, VrStyle.Amber, TextAnchor.MiddleCenter);
            if (sync != null && step != ClassSync.PairStep.Idle)
            {
                BuildPairing(sync, step);
                return;
            }

            if (!paired)
            {
                classesPanel.AddLabel("not paired", sync != null ? sync.NotPairedLine : ClassSync.NotPairedText, VrPanel.R(0f, 40f, w - 80f, 120f), 30f, VrStyle.Muted, TextAnchor.MiddleCenter, false, true);
                VrWidget pair = classesPanel.AddButton("pair phone", "Pair with phone", VrPanel.R(0f, -90f, 320f, 64f), PairWithPhone, 26f);
                pair.Enabled = () => ClassSync.Instance != null;
                return;
            }

            BuildPhonesRow(sync);
            IReadOnlyList<ClassSync.ClassState> list = sync.Classes;
            if (list.Count == 0)
            {
                classesPanel.AddLabel("empty", sync.Busy ? "Asking the shelf..." : "No classes on the shelf yet. Send one from ClassCap (Classes > Send to headset).",
                    VrPanel.R(0f, 0f, w - 80f, 120f), 28f, VrStyle.Muted, TextAnchor.MiddleCenter, false, true);
                return;
            }

            int pages = (list.Count + ClassRows - 1) / ClassRows;
            classesPage = Mathf.Clamp(classesPage, 0, pages - 1);
            const float rowH = 70f, top = 150f;
            for (int i = 0; i < ClassRows; i++)
            {
                int k = classesPage * ClassRows + i;
                if (k >= list.Count) break;
                ClassSync.ClassState st = list[k];
                float y = top - i * (rowH + 8f);
                classesPanel.AddBox("row back " + k, VrPanel.R(0f, y, w - 40f, rowH), new Color(1f, 1f, 1f, 0.05f));
                VrWidget title = classesPanel.AddLabel("row title " + k, st.Title ?? st.ClassId, VrPanel.R(-w * 0.5f + 40f + 210f, y + 14f, 420f, 36f), 26f, VrStyle.Text, TextAnchor.MiddleLeft, true);
                BestFit(title, 16, 26);
                classesPanel.AddLabel("row sub " + k, st.Subtitle ?? "", VrPanel.R(-w * 0.5f + 40f + 210f, y - 18f, 420f, 28f), 19f, VrStyle.Muted, TextAnchor.MiddleLeft);
                VrWidget state = classesPanel.AddLabel("row state " + k, st.StateText, VrPanel.R(120f, y, 230f, rowH - 8f), 20f, VrStyle.Muted, TextAnchor.MiddleCenter, false, true);
                BestFit(state, 14, 20);
                string id = st.ClassId;
                VrWidget act = classesPanel.AddButton("row action:" + id, "", VrPanel.R(w * 0.5f - 110f, y, 170f, 56f), () => ToggleWanted(id), 24f);
                act.LabelFunc = () => ActionLabel(id);
                classRows.Add((st, state, act));
            }

            if (pages > 1)
            {
                float y = top - ClassRows * (rowH + 8f) + 12f;
                VrWidget prev = classesPanel.AddButton("classes prev", "Previous", VrPanel.R(-140f, y, 200f, 40f), () => { classesPage--; classesRevision = -1; }, 22f);
                prev.Enabled = () => classesPage > 0;
                VrWidget next = classesPanel.AddButton("classes next", "Next", VrPanel.R(140f, y, 200f, 40f), () => { classesPage++; classesRevision = -1; }, 22f);
                next.Enabled = () => classesPage < pages - 1;
                classesPanel.AddLabel("classes page", $"{classesPage + 1} / {pages}", VrPanel.R(0f, y, 80f, 40f), 20f, VrStyle.Muted, TextAnchor.MiddleCenter);
            }
        }

        // ------------------------------------------------------------------ the paired phones and the pairing screens

        void PairWithPhone()
        {
            ClassSync sync = ClassSync.Instance;
            if (sync == null) return;
            pairCode = "";
            forgetArmed = null;
            sync.PairSearch();
        }

        /// <summary>under the title: the paired phones (each with Forget phone: tap twice) and Pair with phone</summary>
        void BuildPhonesRow(ClassSync sync)
        {
            const float w = ClassesW, h = ClassesH, y = h * 0.5f - 100f;
            List<ClassSyncServer> phones = sync.PairedPhones();
            float x = -w * 0.5f + 30f;
            if (phones.Count == 0)
            {
                classesPanel.AddLabel("phones none", "Shelf: the PC", VrPanel.R(x + 150f, y, 300f, 44f), 22f, VrStyle.Muted, TextAnchor.MiddleLeft);
            }

            // one phone is the normal case; a second one (paired later) is named and forgotten from here once the first is gone
            foreach (ClassSyncServer p in phones.Take(1))
            {
                string more = phones.Count > 1 ? $" (+{phones.Count - 1})" : "";
                VrWidget name = classesPanel.AddLabel("phone " + p.PhoneId, "Phone: " + p.Name + more, VrPanel.R(x + 160f, y, 320f, 44f), 22f, VrStyle.Text, TextAnchor.MiddleLeft);
                BestFit(name, 14, 22);
                string id = p.PhoneId, label = p.Name;
                VrWidget forget = classesPanel.AddButton("forget phone:" + id, "Forget phone", VrPanel.R(x + 420f, y, 170f, 44f), () => ForgetPhone(id, label), 18f);
                forget.LabelFunc = () => forgetArmed == id ? "Tap to confirm" : "Forget phone";
            }

            classesPanel.AddButton("pair phone", phones.Count > 0 ? "Pair again" : "Pair with phone", VrPanel.R(w * 0.5f - 130f, y, 220f, 44f), PairWithPhone, 20f);
        }

        void ForgetPhone(string phoneId, string name)
        {
            if (forgetArmed != phoneId)
            {
                forgetArmed = phoneId;
                Message = $"Tap Forget phone again to unpair {name}";
                return;
            }

            forgetArmed = null;
            ClassSync.Instance?.ForgetPhone(phoneId);
            Message = $"{name} forgotten";
            classesRevision = -1;
        }

        void BuildPairing(ClassSync sync, ClassSync.PairStep step)
        {
            const float w = ClassesW;
            VrWidget msg = classesPanel.AddLabel("pair message", sync.PairMessage, VrPanel.R(0f, 195f, w - 80f, 70f), 24f, VrStyle.Muted, TextAnchor.MiddleCenter, false, true);
            BestFit(msg, 16, 24);
            switch (step)
            {
                case ClassSync.PairStep.Choose:
                {
                    IReadOnlyList<ClassSync.PairCandidate> list = sync.PairCandidates;
                    for (int i = 0; i < Mathf.Min(4, list.Count); i++)
                    {
                        int k = i;
                        ClassSync.PairCandidate c = list[i];
                        classesPanel.AddButton("pair candidate " + i, $"{c.Name}   {c.Address}", VrPanel.R(0f, 110f - i * 76f, 620f, 64f), () => ClassSync.Instance?.PairChoose(k), 24f);
                    }

                    classesPanel.AddButton("pair search", "Search again", VrPanel.R(-260f, -220f, 230f, 60f), PairWithPhone, 22f);
                    classesPanel.AddButton("pair manual", "Enter address", VrPanel.R(0f, -220f, 230f, 60f), () => ClassSync.Instance?.PairManualEntry(), 22f);
                    classesPanel.AddButton("pair cancel", "Cancel", VrPanel.R(260f, -220f, 230f, 60f), () => ClassSync.Instance?.PairCancel(), 22f);
                    break;
                }
                case ClassSync.PairStep.Manual:
                {
                    VrWidget field = classesPanel.AddLabel("pair address", "", VrPanel.R(-60f, 115f, 420f, 56f), 32f, VrStyle.Text, TextAnchor.MiddleCenter, true);
                    classesPanel.AddBox("pair address back", VrPanel.R(-60f, 115f, 430f, 60f), new Color(1f, 1f, 1f, 0.06f));
                    field.LabelFunc = () => pairTyped + "_";
                    AddKeypad(true, ch => pairTyped = Edit(pairTyped, ch, 21));
                    VrWidget go = classesPanel.AddButton("pair connect", "Connect", VrPanel.R(300f, 40f, 200f, 60f), () => ClassSync.Instance?.PairManual(pairTyped), 24f);
                    go.Enabled = () => pairTyped.Length >= 7;
                    classesPanel.AddButton("pair back", "Search again", VrPanel.R(300f, -60f, 200f, 60f), PairWithPhone, 22f);
                    classesPanel.AddButton("pair cancel", "Cancel", VrPanel.R(300f, -160f, 200f, 60f), () => ClassSync.Instance?.PairCancel(), 22f);
                    break;
                }
                case ClassSync.PairStep.Code:
                {
                    VrWidget field = classesPanel.AddLabel("pair code", "", VrPanel.R(-60f, 115f, 420f, 56f), 40f, VrStyle.Text, TextAnchor.MiddleCenter, true);
                    classesPanel.AddBox("pair code back", VrPanel.R(-60f, 115f, 430f, 60f), new Color(1f, 1f, 1f, 0.06f));
                    field.LabelFunc = () => string.Join(" ", Enumerable.Range(0, 6).Select(i => i < pairCode.Length ? pairCode[i].ToString() : "_"));
                    AddKeypad(false, ch => pairCode = Edit(pairCode, ch, 6));
                    VrWidget go = classesPanel.AddButton("pair send", "Pair", VrPanel.R(300f, 40f, 200f, 60f), () => ClassSync.Instance?.PairSubmitCode(pairCode), 24f);
                    go.Enabled = () => pairCode.Length == 6;
                    classesPanel.AddButton("pair cancel", "Cancel", VrPanel.R(300f, -160f, 200f, 60f), () => ClassSync.Instance?.PairCancel(), 22f);
                    break;
                }
                case ClassSync.PairStep.Confirm:
                {
                    string kc = sync.PairKeyCheck ?? "";
                    string shown = kc.Length == 6 ? kc.Substring(0, 3) + " " + kc.Substring(3) : kc;
                    classesPanel.AddLabel("pair keycheck", shown, VrPanel.R(0f, 60f, 500f, 120f), 90f, VrStyle.Text, TextAnchor.MiddleCenter, true);
                    classesPanel.AddLabel("pair keycheck hint", "Confirm only if the phone shows exactly these digits", VrPanel.R(0f, -40f, w - 120f, 40f), 22f, VrStyle.Muted, TextAnchor.MiddleCenter);
                    classesPanel.AddButton("pair confirm", "Confirm", VrPanel.R(-150f, -150f, 240f, 70f), () => ClassSync.Instance?.PairConfirm(), 26f);
                    classesPanel.AddButton("pair cancel", "Cancel", VrPanel.R(150f, -150f, 240f, 70f), () => ClassSync.Instance?.PairCancel(), 26f);
                    break;
                }
                case ClassSync.PairStep.Error:
                    classesPanel.AddButton("pair search", "Try again", VrPanel.R(-260f, -150f, 230f, 60f), PairWithPhone, 22f);
                    classesPanel.AddButton("pair manual", "Enter address", VrPanel.R(0f, -150f, 230f, 60f), () => ClassSync.Instance?.PairManualEntry(), 22f);
                    classesPanel.AddButton("pair cancel", "Cancel", VrPanel.R(260f, -150f, 230f, 60f), () => ClassSync.Instance?.PairCancel(), 22f);
                    break;
                default: // Searching, Connecting, Sending, Saving: a message and Cancel
                    classesPanel.AddButton("pair cancel", "Cancel", VrPanel.R(0f, -150f, 240f, 60f), () => ClassSync.Instance?.PairCancel(), 24f);
                    break;
            }
        }

        /// <summary>a 3 x 4 keypad left of centre: 1-9, then "." (or Clear) 0 and back</summary>
        void AddKeypad(bool dot, Action<char> key)
        {
            string[] keys = { "1", "2", "3", "4", "5", "6", "7", "8", "9", dot ? "." : "C", "0", "<" };
            for (int i = 0; i < keys.Length; i++)
            {
                int row = i / 3, col = i % 3;
                char ch = keys[i] == "C" ? '\0' : keys[i][0];
                string label = keys[i] == "<" ? "Back" : keys[i] == "C" ? "Clear" : keys[i];
                classesPanel.AddButton("key " + keys[i], label, VrPanel.R(-185f + col * 125f, 35f - row * 70f, 110f, 60f), () => key(ch), 28f);
            }
        }

        /// <summary>a keypad press on a field: '&lt;' deletes, '\0' clears, anything else appends up to <paramref name="max"/></summary>
        static string Edit(string text, char ch, int max)
        {
            text ??= "";
            if (ch == '<') return text.Length > 0 ? text.Substring(0, text.Length - 1) : text;
            if (ch == '\0') return "";
            return text.Length < max ? text + ch : text;
        }

        static string ActionLabel(string id)
        {
            ClassSync.ClassState st = ClassSync.Instance?.Classes.FirstOrDefault(c => c.ClassId == id);
            if (st == null) return "";
            return st.Wanted ? (st.Status == ClassSync.Status.Downloading ? "Cancel" : "Remove") : st.Status == ClassSync.Status.Failed ? "Retry" : "Download";
        }

        void ToggleWanted(string id)
        {
            ClassSync sync = ClassSync.Instance;
            ClassSync.ClassState st = sync?.Classes.FirstOrDefault(c => c.ClassId == id);
            if (st == null) return;
            // a failed download stays wanted: the next sync (or the Sync button) tries again; Remove gives it up
            bool want = !st.Wanted;
            sync.SetWanted(id, want);
            Message = want ? $"{st.Title}: downloading" : $"{st.Title}: removed from the headset";
        }

        void UpdateClassesText()
        {
            foreach (var row in classRows)
            {
                if (row.stateLabel?.Label != null && row.stateLabel.Label.text != row.state.StateText) row.stateLabel.Label.text = row.state.StateText;
            }

            ClassSync sync = ClassSync.Instance;
            if (classesStatus?.Label != null) classesStatus.Label.text = sync == null ? "" : sync.Paired ? sync.StatusLine : "";
        }

        // ------------------------------------------------------------------ cards

        void RebuildCards(bool force)
        {
            FilmLibrary lib = FilmLibrary.Instance;
            if (lib == null) return;
            List<LibraryEntry> filtered = LibraryData.FilterAndSort(lib.Films, selectedCategory, selectedLevel);
            totalCardPages = Mathf.Max(1, (filtered.Count + MaxCardsPerPage - 1) / MaxCardsPerPage);
            cardPage = Mathf.Clamp(cardPage, 0, totalCardPages - 1);
            List<LibraryEntry> pageEntries = filtered.Skip(cardPage * MaxCardsPerPage).Take(MaxCardsPerPage).ToList();

            string sig = $"{selectedCategory}|{selectedLevel}|{cardPage}/{totalCardPages}||" +
                string.Join("|", pageEntries.Select(f => $"{f.Id}/{f.Ready}/{f.Title}/{f.Subtitle}/{f.BadgeText}/{f.DurationS}/{f.Chapters.Count}/{f.ThumbnailPath}/{f.Downloaded}"));
            if (!force && sig == signature && cards.Count == pageEntries.Count) return;
            if (sig != signature) Debug.Log($"VrMenu: {pageEntries.Count}/{filtered.Count} library cards ({filtered.Count(f => f.Ready)} ready, cat={selectedCategory}, lv={selectedLevel}) from {LibraryData.FilePath}");
            signature = sig;
            foreach (Card c in cards)
            {
                if (c.Panel != null) Destroy(c.Panel.gameObject);
            }

            cards.Clear();
            foreach (LibraryEntry e in pageEntries)
            {
                Card c = new() { Entry = e };
                c.Panel = VrPanel.Create("VR card " + e.Id, new Vector2(CardW, CardH), transform);
                c.Panel.Background.color = new Color(0.082f, 0.094f, 0.129f, 0.97f);
                BuildCard(c);
                cards.Add(c);
            }

            UpdateHeaderStatus();
        }

        void BuildCard(Card c)
        {
            LibraryEntry e = c.Entry;
            VrPanel p = c.Panel;
            Rect pic = VrPanel.R(0f, 128f, 288f, 232f);
            VrWidget back = p.AddBox("poster back", pic, new Color(0.02f, 0.025f, 0.04f));
            Texture2D tex = ThumbFor(e);
            if (tex != null)
            {
                VrWidget w = p.AddPicture("poster", pic, tex);
                // cover-fit, biased to the upper-middle (where the dancers' faces are in a portrait poster)
                float ta = tex.width / (float)tex.height, ba = pic.width / pic.height;
                Rect uv = ta < ba ? new Rect(0f, Mathf.Clamp01(0.58f - ta / ba * 0.5f), 1f, ta / ba) : new Rect(0.5f - ba / ta * 0.5f, 0f, ba / ta, 1f);
                w.Picture.uvRect = uv;
                w.Picture.color = e.Ready ? Color.white : new Color(1f, 1f, 1f, 0.35f);
            }
            else
            {
                p.AddLabel("poster label", e.Ready ? e.Title : "Processing", new Rect(pic.x + 10f, pic.y + 60f, pic.width - 20f, 110f), 28f, new Color(1f, 1f, 1f, 0.8f), TextAnchor.MiddleCenter, true, true);
            }

            if (!string.IsNullOrEmpty(e.BadgeText))
            {
                Color badgeTextCol = e.CanonicalCategory switch
                {
                    "course" => new Color(0.45f, 0.90f, 1.00f),
                    "jack_and_jill" => VrStyle.Accent,
                    "performance" => new Color(0.98f, 0.62f, 0.90f),
                    _ => VrStyle.Text
                };
                p.AddBox("category pill", VrPanel.R(-24f, 218f, 224f, 32f), new Color(0.03f, 0.04f, 0.07f, 0.88f));
                VrWidget badge = p.AddLabel("category pill label", e.BadgeText, VrPanel.R(-24f, 218f, 216f, 32f), 17f, badgeTextCol, TextAnchor.MiddleCenter, true);
                BestFit(badge, 12, 17);
            }

            if (!e.Ready)
            {
                p.AddBox("processing pill", VrPanel.R(-86f, 180f, 100f, 32f), new Color(0f, 0f, 0f, 0.85f));
                p.AddLabel("processing pill label", "Processing", VrPanel.R(-86f, 180f, 100f, 32f), 17f, VrStyle.Amber, TextAnchor.MiddleCenter, true);
            }

            if (e.Downloaded)
            {
                p.AddBox("downloaded pill", VrPanel.R(86f, 218f, 110f, 34f), new Color(0f, 0f, 0f, 0.8f));
                p.AddLabel("downloaded pill label", "Downloaded", VrPanel.R(86f, 218f, 110f, 34f), 17f, VrStyle.Accent, TextAnchor.MiddleCenter, true);
            }

            BestFit(p.AddLabel("title", e.Title ?? "", VrPanel.R(0f, -34f, 288f, 76f), 29f, VrStyle.Text, TextAnchor.UpperLeft, true, true), 20, 29);
            BestFit(p.AddLabel("subtitle", e.Subtitle ?? "", VrPanel.R(0f, -110f, 288f, 76f), 22f, VrStyle.Muted, TextAnchor.UpperLeft, false, true), 16, 22);
            List<string> meta = new();
            if (!string.IsNullOrEmpty(e.DurationText)) meta.Add(e.DurationText);
            if (e.Chapters.Count > 0) meta.Add(e.Chapters.Count == 1 ? "1 chapter" : $"{e.Chapters.Count} chapters");
            p.AddLabel("meta", string.Join("   ·   ", meta), VrPanel.R(0f, -168f, 288f, 30f), 22f, new Color(0.82f, 0.86f, 0.93f), TextAnchor.MiddleLeft);
            c.Play = p.AddButton("play:" + e.Id, e.Ready ? "Play" : "Processing", VrPanel.R(0f, -222f, 288f, 58f), () => PlayEntry(c.Entry), 29f);
            if (e.Ready)
            {
                c.Play.Normal = new Color(VrStyle.Accent.r * 0.85f, VrStyle.Accent.g * 0.85f, VrStyle.Accent.b * 0.85f, 1f);
                c.Play.Hot = VrStyle.Accent;
                c.Play.Pressed = Color.white;
                c.Play.LabelNormal = VrStyle.Ink;
            }

            c.Play.Enabled = () => c.Entry.Ready;
        }

        static void BestFit(VrWidget w, int min, int max)
        {
            w.Label.resizeTextForBestFit = true;
            w.Label.resizeTextMinSize = min;
            w.Label.resizeTextMaxSize = max;
        }

        void PlayEntry(LibraryEntry e)
        {
            FilmLibrary lib = FilmLibrary.Instance;
            if (lib == null || e == null) return;
            if (OverLesson)
            {
                pausedByOverlay = false; // the lesson is replaced; nothing to resume
                OverLesson = false;
            }

            if (!e.Ready)
            {
                Message = $"{e.Title}: {e.WhyNot}";
                return;
            }

            // loading a capture blocks the main thread for seconds on a headset: put the loading panel in front of the user first (a moment), then load
            Message = "";
            IsOpen = false;
            pendingPlay = e;
            pendingUntil = Time.unscaledTime + 0.4f;
            Debug.Log($"VrMenu: loading '{e.Id}'");
        }

        bool autoPlayDone;
        LibraryEntry pendingPlay;
        float pendingUntil;

        Texture2D ThumbFor(LibraryEntry e)
        {
            string p = e.ThumbnailPath;
            if (p == null || !File.Exists(p)) return null;
            DateTime stamp = File.GetLastWriteTimeUtc(p);
            if (thumbs.TryGetValue(p, out var hit) && hit.tex != null && hit.stamp == stamp) return hit.tex;
            if (hit.tex != null) Destroy(hit.tex);
            try
            {
                Texture2D t = new(2, 2, TextureFormat.RGBA32, true) { name = "vr library thumbnail", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Trilinear };
                if (!t.LoadImage(File.ReadAllBytes(p), true))
                {
                    Destroy(t);
                    return null;
                }

                thumbs[p] = (stamp, t);
                return t;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // ------------------------------------------------------------------ per frame

        void Update()
        {
            FilmLibrary lib = FilmLibrary.Instance;
            VrInput input = VrInput.Instance;
            if (lib == null || input == null || input.Source == null) return;
            bool lessonPlaying = lib.State == FilmLibrary.Mode.Playing;
            bool lobby = lib.State == FilmLibrary.Mode.Library || lib.State == FilmLibrary.Mode.Hidden;
            bool loadingNow = lib.State == FilmLibrary.Mode.Loading || pendingPlay != null;
            if (pendingPlay != null && Time.unscaledTime >= pendingUntil)
            {
                LibraryEntry e = pendingPlay;
                pendingPlay = null;
                if (!lib.Play(e)) Message = lib.Error ?? "could not start";
                loadingNow = lib.State == FilmLibrary.Mode.Loading;
            }

            if (lobby && !IsOpen)
            {
                IsOpen = true;
                OverLesson = false;
                placed = false;
            }

            if (lessonPlaying && IsOpen && !OverLesson) IsOpen = false;
            if (!lessonPlaying && OverLesson) OverLesson = false;
            if (loadingNow) IsOpen = false;
            if (Time.unscaledTime >= nextRefresh)
            {
                nextRefresh = Time.unscaledTime + 1f;
                if (IsOpen) RebuildCards(false);
            }

            if (!IsOpen) CloseClasses();
            if (ClassesOpen)
            {
                RebuildClasses(false);
                UpdateClassesText();
            }

            if (!autoPlayDone && lib.State == FilmLibrary.Mode.Library && lib.Films.Count > 0 && Time.unscaledTime > 6f)
            {
                autoPlayDone = true;
                string want = VrArgs.Get("-hmplay");
                LibraryEntry auto = want == null ? null : lib.Films.FirstOrDefault(f => string.Equals(f.Id, want, StringComparison.OrdinalIgnoreCase));
                if (auto != null) PlayEntry(auto);
            }

            // palm raised (non-pointing hand) while the menu is open: recall it in front of the user
            bool facing = input.OffHand.Tracked && input.OffHand.Palm.Facing;
            if (facing && !wasFacing && IsOpen) Recall();
            wasFacing = facing;
            bool show = IsOpen && cards.Count >= 0 && !(VrSplash.Instance != null && VrSplash.Instance.Blocking);
            float dt = Time.unscaledDeltaTime;
            float target = show ? 1f : 0f;
            header.Alpha = Mathf.MoveTowards(header.Alpha, target, dt * 6f);
            footer.Alpha = header.Alpha;
            // the Classes panel takes the cards' place while it is open
            foreach (Card c in cards) c.Panel.Alpha = ClassesOpen ? 0f : header.Alpha;
            classesPanel.Alpha = ClassesOpen ? header.Alpha : 0f;
            header.Interactive = !ClassesOpen;
            footer.Interactive = true;
            if (show) Layout(input);

            // footer buttons depend on the context
            resumeBtn.Enabled = () => OverLesson;
            libraryBtn.Enabled = () => OverLesson;
            exitBtn.Enabled = () => true;
            VrDisplay disp = VrDisplay.Instance;
            string displayNote = disp != null && disp.Current == VrDisplay.State.Failed ? VrDisplay.StatusLine : "";
            footerNote.Label.text = ClassesOpen && ClassSync.Instance != null && !ClassSync.Instance.Paired ? ClassSync.Instance.NotPairedLine
                : !string.IsNullOrEmpty(Message) ? Message : !string.IsNullOrEmpty(lib.Error) ? lib.Error : !string.IsNullOrEmpty(displayNote) ? displayNote : Notice ?? "";
            if (lib.State == FilmLibrary.Mode.Library && !string.IsNullOrEmpty(lib.Error)) Message = "";

            // loading
            loading.Alpha = 0f; // the loading screen is the splash (VrSplash) now
            UpdateSplash(lib, loadingNow);
            // an open menu over a finished lesson keeps the film paused; closing resumes
        }

        bool startSplashDone;

        void UpdateSplash(FilmLibrary lib, bool loadingNow)
        {
            VrSplash splash = VrSplash.Instance;
            if (splash == null) return;
            if (loadingNow)
            {
                LibraryEntry e = lib.Current ?? pendingPlay;
                splash.Show(e?.Title ?? "", e?.Subtitle ?? "");
                HeadMovement hm = HeadMovement.Instance;
                FilmDirector d = FilmDirector.Instance;
                float p = hm != null && hm.IsLoadingCapture ? hm.LoadProgress : d != null && d.IsReady ? 0.98f : hm != null ? Mathf.Max(0.02f, hm.LoadProgress) : 0.02f;
                string stage = pendingPlay != null ? "getting ready" : hm != null && hm.IsLoadingCapture ? hm.LoadStage : d != null && d.IsReady ? "starting" : "loading the soundtrack";
                splash.SetProgress(p, stage);
                startSplashDone = true;
                return;
            }

            if (!startSplashDone)
            {
                // the app's own splash: at least two seconds (the menu cards and their posters build behind it), then it gives way to the menu
                splash.Show("", "", 2.4f);
                splash.SetProgress(Mathf.Clamp01((Time.unscaledTime - 0.3f) / 2.4f), "starting");
                // no cards at all (a fresh headset with only a pairing): the menu still comes up, for its Classes panel
                if (splash.MinimumElapsed && (cards.Count > 0 || Time.unscaledTime > 8f) && Time.unscaledTime > 2.6f)
                {
                    startSplashDone = true;
                    splash.Hide();
                }

                return;
            }

            splash.Hide();
        }

        /// <summary>the arc is placed ONCE when the menu opens (in front of the user along the gaze) and stays; Recall() places it again</summary>
        public void Recall()
        {
            placed = false;
        }

        void Layout(VrInput input)
        {
            InputFrame f = VrAnchor.Now(input.Frame);
            if (!placed)
            {
                placed = true;
                float headYaw = Mathf.Atan2(f.HeadForward.x, f.HeadForward.z) * Mathf.Rad2Deg;
                if (f.HeadForward.x * f.HeadForward.x + f.HeadForward.z * f.HeadForward.z < 0.04f) headYaw = menuYawDeg; // looking straight up or down
                menuYawDeg = headYaw;
                menuY = f.HeadPosition.y;
                menuHead = f.HeadPosition;
                Vector3 d0 = ViewpointMath.Dir(menuYawDeg);
                Vector3 front = new(menuHead.x + d0.x * Radius, menuY - 0.12f, menuHead.z + d0.z * Radius);
                menuShift = VrAnchor.KeepOutOfDancers(front, menuHead) - front; // never opens among the dancers
                Recalls++;
                VrAnchor.Log("library menu (recall " + Recalls + ")", front + menuShift, f);
            }

            Vector3 head = menuHead;
            float centreY = menuY - 0.12f;
            int n = cards.Count;
            float stepDeg = CardStepMm * 0.001f / Radius * Mathf.Rad2Deg;
            for (int i = 0; i < n; i++)
            {
                float a = (i - (n - 1) * 0.5f) * stepDeg;
                Vector3 dir = ViewpointMath.Dir(menuYawDeg + a);
                Vector3 pos = new Vector3(head.x + dir.x * Radius, centreY, head.z + dir.z * Radius) + menuShift;
                cards[i].Panel.FaceFrom(pos, new Vector3(head.x, pos.y, head.z), 0f);
            }

            Vector3 fwd = ViewpointMath.Dir(menuYawDeg);
            Vector3 hp = new Vector3(head.x + fwd.x * Radius, centreY + CardH * 0.0005f + header.SizeMm.y * 0.0005f + 0.035f, head.z + fwd.z * Radius) + menuShift;
            header.FaceFrom(hp, new Vector3(head.x, hp.y, head.z), 0f);
            Vector3 fp = new Vector3(head.x + fwd.x * (Radius - 0.03f), centreY - CardH * 0.0005f - 0.155f, head.z + fwd.z * (Radius - 0.03f)) + menuShift;
            footer.FaceFrom(fp, new Vector3(head.x, fp.y, head.z), 0f);
            // the Classes panel: where the middle cards stand, its bottom edge level with theirs
            Vector3 cp = new Vector3(head.x + fwd.x * Radius, centreY - CardH * 0.0005f + ClassesH * 0.0005f, head.z + fwd.z * Radius) + menuShift;
            classesPanel.FaceFrom(cp, new Vector3(head.x, cp.y, head.z), 0f);
        }

        // ------------------------------------------------------------------ state

        public Dictionary<string, object> State() => new()
        {
            ["open"] = IsOpen, ["overLesson"] = OverLesson, ["cards"] = cards.Select(c => new Dictionary<string, object>
            {
                ["id"] = c.Entry.Id, ["title"] = c.Entry.Title, ["ready"] = c.Entry.Ready, ["playLabel"] = c.Play?.Label?.text,
                ["position"] = new[] { c.Panel.transform.position.x, c.Panel.transform.position.y, c.Panel.transform.position.z }
            }).ToList(),
            ["classesOpen"] = ClassesOpen, ["classes"] = ClassSync.Instance?.StateDict(),
            ["message"] = Message, ["loading"] = loading != null && loading.Alpha > 0.5f, ["menuYawDeg"] = Math.Round(menuYawDeg, 1)
        };
    }
}
