using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.Rigging.VideoPose;

public readonly record struct PoseModelDescriptor(
    PoseModelId Id,
    string DisplayName,
    string FileName,
    string DownloadUrl,
    double ApproxSizeMb);

public readonly record struct PoseModelDownloadResult(
    bool Success,
    string Message,
    int InstalledCount);

public static class PoseModelManager
{
    private const long MinValidModelBytes = 1024L * 1024L;

    public static readonly IReadOnlyList<PoseModelDescriptor> AllModels = new[]
    {
        new PoseModelDescriptor(
            PoseModelId.DwPose,
            "DWPose (全身133点・軽量/アニメ◎)",
            "dw-ll_ucoco_384.onnx",
            "https://huggingface.co/fashn-ai/DWPose/resolve/main/dw-ll_ucoco_384.onnx",
            128.2),
        new PoseModelDescriptor(
            PoseModelId.AnimeDetector,
            "アニメ人物検出 (YOLOv8 Anime)",
            "anime_person_detect_v1.3_s.onnx",
            "https://huggingface.co/deepghs/anime_person_detection/resolve/main/person_detect_v1.3_s/model.onnx",
            42.5),
        new PoseModelDescriptor(
            PoseModelId.YoloxS,
            "実写人物検出 (YOLOX-S)",
            "yolox_s.onnx",
            "https://huggingface.co/hr16/yolox-onnx/resolve/main/yolox_s.onnx",
            34.2),
        new PoseModelDescriptor(
            PoseModelId.Rtmw3dX,
            "RTMW3D-X (3D高精度・全身133点)",
            "rtmw3d-x_384x288.onnx",
            "https://huggingface.co/Soykaf/RTMW3D-x/resolve/main/onnx/rtmw3d-x_8xb64_cocktail14-384x288-b0a0eab7_20240626.onnx",
            352.2),
    };

    public static readonly PoseModelId[] BasicPackIds =
    {
        PoseModelId.DwPose,
        PoseModelId.AnimeDetector,
        PoseModelId.YoloxS,
    };

    public static readonly PoseModelId[] HighAccuracy3DIds =
    {
        PoseModelId.Rtmw3dX,
    };

    public static event Action? ModelsStateChanged;

    public static string GetDefaultInstallDirectory()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Iyahon_D3D11Renderer",
            "PoseModels");

    public static string GetModelDirectory(string? customOverride = null)
    {
        string? candidate = !string.IsNullOrWhiteSpace(customOverride)
            ? customOverride
            : D3D11RendererSettings.Default.PoseAiModelDirectory;
        return string.IsNullOrWhiteSpace(candidate)
            ? GetDefaultInstallDirectory()
            : Path.GetFullPath(candidate);
    }

    public static PoseModelDescriptor GetDescriptor(PoseModelId id)
    {
        for (int i = 0; i < AllModels.Count; i++)
            if (AllModels[i].Id == id) return AllModels[i];
        return AllModels[0];
    }

    public static string GetModelPath(PoseModelId id, string? dirOverride = null)
        => Path.Combine(GetModelDirectory(dirOverride), GetDescriptor(id).FileName);

    public static bool IsModelInstalled(PoseModelId id, string? dirOverride = null)
    {
        string path = GetModelPath(id, dirOverride);
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists && fi.Length >= MinValidModelBytes;
        }
        catch
        {
            return false;
        }
    }

    public static string BuildStatusSummary(string? dirOverride = null)
    {
        string dw = IsModelInstalled(PoseModelId.DwPose, dirOverride) ? "OK" : "未導入";
        string rtm = IsModelInstalled(PoseModelId.Rtmw3dX, dirOverride) ? "OK" : "未導入";
        string ani = IsModelInstalled(PoseModelId.AnimeDetector, dirOverride) ? "OK" : "未導入";
        string yol = IsModelInstalled(PoseModelId.YoloxS, dirOverride) ? "OK" : "未導入";
        return $"DWPose:{dw} / RTMW3D-X:{rtm} / Anime検出:{ani} / YOLOX実写:{yol}";
    }

    public static bool AreRequiredModelsReady(PoseEstimationOptions options, out string missingMessage)
    {
        var missing = new List<string>();
        if (options.EstimatorModel == PoseEstimatorModelKind.Rtmw3dX && !IsModelInstalled(PoseModelId.Rtmw3dX))
            missing.Add(GetDescriptor(PoseModelId.Rtmw3dX).DisplayName);
        else if (options.EstimatorModel == PoseEstimatorModelKind.DwPose && !IsModelInstalled(PoseModelId.DwPose))
            missing.Add(GetDescriptor(PoseModelId.DwPose).DisplayName);

        switch (options.DetectorKind)
        {
            case PersonDetectorKind.Anime:
                if (!IsModelInstalled(PoseModelId.AnimeDetector))
                    missing.Add(GetDescriptor(PoseModelId.AnimeDetector).DisplayName);
                break;
            case PersonDetectorKind.LiveAction:
                if (!IsModelInstalled(PoseModelId.YoloxS))
                    missing.Add(GetDescriptor(PoseModelId.YoloxS).DisplayName);
                break;
            case PersonDetectorKind.Auto:
                if (!IsModelInstalled(PoseModelId.AnimeDetector) && !IsModelInstalled(PoseModelId.YoloxS))
                    missing.Add("人物検出モデル (Anime または YOLOX-S)");
                break;
        }

        if (missing.Count == 0)
        {
            missingMessage = string.Empty;
            return true;
        }

        missingMessage = "未導入のモデルがあります:\n・" + string.Join("\n・", missing);
        return false;
    }

    public static async Task<PoseModelDownloadResult> DownloadModelsAsync(
        IReadOnlyList<PoseModelId> ids,
        IProgress<(double Percent, string Message)>? progress = null,
        string? targetDirectoryOverride = null,
        CancellationToken ct = default)
    {
        if (ids == null || ids.Count == 0)
            return new PoseModelDownloadResult(true, "ダウンロード対象がありません。", 0);

        string installDir = GetModelDirectory(targetDirectoryOverride);
        Directory.CreateDirectory(installDir);

        double totalExpectedBytes = 0;
        var toDownload = new List<PoseModelDescriptor>(ids.Count);
        for (int i = 0; i < ids.Count; i++)
        {
            var desc = GetDescriptor(ids[i]);
            if (IsModelInstalled(desc.Id, installDir)) continue;
            toDownload.Add(desc);
            totalExpectedBytes += desc.ApproxSizeMb * 1024.0 * 1024.0;
        }

        if (toDownload.Count == 0)
        {
            progress?.Report((100, "選択されたモデルはすべてインストール済みです。"));
            ModelsStateChanged?.Invoke();
            return new PoseModelDownloadResult(true, "すべてインストール済みです。", ids.Count);
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Iyahon_D3D11Renderer_Core/1.0");

        double doneBytesAccum = 0;
        int installedCount = 0;

        for (int i = 0; i < toDownload.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var desc = toDownload[i];
            string destPath = Path.Combine(installDir, desc.FileName);
            string tmpPath = destPath + $".{Guid.NewGuid():N}.tmp";

            try
            {
                progress?.Report((
                    totalExpectedBytes > 0 ? (doneBytesAccum / totalExpectedBytes) * 100.0 : 0.0,
                    $"[{i + 1}/{toDownload.Count}] {desc.DisplayName} をダウンロード中..."));

                using var resp = await http.GetAsync(desc.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                long? contentLen = resp.Content.Headers.ContentLength;
                long fileExpected = contentLen.GetValueOrDefault((long)(desc.ApproxSizeMb * 1024.0 * 1024.0));
                long fileRead = 0;
                long lastReportTick = Environment.TickCount64;

                await using (var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        fileRead += read;

                        long now = Environment.TickCount64;
                        if (now - lastReportTick >= 150)
                        {
                            lastReportTick = now;
                            double overallPct = totalExpectedBytes > 0
                                ? Math.Clamp(((doneBytesAccum + fileRead) / totalExpectedBytes) * 100.0, 0.0, 99.5)
                                : 0.0;
                            double mbDone = fileRead / (1024.0 * 1024.0);
                            double mbTot = fileExpected / (1024.0 * 1024.0);
                            progress?.Report((overallPct, $"[{i + 1}/{toDownload.Count}] {desc.FileName}: {mbDone:F1} / {mbTot:F1} MB"));
                        }
                    }
                }

                var fi = new FileInfo(tmpPath);
                if (!fi.Exists || fi.Length < MinValidModelBytes)
                    throw new InvalidDataException($"ダウンロードしたファイルサイズが不正です ({fi.Length} bytes)。");

                File.Move(tmpPath, destPath, overwrite: true);
                doneBytesAccum += fileRead;
                installedCount++;
            }
            catch
            {
                if (File.Exists(tmpPath))
                {
                    try { File.Delete(tmpPath); } catch { }
                }
                throw;
            }
        }

        string msg = $"インストール完了 ({installedCount} 件)";
        progress?.Report((100, msg));
        ModelsStateChanged?.Invoke();
        return new PoseModelDownloadResult(true, msg, installedCount);
    }
}
