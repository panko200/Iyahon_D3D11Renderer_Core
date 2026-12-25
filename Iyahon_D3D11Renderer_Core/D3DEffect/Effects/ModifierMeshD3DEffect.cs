using System;
using System.Numerics;
using Iyahon_D3D11Renderer_Core.D3DEffect.MeshDeform;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modeling;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modifiers;
using Vortice.Direct3D11;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.Effects;

/// <summary>
/// 2Dレイヤーに対して D3Dモディファイア（＋D3Dメッシュ変形）を適用して描画するメッシュエフェクト。
/// </summary>
public sealed class ModifierMeshD3DEffect
    : IOitCapableD3DEffect, ILatticeDeformableD3DEffect, IModifierDeformableD3DEffect, IEffectLocalBoundsProvider
{
    public string Name => "モディファイアメッシュ";
    public string Category => "3Dオブジェクト";

    public Lattice3DData? Lattice { get; set; }
    public string? ModifierStackJson { get; set; }
    public float LightIntensity { get; set; } = 0.5f;

    private readonly D3DEffectMeshRenderer _meshRenderer = new();
    private string _lastCheckedJson = string.Empty;
    private bool _lastHasMods;

    public bool TryGetDeformedLocalBounds(out Vector3 min, out Vector3 max)
    {
        if (_meshRenderer.HasLastLocalBounds)
        {
            min = _meshRenderer.LastLocalBoundsMin;
            max = _meshRenderer.LastLocalBoundsMax;
            return true;
        }
        min = new Vector3(-0.5f, -0.5f, -1f);
        max = new Vector3(0.5f, 0.5f, 1f);
        return false;
    }

    public void Initialize(ID3D11Device device, ID3D11DeviceContext ctx)
    {
    }

    public void Render(
        ID3D11DeviceContext ctx,
        ID3D11Device device,
        ID3D11ShaderResourceView inputSrv,
        D3DRenderContext renderContext)
    {
        float texW = MathF.Max(1f, renderContext.TextureWidth);
        float texH = MathF.Max(1f, renderContext.TextureHeight);
        bool hasMods = D3DEffectMeshRenderer.HasEnabledModifiersCached(
            ModifierStackJson, ref _lastCheckedJson, ref _lastHasMods);

        Vector3 mirrorOrigin = hasMods
            ? D3DEffectMeshRenderer.ComputeEffectMirrorOrigin(texW, texH, 0f, renderContext.BoundsCenter, renderContext.CenterPoint3D)
            : Vector3.Zero;

        string opKey;
        if (hasMods)
            opKey = $"{ModifierStackJson}:{mirrorOrigin.X:G5},{mirrorOrigin.Y:G5},{mirrorOrigin.Z:G5}";
        else if (Lattice is { } lat && Lattice3DSolver.HasAnyNonZeroOffset(in lat))
            opKey = "L:" + D3DEffectMeshRenderer.BuildLatticeCacheKey(in lat);
        else
            opKey = "Q";

        string cacheKey = $"2D:{(int)texW}x{(int)texH}:{opKey}";
        if (!_meshRenderer.IsMeshCached(cacheKey))
        {
            var baseMesh = D3DEffectMeshRenderer.BuildQuad2DMesh(texW, texH, 24);
            EditableMesh evaluated;
            if (hasMods && MeshModifierStack.TryDeserialize(ModifierStackJson, out var stack))
            {
                MeshModifierStack.ApplyMirrorOrigin(stack, mirrorOrigin);
                evaluated = MeshModifierEvaluator.Evaluate(baseMesh, stack);
            }
            else if (Lattice is { } latVal && Lattice3DSolver.HasAnyNonZeroOffset(in latVal))
            {
                D3DEffectMeshRenderer.ApplyLatticeToEditableMesh(baseMesh, in latVal);
                evaluated = baseMesh;
            }
            else
            {
                evaluated = baseMesh;
            }

            _meshRenderer.UpdateFromEditableMesh(device, ctx, evaluated, texW, texH, cacheKey);
        }

        _meshRenderer.DrawAll(
            ctx, inputSrv, renderContext,
            renderContext.AlphaThreshold, LightIntensity, 0f, Vector4.One);
    }

    public void Dispose()
    {
        _meshRenderer.Dispose();
    }
}
