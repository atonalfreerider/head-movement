using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Pure-math analytic kinematic solvers &amp; anatomical joint governors for K5 runtime avatar refinement
/// (zero allocations, Quest-3 safe).
/// Preserves the 55-bone SMPL-X Transform hierarchy directly so LHM++ Gaussian splat skinning (SplatDancers at
/// execution order 31000) receives every anatomical clamp, floor-grounding, and partner-contact refinement automatically.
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
    /// Exact quaternion swing-twist decomposition: q = swing * twist, where twist rotates around
    /// <paramref name="axis"/> (unit vector) by <paramref name="twistDeg"/> in [-180, +180].
    /// Singularity-free (no Euler gimbal lock).
    /// </summary>
    public static void SwingTwistDecompose(
        Quaternion q,
        Vector3 axis,
        out Quaternion swing,
        out Quaternion twist,
        out float twistDeg)
    {
        if (axis.sqrMagnitude < 1e-8f) axis = Vector3.up;
        else axis.Normalize();

        // Canonical hemisphere (w >= 0) so angles stay in [-180, +180]
        if (q.w < 0f) q = new Quaternion(-q.x, -q.y, -q.z, -q.w);

        Vector3 r = new(q.x, q.y, q.z);
        Vector3 proj = Vector3.Dot(r, axis) * axis;
        twist = new Quaternion(proj.x, proj.y, proj.z, q.w);
        float mag = Mathf.Sqrt(twist.x * twist.x + twist.y * twist.y + twist.z * twist.z + twist.w * twist.w);
        if (mag < 1e-6f)
        {
            twist = Quaternion.identity;
        }
        else
        {
            float inv = 1f / mag;
            twist = new Quaternion(twist.x * inv, twist.y * inv, twist.z * inv, twist.w * inv);
        }

        if (twist.w < 0f) twist = new Quaternion(-twist.x, -twist.y, -twist.z, -twist.w);
        swing = q * Quaternion.Inverse(twist);
        if (swing.w < 0f) swing = new Quaternion(-swing.x, -swing.y, -swing.z, -swing.w);

        float sinHalf = Vector3.Dot(new Vector3(twist.x, twist.y, twist.z), axis);
        twistDeg = 2f * Mathf.Atan2(sinHalf, twist.w) * Mathf.Rad2Deg;
    }

    /// <summary>Wrap an angle in degrees to (-180, +180].</summary>
    public static float WrapAngleDeg(float deg)
    {
        deg %= 360f;
        if (deg > 180f) deg -= 360f;
        if (deg <= -180f) deg += 360f;
        return deg;
    }

    /// <summary>Clamp a quaternion's total rotation angle from identity to maxDeg.</summary>
    public static Quaternion ClampAngleFromIdentity(Quaternion q, float maxDeg, out bool clamped)
    {
        if (q.w < 0f) q = new Quaternion(-q.x, -q.y, -q.z, -q.w);
        float angle = 2f * Mathf.Acos(Mathf.Clamp(q.w, -1f, 1f)) * Mathf.Rad2Deg;
        if (angle <= maxDeg || angle < 1e-4f)
        {
            clamped = false;
            return q;
        }

        clamped = true;
        return Quaternion.Slerp(Quaternion.identity, q, maxDeg / angle);
    }

    /// <summary>
    /// Clamp a bone's local rotation using anatomical swing-twist bounds around <paramref name="twistAxis"/>.
    /// </summary>
    public static Quaternion ClampSwingTwist(
        Quaternion localRot,
        Vector3 twistAxis,
        float minTwistDeg,
        float maxTwistDeg,
        float maxSwingDeg,
        out bool clamped)
    {
        SwingTwistDecompose(localRot, twistAxis, out Quaternion swing, out Quaternion twist, out float twistDeg);
        float clampedTwistDeg = Mathf.Clamp(twistDeg, minTwistDeg, maxTwistDeg);
        bool twistClamped = Mathf.Abs(clampedTwistDeg - twistDeg) > 0.05f;
        Quaternion clampedSwing = ClampAngleFromIdentity(swing, maxSwingDeg, out bool swingClamped);
        clamped = twistClamped || swingClamped;
        if (!clamped) return localRot;
        Quaternion clampedTwist = Quaternion.AngleAxis(clampedTwistDeg, twistAxis.normalized);
        return clampedSwing * clampedTwist;
    }

    /// <summary>
    /// Unwrap an impossible backwards-twisted spine (common in monocular MAMMA fits where the pelvis
    /// flips ~180 deg while the spine absorbs huge counter-twist so the chest keeps facing the camera).
    /// Transfers excess axial twist beyond <paramref name="maxTotalTwistDeg"/> down into the pelvis yaw
    /// so the upper torso/shoulders keep their camera-verified facing while the pelvis untwists naturally.
    /// </summary>
    public static bool UnwrapAndClampSpine(
        ref Quaternion pelvisLocalRot,
        ref Quaternion spine1LocalRot,
        ref Quaternion spine2LocalRot,
        ref Quaternion spine3LocalRot,
        float maxVertTwistDeg = 22f,
        float maxTotalTwistDeg = 56f,
        float maxVertSwingDeg = 36f)
    {
        SwingTwistDecompose(spine1LocalRot, Vector3.up, out Quaternion sw1, out _, out float tw1);
        SwingTwistDecompose(spine2LocalRot, Vector3.up, out Quaternion sw2, out _, out float tw2);
        SwingTwistDecompose(spine3LocalRot, Vector3.up, out Quaternion sw3, out _, out float tw3);

        float totalTwist = tw1 + tw2 + tw3;
        bool changed = false;

        // If the sum of vertebral axial twists exceeds human torso ROM, transfer excess into pelvis yaw
        // so the upper chest keeps its true orientation while the pelvis untwists cleanly.
        if (Mathf.Abs(totalTwist) > maxTotalTwistDeg)
        {
            float targetTotal = Mathf.Clamp(totalTwist, -maxTotalTwistDeg, maxTotalTwistDeg);
            float excess = WrapAngleDeg(totalTwist - targetTotal);
            pelvisLocalRot = pelvisLocalRot * Quaternion.AngleAxis(excess, Vector3.up);
            tw1 = Mathf.Clamp(targetTotal * 0.30f, -maxVertTwistDeg, maxVertTwistDeg);
            tw2 = Mathf.Clamp(targetTotal * 0.35f, -maxVertTwistDeg, maxVertTwistDeg);
            tw3 = Mathf.Clamp(targetTotal * 0.35f, -maxVertTwistDeg, maxVertTwistDeg);
            changed = true;
        }
        else
        {
            float c1 = Mathf.Clamp(tw1, -maxVertTwistDeg, maxVertTwistDeg);
            float c2 = Mathf.Clamp(tw2, -maxVertTwistDeg, maxVertTwistDeg);
            float c3 = Mathf.Clamp(tw3, -maxVertTwistDeg, maxVertTwistDeg);
            if (Mathf.Abs(c1 - tw1) > 0.05f || Mathf.Abs(c2 - tw2) > 0.05f || Mathf.Abs(c3 - tw3) > 0.05f)
            {
                tw1 = c1;
                tw2 = c2;
                tw3 = c3;
                changed = true;
            }
        }

        sw1 = ClampAngleFromIdentity(sw1, maxVertSwingDeg + 2f, out bool s1c);
        sw2 = ClampAngleFromIdentity(sw2, maxVertSwingDeg, out bool s2c);
        sw3 = ClampAngleFromIdentity(sw3, maxVertSwingDeg, out bool s3c);
        if (s1c || s2c || s3c) changed = true;

        if (changed)
        {
            spine1LocalRot = sw1 * Quaternion.AngleAxis(tw1, Vector3.up);
            spine2LocalRot = sw2 * Quaternion.AngleAxis(tw2, Vector3.up);
            spine3LocalRot = sw3 * Quaternion.AngleAxis(tw3, Vector3.up);
        }

        return changed;
    }

    /// <summary>
    /// Clamp a hinge joint (elbow or knee) using rest-pose limb &amp; flexion directions (coordinate-system agnostic):
    /// allows natural flexion toward <paramref name="flexTowardDir"/> up to <paramref name="maxFlexDeg"/>,
    /// prevents backward hyperextension beyond <paramref name="maxHyperExtDeg"/>, and bounds axial twist &amp; lateral bend.
    /// </summary>
    public static Quaternion ClampHingeJoint(
        Quaternion localRot,
        Vector3 boneDirRest,
        Vector3 flexTowardDir,
        float maxFlexDeg,
        float maxHyperExtDeg,
        float maxLateralDeg,
        float maxTwistDeg,
        out bool clamped)
    {
        clamped = false;
        Vector3 b = boneDirRest.sqrMagnitude > 1e-6f ? boneDirRest.normalized : Vector3.down;
        Vector3 f = flexTowardDir - Vector3.Dot(flexTowardDir, b) * b;
        if (f.sqrMagnitude < 1e-6f) return localRot;
        f.Normalize();
        // Hinge axis: rotating b by +theta around hingeAxis moves b toward f
        Vector3 hingeAxis = Vector3.Cross(b, f);
        if (hingeAxis.sqrMagnitude < 1e-6f) return localRot;
        hingeAxis.Normalize();

        SwingTwistDecompose(localRot, b, out Quaternion swing, out _, out float twistDeg);
        float cTwist = Mathf.Clamp(twistDeg, -maxTwistDeg, maxTwistDeg);
        bool twistClamped = Mathf.Abs(cTwist - twistDeg) > 0.05f;

        // Measure where the swung bone points in the (b, f, hingeAxis) frame
        Vector3 swungB = swing * b;
        float compB = Vector3.Dot(swungB, b);
        float compF = Vector3.Dot(swungB, f);
        float compLat = Vector3.Dot(swungB, hingeAxis);

        float flexDeg = Mathf.Atan2(compF, compB) * Mathf.Rad2Deg;
        float latDeg = Mathf.Asin(Mathf.Clamp(compLat, -1f, 1f)) * Mathf.Rad2Deg;

        float cFlex = Mathf.Clamp(flexDeg, -maxHyperExtDeg, maxFlexDeg);
        float cLat = Mathf.Clamp(latDeg, -maxLateralDeg, maxLateralDeg);

        bool swingClamped = Mathf.Abs(cFlex - flexDeg) > 0.25f || Mathf.Abs(cLat - latDeg) > 0.25f;
        clamped = twistClamped || swingClamped;
        if (!clamped) return localRot;

        // Reconstruct clean anatomical swing direction
        float flexRad = cFlex * Mathf.Deg2Rad;
        float latRad = cLat * Mathf.Deg2Rad;
        float cosLat = Mathf.Cos(latRad);
        Vector3 targetB = (Mathf.Cos(flexRad) * b + Mathf.Sin(flexRad) * f) * cosLat + Mathf.Sin(latRad) * hingeAxis;
        Quaternion cleanSwing = Quaternion.FromToRotation(b, targetB.normalized);
        return cleanSwing * Quaternion.AngleAxis(cTwist, b);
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
    /// (back-surface normal when wrapped on the partner's back/shoulder, or chest-outward normal when on the front).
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
                if (hasHint && (d < 1e-4f || Vector3.Dot(diff / Mathf.Max(d, 1e-6f), hintUnit) < 0.15f))
                {
                    Vector3 axis = cap.B - cap.A;
                    Vector3 axisU = axis.sqrMagnitude > 1e-8f ? axis.normalized : Vector3.up;
                    Vector3 projHint = hintUnit - Vector3.Dot(hintUnit, axisU) * axisU;
                    if (projHint.sqrMagnitude > 1e-4f)
                    {
                        n = projHint.normalized;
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
/// K5 Unity 6 Runtime Kinematics, Anatomical Pose Governor &amp; Partner Contact Polish for dual SMPL-X dancers.
///
/// Runs at [DefaultExecutionOrder(30500)] — strictly AFTER HeadMovement poses the 55-bone SmplxAvatar rig
/// and strictly BEFORE SplatDancers (31000) skins LHM++ Gaussian splats from those bones.
///
/// Capabilities:
///   0. Anatomical Pose Governor &amp; Torso Twist-Unwrap: unwraps backwards-twisted MAMMA torsos into pelvis yaw,
///      clamps impossible spine/neck/head/elbow/knee/shoulder rotations, and limits sudden 1-frame limb teleports
///      while preserving authentic fast Zouk turns, cambrés, and head movement.
///   1. Pivot-free floor &amp; shoe-sole grounding (eliminates floor sinking y &lt; FloorY, gently grounds
///      near-floor stance feet with soft pelvis absorption and analytic two-bone leg IK, keeping foot yaw free).
///   2. Back/shoulder-aware dual-avatar partner contact polish: hands on the partner's back/shoulder always stay
///      smoothly seated on the outer back/scapula surface (never shoved forward between the dancers' chests!),
///      with temporal smoothing so arm corrections never pop or jitter.
///   3. 100% idempotent on static frames and toggleable at runtime via SmplxRuntimeIk.Enabled or `-hmik on|off`.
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
    const int BodyJointCount = 22;

    public static SmplxRuntimeIk Instance { get; private set; }

    /// <summary>Global runtime toggle (can be toggled live via hm_ik for instant BEFORE/AFTER comparison).</summary>
    public static bool Enabled { get; set; } = true;

    [Header("Anatomical Governor & Twist Repair")]
    public bool EnableAnatomicalGovernor = true;
    public float MaxSpineVertTwistDeg = 22f;
    public float MaxSpineTotalTwistDeg = 56f;
    public float MaxSpineVertSwingDeg = 36f;
    public float MaxNeckTwistDeg = 58f;
    public float MaxNeckSwingDeg = 52f;
    public float MaxHeadTwistDeg = 35f;
    public float MaxHeadSwingDeg = 40f;
    public float MaxShoulderAngleDeg = 155f;
    public bool EnableSlewRateGovernor = true;

    [Header("Floor & Shoe Grounding")]
    public bool EnableFloorGrounding = true;
    public float FloorY = 0f;
    public float ShoeSoleThickness = 0f;
    [Tooltip("Feet within this height above FloorY (and below StanceMaxSpeed) are softly grounded to y = FloorY.")]
    public float StanceGroundBandM = 0.032f;
    [Tooltip("Maximum upward/downward pelvis absorption (metres) to assist leg reach without knee pop or height drift.")]
    public float MaxPelvisDropM = 0.025f;
    public float MaxPelvisLiftM = 0.025f;
    [Tooltip("Pivot-free horizontal micro-damping on planted stance feet (0 = off, 0.50 = default).")]
    [Range(0f, 1f)] public float StanceSlipDamp = 0.50f;
    public float MaxStanceHorizontalShiftM = 0.018f;
    public float StanceMaxSpeedMps = 0.25f;

    [Header("Partner Contact & Arm Clearance")]
    public bool EnablePartnerContacts = true;
    [Tooltip("Minimum surface clearance (metres) for a hand/palm against the partner's torso/head capsules.")]
    public float HandTorsoMarginM = 0.018f;
    [Tooltip("Maximum single-frame hand push (metres) so IK never yanks a limb across a torso.")]
    public float MaxHandPushM = 0.14f;
    [Tooltip("Temporal smoothing factor for sequential hand clearance deltas (0.38 = smooth, 1.0 = instant).")]
    [Range(0.1f, 1f)] public float HandPushSmoothAlpha = 0.38f;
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
        public int AnatomicalFixes;
        public int SlewClamps;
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
        public Vector3 RestChestForward;
        public Vector3 RestLeftForearmDir;
        public Vector3 RestRightForearmDir;
        public Vector3 RestLeftShinDir;
        public Vector3 RestRightShinDir;
        public Vector3 LeftPalmLocal;
        public Vector3 RightPalmLocal;
        public Vector3 PrevLeftFootXZ;
        public Vector3 PrevRightFootXZ;
        public bool HasPrevFoot;
        public int LastFrame = -1;
        public readonly Quaternion[] PrevLocalRot = new Quaternion[BodyJointCount];
        public bool HasPrevAnat;
        public int LastAnatFrame = -1;
        public Vector3 PrevLeftHandDelta;
        public Vector3 PrevRightHandDelta;
        public Vector3 PrevRightShoulderTarget;
        public bool HasShoulderAnchor;
        public int LastPartnerFrame = -1;
    }

    HeadMovement viewer;
    readonly Dictionary<Role, DancerState> dancers = new();
    readonly List<SmplxRuntimeIkSolver.Capsule> capsuleBufLead = new(4);
    readonly List<SmplxRuntimeIkSolver.Capsule> capsuleBufFollow = new(4);
    readonly Vector3[] probeBuf = new Vector3[3];
    readonly Vector3[] smpl24Buf = new Vector3[24];
    static readonly int[] Smpl24FromSmplx =
    {
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11,
        12, 13, 14, 15, 16, 17, 18, 19, 20, 21,
        28, 43
    };

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void HookAvatarsLoaded()
    {
        Instance = null;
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
        Debug.Log($"[SmplxRuntimeIk] bound {dancers.Count} avatar(s) (enabled={Enabled}, anat={EnableAnatomicalGovernor}, floor={EnableFloorGrounding}, partner={EnablePartnerContacts})");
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
            RestChestForward = Vector3.forward,
            RestLeftForearmDir = Vector3.right,
            RestRightForearmDir = Vector3.left,
            RestLeftShinDir = Vector3.down,
            RestRightShinDir = Vector3.down,
            LeftPalmLocal = new Vector3(0.065f, -0.015f, 0f),
            RightPalmLocal = new Vector3(-0.065f, -0.015f, 0f)
        };

        // Derive coordinate-system-agnostic rest directions directly from shaped SMPL-X rest joints
        Vector3 lFootDir = avatar.RestJoint(J_LFoot) - avatar.RestJoint(J_LAnkle);
        Vector3 rFootDir = avatar.RestJoint(J_RFoot) - avatar.RestJoint(J_RAnkle);
        Vector3 avgFoot = (lFootDir + rFootDir) * 0.5f;
        avgFoot.y = 0f;
        if (avgFoot.sqrMagnitude > 1e-5f) st.RestChestForward = avgFoot.normalized;

        Vector3 lFore = avatar.RestJoint(J_LWrist) - avatar.RestJoint(J_LElbow);
        Vector3 rFore = avatar.RestJoint(J_RWrist) - avatar.RestJoint(J_RElbow);
        if (lFore.sqrMagnitude > 1e-5f) st.RestLeftForearmDir = lFore.normalized;
        if (rFore.sqrMagnitude > 1e-5f) st.RestRightForearmDir = rFore.normalized;

        Vector3 lShin = avatar.RestJoint(J_LAnkle) - avatar.RestJoint(J_LKnee);
        Vector3 rShin = avatar.RestJoint(J_RAnkle) - avatar.RestJoint(J_RKnee);
        if (lShin.sqrMagnitude > 1e-5f) st.RestLeftShinDir = lShin.normalized;
        if (rShin.sqrMagnitude > 1e-5f) st.RestRightShinDir = rShin.normalized;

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
            st.TorsoRadiusM = Mathf.Clamp(shoulderW * 0.36f, 0.105f, 0.145f);
            st.HeadRadiusM = Mathf.Clamp(shoulderW * 0.26f, 0.085f, 0.115f);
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
            // Even with IK off, keep the glowing skeleton locked to the Gaussian splat's exact 10-beta posed joints
            SyncSkeletonsToSplatTruth();
            return;
        }

        // Pass 0: Anatomical Pose Governor (torso twist-unwrap, ROM clamps, and sequential slew-rate governor)
        if (EnableAnatomicalGovernor)
        {
            foreach (DancerState ds in dancers.Values)
            {
                if (!IsDancerVisibleInWorld(ds)) continue;
                ApplyAnatomicalGovernor(ds, ref tel);
            }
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

        // Pass 2: Back/Shoulder-Aware Partner Hand Clearance & Close Hold Micro-Polish (arms only — torso never moved!)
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

        // Enforce strict 1:1 scale invariant (pose correction NEVER rescales avatars or bones)
        foreach (DancerState ds in dancers.Values)
        {
            if (ds.Avatar == null) continue;
            if (ds.Avatar.transform.localScale != Vector3.one) ds.Avatar.transform.localScale = Vector3.one;
            Transform pelvis = ds.Avatar.Bone(J_Pelvis);
            if (pelvis != null && pelvis.localScale != Vector3.one) pelvis.localScale = Vector3.one;
        }

        // Sync Dancer skeleton lines directly to the Gaussian splat's exact posed joints (single source of truth)
        SyncSkeletonsToSplatTruth();

        LastTelemetry = tel;
    }

    /// <summary>
    /// Updates Lead &amp; Follow skeleton lines (Dancer) from the Gaussian splat avatar's exact posed joints
    /// (falling back to SmplxAvatar bones when a capture has no splat avatar). Guarantees 0.00 mm disjoint
    /// between the Gaussian splat and the skeleton across every leg, arm, and spine bone.
    /// </summary>
    void SyncSkeletonsToSplatTruth()
    {
        if (viewer == null) return;
        foreach (DancerState ds in dancers.Values)
        {
            if (!IsDancerVisibleInWorld(ds)) continue;
            Dancer dancer = ds.Role == Role.Lead ? viewer.LeadDancer : viewer.FollowDancer;
            if (dancer == null) continue;

            bool got = false;
#if UNITY_EDITOR || UNITY_STANDALONE_WIN || UNITY_STANDALONE_LINUX || UNITY_ANDROID
            HmSplats.SkinnedSplatAvatar splat = SplatDancers.SplatOf(ds.Role);
            if (splat != null && splat.TryGetPosedSmpl24World(smpl24Buf))
            {
                got = true;
            }
#endif
            if (!got)
            {
                for (int i = 0; i < 24; i++)
                {
                    smpl24Buf[i] = ds.Avatar.Bone(Smpl24FromSmplx[i]).position;
                }
                got = true;
            }

            if (got) dancer.SyncFromWorldJoints(smpl24Buf);
        }
    }

    void ApplyAnatomicalGovernor(DancerState ds, ref FrameTelemetry tel)
    {
        SmplxAvatar av = ds.Avatar;
        int curFrame = av.CurrentFrame;
        int fixes = 0;

        // 1. Spine twist unwrap (fixes backwards-twisted MAMMA intros while keeping upper chest facing true direction)
        Transform pelvis = av.Bone(J_Pelvis);
        Transform sp1 = av.Bone(J_Spine1);
        Transform sp2 = av.Bone(J_Spine2);
        Transform sp3 = av.Bone(J_Spine3);

        Quaternion qPelvis = pelvis.localRotation;
        Quaternion qS1 = sp1.localRotation;
        Quaternion qS2 = sp2.localRotation;
        Quaternion qS3 = sp3.localRotation;
        if (SmplxRuntimeIkSolver.UnwrapAndClampSpine(
                ref qPelvis, ref qS1, ref qS2, ref qS3,
                MaxSpineVertTwistDeg, MaxSpineTotalTwistDeg, MaxSpineVertSwingDeg))
        {
            pelvis.localRotation = qPelvis;
            sp1.localRotation = qS1;
            sp2.localRotation = qS2;
            sp3.localRotation = qS3;
            fixes++;
        }

        // 2. Neck & Head ROM clamp (prevents 180-deg owl neck while keeping full Zouk head movement)
        Transform neck = av.Bone(J_Neck);
        Quaternion qNeck = SmplxRuntimeIkSolver.ClampSwingTwist(
            neck.localRotation, Vector3.up, -MaxNeckTwistDeg, MaxNeckTwistDeg, MaxNeckSwingDeg, out bool neckClamped);
        if (neckClamped) { neck.localRotation = qNeck; fixes++; }

        Transform head = av.Bone(J_Head);
        Quaternion qHead = SmplxRuntimeIkSolver.ClampSwingTwist(
            head.localRotation, Vector3.up, -MaxHeadTwistDeg, MaxHeadTwistDeg, MaxHeadSwingDeg, out bool headClamped);
        if (headClamped) { head.localRotation = qHead; fixes++; }

        // 3. Elbows & Knees anatomical hinge clamps (zero backward hyperextension)
        Transform lElbow = av.Bone(J_LElbow);
        Quaternion qLE = SmplxRuntimeIkSolver.ClampHingeJoint(
            lElbow.localRotation, ds.RestLeftForearmDir, ds.RestChestForward, 152f, 8f, 20f, 95f, out bool leClamped);
        if (leClamped) { lElbow.localRotation = qLE; fixes++; }

        Transform rElbow = av.Bone(J_RElbow);
        Quaternion qRE = SmplxRuntimeIkSolver.ClampHingeJoint(
            rElbow.localRotation, ds.RestRightForearmDir, ds.RestChestForward, 152f, 8f, 20f, 95f, out bool reClamped);
        if (reClamped) { rElbow.localRotation = qRE; fixes++; }

        // Knees flex backward (opposite RestChestForward)
        Vector3 kneeFlexDir = -ds.RestChestForward;
        Transform lKnee = av.Bone(J_LKnee);
        Quaternion qLK = SmplxRuntimeIkSolver.ClampHingeJoint(
            lKnee.localRotation, ds.RestLeftShinDir, kneeFlexDir, 155f, 6f, 14f, 20f, out bool lkClamped);
        if (lkClamped) { lKnee.localRotation = qLK; fixes++; }

        Transform rKnee = av.Bone(J_RKnee);
        Quaternion qRK = SmplxRuntimeIkSolver.ClampHingeJoint(
            rKnee.localRotation, ds.RestRightShinDir, kneeFlexDir, 155f, 6f, 14f, 20f, out bool rkClamped);
        if (rkClamped) { rKnee.localRotation = qRK; fixes++; }

        // 4. Shoulder cone guard (prevents inverted-socket 180-deg flips)
        Transform lSh = av.Bone(J_LShoulder);
        Quaternion qLS = SmplxRuntimeIkSolver.ClampAngleFromIdentity(lSh.localRotation, MaxShoulderAngleDeg, out bool lsClamped);
        if (lsClamped) { lSh.localRotation = qLS; fixes++; }

        Transform rSh = av.Bone(J_RShoulder);
        Quaternion qRS = SmplxRuntimeIkSolver.ClampAngleFromIdentity(rSh.localRotation, MaxShoulderAngleDeg, out bool rsClamped);
        if (rsClamped) { rSh.localRotation = qRS; fixes++; }

        tel.AnatomicalFixes += fixes;

        // 5. Sequential angular-velocity / slew-rate governor (blocks impossible 1-frame limb teleports)
        if (!EnableSlewRateGovernor)
        {
            ds.HasPrevAnat = false;
            return;
        }

        int frameDelta = curFrame - ds.LastAnatFrame;
        if (ds.HasPrevAnat && frameDelta == 0)
        {
            // Repeated pose on the exact same frame (paused / static review): keep exact deterministic result
            return;
        }

        bool sequential = ds.HasPrevAnat && Mathf.Abs(frameDelta) == 1;
        if (sequential)
        {
            for (int j = 0; j < BodyJointCount; j++)
            {
                float maxStepDeg = MaxSlewDegPerFrame(j);
                if (maxStepDeg >= 180f) continue;
                Transform b = av.Bone(j);
                Quaternion cur = b.localRotation;
                Quaternion prev = ds.PrevLocalRot[j];
                float ang = Quaternion.Angle(prev, cur);
                if (ang > maxStepDeg)
                {
                    b.localRotation = Quaternion.RotateTowards(prev, cur, maxStepDeg);
                    tel.SlewClamps++;
                }
            }
        }

        for (int j = 0; j < BodyJointCount; j++)
        {
            ds.PrevLocalRot[j] = av.Bone(j).localRotation;
        }
        ds.HasPrevAnat = true;
        ds.LastAnatFrame = curFrame;
    }

    static float MaxSlewDegPerFrame(int joint) => joint switch
    {
        J_Pelvis => 58f, // allows fast Zouk spins (>1700 deg/s), blocks instant 180-deg flips
        J_Spine1 or J_Spine2 or J_Spine3 => 24f,
        J_Neck or J_Head => 32f,
        J_LShoulder or J_RShoulder or J_LElbow or J_RElbow => 36f,
        J_LWrist or J_RWrist => 46f,
        J_LHip or J_RHip or J_LKnee or J_RKnee => 34f,
        _ => 180f
    };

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
            pelvisDeltaY = Mathf.Clamp(-lower * 0.70f, 0f, MaxPelvisLiftM);
        }
        else if (lower < StanceGroundBandM)
        {
            pelvisDeltaY = -Mathf.Clamp(lower * 0.60f, 0f, MaxPelvisDropM);
        }

        if (Mathf.Abs(pelvisDeltaY) > 1e-5f)
        {
            pelvis.position += Vector3.up * pelvisDeltaY;
        }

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

        if (soleErr < 0f)
        {
            target.y -= soleErr;
            needsFix = true;
        }
        else if (soleErr < StanceGroundBandM)
        {
            float w = 1f - (soleErr / StanceGroundBandM);
            target.y -= soleErr * w;
            needsFix = true;
        }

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
            Vector3 poleFallback = hip.rotation * ds.RestChestForward;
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
        buf.Add(new SmplxRuntimeIkSolver.Capsule { A = sp1, B = sp3, Radius = ds.TorsoRadiusM * 1.04f });
        buf.Add(new SmplxRuntimeIkSolver.Capsule { A = neck, B = head + Vector3.up * 0.08f, Radius = ds.HeadRadiusM });
    }

    static Vector3 ChestForwardWorld(DancerState ds)
    {
        Vector3 f = ds.Avatar.Bone(J_Spine3).rotation * ds.RestChestForward;
        return f.sqrMagnitude > 1e-6f ? f.normalized : Vector3.forward;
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

        // 2. Back/shoulder-aware hand/wrist/forearm clearance against partner torso/head capsules
        //    (Single smooth pass + temporal smoothing prevents back-arm oscillation/chest popping!)
        tel.HandClearanceFixes += ClearHandAgainstPartner(lead, true, follow, capsuleBufFollow);
        tel.HandClearanceFixes += ClearHandAgainstPartner(lead, false, follow, capsuleBufFollow);
        tel.HandClearanceFixes += ClearHandAgainstPartner(follow, true, lead, capsuleBufLead);
        tel.HandClearanceFixes += ClearHandAgainstPartner(follow, false, lead, capsuleBufLead);

        lead.LastPartnerFrame = lead.Avatar.CurrentFrame;
        follow.LastPartnerFrame = follow.Avatar.CurrentFrame;
    }

    void TryCoupleHands(DancerState a, bool aLeft, DancerState b, bool bLeft, ref FrameTelemetry tel)
    {
        if (HandHoldCoupling <= 1e-4f) return;
        Vector3 pa = PalmWorldPos(a, aLeft);
        Vector3 pb = PalmWorldPos(b, bLeft);
        Vector3 diff = pb - pa;
        float dist = diff.magnitude;
        if (dist <= HandHoldTargetDistM || dist >= HandHoldThresholdM) return;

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
        Vector3 palm = PalmWorldPos(ds, isLeft);

        Vector3 partnerSp1 = partner.Avatar.Bone(J_Spine1).position;
        Vector3 partnerMid = partner.Avatar.Bone(J_Spine2).position;
        Vector3 partnerSp3 = partner.Avatar.Bone(J_Spine3).position;
        Vector3 partnerChestFwd = ChestForwardWorld(partner);
        Vector3 partnerBack = -partnerChestFwd;

        // Determine whether this hand is wrapped onto the partner's BACK / SHOULDER side (close Zouk embrace).
        // CRITICAL: A hand on the partner's back/scapula MUST always clear OUTWARD along the partner's back,
        // NEVER forward into the chest gap between the two dancers!
        Vector3 relPalm = palm - partnerMid;
        float backDot = relPalm.sqrMagnitude > 1e-6f ? Vector3.Dot(relPalm.normalized, partnerBack) : 0f;
        Vector3 relElbow = elbow.position - partnerMid;
        float elbowBackDot = relElbow.sqrMagnitude > 1e-6f ? Vector3.Dot(relElbow.normalized, partnerBack) : 0f;
        bool inBackZoneY = palm.y >= partnerSp1.y - 0.10f && palm.y <= partnerSp3.y + 0.25f;
        bool isLeaderRightCloseEmbrace = ds.Role == Role.Lead && !isLeft &&
                                         Vector3.Distance(ds.Avatar.Bone(J_Spine2).position, partnerMid) < 0.72f &&
                                         inBackZoneY && (backDot > -0.25f || elbowBackDot > -0.25f);
        bool onPartnerBack = (inBackZoneY && backDot > -0.10f) || isLeaderRightCloseEmbrace;

        Vector3 escapeHint;
        if (onPartnerBack)
        {
            // Clear cleanly off the partner's outer back/scapula surface (never forward between their chests!)
            Vector3 partnerLat = partner.Avatar.Bone(J_LShoulder).position - partner.Avatar.Bone(J_RShoulder).position;
            if (partnerLat.sqrMagnitude > 1e-6f) partnerLat.Normalize();
            float latSign = Mathf.Sign(Vector3.Dot(palm - partnerMid, partnerLat));
            escapeHint = (partnerBack * 0.85f + partnerLat * (0.25f * latSign)).normalized;
        }
        else
        {
            // Front/side contact: clear outward along partner chest front blended with owning arm side
            Vector3 armSide = (0.6f * elbow.position + 0.4f * shoulder.position) - partnerMid;
            if (armSide.sqrMagnitude > 1e-6f) armSide.Normalize();
            escapeHint = (partnerChestFwd * 0.55f + armSide * 0.45f);
        }

        // Check palm, wrist, and forearm midpoint (0-GC using probeBuf)
        probeBuf[0] = palm;
        probeBuf[1] = wrist.position;
        probeBuf[2] = Vector3.Lerp(elbow.position, wrist.position, 0.65f);
        Vector3 rawDelta = Vector3.zero;
        bool anyPushed = false;

        for (int k = 0; k < 3; k++)
        {
            Vector3 p = probeBuf[k];
            Vector3 resolved = SmplxRuntimeIkSolver.ResolveHandAgainstCapsules(
                p, partnerCaps, HandTorsoMarginM, MaxHandPushM, out _, out bool pushed, escapeHint);
            if (pushed)
            {
                Vector3 d = resolved - p;
                if (d.sqrMagnitude > rawDelta.sqrMagnitude) rawDelta = d;
                anyPushed = true;
            }
        }

        // Subtle shoulder-contact stabilization for leader's right hand resting on follower's upper back/shoulder
        if (isLeaderRightCloseEmbrace)
        {
            Vector3 followLShoulder = partner.Avatar.Bone(J_LShoulder).position;
            Vector3 shoulderContactAnchor = followLShoulder + partnerBack * (partner.TorsoRadiusM * 0.55f) - Vector3.up * 0.04f;
            float distToShoulder = Vector3.Distance(palm + rawDelta, shoulderContactAnchor);
            if (distToShoulder < 0.22f)
            {
                // Keep hand resting steadily near her outer back/shoulder without drifting into the chest gap
                float backAlong = Vector3.Dot((palm + rawDelta) - partnerSp3, partnerBack);
                if (backAlong < partner.TorsoRadiusM * 0.70f)
                {
                    float nudge = Mathf.Clamp((partner.TorsoRadiusM * 0.70f) - backAlong, 0f, 0.08f);
                    rawDelta += partnerBack * nudge;
                    anyPushed = true;
                }
            }
        }

        // Temporal smoothing on sequential frames so IK hand deltas glide smoothly with zero sudden pops
        bool sequential = ds.LastPartnerFrame >= 0 && Mathf.Abs(ds.Avatar.CurrentFrame - ds.LastPartnerFrame) == 1;
        ref Vector3 prevDelta = ref (isLeft ? ref ds.PrevLeftHandDelta : ref ds.PrevRightHandDelta);
        Vector3 applyDelta;
        if (sequential)
        {
            applyDelta = Vector3.Lerp(prevDelta, rawDelta, HandPushSmoothAlpha);
            if (applyDelta.sqrMagnitude < 1e-7f) applyDelta = Vector3.zero;
        }
        else
        {
            applyDelta = rawDelta;
        }
        prevDelta = applyDelta;

        if (!anyPushed && applyDelta.sqrMagnitude < 1e-7f) return 0;
        MoveWristByDelta(ds, isLeft, applyDelta);
        return anyPushed ? 1 : 0;
    }

    static void MoveWristByDelta(DancerState ds, bool isLeft, Vector3 deltaWorld)
    {
        if (deltaWorld.sqrMagnitude < 1e-10f) return;
        SmplxAvatar av = ds.Avatar;
        Transform shoulder = av.Bone(isLeft ? J_LShoulder : J_RShoulder);
        Transform elbow = av.Bone(isLeft ? J_LElbow : J_RElbow);
        Transform wrist = av.Bone(isLeft ? J_LWrist : J_RWrist);
        Vector3 poleFallback = -ChestForwardWorld(ds);
        SmplxRuntimeIkSolver.ApplyTwoBoneToTransforms(
            shoulder, elbow, wrist, wrist.position + deltaWorld, poleFallback, 1f, 3.0f);
    }
}
