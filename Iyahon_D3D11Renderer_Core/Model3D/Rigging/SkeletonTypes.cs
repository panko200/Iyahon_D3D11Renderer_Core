using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.Rigging;

/// <summary>
/// Per-vertex skinning data (32 bytes, 16-byte aligned for GPU StructuredBuffer).
/// Supports up to 4 bone influences per vertex.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct VertexSkinData
{
    public uint Bone0;
    public uint Bone1;
    public uint Bone2;
    public uint Bone3;
    public float Weight0;
    public float Weight1;
    public float Weight2;
    public float Weight3;

    public float TotalWeight => Weight0 + Weight1 + Weight2 + Weight3;

    public void AddWeight(int boneIdx, float weight)
    {
        if (boneIdx < 0 || !float.IsFinite(weight) || weight <= 1e-6f)
            return;

        uint b = (uint)boneIdx;
        // Merge if bone already present
        if (Weight0 > 0f && Bone0 == b) { Weight0 += weight; return; }
        if (Weight1 > 0f && Bone1 == b) { Weight1 += weight; return; }
        if (Weight2 > 0f && Bone2 == b) { Weight2 += weight; return; }
        if (Weight3 > 0f && Bone3 == b) { Weight3 += weight; return; }

        // Place in empty slot
        if (Weight0 <= 0f) { Bone0 = b; Weight0 = weight; return; }
        if (Weight1 <= 0f) { Bone1 = b; Weight1 = weight; return; }
        if (Weight2 <= 0f) { Bone2 = b; Weight2 = weight; return; }
        if (Weight3 <= 0f) { Bone3 = b; Weight3 = weight; return; }

        // Replace smallest slot if incoming weight is larger
        int minSlot = 0;
        float minW = Weight0;
        if (Weight1 < minW) { minSlot = 1; minW = Weight1; }
        if (Weight2 < minW) { minSlot = 2; minW = Weight2; }
        if (Weight3 < minW) { minSlot = 3; minW = Weight3; }

        if (weight > minW)
        {
            switch (minSlot)
            {
                case 0: Bone0 = b; Weight0 = weight; break;
                case 1: Bone1 = b; Weight1 = weight; break;
                case 2: Bone2 = b; Weight2 = weight; break;
                case 3: Bone3 = b; Weight3 = weight; break;
            }
        }
    }

    public void Normalize()
    {
        if (Weight0 < 0f || !float.IsFinite(Weight0)) Weight0 = 0f;
        if (Weight1 < 0f || !float.IsFinite(Weight1)) Weight1 = 0f;
        if (Weight2 < 0f || !float.IsFinite(Weight2)) Weight2 = 0f;
        if (Weight3 < 0f || !float.IsFinite(Weight3)) Weight3 = 0f;

        float sum = Weight0 + Weight1 + Weight2 + Weight3;
        if (sum > 1e-6f)
        {
            float inv = 1f / sum;
            Weight0 *= inv;
            Weight1 *= inv;
            Weight2 *= inv;
            Weight3 *= inv;
        }
        else
        {
            Bone0 = Bone1 = Bone2 = Bone3 = 0;
            Weight0 = Weight1 = Weight2 = Weight3 = 0f;
        }
    }

    public int GetBone(int slot) => slot switch
    {
        0 => (int)Bone0,
        1 => (int)Bone1,
        2 => (int)Bone2,
        _ => (int)Bone3,
    };

    public float GetWeight(int slot) => slot switch
    {
        0 => Weight0,
        1 => Weight1,
        2 => Weight2,
        _ => Weight3,
    };
}

internal enum HumanoidBoneId
{
    None = 0,
    Root,
    Hips,
    Spine,
    Chest,
    UpperChest,
    Neck,
    Head,
    LeftEye,
    RightEye,
    LeftShoulder,
    LeftUpperArm,
    LeftLowerArm,
    LeftHand,
    RightShoulder,
    RightUpperArm,
    RightLowerArm,
    RightHand,
    LeftUpperLeg,
    LeftLowerLeg,
    LeftFoot,
    LeftToe,
    RightUpperLeg,
    RightLowerLeg,
    RightFoot,
    RightToe,
    LeftThumb1,
    LeftThumb2,
    LeftThumb3,
    LeftIndex1,
    LeftIndex2,
    LeftIndex3,
    LeftMiddle1,
    LeftMiddle2,
    LeftMiddle3,
    LeftRing1,
    LeftRing2,
    LeftRing3,
    LeftLittle1,
    LeftLittle2,
    LeftLittle3,
    RightThumb1,
    RightThumb2,
    RightThumb3,
    RightIndex1,
    RightIndex2,
    RightIndex3,
    RightMiddle1,
    RightMiddle2,
    RightMiddle3,
    RightRing1,
    RightRing2,
    RightRing3,
    RightLittle1,
    RightLittle2,
    RightLittle3,
}

internal sealed class PmxIkLink
{
    public int BoneIndex;
    public bool HasLimits;
    public Vector3 LimitMinRad;
    public Vector3 LimitMaxRad;
}

internal sealed class PmxIkData
{
    public int TargetBoneIndex;
    public int LoopCount;
    public float LimitAngleRad;
    public PmxIkLink[] Links = Array.Empty<PmxIkLink>();
}

internal sealed class SkeletonBone
{
    public int Index;
    public string Name = string.Empty;
    public string EnglishName = string.Empty;
    public int ParentIndex = -1;

    public Vector3 BindLocalPosition;
    public Quaternion BindLocalRotation = Quaternion.Identity;
    public Vector3 BindLocalScale = Vector3.One;
    public Matrix4x4 InverseBindMatrix = Matrix4x4.Identity;

    public Vector3 RestWorldPosition;
    public Quaternion RestWorldRotation = Quaternion.Identity;
    public Matrix4x4 RestWorldMatrix = Matrix4x4.Identity;
    public Vector3 RestTailPosition;
    public Vector3 RestLocalTailOffset;
    public int PrimaryChildIndex = -1;
    public bool HasExplicitTailOffset;
    public Vector3 ExplicitTailOffset;
    public int TailBoneIndex = -1;

    public bool IsVisible = true;
    public bool IsMovable;
    public bool IsRotatable = true;
    public bool IsIk;
    public int Layer;
    public HumanoidBoneId HumanoidId = HumanoidBoneId.None;

    // PMX Append (付与親)
    public int AppendParentIndex = -1;
    public float AppendRatio;
    public bool AppendRotation;
    public bool AppendTranslation;

    // PMX IK
    public PmxIkData? IkData;
}

internal sealed class SkeletonData
{
    public SkeletonBone[] Bones = Array.Empty<SkeletonBone>();
    public VertexSkinData[]? VertexWeights;
    public bool IsRightHandedSource = true;
    public Vector3 ModelForward { get; private set; } = Vector3.UnitZ;

    public int[] TopologicalOrder = Array.Empty<int>();
    public Matrix4x4[] RestWorldMatrices { get; private set; } = Array.Empty<Matrix4x4>();
    public int[][] BoneSubtreeOrder { get; private set; } = Array.Empty<int[]>();
    public Dictionary<string, int> NameToIndex { get; } = new(StringComparer.Ordinal);
    private Dictionary<string, int> _nameToIndexCI = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<HumanoidBoneId, int> HumanoidMap { get; } = new();
    public int[] IkBoneIndices { get; private set; } = Array.Empty<int>();
    public int[] AppendBoneIndices { get; private set; } = Array.Empty<int>();
    public List<TwoBoneIkConstraint>? TwoBoneIks { get; set; }
    public SpringBone.SpringChain[] SpringChains { get; set; } = Array.Empty<SpringBone.SpringChain>();
    public SpringBone.SpringCollider[] SpringColliders { get; set; } = Array.Empty<SpringBone.SpringCollider>();
    private SpringBone.SpringChain[]? _autoSpringChains;
    private SpringBone.SpringCollider[]? _autoSpringColliders;
    private bool _autoSpringBuilt;
    private bool _autoSpringMeshFitted;

    public bool HasExplicitSpringBones => SpringChains.Length > 0;

    public void EnsureAutoSpringBones(ModelVertex[]? meshVertices)
    {
        if (SpringChains.Length > 0)
            return;
        if (!_autoSpringBuilt || (!_autoSpringMeshFitted && meshVertices != null))
        {
            _autoSpringBuilt = true;
            _autoSpringMeshFitted = meshVertices != null;
            SpringBone.SpringBoneBuilder.BuildAutoSpringChains(this, meshVertices, out var chains, out var cols);
            _autoSpringChains = chains;
            _autoSpringColliders = cols;
        }
    }

    public SpringBone.SpringChain[] GetEffectiveSpringChains()
    {
        if (SpringChains.Length > 0)
            return SpringChains;
        if (!_autoSpringBuilt)
            EnsureAutoSpringBones(null);
        return _autoSpringChains ?? Array.Empty<SpringBone.SpringChain>();
    }

    public SpringBone.SpringCollider[] GetEffectiveSpringColliders()
    {
        if (SpringColliders.Length > 0)
            return SpringColliders;
        _ = GetEffectiveSpringChains();
        return _autoSpringColliders ?? Array.Empty<SpringBone.SpringCollider>();
    }

    public int FindBoneIndex(string? name)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        if (NameToIndex.TryGetValue(name, out int idx)) return idx;
        if (_nameToIndexCI.TryGetValue(name, out idx)) return idx;
        return -1;
    }

    public int FindHumanoidBone(HumanoidBoneId id)
        => HumanoidMap.TryGetValue(id, out int idx) ? idx : -1;

    public bool HasIk => IkBoneIndices.Length > 0;
    public bool HasAppend => AppendBoneIndices.Length > 0;
    public bool HasTwoBoneIk => TwoBoneIks is { Count: > 0 };

    public SkeletonData ShallowCloneWithOverrides(
        VertexSkinData[]? customWeights,
        List<TwoBoneIkConstraint>? twoBoneIks)
    {
        var copy = new SkeletonData
        {
            Bones = Bones,
            VertexWeights = customWeights ?? VertexWeights,
            IsRightHandedSource = IsRightHandedSource,
            ModelForward = ModelForward,
            TopologicalOrder = TopologicalOrder,
            RestWorldMatrices = RestWorldMatrices,
            BoneSubtreeOrder = BoneSubtreeOrder,
            IkBoneIndices = IkBoneIndices,
            AppendBoneIndices = AppendBoneIndices,
            SpringChains = SpringChains,
            SpringColliders = SpringColliders,
        };
        foreach (var kv in NameToIndex) copy.NameToIndex[kv.Key] = kv.Value;
        foreach (var kv in _nameToIndexCI) copy._nameToIndexCI[kv.Key] = kv.Value;
        foreach (var kv in HumanoidMap) copy.HumanoidMap[kv.Key] = kv.Value;
        if (twoBoneIks != null && twoBoneIks.Count > 0)
        {
            var list = new List<TwoBoneIkConstraint>(twoBoneIks.Count);
            for (int i = 0; i < twoBoneIks.Count; i++)
                list.Add(twoBoneIks[i].Clone());
            copy.TwoBoneIks = list;
        }
        return copy;
    }

    public void FinalizeSkeleton()
    {
        int n = Bones.Length;
        NameToIndex.Clear();
        _nameToIndexCI.Clear();
        HumanoidMap.Clear();

        for (int i = 0; i < n; i++)
        {
            var b = Bones[i];
            b.Index = i;
            if (!string.IsNullOrEmpty(b.Name) && !NameToIndex.ContainsKey(b.Name))
                NameToIndex[b.Name] = i;
            if (!string.IsNullOrEmpty(b.Name) && !_nameToIndexCI.ContainsKey(b.Name))
                _nameToIndexCI[b.Name] = i;
            if (!string.IsNullOrEmpty(b.EnglishName) && !_nameToIndexCI.ContainsKey(b.EnglishName))
                _nameToIndexCI[b.EnglishName] = i;

            if (b.ParentIndex >= n || b.ParentIndex == i)
                b.ParentIndex = -1;
        }

        // Build topological order (parents always before children) with cycle guard
        var order = new List<int>(n);
        var state = new byte[n]; // 0=unvisited, 1=visiting, 2=done
        void Visit(int idx)
        {
            if (state[idx] != 0) return;
            state[idx] = 1;
            int p = Bones[idx].ParentIndex;
            if (p >= 0 && p < n && state[p] != 1)
                Visit(p);
            state[idx] = 2;
            order.Add(idx);
        }
        for (int i = 0; i < n; i++) Visit(i);
        TopologicalOrder = order.ToArray();

        // Compute rest world matrices & head positions/rotations
        var restWorlds = new Matrix4x4[n];
        for (int k = 0; k < TopologicalOrder.Length; k++)
        {
            int i = TopologicalOrder[k];
            var b = Bones[i];
            Matrix4x4 local = Matrix4x4.CreateScale(b.BindLocalScale)
                            * Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(b.BindLocalRotation))
                            * Matrix4x4.CreateTranslation(b.BindLocalPosition);
            restWorlds[i] = (b.ParentIndex >= 0 && b.ParentIndex < n)
                ? local * restWorlds[b.ParentIndex]
                : local;

            b.RestWorldMatrix = restWorlds[i];
            b.RestWorldPosition = restWorlds[i].Translation;
            if (Matrix4x4.Decompose(restWorlds[i], out _, out var wRot, out _))
                b.RestWorldRotation = Quaternion.Normalize(wRot);
            else
                b.RestWorldRotation = Quaternion.Identity;
        }
        RestWorldMatrices = restWorlds;

        // Populate Humanoid bone mapping FIRST so PrimaryChildIndex can pick anatomical successors
        for (int i = 0; i < n; i++)
        {
            var b = Bones[i];
            if (b.HumanoidId != HumanoidBoneId.None && !HumanoidMap.ContainsKey(b.HumanoidId))
                HumanoidMap[b.HumanoidId] = i;
        }
        for (int i = 0; i < n; i++)
        {
            var b = Bones[i];
            if (b.HumanoidId == HumanoidBoneId.None)
            {
                var inferred = ClassifyHumanoidBone(b.Name);
                if (inferred == HumanoidBoneId.None && !string.IsNullOrEmpty(b.EnglishName))
                    inferred = ClassifyHumanoidBone(b.EnglishName);
                if (inferred != HumanoidBoneId.None)
                    b.HumanoidId = inferred;
            }
            if (b.HumanoidId != HumanoidBoneId.None && !HumanoidMap.ContainsKey(b.HumanoidId))
                HumanoidMap[b.HumanoidId] = i;
        }

        // Compute model forward direction from shoulder/arm/leg left-right axis
        // (PMX/PMD are converted to right-handed +X=Left, +Y=Up, +Z=Forward at parse time.)
        {
            int leftRef = FindHumanoidBone(HumanoidBoneId.LeftUpperArm);
            if (leftRef < 0) leftRef = FindHumanoidBone(HumanoidBoneId.LeftShoulder);
            if (leftRef < 0) leftRef = FindHumanoidBone(HumanoidBoneId.LeftUpperLeg);

            int rightRef = FindHumanoidBone(HumanoidBoneId.RightUpperArm);
            if (rightRef < 0) rightRef = FindHumanoidBone(HumanoidBoneId.RightShoulder);
            if (rightRef < 0) rightRef = FindHumanoidBone(HumanoidBoneId.RightUpperLeg);

            Vector3 fwd = Vector3.UnitZ;
            if (leftRef >= 0 && rightRef >= 0)
            {
                Vector3 leftVec = Bones[leftRef].RestWorldPosition - Bones[rightRef].RestWorldPosition;
                leftVec.Y = 0f;
                if (leftVec.LengthSquared() > 1e-6f)
                {
                    leftVec = Vector3.Normalize(leftVec);
                    Vector3 c = Vector3.Cross(leftVec, Vector3.UnitY);
                    if (c.LengthSquared() > 1e-6f)
                        fwd = Vector3.Normalize(c);
                }
            }
            ModelForward = fwd;
        }

        // Collect all direct children per bone
        var childrenOf = new List<int>[n];
        for (int i = 0; i < n; i++)
        {
            int p = Bones[i].ParentIndex;
            if (p >= 0 && p < n)
                (childrenOf[p] ??= new List<int>(2)).Add(i);
        }

        bool IsDescendantOf(int candidateIdx, int ancestorIdx)
        {
            int cur = Bones[candidateIdx].ParentIndex;
            int guard = 0;
            while (cur >= 0 && cur < n && guard++ < 64)
            {
                if (cur == ancestorIdx) return true;
                cur = Bones[cur].ParentIndex;
            }
            return false;
        }

        // Estimate bone tails for X-Ray octahedral visualization
        float maxSpan = 0.01f;
        for (int i = 0; i < n; i++)
        {
            var b = Bones[i];
            if (b.ParentIndex >= 0)
            {
                float d = Vector3.Distance(b.RestWorldPosition, Bones[b.ParentIndex].RestWorldPosition);
                if (d > maxSpan && d < 100f) maxSpan = d;
            }
        }
        float defaultBoneLen = Math.Clamp(maxSpan * 0.35f, 0.02f, 2.0f);

        for (int i = 0; i < n; i++)
        {
            var b = Bones[i];
            int primary = -1;
            bool isTerminalHumanoid = IsTerminalOrFixedAxisHumanoid(b.HumanoidId);

            // 1. Explicit tail bone index (PMX) if non-zero distance
            if (b.TailBoneIndex >= 0 && b.TailBoneIndex < n &&
                Vector3.DistanceSquared(b.RestWorldPosition, Bones[b.TailBoneIndex].RestWorldPosition) > 1e-6f)
            {
                primary = b.TailBoneIndex;
            }

            var kids = childrenOf[i];
            if (primary < 0 && !isTerminalHumanoid && b.HumanoidId != HumanoidBoneId.None)
            {
                // 2a. Direct child matching anatomical Humanoid successor
                if (kids != null && kids.Count > 0)
                {
                    foreach (int ci in kids)
                    {
                        if (IsAnatomicalSuccessor(b.HumanoidId, Bones[ci].HumanoidId) &&
                            Vector3.DistanceSquared(b.RestWorldPosition, Bones[ci].RestWorldPosition) > 1e-6f)
                        {
                            primary = ci;
                            break;
                        }
                    }

                    // Hand fallback order: Middle1 -> Index1 -> Ring1
                    if (primary < 0 && b.HumanoidId is HumanoidBoneId.LeftHand or HumanoidBoneId.RightHand)
                    {
                        HumanoidBoneId[] handOrder = b.HumanoidId == HumanoidBoneId.LeftHand
                            ? new[] { HumanoidBoneId.LeftMiddle1, HumanoidBoneId.LeftIndex1, HumanoidBoneId.LeftRing1 }
                            : new[] { HumanoidBoneId.RightMiddle1, HumanoidBoneId.RightIndex1, HumanoidBoneId.RightRing1 };
                        foreach (var hid in handOrder)
                        {
                            int hIdx = FindHumanoidBone(hid);
                            if (hIdx >= 0 && IsDescendantOf(hIdx, i) &&
                                Vector3.DistanceSquared(b.RestWorldPosition, Bones[hIdx].RestWorldPosition) > 1e-6f)
                            {
                                primary = hIdx;
                                break;
                            }
                        }
                    }
                }

                // 2b. Descendant matching anatomical successor via HumanoidMap (skips intermediate twist/helper bones)
                if (primary < 0)
                {
                    foreach (var kv in HumanoidMap)
                    {
                        if (!IsAnatomicalSuccessor(b.HumanoidId, kv.Key)) continue;
                        int cand = kv.Value;
                        if (cand >= 0 && cand < n && IsDescendantOf(cand, i) &&
                            Vector3.DistanceSquared(b.RestWorldPosition, Bones[cand].RestWorldPosition) > 1e-6f)
                        {
                            primary = cand;
                            break;
                        }
                    }
                }
            }
            else if (primary < 0 && b.HumanoidId == HumanoidBoneId.None && kids != null && kids.Count > 0)
            {
                // Non-Humanoid bone: pick furthest non-zero direct child
                float bestD = 1e-6f;
                foreach (int ci in kids)
                {
                    float d2 = Vector3.DistanceSquared(b.RestWorldPosition, Bones[ci].RestWorldPosition);
                    if (d2 > bestD)
                    {
                        bestD = d2;
                        primary = ci;
                    }
                }
            }

            b.PrimaryChildIndex = primary;

            if (primary >= 0)
            {
                b.RestTailPosition = Bones[primary].RestWorldPosition;
            }
            else if (b.HasExplicitTailOffset && b.ExplicitTailOffset.LengthSquared() > 1e-6f)
            {
                b.RestTailPosition = b.RestWorldPosition + Vector3.TransformNormal(b.ExplicitTailOffset, restWorlds[i]);
            }
            else if (b.HumanoidId == HumanoidBoneId.Head)
            {
                int neckIdx = FindHumanoidBone(HumanoidBoneId.Neck);
                Vector3 dir = Vector3.UnitY;
                float len = defaultBoneLen * 1.1f;
                if (neckIdx >= 0)
                {
                    Vector3 nv = b.RestWorldPosition - Bones[neckIdx].RestWorldPosition;
                    float nLen = nv.Length();
                    if (nLen > 1e-4f)
                    {
                        Vector3 nd = nv / nLen;
                        if (nd.Y < 0.5f)
                            nd = Vector3.Normalize(nd * 0.5f + Vector3.UnitY * 0.5f);
                        dir = nd;
                        len = Math.Clamp(nLen * 1.4f, defaultBoneLen * 0.65f, defaultBoneLen * 1.4f);
                    }
                }
                b.RestTailPosition = b.RestWorldPosition + dir * len;
            }
            else if (b.HumanoidId is HumanoidBoneId.LeftEye or HumanoidBoneId.RightEye)
            {
                b.RestTailPosition = b.RestWorldPosition + ModelForward * (defaultBoneLen * 0.35f);
            }
            else if (b.HumanoidId is HumanoidBoneId.LeftToe or HumanoidBoneId.RightToe)
            {
                Vector3 dir = ModelForward;
                if (b.ParentIndex >= 0)
                {
                    Vector3 pv = b.RestWorldPosition - Bones[b.ParentIndex].RestWorldPosition;
                    pv.Y = 0f;
                    if (pv.LengthSquared() > 1e-6f)
                        dir = Vector3.Normalize(pv);
                }
                b.RestTailPosition = b.RestWorldPosition + dir * (defaultBoneLen * 0.35f);
            }
            else if (b.HumanoidId is HumanoidBoneId.LeftFoot or HumanoidBoneId.RightFoot)
            {
                Vector3 dir = Vector3.Normalize(ModelForward - Vector3.UnitY * 0.15f);
                b.RestTailPosition = b.RestWorldPosition + dir * (defaultBoneLen * 0.55f);
            }
            else if (b.HumanoidId is HumanoidBoneId.LeftHand or HumanoidBoneId.RightHand)
            {
                Vector3 sumPos = Vector3.Zero;
                int fCount = 0;
                if (kids != null)
                {
                    foreach (int ci in kids)
                    {
                        if (IsFingerProximal(Bones[ci].HumanoidId) &&
                            Vector3.DistanceSquared(b.RestWorldPosition, Bones[ci].RestWorldPosition) > 1e-6f)
                        {
                            sumPos += Bones[ci].RestWorldPosition;
                            fCount++;
                        }
                    }
                }
                if (fCount > 0)
                {
                    b.RestTailPosition = sumPos / fCount;
                }
                else
                {
                    int lowerIdx = FindHumanoidBone(b.HumanoidId == HumanoidBoneId.LeftHand
                        ? HumanoidBoneId.LeftLowerArm
                        : HumanoidBoneId.RightLowerArm);
                    Vector3 dir = lowerIdx >= 0 && Vector3.DistanceSquared(b.RestWorldPosition, Bones[lowerIdx].RestWorldPosition) > 1e-6f
                        ? Vector3.Normalize(b.RestWorldPosition - Bones[lowerIdx].RestWorldPosition)
                        : (b.ParentIndex >= 0 && Vector3.DistanceSquared(b.RestWorldPosition, Bones[b.ParentIndex].RestWorldPosition) > 1e-6f
                            ? Vector3.Normalize(b.RestWorldPosition - Bones[b.ParentIndex].RestWorldPosition)
                            : Vector3.UnitX);
                    b.RestTailPosition = b.RestWorldPosition + dir * (defaultBoneLen * 0.45f);
                }
            }
            else if (b.HumanoidId is HumanoidBoneId.LeftThumb3 or HumanoidBoneId.LeftIndex3 or HumanoidBoneId.LeftMiddle3
                     or HumanoidBoneId.LeftRing3 or HumanoidBoneId.LeftLittle3
                     or HumanoidBoneId.RightThumb3 or HumanoidBoneId.RightIndex3 or HumanoidBoneId.RightMiddle3
                     or HumanoidBoneId.RightRing3 or HumanoidBoneId.RightLittle3)
            {
                Vector3 dir = Vector3.UnitY;
                float len = defaultBoneLen * 0.35f;
                if (b.ParentIndex >= 0)
                {
                    Vector3 pv = b.RestWorldPosition - Bones[b.ParentIndex].RestWorldPosition;
                    float pLen = pv.Length();
                    if (pLen > 1e-4f)
                    {
                        dir = pv / pLen;
                        len = MathF.Min(pLen * 0.65f, defaultBoneLen * 0.35f);
                    }
                }
                b.RestTailPosition = b.RestWorldPosition + dir * len;
            }
            else if (b.HumanoidId is HumanoidBoneId.Root or HumanoidBoneId.Hips)
            {
                b.RestTailPosition = b.RestWorldPosition + Vector3.UnitY * defaultBoneLen;
            }
            else if (b.ParentIndex >= 0)
            {
                Vector3 dir = b.RestWorldPosition - Bones[b.ParentIndex].RestWorldPosition;
                float len = dir.Length();
                if (len > 1e-4f)
                    b.RestTailPosition = b.RestWorldPosition + (dir / len) * MathF.Min(len * 0.6f, defaultBoneLen);
                else
                    b.RestTailPosition = b.RestWorldPosition + Vector3.UnitY * defaultBoneLen;
            }
            else
            {
                b.RestTailPosition = b.RestWorldPosition + Vector3.UnitY * defaultBoneLen;
            }

            // Store tail offset in BONE LOCAL space so leaf bones orient cleanly when posed
            Vector3 worldTailVec = b.RestTailPosition - b.RestWorldPosition;
            b.RestLocalTailOffset = Matrix4x4.Invert(restWorlds[i], out var invRestW)
                ? Vector3.TransformNormal(worldTailVec, invRestW)
                : worldTailVec;
        }

        // Collect IK & Append bone lists sorted by layer then index
        var ikList = new List<int>();
        var appendList = new List<int>();
        for (int i = 0; i < n; i++)
        {
            var b = Bones[i];
            if (b.IsIk && b.IkData != null && b.IkData.Links.Length > 0 &&
                b.IkData.TargetBoneIndex >= 0 && b.IkData.TargetBoneIndex < n)
            {
                ikList.Add(i);
            }
            if ((b.AppendRotation || b.AppendTranslation) &&
                b.AppendParentIndex >= 0 && b.AppendParentIndex < n &&
                MathF.Abs(b.AppendRatio) > 1e-5f)
            {
                appendList.Add(i);
            }
        }
        ikList.Sort((a, b) =>
        {
            int c = Bones[a].Layer.CompareTo(Bones[b].Layer);
            return c != 0 ? c : a.CompareTo(b);
        });
        appendList.Sort((a, b) =>
        {
            int c = Bones[a].Layer.CompareTo(Bones[b].Layer);
            return c != 0 ? c : a.CompareTo(b);
        });
        IkBoneIndices = ikList.ToArray();
        AppendBoneIndices = appendList.ToArray();

        // Precompute topological subtree order per bone for fast incremental IK updates
        var subtrees = new int[n][];
        var inSub = new bool[n];
        var queue = new Queue<int>(32);
        var subList = new List<int>(32);
        for (int i = 0; i < n; i++)
        {
            Array.Clear(inSub, 0, n);
            queue.Clear();
            subList.Clear();

            inSub[i] = true;
            queue.Enqueue(i);
            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                var kids = childrenOf[cur];
                if (kids == null) continue;
                for (int c = 0; c < kids.Count; c++)
                {
                    int childIdx = kids[c];
                    if (!inSub[childIdx])
                    {
                        inSub[childIdx] = true;
                        queue.Enqueue(childIdx);
                    }
                }
            }

            // Guarantee exact parent-before-child ordering matching TopologicalOrder
            for (int k = 0; k < TopologicalOrder.Length; k++)
            {
                int tIdx = TopologicalOrder[k];
                if (inSub[tIdx])
                    subList.Add(tIdx);
            }
            subtrees[i] = subList.ToArray();
        }
        BoneSubtreeOrder = subtrees;
    }

    private static bool IsTerminalOrFixedAxisHumanoid(HumanoidBoneId id) => id is
        HumanoidBoneId.Head or HumanoidBoneId.LeftEye or HumanoidBoneId.RightEye or
        HumanoidBoneId.LeftToe or HumanoidBoneId.RightToe or
        HumanoidBoneId.LeftThumb3 or HumanoidBoneId.LeftIndex3 or HumanoidBoneId.LeftMiddle3 or
        HumanoidBoneId.LeftRing3 or HumanoidBoneId.LeftLittle3 or
        HumanoidBoneId.RightThumb3 or HumanoidBoneId.RightIndex3 or HumanoidBoneId.RightMiddle3 or
        HumanoidBoneId.RightRing3 or HumanoidBoneId.RightLittle3;

    private static bool IsFingerProximal(HumanoidBoneId id) => id is
        HumanoidBoneId.LeftIndex1 or HumanoidBoneId.LeftMiddle1 or HumanoidBoneId.LeftRing1 or HumanoidBoneId.LeftLittle1 or
        HumanoidBoneId.RightIndex1 or HumanoidBoneId.RightMiddle1 or HumanoidBoneId.RightRing1 or HumanoidBoneId.RightLittle1;

    private static bool IsAnatomicalSuccessor(HumanoidBoneId parent, HumanoidBoneId child) => (parent, child) switch
    {
        (HumanoidBoneId.Root, HumanoidBoneId.Hips) => true,
        (HumanoidBoneId.Hips, HumanoidBoneId.Spine) => true,
        (HumanoidBoneId.Spine, HumanoidBoneId.Chest) => true,
        (HumanoidBoneId.Spine, HumanoidBoneId.UpperChest) => true,
        (HumanoidBoneId.Chest, HumanoidBoneId.UpperChest) => true,
        (HumanoidBoneId.Chest, HumanoidBoneId.Neck) => true,
        (HumanoidBoneId.UpperChest, HumanoidBoneId.Neck) => true,
        (HumanoidBoneId.Neck, HumanoidBoneId.Head) => true,
        (HumanoidBoneId.LeftShoulder, HumanoidBoneId.LeftUpperArm) => true,
        (HumanoidBoneId.LeftUpperArm, HumanoidBoneId.LeftLowerArm) => true,
        (HumanoidBoneId.LeftLowerArm, HumanoidBoneId.LeftHand) => true,
        (HumanoidBoneId.LeftHand, HumanoidBoneId.LeftMiddle1) => true,
        (HumanoidBoneId.RightShoulder, HumanoidBoneId.RightUpperArm) => true,
        (HumanoidBoneId.RightUpperArm, HumanoidBoneId.RightLowerArm) => true,
        (HumanoidBoneId.RightLowerArm, HumanoidBoneId.RightHand) => true,
        (HumanoidBoneId.RightHand, HumanoidBoneId.RightMiddle1) => true,
        (HumanoidBoneId.LeftUpperLeg, HumanoidBoneId.LeftLowerLeg) => true,
        (HumanoidBoneId.LeftLowerLeg, HumanoidBoneId.LeftFoot) => true,
        (HumanoidBoneId.LeftFoot, HumanoidBoneId.LeftToe) => true,
        (HumanoidBoneId.RightUpperLeg, HumanoidBoneId.RightLowerLeg) => true,
        (HumanoidBoneId.RightLowerLeg, HumanoidBoneId.RightFoot) => true,
        (HumanoidBoneId.RightFoot, HumanoidBoneId.RightToe) => true,
        (HumanoidBoneId.LeftThumb1, HumanoidBoneId.LeftThumb2) => true,
        (HumanoidBoneId.LeftThumb2, HumanoidBoneId.LeftThumb3) => true,
        (HumanoidBoneId.LeftIndex1, HumanoidBoneId.LeftIndex2) => true,
        (HumanoidBoneId.LeftIndex2, HumanoidBoneId.LeftIndex3) => true,
        (HumanoidBoneId.LeftMiddle1, HumanoidBoneId.LeftMiddle2) => true,
        (HumanoidBoneId.LeftMiddle2, HumanoidBoneId.LeftMiddle3) => true,
        (HumanoidBoneId.LeftRing1, HumanoidBoneId.LeftRing2) => true,
        (HumanoidBoneId.LeftRing2, HumanoidBoneId.LeftRing3) => true,
        (HumanoidBoneId.LeftLittle1, HumanoidBoneId.LeftLittle2) => true,
        (HumanoidBoneId.LeftLittle2, HumanoidBoneId.LeftLittle3) => true,
        (HumanoidBoneId.RightThumb1, HumanoidBoneId.RightThumb2) => true,
        (HumanoidBoneId.RightThumb2, HumanoidBoneId.RightThumb3) => true,
        (HumanoidBoneId.RightIndex1, HumanoidBoneId.RightIndex2) => true,
        (HumanoidBoneId.RightIndex2, HumanoidBoneId.RightIndex3) => true,
        (HumanoidBoneId.RightMiddle1, HumanoidBoneId.RightMiddle2) => true,
        (HumanoidBoneId.RightMiddle2, HumanoidBoneId.RightMiddle3) => true,
        (HumanoidBoneId.RightRing1, HumanoidBoneId.RightRing2) => true,
        (HumanoidBoneId.RightRing2, HumanoidBoneId.RightRing3) => true,
        (HumanoidBoneId.RightLittle1, HumanoidBoneId.RightLittle2) => true,
        (HumanoidBoneId.RightLittle2, HumanoidBoneId.RightLittle3) => true,
        _ => false,
    };

    public bool IsMajorBone(int index)
    {
        if ((uint)index >= (uint)Bones.Length) return false;
        var b = Bones[index];
        if (b.HumanoidId != HumanoidBoneId.None || b.IsIk) return true;
        string n = b.Name;
        return n is "全ての親" or "センター" or "グルーブ" or "腰" or "操作中心" or "下半身" or "上半身" or "上半身2" or "上半身3"
            or "左足IK親" or "右足IK親" or "左足ＩＫ" or "右足ＩＫ" or "左つま先ＩＫ" or "右つま先ＩＫ"
            || n.Equals("Root", StringComparison.OrdinalIgnoreCase)
            || n.Equals("Hips", StringComparison.OrdinalIgnoreCase)
            || n.Equals("Armature", StringComparison.OrdinalIgnoreCase);
    }

    public static HumanoidBoneId ClassifyHumanoidBone(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return HumanoidBoneId.None;
        string s = rawName.Trim();

        // Exact Japanese MMD bone names
        switch (s)
        {
            case "全ての親": return HumanoidBoneId.Root;
            case "センター": return HumanoidBoneId.Hips;
            case "下半身": return HumanoidBoneId.Hips;
            case "上半身": return HumanoidBoneId.Spine;
            case "上半身2": return HumanoidBoneId.Chest;
            case "上半身3": return HumanoidBoneId.UpperChest;
            case "首": return HumanoidBoneId.Neck;
            case "頭": return HumanoidBoneId.Head;
            case "左目": return HumanoidBoneId.LeftEye;
            case "右目": return HumanoidBoneId.RightEye;
            case "左肩": return HumanoidBoneId.LeftShoulder;
            case "左腕": return HumanoidBoneId.LeftUpperArm;
            case "左ひじ": return HumanoidBoneId.LeftLowerArm;
            case "左手首": return HumanoidBoneId.LeftHand;
            case "右肩": return HumanoidBoneId.RightShoulder;
            case "右腕": return HumanoidBoneId.RightUpperArm;
            case "右ひじ": return HumanoidBoneId.RightLowerArm;
            case "右手首": return HumanoidBoneId.RightHand;
            case "左足": return HumanoidBoneId.LeftUpperLeg;
            case "左ひざ": return HumanoidBoneId.LeftLowerLeg;
            case "左足首": return HumanoidBoneId.LeftFoot;
            case "左つま先": return HumanoidBoneId.LeftToe;
            case "右足": return HumanoidBoneId.RightUpperLeg;
            case "右ひざ": return HumanoidBoneId.RightLowerLeg;
            case "右足首": return HumanoidBoneId.RightFoot;
            case "右つま先": return HumanoidBoneId.RightToe;
            case "左親指０": case "左親指1": return HumanoidBoneId.LeftThumb1;
            case "左親指１": case "左親指2": return HumanoidBoneId.LeftThumb2;
            case "左親指２": case "左親指3": return HumanoidBoneId.LeftThumb3;
            case "左人指１": return HumanoidBoneId.LeftIndex1;
            case "左人指２": return HumanoidBoneId.LeftIndex2;
            case "左人指３": return HumanoidBoneId.LeftIndex3;
            case "左中指１": return HumanoidBoneId.LeftMiddle1;
            case "左中指２": return HumanoidBoneId.LeftMiddle2;
            case "左中指３": return HumanoidBoneId.LeftMiddle3;
            case "左薬指１": return HumanoidBoneId.LeftRing1;
            case "左薬指２": return HumanoidBoneId.LeftRing2;
            case "左薬指３": return HumanoidBoneId.LeftRing3;
            case "左小指１": return HumanoidBoneId.LeftLittle1;
            case "左小指２": return HumanoidBoneId.LeftLittle2;
            case "左小指３": return HumanoidBoneId.LeftLittle3;
            case "右親指０": case "右親指1": return HumanoidBoneId.RightThumb1;
            case "右親指１": case "右親指2": return HumanoidBoneId.RightThumb2;
            case "右親指２": case "右親指3": return HumanoidBoneId.RightThumb3;
            case "右人指１": return HumanoidBoneId.RightIndex1;
            case "右人指２": return HumanoidBoneId.RightIndex2;
            case "右人指３": return HumanoidBoneId.RightIndex3;
            case "右中指１": return HumanoidBoneId.RightMiddle1;
            case "右中指２": return HumanoidBoneId.RightMiddle2;
            case "右中指３": return HumanoidBoneId.RightMiddle3;
            case "右薬指１": return HumanoidBoneId.RightRing1;
            case "右薬指２": return HumanoidBoneId.RightRing2;
            case "右薬指３": return HumanoidBoneId.RightRing3;
            case "右小指１": return HumanoidBoneId.RightLittle1;
            case "右小指２": return HumanoidBoneId.RightLittle2;
            case "右小指３": return HumanoidBoneId.RightLittle3;
        }

        // Normalize Unity / VRChat / Blender / Mixamo bone names
        string l = s.ToLowerInvariant();
        if (l.StartsWith("mixamorig:", StringComparison.Ordinal))
            l = l.Substring("mixamorig:".Length);
        l = l.Replace(" ", "").Replace("-", "_").Replace(".", "_");

        if (l is "root") return HumanoidBoneId.Root;
        if (l is "hips" or "pelvis" or "bip_pelvis") return HumanoidBoneId.Hips;
        if (l is "spine" or "spine_01" or "spine1" or "waist") return HumanoidBoneId.Spine;
        if (l is "chest" or "spine_02" or "spine2") return HumanoidBoneId.Chest;
        if (l is "upperchest" or "upper_chest" or "spine_03" or "spine3") return HumanoidBoneId.UpperChest;
        if (l is "neck" or "neck_01") return HumanoidBoneId.Neck;
        if (l is "head") return HumanoidBoneId.Head;

        bool isLeft = l.EndsWith("_l", StringComparison.Ordinal) || l.EndsWith(".l", StringComparison.Ordinal) ||
                      l.StartsWith("left", StringComparison.Ordinal) || l.StartsWith("l_", StringComparison.Ordinal);
        bool isRight = l.EndsWith("_r", StringComparison.Ordinal) || l.EndsWith(".r", StringComparison.Ordinal) ||
                       l.StartsWith("right", StringComparison.Ordinal) || l.StartsWith("r_", StringComparison.Ordinal);

        if (!isLeft && !isRight) return HumanoidBoneId.None;

        string core = l;
        if (core.EndsWith("_l", StringComparison.Ordinal) || core.EndsWith("_r", StringComparison.Ordinal))
            core = core.Substring(0, core.Length - 2);
        else if (core.StartsWith("left_", StringComparison.Ordinal))
            core = core.Substring(5);
        else if (core.StartsWith("right_", StringComparison.Ordinal))
            core = core.Substring(6);
        else if (core.StartsWith("left", StringComparison.Ordinal))
            core = core.Substring(4);
        else if (core.StartsWith("right", StringComparison.Ordinal))
            core = core.Substring(5);
        else if (core.StartsWith("l_", StringComparison.Ordinal) || core.StartsWith("r_", StringComparison.Ordinal))
            core = core.Substring(2);
        core = core.Replace("_", "");

        return core switch
        {
            "eye" => isLeft ? HumanoidBoneId.LeftEye : HumanoidBoneId.RightEye,
            "shoulder" or "clavicle" => isLeft ? HumanoidBoneId.LeftShoulder : HumanoidBoneId.RightShoulder,
            "upperarm" or "arm" => isLeft ? HumanoidBoneId.LeftUpperArm : HumanoidBoneId.RightUpperArm,
            "lowerarm" or "forearm" or "elbow" => isLeft ? HumanoidBoneId.LeftLowerArm : HumanoidBoneId.RightLowerArm,
            "hand" or "wrist" => isLeft ? HumanoidBoneId.LeftHand : HumanoidBoneId.RightHand,
            "upperleg" or "upleg" or "thigh" => isLeft ? HumanoidBoneId.LeftUpperLeg : HumanoidBoneId.RightUpperLeg,
            "lowerleg" or "leg" or "calf" or "shin" or "knee" => isLeft ? HumanoidBoneId.LeftLowerLeg : HumanoidBoneId.RightLowerLeg,
            "foot" or "ankle" => isLeft ? HumanoidBoneId.LeftFoot : HumanoidBoneId.RightFoot,
            "toe" or "toes" or "toebase" => isLeft ? HumanoidBoneId.LeftToe : HumanoidBoneId.RightToe,
            "thumb1" or "thumbproximal" or "thumb01" => isLeft ? HumanoidBoneId.LeftThumb1 : HumanoidBoneId.RightThumb1,
            "thumb2" or "thumbintermediate" or "thumb02" => isLeft ? HumanoidBoneId.LeftThumb2 : HumanoidBoneId.RightThumb2,
            "thumb3" or "thumbdistal" or "thumb03" => isLeft ? HumanoidBoneId.LeftThumb3 : HumanoidBoneId.RightThumb3,
            "index1" or "indexproximal" or "index01" => isLeft ? HumanoidBoneId.LeftIndex1 : HumanoidBoneId.RightIndex1,
            "index2" or "indexintermediate" or "index02" => isLeft ? HumanoidBoneId.LeftIndex2 : HumanoidBoneId.RightIndex2,
            "index3" or "indexdistal" or "index03" => isLeft ? HumanoidBoneId.LeftIndex3 : HumanoidBoneId.RightIndex3,
            "middle1" or "middleproximal" or "middle01" => isLeft ? HumanoidBoneId.LeftMiddle1 : HumanoidBoneId.RightMiddle1,
            "middle2" or "middleintermediate" or "middle02" => isLeft ? HumanoidBoneId.LeftMiddle2 : HumanoidBoneId.RightMiddle2,
            "middle3" or "middledistal" or "middle03" => isLeft ? HumanoidBoneId.LeftMiddle3 : HumanoidBoneId.RightMiddle3,
            "ring1" or "ringproximal" or "ring01" => isLeft ? HumanoidBoneId.LeftRing1 : HumanoidBoneId.RightRing1,
            "ring2" or "ringintermediate" or "ring02" => isLeft ? HumanoidBoneId.LeftRing2 : HumanoidBoneId.RightRing2,
            "ring3" or "ringdistal" or "ring03" => isLeft ? HumanoidBoneId.LeftRing3 : HumanoidBoneId.RightRing3,
            "little1" or "pinky1" or "littleproximal" or "little01" => isLeft ? HumanoidBoneId.LeftLittle1 : HumanoidBoneId.RightLittle1,
            "little2" or "pinky2" or "littleintermediate" or "little02" => isLeft ? HumanoidBoneId.LeftLittle2 : HumanoidBoneId.RightLittle2,
            "little3" or "pinky3" or "littledistal" or "little03" => isLeft ? HumanoidBoneId.LeftLittle3 : HumanoidBoneId.RightLittle3,
            _ => HumanoidBoneId.None,
        };
    }

    public static HumanoidBoneId ClassifyVrmBoneName(string? vrmKey)
    {
        if (string.IsNullOrWhiteSpace(vrmKey)) return HumanoidBoneId.None;
        return vrmKey.Trim().ToLowerInvariant() switch
        {
            "hips" => HumanoidBoneId.Hips,
            "spine" => HumanoidBoneId.Spine,
            "chest" => HumanoidBoneId.Chest,
            "upperchest" => HumanoidBoneId.UpperChest,
            "neck" => HumanoidBoneId.Neck,
            "head" => HumanoidBoneId.Head,
            "lefteye" => HumanoidBoneId.LeftEye,
            "righteye" => HumanoidBoneId.RightEye,
            "leftshoulder" => HumanoidBoneId.LeftShoulder,
            "leftupperarm" => HumanoidBoneId.LeftUpperArm,
            "leftlowerarm" => HumanoidBoneId.LeftLowerArm,
            "lefthand" => HumanoidBoneId.LeftHand,
            "rightshoulder" => HumanoidBoneId.RightShoulder,
            "rightupperarm" => HumanoidBoneId.RightUpperArm,
            "rightlowerarm" => HumanoidBoneId.RightLowerArm,
            "righthand" => HumanoidBoneId.RightHand,
            "leftupperleg" => HumanoidBoneId.LeftUpperLeg,
            "leftlowerleg" => HumanoidBoneId.LeftLowerLeg,
            "leftfoot" => HumanoidBoneId.LeftFoot,
            "lefttoes" => HumanoidBoneId.LeftToe,
            "rightupperleg" => HumanoidBoneId.RightUpperLeg,
            "rightlowerleg" => HumanoidBoneId.RightLowerLeg,
            "rightfoot" => HumanoidBoneId.RightFoot,
            "righttoes" => HumanoidBoneId.RightToe,
            "leftthumbmetacarpal" or "leftthumbproximal" => HumanoidBoneId.LeftThumb1,
            "leftthumbintermediate" => HumanoidBoneId.LeftThumb2,
            "leftthumbdistal" => HumanoidBoneId.LeftThumb3,
            "leftindexproximal" => HumanoidBoneId.LeftIndex1,
            "leftindexintermediate" => HumanoidBoneId.LeftIndex2,
            "leftindexdistal" => HumanoidBoneId.LeftIndex3,
            "leftmiddleproximal" => HumanoidBoneId.LeftMiddle1,
            "leftmiddleintermediate" => HumanoidBoneId.LeftMiddle2,
            "leftmiddledistal" => HumanoidBoneId.LeftMiddle3,
            "leftringproximal" => HumanoidBoneId.LeftRing1,
            "leftringintermediate" => HumanoidBoneId.LeftRing2,
            "leftringdistal" => HumanoidBoneId.LeftRing3,
            "leftlittleproximal" => HumanoidBoneId.LeftLittle1,
            "leftlittleintermediate" => HumanoidBoneId.LeftLittle2,
            "leftlittledistal" => HumanoidBoneId.LeftLittle3,
            "rightthumbmetacarpal" or "rightthumbproximal" => HumanoidBoneId.RightThumb1,
            "rightthumbintermediate" => HumanoidBoneId.RightThumb2,
            "rightthumbdistal" => HumanoidBoneId.RightThumb3,
            "rightindexproximal" => HumanoidBoneId.RightIndex1,
            "rightindexintermediate" => HumanoidBoneId.RightIndex2,
            "rightindexdistal" => HumanoidBoneId.RightIndex3,
            "rightmiddleproximal" => HumanoidBoneId.RightMiddle1,
            "rightmiddleintermediate" => HumanoidBoneId.RightMiddle2,
            "rightmiddledistal" => HumanoidBoneId.RightMiddle3,
            "rightringproximal" => HumanoidBoneId.RightRing1,
            "rightringintermediate" => HumanoidBoneId.RightRing2,
            "rightringdistal" => HumanoidBoneId.RightRing3,
            "rightlittleproximal" => HumanoidBoneId.RightLittle1,
            "rightlittleintermediate" => HumanoidBoneId.RightLittle2,
            "rightlittledistal" => HumanoidBoneId.RightLittle3,
            _ => HumanoidBoneId.None,
        };
    }
}
