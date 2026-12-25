using System;
using Vortice.Direct3D11;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Cycles;

/// <summary>
/// Cycles GPU レンダリングのステージ別所要時間・統計情報（設定画面およびログ診断用）。
/// </summary>
public readonly record struct CyclesPerfStats(
    string BackendName,
    int TraceWidth,
    int TraceHeight,
    int Samples,
    int TriCount,
    int LightCount,
    bool GeometryUploaded,
    double CollectMs,
    double UploadMs,
    double TraceMs,
    double DenoiseMs,
    double TotalMs)
{
    public string ToSummaryString() =>
        $"{BackendName} | {TraceWidth}x{TraceHeight} {Samples}spp | {TriCount:N0} tris, {LightCount} lights | Total {TotalMs:F0}ms (Collect {CollectMs:F0} / Upload {UploadMs:F0} / Trace {TraceMs:F0} / Denoise {DenoiseMs:F0})";
}

internal readonly struct CyclesTraceDispatchInputs
{
    public required CyclesSceneData Scene { get; init; }
    public required ID3D11ShaderResourceView? EnvSrv { get; init; }
    public required ID3D11SamplerState? EnvSampler { get; init; }
    public required CyclesEnvImportanceMap EnvImportance { get; init; }
    public required CyclesTextureAtlas Atlas { get; init; }
    public required int TraceWidth { get; init; }
    public required int TraceHeight { get; init; }
    public required int TotalSamples { get; init; }
    public required int BatchSize { get; init; }
    public required ID3D11UnorderedAccessView AccumUav { get; init; }
    public required ID3D11UnorderedAccessView AlbedoUav { get; init; }
    public required ID3D11UnorderedAccessView NormalDepthUav { get; init; }
    public required ID3D11UnorderedAccessView StatsUav { get; init; }
    public required ID3D11Texture2D AccumTex { get; init; }
    public required ID3D11Texture2D AlbedoTex { get; init; }
    public required ID3D11Texture2D NormalDepthTex { get; init; }
    public required ID3D11Texture2D StatsTex { get; init; }
    public required bool GeometryChanged { get; init; }
}

/// <summary>
/// パストレーシング実行バックエンドの抽象化（Phase 9A: D3D11 Compute / Phase 9B: D3D12 DXR 1.1 差替境界）。
/// </summary>
internal interface ICyclesTraceBackend : IDisposable
{
    string BackendName { get; }
    bool LastGeometryUploaded { get; }
    bool EnsureReady(ID3D11Device d3d);
    void UploadScene(ID3D11Device d3d, ID3D11DeviceContext ctx, CyclesSceneData scene, bool geometryChanged);
    void TraceSamples(ID3D11Device d3d, ID3D11DeviceContext ctx, in CyclesTraceDispatchInputs inputs, in CbCyclesFrame baseFrameCb);
}
