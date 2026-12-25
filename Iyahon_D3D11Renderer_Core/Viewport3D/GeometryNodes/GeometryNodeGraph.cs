using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Viewport3D.GeometryNodes;

public enum GeoSocketKind
{
    Geometry,
    Float,
    Int,
    Bool,
    Vector,
}

public enum GeoNodeType
{
    // ── Input / Output ──
    GroupInput = 0,
    GroupOutput = 1,
    SceneTime = 102,
    Position = 103,
    Normal = 104,
    Index = 105,
    Value = 106,
    Integer = 107,
    VectorInput = 108,
    RandomValue = 109,
    ObjectInfo = 110,
    UvMap = 111,
    AudioReactive = 112,
    CameraInfo = 113,

    // ── Primitives ──
    MeshCube = 200,
    MeshUvSphere = 201,
    MeshIcoSphere = 202,
    MeshCylinder = 203,
    MeshCone = 204,
    MeshTorus = 205,
    MeshGrid = 206,
    MeshCircle = 207,
    CurveLine = 210,
    CurveCircle = 211,
    CurveSpiral = 212,

    // ── Geometry Ops ──
    TransformGeometry = 300,
    JoinGeometry = 301,
    SetPosition = 302,
    SubdivideMesh = 303,
    ExtrudeMesh = 304,
    SetShadeSmooth = 305,
    FlipFaces = 306,
    SetMaterialIndex = 307,
    Triangulate = 308,
    Solidify = 309,
    SimpleDeform = 310,
    MeshBoolean = 311,
    CurveToMesh = 313,
    DeleteGeometry = 314,
    ScaleElements = 315,
    SplitEdges = 316,
    BoundingBox = 317,
    GeometryProximity = 318,
    ResampleCurve = 319,
    SetCurveRadius = 320,
    MergeByDistance = 321,
    SeparateGeometry = 322,
    RealizeInstances = 323,
    CameraFollowCurve = 324,

    // ── Points / Instances ──
    DistributePointsOnFaces = 400,
    MeshToPoints = 401,
    InstanceOnPoints = 402,

    // ── Textures (Fields) ──
    NoiseTexture = 500,
    WaveTexture = 501,
    VoronoiTexture = 502,
    LayerTexture = 503,

    // ── Math / Vector ──
    Math = 600,
    MapRange = 601,
    VectorMath = 602,
    CombineXyz = 603,
    SeparateXyz = 604,
    Compare = 605,
    ColorRamp = 606,
    Mix = 607,
    AlignEulerToVector = 608,
    BooleanMath = 609,
    Switch = 610,
}

public sealed class GeoSocketDef
{
    public string Name { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public GeoSocketKind Kind { get; init; }
    public bool IsOutput { get; init; }
    public float DefaultFloat { get; init; }
    public int DefaultInt { get; init; }
    public bool DefaultBool { get; init; }
    public float[] DefaultVector { get; init; } = { 0f, 0f, 0f };
    public float Min { get; init; } = -1000f;
    public float Max { get; init; } = 1000f;
    public bool IsIntegerSlider { get; init; }
    public string? ParamKey { get; init; }
}

public sealed class GeoNodeModeOption
{
    public string ParamKey { get; init; } = "Op";
    public string Label { get; init; } = string.Empty;
    public string DefaultValue { get; init; } = string.Empty;
    public IReadOnlyList<(string Value, string Label)> Choices { get; init; } = Array.Empty<(string, string)>();
}

public sealed class GeoNodeSpec
{
    public GeoNodeType Type { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public string HeaderColorHex { get; init; } = "#3A3F4B";
    public float DefaultWidth { get; init; } = 196f;
    public IReadOnlyList<GeoNodeModeOption> ModeOptions { get; init; } = Array.Empty<GeoNodeModeOption>();
    public IReadOnlyList<GeoSocketDef> Inputs { get; init; } = Array.Empty<GeoSocketDef>();
    public IReadOnlyList<GeoSocketDef> Outputs { get; init; } = Array.Empty<GeoSocketDef>();
}

public sealed class GeoNodeData
{
    public int Id { get; set; }
    public GeoNodeType Type { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public Dictionary<string, float> FloatParams { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> IntParams { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, bool> BoolParams { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, float[]> VectorParams { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> StringParams { get; set; } = new(StringComparer.Ordinal);

    public float GetFloat(string key, float fallback = 0f)
        => FloatParams.TryGetValue(key, out float v) ? v : fallback;

    public void SetFloat(string key, float value)
        => FloatParams[key] = value;

    public int GetInt(string key, int fallback = 0)
        => IntParams.TryGetValue(key, out int v) ? v : fallback;

    public void SetInt(string key, int value)
        => IntParams[key] = value;

    public bool GetBool(string key, bool fallback = false)
        => BoolParams.TryGetValue(key, out bool v) ? v : fallback;

    public void SetBool(string key, bool value)
        => BoolParams[key] = value;

    public Vector3 GetVector(string key, Vector3 fallback = default)
    {
        if (VectorParams.TryGetValue(key, out var arr) && arr != null && arr.Length >= 3)
            return new Vector3(arr[0], arr[1], arr[2]);
        return fallback;
    }

    public void SetVector(string key, Vector3 v)
        => VectorParams[key] = new[] { v.X, v.Y, v.Z };

    public string GetString(string key, string fallback = "")
        => StringParams.TryGetValue(key, out var s) && s != null ? s : fallback;

    public void SetString(string key, string value)
        => StringParams[key] = value ?? string.Empty;

    public GeoNodeData Clone()
    {
        var copy = new GeoNodeData
        {
            Id = Id,
            Type = Type,
            X = X,
            Y = Y,
            FloatParams = new Dictionary<string, float>(FloatParams, StringComparer.Ordinal),
            IntParams = new Dictionary<string, int>(IntParams, StringComparer.Ordinal),
            BoolParams = new Dictionary<string, bool>(BoolParams, StringComparer.Ordinal),
            StringParams = new Dictionary<string, string>(StringParams, StringComparer.Ordinal),
        };
        foreach (var kv in VectorParams)
        {
            copy.VectorParams[kv.Key] = kv.Value != null ? (float[])kv.Value.Clone() : new float[3];
        }
        return copy;
    }
}

public sealed class GeoNodeLink
{
    public int FromNodeId { get; set; }
    public string FromSocket { get; set; } = string.Empty;
    public int ToNodeId { get; set; }
    public string ToSocket { get; set; } = string.Empty;

    public GeoNodeLink Clone() => new()
    {
        FromNodeId = FromNodeId,
        FromSocket = FromSocket,
        ToNodeId = ToNodeId,
        ToSocket = ToSocket,
    };
}

public static class GeoNodeRegistry
{
    private const string HdrIo = "#742834";
    private const string HdrInput = "#7D3048";
    private const string HdrMesh = "#226B68";
    private const string HdrCurve = "#2C6B50";
    private const string HdrGeoOp = "#2C5982";
    private const string HdrPoint = "#366D45";
    private const string HdrTexture = "#9B5224";
    private const string HdrMath = "#356478";
    private const string HdrVector = "#4B4794";

    private static GeoSocketDef InG(string name = "Geometry", string label = "ジオメトリ")
        => new() { Name = name, Label = label, Kind = GeoSocketKind.Geometry, IsOutput = false };

    private static GeoSocketDef OutG(string name = "Geometry", string label = "ジオメトリ")
        => new() { Name = name, Label = label, Kind = GeoSocketKind.Geometry, IsOutput = true };

    private static GeoSocketDef InF(string name, string label, float def = 0f, float min = -100f, float max = 100f)
        => new() { Name = name, Label = label, Kind = GeoSocketKind.Float, IsOutput = false, DefaultFloat = def, Min = min, Max = max, ParamKey = name };

    private static GeoSocketDef InI(string name, string label, int def = 1, int min = 0, int max = 512)
        => new() { Name = name, Label = label, Kind = GeoSocketKind.Int, IsOutput = false, DefaultInt = def, DefaultFloat = def, Min = min, Max = max, IsIntegerSlider = true, ParamKey = name };

    private static GeoSocketDef InB(string name, string label, bool def = true)
        => new() { Name = name, Label = label, Kind = GeoSocketKind.Bool, IsOutput = false, DefaultBool = def, ParamKey = name };

    private static GeoSocketDef InV(string name, string label, float[]? def = null, float min = -100f, float max = 100f)
        => new() { Name = name, Label = label, Kind = GeoSocketKind.Vector, IsOutput = false, DefaultVector = def ?? new[] { 0f, 0f, 0f }, Min = min, Max = max, ParamKey = name };

    private static GeoSocketDef Out(string name, string label, GeoSocketKind kind)
        => new() { Name = name, Label = label, Kind = kind, IsOutput = true };

    private static readonly float[] Zero3 = { 0f, 0f, 0f };
    private static readonly float[] One3 = { 1f, 1f, 1f };
    private static readonly float[] Up3 = { 0f, 1f, 0f };

    private static readonly Dictionary<GeoNodeType, GeoNodeSpec> s_specs = new()
    {
        // ── 入出力 ──
        [GeoNodeType.GroupInput] = new()
        {
            Type = GeoNodeType.GroupInput, Title = "グループ入力", Category = "入出力",
            HeaderColorHex = HdrIo, DefaultWidth = 170f,
            Outputs = new[] { OutG("Geometry", "ジオメトリ") }
        },
        [GeoNodeType.GroupOutput] = new()
        {
            Type = GeoNodeType.GroupOutput, Title = "グループ出力", Category = "入出力",
            HeaderColorHex = HdrIo, DefaultWidth = 170f,
            Inputs = new[] { InG("Geometry", "ジオメトリ") }
        },
        [GeoNodeType.SceneTime] = new()
        {
            Type = GeoNodeType.SceneTime, Title = "シーン時間 (Time)", Category = "入出力",
            HeaderColorHex = HdrInput, DefaultWidth = 176f,
            Outputs = new[]
            {
                Out("Seconds", "秒 (Seconds)", GeoSocketKind.Float),
                Out("Frame", "フレーム", GeoSocketKind.Float),
                Out("Progress", "進行 (0-1)", GeoSocketKind.Float),
            }
        },
        [GeoNodeType.Position] = new()
        {
            Type = GeoNodeType.Position, Title = "位置 (Position)", Category = "入出力",
            HeaderColorHex = HdrInput, DefaultWidth = 166f,
            Outputs = new[] { Out("Position", "位置", GeoSocketKind.Vector) }
        },
        [GeoNodeType.Normal] = new()
        {
            Type = GeoNodeType.Normal, Title = "法線 (Normal)", Category = "入出力",
            HeaderColorHex = HdrInput, DefaultWidth = 166f,
            Outputs = new[] { Out("Normal", "法線", GeoSocketKind.Vector) }
        },
        [GeoNodeType.Index] = new()
        {
            Type = GeoNodeType.Index, Title = "インデックス (Index)", Category = "入出力",
            HeaderColorHex = HdrInput, DefaultWidth = 172f,
            Outputs = new[] { Out("Index", "番号", GeoSocketKind.Int) }
        },
        [GeoNodeType.UvMap] = new()
        {
            Type = GeoNodeType.UvMap, Title = "UVマップ", Category = "入出力",
            HeaderColorHex = HdrInput, DefaultWidth = 168f,
            Outputs = new[] { Out("UV", "UV", GeoSocketKind.Vector) }
        },
        [GeoNodeType.ObjectInfo] = new()
        {
            Type = GeoNodeType.ObjectInfo, Title = "オブジェクト情報 (他レイヤー)", Category = "入出力",
            HeaderColorHex = HdrInput, DefaultWidth = 216f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "TransformSpace", Label = "空間", DefaultValue = "Relative",
                    Choices = new[] { ("Relative", "相対 (Relative)"), ("Original", "ローカル (Original)") }
                }
            },
            Inputs = new[] { InI("Layer", "対象レイヤー", 0, 0, 99) },
            Outputs = new[]
            {
                OutG("Geometry", "ジオメトリ"),
                Out("Location", "位置", GeoSocketKind.Vector),
                Out("Rotation", "回転 (°)", GeoSocketKind.Vector),
                Out("Scale", "スケール", GeoSocketKind.Vector),
            }
        },
        [GeoNodeType.AudioReactive] = new()
        {
            Type = GeoNodeType.AudioReactive, Title = "音声リアクティブ (YMM4音量)", Category = "入出力",
            HeaderColorHex = HdrInput, DefaultWidth = 218f,
            Inputs = new[]
            {
                InF("Gain", "感度 (Gain)", 1.5f, 0.1f, 20f),
                InF("Band", "帯域 (0低〜1高)", 0.2f, 0f, 1f),
                InF("WavePos", "波形位置 (0〜1)", 0.5f, 0f, 1f),
            },
            Outputs = new[]
            {
                Out("Level", "音量 RMS (0〜1)", GeoSocketKind.Float),
                Out("Peak", "ピーク (0〜1)", GeoSocketKind.Float),
                Out("Bass", "低音 Bass (0〜1)", GeoSocketKind.Float),
                Out("Mid", "中音 Mid (0〜1)", GeoSocketKind.Float),
                Out("Treble", "高音 Treble (0〜1)", GeoSocketKind.Float),
                Out("BandValue", "指定帯域 (0〜1)", GeoSocketKind.Float),
                Out("Wave", "波形 (-1〜1)", GeoSocketKind.Float),
            }
        },
        [GeoNodeType.CameraInfo] = new()
        {
            Type = GeoNodeType.CameraInfo, Title = "カメラ情報 (YMM4カメラ)", Category = "入出力",
            HeaderColorHex = HdrInput, DefaultWidth = 210f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "TransformSpace", Label = "空間", DefaultValue = "Relative",
                    Choices = new[] { ("Relative", "相対 (Relative)"), ("Original", "ローカル (Original)") }
                }
            },
            Outputs = new[]
            {
                Out("Position", "カメラ位置", GeoSocketKind.Vector),
                Out("Forward", "視線向き", GeoSocketKind.Vector),
                Out("Up", "上向き", GeoSocketKind.Vector),
                Out("Right", "右向き", GeoSocketKind.Vector),
                Out("Distance", "カメラ距離", GeoSocketKind.Float),
            }
        },
        [GeoNodeType.Value] = new()
        {
            Type = GeoNodeType.Value, Title = "値 (Value)", Category = "入出力",
            HeaderColorHex = HdrInput, DefaultWidth = 176f,
            Inputs = new[] { InF("Value", "値", 1f, -1000f, 1000f) },
            Outputs = new[] { Out("Value", "値", GeoSocketKind.Float) }
        },
        [GeoNodeType.Integer] = new()
        {
            Type = GeoNodeType.Integer, Title = "整数 (Integer)", Category = "入出力",
            HeaderColorHex = HdrInput, DefaultWidth = 176f,
            Inputs = new[] { InI("Value", "整数", 1, -1000, 1000) },
            Outputs = new[] { Out("Value", "整数", GeoSocketKind.Int) }
        },
        [GeoNodeType.VectorInput] = new()
        {
            Type = GeoNodeType.VectorInput, Title = "ベクトル (Vector)", Category = "入出力",
            HeaderColorHex = HdrInput, DefaultWidth = 212f,
            Inputs = new[] { InV("Vector", "ベクトル", Zero3, -100f, 100f) },
            Outputs = new[] { Out("Vector", "ベクトル", GeoSocketKind.Vector) }
        },
        [GeoNodeType.RandomValue] = new()
        {
            Type = GeoNodeType.RandomValue, Title = "ランダム値", Category = "入出力",
            HeaderColorHex = HdrInput, DefaultWidth = 192f,
            Inputs = new[]
            {
                InF("Min", "最小", 0f, -100f, 100f),
                InF("Max", "最大", 1f, -100f, 100f),
                InI("ID", "ID (省略時は番号)", 0, 0, 10000),
                InI("Seed", "シード", 0, 0, 10000),
            },
            Outputs = new[]
            {
                Out("Value", "値", GeoSocketKind.Float),
                Out("Vector", "ベクトル", GeoSocketKind.Vector),
            }
        },

        // ── プリミティブ ──
        [GeoNodeType.MeshCube] = new()
        {
            Type = GeoNodeType.MeshCube, Title = "立方体 (Cube)", Category = "プリミティブ",
            HeaderColorHex = HdrMesh, DefaultWidth = 212f,
            Inputs = new[]
            {
                InV("Size", "サイズ", One3, 0.01f, 50f),
                InI("VerticesX", "X分割数", 2, 2, 32),
                InI("VerticesY", "Y分割数", 2, 2, 32),
                InI("VerticesZ", "Z分割数", 2, 2, 32),
            },
            Outputs = new[] { OutG("Mesh", "メッシュ") }
        },
        [GeoNodeType.MeshUvSphere] = new()
        {
            Type = GeoNodeType.MeshUvSphere, Title = "UV球 (UV Sphere)", Category = "プリミティブ",
            HeaderColorHex = HdrMesh, DefaultWidth = 196f,
            Inputs = new[]
            {
                InI("Segments", "周分割", 24, 3, 64),
                InI("Rings", "縦リング", 16, 3, 48),
                InF("Radius", "半径", 0.5f, 0.01f, 20f),
            },
            Outputs = new[] { OutG("Mesh", "メッシュ") }
        },
        [GeoNodeType.MeshIcoSphere] = new()
        {
            Type = GeoNodeType.MeshIcoSphere, Title = "ICO球 (Ico Sphere)", Category = "プリミティブ",
            HeaderColorHex = HdrMesh, DefaultWidth = 196f,
            Inputs = new[]
            {
                InF("Radius", "半径", 0.5f, 0.01f, 20f),
                InI("Subdivisions", "細分化", 2, 0, 4),
            },
            Outputs = new[] { OutG("Mesh", "メッシュ") }
        },
        [GeoNodeType.MeshCylinder] = new()
        {
            Type = GeoNodeType.MeshCylinder, Title = "円柱 (Cylinder)", Category = "プリミティブ",
            HeaderColorHex = HdrMesh, DefaultWidth = 196f,
            Inputs = new[]
            {
                InI("Vertices", "頂点数", 24, 3, 64),
                InF("Radius", "半径", 0.5f, 0.01f, 20f),
                InF("Depth", "高さ", 1f, 0.01f, 40f),
            },
            Outputs = new[] { OutG("Mesh", "メッシュ") }
        },
        [GeoNodeType.MeshCone] = new()
        {
            Type = GeoNodeType.MeshCone, Title = "円錐 (Cone)", Category = "プリミティブ",
            HeaderColorHex = HdrMesh, DefaultWidth = 196f,
            Inputs = new[]
            {
                InI("Vertices", "頂点数", 24, 3, 64),
                InF("Radius", "底面半径", 0.5f, 0.01f, 20f),
                InF("Depth", "高さ", 1f, 0.01f, 40f),
            },
            Outputs = new[] { OutG("Mesh", "メッシュ") }
        },
        [GeoNodeType.MeshTorus] = new()
        {
            Type = GeoNodeType.MeshTorus, Title = "トーラス (Torus)", Category = "プリミティブ",
            HeaderColorHex = HdrMesh, DefaultWidth = 196f,
            Inputs = new[]
            {
                InI("MajorSegments", "周分割", 28, 3, 64),
                InI("MinorSegments", "管分割", 14, 3, 32),
                InF("Radius", "半径", 0.5f, 0.01f, 20f),
                InF("TubeRatio", "太さ比", 0.35f, 0.05f, 0.95f),
            },
            Outputs = new[] { OutG("Mesh", "メッシュ") }
        },
        [GeoNodeType.MeshGrid] = new()
        {
            Type = GeoNodeType.MeshGrid, Title = "グリッド平面 (Grid)", Category = "プリミティブ",
            HeaderColorHex = HdrMesh, DefaultWidth = 198f,
            Inputs = new[]
            {
                InF("SizeX", "幅 X", 2f, 0.01f, 40f),
                InF("SizeY", "奥行 Y", 2f, 0.01f, 40f),
                InI("VerticesX", "X頂点数", 16, 2, 96),
                InI("VerticesY", "Y頂点数", 16, 2, 96),
            },
            Outputs = new[] { OutG("Mesh", "メッシュ") }
        },
        [GeoNodeType.MeshCircle] = new()
        {
            Type = GeoNodeType.MeshCircle, Title = "円 (Mesh Circle)", Category = "プリミティブ",
            HeaderColorHex = HdrMesh, DefaultWidth = 192f,
            Inputs = new[]
            {
                InI("Vertices", "頂点数", 24, 3, 64),
                InF("Radius", "半径", 0.5f, 0.01f, 20f),
            },
            Outputs = new[] { OutG("Mesh", "メッシュ") }
        },
        [GeoNodeType.CurveLine] = new()
        {
            Type = GeoNodeType.CurveLine, Title = "直線ポイント (Line)", Category = "プリミティブ",
            HeaderColorHex = HdrCurve, DefaultWidth = 212f,
            Inputs = new[]
            {
                InV("Start", "始点", new[] { -1f, 0f, 0f }, -50f, 50f),
                InV("End", "終点", new[] { 1f, 0f, 0f }, -50f, 50f),
                InI("Count", "点数", 10, 2, 500),
            },
            Outputs = new[] { OutG("Curve", "ポイント列") }
        },
        [GeoNodeType.CurveCircle] = new()
        {
            Type = GeoNodeType.CurveCircle, Title = "円周ポイント (Circle)", Category = "プリミティブ",
            HeaderColorHex = HdrCurve, DefaultWidth = 198f,
            Inputs = new[]
            {
                InI("Resolution", "点数", 24, 3, 500),
                InF("Radius", "半径", 1f, 0.01f, 30f),
            },
            Outputs = new[] { OutG("Curve", "ポイント列") }
        },
        [GeoNodeType.CurveSpiral] = new()
        {
            Type = GeoNodeType.CurveSpiral, Title = "らせんポイント (Spiral)", Category = "プリミティブ",
            HeaderColorHex = HdrCurve, DefaultWidth = 204f,
            Inputs = new[]
            {
                InI("Resolution", "総点数", 36, 3, 500),
                InF("Rotations", "回転数", 3f, 0.1f, 20f),
                InF("StartRadius", "開始半径", 0.2f, 0f, 20f),
                InF("EndRadius", "終了半径", 1.2f, 0f, 20f),
                InF("Height", "高さ", 1.6f, -20f, 20f),
            },
            Outputs = new[] { OutG("Curve", "ポイント列") }
        },

        // ── ジオメトリ操作 ──
        [GeoNodeType.TransformGeometry] = new()
        {
            Type = GeoNodeType.TransformGeometry, Title = "トランスフォーム (Transform)", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 216f,
            Inputs = new[]
            {
                InG(),
                InV("Translation", "位置", Zero3, -50f, 50f),
                InV("Rotation", "回転 (°)", Zero3, -360f, 360f),
                InV("Scale", "拡大率", One3, 0.01f, 20f),
            },
            Outputs = new[] { OutG() }
        },
        [GeoNodeType.JoinGeometry] = new()
        {
            Type = GeoNodeType.JoinGeometry, Title = "ジオメトリ統合 (Join)", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 192f,
            Inputs = new[]
            {
                InG("GeoA", "ジオメトリ A"),
                InG("GeoB", "ジオメトリ B"),
                InG("GeoC", "ジオメトリ C"),
                InG("GeoD", "ジオメトリ D"),
            },
            Outputs = new[] { OutG() }
        },
        [GeoNodeType.SetPosition] = new()
        {
            Type = GeoNodeType.SetPosition, Title = "位置設定 (Set Position)", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 214f,
            Inputs = new[]
            {
                InG(),
                InB("Selection", "選択", true),
                InV("Position", "位置 (接続時置換)", Zero3, -50f, 50f),
                InV("Offset", "オフセット", Zero3, -50f, 50f),
            },
            Outputs = new[] { OutG() }
        },
        [GeoNodeType.SubdivideMesh] = new()
        {
            Type = GeoNodeType.SubdivideMesh, Title = "メッシュ細分化", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 198f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "Mode", Label = "方式", DefaultValue = "Catmull",
                    Choices = new[] { ("Catmull", "Catmull-Clark (滑らか)"), ("Simple", "シンプル (形状維持)") }
                }
            },
            Inputs = new[]
            {
                InG("Mesh", "メッシュ"),
                InI("Level", "細分化レベル", 1, 0, 3),
            },
            Outputs = new[] { OutG("Mesh", "メッシュ") }
        },
        [GeoNodeType.ExtrudeMesh] = new()
        {
            Type = GeoNodeType.ExtrudeMesh, Title = "メッシュ押し出し", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 200f,
            Inputs = new[]
            {
                InG("Mesh", "メッシュ"),
                InB("Selection", "選択", true),
                InF("OffsetScale", "押し出し量", 0.25f, -5f, 5f),
                InB("Individual", "個別面ごと", true),
            },
            Outputs = new[] { OutG("Mesh", "メッシュ") }
        },
        [GeoNodeType.SetShadeSmooth] = new()
        {
            Type = GeoNodeType.SetShadeSmooth, Title = "スムーズシェード設定", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 192f,
            Inputs = new[]
            {
                InG(),
                InB("Selection", "選択", true),
                InB("ShadeSmooth", "スムーズ", true),
            },
            Outputs = new[] { OutG() }
        },
        [GeoNodeType.FlipFaces] = new()
        {
            Type = GeoNodeType.FlipFaces, Title = "面を反転 (Flip Faces)", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 186f,
            Inputs = new[]
            {
                InG("Mesh", "メッシュ"),
                InB("Selection", "選択", true),
            },
            Outputs = new[] { OutG("Mesh", "メッシュ") }
        },
        [GeoNodeType.SetMaterialIndex] = new()
        {
            Type = GeoNodeType.SetMaterialIndex, Title = "マテリアル番号設定", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 198f,
            Inputs = new[]
            {
                InG(),
                InB("Selection", "選択", true),
                InI("MaterialIndex", "スロット番号", 0, 0, 16),
            },
            Outputs = new[] { OutG() }
        },
        [GeoNodeType.Triangulate] = new()
        {
            Type = GeoNodeType.Triangulate, Title = "三角面化 (Triangulate)", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 186f,
            Inputs = new[] { InG("Mesh", "メッシュ") },
            Outputs = new[] { OutG("Mesh", "メッシュ") }
        },
        [GeoNodeType.Solidify] = new()
        {
            Type = GeoNodeType.Solidify, Title = "厚み付け (Solidify)", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 196f,
            Inputs = new[]
            {
                InG("Mesh", "メッシュ"),
                InF("Thickness", "厚み", 0.08f, -2f, 2f),
                InF("Offset", "オフセット", 0f, -1f, 1f),
            },
            Outputs = new[] { OutG("Mesh", "メッシュ") }
        },
        [GeoNodeType.SimpleDeform] = new()
        {
            Type = GeoNodeType.SimpleDeform, Title = "シンプル変形", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 204f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "DeformMode", Label = "モード", DefaultValue = "Twist",
                    Choices = new[] { ("Twist", "ツイスト (Twist)"), ("Bend", "ベンド (Bend)"), ("Taper", "テーパー (Taper)"), ("Stretch", "ストレッチ (Stretch)") }
                },
                new GeoNodeModeOption
                {
                    ParamKey = "Axis", Label = "軸", DefaultValue = "Y",
                    Choices = new[] { ("X", "X軸"), ("Y", "Y軸"), ("Z", "Z軸") }
                }
            },
            Inputs = new[]
            {
                InG("Mesh", "メッシュ"),
                InF("Angle", "角度 / 係数", 45f, -720f, 720f),
            },
            Outputs = new[] { OutG("Mesh", "メッシュ") }
        },
        [GeoNodeType.MeshBoolean] = new()
        {
            Type = GeoNodeType.MeshBoolean, Title = "メッシュブーリアン", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 200f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "BoolOp", Label = "演算", DefaultValue = "Difference",
                    Choices = new[] { ("Difference", "差分 (A - B)"), ("Union", "結合 (A ∪ B)"), ("Intersect", "交差 (A ∩ B)") }
                }
            },
            Inputs = new[]
            {
                InG("Mesh1", "メッシュ 1"),
                InG("Mesh2", "メッシュ 2"),
            },
            Outputs = new[] { OutG("Mesh", "メッシュ") }
        },

        // ── ポイント / インスタンス ──
        [GeoNodeType.DistributePointsOnFaces] = new()
        {
            Type = GeoNodeType.DistributePointsOnFaces, Title = "面にポイント配置", Category = "ポイント・インスタンス",
            HeaderColorHex = HdrPoint, DefaultWidth = 204f,
            Inputs = new[]
            {
                InG("Mesh", "メッシュ"),
                InI("Count", "配置点数", 50, 1, 2000),
                InI("Seed", "シード", 0, 0, 10000),
            },
            Outputs = new[]
            {
                Out("Points", "ポイント", GeoSocketKind.Geometry),
                Out("Normal", "表面法線", GeoSocketKind.Vector),
                Out("Rotation", "法線回転", GeoSocketKind.Vector),
            }
        },
        [GeoNodeType.MeshToPoints] = new()
        {
            Type = GeoNodeType.MeshToPoints, Title = "メッシュをポイント化", Category = "ポイント・インスタンス",
            HeaderColorHex = HdrPoint, DefaultWidth = 198f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "Mode", Label = "要素", DefaultValue = "Vertices",
                    Choices = new[] { ("Vertices", "頂点 (Vertices)"), ("Faces", "面中心 (Faces)") }
                }
            },
            Inputs = new[]
            {
                InG("Mesh", "メッシュ"),
                InB("Selection", "選択", true),
            },
            Outputs = new[] { Out("Points", "ポイント", GeoSocketKind.Geometry) }
        },
        [GeoNodeType.InstanceOnPoints] = new()
        {
            Type = GeoNodeType.InstanceOnPoints, Title = "ポイントにインスタンス生成", Category = "ポイント・インスタンス",
            HeaderColorHex = HdrPoint, DefaultWidth = 222f,
            Inputs = new[]
            {
                InG("Points", "ポイント"),
                InB("Selection", "選択", true),
                InG("Instance", "インスタンス形状"),
                InB("AlignRotation", "ポイント向きに沿う", true),
                InV("Rotation", "追加回転 (°)", Zero3, -360f, 360f),
                InV("Scale", "スケール", One3, 0.01f, 20f),
            },
            Outputs = new[] { OutG("Instances", "インスタンス") }
        },

        // ── テクスチャ (Field) ──
        [GeoNodeType.NoiseTexture] = new()
        {
            Type = GeoNodeType.NoiseTexture, Title = "ノイズテクスチャ", Category = "テクスチャ",
            HeaderColorHex = HdrTexture, DefaultWidth = 204f,
            Inputs = new[]
            {
                InV("Vector", "ベクトル (省略時は位置)", Zero3, -50f, 50f),
                InF("W", "時間 / W (4D)", 0f, -1000f, 1000f),
                InF("Scale", "スケール", 2.5f, 0.01f, 50f),
                InF("Detail", "細かさ", 2f, 1f, 6f),
            },
            Outputs = new[]
            {
                Out("Fac", "係数 (0-1)", GeoSocketKind.Float),
                Out("Vector", "ベクトル", GeoSocketKind.Vector),
            }
        },
        [GeoNodeType.WaveTexture] = new()
        {
            Type = GeoNodeType.WaveTexture, Title = "波テクスチャ (Wave)", Category = "テクスチャ",
            HeaderColorHex = HdrTexture, DefaultWidth = 204f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "Direction", Label = "方向", DefaultValue = "X",
                    Choices = new[] { ("X", "X方向"), ("Y", "Y方向"), ("Z", "Z方向"), ("Spherical", "同心円 (距離)") }
                },
                new GeoNodeModeOption
                {
                    ParamKey = "Profile", Label = "波形", DefaultValue = "Sin",
                    Choices = new[] { ("Sin", "サイン波 (Sin)"), ("Saw", "のこぎり波 (Saw)"), ("Tri", "三角波 (Triangle)") }
                }
            },
            Inputs = new[]
            {
                InV("Vector", "ベクトル (省略時は位置)", Zero3, -50f, 50f),
                InF("Scale", "スケール", 3f, 0.01f, 50f),
                InF("Distortion", "歪み", 0f, 0f, 10f),
                InF("PhaseOffset", "位相オフセット", 0f, -1000f, 1000f),
            },
            Outputs = new[] { Out("Fac", "係数 (0-1)", GeoSocketKind.Float) }
        },
        [GeoNodeType.VoronoiTexture] = new()
        {
            Type = GeoNodeType.VoronoiTexture, Title = "ボロノイテクスチャ", Category = "テクスチャ",
            HeaderColorHex = HdrTexture, DefaultWidth = 198f,
            Inputs = new[]
            {
                InV("Vector", "ベクトル (省略時は位置)", Zero3, -50f, 50f),
                InF("Scale", "スケール", 3f, 0.01f, 50f),
                InF("Randomness", "ランダム性", 1f, 0f, 1f),
            },
            Outputs = new[] { Out("Distance", "距離", GeoSocketKind.Float) }
        },
        [GeoNodeType.LayerTexture] = new()
        {
            Type = GeoNodeType.LayerTexture, Title = "YMM4 レイヤー画像", Category = "テクスチャ",
            HeaderColorHex = HdrTexture, DefaultWidth = 216f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "CoordMode", Label = "座標", DefaultValue = "UV",
                    Choices = new[] { ("UV", "UV座標"), ("XY", "ローカル XY"), ("XZ", "ローカル XZ") }
                },
                new GeoNodeModeOption
                {
                    ParamKey = "ExtendMode", Label = "延長", DefaultValue = "Clamp",
                    Choices = new[] { ("Clamp", "端を延長 (Clamp)"), ("Repeat", "繰り返し (Repeat)") }
                }
            },
            Inputs = new[]
            {
                InI("Layer", "参照レイヤー", 0, 0, 99),
                InV("Vector", "座標 (省略時は自動)", Zero3, -50f, 50f),
                InF("Scale", "スケール", 1f, 0.01f, 50f),
                InF("OffsetX", "オフセット X", 0f, -10f, 10f),
                InF("OffsetY", "オフセット Y", 0f, -10f, 10f),
            },
            Outputs = new[]
            {
                Out("Value", "輝度 (0〜1)", GeoSocketKind.Float),
                Out("Alpha", "アルファ (0〜1)", GeoSocketKind.Float),
                Out("Color", "カラー (RGB)", GeoSocketKind.Vector),
            }
        },
        [GeoNodeType.CurveToMesh] = new()
        {
            Type = GeoNodeType.CurveToMesh, Title = "カーブをメッシュ化", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 206f,
            Inputs = new[]
            {
                InG("Curve", "カーブ"),
                InG("ProfileCurve", "断面 (省略時は円)"),
                InF("Radius", "半径", 0.08f, 0.002f, 5f),
                InI("Resolution", "断面分割数", 12, 3, 48),
                InB("FillCaps", "両端を閉じる", true),
            },
            Outputs = new[] { OutG("Mesh", "メッシュ") }
        },
        [GeoNodeType.DeleteGeometry] = new()
        {
            Type = GeoNodeType.DeleteGeometry, Title = "ジオメトリ削除", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 204f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "Domain", Label = "対象", DefaultValue = "Face",
                    Choices = new[] { ("Face", "面 (Face)"), ("Point", "頂点/ポイント") }
                }
            },
            Inputs = new[]
            {
                InG("Geometry", "ジオメトリ"),
                InB("Selection", "削除対象 (Selection)", false),
            },
            Outputs = new[] { OutG("Geometry", "ジオメトリ") }
        },
        [GeoNodeType.ScaleElements] = new()
        {
            Type = GeoNodeType.ScaleElements, Title = "面要素スケール", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 204f,
            Inputs = new[]
            {
                InG("Geometry", "ジオメトリ"),
                InB("Selection", "選択", true),
                InF("Scale", "スケール", 0.85f, 0f, 5f),
            },
            Outputs = new[] { OutG("Geometry", "ジオメトリ") }
        },
        [GeoNodeType.SplitEdges] = new()
        {
            Type = GeoNodeType.SplitEdges, Title = "辺を分離 (Split Edges)", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 186f,
            Inputs = new[] { InG("Mesh", "メッシュ") },
            Outputs = new[] { OutG("Mesh", "メッシュ") }
        },
        [GeoNodeType.BoundingBox] = new()
        {
            Type = GeoNodeType.BoundingBox, Title = "バウンディングボックス", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 196f,
            Inputs = new[] { InG("Geometry", "ジオメトリ") },
            Outputs = new[]
            {
                OutG("BoundingBox", "ボックス"),
                Out("Min", "最小座標", GeoSocketKind.Vector),
                Out("Max", "最大座標", GeoSocketKind.Vector),
            }
        },

        // ── 計算・ベクトル ──
        [GeoNodeType.Math] = new()
        {
            Type = GeoNodeType.Math, Title = "数式 (Math)", Category = "計算・ベクトル",
            HeaderColorHex = HdrMath, DefaultWidth = 192f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "Op", Label = "演算", DefaultValue = "Add",
                    Choices = new[]
                    {
                        ("Add", "加算 (+)"), ("Subtract", "減算 (-)"), ("Multiply", "乗算 (×)"), ("Divide", "除算 (÷)"),
                        ("Power", "べき乗 (Pow)"), ("Sine", "Sin"), ("Cosine", "Cos"), ("Abs", "絶対値 (Abs)"),
                        ("Min", "最小 (Min)"), ("Max", "最大 (Max)"), ("Modulo", "剰余 (Mod)"), ("Floor", "切り捨て (Floor)"),
                        ("Round", "四捨五入"), ("Sqrt", "平方根 (Sqrt)"), ("PingPong", "ピンポン"), ("SmoothMin", "滑らかMin")
                    }
                }
            },
            Inputs = new[]
            {
                InF("A", "値 A", 0f, -1000f, 1000f),
                InF("B", "値 B", 1f, -1000f, 1000f),
            },
            Outputs = new[] { Out("Value", "結果", GeoSocketKind.Float) }
        },
        [GeoNodeType.MapRange] = new()
        {
            Type = GeoNodeType.MapRange, Title = "範囲マッピング", Category = "計算・ベクトル",
            HeaderColorHex = HdrMath, DefaultWidth = 196f,
            Inputs = new[]
            {
                InF("Value", "値", 0.5f, -1000f, 1000f),
                InF("FromMin", "入力最小", 0f, -1000f, 1000f),
                InF("FromMax", "入力最大", 1f, -1000f, 1000f),
                InF("ToMin", "出力最小", 0f, -1000f, 1000f),
                InF("ToMax", "出力最大", 1f, -1000f, 1000f),
                InB("Clamp", "クランプ", true),
            },
            Outputs = new[] { Out("Result", "結果", GeoSocketKind.Float) }
        },
        [GeoNodeType.Compare] = new()
        {
            Type = GeoNodeType.Compare, Title = "比較 (Compare)", Category = "計算・ベクトル",
            HeaderColorHex = HdrMath, DefaultWidth = 192f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "Op", Label = "条件", DefaultValue = "Greater",
                    Choices = new[]
                    {
                        ("Greater", "A > B"), ("GreaterEqual", "A >= B"),
                        ("Less", "A < B"), ("LessEqual", "A <= B"),
                        ("Equal", "A == B"), ("NotEqual", "A != B")
                    }
                }
            },
            Inputs = new[]
            {
                InF("A", "A", 0f, -1000f, 1000f),
                InF("B", "B", 0f, -1000f, 1000f),
                InF("Epsilon", "許容差", 0.001f, 0f, 10f),
            },
            Outputs = new[] { Out("Result", "真偽", GeoSocketKind.Bool) }
        },
        [GeoNodeType.VectorMath] = new()
        {
            Type = GeoNodeType.VectorMath, Title = "ベクトル演算", Category = "計算・ベクトル",
            HeaderColorHex = HdrVector, DefaultWidth = 216f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "Op", Label = "演算", DefaultValue = "Add",
                    Choices = new[]
                    {
                        ("Add", "加算 (A+B)"), ("Subtract", "減算 (A-B)"), ("Multiply", "乗算 (A*B)"),
                        ("Scale", "スカラー倍 (A*Scale)"), ("Normalize", "正規化"), ("Length", "長さ (Length)"),
                        ("Distance", "距離 (Dist)"), ("Dot", "内積 (Dot)"), ("Cross", "外積 (Cross)"),
                        ("Modulo", "剰余 (Mod)"), ("Sine", "Sin"), ("Cosine", "Cos")
                    }
                }
            },
            Inputs = new[]
            {
                InV("A", "A", Zero3, -1000f, 1000f),
                InV("B", "B", One3, -1000f, 1000f),
                InF("Scale", "倍率", 1f, -100f, 100f),
            },
            Outputs = new[]
            {
                Out("Vector", "ベクトル", GeoSocketKind.Vector),
                Out("Value", "スカラー", GeoSocketKind.Float),
            }
        },
        [GeoNodeType.CombineXyz] = new()
        {
            Type = GeoNodeType.CombineXyz, Title = "XYZ合成 (Combine)", Category = "計算・ベクトル",
            HeaderColorHex = HdrVector, DefaultWidth = 186f,
            Inputs = new[]
            {
                InF("X", "X", 0f, -1000f, 1000f),
                InF("Y", "Y", 0f, -1000f, 1000f),
                InF("Z", "Z", 0f, -1000f, 1000f),
            },
            Outputs = new[] { Out("Vector", "ベクトル", GeoSocketKind.Vector) }
        },
        [GeoNodeType.SeparateXyz] = new()
        {
            Type = GeoNodeType.SeparateXyz, Title = "XYZ分離 (Separate)", Category = "計算・ベクトル",
            HeaderColorHex = HdrVector, DefaultWidth = 196f,
            Inputs = new[] { InV("Vector", "ベクトル", Zero3, -1000f, 1000f) },
            Outputs = new[]
            {
                Out("X", "X", GeoSocketKind.Float),
                Out("Y", "Y", GeoSocketKind.Float),
                Out("Z", "Z", GeoSocketKind.Float),
            }
        },
        [GeoNodeType.ColorRamp] = new()
        {
            Type = GeoNodeType.ColorRamp, Title = "カラーランプ (0〜1)", Category = "計算・ベクトル",
            HeaderColorHex = HdrMath, DefaultWidth = 234f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "Interpolation", Label = "補間", DefaultValue = "Linear",
                    Choices = new[] { ("Linear", "リニア (Linear)"), ("Ease", "滑らか (Ease)"), ("Constant", "一定 (階段状)") }
                }
            },
            Inputs = new[] { InF("Fac", "係数 (Fac)", 0.5f, 0f, 1f) },
            Outputs = new[]
            {
                Out("Value", "輝度 (0〜1)", GeoSocketKind.Float),
                Out("Color", "カラー (RGB)", GeoSocketKind.Vector),
            }
        },
        [GeoNodeType.Mix] = new()
        {
            Type = GeoNodeType.Mix, Title = "ミックス (補間 / Mix)", Category = "計算・ベクトル",
            HeaderColorHex = HdrMath, DefaultWidth = 210f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "DataType", Label = "型", DefaultValue = "Float",
                    Choices = new[] { ("Float", "数値 (Float)"), ("Vector", "ベクトル (Vector)") }
                }
            },
            Inputs = new[]
            {
                InF("Factor", "係数", 0.5f, 0f, 1f),
                InB("Clamp", "クランプ (0〜1)", true),
                InF("A", "数値 A", 0f, -1000f, 1000f),
                InF("B", "数値 B", 1f, -1000f, 1000f),
                InV("VecA", "ベクトル A", Zero3, -1000f, 1000f),
                InV("VecB", "ベクトル B", One3, -1000f, 1000f),
            },
            Outputs = new[]
            {
                Out("Result", "結果 (Float)", GeoSocketKind.Float),
                Out("VecResult", "結果 (Vector)", GeoSocketKind.Vector),
            }
        },
        [GeoNodeType.AlignEulerToVector] = new()
        {
            Type = GeoNodeType.AlignEulerToVector, Title = "回転をベクトルに整列", Category = "計算・ベクトル",
            HeaderColorHex = HdrVector, DefaultWidth = 210f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "Axis", Label = "整列軸", DefaultValue = "Y",
                    Choices = new[] { ("Y", "Y軸"), ("Z", "Z軸"), ("X", "X軸") }
                }
            },
            Inputs = new[]
            {
                InV("Vector", "向きベクトル", Up3, -100f, 100f),
                InF("Factor", "影響度", 1f, 0f, 1f),
            },
            Outputs = new[] { Out("Rotation", "回転 (°)", GeoSocketKind.Vector) }
        },
        [GeoNodeType.GeometryProximity] = new()
        {
            Type = GeoNodeType.GeometryProximity, Title = "ジオメトリ近接 (Proximity)", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 214f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "TargetElement", Label = "対象", DefaultValue = "Faces",
                    Choices = new[] { ("Faces", "面 (Faces)"), ("Points", "頂点・ポイント") }
                }
            },
            Inputs = new[]
            {
                InG("Target", "ターゲット形状"),
                InV("SourcePosition", "座標 (省略時は各頂点)", Zero3, -1000f, 1000f),
            },
            Outputs = new[]
            {
                Out("Position", "最近接位置", GeoSocketKind.Vector),
                Out("Distance", "距離 (Distance)", GeoSocketKind.Float),
            }
        },
        [GeoNodeType.ResampleCurve] = new()
        {
            Type = GeoNodeType.ResampleCurve, Title = "カーブ再サンプリング", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 206f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "Mode", Label = "方式", DefaultValue = "Count",
                    Choices = new[] { ("Count", "点数指定 (Count)"), ("Length", "間隔指定 (Length)") }
                }
            },
            Inputs = new[]
            {
                InG("Curve", "カーブ"),
                InI("Count", "分割点数", 32, 2, 2000),
                InF("Length", "点間隔", 0.1f, 0.005f, 50f),
            },
            Outputs = new[] { OutG("Curve", "カーブ") }
        },
        [GeoNodeType.SetCurveRadius] = new()
        {
            Type = GeoNodeType.SetCurveRadius, Title = "カーブ半径設定", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 200f,
            Inputs = new[]
            {
                InG("Curve", "カーブ"),
                InB("Selection", "選択", true),
                InF("Radius", "半径", 0.08f, 0.001f, 10f),
            },
            Outputs = new[] { OutG("Curve", "カーブ") }
        },
        [GeoNodeType.MergeByDistance] = new()
        {
            Type = GeoNodeType.MergeByDistance, Title = "距離でマージ", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 196f,
            Inputs = new[]
            {
                InG("Geometry", "ジオメトリ"),
                InF("Distance", "結合距離", 0.001f, 0f, 5f),
            },
            Outputs = new[] { OutG("Geometry", "ジオメトリ") }
        },
        [GeoNodeType.SeparateGeometry] = new()
        {
            Type = GeoNodeType.SeparateGeometry, Title = "ジオメトリ分離", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 204f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "Domain", Label = "対象", DefaultValue = "Face",
                    Choices = new[] { ("Face", "面 (Face)"), ("Point", "頂点/ポイント") }
                }
            },
            Inputs = new[]
            {
                InG("Geometry", "ジオメトリ"),
                InB("Selection", "選択", true),
            },
            Outputs = new[]
            {
                OutG("Selection", "選択側 (Selection)"),
                OutG("Inverted", "非選択側 (Inverted)"),
            }
        },
        [GeoNodeType.RealizeInstances] = new()
        {
            Type = GeoNodeType.RealizeInstances, Title = "インスタンス実体化", Category = "ジオメトリ操作",
            HeaderColorHex = HdrGeoOp, DefaultWidth = 190f,
            Inputs = new[] { InG("Geometry", "ジオメトリ") },
            Outputs = new[] { OutG("Geometry", "ジオメトリ") }
        },
        [GeoNodeType.CameraFollowCurve] = new()
        {
            Type = GeoNodeType.CameraFollowCurve, Title = "カメラ移動 (カーブ沿い)", Category = "ジオメトリ操作",
            HeaderColorHex = HdrIo, DefaultWidth = 222f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "LookMode", Label = "注視", DefaultValue = "Tangent",
                    Choices = new[]
                    {
                        ("Tangent", "進行方向 (接線)"),
                        ("Target", "指定座標を見る"),
                        ("Origin", "オブジェクト中心")
                    }
                }
            },
            Inputs = new[]
            {
                InG("Geometry", "パス (カーブ)"),
                InB("Enable", "カメラ上書き有効", true),
                InF("Progress", "進行位置 (0〜1)", 0f, 0f, 1f),
                InV("Offset", "位置オフセット", Zero3, -100f, 100f),
                InV("Target", "注視座標", Zero3, -1000f, 1000f),
                InF("Roll", "ロール回転 (°)", 0f, -180f, 180f),
                InB("Loop", "ループ循環", false),
            },
            Outputs = new[]
            {
                OutG("Geometry", "ジオメトリ"),
                Out("Position", "カメラ座標", GeoSocketKind.Vector),
                Out("Direction", "進行ベクトル", GeoSocketKind.Vector),
            }
        },
        [GeoNodeType.BooleanMath] = new()
        {
            Type = GeoNodeType.BooleanMath, Title = "ブール演算 (AND/OR/NOT)", Category = "計算・ベクトル",
            HeaderColorHex = HdrMath, DefaultWidth = 206f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "Op", Label = "演算", DefaultValue = "And",
                    Choices = new[]
                    {
                        ("And", "論理積 (A AND B)"),
                        ("Or", "論理和 (A OR B)"),
                        ("Not", "否定 (NOT A)"),
                        ("Xor", "排他的論理和 (XOR)"),
                        ("Nand", "否定論理積 (NAND)"),
                        ("Nor", "否定論理和 (NOR)")
                    }
                }
            },
            Inputs = new[]
            {
                InB("A", "A", true),
                InB("B", "B", true),
            },
            Outputs = new[] { Out("Boolean", "真偽", GeoSocketKind.Bool) }
        },
        [GeoNodeType.Switch] = new()
        {
            Type = GeoNodeType.Switch, Title = "スイッチ (切替)", Category = "計算・ベクトル",
            HeaderColorHex = HdrMath, DefaultWidth = 214f,
            ModeOptions = new[]
            {
                new GeoNodeModeOption
                {
                    ParamKey = "DataType", Label = "型", DefaultValue = "Geometry",
                    Choices = new[]
                    {
                        ("Geometry", "ジオメトリ"),
                        ("Float", "数値 (Float)"),
                        ("Vector", "ベクトル (Vector)")
                    }
                }
            },
            Inputs = new[]
            {
                InB("Switch", "条件 (True/False)", false),
                InG("FalseGeo", "False (形状)"),
                InG("TrueGeo", "True (形状)"),
                InF("FalseFloat", "False (数値)", 0f, -1000f, 1000f),
                InF("TrueFloat", "True (数値)", 1f, -1000f, 1000f),
                InV("FalseVec", "False (ベクトル)", Zero3, -1000f, 1000f),
                InV("TrueVec", "True (ベクトル)", One3, -1000f, 1000f),
            },
            Outputs = new[]
            {
                OutG("OutputGeo", "出力 (形状)"),
                Out("OutputFloat", "出力 (数値)", GeoSocketKind.Float),
                Out("OutputVec", "出力 (ベクトル)", GeoSocketKind.Vector),
            }
        },
    };

    public static GeoNodeSpec GetSpec(GeoNodeType type)
        => s_specs.TryGetValue(type, out var spec) ? spec : s_specs[GeoNodeType.GroupOutput];

    public static IEnumerable<GeoNodeSpec> AllAddableSpecs()
        => s_specs.Values.Where(s => s.Type != GeoNodeType.GroupOutput);
}

public sealed class GeometryNodeGraph
{
    private const string MagicPrefix = "IGN1:";

    public int NextNodeId { get; set; } = 1;
    public List<GeoNodeData> Nodes { get; set; } = new();
    public List<GeoNodeLink> Links { get; set; } = new();

    public GeoNodeData? FindNode(int id)
    {
        for (int i = 0; i < Nodes.Count; i++)
            if (Nodes[i].Id == id) return Nodes[i];
        return null;
    }

    public GeoNodeData? FindGroupOutput()
    {
        for (int i = 0; i < Nodes.Count; i++)
            if (Nodes[i].Type == GeoNodeType.GroupOutput) return Nodes[i];
        return null;
    }

    public GeoNodeLink? FindLinkTo(int nodeId, string inputSocket)
    {
        for (int i = 0; i < Links.Count; i++)
        {
            var l = Links[i];
            if (l.ToNodeId == nodeId && string.Equals(l.ToSocket, inputSocket, StringComparison.Ordinal))
                return l;
        }
        return null;
    }

    public GeoNodeData AddNode(GeoNodeType type, float x, float y)
    {
        var spec = GeoNodeRegistry.GetSpec(type);
        var node = new GeoNodeData
        {
            Id = Math.Max(1, NextNodeId++),
            Type = type,
            X = x,
            Y = y,
        };
        foreach (var mode in spec.ModeOptions)
        {
            node.StringParams[mode.ParamKey] = mode.DefaultValue;
        }
        foreach (var inp in spec.Inputs)
        {
            if (inp.ParamKey == null) continue;
            switch (inp.Kind)
            {
                case GeoSocketKind.Float:
                    node.FloatParams[inp.ParamKey] = inp.DefaultFloat;
                    break;
                case GeoSocketKind.Int:
                    node.IntParams[inp.ParamKey] = inp.DefaultInt;
                    break;
                case GeoSocketKind.Bool:
                    node.BoolParams[inp.ParamKey] = inp.DefaultBool;
                    break;
                case GeoSocketKind.Vector:
                    node.VectorParams[inp.ParamKey] = (float[])inp.DefaultVector.Clone();
                    break;
            }
        }
        if (type == GeoNodeType.ColorRamp && !node.StringParams.ContainsKey("RampStops"))
        {
            node.StringParams["RampStops"] = GeoRampStop.SerializeRampStops(GeoRampStop.CreateDefaultStops());
        }
        Nodes.Add(node);
        return node;
    }

    public bool RemoveNode(int nodeId)
    {
        var node = FindNode(nodeId);
        if (node == null || node.Type == GeoNodeType.GroupOutput)
            return false;
        Nodes.Remove(node);
        Links.RemoveAll(l => l.FromNodeId == nodeId || l.ToNodeId == nodeId);
        return true;
    }

    public void DisconnectInput(int nodeId, string inputSocket)
        => Links.RemoveAll(l => l.ToNodeId == nodeId && string.Equals(l.ToSocket, inputSocket, StringComparison.Ordinal));

    public static bool AreSocketsCompatible(GeoSocketKind fromKind, GeoSocketKind toKind)
    {
        if (fromKind == GeoSocketKind.Geometry || toKind == GeoSocketKind.Geometry)
            return fromKind == GeoSocketKind.Geometry && toKind == GeoSocketKind.Geometry;
        return true;
    }

    public bool Connect(int fromNodeId, string fromSocket, int toNodeId, string toSocket)
    {
        if (fromNodeId == toNodeId) return false;
        var fromNode = FindNode(fromNodeId);
        var toNode = FindNode(toNodeId);
        if (fromNode == null || toNode == null) return false;

        var fromDef = GeoNodeRegistry.GetSpec(fromNode.Type).Outputs.FirstOrDefault(s => s.Name == fromSocket);
        var toDef = GeoNodeRegistry.GetSpec(toNode.Type).Inputs.FirstOrDefault(s => s.Name == toSocket);
        if (fromDef == null || toDef == null) return false;
        if (!AreSocketsCompatible(fromDef.Kind, toDef.Kind)) return false;

        if (WouldCreateCycle(fromNodeId, toNodeId))
            return false;

        DisconnectInput(toNodeId, toSocket);
        Links.Add(new GeoNodeLink
        {
            FromNodeId = fromNodeId,
            FromSocket = fromSocket,
            ToNodeId = toNodeId,
            ToSocket = toSocket,
        });
        return true;
    }

    private bool WouldCreateCycle(int fromNodeId, int toNodeId)
    {
        var visited = new HashSet<int>();
        var stack = new Stack<int>();
        stack.Push(fromNodeId);
        while (stack.Count > 0)
        {
            int cur = stack.Pop();
            if (cur == toNodeId) return true;
            if (!visited.Add(cur)) continue;
            for (int i = 0; i < Links.Count; i++)
            {
                if (Links[i].ToNodeId == cur)
                    stack.Push(Links[i].FromNodeId);
            }
        }
        return false;
    }
    public bool HasTimeDependency()
    {
        for (int i = 0; i < Nodes.Count; i++)
        {
            if (Nodes[i].Type == GeoNodeType.SceneTime)
                return true;
        }
        return false;
    }

    public static bool HasTimeDependencySerialized(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return false;
        // GeoNodeType.SceneTime = 102
        if (!data.Contains("102", StringComparison.Ordinal)) return false;
        return TryDeserialize(data, out var g) && g.HasTimeDependency();
    }

    public bool HasObjectInfoDependency()
    {
        for (int i = 0; i < Nodes.Count; i++)
        {
            if (Nodes[i].Type == GeoNodeType.ObjectInfo)
                return true;
        }
        return false;
    }

    public bool HasLayerTextureDependency()
    {
        for (int i = 0; i < Nodes.Count; i++)
        {
            if (Nodes[i].Type == GeoNodeType.LayerTexture)
                return true;
        }
        return false;
    }

    public List<int> GetReferencedObjectLayers()
    {
        var list = new List<int>();
        for (int i = 0; i < Nodes.Count; i++)
        {
            if (Nodes[i].Type == GeoNodeType.ObjectInfo)
            {
                int layer = Nodes[i].GetInt("Layer", 0);
                if (layer >= 0 && !list.Contains(layer)) list.Add(layer);
            }
        }
        return list;
    }

    public List<int> GetReferencedLayerTextureLayers()
    {
        var list = new List<int>();
        for (int i = 0; i < Nodes.Count; i++)
        {
            if (Nodes[i].Type == GeoNodeType.LayerTexture)
            {
                int layer = Nodes[i].GetInt("Layer", 0);
                if (layer >= 0 && !list.Contains(layer)) list.Add(layer);
            }
        }
        return list;
    }

    public static bool HasObjectInfoDependencySerialized(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return false;
        if (!data.Contains("110", StringComparison.Ordinal)) return false;
        return TryDeserialize(data, out var g) && g.HasObjectInfoDependency();
    }

    public static bool HasLayerTextureDependencySerialized(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return false;
        if (!data.Contains("503", StringComparison.Ordinal)) return false;
        return TryDeserialize(data, out var g) && g.HasLayerTextureDependency();
    }

    public static List<int> GetReferencedObjectLayersSerialized(string? data)
    {
        if (!HasObjectInfoDependencySerialized(data) || !TryDeserialize(data, out var g))
            return new List<int>();
        return g.GetReferencedObjectLayers();
    }

    public static List<int> GetReferencedLayerTextureLayersSerialized(string? data)
    {
        if (!HasLayerTextureDependencySerialized(data) || !TryDeserialize(data, out var g))
            return new List<int>();
        return g.GetReferencedLayerTextureLayers();
    }

    public bool HasAudioDependency()
    {
        for (int i = 0; i < Nodes.Count; i++)
            if (Nodes[i].Type == GeoNodeType.AudioReactive) return true;
        return false;
    }

    public bool HasCameraDependency()
    {
        for (int i = 0; i < Nodes.Count; i++)
            if (Nodes[i].Type is GeoNodeType.CameraInfo or GeoNodeType.CameraFollowCurve) return true;
        return false;
    }

    public bool HasCameraFollowDependency()
    {
        for (int i = 0; i < Nodes.Count; i++)
            if (Nodes[i].Type == GeoNodeType.CameraFollowCurve) return true;
        return false;
    }

    public static bool HasAudioDependencySerialized(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return false;
        if (!data.Contains("112", StringComparison.Ordinal)) return false;
        return TryDeserialize(data, out var g) && g.HasAudioDependency();
    }

    public static bool HasCameraDependencySerialized(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return false;
        if (!data.Contains("113", StringComparison.Ordinal) && !data.Contains("324", StringComparison.Ordinal)) return false;
        return TryDeserialize(data, out var g) && g.HasCameraDependency();
    }

    public static bool HasCameraFollowDependencySerialized(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return false;
        if (!data.Contains("324", StringComparison.Ordinal)) return false;
        return TryDeserialize(data, out var g) && g.HasCameraFollowDependency();
    }

    public GeometryNodeGraph Clone()
    {
        var copy = new GeometryNodeGraph { NextNodeId = NextNodeId };
        copy.Nodes.Capacity = Nodes.Count;
        copy.Links.Capacity = Links.Count;
        foreach (var n in Nodes) copy.Nodes.Add(n.Clone());
        foreach (var l in Links) copy.Links.Add(l.Clone());
        return copy;
    }

    public string Serialize()
        => MagicPrefix + JsonSerializer.Serialize(this);

    public static bool TryDeserialize(string? data, out GeometryNodeGraph graph)
    {
        graph = CreateDefaultPassthrough();
        if (string.IsNullOrWhiteSpace(data)) return false;
        string json = data.StartsWith(MagicPrefix, StringComparison.Ordinal)
            ? data[MagicPrefix.Length..]
            : data;
        try
        {
            var parsed = JsonSerializer.Deserialize<GeometryNodeGraph>(json);
            if (parsed == null || parsed.Nodes == null || parsed.Nodes.Count == 0)
                return false;
            int maxId = 0;
            foreach (var n in parsed.Nodes)
            {
                if (n.Id > maxId) maxId = n.Id;
                n.FloatParams ??= new Dictionary<string, float>(StringComparer.Ordinal);
                n.IntParams ??= new Dictionary<string, int>(StringComparer.Ordinal);
                n.BoolParams ??= new Dictionary<string, bool>(StringComparer.Ordinal);
                n.VectorParams ??= new Dictionary<string, float[]>(StringComparer.Ordinal);
                n.StringParams ??= new Dictionary<string, string>(StringComparer.Ordinal);
            }
            parsed.Links ??= new List<GeoNodeLink>();
            if (parsed.NextNodeId <= maxId)
                parsed.NextNodeId = maxId + 1;
            if (parsed.FindGroupOutput() == null)
                parsed.AddNode(GeoNodeType.GroupOutput, 520, 120);
            graph = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static GeometryNodeGraph CreateDefaultPassthrough()
    {
        var g = new GeometryNodeGraph();
        var inp = g.AddNode(GeoNodeType.GroupInput, 80, 140);
        var outp = g.AddNode(GeoNodeType.GroupOutput, 360, 140);
        g.Connect(inp.Id, "Geometry", outp.Id, "Geometry");
        return g;
    }

    public static GeometryNodeGraph CreatePreset(string presetKey)
    {
        var g = new GeometryNodeGraph();
        switch (presetKey)
        {
            case "WaveGrid":
            {
                var grid = g.AddNode(GeoNodeType.MeshGrid, 40, 80);
                grid.SetFloat("SizeX", 2.4f);
                grid.SetFloat("SizeY", 2.4f);
                grid.SetInt("VerticesX", 24);
                grid.SetInt("VerticesY", 24);

                var time = g.AddNode(GeoNodeType.SceneTime, 40, 290);
                var phaseMul = g.AddNode(GeoNodeType.Math, 240, 310);
                phaseMul.SetString("Op", "Multiply");
                phaseMul.SetFloat("B", 2.5f);

                var pos = g.AddNode(GeoNodeType.Position, 40, 440);
                var wave = g.AddNode(GeoNodeType.WaveTexture, 440, 290);
                wave.SetString("Direction", "Spherical");
                wave.SetString("Profile", "Sin");
                wave.SetFloat("Scale", 2.8f);

                var map = g.AddNode(GeoNodeType.MapRange, 660, 290);
                map.SetFloat("ToMin", -0.25f);
                map.SetFloat("ToMax", 0.25f);

                var comb = g.AddNode(GeoNodeType.CombineXyz, 870, 290);
                var setPos = g.AddNode(GeoNodeType.SetPosition, 660, 80);
                var smooth = g.AddNode(GeoNodeType.SetShadeSmooth, 890, 80);
                var outp = g.AddNode(GeoNodeType.GroupOutput, 1110, 80);

                g.Connect(time.Id, "Seconds", phaseMul.Id, "A");
                g.Connect(pos.Id, "Position", wave.Id, "Vector");
                g.Connect(phaseMul.Id, "Value", wave.Id, "PhaseOffset");
                g.Connect(wave.Id, "Fac", map.Id, "Value");
                g.Connect(map.Id, "Result", comb.Id, "Y");
                g.Connect(grid.Id, "Mesh", setPos.Id, "Geometry");
                g.Connect(comb.Id, "Vector", setPos.Id, "Offset");
                g.Connect(setPos.Id, "Geometry", smooth.Id, "Geometry");
                g.Connect(smooth.Id, "Geometry", outp.Id, "Geometry");
                return g;
            }

            case "SpiralArray":
            {
                var spiral = g.AddNode(GeoNodeType.CurveSpiral, 60, 80);
                spiral.SetInt("Resolution", 36);
                spiral.SetFloat("Rotations", 3f);
                spiral.SetFloat("StartRadius", 0.15f);
                spiral.SetFloat("EndRadius", 1.15f);
                spiral.SetFloat("Height", 1.6f);

                var cube = g.AddNode(GeoNodeType.MeshCube, 60, 320);
                cube.SetVector("Size", new Vector3(0.18f, 0.18f, 0.18f));

                var inst = g.AddNode(GeoNodeType.InstanceOnPoints, 340, 120);
                var outp = g.AddNode(GeoNodeType.GroupOutput, 600, 120);

                g.Connect(spiral.Id, "Curve", inst.Id, "Points");
                g.Connect(cube.Id, "Mesh", inst.Id, "Instance");
                g.Connect(inst.Id, "Instances", outp.Id, "Geometry");
                return g;
            }

            case "SurfaceScatter":
            {
                var inp = g.AddNode(GeoNodeType.GroupInput, 40, 60);
                var dist = g.AddNode(GeoNodeType.DistributePointsOnFaces, 240, 180);
                dist.SetInt("Count", 60);

                var ico = g.AddNode(GeoNodeType.MeshIcoSphere, 240, 370);
                ico.SetFloat("Radius", 0.08f);
                ico.SetInt("Subdivisions", 1);

                var rand = g.AddNode(GeoNodeType.RandomValue, 470, 380);
                rand.SetFloat("Min", 0.5f);
                rand.SetFloat("Max", 1.6f);

                var inst = g.AddNode(GeoNodeType.InstanceOnPoints, 500, 180);
                var join = g.AddNode(GeoNodeType.JoinGeometry, 760, 90);
                var outp = g.AddNode(GeoNodeType.GroupOutput, 980, 90);

                g.Connect(inp.Id, "Geometry", dist.Id, "Mesh");
                g.Connect(dist.Id, "Points", inst.Id, "Points");
                g.Connect(ico.Id, "Mesh", inst.Id, "Instance");
                g.Connect(rand.Id, "Value", inst.Id, "Scale");
                g.Connect(inp.Id, "Geometry", join.Id, "GeoA");
                g.Connect(inst.Id, "Instances", join.Id, "GeoB");
                g.Connect(join.Id, "Geometry", outp.Id, "Geometry");
                return g;
            }

            case "PulseRing":
            {
                var circle = g.AddNode(GeoNodeType.CurveCircle, 40, 80);
                circle.SetInt("Resolution", 24);
                circle.SetFloat("Radius", 1.2f);

                var cube = g.AddNode(GeoNodeType.MeshCube, 40, 240);
                cube.SetVector("Size", new Vector3(0.15f, 0.15f, 0.15f));

                var idx = g.AddNode(GeoNodeType.Index, 40, 430);
                var idxMul = g.AddNode(GeoNodeType.Math, 240, 420);
                idxMul.SetString("Op", "Multiply");
                idxMul.SetFloat("B", 0.5f);

                var time = g.AddNode(GeoNodeType.SceneTime, 40, 560);
                var timeMul = g.AddNode(GeoNodeType.Math, 240, 560);
                timeMul.SetString("Op", "Multiply");
                timeMul.SetFloat("B", 3f);

                var addPhase = g.AddNode(GeoNodeType.Math, 450, 470);
                addPhase.SetString("Op", "Add");

                var sinOp = g.AddNode(GeoNodeType.Math, 650, 470);
                sinOp.SetString("Op", "Sine");

                var map = g.AddNode(GeoNodeType.MapRange, 850, 450);
                map.SetFloat("FromMin", -1f);
                map.SetFloat("FromMax", 1f);
                map.SetFloat("ToMin", 0.4f);
                map.SetFloat("ToMax", 2.6f);

                var comb = g.AddNode(GeoNodeType.CombineXyz, 1060, 430);
                comb.SetFloat("X", 1f);
                comb.SetFloat("Z", 1f);

                var inst = g.AddNode(GeoNodeType.InstanceOnPoints, 650, 120);
                var outp = g.AddNode(GeoNodeType.GroupOutput, 920, 120);

                g.Connect(idx.Id, "Index", idxMul.Id, "A");
                g.Connect(time.Id, "Seconds", timeMul.Id, "A");
                g.Connect(idxMul.Id, "Value", addPhase.Id, "A");
                g.Connect(timeMul.Id, "Value", addPhase.Id, "B");
                g.Connect(addPhase.Id, "Value", sinOp.Id, "A");
                g.Connect(sinOp.Id, "Value", map.Id, "Value");
                g.Connect(map.Id, "Result", comb.Id, "Y");
                g.Connect(circle.Id, "Curve", inst.Id, "Points");
                g.Connect(cube.Id, "Mesh", inst.Id, "Instance");
                g.Connect(comb.Id, "Vector", inst.Id, "Scale");
                g.Connect(inst.Id, "Instances", outp.Id, "Geometry");
                return g;
            }

            case "CurveTube":
            {
                var spiral = g.AddNode(GeoNodeType.CurveSpiral, 40, 90);
                spiral.SetFloat("Height", 1.8f);
                spiral.SetFloat("Rotations", 2.5f);
                var tube = g.AddNode(GeoNodeType.CurveToMesh, 300, 90);
                tube.SetFloat("Radius", 0.08f);
                tube.SetInt("Resolution", 12);
                var outp = g.AddNode(GeoNodeType.GroupOutput, 560, 90);

                g.Connect(spiral.Id, "Curve", tube.Id, "Curve");
                g.Connect(tube.Id, "Mesh", outp.Id, "Geometry");
                return g;
            }

            case "FaceExplode":
            {
                var inp = g.AddNode(GeoNodeType.GroupInput, 40, 90);
                var split = g.AddNode(GeoNodeType.SplitEdges, 240, 90);
                var noise = g.AddNode(GeoNodeType.NoiseTexture, 40, 240);
                noise.SetFloat("Scale", 2.2f);
                var ramp = g.AddNode(GeoNodeType.ColorRamp, 260, 240);
                var scaleEl = g.AddNode(GeoNodeType.ScaleElements, 530, 90);
                var outp = g.AddNode(GeoNodeType.GroupOutput, 780, 90);

                g.Connect(inp.Id, "Geometry", split.Id, "Mesh");
                g.Connect(split.Id, "Mesh", scaleEl.Id, "Geometry");
                g.Connect(noise.Id, "Fac", ramp.Id, "Fac");
                g.Connect(ramp.Id, "Value", scaleEl.Id, "Scale");
                g.Connect(scaleEl.Id, "Geometry", outp.Id, "Geometry");
                return g;
            }

            case "AudioEqualizer":
            {
                var line = g.AddNode(GeoNodeType.CurveLine, 40, 80);
                line.SetVector("Start", new Vector3(-2.3f, 0f, 0f));
                line.SetVector("End", new Vector3(2.3f, 0f, 0f));
                line.SetInt("Count", 24);

                var cube = g.AddNode(GeoNodeType.MeshCube, 40, 250);
                cube.SetVector("Size", new Vector3(0.14f, 1.0f, 0.2f));

                var idx = g.AddNode(GeoNodeType.Index, 40, 460);
                var idxMap = g.AddNode(GeoNodeType.MapRange, 220, 440);
                idxMap.SetFloat("FromMin", 0f);
                idxMap.SetFloat("FromMax", 23f);
                idxMap.SetFloat("ToMin", 0f);
                idxMap.SetFloat("ToMax", 1f);

                var audio = g.AddNode(GeoNodeType.AudioReactive, 440, 430);
                audio.SetFloat("Gain", 2.2f);

                var scMap = g.AddNode(GeoNodeType.MapRange, 680, 430);
                scMap.SetFloat("FromMin", 0f);
                scMap.SetFloat("FromMax", 1f);
                scMap.SetFloat("ToMin", 0.2f);
                scMap.SetFloat("ToMax", 3.5f);

                var comb = g.AddNode(GeoNodeType.CombineXyz, 900, 410);
                comb.SetFloat("X", 1f);
                comb.SetFloat("Z", 1f);

                var inst = g.AddNode(GeoNodeType.InstanceOnPoints, 620, 110);
                inst.SetBool("AlignRotation", false);
                var outp = g.AddNode(GeoNodeType.GroupOutput, 900, 110);

                g.Connect(idx.Id, "Index", idxMap.Id, "Value");
                g.Connect(idxMap.Id, "Result", audio.Id, "Band");
                g.Connect(audio.Id, "BandValue", scMap.Id, "Value");
                g.Connect(scMap.Id, "Result", comb.Id, "Y");
                g.Connect(line.Id, "Curve", inst.Id, "Points");
                g.Connect(cube.Id, "Mesh", inst.Id, "Instance");
                g.Connect(comb.Id, "Vector", inst.Id, "Scale");
                g.Connect(inst.Id, "Instances", outp.Id, "Geometry");
                return g;
            }

            case "CameraFlythrough":
            {
                var spiral = g.AddNode(GeoNodeType.CurveSpiral, 40, 80);
                spiral.SetFloat("Height", 2.5f);
                spiral.SetFloat("Rotations", 2.0f);
                spiral.SetFloat("StartRadius", 1.8f);
                spiral.SetFloat("EndRadius", 1.2f);

                var resample = g.AddNode(GeoNodeType.ResampleCurve, 260, 80);
                resample.SetInt("Count", 64);

                var setRad = g.AddNode(GeoNodeType.SetCurveRadius, 480, 80);
                setRad.SetFloat("Radius", 0.05f);

                var time = g.AddNode(GeoNodeType.SceneTime, 480, 320);

                var camFollow = g.AddNode(GeoNodeType.CameraFollowCurve, 710, 80);
                camFollow.SetString("LookMode", "Tangent");
                camFollow.SetVector("Offset", new Vector3(0f, 0.25f, 0f));

                var toMesh = g.AddNode(GeoNodeType.CurveToMesh, 960, 80);
                toMesh.SetFloat("Radius", 0.05f);
                toMesh.SetInt("Resolution", 10);

                var outp = g.AddNode(GeoNodeType.GroupOutput, 1200, 80);

                g.Connect(spiral.Id, "Curve", resample.Id, "Curve");
                g.Connect(resample.Id, "Curve", setRad.Id, "Curve");
                g.Connect(setRad.Id, "Curve", camFollow.Id, "Geometry");
                g.Connect(time.Id, "Progress", camFollow.Id, "Progress");
                g.Connect(camFollow.Id, "Geometry", toMesh.Id, "Curve");
                g.Connect(toMesh.Id, "Mesh", outp.Id, "Geometry");
                return g;
            }

            default:
                return CreateDefaultPassthrough();
        }
    }
}

public sealed class GeoRampStop
{
    public float Position { get; set; }
    public float Brightness { get; set; }
    public float R { get; set; }
    public float G { get; set; }
    public float B { get; set; }

    public GeoRampStop() { }

    public GeoRampStop(float pos, float brightness)
    {
        Position = Math.Clamp(pos, 0f, 1f);
        float c = Math.Clamp(brightness, 0f, 1f);
        Brightness = c;
        R = c;
        G = c;
        B = c;
    }

    public GeoRampStop(float pos, float r, float g, float b)
    {
        Position = Math.Clamp(pos, 0f, 1f);
        R = Math.Clamp(r, 0f, 1f);
        G = Math.Clamp(g, 0f, 1f);
        B = Math.Clamp(b, 0f, 1f);
        Brightness = 0.2126f * R + 0.7152f * G + 0.0722f * B;
    }

    public static List<GeoRampStop> CreateDefaultStops() => new()
    {
        new GeoRampStop(0f, 0f),
        new GeoRampStop(1f, 1f),
    };

    public static List<GeoRampStop> ParseRampStops(string? serialized)
    {
        if (string.IsNullOrWhiteSpace(serialized))
            return CreateDefaultStops();

        var result = new List<GeoRampStop>();
        var items = serialized.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (string item in items)
        {
            var parts = item.Split(':');
            if (parts.Length >= 4 &&
                float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float p) &&
                float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float r) &&
                float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float g) &&
                float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float b))
            {
                result.Add(new GeoRampStop(p, r, g, b));
            }
            else if (parts.Length >= 2 &&
                float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float p2) &&
                float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float v2))
            {
                result.Add(new GeoRampStop(p2, v2));
            }
        }

        if (result.Count == 0)
            return CreateDefaultStops();
        result.Sort((a, b) => a.Position.CompareTo(b.Position));
        return result;
    }

    public static string SerializeRampStops(IReadOnlyList<GeoRampStop>? stops)
    {
        if (stops == null || stops.Count == 0)
            stops = CreateDefaultStops();

        return string.Join(";", stops.Select(s =>
            string.Format(CultureInfo.InvariantCulture, "{0:0.####}:{1:0.####}:{2:0.####}:{3:0.####}",
                Math.Clamp(s.Position, 0f, 1f),
                Math.Clamp(s.R, 0f, 1f),
                Math.Clamp(s.G, 0f, 1f),
                Math.Clamp(s.B, 0f, 1f))));
    }

    public static (float Value, Vector3 Color) EvaluateRamp(IReadOnlyList<GeoRampStop> stops, string interpolation, float fac)
    {
        if (stops == null || stops.Count == 0)
        {
            float c = Math.Clamp(fac, 0f, 1f);
            return (c, new Vector3(c, c, c));
        }

        float f = Math.Clamp(fac, 0f, 1f);
        var first = stops[0];
        if (f <= first.Position || stops.Count == 1)
            return (first.Brightness, new Vector3(first.R, first.G, first.B));

        var last = stops[^1];
        if (f >= last.Position)
            return (last.Brightness, new Vector3(last.R, last.G, last.B));

        for (int i = 0; i < stops.Count - 1; i++)
        {
            var a = stops[i];
            var b = stops[i + 1];
            if (f <= b.Position)
            {
                if (string.Equals(interpolation, "Constant", StringComparison.OrdinalIgnoreCase))
                    return (a.Brightness, new Vector3(a.R, a.G, a.B));

                float span = b.Position - a.Position;
                float t = span > 1e-6f ? Math.Clamp((f - a.Position) / span, 0f, 1f) : 0f;
                if (string.Equals(interpolation, "Ease", StringComparison.OrdinalIgnoreCase))
                    t = t * t * (3f - 2f * t);

                float val = a.Brightness + (b.Brightness - a.Brightness) * t;
                var col = new Vector3(
                    a.R + (b.R - a.R) * t,
                    a.G + (b.G - a.G) * t,
                    a.B + (b.B - a.B) * t);
                return (val, col);
            }
        }

        return (last.Brightness, new Vector3(last.R, last.G, last.B));
    }
}

internal sealed class GeoNodeClipboardPayload
{
    public int Version { get; set; } = 1;
    public float CenterX { get; set; }
    public float CenterY { get; set; }
    public List<GeoNodeData> Nodes { get; set; } = new();
    public List<GeoNodeLink> Links { get; set; } = new();
}

internal static class GeoNodeClipboard
{
    private static readonly object s_lock = new();
    private static GeoNodeClipboardPayload? s_payload;

    public static bool HasData
    {
        get { lock (s_lock) return s_payload != null && s_payload.Nodes.Count > 0; }
    }

    public static void CopySubgraph(GeometryNodeGraph graph, IReadOnlyCollection<int> selectedIds)
    {
        if (graph == null || selectedIds == null || selectedIds.Count == 0) return;
        var idSet = new HashSet<int>();
        var nodes = new List<GeoNodeData>();
        foreach (int id in selectedIds)
        {
            var n = graph.FindNode(id);
            if (n == null || n.Type == GeoNodeType.GroupOutput) continue;
            if (idSet.Add(id)) nodes.Add(n.Clone());
        }
        if (nodes.Count == 0) return;

        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;
        foreach (var n in nodes)
        {
            var spec = GeoNodeRegistry.GetSpec(n.Type);
            minX = MathF.Min(minX, n.X);
            minY = MathF.Min(minY, n.Y);
            maxX = MathF.Max(maxX, n.X + spec.DefaultWidth);
            maxY = MathF.Max(maxY, n.Y + 120f);
        }

        var links = new List<GeoNodeLink>();
        foreach (var l in graph.Links)
        {
            if (idSet.Contains(l.FromNodeId) && idSet.Contains(l.ToNodeId))
                links.Add(l.Clone());
        }

        lock (s_lock)
        {
            s_payload = new GeoNodeClipboardPayload
            {
                CenterX = (minX + maxX) * 0.5f,
                CenterY = (minY + maxY) * 0.5f,
                Nodes = nodes,
                Links = links,
            };
        }
    }

    public static List<int> Paste(GeometryNodeGraph graph, Vector2 targetWorldCenter)
    {
        GeoNodeClipboardPayload? payload;
        lock (s_lock) payload = s_payload;
        if (payload == null || payload.Nodes.Count == 0) return new List<int>();

        float dx = targetWorldCenter.X - payload.CenterX;
        float dy = targetWorldCenter.Y - payload.CenterY;
        var idMap = new Dictionary<int, int>();
        var pastedIds = new List<int>();

        foreach (var n in payload.Nodes)
        {
            var copy = n.Clone();
            copy.Id = Math.Max(1, graph.NextNodeId++);
            copy.X += dx;
            copy.Y += dy;
            graph.Nodes.Add(copy);
            idMap[n.Id] = copy.Id;
            pastedIds.Add(copy.Id);
        }

        foreach (var l in payload.Links)
        {
            if (idMap.TryGetValue(l.FromNodeId, out int nf) && idMap.TryGetValue(l.ToNodeId, out int nt))
            {
                graph.Connect(nf, l.FromSocket, nt, l.ToSocket);
            }
        }
        return pastedIds;
    }
}

