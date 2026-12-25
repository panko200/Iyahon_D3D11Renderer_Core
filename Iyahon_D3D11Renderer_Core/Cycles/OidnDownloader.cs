using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Cycles;

public readonly record struct OidnDownloadResult(
    bool Success,
    string InstalledDllPath,
    string Version,
    string Message);

/// <summary>
/// Downloads, extracts, and verifies Intel Open Image Denoise (Windows x64)
/// directly from official RenderKit/oidn GitHub Releases.
/// </summary>
public static class OidnDownloader
{
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/RenderKit/oidn/releases/latest";
    private const string FallbackVersion = "v2.5.1";
    private const string FallbackDownloadUrl = "https://github.com/RenderKit/oidn/releases/download/v2.5.1/oidn-2.5.1.x64.windows.zip";

    public static async Task<OidnDownloadResult> DownloadAndInstallAsync(
        IProgress<(double Percent, string Message)>? progress = null,
        string? targetDirectoryOverride = null,
        CancellationToken ct = default)
    {
        string installDir = string.IsNullOrWhiteSpace(targetDirectoryOverride)
            ? OidnBridge.GetDefaultInstallDirectory()
            : Path.GetFullPath(targetDirectoryOverride);

        Directory.CreateDirectory(installDir);
        string tmpZip = Path.Combine(installDir, $"oidn_dl_{Guid.NewGuid():N}.zip.tmp");

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Iyahon_D3D11Renderer_Core/1.0");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        progress?.Report((0, "最新バージョンを確認中..."));
        var (version, downloadUrl) = await ResolveLatestReleaseAsync(http, ct).ConfigureAwait(false);

        try
        {
            progress?.Report((2, $"OIDN {version} をダウンロード開始..."));
            await DownloadFileAsync(http, downloadUrl, tmpZip, version, progress, ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            progress?.Report((88, "DLL を展開中..."));

            string? restartNeededFile = null;
            await Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(tmpZip);
                foreach (var entry in archive.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(entry.Name)) continue;

                    string norm = entry.FullName.Replace('\\', '/');
                    string fileName = Path.GetFileName(entry.FullName);
                    if (string.IsNullOrEmpty(fileName)) continue;

                    bool isBinDll = norm.Contains("/bin/", StringComparison.OrdinalIgnoreCase) &&
                                    fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
                    bool isLicense = fileName.Equals("LICENSE.txt", StringComparison.OrdinalIgnoreCase);
                    if (!isBinDll && !isLicense) continue;

                    string destPath = Path.Combine(installDir, fileName);
                    string stagingPath = destPath + ".new";
                    try
                    {
                        entry.ExtractToFile(stagingPath, overwrite: true);
                        try
                        {
                            File.Move(stagingPath, destPath, overwrite: true);
                        }
                        catch (IOException) when (File.Exists(destPath))
                        {
                            var existingInfo = new FileInfo(destPath);
                            var newInfo = new FileInfo(stagingPath);
                            if (existingInfo.Length == newInfo.Length)
                            {
                                // Same DLL already loaded in memory; keep safely.
                                File.Delete(stagingPath);
                            }
                            else
                            {
                                File.Delete(stagingPath);
                                restartNeededFile ??= fileName;
                            }
                        }
                        catch (UnauthorizedAccessException) when (File.Exists(destPath))
                        {
                            var existingInfo = new FileInfo(destPath);
                            var newInfo = new FileInfo(stagingPath);
                            File.Delete(stagingPath);
                            if (existingInfo.Length != newInfo.Length)
                            {
                                restartNeededFile ??= fileName;
                            }
                        }
                    }
                    finally
                    {
                        if (File.Exists(stagingPath))
                        {
                            try { File.Delete(stagingPath); } catch { }
                        }
                    }
                }
            }, ct).ConfigureAwait(false);

            if (restartNeededFile != null)
            {
                return new OidnDownloadResult(
                    false,
                    Path.Combine(installDir, "OpenImageDenoise.dll"),
                    version,
                    $"既存の {restartNeededFile} が使用中のため更新できませんでした。YMM4 を再起動して再度お試しください。");
            }

            string installedDllPath = Path.Combine(installDir, "OpenImageDenoise.dll");
            if (!File.Exists(installedDllPath))
            {
                return new OidnDownloadResult(
                    false,
                    installedDllPath,
                    version,
                    "アーカイブ内に OpenImageDenoise.dll が見つかりませんでした。");
            }

            progress?.Report((95, "OIDN 動作確認中..."));
            if (!OidnBridge.TryProbe(installedDllPath, out string devInfo))
            {
                return new OidnDownloadResult(
                    false,
                    installedDllPath,
                    version,
                    $"DLL の展開は完了しましたが、OIDN の初期化に失敗しました: {devInfo}");
            }

            OidnBridge.NotifyInstalled();
            string doneMsg = $"インストール完了 ({version} / {devInfo})";
            progress?.Report((100, doneMsg));
            return new OidnDownloadResult(true, installedDllPath, version, doneMsg);
        }
        finally
        {
            if (File.Exists(tmpZip))
            {
                try { File.Delete(tmpZip); } catch { }
            }
        }
    }

    private static async Task<(string Version, string Url)> ResolveLatestReleaseAsync(HttpClient http, CancellationToken ct)
    {
        try
        {
            using var apiCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            apiCts.CancelAfter(TimeSpan.FromSeconds(10));

            using var resp = await http.GetAsync(LatestReleaseApiUrl, HttpCompletionOption.ResponseContentRead, apiCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (FallbackVersion, FallbackDownloadUrl);
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(apiCts.Token).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: apiCts.Token).ConfigureAwait(false);
            var root = doc.RootElement;

            string version = root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String
                ? (tagEl.GetString() ?? FallbackVersion)
                : FallbackVersion;

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    if (!asset.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String) continue;
                    string? name = nameEl.GetString();
                    if (string.IsNullOrEmpty(name)) continue;

                    if (name.StartsWith("oidn-", StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith(".x64.windows.zip", StringComparison.OrdinalIgnoreCase) &&
                        !name.Contains("src", StringComparison.OrdinalIgnoreCase) &&
                        !name.Contains("dev", StringComparison.OrdinalIgnoreCase) &&
                        asset.TryGetProperty("browser_download_url", out var urlEl) &&
                        urlEl.ValueKind == JsonValueKind.String)
                    {
                        string? url = urlEl.GetString();
                        if (!string.IsNullOrEmpty(url))
                        {
                            return (version, url);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fall back silently on API failure, timeout, or GitHub rate limit
        }

        return (FallbackVersion, FallbackDownloadUrl);
    }

    private static async Task DownloadFileAsync(
        HttpClient http,
        string url,
        string dstPath,
        string version,
        IProgress<(double Percent, string Message)>? progress,
        CancellationToken ct)
    {
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long? totalBytes = resp.Content.Headers.ContentLength;
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

        byte[] buffer = new byte[65536];
        long downloaded = 0;
        long lastReportBytes = 0;
        int read;
        while ((read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            downloaded += read;

            if (downloaded - lastReportBytes >= 262144 || (totalBytes.HasValue && downloaded >= totalBytes.Value))
            {
                lastReportBytes = downloaded;
                double dlMb = downloaded / (1024.0 * 1024.0);
                if (totalBytes.HasValue && totalBytes.Value > 0)
                {
                    double totMb = totalBytes.Value / (1024.0 * 1024.0);
                    double rawPct = Math.Clamp((downloaded * 100.0) / totalBytes.Value, 0.0, 100.0);
                    progress?.Report((rawPct * 0.85, $"OIDN {version} ダウンロード中... {dlMb:F1} / {totMb:F1} MB ({rawPct:F0}%)"));
                }
                else
                {
                    progress?.Report((40, $"OIDN {version} ダウンロード中... {dlMb:F1} MB"));
                }
            }
        }
    }
}
