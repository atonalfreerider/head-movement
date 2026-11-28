using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

public class SmplxRuntimeIkTests
{
    [Test]
    public void TwoBoneIk_ReachesTargetAndPreservesBoneLengthsAndAnkleOrientation()
    {
        GameObject root = new("Hip");
        GameObject mid = new("Knee");
        GameObject end = new("Ankle");
        mid.transform.SetParent(root.transform, false);
        end.transform.SetParent(mid.transform, false);

        root.transform.position = new Vector3(0f, 0.90f, 0f);
        mid.transform.position = new Vector3(0f, 0.47f, 0.04f);
        end.transform.position = new Vector3(0f, 0.05f, 0.00f);
        Quaternion initialAnkleWorldRot = Quaternion.Euler(10f, 42f, -5f);
        end.transform.rotation = initialAnkleWorldRot;

        float la0 = Vector3.Distance(root.transform.position, mid.transform.position);
        float lb0 = Vector3.Distance(mid.transform.position, end.transform.position);

        // Lift sunk foot up by 35 mm and shift slightly forward
        Vector3 target = end.transform.position + new Vector3(0.01f, 0.035f, 0.015f);
        bool clamped = SmplxRuntimeIkSolver.ApplyTwoBoneToTransforms(
            root.transform, mid.transform, end.transform, target, Vector3.forward, 1f, 2.5f);

        Assert.IsFalse(clamped);
        Assert.Less(Vector3.Distance(end.transform.position, target), 1e-3f, "ankle should reach lifted target");
        Assert.AreEqual(la0, Vector3.Distance(root.transform.position, mid.transform.position), 1e-4f, "upper bone length preserved");
        Assert.AreEqual(lb0, Vector3.Distance(mid.transform.position, end.transform.position), 1e-4f, "lower bone length preserved");
        // Critical for Brazilian Zouk pivots: foot/ankle world orientation must remain untouched!
        Assert.Less(Quaternion.Angle(end.transform.rotation, initialAnkleWorldRot), 0.05f, "ankle world orientation preserved");

        Object.DestroyImmediate(root);
    }

    [Test]
    public void TwoBoneIk_ClampsUnreachableTargetWithoutNaNOrHyperextension()
    {
        Vector3 root = new(0f, 0.90f, 0f);
        Vector3 mid = new(0f, 0.45f, 0.05f);
        Vector3 end = new(0f, 0.02f, 0f);
        Vector3 farTarget = new(0f, -1.5f, 0f); // way beyond leg length

        var res = SmplxRuntimeIkSolver.SolveTwoBone(
            root, mid, end, Quaternion.identity, Quaternion.identity, farTarget, Vector3.forward, minBendDeg: 3f);

        Assert.IsTrue(res.Clamped);
        Assert.IsTrue(float.IsFinite(res.SolvedEnd.x) && float.IsFinite(res.SolvedEnd.y) && float.IsFinite(res.SolvedEnd.z));
        // Must retain at least ~3 deg knee bend (never snap straight into hyperextension)
        Vector3 u = (res.SolvedMid - root).normalized;
        Vector3 l = (res.SolvedEnd - res.SolvedMid).normalized;
        float bendDeg = Vector3.Angle(u, l);
        Assert.GreaterOrEqual(bendDeg, 2.5f);
    }

    [Test]
    public void HandAgainstPartnerTorsoCapsule_ResolvesPenetrationWithoutMovingTorso()
    {
        var caps = new List<SmplxRuntimeIkSolver.Capsule>
        {
            new() { A = new Vector3(0f, 0.95f, 0f), B = new Vector3(0f, 1.45f, 0f), Radius = 0.12f }
        };

        // Hand embedded 60 mm deep inside partner's torso at (+0.06, 1.20, 0)
        Vector3 penetratingHand = new(0.06f, 1.20f, 0f);
        Vector3 resolved = SmplxRuntimeIkSolver.ResolveHandAgainstCapsules(
            penetratingHand, caps, marginMeters: 0.018f, maxPushMeters: 0.12f,
            out float preSigned, out bool pushed);

        Assert.IsTrue(pushed);
        Assert.AreEqual(-0.06f, preSigned, 1e-4f);
        float postSigned = SmplxRuntimeIkSolver.PointCapsuleSignedDistance(resolved, caps[0], out _);
        Assert.GreaterOrEqual(postSigned, 0.017f, "hand pushed cleanly outside torso + margin");
        Assert.Greater(resolved.x, penetratingHand.x, "push direction is strictly outward along normal");
    }

    [Test]
    public void DeeplyEmbeddedHand_PullsOutTowardOwnerSideNotThroughBack()
    {
        var caps = new List<SmplxRuntimeIkSolver.Capsule>
        {
            new() { A = new Vector3(0f, 0.95f, 0f), B = new Vector3(0f, 1.45f, 0f), Radius = 0.14f }
        };
        // Hand passed 30 mm PAST partner spine centerline to (-0.03, 1.20, 0), while owner stands at +X!
        Vector3 deepHand = new(-0.03f, 1.20f, 0f);
        Vector3 ownerSideHint = new(1f, 0f, 0f);
        Vector3 resolved = SmplxRuntimeIkSolver.ResolveHandAgainstCapsules(
            deepHand, caps, marginMeters: 0.025f, maxPushMeters: 0.24f,
            out _, out bool pushed, ownerSideHint);

        Assert.IsTrue(pushed);
        Assert.Greater(resolved.x, 0.15f, "must pull back out the owner's +X near surface, never out the -X back");
    }

    [Test]
    public void HandOutsidePartnerTorsoCapsule_IsUntouched()
    {
        var caps = new List<SmplxRuntimeIkSolver.Capsule>
        {
            new() { A = new Vector3(0f, 0.95f, 0f), B = new Vector3(0f, 1.45f, 0f), Radius = 0.12f }
        };
        Vector3 clearHand = new(0.22f, 1.20f, 0f);
        Vector3 resolved = SmplxRuntimeIkSolver.ResolveHandAgainstCapsules(
            clearHand, caps, marginMeters: 0.018f, maxPushMeters: 0.12f,
            out float preSigned, out bool pushed);

        Assert.IsFalse(pushed);
        Assert.Greater(preSigned, 0.09f);
        Assert.Less(Vector3.Distance(clearHand, resolved), 1e-6f);
    }

    [Test]
    public void BackwardsTwistedSpine_UnwrapsIntoPelvisPreservingChestFacing()
    {
        // Simulate a monocular intro failure: pelvis rotated ~170 deg wrong, spine twisted -175 deg to compensate
        Quaternion pelvis = Quaternion.Euler(0f, 170f, 0f);
        Quaternion s1 = Quaternion.Euler(0f, -65f, 0f);
        Quaternion s2 = Quaternion.Euler(0f, -60f, 0f);
        Quaternion s3 = Quaternion.Euler(0f, -50f, 0f);

        Quaternion chestBefore = pelvis * s1 * s2 * s3;
        Vector3 chestFwdBefore = chestBefore * Vector3.forward;

        bool changed = SmplxRuntimeIkSolver.UnwrapAndClampSpine(
            ref pelvis, ref s1, ref s2, ref s3,
            maxVertTwistDeg: 22f, maxTotalTwistDeg: 56f, maxVertSwingDeg: 36f);

        Assert.IsTrue(changed, "Impossible -175 deg spinal twist must be unwrapped");

        SmplxRuntimeIkSolver.SwingTwistDecompose(s1, Vector3.up, out _, out _, out float t1);
        SmplxRuntimeIkSolver.SwingTwistDecompose(s2, Vector3.up, out _, out _, out float t2);
        SmplxRuntimeIkSolver.SwingTwistDecompose(s3, Vector3.up, out _, out _, out float t3);
        Assert.LessOrEqual(Mathf.Abs(t1 + t2 + t3), 56.5f, $"Total spine twist must be <= 56 deg, got {t1 + t2 + t3:0.1}");

        // Upper chest world facing must stay aligned with its original camera-verified direction
        Quaternion chestAfter = pelvis * s1 * s2 * s3;
        Vector3 chestFwdAfter = chestAfter * Vector3.forward;
        Assert.Less(Vector3.Angle(chestFwdBefore, chestFwdAfter), 2.0f,
            $"Chest facing should be preserved after unwrapping twist into pelvis (before={chestFwdBefore}, after={chestFwdAfter})");
    }

    [Test]
    public void ElbowHingeClamp_PreventsBackwardHyperextension()
    {
        // Forearm along +X, chest forward +Z: bending toward -Z (backward hyperextension by 65 deg) must be clamped
        Quaternion hyperExtended = Quaternion.AngleAxis(65f, Vector3.up); // rotates +X toward -Z
        Quaternion clampedRot = SmplxRuntimeIkSolver.ClampHingeJoint(
            hyperExtended, Vector3.right, Vector3.forward,
            maxFlexDeg: 152f, maxHyperExtDeg: 8f, maxLateralDeg: 20f, maxTwistDeg: 95f, out bool clamped);

        Assert.IsTrue(clamped, "65 deg backward elbow hyperextension must be clamped");
        Vector3 dir = clampedRot * Vector3.right;
        Assert.GreaterOrEqual(dir.z, -Mathf.Sin(9f * Mathf.Deg2Rad), $"Clamped forearm still hyperextended: {dir}");

        // Natural 90 deg forward flexion (rotates +X toward +Z) must stay untouched
        Quaternion naturalFlex = Quaternion.AngleAxis(-90f, Vector3.up);
        SmplxRuntimeIkSolver.ClampHingeJoint(
            naturalFlex, Vector3.right, Vector3.forward,
            maxFlexDeg: 152f, maxHyperExtDeg: 8f, maxLateralDeg: 20f, maxTwistDeg: 95f, out bool flexClamped);
        Assert.IsFalse(flexClamped, "Natural 90 deg elbow flexion should not be clamped");
    }

    [Test]
    public void BackSideHand_ClearsOutwardOffPartnerBackNeverBetweenChests()
    {
        // Partner torso centered at (0, 1.1, 0), facing +Z (chest = +Z, back = -Z)
        var caps = new List<SmplxRuntimeIkSolver.Capsule>
        {
            new() { A = new Vector3(0f, 0.9f, 0f), B = new Vector3(0f, 1.35f, 0f), Radius = 0.13f }
        };
        // Leader's right hand resting on follower's back (-Z side), slightly penetrating at z = -0.05
        Vector3 handOnBack = new(0.02f, 1.22f, -0.05f);
        Vector3 partnerBackHint = Vector3.back; // -Z
        Vector3 resolved = SmplxRuntimeIkSolver.ResolveHandAgainstCapsules(
            handOnBack, caps, 0.018f, 0.14f, out _, out bool pushed, partnerBackHint);

        Assert.IsTrue(pushed, "Hand slightly inside partner's back should be pushed smoothly to outer back surface");
        Assert.Less(resolved.z, -0.13f, $"Back-side hand must exit off partner's -Z back, NEVER forward into +Z chest gap! Got {resolved}");
    }

    [Test]
    public void TwoBoneIk_PreservesExactBoneLengthsAndUnitScale()
    {
        // Verify IK never rescales bones or stretches limb lengths
        GameObject root = new("Root");
        GameObject hip = new("Hip");
        GameObject knee = new("Knee");
        GameObject ankle = new("Ankle");
        try
        {
            hip.transform.SetParent(root.transform, false);
            knee.transform.SetParent(hip.transform, false);
            ankle.transform.SetParent(knee.transform, false);

            hip.transform.localPosition = new Vector3(0f, 0.90f, 0f);
            knee.transform.localPosition = new Vector3(0f, -0.42f, 0.02f);
            ankle.transform.localPosition = new Vector3(0f, -0.40f, -0.02f);

            float thighBefore = Vector3.Distance(hip.transform.position, knee.transform.position);
            float shinBefore = Vector3.Distance(knee.transform.position, ankle.transform.position);

            SmplxRuntimeIkSolver.ApplyTwoBoneToTransforms(
                hip.transform, knee.transform, ankle.transform,
                ankle.transform.position + new Vector3(0.05f, 0.10f, 0.03f),
                Vector3.forward, 1f, 2.5f);

            float thighAfter = Vector3.Distance(hip.transform.position, knee.transform.position);
            float shinAfter = Vector3.Distance(knee.transform.position, ankle.transform.position);

            Assert.AreEqual(thighBefore, thighAfter, 1e-5f, "Thigh bone length must never change");
            Assert.AreEqual(shinBefore, shinAfter, 1e-5f, "Shin bone length must never change");
            Assert.Less(Vector3.Distance(Vector3.one, root.transform.lossyScale), 1e-5f);
            Assert.Less(Vector3.Distance(Vector3.one, hip.transform.lossyScale), 1e-5f);
            Assert.Less(Vector3.Distance(Vector3.one, knee.transform.lossyScale), 1e-5f);
            Assert.Less(Vector3.Distance(Vector3.one, ankle.transform.lossyScale), 1e-5f);
        }
        finally
        {
            Object.DestroyImmediate(root);
        }
    }
}
