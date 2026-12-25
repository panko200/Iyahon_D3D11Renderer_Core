using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.Rigging;

internal readonly struct VmdBoneKeyframe
{
    public readonly uint Frame;
    public readonly Vector3 Position;
    public readonly Quaternion Rotation;
    public readonly byte X1, Y1, X2, Y2;
    public readonly byte YX1, YY1, YX2, YY2;
    public readonly byte ZX1, ZY1, ZX2, ZY2;
    public readonly byte RX1, RY1, RX2, RY2;

    public VmdBoneKeyframe(
        uint frame, Vector3 position, Quaternion rotation,
        byte x1, byte y1, byte x2, byte y2,
        byte yx1, byte yy1, byte yx2, byte yy2,
        byte zx1, byte zy1, byte zx2, byte zy2,
        byte rx1, byte ry1, byte rx2, byte ry2)
    {
        Frame = frame;
        Position = position;
        Rotation = rotation;
        X1 = x1; Y1 = y1; X2 = x2; Y2 = y2;
        YX1 = yx1; YY1 = yy1; YX2 = yx2; YY2 = yy2;
        ZX1 = zx1; ZY1 = zy1; ZX2 = zx2; ZY2 = zy2;
        RX1 = rx1; RY1 = ry1; RX2 = rx2; RY2 = ry2;
    }
}

internal readonly struct VmdMorphKeyframe
{
    public readonly uint Frame;
    public readonly float Weight;

    public VmdMorphKeyframe(uint frame, float weight)
    {
        Frame = frame;
        Weight = weight;
    }
}

internal sealed class VmdMotionClip
{
    public string ModelName { get; init; } = string.Empty;
    public uint MaxFrame { get; init; }
    public Dictionary<string, VmdBoneKeyframe[]> BoneTracks { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, VmdMorphKeyframe[]> MorphTracks { get; init; } = new(StringComparer.Ordinal);

    public int BoneKeyframeCount
    {
        get
        {
            int c = 0;
            foreach (var arr in BoneTracks.Values) c += arr.Length;
            return c;
        }
    }

    public int MorphKeyframeCount
    {
        get
        {
            int c = 0;
            foreach (var arr in MorphTracks.Values) c += arr.Length;
            return c;
        }
    }

    public void EvaluateBones(float vmdFrame, SkeletonData targetSkeleton, Dictionary<string, BoneLocalTransform> outPose)
    {
        if (BoneTracks.Count == 0 || targetSkeleton.Bones.Length == 0)
            return;

        float f = MathF.Max(0f, vmdFrame);
        bool retargetRh = targetSkeleton.IsRightHandedSource;

        if (!retargetRh)
        {
            foreach (var kv in BoneTracks)
            {
                var keys = kv.Value;
                if (keys.Length == 0) continue;
                SampleBoneTrack(keys, f, out Vector3 rawPos, out Quaternion rawRot);

                int targetIdx = targetSkeleton.FindBoneIndex(kv.Key);
                if (targetIdx < 0)
                {
                    var hId = SkeletonData.ClassifyHumanoidBone(kv.Key);
                    if (hId != HumanoidBoneId.None)
                        targetIdx = targetSkeleton.FindHumanoidBone(hId);
                }
                if (targetIdx < 0) continue;
                Vector3 posRh = ConvertVmdPos(rawPos, 1.0f, facesNegZ: false);
                Quaternion rotRh = ConvertVmdRot(rawRot, facesNegZ: false);
                outPose[targetSkeleton.Bones[targetIdx].Name] = BoneLocalTransform.FromPose(posRh, rotRh);
            }
            return;
        }

        // Right-handed retarget (GLB / VRM / FBX):
        bool facesNegZ = targetSkeleton.ModelForward.Z < 0f;
        int bCount = targetSkeleton.Bones.Length;

        // 1. Compute scale ratio from MMD units to target meters (prefer leg length: ~8.0 MMD units)
        float posScale = 1.0f;
        int hipsIdx = targetSkeleton.FindHumanoidBone(HumanoidBoneId.Hips);
        int spineIdx = targetSkeleton.FindHumanoidBone(HumanoidBoneId.Spine);
        int chestIdx = targetSkeleton.FindHumanoidBone(HumanoidBoneId.Chest);
        int upperChestIdx = targetSkeleton.FindHumanoidBone(HumanoidBoneId.UpperChest);
        int uLegL = targetSkeleton.FindHumanoidBone(HumanoidBoneId.LeftUpperLeg);
        int lLegL = targetSkeleton.FindHumanoidBone(HumanoidBoneId.LeftLowerLeg);
        int footL = targetSkeleton.FindHumanoidBone(HumanoidBoneId.LeftFoot);
        int uLegR = targetSkeleton.FindHumanoidBone(HumanoidBoneId.RightUpperLeg);
        int lLegR = targetSkeleton.FindHumanoidBone(HumanoidBoneId.RightLowerLeg);
        int footR = targetSkeleton.FindHumanoidBone(HumanoidBoneId.RightFoot);

        if (uLegL >= 0 && footL >= 0)
        {
            float legY = MathF.Abs(targetSkeleton.Bones[uLegL].RestWorldPosition.Y - targetSkeleton.Bones[footL].RestWorldPosition.Y);
            if (legY > 1e-3f)
                posScale = legY / 8.0f;
        }
        else if (hipsIdx >= 0)
        {
            float hipY = MathF.Abs(targetSkeleton.Bones[hipsIdx].RestWorldPosition.Y);
            if (hipY > 1e-3f)
                posScale = hipY / 10.0f;
        }

        // 2. Auto-detect model arm rest pose -> standard MMD A-pose (38 deg below horizontal), projected onto XY plane
        int upperArmL = targetSkeleton.FindHumanoidBone(HumanoidBoneId.LeftUpperArm);
        int lowerArmL = targetSkeleton.FindHumanoidBone(HumanoidBoneId.LeftLowerArm);
        int handL = targetSkeleton.FindHumanoidBone(HumanoidBoneId.LeftHand);
        int upperArmR = targetSkeleton.FindHumanoidBone(HumanoidBoneId.RightUpperArm);
        int lowerArmR = targetSkeleton.FindHumanoidBone(HumanoidBoneId.RightLowerArm);
        int handR = targetSkeleton.FindHumanoidBone(HumanoidBoneId.RightHand);

        const float mmdArmRad = 38f * (MathF.PI / 180f);
        float mmdSignX = facesNegZ ? -1f : 1f;
        Quaternion qA_L = Quaternion.Identity;
        Quaternion qA_R = Quaternion.Identity;
        int refEndL = handL >= 0 ? handL : lowerArmL;
        if (upperArmL >= 0 && refEndL >= 0)
        {
            Vector3 dirL = targetSkeleton.Bones[refEndL].RestWorldPosition - targetSkeleton.Bones[upperArmL].RestWorldPosition;
            dirL.Z = 0f;
            Vector3 mmdL = new(mmdSignX * MathF.Cos(mmdArmRad), -MathF.Sin(mmdArmRad), 0f);
            qA_L = FromToRotation(dirL, mmdL);
        }
        int refEndR = handR >= 0 ? handR : lowerArmR;
        if (upperArmR >= 0 && refEndR >= 0)
        {
            Vector3 dirR = targetSkeleton.Bones[refEndR].RestWorldPosition - targetSkeleton.Bones[upperArmR].RestWorldPosition;
            dirR.Z = 0f;
            Vector3 mmdR = new(-mmdSignX * MathF.Cos(mmdArmRad), -MathF.Sin(mmdArmRad), 0f);
            qA_R = FromToRotation(dirR, mmdR);
        }

        Quaternion invQA_L = Quaternion.Conjugate(qA_L);
        Quaternion invQA_R = Quaternion.Conjugate(qA_R);

        // Classify each bone's arm-chain tag: 0=none, 1=UpperArm_L, 2=L descendant, 3=UpperArm_R, 4=R descendant
        byte[] armTag = new byte[bCount];
        for (int i = 0; i < bCount; i++)
        {
            if (i == upperArmL) { armTag[i] = 1; continue; }
            if (i == upperArmR) { armTag[i] = 3; continue; }
            int cur = targetSkeleton.Bones[i].ParentIndex;
            int guard = 0;
            while (cur >= 0 && cur < bCount && guard++ < 64)
            {
                if (cur == upperArmL) { armTag[i] = 2; break; }
                if (cur == upperArmR) { armTag[i] = 4; break; }
                cur = targetSkeleton.Bones[cur].ParentIndex;
            }
        }

        // Accumulate MMD root chain separately so they compose cleanly without colliding on Hips
        bool hasRootChain = false;
        Vector3 pMother = Vector3.Zero, pCenter = Vector3.Zero, pGroove = Vector3.Zero, pWaist = Vector3.Zero, pLower = Vector3.Zero, pUpper = Vector3.Zero;
        Quaternion qMother = Quaternion.Identity, qCenter = Quaternion.Identity, qGroove = Quaternion.Identity, qWaist = Quaternion.Identity, qLower = Quaternion.Identity, qUpper = Quaternion.Identity;
        bool hasUpper = false;
        Quaternion qUpper3 = Quaternion.Identity;
        bool hasUpper3 = false;

        // Foot IK / Ankle FK tracking for 2-bone analytic leg IK
        bool hasFootIkL = false, hasFootIkR = false;
        Vector3 pFootIkL = Vector3.Zero, pFootIkR = Vector3.Zero;
        Quaternion qFootIkL = Quaternion.Identity, qFootIkR = Quaternion.Identity;
        Quaternion qAnkleFkL = Quaternion.Identity, qAnkleFkR = Quaternion.Identity;
        bool hasLegFkL = false, hasLegFkR = false;

        // Accumulate optional MMD twist bones when target skeleton has no exact twist bone name
        Quaternion twistUpperL = Quaternion.Identity, twistUpperR = Quaternion.Identity;
        Quaternion twistLowerL = Quaternion.Identity, twistLowerR = Quaternion.Identity;
        bool hasLeftArmTrack = false, hasRightArmTrack = false;
        bool wroteUpperL = false, wroteUpperR = false;

        var pendingWorld = new Dictionary<int, (Vector3 PosRh, Quaternion QWorldRh)>();

        foreach (var kv in BoneTracks)
        {
            var keys = kv.Value;
            if (keys.Length == 0) continue;

            SampleBoneTrack(keys, f, out Vector3 rawPos, out Quaternion rawRot);
            Quaternion qRh = ConvertVmdRot(rawRot, facesNegZ);
            Vector3 pRh = ConvertVmdPos(rawPos, posScale, facesNegZ);

            // Intercept MMD root chain, upper body, and IK bones before general mapping
            switch (kv.Key)
            {
                case "全ての親": pMother = pRh; qMother = qRh; hasRootChain = true; continue;
                case "センター": pCenter = pRh; qCenter = qRh; hasRootChain = true; continue;
                case "グルーブ": pGroove = pRh; qGroove = qRh; hasRootChain = true; continue;
                case "腰": pWaist = pRh; qWaist = qRh; hasRootChain = true; continue;
                case "下半身": pLower = pRh; qLower = qRh; hasRootChain = true; continue;
                case "上半身": pUpper = pRh; qUpper = qRh; hasUpper = true; continue;
                case "左足ＩＫ": pFootIkL = pRh; qFootIkL = qRh; hasFootIkL = true; continue;
                case "右足ＩＫ": pFootIkR = pRh; qFootIkR = qRh; hasFootIkR = true; continue;
                case "左つま先ＩＫ": continue;
                case "右つま先ＩＫ": continue;
                case "左足首": qAnkleFkL = qRh; break;
                case "右足首": qAnkleFkR = qRh; break;
                case "左足": case "左ひざ": hasLegFkL = true; break;
                case "右足": case "右ひざ": hasLegFkR = true; break;
                case "上半身3":
                    if (upperChestIdx < 0)
                    {
                        qUpper3 = qRh;
                        hasUpper3 = true;
                        continue;
                    }
                    break;
            }

            int targetIdx = targetSkeleton.FindBoneIndex(kv.Key);
            if (targetIdx < 0)
            {
                // Fold MMD twist bones into parent arm bone when model has no matching twist bone name
                switch (kv.Key)
                {
                    case "左腕捩": twistUpperL = Quaternion.Normalize(twistUpperL * qRh); continue;
                    case "右腕捩": twistUpperR = Quaternion.Normalize(twistUpperR * qRh); continue;
                    case "左手捩": twistLowerL = Quaternion.Normalize(twistLowerL * qRh); continue;
                    case "右手捩": twistLowerR = Quaternion.Normalize(twistLowerR * qRh); continue;
                }

                var hId = SkeletonData.ClassifyHumanoidBone(kv.Key);
                if (hId != HumanoidBoneId.None)
                    targetIdx = targetSkeleton.FindHumanoidBone(hId);
            }

            if (targetIdx < 0 || targetIdx >= bCount) continue;

            byte tag = armTag[targetIdx];
            if (tag == 1) { hasLeftArmTrack = true; wroteUpperL = true; }
            else if (tag == 2) hasLeftArmTrack = true;
            else if (tag == 3) { hasRightArmTrack = true; wroteUpperR = true; }
            else if (tag == 4) hasRightArmTrack = true;

            pendingWorld[targetIdx] = (pRh, qRh);
        }

        // Compose full MMD root chain into Hips world transform
        Vector3 pHipsWorld = Vector3.Zero;
        Quaternion qHipsWorld = Quaternion.Identity;
        if (hasRootChain)
        {
            Vector3 pAccum = pMother;
            Quaternion qAccum = qMother;
            pAccum += Vector3.Transform(pCenter, Matrix4x4.CreateFromQuaternion(qAccum));
            qAccum = Quaternion.Normalize(qAccum * qCenter);
            pAccum += Vector3.Transform(pGroove, Matrix4x4.CreateFromQuaternion(qAccum));
            qAccum = Quaternion.Normalize(qAccum * qGroove);
            pAccum += Vector3.Transform(pWaist, Matrix4x4.CreateFromQuaternion(qAccum));
            qAccum = Quaternion.Normalize(qAccum * qWaist);
            pHipsWorld = pAccum + Vector3.Transform(pLower, Matrix4x4.CreateFromQuaternion(qAccum));
            qHipsWorld = Quaternion.Normalize(qAccum * qLower);

            if (hipsIdx >= 0)
                pendingWorld[hipsIdx] = (pHipsWorld, qHipsWorld);
        }

        // Counter-rotate Spine against LowerBody because MMD 上半身 & 下半身 are siblings while GLB Spine is child of Hips
        if (spineIdx >= 0 && (hasUpper || MathF.Abs(qLower.W) < 0.999999f))
        {
            Quaternion qSpineWorld = Quaternion.Normalize(Quaternion.Conjugate(qLower) * qUpper);
            pendingWorld[spineIdx] = (pUpper, qSpineWorld);
        }

        // Fold 上半身3 into Chest when model has no UpperChest
        if (hasUpper3 && chestIdx >= 0)
        {
            var cur = pendingWorld.TryGetValue(chestIdx, out var e) ? e : (Vector3.Zero, Quaternion.Identity);
            pendingWorld[chestIdx] = (cur.Item1, Quaternion.Normalize(cur.Item2 * qUpper3));
        }

        // Apply twist folds if present (bone-local twist applied BEFORE parent rotation: cur * twist)
        if (upperArmL >= 0 && MathF.Abs(twistUpperL.W) < 0.999999f)
        {
            var cur = pendingWorld.TryGetValue(upperArmL, out var e) ? e : (Vector3.Zero, Quaternion.Identity);
            pendingWorld[upperArmL] = (cur.Item1, Quaternion.Normalize(cur.Item2 * twistUpperL));
            hasLeftArmTrack = true;
            wroteUpperL = true;
        }
        if (upperArmR >= 0 && MathF.Abs(twistUpperR.W) < 0.999999f)
        {
            var cur = pendingWorld.TryGetValue(upperArmR, out var e) ? e : (Vector3.Zero, Quaternion.Identity);
            pendingWorld[upperArmR] = (cur.Item1, Quaternion.Normalize(cur.Item2 * twistUpperR));
            hasRightArmTrack = true;
            wroteUpperR = true;
        }
        if (lowerArmL >= 0 && MathF.Abs(twistLowerL.W) < 0.999999f)
        {
            var cur = pendingWorld.TryGetValue(lowerArmL, out var e) ? e : (Vector3.Zero, Quaternion.Identity);
            pendingWorld[lowerArmL] = (cur.Item1, Quaternion.Normalize(cur.Item2 * twistLowerL));
            hasLeftArmTrack = true;
        }
        if (lowerArmR >= 0 && MathF.Abs(twistLowerR.W) < 0.999999f)
        {
            var cur = pendingWorld.TryGetValue(lowerArmR, out var e) ? e : (Vector3.Zero, Quaternion.Identity);
            pendingWorld[lowerArmR] = (cur.Item1, Quaternion.Normalize(cur.Item2 * twistLowerR));
            hasRightArmTrack = true;
        }

        // Ensure A-pose offset is applied to upper arm if only descendants were keyed
        if (hasLeftArmTrack && !wroteUpperL && upperArmL >= 0)
            pendingWorld[upperArmL] = (Vector3.Zero, Quaternion.Identity);
        if (hasRightArmTrack && !wroteUpperR && upperArmR >= 0)
            pendingWorld[upperArmR] = (Vector3.Zero, Quaternion.Identity);

        foreach (var kv in pendingWorld)
        {
            int targetIdx = kv.Key;
            var bone = targetSkeleton.Bones[targetIdx];
            var (pRh, qRh) = kv.Value;

            // Exact telescoping T-pose -> A-pose adjustment in RH model space
            Quaternion qWorld = armTag[targetIdx] switch
            {
                1 => Quaternion.Normalize(qRh * qA_L),
                2 => Quaternion.Normalize(invQA_L * qRh * qA_L),
                3 => Quaternion.Normalize(qRh * qA_R),
                4 => Quaternion.Normalize(invQA_R * qRh * qA_R),
                _ => qRh,
            };

            Quaternion invRest = Quaternion.Conjugate(bone.RestWorldRotation);
            Quaternion localRot = Quaternion.Normalize(invRest * qWorld * bone.RestWorldRotation);
            Vector3 localPos = Vector3.Zero;
            if (pRh.LengthSquared() > 1e-10f)
            {
                Matrix4x4 parentRest = (bone.ParentIndex >= 0 && bone.ParentIndex < bCount)
                    ? targetSkeleton.Bones[bone.ParentIndex].RestWorldMatrix
                    : Matrix4x4.Identity;
                localPos = Matrix4x4.Invert(parentRest, out var invParent)
                    ? Vector3.TransformNormal(pRh, invParent)
                    : pRh;
            }

            outPose[bone.Name] = BoneLocalTransform.FromPose(localPos, localRot);
        }

        // 3. 2-Bone Analytic Leg IK for GLB/VRM/FBX
        bool solveLeftIk = uLegL >= 0 && lLegL >= 0 && footL >= 0 &&
            (hasFootIkL || (hipsIdx >= 0 && pHipsWorld.LengthSquared() > 1e-6f && !hasLegFkL));
        bool solveRightIk = uLegR >= 0 && lLegR >= 0 && footR >= 0 &&
            (hasFootIkR || (hipsIdx >= 0 && pHipsWorld.LengthSquared() > 1e-6f && !hasLegFkR));

        if (solveLeftIk)
        {
            ApplyAnalyticLegIk(
                targetSkeleton, outPose,
                uLegL, lLegL, footL,
                pMother, qMother, qHipsWorld,
                pFootIkL, qFootIkL, qAnkleFkL,
                hasFootIkL);
        }
        if (solveRightIk)
        {
            ApplyAnalyticLegIk(
                targetSkeleton, outPose,
                uLegR, lLegR, footR,
                pMother, qMother, qHipsWorld,
                pFootIkR, qFootIkR, qAnkleFkR,
                hasFootIkR);
        }
    }

    private static Quaternion ConvertVmdRot(Quaternion rawRot, bool facesNegZ)
    {
        Quaternion q = facesNegZ
            ? new Quaternion(rawRot.X, -rawRot.Y, -rawRot.Z, rawRot.W)
            : new Quaternion(-rawRot.X, -rawRot.Y, rawRot.Z, rawRot.W);
        return q.LengthSquared() > 1e-8f ? Quaternion.Normalize(q) : Quaternion.Identity;
    }

    private static Vector3 ConvertVmdPos(Vector3 rawPos, float posScale, bool facesNegZ)
        => facesNegZ
            ? new Vector3(-rawPos.X * posScale, rawPos.Y * posScale, rawPos.Z * posScale)
            : new Vector3(rawPos.X * posScale, rawPos.Y * posScale, -rawPos.Z * posScale);

    private static void EvaluateAncestorChainWorld(
        SkeletonData skel,
        Dictionary<string, BoneLocalTransform> pose,
        int boneIdx,
        out Matrix4x4 worldMat,
        out Quaternion worldRot)
    {
        var chain = new List<int>(16);
        int cur = boneIdx;
        int guard = 0;
        while (cur >= 0 && cur < skel.Bones.Length && guard++ < 64)
        {
            chain.Add(cur);
            cur = skel.Bones[cur].ParentIndex;
        }

        Matrix4x4 w = Matrix4x4.Identity;
        for (int k = chain.Count - 1; k >= 0; k--)
        {
            var b = skel.Bones[chain[k]];
            Vector3 lp = b.BindLocalPosition;
            Quaternion lr = b.BindLocalRotation;
            if (pose.TryGetValue(b.Name, out var ov))
            {
                if (ov.HasPosition) lp += ov.PositionDelta;
                if (ov.HasRotation) lr = Quaternion.Normalize(lr * ov.RotationDelta);
            }
            Matrix4x4 local = Matrix4x4.CreateScale(b.BindLocalScale)
                            * Matrix4x4.CreateFromQuaternion(lr)
                            * Matrix4x4.CreateTranslation(lp);
            w = local * w;
        }

        worldMat = w;
        worldRot = Matrix4x4.Decompose(w, out _, out var r, out _)
            ? Quaternion.Normalize(r)
            : Quaternion.Identity;
    }

    private static void ApplyAnalyticLegIk(
        SkeletonData skel,
        Dictionary<string, BoneLocalTransform> outPose,
        int upperLegIdx,
        int lowerLegIdx,
        int footIdx,
        Vector3 pMother,
        Quaternion qMother,
        Quaternion qHipsWorld,
        Vector3 pFootIk,
        Quaternion qFootIk,
        Quaternion qAnkleFk,
        bool hasFootIk)
    {
        var bUpper = skel.Bones[upperLegIdx];
        var bLower = skel.Bones[lowerLegIdx];
        var bFoot = skel.Bones[footIdx];

        float l1 = Vector3.Distance(bLower.RestWorldPosition, bUpper.RestWorldPosition);
        float l2 = Vector3.Distance(bFoot.RestWorldPosition, bLower.RestWorldPosition);
        if (l1 < 1e-4f || l2 < 1e-4f) return;

        // Clear leg FK overrides before solving IK so math starts from parent-posed base
        outPose.Remove(bUpper.Name);
        outPose.Remove(bLower.Name);
        outPose.Remove(bFoot.Name);

        EvaluateAncestorChainWorld(skel, outPose, upperLegIdx, out var wUpper0, out var qUpper0);
        EvaluateAncestorChainWorld(skel, outPose, lowerLegIdx, out var wLower0, out _);
        EvaluateAncestorChainWorld(skel, outPose, footIdx, out var wFoot0, out _);

        Vector3 hipPos = wUpper0.Translation;
        Vector3 kneePos0 = wLower0.Translation;
        Vector3 anklePos0 = wFoot0.Translation;

        Vector3 ikOffset = hasFootIk ? pFootIk : Vector3.Zero;
        Vector3 targetFootPos = bFoot.RestWorldPosition + Vector3.Transform(ikOffset, Matrix4x4.CreateFromQuaternion(qMother)) + pMother;

        Vector3 toTarget = targetFootPos - hipPos;
        float rawDist = toTarget.Length();
        if (rawDist < 1e-5f) return;
        Vector3 dirT = toTarget / rawDist;
        float dist = Math.Clamp(rawDist, MathF.Abs(l1 - l2) + 1e-4f, (l1 + l2) * 0.9995f);

        float cosAlpha = Math.Clamp((l1 * l1 + dist * dist - l2 * l2) / (2f * l1 * dist), -1f, 1f);
        float alpha = MathF.Acos(cosAlpha);

        Vector3 pole = Vector3.Transform(skel.ModelForward, Matrix4x4.CreateFromQuaternion(qHipsWorld));
        Vector3 bendSide = Vector3.Cross(dirT, pole);
        if (bendSide.LengthSquared() < 1e-6f)
            bendSide = Vector3.Cross(dirT, Vector3.UnitX);
        if (bendSide.LengthSquared() < 1e-6f) return;
        bendSide = Vector3.Normalize(bendSide);

        Vector3 bendFwd = Vector3.Cross(bendSide, dirT);
        if (bendFwd.LengthSquared() < 1e-6f) return;
        bendFwd = Vector3.Normalize(bendFwd);
        if (Vector3.Dot(bendFwd, pole) < 0f) bendFwd = -bendFwd;

        Vector3 desiredKneePos = hipPos + (dirT * MathF.Cos(alpha) + bendFwd * MathF.Sin(alpha)) * l1;

        // Rotate UpperLeg toward desiredKneePos
        Vector3 posedThighDir = kneePos0 - hipPos;
        Quaternion qULegDelta = FromToRotation(posedThighDir, desiredKneePos - hipPos);
        Quaternion dRotUpper = Quaternion.Normalize(Quaternion.Conjugate(qUpper0) * qULegDelta * qUpper0);
        outPose[bUpper.Name] = BoneLocalTransform.FromPose(Vector3.Zero, dRotUpper);

        // Rotate LowerLeg toward targetFootPos
        EvaluateAncestorChainWorld(skel, outPose, lowerLegIdx, out var wLower1, out var qLower1);
        EvaluateAncestorChainWorld(skel, outPose, footIdx, out var wFoot1, out _);
        Vector3 posedShinDir = wFoot1.Translation - wLower1.Translation;
        Quaternion qLLegDelta = FromToRotation(posedShinDir, targetFootPos - wLower1.Translation);
        Quaternion dRotLower = Quaternion.Normalize(Quaternion.Conjugate(qLower1) * qLLegDelta * qLower1);
        outPose[bLower.Name] = BoneLocalTransform.FromPose(Vector3.Zero, dRotLower);

        // Orient Foot to match IK / ankle rotation (keeps foot level on ground during squats/steps)
        if (hasFootIk || MathF.Abs(qAnkleFk.W) < 0.999999f)
        {
            EvaluateAncestorChainWorld(skel, outPose, footIdx, out _, out var qFootFk);
            Quaternion qFootDesired = Quaternion.Normalize(qMother * qFootIk * qAnkleFk);
            Quaternion dRotFoot = Quaternion.Normalize(Quaternion.Conjugate(qFootFk) * qFootDesired * bFoot.RestWorldRotation);
            outPose[bFoot.Name] = BoneLocalTransform.FromPose(Vector3.Zero, dRotFoot);
        }
    }

    private static Quaternion FromToRotation(Vector3 from, Vector3 to)
    {
        float lf = from.Length();
        float lt = to.Length();
        if (lf < 1e-6f || lt < 1e-6f) return Quaternion.Identity;
        from /= lf;
        to /= lt;
        float dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        if (dot > 0.99999f) return Quaternion.Identity;
        if (dot < -0.99999f)
            return Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI);
        Vector3 axis = Vector3.Cross(from, to);
        float aLen = axis.Length();
        if (aLen < 1e-6f) return Quaternion.Identity;
        return Quaternion.Normalize(Quaternion.CreateFromAxisAngle(axis / aLen, MathF.Acos(dot)));
    }

    public void EvaluateMorphs(
        float vmdFrame,
        ShapeKeys.ShapeKeyData[]? availableKeys,
        List<(string Name, float Weight)> outWeights)
    {
        if (MorphTracks.Count == 0 || availableKeys == null || availableKeys.Length == 0)
            return;

        float f = MathF.Max(0f, vmdFrame);
        foreach (var kv in MorphTracks)
        {
            var keys = kv.Value;
            if (keys.Length == 0) continue;
            float w = SampleMorphTrack(keys, f);
            if (!float.IsFinite(w) || MathF.Abs(w) <= 1e-4f) continue;

            string? resolved = ResolveMorphName(kv.Key, availableKeys);
            if (resolved != null)
                outWeights.Add((resolved, w));
        }
    }

    private static string? ResolveMorphName(string mmdName, ShapeKeys.ShapeKeyData[] available)
    {
        // 1. Exact match
        for (int i = 0; i < available.Length; i++)
            if (string.Equals(available[i].Name, mmdName, StringComparison.Ordinal))
                return available[i].Name;

        // 2. Fallback mapping from MMD Japanese names to VRChat / VRM names
        string[]? candidates = mmdName switch
        {
            "あ" => new[] { "vrc.v_aa", "aa", "a", "Fcl_MTH_A", "MTH_A" },
            "い" => new[] { "vrc.v_ih", "ih", "i", "Fcl_MTH_I", "MTH_I" },
            "う" => new[] { "vrc.v_ou", "ou", "u", "Fcl_MTH_U", "MTH_U" },
            "え" => new[] { "vrc.v_e", "ee", "e", "Fcl_MTH_E", "MTH_E" },
            "お" => new[] { "vrc.v_oh", "oh", "o", "Fcl_MTH_O", "MTH_O" },
            "まばたき" => new[] { "blink", "Fcl_EYE_Close", "EYE_Close", "Blink" },
            "ウィンク" => new[] { "blinkLeft", "Fcl_EYE_Close_L", "wink_l", "Wink" },
            "ウィンク右" => new[] { "blinkRight", "Fcl_EYE_Close_R", "wink_r" },
            "笑い" => new[] { "happy", "joy", "smile", "Fcl_ALL_Joy", "Fcl_EYE_Joy" },
            "怒り" => new[] { "angry", "anger", "Fcl_ALL_Angry", "Fcl_BRW_Angry" },
            "困る" => new[] { "sad", "sorrow", "Fcl_ALL_Sorrow", "Fcl_BRW_Sorrow" },
            "びっくり" => new[] { "surprised", "surprise", "Fcl_ALL_Surprised" },
            _ => null,
        };

        if (candidates == null) return null;
        for (int c = 0; c < candidates.Length; c++)
        {
            string cand = candidates[c];
            for (int i = 0; i < available.Length; i++)
                if (string.Equals(available[i].Name, cand, StringComparison.OrdinalIgnoreCase))
                    return available[i].Name;
        }
        return null;
    }

    private static void SampleBoneTrack(VmdBoneKeyframe[] keys, float frame, out Vector3 pos, out Quaternion rot)
    {
        if (keys.Length == 1 || frame <= keys[0].Frame)
        {
            pos = keys[0].Position;
            rot = keys[0].Rotation;
            return;
        }
        if (frame >= keys[^1].Frame)
        {
            pos = keys[^1].Position;
            rot = keys[^1].Rotation;
            return;
        }

        int lo = 0, hi = keys.Length - 1;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) >> 1;
            if (keys[mid].Frame <= frame) lo = mid;
            else hi = mid;
        }

        var k0 = keys[lo];
        var k1 = keys[hi];
        float span = MathF.Max(1e-5f, k1.Frame - k0.Frame);
        float t = Math.Clamp((frame - k0.Frame) / span, 0f, 1f);

        float tx = SolveBezierY(t, k1.X1 / 127f, k1.Y1 / 127f, k1.X2 / 127f, k1.Y2 / 127f);
        float ty = SolveBezierY(t, k1.YX1 / 127f, k1.YY1 / 127f, k1.YX2 / 127f, k1.YY2 / 127f);
        float tz = SolveBezierY(t, k1.ZX1 / 127f, k1.ZY1 / 127f, k1.ZX2 / 127f, k1.ZY2 / 127f);
        float tr = SolveBezierY(t, k1.RX1 / 127f, k1.RY1 / 127f, k1.RX2 / 127f, k1.RY2 / 127f);

        pos = new Vector3(
            k0.Position.X + (k1.Position.X - k0.Position.X) * tx,
            k0.Position.Y + (k1.Position.Y - k0.Position.Y) * ty,
            k0.Position.Z + (k1.Position.Z - k0.Position.Z) * tz);
        rot = BonePoseTimeline.SafeSlerp(k0.Rotation, k1.Rotation, tr);
    }

    private static float SampleMorphTrack(VmdMorphKeyframe[] keys, float frame)
    {
        if (keys.Length == 1 || frame <= keys[0].Frame)
            return keys[0].Weight;
        if (frame >= keys[^1].Frame)
            return keys[^1].Weight;

        int lo = 0, hi = keys.Length - 1;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) >> 1;
            if (keys[mid].Frame <= frame) lo = mid;
            else hi = mid;
        }

        var k0 = keys[lo];
        var k1 = keys[hi];
        float span = MathF.Max(1e-5f, k1.Frame - k0.Frame);
        float t = Math.Clamp((frame - k0.Frame) / span, 0f, 1f);
        return k0.Weight + (k1.Weight - k0.Weight) * t;
    }

    /// <summary>
    /// Exact MMD cubic Bezier curve evaluation (P0=(0,0), P1=(x1,y1), P2=(x2,y2), P3=(1,1)).
    /// </summary>
    internal static float SolveBezierY(float t, float x1, float y1, float x2, float y2)
    {
        if (MathF.Abs(x1 - y1) < 1e-4f && MathF.Abs(x2 - y2) < 1e-4f)
            return t;

        float x = t;
        float low = 0f, high = 1f;
        float s = t;
        for (int i = 0; i < 8; i++)
        {
            float bx = EvalBezier(s, x1, x2) - x;
            if (MathF.Abs(bx) < 1e-4f) break;
            if (bx < 0f) low = s;
            else high = s;
            s = (low + high) * 0.5f;
        }
        return EvalBezier(s, y1, y2);
    }

    private static float EvalBezier(float s, float p1, float p2)
    {
        float u = 1f - s;
        return 3f * u * u * s * p1 + 3f * u * s * s * p2 + s * s * s;
    }
}

internal static class VmdParser
{
    public static VmdMotionClip? Parse(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        try
        {
            byte[] bytes = File.ReadAllBytes(filePath);
            return Parse(bytes);
        }
        catch (Exception ex)
        {
            ModelLoadHelper.Log($"VMD parse failed ({filePath}): {ex.Message}");
            return null;
        }
    }

    public static VmdMotionClip? Parse(byte[] bytes)
    {
        if (bytes.Length < 30 + 10 + 4)
            return null;

        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
        Encoding sjis;
        try { sjis = Encoding.GetEncoding(932); }
        catch { sjis = Encoding.UTF8; }

        using var ms = new MemoryStream(bytes, writable: false);
        using var br = new BinaryReader(ms);

        string header = Encoding.ASCII.GetString(br.ReadBytes(30)).TrimEnd('\0', ' ');
        int modelNameBytes;
        if (header.StartsWith("Vocaloid Motion Data 0002", StringComparison.Ordinal))
            modelNameBytes = 20;
        else if (header.StartsWith("Vocaloid Motion Data file", StringComparison.Ordinal))
            modelNameBytes = 10;
        else
            return null;

        if (ms.Position + modelNameBytes + 4 > ms.Length)
            return null;

        string modelName = DecodeShiftJis(br.ReadBytes(modelNameBytes), sjis);
        uint maxFrame = 0;

        // Bone keyframes
        uint boneCount = br.ReadUInt32();
        var boneDict = new Dictionary<string, List<VmdBoneKeyframe>>(StringComparer.Ordinal);
        const int boneEntrySize = 15 + 4 + 12 + 16 + 64; // 111 bytes

        for (uint i = 0; i < boneCount; i++)
        {
            if (ms.Position + boneEntrySize > ms.Length) break;
            string boneName = DecodeShiftJis(br.ReadBytes(15), sjis);
            uint frame = br.ReadUInt32();
            var pos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            var rot = new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            if (rot.LengthSquared() > 1e-8f) rot = Quaternion.Normalize(rot);
            else rot = Quaternion.Identity;

            byte[] interp = br.ReadBytes(64);
            // MMD standard layout: [0]=X_ax, [4]=X_ay, [8]=X_bx, [12]=X_by, Y=+1, Z=+2, R=+3
            var kf = new VmdBoneKeyframe(
                frame, pos, rot,
                interp[0], interp[4], interp[8], interp[12],
                interp[1], interp[5], interp[9], interp[13],
                interp[2], interp[6], interp[10], interp[14],
                interp[3], interp[7], interp[11], interp[15]);

            if (!string.IsNullOrEmpty(boneName))
            {
                if (!boneDict.TryGetValue(boneName, out var list))
                    boneDict[boneName] = list = new List<VmdBoneKeyframe>();
                list.Add(kf);
                if (frame > maxFrame) maxFrame = frame;
            }
        }

        // Morph keyframes
        var morphDict = new Dictionary<string, List<VmdMorphKeyframe>>(StringComparer.Ordinal);
        if (ms.Position + 4 <= ms.Length)
        {
            uint morphCount = br.ReadUInt32();
            const int morphEntrySize = 15 + 4 + 4; // 23 bytes
            for (uint i = 0; i < morphCount; i++)
            {
                if (ms.Position + morphEntrySize > ms.Length) break;
                string morphName = DecodeShiftJis(br.ReadBytes(15), sjis);
                uint frame = br.ReadUInt32();
                float weight = br.ReadSingle();

                if (!string.IsNullOrEmpty(morphName))
                {
                    if (!morphDict.TryGetValue(morphName, out var list))
                        morphDict[morphName] = list = new List<VmdMorphKeyframe>();
                    list.Add(new VmdMorphKeyframe(frame, weight));
                    if (frame > maxFrame) maxFrame = frame;
                }
            }
        }

        var boneTracks = new Dictionary<string, VmdBoneKeyframe[]>(boneDict.Count, StringComparer.Ordinal);
        foreach (var kv in boneDict)
        {
            kv.Value.Sort((a, b) => a.Frame.CompareTo(b.Frame));
            boneTracks[kv.Key] = kv.Value.ToArray();
        }

        var morphTracks = new Dictionary<string, VmdMorphKeyframe[]>(morphDict.Count, StringComparer.Ordinal);
        foreach (var kv in morphDict)
        {
            kv.Value.Sort((a, b) => a.Frame.CompareTo(b.Frame));
            morphTracks[kv.Key] = kv.Value.ToArray();
        }

        return new VmdMotionClip
        {
            ModelName = modelName,
            MaxFrame = maxFrame,
            BoneTracks = boneTracks,
            MorphTracks = morphTracks,
        };
    }

    private static string DecodeShiftJis(byte[] buf, Encoding sjis)
    {
        int zero = Array.IndexOf(buf, (byte)0);
        int len = zero >= 0 ? zero : buf.Length;
        return len <= 0 ? string.Empty : sjis.GetString(buf, 0, len).Trim();
    }
}

internal static class VmdMotionCache
{
    private sealed class VmdCacheEntry
    {
        public string PathLower = string.Empty;
        public long WriteTicks;
        public long FileLen;
        public long LastStatTickMs;
        public VmdMotionClip Clip = null!;
    }

    private const int MaxEntries = 16;
    private const long StatCacheTtlMs = 1000;
    private static readonly object s_lock = new();
    private static readonly List<VmdCacheEntry> s_lru = new();

    public static VmdMotionClip? GetOrLoad(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;

        string normLower;
        try
        {
            normLower = Path.GetFullPath(filePath.Trim()).ToLowerInvariant();
        }
        catch
        {
            normLower = filePath.Trim().ToLowerInvariant();
        }

        long now = Environment.TickCount64;
        lock (s_lock)
        {
            for (int i = s_lru.Count - 1; i >= 0; i--)
            {
                var e = s_lru[i];
                if (string.Equals(e.PathLower, normLower, StringComparison.Ordinal) &&
                    (now - e.LastStatTickMs) < StatCacheTtlMs)
                {
                    s_lru.RemoveAt(i);
                    s_lru.Add(e);
                    return e.Clip;
                }
            }
        }

        string fullLower;
        long ticks;
        long len;
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists) return null;
            fullLower = info.FullName.ToLowerInvariant();
            ticks = info.LastWriteTimeUtc.Ticks;
            len = info.Length;
        }
        catch
        {
            return null;
        }

        lock (s_lock)
        {
            for (int i = s_lru.Count - 1; i >= 0; i--)
            {
                var e = s_lru[i];
                if (e.WriteTicks == ticks && e.FileLen == len &&
                    string.Equals(e.PathLower, fullLower, StringComparison.Ordinal))
                {
                    e.LastStatTickMs = now;
                    s_lru.RemoveAt(i);
                    s_lru.Add(e);
                    return e.Clip;
                }
            }
        }

        var clip = VmdParser.Parse(filePath);
        if (clip == null) return null;

        lock (s_lock)
        {
            s_lru.Add(new VmdCacheEntry
            {
                PathLower = fullLower,
                WriteTicks = ticks,
                FileLen = len,
                LastStatTickMs = now,
                Clip = clip,
            });
            while (s_lru.Count > MaxEntries)
                s_lru.RemoveAt(0);
        }
        return clip;
    }
}
