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
}
