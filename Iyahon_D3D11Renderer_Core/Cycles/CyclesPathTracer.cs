using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Iyahon_D3D11Renderer_Core.Lighting;
using Vortice.Direct3D11;
using Vortice.DXGI;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Cycles;

/// <summary>
/// Cycles GPU パストレーシングおよび A-Trous / OIDN デノイズの実行オーケストレーター。
/// レイトレーシング本体の実行は ICyclesTraceBackend 経由で行う（Phase 9B DXR 差替対応）。
/// </summary>
internal sealed class CyclesPathTracer : IDisposable
{
    private IntPtr _devicePtr;
    private bool _disposed;

    [StructLayout(LayoutKind.Sequential)]
    private struct CbCyclesTemporal
    {
        public Matrix4x4 InvCameraMatrix;
        public Matrix4x4 PrevCameraMatrix;
        public Vector4 ScreenAndHalf;
        public Vector4 TempParams;
        public Vector4 PrevHalf;
    }

    private ID3D11ComputeShader? _csDenoiseInit;
    private ID3D11ComputeShader? _csDenoiseStep;
    private ID3D11ComputeShader? _csTemporalStabilize;
    private ID3D11ComputeShader? _csResolve;

    private ID3D11Buffer? _cbDenoise;
    private ID3D11Buffer? _cbTemporal;
    private ID3D11SamplerState? _samplerLinearClamp;

    private readonly D3D11CyclesTraceBackend _d3d11Backend = new();
    private readonly Dxr.D3D12DxrTraceBackend _dxrBackend = new();
    private readonly CyclesTextureAtlas _atlas = new();
    private readonly CyclesSceneCollector _collector = new();
    private readonly CyclesEnvImportanceMap _envImportance = new();
    private readonly OidnBridge _oidn = new();

    private static readonly object _perfLock = new();
    private static CyclesPerfStats _lastPerfStats;

    public static CyclesPerfStats LastPerfStats
    {
        get { lock (_perfLock) return _lastPerfStats; }
        private set { lock (_perfLock) _lastPerfStats = value; }
    }

    private bool _hasLastCamera;
    private long _lastFrameIndex = long.MinValue;
    private Matrix4x4 _lastCameraMatrix = Matrix4x4.Identity;
    private Matrix4x4 _cachedPrevCameraMatrix = Matrix4x4.Identity;

    private bool _hasTemporalHistory;
    private long _lastTemporalFrame = long.MinValue;
    private bool _lastTemporalWasOidn;
    private Matrix4x4 _lastTemporalCamera = Matrix4x4.Identity;
    private Vector2 _lastTemporalHalf;

    // Trace-resolution textures
    private int _traceW;
    private int _traceH;
    private ID3D11Texture2D? _accumTex;
    private ID3D11UnorderedAccessView? _accumUav;
    private ID3D11ShaderResourceView? _accumSrv;

    private ID3D11Texture2D? _albedoTex;
    private ID3D11UnorderedAccessView? _albedoUav;
    private ID3D11ShaderResourceView? _albedoSrv;

    private ID3D11Texture2D? _normalDepthTex;
    private ID3D11UnorderedAccessView? _normalDepthUav;
    private ID3D11ShaderResourceView? _normalDepthSrv;

    private ID3D11Texture2D? _statsTex;
    private ID3D11UnorderedAccessView? _statsUav;
    private ID3D11ShaderResourceView? _statsSrv;

    private ID3D11Texture2D? _pingATex;
    private ID3D11UnorderedAccessView? _pingAUav;
    private ID3D11ShaderResourceView? _pingASrv;

    private ID3D11Texture2D? _pingBTex;
    private ID3D11UnorderedAccessView? _pingBUav;
    private ID3D11ShaderResourceView? _pingBSrv;

    private ID3D11Texture2D? _varPingATex;
    private ID3D11UnorderedAccessView? _varPingAUav;
    private ID3D11ShaderResourceView? _varPingASrv;

    private ID3D11Texture2D? _varPingBTex;
    private ID3D11UnorderedAccessView? _varPingBUav;
    private ID3D11ShaderResourceView? _varPingBSrv;

    private ID3D11Texture2D? _histHdrTex;
    private ID3D11ShaderResourceView? _histHdrSrv;
    private ID3D11Texture2D? _histNormalDepthTex;
    private ID3D11ShaderResourceView? _histNormalDepthSrv;
    private ID3D11Texture2D? _tempOutTex;
    private ID3D11UnorderedAccessView? _tempOutUav;
    private ID3D11ShaderResourceView? _tempOutSrv;

    // Output-resolution HDR texture
    private int _outW;
    private int _outH;
    private ID3D11Texture2D? _outHdrTex;
    private ID3D11UnorderedAccessView? _outHdrUav;
    private ID3D11ShaderResourceView? _outHdrSrv;

    public ID3D11ShaderResourceView? OutputHdrSrv => _outHdrSrv;
    public ID3D11Texture2D? OutputHdrTex => _outHdrTex;
    public ID3D11ShaderResourceView? NormalDepthSrv => _normalDepthSrv;

    public static CyclesRenderParams ResolveParams(in EnvironmentParameters env)
    {
        var s = D3D11RendererSettings.Default;
        RenderEngineMode engine = env.OverrideRenderEngine ? env.RenderEngine : s.RenderEngine;
        bool useDetailedEnv = env.OverrideRenderEngine && env.CyclesMaxTransparentBounces > 0;
        return new CyclesRenderParams
        {
            Enabled = engine == RenderEngineMode.Cycles,
            PreviewSamples = env.OverrideRenderEngine ? env.CyclesPreviewSamples : s.CyclesPreviewSamples,
            RenderSamples = env.OverrideRenderEngine ? env.CyclesRenderSamples : s.CyclesRenderSamples,
            MaxBounces = env.OverrideRenderEngine ? env.CyclesMaxBounces : s.CyclesMaxBounces,
            EnableDenoise = env.OverrideRenderEngine ? env.CyclesEnableDenoise : s.CyclesEnableDenoise,
            ClampIndirect = env.OverrideRenderEngine ? env.CyclesClampIndirect : (float)s.CyclesClampIndirect,
            DenoiseStrength = 1.0f,
            PreviewScale = env.OverrideRenderEngine ? env.CyclesPreviewScale : s.CyclesPreviewScale,
            IsExporting = env.IsExporting,
            FrameIndex = env.SceneFrame,
            MaxDiffuseBounces = useDetailedEnv ? env.CyclesMaxDiffuseBounces : (env.OverrideRenderEngine ? env.CyclesMaxBounces : s.CyclesMaxDiffuseBounces),
            MaxGlossyBounces = useDetailedEnv ? env.CyclesMaxGlossyBounces : (env.OverrideRenderEngine ? env.CyclesMaxBounces : s.CyclesMaxGlossyBounces),
            MaxTransmissionBounces = useDetailedEnv ? env.CyclesMaxTransmissionBounces : (env.OverrideRenderEngine ? Math.Max(env.CyclesMaxBounces, 8) : s.CyclesMaxTransmissionBounces),
            MaxTransparentBounces = useDetailedEnv ? env.CyclesMaxTransparentBounces : s.CyclesMaxTransparentBounces,
            FilterGlossy = useDetailedEnv ? env.CyclesFilterGlossy : (float)s.CyclesFilterGlossy,
            NoiseThreshold = useDetailedEnv ? env.CyclesNoiseThreshold : (float)s.CyclesNoiseThreshold,
            TransparentGlass = env.OverrideRenderEngine ? env.CyclesTransparentGlass : s.CyclesTransparentGlass,
            DenoiserMode = env.OverrideRenderEngine ? env.CyclesDenoiserMode : s.CyclesDenoiserMode,
            OidnDllPath = string.IsNullOrWhiteSpace(env.CyclesOidnDllPath) ? s.CyclesOidnDllPath : env.CyclesOidnDllPath,
            LockNoiseSeed = env.OverrideRenderEngine ? env.CyclesLockNoiseSeed : s.CyclesLockNoiseSeed,
            TemporalStabilize = env.OverrideRenderEngine ? env.CyclesTemporalStabilize : (float)s.CyclesTemporalStabilize,
            EnableMotionBlur = env.OverrideRenderEngine ? env.CyclesEnableMotionBlur : s.CyclesEnableMotionBlur,
            MotionBlurShutter = env.OverrideRenderEngine ? env.CyclesMotionBlurShutter : (float)s.CyclesMotionBlurShutter,
            TraceBackendMode = s.CyclesTraceBackendMode,
        };
    }

    public ID3D11ShaderResourceView? Render(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        IReadOnlyList<PreparedRenderItem> items,
        IReadOnlyList<LightData> activeLights,
        in LightingFramePlan plan,
        in EnvironmentParameters env,
        in Matrix4x4 cameraMatrix,
        in DofParameters dofParams,
        in AtmosphereParameters atmosphere,
        ID3D11ShaderResourceView? envSrv,
        ID3D11SamplerState? envSampler,
        in CyclesRenderParams cyclesParams,
        int screenWidth,
        int screenHeight,
        int outWidth,
        int outHeight,
        float perspectiveDistance = 1000f)
    {
        if (_disposed) return null;

        var totalSw = Stopwatch.StartNew();
        EnsurePipeline(d3d);
        if (_csResolve == null || _cbDenoise == null)
            return null;

        ICyclesTraceBackend activeBackend;
        bool tryDxr = cyclesParams.TraceBackendMode == CyclesTraceBackendMode.AutoDxr;
        if (tryDxr && _dxrBackend.EnsureReady(d3d))
        {
            activeBackend = _dxrBackend;
        }
        else
        {
            if (!_d3d11Backend.EnsureReady(d3d))
                return null;
            activeBackend = _d3d11Backend;
        }

        // Clear any bound RTV/DSV before CS & Atlas blit
        ctx.OMSetRenderTargets(0, Array.Empty<ID3D11RenderTargetView>(), null);

        var settings = D3D11RendererSettings.Default;
        float defaultRoughness = (float)settings.DefaultRoughness;

        var collectSw = Stopwatch.StartNew();
        var scene = _collector.Collect(d3d, ctx, items, activeLights, _atlas, defaultRoughness);
        bool hasEnvMap = envSrv != null && plan.Header.CamBasisX.W > 0.5f;
        if (hasEnvMap)
            _envImportance.EnsureForEnvMap(d3d, ctx, envSrv);
        else
            _envImportance.EnsureInitialized(d3d);
        bool hasEnvCdf = hasEnvMap && _envImportance.HasValidCdf;
        collectSw.Stop();

        int scalePct = cyclesParams.IsExporting ? 100 : (int)cyclesParams.PreviewScale;
        int traceW = Math.Max(16, (outWidth * scalePct + 50) / 100);
        int traceH = Math.Max(16, (outHeight * scalePct + 50) / 100);

        EnsureTargets(d3d, traceW, traceH, outWidth, outHeight);
        if (_accumUav == null || _outHdrUav == null || _outHdrSrv == null)
            return null;

        var uploadSw = Stopwatch.StartNew();
        bool usedDxr = ReferenceEquals(activeBackend, _dxrBackend);
        if (!usedDxr)
        {
            activeBackend.UploadScene(d3d, ctx, scene, scene.GeometryChanged);
        }
        else
        {
            try
            {
                activeBackend.UploadScene(d3d, ctx, scene, scene.GeometryChanged);
            }
            catch (Exception ex)
            {
                _dxrBackend.MarkFailed(ex.Message);
                if (!_d3d11Backend.EnsureReady(d3d))
                    return null;
                activeBackend = _d3d11Backend;
                uploadSw.Restart();
                activeBackend.UploadScene(d3d, ctx, scene, scene.GeometryChanged);
            }
        }
        uploadSw.Stop();

        if (!Matrix4x4.Invert(cameraMatrix, out var invCam))
            invCam = Matrix4x4.Identity;

        Matrix4x4 prevCam;
        if (cyclesParams.PrevCameraMatrixOverride.HasValue)
        {
            prevCam = cyclesParams.PrevCameraMatrixOverride.Value;
        }
        else
        {
            if (!_hasLastCamera)
            {
                _cachedPrevCameraMatrix = cameraMatrix;
                _lastCameraMatrix = cameraMatrix;
                _lastFrameIndex = cyclesParams.FrameIndex;
                _hasLastCamera = true;
            }
            else if (cyclesParams.FrameIndex != _lastFrameIndex)
            {
                _cachedPrevCameraMatrix = (Math.Abs(cyclesParams.FrameIndex - _lastFrameIndex) <= 3)
                    ? _lastCameraMatrix
                    : cameraMatrix;
                _lastCameraMatrix = cameraMatrix;
                _lastFrameIndex = cyclesParams.FrameIndex;
            }
            else
            {
                _lastCameraMatrix = cameraMatrix;
            }
            prevCam = _cachedPrevCameraMatrix;
        }

        if (!cyclesParams.EnableMotionBlur || cyclesParams.MotionBlurShutter <= 0.001f ||
            !Matrix4x4.Invert(prevCam, out var prevInvCam))
        {
            prevInvCam = invCam;
        }

        float mbShutter = cyclesParams.EnableMotionBlur ? Math.Clamp(cyclesParams.MotionBlurShutter, 0f, 1f) : 0f;
        float dofAnisoRatio = Math.Clamp(dofParams.AnamorphicRatio > 0f ? dofParams.AnamorphicRatio : 1f, 0.25f, 4.0f);

        bool showSkybox = env.OverrideEnvironmentMap ? env.ShowSkybox : settings.ShowSkybox;
        float skyboxBlur = env.OverrideEnvironmentMap ? env.SkyboxBlur : (float)settings.SkyboxBlur;
        float iblInt = env.OverrideIblAndAmbient ? env.IblIntensity : (float)settings.IblIntensity;
        float ambInt = env.OverrideIblAndAmbient ? env.AmbientIntensity : (float)settings.AmbientIntensity;
        Vector3 skyCol = env.OverrideIblAndAmbient ? env.SkyColorLinear : new Vector3(
            plan.Header.SkyColorAndGroundMix.X,
            plan.Header.SkyColorAndGroundMix.Y,
            plan.Header.SkyColorAndGroundMix.Z);

        float dofAperture = dofParams.Enabled
            ? Math.Clamp(dofParams.MaxBlur * (1f / MathF.Max(1f, dofParams.Aperture)) * 1.4f, 0f, 80f)
            : 0f;

        int totalSamples = cyclesParams.ActiveSampleCount;
        int maxBounces = Math.Clamp(cyclesParams.MaxBounces, 1, 12);
        int batchSize = (traceW * traceH > 1920 * 1080) ? 2 : 4;
        int groupsX = (traceW + 7) / 8;
        int groupsY = (traceH + 7) / 8;

        float effPerspDist = DepthSortRenderer.ResolvePerspectiveDistance(perspectiveDistance);
        float invFovScale = 1000f / effPerspDist;
        float effHalfW = screenWidth * 0.5f * invFovScale;
        float effHalfH = screenHeight * 0.5f * invFovScale;

        bool fogFromEffect = atmosphere.Enabled && atmosphere.EnableFog && atmosphere.FogDensity > 0.0001f;
        bool fogFromGlobal = !atmosphere.EnableFog && settings.EnableFog && settings.FogDensity > 0.0001;
        bool wantFog = fogFromEffect || fogFromGlobal;
        Vector3 fogCol = fogFromEffect ? atmosphere.FogColor : new Vector3(0.50f, 0.62f, 0.78f);
        float fogDens = fogFromEffect ? atmosphere.FogDensity : (fogFromGlobal ? (float)settings.FogDensity : 0f);
        float fogStart = fogFromEffect ? atmosphere.FogStart : (float)settings.FogStart;
        float fogEnd = fogFromEffect ? atmosphere.FogEnd : MathF.Max((float)settings.FogStart + 50f, (float)settings.FogEnd);
        FogMode effFogMode = fogFromEffect ? atmosphere.FogMode : settings.FogMode;
        int effVolSteps = fogFromEffect && atmosphere.VolumetricStepCount > 0
            ? atmosphere.VolumetricStepCount
            : (int)settings.VolumetricFogQuality;
        float effVolInt = fogFromEffect ? atmosphere.VolumetricIntensity : 1.0f;
        float effVolMaxDist = fogFromEffect && atmosphere.VolumetricMaxDistance > 10f ? atmosphere.VolumetricMaxDistance : MathF.Max(fogEnd, 4000f);
        float effFogAniso = fogFromEffect ? atmosphere.FogAnisotropy : 0.65f;
        float effVolNoiseStr = fogFromEffect ? atmosphere.VolumetricNoiseStrength : 0.25f;
        float effVolNoiseScale = fogFromEffect && atmosphere.VolumetricNoiseScale > 1f ? atmosphere.VolumetricNoiseScale : 300f;
        float effVolNoiseOff = fogFromEffect ? atmosphere.VolumetricNoiseOffset : 0f;
        float effHeightStr = fogFromEffect ? atmosphere.HeightFogStrength : 0f;
        float effHeightBaseY = fogFromEffect ? atmosphere.HeightFogBaseY : 300f;
        float effHeightFalloff = fogFromEffect && atmosphere.HeightFogFalloff > 1f ? atmosphere.HeightFogFalloff : 400f;
        float effFogScatter = fogFromEffect ? atmosphere.FogScattering : 0.5f;
        float effFogBgBlend = fogFromEffect ? atmosphere.FogBackgroundBlend : 0.7f;

        var traceSw = Stopwatch.StartNew();
        var baseFrameCb = new CbCyclesFrame
        {
            InvCameraMatrix = invCam,
            CameraMatrix = cameraMatrix,
            CameraPosAndHalfW = new Vector4(
                plan.Header.CameraWorldPosAndPageSize.X,
                plan.Header.CameraWorldPosAndPageSize.Y,
                plan.Header.CameraWorldPosAndPageSize.Z,
                effHalfW),
            ScreenAndHalfH = new Vector4(traceW, traceH, effHalfH, MathF.Max(0f, cyclesParams.ClampIndirect)),
            SamplesThisPass = 0,
            MaxBounces = maxBounces,
            SampleOffset = 0,
            FrameSeed = cyclesParams.LockNoiseSeed ? 17 : unchecked((int)(cyclesParams.FrameIndex * 73856093L + 17)),
            TlasRootNode = scene.TlasRootNode,
            LightCount = scene.Lights.Length,
            TotalSamples = totalSamples,
            UseSimpleLight = plan.Header.UseSimpleLight,
            EnvParams0 = new Vector4(
                plan.Header.CamBasisX.W,
                plan.Header.CamBasisY.W,
                plan.Header.EnvParams.X,
                plan.Header.CamBasisZ.W),
            EnvParams1 = new Vector4(iblInt, ambInt, showSkybox ? 1f : 0f, skyboxBlur),
            SkyColorAndRefl = new Vector4(skyCol, plan.Header.EnvParams.Y),
            AmbientColorAndDefaultRough = new Vector4(
                plan.Header.AmbientColor.X,
                plan.Header.AmbientColor.Y,
                plan.Header.AmbientColor.Z,
                defaultRoughness),
            DofParams = new Vector4(dofParams.Enabled ? 1f : 0f, dofParams.FocusDistance, dofAperture, hasEnvCdf ? 1f : 0f),
            FogParams0 = wantFog
                ? new Vector4(fogCol, fogDens)
                : Vector4.Zero,
            FogParams1 = new Vector4(fogStart, fogEnd, effHeightStr, effHeightBaseY),
            FogParams2 = new Vector4((float)effFogMode, effHeightFalloff, effFogScatter, effFogBgBlend),
            MaxDiffuseBounces = Math.Clamp(cyclesParams.MaxDiffuseBounces, 0, 12),
            MaxGlossyBounces = Math.Clamp(cyclesParams.MaxGlossyBounces, 0, 12),
            MaxTransmissionBounces = Math.Clamp(cyclesParams.MaxTransmissionBounces, 0, 16),
            MaxTransparentBounces = Math.Clamp(cyclesParams.MaxTransparentBounces <= 0 ? 32 : cyclesParams.MaxTransparentBounces, 1, 128),
            FilterGlossy = Math.Clamp(cyclesParams.FilterGlossy, 0f, 10f),
            NoiseThreshold = cyclesParams.EnableDenoise
                ? Math.Clamp(cyclesParams.NoiseThreshold, 0f, 0.25f)
                : Math.Clamp(cyclesParams.NoiseThreshold * 0.5f, 0f, 0.25f),
            TransparentGlass = cyclesParams.TransparentGlass ? 1f : 0f,
            TotalEmissivePower = scene.TotalEmissivePower,
            EmissiveTriCount = scene.EmissiveTriCount,
            MinAdaptiveSamples = cyclesParams.EnableDenoise
                ? Math.Min(Math.Max(8, totalSamples / 4), 16)
                : Math.Min(Math.Max(12, totalSamples / 4), 32),
            VolStepCount = Math.Clamp(effVolSteps > 0 ? effVolSteps : 32, 8, 64),
            _padExtra = 0,
            VolParams0 = new Vector4(
                effVolInt,
                effVolMaxDist,
                effFogAniso,
                effVolNoiseStr),
            VolParams1 = new Vector4(
                effVolNoiseScale,
                effVolNoiseOff,
                0f,
                0f),
            PrevInvCameraMatrix = prevInvCam,
            DofBokehParams = new Vector4(
                Math.Clamp(dofParams.ApertureBlades, 0, 12),
                dofParams.ApertureRotation * (MathF.PI / 180f),
                dofAnisoRatio,
                mbShutter),
        };

        var traceInputs = new CyclesTraceDispatchInputs
        {
            Scene = scene,
            EnvSrv = envSrv,
            EnvSampler = envSampler,
            EnvImportance = _envImportance,
            Atlas = _atlas,
            TraceWidth = traceW,
            TraceHeight = traceH,
            TotalSamples = totalSamples,
            BatchSize = batchSize,
            AccumUav = _accumUav!,
            AlbedoUav = _albedoUav!,
            NormalDepthUav = _normalDepthUav!,
            StatsUav = _statsUav!,
            AccumTex = _accumTex!,
            AlbedoTex = _albedoTex!,
            NormalDepthTex = _normalDepthTex!,
            StatsTex = _statsTex!,
            GeometryChanged = activeBackend.LastGeometryUploaded,
        };
        if (ReferenceEquals(activeBackend, _dxrBackend))
        {
            try
            {
                activeBackend.TraceSamples(d3d, ctx, in traceInputs, in baseFrameCb);
            }
            catch (Exception ex)
            {
                _dxrBackend.MarkFailed(ex.Message);
                if (!_d3d11Backend.EnsureReady(d3d))
                    return null;
                activeBackend = _d3d11Backend;
                uploadSw.Restart();
                activeBackend.UploadScene(d3d, ctx, scene, scene.GeometryChanged);
                uploadSw.Stop();
                traceSw.Restart();
                activeBackend.TraceSamples(d3d, ctx, in traceInputs, in baseFrameCb);
            }
        }
        else
        {
            activeBackend.TraceSamples(d3d, ctx, in traceInputs, in baseFrameCb);
        }
        traceSw.Stop();

        var denoiseSw = Stopwatch.StartNew();
        bool doDenoise = cyclesParams.EnableDenoise && _csDenoiseInit != null && _csDenoiseStep != null && _pingAUav != null && _pingBUav != null && _varPingAUav != null && _varPingBUav != null;
        ID3D11ShaderResourceView? resolvedSourcePing = null;
        bool usedOidn = false;

        if (doDenoise)
        {
            bool allowOidn = cyclesParams.DenoiserMode == CyclesDenoiserMode.OidnAuto
                || (cyclesParams.DenoiserMode == CyclesDenoiserMode.OidnExportOnly && cyclesParams.IsExporting);

            if (allowOidn && _oidn.TryDenoise(
                d3d, ctx, traceW, traceH,
                _accumTex!, _statsTex!, _albedoTex!, _normalDepthTex!, _pingATex!,
                cyclesParams.OidnDllPath))
            {
                usedOidn = true;
                resolvedSourcePing = _pingASrv;
                OidnBridge.LastRuntimeStatus = $"直近の実行: Intel OIDN ({_oidn.ActiveDeviceName}) で稼働中";
            }
            else
            {
                OidnBridge.LastRuntimeStatus = allowOidn
                    ? (string.IsNullOrEmpty(_oidn.LastError)
                        ? "直近の実行: GPU SVGF (OIDN未検出)"
                        : $"直近の実行: GPU SVGF (OIDNフォールバック: {_oidn.LastError})")
                    : $"直近の実行: GPU SVGF (モード={cyclesParams.DenoiserMode})";

                ctx.CSSetConstantBuffer(0, _cbDenoise);
                ctx.CSSetSamplers(0, new[] { _samplerLinearClamp! });

                // Pass Init: Demodulate, normalize & initialize variance -> PingA + VarPingA
                var initCb = new CbCyclesDenoise
                {
                    Width = traceW,
                    Height = traceH,
                    StepSize = 1,
                    PassIndex = 0,
                    SigmaNormal = 64f,
                    SigmaDepth = 3.0f,
                    SigmaColor = 2.0f,
                    DenoiseStrength = cyclesParams.DenoiseStrength,
                    OutWidth = outWidth,
                    OutHeight = outHeight,
                    Mode = 0,
                    TotalSamplesInv = 1f / Math.Max(1, totalSamples),
                };
                ctx.UpdateSubresource(in initCb, _cbDenoise);
                ctx.CSSetShader(_csDenoiseInit);
                ctx.CSSetShaderResources(0, new[] { _accumSrv!, _albedoSrv!, _normalDepthSrv!, _accumSrv!, _statsSrv! });
                ctx.CSSetUnorderedAccessViews(0, new ID3D11UnorderedAccessView[] { _pingAUav!, null!, _varPingAUav! });
                ctx.Dispatch(groupsX, groupsY, 1);
                ClearComputeBindings(ctx);

                // 5 SVGF Variance-Guided A-Trous passes: step sizes 1, 2, 4, 8, 16
                ctx.CSSetShader(_csDenoiseStep);
                ctx.CSSetConstantBuffer(0, _cbDenoise);
                ID3D11ShaderResourceView? readPing = _pingASrv;
                ID3D11UnorderedAccessView? writePing = _pingBUav;
                ID3D11ShaderResourceView? readVar = _varPingASrv;
                ID3D11UnorderedAccessView? writeVar = _varPingBUav;
                for (int p = 0; p < 5; p++)
                {
                    var stepCb = initCb;
                    stepCb.PassIndex = p;
                    stepCb.StepSize = 1 << p;
                    stepCb.Mode = 1;
                    stepCb.SigmaColor = 2.0f * MathF.Pow(0.75f, p);
                    ctx.UpdateSubresource(in stepCb, _cbDenoise);

                    ctx.CSSetShaderResources(0, new[] { _accumSrv!, _albedoSrv!, _normalDepthSrv!, readPing!, _statsSrv!, readVar! });
                    ctx.CSSetUnorderedAccessViews(0, new ID3D11UnorderedAccessView[] { writePing!, null!, writeVar! });
                    ctx.Dispatch(groupsX, groupsY, 1);
                    ClearComputeBindings(ctx);

                    resolvedSourcePing = (writePing == _pingBUav) ? _pingBSrv : _pingASrv;
                    bool wroteB = (writePing == _pingBUav);
                    (readPing, writePing) = wroteB ? (_pingBSrv, _pingAUav) : (_pingASrv, _pingBUav);
                    (readVar, writeVar) = wroteB ? (_varPingBSrv, _varPingAUav) : (_varPingASrv, _varPingBUav);
                }
            }
        }

        // Optional motion-reprojected temporal stabilization before Resolve
        float tempBlend = Math.Clamp(cyclesParams.TemporalStabilize, 0f, 0.90f);
        if (doDenoise && tempBlend > 0.001f &&
            _csTemporalStabilize != null && _cbTemporal != null &&
            _histHdrTex != null && _histHdrSrv != null &&
            _histNormalDepthTex != null && _histNormalDepthSrv != null &&
            _tempOutTex != null && _tempOutUav != null && _tempOutSrv != null &&
            resolvedSourcePing != null)
        {
            bool validHistory = _hasTemporalHistory
                && cyclesParams.FrameIndex == _lastTemporalFrame + 1
                && _lastTemporalWasOidn == usedOidn;

            var tempCb = new CbCyclesTemporal
            {
                InvCameraMatrix = invCam,
                PrevCameraMatrix = validHistory ? _lastTemporalCamera : cameraMatrix,
                ScreenAndHalf = new Vector4(traceW, traceH, effHalfW, effHalfH),
                TempParams = new Vector4(tempBlend, validHistory ? 1f : 0f, usedOidn ? 1f : 0f, 0f),
                PrevHalf = validHistory ? new Vector4(_lastTemporalHalf.X, _lastTemporalHalf.Y, 0f, 0f) : new Vector4(effHalfW, effHalfH, 0f, 0f),
            };
            ctx.UpdateSubresource(in tempCb, _cbTemporal);
            ctx.CSSetShader(_csTemporalStabilize);
            ctx.CSSetConstantBuffer(0, _cbTemporal);
            ctx.CSSetSamplers(0, new[] { _samplerLinearClamp! });
            ctx.CSSetShaderResources(0, new[] { resolvedSourcePing, _histHdrSrv, _normalDepthSrv!, _histNormalDepthSrv });
            ctx.CSSetUnorderedAccessViews(0, new ID3D11UnorderedAccessView[] { _tempOutUav });
            ctx.Dispatch(groupsX, groupsY, 1);
            ClearComputeBindings(ctx);

            ctx.CopyResource(_histHdrTex, _tempOutTex);
            ctx.CopyResource(_histNormalDepthTex, _normalDepthTex!);
            _hasTemporalHistory = true;
            _lastTemporalFrame = cyclesParams.FrameIndex;
            _lastTemporalWasOidn = usedOidn;
            _lastTemporalCamera = cameraMatrix;
            _lastTemporalHalf = new Vector2(effHalfW, effHalfH);

            resolvedSourcePing = _tempOutSrv;
        }
        else if (tempBlend <= 0.001f || !doDenoise)
        {
            _hasTemporalHistory = false;
        }

        // Resolve pass: Remodulate albedo & upscale to output HDR target (Mode 4 = OIDN direct premul HDR)
        if (!doDenoise)
        {
            OidnBridge.LastRuntimeStatus = "直近の実行: デノイズOFF";
        }
        var resolveCb = new CbCyclesDenoise
        {
            Width = traceW,
            Height = traceH,
            StepSize = 1,
            PassIndex = 0,
            SigmaNormal = 64f,
            SigmaDepth = 3.0f,
            SigmaColor = 0.75f,
            DenoiseStrength = cyclesParams.DenoiseStrength,
            OutWidth = outWidth,
            OutHeight = outHeight,
            Mode = !doDenoise ? 3 : (usedOidn ? 4 : 2),
            TotalSamplesInv = 1f / Math.Max(1, totalSamples),
        };
        ctx.UpdateSubresource(in resolveCb, _cbDenoise);
        ctx.CSSetShader(_csResolve);
        ctx.CSSetConstantBuffer(0, _cbDenoise);
        ctx.CSSetSamplers(0, new[] { _samplerLinearClamp! });
        ctx.CSSetShaderResources(0, new[]
        {
            _accumSrv!,
            _albedoSrv!,
            _normalDepthSrv!,
            resolvedSourcePing ?? _accumSrv!,
            _statsSrv!,
        });
        ctx.CSSetUnorderedAccessViews(0, new ID3D11UnorderedAccessView[] { null!, _outHdrUav });
        ctx.Dispatch((outWidth + 7) / 8, (outHeight + 7) / 8, 1);

        ClearComputeBindings(ctx);
        denoiseSw.Stop();
        totalSw.Stop();

        var perf = new CyclesPerfStats(
            activeBackend.BackendName,
            traceW,
            traceH,
            totalSamples,
            scene.TotalTriCount,
            scene.Lights.Length,
            activeBackend.LastGeometryUploaded,
            collectSw.Elapsed.TotalMilliseconds,
            uploadSw.Elapsed.TotalMilliseconds,
            traceSw.Elapsed.TotalMilliseconds,
            denoiseSw.Elapsed.TotalMilliseconds,
            totalSw.Elapsed.TotalMilliseconds);
        LastPerfStats = perf;
        OidnBridge.LastPerfLine = perf.ToSummaryString();

        return _outHdrSrv;
    }

    private static void ClearComputeBindings(ID3D11DeviceContext ctx)
        => D3D11CyclesTraceBackend.ClearComputeBindings(ctx);

    private void EnsurePipeline(ID3D11Device device)
    {
        if (_csResolve != null && _devicePtr == device.NativePointer)
            return;

        ReleasePipeline();
        _devicePtr = device.NativePointer;

        ShaderBytecodeCache.PrecompileBatch(
            new ShaderCompileSpec("Cycles_CS_DenoiseInit", CyclesShaderCode.DenoiseAndResolveHlsl, "CS_CyclesDenoiseInit", "cs_5_0", "cycles_dn"),
            new ShaderCompileSpec("Cycles_CS_DenoiseStep", CyclesShaderCode.DenoiseAndResolveHlsl, "CS_CyclesDenoiseStep", "cs_5_0", "cycles_dn"),
            new ShaderCompileSpec("Cycles_CS_TemporalStabilize_v1", CyclesShaderCode.TemporalStabilizeHlsl, "CS_CyclesTemporalStabilize", "cs_5_0", "cycles_temp"),
            new ShaderCompileSpec("Cycles_CS_Resolve", CyclesShaderCode.DenoiseAndResolveHlsl, "CS_CyclesResolve", "cs_5_0", "cycles_dn"));

        var dnInitBytes = ShaderBytecodeCache.GetOrCompile("Cycles_CS_DenoiseInit", CyclesShaderCode.DenoiseAndResolveHlsl, "CS_CyclesDenoiseInit", "cs_5_0", "cycles_dn");
        var dnStepBytes = ShaderBytecodeCache.GetOrCompile("Cycles_CS_DenoiseStep", CyclesShaderCode.DenoiseAndResolveHlsl, "CS_CyclesDenoiseStep", "cs_5_0", "cycles_dn");
        var tempBytes = ShaderBytecodeCache.GetOrCompile("Cycles_CS_TemporalStabilize_v1", CyclesShaderCode.TemporalStabilizeHlsl, "CS_CyclesTemporalStabilize", "cs_5_0", "cycles_temp");
        var resBytes = ShaderBytecodeCache.GetOrCompile("Cycles_CS_Resolve", CyclesShaderCode.DenoiseAndResolveHlsl, "CS_CyclesResolve", "cs_5_0", "cycles_dn");

        if (dnInitBytes != null) _csDenoiseInit = device.CreateComputeShader(dnInitBytes);
        if (dnStepBytes != null) _csDenoiseStep = device.CreateComputeShader(dnStepBytes);
        if (tempBytes != null) _csTemporalStabilize = device.CreateComputeShader(tempBytes);
        if (resBytes != null) _csResolve = device.CreateComputeShader(resBytes);

        _cbDenoise = device.CreateBuffer(new BufferDescription(Marshal.SizeOf<CbCyclesDenoise>(), BindFlags.ConstantBuffer));
        _cbTemporal = device.CreateBuffer(new BufferDescription(Marshal.SizeOf<CbCyclesTemporal>(), BindFlags.ConstantBuffer));

        _samplerLinearClamp = device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            MaxLOD = float.MaxValue,
        });
    }

    private void EnsureTargets(ID3D11Device device, int traceW, int traceH, int outW, int outH)
    {
        if (_accumTex == null || _traceW != traceW || _traceH != traceH)
        {
            ReleaseTraceTargets();
            _traceW = traceW;
            _traceH = traceH;

            CreateUavTex(device, traceW, traceH, Format.R32G32B32A32_Float, out _accumTex, out _accumUav, out _accumSrv);
            CreateUavTex(device, traceW, traceH, Format.R16G16B16A16_Float, out _albedoTex, out _albedoUav, out _albedoSrv);
            CreateUavTex(device, traceW, traceH, Format.R16G16B16A16_Float, out _normalDepthTex, out _normalDepthUav, out _normalDepthSrv);
            CreateUavTex(device, traceW, traceH, Format.R32G32B32A32_Float, out _statsTex, out _statsUav, out _statsSrv);
            CreateUavTex(device, traceW, traceH, Format.R16G16B16A16_Float, out _pingATex, out _pingAUav, out _pingASrv);
            CreateUavTex(device, traceW, traceH, Format.R16G16B16A16_Float, out _pingBTex, out _pingBUav, out _pingBSrv);
            CreateUavTex(device, traceW, traceH, Format.R16_Float, out _varPingATex, out _varPingAUav, out _varPingASrv);
            CreateUavTex(device, traceW, traceH, Format.R16_Float, out _varPingBTex, out _varPingBUav, out _varPingBSrv);
            CreateUavTex(device, traceW, traceH, Format.R16G16B16A16_Float, out _tempOutTex, out _tempOutUav, out _tempOutSrv);

            var histDesc = new Texture2DDescription
            {
                Width = traceW,
                Height = traceH,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.R16G16B16A16_Float,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource,
            };
            _histHdrTex = device.CreateTexture2D(histDesc);
            _histHdrSrv = device.CreateShaderResourceView(_histHdrTex);
            _histNormalDepthTex = device.CreateTexture2D(histDesc);
            _histNormalDepthSrv = device.CreateShaderResourceView(_histNormalDepthTex);
            _hasTemporalHistory = false;
        }

        if (_outHdrTex == null || _outW != outW || _outH != outH)
        {
            ReleaseOutputTarget();
            _outW = outW;
            _outH = outH;
            CreateUavTex(device, outW, outH, Format.R16G16B16A16_Float, out _outHdrTex, out _outHdrUav, out _outHdrSrv);
        }
    }

    private static void CreateUavTex(
        ID3D11Device device,
        int w,
        int h,
        Format fmt,
        out ID3D11Texture2D tex,
        out ID3D11UnorderedAccessView uav,
        out ID3D11ShaderResourceView srv)
    {
        tex = device.CreateTexture2D(new Texture2DDescription
        {
            Width = w,
            Height = h,
            MipLevels = 1,
            ArraySize = 1,
            Format = fmt,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.UnorderedAccess | BindFlags.ShaderResource,
        });
        uav = device.CreateUnorderedAccessView(tex);
        srv = device.CreateShaderResourceView(tex);
    }

    private void ReleaseTraceTargets()
    {
        _accumUav?.Dispose(); _accumUav = null;
        _accumSrv?.Dispose(); _accumSrv = null;
        _accumTex?.Dispose(); _accumTex = null;

        _albedoUav?.Dispose(); _albedoUav = null;
        _albedoSrv?.Dispose(); _albedoSrv = null;
        _albedoTex?.Dispose(); _albedoTex = null;

        _normalDepthUav?.Dispose(); _normalDepthUav = null;
        _normalDepthSrv?.Dispose(); _normalDepthSrv = null;
        _normalDepthTex?.Dispose(); _normalDepthTex = null;

        _statsUav?.Dispose(); _statsUav = null;
        _statsSrv?.Dispose(); _statsSrv = null;
        _statsTex?.Dispose(); _statsTex = null;

        _pingAUav?.Dispose(); _pingAUav = null;
        _pingASrv?.Dispose(); _pingASrv = null;
        _pingATex?.Dispose(); _pingATex = null;

        _pingBUav?.Dispose(); _pingBUav = null;
        _pingBSrv?.Dispose(); _pingBSrv = null;
        _pingBTex?.Dispose(); _pingBTex = null;

        _varPingAUav?.Dispose(); _varPingAUav = null;
        _varPingASrv?.Dispose(); _varPingASrv = null;
        _varPingATex?.Dispose(); _varPingATex = null;

        _varPingBUav?.Dispose(); _varPingBUav = null;
        _varPingBSrv?.Dispose(); _varPingBSrv = null;
        _varPingBTex?.Dispose(); _varPingBTex = null;

        _histHdrSrv?.Dispose(); _histHdrSrv = null;
        _histHdrTex?.Dispose(); _histHdrTex = null;
        _histNormalDepthSrv?.Dispose(); _histNormalDepthSrv = null;
        _histNormalDepthTex?.Dispose(); _histNormalDepthTex = null;
        _tempOutUav?.Dispose(); _tempOutUav = null;
        _tempOutSrv?.Dispose(); _tempOutSrv = null;
        _tempOutTex?.Dispose(); _tempOutTex = null;
        _hasTemporalHistory = false;
    }

    private void ReleaseOutputTarget()
    {
        _outHdrUav?.Dispose(); _outHdrUav = null;
        _outHdrSrv?.Dispose(); _outHdrSrv = null;
        _outHdrTex?.Dispose(); _outHdrTex = null;
    }

    private void ReleasePipeline()
    {
        ReleaseTraceTargets();
        ReleaseOutputTarget();
        _csDenoiseInit?.Dispose(); _csDenoiseInit = null;
        _csDenoiseStep?.Dispose(); _csDenoiseStep = null;
        _csTemporalStabilize?.Dispose(); _csTemporalStabilize = null;
        _csResolve?.Dispose(); _csResolve = null;
        _cbDenoise?.Dispose(); _cbDenoise = null;
        _cbTemporal?.Dispose(); _cbTemporal = null;
        _samplerLinearClamp?.Dispose(); _samplerLinearClamp = null;
        _devicePtr = IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleasePipeline();
        _dxrBackend.Dispose();
        _d3d11Backend.Dispose();
        _atlas.Dispose();
        _collector.Dispose();
        _envImportance.Dispose();
        _oidn.Dispose();
    }
}
