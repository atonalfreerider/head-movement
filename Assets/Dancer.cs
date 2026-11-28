using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Util;

public enum Role
{
    Lead = 0,
    Follow = 1
}

public class Dancer : MonoBehaviour
{
    List<Vector3>[] PosesByFrame;
    Role Role;
    Color[] colorSpectrum;
    
    Material BloomMat;
    HairSimulation hairSimulation;
    Color[] currentColours;
    readonly Dictionary<SmplJoint, float[]> jerkByFrameByJoint = new();

    // the follower's spine: a chain of glowing beads, not a line (user 2026-10-07; Overlays/SpineBeads.cs)
    SpineBeads followSpineBeads;
    readonly Vector3[] spineJoints = new Vector3[5];
    readonly Color[] spineColours = new Color[5];
    LineRenderer followLegsRenderer;
    LineRenderer followShouldersRenderer;
    LineRenderer followLeftArmRenderer;
    LineRenderer followRightArmRenderer;

    LineRenderer leadArmsRenderer;
    LineRenderer leadLeftLegRenderer;
    LineRenderer leadRightLegRenderer;

    #region LIMB DEFINITIONS
    
    readonly int[] smplFollowSpine =
    {
        (int)SmplJoint.Pelvis,
        (int)SmplJoint.Spine1,
        (int)SmplJoint.Spine2,
        (int)SmplJoint.Spine3,
        (int)SmplJoint.Neck
    };

    readonly int[] smplFollowLegs =
    {
        (int)SmplJoint.L_Ankle,
        0,
        (int)SmplJoint.L_Foot,
        (int)SmplJoint.L_Ankle,
        (int)SmplJoint.L_Knee,
        (int)SmplJoint.L_Hip,
        (int)SmplJoint.R_Hip,
        (int)SmplJoint.R_Knee,
        (int)SmplJoint.R_Ankle,
        (int)SmplJoint.R_Foot,
        -1,
        (int)SmplJoint.R_Ankle
    };

    readonly int[] smplFollowShoulders =
    {
        (int)SmplJoint.L_Shoulder,
        (int)SmplJoint.L_Collar,
        (int)SmplJoint.R_Collar,
        (int)SmplJoint.R_Shoulder
    };

    readonly int[] smplFollowLeftArm =
    {
        (int)SmplJoint.L_Hand,
        (int)SmplJoint.L_Wrist,
        (int)SmplJoint.L_Elbow
    };

    readonly int[] smplFollowRightArm =
    {
        (int)SmplJoint.R_Hand,
        (int)SmplJoint.R_Wrist,
        (int)SmplJoint.R_Elbow
    };

    readonly int[] smplLeadArms =
    {
        (int)SmplJoint.L_Hand,
        (int)SmplJoint.L_Wrist,
        (int)SmplJoint.L_Elbow,
        (int)SmplJoint.L_Shoulder,
        -1,
        (int)SmplJoint.R_Shoulder,
        (int)SmplJoint.R_Elbow,
        (int)SmplJoint.R_Wrist,
        (int)SmplJoint.R_Hand
    };

    readonly int[] smplLeadLeftLeg =
    {
        (int)SmplJoint.L_Ankle,
        0,
        (int)SmplJoint.L_Foot,
        (int)SmplJoint.L_Ankle,
        (int)SmplJoint.L_Knee,
        (int)SmplJoint.L_Hip
    };

    readonly int[] smplLeadRightLeg =
    {
        (int)SmplJoint.R_Ankle,
        0,
        (int)SmplJoint.R_Foot,
        (int)SmplJoint.R_Ankle,
        (int)SmplJoint.R_Knee,
        (int)SmplJoint.R_Hip
    };
    
    #endregion

    /// <summary>the jerk series of one dancer (per SMPL joint, per frame) and where it came from</summary>
    public sealed class JerkResult
    {
        public readonly Dictionary<SmplJoint, float[]> ByJoint = new();
        public string Source = "central differences";
    }

    /// <summary>jerk per joint from the timing.json series when it covers the take, else by central differences on the frame times; touches no Unity object (may run on a worker thread)</summary>
    public static JerkResult ComputeJerk(IReadOnlyList<List<Vector3>> poses, float[] frameTimes, float[][] precomputedJerk)
    {
        JerkResult r = new();
        IReadOnlyList<List<Vector3>> used = poses.Count > frameTimes.Length ? poses.Take(frameTimes.Length).ToList() : poses;
        int jointCount = Enum.GetNames(typeof(SmplJoint)).Length;
        bool usePrecomputed = precomputedJerk != null && precomputedJerk.Length >= used.Count &&
                              precomputedJerk.Take(used.Count).All(f => f != null && f.Length >= jointCount);
        if (usePrecomputed) r.Source = "timing.json spline";
        float[] times = frameTimes.Take(used.Count).ToArray();
        for (int j = 0; j < jointCount; j++)
        {
            SmplJoint joint = (SmplJoint)j;
            if (usePrecomputed)
            {
                int jj = j;
                r.ByJoint[joint] = precomputedJerk.Take(used.Count).Select(f => f[jj]).ToArray();
                continue;
            }

            Vector3[] jointPositions = used.Select(pose => pose[j]).ToArray();
            r.ByJoint[joint] = RhythmPhysics.CalculateJerk(jointPositions, times);
        }

        return r;
    }

    /// <param name="frameTimes">seconds of every pose frame (real timestamps; only differences matter)</param>
    /// <param name="precomputedJerk">optional |jerk| per frame per SMPL-24 joint (timing.json spline jerk); when
    /// null or the wrong size, jerk comes from central differences on frameTimes</param>
    /// <param name="legacyHair">the original LineRenderer HairSimulation on the follow (v1/v2 captures). v3 captures
    /// pass false: their skinned avatar carries the groomed hair (Assets/Hair/HairStrands)</param>
    public void Init(Role role, List<List<Vector3>> posesByFrame, Material bloomMat, float[] frameTimes,
        float[][] precomputedJerk = null, bool legacyHair = true, JerkResult preparedJerk = null)
    {
        BloomMat = bloomMat;
        BuildSmpl(role);

        Role = role;
        PosesByFrame = posesByFrame.Take(frameTimes.Length).ToArray();
        if (followSpineBeads != null) followSpineBeads.SetTypicalLength(MedianSpineLength());
        // the jerk series (pure maths over the poses): computed here, or by a worker thread beforehand (preparedJerk, the headset's lesson load)
        JerkResult jerk = preparedJerk ?? ComputeJerk(PosesByFrame, frameTimes, precomputedJerk);
        JerkSource = jerk.Source;
        foreach (KeyValuePair<SmplJoint, float[]> kv in jerk.ByJoint) jerkByFrameByJoint[kv.Key] = kv.Value;

        const int colorScale = 40;
        switch (role)
        {
            case Role.Follow:
            {
                colorSpectrum = new Color[colorScale];
                for (int i = 0; i < colorSpectrum.Length; i++)
                {
                    float multiplier = (float)(i + 1);
                    colorSpectrum[i] = new Color(.2f, .2f, .2f) * multiplier;
                }

                if (legacyHair)
                {
                    hairSimulation = new GameObject("Hair Simulation").AddComponent<HairSimulation>();
                    hairSimulation.transform.SetParent(transform, false);
                }

                break;
            }
            case Role.Lead:
            {
                colorSpectrum = new Color[colorScale];
                for (int i = 0; i < colorSpectrum.Length; i++)
                {
                    float multiplier = (float)(i + 1);
                    colorSpectrum[i] = new Color(0.2f, 0.01f, 0.0f) * multiplier;
                }

                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(role), role, null);
        }
    }

    void BuildSmpl(Role role)
    {
        switch (role)
        {
            case Role.Follow:

                AnimationCurve followLegsCurve = new();
                followLegsCurve.AddKey(new Keyframe(0.0f, 0.01f));
                followLegsCurve.AddKey(new Keyframe(0.5f, 0.03f));
                followLegsCurve.AddKey(new Keyframe(1.0f, 0.01f));

                followLegsRenderer = NewLineRenderer(0.01f, BloomMat);
                followLegsRenderer.transform.SetParent(transform, false);

                followLegsRenderer.widthCurve = followLegsCurve;

                followShouldersRenderer = NewLineRenderer(0.01f, BloomMat);
                followShouldersRenderer.transform.SetParent(transform, false);

                followShouldersRenderer.widthCurve = followLegsCurve;

                AnimationCurve followArmCurve = new();
                followArmCurve.AddKey(new Keyframe(0.0f, 0.01f));
                followArmCurve.AddKey(new Keyframe(1.0f, 0.02f));

                followLeftArmRenderer = NewLineRenderer(0.01f, BloomMat);
                followLeftArmRenderer.transform.SetParent(transform, false);

                followLeftArmRenderer.widthCurve = followArmCurve;

                followRightArmRenderer = NewLineRenderer(0.01f, BloomMat);
                followRightArmRenderer.transform.SetParent(transform, false);

                followRightArmRenderer.widthCurve = followArmCurve;

                // her spine is a bead chain; it shows / fades with her other skeleton lines (SpineBeads.VisibilitySource)
                followSpineBeads = SpineBeads.Create(transform, Role.Follow);
                followSpineBeads.VisibilitySource = followShouldersRenderer;

                break;
            case Role.Lead:
                leadArmsRenderer = NewLineRenderer(0.01f, BloomMat);
                leadArmsRenderer.transform.SetParent(transform, false);

                AnimationCurve leadArmCurve = new();
                leadArmCurve.AddKey(new Keyframe(0.0f, 0.01f));
                leadArmCurve.AddKey(new Keyframe(0.25f, 0.03f));
                leadArmCurve.AddKey(new Keyframe(0.75f, 0.03f));
                leadArmCurve.AddKey(new Keyframe(1.0f, 0.01f));

                leadArmsRenderer.widthCurve = leadArmCurve;

                leadLeftLegRenderer = NewLineRenderer(0.01f, BloomMat);
                leadLeftLegRenderer.transform.SetParent(transform, false);


                AnimationCurve leadLegCurve = new();
                leadLegCurve.AddKey(new Keyframe(0.0f, 0.01f));
                leadLegCurve.AddKey(new Keyframe(0.25f, 0.03f));
                leadLegCurve.AddKey(new Keyframe(0.75f, 0.05f));
                leadLegCurve.AddKey(new Keyframe(1.0f, 0.03f));

                leadLeftLegRenderer.widthCurve = leadLegCurve;

                leadRightLegRenderer = NewLineRenderer(0.01f, BloomMat);
                leadRightLegRenderer.transform.SetParent(transform, false);

                leadRightLegRenderer.widthCurve = leadLegCurve;

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(role), role, null);
        }

        AddSkeletonStencil(role);
    }

    static readonly Material[] skeletonStencil = new Material[2];
    static bool skeletonStencilOn;

    /// <summary>VIEWER_SPEC 3.3 option (SmplxAvatar.SkeletonsOverBodies): the stencil bit each dancer's skeleton lines
    /// write (lead 1, follow 2); SmplxAvatar's translucent colour pass then skips the pixels with its own dancer's bit.</summary>
    public static int SkeletonStencilBit(Role role) => 1 << ((int)role & 1);

    /// <summary>the skeleton stencil option is on (the follower's spine beads write their bit in their own pass)</summary>
    public static bool SkeletonStencilOn => skeletonStencilOn;

    /// <summary>draw the skeleton stencil markers (SmplxAvatar.SkeletonsOverBodies switches this); off = their pass is
    /// disabled, so they cost no draw calls</summary>
    public static void EnableSkeletonStencil(bool on)
    {
        skeletonStencilOn = on;
        foreach (Material m in skeletonStencil)
        {
            if (m != null) m.SetShaderPassEnabled("SRPDefaultUnlit", on);
        }
    }

    static Material SkeletonStencilMaterial(Role role)
    {
        int i = (int)role & 1;
        if (skeletonStencil[i] != null) return skeletonStencil[i];
        Shader shader = Resources.Load<Shader>("HM_SkeletonStencil");
        if (shader == null) shader = Shader.Find("HeadMovement/SkeletonStencil");
        if (shader == null) return null;
        Material m = new(shader) { name = $"{role} skeleton stencil", renderQueue = 2001 }; // right after the opaque lines
        m.SetFloat(SkelRefId, SkeletonStencilBit(role));
        m.SetShaderPassEnabled("SRPDefaultUnlit", skeletonStencilOn);
        skeletonStencil[i] = m;
        return m;
    }

    /// <summary>a second material on every skeleton line: same mesh and culling, writes only this dancer's stencil bit
    /// where the line is visible (Resources/HM_SkeletonStencil)</summary>
    void AddSkeletonStencil(Role role)
    {
        Material marker = SkeletonStencilMaterial(role);
        if (marker == null) return;
        LineRenderer[] lines =
        {
            followLegsRenderer, followShouldersRenderer, followLeftArmRenderer, followRightArmRenderer,
            leadArmsRenderer, leadLeftLegRenderer, leadRightLegRenderer
        };
        foreach (LineRenderer line in lines)
        {
            if (line == null) continue;
            Material glow = line.sharedMaterial;
            line.sharedMaterials = new[] { glow, marker };
            classicMaterials[line] = line.sharedMaterials;
        }

        if (solidSkeleton) ApplySkeletonMaterials();
    }

    // ------------------------------------------------------------------ solid skeleton (VR)

    static readonly int SkelRefId = Shader.PropertyToID("_SkelRef");
    static readonly int SrcBlendId = Shader.PropertyToID("_SrcBlend");
    static readonly int DstBlendId = Shader.PropertyToID("_DstBlend");
    static readonly int OnTopId = Shader.PropertyToID("_OnTop");
    static readonly int ZWriteId = Shader.PropertyToID("_ZWrite");
    static readonly int ZTestId = Shader.PropertyToID("_ZTest");

    /// <summary>render queue of the over-the-bodies pass of the solid skeleton: after the translucent bodies (2990-3022) and the hair, before the VR panels (3900)</summary>
    public const int SolidOnTopQueue = 3100;

    static readonly List<Dancer> LiveDancers = new();
    static bool solidSkeleton;
    static readonly Material[] solidMaterials = new Material[2];
    readonly Dictionary<LineRenderer, Material[]> classicMaterials = new();

    void Awake() => LiveDancers.Add(this);

    void OnDestroy() => LiveDancers.Remove(this);

    /// <summary>VR mode: the skeleton lines (and the follower's spine beads) are SOLID - alpha 1, no blending, always bright (Resources/HM_SkeletonSolid,
    /// HmVr.SolidSkeleton), drawn once depth-correct (Geometry queue, ZWrite on) and once over the translucent bodies (queue 3100, ZTest Always), so no
    /// body opacity, hair or passthrough can dim them. Off: the viewer's glow shader graph and the stencil markers. Widths are never faded below 1 while on.</summary>
    public static bool SolidSkeletonOn => solidSkeleton;

    public static void SetSolidSkeleton(bool on)
    {
        if (on && SolidMaterial(false) == null) on = false; // shader missing from the player: keep the glow lines rather than none
        if (solidSkeleton == on) return;
        solidSkeleton = on;
        foreach (Dancer d in LiveDancers)
        {
            if (d != null) d.ApplySkeletonMaterials();
        }
    }

    /// <summary>the solid skeleton's material: the depth-correct one (onTop false) or the over-the-bodies one (shared by every line; null when the shader is missing)</summary>
    public static Material SolidMaterial(bool onTop)
    {
        int i = onTop ? 1 : 0;
        if (solidMaterials[i] != null) return solidMaterials[i];
        Shader shader = Resources.Load<Shader>("HM_SkeletonSolid");
        if (shader == null) shader = Shader.Find("HeadMovement/SkeletonSolid");
        if (shader == null)
        {
            Debug.LogError("HM-VR skeleton: shader HeadMovement/SkeletonSolid is not in the player; the skeleton keeps its glow material");
            return null;
        }

        Material m = new(shader) { name = onTop ? "skeleton solid (over the bodies)" : "skeleton solid" };
        m.SetFloat(SrcBlendId, (float)UnityEngine.Rendering.BlendMode.One);
        m.SetFloat(DstBlendId, (float)UnityEngine.Rendering.BlendMode.Zero);
        m.SetFloat(OnTopId, onTop ? 1f : 0f);
        m.SetFloat(ZWriteId, onTop ? 0f : 1f);
        m.SetFloat(ZTestId, onTop ? (float)UnityEngine.Rendering.CompareFunction.Always : (float)UnityEngine.Rendering.CompareFunction.LessEqual);
        m.renderQueue = onTop ? SolidOnTopQueue : (int)UnityEngine.Rendering.RenderQueue.Geometry;
        solidMaterials[i] = m;
        return m;
    }

    void ApplySkeletonMaterials()
    {
        Material depth = solidSkeleton ? SolidMaterial(false) : null, over = solidSkeleton ? SolidMaterial(true) : null;
        Material[] solidPair = depth != null && over != null ? new[] { depth, over } : null;
        foreach (LineRenderer line in SkeletonLines())
        {
            if (line == null) continue;
            if (solidPair != null) line.sharedMaterials = solidPair;
            else if (classicMaterials.TryGetValue(line, out Material[] classic)) line.sharedMaterials = classic;
        }
    }

    /// <summary>what the skeleton is drawn with now (the HM-VR skeleton log line, the VR selftest): per material the shader, queue, blend and z state, and
    /// the lowest gradient alpha of every skeleton line</summary>
    public static string SkeletonReport(out bool solidOk)
    {
        float alpha = 1f;
        int lines = 0;
        foreach (Dancer d in LiveDancers)
        {
            if (d == null) continue;
            foreach (LineRenderer line in d.SkeletonLines())
            {
                if (line == null) continue;
                lines++;
                foreach (GradientAlphaKey k in line.colorGradient.alphaKeys) alpha = Mathf.Min(alpha, k.alpha);
            }
        }

        Material depth = solidMaterials[0], over = solidMaterials[1];
        solidOk = solidSkeleton && depth != null && over != null && alpha >= 0.999f
                  && depth.renderQueue < 2500 && depth.GetFloat(ZWriteId) > 0.5f && depth.GetFloat(DstBlendId) < 0.5f
                  && over.renderQueue >= 3000 && over.GetFloat(DstBlendId) < 0.5f;
        string One(Material m) => m == null ? "none"
            : $"{m.shader.name} queue {m.renderQueue} blend {(UnityEngine.Rendering.BlendMode)(int)m.GetFloat(SrcBlendId)}/{(UnityEngine.Rendering.BlendMode)(int)m.GetFloat(DstBlendId)} zwrite {m.GetFloat(ZWriteId):0} ztest {(UnityEngine.Rendering.CompareFunction)(int)m.GetFloat(ZTestId)}";
        string beads = "";
        foreach (Dancer d in LiveDancers)
        {
            if (d != null && d.followSpineBeads != null) beads = "; " + d.followSpineBeads.SolidState();
        }

        return $"solid {solidSkeleton}, {lines} lines, lowest colour alpha {alpha:0.00}; depth-correct: {One(depth)}; over the bodies: {One(over)}{beads}";
    }

    bool spanHidden;
    float roleAlpha = 1f;

    /// <summary>roleHidden (RoleHiddenSpans): this dancer's visibility 0..1 (0 inside a hidden span, fading to 1 around it). The skeleton
    /// lines' and the spine beads' colours are scaled by it (the lines are additive-looking HDR on a dark floor: a colour fade is an alpha
    /// fade); at ~0 the lines hold no points and the beads are off. Done with the point count / colours, not LineRenderer.enabled /
    /// widthMultiplier, which the view-state fades (DanceTour, FilmDirector) own. The pose is re-set by HeadMovement when it changes.</summary>
    public float RoleAlpha
    {
        get => roleAlpha;
        set
        {
            roleAlpha = Mathf.Clamp01(float.IsFinite(value) ? value : 1f);
            spanHidden = roleAlpha <= RoleHiddenSpans.HiddenBelow;
            if (followSpineBeads != null)
            {
                followSpineBeads.SpanHidden = spanHidden;
                followSpineBeads.RoleAlpha = roleAlpha;
            }

            if (spanHidden) ClearLines();
        }
    }

    /// <summary>fully hidden by a span (RoleAlpha ~ 0): no skeleton line is drawn</summary>
    public bool SpanHidden => spanHidden;

    /// <summary>a skeleton line's gradient: the joint colours scaled by the role's alpha (RoleAlpha), alpha keys untouched</summary>
    Gradient LineGradient(GradientColorKey[] colorKeys, GradientAlphaKey[] alphaKeys)
    {
        if (roleAlpha < 0.9999f)
        {
            colorKeys = (GradientColorKey[])colorKeys.Clone();
            for (int i = 0; i < colorKeys.Length; i++)
            {
                Color c = colorKeys[i].color;
                colorKeys[i].color = new Color(c.r * roleAlpha, c.g * roleAlpha, c.b * roleAlpha, c.a);
            }
        }

        return new Gradient { colorKeys = colorKeys, alphaKeys = alphaKeys };
    }

    LineRenderer[] SkeletonLines() => new[]
    {
        followLegsRenderer, followShouldersRenderer, followLeftArmRenderer, followRightArmRenderer,
        leadArmsRenderer, leadLeftLegRenderer, leadRightLegRenderer
    };

    void ClearLines()
    {
        foreach (LineRenderer line in SkeletonLines())
        {
            if (line != null && line.positionCount != 0) line.positionCount = 0;
        }
    }

    /// <summary>skeleton lines (and bead chain) drawn now: enabled, with points and width (hm_state roleHidden)</summary>
    public int LinesDrawn
    {
        get
        {
            int n = 0;
            foreach (LineRenderer line in SkeletonLines())
            {
                if (line != null && line.enabled && line.positionCount > 1 && line.widthMultiplier > 0.001f) n++;
            }

            if (followSpineBeads != null && followSpineBeads.Visible) n++;
            return n;
        }
    }

    List<Vector3> blendScratch;
    readonly List<Vector3> externalPoseLocal = new(24);
    int lastFrameNumber = -1;
    float lastBeatIntensity;
    bool hasExternalPose;

    /// <summary>
    /// Re-render the skeleton lines and spine beads directly from the Gaussian splat / post-IK rig's
    /// exact 24 world joint positions so the skeleton and Gaussian splat NEVER disagree. Zero GC.
    /// </summary>
    public void SyncFromWorldJoints(Vector3[] worldJoints24)
    {
        if (worldJoints24 == null || worldJoints24.Length < 24 || PosesByFrame == null || PosesByFrame.Length == 0)
            return;
        int frame = lastFrameNumber >= 0 ? Mathf.Clamp(lastFrameNumber, 0, PosesByFrame.Length - 1) : 0;
        externalPoseLocal.Clear();
        for (int j = 0; j < 24; j++)
        {
            externalPoseLocal.Add(transform.InverseTransformPoint(worldJoints24[j]));
        }

        hasExternalPose = true;
        List<Vector3> keep = PosesByFrame[frame];
        PosesByFrame[frame] = externalPoseLocal;
        try
        {
            SetPoseToFrameInternal(frame, lastBeatIntensity, currentColours);
        }
        finally
        {
            PosesByFrame[frame] = keep;
        }
    }

    /// <summary>Current 24-joint pose in Dancer local space (uses live Gaussian-splat/IK pose when synced for this frame).</summary>
    List<Vector3> PoseAt(int frameNumber) =>
        hasExternalPose && frameNumber == lastFrameNumber && externalPoseLocal.Count >= 24
            ? externalPoseLocal
            : PosesByFrame[frameNumber];

    /// <summary>sub-frame pose (Assets/Film slow motion via HeadMovement.DriveExternally): the joints lerp between frames
    /// f0 and f1 at k (a NaN joint keeps the nearer frame's value); colours, jerk and everything keyed by frame use the
    /// nearer frame. The nearer frame's pose is swapped for the blend only while SetPoseToFrame runs.</summary>
    public void SetPoseToFrameBlend(int f0, int f1, float k, float beatIntensity, Color[] jointColours = null)
    {
        f0 = Mathf.Clamp(f0, 0, PosesByFrame.Length - 1);
        f1 = Mathf.Clamp(f1, 0, PosesByFrame.Length - 1);
        int nearest = k < 0.5f ? f0 : f1;
        if (f0 == f1 || !(k > 1e-4f) || k >= 1f - 1e-4f)
        {
            SetPoseToFrame(nearest, beatIntensity, jointColours);
            return;
        }

        List<Vector3> p0 = PosesByFrame[f0], p1 = PosesByFrame[f1], keep = PosesByFrame[nearest];
        blendScratch ??= new List<Vector3>(p0.Count);
        blendScratch.Clear();
        for (int j = 0; j < p0.Count; j++)
        {
            Vector3 a = p0[j], b = j < p1.Count ? p1[j] : a;
            bool bad = float.IsNaN(a.x) || float.IsNaN(b.x);
            blendScratch.Add(bad ? keep[j] : Vector3.LerpUnclamped(a, b, k));
        }

        PosesByFrame[nearest] = blendScratch;
        try
        {
            SetPoseToFrame(nearest, beatIntensity, jointColours);
        }
        finally
        {
            PosesByFrame[nearest] = keep;
        }
    }

    /// <param name="jointColours">colour of each SMPL-24 joint this frame (SkeletonStyle: the beat pulse in rhythm mode,
    /// the estimated load in physics mode); null = the legacy jerk x beat-intensity glow</param>
    public void SetPoseToFrame(int frameNumber, float beatIntensity, Color[] jointColours = null)
    {
        lastFrameNumber = frameNumber;
        lastBeatIntensity = beatIntensity;
        hasExternalPose = false;
        SetPoseToFrameInternal(frameNumber, beatIntensity, jointColours);
    }

    void SetPoseToFrameInternal(int frameNumber, float beatIntensity, Color[] jointColours)
    {
        List<Vector3> pose = PosesByFrame[frameNumber];
        currentColours = jointColours;
        if (spanHidden)
        {
            ClearLines(); // roleHidden: the skeleton is not drawn (the lines hold no points); the pose is still computed for everything else
            return;
        }

        switch (Role)
        {
            case Role.Follow:
            {
                if (hairSimulation != null)
                {
                    Vector3 head = pose[(int)SmplJoint.Head];
                    hairSimulation.transform.position = head;
                    hairSimulation.transform.LookAt(GetNose(frameNumber));
                    hairSimulation.transform.Rotate(Vector3.right, -60f);
                    hairSimulation.transform.Rotate(Vector3.up, 180f);

                    hairSimulation.Init(BloomMat);
                }

                // spine beads on the same Catmull-Rom curve, coloured like the line's gradient keys (one per joint)
                for (int i = 0; i < smplFollowSpine.Length; i++)
                {
                    int joint = smplFollowSpine[i];
                    spineJoints[i] = pose[joint];
                    spineColours[i] = currentColours != null && currentColours.Length >= 24
                        ? currentColours[joint]
                        : LegacyJointColour(frameNumber, beatIntensity, joint);
                }

                followSpineBeads.SetChain(spineJoints, spineColours);

                // Use exact hip joint positions (no artificial 1.5x widening) so skeleton legs sit squarely inside the Gaussian splat legs
                Vector3[] legsArray = new Vector3[smplFollowLegs.Length];
                for (int i = 0; i < smplFollowLegs.Length; i++)
                {
                    int x = smplFollowLegs[i];
                    legsArray[i] = x switch
                    {
                        0 => Vector3.LerpUnclamped(pose[(int)SmplJoint.L_Knee], pose[(int)SmplJoint.L_Ankle], 1.12f),
                        -1 => Vector3.LerpUnclamped(pose[(int)SmplJoint.R_Knee], pose[(int)SmplJoint.R_Ankle], 1.12f),
                        _ => pose[x]
                    };
                }

                Vector3[] legsBez = CatmullRomSpline.Generate(legsArray);

                followLegsRenderer.positionCount = legsBez.Length;
                followLegsRenderer.SetPositions(legsBez);
                
                (GradientColorKey[] followLegsColorKeys, GradientAlphaKey[] followLegsAlphaKeys) = IntensityGradient(
                    frameNumber, beatIntensity, smplFollowLegs,
                    new[] {0, -1, (int)SmplJoint.L_Ankle, (int)SmplJoint.R_Ankle});

                followLegsRenderer.colorGradient = LineGradient(followLegsColorKeys, followLegsAlphaKeys);

                Vector3[] shoulderArray = new Vector3[smplFollowShoulders.Length];
                for (int i = 0; i < smplFollowShoulders.Length; i++)
                {
                    shoulderArray[i] = pose[smplFollowShoulders[i]];
                }

                Vector3[] shoulderBez = CatmullRomSpline.Generate(shoulderArray);
                followShouldersRenderer.positionCount = shoulderBez.Length;
                followShouldersRenderer.SetPositions(shoulderBez);
                
                (GradientColorKey[] followShouldersColorKeys, GradientAlphaKey[] followShouldersAlphaKeys) = IntensityGradient(
                    frameNumber, beatIntensity, smplFollowShoulders, Array.Empty<int>() );

                followShouldersRenderer.colorGradient = LineGradient(followShouldersColorKeys, followShouldersAlphaKeys);

                Vector3[] leftArmArray = new Vector3[smplFollowLeftArm.Length];
                for (int i = 0; i < smplFollowLeftArm.Length; i++)
                {
                    leftArmArray[i] = pose[smplFollowLeftArm[i]];
                }

                Vector3[] leftArmBez = CatmullRomSpline.Generate(leftArmArray);
                followLeftArmRenderer.positionCount = leftArmBez.Length;
                followLeftArmRenderer.SetPositions(leftArmBez);
                
                (GradientColorKey[] followLeftArmColorKeys, GradientAlphaKey[] followLeftArmAlphaKeys) = IntensityGradient(
                    frameNumber, beatIntensity, smplFollowLeftArm, Array.Empty<int>() );

                followLeftArmRenderer.colorGradient = LineGradient(followLeftArmColorKeys, followLeftArmAlphaKeys);

                Vector3[] rightArmArray = new Vector3[smplFollowRightArm.Length];
                for (int i = 0; i < smplFollowRightArm.Length; i++)
                {
                    rightArmArray[i] = pose[smplFollowRightArm[i]];
                }

                Vector3[] rightArmBez = CatmullRomSpline.Generate(rightArmArray);
                followRightArmRenderer.positionCount = rightArmBez.Length;
                followRightArmRenderer.SetPositions(rightArmBez);
                
                (GradientColorKey[] followRightArmColorKeys, GradientAlphaKey[] followRightArmAlphaKeys) = IntensityGradient(
                    frameNumber, beatIntensity, smplFollowRightArm, Array.Empty<int>() );

                followRightArmRenderer.colorGradient = LineGradient(followRightArmColorKeys, followRightArmAlphaKeys);
                
                break;
            }
            case Role.Lead:
                Vector3[] armsArray = new Vector3[smplLeadArms.Length];
                for (int i = 0; i < smplLeadArms.Length; i++)
                {
                    int x = smplLeadArms[i];
                    if (x == -1)
                    {
                        armsArray[i] = GetChestForward(frameNumber);
                    }
                    else
                    {
                        armsArray[i] = pose[x];
                    }
                }

                Vector3[] armsBez = CatmullRomSpline.Generate(armsArray);
                leadArmsRenderer.positionCount = armsBez.Length;
                leadArmsRenderer.SetPositions(armsBez);

                // LEFT LEG (exact hip joint, no artificial widening)
                Vector3[] leftLegArray = new Vector3[smplLeadLeftLeg.Length];
                for (int i = 0; i < smplLeadLeftLeg.Length; i++)
                {
                    int x = smplLeadLeftLeg[i];
                    leftLegArray[i] = x switch
                    {
                        0 => Vector3.LerpUnclamped(pose[(int)SmplJoint.L_Knee], pose[(int)SmplJoint.L_Ankle], 1.12f),
                        _ => pose[x]
                    };
                }

                Vector3[] leftLegBez = CatmullRomSpline.Generate(leftLegArray);

                leadLeftLegRenderer.positionCount = leftLegBez.Length;
                leadLeftLegRenderer.SetPositions(leftLegBez);

                (GradientColorKey[] leadLeftLegColorKeys, GradientAlphaKey[] leadLeftLegAlphaKeys) = IntensityGradient(
                    frameNumber,
                    beatIntensity, 
                    smplLeadLeftLeg,
                    new[] {0});

                leadLeftLegRenderer.colorGradient = LineGradient(leadLeftLegColorKeys, leadLeftLegAlphaKeys);

                // RIGHT LEG (fix: use R_Knee for right heel, exact R_Hip without widening)
                Vector3[] rightLegArray = new Vector3[smplLeadRightLeg.Length];
                for (int i = 0; i < smplLeadRightLeg.Length; i++)
                {
                    int x = smplLeadRightLeg[i];
                    rightLegArray[i] = x switch
                    {
                        0 => Vector3.LerpUnclamped(pose[(int)SmplJoint.R_Knee], pose[(int)SmplJoint.R_Ankle], 1.12f),
                        _ => pose[x]
                    };
                }

                Vector3[] rightLegBez = CatmullRomSpline.Generate(rightLegArray);

                leadRightLegRenderer.positionCount = rightLegBez.Length;
                leadRightLegRenderer.SetPositions(rightLegBez);

                (GradientColorKey[] leadRightLegColorKeys, GradientAlphaKey[] leadRightLegAlphaKeys) = IntensityGradient(
                    frameNumber,
                    beatIntensity, 
                    smplLeadRightLeg,
                    new[] {0});

                leadRightLegRenderer.colorGradient = LineGradient(leadRightLegColorKeys, leadRightLegAlphaKeys);

                (GradientColorKey[] leadArmsColorKeys, GradientAlphaKey[] leadArmsAlphaKeys) = IntensityGradient(
                    frameNumber,
                    beatIntensity, 
                    smplLeadArms,
                    new[] {-1});

                leadArmsRenderer.colorGradient = LineGradient(leadArmsColorKeys, leadArmsAlphaKeys);

                break;
            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    /// <summary>
    /// for each of the smpl joints in the legs, from left foot to right foot, through the hips retrieve the jerk. if
    /// the current beat is 1 or 2, intensify the color of the line renderer at that point along the line renderer
    /// </summary>
    Tuple<GradientColorKey[], GradientAlphaKey[]> IntensityGradient(int frameNumber, float intensity, int[] limbArray, int[] exclusions)
    {
        List<GradientColorKey> colorKeys = new();
        GradientAlphaKey[] alphas = { new(1, 0), new(1, 1) };
        if (currentColours != null && currentColours.Length >= 24)
        {
            // SkeletonStyle colours: one key per joint that is not excluded (<= 8 keys, the Gradient limit)
            for (int i = 0; i < limbArray.Length; i++)
            {
                int x = limbArray[i];
                if (exclusions.Contains(x)) continue;
                int joint = x > 0 ? x : x == 0 && i > 0 && limbArray[i - 1] > 0 ? limbArray[i - 1] : (int)SmplJoint.Spine3;
                if (x == 0 && i == 0) joint = (int)SmplJoint.Pelvis;
                Color c = currentColours[joint];
                // key at the joint's place along the spline (the line runs through every limb point, pseudo ones too)
                colorKeys.Add(new GradientColorKey(c, limbArray.Length > 1 ? i / (float)(limbArray.Length - 1) : 0f));
            }

            return new Tuple<GradientColorKey[], GradientAlphaKey[]>(colorKeys.ToArray(), alphas);
        }

        for (int i = 0; i < limbArray.Length; i++)
        {
            int x = limbArray[i];
            if (exclusions.Contains(x)) continue;
            float jerk = jerkByFrameByJoint[(SmplJoint)x][frameNumber] / 200; // jerk can be as high as 8000
            float jerkIntensity = jerk * intensity; // 0 to 40 x 0 to 5
            // get a color index from 0 to 39 based on the jerk intensity
            int colorIndex = Mathf.RoundToInt(jerkIntensity);
            if (colorIndex >= colorSpectrum.Length)
            {
                colorIndex = colorSpectrum.Length - 1;
            }
            Color gradColor =  colorSpectrum[colorIndex];
            colorKeys.Add(new GradientColorKey(gradColor, i / (float)(limbArray.Length - exclusions.Length)));
        }

        return new Tuple<GradientColorKey[], GradientAlphaKey[]>(colorKeys.ToArray(), alphas);
    }

    /// <summary>the legacy jerk x beat-intensity glow of one joint (IntensityGradient without SkeletonStyle colours)</summary>
    Color LegacyJointColour(int frameNumber, float intensity, int joint)
    {
        float jerk = jerkByFrameByJoint[(SmplJoint)joint][frameNumber] / 200;
        float jerkIntensity = jerk * intensity;
        int colorIndex = float.IsFinite(jerkIntensity) ? Mathf.Clamp(Mathf.RoundToInt(jerkIntensity), 0, colorSpectrum.Length - 1) : 0;
        return colorSpectrum[colorIndex];
    }

    /// <summary>median pelvis -> neck spine curve length over the take (every 4th frame; sizes the bead chain)</summary>
    float MedianSpineLength()
    {
        List<float> lengths = new();
        Vector3[] joints = new Vector3[smplFollowSpine.Length];
        for (int f = 0; f < PosesByFrame.Length; f += 4)
        {
            for (int i = 0; i < joints.Length; i++) joints[i] = PosesByFrame[f][smplFollowSpine[i]];
            float l = SpineBeads.CurveLength(joints);
            if (float.IsFinite(l) && l > 0.05f) lengths.Add(l);
        }

        if (lengths.Count == 0) return float.NaN;
        lengths.Sort();
        return lengths[lengths.Count / 2];
    }

    /// <summary>the follower's spine bead chain (null on the leader)</summary>
    public SpineBeads Spine => followSpineBeads;

    #region GETTERS
    
    public Vector3 GetLeftHandContact(int frameNumber)
    {
        List<Vector3> pose = PosesByFrame[frameNumber];
        return Vector3.Lerp(pose[(int)SmplJoint.L_Hand], pose[(int)SmplJoint.L_Wrist], 0.5f);
    }

    public Vector3 GetRightHandContact(int frameNumber)
    {
        List<Vector3> pose = PosesByFrame[frameNumber];
        return Vector3.Lerp(pose[(int)SmplJoint.R_Hand], pose[(int)SmplJoint.R_Wrist], 0.5f);
    }

    public Vector3 GetLeftForearm(int frameNumber)
    {
        List<Vector3> pose = PosesByFrame[frameNumber];
        return Vector3.Lerp(pose[(int)SmplJoint.L_Wrist], pose[(int)SmplJoint.L_Elbow], 0.5f);
    }

    public Vector3 GetRightForearm(int frameNumber)
    {
        List<Vector3> pose = PosesByFrame[frameNumber];
        return Vector3.Lerp(pose[(int)SmplJoint.R_Wrist], pose[(int)SmplJoint.R_Elbow], 0.5f);
    }

    public Vector3 GetLeftElbow(int frameNumber)
    {
        return PosesByFrame[frameNumber][(int)SmplJoint.L_Elbow];
    }

    public Vector3 GetRightElbow(int frameNumber)
    {
        return PosesByFrame[frameNumber][(int)SmplJoint.R_Elbow];
    }

    public Vector3 GetLeftUpperArm(int frameNumber)
    {
        List<Vector3> pose = PosesByFrame[frameNumber];
        return Vector3.Lerp(pose[(int)SmplJoint.L_Elbow], pose[(int)SmplJoint.L_Shoulder], 0.5f);
    }

    public Vector3 GetRightUpperArm(int frameNumber)
    {
        List<Vector3> pose = PosesByFrame[frameNumber];
        return Vector3.Lerp(pose[(int)SmplJoint.R_Elbow], pose[(int)SmplJoint.R_Shoulder], 0.5f);
    }

    public Vector3 GetLeftShoulder(int frameNumber)
    {
        return PosesByFrame[frameNumber][(int)SmplJoint.L_Shoulder];
    }

    public Vector3 GetRightShoulder(int frameNumber)
    {
        return PosesByFrame[frameNumber][(int)SmplJoint.R_Shoulder];
    }

    public Vector3 GetRightChin(int frameNumber)
    {
        List<Vector3> pose = PosesByFrame[frameNumber];
        return Vector3.Lerp(pose[(int)SmplJoint.Head], pose[(int)SmplJoint.R_Shoulder], 0.15f);
    }

    public Vector3 GetLeftChin(int frameNumber)
    {
        List<Vector3> pose = PosesByFrame[frameNumber];
        return Vector3.Lerp(pose[(int)SmplJoint.Head], pose[(int)SmplJoint.L_Shoulder], 0.15f);
    }

    public Vector3 GetRightCollar(int frameNumber)
    {
        return PosesByFrame[frameNumber][(int)SmplJoint.R_Collar];
    }

    public Vector3 GetLeftCollar(int frameNumber)
    {
        return PosesByFrame[frameNumber][(int)SmplJoint.L_Collar];
    }

    Vector3 GetChestForward(int frameNumber)
    {
        List<Vector3> pose = PosesByFrame[frameNumber];
        Vector3 lShoulder = pose[(int)SmplJoint.L_Shoulder];
        Vector3 rShoulder = pose[(int)SmplJoint.R_Shoulder];
        Vector3 shoulderMidpoint = Vector3.Lerp(lShoulder, rShoulder, 0.5f);
        Vector3 hipMidpoint = pose[(int)SmplJoint.Pelvis];

        // Calculate the body axis and forward vector based on the person's orientation
        Vector3 bodyAxis = hipMidpoint - shoulderMidpoint;
        Vector3 rightVector =
            rShoulder - lShoulder; // Right direction from left to right shoulder
        Vector3 forwardVector = Vector3.Cross(bodyAxis, rightVector).normalized;

        // Ensure the forward vector is perpendicular to the plane of the shoulders and hips
        Vector3 upVector = Vector3.Cross(rightVector, forwardVector).normalized;
        forwardVector = Vector3.Cross(upVector, rightVector).normalized;
        // Offset the shoulder midpoint by the forward vector to place the point 0.125m in front of the chest
        return shoulderMidpoint + forwardVector * 0.125f;
    }

    public Vector3 GetNeckNape(int frameNumber)
    {
        Vector3 chestForward = GetChestForward(frameNumber);
        List<Vector3> pose = PosesByFrame[frameNumber];
        Vector3 neck = pose[(int)SmplJoint.Neck];
        return Vector3.LerpUnclamped(chestForward, neck, 1.2f);
    }

    public Vector3 GetRightPectoral(int frameNumber)
    {
        Vector3 chestForward = GetChestForward(frameNumber);
        List<Vector3> pose = PosesByFrame[frameNumber];
        Vector3 rightCollar = pose[(int)SmplJoint.R_Collar];
        return Vector3.Lerp(chestForward, rightCollar, .1f);
    }

    public Vector3 GetLeftPectoral(int frameNumber)
    {
        Vector3 chestForward = GetChestForward(frameNumber);
        List<Vector3> pose = PosesByFrame[frameNumber];
        Vector3 leftCollar = pose[(int)SmplJoint.L_Collar];
        return Vector3.Lerp(chestForward, leftCollar, .1f);
    }

    public Vector3 GetRightHip(int frameNumber)
    {
        return PosesByFrame[frameNumber][(int)SmplJoint.R_Hip];
    }

    public Vector3 GetLeftHip(int frameNumber)
    {
        return PosesByFrame[frameNumber][(int)SmplJoint.L_Hip];
    }

    public Vector3 GetRightThigh(int frameNumber)
    {
        List<Vector3> pose = PosesByFrame[frameNumber];
        return Vector3.Lerp(pose[(int)SmplJoint.R_Hip], pose[(int)SmplJoint.R_Knee], 0.5f);
    }

    public Vector3 GetLeftThigh(int frameNumber)
    {
        List<Vector3> pose = PosesByFrame[frameNumber];
        return Vector3.Lerp(pose[(int)SmplJoint.L_Hip], pose[(int)SmplJoint.L_Knee], 0.5f);
    }

    public Vector3 GetRightKnee(int frameNumber)
    {
        return PosesByFrame[frameNumber][(int)SmplJoint.R_Knee];
    }

    public Vector3 GetLeftKnee(int frameNumber)
    {
        return PosesByFrame[frameNumber][(int)SmplJoint.L_Knee];
    }

    public Vector3 GetSpine1(int frameNumber)
    {
        return PosesByFrame[frameNumber][(int)SmplJoint.Spine1];
    }

    public Vector3 GetSpine2(int frameNumber)
    {
        return PosesByFrame[frameNumber][(int)SmplJoint.Spine2];
    }

    public Vector3 GetSpine3(int frameNumber)
    {
        return PosesByFrame[frameNumber][(int)SmplJoint.Spine3];
    }

    Vector3 GetNose(int frameNumber)
    {
        // Grab the relevant joints from your tracked pose
        List<Vector3> pose = PosesByFrame[frameNumber];
        Vector3 head = pose[(int)SmplJoint.Head];

        // chestForward is a WORLD-SPACE point in front of the chest,
        // so let's create a forward direction from the head to that point.
        Vector3 chestForwardPoint = GetChestForward(frameNumber);
        Vector3 forwardDir = (chestForwardPoint - head).normalized;

        // Place the nose 0.2m in front of the head
        return head + forwardDir * 0.2f;
    }
    
    #endregion

    static LineRenderer NewLineRenderer(float LW, Material mat)
    {
        GameObject parent = new("line rend");
        LineRenderer lineRenderer = parent.AddComponent<LineRenderer>();
        lineRenderer.material = mat;
        lineRenderer.startWidth = LW;
        lineRenderer.endWidth = LW;
        lineRenderer.loop = false;
        lineRenderer.useWorldSpace = false;

        return lineRenderer;
    }

    public Vector3 Center(int frameNumber) => PosesByFrame[frameNumber][(int)SmplJoint.Spine3];

    public int FrameCount => PosesByFrame.Length;

    /// <summary>where the per-joint jerk driving the glow came from (for hm_state)</summary>
    public string JerkSource { get; private set; }

    /// <summary>|jerk| per frame of one SMPL-24 joint (timing.json spline jerk, or central differences of the exported
    /// joints on the real frame times - see JerkSource); null when unknown. Shared array: do not modify.</summary>
    public float[] JerkSeries(SmplJoint joint) => jerkByFrameByJoint.TryGetValue(joint, out float[] a) ? a : null;

    /// <summary>true when the original LineRenderer hair is attached (v1/v2 captures only)</summary>
    public bool HasLegacyHair => hairSimulation != null;

    public Role DancerRole => Role;

    public Vector3 Joint(int frameNumber, SmplJoint joint) => PoseAt(frameNumber)[(int)joint];

    /// <summary>
    /// Mass-weighted torso centre (pelvis/spine), a rough centre of mass for connection physics
    /// </summary>
    public Vector3 CenterOfMass(int frameNumber)
    {
        List<Vector3> pose = PoseAt(frameNumber);
        return pose[(int)SmplJoint.Pelvis] * 0.4f + pose[(int)SmplJoint.Spine1] * 0.3f +
               pose[(int)SmplJoint.Spine2] * 0.2f + pose[(int)SmplJoint.Spine3] * 0.1f;
    }
}