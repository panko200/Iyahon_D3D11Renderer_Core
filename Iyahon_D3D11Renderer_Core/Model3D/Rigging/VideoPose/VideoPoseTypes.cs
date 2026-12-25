using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Numerics;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.Rigging.VideoPose;

public enum PoseEstimatorModelKind
{
    [Display(Name = "DWPose (軽量・アニメ適性◎・全身133点)")]
    DwPose = 0,

    [Display(Name = "RTMW3D-X (3D高精度・全身133点)")]
    Rtmw3dX = 1,
}

public enum PersonDetectorKind
{
    [Display(Name = "自動 (アニメ+実写)")]
    Auto = 0,

    [Display(Name = "アニメ (YOLOv8 Anime)")]
    Anime = 1,

    [Display(Name = "実写 (YOLOX-S)")]
    LiveAction = 2,

    [Display(Name = "画面全体 (検出なし)")]
    FullFrame = 3,
}

public enum TargetPersonPolicy
{
    [Display(Name = "最大人物")]
    Largest = 0,

    [Display(Name = "中央優先")]
    Center = 1,

    [Display(Name = "左の人物")]
    Leftmost = 2,

    [Display(Name = "右の人物")]
    Rightmost = 3,
}

public enum PoseModelId
{
    DwPose,
    Rtmw3dX,
    AnimeDetector,
    YoloxS,
}

public sealed class PoseEstimationOptions
{
    public PoseEstimatorModelKind EstimatorModel { get; set; } = PoseEstimatorModelKind.DwPose;
    public PersonDetectorKind DetectorKind { get; set; } = PersonDetectorKind.Auto;
    public TargetPersonPolicy TargetPolicy { get; set; } = TargetPersonPolicy.Largest;
    public double StartSeconds { get; set; } = 0.0;
    public double EndSeconds { get; set; } = 0.0;
    public double SampleFps { get; set; } = 24.0;
    public float Smoothing { get; set; } = 0.55f;
    public float MinConfidence { get; set; } = 0.25f;
    public bool MirrorX { get; set; } = false;
    public bool EnableRootMotion { get; set; } = true;
    public bool EnableFootGrounding { get; set; } = true;
    public bool UpperBodyOnly { get; set; } = false;
    public bool EnableFingers { get; set; } = false;
    public float KeyframeToleranceDeg { get; set; } = 1.2f;
    public int TargetTimelineFps { get; set; } = 60;
    public int StartFrameOffset { get; set; } = 0;
    public bool MergeIntoExistingTimeline { get; set; } = false;
    public bool UseGpuDirectMl { get; set; } = true;
}

/// <summary>
/// Unified 133-landmark COCO-WholeBody frame in Y-up right-handed space:
/// +X = viewer right (character's anatomical left when facing camera), +Y = up, +Z = toward camera.
/// </summary>
public sealed class PoseFrame3D
{
    public const int LandmarkCount = 133;

    public const int Nose = 0;
    public const int LEye = 1;
    public const int REye = 2;
    public const int LEar = 3;
    public const int REar = 4;
    public const int LShoulder = 5;
    public const int RShoulder = 6;
    public const int LElbow = 7;
    public const int RElbow = 8;
    public const int LWrist = 9;
    public const int RWrist = 10;
    public const int LHip = 11;
    public const int RHip = 12;
    public const int LKnee = 13;
    public const int RKnee = 14;
    public const int LAnkle = 15;
    public const int RAnkle = 16;
    public const int LBigToe = 17;
    public const int LSmallToe = 18;
    public const int LHeel = 19;
    public const int RBigToe = 20;
    public const int RSmallToe = 21;
    public const int RHeel = 22;
    public const int FaceStart = 23;
    public const int LHandStart = 91;
    public const int RHandStart = 112;

    public double TimestampSec { get; set; }
    public Vector3[] Points3D { get; set; } = new Vector3[LandmarkCount];
    public float[] Scores { get; set; } = new float[LandmarkCount];
    public bool HasValidPose { get; set; }
    public bool IsTrue3D { get; set; }
    public Vector2 RootImageNorm { get; set; }
    public float BodyScaleNorm { get; set; }
    public Vector2[]? RawPoints2D { get; set; }

    public PoseFrame3D Clone()
    {
        var copy = new PoseFrame3D
        {
            TimestampSec = TimestampSec,
            HasValidPose = HasValidPose,
            IsTrue3D = IsTrue3D,
            RootImageNorm = RootImageNorm,
            BodyScaleNorm = BodyScaleNorm,
            Points3D = new Vector3[Points3D.Length],
            Scores = new float[Scores.Length],
        };
        Array.Copy(Points3D, copy.Points3D, Points3D.Length);
        Array.Copy(Scores, copy.Scores, Scores.Length);
        if (RawPoints2D != null)
        {
            copy.RawPoints2D = new Vector2[RawPoints2D.Length];
            Array.Copy(RawPoints2D, copy.RawPoints2D, RawPoints2D.Length);
        }
        return copy;
    }
}

public readonly record struct VideoMediaInfo(
    bool IsImage,
    int Width,
    int Height,
    double Fps,
    int TotalFrames,
    double DurationSeconds);

internal sealed record VideoPoseRunResult(
    bool Success,
    string Message,
    BonePoseTimeline? Timeline,
    List<PoseFrame3D>? RawFrames,
    int ProcessedFrames,
    int DetectedFrames,
    int WrittenKeyframes,
    double ElapsedSeconds);
