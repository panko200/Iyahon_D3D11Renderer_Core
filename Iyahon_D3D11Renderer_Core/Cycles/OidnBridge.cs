using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.Direct3D11;
using Vortice.DXGI;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Cycles;

/// <summary>
/// Optional Intel Open Image Denoise (OIDN 2.x) dynamic P/Invoke bridge.
/// Uses explicit DLL-dir search loading with zero compile-time or runtime DLL hard dependency.
/// Supports GPU (CUDA/HIP/SYCL) and CPU OIDN buffers with per-resolution filter caching.
/// If OpenImageDenoise.dll is not installed, gracefully returns false and falls back to GPU SVGF A-Trous.
/// </summary>
public sealed class OidnBridge : IDisposable
{
    private const int OIDN_DEVICE_TYPE_DEFAULT = 0;
    private const int OIDN_DEVICE_TYPE_CPU = 1;
    private const int OIDN_FORMAT_FLOAT3 = 3;

    private const uint LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR = 0x00000100;
    private const uint LOAD_LIBRARY_SEARCH_DEFAULT_DIRS = 0x00001000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadLibraryExW(string lpLibFileName, nint hFile, uint dwFlags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint OidnNewDeviceDel(int type);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void OidnCommitDeviceDel(nint device);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void OidnReleaseDeviceDel(nint device);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int OidnGetDeviceErrorDel(nint device, out nint outMessage);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int OidnGetDeviceIntDel(nint device, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint OidnNewBufferDel(nint device, nuint byteSize);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void OidnWriteBufferDel(nint buffer, nuint byteOffset, nuint byteSize, nint srcHostPtr);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void OidnReadBufferDel(nint buffer, nuint byteOffset, nuint byteSize, nint dstHostPtr);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void OidnReleaseBufferDel(nint buffer);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint OidnNewFilterDel(nint device, [MarshalAs(UnmanagedType.LPUTF8Str)] string type);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void OidnSetFilterImageDel(
        nint filter,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        nint buffer,
        int format,
        nuint width,
        nuint height,
        nuint byteOffset,
        nuint pixelByteStride,
        nuint rowByteStride);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void OidnSetFilterBoolDel(
        nint filter,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.I1)] bool value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void OidnCommitFilterDel(nint filter);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void OidnExecuteFilterDel(nint filter);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void OidnReleaseFilterDel(nint filter);

    private static volatile int _reloadVersion;

    private readonly object _lock = new();
    private nint _libHandle;
    private string _loadedPath = string.Empty;
    private bool _loadAttempted;
    private bool _isAvailable;
    private int _seenReloadVersion = -1;

    private OidnNewDeviceDel? _newDevice;
    private OidnCommitDeviceDel? _commitDevice;
    private OidnReleaseDeviceDel? _releaseDevice;
    private OidnGetDeviceErrorDel? _getDeviceError;
    private OidnGetDeviceIntDel? _getDeviceInt;
    private OidnNewBufferDel? _newBuffer;
    private OidnWriteBufferDel? _writeBuffer;
    private OidnReadBufferDel? _readBuffer;
    private OidnReleaseBufferDel? _releaseBuffer;
    private OidnNewFilterDel? _newFilter;
    private OidnSetFilterImageDel? _setFilterImage;
    private OidnSetFilterBoolDel? _setFilterBool;
    private OidnCommitFilterDel? _commitFilter;
    private OidnExecuteFilterDel? _executeFilter;
    private OidnReleaseFilterDel? _releaseFilter;

    // Cached OIDN device/filter/buffers per resolution (avoids reloading UNet weights every frame)
    private nint _oidnDevice;
    private nint _oidnFilter;
    private nint _oidnAlbedoFilter;
    private nint _oidnNormalFilter;
    private nint _bufColor;
    private nint _bufAlbedo;
    private nint _bufNormal;
    private nint _bufOutput;
    private int _filterW;
    private int _filterH;
    private int _activeDeviceType;
    private bool _forceCpuFallback;

    private static string _lastRuntimeStatus = string.Empty;
    private static string _lastPerfLine = string.Empty;

    public static string LastRuntimeStatus
    {
        get => System.Threading.Volatile.Read(ref _lastRuntimeStatus);
        internal set => System.Threading.Volatile.Write(ref _lastRuntimeStatus, value ?? string.Empty);
    }

    public static string LastPerfLine
    {
        get => System.Threading.Volatile.Read(ref _lastPerfLine);
        internal set => System.Threading.Volatile.Write(ref _lastPerfLine, value ?? string.Empty);
    }

    public string ActiveDeviceName => FormatDeviceType(_activeDeviceType);
    public string LastError { get; private set; } = string.Empty;

    // Reusable CPU staging textures & pixel buffers
    private int _stagingW;
    private int _stagingH;
    private ID3D11Texture2D? _stgAccum;
    private ID3D11Texture2D? _stgStats;
    private ID3D11Texture2D? _stgAlbedo;
    private ID3D11Texture2D? _stgNormal;

    private float[] _colorBuf = Array.Empty<float>();
    private float[] _albedoBuf = Array.Empty<float>();
    private float[] _normalBuf = Array.Empty<float>();
    private float[] _outputBuf = Array.Empty<float>();
    private float[] _alphaBuf = Array.Empty<float>();
    private Half[] _uploadHalfBuf = Array.Empty<Half>();

    /// <summary>
    /// Notifies active OidnBridge instances to re-probe OpenImageDenoise.dll after automatic download.
    /// </summary>
    public static void NotifyInstalled() => Interlocked.Increment(ref _reloadVersion);

    /// <summary>
    /// Returns the preferred directory for automatic OpenImageDenoise.dll installation.
    /// Prefers the portable "oidn" subfolder next to the plugin DLL if writable, otherwise LocalAppData.
    /// </summary>
    public static string GetDefaultInstallDirectory()
    {
        string? asmDir = Path.GetDirectoryName(typeof(OidnBridge).Assembly.Location);
        if (!string.IsNullOrEmpty(asmDir))
        {
            string pluginOidnDir = Path.Combine(asmDir, "oidn");
            if (IsDirectoryWritable(pluginOidnDir))
            {
                return pluginOidnDir;
            }
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Iyahon_D3D11Renderer_Core",
            "oidn");
    }

    private static bool IsDirectoryWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, $".write_test_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Returns a human-readable OIDN availability status string for Settings UI.
    /// </summary>
    public static string GetStatusMessage(string? customDllPath)
    {
        string baseMsg = TryResolveLibraryPath(customDllPath, out string resolved)
            ? $"OIDN 導入済み: {resolved}"
            : "OIDN 未導入（「自動ダウンロード」ボタンで導入できます。未導入時は内蔵 GPU SVGF で動作）";

        string rt = LastRuntimeStatus;
        string perf = LastPerfLine;
        string res = string.IsNullOrEmpty(rt) ? baseMsg : $"{baseMsg}\n{rt}";
        return string.IsNullOrEmpty(perf) ? res : $"{res}\n直近の速度: {perf}";
    }

    public static bool TryResolveLibraryPath(string? customDllPath, out string resolvedPath)
    {
        if (!string.IsNullOrWhiteSpace(customDllPath) && File.Exists(customDllPath))
        {
            resolvedPath = customDllPath;
            return true;
        }

        string? asmDir = Path.GetDirectoryName(typeof(OidnBridge).Assembly.Location);
        if (!string.IsNullOrEmpty(asmDir))
        {
            string localDll = Path.Combine(asmDir, "OpenImageDenoise.dll");
            if (File.Exists(localDll))
            {
                resolvedPath = localDll;
                return true;
            }
            string subDll = Path.Combine(asmDir, "oidn", "OpenImageDenoise.dll");
            if (File.Exists(subDll))
            {
                resolvedPath = subDll;
                return true;
            }
        }

        string appDataDll = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Iyahon_D3D11Renderer_Core",
            "oidn",
            "OpenImageDenoise.dll");
        if (File.Exists(appDataDll))
        {
            resolvedPath = appDataDll;
            return true;
        }

        resolvedPath = string.Empty;
        return false;
    }

    private static nint TryLoadWithSiblingSearch(string fullPath)
    {
        string normalizedFull = Path.GetFullPath(fullPath);
        nint handle = LoadLibraryExW(
            normalizedFull,
            0,
            LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
        if (handle != 0)
        {
            return handle;
        }

        NativeLibrary.TryLoad(normalizedFull, out handle);
        return handle;
    }

    private bool EnsureLoaded(string? customDllPath)
    {
        lock (_lock)
        {
            string normalized = customDllPath?.Trim() ?? string.Empty;
            int currentVer = _reloadVersion;
            if (_loadAttempted &&
                _seenReloadVersion == currentVer &&
                string.Equals(_loadedPath, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return _isAvailable;
            }

            ReleaseOidnSession();
            UnloadLibrary();
            _loadAttempted = true;
            _seenReloadVersion = currentVer;
            _loadedPath = normalized;
            _isAvailable = false;

            nint handle = 0;
            if (!string.IsNullOrEmpty(normalized) && File.Exists(normalized))
            {
                handle = TryLoadWithSiblingSearch(normalized);
            }
            if (handle == 0 && TryResolveLibraryPath(null, out string localPath))
            {
                handle = TryLoadWithSiblingSearch(localPath);
            }
            if (handle == 0)
            {
                NativeLibrary.TryLoad("OpenImageDenoise.dll", out handle);
            }
            if (handle == 0)
            {
                return false;
            }

            try
            {
                _newDevice = GetProc<OidnNewDeviceDel>(handle, "oidnNewDevice");
                _commitDevice = GetProc<OidnCommitDeviceDel>(handle, "oidnCommitDevice");
                _releaseDevice = GetProc<OidnReleaseDeviceDel>(handle, "oidnReleaseDevice");
                _getDeviceError = GetProc<OidnGetDeviceErrorDel>(handle, "oidnGetDeviceError");
                _getDeviceInt = GetProc<OidnGetDeviceIntDel>(handle, "oidnGetDeviceInt");
                _newBuffer = GetProc<OidnNewBufferDel>(handle, "oidnNewBuffer");
                _writeBuffer = GetProc<OidnWriteBufferDel>(handle, "oidnWriteBuffer");
                _readBuffer = GetProc<OidnReadBufferDel>(handle, "oidnReadBuffer");
                _releaseBuffer = GetProc<OidnReleaseBufferDel>(handle, "oidnReleaseBuffer");
                _newFilter = GetProc<OidnNewFilterDel>(handle, "oidnNewFilter");
                _setFilterImage = GetProc<OidnSetFilterImageDel>(handle, "oidnSetFilterImage");
                _setFilterBool = GetProc<OidnSetFilterBoolDel>(handle, "oidnSetFilterBool");
                _commitFilter = GetProc<OidnCommitFilterDel>(handle, "oidnCommitFilter");
                _executeFilter = GetProc<OidnExecuteFilterDel>(handle, "oidnExecuteFilter");
                _releaseFilter = GetProc<OidnReleaseFilterDel>(handle, "oidnReleaseFilter");

                if (_newDevice == null || _commitDevice == null || _releaseDevice == null ||
                    _getDeviceError == null || _newBuffer == null || _writeBuffer == null ||
                    _readBuffer == null || _releaseBuffer == null || _newFilter == null ||
                    _setFilterImage == null || _setFilterBool == null || _commitFilter == null ||
                    _executeFilter == null || _releaseFilter == null)
                {
                    NativeLibrary.Free(handle);
                    return false;
                }

                _libHandle = handle;
                _isAvailable = true;
                return true;
            }
            catch
            {
                NativeLibrary.Free(handle);
                return false;
            }
        }
    }

    private bool CheckDeviceError(nint dev)
    {
        int err = _getDeviceError!(dev, out nint msgPtr);
        if (err == 0) return true;
        string? msg = msgPtr != 0 ? Marshal.PtrToStringUTF8(msgPtr) : null;
        LastError = string.IsNullOrWhiteSpace(msg) ? $"OIDN Error {err}" : msg;
        return false;
    }

    private nint CreateAndCommitDevice(out int deviceType)
    {
        deviceType = 0;
        if (!_forceCpuFallback)
        {
            nint devDef = _newDevice!(OIDN_DEVICE_TYPE_DEFAULT);
            if (devDef != 0)
            {
                _commitDevice!(devDef);
                if (CheckDeviceError(devDef))
                {
                    deviceType = _getDeviceInt != null ? _getDeviceInt(devDef, "type") : 0;
                    LastError = string.Empty;
                    return devDef;
                }
                try { _releaseDevice!(devDef); } catch { }
            }
        }

        // Fall back explicitly to CPU device if default backend init fails or GPU OOM occurs
        nint dev = _newDevice!(OIDN_DEVICE_TYPE_CPU);
        if (dev == 0)
        {
            LastError = "oidnNewDevice(CPU) returned null";
            return 0;
        }
        _commitDevice!(dev);
        if (!CheckDeviceError(dev))
        {
            try { _releaseDevice!(dev); } catch { }
            return 0;
        }
        deviceType = _getDeviceInt != null ? _getDeviceInt(dev, "type") : OIDN_DEVICE_TYPE_CPU;
        LastError = string.Empty;
        return dev;
    }

    private static string FormatDeviceType(int devType) => devType switch
    {
        1 => "CPU",
        2 => "SYCL GPU",
        3 => "CUDA GPU",
        4 => "HIP GPU",
        5 => "Metal GPU",
        _ => $"OIDN Device ({devType})",
    };

    /// <summary>
    /// Verifies that OpenImageDenoise.dll and its sibling dependencies load and initialize a device cleanly.
    /// </summary>
    public static bool TryProbe(string? customDllPath, out string info)
    {
        using var probe = new OidnBridge();
        if (!probe.EnsureLoaded(customDllPath))
        {
            info = "OpenImageDenoise.dll の読み込みに失敗しました（依存DLL不足の可能性があります）。";
            return false;
        }

        nint dev = 0;
        try
        {
            dev = probe.CreateAndCommitDevice(out int devType);
            if (dev == 0)
            {
                info = "OIDN デバイスの初期化に失敗しました。";
                return false;
            }
            info = FormatDeviceType(devType);
            return true;
        }
        catch (Exception ex)
        {
            info = ex.Message;
            return false;
        }
        finally
        {
            if (dev != 0)
            {
                try { probe._releaseDevice?.Invoke(dev); } catch { }
            }
        }
    }

    private static T? GetProc<T>(nint lib, string exportName) where T : Delegate
    {
        if (!NativeLibrary.TryGetExport(lib, exportName, out nint addr) || addr == 0)
        {
            return null;
        }
        return Marshal.GetDelegateForFunctionPointer<T>(addr);
    }

    private bool EnsureSession(int width, int height)
    {
        if (_oidnDevice != 0 && _oidnFilter != 0 &&
            _bufColor != 0 && _bufAlbedo != 0 && _bufNormal != 0 && _bufOutput != 0 &&
            _filterW == width && _filterH == height)
        {
            return true;
        }

        ReleaseFilterAndBuffers();

        if (_oidnDevice == 0)
        {
            _oidnDevice = CreateAndCommitDevice(out _activeDeviceType);
            if (_oidnDevice == 0) return false;
        }

        _oidnFilter = _newFilter!(_oidnDevice, "RT");
        if (_oidnFilter == 0)
        {
            LastError = "oidnNewFilter(RT) failed";
            ReleaseOidnSession();
            return false;
        }

        nuint w = (nuint)width;
        nuint h = (nuint)height;
        nuint pixelStride = 3 * sizeof(float);
        nuint rowStride = w * pixelStride;
        nuint byteSize = w * h * pixelStride;

        _bufColor = _newBuffer!(_oidnDevice, byteSize);
        _bufAlbedo = _newBuffer(_oidnDevice, byteSize);
        _bufNormal = _newBuffer(_oidnDevice, byteSize);
        _bufOutput = _newBuffer(_oidnDevice, byteSize);

        if (_bufColor == 0 || _bufAlbedo == 0 || _bufNormal == 0 || _bufOutput == 0)
        {
            CheckDeviceError(_oidnDevice);
            ReleaseOidnSession();
            return false;
        }

        _setFilterImage!(_oidnFilter, "color", _bufColor, OIDN_FORMAT_FLOAT3, w, h, 0, pixelStride, rowStride);
        _setFilterImage(_oidnFilter, "albedo", _bufAlbedo, OIDN_FORMAT_FLOAT3, w, h, 0, pixelStride, rowStride);
        _setFilterImage(_oidnFilter, "normal", _bufNormal, OIDN_FORMAT_FLOAT3, w, h, 0, pixelStride, rowStride);
        _setFilterImage(_oidnFilter, "output", _bufOutput, OIDN_FORMAT_FLOAT3, w, h, 0, pixelStride, rowStride);

        _setFilterBool!(_oidnFilter, "hdr", true);

        // Prefilter stochastic albedo and normal AOVs in-place so OIDN sees clean auxiliary buffers
        _oidnAlbedoFilter = _newFilter(_oidnDevice, "RT");
        if (_oidnAlbedoFilter != 0)
        {
            _setFilterImage(_oidnAlbedoFilter, "albedo", _bufAlbedo, OIDN_FORMAT_FLOAT3, w, h, 0, pixelStride, rowStride);
            _setFilterImage(_oidnAlbedoFilter, "output", _bufAlbedo, OIDN_FORMAT_FLOAT3, w, h, 0, pixelStride, rowStride);
            _commitFilter!(_oidnAlbedoFilter);
            if (!CheckDeviceError(_oidnDevice))
            {
                try { _releaseFilter!(_oidnAlbedoFilter); } catch { }
                _oidnAlbedoFilter = 0;
            }
        }

        _oidnNormalFilter = _newFilter(_oidnDevice, "RT");
        if (_oidnNormalFilter != 0)
        {
            _setFilterImage(_oidnNormalFilter, "normal", _bufNormal, OIDN_FORMAT_FLOAT3, w, h, 0, pixelStride, rowStride);
            _setFilterImage(_oidnNormalFilter, "output", _bufNormal, OIDN_FORMAT_FLOAT3, w, h, 0, pixelStride, rowStride);
            _commitFilter!(_oidnNormalFilter);
            if (!CheckDeviceError(_oidnDevice))
            {
                try { _releaseFilter!(_oidnNormalFilter); } catch { }
                _oidnNormalFilter = 0;
            }
        }

        bool hasCleanAux = _oidnAlbedoFilter != 0 && _oidnNormalFilter != 0;
        if (!hasCleanAux)
        {
            if (_oidnAlbedoFilter != 0) { try { _releaseFilter!(_oidnAlbedoFilter); } catch { } _oidnAlbedoFilter = 0; }
            if (_oidnNormalFilter != 0) { try { _releaseFilter!(_oidnNormalFilter); } catch { } _oidnNormalFilter = 0; }
        }

        _setFilterBool(_oidnFilter, "cleanAux", hasCleanAux);
        _commitFilter!(_oidnFilter);

        if (!CheckDeviceError(_oidnDevice))
        {
            ReleaseOidnSession();
            return false;
        }

        _filterW = width;
        _filterH = height;
        return true;
    }

    /// <summary>
    /// Reads noisy HDR accumulation + AOVs from GPU textures, runs OIDN RT filter,
    /// and uploads premultiplied denoised HDR result into dstPingATex (R16G16B16A16_Float).
    /// Returns false if OIDN is unavailable or fails.
    /// </summary>
    public bool TryDenoise(
        ID3D11Device d3d,
        ID3D11DeviceContext ctx,
        int width,
        int height,
        ID3D11Texture2D accumTex,
        ID3D11Texture2D statsTex,
        ID3D11Texture2D albedoTex,
        ID3D11Texture2D normalDepthTex,
        ID3D11Texture2D dstPingATex,
        string? customDllPath)
    {
        if (width <= 0 || height <= 0) return false;
        if (!EnsureLoaded(customDllPath)) return false;

        EnsureStagingTextures(d3d, width, height);
        if (_stgAccum == null || _stgStats == null || _stgAlbedo == null || _stgNormal == null)
        {
            return false;
        }

        int pixelCount = width * height;
        EnsureBuffers(pixelCount);

        ctx.CopyResource(_stgAccum, accumTex);
        ctx.CopyResource(_stgStats, statsTex);
        ctx.CopyResource(_stgAlbedo, albedoTex);
        ctx.CopyResource(_stgNormal, normalDepthTex);

        // Read RGBA32F accum & stats -> un-premultiply RGB by alpha and divide by max(spp, 1)
        ReadAccumAndStats(ctx, width, height, _stgAccum, _stgStats, _colorBuf, _alphaBuf);
        ReadHalf3Texture(ctx, width, height, _stgAlbedo, _albedoBuf, decodeNormal: false);
        ReadHalf3Texture(ctx, width, height, _stgNormal, _normalBuf, decodeNormal: true);

        lock (_lock)
        {
            GCHandle hColor = default, hAlbedo = default, hNormal = default, hOutput = default;
            try
            {
                nuint byteSize = (nuint)pixelCount * 3 * sizeof(float);
                hColor = GCHandle.Alloc(_colorBuf, GCHandleType.Pinned);
                hAlbedo = GCHandle.Alloc(_albedoBuf, GCHandleType.Pinned);
                hNormal = GCHandle.Alloc(_normalBuf, GCHandleType.Pinned);
                hOutput = GCHandle.Alloc(_outputBuf, GCHandleType.Pinned);

                bool succeeded = false;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    if (!EnsureSession(width, height))
                    {
                        if (!_forceCpuFallback)
                        {
                            _forceCpuFallback = true;
                            ReleaseOidnSession();
                            continue;
                        }
                        return false;
                    }

                    _writeBuffer!(_bufColor, 0, byteSize, hColor.AddrOfPinnedObject());
                    _writeBuffer(_bufAlbedo, 0, byteSize, hAlbedo.AddrOfPinnedObject());
                    _writeBuffer(_bufNormal, 0, byteSize, hNormal.AddrOfPinnedObject());

                    if (_oidnAlbedoFilter != 0 && _oidnNormalFilter != 0)
                    {
                        _executeFilter!(_oidnAlbedoFilter);
                        _executeFilter(_oidnNormalFilter);
                        if (!CheckDeviceError(_oidnDevice))
                        {
                            ReleaseOidnSession();
                            if (_activeDeviceType != OIDN_DEVICE_TYPE_CPU && !_forceCpuFallback)
                            {
                                _forceCpuFallback = true;
                                continue;
                            }
                            return false;
                        }
                    }

                    _executeFilter!(_oidnFilter);
                    if (!CheckDeviceError(_oidnDevice))
                    {
                        ReleaseOidnSession();
                        if (_activeDeviceType != OIDN_DEVICE_TYPE_CPU && !_forceCpuFallback)
                        {
                            _forceCpuFallback = true;
                            continue;
                        }
                        return false;
                    }

                    _readBuffer!(_bufOutput, 0, byteSize, hOutput.AddrOfPinnedObject());
                    if (!CheckDeviceError(_oidnDevice))
                    {
                        ReleaseOidnSession();
                        if (_activeDeviceType != OIDN_DEVICE_TYPE_CPU && !_forceCpuFallback)
                        {
                            _forceCpuFallback = true;
                            continue;
                        }
                        return false;
                    }

                    succeeded = true;
                    break;
                }

                if (!succeeded) return false;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                ReleaseOidnSession();
                return false;
            }
            finally
            {
                if (hColor.IsAllocated) hColor.Free();
                if (hAlbedo.IsAllocated) hAlbedo.Free();
                if (hNormal.IsAllocated) hNormal.Free();
                if (hOutput.IsAllocated) hOutput.Free();
            }
        }

        // Repack denoised RGB + preserved alpha as premultiplied R16G16B16A16_Float into dstPingATex
        for (int i = 0; i < pixelCount; i++)
        {
            float a = _alphaBuf[i];
            int idx3 = i * 3;
            int idx4 = i * 4;
            float r = MathF.Max(0f, _outputBuf[idx3 + 0]) * a;
            float g = MathF.Max(0f, _outputBuf[idx3 + 1]) * a;
            float b = MathF.Max(0f, _outputBuf[idx3 + 2]) * a;
            _uploadHalfBuf[idx4 + 0] = (Half)r;
            _uploadHalfBuf[idx4 + 1] = (Half)g;
            _uploadHalfBuf[idx4 + 2] = (Half)b;
            _uploadHalfBuf[idx4 + 3] = (Half)a;
        }

        GCHandle hUpload = GCHandle.Alloc(_uploadHalfBuf, GCHandleType.Pinned);
        try
        {
            int rowBytes = width * 4 * 2;
            ctx.UpdateSubresource(dstPingATex, 0, null, hUpload.AddrOfPinnedObject(), rowBytes, 0);
        }
        finally
        {
            hUpload.Free();
        }

        return true;
    }

    private void EnsureStagingTextures(ID3D11Device d3d, int width, int height)
    {
        if (_stgAccum != null && _stagingW == width && _stagingH == height) return;

        ReleaseStagingTextures();
        _stagingW = width;
        _stagingH = height;

        _stgAccum = CreateStaging(d3d, width, height, Format.R32G32B32A32_Float);
        _stgStats = CreateStaging(d3d, width, height, Format.R32G32B32A32_Float);
        _stgAlbedo = CreateStaging(d3d, width, height, Format.R16G16B16A16_Float);
        _stgNormal = CreateStaging(d3d, width, height, Format.R16G16B16A16_Float);
    }

    private static ID3D11Texture2D CreateStaging(ID3D11Device d3d, int w, int h, Format fmt)
    {
        return d3d.CreateTexture2D(new Texture2DDescription
        {
            Width = w,
            Height = h,
            MipLevels = 1,
            ArraySize = 1,
            Format = fmt,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None,
        });
    }

    private void EnsureBuffers(int pixelCount)
    {
        int rgbLen = pixelCount * 3;
        int rgbaLen = pixelCount * 4;
        if (_colorBuf.Length < rgbLen)
        {
            _colorBuf = new float[rgbLen];
            _albedoBuf = new float[rgbLen];
            _normalBuf = new float[rgbLen];
            _outputBuf = new float[rgbLen];
        }
        if (_alphaBuf.Length < pixelCount)
        {
            _alphaBuf = new float[pixelCount];
        }
        if (_uploadHalfBuf.Length < rgbaLen)
        {
            _uploadHalfBuf = new Half[rgbaLen];
        }
    }

    private static unsafe void ReadAccumAndStats(
        ID3D11DeviceContext ctx,
        int width,
        int height,
        ID3D11Texture2D stgAccum,
        ID3D11Texture2D stgStats,
        float[] dstRgb,
        float[] dstAlpha)
    {
        var mapAccum = ctx.Map(stgAccum, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        var mapStats = ctx.Map(stgStats, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            byte* pAccBase = (byte*)mapAccum.DataPointer;
            byte* pStBase = (byte*)mapStats.DataPointer;
            for (int y = 0; y < height; y++)
            {
                float* rowAcc = (float*)(pAccBase + (nuint)y * (nuint)mapAccum.RowPitch);
                float* rowSt = (float*)(pStBase + (nuint)y * (nuint)mapStats.RowPitch);
                int rowPixel = y * width;
                for (int x = 0; x < width; x++)
                {
                    int srcIdx = x * 4;
                    float spp = MathF.Max(rowSt[srcIdx + 2], 1.0f);
                    float invSpp = 1.0f / spp;
                    float r = rowAcc[srcIdx + 0] * invSpp;
                    float g = rowAcc[srcIdx + 1] * invSpp;
                    float b = rowAcc[srcIdx + 2] * invSpp;
                    float a = Math.Clamp(rowAcc[srcIdx + 3] * invSpp, 0.0f, 1.0f);

                    // Un-premultiply color so OIDN receives straight HDR radiance without fringe darkening
                    if (a > 1e-4f && a < 0.999f)
                    {
                        float invA = 1.0f / a;
                        r *= invA;
                        g *= invA;
                        b *= invA;
                    }

                    int p = rowPixel + x;
                    dstAlpha[p] = a;
                    int dstIdx = p * 3;
                    dstRgb[dstIdx + 0] = float.IsFinite(r) ? r : 0f;
                    dstRgb[dstIdx + 1] = float.IsFinite(g) ? g : 0f;
                    dstRgb[dstIdx + 2] = float.IsFinite(b) ? b : 0f;
                }
            }
        }
        finally
        {
            ctx.Unmap(stgStats, 0);
            ctx.Unmap(stgAccum, 0);
        }
    }

    private static unsafe void ReadHalf3Texture(
        ID3D11DeviceContext ctx,
        int width,
        int height,
        ID3D11Texture2D stgTex,
        float[] dstRgb,
        bool decodeNormal)
    {
        var map = ctx.Map(stgTex, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            byte* pBase = (byte*)map.DataPointer;
            for (int y = 0; y < height; y++)
            {
                ushort* row = (ushort*)(pBase + (nuint)y * (nuint)map.RowPitch);
                int rowPixel = y * width;
                for (int x = 0; x < width; x++)
                {
                    int srcIdx = x * 4;
                    float x0 = (float)BitConverter.UInt16BitsToHalf(row[srcIdx + 0]);
                    float y0 = (float)BitConverter.UInt16BitsToHalf(row[srcIdx + 1]);
                    float z0 = (float)BitConverter.UInt16BitsToHalf(row[srcIdx + 2]);
                    if (decodeNormal)
                    {
                        // Shader stores normalized normals directly; sanitize NaN/Inf and normalize
                        if (!float.IsFinite(x0) || !float.IsFinite(y0) || !float.IsFinite(z0))
                        {
                            x0 = 0f; y0 = 0f; z0 = 1f;
                        }
                        float len = MathF.Sqrt(x0 * x0 + y0 * y0 + z0 * z0);
                        if (len > 1e-4f)
                        {
                            float inv = 1.0f / len;
                            x0 *= inv; y0 *= inv; z0 *= inv;
                        }
                    }
                    else
                    {
                        x0 = float.IsFinite(x0) ? Math.Clamp(x0, 0f, 1f) : 0f;
                        y0 = float.IsFinite(y0) ? Math.Clamp(y0, 0f, 1f) : 0f;
                        z0 = float.IsFinite(z0) ? Math.Clamp(z0, 0f, 1f) : 0f;
                    }

                    int dstIdx = (rowPixel + x) * 3;
                    dstRgb[dstIdx + 0] = x0;
                    dstRgb[dstIdx + 1] = y0;
                    dstRgb[dstIdx + 2] = z0;
                }
            }
        }
        finally
        {
            ctx.Unmap(stgTex, 0);
        }
    }

    private void ReleaseStagingTextures()
    {
        _stgAccum?.Dispose(); _stgAccum = null;
        _stgStats?.Dispose(); _stgStats = null;
        _stgAlbedo?.Dispose(); _stgAlbedo = null;
        _stgNormal?.Dispose(); _stgNormal = null;
    }

    private void ReleaseFilterAndBuffers()
    {
        if (_oidnAlbedoFilter != 0) { try { _releaseFilter?.Invoke(_oidnAlbedoFilter); } catch { } _oidnAlbedoFilter = 0; }
        if (_oidnNormalFilter != 0) { try { _releaseFilter?.Invoke(_oidnNormalFilter); } catch { } _oidnNormalFilter = 0; }
        if (_oidnFilter != 0) { try { _releaseFilter?.Invoke(_oidnFilter); } catch { } _oidnFilter = 0; }
        if (_bufColor != 0) { try { _releaseBuffer?.Invoke(_bufColor); } catch { } _bufColor = 0; }
        if (_bufAlbedo != 0) { try { _releaseBuffer?.Invoke(_bufAlbedo); } catch { } _bufAlbedo = 0; }
        if (_bufNormal != 0) { try { _releaseBuffer?.Invoke(_bufNormal); } catch { } _bufNormal = 0; }
        if (_bufOutput != 0) { try { _releaseBuffer?.Invoke(_bufOutput); } catch { } _bufOutput = 0; }
        _filterW = 0;
        _filterH = 0;
    }

    private void ReleaseOidnSession()
    {
        ReleaseFilterAndBuffers();
        if (_oidnDevice != 0) { try { _releaseDevice?.Invoke(_oidnDevice); } catch { } _oidnDevice = 0; }
        _activeDeviceType = 0;
    }

    private void UnloadLibrary()
    {
        ReleaseOidnSession();
        _forceCpuFallback = false;
        if (_libHandle != 0)
        {
            try { NativeLibrary.Free(_libHandle); } catch { }
            _libHandle = 0;
        }
        _newDevice = null;
        _commitDevice = null;
        _releaseDevice = null;
        _getDeviceError = null;
        _getDeviceInt = null;
        _newBuffer = null;
        _writeBuffer = null;
        _readBuffer = null;
        _releaseBuffer = null;
        _newFilter = null;
        _setFilterImage = null;
        _setFilterBool = null;
        _commitFilter = null;
        _executeFilter = null;
        _releaseFilter = null;
        _isAvailable = false;
    }

    public void Dispose()
    {
        ReleaseStagingTextures();
        lock (_lock)
        {
            UnloadLibrary();
        }
    }
}
