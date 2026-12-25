using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.Rigging.SpringBone;

/// <summary>
/// Persists per-model SpringBoneSolver instances across YMM4 source recreations
/// (play/pause/stop cycles). Separate tables isolate YMM4 preview from Viewport3D.
/// </summary>
internal static class SpringBoneSolverStore
{
    private static readonly ConditionalWeakTable<object, SpringBoneSolver> PreviewSolvers = new();
    private static readonly ConditionalWeakTable<object, SpringBoneSolver> ViewportSolvers = new();

    public static SpringBoneSolver GetForPreview(object key)
        => PreviewSolvers.GetValue(key, static _ => new SpringBoneSolver());

    public static SpringBoneSolver GetForViewport(object key)
        => ViewportSolvers.GetValue(key, static _ => new SpringBoneSolver());

    public static void ResetForKey(object key)
    {
        if (PreviewSolvers.TryGetValue(key, out var p)) p.Reset();
        if (ViewportSolvers.TryGetValue(key, out var v)) v.Reset();
    }
}

/// <summary>
/// Stateful per-instance Verlet physics solver for PMX rigid-body chains (with Joints),
/// VRM SpringBones, and auto-detected hair/bangs/skirt/breast/ribbon/tail chains.
/// Supports deterministic wind, per-joint stiffness/limits, 3-pass 3-point sphere/capsule
/// collider push-out with per-pair keep distances, pooled checkpoint history for seamless
/// pause/play/rewind continuity, adaptive substepping, and smooth equilibrium cold start.
/// </summary>
internal sealed class SpringBoneSolver
{
    private const int MaxCatchUpFrames = 30;
    private const int MaxSubSteps = 6;
    private const int DenseCheckpointCount = 120;
    private const int SparseCheckpointCount = 64;
    private const int SparseCheckpointStride = 15;
    private const int ColdSettleSubSteps = 12;
    private const float TargetSubStepSec = 1f / 60f;
    private const float JumpTeleportMeters = 8f;

    private struct CheckpointSlot
    {
        public bool Valid;
        public long Frame;
        public ulong SettingsSig;
        public Matrix4x4 Stage;
        public Vector3[]? CurTails;
        public Vector3[]? PrevTails;
        public Vector3[]? PrevHeads;
    }

    private SkeletonData? _sourceSkeleton;
    private int _jointCount;
    private Vector3[]? _curTails;
    private Vector3[]? _prevTails;
    private Vector3[]? _prevHeads;
    private Matrix4x4[]? _localMats;
    private Matrix4x4[]? _cachedWorlds;
    private Matrix4x4[]? _cachedSkins;
    private Matrix4x4[]? _baseWorldsScratch;
    private readonly CheckpointSlot[] _denseCheckpoints = new CheckpointSlot[DenseCheckpointCount];
    private readonly CheckpointSlot[] _sparseCheckpoints = new CheckpointSlot[SparseCheckpointCount];

    private long _lastSceneFrame = long.MinValue;
    private Matrix4x4 _lastStage = Matrix4x4.Identity;
    private ulong _lastInputPoseSig;
    private ulong _lastSettingsSig;
    private ulong _lastResultSig;

    public void Reset()
    {
        _lastSceneFrame = long.MinValue;
        _lastResultSig = 0UL;
        ClearCheckpoints();
    }

    private void ClearCheckpoints()
    {
        for (int i = 0; i < _denseCheckpoints.Length; i++)
            _denseCheckpoints[i].Valid = false;
        for (int i = 0; i < _sparseCheckpoints.Length; i++)
            _sparseCheckpoints[i].Valid = false;
    }

    private static int PositiveMod(long value, int mod)
    {
        long r = value % mod;
        return (int)(r < 0 ? r + mod : r);
    }

    private void StoreSlot(ref CheckpointSlot slot, long frame, ulong settingsSig, in Matrix4x4 stage)
    {
        int n = _jointCount;
        if (_curTails == null || _prevTails == null || n <= 0) return;
        if (slot.CurTails == null || slot.CurTails.Length != n)
            slot.CurTails = new Vector3[n];
        if (slot.PrevTails == null || slot.PrevTails.Length != n)
            slot.PrevTails = new Vector3[n];
        if (slot.PrevHeads == null || slot.PrevHeads.Length != n)
            slot.PrevHeads = new Vector3[n];
        Array.Copy(_curTails, 0, slot.CurTails, 0, n);
        Array.Copy(_prevTails, 0, slot.PrevTails, 0, n);
        if (_prevHeads != null && _prevHeads.Length == n)
            Array.Copy(_prevHeads, 0, slot.PrevHeads, 0, n);
        slot.Frame = frame;
        slot.SettingsSig = settingsSig;
        slot.Stage = stage;
        slot.Valid = true;
    }

    private void SaveCheckpoint(long frame, ulong settingsSig, in Matrix4x4 stage, bool forceSparse = false)
    {
        int dIdx = PositiveMod(frame, DenseCheckpointCount);
        StoreSlot(ref _denseCheckpoints[dIdx], frame, settingsSig, in stage);
        if (forceSparse || PositiveMod(frame, SparseCheckpointStride) == 0)
        {
            long bucket = frame >= 0
                ? frame / SparseCheckpointStride
                : (frame - (SparseCheckpointStride - 1)) / SparseCheckpointStride;
            int sIdx = PositiveMod(bucket, SparseCheckpointCount);
            StoreSlot(ref _sparseCheckpoints[sIdx], frame, settingsSig, in stage);
        }
    }

    private int FindBestCheckpoint(
        long targetFrame,
        ulong settingsSig,
        in Vector3 stagePos,
        float maxStageDist,
        out bool fromSparse)
    {
        int bestIdx = -1;
        long bestFrame = long.MinValue;
        fromSparse = false;

        for (int i = 0; i < _denseCheckpoints.Length; i++)
        {
            ref readonly var cp = ref _denseCheckpoints[i];
            if (!cp.Valid || cp.CurTails == null || cp.PrevTails == null) continue;
            if (cp.SettingsSig != settingsSig) continue;
            if (cp.Frame > targetFrame || (targetFrame - cp.Frame) > MaxCatchUpFrames) continue;
            if (cp.Frame <= bestFrame) continue;
            if (Vector3.Distance(cp.Stage.Translation, stagePos) > maxStageDist) continue;
            bestFrame = cp.Frame;
            bestIdx = i;
            fromSparse = false;
        }

        for (int i = 0; i < _sparseCheckpoints.Length; i++)
        {
            ref readonly var cp = ref _sparseCheckpoints[i];
            if (!cp.Valid || cp.CurTails == null || cp.PrevTails == null) continue;
            if (cp.SettingsSig != settingsSig) continue;
            if (cp.Frame > targetFrame || (targetFrame - cp.Frame) > MaxCatchUpFrames) continue;
            if (cp.Frame <= bestFrame) continue;
            if (Vector3.Distance(cp.Stage.Translation, stagePos) > maxStageDist) continue;
            bestFrame = cp.Frame;
            bestIdx = i;
            fromSparse = true;
        }

        return bestIdx;
    }

    private void DampVelocity(float blendToCurrent)
    {
        if (_curTails == null || _prevTails == null) return;
        for (int i = 0; i < _jointCount; i++)
            _prevTails[i] = Vector3.Lerp(_prevTails[i], _curTails[i], blendToCurrent);
    }

    public ulong Apply(
        SkeletonData skeleton,
        Matrix4x4[] worldMats,
        Matrix4x4[] skinMats,
        ulong inputPoseSig,
        in SpringBoneSettings settings,
        long sceneFrame,
        int fps,
        in Matrix4x4 modelWorldMatrix,
        bool hasWorldMatrix)
    {
        if (!settings.Enabled || skeleton.Bones.Length == 0)
            return 0UL;

        var chains = skeleton.GetEffectiveSpringChains();
        if (chains.Length == 0)
            return 0UL;

        int totalJoints = 0;
        for (int ci = 0; ci < chains.Length; ci++)
            totalJoints += chains[ci].Joints.Length;
        if (totalJoints == 0)
            return 0UL;

        int boneCount = skeleton.Bones.Length;
        if (worldMats.Length < boneCount || skinMats.Length < boneCount)
            return 0UL;

        float effFps = Math.Clamp(fps, 1, 240);
        float frameDt = 1f / effFps;
        float modelHeight = SpringBoneBuilder.ComputeSkeletonHeight(skeleton);

        // Convert YMM4 screen Y-down stage transform to Y-up physics stage
        Matrix4x4 stage = hasWorldMatrix
            ? modelWorldMatrix * Matrix4x4.CreateScale(1f, -1f, 1f)
            : Matrix4x4.Identity;
        if (!Matrix4x4.Invert(stage, out var invStage))
        {
            stage = Matrix4x4.Identity;
            invStage = Matrix4x4.Identity;
        }

        float stageScale = MathF.Max(1e-4f, new Vector3(stage.M11, stage.M12, stage.M13).Length());
        float metersToStage = MathF.Max(1e-4f, (modelHeight * stageScale) / 1.5f);
        ulong settingsSig = settings.ComputeHash();

        bool reinit = !ReferenceEquals(_sourceSkeleton, skeleton) ||
                      _curTails == null || _prevTails == null ||
                      _jointCount != totalJoints;
        if (reinit)
        {
            _sourceSkeleton = skeleton;
            _jointCount = totalJoints;
            _curTails = new Vector3[totalJoints];
            _prevTails = new Vector3[totalJoints];
            _prevHeads = new Vector3[totalJoints];
            _lastSceneFrame = long.MinValue;
            ClearCheckpoints();
        }

        if (_localMats == null || _localMats.Length < boneCount)
            _localMats = new Matrix4x4[boneCount];
        if (_cachedWorlds == null || _cachedWorlds.Length < boneCount)
            _cachedWorlds = new Matrix4x4[boneCount];
        if (_cachedSkins == null || _cachedSkins.Length < boneCount)
            _cachedSkins = new Matrix4x4[boneCount];
        if (_baseWorldsScratch == null || _baseWorldsScratch.Length < boneCount)
            _baseWorldsScratch = new Matrix4x4[boneCount];

        // Exact same frame + pose + settings + stage: reuse cached physics output immediately
        if (!reinit &&
            _lastSceneFrame == sceneFrame &&
            _lastInputPoseSig == inputPoseSig &&
            _lastSettingsSig == settingsSig &&
            MatricesApproxEqual(in stage, in _lastStage))
        {
            Array.Copy(_cachedWorlds, 0, worldMats, 0, boneCount);
            Array.Copy(_cachedSkins, 0, skinMats, 0, boneCount);
            return _lastResultSig;
        }

        // Snapshot pure FK/IK/Append posed world matrices and extract exact posed local matrices
        Array.Copy(worldMats, 0, _baseWorldsScratch, 0, boneCount);
        var bones = skeleton.Bones;
        for (int i = 0; i < boneCount; i++)
        {
            int p = bones[i].ParentIndex;
            if (p >= 0 && p < boneCount && Matrix4x4.Invert(_baseWorldsScratch[p], out var invP))
                _localMats[i] = _baseWorldsScratch[i] * invP;
            else
                _localMats[i] = _baseWorldsScratch[i];
        }

        long deltaFrames = _lastSceneFrame == long.MinValue ? 0 : sceneFrame - _lastSceneFrame;
        float stageJump = _lastSceneFrame == long.MinValue
            ? 0f
            : Vector3.Distance(stage.Translation, _lastStage.Translation);
        float maxStageDist = JumpTeleportMeters * metersToStage;

        if (!reinit && _lastSceneFrame == sceneFrame && stageJump <= maxStageDist)
        {
            // Branch 2: Same frame re-evaluation (pause/resume or parameter tweak on same frame).
            // Never snap back to rest — damp velocity and perform one gentle settle/projection pass.
            DampVelocity(0.65f);
            StepAllChains(
                skeleton, chains, _baseWorldsScratch, worldMats, _localMats,
                in stage, in invStage, metersToStage, in settings,
                sceneFrame / effFps, TargetSubStepSec * 0.5f, resetToRest: false);
            SaveCheckpoint(sceneFrame, settingsSig, in stage);
        }
        else if (!reinit && _lastSceneFrame != long.MinValue &&
                 deltaFrames >= 1 && deltaFrames <= MaxCatchUpFrames &&
                 stageJump <= maxStageDist)
        {
            // Branch 3: Normal forward step (save checkpoints every frame & sparse anchors).
            RunForwardSteps(
                skeleton, chains, worldMats, in stage, in invStage, modelHeight,
                in settings, settingsSig, effFps, _lastSceneFrame, in _lastStage,
                (int)deltaFrames, stageJump, metersToStage);
        }
        else
        {
            // Branch 4: Rewind, big jump, teleport, or cold start.
            bool fromSparse = false;
            int cpIdx = !reinit
                ? FindBestCheckpoint(sceneFrame, settingsSig, stage.Translation, maxStageDist, out fromSparse)
                : -1;
            if (cpIdx >= 0)
            {
                ref readonly var cp = ref (fromSparse ? ref _sparseCheckpoints[cpIdx] : ref _denseCheckpoints[cpIdx]);
                Array.Copy(cp.CurTails!, 0, _curTails!, 0, totalJoints);
                Array.Copy(cp.PrevTails!, 0, _prevTails!, 0, totalJoints);
                if (cp.PrevHeads != null && cp.PrevHeads.Length == totalJoints)
                    Array.Copy(cp.PrevHeads, 0, _prevHeads!, 0, totalJoints);
                long cpFrame = cp.Frame;
                Matrix4x4 cpStage = cp.Stage;

                if (cpFrame == sceneFrame)
                {
                    // Exact checkpoint hit: project restored tails directly onto posed bones without integrating forces
                    ApplyRestoredTailsToWorlds(
                        skeleton, chains, _baseWorldsScratch, worldMats, _localMats,
                        in stage, in invStage, in settings);
                }
                else
                {
                    float cpJump = Vector3.Distance(stage.Translation, cpStage.Translation);
                    RunForwardSteps(
                        skeleton, chains, worldMats, in stage, in invStage, modelHeight,
                        in settings, settingsSig, effFps, cpFrame, in cpStage,
                        (int)(sceneFrame - cpFrame), cpJump, metersToStage);
                }
            }
            else if (!reinit && _lastSceneFrame != long.MinValue &&
                     deltaFrames >= -2 && deltaFrames < 0 &&
                     _lastSettingsSig == settingsSig &&
                     stageJump <= maxStageDist)
            {
                // YMM4 pre-rendered F+1 before F was checkpointed, then paused on F: preserve pose without snapping
                DampVelocity(0.5f);
                StepAllChains(
                    skeleton, chains, _baseWorldsScratch, worldMats, _localMats,
                    in stage, in invStage, metersToStage, in settings,
                    sceneFrame / effFps, TargetSubStepSec * 0.5f, resetToRest: false);
                SaveCheckpoint(sceneFrame, settingsSig, in stage);
            }
            else
            {
                // True cold start / far unvisited seek / teleport: smooth equilibrium settle with zeroed velocity
                StepAllChains(
                    skeleton, chains, _baseWorldsScratch, worldMats, _localMats,
                    in stage, in invStage, metersToStage, in settings,
                    sceneFrame / effFps, TargetSubStepSec, resetToRest: true);

                for (int s = 0; s < ColdSettleSubSteps; s++)
                {
                    DampVelocity(0.45f);
                    StepAllChains(
                        skeleton, chains, _baseWorldsScratch, worldMats, _localMats,
                        in stage, in invStage, metersToStage, in settings,
                        sceneFrame / effFps, TargetSubStepSec, resetToRest: false);
                }
                Array.Copy(_curTails!, 0, _prevTails!, 0, totalJoints);
                SaveCheckpoint(sceneFrame, settingsSig, in stage, forceSparse: true);
            }
        }

        // Rebuild skin matrices & compute deterministic output signature for GPU/Cycles cache invalidation
        ulong outHash = 14695981039346656037UL;
        for (int i = 0; i < boneCount; i++)
        {
            skinMats[i] = bones[i].InverseBindMatrix * worldMats[i];
        }
        unchecked
        {
            for (int ci = 0; ci < chains.Length; ci++)
            {
                var joints = chains[ci].Joints;
                for (int ji = 0; ji < joints.Length; ji++)
                {
                    int bi = joints[ji].BoneIndex;
                    if ((uint)bi >= (uint)boneCount) continue;
                    ref readonly var m = ref worldMats[bi];
                    outHash = (outHash ^ (uint)BitConverter.SingleToInt32Bits(MathF.Round(m.M11, 4))) * 1099511628211UL;
                    outHash = (outHash ^ (uint)BitConverter.SingleToInt32Bits(MathF.Round(m.M21, 4))) * 1099511628211UL;
                    outHash = (outHash ^ (uint)BitConverter.SingleToInt32Bits(MathF.Round(m.M22, 4))) * 1099511628211UL;
                    outHash = (outHash ^ (uint)BitConverter.SingleToInt32Bits(MathF.Round(m.M33, 4))) * 1099511628211UL;
                }
            }
            outHash = (outHash ^ settingsSig) * 1099511628211UL;
        }
        if (outHash == 0UL) outHash = 1UL;

        Array.Copy(worldMats, 0, _cachedWorlds, 0, boneCount);
        Array.Copy(skinMats, 0, _cachedSkins, 0, boneCount);
        _lastSceneFrame = sceneFrame;
        _lastStage = stage;
        _lastInputPoseSig = inputPoseSig;
        _lastSettingsSig = settingsSig;
        _lastResultSig = outHash;
        return outHash;
    }

    private void RunForwardSteps(
        SkeletonData skeleton,
        SpringChain[] chains,
        Matrix4x4[] worldMats,
        in Matrix4x4 stage,
        in Matrix4x4 invStage,
        float modelHeight,
        in SpringBoneSettings settings,
        ulong settingsSig,
        float effFps,
        long startFrame,
        in Matrix4x4 startStage,
        int steps,
        float stageJump,
        float metersToStage)
    {
        float frameDt = 1f / effFps;
        int subPerFrame = Math.Clamp((int)MathF.Ceiling(frameDt / TargetSubStepSec), 1, MaxSubSteps);
        float movePerFrame = stageJump / MathF.Max(1f, steps);
        if (movePerFrame > 0.35f * metersToStage)
        {
            int moveSubs = Math.Clamp((int)MathF.Ceiling(movePerFrame / (0.35f * metersToStage)), 1, MaxSubSteps);
            if (moveSubs > subPerFrame) subPerFrame = moveSubs;
        }
        float subDt = frameDt / subPerFrame;

        for (int step = 0; step < steps; step++)
        {
            long fCur = startFrame + step + 1;
            float tFrame = fCur / effFps;
            Matrix4x4 frameStage = stage;
            for (int sub = 1; sub <= subPerFrame; sub++)
            {
                float alpha = (step + sub / (float)subPerFrame) / steps;
                Matrix4x4 interpStage = Matrix4x4.Lerp(startStage, stage, alpha);
                if (!Matrix4x4.Invert(interpStage, out var interpInvStage))
                {
                    interpStage = stage;
                    interpInvStage = invStage;
                }
                float interpScale = MathF.Max(1e-4f, new Vector3(interpStage.M11, interpStage.M12, interpStage.M13).Length());
                float interpMeters = MathF.Max(1e-4f, (modelHeight * interpScale) / 1.5f);
                frameStage = interpStage;

                StepAllChains(
                    skeleton, chains, _baseWorldsScratch!, worldMats, _localMats!,
                    in interpStage, in interpInvStage, interpMeters, in settings,
                    tFrame, subDt, resetToRest: false);
            }
            SaveCheckpoint(fCur, settingsSig, in frameStage);
        }
    }

    private void ApplyRestoredTailsToWorlds(
        SkeletonData skeleton,
        SpringChain[] chains,
        Matrix4x4[] baseWorlds,
        Matrix4x4[] outWorlds,
        Matrix4x4[] localMats,
        in Matrix4x4 stage,
        in Matrix4x4 invStage,
        in SpringBoneSettings settings)
    {
        int boneCount = skeleton.Bones.Length;
        Array.Copy(baseWorlds, 0, outWorlds, 0, boneCount);

        var curTails = _curTails!;
        int jointCursor = 0;

        for (int ci = 0; ci < chains.Length; ci++)
        {
            var chain = chains[ci];
            var joints = chain.Joints;

            for (int ji = 0; ji < joints.Length; ji++)
            {
                var joint = joints[ji];
                int bi = joint.BoneIndex;
                if ((uint)bi >= (uint)boneCount)
                {
                    jointCursor++;
                    continue;
                }

                Matrix4x4 boneWorldModel = outWorlds[bi];
                Matrix4x4 boneStage = boneWorldModel * stage;
                Vector3 headStage = boneStage.Translation;
                Vector3 restReachStage = Vector3.TransformNormal(joint.BoneAxis * joint.Length, boneStage);
                float lenSq = restReachStage.LengthSquared();
                if (lenSq < 1e-10f || !IsFinite(restReachStage))
                {
                    jointCursor++;
                    continue;
                }

                float len = MathF.Sqrt(lenSq);
                Vector3 restDirStage = restReachStage / len;
                Vector3 cur = curTails[jointCursor];
                if (!IsFinite(cur))
                    cur = headStage + restReachStage;
                _prevHeads![jointCursor] = headStage;

                Vector3 dirVec = cur - headStage;
                float dLenSq = dirVec.LengthSquared();
                Vector3 nextDirStage = dLenSq > 1e-10f && IsFinite(dirVec) ? dirVec / MathF.Sqrt(dLenSq) : restDirStage;

                Vector3 restDirModel = SafeNorm(Vector3.TransformNormal(restDirStage, invStage), Vector3.UnitY);
                Vector3 nextDirModel = SafeNorm(Vector3.TransformNormal(nextDirStage, invStage), restDirModel);
                Quaternion qDeltaModel = FromToRotation(restDirModel, nextDirModel);

                if (MathF.Abs(qDeltaModel.W) < 0.999999f)
                {
                    Vector3 headModel = boneWorldModel.Translation;
                    Matrix4x4 pivotRot = Matrix4x4.CreateTranslation(-headModel)
                                       * Matrix4x4.CreateFromQuaternion(qDeltaModel)
                                       * Matrix4x4.CreateTranslation(headModel);
                    outWorlds[bi] = boneWorldModel * pivotRot;

                    if ((uint)bi < (uint)skeleton.BoneSubtreeOrder.Length)
                    {
                        var subtree = skeleton.BoneSubtreeOrder[bi];
                        for (int k = 0; k < subtree.Length; k++)
                        {
                            int d = subtree[k];
                            if (d == bi) continue;
                            int p = skeleton.Bones[d].ParentIndex;
                            if (p >= 0 && p < boneCount)
                                outWorlds[d] = localMats[d] * outWorlds[p];
                        }
                    }
                }

                jointCursor++;
            }
        }
    }

    private void StepAllChains(
        SkeletonData skeleton,
        SpringChain[] chains,
        Matrix4x4[] baseWorlds,
        Matrix4x4[] outWorlds,
        Matrix4x4[] localMats,
        in Matrix4x4 stage,
        in Matrix4x4 invStage,
        float metersToStage,
        in SpringBoneSettings settings,
        float timeSec,
        float dt,
        bool resetToRest)
    {
        int boneCount = skeleton.Bones.Length;
        Array.Copy(baseWorlds, 0, outWorlds, 0, boneCount);

        float windRad = settings.WindDirectionDeg * (MathF.PI / 180f);
        Vector3 windBaseDir = new(MathF.Sin(windRad), 0f, MathF.Cos(windRad));
        float windMag = MathF.Max(0f, settings.WindStrength);
        bool useWind = windMag > 1e-4f;
        bool useSceneWind = settings.SceneWind.IsActive;

        var curTails = _curTails!;
        var prevTails = _prevTails!;
        int jointCursor = 0;

        for (int ci = 0; ci < chains.Length; ci++)
        {
            var chain = chains[ci];
            var joints = chain.Joints;
            var colliders = settings.EnableColliders ? chain.Colliders : Array.Empty<SpringCollider>();
            var minKeepTable = settings.EnableColliders ? chain.ColliderMinKeep : null;

            for (int ji = 0; ji < joints.Length; ji++)
            {
                var joint = joints[ji];
                int bi = joint.BoneIndex;
                if ((uint)bi >= (uint)boneCount)
                {
                    jointCursor++;
                    continue;
                }

                Matrix4x4 boneWorldModel = outWorlds[bi];
                Matrix4x4 boneStage = boneWorldModel * stage;
                Vector3 headStage = boneStage.Translation;
                Vector3 restReachStage = Vector3.TransformNormal(joint.BoneAxis * joint.Length, boneStage);
                float lenSq = restReachStage.LengthSquared();
                if (lenSq < 1e-10f || !IsFinite(restReachStage))
                {
                    jointCursor++;
                    continue;
                }

                float len = MathF.Sqrt(lenSq);
                Vector3 restDirStage = restReachStage / len;

                if (resetToRest)
                {
                    Vector3 restTip = headStage + restReachStage;
                    curTails[jointCursor] = restTip;
                    prevTails[jointCursor] = restTip;
                    _prevHeads![jointCursor] = headStage;
                    jointCursor++;
                    continue;
                }

                float effStiff = Math.Clamp(joint.Stiffness * settings.StiffnessScale, 0.0f, 12f);
                float effDrag = Math.Clamp(joint.DragForce * settings.DragScale, 0.02f, 0.98f);
                float keep = MathF.Pow(1f - effDrag, dt * 60f);

                Vector3 cur = curTails[jointCursor];
                Vector3 prev = prevTails[jointCursor];
                Vector3 prevHead = _prevHeads![jointCursor];
                if (!IsFinite(cur) || !IsFinite(prev))
                {
                    cur = prev = headStage + restReachStage;
                }
                if (!IsFinite(prevHead))
                {
                    prevHead = headStage;
                }

                Vector3 headDelta = headStage - prevHead;
                float inertiaRatio = Math.Clamp(joint.WorldInertia, 0.05f, 1.0f);
                Vector3 uncarried = headDelta * inertiaRatio;
                float maxUncarried = len * Math.Clamp(inertiaRatio * 0.45f, 0.05f, 0.14f);
                float ucSq = uncarried.LengthSquared();
                Vector3 totalCarry = ucSq > maxUncarried * maxUncarried
                    ? headDelta - uncarried * (maxUncarried / MathF.Sqrt(ucSq))
                    : headDelta * (1f - inertiaRatio);
                cur += totalCarry;
                prev += totalCarry;
                _prevHeads[jointCursor] = headStage;

                Matrix4x4 baseBoneStage = baseWorlds[bi] * stage;
                Vector3 baseRestDirStage = SafeNorm(Vector3.TransformNormal(joint.BoneAxis * joint.Length, baseBoneStage), restDirStage);

                Vector3 rawVel = cur - prev;
                float maxInVel = len * 0.18f;
                float rvSq = rawVel.LengthSquared();
                if (rvSq > maxInVel * maxInVel)
                    rawVel *= maxInVel / MathF.Sqrt(rvSq);
                Vector3 inertia = rawVel * keep;
                Vector3 restTipStage = headStage + restDirStage * len;
                float stiffBlend = 1f - MathF.Exp(-effStiff * dt * 7.5f);
                Vector3 stiffnessPull = (restTipStage - cur) * stiffBlend;

                Vector3 extAccel = joint.GravityDir * (joint.GravityPower * settings.GravityScale);
                if (useWind && joint.WindSensitivity > 1e-4f)
                {
                    float gust = 0.5f + 0.5f * (0.65f * MathF.Sin(timeSec * 2.3f + jointCursor * 1.17f)
                                              + 0.35f * MathF.Sin(timeSec * 5.1f + jointCursor * 0.73f));
                    extAccel += windBaseDir * (windMag * joint.WindSensitivity * (0.55f + 0.90f * gust) * 0.85f);
                }
                if (useSceneWind && joint.WindSensitivity > 1e-4f)
                {
                    extAccel += settings.SceneWind.EvaluateWindAccelYUp(in headStage, timeSec, jointCursor * 1.17f)
                                * (joint.WindSensitivity * 0.85f);
                }
                Vector3 externalForce = extAccel * (dt * metersToStage * 0.85f);

                Vector3 next = cur + inertia + stiffnessPull + externalForce;

                // Enforce bone length constraint
                Vector3 dirVec = next - headStage;
                float dLenSq = dirVec.LengthSquared();
                Vector3 nextDirStage = dLenSq > 1e-10f && IsFinite(dirVec) ? dirVec / MathF.Sqrt(dLenSq) : restDirStage;

                // Clamp per-joint cone swing angle (PMX joint / category limit)
                float maxSwing = joint.MaxSwingRad > 0.01f ? joint.MaxSwingRad : (55f * MathF.PI / 180f);
                float dot = Math.Clamp(Vector3.Dot(restDirStage, nextDirStage), -1f, 1f);
                float maxCos = MathF.Cos(maxSwing);
                if (dot < maxCos)
                {
                    float ang = MathF.Acos(dot);
                    float t = maxSwing / MathF.Max(ang, 1e-5f);
                    nextDirStage = SafeNorm(Vector3.Lerp(restDirStage, nextDirStage, t), restDirStage);
                }

                // Safety anti-inversion cap against un-bent posed direction (never snaps during normal sway)
                float globalMaxRad = joint.MaxGlobalRad > 0.01f ? joint.MaxGlobalRad : (85f * MathF.PI / 180f);
                float gDot = Math.Clamp(Vector3.Dot(baseRestDirStage, nextDirStage), -1f, 1f);
                if (gDot < MathF.Cos(globalMaxRad))
                {
                    float gAng = MathF.Acos(gDot);
                    float gt = globalMaxRad / MathF.Max(gAng, 1e-5f);
                    nextDirStage = SafeNorm(Vector3.Lerp(baseRestDirStage, nextDirStage, gt), baseRestDirStage);
                }
                next = headStage + nextDirStage * len;
                Vector3 preColNext = next;

                // 3-pass 3-point sphere/capsule collider push-out (with same-hemisphere anti-tunneling)
                if (colliders.Length > 0)
                {
                    next = PushOutColliders(
                        colliders, minKeepTable, ji, in joint,
                        outWorlds, in stage, next, in cur, in headStage, len);
                    nextDirStage = SafeNorm(next - headStage, restDirStage);
                }
                if (globalMaxRad < 75f * (MathF.PI / 180f))
                {
                    float postColMaxRad = MathF.Min(72f * (MathF.PI / 180f), globalMaxRad + 15f * (MathF.PI / 180f));
                    float pcDot = Math.Clamp(Vector3.Dot(baseRestDirStage, nextDirStage), -1f, 1f);
                    if (pcDot < MathF.Cos(postColMaxRad))
                    {
                        float pcAng = MathF.Acos(pcDot);
                        float pct = postColMaxRad / MathF.Max(pcAng, 1e-5f);
                        nextDirStage = SafeNorm(Vector3.Lerp(baseRestDirStage, nextDirStage, pct), baseRestDirStage);
                        next = headStage + nextDirStage * len;
                    }
                }
                // Optional per-axis Euler limits AFTER collider push-out (hair has HasEulerLimits = false)
                if (joint.HasEulerLimits)
                {
                    Vector3 restDirM = SafeNorm(Vector3.TransformNormal(restDirStage, invStage), Vector3.UnitY);
                    Vector3 nextDirM = SafeNorm(Vector3.TransformNormal(nextDirStage, invStage), restDirM);
                    Quaternion qRaw = FromToRotation(restDirM, nextDirM);
                    if (MathF.Abs(qRaw.W) < 0.999999f)
                    {
                        Quaternion restRot = skeleton.Bones[bi].RestWorldRotation;
                        Quaternion qLocal = Quaternion.Normalize(Quaternion.Conjugate(restRot) * qRaw * restRot);
                        Vector3 euler = QuatToEulerXyz(qLocal);
                        Vector3 clampedEuler = Vector3.Clamp(euler, joint.RotLimitMinRad, joint.RotLimitMaxRad);
                        if (Vector3.DistanceSquared(euler, clampedEuler) > 1e-8f)
                        {
                            Quaternion qClamped = EulerXyzToQuat(clampedEuler);
                            Quaternion qModel = Quaternion.Normalize(restRot * qClamped * Quaternion.Conjugate(restRot));
                            Vector3 clampedDirModel = SafeNorm(Vector3.Transform(restDirM, qModel), restDirM);
                            nextDirStage = SafeNorm(Vector3.TransformNormal(clampedDirModel, stage), restDirStage);
                            next = headStage + nextDirStage * len;
                        }
                    }
                }

                // Convert rotated direction back into model space
                Vector3 restDirModel = SafeNorm(Vector3.TransformNormal(restDirStage, invStage), Vector3.UnitY);
                Vector3 nextDirModel = SafeNorm(Vector3.TransformNormal(nextDirStage, invStage), restDirModel);
                Quaternion qDeltaModel = FromToRotation(restDirModel, nextDirModel);

                // True non-reversing inelastic velocity damping on collider contact
                bool hitCollider = (next - preColNext).LengthSquared() > 1e-10f;
                Vector3 actualDisp = next - cur;
                if (hitCollider)
                    actualDisp *= 0.25f;
                float maxOutVel = len * 0.14f;
                float adSq = actualDisp.LengthSquared();
                if (adSq > maxOutVel * maxOutVel)
                    actualDisp *= maxOutVel / MathF.Sqrt(adSq);
                prevTails[jointCursor] = next - actualDisp;
                curTails[jointCursor] = next;

                if (MathF.Abs(qDeltaModel.W) < 0.999999f)
                {
                    Vector3 headModel = boneWorldModel.Translation;
                    Matrix4x4 pivotRot = Matrix4x4.CreateTranslation(-headModel)
                                       * Matrix4x4.CreateFromQuaternion(qDeltaModel)
                                       * Matrix4x4.CreateTranslation(headModel);
                    outWorlds[bi] = boneWorldModel * pivotRot;

                    if ((uint)bi < (uint)skeleton.BoneSubtreeOrder.Length)
                    {
                        var subtree = skeleton.BoneSubtreeOrder[bi];
                        for (int k = 0; k < subtree.Length; k++)
                        {
                            int d = subtree[k];
                            if (d == bi) continue;
                            int p = skeleton.Bones[d].ParentIndex;
                            if (p >= 0 && p < boneCount)
                                outWorlds[d] = localMats[d] * outWorlds[p];
                        }
                    }
                }

                jointCursor++;
            }
        }
    }

    private static Vector3 PushOutColliders(
        SpringCollider[] colliders,
        float[]? minKeepTable,
        int jointIndexInChain,
        in SpringJoint joint,
        Matrix4x4[] worldMats,
        in Matrix4x4 stage,
        Vector3 tail,
        in Vector3 prevTail,
        in Vector3 head,
        float length)
    {
        int n = worldMats.Length;
        int colCount = colliders.Length;
        int row = jointIndexInChain * colCount;

        for (int iter = 0; iter < 3; iter++)
        {
            for (int c = 0; c < colCount; c++)
            {
                var col = colliders[c];
                if ((uint)col.BoneIndex >= (uint)n || col.Radius <= 0f)
                    continue;

                float baseKeep;
                if (minKeepTable != null && (uint)(row + c) < (uint)minKeepTable.Length)
                {
                    baseKeep = minKeepTable[row + c];
                }
                else
                {
                    if (col.CollisionGroup < 16 && (joint.CollisionMask & (1 << col.CollisionGroup)) == 0)
                        continue;
                    baseKeep = MathF.Max(0f, col.Radius + joint.HitRadius - joint.Slack);
                }
                if (baseKeep <= 1e-6f) continue;

                Matrix4x4 cw = worldMats[col.BoneIndex] * stage;
                float colScale = MathF.Max(1e-4f, new Vector3(cw.M11, cw.M12, cw.M13).Length());
                float keep = baseKeep * colScale;
                float keepSq = keep * keep;

                Vector3 center = Vector3.Transform(col.Offset, cw);
                Vector3 capEnd = col.IsCapsule ? Vector3.Transform(col.TailOffset, cw) : center;

                // C0-continuous push-out: optional 0.70 mid-segment (zero lever-arm amplification) + tail
                bool checkMid = length > keep * 0.45f;
                int startSample = checkMid ? 0 : 1;
                for (int s = startSample; s < 2; s++)
                {
                    float frac = s == 0 ? 0.70f : 1.00f;
                    Vector3 sample = s == 1 ? tail : head + (tail - head) * frac;
                    Vector3 nearPt = col.IsCapsule
                        ? SpringBoneBuilder.NearestPointOnSegment(center, capEnd, sample)
                        : center;
                    Vector3 apart = sample - nearPt;
                    float distSq = apart.LengthSquared();
                    if (distSq < keepSq)
                    {
                        float dist = distSq > 1e-10f ? MathF.Sqrt(distSq) : 0f;
                        Vector3 pushDir;
                        Vector3 prevSample = s == 1 ? prevTail : head + (prevTail - head) * frac;
                        Vector3 prevNear = col.IsCapsule
                            ? SpringBoneBuilder.NearestPointOnSegment(center, capEnd, prevSample)
                            : center;
                        Vector3 prevApart = prevSample - prevNear;
                        float prevApartSq = prevApart.LengthSquared();
                        if (prevApartSq > (keep * 0.5f) * (keep * 0.5f) && Vector3.Dot(apart, prevApart) < 0f)
                        {
                            // Same-hemisphere guard: keep strand on the side it came from instead of popping through torso
                            pushDir = prevApart / MathF.Sqrt(prevApartSq);
                        }
                        else if (dist > 1e-5f)
                        {
                            pushDir = apart / dist;
                        }
                        else
                        {
                            pushDir = SafeNorm(sample - head + Vector3.UnitY * 1e-5f, Vector3.UnitY);
                        }

                        if (s == 0)
                        {
                            // 1.0x penetration-delta push (no 1/frac lever-arm amplification)
                            Vector3 nudged = tail + pushDir * (keep - dist);
                            Vector3 reLen = nudged - head;
                            float rLenSq = reLen.LengthSquared();
                            if (rLenSq > 1e-10f)
                                tail = head + (reLen / MathF.Sqrt(rLenSq)) * length;
                        }
                        else
                        {
                            Vector3 pushed = nearPt + pushDir * keep;
                            Vector3 reLen = pushed - head;
                            float rLenSq = reLen.LengthSquared();
                            if (rLenSq > 1e-10f)
                                tail = head + (reLen / MathF.Sqrt(rLenSq)) * length;
                        }
                    }
                }
            }
        }
        return tail;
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
            Vector3 ortho = MathF.Abs(from.Y) < 0.9f
                ? Vector3.Cross(from, Vector3.UnitY)
                : Vector3.Cross(from, Vector3.UnitX);
            return Quaternion.CreateFromAxisAngle(SafeNorm(ortho, Vector3.UnitX), MathF.PI);
        }
        Vector3 axis = Vector3.Cross(from, to);
        float aLen = axis.Length();
        return aLen > 1e-6f
            ? Quaternion.Normalize(Quaternion.CreateFromAxisAngle(axis / aLen, MathF.Acos(dot)))
            : Quaternion.Identity;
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

    private static bool MatricesApproxEqual(in Matrix4x4 a, in Matrix4x4 b)
    {
        const float eps = 1e-4f;
        return MathF.Abs(a.M11 - b.M11) < eps && MathF.Abs(a.M12 - b.M12) < eps && MathF.Abs(a.M13 - b.M13) < eps &&
               MathF.Abs(a.M21 - b.M21) < eps && MathF.Abs(a.M22 - b.M22) < eps && MathF.Abs(a.M23 - b.M23) < eps &&
               MathF.Abs(a.M31 - b.M31) < eps && MathF.Abs(a.M32 - b.M32) < eps && MathF.Abs(a.M33 - b.M33) < eps &&
               MathF.Abs(a.M41 - b.M41) < 1e-3f && MathF.Abs(a.M42 - b.M42) < 1e-3f && MathF.Abs(a.M43 - b.M43) < 1e-3f;
    }

    private static Vector3 SafeNorm(Vector3 v, Vector3 fallback)
    {
        float lSq = v.LengthSquared();
        return lSq > 1e-10f && IsFinite(v) ? v / MathF.Sqrt(lSq) : fallback;
    }

    private static bool IsFinite(Vector3 v)
        => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
