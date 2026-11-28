using System;
using System.Collections;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.XR;

namespace HmVr
{
    /// <summary>
    /// The user's body in the world: an origin on the floor with the head camera under it. The head camera is the ONLY camera of the VR
    /// mode (the film's directed camera never moves it). Moving the user moves the origin: a teleport puts the head at a spot (a short
    /// blink hides the jump), a snap turn rotates the origin about the head. With a headset the camera's pose comes from the tracked
    /// head; without one (the editor preview, the tests) from the simulated head.
    /// </summary>
    [AddComponentMenu("")]
    public sealed class VrRig : MonoBehaviour
    {
        public static VrRig Instance { get; private set; }

        public Camera Cam { get; private set; }
        public Transform TrackingSpace { get; private set; }
        public Transform Head => Cam.transform;
        public bool Xr { get; private set; }
        public SimInputSource Sim { get; private set; }
        public float FloorY => transform.position.y;
        public int Teleports { get; private set; }
        /// <summary>raised after the user was put somewhere else (teleport, viewpoint, entering a lesson)</summary>
        public event Action Moved;
        public int Turns { get; private set; }
        public float TotalTurnDeg { get; private set; }
        public bool Blinking { get; private set; }
        public string HeadStatus { get; private set; } = "";
        public bool FloorTracked => floorTracked;

        Material fadeMat;
        MeshRenderer fadeRenderer;
        Coroutine blink;
        readonly System.Collections.Generic.List<XRInputSubsystem> inputSubsystems = new();
        readonly System.Collections.Generic.HashSet<XRInputSubsystem> hookedSubsystems = new();
        bool floorTracked;
        bool hasTrackedHead;
        float lowHeadSince = -1f;
        float nextOriginTry;
        TrackingOriginModeFlags lastQueriedMode = TrackingOriginModeFlags.Unknown;
        TrackingOriginModeFlags lastQueriedSupported = TrackingOriginModeFlags.Unknown;
        string lastOriginLog;
        // the head in tracking space, the last good reading
        Vector3 lastLocalPos = new(0f, 1.6f, 0f);
        Quaternion lastLocalRot = Quaternion.identity;

        public static VrRig Create(bool xr, Camera template)
        {
            GameObject go = new("VR Rig");
            VrRig rig = go.AddComponent<VrRig>();
            rig.Build(xr, template);
            return rig;
        }

        void Build(bool xr, Camera template)
        {
            Instance = this;
            Xr = xr;
            // the tracked space (head and hands live in it): at the rig's floor origin, raised by the eye height when the runtime tracks from the eyes (no floor)
            TrackingSpace = new GameObject("VR Tracking Space").transform;
            TrackingSpace.SetParent(transform, false);
            GameObject head = new("VR Head");
            head.transform.SetParent(TrackingSpace, false);
            head.transform.localPosition = new Vector3(0f, 1.6f, 0f);
            head.tag = "MainCamera";
            Cam = head.AddComponent<Camera>();
            Cam.nearClipPlane = 0.06f;
            Cam.farClipPlane = template != null ? Mathf.Max(100f, template.farClipPlane) : 300f;
            Cam.clearFlags = CameraClearFlags.SolidColor;
            Cam.backgroundColor = new Color(0.02f, 0.025f, 0.04f);
            Cam.allowHDR = true;
            Cam.allowMSAA = true;
            Cam.fieldOfView = 90f;
            Cam.depth = 10f;
            UniversalAdditionalCameraData data = Cam.GetUniversalAdditionalCameraData();
            data.renderPostProcessing = false; // no bloom / depth of field in VR
            data.antialiasing = AntialiasingMode.None; // MSAA comes from the pipeline asset
            data.renderShadows = true;
            head.AddComponent<AudioListener>();
            if (!xr)
            {
                Sim = new SimInputSource(transform);
            }

            BuildFade(head.transform);
            DontDestroyOnLoad(gameObject);
        }

        void BuildFade(Transform head)
        {
            GameObject f = GameObject.CreatePrimitive(PrimitiveType.Quad);
            f.name = "Comfort fade";
            Destroy(f.GetComponent<Collider>());
            f.layer = VrStyle.Layer;
            f.transform.SetParent(head, false);
            f.transform.localPosition = new Vector3(0f, 0f, 0.2f);
            f.transform.localScale = new Vector3(1.4f, 1.4f, 1f);
            fadeRenderer = f.GetComponent<MeshRenderer>();
            fadeMat = VrDraw.Material(new Color(0f, 0f, 0f, 0f), true);
            fadeMat.renderQueue = 4000;
            fadeRenderer.sharedMaterial = fadeMat;
            fadeRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            fadeRenderer.receiveShadows = false;
            fadeRenderer.sortingOrder = 32000;
            fadeRenderer.enabled = false;
        }

        void OnDestroy()
        {
            Application.onBeforeRender -= ReadHead;
            foreach (XRInputSubsystem s in hookedSubsystems)
            {
                if (s != null) s.trackingOriginUpdated -= OnTrackingOriginUpdated;
            }
            hookedSubsystems.Clear();
            if (Instance == this) Instance = null;
            if (fadeMat != null) Destroy(fadeMat);
        }

        void OnEnable()
        {
            Application.onBeforeRender += ReadHead;
        }

        void OnDisable()
        {
            Application.onBeforeRender -= ReadHead;
        }

        void OnApplicationFocus(bool hasFocus)
        {
            if (hasFocus && Xr) nextOriginTry = 0f;
        }

        void OnApplicationPause(bool paused)
        {
            if (!paused && Xr) nextOriginTry = 0f;
        }

        void OnTrackingOriginUpdated(XRInputSubsystem subsystem)
        {
            if (Xr) nextOriginTry = 0f;
        }

        void Update()
        {
            if (Xr && Time.unscaledTime >= nextOriginTry) TrySetFloorOrigin();
            ReadHead();
            if (Xr) EnforceFloorSanity();
        }

        void TrySetFloorOrigin()
        {
            inputSubsystems.Clear();
            SubsystemManager.GetSubsystems(inputSubsystems);
            bool floor = false;
            TrackingOriginModeFlags mode = TrackingOriginModeFlags.Unknown;
            TrackingOriginModeFlags supported = TrackingOriginModeFlags.Unknown;

            foreach (XRInputSubsystem s in inputSubsystems)
            {
                if (s == null) continue;
                if (hookedSubsystems.Add(s)) s.trackingOriginUpdated += OnTrackingOriginUpdated;
                supported |= s.GetSupportedTrackingOriginModes();
                TrackingOriginModeFlags cur = s.GetTrackingOriginMode();
                if ((cur & TrackingOriginModeFlags.Floor) == 0 && (supported & TrackingOriginModeFlags.Floor) != 0)
                {
                    s.TrySetTrackingOriginMode(TrackingOriginModeFlags.Floor);
                    cur = s.GetTrackingOriginMode();
                }

                mode |= cur;
                floor |= (cur & TrackingOriginModeFlags.Floor) != 0;
            }

            floorTracked = floor;
            lastQueriedMode = mode;
            lastQueriedSupported = supported;
            // Re-check quickly until genuine floor origin is active, then poll slowly to catch OS/ARSession origin resets
            nextOriginTry = Time.unscaledTime + (floor && hasTrackedHead && lastLocalPos.y >= 0.45f ? 2.0f : 0.5f);
            EnforceFloorSanity();
        }

        /// <summary>
        /// Ensures the dance floor (world y = 0) NEVER sits at eye level, while preserving exact 1:1 physical scale.
        /// In genuine Floor space (STAGE / LOCAL_FLOOR), TrackingSpace stays at y = 0 and scale = (1, 1, 1).
        /// Eye-level fallback only engages if the runtime is NOT in Floor mode OR delivers eye-level poses tightly
        /// around y = 0 (|headLocalY| &lt; 0.15 m continuously for &gt;= 0.4 s — never triggering when crouching or
        /// setting the headset on a chair).
        /// </summary>
        void EnforceFloorSanity()
        {
            if (TrackingSpace == null) return;
            if (TrackingSpace.localScale != Vector3.one) TrackingSpace.localScale = Vector3.one;

            bool headLooksEyeLevel = false;
            if (hasTrackedHead)
            {
                if (Mathf.Abs(lastLocalPos.y) < 0.15f)
                {
                    if (lowHeadSince < 0f) lowHeadSince = Time.unscaledTime;
                    headLooksEyeLevel = Time.unscaledTime - lowHeadSince >= 0.40f;
                }
                else
                {
                    lowHeadSince = -1f;
                }
            }

            bool useFloorSpace = floorTracked && !headLooksEyeLevel;
            float targetY = useFloorSpace ? 0f : ViewpointMath.EyeHeight;
            if (!Mathf.Approximately(TrackingSpace.localPosition.y, targetY))
            {
                TrackingSpace.localPosition = new Vector3(0f, targetY, 0f);
            }

            string logKey = $"{floorTracked}/{headLooksEyeLevel}/{targetY:0.00}/{lastQueriedMode}/{lastQueriedSupported}";
            if (logKey != lastOriginLog && (hasTrackedHead || inputSubsystems.Count > 0))
            {
                lastOriginLog = logKey;
                Debug.Log($"[VrRig] origin={lastQueriedMode} supported={lastQueriedSupported} floorTracked={floorTracked} headLocalY={lastLocalPos.y:0.000} eyeLevelFallback={headLooksEyeLevel} trackingSpaceY={targetY:0.00} scale={transform.localScale.x:0.000}");
            }
        }

        void ReadHead()
        {
            if (Cam == null) return;
            if (Sim != null)
            {
                Cam.transform.localPosition = Sim.HeadLocalPos;
                Cam.transform.localRotation = Sim.HeadLocalRot;
                return;
            }

            if (!Xr) return;
            InputDevice dev = InputDevices.GetDeviceAtXRNode(XRNode.CenterEye);
            Vector3 p = default;
            Quaternion r = default;
            bool got = dev.isValid && dev.TryGetFeatureValue(CommonUsages.centerEyePosition, out p) && dev.TryGetFeatureValue(CommonUsages.centerEyeRotation, out r);
            if (!got)
            {
                dev = InputDevices.GetDeviceAtXRNode(XRNode.Head); // a runtime that reports the head device only
                got = dev.isValid && dev.TryGetFeatureValue(CommonUsages.devicePosition, out p) && dev.TryGetFeatureValue(CommonUsages.deviceRotation, out r);
            }

            if (got)
            {
                lastLocalPos = p;
                lastLocalRot = r;
                hasTrackedHead = true;
                HeadStatus = "tracked";
            }
            else
            {
                HeadStatus = "no head pose";
            }

            Cam.transform.localPosition = lastLocalPos;
            Cam.transform.localRotation = lastLocalRot;
        }

        // ------------------------------------------------------------------ passthrough: the real room is the background

        Color immersiveBackground = new(0.02f, 0.025f, 0.04f, 1f);
        bool passthroughBackground;

        /// <summary>the colour behind everything in immersive mode (the viewer's own background)</summary>
        public void SetImmersiveBackground(Color c)
        {
            c.a = 1f;
            immersiveBackground = c;
            if (!passthroughBackground && Cam != null) Cam.backgroundColor = c;
        }

        /// <summary>
        /// Passthrough needs a transparent camera background (alpha 0, solid colour): the headset composites the real room BEHIND the eye
        /// buffer wherever it is transparent. Immersive mode puts the opaque background back.
        /// </summary>
        public void SetPassthroughBackground(bool on)
        {
            passthroughBackground = on;
            if (Cam == null) return;
            Cam.clearFlags = CameraClearFlags.SolidColor;
            Cam.backgroundColor = on ? new Color(0f, 0f, 0f, 0f) : immersiveBackground;
        }

        // ------------------------------------------------------------------ placing the dance in the real room (passthrough)

        /// <summary>the head in real floor coordinates (the tracking floor, metres): x, z and the eye height above the floor</summary>
        public Vector3 HeadReal => transform.InverseTransformPoint(Head.position);

        /// <summary>the heading of the head on the real floor, degrees (0 = +Z of the tracking space)</summary>
        public float HeadRealYawDeg
        {
            get
            {
                Vector3 f = Quaternion.Inverse(transform.rotation) * Head.forward;
                return Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
            }
        }

        public Vector3 ToReal(Vector3 world) => transform.InverseTransformPoint(world);

        /// <summary>a floor direction in world space as a real-floor direction (no scale)</summary>
        public Vector3 DirToReal(Vector3 worldDir) => transform.InverseTransformDirection(worldDir);

        /// <summary>the rig carries the inverse of the dance's placement: the user moves, the dance (a world of its own objects) stays</summary>
        public void ApplyPlacement(DancePlacement p)
        {
            p.RigPose(out Vector3 pos, out Quaternion rot, out float k);
            Vector3 headBefore = Head.position;
            Quaternion rotBefore = transform.rotation;
            transform.SetPositionAndRotation(pos, rot);
            transform.localScale = Vector3.one * k;
            HandState.WorldScale = k;
            CarryPanels(headBefore, Head.position, transform.rotation * Quaternion.Inverse(rotBefore));
        }

        /// <summary>the rig on the floor origin, unrotated, unscaled (the lobby, immersive mode)</summary>
        public void ClearPlacement()
        {
            Vector3 headBefore = Head.position;
            Quaternion rotBefore = transform.rotation;
            transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
            transform.localScale = Vector3.one;
            HandState.WorldScale = 1f;
            CarryPanels(headBefore, Head.position, transform.rotation * Quaternion.Inverse(rotBefore));
        }

        /// <summary>
        /// The panels hang in the user's space (the Place panel, the captions, the HUD, the hand panel glide to the gaze): when the rig moves
        /// under the user to place the dance, they move with the head - the same offset from it, turned with the rig - so they stay where the
        /// user sees them (their sizes and distances in world metres stay as they are).
        /// </summary>
        static void CarryPanels(Vector3 headBefore, Vector3 headAfter, Quaternion turn)
        {
            if ((headBefore - headAfter).sqrMagnitude < 1e-10f && Quaternion.Angle(turn, Quaternion.identity) < 1e-3f) return;
            foreach (VrPanel panel in VrPanel.All)
            {
                // a world panel stays with the dance. A hand's panel is carried too: the hand stays where it is in the room while the rig
                // follows the dancers, and carrying it keeps the panel's smoothing from lagging behind the hand
                if (panel.WorldFixed) continue;
                Transform t = panel.transform;
                t.SetPositionAndRotation(headAfter + turn * (t.position - headBefore), turn * t.rotation);
            }
        }

        public float RigScale => transform.localScale.x;

        // ------------------------------------------------------------------ moving the user

        /// <summary>the yaw of the head inside the rig, degrees</summary>
        public float HeadLocalYawDeg
        {
            get
            {
                Vector3 f = Cam.transform.localRotation * Vector3.forward;
                return Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
            }
        }

        public float HeadWorldYawDeg
        {
            get
            {
                Vector3 f = Cam.transform.forward;
                return Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
            }
        }

        /// <summary>put the head (horizontally) at the point, standing on floorY and facing yawDeg; blink hides the jump</summary>
        public void PlaceHead(Vector3 headWorld, float yawDeg, float floorY, bool blinkFirst = true)
        {
            void Apply()
            {
                ViewpointMath.RigPose(headWorld, yawDeg, floorY, Cam.transform.localPosition, HeadLocalYawDeg, out Vector3 pos, out float rigYaw);
                transform.SetPositionAndRotation(pos, Quaternion.Euler(0f, rigYaw, 0f));
                Teleports++;
                Moved?.Invoke(); // the user was put somewhere else (a teleport, a viewpoint): the anchored panels come along, once
            }

            if (blinkFirst && !(Sim != null && Sim.Instant)) Blink(Apply);
            else Apply();
        }

        public void PlaceAt(Viewpoint vp, bool blinkFirst = true) => PlaceHead(vp.Head, vp.YawDeg, vp.FloorY, blinkFirst);

        /// <summary>rotate the user about their head (they stay where they are, the world turns)</summary>
        public void SnapTurn(float deg)
        {
            Vector3 pivot = Cam.transform.position;
            transform.RotateAround(pivot, Vector3.up, deg);
            Turns++;
            TotalTurnDeg += deg;
        }

        public void Blink(Action midway)
        {
            if (blink != null)
            {
                StopCoroutine(blink);
                midway?.Invoke();
                SetFade(0f);
            }

            blink = StartCoroutine(BlinkRoutine(midway));
        }

        IEnumerator BlinkRoutine(Action midway)
        {
            Blinking = true;
            for (float t = 0f; t < 0.09f; t += Time.unscaledDeltaTime)
            {
                SetFade(t / 0.09f);
                yield return null;
            }

            SetFade(1f);
            midway?.Invoke();
            yield return null;
            for (float t = 0f; t < 0.16f; t += Time.unscaledDeltaTime)
            {
                SetFade(1f - t / 0.16f);
                yield return null;
            }

            SetFade(0f);
            Blinking = false;
            blink = null;
        }

        void SetFade(float a)
        {
            if (fadeRenderer == null) return;
            fadeRenderer.enabled = a > 0.002f;
            fadeMat.SetColor(VrDraw.TintId, new Color(0f, 0f, 0.0f, Mathf.Clamp01(a)));
        }
    }

    /// <summary>materials and primitives for the VR helpers (hands, rays, reticles)</summary>
    public static class VrDraw
    {
        internal static readonly int TintId = Shader.PropertyToID("_Tint");
        static readonly int ZTestId = Shader.PropertyToID("_ZTest");
        static Shader shader;

        public static Material Material(Color colour, bool onTop = false)
        {
            shader ??= Shader.Find("HeadMovement/VrUnlit");
            Material m = new(shader) { name = "VR unlit", hideFlags = HideFlags.DontSave };
            m.SetColor(TintId, colour);
            m.SetFloat(ZTestId, onTop ? (float)UnityEngine.Rendering.CompareFunction.Always : (float)UnityEngine.Rendering.CompareFunction.LessEqual);
            m.renderQueue = 3950; // after the translucent avatars and the panels
            return m;
        }

        public static void SetColour(Material m, Color c) => m.SetColor(TintId, c);

        static Mesh sphere;

        public static Mesh Sphere
        {
            get
            {
                if (sphere != null) return sphere;
                GameObject tmp = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                sphere = tmp.GetComponent<MeshFilter>().sharedMesh;
                UnityEngine.Object.Destroy(tmp);
                return sphere;
            }
        }

        public static LineRenderer Line(Transform parent, string name, Material m, float width)
        {
            GameObject go = new(name);
            go.layer = VrStyle.Layer;
            go.transform.SetParent(parent, false);
            LineRenderer l = go.AddComponent<LineRenderer>();
            l.useWorldSpace = true;
            l.sharedMaterial = m;
            l.widthMultiplier = width;
            l.numCapVertices = 4;
            l.numCornerVertices = 2;
            l.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            l.receiveShadows = false;
            l.alignment = LineAlignment.View;
            l.sortingOrder = 31000;
            l.positionCount = 0;
            l.enabled = false;
            return l;
        }
    }
}
