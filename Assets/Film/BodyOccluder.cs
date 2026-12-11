using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// POV shots (layer "occlude_skeleton"): an invisible, depth-only copy of each dancer's SMPL-X body (Resources/HM_BodyOccluder: no colour, depth
/// pushed back a hand's width) so a skeleton line that runs behind a body - an arm round a partner's back seen from the front - is hidden by it.
/// The Gaussian splats are never shown in a POV; the body only supplies the depth.
/// </summary>
public static class BodyOccluder
{
    sealed class Copy
    {
        public SkinnedMeshRenderer Source, Clone;
    }

    static readonly Dictionary<SmplxAvatar, Copy> Copies = new();
    static Material material;
    static GameObject root;
    static bool wasOn;

    public static void Apply(HeadMovement hm, bool on, float pushM = 0.14f)
    {
        if (hm == null) return;
        if (!on && !wasOn) return;
        wasOn = on;
        if (material == null)
        {
            Shader shader = Resources.Load<Shader>("HM_BodyOccluder");
            if (shader == null) shader = Shader.Find("HeadMovement/BodyOccluder");
            if (shader == null) return;
            material = new Material(shader) { name = "body occluder", hideFlags = HideFlags.DontSave };
        }

        material.SetFloat("_Push", pushM);
        if (root == null) root = new GameObject("body occluders") { hideFlags = HideFlags.DontSave };
        foreach (KeyValuePair<Role, SmplxAvatar> kv in hm.Avatars)
        {
            SmplxAvatar av = kv.Value;
            if (av == null) continue;
            if (!Copies.TryGetValue(av, out Copy c) || c.Clone == null || c.Source == null)
            {
                SkinnedMeshRenderer src = av.GetComponent<SkinnedMeshRenderer>();
                if (src == null || src.sharedMesh == null) continue;
                GameObject go = new($"occluder {kv.Key}") { hideFlags = HideFlags.DontSave };
                go.transform.SetParent(root.transform, false);
                SkinnedMeshRenderer r = go.AddComponent<SkinnedMeshRenderer>();
                r.sharedMesh = src.sharedMesh;
                r.bones = src.bones;
                r.rootBone = src.rootBone;
                r.updateWhenOffscreen = true;
                r.quality = SkinQuality.Bone4;
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                r.receiveShadows = false;
                r.sharedMaterials = new[] { material };
                c = new Copy { Source = src, Clone = r };
                Copies[av] = c;
            }

            // a dancer that is parked under the floor (an absent dancer) must not occlude anything: the parked mesh is far below the room
            c.Clone.enabled = on;
        }
    }
}
