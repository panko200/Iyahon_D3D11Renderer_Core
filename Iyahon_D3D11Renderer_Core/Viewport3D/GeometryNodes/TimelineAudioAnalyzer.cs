using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using YukkuriMovieMaker.Player.Audio.Effects;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Viewport3D.GeometryNodes;

/// <summary>
/// タイムライン音声の 1 フレーム分の解析結果 (RMS音量・ピーク・波形・32バンドFFTスペクトラム)。
/// </summary>
public sealed class AudioFrameMetrics
{
    public static readonly AudioFrameMetrics Silent = new();

    public long Frame { get; init; }
    public int SampleRate { get; init; } = 48000;
    public float Level { get; init; }
    public float Peak { get; init; }
    public float Wave { get; init; }
    public float Bass { get; init; }
    public float Mid { get; init; }
    public float Treble { get; init; }
    public float[] Spectrum32 { get; init; } = new float[32];
    public float[] Waveform64 { get; init; } = new float[64];

    public float SampleBand(float norm01)
    {
        if (Spectrum32.Length == 0) return 0f;
        float pos = Math.Clamp(norm01, 0f, 1f) * (Spectrum32.Length - 1);
        int i0 = Math.Clamp((int)MathF.Floor(pos), 0, Spectrum32.Length - 1);
        int i1 = Math.Min(i0 + 1, Spectrum32.Length - 1);
        float t = pos - i0;
        return Spectrum32[i0] + (Spectrum32[i1] - Spectrum32[i0]) * t;
    }

    public float SampleWave(float norm01)
    {
        if (Waveform64.Length == 0) return 0f;
        float pos = Math.Clamp(norm01, 0f, 1f) * (Waveform64.Length - 1);
        int i0 = Math.Clamp((int)MathF.Floor(pos), 0, Waveform64.Length - 1);
        int i1 = Math.Min(i0 + 1, Waveform64.Length - 1);
        float t = pos - i0;
        return Waveform64[i0] + (Waveform64[i1] - Waveform64[i0]) * t;
    }
}

/// <summary>
/// YMM4 の現在の Scene / Timeline から再生時刻付近の音声を読み取り、音量・帯域別エネルギー・FFTスペクトラムを計算するアナライザ。
/// </summary>
internal static class TimelineAudioAnalyzer
{
    private const int FftSize = 1024;
    private static readonly object s_lock = new();
    private static readonly float[] s_hannWindow = BuildHannWindow(FftSize);

    private static WeakReference<object>? s_cachedSceneRef;
    private static IAudioStream? s_cachedAudioStream;
    private static MethodInfo? s_tryCreateAudioMethod;
    private static PropertyInfo? s_sceneTimelineProp;
    private static bool s_reflectionInitialized;

    private static long s_lastFrame = long.MinValue;
    private static long s_lastAudioSignature = long.MinValue;
    private static AudioFrameMetrics s_lastMetrics = AudioFrameMetrics.Silent;

    public static AudioFrameMetrics LatestMetrics { get; private set; } = AudioFrameMetrics.Silent;

    private static float[] BuildHannWindow(int n)
    {
        var w = new float[n];
        for (int i = 0; i < n; i++)
            w[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / (n - 1)));
        return w;
    }

    public static AudioFrameMetrics SampleFromScene(object? scene, TimeSpan time, long sceneFrame, int fps)
    {
        if (scene == null)
            return AudioFrameMetrics.Silent;

        lock (s_lock)
        {
            try
            {
                EnsureReflection(scene);
                long sig = ComputeAudioSignature(scene);

                object? cachedScene = null;
                bool sameScene = s_cachedSceneRef != null && s_cachedSceneRef.TryGetTarget(out cachedScene) && ReferenceEquals(cachedScene, scene);

                if (sameScene && s_lastFrame == sceneFrame && s_lastAudioSignature == sig)
                {
                    return s_lastMetrics;
                }

                if (!sameScene || s_cachedAudioStream == null || s_lastAudioSignature != sig)
                {
                    s_cachedAudioStream?.Dispose();
                    s_cachedAudioStream = null;
                    s_cachedSceneRef = new WeakReference<object>(scene);

                    if (s_tryCreateAudioMethod != null)
                    {
                        var args = new object?[] { null };
                        bool ok = (bool)(s_tryCreateAudioMethod.Invoke(scene, args) ?? false);
                        if (ok && args[0] is IAudioStream stream)
                        {
                            s_cachedAudioStream = stream;
                        }
                    }
                }

                AudioFrameMetrics metrics;
                if (s_cachedAudioStream == null)
                {
                    metrics = new AudioFrameMetrics { Frame = sceneFrame };
                }
                else
                {
                    TimeSpan seekTime = time < TimeSpan.Zero ? TimeSpan.Zero : time;
                    s_cachedAudioStream.Seek(seekTime);
                    var stereoBuf = new float[FftSize * 2];
                    int readCount = s_cachedAudioStream.Read(stereoBuf, 0, stereoBuf.Length);
                    if (readCount <= 0)
                    {
                        metrics = new AudioFrameMetrics { Frame = sceneFrame, SampleRate = Math.Max(8000, s_cachedAudioStream.Hz) };
                    }
                    else
                    {
                        Span<float> mono = stackalloc float[FftSize];
                        int frames = Math.Min(FftSize, readCount / 2);
                        for (int i = 0; i < frames; i++)
                        {
                            mono[i] = 0.5f * (stereoBuf[i * 2] + stereoBuf[i * 2 + 1]);
                        }
                        metrics = AnalyzeMonoSamples(mono, Math.Max(8000, s_cachedAudioStream.Hz), sceneFrame);
                    }
                }

                s_lastFrame = sceneFrame;
                s_lastAudioSignature = sig;
                s_lastMetrics = metrics;
                LatestMetrics = metrics;
                return metrics;
            }
            catch
            {
                return AudioFrameMetrics.Silent;
            }
        }
    }

    private static void EnsureReflection(object scene)
    {
        if (s_reflectionInitialized) return;
        s_reflectionInitialized = true;
        var st = scene.GetType();
        s_tryCreateAudioMethod = st.GetMethod("TryCreateAudioSource", BindingFlags.Public | BindingFlags.Instance);
        s_sceneTimelineProp = st.GetProperty("Timeline", BindingFlags.Public | BindingFlags.Instance);
    }

    private static long ComputeAudioSignature(object scene)
    {
        try
        {
            if (s_sceneTimelineProp?.GetValue(scene) is not Timeline tl)
                return 0L;

            unchecked
            {
                long h = 17L;
                h = h * 31L + tl.VideoInfo.Hz;
                for (int i = 0; i < tl.Items.Count; i++)
                {
                    if (tl.Items[i] is IAudioItem ai)
                    {
                        h = h * 31L + ai.Frame;
                        h = h * 31L + ai.Length;
                        h = h * 31L + ai.Layer;
                        h = h * 31L + (ai.IsHidden ? 1L : 2L);
                    }
                }
                return h;
            }
        }
        catch
        {
            return 0L;
        }
    }

    internal static AudioFrameMetrics AnalyzeMonoSamples(float[] samples, int sampleRate, long frame)
        => AnalyzeMonoSamples(samples.AsSpan(), sampleRate, frame);

    /// <summary>
    /// モノラル PCM サンプル (最大 1024 点) から RMS 音量・ピーク・波形・1024点 FFT (32バンド + Bass/Mid/Treble) を計算する。
    /// </summary>
    internal static AudioFrameMetrics AnalyzeMonoSamples(ReadOnlySpan<float> samples, int sampleRate, long frame)
    {
        int hz = Math.Clamp(sampleRate, 8000, 192000);
        int count = Math.Min(FftSize, samples.Length);
        if (count <= 0)
            return new AudioFrameMetrics { Frame = frame, SampleRate = hz };

        double sumSq = 0.0;
        float peak = 0f;
        var real = new float[FftSize];
        var imag = new float[FftSize];

        for (int i = 0; i < count; i++)
        {
            float s = float.IsFinite(samples[i]) ? Math.Clamp(samples[i], -2f, 2f) : 0f;
            sumSq += s * s;
            float a = MathF.Abs(s);
            if (a > peak) peak = a;
            real[i] = s * s_hannWindow[i];
        }

        float rms = MathF.Sqrt((float)(sumSq / count));
        float waveAvg = 0f;
        int waveLead = Math.Min(64, count);
        for (int i = 0; i < waveLead; i++) waveAvg += samples[i];
        waveAvg = Math.Clamp(waveAvg / Math.Max(1, waveLead), -1f, 1f);

        var wf64 = new float[64];
        for (int i = 0; i < 64; i++)
        {
            int srcIdx = Math.Clamp(i * count / 64, 0, count - 1);
            wf64[i] = Math.Clamp(samples[srcIdx], -1f, 1f);
        }

        FftInPlace(real, imag);

        int half = FftSize / 2;
        var mag = new float[half];
        float binHz = (float)hz / FftSize;
        float normFactor = 2f / (FftSize * 0.5f); // Hann coherent gain compensation

        double bassSum = 0, midSum = 0, trebleSum = 0;
        int bassCnt = 0, midCnt = 0, trebleCnt = 0;

        for (int k = 1; k < half; k++)
        {
            float m = MathF.Sqrt(real[k] * real[k] + imag[k] * imag[k]) * normFactor;
            mag[k] = m;
            float freq = k * binHz;
            if (freq >= 20f && freq < 250f)
            {
                bassSum += m;
                bassCnt++;
            }
            else if (freq >= 250f && freq < 2500f)
            {
                midSum += m;
                midCnt++;
            }
            else if (freq >= 2500f && freq <= 16000f)
            {
                trebleSum += m;
                trebleCnt++;
            }
        }

        static float Compress(double val)
        {
            float v = (float)Math.Max(0.0, val);
            // Smooth log compression mapping typical YMM4 audio amplitudes (~0.01..1.0) into 0..1
            return Math.Clamp(MathF.Log10(1f + v * 12f) / 1.12f, 0f, 1f);
        }

        float bass = bassCnt > 0 ? Compress(bassSum / bassCnt * 1.4) : 0f;
        float mid = midCnt > 0 ? Compress(midSum / midCnt * 2.2) : 0f;
        float treble = trebleCnt > 0 ? Compress(trebleSum / trebleCnt * 3.5) : 0f;

        var spec32 = new float[32];
        const float minF = 30f;
        float maxF = MathF.Min(16000f, hz * 0.45f);
        for (int b = 0; b < 32; b++)
        {
            float t0 = b / 32f;
            float t1 = (b + 1) / 32f;
            float f0 = minF * MathF.Pow(maxF / minF, t0);
            float f1 = minF * MathF.Pow(maxF / minF, t1);
            int k0 = Math.Clamp((int)MathF.Floor(f0 / binHz), 1, half - 1);
            int k1 = Math.Clamp((int)MathF.Ceiling(f1 / binHz), k0, half - 1);
            float bandPeak = 0f;
            for (int k = k0; k <= k1; k++)
            {
                if (mag[k] > bandPeak) bandPeak = mag[k];
            }
            spec32[b] = Compress(bandPeak * 1.8);
        }

        return new AudioFrameMetrics
        {
            Frame = frame,
            SampleRate = hz,
            Level = Math.Clamp(rms * 2.0f, 0f, 1f),
            Peak = Math.Clamp(peak, 0f, 1f),
            Wave = waveAvg,
            Bass = bass,
            Mid = mid,
            Treble = treble,
            Spectrum32 = spec32,
            Waveform64 = wf64,
        };
    }

    private static void FftInPlace(float[] real, float[] imag)
    {
        int n = real.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imag[i], imag[j]) = (imag[j], imag[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            float ang = -2f * MathF.PI / len;
            float wLenR = MathF.Cos(ang);
            float wLenI = MathF.Sin(ang);
            int half = len >> 1;
            for (int i = 0; i < n; i += len)
            {
                float wr = 1f;
                float wi = 0f;
                for (int j = 0; j < half; j++)
                {
                    int u = i + j;
                    int v = u + half;
                    float tr = real[v] * wr - imag[v] * wi;
                    float ti = real[v] * wi + imag[v] * wr;
                    real[v] = real[u] - tr;
                    imag[v] = imag[u] - ti;
                    real[u] += tr;
                    imag[u] += ti;
                    float nextWr = wr * wLenR - wi * wLenI;
                    wi = wr * wLenI + wi * wLenR;
                    wr = nextWr;
                }
            }
        }
    }
}
