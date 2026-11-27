using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Pure-math analytic kinematic solvers for K5 runtime avatar refinement (zero allocations, Burst/Quest-3 safe).
/// Preserves the 55-bone SMPL-X Transform hierarchy directly so LHM++ Gaussian splat skinning (SplatDancers at
/// execution order 31000) receives every floor-grounding and partner-contact refinement automatically.
/// </summary>
public static class SmplxRuntimeIkSolver
{
    public struct Capsule
    {
        public Vector3 A;
        public Vector3 B;
        public float Radius;
    }

    public struct TwoBoneResult
    {
        public Quaternion UpperWorldRotation;
        public Quaternion LowerWorldRotation;
        public Vector3 SolvedMid;
        public Vector3 SolvedEnd;
        public bool Clamped;
    }

    /// <summary>
    /// Exact analytic two-bone IK (hip-knee-ankle or shoulder-elbow-wrist) preserving the end effector's
    /// world orientation so foot yaw pivots and wrist roll stay natural.
    /// </summary>
    public static TwoBoneResult SolveTwoBone(
        Vector3 rootPos,
        Vector3 midPos,
        Vector3 endPos,
        Quaternion upperWorldRot,
        Quaternion lowerWorldRot,
        Vector3 targetEndPos,
        Vector3 fallbackPoleDir,
        float minBendDeg = 2.0f)
    {
        Vector3 upperVec = midPos - rootPos;
        Vector3 lowerVec = endPos - midPos;
        float la = upperVec.magnitude;
        float lb = lowerVec.magnitude;

        if (la < 1e-5f || lb < 1e-5f)
        {
            return new TwoBoneResult
            {
                UpperWorldRotation = upperWorldRot,
                LowerWorldRotation = lowerWorldRot,
                SolvedMid = midPos,
                SolvedEnd = endPos,
                Clamped = true
            };
        }

        Vector3 toTarget = targetEndPos - rootPos;
        float dist = toTarget.magnitude;
        float minDist = Mathf.Abs(la - lb) + 1e-4f;
        // Softly cap maximum extension by minBendDeg so knees/elbows never snap into singularity/hyperextension
        float cosMaxExt = Mathf.Cos(Mathf.Clamp(minBendDeg, 0.5f, 30f) * Mathf.Deg2Rad);
        float maxDist = Mathf.Sqrt(Mathf.Max(1e-6f, la * la + lb * lb + 2f * la * lb * cosMaxExt));
        maxDist = Mathf.Min(maxDist, la + lb - 1e-4f);

        bool clamped = dist > maxDist || dist < minDist;
        float c = Mathf.Clamp(dist, minDist, maxDist);
        Vector3 dir = dist > 1e-6f ? (toTarget / dist) : (endPos - rootPos).normalized;
        if (dir.sqrMagnitude < 1e-6f) dir = Vector3.down;
        Vector3 solvedEnd = rootPos + dir * c;

        // Pole vector: preserve the current bend plane whenever well-defined, else fall back to anatomical forward/back
        Vector3 pole = upperVec - Vector3.Dot(upperVec, dir) * dir;
        if (pole.sqrMagnitude < 1e-6f)
        {
            pole = fallbackPoleDir - Vector3.Dot(fallbackPoleDir, dir) * dir;
        }
        if (pole.sqrMagnitude < 1e-6f)
        {
            pole = Vector3.Cross(dir, Vector3.right);
            if (pole.sqrMagnitude < 1e-6f) pole = Vector3.Cross(dir, Vector3.forward);
        }
        pole.Normalize();

        float cosAlpha = Mathf.Clamp((la * la + c * c - lb * lb) / (2f * la * c), -1f, 1f);
        float sinAlpha = Mathf.Sqrt(Mathf.Max(0f, 1f - cosAlpha * cosAlpha));
        Vector3 solvedMid = rootPos + la * (cosAlpha * dir + sinAlpha * pole);

        Quaternion qUpper = Quaternion.FromToRotation(upperVec.normalized, (solvedMid - rootPos).normalized);
        Quaternion qLower = Quaternion.FromToRotation(lowerVec.normalized, (solvedEnd - solvedMid).normalized);

        return new TwoBoneResult
        {
            UpperWorldRotation = qUpper * upperWorldRot,
            LowerWorldRotation = qLower * lowerWorldRot,
            SolvedMid = solvedMid,
            SolvedEnd = solvedEnd,
            Clamped = clamped
        };
    }

    /// <summary>Closest point on line segment AB to point P.</summary>
    public static Vector3 ClosestPointOnSegment(Vector3 p, Vector3 a, Vector3 b)
    {
        Vector3 ab = b - a;
        float lenSq = ab.sqrMagnitude;
        if (lenSq < 1e-10f) return a;
        float t = Mathf.Clamp01(Vector3.Dot(p - a, ab) / lenSq);
        return a + t * ab;
    }

    /// <summary>
    /// Signed clearance (metres) of a point from a capsule surface (negative = penetration) and outward unit normal.
    /// </summary>
    public static float PointCapsuleSignedDistance(Vector3 p, Capsule cap, out Vector3 outwardNormal)
    {
        Vector3 closest = ClosestPointOnSegment(p, cap.A, cap.B);
        Vector3 diff = p - closest;
        float d = diff.magnitude;
        if (d > 1e-6f)
        {
            outwardNormal = diff / d;
        }
        else
        {
            Vector3 axis = (cap.B - cap.A).normalized;
            outwardNormal = Vector3.Cross(axis, Vector3.right);
            if (outwardNormal.sqrMagnitude < 1e-6f) outwardNormal = Vector3.Cross(axis, Vector3.forward);
            outwardNormal.Normalize();
        }
        return d - cap.Radius;
    }

    /// <summary>
    /// Push a hand/forearm point smoothly out of any penetrating torso/head capsules without moving the torso.
    /// When deeply embedded past the capsule centerline, biases the push direction toward <paramref name="escapeHintDir"/>
    /// (the owning dancer's elbow/shoulder side) so the arm pulls cleanly back out the near side instead of pushing
    /// through the partner's back.
    /// </summary>
    public static Vector3 ResolveHandAgainstCapsules(
        Vector3 handPos,
        IReadOnlyList<Capsule> capsules,
        float marginMeters,
        float maxPushMeters,
        out float minSignedDist,
        out bool pushed,
        Vector3 escapeHintDir = default)
    {
        minSignedDist = float.PositiveInfinity;
        pushed = false;
        Vector3 pos = handPos;
        Vector3 totalPush = Vector3.zero;
        bool hasHint = escapeHintDir.sqrMagnitude > 1e-4f;
        Vector3 hintUnit = hasHint ? escapeHintDir.normalized : Vector3.zero;

        for (int i = 0; i < capsules.Count; i++)
        {
            Capsule cap = capsules[i];
            Vector3 closest = ClosestPointOnSegment(pos, cap.A, cap.B);
            Vector3 diff = pos - closest;
            float d = diff.magnitude;
            float sd = d - cap.Radius;
            if (sd < minSignedDist) minSignedDist = sd;
            if (sd < marginMeters)
            {
                Vector3 n;
                // If deeply embedded inside the torso and the naive radial normal opposes the owner's side,
                // pull back out toward the owning dancer's side (perpendicular to the capsule spine axis).
                if (hasHint && (d < 1e-4f || Vector3.Dot(diff / Mathf.Max(d, 1e-6f), hintUnit) < 0.15f))
                {
                    Vector3 axis = (cap.B - cap.A);
                    Vector3 axisU = axis.sqrMagnitude > 1e-8f ? axis.normalized : Vector3.up;
                    Vector3 projHint = hintUnit - Vector3.Dot(hintUnit, axisU) * axisU;
                    if (projHint.sqrMagnitude > 1e-4f)
                    {
                        n = projHint.normalized;
                        // Distance needed to clear the near surface along n from current position
                        float alongN = Vector3.Dot(pos - closest, n);
                        float need = (cap.Radius + marginMeters) - alongN;
                        if (need > 0f)
                        {
                            totalPush += n * need;
                            pushed = true;
                        }
                        continue;
                    }
                }

                PointCapsuleSignedDistance(pos, cap, out n);
                float stdNeed = marginMeters - sd;
                totalPush += n * stdNeed;
                pushed = true;
            }
        }

        if (pushed)
        {
            float mag = totalPush.magnitude;
            if (mag > maxPushMeters && mag > 1e-6f)
            {
                totalPush *= (maxPushMeters / mag);
            }
            pos += totalPush;
        }

        return pos;
    }

    /// <summary>
    /// Apply two-bone IK directly to a live 3-bone Unity Transform chain (preserving end-bone world rotation).
    /// </summary>
    public static bool ApplyTwoBoneToTransforms(
        Transform upper,
        Transform lower,
        Transform end,
        Vector3 targetEndPos,
        Vector3 fallbackPoleDir,
        float weight = 1f,
        float minBendDeg = 2.5f)
    {
        if (upper == null || lower == null || end == null || weight <= 1e-4f) return false;
        weight = Mathf.Clamp01(weight);
        Vector3 blendedTarget = Vector3.Lerp(end.position, targetEndPos, weight);
        Quaternion endWorldRot = end.rotation;

        TwoBoneResult res = SolveTwoBone(
            upper.position, lower.position, end.position,
            upper.rotation, lower.rotation,
            blendedTarget, fallbackPoleDir, minBendDeg);

        upper.rotation = res.UpperWorldRotation;
        lower.rotation = res.LowerWorldRotation;
        // Preserve foot/wrist world orientation (critical for Zouk pivots & natural wrist roll)
        end.rotation = endWorldRot;
        return res.Clamped;
    }
}

/// <summary>
/// K5 Unity 6 Runtime Kinematics & Contact Polish for dual SMPL-X dancers.
///
/// Runs at [DefaultExecutionOrder(30500)] — strictly AFTER HeadMovement poses the 55-bone SmplxAvatar rig
/// and strictly BEFORE SplatDancers (31000) skins LHM++ Gaussian splats from those bones.
///
/// Capabilities:
///   1. Pivot-free floor & shoe-sole grounding (eliminates floor sinking y &lt; FloorY, gently grounds
///      near-floor stance feet with soft pelvis absorption and analytic two-bone leg IK, keeping foot yaw free).
///   2. Dual-avatar partner contact micro-polish: prevents hands/wrists from clipping into the partner's
///      torso/head capsules via analytic two-bone arm IK (torso/pelvis are NEVER pushed apart!) and subtly
///      closes visible micro-gaps during close hand-to-hand holds.
///   3. 100% idempotent (restores each avatar's base SMPL-X frame before solving) and toggleable at runtime
///      via SmplxRuntimeIk.Enabled or `unity command hm_ik`.
/// </summary>
[DefaultExecutionOrder(30500)]
public sealed class SmplxRuntimeIk : MonoBehaviour
{
    // SMPL-X joint indices
    const int J_Pelvis = 0;
    const int J_LHip = 1, J_RHip = 2;
    const int J_Spine1 = 3, J_LKnee = 4, J_RKnee = 5, J_Spine2 = 6;
    const int J_LAnkle = 7, J_RAnkle = 8, J_Spine3 = 9;
    const int J_LFoot = 10, J_RFoot = 11, J_Neck = 12, J_Head = 15;
    const int J_LShoulder = 16, J_RShoulder = 17;
    const int J_LElbow = 18, J_RElbow = 19;
    const int J_LWrist = 20, J_RWrist = 21;

    public static SmplxRuntimeIk Instance { get; private set; }

    /// <summary>Global runtime toggle (can be toggled live via hm_ik for instant BEFORE/AFTER comparison).</summary>
    public static bool Enabled { get; set; } = true;

    [Header("Floor & Shoe Grounding")]
    public bool EnableFloorGrounding = true;
    public float FloorY = 0f;
    public float ShoeSoleThickness = 0f;
    [Tooltip("Feet within this height above FloorY (and below StanceMaxSpeed) are softly grounded to y = FloorY.")]
    public float StanceGroundBandM = 0.032f;
    [Tooltip("Maximum upward/downward pelvis absorption (metres) to assist leg reach without knee pop.")]
    public float MaxPelvisDropM = 0.035f;
    public float MaxPelvisLiftM = 0.045f;
    [Tooltip("Pivot-free horizontal micro-damping on planted stance feet (0 = off, 0.55 = default).")]
    [Range(0f, 1f)] public float StanceSlipDamp = 0.50f;
    public float MaxStanceHorizontalShiftM = 0.018f;
    public float StanceMaxSpeedMps = 0.25f;

    [Header("Partner Contact & Arm Clearance")]
    public bool EnablePartnerContacts = true;
    [Tooltip("Minimum surface clearance (metres) for a hand/palm against the partner's torso/head capsules.")]
    public float HandTorsoMarginM = 0.025f;
    public float MaxHandPushM = 0.24f;
    [Tooltip("Hands closer than this (metres) during a hold receive subtle midpoint coupling.")]
    public float HandHoldThresholdM = 0.13f;
    [Range(0f, 0.5f)] public float HandHoldCoupling = 0.22f;
    public float HandHoldTargetDistM = 0.045f;

    public struct FrameTelemetry
    {
        public bool Active;
        public int Frame;
        public float PreMinSoleMm;
        public float PostMinSoleMm;
        public float PreMaxFloatStanceMm;
        public float PostMaxFloatStanceMm;
        public float PreMinHandClearanceMm;
        public float PostMinHandClearanceMm;
        public int FootFixes;
        public int HandClearanceFixes;
        public int HandHoldCouples;
    }

    public FrameTelemetry LastTelemetry { get; private set; }

    sealed class DancerState
    {
        public Role Role;
        public SmplxAvatar Avatar;
        public float LeftSoleBelowAnkleM;
        public float RightSoleBelowAnkleM;
        public float TorsoRadiusM;
        public float HeadRadiusM;
        public Vector3 LeftPalmLocal;
        public Vector3 RightPalmLocal;
        public Vector3 PrevLeftFootXZ;
        public Vector3 PrevRightFootXZ;
        public bool HasPrevFoot;
        public int LastFrame = -1;
    }

    HeadMovement viewer;
    readonly Dictionary<Role, DancerState> dancers = new();
    readonly List<SmplxRuntimeIkSolver.Capsule> capsuleBufLead = new(4);
    readonly List<SmplxRuntimeIkSolver.Capsule> capsuleBufFollow = new(4);
    readonly Vector3[] probeBuf = new Vector3[3];

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void HookAvatarsLoaded()
    {
        Instance = null;
        // Honour optional command-line flag `-hmik off|on` (useful for Quest 3 A/B review builds)
        Enabled = true;
        string[] args = Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "-hmik", StringComparison.OrdinalIgnoreCase))
            {
                string v = args[i + 1].Trim().ToLowerInvariant();
                Enabled = !(v == "off" || v == "false" || v == "0");
            }
        }
        HeadMovement.AvatarsLoaded -= OnAvatarsLoaded;
        HeadMovement.AvatarsLoaded += OnAvatarsLoaded;
    }

    static void OnAvatarsLoaded(HeadMovement hm)
    {
        if (hm == null) return;
        SmplxRuntimeIk ik = hm.GetComponent<SmplxRuntimeIk>();
        if (ik == null) ik = hm.gameObject.AddComponent<SmplxRuntimeIk>();
        ik.Bind(hm);
    }

    public void Bind(HeadMovement hm)
    {
        Instance = this;
        viewer = hm;
        dancers.Clear();
        if (hm == null || hm.Avatars == null) return;
        foreach (KeyValuePair<Role, SmplxAvatar> kv in hm.Avatars)
        {
            if (kv.Value == null) continue;
            dancers[kv.Key] = BuildDancerState(kv.Key, kv.Value);
        }
        Debug.Log($"[SmplxRuntimeIk] bound {dancers.Count} avatar(s) (enabled={Enabled}, floor={EnableFloorGrounding}, partner={EnablePartnerContacts})");
    }

    static DancerState BuildDancerState(Role role, SmplxAvatar avatar)
    {
        DancerState st = new()
        {
            Role = role,
            Avatar = avatar,
            LeftSoleBelowAnkleM = 0.085f,
            RightSoleBelowAnkleM = 0.085f,
            TorsoRadiusM = 0.115f,
            HeadRadiusM = 0.095f,
            LeftPalmLocal = new Vector3(0.065f, -0.015f, 0f),
            RightPalmLocal = new Vector3(-0.065f, -0.015f, 0f)
        };

        // Measure exact shaped sole offset below each ankle from the avatar's rest mesh (matches SMPL-X betas!)
        SkinnedMeshRenderer smr = avatar.GetComponent<SkinnedMeshRenderer>();
        if (smr != null && smr.sharedMesh != null)
        {
            Vector3[] verts = smr.sharedMesh.vertices;
            Vector3 lAnkle = avatar.RestJoint(J_LAnkle);
            Vector3 rAnkle = avatar.RestJoint(J_RAnkle);
            float lMinY = lAnkle.y, rMinY = rAnkle.y;
            bool hasL = false, hasR = false;
            for (int i = 0; i < verts.Length; i++)
            {
                Vector3 v = verts[i];
                if (v.y < lAnkle.y + 0.02f && Mathf.Abs(v.x - lAnkle.x) < 0.12f && Mathf.Abs(v.z - lAnkle.z) < 0.22f)
                {
                    if (v.y < lMinY) { lMinY = v.y; hasL = true; }
                }
                if (v.y < rAnkle.y + 0.02f && Mathf.Abs(v.x - rAnkle.x) < 0.12f && Mathf.Abs(v.z - rAnkle.z) < 0.22f)
                {
                    if (v.y < rMinY) { rMinY = v.y; hasR = true; }
                }
            }
            if (hasL) st.LeftSoleBelowAnkleM = Mathf.Clamp(lAnkle.y - lMinY, 0.04f, 0.14f);
            if (hasR) st.RightSoleBelowAnkleM = Mathf.Clamp(rAnkle.y - rMinY, 0.04f, 0.14f);
        }

        // Estimate proportional torso radius from shoulder width (chest/waist half-depth + lateral envelope)
        Vector3 ls = avatar.RestJoint(J_LShoulder);
        Vector3 rs = avatar.RestJoint(J_RShoulder);
        float shoulderW = Vector3.Distance(ls, rs);
        if (shoulderW > 0.15f)
        {
            st.TorsoRadiusM = Mathf.Clamp(shoulderW * 0.42f, 0.120f, 0.165f);
            st.HeadRadiusM = Mathf.Clamp(shoulderW * 0.28f, 0.085f, 0.120f);
        }

        return st;
    }

    static bool IsDancerVisibleInWorld(DancerState ds)
    {
        if (ds == null || ds.Avatar == null || ds.Avatar.CurrentFrame < 0) return false;
        float py = ds.Avatar.Bone(J_Pelvis).position.y;
        return float.IsFinite(py) && py > -2.0f && py < 5.0f;
    }

    void OnDestroy()
    {
        if (Instance == this) Instance = null;
    }

    void LateUpdate()
    {
        ApplyNow();
    }

    /// <summary>
    /// Idempotently restores each avatar's base SMPL-X frame and applies K5 runtime kinematics if Enabled.
    /// Safe to call explicitly from Editor screenshot/review tools before forcing SplatDancers skinning.
    /// </summary>
    public void ApplyNow()
    {
        if (viewer == null || dancers.Count == 0) return;

        // Always restore the clean base SMPL-X pose first so repeated frames/toggles are 100% idempotent
        foreach (DancerState ds in dancers.Values)
        {
            if (ds.Avatar != null && ds.Avatar.CurrentFrame >= 0)
            {
                ds.Avatar.PoseBones(ds.Avatar.CurrentFrame);
            }
        }

        FrameTelemetry tel = new()
        {
            Active = Enabled,
            Frame = viewer.CurrentFrame,
            PreMinSoleMm = float.PositiveInfinity,
            PostMinSoleMm = float.PositiveInfinity,
            PreMaxFloatStanceMm = 0f,
            PostMaxFloatStanceMm = 0f,
            PreMinHandClearanceMm = float.PositiveInfinity,
            PostMinHandClearanceMm = float.PositiveInfinity
        };

        // Measure pre-IK sole heights (skip hidden/sentinel parked dancers below -2 m)
        foreach (DancerState ds in dancers.Values)
        {
            if (!IsDancerVisibleInWorld(ds)) continue;
            float ly = SoleBottomY(ds, true) - FloorY;
            float ry = SoleBottomY(ds, false) - FloorY;
            tel.PreMinSoleMm = Mathf.Min(tel.PreMinSoleMm, Mathf.Min(ly, ry) * 1000f);
            float lower = Mathf.Min(ly, ry);
            if (lower > 0f && lower < StanceGroundBandM)
                tel.PreMaxFloatStanceMm = Mathf.Max(tel.PreMaxFloatStanceMm, lower * 1000f);
        }

        // Measure pre-IK partner hand clearance
        DancerState lead = null, follow = null;
        bool hasBoth = dancers.TryGetValue(Role.Lead, out lead) &&
                       dancers.TryGetValue(Role.Follow, out follow) &&
                       IsDancerVisibleInWorld(lead) && IsDancerVisibleInWorld(follow);
        if (hasBoth)
        {
            BuildTorsoCapsules(lead, capsuleBufLead);
            BuildTorsoCapsules(follow, capsuleBufFollow);
            tel.PreMinHandClearanceMm = MeasureMinHandClearanceMm(lead, capsuleBufFollow, follow, capsuleBufLead);
        }

        if (!Enabled)
        {
            tel.PostMinSoleMm = tel.PreMinSoleMm;
            tel.PostMaxFloatStanceMm = tel.PreMaxFloatStanceMm;
            tel.PostMinHandClearanceMm = tel.PreMinHandClearanceMm;
            LastTelemetry = tel;
            return;
        }

        // Pass 1: Pivot-Free Floor & Shoe-Sole Grounding
        if (EnableFloorGrounding)
        {
            foreach (DancerState ds in dancers.Values)
            {
                if (!IsDancerVisibleInWorld(ds)) continue;
                tel.FootFixes += ApplyFloorGrounding(ds);
            }
        }

        // Pass 2: Dual-Avatar Partner Hand Clearance & Close Hold Micro-Polish (arms only — torso never moved!)
        if (EnablePartnerContacts && hasBoth)
        {
            BuildTorsoCapsules(lead, capsuleBufLead);
            BuildTorsoCapsules(follow, capsuleBufFollow);
            ApplyPartnerContacts(lead, follow, ref tel);
        }

        // Measure post-IK metrics
        foreach (DancerState ds in dancers.Values)
        {
            if (!IsDancerVisibleInWorld(ds)) continue;
            float ly = SoleBottomY(ds, true) - FloorY;
            float ry = SoleBottomY(ds, false) - FloorY;
            tel.PostMinSoleMm = Mathf.Min(tel.PostMinSoleMm, Mathf.Min(ly, ry) * 1000f);
            float lower = Mathf.Min(ly, ry);
            if (lower > 0f && lower < StanceGroundBandM)
                tel.PostMaxFloatStanceMm = Mathf.Max(tel.PostMaxFloatStanceMm, lower * 1000f);
        }
        if (hasBoth)
        {
            BuildTorsoCapsules(lead, capsuleBufLead);
            BuildTorsoCapsules(follow, capsuleBufFollow);
            tel.PostMinHandClearanceMm = MeasureMinHandClearanceMm(lead, capsuleBufFollow, follow, capsuleBufLead);
        }

        LastTelemetry = tel;
    }

    float SoleBottomY(DancerState ds, bool isLeft)
    {
        Transform ankle = ds.Avatar.Bone(isLeft ? J_LAnkle : J_RAnkle);
        Transform toe = ds.Avatar.Bone(isLeft ? J_LFoot : J_RFoot);
        float soleOff = (isLeft ? ds.LeftSoleBelowAnkleM : ds.RightSoleBelowAnkleM) + ShoeSoleThickness;
        // Lowest point between heel (under ankle) and forefoot (under toe)
        float heelY = ankle.position.y - soleOff;
        float toeY = toe.position.y - soleOff * 0.45f;
        return Mathf.Min(heelY, toeY);
    }

    int ApplyFloorGrounding(DancerState ds)
    {
        SmplxAvatar av = ds.Avatar;
        Transform pelvis = av.Bone(J_Pelvis);
        Transform lAnkle = av.Bone(J_LAnkle);
        Transform rAnkle = av.Bone(J_RAnkle);

        float ly = SoleBottomY(ds, true) - FloorY;
        float ry = SoleBottomY(ds, false) - FloorY;
        float lower = Mathf.Min(ly, ry);

        // Compute soft pelvis vertical adjustment so legs never hyperextend when grounding
        float pelvisDeltaY = 0f;
        if (lower < 0f)
        {
            // Hard no-sink lift (partial lift via pelvis, remainder via leg IK)
            pelvisDeltaY = Mathf.Clamp(-lower * 0.70f, 0f, MaxPelvisLiftM);
        }
        else if (lower < StanceGroundBandM)
        {
            // Soft drop to seat slightly floating stance foot cleanly onto the floor
            pelvisDeltaY = -Mathf.Clamp(lower * 0.60f, 0f, MaxPelvisDropM);
        }

        if (Mathf.Abs(pelvisDeltaY) > 1e-5f)
        {
            pelvis.position += Vector3.up * pelvisDeltaY;
        }

        // Track horizontal foot motion for velocity-gated stance micro-stabilization
        bool sequential = ds.HasPrevFoot && Mathf.Abs(av.CurrentFrame - ds.LastFrame) == 1;
        Vector3 lCurXZ = new(lAnkle.position.x, 0f, lAnkle.position.z);
        Vector3 rCurXZ = new(rAnkle.position.x, 0f, rAnkle.position.z);
        float dt = Mathf.Max(Time.deltaTime, 1f / 60f);

        int fixes = 0;
        fixes += GroundOneFoot(ds, true, sequential, dt, lCurXZ, ref ds.PrevLeftFootXZ);
        fixes += GroundOneFoot(ds, false, sequential, dt, rCurXZ, ref ds.PrevRightFootXZ);

        ds.HasPrevFoot = true;
        ds.LastFrame = av.CurrentFrame;
        return fixes;
    }

    int GroundOneFoot(DancerState ds, bool isLeft, bool sequential, float dt, Vector3 curXZ, ref Vector3 prevXZ)
    {
        SmplxAvatar av = ds.Avatar;
        Transform hip = av.Bone(isLeft ? J_LHip : J_RHip);
        Transform knee = av.Bone(isLeft ? J_LKnee : J_RKnee);
        Transform ankle = av.Bone(isLeft ? J_LAnkle : J_RAnkle);

        float soleErr = SoleBottomY(ds, isLeft) - FloorY;
        float speed = sequential ? (curXZ - prevXZ).magnitude / dt : 10f;
        bool isStance = soleErr < StanceGroundBandM && speed < StanceMaxSpeedMps;

        Vector3 target = ankle.position;
        bool needsFix = false;

        // 1. Hard no-sink (always active) + gentle stance seating
        if (soleErr < 0f)
        {
            target.y -= soleErr; // lift exact sink amount so sole sits right at y = FloorY
            needsFix = true;
        }
        else if (soleErr < StanceGroundBandM)
        {
            float w = 1f - (soleErr / StanceGroundBandM);
            target.y -= soleErr * w;
            needsFix = true;
        }

        // 2. Pivot-free horizontal stance micro-damping (only when sequential & slow planted stance)
        if (isStance && sequential && StanceSlipDamp > 1e-3f)
        {
            Vector3 diffXZ = prevXZ - curXZ;
            float mag = diffXZ.magnitude;
            if (mag > 1e-5f)
            {
                float speedGate = Mathf.Clamp01((StanceMaxSpeedMps - speed) / Mathf.Max(StanceMaxSpeedMps, 1e-4f));
                Vector3 shift = diffXZ * (StanceSlipDamp * speedGate);
                if (shift.magnitude > MaxStanceHorizontalShiftM)
                {
                    shift = shift.normalized * MaxStanceHorizontalShiftM;
                }
                target.x += shift.x;
                target.z += shift.z;
                needsFix = true;
            }
        }

        if (needsFix)
        {
            // Forward knee pole fallback from hip forward axis
            Vector3 poleFallback = hip.forward;
            SmplxRuntimeIkSolver.ApplyTwoBoneToTransforms(hip, knee, ankle, target, poleFallback, 1f, 2.5f);
        }

        prevXZ = new Vector3(ankle.position.x, 0f, ankle.position.z);
        return needsFix ? 1 : 0;
    }

    static void BuildTorsoCapsules(DancerState ds, List<SmplxRuntimeIkSolver.Capsule> buf)
    {
        buf.Clear();
        SmplxAvatar av = ds.Avatar;
        Vector3 pelvis = av.Bone(J_Pelvis).position;
        Vector3 sp1 = av.Bone(J_Spine1).position;
        Vector3 sp2 = av.Bone(J_Spine2).position;
        Vector3 sp3 = av.Bone(J_Spine3).position;
        Vector3 neck = av.Bone(J_Neck).position;
        Vector3 head = av.Bone(J_Head).position;

        buf.Add(new SmplxRuntimeIkSolver.Capsule { A = pelvis, B = sp2, Radius = ds.TorsoRadiusM });
        buf.Add(new SmplxRuntimeIkSolver.Capsule { A = sp1, B = sp3, Radius = ds.TorsoRadiusM * 1.05f });
        buf.Add(new SmplxRuntimeIkSolver.Capsule { A = neck, B = head + Vector3.up * 0.08f, Radius = ds.HeadRadiusM });
    }

    static Vector3 PalmWorldPos(DancerState ds, bool isLeft)
    {
        Transform elbow = ds.Avatar.Bone(isLeft ? J_LElbow : J_RElbow);
        Transform wrist = ds.Avatar.Bone(isLeft ? J_LWrist : J_RWrist);
        Vector3 dir = wrist.position - elbow.position;
        if (dir.sqrMagnitude > 1e-6f) return wrist.position + dir.normalized * 0.085f;
        return wrist.TransformPoint(isLeft ? ds.LeftPalmLocal : ds.RightPalmLocal);
    }

    static float MeasureMinHandClearanceMm(
        DancerState lead, List<SmplxRuntimeIkSolver.Capsule> followCaps,
        DancerState follow, List<SmplxRuntimeIkSolver.Capsule> leadCaps)
    {
        float minM = float.PositiveInfinity;
        for (int s = 0; s < 2; s++)
        {
            bool isLeft = s == 0;
            Vector3 lw = lead.Avatar.Bone(isLeft ? J_LWrist : J_RWrist).position;
            Vector3 lp = PalmWorldPos(lead, isLeft);
            for (int i = 0; i < followCaps.Count; i++)
            {
                minM = Mathf.Min(minM, SmplxRuntimeIkSolver.PointCapsuleSignedDistance(lw, followCaps[i], out _));
                minM = Mathf.Min(minM, SmplxRuntimeIkSolver.PointCapsuleSignedDistance(lp, followCaps[i], out _));
            }
            Vector3 fw = follow.Avatar.Bone(isLeft ? J_LWrist : J_RWrist).position;
            Vector3 fp = PalmWorldPos(follow, isLeft);
            for (int i = 0; i < leadCaps.Count; i++)
            {
                minM = Mathf.Min(minM, SmplxRuntimeIkSolver.PointCapsuleSignedDistance(fw, leadCaps[i], out _));
                minM = Mathf.Min(minM, SmplxRuntimeIkSolver.PointCapsuleSignedDistance(fp, leadCaps[i], out _));
            }
        }
        return minM * 1000f;
    }

    void ApplyPartnerContacts(DancerState lead, DancerState follow, ref FrameTelemetry tel)
    {
        // 1. Hand-to-hand micro-coupling for close holds (Lead L <-> Follow R, Lead R <-> Follow L)
        TryCoupleHands(lead, true, follow, false, ref tel);
        TryCoupleHands(lead, false, follow, true, ref tel);

        // 2. Two-pass hand/wrist/forearm clearance against partner torso/head capsules (arms only — torso stays locked!)
        for (int pass = 0; pass < 2; pass++)
        {
            tel.HandClearanceFixes += ClearHandAgainstPartner(lead, true, follow, capsuleBufFollow);
            tel.HandClearanceFixes += ClearHandAgainstPartner(lead, false, follow, capsuleBufFollow);
            tel.HandClearanceFixes += ClearHandAgainstPartner(follow, true, lead, capsuleBufLead);
            tel.HandClearanceFixes += ClearHandAgainstPartner(follow, false, lead, capsuleBufLead);
        }
    }

    void TryCoupleHands(DancerState a, bool aLeft, DancerState b, bool bLeft, ref FrameTelemetry tel)
    {
        if (HandHoldCoupling <= 1e-4f) return;
        Vector3 pa = PalmWorldPos(a, aLeft);
        Vector3 pb = PalmWorldPos(b, bLeft);
        Vector3 diff = pb - pa;
        float dist = diff.magnitude;
        if (dist <= HandHoldTargetDistM || dist >= HandHoldThresholdM) return;

        // Smooth bell weight: strongest when close, fades to 0 at HandHoldThresholdM
        float w = (1f - (dist - HandHoldTargetDistM) / Mathf.Max(HandHoldThresholdM - HandHoldTargetDistM, 1e-4f)) * HandHoldCoupling;
        Vector3 dir = diff / dist;
        float pull = 0.5f * (dist - HandHoldTargetDistM) * w;

        MoveWristByDelta(a, aLeft, dir * pull);
        MoveWristByDelta(b, bLeft, -dir * pull);
        tel.HandHoldCouples++;
    }

    int ClearHandAgainstPartner(DancerState ds, bool isLeft, DancerState partner, List<SmplxRuntimeIkSolver.Capsule> partnerCaps)
    {
        Transform shoulder = ds.Avatar.Bone(isLeft ? J_LShoulder : J_RShoulder);
        Transform elbow = ds.Avatar.Bone(isLeft ? J_LElbow : J_RElbow);
        Transform wrist = ds.Avatar.Bone(isLeft ? J_LWrist : J_RWrist);
        Vector3 partnerMid = partner.Avatar.Bone(J_Spine2).position;
        // Escape direction points back toward the owning dancer's shoulder/elbow side (near surface!)
        Vector3 escapeHint = ((0.6f * elbow.position + 0.4f * shoulder.position) - partnerMid);

        // Check palm, wrist, and forearm midpoint (0-GC using probeBuf); apply largest required outward push
        probeBuf[0] = PalmWorldPos(ds, isLeft);
        probeBuf[1] = wrist.position;
        probeBuf[2] = Vector3.Lerp(elbow.position, wrist.position, 0.65f);
        Vector3 bestDelta = Vector3.zero;
        bool anyPushed = false;

        for (int k = 0; k < 3; k++)
        {
            Vector3 p = probeBuf[k];
            Vector3 resolved = SmplxRuntimeIkSolver.ResolveHandAgainstCapsules(
                p, partnerCaps, HandTorsoMarginM, MaxHandPushM, out _, out bool pushed, escapeHint);
            if (pushed)
            {
                Vector3 d = resolved - p;
                if (d.sqrMagnitude > bestDelta.sqrMagnitude) bestDelta = d;
                anyPushed = true;
            }
        }

        if (!anyPushed) return 0;
        MoveWristByDelta(ds, isLeft, bestDelta);
        return 1;
    }

    static void MoveWristByDelta(DancerState ds, bool isLeft, Vector3 deltaWorld)
    {
        if (deltaWorld.sqrMagnitude < 1e-10f) return;
        SmplxAvatar av = ds.Avatar;
        Transform shoulder = av.Bone(isLeft ? J_LShoulder : J_RShoulder);
        Transform elbow = av.Bone(isLeft ? J_LElbow : J_RElbow);
        Transform wrist = av.Bone(isLeft ? J_LWrist : J_RWrist);
        Vector3 poleFallback = -av.Bone(J_Spine3).forward;
        SmplxRuntimeIkSolver.ApplyTwoBoneToTransforms(
            shoulder, elbow, wrist, wrist.position + deltaWorld, poleFallback, 1f, 3.0f);
    }
}
