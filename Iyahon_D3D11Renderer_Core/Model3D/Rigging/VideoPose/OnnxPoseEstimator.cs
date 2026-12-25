using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.Rigging.VideoPose;

internal readonly record struct DetBox(float X1, float Y1, float X2, float Y2, float Score)
{
    public float Width => MathF.Max(0f, X2 - X1);
    public float Height => MathF.Max(0f, Y2 - Y1);
    public float Area => Width * Height;
    public float CenterX => (X1 + X2) * 0.5f;
    public float CenterY => (Y1 + Y2) * 0.5f;
}

internal sealed class BodyProportionCalibration
{
    public float ShoulderWidthRatio { get; set; } = 0.27f;
    public float UpperArmRatio { get; set; } = 0.50f;
    public float LowerArmRatio { get; set; } = 0.46f;
    public float ThighRatio { get; set; } = 0.80f;
    public float ShinRatio { get; set; } = 0.76f;
}

internal sealed class OnnxPoseEstimator : IDisposable
{
    private const int DetInputSize = 640;
    private const int PoseInputW = 288;
    private const int PoseInputH = 384;
    private const float SimCcSplitRatio = 2.0f;
    private const float DefaultRtmwZRange = 2.1744869f;

    private static readonly float[] PoseMean = { 123.675f, 116.28f, 103.53f };
    private static readonly float[] PoseStd = { 58.395f, 57.12f, 57.375f };

    private readonly string? _modelDirOverride;
    private bool _useGpuDirectMl;
    private InferenceSession? _animeDetSession;
    private InferenceSession? _yoloxDetSession;
    private InferenceSession? _dwPoseSession;
    private InferenceSession? _rtmw3dSession;
    private bool _disposed;

    public bool IsUsingDirectMl { get; private set; }

    public OnnxPoseEstimator(bool useGpuDirectMl = true, string? modelDirOverride = null)
    {
        _useGpuDirectMl = useGpuDirectMl;
        _modelDirOverride = modelDirOverride;
    }

    private static SessionOptions CreateCpuSessionOptions()
    {
        return new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 8),
            InterOpNumThreads = 1,
        };
    }

    private InferenceSession GetOrCreateSession(PoseModelId id, ref InferenceSession? field)
    {
        if (field != null) return field;
        string path = PoseModelManager.GetModelPath(id, _modelDirOverride);
        if (!System.IO.File.Exists(path))
            throw new System.IO.FileNotFoundException($"モデルファイルが見つかりません: {path}", path);

        if (_useGpuDirectMl)
        {
            try
            {
                using var dmlOpts = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    EnableMemoryPattern = false,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                };
                dmlOpts.AppendExecutionProvider_DML(0);
                field = new InferenceSession(path, dmlOpts);
                IsUsingDirectMl = true;
                return field;
            }
            catch
            {
                // Fall back to CPU cleanly if GPU/DirectML fails to initialize for this environment
                _useGpuDirectMl = false;
                IsUsingDirectMl = false;
            }
        }

        using var opts = CreateCpuSessionOptions();
        field = new InferenceSession(path, opts);
        return field;
    }

    public PoseFrame3D EstimateFrame(
        Mat bgrFrame,
        double timestampSec,
        PoseEstimationOptions options,
        ref DetBox? trackedBox)
    {
        int imgW = bgrFrame.Cols;
        int imgH = bgrFrame.Rows;
        if (imgW <= 0 || imgH <= 0)
            return new PoseFrame3D { TimestampSec = timestampSec, HasValidPose = false };

        DetBox selectedBox;
        if (options.DetectorKind == PersonDetectorKind.FullFrame)
        {
            selectedBox = new DetBox(0f, 0f, imgW, imgH, 1f);
        }
        else
        {
            var candidates = DetectPersons(bgrFrame, options.DetectorKind);
            if (candidates.Count > 0)
            {
                var rawSelected = SelectTrackedBox(candidates, imgW, imgH, options.TargetPolicy, trackedBox);
                if (trackedBox.HasValue)
                {
                    float iou = ComputeIoU(rawSelected, trackedBox.Value);
                    if (iou > 0.45f)
                        selectedBox = LerpBox(trackedBox.Value, rawSelected, 0.35f);
                    else if (iou > 0.15f)
                        selectedBox = LerpBox(trackedBox.Value, rawSelected, 0.65f);
                    else
                        selectedBox = rawSelected;
                }
                else
                {
                    selectedBox = rawSelected;
                }
                trackedBox = selectedBox;
            }
            else if (trackedBox.HasValue && trackedBox.Value.Area > 16f)
            {
                selectedBox = trackedBox.Value;
            }
            else
            {
                selectedBox = new DetBox(0f, 0f, imgW, imgH, 0.5f);
            }
        }

        ComputeBboxCenterScale(selectedBox, imgW, imgH, 1.25f, out Vector2 center, out Vector2 scale);
        using var crop = WarpTopDownCrop(bgrFrame, center, scale, PoseInputW, PoseInputH);
        var inputTensor = BuildPoseInputTensor(crop);

        bool use3D = options.EstimatorModel == PoseEstimatorModelKind.Rtmw3dX &&
                     PoseModelManager.IsModelInstalled(PoseModelId.Rtmw3dX, _modelDirOverride);

        if (use3D)
        {
            var session = GetOrCreateSession(PoseModelId.Rtmw3dX, ref _rtmw3dSession);
            string inputName = session.InputNames[0];
            using var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, inputTensor) });
            var outs = results.ToList();
            if (outs.Count < 3)
                return new PoseFrame3D { TimestampSec = timestampSec, HasValidPose = false };

            var tX = outs[0].AsTensor<float>();
            var tY = outs[1].AsTensor<float>();
            var tZ = outs[2].AsTensor<float>();

            int kCount = Math.Min(PoseFrame3D.LandmarkCount, (int)tX.Dimensions[1]);
            int xBins = (int)tX.Dimensions[2];
            int yBins = (int)tY.Dimensions[2];
            int zBins = (int)tZ.Dimensions[2];

            float[] arrX = TensorToArray(tX);
            float[] arrY = TensorToArray(tY);
            float[] arrZ = TensorToArray(tZ);

            var frame = DecodeSimCc3D(
                arrX, arrY, arrZ, kCount, xBins, yBins, zBins,
                center, scale, PoseInputW, PoseInputH, SimCcSplitRatio, DefaultRtmwZRange, imgW, imgH);
            frame.TimestampSec = timestampSec;
            frame.HasValidPose = IsAnatomicallySanePose(frame.Points3D, frame.Scores, options.MinConfidence);
            return frame;
        }
        else
        {
            var session = GetOrCreateSession(PoseModelId.DwPose, ref _dwPoseSession);
            string inputName = session.InputNames[0];
            using var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, inputTensor) });
            var outs = results.ToList();
            if (outs.Count < 2)
                return new PoseFrame3D { TimestampSec = timestampSec, HasValidPose = false };

            var tX = outs[0].AsTensor<float>();
            var tY = outs[1].AsTensor<float>();

            int kCount = Math.Min(PoseFrame3D.LandmarkCount, (int)tX.Dimensions[1]);
            int xBins = (int)tX.Dimensions[2];
            int yBins = (int)tY.Dimensions[2];

            float[] arrX = TensorToArray(tX);
            float[] arrY = TensorToArray(tY);

            var (pts2D, scores) = DecodeSimCc2D(arrX, arrY, kCount, xBins, yBins, SimCcSplitRatio);
            // Map 2D points from crop space back to original image space
            for (int i = 0; i < kCount; i++)
            {
                pts2D[i] = new Vector2(
                    pts2D[i].X / PoseInputW * scale.X + center.X - 0.5f * scale.X,
                    pts2D[i].Y / PoseInputH * scale.Y + center.Y - 0.5f * scale.Y);
            }
            AttenuateOffScreenScores(pts2D, scores, kCount, imgW, imgH);

            var frame = Lift2DTo3D(pts2D, scores, timestampSec, imgW, imgH);
            frame.RawPoints2D = (Vector2[])pts2D.Clone();
            frame.HasValidPose = IsAnatomicallySanePose(frame.Points3D, frame.Scores, options.MinConfidence);
            return frame;
        }
    }

    private List<DetBox> DetectPersons(Mat bgr, PersonDetectorKind kind)
    {
        var boxes = new List<DetBox>();
        bool hasAnime = PoseModelManager.IsModelInstalled(PoseModelId.AnimeDetector, _modelDirOverride);
        bool hasYolox = PoseModelManager.IsModelInstalled(PoseModelId.YoloxS, _modelDirOverride);

        if (kind == PersonDetectorKind.Anime && hasAnime)
        {
            boxes = DetectAnimePerson(bgr, 0.30f);
        }
        else if (kind == PersonDetectorKind.LiveAction && hasYolox)
        {
            boxes = DetectYoloxPerson(bgr, 0.30f);
        }
        else if (kind == PersonDetectorKind.Auto)
        {
            if (hasAnime)
                boxes = DetectAnimePerson(bgr, 0.32f);
            if ((boxes.Count == 0 || boxes[0].Score < 0.45f) && hasYolox)
            {
                var yBoxes = DetectYoloxPerson(bgr, 0.32f);
                if (yBoxes.Count > 0 && (boxes.Count == 0 || yBoxes[0].Score > boxes[0].Score))
                    boxes = yBoxes;
            }
        }
        return boxes;
    }

    private unsafe List<DetBox> DetectAnimePerson(Mat bgr, float confThreshold)
    {
        var session = GetOrCreateSession(PoseModelId.AnimeDetector, ref _animeDetSession);
        int origW = bgr.Cols;
        int origH = bgr.Rows;
        float ratio = MathF.Min((float)DetInputSize / origW, (float)DetInputSize / origH);
        int newW = Math.Clamp((int)MathF.Round(origW * ratio), 1, DetInputSize);
        int newH = Math.Clamp((int)MathF.Round(origH * ratio), 1, DetInputSize);
        int padX = (DetInputSize - newW) / 2;
        int padY = (DetInputSize - newH) / 2;

        using var resized = new Mat();
        Cv2.Resize(bgr, resized, new Size(newW, newH), 0, 0, InterpolationFlags.Linear);
        using var canvas = new Mat(DetInputSize, DetInputSize, MatType.CV_8UC3, new Scalar(114, 114, 114));
        using (var roi = new Mat(canvas, new Rect(padX, padY, newW, newH)))
            resized.CopyTo(roi);

        var tensor = new DenseTensor<float>(new[] { 1, 3, DetInputSize, DetInputSize });
        int plane = DetInputSize * DetInputSize;
        var span = tensor.Buffer.Span;
        byte* data = (byte*)canvas.DataPointer;
        long step = canvas.Step();
        const float inv255 = 1f / 255f;
        for (int y = 0; y < DetInputSize; y++)
        {
            byte* row = data + y * step;
            int rowOff = y * DetInputSize;
            for (int x = 0; x < DetInputSize; x++)
            {
                int px = x * 3;
                int dst = rowOff + x;
                span[dst] = row[px + 2] * inv255;             // R
                span[plane + dst] = row[px + 1] * inv255;     // G
                span[plane * 2 + dst] = row[px + 0] * inv255; // B
            }
        }

        string inputName = session.InputNames[0];
        using var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) });
        var outTensor = results.First().AsTensor<float>();
        var dims = outTensor.Dimensions;
        if (dims.Length != 3) return new List<DetBox>();

        float[] raw = TensorToArray(outTensor);
        int d1 = (int)dims[1];
        int d2 = (int)dims[2];
        bool transposed = d1 < d2; // Standard YOLOv8 [1, 5, 8400]
        int attrs = transposed ? d1 : d2;
        int count = transposed ? d2 : d1;
        if (attrs < 5) return new List<DetBox>();

        var boxes = new List<DetBox>(32);
        for (int i = 0; i < count; i++)
        {
            float cx = transposed ? raw[0 * count + i] : raw[i * attrs + 0];
            float cy = transposed ? raw[1 * count + i] : raw[i * attrs + 1];
            float bw = transposed ? raw[2 * count + i] : raw[i * attrs + 2];
            float bh = transposed ? raw[3 * count + i] : raw[i * attrs + 3];

            float bestScore = 0f;
            for (int c = 4; c < attrs; c++)
            {
                float sc = transposed ? raw[c * count + i] : raw[i * attrs + c];
                if (sc > bestScore) bestScore = sc;
            }
            if (bestScore < confThreshold) continue;

            // Handle normalized [0..1] vs pixel [0..640] coordinates automatically
            if (bw <= 2f && bh <= 2f && cx <= 2f && cy <= 2f)
            {
                cx *= DetInputSize;
                cy *= DetInputSize;
                bw *= DetInputSize;
                bh *= DetInputSize;
            }

            float x1 = Math.Clamp((cx - bw * 0.5f - padX) / ratio, 0f, origW);
            float y1 = Math.Clamp((cy - bh * 0.5f - padY) / ratio, 0f, origH);
            float x2 = Math.Clamp((cx + bw * 0.5f - padX) / ratio, 0f, origW);
            float y2 = Math.Clamp((cy + bh * 0.5f - padY) / ratio, 0f, origH);
            if (x2 - x1 > 8f && y2 - y1 > 8f)
                boxes.Add(new DetBox(x1, y1, x2, y2, bestScore));
        }

        return ApplyNms(boxes, 0.45f);
    }

    private unsafe List<DetBox> DetectYoloxPerson(Mat bgr, float confThreshold)
    {
        var session = GetOrCreateSession(PoseModelId.YoloxS, ref _yoloxDetSession);
        int origW = bgr.Cols;
        int origH = bgr.Rows;
        float ratio = MathF.Min((float)DetInputSize / origW, (float)DetInputSize / origH);
        int newW = Math.Clamp((int)MathF.Round(origW * ratio), 1, DetInputSize);
        int newH = Math.Clamp((int)MathF.Round(origH * ratio), 1, DetInputSize);

        using var resized = new Mat();
        Cv2.Resize(bgr, resized, new Size(newW, newH), 0, 0, InterpolationFlags.Linear);
        using var canvas = new Mat(DetInputSize, DetInputSize, MatType.CV_8UC3, new Scalar(114, 114, 114));
        using (var roi = new Mat(canvas, new Rect(0, 0, newW, newH)))
            resized.CopyTo(roi);

        var tensor = new DenseTensor<float>(new[] { 1, 3, DetInputSize, DetInputSize });
        int plane = DetInputSize * DetInputSize;
        var span = tensor.Buffer.Span;
        byte* data = (byte*)canvas.DataPointer;
        long step = canvas.Step();
        // YOLOX expects raw [0..255] float RGB values in CHW layout
        for (int y = 0; y < DetInputSize; y++)
        {
            byte* row = data + y * step;
            int rowOff = y * DetInputSize;
            for (int x = 0; x < DetInputSize; x++)
            {
                int px = x * 3;
                int dst = rowOff + x;
                span[dst] = row[px + 2];             // R
                span[plane + dst] = row[px + 1];     // G
                span[plane * 2 + dst] = row[px + 0]; // B
            }
        }

        string inputName = session.InputNames[0];
        using var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) });
        var outTensor = results.First().AsTensor<float>();
        var dims = outTensor.Dimensions;
        if (dims.Length != 3) return new List<DetBox>();

        int numAnchors = (int)dims[1];
        int attrs = (int)dims[2];
        if (attrs < 6) return new List<DetBox>();

        float[] raw = TensorToArray(outTensor);
        var (gridX, gridY, strides) = BuildYoloxGrids(DetInputSize, DetInputSize);
        bool useGrids = gridX.Length == numAnchors;

        var boxes = new List<DetBox>(32);
        for (int i = 0; i < numAnchors; i++)
        {
            int off = i * attrs;
            float objScore = raw[off + 4];
            if (objScore < confThreshold * 0.5f) continue;

            // Class 0 is "person" in COCO
            float clsScore = raw[off + 5];
            float score = objScore * clsScore;
            if (score < confThreshold) continue;

            float cx = raw[off + 0];
            float cy = raw[off + 1];
            float bw = raw[off + 2];
            float bh = raw[off + 3];

            if (useGrids)
            {
                float s = strides[i];
                cx = (cx + gridX[i]) * s;
                cy = (cy + gridY[i]) * s;
                bw = MathF.Exp(Math.Clamp(bw, -10f, 10f)) * s;
                bh = MathF.Exp(Math.Clamp(bh, -10f, 10f)) * s;
            }

            float x1 = Math.Clamp((cx - bw * 0.5f) / ratio, 0f, origW);
            float y1 = Math.Clamp((cy - bh * 0.5f) / ratio, 0f, origH);
            float x2 = Math.Clamp((cx + bw * 0.5f) / ratio, 0f, origW);
            float y2 = Math.Clamp((cy + bh * 0.5f) / ratio, 0f, origH);
            if (x2 - x1 > 8f && y2 - y1 > 8f)
                boxes.Add(new DetBox(x1, y1, x2, y2, score));
        }

        return ApplyNms(boxes, 0.45f);
    }

    private static (float[] GridX, float[] GridY, float[] Strides) BuildYoloxGrids(int w, int h)
    {
        int[] strideList = { 8, 16, 32 };
        int total = 0;
        foreach (int s in strideList) total += (w / s) * (h / s);

        var gx = new float[total];
        var gy = new float[total];
        var gs = new float[total];
        int idx = 0;
        foreach (int s in strideList)
        {
            int gw = w / s;
            int gh = h / s;
            for (int y = 0; y < gh; y++)
            {
                for (int x = 0; x < gw; x++)
                {
                    gx[idx] = x;
                    gy[idx] = y;
                    gs[idx] = s;
                    idx++;
                }
            }
        }
        return (gx, gy, gs);
    }

    private static List<DetBox> ApplyNms(List<DetBox> boxes, float iouThreshold)
    {
        boxes.Sort((a, b) => b.Score.CompareTo(a.Score));
        var kept = new List<DetBox>(Math.Min(boxes.Count, 16));
        for (int i = 0; i < boxes.Count; i++)
        {
            var cand = boxes[i];
            bool suppress = false;
            for (int j = 0; j < kept.Count; j++)
            {
                if (ComputeIoU(cand, kept[j]) > iouThreshold)
                {
                    suppress = true;
                    break;
                }
            }
            if (!suppress) kept.Add(cand);
        }
        return kept;
    }

    private static float ComputeIoU(DetBox a, DetBox b)
    {
        float ix1 = MathF.Max(a.X1, b.X1);
        float iy1 = MathF.Max(a.Y1, b.Y1);
        float ix2 = MathF.Min(a.X2, b.X2);
        float iy2 = MathF.Min(a.Y2, b.Y2);
        float iw = MathF.Max(0f, ix2 - ix1);
        float ih = MathF.Max(0f, iy2 - iy1);
        float inter = iw * ih;
        float union = a.Area + b.Area - inter;
        return union > 1e-6f ? inter / union : 0f;
    }

    private static DetBox SelectTrackedBox(
        List<DetBox> boxes, int imgW, int imgH, TargetPersonPolicy policy, DetBox? prevBox)
    {
        if (boxes.Count == 1)
        {
            if (prevBox.HasValue && boxes[0].Score < 0.55f && ComputeIoU(boxes[0], prevBox.Value) <= 0.001f)
            {
                float jump = Vector2.Distance(
                    new Vector2(boxes[0].CenterX, boxes[0].CenterY),
                    new Vector2(prevBox.Value.CenterX, prevBox.Value.CenterY));
                if (jump > 0.42f * MathF.Max(imgW, imgH))
                    return prevBox.Value;
            }
            return boxes[0];
        }
        float imgArea = MathF.Max(1f, imgW * imgH);
        float maxJump = 0.42f * MathF.Max(imgW, imgH);

        DetBox best = boxes[0];
        float bestRank = float.MinValue;
        bool foundAny = false;
        for (int i = 0; i < boxes.Count; i++)
        {
            var b = boxes[i];
            float iou = prevBox.HasValue ? ComputeIoU(b, prevBox.Value) : 0f;
            if (prevBox.HasValue && b.Score < 0.55f && iou <= 0.001f)
            {
                float jump = Vector2.Distance(
                    new Vector2(b.CenterX, b.CenterY),
                    new Vector2(prevBox.Value.CenterX, prevBox.Value.CenterY));
                if (jump > maxJump) continue;
            }

            float policyScore = policy switch
            {
                TargetPersonPolicy.Largest => b.Area / imgArea,
                TargetPersonPolicy.Center => 1f - MathF.Abs(b.CenterX - imgW * 0.5f) / MathF.Max(1f, imgW * 0.5f),
                TargetPersonPolicy.Leftmost => 1f - b.CenterX / MathF.Max(1f, imgW),
                TargetPersonPolicy.Rightmost => b.CenterX / MathF.Max(1f, imgW),
                _ => b.Area / imgArea,
            };

            float rank = prevBox.HasValue
                ? iou * 0.65f + policyScore * 0.25f + b.Score * 0.10f
                : policyScore * 0.75f + b.Score * 0.25f;

            if (!foundAny || rank > bestRank)
            {
                foundAny = true;
                bestRank = rank;
                best = b;
            }
        }
        return (!foundAny && prevBox.HasValue) ? prevBox.Value : best;
    }

    private static void ComputeBboxCenterScale(
        DetBox box, int imgW, int imgH, float padding, out Vector2 center, out Vector2 scale)
    {
        center = new Vector2(box.CenterX, box.CenterY);
        float bw = MathF.Max(16f, box.Width);
        float bh = MathF.Max(16f, box.Height);

        const float aspect = (float)PoseInputW / PoseInputH;
        if (bw > aspect * bh)
            bh = bw / aspect;
        else if (bw < aspect * bh)
            bw = bh * aspect;

        scale = new Vector2(bw * padding, bh * padding);
        center = new Vector2(
            Math.Clamp(center.X, 0f, MathF.Max(1f, imgW)),
            Math.Clamp(center.Y, 0f, MathF.Max(1f, imgH)));
    }

    private static Mat WarpTopDownCrop(Mat bgr, Vector2 center, Vector2 scale, int dstW, int dstH)
    {
        float sx = dstW / MathF.Max(1e-4f, scale.X);
        float sy = dstH / MathF.Max(1e-4f, scale.Y);
        float tx = dstW * 0.5f - center.X * sx;
        float ty = dstH * 0.5f - center.Y * sy;

        using var m = new Mat(2, 3, MatType.CV_32F);
        m.Set(0, 0, sx); m.Set(0, 1, 0f); m.Set(0, 2, tx);
        m.Set(1, 0, 0f); m.Set(1, 1, sy); m.Set(1, 2, ty);

        var dst = new Mat();
        Cv2.WarpAffine(bgr, dst, m, new Size(dstW, dstH), InterpolationFlags.Linear, BorderTypes.Constant, new Scalar(0, 0, 0));
        return dst;
    }

    private static unsafe DenseTensor<float> BuildPoseInputTensor(Mat bgrCrop)
    {
        int w = bgrCrop.Cols;
        int h = bgrCrop.Rows;
        var tensor = new DenseTensor<float>(new[] { 1, 3, h, w });
        int plane = w * h;
        var span = tensor.Buffer.Span;

        byte* data = (byte*)bgrCrop.DataPointer;
        long step = bgrCrop.Step();
        float mR = PoseMean[0], mG = PoseMean[1], mB = PoseMean[2];
        float invSR = 1f / PoseStd[0], invSG = 1f / PoseStd[1], invSB = 1f / PoseStd[2];

        for (int y = 0; y < h; y++)
        {
            byte* row = data + y * step;
            int rowOff = y * w;
            for (int x = 0; x < w; x++)
            {
                int px = x * 3;
                int dst = rowOff + x;
                span[dst] = (row[px + 2] - mR) * invSR;             // R
                span[plane + dst] = (row[px + 1] - mG) * invSG;     // G
                span[plane * 2 + dst] = (row[px + 0] - mB) * invSB; // B
            }
        }
        return tensor;
    }

    internal static (Vector2[] Points, float[] Scores) DecodeSimCc2D(
        ReadOnlySpan<float> simccX,
        ReadOnlySpan<float> simccY,
        int numKeypoints,
        int xBins,
        int yBins,
        float splitRatio = SimCcSplitRatio)
    {
        var pts = new Vector2[PoseFrame3D.LandmarkCount];
        var scores = new float[PoseFrame3D.LandmarkCount];
        int kMax = Math.Min(numKeypoints, PoseFrame3D.LandmarkCount);

        for (int k = 0; k < kMax; k++)
        {
            float px = FindSubPixelPeak(simccX.Slice(k * xBins, xBins), out float sx);
            float py = FindSubPixelPeak(simccY.Slice(k * yBins, yBins), out float sy);
            pts[k] = new Vector2(px / splitRatio, py / splitRatio);
            scores[k] = NormalizeSimCcScore(sx, sy);
        }
        return (pts, scores);
    }

    private static DetBox LerpBox(DetBox prev, DetBox next, float alpha)
        => new(
            prev.X1 + (next.X1 - prev.X1) * alpha,
            prev.Y1 + (next.Y1 - prev.Y1) * alpha,
            prev.X2 + (next.X2 - prev.X2) * alpha,
            prev.Y2 + (next.Y2 - prev.Y2) * alpha,
            next.Score);

    private static void AttenuateOffScreenScores(Vector2[] imgPts, float[] scores, int kCount, int imgW, int imgH)
    {
        float xMin = imgW * 0.015f;
        float xMax = imgW * 0.985f;
        float yMin = imgH * 0.015f;
        float yMax = imgH * 0.965f;
        float yLegEdge = imgH * 0.92f;
        int n = Math.Min(kCount, Math.Min(imgPts.Length, scores.Length));
        for (int k = 0; k < n; k++)
        {
            float x = imgPts[k].X;
            float y = imgPts[k].Y;
            if (!float.IsFinite(x) || !float.IsFinite(y) || x < xMin || x > xMax || y < yMin || y > yMax)
            {
                scores[k] *= 0.10f;
            }
            else if (k >= PoseFrame3D.LHip && k <= PoseFrame3D.RHeel && y > yLegEdge)
            {
                scores[k] *= 0.20f;
            }
        }
    }

    internal static PoseFrame3D DecodeSimCc3D(
        ReadOnlySpan<float> simccX,
        ReadOnlySpan<float> simccY,
        ReadOnlySpan<float> simccZ,
        int numKeypoints,
        int xBins,
        int yBins,
        int zBins,
        Vector2 cropCenter,
        Vector2 cropScale,
        int inputW = PoseInputW,
        int inputH = PoseInputH,
        float splitRatio = SimCcSplitRatio,
        float zRange = DefaultRtmwZRange,
        int imgW = 1000,
        int imgH = 1000)
    {
        var frame = new PoseFrame3D { IsTrue3D = true };
        int kMax = Math.Min(numKeypoints, PoseFrame3D.LandmarkCount);
        var rawPts = new Vector3[PoseFrame3D.LandmarkCount];
        var imgPts = new Vector2[PoseFrame3D.LandmarkCount];

        float zHalf = MathF.Max(1f, zBins / splitRatio * 0.5f);

        for (int k = 0; k < kMax; k++)
        {
            float bx = FindSubPixelPeak(simccX.Slice(k * xBins, xBins), out float sx);
            float by = FindSubPixelPeak(simccY.Slice(k * yBins, yBins), out float sy);
            float bz = FindSubPixelPeak(simccZ.Slice(k * zBins, zBins), out float sz);

            float imgX = (bx / splitRatio) / inputW * cropScale.X + cropCenter.X - 0.5f * cropScale.X;
            float imgY = (by / splitRatio) / inputH * cropScale.Y + cropCenter.Y - 0.5f * cropScale.Y;
            float zMetric = ((bz / splitRatio) / zHalf - 1f) * zRange;

            imgPts[k] = new Vector2(imgX, imgY);
            rawPts[k] = new Vector3(imgX, imgY, zMetric);
            float sc = NormalizeSimCcScore(sx, sy);
            if (float.IsFinite(sz))
                sc = Math.Clamp((sc * 0.8f) + (NormalizeSinglePeak(sz) * 0.2f), 0f, 1f);
            frame.Scores[k] = sc;
        }

        AttenuateOffScreenScores(imgPts, frame.Scores, kMax, imgW, imgH);

        // Normalize into pelvis-centered Y-up metric space (+X right, +Y up, +Z toward camera)
        Vector3 lHip = rawPts[PoseFrame3D.LHip];
        Vector3 rHip = rawPts[PoseFrame3D.RHip];
        Vector3 lSh = rawPts[PoseFrame3D.LShoulder];
        Vector3 rSh = rawPts[PoseFrame3D.RShoulder];
        Vector3 hipMid = (lHip + rHip) * 0.5f;
        Vector3 shMid = (lSh + rSh) * 0.5f;
        float shWidthPx = Vector2.Distance(new Vector2(lSh.X, lSh.Y), new Vector2(rSh.X, rSh.Y));

        bool hipsVisible = frame.Scores[PoseFrame3D.LHip] >= 0.32f &&
                           frame.Scores[PoseFrame3D.RHip] >= 0.32f &&
                           hipMid.Y > shMid.Y + shWidthPx * 0.45f;

        float normH = MathF.Max(1f, imgH);
        float torsoPx;
        if (hipsVisible)
        {
            torsoPx = Vector2.Distance(new Vector2(shMid.X, shMid.Y), new Vector2(hipMid.X, hipMid.Y));
        }
        else
        {
            // Close-up fallback: synthesize virtual pelvis directly below shoulders so upper-body scale stays sane
            torsoPx = MathF.Max(shWidthPx * 1.75f, imgH * 0.35f);
            hipMid = new Vector3(shMid.X, shMid.Y + torsoPx, shMid.Z);
            for (int k = PoseFrame3D.LHip; k <= PoseFrame3D.RHeel; k++)
                frame.Scores[k] *= 0.15f;
        }

        float xyScale = torsoPx > 8f ? (0.48f / torsoPx) : (0.48f / MathF.Max(64f, cropScale.Y * 0.35f));

        frame.RootImageNorm = hipsVisible
            ? new Vector2(
                (hipMid.X - imgW * 0.5f) / normH,
                -(hipMid.Y - imgH * 0.5f) / normH)
            : Vector2.Zero;
        frame.BodyScaleNorm = torsoPx / normH;

        for (int k = 0; k < kMax; k++)
        {
            float nx = (rawPts[k].X - hipMid.X) * xyScale;
            float ny = -(rawPts[k].Y - hipMid.Y) * xyScale; // Flip image +Y down to 3D +Y up
            float nz = -rawPts[k].Z;                        // RTMW3D root-relative +Z is away from camera -> invert to +Z toward camera
            frame.Points3D[k] = new Vector3(nx, ny, nz);
        }

        if (!hipsVisible)
        {
            float halfW = Math.Clamp(shWidthPx * xyScale * 0.35f, 0.08f, 0.14f);
            frame.Points3D[PoseFrame3D.LHip] = new Vector3(halfW, 0f, 0f);
            frame.Points3D[PoseFrame3D.RHip] = new Vector3(-halfW, 0f, 0f);
        }

        return frame;
    }

    internal static BodyProportionCalibration CalibrateFrom2DFrames(IReadOnlyList<PoseFrame3D> frames)
    {
        var cal = new BodyProportionCalibration();
        var shList = new List<float>(frames.Count);
        var uaList = new List<float>(frames.Count);
        var laList = new List<float>(frames.Count);
        var thList = new List<float>(frames.Count);
        var snList = new List<float>(frames.Count);

        for (int i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            if (!f.HasValidPose || f.RawPoints2D == null || f.RawPoints2D.Length < 17) continue;
            var p = f.RawPoints2D;
            var s = f.Scores;
            if (s[PoseFrame3D.LShoulder] < 0.35f || s[PoseFrame3D.RShoulder] < 0.35f ||
                s[PoseFrame3D.LHip] < 0.35f || s[PoseFrame3D.RHip] < 0.35f)
                continue;

            Vector2 hipMid = (p[PoseFrame3D.LHip] + p[PoseFrame3D.RHip]) * 0.5f;
            Vector2 shMid = (p[PoseFrame3D.LShoulder] + p[PoseFrame3D.RShoulder]) * 0.5f;
            float torso = Vector2.Distance(shMid, hipMid);
            if (torso < 12f) continue;

            shList.Add(Vector2.Distance(p[PoseFrame3D.LShoulder], p[PoseFrame3D.RShoulder]) / torso * 0.48f);
            if (s[PoseFrame3D.LElbow] >= 0.35f) uaList.Add(Vector2.Distance(p[PoseFrame3D.LShoulder], p[PoseFrame3D.LElbow]) / torso * 0.48f);
            if (s[PoseFrame3D.RElbow] >= 0.35f) uaList.Add(Vector2.Distance(p[PoseFrame3D.RShoulder], p[PoseFrame3D.RElbow]) / torso * 0.48f);
            if (s[PoseFrame3D.LElbow] >= 0.35f && s[PoseFrame3D.LWrist] >= 0.35f) laList.Add(Vector2.Distance(p[PoseFrame3D.LElbow], p[PoseFrame3D.LWrist]) / torso * 0.48f);
            if (s[PoseFrame3D.RElbow] >= 0.35f && s[PoseFrame3D.RWrist] >= 0.35f) laList.Add(Vector2.Distance(p[PoseFrame3D.RElbow], p[PoseFrame3D.RWrist]) / torso * 0.48f);
            if (s[PoseFrame3D.LKnee] >= 0.35f) thList.Add(Vector2.Distance(p[PoseFrame3D.LHip], p[PoseFrame3D.LKnee]) / torso * 0.48f);
            if (s[PoseFrame3D.RKnee] >= 0.35f) thList.Add(Vector2.Distance(p[PoseFrame3D.RHip], p[PoseFrame3D.RKnee]) / torso * 0.48f);
            if (s[PoseFrame3D.LKnee] >= 0.35f && s[PoseFrame3D.LAnkle] >= 0.35f) snList.Add(Vector2.Distance(p[PoseFrame3D.LKnee], p[PoseFrame3D.LAnkle]) / torso * 0.48f);
            if (s[PoseFrame3D.RKnee] >= 0.35f && s[PoseFrame3D.RAnkle] >= 0.35f) snList.Add(Vector2.Distance(p[PoseFrame3D.RKnee], p[PoseFrame3D.RAnkle]) / torso * 0.48f);
        }

        static float Percentile85(List<float> vals, float fallback, float minV, float maxV)
        {
            if (vals.Count < 3) return fallback;
            vals.Sort();
            int idx = Math.Clamp((int)(vals.Count * 0.85f), 0, vals.Count - 1);
            return Math.Clamp(vals[idx], minV, maxV);
        }

        cal.ShoulderWidthRatio = Percentile85(shList, cal.ShoulderWidthRatio, 0.20f, 0.42f);
        cal.UpperArmRatio = Percentile85(uaList, cal.UpperArmRatio, 0.38f, 0.72f) / 0.48f;
        cal.LowerArmRatio = Percentile85(laList, cal.LowerArmRatio, 0.34f, 0.68f) / 0.48f;
        cal.ThighRatio = Percentile85(thList, cal.ThighRatio, 0.60f, 1.15f) / 0.48f;
        cal.ShinRatio = Percentile85(snList, cal.ShinRatio, 0.56f, 1.10f) / 0.48f;
        return cal;
    }

    /// <summary>
    /// Anatomical 2D-to-3D lifter for DWPose whole-body 133 landmarks.
    /// Produces pelvis-centered Y-up right-handed coordinates (+X right, +Y up, +Z toward camera).
    /// </summary>
    internal static PoseFrame3D Lift2DTo3D(
        IReadOnlyList<Vector2> pts2D,
        IReadOnlyList<float> scores,
        double timestampSec = 0.0,
        int imgW = 1000,
        int imgH = 1000,
        BodyProportionCalibration? calibration = null)
    {
        var cal = calibration ?? new BodyProportionCalibration();
        var frame = new PoseFrame3D
        {
            TimestampSec = timestampSec,
            IsTrue3D = false,
        };

        int n = Math.Min(PoseFrame3D.LandmarkCount, Math.Min(pts2D.Count, scores.Count));
        for (int i = 0; i < n; i++)
            frame.Scores[i] = Math.Clamp(scores[i], 0f, 1f);

        Vector2 lHip = pts2D[PoseFrame3D.LHip];
        Vector2 rHip = pts2D[PoseFrame3D.RHip];
        Vector2 lSh = pts2D[PoseFrame3D.LShoulder];
        Vector2 rSh = pts2D[PoseFrame3D.RShoulder];
        Vector2 hipMid = (lHip + rHip) * 0.5f;
        Vector2 shMid = (lSh + rSh) * 0.5f;

        float normH = MathF.Max(1f, imgH);
        float shWidth2D = Vector2.Distance(lSh, rSh);
        bool hipsVisible = frame.Scores[PoseFrame3D.LHip] >= 0.32f &&
                           frame.Scores[PoseFrame3D.RHip] >= 0.32f &&
                           hipMid.Y > shMid.Y + shWidth2D * 0.45f;

        float torso2D;
        if (hipsVisible)
        {
            torso2D = Vector2.Distance(shMid, hipMid);
        }
        else
        {
            torso2D = MathF.Max(shWidth2D * 1.75f, imgH * 0.35f);
            hipMid = new Vector2(shMid.X, shMid.Y + torso2D);
            for (int k = PoseFrame3D.LHip; k <= PoseFrame3D.RHeel; k++)
                frame.Scores[k] *= 0.15f;
        }

        float scaleRef = MathF.Max(torso2D, shWidth2D * 1.45f);
        float invScale = scaleRef > 4f ? (0.48f / scaleRef) : 0.01f;

        frame.RootImageNorm = hipsVisible
            ? new Vector2(
                (hipMid.X - imgW * 0.5f) / normH,
                -(hipMid.Y - imgH * 0.5f) / normH)
            : Vector2.Zero;
        frame.BodyScaleNorm = torso2D / normH;

        for (int i = 0; i < n; i++)
        {
            frame.Points3D[i] = new Vector3(
                (pts2D[i].X - hipMid.X) * invScale,
                -(pts2D[i].Y - hipMid.Y) * invScale,
                0f);
        }

        if (!hipsVisible)
        {
            float halfW = Math.Clamp(shWidth2D * invScale * 0.35f, 0.08f, 0.14f);
            frame.Points3D[PoseFrame3D.LHip] = new Vector3(halfW, 0f, 0f);
            frame.Points3D[PoseFrame3D.RHip] = new Vector3(-halfW, 0f, 0f);
        }

        // Estimate torso yaw cautiously with deadzone so slender front-facing anime characters stay facing forward
        float shW = MathF.Abs(frame.Points3D[PoseFrame3D.LShoulder].X - frame.Points3D[PoseFrame3D.RShoulder].X);
        float expectedShW = Math.Clamp(cal.ShoulderWidthRatio, 0.20f, 0.42f);
        float widthRatio = shW / MathF.Max(0.10f, expectedShW);
        float yawMag = 0f;
        if (widthRatio < 0.82f)
        {
            float yawCos = Math.Clamp(widthRatio / 0.82f, 0.35f, 1f);
            yawMag = MathF.Min(0.50f, MathF.Sqrt(MathF.Max(0f, 1f - yawCos * yawCos)));
        }
        float yawSign = 1f;
        if (frame.Scores[PoseFrame3D.Nose] > 0.2f)
        {
            float shMidX = (frame.Points3D[PoseFrame3D.LShoulder].X + frame.Points3D[PoseFrame3D.RShoulder].X) * 0.5f;
            float noseOffset = frame.Points3D[PoseFrame3D.Nose].X - shMidX;
            if (MathF.Abs(noseOffset) > 0.01f)
                yawSign = noseOffset >= 0f ? 1f : -1f;
        }
        float shHalfZ = expectedShW * 0.5f * yawMag * yawSign;
        frame.Points3D[PoseFrame3D.LShoulder].Z -= shHalfZ;
        frame.Points3D[PoseFrame3D.RShoulder].Z += shHalfZ;
        frame.Points3D[PoseFrame3D.LHip].Z -= shHalfZ * 0.5f;
        frame.Points3D[PoseFrame3D.RHip].Z += shHalfZ * 0.5f;

        // Lift limbs using damped segment foreshortening sqrt(L_expected^2 - L_2d^2)
        float torso3D = MathF.Max(0.32f, Vector3.Distance(
            (frame.Points3D[PoseFrame3D.LShoulder] + frame.Points3D[PoseFrame3D.RShoulder]) * 0.5f,
            (frame.Points3D[PoseFrame3D.LHip] + frame.Points3D[PoseFrame3D.RHip]) * 0.5f));

        LiftLimbDepth(frame.Points3D, PoseFrame3D.LShoulder, PoseFrame3D.LElbow, torso3D * cal.UpperArmRatio, +0.75f);
        LiftLimbDepth(frame.Points3D, PoseFrame3D.LElbow, PoseFrame3D.LWrist, torso3D * cal.LowerArmRatio, +0.90f);
        LiftLimbDepth(frame.Points3D, PoseFrame3D.RShoulder, PoseFrame3D.RElbow, torso3D * cal.UpperArmRatio, +0.75f);
        LiftLimbDepth(frame.Points3D, PoseFrame3D.RElbow, PoseFrame3D.RWrist, torso3D * cal.LowerArmRatio, +0.90f);

        LiftLimbDepth(frame.Points3D, PoseFrame3D.LHip, PoseFrame3D.LKnee, torso3D * cal.ThighRatio, +0.85f);
        LiftLimbDepth(frame.Points3D, PoseFrame3D.LKnee, PoseFrame3D.LAnkle, torso3D * cal.ShinRatio, -0.65f);
        LiftLimbDepth(frame.Points3D, PoseFrame3D.RHip, PoseFrame3D.RKnee, torso3D * cal.ThighRatio, +0.85f);
        LiftLimbDepth(frame.Points3D, PoseFrame3D.RKnee, PoseFrame3D.RAnkle, torso3D * cal.ShinRatio, -0.65f);

        // Feet point forward slightly (+Z)
        LiftFootDepth(frame.Points3D, PoseFrame3D.LAnkle, PoseFrame3D.LBigToe, PoseFrame3D.LSmallToe, PoseFrame3D.LHeel, +0.11f, -0.05f);
        LiftFootDepth(frame.Points3D, PoseFrame3D.RAnkle, PoseFrame3D.RBigToe, PoseFrame3D.RSmallToe, PoseFrame3D.RHeel, +0.11f, -0.05f);

        // Head facial Z offsets kept clean & consistent relative to shoulder/head center
        Vector3 headMid = (frame.Points3D[PoseFrame3D.LShoulder] + frame.Points3D[PoseFrame3D.RShoulder]) * 0.5f;
        frame.Points3D[PoseFrame3D.Nose].Z = headMid.Z + torso3D * 0.14f;
        frame.Points3D[PoseFrame3D.LEye].Z = headMid.Z + torso3D * 0.10f;
        frame.Points3D[PoseFrame3D.REye].Z = headMid.Z + torso3D * 0.10f;
        frame.Points3D[PoseFrame3D.LEar].Z = headMid.Z - shHalfZ * 0.35f;
        frame.Points3D[PoseFrame3D.REar].Z = headMid.Z + shHalfZ * 0.35f;

        // Keep hand landmarks co-planar relative to wrists
        float lwZ = frame.Points3D[PoseFrame3D.LWrist].Z;
        float rwZ = frame.Points3D[PoseFrame3D.RWrist].Z;
        for (int i = 0; i < 21; i++)
        {
            if (PoseFrame3D.LHandStart + i < n)
                frame.Points3D[PoseFrame3D.LHandStart + i].Z = lwZ;
            if (PoseFrame3D.RHandStart + i < n)
                frame.Points3D[PoseFrame3D.RHandStart + i].Z = rwZ;
        }

        return frame;
    }

    private static void LiftLimbDepth(Vector3[] pts, int parentIdx, int childIdx, float expectedLen, float zSign)
    {
        float dx = pts[childIdx].X - pts[parentIdx].X;
        float dy = pts[childIdx].Y - pts[parentIdx].Y;
        float len2dSq = dx * dx + dy * dy;
        float expSq = expectedLen * expectedLen;
        if (len2dSq >= expSq)
        {
            pts[childIdx].Z = pts[parentIdx].Z;
            return;
        }
        float dz = MathF.Sqrt(MathF.Max(0f, expSq - len2dSq)) * 0.55f;
        dz = MathF.Min(dz, expectedLen * 0.55f);
        pts[childIdx].Z = pts[parentIdx].Z + dz * MathF.Sign(zSign);
    }

    private static void LiftFootDepth(
        Vector3[] pts, int ankleIdx, int bigToeIdx, int smallToeIdx, int heelIdx, float toeZ, float heelZ)
    {
        float az = pts[ankleIdx].Z;
        pts[bigToeIdx].Z = az + toeZ;
        pts[smallToeIdx].Z = az + toeZ * 0.9f;
        pts[heelIdx].Z = az + heelZ;
    }

    private static float FindSubPixelPeak(ReadOnlySpan<float> bins, out float maxVal)
    {
        if (bins.Length == 0)
        {
            maxVal = 0f;
            return 0f;
        }
        int bestIdx = 0;
        float bestVal = bins[0];
        for (int i = 1; i < bins.Length; i++)
        {
            if (bins[i] > bestVal)
            {
                bestVal = bins[i];
                bestIdx = i;
            }
        }
        maxVal = bestVal;

        if (bestIdx > 0 && bestIdx < bins.Length - 1)
        {
            float l = bins[bestIdx - 1];
            float c = bins[bestIdx];
            float r = bins[bestIdx + 1];
            float denom = l - 2f * c + r;
            if (MathF.Abs(denom) > 1e-6f)
            {
                float delta = Math.Clamp(0.5f * (l - r) / denom, -0.5f, 0.5f);
                return bestIdx + delta;
            }
        }
        return bestIdx;
    }

    private static float NormalizeSimCcScore(float sx, float sy)
    {
        float a = NormalizeSinglePeak(sx);
        float b = NormalizeSinglePeak(sy);
        return MathF.Min(a, b);
    }

    private static float NormalizeSinglePeak(float val)
    {
        if (!float.IsFinite(val) || val <= 0f) return 0f;
        // SimCC raw logits can slightly exceed 1.0 depending on model export
        return val > 1f ? Math.Clamp(val / (val + 1f) * 1.4f, 0f, 1f) : Math.Clamp(val, 0f, 1f);
    }

    private static bool IsAnatomicallySanePose(Vector3[] pts, float[] scores, float minConf)
    {
        Vector3 lHip = pts[PoseFrame3D.LHip];
        Vector3 rHip = pts[PoseFrame3D.RHip];
        Vector3 lSh = pts[PoseFrame3D.LShoulder];
        Vector3 rSh = pts[PoseFrame3D.RShoulder];
        if (!float.IsFinite(lSh.X) || !float.IsFinite(lSh.Y) ||
            !float.IsFinite(rSh.X) || !float.IsFinite(rSh.Y))
            return false;

        bool hipsConfident = scores[PoseFrame3D.LHip] >= 0.32f && scores[PoseFrame3D.RHip] >= 0.32f;
        if (hipsConfident)
        {
            if (!HasEnoughBodyConfidence(scores, minConf)) return false;
            if (!float.IsFinite(lHip.X) || !float.IsFinite(lHip.Y) ||
                !float.IsFinite(rHip.X) || !float.IsFinite(rHip.Y))
                return false;
            Vector3 hipMid = (lHip + rHip) * 0.5f;
            Vector3 shMid = (lSh + rSh) * 0.5f;
            return (shMid.Y - hipMid.Y) > 0.08f;
        }

        // Upper-body close-up mode: accept if both shoulders and at least one head/arm joint are confident
        if (scores[PoseFrame3D.LShoulder] < minConf || scores[PoseFrame3D.RShoulder] < minConf)
            return false;
        return scores[PoseFrame3D.Nose] >= minConf ||
               scores[PoseFrame3D.LEye] >= minConf ||
               scores[PoseFrame3D.REye] >= minConf ||
               scores[PoseFrame3D.LElbow] >= minConf ||
               scores[PoseFrame3D.RElbow] >= minConf;
    }

    private static bool HasEnoughBodyConfidence(float[] scores, float minConf)
    {
        int good = 0;
        int[] core =
        {
            PoseFrame3D.LShoulder, PoseFrame3D.RShoulder,
            PoseFrame3D.LHip, PoseFrame3D.RHip,
            PoseFrame3D.LElbow, PoseFrame3D.RElbow,
        };
        for (int i = 0; i < core.Length; i++)
            if (scores[core[i]] >= minConf) good++;
        return good >= 3;
    }

    private static float[] TensorToArray(Tensor<float> tensor)
    {
        if (tensor is DenseTensor<float> dt)
            return dt.Buffer.ToArray();
        return tensor.ToArray();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _animeDetSession?.Dispose(); _animeDetSession = null;
        _yoloxDetSession?.Dispose(); _yoloxDetSession = null;
        _dwPoseSession?.Dispose(); _dwPoseSession = null;
        _rtmw3dSession?.Dispose(); _rtmw3dSession = null;
    }
}
