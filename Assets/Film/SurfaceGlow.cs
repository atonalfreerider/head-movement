using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// POV shots (owner 2026-12-11: "a very well fit illumination effect on the anatomical parts ... not the big bubble, low polygon look"): lights the
/// named anatomical region of a dancer ON ITS OWN BODY SURFACE. A copy of the dancer's skinned SMPL-X mesh is drawn with Resources/HM_SurfaceGlow
/// (additive): the region weight per vertex is the sum of that vertex's own bone weights over the region's joints, so the light follows the
/// anatomy and falls off smoothly into the next region. The Gaussian splats stay hidden in a POV; this is light on the real video.
/// Set() every frame a glow is wanted; Clear() (LateUpdate of Annotation3D) hides the ones not set this frame.
/// </summary>
public static class SurfaceGlow
{
    sealed class Copy
    {
        public SmplxAvatar Source;
        public SkinnedMeshRenderer Clone;
        public Material Mat;
        public Mesh Mesh;
        public int[] BoneIdx;     // 4 per vertex
        public float[] BoneW;     // 4 per vertex
        public float[] RestY;
        public int SetFrame = -100;
        public ulong Key = ulong.MaxValue;
        public float Y0, Y1;
    }

    static readonly Dictionary<SmplxAvatar, Copy> Copies = new();
    static readonly float[] JointW = new float[64];
    static Shader shader;
    static GameObject root;

    public static void Set(HeadMovement hm, Role role, uint maskLo, uint maskHi, Color colour, float strength, float band01, float bandWidth, float time)
    {
        if (hm == null || !hm.Avatars.TryGetValue(role, out SmplxAvatar av) || av == null) return;
        if (shader == null) shader = Resources.Load<Shader>("HM_SurfaceGlow");
        if (shader == null) return;
        if (root == null) root = new GameObject("surface glows") { hideFlags = HideFlags.DontSave };
        if (!Copies.TryGetValue(av, out Copy c) || c.Clone == null || c.Source == null)
        {
            SkinnedMeshRenderer src = av.GetComponent<SkinnedMeshRenderer>();
            if (src == null || src.sharedMesh == null) return;
            c = Build(av, src, role);
            if (c == null) return;
            Copies[av] = c;
        }

        ulong key = maskLo | ((ulong)maskHi << 32);
        if (key != c.Key)
        {
            for (int j = 0; j < 64; j++) JointW[j] = j < 32 ? ((maskLo >> j) & 1u) : j < 64 ? ((maskHi >> (j - 32)) & 1u) : 0f;
            c.Mat.SetFloatArray("_JW", JointW);
            // the region's own height range in the rest pose: the vertices that are mostly inside it
            float lo = float.MaxValue, hi = float.MinValue;
            for (int i = 0; i < c.RestY.Length; i++)
            {
                float w = 0f;
                for (int k = 0; k < 4; k++) w += c.BoneW[i * 4 + k] * JointW[c.BoneIdx[i * 4 + k]];
                if (w < 0.5f) continue;
                lo = Mathf.Min(lo, c.RestY[i]);
                hi = Mathf.Max(hi, c.RestY[i]);
            }

            if (lo > hi) { lo = 0f; hi = 1f; }
            c.Y0 = lo; c.Y1 = hi;
            c.Key = key;
        }

        c.Mat.SetColor("_Col", colour);
        c.Mat.SetFloat("_Strength", strength);
        c.Mat.SetFloat("_Band", band01);
        c.Mat.SetFloat("_BandW", bandWidth);
        c.Mat.SetFloat("_Y0", c.Y0);
        c.Mat.SetFloat("_Y1", c.Y1);
        c.Mat.SetFloat("_T", time);
        c.Clone.enabled = true;
        c.SetFrame = Time.frameCount;
    }

    /// <summary>hide every glow that was not Set in the last frames</summary>
    public static void ClearStale()
    {
        foreach (Copy c in Copies.Values)
        {
            if (c.Clone != null && c.Clone.enabled && Time.frameCount - c.SetFrame > 2) c.Clone.enabled = false;
        }
    }

    static Copy Build(SmplxAvatar av, SkinnedMeshRenderer src, Role role)
    {
        Mesh m = Object.Instantiate(src.sharedMesh);
        m.name = "surface glow mesh";
        m.hideFlags = HideFlags.DontSave;
        BoneWeight[] bw = m.boneWeights;
        Vector3[] vs = m.vertices;
        int n = vs.Length;
        if (bw == null || bw.Length != n) return null;
        List<Vector4> idx = new(n), wgt = new(n);
        List<Vector2> ry = new(n);
        int[] bi = new int[n * 4];
        float[] bwf = new float[n * 4];
        float[] rest = new float[n];
        for (int i = 0; i < n; i++)
        {
            BoneWeight b = bw[i];
            idx.Add(new Vector4(b.boneIndex0, b.boneIndex1, b.boneIndex2, b.boneIndex3));
            wgt.Add(new Vector4(b.weight0, b.weight1, b.weight2, b.weight3));
            ry.Add(new Vector2(vs[i].y, 0f));
            bi[i * 4] = b.boneIndex0; bi[i * 4 + 1] = b.boneIndex1; bi[i * 4 + 2] = b.boneIndex2; bi[i * 4 + 3] = b.boneIndex3;
            bwf[i * 4] = b.weight0; bwf[i * 4 + 1] = b.weight1; bwf[i * 4 + 2] = b.weight2; bwf[i * 4 + 3] = b.weight3;
            rest[i] = vs[i].y;
        }

        m.SetUVs(2, idx);
        m.SetUVs(3, wgt);
        m.SetUVs(4, ry);
        GameObject go = new($"surface glow {role}") { hideFlags = HideFlags.DontSave };
        go.transform.SetParent(root.transform, false);
        SkinnedMeshRenderer r = go.AddComponent<SkinnedMeshRenderer>();
        r.sharedMesh = m;
        r.bones = src.bones;
        r.rootBone = src.rootBone;
        r.updateWhenOffscreen = true;
        r.quality = SkinQuality.Bone4;
        r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        r.receiveShadows = false;
        Material mat = new(shader) { name = "surface glow", hideFlags = HideFlags.DontSave };
        r.sharedMaterial = mat;
        r.enabled = false;
        return new Copy { Source = av, Clone = r, Mat = mat, Mesh = m, BoneIdx = bi, BoneW = bwf, RestY = rest };
    }
}
