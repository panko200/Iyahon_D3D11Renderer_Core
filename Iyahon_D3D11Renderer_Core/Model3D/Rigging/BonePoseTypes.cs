using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Text.Json;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.Rigging;

internal struct BoneLocalTransform
{
    public Vector3 PositionDelta;
    public Quaternion RotationDelta;
    public bool HasPosition;
    public bool HasRotation;

    public static BoneLocalTransform Identity => new()
    {
        PositionDelta = Vector3.Zero,
        RotationDelta = Quaternion.Identity,
        HasPosition = false,
        HasRotation = false,
    };

    public static BoneLocalTransform FromPose(Vector3 posDelta, Quaternion rotDelta)
    {
        Quaternion q = rotDelta.LengthSquared() > 1e-8f ? Quaternion.Normalize(rotDelta) : Quaternion.Identity;
        bool hasPos = posDelta.LengthSquared() > 1e-10f;
        bool hasRot = MathF.Abs(q.W) < 0.999999f;
        return new BoneLocalTransform
        {
            PositionDelta = hasPos ? posDelta : Vector3.Zero,
            RotationDelta = hasRot ? q : Quaternion.Identity,
            HasPosition = hasPos,
            HasRotation = hasRot,
        };
    }

    public readonly bool IsIdentity => !HasPosition && !HasRotation;
}

internal sealed class BonePoseKeyframe
{
    public int Frame;
    public Dictionary<string, (Vector3 Pos, Quaternion Rot)> Bones { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Compact serializable bone pose timeline ("IPK1:" gzip+base64 JSON) stored on D3DModelShapeParameter.
/// Supports constant base pose overrides plus frame-keyed interpolation.
/// </summary>
internal sealed class BonePoseTimeline
{
    private const string MagicPrefix = "IPK1:";

    private sealed class TimelineDto
    {
        public int v { get; set; } = 1;
        public List<BoneEntryDto>? b { get; set; }
        public List<KeyframeDto>? k { get; set; }
    }

    private sealed class KeyframeDto
    {
        public int f { get; set; }
        public List<BoneEntryDto>? b { get; set; }
    }

    private sealed class BoneEntryDto
    {
        public string n { get; set; } = string.Empty;
        public float[] p { get; set; } = Array.Empty<float>();
        public float[] r { get; set; } = Array.Empty<float>();
    }

    public Dictionary<string, (Vector3 Pos, Quaternion Rot)> BasePose { get; } = new(StringComparer.Ordinal);
    public List<BonePoseKeyframe> Keyframes { get; } = new();

    public bool HasAnyPose => BasePose.Count > 0 || Keyframes.Count > 0;

    public void SetBoneBasePose(string boneName, Vector3 pos, Quaternion rot)
    {
        if (string.IsNullOrEmpty(boneName)) return;
        Quaternion q = rot.LengthSquared() > 1e-8f ? Quaternion.Normalize(rot) : Quaternion.Identity;
        if (pos.LengthSquared() <= 1e-10f && MathF.Abs(q.W) >= 0.999999f)
            BasePose.Remove(boneName);
        else
            BasePose[boneName] = (pos, q);
    }

    public void SetKeyframe(int frame, string boneName, Vector3 pos, Quaternion rot)
    {
        if (string.IsNullOrEmpty(boneName)) return;
        Quaternion q = rot.LengthSquared() > 1e-8f ? Quaternion.Normalize(rot) : Quaternion.Identity;
        var kf = FindOrAddKeyframe(frame);
        kf.Bones[boneName] = (pos, q);
    }

    public bool RemoveKeyframe(int frame, string boneName)
    {
        int idx = FindKeyframeIndex(frame);
        if (idx < 0) return false;
        bool removed = Keyframes[idx].Bones.Remove(boneName);
        if (Keyframes[idx].Bones.Count == 0)
            Keyframes.RemoveAt(idx);
        return removed;
    }

    public void ClearBone(string boneName)
    {
        BasePose.Remove(boneName);
        for (int i = Keyframes.Count - 1; i >= 0; i--)
        {
            Keyframes[i].Bones.Remove(boneName);
            if (Keyframes[i].Bones.Count == 0)
                Keyframes.RemoveAt(i);
        }
    }

    public void ClearAll()
    {
        BasePose.Clear();
        Keyframes.Clear();
    }

    public bool HasKeyframeAt(int frame, string boneName)
    {
        int idx = FindKeyframeIndex(frame);
        return idx >= 0 && Keyframes[idx].Bones.ContainsKey(boneName);
    }

    public List<int> GetKeyframeFrames(string? boneName = null)
    {
        var list = new List<int>();
        for (int i = 0; i < Keyframes.Count; i++)
        {
            if (string.IsNullOrEmpty(boneName) || Keyframes[i].Bones.ContainsKey(boneName))
                list.Add(Keyframes[i].Frame);
        }
        return list;
    }

    public int FindNearestKeyframe(int currentFrame, int direction, string? boneName = null)
    {
        var frames = GetKeyframeFrames(boneName);
        if (frames.Count == 0) return currentFrame;
        if (direction > 0)
        {
            for (int i = 0; i < frames.Count; i++)
                if (frames[i] > currentFrame) return frames[i];
            return frames[^1];
        }
        else
        {
            for (int i = frames.Count - 1; i >= 0; i--)
                if (frames[i] < currentFrame) return frames[i];
            return frames[0];
        }
    }

    public void Evaluate(float frame, Dictionary<string, BoneLocalTransform> output)
    {
        foreach (var kv in BasePose)
        {
            output[kv.Key] = BoneLocalTransform.FromPose(kv.Value.Pos, kv.Value.Rot);
        }

        if (Keyframes.Count == 0) return;

        // Collect all keyed bone names
        var keyedBones = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < Keyframes.Count; i++)
            foreach (var bn in Keyframes[i].Bones.Keys)
                keyedBones.Add(bn);

        foreach (var boneName in keyedBones)
        {
            int prevIdx = -1;
            int nextIdx = -1;
            for (int i = 0; i < Keyframes.Count; i++)
            {
                if (!Keyframes[i].Bones.ContainsKey(boneName)) continue;
                int kfFrame = Keyframes[i].Frame;
                if (kfFrame <= frame) prevIdx = i;
                if (kfFrame >= frame && nextIdx < 0) nextIdx = i;
            }

            Vector3 pos;
            Quaternion rot;
            if (prevIdx >= 0 && nextIdx >= 0 && prevIdx != nextIdx)
            {
                var pKf = Keyframes[prevIdx];
                var nKf = Keyframes[nextIdx];
                var pv = pKf.Bones[boneName];
                var nv = nKf.Bones[boneName];
                float span = MathF.Max(1e-5f, nKf.Frame - pKf.Frame);
                float t = Math.Clamp((frame - pKf.Frame) / span, 0f, 1f);
                pos = Vector3.Lerp(pv.Pos, nv.Pos, t);
                rot = SafeSlerp(pv.Rot, nv.Rot, t);
            }
            else if (prevIdx >= 0)
            {
                (pos, rot) = Keyframes[prevIdx].Bones[boneName];
            }
            else if (nextIdx >= 0)
            {
                (pos, rot) = Keyframes[nextIdx].Bones[boneName];
            }
            else
            {
                continue;
            }

            output[boneName] = BoneLocalTransform.FromPose(pos, rot);
        }
    }

    private int FindKeyframeIndex(int frame)
    {
        for (int i = 0; i < Keyframes.Count; i++)
            if (Keyframes[i].Frame == frame) return i;
        return -1;
    }

    private BonePoseKeyframe FindOrAddKeyframe(int frame)
    {
        for (int i = 0; i < Keyframes.Count; i++)
        {
            if (Keyframes[i].Frame == frame) return Keyframes[i];
            if (Keyframes[i].Frame > frame)
            {
                var inserted = new BonePoseKeyframe { Frame = frame };
                Keyframes.Insert(i, inserted);
                return inserted;
            }
        }
        var added = new BonePoseKeyframe { Frame = frame };
        Keyframes.Add(added);
        return added;
    }

    public string Serialize()
    {
        if (!HasAnyPose) return string.Empty;
        var dto = new TimelineDto();
        if (BasePose.Count > 0)
        {
            dto.b = new List<BoneEntryDto>(BasePose.Count);
            foreach (var kv in BasePose)
            {
                dto.b.Add(new BoneEntryDto
                {
                    n = kv.Key,
                    p = new[] { kv.Value.Pos.X, kv.Value.Pos.Y, kv.Value.Pos.Z },
                    r = new[] { kv.Value.Rot.X, kv.Value.Rot.Y, kv.Value.Rot.Z, kv.Value.Rot.W },
                });
            }
        }
        if (Keyframes.Count > 0)
        {
            dto.k = new List<KeyframeDto>(Keyframes.Count);
            for (int i = 0; i < Keyframes.Count; i++)
            {
                var kf = Keyframes[i];
                if (kf.Bones.Count == 0) continue;
                var kd = new KeyframeDto { f = kf.Frame, b = new List<BoneEntryDto>(kf.Bones.Count) };
                foreach (var kv in kf.Bones)
                {
                    kd.b.Add(new BoneEntryDto
                    {
                        n = kv.Key,
                        p = new[] { kv.Value.Pos.X, kv.Value.Pos.Y, kv.Value.Pos.Z },
                        r = new[] { kv.Value.Rot.X, kv.Value.Rot.Y, kv.Value.Rot.Z, kv.Value.Rot.W },
                    });
                }
                dto.k.Add(kd);
            }
        }

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(dto);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(jsonBytes, 0, jsonBytes.Length);
        return MagicPrefix + Convert.ToBase64String(ms.ToArray());
    }

    public static BonePoseTimeline Deserialize(string? raw)
    {
        var tl = new BonePoseTimeline();
        if (string.IsNullOrWhiteSpace(raw) || !raw.StartsWith(MagicPrefix, StringComparison.Ordinal))
            return tl;

        try
        {
            byte[] gzBytes = Convert.FromBase64String(raw.Substring(MagicPrefix.Length));
            using var inMs = new MemoryStream(gzBytes);
            using var gz = new GZipStream(inMs, CompressionMode.Decompress);
            var dto = JsonSerializer.Deserialize<TimelineDto>(gz);
            if (dto == null) return tl;

            if (dto.b != null)
            {
                for (int i = 0; i < dto.b.Count; i++)
                {
                    var e = dto.b[i];
                    if (string.IsNullOrEmpty(e.n)) continue;
                    tl.BasePose[e.n] = (ReadVec3(e.p), ReadQuat(e.r));
                }
            }

            if (dto.k != null)
            {
                for (int i = 0; i < dto.k.Count; i++)
                {
                    var kd = dto.k[i];
                    if (kd.b == null || kd.b.Count == 0) continue;
                    var kf = tl.FindOrAddKeyframe(kd.f);
                    for (int j = 0; j < kd.b.Count; j++)
                    {
                        var e = kd.b[j];
                        if (string.IsNullOrEmpty(e.n)) continue;
                        kf.Bones[e.n] = (ReadVec3(e.p), ReadQuat(e.r));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            ModelLoadHelper.Log($"BonePoseTimeline deserialize failed: {ex.Message}");
        }

        return tl;
    }

    private static Vector3 ReadVec3(float[]? a)
        => a is { Length: >= 3 } ? new Vector3(a[0], a[1], a[2]) : Vector3.Zero;

    private static Quaternion ReadQuat(float[]? a)
    {
        if (a is { Length: >= 4 })
        {
            var q = new Quaternion(a[0], a[1], a[2], a[3]);
            if (q.LengthSquared() > 1e-8f) return Quaternion.Normalize(q);
        }
        return Quaternion.Identity;
    }

    internal static Quaternion SafeSlerp(Quaternion a, Quaternion b, float t)
    {
        if (a.LengthSquared() < 1e-8f) a = Quaternion.Identity;
        if (b.LengthSquared() < 1e-8f) b = Quaternion.Identity;
        a = Quaternion.Normalize(a);
        b = Quaternion.Normalize(b);
        if (Quaternion.Dot(a, b) < 0f)
            b = new Quaternion(-b.X, -b.Y, -b.Z, -b.W);
        return Quaternion.Normalize(Quaternion.Slerp(a, b, t));
    }
}

internal sealed class SkeletonPoseScratch
{
    public Vector3[]? LocalPos;
    public Quaternion[]? LocalRot;
    public Vector3[]? LocalDeltaPos;
    public Quaternion[]? LocalDeltaRot;

    public void Ensure(int n)
    {
        if (LocalPos == null || LocalPos.Length < n)
            LocalPos = new Vector3[n];
        if (LocalRot == null || LocalRot.Length < n)
            LocalRot = new Quaternion[n];
        if (LocalDeltaPos == null || LocalDeltaPos.Length < n)
            LocalDeltaPos = new Vector3[n];
        if (LocalDeltaRot == null || LocalDeltaRot.Length < n)
            LocalDeltaRot = new Quaternion[n];
    }
}

/// <summary>
/// Evaluates Forward Kinematics, PMX CCD-IK, PMX Append (付与親), and final GPU skin matrices.
/// </summary>
internal static class SkeletonPoseSolver
{
    public static void EvaluateBoneSkinMatrices(
        SkeletonData skeleton,
        IReadOnlyDictionary<string, BoneLocalTransform>? poseOverrides,
        float blendWeight,
        Matrix4x4[] outSkinMatrices,
        Matrix4x4[]? outWorldMatrices = null)
        => EvaluateBoneSkinMatrices(skeleton, poseOverrides, blendWeight, outSkinMatrices, outWorldMatrices, scratch: null);

    public static void EvaluateBoneSkinMatrices(
        SkeletonData skeleton,
        IReadOnlyDictionary<string, BoneLocalTransform>? poseOverrides,
        float blendWeight,
        Matrix4x4[] outSkinMatrices,
        Matrix4x4[]? outWorldMatrices,
        SkeletonPoseScratch? scratch)
    {
        var bones = skeleton.Bones;
        int n = bones.Length;
        if (n == 0) return;

        float w = Math.Clamp(blendWeight, 0f, 1f);
        bool hasActivePose = poseOverrides != null && poseOverrides.Count > 0 && w > 1e-4f;

        Vector3[] localPos;
        Quaternion[] localRot;
        Vector3[] localDeltaPos;
        Quaternion[] localDeltaRot;
        if (scratch != null)
        {
            scratch.Ensure(n);
            localPos = scratch.LocalPos!;
            localRot = scratch.LocalRot!;
            localDeltaPos = scratch.LocalDeltaPos!;
            localDeltaRot = scratch.LocalDeltaRot!;
        }
        else
        {
            localPos = new Vector3[n];
            localRot = new Quaternion[n];
            localDeltaPos = new Vector3[n];
            localDeltaRot = new Quaternion[n];
        }
        var worldMats = outWorldMatrices != null && outWorldMatrices.Length >= n
            ? outWorldMatrices
            : new Matrix4x4[n];

        for (int i = 0; i < n; i++)
        {
            var b = bones[i];
            Vector3 dPos = Vector3.Zero;
            Quaternion dRot = Quaternion.Identity;

            if (hasActivePose && poseOverrides!.TryGetValue(b.Name, out var ov))
            {
                if (ov.HasPosition)
                    dPos = ov.PositionDelta * w;
                if (ov.HasRotation)
                    dRot = BonePoseTimeline.SafeSlerp(Quaternion.Identity, ov.RotationDelta, w);
            }

            localDeltaPos[i] = dPos;
            localDeltaRot[i] = dRot;
            localPos[i] = b.BindLocalPosition + dPos;
            localRot[i] = Quaternion.Normalize(b.BindLocalRotation * dRot);
        }

        // Build children lookup only when IK is needed
        bool runIk = hasActivePose && skeleton.HasIk;
        bool runTwoBoneIk = hasActivePose && skeleton.HasTwoBoneIk;
        bool runAppend = hasActivePose && skeleton.HasAppend;

        UpdateWorldMatrices(skeleton, localPos, localRot, worldMats);

        if (runIk)
        {
            SolvePmxIk(skeleton, localPos, localRot, localDeltaRot, worldMats, poseOverrides!);
        }

        if (runTwoBoneIk)
        {
            TwoBoneIkSolver.SolveAll(skeleton, localPos, localRot, localDeltaRot, worldMats, poseOverrides!, w);
        }

        if (runAppend)
        {
            ApplyPmxAppend(skeleton, localPos, localRot, localDeltaPos, localDeltaRot, worldMats);
        }

        for (int i = 0; i < n; i++)
        {
            outSkinMatrices[i] = bones[i].InverseBindMatrix * worldMats[i];
        }
    }

    private static void UpdateWorldMatrices(
        SkeletonData skeleton,
        Vector3[] localPos,
        Quaternion[] localRot,
        Matrix4x4[] worldMats)
    {
        var bones = skeleton.Bones;
        var order = skeleton.TopologicalOrder;
        for (int k = 0; k < order.Length; k++)
        {
            int i = order[k];
            var b = bones[i];
            Matrix4x4 local = Matrix4x4.CreateScale(b.BindLocalScale)
                            * Matrix4x4.CreateFromQuaternion(localRot[i])
                            * Matrix4x4.CreateTranslation(localPos[i]);
            worldMats[i] = (b.ParentIndex >= 0 && b.ParentIndex < bones.Length)
                ? local * worldMats[b.ParentIndex]
                : local;
        }
    }

    internal static void UpdateWorldSubtree(
        SkeletonData skeleton,
        int rootBoneIdx,
        Vector3[] localPos,
        Quaternion[] localRot,
        Matrix4x4[] worldMats)
    {
        var subtrees = skeleton.BoneSubtreeOrder;
        if ((uint)rootBoneIdx >= (uint)subtrees.Length)
        {
            UpdateWorldMatrices(skeleton, localPos, localRot, worldMats);
            return;
        }

        var bones = skeleton.Bones;
        int[] order = subtrees[rootBoneIdx];
        if (order.Length == 0)
        {
            UpdateWorldMatrices(skeleton, localPos, localRot, worldMats);
            return;
        }

        for (int k = 0; k < order.Length; k++)
        {
            int i = order[k];
            var b = bones[i];
            Matrix4x4 local = Matrix4x4.CreateScale(b.BindLocalScale)
                            * Matrix4x4.CreateFromQuaternion(localRot[i])
                            * Matrix4x4.CreateTranslation(localPos[i]);
            worldMats[i] = (b.ParentIndex >= 0 && b.ParentIndex < bones.Length)
                ? local * worldMats[b.ParentIndex]
                : local;
        }
    }

    private static void SolvePmxIk(
        SkeletonData skeleton,
        Vector3[] localPos,
        Quaternion[] localRot,
        Quaternion[] localDeltaRot,
        Matrix4x4[] worldMats,
        IReadOnlyDictionary<string, BoneLocalTransform> poseOverrides)
    {
        var bones = skeleton.Bones;
        int n = bones.Length;
        var ikIndices = skeleton.IkBoneIndices;

        for (int idx = 0; idx < ikIndices.Length; idx++)
        {
            int ikBoneIdx = ikIndices[idx];
            var ikBone = bones[ikBoneIdx];
            var ik = ikBone.IkData;
            if (ik == null || ik.TargetBoneIndex < 0 || ik.TargetBoneIndex >= n)
                continue;

            // Only run IK solver if this IK bone (or any ancestor) was actually moved from rest
            Vector3 ikGoalPos = worldMats[ikBoneIdx].Translation;
            Vector3 ikRestPos = ikBone.RestWorldPosition;
            bool ikMoved = poseOverrides.ContainsKey(ikBone.Name)
                        || Vector3.DistanceSquared(ikGoalPos, ikRestPos) > 1e-6f;
            if (!ikMoved)
                continue;

            int loops = Math.Clamp(ik.LoopCount, 1, 40);
            float maxStep = ik.LimitAngleRad > 1e-5f ? ik.LimitAngleRad : MathF.PI;
            int targetIdx = ik.TargetBoneIndex;

            for (int iter = 0; iter < loops; iter++)
            {
                Vector3 curTargetPos = worldMats[targetIdx].Translation;
                if (Vector3.DistanceSquared(curTargetPos, ikGoalPos) < 1e-5f)
                    break;

                for (int li = 0; li < ik.Links.Length; li++)
                {
                    var link = ik.Links[li];
                    int linkIdx = link.BoneIndex;
                    if ((uint)linkIdx >= (uint)n) continue;

                    Vector3 linkWorldPos = worldMats[linkIdx].Translation;
                    Vector3 toTarget = worldMats[targetIdx].Translation - linkWorldPos;
                    Vector3 toGoal = ikGoalPos - linkWorldPos;
                    float lenT = toTarget.Length();
                    float lenG = toGoal.Length();
                    if (lenT < 1e-5f || lenG < 1e-5f) continue;

                    toTarget /= lenT;
                    toGoal /= lenG;

                    float dot = Math.Clamp(Vector3.Dot(toTarget, toGoal), -1f, 1f);
                    float angle = MathF.Acos(dot);
                    if (angle < 1e-4f) continue;
                    angle = MathF.Min(angle, maxStep);

                    Vector3 worldAxis = Vector3.Cross(toTarget, toGoal);
                    float axisLenSq = worldAxis.LengthSquared();
                    if (axisLenSq < 1e-8f) continue;
                    worldAxis /= MathF.Sqrt(axisLenSq);

                    // Convert world axis into link's parent local space
                    int parentIdx = bones[linkIdx].ParentIndex;
                    Matrix4x4 parentWorld = (parentIdx >= 0 && parentIdx < n) ? worldMats[parentIdx] : Matrix4x4.Identity;
                    Vector3 localAxis = worldAxis;
                    if (Matrix4x4.Invert(parentWorld, out var invParent))
                        localAxis = Vector3.TransformNormal(worldAxis, invParent);
                    float laLenSq = localAxis.LengthSquared();
                    if (laLenSq < 1e-8f) continue;
                    localAxis /= MathF.Sqrt(laLenSq);

                    Quaternion deltaQ = Quaternion.CreateFromAxisAngle(localAxis, angle);
                    Quaternion newLocalQ = Quaternion.Normalize(deltaQ * localRot[linkIdx]);

                    if (link.HasLimits)
                    {
                        Vector3 euler = QuatToEulerXyz(newLocalQ);
                        // Knee stability on first iteration
                        if (iter == 0 && MathF.Abs(link.LimitMaxRad.Y - link.LimitMinRad.Y) < 1e-3f
                            && MathF.Abs(link.LimitMaxRad.Z - link.LimitMinRad.Z) < 1e-3f)
                        {
                            if (euler.X < link.LimitMinRad.X || euler.X > link.LimitMaxRad.X)
                                euler.X = Math.Clamp(euler.X, link.LimitMinRad.X, link.LimitMaxRad.X);
                        }
                        euler = Vector3.Clamp(euler, link.LimitMinRad, link.LimitMaxRad);
                        newLocalQ = EulerXyzToQuat(euler);
                    }

                    localRot[linkIdx] = newLocalQ;
                    localDeltaRot[linkIdx] = Quaternion.Normalize(
                        Quaternion.Conjugate(bones[linkIdx].BindLocalRotation) * newLocalQ);

                    UpdateWorldSubtree(skeleton, linkIdx, localPos, localRot, worldMats);
                }
            }
        }
    }

    private static void ApplyPmxAppend(
        SkeletonData skeleton,
        Vector3[] localPos,
        Quaternion[] localRot,
        Vector3[] localDeltaPos,
        Quaternion[] localDeltaRot,
        Matrix4x4[] worldMats)
    {
        var bones = skeleton.Bones;
        var appendIndices = skeleton.AppendBoneIndices;
        for (int k = 0; k < appendIndices.Length; k++)
        {
            int i = appendIndices[k];
            var b = bones[i];
            int srcIdx = b.AppendParentIndex;
            if ((uint)srcIdx >= (uint)bones.Length) continue;

            float ratio = b.AppendRatio;
            if (b.AppendRotation)
            {
                Quaternion srcRot = localDeltaRot[srcIdx];
                Quaternion blended = ratio >= 0f
                    ? BonePoseTimeline.SafeSlerp(Quaternion.Identity, srcRot, Math.Clamp(ratio, 0f, 1f))
                    : BonePoseTimeline.SafeSlerp(Quaternion.Identity, Quaternion.Conjugate(srcRot), Math.Clamp(-ratio, 0f, 1f));
                if (ratio > 1f)
                {
                    blended = Quaternion.Normalize(ScaleQuaternionAngle(srcRot, ratio));
                }
                localDeltaRot[i] = Quaternion.Normalize(localDeltaRot[i] * blended);
                localRot[i] = Quaternion.Normalize(b.BindLocalRotation * localDeltaRot[i]);
            }
            if (b.AppendTranslation)
            {
                Vector3 added = localDeltaPos[srcIdx] * ratio;
                localDeltaPos[i] += added;
                localPos[i] = b.BindLocalPosition + localDeltaPos[i];
            }
        }

        UpdateWorldMatrices(skeleton, localPos, localRot, worldMats);
    }

    private static Quaternion ScaleQuaternionAngle(Quaternion q, float scale)
    {
        q = Quaternion.Normalize(q);
        if (q.W < 0f) q = new Quaternion(-q.X, -q.Y, -q.Z, -q.W);
        float angle = 2f * MathF.Acos(Math.Clamp(q.W, -1f, 1f));
        float sinHalf = MathF.Sqrt(MathF.Max(0f, 1f - q.W * q.W));
        if (sinHalf < 1e-5f || angle < 1e-5f) return Quaternion.Identity;
        Vector3 axis = new Vector3(q.X, q.Y, q.Z) / sinHalf;
        return Quaternion.CreateFromAxisAngle(axis, angle * scale);
    }

    private static Vector3 QuatToEulerXyz(Quaternion q)
    {
        q = Quaternion.Normalize(q);
        float sinr = 2f * (q.W * q.X + q.Y * q.Z);
        float cosr = 1f - 2f * (q.X * q.X + q.Y * q.Y);
        float rx = MathF.Atan2(sinr, cosr);

        float sinp = Math.Clamp(2f * (q.W * q.Y - q.Z * q.X), -1f, 1f);
        float ry = MathF.Asin(sinp);

        float siny = 2f * (q.W * q.Z + q.X * q.Y);
        float cosy = 1f - 2f * (q.Y * q.Y + q.Z * q.Z);
        float rz = MathF.Atan2(siny, cosy);
        return new Vector3(rx, ry, rz);
    }

    private static Quaternion EulerXyzToQuat(Vector3 e)
        => Quaternion.Normalize(
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, e.Z)
            * Quaternion.CreateFromAxisAngle(Vector3.UnitY, e.Y)
            * Quaternion.CreateFromAxisAngle(Vector3.UnitX, e.X));
}
