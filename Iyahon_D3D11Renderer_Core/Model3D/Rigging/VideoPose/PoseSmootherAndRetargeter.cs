using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.Rigging.VideoPose;

internal sealed class OneEuroFilter1D
{
    private readonly float _minCutoff;
    private readonly float _beta;
    private readonly float _dCutoff;
    private bool _hasPrev;
    private float _prevX;
    private float _prevDx;
    private double _prevT;

    public OneEuroFilter1D(float minCutoff = 1.2f, float beta = 0.08f, float dCutoff = 1.0f)
    {
        _minCutoff = MathF.Max(0.05f, minCutoff);
        _beta = MathF.Max(0f, beta);
        _dCutoff = MathF.Max(0.05f, dCutoff);
    }

    private static float Alpha(float cutoff, float dt)
    {
        float tau = 1f / (2f * MathF.PI * MathF.Max(1e-4f, cutoff));
        return 1f / (1f + tau / MathF.Max(1e-5f, dt));
    }

    public float Filter(float x, double timestampSec)
    {
        if (!_hasPrev)
        {
            _hasPrev = true;
            _prevX = x;
            _prevDx = 0f;
            _prevT = timestampSec;
            return x;
        }

        float dt = (float)Math.Max(1e-4, timestampSec - _prevT);
        float dx = (x - _prevX) / dt;
        float aD = Alpha(_dCutoff, dt);
        float edx = aD * dx + (1f - aD) * _prevDx;

        float cutoff = _minCutoff + _beta * MathF.Abs(edx);
        float a = Alpha(cutoff, dt);
        float filtered = a * x + (1f - a) * _prevX;

        _prevX = filtered;
        _prevDx = edx;
        _prevT = timestampSec;
        return filtered;
    }
}

internal static class PoseSmootherAndRetargeter
{
    private static readonly (int A, int B)[] MirrorSwapPairs = BuildMirrorPairs();

    private static (int A, int B)[] BuildMirrorPairs()
    {
        var list = new List<(int, int)>
        {
            (PoseFrame3D.LEye, PoseFrame3D.REye),
            (PoseFrame3D.LEar, PoseFrame3D.REar),
            (PoseFrame3D.LShoulder, PoseFrame3D.RShoulder),
            (PoseFrame3D.LElbow, PoseFrame3D.RElbow),
            (PoseFrame3D.LWrist, PoseFrame3D.RWrist),
            (PoseFrame3D.LHip, PoseFrame3D.RHip),
            (PoseFrame3D.LKnee, PoseFrame3D.RKnee),
            (PoseFrame3D.LAnkle, PoseFrame3D.RAnkle),
            (PoseFrame3D.LBigToe, PoseFrame3D.RBigToe),
            (PoseFrame3D.LSmallToe, PoseFrame3D.RSmallToe),
            (PoseFrame3D.LHeel, PoseFrame3D.RHeel),
        };
        for (int i = 0; i < 21; i++)
            list.Add((PoseFrame3D.LHandStart + i, PoseFrame3D.RHandStart + i));
        return list.ToArray();
    }

    public static List<PoseFrame3D> SmoothPoseSequence(
        IReadOnlyList<PoseFrame3D> rawFrames,
        float smoothingAmount,
        float minConfidence = 0.20f)
    {
        var result = new List<PoseFrame3D>(rawFrames.Count);
        if (rawFrames.Count == 0) return result;

        float s = Math.Clamp(smoothingAmount, 0f, 1f);
        if (s <= 0.01f)
        {
            for (int i = 0; i < rawFrames.Count; i++)
                result.Add(rawFrames[i].Clone());
            return result;
        }

        int count = rawFrames.Count;
        // Fill invalid frames by carrying forward last valid frame so bidirectional filtering stays continuous
        var filled = new PoseFrame3D[count];
        PoseFrame3D? lastValid = null;
        for (int i = 0; i < count; i++)
        {
            var src = rawFrames[i];
            var dst = src.Clone();
            if (!src.HasValidPose)
            {
                if (lastValid != null)
                {
                    Array.Copy(lastValid.Points3D, dst.Points3D, PoseFrame3D.LandmarkCount);
                    dst.RootImageNorm = lastValid.RootImageNorm;
                    dst.BodyScaleNorm = lastValid.BodyScaleNorm;
                    dst.HasValidPose = true;
                }
                filled[i] = dst;
                continue;
            }

            for (int k = 0; k < PoseFrame3D.LandmarkCount; k++)
            {
                Vector3 p = src.Points3D[k];
                bool confident = src.Scores[k] >= minConfidence && IsFinite(p);
                if (!confident && lastValid != null)
                {
                    dst.Points3D[k] = lastValid.Points3D[k];
                    dst.Scores[k] = lastValid.Scores[k] * 0.9f;
                }
                else if (!IsFinite(p))
                {
                    dst.Points3D[k] = lastValid != null ? lastValid.Points3D[k] : Vector3.Zero;
                }
            }
            lastValid = dst;
            filled[i] = dst;
        }

        // Pass 1: 3-frame median despiker removes single-frame detector glitches cleanly
        var despiked = new PoseFrame3D[count];
        for (int i = 0; i < count; i++)
            despiked[i] = filled[i].Clone();

        if (count >= 3)
        {
            for (int i = 1; i < count - 1; i++)
            {
                if (!filled[i - 1].HasValidPose || !filled[i].HasValidPose || !filled[i + 1].HasValidPose)
                    continue;
                for (int k = 0; k < PoseFrame3D.LandmarkCount; k++)
                {
                    Vector3 a = filled[i - 1].Points3D[k];
                    Vector3 b = filled[i].Points3D[k];
                    Vector3 c = filled[i + 1].Points3D[k];
                    if (IsFinite(a) && IsFinite(b) && IsFinite(c))
                    {
                        despiked[i].Points3D[k] = new Vector3(
                            Median3(a.X, b.X, c.X),
                            Median3(a.Y, b.Y, c.Y),
                            Median3(a.Z, b.Z, c.Z));
                    }
                }
                Vector2 ra = filled[i - 1].RootImageNorm;
                Vector2 rb = filled[i].RootImageNorm;
                Vector2 rc = filled[i + 1].RootImageNorm;
                despiked[i].RootImageNorm = new Vector2(Median3(ra.X, rb.X, rc.X), Median3(ra.Y, rb.Y, rc.Y));
            }
        }

        // Pass 2: Zero-phase bidirectional (forward + backward) One-Euro filter
        float minCutoff = Lerp(5.5f, 0.38f, s);
        float beta = Lerp(0.45f, 0.012f, s);

        var fxF = new OneEuroFilter1D[PoseFrame3D.LandmarkCount];
        var fyF = new OneEuroFilter1D[PoseFrame3D.LandmarkCount];
        var fzF = new OneEuroFilter1D[PoseFrame3D.LandmarkCount];
        var fxB = new OneEuroFilter1D[PoseFrame3D.LandmarkCount];
        var fyB = new OneEuroFilter1D[PoseFrame3D.LandmarkCount];
        var fzB = new OneEuroFilter1D[PoseFrame3D.LandmarkCount];
        for (int k = 0; k < PoseFrame3D.LandmarkCount; k++)
        {
            fxF[k] = new OneEuroFilter1D(minCutoff, beta);
            fyF[k] = new OneEuroFilter1D(minCutoff, beta);
            fzF[k] = new OneEuroFilter1D(minCutoff, beta);
            fxB[k] = new OneEuroFilter1D(minCutoff, beta);
            fyB[k] = new OneEuroFilter1D(minCutoff, beta);
            fzB[k] = new OneEuroFilter1D(minCutoff, beta);
        }
        var rootXF = new OneEuroFilter1D(minCutoff, beta);
        var rootYF = new OneEuroFilter1D(minCutoff, beta);
        var rootXB = new OneEuroFilter1D(minCutoff, beta);
        var rootYB = new OneEuroFilter1D(minCutoff, beta);

        var fwdPts = new Vector3[count][];
        var fwdRoot = new Vector2[count];
        for (int i = 0; i < count; i++)
        {
            var fp = new Vector3[PoseFrame3D.LandmarkCount];
            double ts = despiked[i].TimestampSec;
            for (int k = 0; k < PoseFrame3D.LandmarkCount; k++)
            {
                Vector3 p = despiked[i].Points3D[k];
                fp[k] = IsFinite(p)
                    ? new Vector3(fxF[k].Filter(p.X, ts), fyF[k].Filter(p.Y, ts), fzF[k].Filter(p.Z, ts))
                    : Vector3.Zero;
            }
            fwdPts[i] = fp;
            fwdRoot[i] = new Vector2(
                rootXF.Filter(despiked[i].RootImageNorm.X, ts),
                rootYF.Filter(despiked[i].RootImageNorm.Y, ts));
        }

        double tEnd = despiked[count - 1].TimestampSec;
        var bwdPts = new Vector3[count][];
        var bwdRoot = new Vector2[count];
        for (int i = count - 1; i >= 0; i--)
        {
            var bp = new Vector3[PoseFrame3D.LandmarkCount];
            double revTs = Math.Max(0.0, tEnd - despiked[i].TimestampSec);
            for (int k = 0; k < PoseFrame3D.LandmarkCount; k++)
            {
                Vector3 p = despiked[i].Points3D[k];
                bp[k] = IsFinite(p)
                    ? new Vector3(fxB[k].Filter(p.X, revTs), fyB[k].Filter(p.Y, revTs), fzB[k].Filter(p.Z, revTs))
                    : Vector3.Zero;
            }
            bwdPts[i] = bp;
            bwdRoot[i] = new Vector2(
                rootXB.Filter(despiked[i].RootImageNorm.X, revTs),
                rootYB.Filter(despiked[i].RootImageNorm.Y, revTs));
        }

        for (int i = 0; i < count; i++)
        {
            var outFrame = despiked[i];
            for (int k = 0; k < PoseFrame3D.LandmarkCount; k++)
                outFrame.Points3D[k] = (fwdPts[i][k] + bwdPts[i][k]) * 0.5f;
            outFrame.RootImageNorm = (fwdRoot[i] + bwdRoot[i]) * 0.5f;
            result.Add(outFrame);
        }

        return result;
    }

    private static float Median3(float a, float b, float c)
    {
        if (a > b) (a, b) = (b, a);
        if (b > c) (b, c) = (c, b);
        if (a > b) (a, b) = (b, a);
        return b;
    }

    public static BonePoseTimeline RetargetToBonePoseTimeline(
        IReadOnlyList<PoseFrame3D> frames,
        SkeletonData targetSkeleton,
        PoseEstimationOptions options,
        out int writtenKeyframes,
        BonePoseTimeline? existingTimeline = null)
    {
        writtenKeyframes = 0;
        var timeline = existingTimeline ?? new BonePoseTimeline();
        if (frames.Count == 0 || targetSkeleton.Bones.Length == 0)
            return timeline;

        bool facesNegZ = targetSkeleton.ModelForward.Z < 0f;
        float fps = Math.Clamp(options.TargetTimelineFps, 1, 240);

        int hipsIdx = targetSkeleton.FindHumanoidBone(HumanoidBoneId.Hips);
        int spineIdx = targetSkeleton.FindHumanoidBone(HumanoidBoneId.Spine);
        int chestIdx = targetSkeleton.FindHumanoidBone(HumanoidBoneId.Chest);
        int upperChestIdx = targetSkeleton.FindHumanoidBone(HumanoidBoneId.UpperChest);
        int neckIdx = targetSkeleton.FindHumanoidBone(HumanoidBoneId.Neck);
        int headIdx = targetSkeleton.FindHumanoidBone(HumanoidBoneId.Head);

        int lUpperArm = targetSkeleton.FindHumanoidBone(HumanoidBoneId.LeftUpperArm);
        int lLowerArm = targetSkeleton.FindHumanoidBone(HumanoidBoneId.LeftLowerArm);
        int lHand = targetSkeleton.FindHumanoidBone(HumanoidBoneId.LeftHand);
        int rUpperArm = targetSkeleton.FindHumanoidBone(HumanoidBoneId.RightUpperArm);
        int rLowerArm = targetSkeleton.FindHumanoidBone(HumanoidBoneId.RightLowerArm);
        int rHand = targetSkeleton.FindHumanoidBone(HumanoidBoneId.RightHand);

        int lUpperLeg = targetSkeleton.FindHumanoidBone(HumanoidBoneId.LeftUpperLeg);
        int lLowerLeg = targetSkeleton.FindHumanoidBone(HumanoidBoneId.LeftLowerLeg);
        int lFoot = targetSkeleton.FindHumanoidBone(HumanoidBoneId.LeftFoot);
        int rUpperLeg = targetSkeleton.FindHumanoidBone(HumanoidBoneId.RightUpperLeg);
        int rLowerLeg = targetSkeleton.FindHumanoidBone(HumanoidBoneId.RightLowerLeg);
        int rFoot = targetSkeleton.FindHumanoidBone(HumanoidBoneId.RightFoot);

        float leftSignX = 1f;
        if (lUpperArm >= 0 && rUpperArm >= 0)
        {
            float dxArm = targetSkeleton.Bones[lUpperArm].RestWorldPosition.X - targetSkeleton.Bones[rUpperArm].RestWorldPosition.X;
            if (MathF.Abs(dxArm) > 1e-4f) leftSignX = dxArm >= 0f ? 1f : -1f;
        }
        else if (lUpperLeg >= 0 && rUpperLeg >= 0)
        {
            float dxLeg = targetSkeleton.Bones[lUpperLeg].RestWorldPosition.X - targetSkeleton.Bones[rUpperLeg].RestWorldPosition.X;
            if (MathF.Abs(dxLeg) > 1e-4f) leftSignX = dxLeg >= 0f ? 1f : -1f;
        }
        float fwdSignZ = facesNegZ ? -1f : 1f;
        float handedSign = leftSignX * fwdSignZ; // +1 for right-handed GLB (+X=L, +Z=Fwd), -1 for left-handed PMX (+X=L, -Z=Fwd)

        float skelScale = ComputeSkeletonHeightScale(targetSkeleton, hipsIdx, lUpperLeg, lLowerLeg, lFoot, neckIdx, headIdx);

        // Right-handed basis derived from actual skeleton Left/Up axes (det = +1 always):
        // GLB (+X left, +Y up, +Z fwd): Cross(+X, +Y) = +Z (modelBasisZ == modelFwd, handedSign == +1).
        // PMX (+X left, +Y up, -Z fwd): Cross(+X, +Y) = +Z (modelBasisZ == -modelFwd, handedSign == -1).
        Vector3 modelFwd = new(0f, 0f, fwdSignZ);
        Vector3 modelUp = Vector3.UnitY;
        Vector3 modelLeft = new(leftSignX, 0f, 0f);
        Vector3 modelBasisZ = Vector3.Cross(modelLeft, modelUp);
        Matrix4x4 restHipBasis = BuildRightHandedBasis(modelLeft, modelUp, modelLeft, modelBasisZ);

        // Compute rest segment directions for limbs so T-pose/A-pose models match faithfully
        Vector3 restLUpperArmDir = GetRestBoneDir(targetSkeleton, lUpperArm, lLowerArm, modelLeft);
        Vector3 restLLowerArmDir = GetRestBoneDir(targetSkeleton, lLowerArm, lHand, modelLeft);
        Vector3 restLHandDir = GetRestBoneDir(targetSkeleton, lHand, -1, modelLeft);
        Vector3 restRUpperArmDir = GetRestBoneDir(targetSkeleton, rUpperArm, rLowerArm, -modelLeft);
        Vector3 restRLowerArmDir = GetRestBoneDir(targetSkeleton, rLowerArm, rHand, -modelLeft);
        Vector3 restRHandDir = GetRestBoneDir(targetSkeleton, rHand, -1, -modelLeft);

        Vector3 restLUpperLegDir = GetRestBoneDir(targetSkeleton, lUpperLeg, lLowerLeg, -Vector3.UnitY);
        Vector3 restLLowerLegDir = GetRestBoneDir(targetSkeleton, lLowerLeg, lFoot, -Vector3.UnitY);
        Vector3 restLFootDir = GetRestBoneDir(targetSkeleton, lFoot, -1, modelFwd);
        Vector3 restRUpperLegDir = GetRestBoneDir(targetSkeleton, rUpperLeg, rLowerLeg, -Vector3.UnitY);
        Vector3 restRLowerLegDir = GetRestBoneDir(targetSkeleton, rLowerLeg, rFoot, -Vector3.UnitY);
        Vector3 restRFootDir = GetRestBoneDir(targetSkeleton, rFoot, -1, modelFwd);

        // Reference pelvis position & scale for root motion & foot grounding
        Vector2? refRootNorm = null;
        float refScaleNorm = 0.25f;
        float restLowestAnkleY = 0f;
        for (int i = 0; i < frames.Count; i++)
        {
            if (!frames[i].HasValidPose) continue;
            var pts0 = PreparePointsForModel(frames[i].Points3D, options.MirrorX, leftSignX, fwdSignZ);
            refRootNorm = frames[i].RootImageNorm;
            refScaleNorm = MathF.Max(0.12f, frames[i].BodyScaleNorm);
            restLowestAnkleY = MathF.Min(pts0[PoseFrame3D.LAnkle].Y, pts0[PoseFrame3D.RAnkle].Y);
            break;
        }

        const float Deg2Rad = MathF.PI / 180f;

        // Collect all per-frame pose dictionaries before temporal continuity & thinning
        var frameNumbers = new List<int>(frames.Count);
        var frameTimestamps = new List<double>(frames.Count);
        var perFramePoses = new List<Dictionary<string, BoneLocalTransform>>(frames.Count);

        for (int fi = 0; fi < frames.Count; fi++)
        {
            var pf = frames[fi];
            if (!pf.HasValidPose) continue;

            var pts = PreparePointsForModel(pf.Points3D, options.MirrorX, leftSignX, fwdSignZ);
            var scores = PrepareScores(pf.Scores, options.MirrorX);
            var pose = new Dictionary<string, BoneLocalTransform>(StringComparer.Ordinal);

            Vector3 hipMid = (pts[PoseFrame3D.LHip] + pts[PoseFrame3D.RHip]) * 0.5f;
            Vector3 shMid = (pts[PoseFrame3D.LShoulder] + pts[PoseFrame3D.RShoulder]) * 0.5f;

            // 1. Hips (Right-handed basis, full yaw freedom + clamped swing tilt to eliminate 180-deg flips)
            Vector3 hipLeft = SafeNorm(pts[PoseFrame3D.LHip] - pts[PoseFrame3D.RHip], modelLeft);
            Vector3 torsoUp = SafeNorm(shMid - hipMid, modelUp);
            if (torsoUp.Y < 0.25f)
                torsoUp = SafeNorm(new Vector3(torsoUp.X, MathF.Max(0.25f, torsoUp.Y), torsoUp.Z), modelUp);

            bool hipsVisible = MathF.Min(scores[PoseFrame3D.LHip], scores[PoseFrame3D.RHip]) >= 0.35f;
            Matrix4x4 targetHipBasis = BuildRightHandedBasis(hipLeft, torsoUp, modelLeft, modelBasisZ);
            Quaternion qHipDelta = BasisDelta(in restHipBasis, in targetHipBasis);
            DecomposeSwingTwist(qHipDelta, modelUp, out var qHipSwing, out var qHipTwist);
            qHipSwing = ClampSwingAngle(qHipSwing, 40f);
            qHipDelta = Quaternion.Normalize(qHipSwing * qHipTwist);
            if (!hipsVisible)
                qHipDelta = BonePoseTimeline.SafeSlerp(Quaternion.Identity, qHipDelta, 0.35f);

            Vector3 rootPosDelta = Vector3.Zero;
            if (options.EnableRootMotion && refRootNorm.HasValue && hipsVisible)
            {
                float curScaleNorm = MathF.Max(0.12f, pf.BodyScaleNorm);
                float effScale = MathF.Max(refScaleNorm, curScaleNorm);
                float scaleRatio = curScaleNorm / MathF.Max(0.12f, refScaleNorm);
                float rootGain = scaleRatio > 1.35f
                    ? Math.Clamp(1f - (scaleRatio - 1.35f) * 0.85f, 0.15f, 1f)
                    : 1f;

                float xyMul = skelScale * (0.48f / effScale) * rootGain;
                float dx = (pf.RootImageNorm.X - refRootNorm.Value.X) * xyMul * leftSignX;
                if (options.MirrorX) dx = -dx;
                float dy = (pf.RootImageNorm.Y - refRootNorm.Value.Y) * xyMul;
                Vector3 d = new(dx, dy, 0f);
                bool anklesVisible = MathF.Min(scores[PoseFrame3D.LAnkle], scores[PoseFrame3D.RAnkle]) >= 0.40f;
                if (options.EnableFootGrounding)
                {
                    if (anklesVisible)
                    {
                        float curLowestAnkleY = MathF.Min(pts[PoseFrame3D.LAnkle].Y, pts[PoseFrame3D.RAnkle].Y);
                        float groundShift = (restLowestAnkleY - curLowestAnkleY) * skelScale;
                        d.Y = MathF.Max(d.Y, groundShift);
                        d.Y = MathF.Max(d.Y, -skelScale * 0.45f);
                    }
                    else
                    {
                        // Medium close-up / waist-up: ankles are off-screen, never drop body below floor
                        d.Y = Math.Clamp(d.Y, 0f, skelScale * 0.15f);
                    }
                }
                rootPosDelta = ClampVecLen(d, skelScale * 1.5f);
            }

            if (hipsIdx >= 0)
            {
                var bHip = targetSkeleton.Bones[hipsIdx];
                EvaluateAncestorChainWorld(targetSkeleton, pose, hipsIdx, out _, out var qCurW);
                Quaternion dLocal = Quaternion.Normalize(Quaternion.Conjugate(qCurW) * qHipDelta * qCurW);
                pose[bHip.Name] = BoneLocalTransform.FromPose(rootPosDelta, dLocal);
            }

            // 2. Spine / Chest / UpperChest
            Vector3 shLeft = SafeNorm(pts[PoseFrame3D.LShoulder] - pts[PoseFrame3D.RShoulder], hipLeft);
            Vector3 hipFwdAxis = new(targetHipBasis.M31, targetHipBasis.M32, targetHipBasis.M33);
            Matrix4x4 targetChestBasis = BuildRightHandedBasis(shLeft, torsoUp, hipLeft, hipFwdAxis);
            Quaternion qTorsoDelta = ClampSwingAngle(BasisDelta(in targetHipBasis, in targetChestBasis), 35f);

            var spineChain = new List<int>(3);
            if (spineIdx >= 0) spineChain.Add(spineIdx);
            if (chestIdx >= 0 && chestIdx != spineIdx) spineChain.Add(chestIdx);
            if (upperChestIdx >= 0 && upperChestIdx != chestIdx) spineChain.Add(upperChestIdx);
            if (spineChain.Count > 0)
            {
                float frac = 1f / spineChain.Count;
                Quaternion qStep = BonePoseTimeline.SafeSlerp(Quaternion.Identity, qTorsoDelta, frac);
                for (int si = 0; si < spineChain.Count; si++)
                    ApplyWorldDeltaRotation(targetSkeleton, pose, spineChain[si], qStep);
            }

            // 3. Neck & Head (Explicit right-handed Yaw/Pitch/Roll in chest frame — zero inverted Cross bugs)
            if (neckIdx >= 0 || headIdx >= 0)
            {
                Vector3 chestLeft = new(targetChestBasis.M11, targetChestBasis.M12, targetChestBasis.M13);
                Vector3 chestUp = new(targetChestBasis.M21, targetChestBasis.M22, targetChestBasis.M23);
                Vector3 chestBasisZ = new(targetChestBasis.M31, targetChestBasis.M32, targetChestBasis.M33);
                Vector3 chestFwd = chestBasisZ * handedSign;

                bool hasEyes = scores[PoseFrame3D.LEye] > 0.25f && scores[PoseFrame3D.REye] > 0.25f;
                bool hasEars = scores[PoseFrame3D.LEar] > 0.25f && scores[PoseFrame3D.REar] > 0.25f;
                bool hasNose = scores[PoseFrame3D.Nose] > 0.25f;

                float rollRad = 0f;
                if (hasEyes)
                {
                    Vector3 eyeLeft = pts[PoseFrame3D.LEye] - pts[PoseFrame3D.REye];
                    rollRad = Math.Clamp(
                        MathF.Atan2(Vector3.Dot(eyeLeft, chestUp), MathF.Max(1e-4f, Vector3.Dot(eyeLeft, chestLeft))),
                        -38f * Deg2Rad, 38f * Deg2Rad);
                }
                else if (hasEars)
                {
                    Vector3 earLeft = pts[PoseFrame3D.LEar] - pts[PoseFrame3D.REar];
                    rollRad = Math.Clamp(
                        MathF.Atan2(Vector3.Dot(earLeft, chestUp), MathF.Max(1e-4f, Vector3.Dot(earLeft, chestLeft))),
                        -38f * Deg2Rad, 38f * Deg2Rad);
                }

                float yawRad = 0f;
                float pitchRad = 0f;
                if (hasEyes && hasNose)
                {
                    Vector3 eyeMid = (pts[PoseFrame3D.LEye] + pts[PoseFrame3D.REye]) * 0.5f;
                    float eyeDist = MathF.Max(0.025f, Vector3.Distance(pts[PoseFrame3D.LEye], pts[PoseFrame3D.REye]));

                    float noseOffX = Vector3.Dot(pts[PoseFrame3D.Nose] - eyeMid, chestLeft) / eyeDist;
                    yawRad = Math.Clamp(noseOffX * 0.80f, -55f * Deg2Rad, 55f * Deg2Rad);

                    float eyeNoseRatio = Vector3.Dot(eyeMid - pts[PoseFrame3D.Nose], chestUp) / eyeDist;
                    float diff = eyeNoseRatio - 0.48f;
                    if (MathF.Abs(diff) < 0.08f) diff = 0f;
                    else diff -= MathF.Sign(diff) * 0.08f;
                    pitchRad = Math.Clamp(diff * 0.85f, -30f * Deg2Rad, 30f * Deg2Rad);
                }

                if (pf.IsTrue3D && hasEars)
                {
                    Vector3 earLeft = pts[PoseFrame3D.LEar] - pts[PoseFrame3D.REar];
                    float yaw3D = Math.Clamp(
                        MathF.Atan2(-Vector3.Dot(earLeft, chestFwd), MathF.Max(1e-4f, Vector3.Dot(earLeft, chestLeft))),
                        -55f * Deg2Rad, 55f * Deg2Rad);
                    yawRad = hasEyes && hasNose ? (yawRad * 0.5f + yaw3D * 0.5f) : yaw3D;

                    if (hasNose && hipsVisible)
                    {
                        Vector3 earMid = (pts[PoseFrame3D.LEar] + pts[PoseFrame3D.REar]) * 0.5f;
                        Vector3 noseDir = SafeNorm(pts[PoseFrame3D.Nose] - earMid, chestFwd);
                        float pitch3D = Math.Clamp(-MathF.Asin(Math.Clamp(Vector3.Dot(noseDir, chestUp), -0.65f, 0.65f)), -28f * Deg2Rad, 28f * Deg2Rad);
                        pitchRad = hasEyes ? (pitchRad * 0.5f + pitch3D * 0.5f) : pitch3D;
                    }
                }

                Quaternion qRoll = Quaternion.CreateFromAxisAngle(chestBasisZ, rollRad);
                Quaternion qPitch = Quaternion.CreateFromAxisAngle(chestLeft, pitchRad * handedSign);
                Quaternion qYaw = Quaternion.CreateFromAxisAngle(chestUp, yawRad * handedSign);
                // Row-vector Hamilton product: applies Roll -> Pitch -> Yaw
                Quaternion qHeadRel = ClampSwingAngle(Quaternion.Normalize(qYaw * qPitch * qRoll), 55f);

                if (neckIdx >= 0 && headIdx >= 0)
                {
                    ApplyWorldDeltaRotation(targetSkeleton, pose, neckIdx, BonePoseTimeline.SafeSlerp(Quaternion.Identity, qHeadRel, 0.35f));
                    ApplyWorldDeltaRotation(targetSkeleton, pose, headIdx, BonePoseTimeline.SafeSlerp(Quaternion.Identity, qHeadRel, 0.65f));
                }
                else if (headIdx >= 0)
                {
                    ApplyWorldDeltaRotation(targetSkeleton, pose, headIdx, qHeadRel);
                }
                else if (neckIdx >= 0)
                {
                    ApplyWorldDeltaRotation(targetSkeleton, pose, neckIdx, qHeadRel);
                }
            }

            // 4. Arms
            SolveLimbChain(
                targetSkeleton, pose,
                lUpperArm, lLowerArm, lHand,
                restLUpperArmDir, restLLowerArmDir,
                pts[PoseFrame3D.LShoulder], pts[PoseFrame3D.LElbow], pts[PoseFrame3D.LWrist],
                scores[PoseFrame3D.LShoulder], scores[PoseFrame3D.LElbow], scores[PoseFrame3D.LWrist],
                options.MinConfidence);
            SolveLimbChain(
                targetSkeleton, pose,
                rUpperArm, rLowerArm, rHand,
                restRUpperArmDir, restRLowerArmDir,
                pts[PoseFrame3D.RShoulder], pts[PoseFrame3D.RElbow], pts[PoseFrame3D.RWrist],
                scores[PoseFrame3D.RShoulder], scores[PoseFrame3D.RElbow], scores[PoseFrame3D.RWrist],
                options.MinConfidence);

            // Hands
            if (lHand >= 0 && scores[PoseFrame3D.LHandStart + 9] > 0.35f && scores[PoseFrame3D.LWrist] > 0.25f)
            {
                Vector3 tgtDir = SafeNorm(pts[PoseFrame3D.LHandStart + 9] - pts[PoseFrame3D.LWrist], restLHandDir);
                AimBoneWorldDir(targetSkeleton, pose, lHand, restLHandDir, tgtDir);
            }
            if (rHand >= 0 && scores[PoseFrame3D.RHandStart + 9] > 0.35f && scores[PoseFrame3D.RWrist] > 0.25f)
            {
                Vector3 tgtDir = SafeNorm(pts[PoseFrame3D.RHandStart + 9] - pts[PoseFrame3D.RWrist], restRHandDir);
                AimBoneWorldDir(targetSkeleton, pose, rHand, restRHandDir, tgtDir);
            }

            // 5. Legs (optional, with close-up off-screen & hallucination suppression)
            if (!options.UpperBodyOnly)
            {
                SolveLegChain(
                    targetSkeleton, pose,
                    lUpperLeg, lLowerLeg, lFoot,
                    restLUpperLegDir, restLLowerLegDir, restLFootDir,
                    pts[PoseFrame3D.LHip], pts[PoseFrame3D.LKnee], pts[PoseFrame3D.LAnkle], pts[PoseFrame3D.LBigToe],
                    scores[PoseFrame3D.LHip], scores[PoseFrame3D.LKnee], scores[PoseFrame3D.LAnkle], scores[PoseFrame3D.LBigToe]);
                SolveLegChain(
                    targetSkeleton, pose,
                    rUpperLeg, rLowerLeg, rFoot,
                    restRUpperLegDir, restRLowerLegDir, restRFootDir,
                    pts[PoseFrame3D.RHip], pts[PoseFrame3D.RKnee], pts[PoseFrame3D.RAnkle], pts[PoseFrame3D.RBigToe],
                    scores[PoseFrame3D.RHip], scores[PoseFrame3D.RKnee], scores[PoseFrame3D.RAnkle], scores[PoseFrame3D.RBigToe]);
            }

            // 6. Optional fingers
            if (options.EnableFingers)
            {
                SolveHandFingers(targetSkeleton, pose, pts, scores, PoseFrame3D.LHandStart, isLeft: true);
                SolveHandFingers(targetSkeleton, pose, pts, scores, PoseFrame3D.RHandStart, isLeft: false);
            }

            int tlFrame = options.StartFrameOffset + (int)Math.Round(pf.TimestampSec * fps);
            if (frameNumbers.Count > 0 && tlFrame <= frameNumbers[^1])
                tlFrame = frameNumbers[^1] + 1;

            frameNumbers.Add(tlFrame);
            frameTimestamps.Add(pf.TimestampSec);
            perFramePoses.Add(pose);
        }

        // Enforce temporal quaternion hemisphere continuity & limit single-frame glitch spikes
        var allBoneNames = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < perFramePoses.Count; i++)
            foreach (var bn in perFramePoses[i].Keys)
                allBoneNames.Add(bn);

        foreach (string bn in allBoneNames)
        {
            int prevIdx = -1;
            for (int i = 0; i < perFramePoses.Count; i++)
            {
                if (!perFramePoses[i].TryGetValue(bn, out var curTr))
                    continue;
                if (prevIdx >= 0)
                {
                    var prevTr = perFramePoses[prevIdx][bn];
                    Quaternion prevQ = prevTr.RotationDelta;
                    Quaternion curQ = curTr.RotationDelta;
                    if (Quaternion.Dot(prevQ, curQ) < 0f)
                        curQ = new Quaternion(-curQ.X, -curQ.Y, -curQ.Z, -curQ.W);

                    double dt = Math.Max(1.0 / 240.0, frameTimestamps[i] - frameTimestamps[prevIdx]);
                    float maxStepRad = Math.Clamp((float)dt * 600f * Deg2Rad, 15f * Deg2Rad, 75f * Deg2Rad);
                    float ang = QuaternionAngleRad(prevQ, curQ);
                    if (ang > maxStepRad && ang > 1e-5f)
                        curQ = BonePoseTimeline.SafeSlerp(prevQ, curQ, maxStepRad / ang);

                    perFramePoses[i][bn] = BoneLocalTransform.FromPose(curTr.PositionDelta, curQ);
                }
                prevIdx = i;
            }
        }

        // Post-retarget zero-phase bilateral quaternion smoothing (kills micro-jitter while preserving sharp dance hits)
        if (options.Smoothing > 0.05f && perFramePoses.Count >= 3)
        {
            SmoothBonePosesZeroPhase(perFramePoses, allBoneNames, options.Smoothing);
        }

        // Write keyframes with optional tolerance thinning
        float tolRad = MathF.Max(0f, options.KeyframeToleranceDeg) * Deg2Rad;

        foreach (string bn in allBoneNames)
        {
            int lastWrittenIdx = -1;
            for (int i = 0; i < perFramePoses.Count; i++)
            {
                if (!perFramePoses[i].TryGetValue(bn, out var tr))
                    continue;

                bool keep = (i == 0 || i == perFramePoses.Count - 1 || lastWrittenIdx < 0 || tolRad <= 1e-5f);
                if (!keep && i + 1 < perFramePoses.Count && perFramePoses[i + 1].TryGetValue(bn, out var nextTr))
                {
                    var prevTr = perFramePoses[lastWrittenIdx][bn];
                    float t = (float)(frameNumbers[i] - frameNumbers[lastWrittenIdx]) /
                              MathF.Max(1f, frameNumbers[i + 1] - frameNumbers[lastWrittenIdx]);
                    Quaternion interp = BonePoseTimeline.SafeSlerp(prevTr.RotationDelta, nextTr.RotationDelta, t);
                    float ang = QuaternionAngleRad(interp, tr.RotationDelta);
                    float posDiff = Vector3.Distance(Vector3.Lerp(prevTr.PositionDelta, nextTr.PositionDelta, t), tr.PositionDelta);
                    if (ang >= tolRad || posDiff >= 0.005f)
                        keep = true;
                }
                else
                {
                    keep = true;
                }

                if (keep)
                {
                    timeline.SetKeyframe(frameNumbers[i], bn, tr.PositionDelta, tr.RotationDelta);
                    lastWrittenIdx = i;
                    writtenKeyframes++;
                }
            }
        }

        return timeline;
    }

    public static bool ExportTimelineToVmd(
        BonePoseTimeline timeline,
        SkeletonData skeleton,
        string outputVmdPath,
        float timelineFps = 60f)
    {
        if (timeline == null || skeleton == null || string.IsNullOrWhiteSpace(outputVmdPath))
            return false;

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var sjis = Encoding.GetEncoding(932);
        bool facesNegZ = skeleton.ModelForward.Z < 0f;
        float fpsRatio = 30f / MathF.Max(1f, timelineFps);

        var records = new List<(string MmdName, uint VmdFrame, Vector3 Pos, Quaternion Rot)>();
        for (int ki = 0; ki < timeline.Keyframes.Count; ki++)
        {
            var kf = timeline.Keyframes[ki];
            uint vmdFrame = (uint)Math.Max(0, Math.Round(kf.Frame * fpsRatio));
            foreach (var kv in kf.Bones)
            {
                string? mmdName = MapToMmdBoneName(skeleton, kv.Key);
                if (string.IsNullOrEmpty(mmdName)) continue;

                // Exact inverse of VmdParser.ConvertVmdRot / ConvertVmdPos
                Quaternion rawRot = facesNegZ
                    ? new Quaternion(kv.Value.Rot.X, -kv.Value.Rot.Y, -kv.Value.Rot.Z, kv.Value.Rot.W)
                    : new Quaternion(-kv.Value.Rot.X, -kv.Value.Rot.Y, kv.Value.Rot.Z, kv.Value.Rot.W);
                rawRot = rawRot.LengthSquared() > 1e-8f ? Quaternion.Normalize(rawRot) : Quaternion.Identity;

                float invPosScale = skeleton.IsRightHandedSource ? 12.5f : 1.0f;
                Vector3 rawPos = facesNegZ
                    ? new Vector3(-kv.Value.Pos.X * invPosScale, kv.Value.Pos.Y * invPosScale, kv.Value.Pos.Z * invPosScale)
                    : new Vector3(kv.Value.Pos.X * invPosScale, kv.Value.Pos.Y * invPosScale, -kv.Value.Pos.Z * invPosScale);

                records.Add((mmdName, vmdFrame, rawPos, rawRot));
            }
        }

        string? dir = Path.GetDirectoryName(outputVmdPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var fs = new FileStream(outputVmdPath, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs, sjis, leaveOpen: false);

        // Header: 30 bytes magic + 20 bytes model name
        WriteFixedBytes(bw, Encoding.ASCII.GetBytes("Vocaloid Motion Data 0002"), 30);
        WriteFixedBytes(bw, sjis.GetBytes("IyahonPoseAI"), 20);

        // Bone keyframe count
        bw.Write((uint)records.Count);

        byte[] linearInterp = new byte[64];
        for (int c = 0; c < 4; c++)
        {
            linearInterp[c * 16 + 0] = 20;
            linearInterp[c * 16 + 4] = 20;
            linearInterp[c * 16 + 8] = 107;
            linearInterp[c * 16 + 12] = 107;
        }

        for (int i = 0; i < records.Count; i++)
        {
            var r = records[i];
            WriteFixedBytes(bw, sjis.GetBytes(r.MmdName), 15);
            bw.Write(r.VmdFrame);
            bw.Write(r.Pos.X); bw.Write(r.Pos.Y); bw.Write(r.Pos.Z);
            bw.Write(r.Rot.X); bw.Write(r.Rot.Y); bw.Write(r.Rot.Z); bw.Write(r.Rot.W);
            bw.Write(linearInterp);
        }

        // Morph / Camera / Light / Shadow / IK counts (0)
        bw.Write((uint)0);
        bw.Write((uint)0);
        bw.Write((uint)0);
        bw.Write((uint)0);
        bw.Write((uint)0);
        return true;
    }

    private static void WriteFixedBytes(BinaryWriter bw, byte[] src, int len)
    {
        var buf = new byte[len];
        Array.Copy(src, 0, buf, 0, Math.Min(src.Length, len));
        bw.Write(buf);
    }

    private static string? MapToMmdBoneName(SkeletonData skel, string boneName)
    {
        int idx = skel.FindBoneIndex(boneName);
        if (idx < 0) return boneName;
        return skel.Bones[idx].HumanoidId switch
        {
            HumanoidBoneId.Hips => "センター",
            HumanoidBoneId.Spine => "上半身",
            HumanoidBoneId.Chest => "上半身2",
            HumanoidBoneId.UpperChest => "上半身3",
            HumanoidBoneId.Neck => "首",
            HumanoidBoneId.Head => "頭",
            HumanoidBoneId.LeftShoulder => "左肩",
            HumanoidBoneId.LeftUpperArm => "左腕",
            HumanoidBoneId.LeftLowerArm => "左ひじ",
            HumanoidBoneId.LeftHand => "左手首",
            HumanoidBoneId.RightShoulder => "右肩",
            HumanoidBoneId.RightUpperArm => "右腕",
            HumanoidBoneId.RightLowerArm => "右ひじ",
            HumanoidBoneId.RightHand => "右手首",
            HumanoidBoneId.LeftUpperLeg => "左足",
            HumanoidBoneId.LeftLowerLeg => "左ひざ",
            HumanoidBoneId.LeftFoot => "左足首",
            HumanoidBoneId.RightUpperLeg => "右足",
            HumanoidBoneId.RightLowerLeg => "右ひざ",
            HumanoidBoneId.RightFoot => "右足首",
            _ => boneName,
        };
    }

    private static Vector3[] PreparePointsForModel(Vector3[] src, bool mirrorX, float leftSignX, float fwdSignZ)
    {
        var pts = new Vector3[src.Length];
        Array.Copy(src, pts, src.Length);

        if (mirrorX)
        {
            for (int i = 0; i < MirrorSwapPairs.Length; i++)
            {
                var (a, b) = MirrorSwapPairs[i];
                if (a < pts.Length && b < pts.Length)
                    (pts[a], pts[b]) = (pts[b], pts[a]);
            }
            for (int i = 0; i < pts.Length; i++)
                pts[i].X = -pts[i].X;
        }

        if (leftSignX < 0f || fwdSignZ < 0f)
        {
            for (int i = 0; i < pts.Length; i++)
                pts[i] = new Vector3(pts[i].X * leftSignX, pts[i].Y, pts[i].Z * fwdSignZ);
        }

        return pts;
    }

    private static float[] PrepareScores(float[] src, bool mirrorX)
    {
        var sc = new float[src.Length];
        Array.Copy(src, sc, src.Length);
        if (mirrorX)
        {
            for (int i = 0; i < MirrorSwapPairs.Length; i++)
            {
                var (a, b) = MirrorSwapPairs[i];
                if (a < sc.Length && b < sc.Length)
                    (sc[a], sc[b]) = (sc[b], sc[a]);
            }
        }
        return sc;
    }

    private static void SmoothBonePosesZeroPhase(
        List<Dictionary<string, BoneLocalTransform>> perFramePoses,
        HashSet<string> allBoneNames,
        float smoothing)
    {
        int n = perFramePoses.Count;
        int passes = smoothing >= 0.65f ? 3 : (smoothing >= 0.30f ? 2 : 1);
        float blend = Math.Clamp(smoothing * 1.15f, 0f, 1f);
        ReadOnlySpan<float> kernel = stackalloc float[] { 0.10f, 0.22f, 0.36f, 0.22f, 0.10f };
        const float sigmaRad = 0.45f;
        const float invTwoSigmaSq = 1f / (2f * sigmaRad * sigmaRad);

        var tempQ = new Quaternion[n];
        var tempP = new Vector3[n];
        var hasB = new bool[n];

        foreach (string bn in allBoneNames)
        {
            for (int i = 0; i < n; i++)
            {
                if (perFramePoses[i].TryGetValue(bn, out var tr))
                {
                    hasB[i] = true;
                    tempQ[i] = tr.RotationDelta;
                    tempP[i] = tr.PositionDelta;
                }
                else
                {
                    hasB[i] = false;
                    tempQ[i] = Quaternion.Identity;
                    tempP[i] = Vector3.Zero;
                }
            }

            for (int pass = 0; pass < passes; pass++)
            {
                var nextQ = new Quaternion[n];
                var nextP = new Vector3[n];
                for (int i = 0; i < n; i++)
                {
                    if (!hasB[i]) { nextQ[i] = Quaternion.Identity; continue; }
                    Quaternion qCenter = tempQ[i];
                    float sumQx = 0f, sumQy = 0f, sumQz = 0f, sumQw = 0f, wSumQ = 0f;
                    Vector3 sumPos = Vector3.Zero;
                    float wSumP = 0f;

                    for (int off = -2; off <= 2; off++)
                    {
                        int idx = Math.Clamp(i + off, 0, n - 1);
                        if (!hasB[idx]) continue;
                        float kw = kernel[off + 2];

                        Quaternion qN = tempQ[idx];
                        if (Quaternion.Dot(qCenter, qN) < 0f)
                            qN = new Quaternion(-qN.X, -qN.Y, -qN.Z, -qN.W);

                        float ang = QuaternionAngleRad(qCenter, qN);
                        float edgeW = MathF.Exp(-ang * ang * invTwoSigmaSq);
                        float wq = kw * edgeW;
                        sumQx += qN.X * wq;
                        sumQy += qN.Y * wq;
                        sumQz += qN.Z * wq;
                        sumQw += qN.W * wq;
                        wSumQ += wq;

                        sumPos += tempP[idx] * kw;
                        wSumP += kw;
                    }

                    if (wSumQ > 1e-6f)
                    {
                        var avgQ = new Quaternion(sumQx / wSumQ, sumQy / wSumQ, sumQz / wSumQ, sumQw / wSumQ);
                        avgQ = avgQ.LengthSquared() > 1e-8f ? Quaternion.Normalize(avgQ) : qCenter;
                        nextQ[i] = BonePoseTimeline.SafeSlerp(qCenter, avgQ, blend);
                    }
                    else
                    {
                        nextQ[i] = qCenter;
                    }

                    nextP[i] = wSumP > 1e-6f ? Vector3.Lerp(tempP[i], sumPos / wSumP, blend) : tempP[i];
                }
                tempQ = nextQ;
                tempP = nextP;
            }

            for (int i = 0; i < n; i++)
            {
                if (hasB[i])
                    perFramePoses[i][bn] = BoneLocalTransform.FromPose(tempP[i], tempQ[i]);
            }
        }
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / MathF.Max(1e-5f, edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static void SolveLegChain(
        SkeletonData skel,
        Dictionary<string, BoneLocalTransform> pose,
        int upperIdx,
        int lowerIdx,
        int footIdx,
        Vector3 restUpperDir,
        Vector3 restLowerDir,
        Vector3 restFootDir,
        Vector3 pHip,
        Vector3 pKnee,
        Vector3 pAnkle,
        Vector3 pBigToe,
        float sHip,
        float sKnee,
        float sAnkle,
        float sBigToe)
    {
        float thighVis = SmoothStep(0.32f, 0.60f, MathF.Min(sHip, sKnee));
        if (thighVis <= 0.01f)
            return;

        // Close-up hallucination guard: suppress knees kicking high above hips without very high confidence
        if ((pKnee.Y - pHip.Y) > 0.12f && MathF.Min(sHip, sKnee) < 0.78f)
            thighVis *= 0.15f;

        if (upperIdx >= 0)
        {
            Vector3 tgtUpper = SafeNorm(pKnee - pHip, restUpperDir);
            AimBoneWorldDir(skel, pose, upperIdx, restUpperDir, tgtUpper, maxDeg: 105f, weight: thighVis);
        }

        float shinVis = SmoothStep(0.32f, 0.60f, MathF.Min(sKnee, sAnkle));
        if (lowerIdx >= 0 && shinVis > 0.01f)
        {
            Vector3 tgtLower = SafeNorm(pAnkle - pKnee, restLowerDir);
            AimBoneWorldDir(skel, pose, lowerIdx, restLowerDir, tgtLower, maxDeg: 125f, weight: shinVis);
        }

        if (footIdx >= 0 && MathF.Min(sAnkle, sBigToe) >= 0.40f)
        {
            Vector3 tgtFoot = SafeNorm(pBigToe - pAnkle, restFootDir);
            AimBoneWorldDir(skel, pose, footIdx, restFootDir, tgtFoot, maxDeg: 55f, weight: 0.85f);
        }
    }

    private static void SolveLimbChain(
        SkeletonData skel,
        Dictionary<string, BoneLocalTransform> pose,
        int upperIdx,
        int lowerIdx,
        int tipIdx,
        Vector3 restUpperDir,
        Vector3 restLowerDir,
        Vector3 p0,
        Vector3 p1,
        Vector3 p2,
        float s0,
        float s1,
        float s2,
        float minConf)
    {
        float upperVis = SmoothStep(MathF.Max(0.18f, minConf * 0.6f), MathF.Max(0.42f, minConf + 0.15f), MathF.Min(s0, s1));
        if (upperIdx >= 0 && upperVis > 0.01f)
        {
            Vector3 tgtUpper = SafeNorm(p1 - p0, restUpperDir);
            AimBoneWorldDir(skel, pose, upperIdx, restUpperDir, tgtUpper, maxDeg: 170f, weight: upperVis);
        }

        float lowerVis = SmoothStep(MathF.Max(0.18f, minConf * 0.6f), MathF.Max(0.42f, minConf + 0.15f), MathF.Min(s1, s2));
        if (lowerIdx >= 0 && lowerVis > 0.01f)
        {
            Vector3 tgtLower = SafeNorm(p2 - p1, restLowerDir);
            AimBoneWorldDir(skel, pose, lowerIdx, restLowerDir, tgtLower, maxDeg: 165f, weight: lowerVis);
        }
        _ = tipIdx;
    }

    private static void SolveHandFingers(
        SkeletonData skel,
        Dictionary<string, BoneLocalTransform> pose,
        Vector3[] pts,
        float[] scores,
        int handStart,
        bool isLeft)
    {
        if (handStart + 20 >= pts.Length) return;
        float avgConf = (scores[handStart] + scores[handStart + 5] + scores[handStart + 9] + scores[handStart + 13] + scores[handStart + 17]) * 0.2f;
        if (avgConf < 0.40f) return;

        (HumanoidBoneId[] Ids, int[] Kp)[] chains = isLeft
            ? new[]
            {
                (new[] { HumanoidBoneId.LeftThumb1, HumanoidBoneId.LeftThumb2, HumanoidBoneId.LeftThumb3 }, new[] { 1, 2, 3, 4 }),
                (new[] { HumanoidBoneId.LeftIndex1, HumanoidBoneId.LeftIndex2, HumanoidBoneId.LeftIndex3 }, new[] { 5, 6, 7, 8 }),
                (new[] { HumanoidBoneId.LeftMiddle1, HumanoidBoneId.LeftMiddle2, HumanoidBoneId.LeftMiddle3 }, new[] { 9, 10, 11, 12 }),
                (new[] { HumanoidBoneId.LeftRing1, HumanoidBoneId.LeftRing2, HumanoidBoneId.LeftRing3 }, new[] { 13, 14, 15, 16 }),
                (new[] { HumanoidBoneId.LeftLittle1, HumanoidBoneId.LeftLittle2, HumanoidBoneId.LeftLittle3 }, new[] { 17, 18, 19, 20 }),
            }
            : new[]
            {
                (new[] { HumanoidBoneId.RightThumb1, HumanoidBoneId.RightThumb2, HumanoidBoneId.RightThumb3 }, new[] { 1, 2, 3, 4 }),
                (new[] { HumanoidBoneId.RightIndex1, HumanoidBoneId.RightIndex2, HumanoidBoneId.RightIndex3 }, new[] { 5, 6, 7, 8 }),
                (new[] { HumanoidBoneId.RightMiddle1, HumanoidBoneId.RightMiddle2, HumanoidBoneId.RightMiddle3 }, new[] { 9, 10, 11, 12 }),
                (new[] { HumanoidBoneId.RightRing1, HumanoidBoneId.RightRing2, HumanoidBoneId.RightRing3 }, new[] { 13, 14, 15, 16 }),
                (new[] { HumanoidBoneId.RightLittle1, HumanoidBoneId.RightLittle2, HumanoidBoneId.RightLittle3 }, new[] { 17, 18, 19, 20 }),
            };

        for (int c = 0; c < chains.Length; c++)
        {
            var (ids, kp) = chains[c];
            for (int seg = 0; seg < 3; seg++)
            {
                int bIdx = skel.FindHumanoidBone(ids[seg]);
                int nextIdx = seg < 2 ? skel.FindHumanoidBone(ids[seg + 1]) : -1;
                if (bIdx < 0) continue;
                Vector3 a = pts[handStart + kp[seg]];
                Vector3 b = pts[handStart + kp[seg + 1]];
                if (Vector3.DistanceSquared(a, b) < 1e-6f) continue;
                Vector3 restDir = GetRestBoneDir(skel, bIdx, nextIdx, Vector3.UnitX);
                AimBoneWorldDir(skel, pose, bIdx, restDir, SafeNorm(b - a, restDir));
            }
        }
    }

    private static void AimBoneWorldDir(
        SkeletonData skel,
        Dictionary<string, BoneLocalTransform> pose,
        int boneIdx,
        Vector3 restDir,
        Vector3 targetDir,
        float maxDeg = 180f,
        float weight = 1f)
    {
        if (boneIdx < 0 || weight <= 1e-4f) return;
        var b = skel.Bones[boneIdx];
        EvaluateAncestorChainWorld(skel, pose, boneIdx, out _, out var qCurW);
        Quaternion qRestToCur = Quaternion.Normalize(qCurW * Quaternion.Conjugate(b.RestWorldRotation));
        Vector3 curDir = SafeNorm(Vector3.Transform(restDir, qRestToCur), restDir);
        Quaternion qDeltaW = FromToRotation(curDir, targetDir);
        if (maxDeg < 179.9f)
            qDeltaW = ClampSwingAngle(qDeltaW, maxDeg);
        if (weight < 0.999f)
            qDeltaW = BonePoseTimeline.SafeSlerp(Quaternion.Identity, qDeltaW, Math.Clamp(weight, 0f, 1f));
        Quaternion dLocal = Quaternion.Normalize(Quaternion.Conjugate(qCurW) * qDeltaW * qCurW);
        if (pose.TryGetValue(b.Name, out var existing))
            pose[b.Name] = BoneLocalTransform.FromPose(existing.PositionDelta, Quaternion.Normalize(existing.RotationDelta * dLocal));
        else
            pose[b.Name] = BoneLocalTransform.FromPose(Vector3.Zero, dLocal);
    }

    private static void ApplyWorldDeltaRotation(
        SkeletonData skel,
        Dictionary<string, BoneLocalTransform> pose,
        int boneIdx,
        Quaternion qWorldDelta)
    {
        if (boneIdx < 0) return;
        var b = skel.Bones[boneIdx];
        EvaluateAncestorChainWorld(skel, pose, boneIdx, out _, out var qCurW);
        Quaternion dLocal = Quaternion.Normalize(Quaternion.Conjugate(qCurW) * qWorldDelta * qCurW);
        if (pose.TryGetValue(b.Name, out var existing))
            pose[b.Name] = BoneLocalTransform.FromPose(existing.PositionDelta, Quaternion.Normalize(existing.RotationDelta * dLocal));
        else
            pose[b.Name] = BoneLocalTransform.FromPose(Vector3.Zero, dLocal);
    }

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

    private static Vector3 GetRestBoneDir(SkeletonData skel, int boneIdx, int childIdx, Vector3 fallback)
    {
        if (boneIdx < 0) return fallback;
        var b = skel.Bones[boneIdx];
        Vector3 toPos = (childIdx >= 0 && childIdx < skel.Bones.Length)
            ? skel.Bones[childIdx].RestWorldPosition
            : b.RestTailPosition;
        return SafeNorm(toPos - b.RestWorldPosition, fallback);
    }

    private static float ComputeSkeletonHeightScale(
        SkeletonData skel, int hips, int lULeg, int lLLeg, int lFoot, int neck, int head)
    {
        if (hips < 0) return 1f;
        float hipY = skel.Bones[hips].RestWorldPosition.Y;
        float lowY = lFoot >= 0 ? skel.Bones[lFoot].RestWorldPosition.Y
            : (lLLeg >= 0 ? skel.Bones[lLLeg].RestWorldPosition.Y : hipY - 0.85f);
        float highY = head >= 0 ? skel.Bones[head].RestWorldPosition.Y
            : (neck >= 0 ? skel.Bones[neck].RestWorldPosition.Y : hipY + 0.55f);
        _ = lULeg;
        float skelSpan = MathF.Abs(highY - lowY);
        return skelSpan > 0.05f ? (skelSpan / 1.45f) : 1f;
    }

    private static Matrix4x4 BuildRightHandedBasis(Vector3 leftHint, Vector3 upAxis, Vector3 fallbackLeft, Vector3 fallbackFwd)
    {
        Vector3 y = SafeNorm(upAxis, Vector3.UnitY);
        Vector3 projLeft = leftHint - y * Vector3.Dot(leftHint, y);
        Vector3 x = SafeNorm(projLeft, fallbackLeft);
        Vector3 z = SafeNorm(Vector3.Cross(x, y), fallbackFwd);
        x = SafeNorm(Vector3.Cross(y, z), fallbackLeft);
        return new Matrix4x4(
            x.X, x.Y, x.Z, 0f,
            y.X, y.Y, y.Z, 0f,
            z.X, z.Y, z.Z, 0f,
            0f,  0f,  0f,  1f);
    }

    private static Quaternion BasisDelta(in Matrix4x4 restBasis, in Matrix4x4 targetBasis)
    {
        Matrix4x4 mDelta = Matrix4x4.Transpose(restBasis) * targetBasis;
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(mDelta));
    }

    private static void DecomposeSwingTwist(Quaternion q, Vector3 axis, out Quaternion swing, out Quaternion twist)
    {
        q = q.LengthSquared() > 1e-8f ? Quaternion.Normalize(q) : Quaternion.Identity;
        Vector3 u = SafeNorm(axis, Vector3.UnitY);
        Vector3 p = u * (q.X * u.X + q.Y * u.Y + q.Z * u.Z);
        float tLenSq = p.X * p.X + p.Y * p.Y + p.Z * p.Z + q.W * q.W;
        if (tLenSq > 1e-10f)
        {
            twist = Quaternion.Normalize(new Quaternion(p.X, p.Y, p.Z, q.W));
        }
        else
        {
            twist = Quaternion.Identity;
        }
        swing = Quaternion.Normalize(q * Quaternion.Conjugate(twist));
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
        {
            Vector3 ortho = MathF.Abs(from.Y) < 0.9f ? Vector3.Cross(from, Vector3.UnitY) : Vector3.Cross(from, Vector3.UnitX);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(ortho), MathF.PI);
        }
        Vector3 axis = Vector3.Cross(from, to);
        float aLen = axis.Length();
        return aLen > 1e-6f
            ? Quaternion.Normalize(Quaternion.CreateFromAxisAngle(axis / aLen, MathF.Acos(dot)))
            : Quaternion.Identity;
    }

    private static Quaternion ClampSwingAngle(Quaternion q, float maxDeg)
    {
        q = q.LengthSquared() > 1e-8f ? Quaternion.Normalize(q) : Quaternion.Identity;
        float maxRad = maxDeg * (MathF.PI / 180f);
        float angle = 2f * MathF.Acos(Math.Clamp(MathF.Abs(q.W), 0f, 1f));
        if (angle <= maxRad || angle < 1e-5f) return q;
        return BonePoseTimeline.SafeSlerp(Quaternion.Identity, q, maxRad / angle);
    }

    private static float QuaternionAngleRad(Quaternion a, Quaternion b)
    {
        float dot = Math.Clamp(MathF.Abs(Quaternion.Dot(a, b)), 0f, 1f);
        return 2f * MathF.Acos(dot);
    }

    private static Vector3 SafeNorm(Vector3 v, Vector3 fallback)
    {
        float lSq = v.LengthSquared();
        return lSq > 1e-8f && IsFinite(v) ? v / MathF.Sqrt(lSq) : fallback;
    }

    private static Vector3 ClampVecLen(Vector3 v, float maxLen)
    {
        float lSq = v.LengthSquared();
        if (lSq <= maxLen * maxLen) return v;
        return v * (maxLen / MathF.Sqrt(lSq));
    }

    private static bool IsFinite(Vector3 v)
        => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}

internal static class VideoPosePipeline
{
    public static Task<VideoPoseRunResult> RunAsync(
        string mediaPath,
        SkeletonData targetSkeleton,
        PoseEstimationOptions options,
        IProgress<(double Percent, string Message)>? progress = null,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            if (!PoseModelManager.AreRequiredModelsReady(options, out string missing))
                return new VideoPoseRunResult(false, missing, null, null, 0, 0, 0, 0.0);

            if (!VideoFrameReader.TryProbeMedia(mediaPath, out var info, out string probeErr))
                return new VideoPoseRunResult(false, probeErr, null, null, 0, 0, 0, 0.0);

            var rawFrames = new List<PoseFrame3D>(Math.Max(16, info.TotalFrames));
            int processed = 0;
            int detected = 0;
            DetBox? trackedBox = null;

            int mediaW = info.Width;
            int mediaH = info.Height;
            using (var estimator = new OnnxPoseEstimator(options.UseGpuDirectMl))
            {
                VideoFrameReader.ReadSampledFrames(
                    mediaPath,
                    options.StartSeconds,
                    options.EndSeconds,
                    options.SampleFps,
                    (mat, relTime, sampleIdx, estTotal) =>
                    {
                        var frame = estimator.EstimateFrame(mat, relTime, options, ref trackedBox);
                        rawFrames.Add(frame);
                        processed++;
                        if (frame.HasValidPose) detected++;

                        double pct = estTotal > 0
                            ? Math.Clamp(((sampleIdx + 1) / (double)estTotal) * 90.0, 0.0, 90.0)
                            : 50.0;
                        string lbl = estTotal > 0 ? $"{sampleIdx + 1}/{estTotal}" : $"{sampleIdx + 1}";
                        string ep = estimator.IsUsingDirectMl ? "GPU" : "CPU";
                        progress?.Report((pct, $"[{ep}] フレーム {lbl} 推定中... (検出: {detected})"));
                    },
                    ct);
            }

            ct.ThrowIfCancellationRequested();
            if (processed == 0)
                return new VideoPoseRunResult(false, "指定範囲からフレームを読み込めませんでした。", null, null, 0, 0, 0, sw.Elapsed.TotalSeconds);

            if (detected == 0)
                return new VideoPoseRunResult(false, "人物の姿勢を検出できませんでした。検出方式を「アニメ」「実写」「画面全体」に切り替えてお試しください。", null, rawFrames, processed, 0, 0, sw.Elapsed.TotalSeconds);

            // Auto-calibrate DWPose 2D->3D proportions across multi-frame videos
            bool isDwpose = options.EstimatorModel != PoseEstimatorModelKind.Rtmw3dX || !PoseModelManager.IsModelInstalled(PoseModelId.Rtmw3dX);
            if (isDwpose && rawFrames.Count >= 5)
            {
                progress?.Report((91, "体格比を自動キャリブレーション中..."));
                var cal = OnnxPoseEstimator.CalibrateFrom2DFrames(rawFrames);
                for (int i = 0; i < rawFrames.Count; i++)
                {
                    var rf = rawFrames[i];
                    if (rf.HasValidPose && rf.RawPoints2D != null)
                    {
                        var relifted = OnnxPoseEstimator.Lift2DTo3D(rf.RawPoints2D, rf.Scores, rf.TimestampSec, mediaW, mediaH, cal);
                        relifted.HasValidPose = true;
                        relifted.RawPoints2D = rf.RawPoints2D;
                        rawFrames[i] = relifted;
                    }
                }
            }

            progress?.Report((93, "スムージングとリターゲット中..."));
            var smoothed = PoseSmootherAndRetargeter.SmoothPoseSequence(rawFrames, options.Smoothing, options.MinConfidence);
            var timeline = PoseSmootherAndRetargeter.RetargetToBonePoseTimeline(smoothed, targetSkeleton, options, out int writtenKeys);

            sw.Stop();
            string doneMsg = $"完了: {processed}フレーム処理 / {detected}検出 / {writtenKeys}キー生成 ({sw.Elapsed.TotalSeconds:F1}秒)";
            progress?.Report((100, doneMsg));
            return new VideoPoseRunResult(true, doneMsg, timeline, smoothed, processed, detected, writtenKeys, sw.Elapsed.TotalSeconds);
        }, ct);
    }
}
