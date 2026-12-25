using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Numerics;
using System.Reflection;
using Iyahon_D3D11Renderer_Core.Model3D.ShapeKeys;
using Iyahon_D3D11Renderer_Core.Viewport3D.GeometryNodes;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.Voice;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.Rigging;

public enum AutoLipSyncMode
{
    [Display(Name = "OFF")]
    Off = 0,
    [Display(Name = "自動 (ボイス優先＋音声波形)")]
    AutoVoiceAndAudio = 1,
    [Display(Name = "ボイスアイテムのみ (音素)")]
    VoiceItemOnly = 2,
    [Display(Name = "タイムライン音声のみ (波形)")]
    TimelineAudioOnly = 3,
}

internal readonly struct LipSyncVowelWeights
{
    public readonly float A;
    public readonly float I;
    public readonly float U;
    public readonly float E;
    public readonly float O;
    public readonly bool FromVoiceItem;

    public LipSyncVowelWeights(float a, float i, float u, float e, float o, bool fromVoiceItem = false)
    {
        A = a;
        I = i;
        U = u;
        E = e;
        O = o;
        FromVoiceItem = fromVoiceItem;
    }

    public bool HasActive => A > 1e-3f || I > 1e-3f || U > 1e-3f || E > 1e-3f || O > 1e-3f;
    public float Total => A + I + U + E + O;
}

internal struct RigRuntimeContext
{
    public long SceneFrame;
    public int Fps;
    public Matrix4x4 ModelWorldMatrix;
    public bool HasWorldMatrix;
    public LipSyncVowelWeights LipSync;
    public Lighting.SceneWindField SceneWind;
}

internal static class AutoLipSyncAndBlinkEvaluator
{
    private static readonly string[] KeysA = { "あ", "vrc.v_aa", "aa", "A", "Fcl_MTH_A", "MTH_A", "あ２" };
    private static readonly string[] KeysI = { "い", "vrc.v_ih", "ih", "I", "Fcl_MTH_I", "MTH_I" };
    private static readonly string[] KeysU = { "う", "vrc.v_ou", "ou", "u", "U", "Fcl_MTH_U", "MTH_U" };
    private static readonly string[] KeysE = { "え", "vrc.v_e", "ee", "e", "E", "Fcl_MTH_E", "MTH_E" };
    private static readonly string[] KeysO = { "お", "vrc.v_oh", "oh", "o", "O", "Fcl_MTH_O", "MTH_O" };
    private static readonly string[] KeysBlink = { "まばたき", "blink", "Blink", "Fcl_EYE_Close", "EYE_Close", "eyes_close" };
    private static readonly string[] KeysBlinkL = { "ウィンク", "ウィンク左", "blinkLeft", "Fcl_EYE_Close_L", "wink_l", "Wink" };
    private static readonly string[] KeysBlinkR = { "ウィンク右", "blinkRight", "Fcl_EYE_Close_R", "wink_r" };

    public static LipSyncVowelWeights EvaluateLipSyncFromFrames(LipSyncFrame[]? frames, double localSec, float gain = 1f)
    {
        if (frames == null || frames.Length == 0 || localSec < 0.0 || gain <= 1e-4f)
            return default;

        const double fadeHalfSec = 0.045;
        int idx = -1;
        for (int i = 0; i < frames.Length; i++)
        {
            if (frames[i].Time.TotalSeconds <= localSec) idx = i;
            else break;
        }
        if (idx < 0) return default;

        float a = 0f, iW = 0f, u = 0f, e = 0f, o = 0f;
        AddShape(frames[idx].Shape, 1f, ref a, ref iW, ref u, ref e, ref o);

        // Smooth 45ms crossfade to next phoneme transition
        if (idx + 1 < frames.Length)
        {
            double distToNext = frames[idx + 1].Time.TotalSeconds - localSec;
            if (distToNext < fadeHalfSec)
            {
                float t = (float)Math.Clamp(1.0 - distToNext / fadeHalfSec, 0.0, 1.0) * 0.5f;
                ScaleAll(1f - t, ref a, ref iW, ref u, ref e, ref o);
                AddShape(frames[idx + 1].Shape, t, ref a, ref iW, ref u, ref e, ref o);
            }
        }
        if (idx > 0)
        {
            double distFromPrev = localSec - frames[idx].Time.TotalSeconds;
            if (distFromPrev < fadeHalfSec)
            {
                float t = (float)Math.Clamp(1.0 - distFromPrev / fadeHalfSec, 0.0, 1.0) * 0.5f;
                ScaleAll(1f - t, ref a, ref iW, ref u, ref e, ref o);
                AddShape(frames[idx - 1].Shape, t, ref a, ref iW, ref u, ref e, ref o);
            }
        }

        return new LipSyncVowelWeights(
            Math.Clamp(a * gain, 0f, 1f),
            Math.Clamp(iW * gain, 0f, 1f),
            Math.Clamp(u * gain, 0f, 1f),
            Math.Clamp(e * gain, 0f, 1f),
            Math.Clamp(o * gain, 0f, 1f),
            fromVoiceItem: true);
    }

    public static LipSyncVowelWeights EvaluateLipSyncFromText(string? text, double progress01, float gain = 1f)
    {
        if (string.IsNullOrWhiteSpace(text) || gain <= 1e-4f)
            return default;

        // Filter playable kana characters
        var vowels = new List<MouthShape>(text.Length);
        for (int k = 0; k < text.Length; k++)
        {
            char c = text[k];
            if (c is ' ' or '　' or '、' or '。' or '!' or '！' or '?' or '？' or '…' or '.' or ',' or '/' or '・')
            {
                vowels.Add(MouthShape.Silent);
                continue;
            }
            vowels.Add(ClassifyKanaVowel(c));
        }
        if (vowels.Count == 0) return default;

        double p = Math.Clamp(progress01, 0.0, 0.9999) * vowels.Count;
        int idx = Math.Clamp((int)Math.Floor(p), 0, vowels.Count - 1);
        double frac = p - idx;
        // Soft open-close envelope within each mora
        float env = MathF.Sin((float)(Math.Clamp(frac, 0.0, 1.0) * Math.PI));
        env = Math.Clamp(env * 1.15f, 0f, 1f);

        float a = 0f, iW = 0f, u = 0f, e = 0f, o = 0f;
        AddShape(vowels[idx], env, ref a, ref iW, ref u, ref e, ref o);

        return new LipSyncVowelWeights(
            Math.Clamp(a * gain, 0f, 1f),
            Math.Clamp(iW * gain, 0f, 1f),
            Math.Clamp(u * gain, 0f, 1f),
            Math.Clamp(e * gain, 0f, 1f),
            Math.Clamp(o * gain, 0f, 1f),
            fromVoiceItem: true);
    }

    public static LipSyncVowelWeights EvaluateLipSyncFromAudio(AudioFrameMetrics? metrics, float gain = 1f)
    {
        if (metrics == null || gain <= 1e-4f)
            return default;

        const float gate = 0.04f;
        if (metrics.Level <= gate)
            return default;

        float open = Math.Clamp((metrics.Level - gate) / 0.35f, 0f, 1f) * gain;
        float b = MathF.Max(0f, metrics.Bass);
        float m = MathF.Max(0f, metrics.Mid);
        float t = MathF.Max(0f, metrics.Treble);
        float sum = b + m + t;

        float aW, iW, uW, eW, oW;
        if (sum < 1e-4f)
        {
            aW = 1f; iW = 0f; uW = 0f; eW = 0f; oW = 0f;
        }
        else
        {
            float bn = b / sum;
            float mn = m / sum;
            float tn = t / sum;
            // Speech formant-inspired blend: low-mid emphasizes A/O, mid-high introduces E/I
            aW = MathF.Max(0f, 0.55f * mn + 0.30f * bn);
            oW = MathF.Max(0f, 0.45f * bn + 0.15f * mn);
            eW = MathF.Max(0f, 0.40f * mn + 0.30f * tn - 0.10f * bn);
            iW = MathF.Max(0f, 0.55f * tn + 0.10f * mn - 0.15f * bn);
            uW = MathF.Max(0f, 0.25f * bn - 0.10f * tn);
            float wSum = aW + iW + uW + eW + oW;
            if (wSum > 1e-4f)
            {
                float inv = 1f / wSum;
                aW *= inv; iW *= inv; uW *= inv; eW *= inv; oW *= inv;
            }
            else
            {
                aW = 1f;
            }
        }

        return new LipSyncVowelWeights(
            Math.Clamp(aW * open * 1.15f, 0f, 1f),
            Math.Clamp(iW * open * 1.15f, 0f, 1f),
            Math.Clamp(uW * open * 1.15f, 0f, 1f),
            Math.Clamp(eW * open * 1.15f, 0f, 1f),
            Math.Clamp(oW * open * 1.15f, 0f, 1f),
            fromVoiceItem: false);
    }

    public static float EvaluateAutoBlink(long sceneFrame, int fps, float intervalSec, int seed = 0)
    {
        float safeFps = Math.Clamp(fps, 1, 240);
        float baseInt = Math.Clamp(intervalSec, 1.0f, 12.0f);
        double t = Math.Max(0.0, sceneFrame / (double)safeFps);

        double cycleStart = 0.0;
        for (int ci = 0; ci < 50000; ci++)
        {
            uint h = HashCycle(ci, seed);
            float jitter = 0.65f + (h & 0xFFFFu) / 65535f * 0.70f;
            double gap = baseInt * jitter;
            double blinkStart = cycleStart + gap;
            bool doubleBlink = ((h >> 16) & 0xFFu) < 38u; // ~15% double-blink

            double w = EvalSingleBlink(t - blinkStart);
            if (w > 0.0) return (float)w;

            double nextCycleStart = blinkStart + 0.21;
            if (doubleBlink)
            {
                double secondStart = blinkStart + 0.26;
                double w2 = EvalSingleBlink(t - secondStart);
                if (w2 > 0.0) return (float)w2;
                nextCycleStart = secondStart + 0.21;
            }

            if (t < nextCycleStart) return 0f;
            cycleStart = nextCycleStart;
        }
        return 0f;
    }

    private static double EvalSingleBlink(double dt)
    {
        const double closeDur = 0.070;
        const double holdDur = 0.025;
        const double openDur = 0.110;
        if (dt < 0.0 || dt > closeDur + holdDur + openDur) return 0.0;
        if (dt < closeDur)
        {
            double u = dt / closeDur;
            return u * u * (3.0 - 2.0 * u);
        }
        if (dt < closeDur + holdDur)
            return 1.0;
        double v = 1.0 - (dt - closeDur - holdDur) / openDur;
        v = Math.Clamp(v, 0.0, 1.0);
        return v * v * (3.0 - 2.0 * v);
    }

    private static uint HashCycle(int index, int seed)
    {
        unchecked
        {
            uint x = (uint)index * 747796405u + (uint)seed * 2891336453u + 277803737u;
            x = ((x >> (int)((x >> 28) + 4)) ^ x) * 277803737u;
            return (x >> 22) ^ x;
        }
    }

    public static List<(string Name, float Weight)>? MergeAutoExpressionWeights(
        ShapeKeyData[]? availableKeys,
        IReadOnlyList<(string Name, float Weight)>? existingWeights,
        in LipSyncVowelWeights vowels,
        float blinkWeight)
    {
        bool hasLip = vowels.HasActive;
        bool hasBlink = blinkWeight > 1e-3f;
        if (!hasLip && !hasBlink)
            return existingWeights is { Count: > 0 } ? new List<(string, float)>(existingWeights) : null;

        if (availableKeys == null || availableKeys.Length == 0)
            return existingWeights is { Count: > 0 } ? new List<(string, float)>(existingWeights) : null;

        var result = existingWeights is { Count: > 0 }
            ? new List<(string Name, float Weight)>(existingWeights.Count + 7)
            : new List<(string Name, float Weight)>(7);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (existingWeights != null)
        {
            for (int i = 0; i < existingWeights.Count; i++)
            {
                result.Add(existingWeights[i]);
                usedNames.Add(existingWeights[i].Name);
            }
        }

        void TryAdd(string[] candidates, float weight)
        {
            if (weight <= 1e-3f) return;
            string? resolved = ResolveFirstKey(availableKeys, candidates);
            if (resolved == null || usedNames.Contains(resolved)) return;
            usedNames.Add(resolved);
            result.Add((resolved, Math.Clamp(weight, 0f, 1f)));
        }

        if (hasLip)
        {
            TryAdd(KeysA, vowels.A);
            TryAdd(KeysI, vowels.I);
            TryAdd(KeysU, vowels.U);
            TryAdd(KeysE, vowels.E);
            TryAdd(KeysO, vowels.O);
        }

        if (hasBlink)
        {
            string? singleBlink = ResolveFirstKey(availableKeys, KeysBlink);
            if (singleBlink != null)
            {
                if (!usedNames.Contains(singleBlink))
                {
                    usedNames.Add(singleBlink);
                    result.Add((singleBlink, Math.Clamp(blinkWeight, 0f, 1f)));
                }
            }
            else
            {
                TryAdd(KeysBlinkL, blinkWeight);
                TryAdd(KeysBlinkR, blinkWeight);
            }
        }

        return result.Count > 0 ? result : null;
    }

    private static string? ResolveFirstKey(ShapeKeyData[] available, string[] candidates)
    {
        for (int c = 0; c < candidates.Length; c++)
        {
            string cand = candidates[c];
            for (int i = 0; i < available.Length; i++)
            {
                if (string.Equals(available[i].Name, cand, StringComparison.OrdinalIgnoreCase))
                    return available[i].Name;
            }
        }
        return null;
    }

    private static void AddShape(MouthShape s, float w, ref float a, ref float i, ref float u, ref float e, ref float o)
    {
        switch (s)
        {
            case MouthShape.A: a += w; break;
            case MouthShape.I: i += w; break;
            case MouthShape.U: u += w; break;
            case MouthShape.E: e += w; break;
            case MouthShape.O: o += w; break;
        }
    }

    private static void ScaleAll(float k, ref float a, ref float i, ref float u, ref float e, ref float o)
    {
        a *= k; i *= k; u *= k; e *= k; o *= k;
    }

    private static MouthShape ClassifyKanaVowel(char c)
    {
        // Convert Katakana to Hiragana
        if (c >= '\u30A1' && c <= '\u30F6')
            c = (char)(c - 0x60);

        return c switch
        {
            'あ' or 'ぁ' or 'か' or 'が' or 'さ' or 'ざ' or 'た' or 'だ' or 'な' or 'は' or 'ば' or 'ぱ' or 'ま' or 'や' or 'ゃ' or 'ら' or 'わ' or 'ゎ' => MouthShape.A,
            'い' or 'ぃ' or 'き' or 'ぎ' or 'し' or 'じ' or 'ち' or 'ぢ' or 'に' or 'ひ' or 'び' or 'ぴ' or 'み' or 'り' or 'ゐ' => MouthShape.I,
            'う' or 'ぅ' or 'く' or 'ぐ' or 'す' or 'ず' or 'つ' or 'づ' or 'ぬ' or 'ふ' or 'ぶ' or 'ぷ' or 'む' or 'ゆ' or 'ゅ' or 'る' or 'ゔ' => MouthShape.U,
            'え' or 'ぇ' or 'け' or 'げ' or 'せ' or 'ぜ' or 'て' or 'で' or 'ね' or 'へ' or 'べ' or 'ぺ' or 'め' or 'れ' or 'ゑ' => MouthShape.E,
            'お' or 'ぉ' or 'こ' or 'ご' or 'そ' or 'ぞ' or 'と' or 'ど' or 'の' or 'ほ' or 'ぼ' or 'ぽ' or 'も' or 'よ' or 'ょ' or 'ろ' or 'を' => MouthShape.O,
            _ => MouthShape.Silent,
        };
    }
}

internal static class TimelineLipSyncReader
{
    private static readonly object s_lock = new();
    private static WeakReference<object>? s_latestSceneRef;
    private static PropertyInfo? s_sceneTimelineProp;
    private static bool s_reflectionInit;

    public static void RememberScene(object? scene)
    {
        if (scene == null) return;
        lock (s_lock)
        {
            s_latestSceneRef = new WeakReference<object>(scene);
        }
    }

    public static LipSyncVowelWeights SampleFromLatestScene(
        long sceneFrame,
        int fps,
        AutoLipSyncMode mode,
        string? characterFilter,
        float gain)
    {
        if (mode == AutoLipSyncMode.Off) return default;
        object? scene = null;
        lock (s_lock)
        {
            s_latestSceneRef?.TryGetTarget(out scene);
        }
        double sec = fps > 0 ? sceneFrame / (double)fps : 0.0;
        if (scene == null)
        {
            return mode is AutoLipSyncMode.AutoVoiceAndAudio or AutoLipSyncMode.TimelineAudioOnly
                ? AutoLipSyncAndBlinkEvaluator.EvaluateLipSyncFromAudio(TimelineAudioAnalyzer.LatestMetrics, gain)
                : default;
        }
        return SampleFromScene(scene, TimeSpan.FromSeconds(Math.Max(0.0, sec)), sceneFrame, fps, mode, characterFilter, gain);
    }

    public static LipSyncVowelWeights SampleFromScene(
        object? scene,
        TimeSpan time,
        long sceneFrame,
        int fps,
        AutoLipSyncMode mode,
        string? characterFilter,
        float gain)
    {
        if (mode == AutoLipSyncMode.Off || scene == null || gain <= 1e-4f)
            return default;

        if (mode is AutoLipSyncMode.AutoVoiceAndAudio or AutoLipSyncMode.VoiceItemOnly)
        {
            var voiceVowels = TrySampleVoiceItem(scene, sceneFrame, fps, characterFilter, gain);
            if (voiceVowels.HasActive)
                return voiceVowels;
        }

        if (mode is AutoLipSyncMode.AutoVoiceAndAudio or AutoLipSyncMode.TimelineAudioOnly)
        {
            var metrics = TimelineAudioAnalyzer.SampleFromScene(scene, time, sceneFrame, fps);
            return AutoLipSyncAndBlinkEvaluator.EvaluateLipSyncFromAudio(metrics, gain);
        }

        return default;
    }

    private static LipSyncVowelWeights TrySampleVoiceItem(
        object scene,
        long sceneFrame,
        int fps,
        string? characterFilter,
        float gain)
    {
        try
        {
            lock (s_lock)
            {
                if (!s_reflectionInit)
                {
                    s_reflectionInit = true;
                    s_sceneTimelineProp = scene.GetType().GetProperty("Timeline", BindingFlags.Public | BindingFlags.Instance);
                }
            }
            if (s_sceneTimelineProp?.GetValue(scene) is not Timeline tl)
                return default;

            string filter = (characterFilter ?? string.Empty).Trim();
            bool hasFilter = filter.Length > 0;
            float safeFps = Math.Clamp(fps, 1, 240);

            for (int i = 0; i < tl.Items.Count; i++)
            {
                if (tl.Items[i] is not VoiceItem vi) continue;
                if (vi.IsHidden) continue;
                if (sceneFrame < vi.Frame || sceneFrame >= vi.Frame + Math.Max(1, vi.Length))
                    continue;

                if (hasFilter)
                {
                    string cName = vi.CharacterName ?? string.Empty;
                    string cDisp = vi.Character?.Name ?? string.Empty;
                    if (!cName.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                        !cDisp.Contains(filter, StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                long localFrame = sceneFrame - vi.Frame;
                long len = Math.Max(1, vi.Length);
                double localSec = localFrame / (double)safeFps;

                var lipFrames = vi.GetLipSyncFrames();
                if (lipFrames != null && lipFrames.Length > 0)
                {
                    var fromFrames = AutoLipSyncAndBlinkEvaluator.EvaluateLipSyncFromFrames(lipFrames, localSec, gain);
                    if (fromFrames.HasActive)
                        return fromFrames;
                }

                string text = !string.IsNullOrWhiteSpace(vi.Hatsuon) ? vi.Hatsuon : vi.Serif;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    double prog = localFrame / (double)len;
                    return AutoLipSyncAndBlinkEvaluator.EvaluateLipSyncFromText(text, prog, gain);
                }
            }
        }
        catch { }

        return default;
    }
}
