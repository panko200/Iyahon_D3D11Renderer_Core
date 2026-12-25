using System;
using System.Collections.Generic;
using System.Numerics;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.Rigging.SpringBone;

internal readonly record struct SpringCollider(
    int BoneIndex,
    Vector3 Offset,
    float Radius,
    Vector3 TailOffset,
    bool IsCapsule,
    byte CollisionGroup = 0);

internal readonly record struct SpringJoint(
    int BoneIndex,
    Vector3 BoneAxis,
    float Length,
    float Stiffness,
    float DragForce,
    Vector3 GravityDir,
    float GravityPower,
    float HitRadius,
    float Slack = 0f,
    ushort CollisionMask = 0xFFFF,
    float MaxSwingRad = 55f * (MathF.PI / 180f),
    float WindSensitivity = 1f,
    bool HasEulerLimits = false,
    Vector3 RotLimitMinRad = default,
    Vector3 RotLimitMaxRad = default,
    float WorldInertia = 0.45f,
    float MaxGlobalRad = 85f * (MathF.PI / 180f));

internal sealed class SpringChain
{
    public string Name { get; init; } = string.Empty;
    public SpringJoint[] Joints { get; set; } = Array.Empty<SpringJoint>();
    public SpringCollider[] Colliders { get; set; } = Array.Empty<SpringCollider>();
    /// <summary>
    /// Flat per-(joint, collider) minimum keep distance table (length = Joints.Length * Colliders.Length).
    /// Prevents initial rest-pose proximity to one collider from weakening unrelated colliders (e.g. thighs).
    /// </summary>
    public float[]? ColliderMinKeep { get; set; }
}

internal readonly struct SpringBoneSettings
{
    public bool Enabled { get; init; }
    public float StiffnessScale { get; init; }
    public float DragScale { get; init; }
    public float GravityScale { get; init; }
    public float WindStrength { get; init; }
    public float WindDirectionDeg { get; init; }
    public bool EnableColliders { get; init; }
    public Lighting.SceneWindField SceneWind { get; init; }

    public static SpringBoneSettings Disabled => default;

    public static SpringBoneSettings DefaultEnabled => new()
    {
        Enabled = true,
        StiffnessScale = 1f,
        DragScale = 1f,
        GravityScale = 1f,
        WindStrength = 0f,
        WindDirectionDeg = 0f,
        EnableColliders = true,
    };

    public ulong ComputeHash()
    {
        if (!Enabled) return 0UL;
        unchecked
        {
            ulong h = 14695981039346656037UL;
            h = Mix(h, 1UL);
            h = Mix(h, (uint)BitConverter.SingleToInt32Bits(MathF.Round(StiffnessScale, 3)));
            h = Mix(h, (uint)BitConverter.SingleToInt32Bits(MathF.Round(DragScale, 3)));
            h = Mix(h, (uint)BitConverter.SingleToInt32Bits(MathF.Round(GravityScale, 3)));
            h = Mix(h, (uint)BitConverter.SingleToInt32Bits(MathF.Round(WindStrength, 3)));
            h = Mix(h, (uint)BitConverter.SingleToInt32Bits(MathF.Round(WindDirectionDeg, 2)));
            h = Mix(h, EnableColliders ? 2UL : 1UL);
            if (SceneWind.IsActive)
                h = Mix(h, SceneWind.ComputeHash());
            return h == 0UL ? 1UL : h;
        }
    }

    private static ulong Mix(ulong h, ulong v) => (h ^ v) * 1099511628211UL;
}

internal static class SpringBoneBuilder
{
    private const float Deg2Rad = MathF.PI / 180f;

    private static readonly string[] FrontBangKeywords =
    {
        "bang", "front_hair", "hair_front", "maegami",
        "前髪",
    };

    private static readonly string[] HairKeywords =
    {
        "hair", "ponytail", "twin", "twintale", "ahoge", "braid", "sideburn", "lock",
        "髪", "後髪", "横髪", "ツインテ", "ポニテ", "アホ毛", "もみあげ", "おさげ",
    };

    private static readonly string[] SkirtCapeKeywords =
    {
        "skirt", "qun", "coat", "cape", "cloak", "dress", "sleeve", "frill", "apron",
        "スカート", "コート", "ケープ", "マント", "袖", "フリル", "エプロン", "裾", "裙",
    };

    private static readonly string[] WingEarKeywords =
    {
        "wing", "ear", "kemomimi", "mimi", "neko", "horn",
        "羽", "翼", "耳",
    };

    private static readonly string[] RibbonTailKeywords =
    {
        "ribbon", "tail", "tie", "scarf", "tassel", "cord", "strap", "belt", "pendant",
        "リボン", "尻尾", "しっぽ", "尾", "ネクタイ", "マフラー", "紐", "房", "ベルト", "飾り",
    };

    private static readonly string[] BreastKeywords =
    {
        "breast", "bust", "oppai", "mune", "chest_l", "chest_r", "xiong",
        "胸", "乳",
    };

    private static readonly string[] HubSuffixes =
    {
        "root", "_root", ".root", "親", "基準", "基点", "ctrl", "control",
    };

    public static bool IsCoreBodyHumanoid(HumanoidBoneId id) => id is
        HumanoidBoneId.Root or
        HumanoidBoneId.Hips or
        HumanoidBoneId.Spine or
        HumanoidBoneId.Chest or
        HumanoidBoneId.UpperChest or
        HumanoidBoneId.Neck or
        HumanoidBoneId.Head or
        HumanoidBoneId.LeftEye or
        HumanoidBoneId.RightEye or
        HumanoidBoneId.LeftShoulder or
        HumanoidBoneId.LeftUpperArm or
        HumanoidBoneId.LeftLowerArm or
        HumanoidBoneId.LeftHand or
        HumanoidBoneId.RightShoulder or
        HumanoidBoneId.RightUpperArm or
        HumanoidBoneId.RightLowerArm or
        HumanoidBoneId.RightHand or
        HumanoidBoneId.LeftUpperLeg or
        HumanoidBoneId.LeftLowerLeg or
        HumanoidBoneId.LeftFoot or
        HumanoidBoneId.LeftToe or
        HumanoidBoneId.RightUpperLeg or
        HumanoidBoneId.RightLowerLeg or
        HumanoidBoneId.RightFoot or
        HumanoidBoneId.RightToe or
        >= HumanoidBoneId.LeftThumb1 and <= HumanoidBoneId.RightLittle3;

    public static float ComputeSkeletonHeight(SkeletonData skel)
    {
        var bones = skel.Bones;
        if (bones.Length == 0) return 1.5f;

        int head = skel.FindHumanoidBone(HumanoidBoneId.Head);
        int lFoot = skel.FindHumanoidBone(HumanoidBoneId.LeftFoot);
        int rFoot = skel.FindHumanoidBone(HumanoidBoneId.RightFoot);
        if (head >= 0 && (lFoot >= 0 || rFoot >= 0))
        {
            float footY = lFoot >= 0 ? bones[lFoot].RestWorldPosition.Y : bones[rFoot].RestWorldPosition.Y;
            float span = MathF.Abs(bones[head].RestWorldPosition.Y - footY);
            if (span > 0.05f) return span * 1.15f;
        }

        float minY = float.MaxValue;
        float maxY = float.MinValue;
        for (int i = 0; i < bones.Length; i++)
        {
            float y = bones[i].RestWorldPosition.Y;
            if (!float.IsFinite(y)) continue;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }
        float h = maxY - minY;
        return float.IsFinite(h) && h > 0.05f ? h : 1.5f;
    }

    public static (Vector3 LocalAxis, float Length)? ComputeJointReach(SkeletonData skel, int boneIdx)
    {
        var bones = skel.Bones;
        if ((uint)boneIdx >= (uint)bones.Length) return null;

        var b = bones[boneIdx];
        int childIdx = -1;
        if (b.PrimaryChildIndex >= 0 && b.PrimaryChildIndex < bones.Length && bones[b.PrimaryChildIndex].ParentIndex == boneIdx)
        {
            childIdx = b.PrimaryChildIndex;
        }
        else
        {
            for (int i = 0; i < bones.Length; i++)
            {
                if (bones[i].ParentIndex == boneIdx)
                {
                    if (bones[i].BindLocalPosition.LengthSquared() > 1e-10f)
                    {
                        childIdx = i;
                        break;
                    }
                    if (childIdx < 0) childIdx = i;
                }
            }
        }

        if (childIdx >= 0)
        {
            Vector3 offset = bones[childIdx].BindLocalPosition;
            float len = offset.Length();
            if (len > 1e-5f && float.IsFinite(len))
                return (offset / len, len);
        }

        if (b.RestLocalTailOffset.LengthSquared() > 1e-10f)
        {
            float len = b.RestLocalTailOffset.Length();
            if (float.IsFinite(len))
                return (b.RestLocalTailOffset / len, len);
        }

        float fallbackLen = 0.07f * ComputeSkeletonHeight(skel) / 1.5f;
        Vector3 fallbackVec = b.BindLocalPosition;
        if (fallbackVec.LengthSquared() > 1e-10f)
            return (Vector3.Normalize(fallbackVec), fallbackLen);

        return (-Vector3.UnitY, fallbackLen);
    }

    /// <summary>
    /// Computes exact per-(joint, collider) minimum keep distance in model space.
    /// Uses PMX collision group masks and never lets one penetrating rest collider weaken unrelated colliders.
    /// </summary>
    public static void PrepareChainColliders(SkeletonData skel, SpringChain chain)
    {
        var joints = chain.Joints;
        var colliders = chain.Colliders;
        if (joints.Length == 0 || colliders.Length == 0)
        {
            chain.ColliderMinKeep = null;
            return;
        }

        var restWorlds = skel.RestWorldMatrices;
        if (restWorlds.Length < skel.Bones.Length)
        {
            chain.ColliderMinKeep = null;
            return;
        }

        int colCount = colliders.Length;
        var table = new float[joints.Length * colCount];
        var updatedJoints = new SpringJoint[joints.Length];

        var chainBones = new HashSet<int>();
        for (int ji = 0; ji < joints.Length; ji++)
            chainBones.Add(joints[ji].BoneIndex);

        for (int ji = 0; ji < joints.Length; ji++)
        {
            var j = joints[ji];
            updatedJoints[ji] = j with { Slack = 0f };
            if ((uint)j.BoneIndex >= (uint)restWorlds.Length)
                continue;

            var w = restWorlds[j.BoneIndex];
            var head = w.Translation;
            var reach = Vector3.TransformNormal(j.BoneAxis * j.Length, w);
            var p1 = head + reach * 0.40f;
            var p2 = head + reach * 0.70f;
            var p3 = head + reach;
            int row = ji * colCount;

            for (int ci = 0; ci < colCount; ci++)
            {
                var col = colliders[ci];
                if ((uint)col.BoneIndex >= (uint)restWorlds.Length || col.Radius <= 0f)
                    continue;

                // Never let a bone collide with a dynamic collider attached to the same chain
                if (chainBones.Contains(col.BoneIndex))
                    continue;

                // PMX collision group mask filtering (bit c == 1 means collide enabled)
                if (col.CollisionGroup < 16 && (j.CollisionMask & (1 << col.CollisionGroup)) == 0)
                    continue;

                var cw = restWorlds[col.BoneIndex];
                var center = Vector3.Transform(col.Offset, cw);
                Vector3 tail = col.IsCapsule ? Vector3.Transform(col.TailOffset, cw) : center;

                var near1 = col.IsCapsule ? NearestPointOnSegment(center, tail, p1) : center;
                var near2 = col.IsCapsule ? NearestPointOnSegment(center, tail, p2) : center;
                var near3 = col.IsCapsule ? NearestPointOnSegment(center, tail, p3) : center;
                float restDist = MathF.Min(
                    Vector3.Distance(p1, near1),
                    MathF.Min(Vector3.Distance(p2, near2), Vector3.Distance(p3, near3)));
                float fullKeep = col.Radius + j.HitRadius;

                if (restDist >= fullKeep)
                {
                    table[row + ci] = fullKeep;
                }
                else if (restDist >= col.Radius * 0.45f)
                {
                    // Close at rest: preserve rest clearance with tiny 2% margin so rest pose stays calm
                    table[row + ci] = restDist * 0.98f;
                }
                else
                {
                    // Deeply embedded inside this specific collider at rest: ignore so rest pose never explodes
                    table[row + ci] = 0f;
                }
            }
        }

        chain.Joints = updatedJoints;
        chain.ColliderMinKeep = table;
    }

    internal static Vector3 NearestPointOnSegment(in Vector3 a, in Vector3 b, in Vector3 p)
    {
        Vector3 ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq < 1e-12f) return a;
        float t = Math.Clamp(Vector3.Dot(p - a, ab) / lenSq, 0f, 1f);
        return a + ab * t;
    }

    private struct MeshRadiusSpec
    {
        public int BoneIndex;
        public Vector3 WStart;
        public Vector3 WEnd;
        public float MaxT;
        public float DefaultR;
        public float MinR;
        public float MaxR;
        public List<float>? Samples;
    }

    private static float ResolveMeshRadius(ref MeshRadiusSpec spec)
    {
        var s = spec.Samples;
        if (s == null || s.Count < 12)
            return spec.DefaultR;
        s.Sort();
        int idx = Math.Clamp((int)(s.Count * 0.95f), 0, s.Count - 1);
        float r = s[idx];
        return float.IsFinite(r) ? Math.Clamp(r, spec.MinR, spec.MaxR) : spec.DefaultR;
    }

    private static void MeasureBoneMeshRadii(
        SkeletonData skel,
        ModelVertex[]? meshVertices,
        MeshRadiusSpec[] specs)
    {
        if (meshVertices == null || skel.VertexWeights == null || specs.Length == 0)
            return;
        int vCount = Math.Min(meshVertices.Length, skel.VertexWeights.Length);
        if (vCount == 0) return;

        var boneToSpec = new Dictionary<int, int>(specs.Length);
        for (int i = 0; i < specs.Length; i++)
        {
            if (specs[i].BoneIndex >= 0 && !boneToSpec.ContainsKey(specs[i].BoneIndex))
            {
                boneToSpec[specs[i].BoneIndex] = i;
                specs[i].Samples = new List<float>(256);
            }
        }
        if (boneToSpec.Count == 0) return;

        var weights = skel.VertexWeights;
        for (int v = 0; v < vCount; v++)
        {
            var vw = weights[v];
            Vector3 p = meshVertices[v].Position;
            for (int k = 0; k < 4; k++)
            {
                float w = vw.GetWeight(k);
                if (w < 0.45f) continue;
                int bi = vw.GetBone(k);
                if (!boneToSpec.TryGetValue(bi, out int si)) continue;
                ref var sp = ref specs[si];
                Vector3 ab = sp.WEnd - sp.WStart;
                float lenSq = ab.LengthSquared();
                if (lenSq < 1e-10f) continue;
                float t = Vector3.Dot(p - sp.WStart, ab) / lenSq;
                if (t < -0.15f || t > sp.MaxT) continue;
                float tc = Math.Clamp(t, 0f, 1f);
                Vector3 q = sp.WStart + ab * tc;
                float d = Vector3.Distance(p, q);
                if (float.IsFinite(d))
                    sp.Samples!.Add(d);
            }
        }
    }

    public static void BuildAutoSpringChains(
        SkeletonData skel,
        out SpringChain[] outChains,
        out SpringCollider[] outColliders)
        => BuildAutoSpringChains(skel, null, out outChains, out outColliders);

    public static void BuildAutoSpringChains(
        SkeletonData skel,
        ModelVertex[]? meshVertices,
        out SpringChain[] outChains,
        out SpringCollider[] outColliders)
    {
        outChains = Array.Empty<SpringChain>();
        outColliders = Array.Empty<SpringCollider>();

        var bones = skel.Bones;
        int n = bones.Length;
        var restWorlds = skel.RestWorldMatrices;
        if (n == 0 || restWorlds.Length < n) return;

        float modelH = ComputeSkeletonHeight(skel);
        float m = modelH / 1.5f;

        // Build anatomical bone-local capsule colliders fitted to actual mesh vertices when available
        var colList = new List<SpringCollider>(14);

        bool TryComputeSegment(HumanoidBoneId fromId, HumanoidBoneId toId, float startFrac, float endFrac, out int boneA, out Vector3 wStart, out Vector3 wEnd)
        {
            boneA = skel.FindHumanoidBone(fromId);
            int b = skel.FindHumanoidBone(toId);
            wStart = Vector3.Zero;
            wEnd = Vector3.Zero;
            if (boneA < 0) return false;
            Vector3 pA = bones[boneA].RestWorldPosition;
            Vector3 pB = b >= 0 ? bones[b].RestWorldPosition : (pA + bones[boneA].RestTailPosition - pA);
            Vector3 seg = pB - pA;
            if (seg.LengthSquared() < 1e-6f) return false;
            wStart = pA + seg * startFrac;
            wEnd = pA + seg * endFrac;
            return true;
        }

        void AddLocalCapsule(int boneIdx, in Vector3 wStart, in Vector3 wEnd, float radius, byte group)
        {
            if (boneIdx < 0 || !Matrix4x4.Invert(restWorlds[boneIdx], out var invW)) return;
            Vector3 lStart = Vector3.Transform(wStart, invW);
            Vector3 lEnd = Vector3.Transform(wEnd, invW);
            colList.Add(new SpringCollider(boneIdx, lStart, radius, lEnd, true, group));
        }

        void AddSphereAtModelOffset(HumanoidBoneId id, Vector3 modelOffsetM, float radiusM, byte group)
        {
            int idx = skel.FindHumanoidBone(id);
            if (idx < 0 || !Matrix4x4.Invert(restWorlds[idx], out var invW)) return;
            Vector3 worldCenter = bones[idx].RestWorldPosition + modelOffsetM * m;
            Vector3 localCenter = Vector3.Transform(worldCenter, invW);
            colList.Add(new SpringCollider(idx, localCenter, radiusM * m, Vector3.Zero, false, group));
        }

        // Single-pass mesh radius fitting for core torso/leg capsules
        bool hasUL = TryComputeSegment(HumanoidBoneId.LeftUpperLeg, HumanoidBoneId.LeftLowerLeg, -0.10f, 0.95f, out int bUL, out var wULS, out var wULE);
        bool hasUR = TryComputeSegment(HumanoidBoneId.RightUpperLeg, HumanoidBoneId.RightLowerLeg, -0.10f, 0.95f, out int bUR, out var wURS, out var wURE);
        bool hasLL = TryComputeSegment(HumanoidBoneId.LeftLowerLeg, HumanoidBoneId.LeftFoot, 0.05f, 0.92f, out int bLL, out var wLLS, out var wLLE);
        bool hasLR = TryComputeSegment(HumanoidBoneId.RightLowerLeg, HumanoidBoneId.RightFoot, 0.05f, 0.92f, out int bLR, out var wLRS, out var wLRE);
        bool hasH = TryComputeSegment(HumanoidBoneId.Hips, HumanoidBoneId.Spine, -0.20f, 0.75f, out int bH, out var wHS, out var wHE);
        bool hasS = TryComputeSegment(HumanoidBoneId.Spine, HumanoidBoneId.Chest, 0.0f, 0.95f, out int bS, out var wSS, out var wSE);
        bool hasC = TryComputeSegment(HumanoidBoneId.Chest, HumanoidBoneId.Neck, 0.0f, 0.80f, out int bC, out var wCS, out var wCE);

        var specs = new MeshRadiusSpec[]
        {
            new() { BoneIndex = hasUL ? bUL : -1, WStart = wULS, WEnd = wULE, MaxT = 0.65f, DefaultR = 0.098f * m, MinR = 0.088f * m, MaxR = 0.145f * m },
            new() { BoneIndex = hasUR ? bUR : -1, WStart = wURS, WEnd = wURE, MaxT = 0.65f, DefaultR = 0.098f * m, MinR = 0.088f * m, MaxR = 0.145f * m },
            new() { BoneIndex = hasLL ? bLL : -1, WStart = wLLS, WEnd = wLLE, MaxT = 1.00f, DefaultR = 0.068f * m, MinR = 0.062f * m, MaxR = 0.100f * m },
            new() { BoneIndex = hasLR ? bLR : -1, WStart = wLRS, WEnd = wLRE, MaxT = 1.00f, DefaultR = 0.068f * m, MinR = 0.062f * m, MaxR = 0.100f * m },
            new() { BoneIndex = hasH  ? bH  : -1, WStart = wHS,  WEnd = wHE,  MaxT = 1.05f, DefaultR = 0.120f * m, MinR = 0.115f * m, MaxR = 0.165f * m },
            new() { BoneIndex = hasS  ? bS  : -1, WStart = wSS,  WEnd = wSE,  MaxT = 1.05f, DefaultR = 0.110f * m, MinR = 0.100f * m, MaxR = 0.155f * m },
            new() { BoneIndex = hasC  ? bC  : -1, WStart = wCS,  WEnd = wCE,  MaxT = 1.05f, DefaultR = 0.105f * m, MinR = 0.100f * m, MaxR = 0.155f * m },
        };
        MeasureBoneMeshRadii(skel, meshVertices, specs);

        float rUL = ResolveMeshRadius(ref specs[0]);
        float rUR = ResolveMeshRadius(ref specs[1]);
        float rLL = ResolveMeshRadius(ref specs[2]);
        float rLR = ResolveMeshRadius(ref specs[3]);
        float rH  = ResolveMeshRadius(ref specs[4]);
        float rS  = ResolveMeshRadius(ref specs[5]);
        float rC  = ResolveMeshRadius(ref specs[6]);

        // Group 1: lower body (thighs/shins/pelvis + hip-bulge spheres) — critical for skirts & tails
        if (hasUL) AddLocalCapsule(bUL, in wULS, in wULE, rUL, 1);
        if (hasUR) AddLocalCapsule(bUR, in wURS, in wURE, rUR, 1);
        if (hasLL) AddLocalCapsule(bLL, in wLLS, in wLLE, rLL, 1);
        if (hasLR) AddLocalCapsule(bLR, in wLRS, in wLRE, rLR, 1);
        if (hasH)  AddLocalCapsule(bH,  in wHS,  in wHE,  rH,  1);

        int hipsIdx = skel.FindHumanoidBone(HumanoidBoneId.Hips);
        if (hipsIdx >= 0 && Matrix4x4.Invert(restWorlds[hipsIdx], out var invHips))
        {
            if (hasUL)
            {
                Vector3 wBulgeL = bones[bUL].RestWorldPosition + new Vector3(0f, 0.035f * m, 0f);
                colList.Add(new SpringCollider(hipsIdx, Vector3.Transform(wBulgeL, invHips), rUL * 1.04f, Vector3.Zero, false, 1));
            }
            if (hasUR)
            {
                Vector3 wBulgeR = bones[bUR].RestWorldPosition + new Vector3(0f, 0.035f * m, 0f);
                colList.Add(new SpringCollider(hipsIdx, Vector3.Transform(wBulgeR, invHips), rUR * 1.04f, Vector3.Zero, false, 1));
            }
        }

        // Group 0: upper body & head
        if (hasS) AddLocalCapsule(bS, in wSS, in wSE, rS, 0);
        if (hasC) AddLocalCapsule(bC, in wCS, in wCE, rC, 0);
        AddSphereAtModelOffset(HumanoidBoneId.Head, new Vector3(0f, 0.08f, 0f), 0.115f, 0);
        if (TryComputeSegment(HumanoidBoneId.LeftUpperArm, HumanoidBoneId.LeftLowerArm, 0.05f, 0.90f, out int bLA, out var wLAS, out var wLAE))
            AddLocalCapsule(bLA, in wLAS, in wLAE, 0.055f * m, 0);
        if (TryComputeSegment(HumanoidBoneId.RightUpperArm, HumanoidBoneId.RightLowerArm, 0.05f, 0.90f, out int bRA, out var wRAS, out var wRAE))
            AddLocalCapsule(bRA, in wRAS, in wRAE, 0.055f * m, 0);
        var colArr = colList.ToArray();
        outColliders = colArr;

        // Build direct children lists
        var children = new List<int>?[n];
        for (int i = 0; i < n; i++)
        {
            int p = bones[i].ParentIndex;
            if (p >= 0 && p < n)
                (children[p] ??= new List<int>(2)).Add(i);
        }

        // Classify sway bones by name
        var matchedCat = new int[n]; // 0=none, 1=hair, 2=bang, 3=skirt, 4=wing/ear, 5=ribbon/tail, 6=breast
        for (int i = 0; i < n; i++)
        {
            var b = bones[i];
            if (IsCoreBodyHumanoid(b.HumanoidId) || b.IsIk)
                continue;
            matchedCat[i] = ClassifySwayBone(b.Name, b.EnglishName);
        }

        // Mark structural hub/container bones (e.g. Hair_root, Skirt_root, or bones branching into >= 3 sway children)
        var isHub = new bool[n];
        for (int i = 0; i < n; i++)
        {
            if (matchedCat[i] == 0) continue;
            if (HasHubName(bones[i].Name) || HasHubName(bones[i].EnglishName))
            {
                isHub[i] = true;
                continue;
            }
            var kids = children[i];
            if (kids != null)
            {
                int swayKids = 0;
                for (int k = 0; k < kids.Count; k++)
                    if (matchedCat[kids[k]] != 0) swayKids++;
                if (swayKids >= 3)
                    isHub[i] = true;
            }
        }

        var chains = new List<SpringChain>();
        var visited = new bool[n];

        void BuildChainFromRoot(int rootIdx, int cat)
        {
            var (stiff, drag, grav, hitR, maxSwingDeg, windSens, colMask) = GetCategoryDefaults(cat, m);
            float maxSwingRad = maxSwingDeg * Deg2Rad;
            var joints = new List<SpringJoint>(8);
            var stack = new Stack<(int Bone, int Depth)>();
            stack.Push((rootIdx, 0));
            visited[rootIdx] = true;

            while (stack.Count > 0)
            {
                var (bi, depth) = stack.Pop();
                if (depth > 32) continue;

                var reach = ComputeJointReach(skel, bi);
                if (reach != null)
                {
                    float frac = Math.Clamp(depth / 6f, 0f, 1f);
                    var (worldInertia, maxGlobalRad) = cat switch
                    {
                        1 or 2 => (0.25f + 0.12f * frac, (34f + 26f * frac) * Deg2Rad), // Hair / bangs
                        3 => (0.50f, 85f * Deg2Rad),                                    // Skirt / cape
                        6 => (0.22f, 22f * Deg2Rad),                                    // Breast
                        _ => (0.35f, 65f * Deg2Rad),                                    // Wings / ears / ribbons / tails
                    };
                    joints.Add(new SpringJoint(
                        bi,
                        reach.Value.LocalAxis,
                        reach.Value.Length,
                        stiff,
                        drag,
                        new Vector3(0f, -1f, 0f),
                        grav,
                        hitR,
                        0f,
                        colMask,
                        maxSwingRad,
                        windSens,
                        WorldInertia: worldInertia,
                        MaxGlobalRad: maxGlobalRad));
                }

                var kids = children[bi];
                if (kids == null) continue;
                for (int k = kids.Count - 1; k >= 0; k--)
                {
                    int ci = kids[k];
                    if (visited[ci] || isHub[ci]) continue;
                    if (IsCoreBodyHumanoid(bones[ci].HumanoidId) || bones[ci].IsIk) continue;
                    visited[ci] = true;
                    stack.Push((ci, depth + 1));
                }
            }

            if (joints.Count > 0)
            {
                var chain = new SpringChain
                {
                    Name = bones[rootIdx].Name,
                    Joints = joints.ToArray(),
                    Colliders = colArr,
                };
                PrepareChainColliders(skel, chain);
                chains.Add(chain);
            }
        }

        for (int i = 0; i < n; i++)
        {
            if (matchedCat[i] == 0 || isHub[i] || visited[i]) continue;
            int p = bones[i].ParentIndex;
            bool parentIsActiveSway = p >= 0 && p < n && matchedCat[p] != 0 && !isHub[p];
            if (parentIsActiveSway) continue;
            BuildChainFromRoot(i, matchedCat[i]);
        }

        outChains = chains.ToArray();
    }

    private static bool HasHubName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim().ToLowerInvariant();
        for (int i = 0; i < HubSuffixes.Length; i++)
        {
            if (s.EndsWith(HubSuffixes[i], StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static int ClassifySwayBone(string name, string englishName)
    {
        int c = MatchKeywords(name);
        if (c == 0 && !string.IsNullOrEmpty(englishName))
            c = MatchKeywords(englishName);
        return c;
    }

    private static int MatchKeywords(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        string s = raw.ToLowerInvariant();
        for (int i = 0; i < BreastKeywords.Length; i++)
            if (s.Contains(BreastKeywords[i], StringComparison.Ordinal)) return 6;
        for (int i = 0; i < FrontBangKeywords.Length; i++)
            if (s.Contains(FrontBangKeywords[i], StringComparison.Ordinal)) return 2;
        for (int i = 0; i < SkirtCapeKeywords.Length; i++)
            if (s.Contains(SkirtCapeKeywords[i], StringComparison.Ordinal)) return 3;
        for (int i = 0; i < HairKeywords.Length; i++)
            if (s.Contains(HairKeywords[i], StringComparison.Ordinal)) return 1;
        for (int i = 0; i < WingEarKeywords.Length; i++)
            if (s.Contains(WingEarKeywords[i], StringComparison.Ordinal)) return 4;
        for (int i = 0; i < RibbonTailKeywords.Length; i++)
            if (s.Contains(RibbonTailKeywords[i], StringComparison.Ordinal)) return 5;
        return 0;
    }

    private static (float Stiffness, float Drag, float Gravity, float HitRadius, float MaxSwingDeg, float WindSens, ushort ColMask) GetCategoryDefaults(int cat, float m)
        => cat switch
        {
            1 => (1.35f, 0.48f, 0.32f, 0.020f * m, 38f, 1.00f, 0xFFFF), // Hair
            2 => (2.20f, 0.58f, 0.18f, 0.016f * m, 18f, 0.65f, 0x0001), // Front bangs (collide head/torso only)
            3 => (1.85f, 0.58f, 0.12f, 0.030f * m, 34f, 0.65f, 0xFFFF), // Skirt / Cape (strong leg collision, low inward sag)
            4 => (2.20f, 0.52f, 0.12f, 0.020f * m, 22f, 0.45f, 0x0001), // Wing / Ear
            5 => (1.15f, 0.45f, 0.28f, 0.018f * m, 20f, 0.85f, 0xFFFF), // Ribbon / Tail
            6 => (4.80f, 0.75f, 0.05f, 0.020f * m, 12f, 0.08f, 0x0000), // Breast (stiff, damped, minimal wind)
            _ => (1.20f, 0.48f, 0.28f, 0.018f * m, 25f, 0.75f, 0xFFFF),
        };
}
