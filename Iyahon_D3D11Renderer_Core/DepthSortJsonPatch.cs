using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using System;
using System.Collections.Generic;
using System.Reflection;
using YukkuriMovieMaker.Project.Items;

#nullable enable
namespace Iyahon_D3D11Renderer_Core;

/// <summary>
/// DefaultContractResolver.CreateProperties を Postfix パッチして
/// VisualItem (およびそのサブクラス) の JSON スキーマに
/// "_useD3D11DepthSort" フィールドを追加する。
///
/// YMM4 の保存・読み込みはすべてこの経路を通るため、
/// Timeline の保存処理を直接パッチする必要がない。
/// </summary>
[HarmonyPatch]
internal static class DepthSortJsonPatch
{
    private const string FieldName = "_useD3D11DepthSort";
    private const string DisableLightingFieldName = "_disableD3D11Lighting";

    private static MethodBase TargetMethod()
        => AccessTools.Method(
            typeof(DefaultContractResolver),
            "CreateProperties",
            new[] { typeof(Type), typeof(MemberSerialization) });

    private static void Postfix(Type type, ref IList<JsonProperty> __result)
    {
        // VisualItem を継承する型のみ対象
        if (!typeof(VisualItem).IsAssignableFrom(type)) return;

        bool hasDepthSort = false;
        bool hasDisableLighting = false;
        foreach (var p in __result)
        {
            if (p.PropertyName == FieldName) hasDepthSort = true;
            else if (p.PropertyName == DisableLightingFieldName) hasDisableLighting = true;
        }

        if (!hasDepthSort)
        {
            __result.Add(new JsonProperty
            {
                PropertyName  = FieldName,
                PropertyType  = typeof(bool),
                DeclaringType = type,
                ValueProvider = new DepthSortValueProvider(),
                Readable      = true,
                Writable      = true,
                Required      = Required.Default,
                NullValueHandling    = NullValueHandling.Ignore,
                DefaultValueHandling = DefaultValueHandling.Populate,
                DefaultValue  = false,
            });
        }

        if (!hasDisableLighting)
        {
            __result.Add(new JsonProperty
            {
                PropertyName  = DisableLightingFieldName,
                PropertyType  = typeof(bool),
                DeclaringType = type,
                ValueProvider = new DisableLightingValueProvider(),
                Readable      = true,
                Writable      = true,
                Required      = Required.Default,
                NullValueHandling    = NullValueHandling.Ignore,
                DefaultValueHandling = DefaultValueHandling.Populate,
                DefaultValue  = false,
            });
        }
    }
}
