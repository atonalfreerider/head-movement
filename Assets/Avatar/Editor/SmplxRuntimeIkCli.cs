using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Unity.Pipeline.Commands;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

/// <summary>
/// Editor CLI & batchmode visual-evidence runner for K5 (SmplxRuntimeIk).
///
/// Interactive CLI (in Play mode):
///   unity command hm_ik                         # report K5 state & live telemetry
///   unity command hm_ik --enabled true|false    # toggle K5 live for instant BEFORE/AFTER A/B
///   unity command hm_ik --floor true|false --partner true|false --shoe 0.015
///
/// Headless/Batchmode visual evidence (real Unity 6 GPU screenshots BEFORE vs AFTER K5):
///   Unity -batchmode -projectPath head-movement -executeMethod SmplxRuntimeIkCli.CaptureK5EvidenceBatch
/// </summary>
public static class SmplxRuntimeIkCli
{
    [CliCommand("hm_ik", "K5 runtime kinematics (SmplxRuntimeIk): toggle floor/shoe grounding and partner hand clearance on the live 55-bone SMPL-X rig (preserves LHM++ splats).")]
    public static string Ik(
        [CliArg("enabled", "true | false")] string enabled = null,
        [CliArg("floor", "true | false: enable floor/shoe grounding")] string floor = null,
        [CliArg("partner", "true | false: enable dual-avatar hand clearance & holds")] string partner = null,
        [CliArg("shoe", "shoe sole thickness in metres (default 0)")] float shoe = float.NaN)
    {
        if (!string.IsNullOrEmpty(enabled)) SmplxRuntimeIk.Enabled = ParseBool(enabled);
        SmplxRuntimeIk ik = SmplxRuntimeIk.Instance;
        if (ik != null)
        {
            if (!string.IsNullOrEmpty(floor)) ik.EnableFloorGrounding = ParseBool(floor);
            if (!string.IsNullOrEmpty(partner)) ik.EnablePartnerContacts = ParseBool(partner);
            if (!float.IsNaN(shoe)) ik.ShoeSoleThickness = Mathf.Clamp(shoe, 0f, 0.08f);
            ik.ApplyNow();
        }

        return JsonConvert.SerializeObject(new
        {
            enabled = SmplxRuntimeIk.Enabled,
            attached = ik != null,
            floorGrounding = ik != null && ik.EnableFloorGrounding,
            partnerContacts = ik != null && ik.EnablePartnerContacts,
            shoeSoleThickness = ik != null ? ik.ShoeSoleThickness : 0f,
            telemetry = ik != null ? ik.LastTelemetry : default
        });
    }

    static bool ParseBool(string s) => s.Trim().ToLowerInvariant() is "1" or "true" or "on" or "yes";

    /// <summary>
    /// Batchmode entry point: loads captures passed via `-k5Captures <name1,name2>` (default `01_SyntheticSMPLX`),
    /// scans for the worst floor-sink and partner-hand-penetration frames, and renders Unity 6 GPU
    /// BEFORE (K5 OFF) vs AFTER (K5 ON) PNG screenshots + telemetry JSON into `-k5OutDir <path>`.
    /// </summary>
    public static void CaptureK5EvidenceBatch()
    {
        string outDir = GetArg("-k5OutDir")
            ?? Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "dancecap", "work", "review", "k5_unity"));
        Directory.CreateDirectory(outDir);

        string[] captures = (GetArg("-k5Captures") ?? "01_SyntheticSMPLX")
            .Split(',', StringSplitOptions.RemoveEmptyEntries);

        var summary = new Dictionary<string, object>();
        foreach (string cap in captures)
        {
            try
            {
                summary[cap] = RenderCaptureEvidence(cap.Trim(), outDir);
            }
            catch (Exception e)
            {
                Debug.LogError($"[K5Evidence] {cap} failed: {e}");
                summary[cap] = new { error = e.Message };
            }
        }

        string jsonPath = Path.Combine(outDir, "k5_unity_evidence.json");
        File.WriteAllText(jsonPath, JsonConvert.SerializeObject(summary, Formatting.Indented));
        Debug.Log($"[K5Evidence] Done -> {jsonPath}");
        EditorApplication.Exit(0);
    }

    static Dictionary<string, object> RenderCaptureEvidence(string captureName, string outDir)
    {
        string capDir = Path.Combine(Application.streamingAssetsPath, captureName);
        if (!Directory.Exists(capDir))
            throw new DirectoryNotFoundException($"Capture not found: {capDir}");

        // Clean temporary scene with directional light, floor plane, and camera
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        GameObject lightGo = new("KeyLight");
        Light key = lightGo.AddComponent<Light>();
        key.type = LightType.Directional;
        key.intensity = 1.6f;
        key.color = new Color(1.0f, 0.97f, 0.92f);
        lightGo.transform.rotation = Quaternion.Euler(42f, 32f, 0f);

        GameObject fillGo = new("FillLight");
        Light fill = fillGo.AddComponent<Light>();
        fill.type = LightType.Directional;
        fill.intensity = 0.7f;
        fill.color = new Color(0.75f, 0.85f, 1.0f);
        fillGo.transform.rotation = Quaternion.Euler(20f, -140f, 0f);

        // Floor plane at y = 0 with crisp dark grid-like material
        GameObject floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
        floor.name = "DanceFloor";
        floor.transform.position = Vector3.zero;
        floor.transform.localScale = new Vector3(1.5f, 1f, 1.5f);
        Material floorMat = CreateLitMaterial(new Color(0.16f, 0.19f, 0.25f, 1f));
        floor.GetComponent<Renderer>().sharedMaterial = floorMat;

        // Subtle grid lines at y = 0.001 so exact floor contact is unmistakably readable
        Material lineMat = CreateUnlitMaterial(new Color(0.30f, 0.44f, 0.56f, 1f));
        for (int g = -4; g <= 4; g++)
        {
            CreateFloorLine($"GridX_{g}", new Vector3(g * 0.5f, 0.001f, -3f), new Vector3(g * 0.5f, 0.001f, 3f), lineMat);
            CreateFloorLine($"GridZ_{g}", new Vector3(-3f, 0.001f, g * 0.5f), new Vector3(3f, 0.001f, g * 0.5f), lineMat);
        }

        // Load real SMPL-X avatars from StreamingAssets/<capture>/
        string leadSkin = Path.Combine(capDir, "smplx_lead_skin.bin");
        string leadMot = Path.Combine(capDir, "smplx_lead.bin");
        string followSkin = Path.Combine(capDir, "smplx_follow_skin.bin");
        string followMot = Path.Combine(capDir, "smplx_follow.bin");

        SmplxAvatar lead = SmplxAvatar.Create(leadSkin, leadMot, Role.Lead);
        SmplxAvatar follow = SmplxAvatar.Create(followSkin, followMot, Role.Follow);

        // Make opaque review shading visible in this isolated Edit-mode geometry-inspection scene
        // (runtime viewer still keeps LHM++ splats; this Edit-mode probe inspects exact 55-bone LBS geometry!)
        ApplyOpaqueReviewMaterial(lead, new Color(0.88f, 0.44f, 0.28f, 1f));
        ApplyOpaqueReviewMaterial(follow, new Color(0.28f, 0.58f, 0.90f, 1f));

        // Attach a minimal HeadMovement-free runner using SmplxRuntimeIk's exact solver
        GameObject host = new("K5Host");
        HeadMovement hm = host.AddComponent<HeadMovement>();
        // Inject avatars into HeadMovement's dictionary via reflection for 100% authentic SmplxRuntimeIk binding
        var field = typeof(HeadMovement).GetField("avatars", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var dict = (Dictionary<Role, SmplxAvatar>)field.GetValue(hm);
        dict[Role.Lead] = lead;
        dict[Role.Follow] = follow;

        SmplxRuntimeIk ik = host.AddComponent<SmplxRuntimeIk>();
        ik.Bind(hm);

        int nFrames = Mathf.Min(lead.FrameCount, follow.FrameCount);
        int step = Mathf.Max(1, nFrames / 240);
        int bestFloorFrame = 0;
        float worstFloorSink = 999f;
        int bestHandFrame = 0;
        float worstHandClear = 999f;

        // Scan capture to find worst real floor-sink frame and worst hand-penetration frame (skip hidden/sentinel frames)
        SmplxRuntimeIk.Enabled = false;
        for (int f = 10; f < nFrames - 10; f += step)
        {
            lead.SetFrame(f);
            follow.SetFrame(f);
            ik.ApplyNow();
            var t0 = ik.LastTelemetry;
            if (float.IsFinite(t0.PreMinSoleMm) && t0.PreMinSoleMm > -300f && t0.PreMinSoleMm < worstFloorSink)
            {
                worstFloorSink = t0.PreMinSoleMm;
                bestFloorFrame = f;
            }
            if (float.IsFinite(t0.PreMinHandClearanceMm) && t0.PreMinHandClearanceMm > -300f && t0.PreMinHandClearanceMm < worstHandClear)
            {
                worstHandClear = t0.PreMinHandClearanceMm;
                bestHandFrame = f;
            }
        }

        // Camera for crisp GPU RenderTexture capture
        GameObject camGo = new("EvidenceCam");
        Camera cam = camGo.AddComponent<Camera>();
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.08f, 0.10f, 0.14f, 1f);
        cam.fieldOfView = 34f;
        cam.nearClipPlane = 0.05f;
        cam.farClipPlane = 40f;

        // 1. Floor grounding shot (low ankle-level angle)
        var floorShot = CapturePair(captureName, "floor", bestFloorFrame, lead, follow, ik, cam, outDir, isFloorView: true);
        // 2. Partner hand-contact shot (upper-body close-up)
        var handShot = CapturePair(captureName, "hand", bestHandFrame, lead, follow, ik, cam, outDir, isFloorView: false);

        return new Dictionary<string, object>
        {
            ["capture"] = captureName,
            ["frames"] = nFrames,
            ["floorShot"] = floorShot,
            ["handShot"] = handShot
        };
    }

    static Dictionary<string, object> CapturePair(
        string captureName, string tag, int frame,
        SmplxAvatar lead, SmplxAvatar follow, SmplxRuntimeIk ik,
        Camera cam, string outDir, bool isFloorView)
    {
        lead.SetFrame(frame);
        follow.SetFrame(frame);

        // Aim camera at the exact midpoint of the region of interest
        Vector3 lPelv = lead.BonePosition(0);
        Vector3 fPelv = follow.BonePosition(0);
        Vector3 midXZ = 0.5f * (lPelv + fPelv);
        Vector3 sep = fPelv - lPelv;
        sep.y = 0f;
        if (sep.sqrMagnitude < 1e-4f) sep = Vector3.right;
        Vector3 sideDir = Vector3.Cross(Vector3.up, sep.normalized).normalized;

        if (isFloorView)
        {
            Vector3 look = new(midXZ.x, 0.24f, midXZ.z);
            cam.transform.position = look + sideDir * 1.85f + Vector3.up * 0.14f;
            cam.transform.LookAt(look);
        }
        else
        {
            Vector3 lChest = lead.BonePosition(9);
            Vector3 fChest = follow.BonePosition(9);
            Vector3 look = 0.5f * (lChest + fChest);
            cam.transform.position = look + sideDir * 1.45f + Vector3.up * 0.32f;
            cam.transform.LookAt(look);
        }

        // Warm up URP shader/lighting state once so the very first BEFORE frame matches AFTER lighting identically
        RenderToPng(cam, 128, 96, Path.Combine(outDir, "_warmup.png"));
        if (File.Exists(Path.Combine(outDir, "_warmup.png"))) File.Delete(Path.Combine(outDir, "_warmup.png"));

        // BEFORE (K5 OFF)
        SmplxRuntimeIk.Enabled = false;
        ik.ApplyNow();
        var telBefore = ik.LastTelemetry;
        string beforePath = Path.Combine(outDir, $"k5_{captureName}_{tag}_f{frame}_before.png");
        RenderToPng(cam, 960, 720, beforePath);

        // AFTER (K5 ON)
        SmplxRuntimeIk.Enabled = true;
        ik.ApplyNow();
        var telAfter = ik.LastTelemetry;
        string afterPath = Path.Combine(outDir, $"k5_{captureName}_{tag}_f{frame}_after.png");
        RenderToPng(cam, 960, 720, afterPath);

        return new Dictionary<string, object>
        {
            ["frame"] = frame,
            ["beforePng"] = beforePath,
            ["afterPng"] = afterPath,
            ["before"] = telBefore,
            ["after"] = telAfter
        };
    }

    static void ApplyOpaqueReviewMaterial(SmplxAvatar avatar, Color col)
    {
        SkinnedMeshRenderer smr = avatar.GetComponent<SkinnedMeshRenderer>();
        smr.forceRenderingOff = false;
        smr.enabled = true;
        Material mat = CreateLitMaterial(col);
        smr.sharedMaterials = new[] { mat };
    }

    static Material CreateLitMaterial(Color col)
    {
        Shader sh = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
        Material m = new(sh);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", col);
        if (m.HasProperty("_Color")) m.SetColor("_Color", col);
        if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", 0.35f);
        return m;
    }

    static Material CreateUnlitMaterial(Color col)
    {
        Shader sh = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Color");
        Material m = new(sh);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", col);
        if (m.HasProperty("_Color")) m.SetColor("_Color", col);
        return m;
    }

    static void CreateFloorLine(string name, Vector3 a, Vector3 b, Material mat)
    {
        GameObject go = new(name);
        LineRenderer lr = go.AddComponent<LineRenderer>();
        lr.positionCount = 2;
        lr.SetPosition(0, a);
        lr.SetPosition(1, b);
        lr.startWidth = lr.endWidth = 0.008f;
        lr.sharedMaterial = mat;
    }

    static void RenderToPng(Camera cam, int width, int height, string path)
    {
        RenderTexture rt = new(width, height, 24, RenderTextureFormat.ARGB32);
        RenderTexture prevActive = RenderTexture.active;
        cam.targetTexture = rt;
        cam.Render();
        RenderTexture.active = rt;
        Texture2D tex = new(width, height, TextureFormat.RGB24, false);
        tex.ReadPixels(new Rect(0, 0, width, height), 0, 0);
        tex.Apply();
        File.WriteAllBytes(path, tex.EncodeToPNG());
        cam.targetTexture = null;
        RenderTexture.active = prevActive;
        UnityEngine.Object.DestroyImmediate(tex);
        UnityEngine.Object.DestroyImmediate(rt);
    }

    static string GetArg(string flag)
    {
        string[] args = Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }
}
