using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Text.Json;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.Rigging;

internal sealed class CustomBoneDef
{
    public string Name { get; set; } = string.Empty;
    public string? ParentName { get; set; }
    public Vector3 HeadPos { get; set; }
    public Vector3 TailPos { get; set; }
    public HumanoidBoneId HumanoidId { get; set; } = HumanoidBoneId.None;
    public bool IsMovable { get; set; }
    public bool IsVisible { get; set; } = true;

    public CustomBoneDef Clone() => new()
    {
        Name = Name,
        ParentName = ParentName,
        HeadPos = HeadPos,
        TailPos = TailPos,
        HumanoidId = HumanoidId,
        IsMovable = IsMovable,
        IsVisible = IsVisible,
    };
}

/// <summary>
/// Serializable custom rig override ("IRG1:" gzip+base64 JSON) supporting
/// custom skeletons, painted/auto-bound vertex weights, and 2-bone analytical IK chains.
/// </summary>
internal sealed class CustomRigStore
{
    public const string MagicPrefix = "IRG1:";

    private sealed class StoreDto
    {
        public int v { get; set; } = 1;
        public bool cs { get; set; }
        public List<BoneDto>? b { get; set; }
        public bool cw { get; set; }
        public int wc { get; set; }
        public byte[]? wb { get; set; }
        public byte[]? ww { get; set; }
        public List<IkDto>? ik { get; set; }
    }

    private sealed class BoneDto
    {
        public string n { get; set; } = string.Empty;
        public string? p { get; set; }
        public float[] h { get; set; } = Array.Empty<float>();
        public float[] t { get; set; } = Array.Empty<float>();
        public int hid { get; set; }
        public bool mv { get; set; }
        public bool vis { get; set; } = true;
    }

    private sealed class IkDto
    {
        public string n { get; set; } = string.Empty;
        public bool en { get; set; } = true;
        public string r { get; set; } = string.Empty;
        public string m { get; set; } = string.Empty;
        public string t { get; set; } = string.Empty;
        public float w { get; set; } = 1f;
        public float[] po { get; set; } = Array.Empty<float>();
        public bool up { get; set; } = true;
    }

    public bool HasCustomSkeleton { get; set; }
    public List<CustomBoneDef> Bones { get; } = new();
    public bool HasCustomWeights { get; set; }
    public VertexSkinData[]? Weights { get; set; }
    public List<TwoBoneIkConstraint> TwoBoneIks { get; } = new();

    public bool IsEmpty => !HasCustomSkeleton && !HasCustomWeights && TwoBoneIks.Count == 0;

    public CustomRigStore Clone()
    {
        var copy = new CustomRigStore
        {
            HasCustomSkeleton = HasCustomSkeleton,
            HasCustomWeights = HasCustomWeights,
        };
        for (int i = 0; i < Bones.Count; i++)
            copy.Bones.Add(Bones[i].Clone());
        if (Weights != null)
        {
            copy.Weights = new VertexSkinData[Weights.Length];
            Array.Copy(Weights, copy.Weights, Weights.Length);
        }
        for (int i = 0; i < TwoBoneIks.Count; i++)
            copy.TwoBoneIks.Add(TwoBoneIks[i].Clone());
        return copy;
    }

    public static CustomRigStore ForkFromBaseSkeleton(
        SkeletonData? baseSkel,
        List<TwoBoneIkConstraint>? keepIks = null)
    {
        var store = new CustomRigStore();
        if (baseSkel != null && baseSkel.Bones.Length > 0)
        {
            store.HasCustomSkeleton = true;
            var bones = baseSkel.Bones;
            for (int i = 0; i < bones.Length; i++)
            {
                var b = bones[i];
                string? pName = (b.ParentIndex >= 0 && b.ParentIndex < bones.Length) ? bones[b.ParentIndex].Name : null;
                store.Bones.Add(new CustomBoneDef
                {
                    Name = b.Name,
                    ParentName = pName,
                    HeadPos = b.RestWorldPosition,
                    TailPos = b.RestTailPosition,
                    HumanoidId = b.HumanoidId,
                    IsMovable = b.IsMovable,
                    IsVisible = b.IsVisible,
                });
            }

            if (baseSkel.VertexWeights != null)
            {
                store.HasCustomWeights = true;
                store.Weights = new VertexSkinData[baseSkel.VertexWeights.Length];
                Array.Copy(baseSkel.VertexWeights, store.Weights, baseSkel.VertexWeights.Length);
            }
        }

        if (keepIks != null)
        {
            for (int i = 0; i < keepIks.Count; i++)
                store.TwoBoneIks.Add(keepIks[i].Clone());
        }
        else if (baseSkel?.TwoBoneIks != null)
        {
            for (int i = 0; i < baseSkel.TwoBoneIks.Count; i++)
                store.TwoBoneIks.Add(baseSkel.TwoBoneIks[i].Clone());
        }
        return store;
    }

    public static CustomRigStore CreateHumanoidPreset(Vector3 boundsMin, Vector3 boundsMax)
    {
        Vector3 size = Vector3.Max(boundsMax - boundsMin, new Vector3(0.2f, 0.2f, 0.2f));
        float cx = (boundsMin.X + boundsMax.X) * 0.5f;
        float cz = (boundsMin.Z + boundsMax.Z) * 0.5f;
        float y0 = boundsMin.Y;
        float h = size.Y;
        float w = size.X;

        Vector3 P(float xf, float yf, float zf = 0f)
            => new(cx + xf * w * 0.5f, y0 + yf * h, cz + zf * size.Z * 0.5f);

        var store = new CustomRigStore { HasCustomSkeleton = true };
        void Add(string name, string? parent, Vector3 head, Vector3 tail, HumanoidBoneId hid, bool movable = false)
        {
            store.Bones.Add(new CustomBoneDef
            {
                Name = name,
                ParentName = parent,
                HeadPos = head,
                TailPos = tail,
                HumanoidId = hid,
                IsMovable = movable,
                IsVisible = true,
            });
        }

        Vector3 hips = P(0f, 0.52f);
        Vector3 spine = P(0f, 0.60f);
        Vector3 chest = P(0f, 0.72f);
        Vector3 neck = P(0f, 0.82f);
        Vector3 head = P(0f, 0.87f);
        Vector3 headTop = P(0f, 1.00f);

        Add("Hips", null, hips, spine, HumanoidBoneId.Hips, movable: true);
        Add("Spine", "Hips", spine, chest, HumanoidBoneId.Spine);
        Add("Chest", "Spine", chest, neck, HumanoidBoneId.Chest);
        Add("Neck", "Chest", neck, head, HumanoidBoneId.Neck);
        Add("Head", "Neck", head, headTop, HumanoidBoneId.Head);

        void AddArm(string sfx, float sign, HumanoidBoneId shId, HumanoidBoneId uaId, HumanoidBoneId laId, HumanoidBoneId hId)
        {
            Vector3 sh = P(sign * 0.08f, 0.79f);
            Vector3 ua = P(sign * 0.24f, 0.79f);
            Vector3 la = P(sign * 0.56f, 0.79f);
            Vector3 hd = P(sign * 0.84f, 0.79f);
            Vector3 hTip = P(sign * 0.98f, 0.79f);
            Add($"Shoulder_{sfx}", "Chest", sh, ua, shId);
            Add($"UpperArm_{sfx}", $"Shoulder_{sfx}", ua, la, uaId);
            Add($"LowerArm_{sfx}", $"UpperArm_{sfx}", la, hd, laId);
            Add($"Hand_{sfx}", $"LowerArm_{sfx}", hd, hTip, hId);
        }
        AddArm("L", 1f, HumanoidBoneId.LeftShoulder, HumanoidBoneId.LeftUpperArm, HumanoidBoneId.LeftLowerArm, HumanoidBoneId.LeftHand);
        AddArm("R", -1f, HumanoidBoneId.RightShoulder, HumanoidBoneId.RightUpperArm, HumanoidBoneId.RightLowerArm, HumanoidBoneId.RightHand);

        void AddLeg(string sfx, float sign, HumanoidBoneId ulId, HumanoidBoneId llId, HumanoidBoneId fId)
        {
            Vector3 ul = P(sign * 0.16f, 0.49f);
            Vector3 ll = P(sign * 0.16f, 0.27f);
            Vector3 ft = P(sign * 0.16f, 0.05f);
            Vector3 fTip = P(sign * 0.16f, 0.02f, 0.45f);
            Add($"UpperLeg_{sfx}", "Hips", ul, ll, ulId);
            Add($"LowerLeg_{sfx}", $"UpperLeg_{sfx}", ll, ft, llId);
            Add($"Foot_{sfx}", $"LowerLeg_{sfx}", ft, fTip, fId);
        }
        AddLeg("L", 1f, HumanoidBoneId.LeftUpperLeg, HumanoidBoneId.LeftLowerLeg, HumanoidBoneId.LeftFoot);
        AddLeg("R", -1f, HumanoidBoneId.RightUpperLeg, HumanoidBoneId.RightLowerLeg, HumanoidBoneId.RightFoot);

        var tempSkel = store.BuildCustomSkeletonOnly();
        if (tempSkel != null)
            store.TwoBoneIks.AddRange(TwoBoneIkSolver.AutoGenerateHumanoidIks(tempSkel));

        return store;
    }

    public int FindBoneIndex(string? name)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        for (int i = 0; i < Bones.Count; i++)
            if (string.Equals(Bones[i].Name, name, StringComparison.Ordinal))
                return i;
        return -1;
    }

    private string MakeUniqueName(string baseName)
    {
        string clean = string.IsNullOrWhiteSpace(baseName) ? "Bone" : baseName.Trim();
        if (FindBoneIndex(clean) < 0) return clean;
        for (int n = 1; n < 10000; n++)
        {
            string candidate = $"{clean}_{n}";
            if (FindBoneIndex(candidate) < 0) return candidate;
        }
        return $"{clean}_{Guid.NewGuid().ToString("N")[..4]}";
    }

    public string AddBone(string baseName, string? parentName, Vector3 headPos, Vector3 tailPos)
    {
        HasCustomSkeleton = true;
        string unique = MakeUniqueName(baseName);
        if (!string.IsNullOrEmpty(parentName) && FindBoneIndex(parentName) < 0)
            parentName = null;
        Bones.Add(new CustomBoneDef
        {
            Name = unique,
            ParentName = parentName,
            HeadPos = headPos,
            TailPos = Vector3.DistanceSquared(headPos, tailPos) > 1e-8f ? tailPos : headPos + Vector3.UnitY * 0.25f,
            IsMovable = parentName == null,
            IsVisible = true,
        });
        return unique;
    }

    public string? ExtrudeBone(string parentName, float defaultLength = 0.25f)
    {
        int pIdx = FindBoneIndex(parentName);
        if (pIdx < 0) return null;
        var p = Bones[pIdx];
        Vector3 dir = p.TailPos - p.HeadPos;
        float len = dir.Length();
        Vector3 step = len > 1e-4f ? (dir / len) * MathF.Max(len * 0.8f, defaultLength) : Vector3.UnitY * defaultLength;
        return AddBone($"{parentName}_Child", parentName, p.TailPos, p.TailPos + step);
    }

    public bool DeleteBone(string boneName)
    {
        int idx = FindBoneIndex(boneName);
        if (idx < 0) return false;

        string? newParent = Bones[idx].ParentName;
        for (int i = 0; i < Bones.Count; i++)
        {
            if (string.Equals(Bones[i].ParentName, boneName, StringComparison.Ordinal))
                Bones[i].ParentName = newParent;
        }
        Bones.RemoveAt(idx);

        if (Weights != null)
        {
            uint del = (uint)idx;
            for (int i = 0; i < Weights.Length; i++)
            {
                var s = Weights[i];
                VertexSkinData ns = default;
                void Keep(uint b, float w)
                {
                    if (w <= 1e-6f || b == del) return;
                    ns.AddWeight((int)(b > del ? b - 1 : b), w);
                }
                Keep(s.Bone0, s.Weight0);
                Keep(s.Bone1, s.Weight1);
                Keep(s.Bone2, s.Weight2);
                Keep(s.Bone3, s.Weight3);
                ns.Normalize();
                Weights[i] = ns;
            }
        }

        TwoBoneIks.RemoveAll(ik =>
            string.Equals(ik.RootBoneName, boneName, StringComparison.Ordinal) ||
            string.Equals(ik.MidBoneName, boneName, StringComparison.Ordinal) ||
            string.Equals(ik.TipBoneName, boneName, StringComparison.Ordinal));
        return true;
    }

    public bool RenameBone(string oldName, string newName)
    {
        if (string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName)) return false;
        string trimmed = newName.Trim();
        if (string.Equals(oldName, trimmed, StringComparison.Ordinal)) return true;
        int idx = FindBoneIndex(oldName);
        if (idx < 0 || FindBoneIndex(trimmed) >= 0) return false;

        Bones[idx].Name = trimmed;
        for (int i = 0; i < Bones.Count; i++)
        {
            if (string.Equals(Bones[i].ParentName, oldName, StringComparison.Ordinal))
                Bones[i].ParentName = trimmed;
        }
        for (int i = 0; i < TwoBoneIks.Count; i++)
        {
            var ik = TwoBoneIks[i];
            if (string.Equals(ik.RootBoneName, oldName, StringComparison.Ordinal)) ik.RootBoneName = trimmed;
            if (string.Equals(ik.MidBoneName, oldName, StringComparison.Ordinal)) ik.MidBoneName = trimmed;
            if (string.Equals(ik.TipBoneName, oldName, StringComparison.Ordinal)) ik.TipBoneName = trimmed;
        }
        return true;
    }

    public bool ReparentBone(string boneName, string? newParentName)
    {
        int idx = FindBoneIndex(boneName);
        if (idx < 0) return false;

        if (string.IsNullOrEmpty(newParentName))
        {
            Bones[idx].ParentName = null;
            return true;
        }

        if (string.Equals(boneName, newParentName, StringComparison.Ordinal))
            return false;

        int pIdx = FindBoneIndex(newParentName);
        if (pIdx < 0) return false;

        // Cycle check: walk ancestors of newParentName
        var seen = new HashSet<int>();
        int cur = pIdx;
        while (cur >= 0 && seen.Add(cur))
        {
            if (cur == idx) return false;
            cur = FindBoneIndex(Bones[cur].ParentName);
        }

        Bones[idx].ParentName = newParentName;
        return true;
    }

    public bool SetBoneRestPositions(string boneName, Vector3 headPos, Vector3 tailPos)
    {
        int idx = FindBoneIndex(boneName);
        if (idx < 0) return false;
        Bones[idx].HeadPos = headPos;
        Bones[idx].TailPos = Vector3.DistanceSquared(headPos, tailPos) > 1e-8f
            ? tailPos
            : headPos + Vector3.UnitY * 0.1f;
        return true;
    }

    private SkeletonData? BuildCustomSkeletonOnly()
    {
        int n = Bones.Count;
        if (n == 0) return null;

        var skel = new SkeletonData { IsRightHandedSource = true };
        var bones = new SkeletonBone[n];
        var nameToIdx = new Dictionary<string, int>(n, StringComparer.Ordinal);
        for (int i = 0; i < n; i++)
        {
            if (!string.IsNullOrEmpty(Bones[i].Name) && !nameToIdx.ContainsKey(Bones[i].Name))
                nameToIdx[Bones[i].Name] = i;
        }

        for (int i = 0; i < n; i++)
        {
            var d = Bones[i];
            int pIdx = (!string.IsNullOrEmpty(d.ParentName) && nameToIdx.TryGetValue(d.ParentName, out int pi) && pi != i)
                ? pi
                : -1;
            Vector3 pHead = pIdx >= 0 ? Bones[pIdx].HeadPos : Vector3.Zero;
            Vector3 tailOff = d.TailPos - d.HeadPos;

            bones[i] = new SkeletonBone
            {
                Index = i,
                Name = d.Name,
                ParentIndex = pIdx,
                BindLocalPosition = d.HeadPos - pHead,
                BindLocalRotation = Quaternion.Identity,
                BindLocalScale = Vector3.One,
                InverseBindMatrix = Matrix4x4.CreateTranslation(-d.HeadPos),
                HasExplicitTailOffset = tailOff.LengthSquared() > 1e-8f,
                ExplicitTailOffset = tailOff,
                HumanoidId = d.HumanoidId,
                IsMovable = d.IsMovable || pIdx < 0,
                IsRotatable = true,
                IsVisible = d.IsVisible,
            };
        }

        skel.Bones = bones;
        skel.FinalizeSkeleton();
        return skel;
    }

    public SkeletonData? ResolveEffectiveSkeleton(
        SkeletonData? baseSkel,
        ModelVertex[]? vertices = null,
        uint[]? indices = null)
    {
        if (IsEmpty) return baseSkel;

        if (!HasCustomSkeleton)
        {
            if (baseSkel == null) return null;
            VertexSkinData[]? wOverride = (HasCustomWeights && Weights != null && (vertices == null || Weights.Length == vertices.Length))
                ? Weights
                : null;
            var iks = TwoBoneIks.Count > 0 ? TwoBoneIks : null;
            return baseSkel.ShallowCloneWithOverrides(wOverride, iks);
        }

        var skel = BuildCustomSkeletonOnly();
        if (skel == null) return baseSkel;

        if (HasCustomWeights && Weights != null && (vertices == null || Weights.Length == vertices.Length))
        {
            skel.VertexWeights = Weights;
        }
        else if (vertices != null && vertices.Length > 0)
        {
            skel.VertexWeights = AutoWeightCalculator.ComputeAutomaticWeights(vertices, indices, skel);
        }

        if (TwoBoneIks.Count > 0)
        {
            var copyIks = new List<TwoBoneIkConstraint>(TwoBoneIks.Count);
            for (int i = 0; i < TwoBoneIks.Count; i++)
                copyIks.Add(TwoBoneIks[i].Clone());
            skel.TwoBoneIks = copyIks;
        }
        return skel;
    }

    public string Serialize()
    {
        if (IsEmpty) return string.Empty;
        var dto = new StoreDto
        {
            v = 1,
            cs = HasCustomSkeleton,
            cw = HasCustomWeights,
        };

        if (HasCustomSkeleton && Bones.Count > 0)
        {
            dto.b = new List<BoneDto>(Bones.Count);
            for (int i = 0; i < Bones.Count; i++)
            {
                var b = Bones[i];
                dto.b.Add(new BoneDto
                {
                    n = b.Name,
                    p = b.ParentName,
                    h = new[] { b.HeadPos.X, b.HeadPos.Y, b.HeadPos.Z },
                    t = new[] { b.TailPos.X, b.TailPos.Y, b.TailPos.Z },
                    hid = (int)b.HumanoidId,
                    mv = b.IsMovable,
                    vis = b.IsVisible,
                });
            }
        }

        if (HasCustomWeights && Weights is { Length: > 0 } wArr)
        {
            int wc = wArr.Length;
            dto.wc = wc;
            var boneIds = new ushort[wc * 4];
            var qWeights = new byte[wc * 4];
            for (int i = 0; i < wc; i++)
            {
                var s = wArr[i];
                int o = i * 4;
                boneIds[o + 0] = (ushort)Math.Clamp(s.Bone0, 0u, ushort.MaxValue);
                boneIds[o + 1] = (ushort)Math.Clamp(s.Bone1, 0u, ushort.MaxValue);
                boneIds[o + 2] = (ushort)Math.Clamp(s.Bone2, 0u, ushort.MaxValue);
                boneIds[o + 3] = (ushort)Math.Clamp(s.Bone3, 0u, ushort.MaxValue);
                qWeights[o + 0] = (byte)Math.Clamp((int)MathF.Round(s.Weight0 * 255f), 0, 255);
                qWeights[o + 1] = (byte)Math.Clamp((int)MathF.Round(s.Weight1 * 255f), 0, 255);
                qWeights[o + 2] = (byte)Math.Clamp((int)MathF.Round(s.Weight2 * 255f), 0, 255);
                qWeights[o + 3] = (byte)Math.Clamp((int)MathF.Round(s.Weight3 * 255f), 0, 255);
            }
            var rawBoneBytes = new byte[boneIds.Length * sizeof(ushort)];
            Buffer.BlockCopy(boneIds, 0, rawBoneBytes, 0, rawBoneBytes.Length);
            dto.wb = rawBoneBytes;
            dto.ww = qWeights;
        }

        if (TwoBoneIks.Count > 0)
        {
            dto.ik = new List<IkDto>(TwoBoneIks.Count);
            for (int i = 0; i < TwoBoneIks.Count; i++)
            {
                var c = TwoBoneIks[i];
                dto.ik.Add(new IkDto
                {
                    n = c.Name,
                    en = c.Enabled,
                    r = c.RootBoneName,
                    m = c.MidBoneName,
                    t = c.TipBoneName,
                    w = c.Weight,
                    po = new[] { c.PoleOffset.X, c.PoleOffset.Y, c.PoleOffset.Z },
                    up = c.UsePoleTarget,
                });
            }
        }

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(dto);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(jsonBytes, 0, jsonBytes.Length);
        return MagicPrefix + Convert.ToBase64String(ms.ToArray());
    }

    public static CustomRigStore Deserialize(string? raw)
    {
        var store = new CustomRigStore();
        if (string.IsNullOrWhiteSpace(raw) || !raw.StartsWith(MagicPrefix, StringComparison.Ordinal))
            return store;

        try
        {
            byte[] gzBytes = Convert.FromBase64String(raw.Substring(MagicPrefix.Length));
            using var inMs = new MemoryStream(gzBytes);
            using var gz = new GZipStream(inMs, CompressionMode.Decompress);
            var dto = JsonSerializer.Deserialize<StoreDto>(gz);
            if (dto == null) return store;

            store.HasCustomSkeleton = dto.cs;
            if (dto.b != null)
            {
                for (int i = 0; i < dto.b.Count; i++)
                {
                    var bd = dto.b[i];
                    if (string.IsNullOrEmpty(bd.n)) continue;
                    store.Bones.Add(new CustomBoneDef
                    {
                        Name = bd.n,
                        ParentName = bd.p,
                        HeadPos = ReadVec3(bd.h),
                        TailPos = ReadVec3(bd.t),
                        HumanoidId = (HumanoidBoneId)bd.hid,
                        IsMovable = bd.mv,
                        IsVisible = bd.vis,
                    });
                }
            }

            store.HasCustomWeights = dto.cw;
            if (dto.wc > 0 && dto.wb != null && dto.ww != null &&
                dto.wb.Length >= dto.wc * 4 * sizeof(ushort) &&
                dto.ww.Length >= dto.wc * 4)
            {
                int wc = dto.wc;
                var boneIds = new ushort[wc * 4];
                Buffer.BlockCopy(dto.wb, 0, boneIds, 0, wc * 4 * sizeof(ushort));
                var weights = new VertexSkinData[wc];
                for (int i = 0; i < wc; i++)
                {
                    int o = i * 4;
                    var s = new VertexSkinData
                    {
                        Bone0 = boneIds[o + 0],
                        Bone1 = boneIds[o + 1],
                        Bone2 = boneIds[o + 2],
                        Bone3 = boneIds[o + 3],
                        Weight0 = dto.ww[o + 0] / 255f,
                        Weight1 = dto.ww[o + 1] / 255f,
                        Weight2 = dto.ww[o + 2] / 255f,
                        Weight3 = dto.ww[o + 3] / 255f,
                    };
                    int nonZero = (s.Weight0 > 0f ? 1 : 0) + (s.Weight1 > 0f ? 1 : 0) + (s.Weight2 > 0f ? 1 : 0) + (s.Weight3 > 0f ? 1 : 0);
                    if (nonZero > 1 || s.TotalWeight > 1.001f)
                        s.Normalize();
                    weights[i] = s;
                }
                store.Weights = weights;
            }

            if (dto.ik != null)
            {
                for (int i = 0; i < dto.ik.Count; i++)
                {
                    var kd = dto.ik[i];
                    if (string.IsNullOrEmpty(kd.n)) continue;
                    store.TwoBoneIks.Add(new TwoBoneIkConstraint
                    {
                        Name = kd.n,
                        Enabled = kd.en,
                        RootBoneName = kd.r,
                        MidBoneName = kd.m,
                        TipBoneName = kd.t,
                        Weight = Math.Clamp(kd.w, 0f, 1f),
                        PoleOffset = ReadVec3(kd.po),
                        UsePoleTarget = kd.up,
                    });
                }
            }
        }
        catch (Exception ex)
        {
            ModelLoadHelper.Log($"CustomRigStore deserialize failed: {ex.Message}");
        }

        return store;
    }

    private static Vector3 ReadVec3(float[]? a)
        => a is { Length: >= 3 } ? new Vector3(a[0], a[1], a[2]) : Vector3.Zero;
}
