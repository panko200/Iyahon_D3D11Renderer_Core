using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using System.Numerics;
using System.Threading.Tasks;
using Iyahon_D3D11Renderer_Core.D3DEffect.MeshDeform;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modifiers;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.ItemEditor.CustomVisibilityAttributes;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.Effects;

/// <summary>
/// 3Dモデル・3D図形・2Dレイヤーに対して Z軸対応の3Dラティス自由変形（FFD）を行う映像エフェクト。
/// </summary>
[VideoEffect("D3Dメッシュ変形", new[] { "D3D" }, new[] { "3D", "D3D", "メッシュ変形", "Lattice", "ラティス", "FFD", "自由変形", "Z軸" })]
public class D3DMeshDeformVideoEffect : VideoEffectBase, ID3DVideoEffect
{
    public override string Label => $"D3Dメッシュ変形 ({CountX}×{CountY}×{CountZ})";

    public string D3DEffectId => typeof(MeshDeformD3DEffect).FullName ?? "";

    private int countX = 2;
    private int countY = 2;
    private int countZ = 2;
    private D3DLatticeInterpolation interpolation = D3DLatticeInterpolation.CatmullRom;
    private int subdivide2D = 24;
    private bool autoSubdivide3D = true;
    private int subdivide3D;
    private bool showCageInViewport = true;
    private ImmutableList<D3DMeshDeformPoint> points = CreateDefaultGrid(8);
    private (int cx, int cy, int cz) editStartCounts = (2, 2, 2);

    [Display(GroupName = "格子分割", Name = "横 (X)", Description = "X方向の制御点数 (2〜6) です。", Order = 10)]
    [TextBoxSlider("F0", "点", 2, 6)]
    [Range(2, 6)]
    public int CountX
    {
        get => countX;
        set
        {
            if (Set(ref countX, Math.Clamp(value, 2, 6)))
                OnPropertyChanged(nameof(Label));
        }
    }

    [Display(GroupName = "格子分割", Name = "縦 (Y)", Description = "Y方向の制御点数 (2〜6) です。", Order = 20)]
    [TextBoxSlider("F0", "点", 2, 6)]
    [Range(2, 6)]
    public int CountY
    {
        get => countY;
        set
        {
            if (Set(ref countY, Math.Clamp(value, 2, 6)))
                OnPropertyChanged(nameof(Label));
        }
    }

    [Display(GroupName = "格子分割", Name = "奥行 (Z)", Description = "Z方向の制御点数 (1〜6) です。1にすると平面格子になります。", Order = 30)]
    [TextBoxSlider("F0", "点", 1, 6)]
    [Range(1, 6)]
    public int CountZ
    {
        get => countZ;
        set
        {
            if (Set(ref countZ, Math.Clamp(value, 1, 6)))
                OnPropertyChanged(nameof(Label));
        }
    }

    [Display(GroupName = "変形設定", Name = "補間方式", Description = "制御点間の補間カーブ方式を選択します。", Order = 40)]
    [EnumComboBox]
    public D3DLatticeInterpolation Interpolation
    {
        get => interpolation;
        set => Set(ref interpolation, value);
    }

    [Display(GroupName = "変形設定", Name = "強度", Description = "全体の変形強度（%）です。0%で変形なし、100%で制御点位置どおりに変形します。", Order = 50)]
    [AnimationSlider("F1", "%", 0.0, 100.0)]
    public Animation Strength { get; } = new Animation(100.0, 0.0, 200.0);

    [Display(GroupName = "変形設定", Name = "2D分割精度", Description = "2Dレイヤーに適用した際のメッシュ分割数 (4〜64) です。", Order = 60)]
    [TextBoxSlider("F0", "分割", 8, 64)]
    [Range(4, 64)]
    public int Subdivide2D
    {
        get => subdivide2D;
        set => Set(ref subdivide2D, Math.Clamp(value, 4, 64));
    }

    [Display(GroupName = "変形設定", Name = "3D自動細分化", Description = "3D図形・モデルの粗い面を格子分割数に合わせて自動で細分化し、中間制御点でも滑らかに変形できるようにします。", Order = 65)]
    [ToggleSlider]
    public bool AutoSubdivide3D
    {
        get => autoSubdivide3D;
        set => Set(ref autoSubdivide3D, value);
    }

    [Display(GroupName = "変形設定", Name = "3D分割数", Description = "3D自動細分化の目標分割数 (0〜32) です。0のときは格子分割数に応じて自動決定します。", Order = 66)]
    [TextBoxSlider("F0", "分割", 0, 32)]
    [Range(0, 32)]
    [ShowPropertyEditorWhen(nameof(AutoSubdivide3D), true)]
    public int Subdivide3D
    {
        get => subdivide3D;
        set => Set(ref subdivide3D, Math.Clamp(value, 0, 32));
    }

    [Display(GroupName = "変形設定", Name = "ビューポート表示", Description = "3Dビューポート上にラティス格子と操作用ハンドルを表示します。", Order = 70)]
    [ToggleSlider]
    public bool ShowCageInViewport
    {
        get => showCageInViewport;
        set => Set(ref showCageInViewport, value);
    }

    [Display(GroupName = "3Dメッシュ変形", Description = "Zスライスごとの制御点編集とアニメーション設定を行います。", Order = 80)]
    [D3DMeshDeformEditor]
    public ImmutableList<D3DMeshDeformPoint> Points
    {
        get => points;
        set => Set(ref points, value ?? ImmutableList<D3DMeshDeformPoint>.Empty);
    }

    public D3DMeshDeformVideoEffect()
    {
    }

    private static ImmutableList<D3DMeshDeformPoint> CreateDefaultGrid(int count)
    {
        var list = new List<D3DMeshDeformPoint>(count);
        for (int i = 0; i < count; i++)
            list.Add(new D3DMeshDeformPoint());
        return ImmutableList.CreateRange(list);
    }

    public override void BeginEdit()
    {
        base.BeginEdit();
        editStartCounts = (countX, countY, countZ);
    }

    public override ValueTask EndEditAsync()
    {
        int newCx = Math.Clamp(countX, 2, 6);
        int newCy = Math.Clamp(countY, 2, 6);
        int newCz = Math.Clamp(countZ, 1, 6);
        if (points.Count != newCx * newCy * newCz ||
            editStartCounts != (newCx, newCy, newCz))
        {
            ResampleOrResizeGrid(editStartCounts.cx, editStartCounts.cy, editStartCounts.cz, newCx, newCy, newCz);
        }
        return base.EndEditAsync();
    }

    public void ApplyPreset(int cx, int cy, int cz)
    {
        int oldCx = Math.Clamp(countX, 2, 6);
        int oldCy = Math.Clamp(countY, 2, 6);
        int oldCz = Math.Clamp(countZ, 1, 6);
        int newCx = Math.Clamp(cx, 2, 6);
        int newCy = Math.Clamp(cy, 2, 6);
        int newCz = Math.Clamp(cz, 1, 6);

        CountX = newCx;
        CountY = newCy;
        CountZ = newCz;
        ResampleOrResizeGrid(oldCx, oldCy, oldCz, newCx, newCy, newCz);
    }

    private void ResampleOrResizeGrid(int oldCx, int oldCy, int oldCz, int newCx, int newCy, int newCz)
    {
        int oldExpected = oldCx * oldCy * Math.Max(1, oldCz);
        int newTotal = newCx * newCy * newCz;

        var nextList = new List<D3DMeshDeformPoint>(newTotal);
        if (points.Count == oldExpected && oldCx >= 2 && oldCy >= 2 && oldCz >= 1)
        {
            var oldOffsets = new Vector3[oldExpected];
            for (int i = 0; i < oldExpected; i++)
            {
                var pt = points[i];
                oldOffsets[i] = new Vector3(
                    pt.X.Values.Count > 0 ? (float)pt.X.Values[0].Value : 0f,
                    pt.Y.Values.Count > 0 ? (float)pt.Y.Values[0].Value : 0f,
                    pt.Z.Values.Count > 0 ? (float)pt.Z.Values[0].Value : 0f);
            }

            var resampled = Lattice3DSolver.ResampleOffsets(oldCx, oldCy, oldCz, oldOffsets, newCx, newCy, newCz);
            for (int i = 0; i < newTotal; i++)
            {
                var pt = new D3DMeshDeformPoint();
                pt.X.Values[0].Value = resampled[i].X;
                pt.Y.Values[0].Value = resampled[i].Y;
                pt.Z.Values[0].Value = resampled[i].Z;
                nextList.Add(pt);
            }
        }
        else
        {
            for (int i = 0; i < newTotal; i++)
                nextList.Add(i < points.Count ? points[i].Clone() : new D3DMeshDeformPoint());
        }

        Points = ImmutableList.CreateRange(nextList);
    }

    public Lattice3DData EvaluateLattice(long frame, long length, int fps)
    {
        int cx = Math.Clamp(countX, 2, 6);
        int cy = Math.Clamp(countY, 2, 6);
        int cz = Math.Clamp(countZ, 1, 6);
        int total = cx * cy * cz;
        var offsets = new Vector3[total];
        int copyCount = Math.Min(total, points.Count);
        for (int i = 0; i < copyCount; i++)
            offsets[i] = points[i].Evaluate(frame, length, fps);

        return new Lattice3DData
        {
            CountX = cx,
            CountY = cy,
            CountZ = cz,
            Interpolation = Interpolation,
            Strength = (float)(Strength.GetValue(frame, length, fps) * 0.01),
            OffsetsPct = offsets,
        };
    }

    public void AppendEvaluatedModifier(List<MeshModifierItem> dst, long frame, long length, int fps)
    {
        var data = EvaluateLattice(frame, length, fps);
        dst.Add(new MeshModifierItem
        {
            Type = MeshModifierType.Lattice,
            Name = "3Dメッシュ変形",
            Enabled = IsEnabled,
            Expanded = true,
            LatticeCountX = data.CountX,
            LatticeCountY = data.CountY,
            LatticeCountZ = data.CountZ,
            LatticeInterpolation = (int)data.Interpolation,
            LatticeStrength = data.Strength,
            LatticeAutoSubdivide = AutoSubdivide3D,
            LatticeSubdivideCount = Subdivide3D,
            LatticeOffsets = Lattice3DSolver.FlattenOffsets(data.OffsetsPct),
        });
    }

    public void ConfigureEffect(ID3DEffect effect, long frame, long length, int fps)
    {
        if (effect is MeshDeformD3DEffect meshDeform)
        {
            meshDeform.Lattice = EvaluateLattice(frame, length, fps);
            meshDeform.Subdivide = Math.Clamp(Subdivide2D, 4, 64);
        }
    }

    public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices)
        => new D3DPassthroughProcessor();

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        if (Strength != null)
            yield return Strength;
        if (points != null)
        {
            foreach (var pt in points)
            {
                if (pt != null)
                    yield return pt;
            }
        }
    }

    public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription)
        => Array.Empty<string>();
}
