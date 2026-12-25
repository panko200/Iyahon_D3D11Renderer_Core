using System;
using System.Collections.Generic;
using System.Numerics;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.Rigging;

/// <summary>
/// Analytical two-bone IK constraint (e.g. shoulder-elbow-hand, hip-knee-foot).
/// Controlled by a pose track entry keyed as <see cref="TrackKey"/> ("[IK] &lt;Name&gt;").
/// </summary>
internal sealed class TwoBoneIkConstraint
{
    public const string TrackPrefix = "[IK] ";

    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string RootBoneName { get; set; } = string.Empty;
    public string MidBoneName { get; set; } = string.Empty;
    public string TipBoneName { get; set; } = string.Empty;
    public float Weight { get; set; } = 1.0f;
    public Vector3 PoleOffset { get; set; } = Vector3.UnitZ;
    public bool UsePoleTarget { get; set; } = true;

    public string TrackKey => TrackPrefix + Name;

    public TwoBoneIkConstraint Clone() => new()
    {
        Name = Name,
        Enabled = Enabled,
        RootBoneName = RootBoneName,
        MidBoneName = MidBoneName,
        TipBoneName = TipBoneName,
        Weight = Weight,
        PoleOffset = PoleOffset,
        UsePoleTarget = UsePoleTarget,
    };
}

/// <summary>
/// Law-of-Cosines analytical two-bone IK solver matching <see cref="SkeletonPoseSolver"/>'s
/// local quaternion convention (parent-local axis-angle left-multiply).
/// </summary>
internal static class TwoBoneIkSolver
{
    public static List<TwoBoneIkConstraint> AutoGenerateHumanoidIks(SkeletonData skeleton)
    {
        var result = new List<TwoBoneIkConstraint>(4);
        var fwd = skeleton.ModelForward.LengthSquared() > 1e-6f
            ? Vector3.Normalize(skeleton.ModelForward)
            : Vector3.UnitZ;

        void TryAdd(string name, HumanoidBoneId rootId, HumanoidBoneId midId, HumanoidBoneId tipId, float poleSign)
        {
            int rIdx = skeleton.FindHumanoidBone(rootId);
            int mIdx = skeleton.FindHumanoidBone(midId);
            int tIdx = skeleton.FindHumanoidBone(tipId);
            if (rIdx < 0 || mIdx < 0 || tIdx < 0) return;

            var bones = skeleton.Bones;
            float l1 = Vector3.Distance(bones[rIdx].RestWorldPosition, bones[mIdx].RestWorldPosition);
            float l2 = Vector3.Distance(bones[mIdx].RestWorldPosition, bones[tIdx].RestWorldPosition);
            float poleLen = MathF.Max(0.1f, 0.5f * (l1 + l2));

            result.Add(new TwoBoneIkConstraint
            {
                Name = name,
                Enabled = true,
                RootBoneName = bones[rIdx].Name,
                MidBoneName = bones[mIdx].Name,
                TipBoneName = bones[tIdx].Name,
                Weight = 1.0f,
                PoleOffset = fwd * (poleSign * poleLen),
                UsePoleTarget = true,
            });
        }

        // Arms bend elbows backward; legs bend knees forward.
        TryAdd("左腕IK", HumanoidBoneId.LeftUpperArm, HumanoidBoneId.LeftLowerArm, HumanoidBoneId.LeftHand, -1f);
        TryAdd("右腕IK", HumanoidBoneId.RightUpperArm, HumanoidBoneId.RightLowerArm, HumanoidBoneId.RightHand, -1f);
        TryAdd("左足IK", HumanoidBoneId.LeftUpperLeg, HumanoidBoneId.LeftLowerLeg, HumanoidBoneId.LeftFoot, 1f);
        TryAdd("右足IK", HumanoidBoneId.RightUpperLeg, HumanoidBoneId.RightLowerLeg, HumanoidBoneId.RightFoot, 1f);
        return result;
    }

    public static TwoBoneIkConstraint? CreateFromTipBone(SkeletonData skeleton, string tipBoneName, string? customName = null)
    {
        int tipIdx = skeleton.FindBoneIndex(tipBoneName);
        if (tipIdx < 0) return null;

        var bones = skeleton.Bones;
        int midIdx = bones[tipIdx].ParentIndex;
        if (midIdx < 0 || midIdx >= bones.Length) return null;
        int rootIdx = bones[midIdx].ParentIndex;
        if (rootIdx < 0 || rootIdx >= bones.Length) return null;

        Vector3 rPos = bones[rootIdx].RestWorldPosition;
        Vector3 mPos = bones[midIdx].RestWorldPosition;
        Vector3 tPos = bones[tipIdx].RestWorldPosition;
        float l1 = Vector3.Distance(rPos, mPos);
        float l2 = Vector3.Distance(mPos, tPos);
        float poleLen = MathF.Max(0.1f, 0.5f * (l1 + l2));

        Vector3 midRef = 0.5f * (rPos + tPos);
        Vector3 bend = mPos - midRef;
        Vector3 poleOffset;
        if (bend.LengthSquared() > 1e-6f)
        {
            poleOffset = Vector3.Normalize(bend) * poleLen;
        }
        else
        {
            var fwd = skeleton.ModelForward.LengthSquared() > 1e-6f
                ? Vector3.Normalize(skeleton.ModelForward)
                : Vector3.UnitZ;
            poleOffset = fwd * poleLen;
        }

        string name = string.IsNullOrWhiteSpace(customName) ? $"{bones[tipIdx].Name}_IK" : customName.Trim();
        return new TwoBoneIkConstraint
        {
            Name = name,
            Enabled = true,
            RootBoneName = bones[rootIdx].Name,
            MidBoneName = bones[midIdx].Name,
            TipBoneName = bones[tipIdx].Name,
            Weight = 1.0f,
            PoleOffset = poleOffset,
            UsePoleTarget = true,
        };
    }

    public static void SolveAll(
        SkeletonData skeleton,
        Vector3[] localPos,
        Quaternion[] localRot,
        Quaternion[] localDeltaRot,
        Matrix4x4[] worldMats,
        IReadOnlyDictionary<string, BoneLocalTransform> poseOverrides,
        float rigBlendWeight)
    {
        var list = skeleton.TwoBoneIks;
        if (list == null || list.Count == 0) return;

        var bones = skeleton.Bones;
        int n = bones.Length;

        for (int ci = 0; ci < list.Count; ci++)
        {
            var c = list[ci];
            if (!c.Enabled || c.Weight <= 1e-4f) continue;

            if (!poseOverrides.TryGetValue(c.TrackKey, out var ikOv) || ikOv.IsIdentity)
                continue;

            int rootIdx = skeleton.FindBoneIndex(c.RootBoneName);
            int midIdx = skeleton.FindBoneIndex(c.MidBoneName);
            int tipIdx = skeleton.FindBoneIndex(c.TipBoneName);
            if ((uint)rootIdx >= (uint)n || (uint)midIdx >= (uint)n || (uint)tipIdx >= (uint)n)
                continue;
            if (rootIdx == midIdx || midIdx == tipIdx || rootIdx == tipIdx)
                continue;

            float effW = Math.Clamp(c.Weight * rigBlendWeight, 0f, 1f);
            if (effW <= 1e-4f) continue;

            if (ikOv.HasPosition)
            {
                SolveTwoBoneChain(
                    skeleton, rootIdx, midIdx, tipIdx, c, ikOv.PositionDelta, effW,
                    localPos, localRot, localDeltaRot, worldMats);
            }

            if (ikOv.HasRotation)
            {
                Quaternion origTipRot = localRot[tipIdx];
                Quaternion tipDelta = BonePoseTimeline.SafeSlerp(Quaternion.Identity, ikOv.RotationDelta, effW);
                Quaternion newTipRot = Quaternion.Normalize(origTipRot * tipDelta);
                localRot[tipIdx] = newTipRot;
                localDeltaRot[tipIdx] = Quaternion.Normalize(
                    Quaternion.Conjugate(bones[tipIdx].BindLocalRotation) * newTipRot);
                SkeletonPoseSolver.UpdateWorldSubtree(skeleton, tipIdx, localPos, localRot, worldMats);
            }
        }
    }

    private static void SolveTwoBoneChain(
        SkeletonData skeleton,
        int rootIdx,
        int midIdx,
        int tipIdx,
        TwoBoneIkConstraint constraint,
        Vector3 positionDelta,
        float effW,
        Vector3[] localPos,
        Quaternion[] localRot,
        Quaternion[] localDeltaRot,
        Matrix4x4[] worldMats)
    {
        var bones = skeleton.Bones;
        int n = bones.Length;

        Vector3 A = worldMats[rootIdx].Translation;
        Vector3 B = worldMats[midIdx].Translation;
        Vector3 C = worldMats[tipIdx].Translation;

        float l1 = Vector3.Distance(A, B);
        float l2 = Vector3.Distance(B, C);
        if (l1 < 1e-5f || l2 < 1e-5f) return;

        Vector3 T = C + positionDelta;
        Vector3 toT = T - A;
        float distRaw = toT.Length();
        if (distRaw < 1e-6f) return;

        float minReach = MathF.Abs(l1 - l2) + 1e-4f;
        float maxReach = l1 + l2 - 1e-4f;
        if (maxReach <= minReach) return;

        float d = Math.Clamp(distRaw, minReach, maxReach);
        Vector3 u = toT / distRaw;

        // Compute pole bend direction orthogonal to u
        Vector3 poleWorld = Vector3.Zero;
        if (constraint.UsePoleTarget && constraint.PoleOffset.LengthSquared() > 1e-8f)
        {
            int rootParentIdx = bones[rootIdx].ParentIndex;
            if (rootParentIdx >= 0 && rootParentIdx < n &&
                Matrix4x4.Decompose(worldMats[rootParentIdx], out _, out var pRot, out _))
            {
                poleWorld = Vector3.Transform(constraint.PoleOffset, Quaternion.Normalize(pRot));
            }
            else
            {
                poleWorld = constraint.PoleOffset;
            }
        }

        Vector3 nBend = poleWorld - Vector3.Dot(poleWorld, u) * u;
        if (nBend.LengthSquared() < 1e-8f)
        {
            Vector3 curBend = (B - A) - Vector3.Dot(B - A, u) * u;
            nBend = curBend;
        }
        if (nBend.LengthSquared() < 1e-8f)
        {
            Vector3 refAxis = MathF.Abs(Vector3.Dot(u, Vector3.UnitZ)) < 0.9f ? Vector3.UnitZ : Vector3.UnitY;
            nBend = Vector3.Cross(u, refAxis);
        }
        nBend = Vector3.Normalize(nBend);

        float cosAlpha = Math.Clamp((l1 * l1 + d * d - l2 * l2) / (2f * l1 * d), -1f, 1f);
        float sinAlpha = MathF.Sqrt(MathF.Max(0f, 1f - cosAlpha * cosAlpha));
        Vector3 Bdes = A + u * (l1 * cosAlpha) + nBend * (l1 * sinAlpha);
        Vector3 Cdes = A + u * d;

        // Step 1: Rotate Root so B aligns with Bdes
        Quaternion origRootRot = localRot[rootIdx];
        if (TryRotateBoneWorldVecToTarget(
                bones, rootIdx, B - A, Bdes - A, worldMats, origRootRot, out Quaternion solvedRootRot))
        {
            Quaternion blendedRoot = BonePoseTimeline.SafeSlerp(origRootRot, solvedRootRot, effW);
            localRot[rootIdx] = blendedRoot;
            localDeltaRot[rootIdx] = Quaternion.Normalize(
                Quaternion.Conjugate(bones[rootIdx].BindLocalRotation) * blendedRoot);
            SkeletonPoseSolver.UpdateWorldSubtree(skeleton, rootIdx, localPos, localRot, worldMats);
        }

        // Step 2: Rotate Mid so C aligns with Cdes
        Vector3 B2 = worldMats[midIdx].Translation;
        Vector3 C2 = worldMats[tipIdx].Translation;
        Quaternion origMidRot = localRot[midIdx];
        if (TryRotateBoneWorldVecToTarget(
                bones, midIdx, C2 - B2, Cdes - B2, worldMats, origMidRot, out Quaternion solvedMidRot))
        {
            Quaternion blendedMid = BonePoseTimeline.SafeSlerp(origMidRot, solvedMidRot, effW);
            localRot[midIdx] = blendedMid;
            localDeltaRot[midIdx] = Quaternion.Normalize(
                Quaternion.Conjugate(bones[midIdx].BindLocalRotation) * blendedMid);
            SkeletonPoseSolver.UpdateWorldSubtree(skeleton, midIdx, localPos, localRot, worldMats);
        }
    }

    private static bool TryRotateBoneWorldVecToTarget(
        SkeletonBone[] bones,
        int boneIdx,
        Vector3 curVecW,
        Vector3 desiredVecW,
        Matrix4x4[] worldMats,
        Quaternion currentLocalRot,
        out Quaternion outNewLocalRot)
    {
        outNewLocalRot = currentLocalRot;
        float lenCur = curVecW.Length();
        float lenDes = desiredVecW.Length();
        if (lenCur < 1e-5f || lenDes < 1e-5f) return false;

        Vector3 from = curVecW / lenCur;
        Vector3 to = desiredVecW / lenDes;
        float dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        if (dot > 0.999999f) return false;

        float angle = MathF.Acos(dot);
        Vector3 worldAxis = Vector3.Cross(from, to);
        float axisLenSq = worldAxis.LengthSquared();
        if (axisLenSq < 1e-10f)
        {
            // 180-degree antiparallel fallback axis
            Vector3 refUp = MathF.Abs(Vector3.Dot(from, Vector3.UnitY)) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            worldAxis = Vector3.Normalize(Vector3.Cross(from, refUp));
        }
        else
        {
            worldAxis /= MathF.Sqrt(axisLenSq);
        }

        // Convert world rotation axis into parent local space (matching SkeletonPoseSolver.SolvePmxIk)
        int parentIdx = bones[boneIdx].ParentIndex;
        Matrix4x4 parentWorld = (parentIdx >= 0 && parentIdx < bones.Length) ? worldMats[parentIdx] : Matrix4x4.Identity;
        Vector3 localAxis = worldAxis;
        if (Matrix4x4.Invert(parentWorld, out var invParent))
            localAxis = Vector3.TransformNormal(worldAxis, invParent);

        float laLenSq = localAxis.LengthSquared();
        if (laLenSq < 1e-10f) return false;
        localAxis /= MathF.Sqrt(laLenSq);

        Quaternion deltaQ = Quaternion.CreateFromAxisAngle(localAxis, angle);
        outNewLocalRot = Quaternion.Normalize(deltaQ * currentLocalRot);
        return true;
    }

    public static Vector3 ComputeWorldPoleHintPosition(
        SkeletonData skeleton,
        TwoBoneIkConstraint constraint,
        Matrix4x4[] worldMats)
    {
        int rootIdx = skeleton.FindBoneIndex(constraint.RootBoneName);
        int midIdx = skeleton.FindBoneIndex(constraint.MidBoneName);
        if (midIdx < 0 || midIdx >= worldMats.Length) return Vector3.Zero;

        Vector3 poleW = constraint.PoleOffset;
        if (rootIdx >= 0 && rootIdx < worldMats.Length)
        {
            int rootParentIdx = skeleton.Bones[rootIdx].ParentIndex;
            if (rootParentIdx >= 0 && rootParentIdx < worldMats.Length &&
                Matrix4x4.Decompose(worldMats[rootParentIdx], out _, out var pRot, out _))
            {
                poleW = Vector3.Transform(constraint.PoleOffset, Quaternion.Normalize(pRot));
            }
        }
        return worldMats[midIdx].Translation + poleW;
    }
}
