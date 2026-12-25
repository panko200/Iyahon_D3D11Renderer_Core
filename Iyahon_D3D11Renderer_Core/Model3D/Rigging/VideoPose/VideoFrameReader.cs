using System;
using System.IO;
using System.Threading;
using OpenCvSharp;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.Rigging.VideoPose;

internal static class VideoFrameReader
{
    private static readonly string[] ImageExtensions =
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tif", ".tiff",
    };

    public static bool IsImageFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        for (int i = 0; i < ImageExtensions.Length; i++)
            if (string.Equals(ext, ImageExtensions[i], StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    public static bool TryProbeMedia(string path, out VideoMediaInfo info, out string error)
    {
        info = default;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = "ファイルが見つかりません。";
            return false;
        }

        try
        {
            if (IsImageFile(path))
            {
                using var mat = Cv2.ImRead(path, ImreadModes.Color);
                if (mat.Empty())
                {
                    error = "画像を読み込めませんでした。";
                    return false;
                }
                info = new VideoMediaInfo(true, mat.Cols, mat.Rows, 1.0, 1, 0.0);
                return true;
            }

            using var cap = new VideoCapture(path);
            if (!cap.IsOpened())
            {
                error = "動画を開けませんでした。";
                return false;
            }

            int w = Math.Max(0, (int)Math.Round(cap.Get(VideoCaptureProperties.FrameWidth)));
            int h = Math.Max(0, (int)Math.Round(cap.Get(VideoCaptureProperties.FrameHeight)));
            double fps = cap.Get(VideoCaptureProperties.Fps);
            if (!double.IsFinite(fps) || fps <= 0.1 || fps > 240.0)
                fps = 30.0;
            int total = Math.Max(0, (int)Math.Round(cap.Get(VideoCaptureProperties.FrameCount)));
            double dur = total > 0 ? total / fps : 0.0;

            info = new VideoMediaInfo(false, w, h, fps, total, dur);
            return w > 0 && h > 0;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static int ReadSampledFrames(
        string path,
        double startSec,
        double endSec,
        double sampleFps,
        Action<Mat, double, int, int> onFrame,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("入力ファイルが見つかりません。", path);

        if (IsImageFile(path))
        {
            ct.ThrowIfCancellationRequested();
            using var img = Cv2.ImRead(path, ImreadModes.Color);
            if (img.Empty())
                throw new InvalidOperationException("画像を読み込めませんでした。");
            onFrame(img, 0.0, 0, 1);
            return 1;
        }

        using var cap = new VideoCapture(path);
        if (!cap.IsOpened())
            throw new InvalidOperationException("動画を開けませんでした。");

        double srcFps = cap.Get(VideoCaptureProperties.Fps);
        if (!double.IsFinite(srcFps) || srcFps <= 0.1 || srcFps > 240.0)
            srcFps = 30.0;
        int totalFrames = Math.Max(0, (int)Math.Round(cap.Get(VideoCaptureProperties.FrameCount)));

        double effStartSec = Math.Max(0.0, startSec);
        int startFrame = (int)Math.Floor(effStartSec * srcFps);
        if (totalFrames > 0 && startFrame >= totalFrames)
            return 0;

        int endFrameExclusive = endSec > effStartSec + 1e-4
            ? (int)Math.Ceiling(endSec * srcFps)
            : (totalFrames > 0 ? totalFrames : int.MaxValue);
        if (totalFrames > 0)
            endFrameExclusive = Math.Min(endFrameExclusive, totalFrames);

        double effSampleFps = (sampleFps > 0.1 && sampleFps < srcFps) ? sampleFps : srcFps;
        double frameStep = Math.Max(1.0, srcFps / effSampleFps);

        int estTotal = endFrameExclusive < int.MaxValue
            ? Math.Max(1, (int)Math.Ceiling((endFrameExclusive - startFrame) / frameStep))
            : 0;

        if (startFrame > 0)
            cap.Set(VideoCaptureProperties.PosFrames, startFrame);

        using var mat = new Mat();
        int currentFrame = startFrame;
        double nextSampleFrame = startFrame;
        int sampleIdx = 0;

        while (currentFrame < endFrameExclusive)
        {
            ct.ThrowIfCancellationRequested();

            if (!cap.Grab())
                break;

            if (currentFrame + 0.001 >= nextSampleFrame)
            {
                if (cap.Retrieve(mat) && !mat.Empty())
                {
                    double relTime = (currentFrame - startFrame) / srcFps;
                    onFrame(mat, relTime, sampleIdx, estTotal);
                    sampleIdx++;
                }
                nextSampleFrame += frameStep;
            }

            currentFrame++;
        }

        return sampleIdx;
    }
}
