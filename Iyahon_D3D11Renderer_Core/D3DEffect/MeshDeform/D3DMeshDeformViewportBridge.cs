using System;
using System.Collections.Generic;
using System.Linq;
using Iyahon_D3D11Renderer_Core.D3DEffect.Effects;
using YukkuriMovieMaker.Commons;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.D3DEffect.MeshDeform;

/// <summary>
/// プロパティエディタ（Zスライス Canvas）と 3Dビューポート（Latticeケージ操作）間で
/// 選択中の制御点・アクティブなZスライスを双方向同期するブリッジおよび Animation 更新ヘルパー。
/// </summary>
internal static class D3DMeshDeformViewportBridge
{
    private static readonly object LockObj = new();
    private static D3DMeshDeformVideoEffect? _activeEffect;
    private static int _activeZSlice;
    private static readonly HashSet<int> _selectedIndices = new() { 0 };

    public static event Action? SelectionChanged;
    public static event Action? EditedFromViewport;

    public static D3DMeshDeformVideoEffect? ActiveEffect
    {
        get { lock (LockObj) return _activeEffect; }
    }

    public static int ActiveZSlice
    {
        get { lock (LockObj) return _activeZSlice; }
    }

    public static int[] GetSelectedIndicesSnapshot()
    {
        lock (LockObj)
            return _selectedIndices.OrderBy(i => i).ToArray();
    }

    public static bool IsIndexSelected(int idx)
    {
        lock (LockObj)
            return _selectedIndices.Contains(idx);
    }

    public static void SetSelection(D3DMeshDeformVideoEffect? effect, int zSlice, IEnumerable<int> selectedIndices)
    {
        lock (LockObj)
        {
            _activeEffect = effect;
            _activeZSlice = Math.Max(0, zSlice);
            _selectedIndices.Clear();
            foreach (int i in selectedIndices)
            {
                if (i >= 0) _selectedIndices.Add(i);
            }
            if (_selectedIndices.Count == 0)
                _selectedIndices.Add(0);
        }
        SelectionChanged?.Invoke();
    }

    public static void ClearActiveEditor(D3DMeshDeformVideoEffect? owner)
    {
        bool cleared = false;
        lock (LockObj)
        {
            if (owner == null || ReferenceEquals(_activeEffect, owner))
            {
                _activeEffect = null;
                cleared = true;
            }
        }
        if (cleared) SelectionChanged?.Invoke();
    }

    public static void NotifyEditedFromViewport(D3DMeshDeformVideoEffect? effect)
    {
        if (effect != null)
        {
            lock (LockObj) _activeEffect = effect;
        }
        EditedFromViewport?.Invoke();
    }

    public static int FindNearestKeyFrameValueIndex(Animation anim, long frame, long length)
    {
        int valueCount = anim.Values.Count;
        if (valueCount <= 1) return 0;

        int bestIdx = 0;
        long bestDist = Math.Abs(frame);

        var frames = anim.KeyFrames?.Frames;
        if (frames != null)
        {
            for (int i = 0; i < frames.Count && (i + 1) < valueCount; i++)
            {
                long dist = Math.Abs(frame - frames[i]);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestIdx = i + 1;
                }
            }
        }

        int endIdx = frames != null ? Math.Min(frames.Count + 1, valueCount - 1) : (valueCount - 1);
        long endDist = Math.Abs(frame - Math.Max(0, length - 1));
        if (endDist < bestDist)
            bestIdx = endIdx;

        return Math.Clamp(bestIdx, 0, valueCount - 1);
    }

    public static void ApplyAnimationDelta(Animation anim, long frame, long length, double delta)
    {
        if (Math.Abs(delta) < 1e-7 || anim.Values.Count == 0) return;

        if (anim.AnimationType == AnimationType.なし || !anim.AnimationType.IsKeyFrameSupported() || anim.Values.Count <= 1)
        {
            if (anim.AnimationType == AnimationType.移動量指定)
            {
                anim.Values[0].Value = Math.Clamp(anim.Values[0].Value + delta, anim.MinValue, anim.MaxValue);
            }
            else
            {
                for (int i = 0; i < anim.Values.Count; i++)
                    anim.Values[i].Value = Math.Clamp(anim.Values[i].Value + delta, anim.MinValue, anim.MaxValue);
            }
            return;
        }

        int slot = FindNearestKeyFrameValueIndex(anim, frame, length);
        anim.Values[slot].Value = Math.Clamp(anim.Values[slot].Value + delta, anim.MinValue, anim.MaxValue);
    }

    public static void SetAnimationFromSavedDelta(Animation anim, double[] savedValues, long frame, long length, double delta)
    {
        if (anim.Values.Count == 0 || savedValues.Length == 0) return;

        if (anim.AnimationType == AnimationType.なし || !anim.AnimationType.IsKeyFrameSupported() || anim.Values.Count <= 1)
        {
            if (anim.AnimationType == AnimationType.移動量指定)
            {
                double next = Math.Clamp(savedValues[0] + delta, anim.MinValue, anim.MaxValue);
                if (Math.Abs(anim.Values[0].Value - next) > 1e-7)
                    anim.Values[0].Value = next;
            }
            else
            {
                int count = Math.Min(anim.Values.Count, savedValues.Length);
                for (int i = 0; i < count; i++)
                {
                    double next = Math.Clamp(savedValues[i] + delta, anim.MinValue, anim.MaxValue);
                    if (Math.Abs(anim.Values[i].Value - next) > 1e-7)
                        anim.Values[i].Value = next;
                }
            }
            return;
        }

        int slot = FindNearestKeyFrameValueIndex(anim, frame, length);
        if ((uint)slot < (uint)savedValues.Length)
        {
            double next = Math.Clamp(savedValues[slot] + delta, anim.MinValue, anim.MaxValue);
            if (Math.Abs(anim.Values[slot].Value - next) > 1e-7)
                anim.Values[slot].Value = next;
        }
    }

    public static void ResetPointToZero(D3DMeshDeformPoint pt)
    {
        foreach (var v in pt.X.Values) v.Value = 0.0;
        foreach (var v in pt.Y.Values) v.Value = 0.0;
        foreach (var v in pt.Z.Values) v.Value = 0.0;
    }
}
