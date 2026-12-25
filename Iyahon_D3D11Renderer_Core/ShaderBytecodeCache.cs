using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vortice.D3DCompiler;

#nullable enable
namespace Iyahon_D3D11Renderer_Core;

internal readonly record struct ShaderCompileSpec(
    string CacheKey,
    string Source,
    string EntryPoint,
    string Profile,
    string SourceName = "inline_shader",
    ShaderFlags Flags = ShaderFlags.None);

/// <summary>
/// HLSL ソースのコンパイル済みバイトコードをメモリおよびディスクで永続キャッシュし、
/// 複数シェーダーの並列プリコンパイルに対応するヘルパー。
/// </summary>
internal static class ShaderBytecodeCache
{
    private static readonly ConcurrentDictionary<string, byte[]> _cache = new();
    private static readonly string DiskCacheDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Iyahon_D3D11Renderer_Core",
        "ShaderCache",
        "v1");

    private static int _diskCacheHits;
    private static int _coldCompileCount;
    private static int _diskDirEnsured;

    internal static int DiskCacheHits => Volatile.Read(ref _diskCacheHits);
    internal static int ColdCompileCount => Volatile.Read(ref _coldCompileCount);
    internal static string CacheDirectory => DiskCacheDir;

    internal static void ClearMemoryCacheForTest()
    {
        _cache.Clear();
    }

    internal static string ComputeDiskHash(
        string cacheKey,
        string source,
        string entryPoint,
        string profile,
        ShaderFlags shaderFlags)
    {
        string payload = $"{cacheKey}\0{entryPoint}\0{profile}\0{(int)shaderFlags}\0{source}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static void PrecompileBatch(params ShaderCompileSpec[] specs)
    {
        if (specs == null || specs.Length == 0)
            return;

        var missing = new List<ShaderCompileSpec>(specs.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < specs.Length; i++)
        {
            var s = specs[i];
            if (string.IsNullOrEmpty(s.CacheKey) || _cache.ContainsKey(s.CacheKey))
                continue;
            if (seen.Add(s.CacheKey))
                missing.Add(s);
        }

        if (missing.Count == 0)
            return;

        if (missing.Count == 1)
        {
            var s = missing[0];
            GetOrCompile(s.CacheKey, s.Source, s.EntryPoint, s.Profile, s.SourceName, s.Flags);
            return;
        }

        int maxDop = Math.Clamp(Environment.ProcessorCount, 2, 12);
        Parallel.For(0, missing.Count, new ParallelOptions { MaxDegreeOfParallelism = maxDop }, i =>
        {
            var s = missing[i];
            GetOrCompile(s.CacheKey, s.Source, s.EntryPoint, s.Profile, s.SourceName, s.Flags);
        });
    }

    public static byte[]? GetOrCompile(
        string cacheKey,
        string source,
        string entryPoint,
        string profile,
        string sourceName = "inline_shader",
        ShaderFlags shaderFlags = ShaderFlags.None)
    {
        if (_cache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        string? diskPath = null;
        try
        {
            string hash = ComputeDiskHash(cacheKey, source, entryPoint, profile, shaderFlags);
            diskPath = Path.Combine(DiskCacheDir, hash + ".dxbc");
            if (File.Exists(diskPath))
            {
                byte[] diskBytes = File.ReadAllBytes(diskPath);
                if (IsValidDxbc(diskBytes))
                {
                    Interlocked.Increment(ref _diskCacheHits);
                    _cache.TryAdd(cacheKey, diskBytes);
                    return diskBytes;
                }
            }
        }
        catch
        {
            diskPath = null;
        }

        try
        {
            using var blob = Compiler.Compile(
                source,
                entryPoint,
                sourceName,
                Array.Empty<Vortice.Direct3D.ShaderMacro>(),
                null!,
                profile,
                shaderFlags,
                EffectFlags.None);

            if (blob == null)
            {
                Debug.WriteLine($"[Iyahon_D3D11Renderer_Core] ShaderBytecodeCache: {cacheKey} ({entryPoint}/{profile}) returned null blob.");
                return null;
            }

            var bytes = blob.AsBytes().ToArray();
            Interlocked.Increment(ref _coldCompileCount);
            _cache.TryAdd(cacheKey, bytes);

            if (!string.IsNullOrEmpty(diskPath) && IsValidDxbc(bytes))
            {
                TryWriteDiskAtomic(diskPath, bytes);
            }
            return bytes;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Iyahon_D3D11Renderer_Core] ShaderBytecodeCache compile error ({cacheKey} / {entryPoint} / {profile}): {ex.Message}");
            return null;
        }
    }

    private static bool IsValidDxbc(byte[] bytes)
        => bytes.Length >= 32 &&
           bytes[0] == (byte)'D' &&
           bytes[1] == (byte)'X' &&
           bytes[2] == (byte)'B' &&
           bytes[3] == (byte)'C';

    private static void TryWriteDiskAtomic(string diskPath, byte[] bytes)
    {
        string tmpPath = $"{diskPath}.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}.tmp";
        try
        {
            if (Interlocked.Exchange(ref _diskDirEnsured, 1) == 0 || !Directory.Exists(DiskCacheDir))
                Directory.CreateDirectory(DiskCacheDir);

            File.WriteAllBytes(tmpPath, bytes);
            File.Move(tmpPath, diskPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmpPath))
                    File.Delete(tmpPath);
            }
            catch { }
        }
    }
}
