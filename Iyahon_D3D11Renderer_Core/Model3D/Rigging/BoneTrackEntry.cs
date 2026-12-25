using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Numerics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.Rigging;

/// <summary>
/// 「D3D11 3Dモデル」の図形UI上でアニメーション可能なボーン1本分のポーズ項目。
/// </summary>
public sealed class BoneTrackEntry : Animatable
{
    public bool IsEnabled { get; set; } = true;

    public string BoneName { get; set; } = string.Empty;

    [Display(Name = "回転X", Description = "ボーンのX軸回転角度（度）。")]
    [AnimationSlider("F1", "°", -180, 180)]
    public Animation RotX { get; } = new Animation(0.0, -3600.0, 3600.0);

    [Display(Name = "回転Y", Description = "ボーンのY軸回転角度（度）。")]
    [AnimationSlider("F1", "°", -180, 180)]
    public Animation RotY { get; } = new Animation(0.0, -3600.0, 3600.0);

    [Display(Name = "回転Z", Description = "ボーンのZ軸回転角度（度）。")]
    [AnimationSlider("F1", "°", -180, 180)]
    public Animation RotZ { get; } = new Animation(0.0, -3600.0, 3600.0);

    [Display(Name = "移動X", Description = "ボーンのX軸移動量。")]
    [AnimationSlider("F2", "", -20, 20)]
    public Animation PosX { get; } = new Animation(0.0, -10000.0, 10000.0);

    [Display(Name = "移動Y", Description = "ボーンのY軸移動量。")]
    [AnimationSlider("F2", "", -20, 20)]
    public Animation PosY { get; } = new Animation(0.0, -10000.0, 10000.0);

    [Display(Name = "移動Z", Description = "ボーンのZ軸移動量。")]
    [AnimationSlider("F2", "", -20, 20)]
    public Animation PosZ { get; } = new Animation(0.0, -10000.0, 10000.0);

    public BoneTrackEntry() { }

    public BoneTrackEntry(string boneName, Vector3 posDelta, Vector3 rotDeg)
    {
        BoneName = boneName;
        RotX.Values[0].Value = rotDeg.X;
        RotY.Values[0].Value = rotDeg.Y;
        RotZ.Values[0].Value = rotDeg.Z;
        PosX.Values[0].Value = posDelta.X;
        PosY.Values[0].Value = posDelta.Y;
        PosZ.Values[0].Value = posDelta.Z;
    }

    public BoneTrackEntry Clone()
    {
        var copy = new BoneTrackEntry
        {
            IsEnabled = IsEnabled,
            BoneName = BoneName,
        };
        copy.RotX.CopyFrom(RotX);
        copy.RotY.CopyFrom(RotY);
        copy.RotZ.CopyFrom(RotZ);
        copy.PosX.CopyFrom(PosX);
        copy.PosY.CopyFrom(PosY);
        copy.PosZ.CopyFrom(PosZ);
        return copy;
    }

    internal BoneLocalTransform EvaluateLocalTransform(long frame, long length, int fps)
    {
        if (!IsEnabled || string.IsNullOrEmpty(BoneName))
            return BoneLocalTransform.Identity;

        long safeLen = Math.Max(1L, length);
        int safeFps = Math.Max(1, fps);
        static float SafeF(double v) => double.IsFinite(v) ? (float)v : 0f;

        var rotDeg = new Vector3(
            SafeF(RotX.GetValue(frame, safeLen, safeFps)),
            SafeF(RotY.GetValue(frame, safeLen, safeFps)),
            SafeF(RotZ.GetValue(frame, safeLen, safeFps)));
        var pos = new Vector3(
            SafeF(PosX.GetValue(frame, safeLen, safeFps)),
            SafeF(PosY.GetValue(frame, safeLen, safeFps)),
            SafeF(PosZ.GetValue(frame, safeLen, safeFps)));

        if (BlenderAxisContext.IsBlenderAxisActive)
        {
            pos = BlenderAxisMath.BlenderToModelLocal(pos);
            rotDeg = new Vector3(rotDeg.X, rotDeg.Z, -rotDeg.Y);
        }

        return BoneLocalTransform.FromPose(pos, EulerDegToQuat(rotDeg));
    }

    internal static Quaternion EulerDegToQuat(Vector3 deg)
    {
        const float d2r = MathF.PI / 180f;
        return Quaternion.Normalize(
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, deg.Z * d2r)
            * Quaternion.CreateFromAxisAngle(Vector3.UnitY, deg.Y * d2r)
            * Quaternion.CreateFromAxisAngle(Vector3.UnitX, deg.X * d2r));
    }

    internal static Vector3 QuatToEulerDeg(Quaternion q)
    {
        const float r2d = 180f / MathF.PI;
        if (q.LengthSquared() < 1e-8f) return Vector3.Zero;
        q = Quaternion.Normalize(q);
        float rx = MathF.Atan2(2f * (q.W * q.X + q.Y * q.Z), 1f - 2f * (q.X * q.X + q.Y * q.Y));
        float ry = MathF.Asin(Math.Clamp(2f * (q.W * q.Y - q.Z * q.X), -1f, 1f));
        float rz = MathF.Atan2(2f * (q.W * q.Z + q.X * q.Y), 1f - 2f * (q.Y * q.Y + q.Z * q.Z));
        return new Vector3(rx * r2d, ry * r2d, rz * r2d);
    }

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return RotX;
        yield return RotY;
        yield return RotZ;
        yield return PosX;
        yield return PosY;
        yield return PosZ;
    }
}
