using System;
using System.Collections.Generic;
using System.Numerics;
using Iyahon_D3D11Renderer_Core.Model3D;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modeling;
using Iyahon_D3D11Renderer_Core.Viewport3D.Modifiers;
using Iyahon_D3D11Renderer_Core.Viewport3D.Shading;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Viewport3D.GeometryNodes;

internal static class GeometryNodeEvaluator
{
    public const int MaxOutputFaces = MeshModifierEvaluator.MaxOutputFaces;
    public const int MaxOutputVertices = MeshModifierEvaluator.MaxOutputVertices;
    public const int MaxPoints = 4000;
    private const int MaxRecursionDepth = 64;
    private const float Deg2Rad = MathF.PI / 180f;
    private const float Rad2Deg = 180f / MathF.PI;

    internal struct GeoPoint
    {
        public Vector3 Position;
        public Vector3 Normal;
        public Vector3 RotationDeg;
        public Vector3 Scale;
        public float Radius;
        public int Index;
    }

    internal sealed class GeoPayload
    {
        public EditableMesh Mesh { get; set; } = new();
        public List<GeoPoint> Points { get; set; } = new();

        public GeoPayload Clone()
        {
            var copy = new GeoPayload { Mesh = Mesh.Clone() };
            copy.Points.AddRange(Points);
            return copy;
        }
    }

    internal struct GeoFieldContext
    {
        public Vector3 Position;
        public Vector3 Normal;
        public Vector2 UV;
        public Vector3 PointRotationDeg;
        public int Index;
        public int Count;
        public float TimeSeconds;
        public float Frame;
        public float Progress;
    }

    private sealed class EvalContext
    {
        public required GeometryNodeGraph Graph;
        public required EditableMesh GroupInputMesh;
        public required ShaderEvalTime Time;
        public SceneModifierContext? SceneContext;
        public int SelfLayer = -1;
        public Matrix4x4 SelfModelToWorld = Matrix4x4.Identity;
        public HashSet<int>? VisitingLayers;
        public bool UseBlenderAxis;
        public Dictionary<(int NodeId, string SocketName), GeoPayload> GeoCache { get; } = new();
        public Dictionary<int, (int Width, int Height, byte[] Bgra)> LayerSampleCache { get; } = new();
        public Dictionary<int, ProximityTargetData> ProximityCache { get; } = new();
        public Dictionary<int, (Vector3 Pos, Vector3 Dir)> CameraFollowCache { get; } = new();
    }

    private sealed class ProximityTargetData
    {
        public List<Vector3> Points = new();
        public List<(Vector3 A, Vector3 B, Vector3 C)> Triangles = new();
    }

    public static EditableMesh Evaluate(
        EditableMesh inputMesh,
        string? serializedGraph,
        ShaderEvalTime? evalTime = null,
        SceneModifierContext? sceneCtx = null,
        int selfLayer = -1,
        Matrix4x4? selfModelToWorld = null,
        HashSet<int>? visitingLayers = null)
    {
        if (string.IsNullOrWhiteSpace(serializedGraph) ||
            !GeometryNodeGraph.TryDeserialize(serializedGraph, out var graph))
        {
            return inputMesh.Clone();
        }
        return Evaluate(inputMesh, graph, evalTime, sceneCtx, selfLayer, selfModelToWorld, visitingLayers);
    }

    public static EditableMesh Evaluate(
        EditableMesh inputMesh,
        GeometryNodeGraph? graph,
        ShaderEvalTime? evalTime = null,
        SceneModifierContext? sceneCtx = null,
        int selfLayer = -1,
        Matrix4x4? selfModelToWorld = null,
        HashSet<int>? visitingLayers = null)
    {
        if (graph == null)
            return inputMesh.Clone();

        var outNode = graph.FindGroupOutput();
        if (outNode == null)
            return inputMesh.Clone();

        try
        {
            bool useBlender = BlenderAxisContext.IsBlenderAxisActive;
            EditableMesh workInput = inputMesh;
            if (useBlender)
            {
                workInput = inputMesh.Clone();
                ConvertMeshToBlenderZUp(workInput);
            }

            var ctx = new EvalContext
            {
                Graph = graph,
                GroupInputMesh = workInput,
                Time = evalTime ?? ShaderEvalTime.Default,
                SceneContext = sceneCtx,
                SelfLayer = selfLayer,
                SelfModelToWorld = selfModelToWorld ?? Matrix4x4.Identity,
                VisitingLayers = visitingLayers,
                UseBlenderAxis = useBlender,
            };

            var link = graph.FindLinkTo(outNode.Id, "Geometry");
            if (link == null)
                return inputMesh.Clone();

            var payload = EvalGeometry(ctx, link.FromNodeId, link.FromSocket, 0);
            if (payload.Mesh.Faces.Count == 0 && payload.Points.Count > 0)
            {
                payload.Mesh = BuildPointPreviewMarkers(payload.Points, inputMesh.Materials);
            }

            if (payload.Mesh.Materials.Count == 0)
            {
                payload.Mesh.Materials.Add(inputMesh.Materials.Count > 0
                    ? inputMesh.Materials[0].Clone()
                    : new EditableMaterial { Name = "Default" });
            }

            if (useBlender && payload.Mesh.Vertices.Count > 0)
            {
                ConvertMeshToModelLocalYUp(payload.Mesh);
            }

            if (payload.Mesh.Faces.Count > 0)
            {
                payload.Mesh.RebuildEdges(false);
                payload.Mesh.RecalculateNormals();
            }
            return payload.Mesh;
        }
        catch
        {
            return inputMesh.Clone();
        }
    }

    private static void ConvertMeshToBlenderZUp(EditableMesh mesh)
    {
        if (mesh.Vertices.Count == 0) return;
        SceneModifierContext.TransformMeshInPlace(mesh, BlenderAxisMath.ModelLocalToBlenderLocal);
    }

    private static void ConvertMeshToModelLocalYUp(EditableMesh mesh)
    {
        if (mesh.Vertices.Count == 0) return;
        SceneModifierContext.TransformMeshInPlace(mesh, BlenderAxisMath.BlenderLocalToModelLocal);
    }

    private static GeoFieldContext CreateDefaultFieldCtx(EvalContext ctx) => new()
    {
        Position = Vector3.Zero,
        Normal = ctx.UseBlenderAxis ? Vector3.UnitZ : Vector3.UnitY,
        PointRotationDeg = Vector3.Zero,
        Index = 0,
        Count = 1,
        TimeSeconds = ctx.Time.Seconds,
        Frame = ctx.Time.Frame,
        Progress = ctx.Time.Progress,
    };

    private static GeoPayload EvalGeoInput(EvalContext ctx, int nodeId, string socketName, int depth)
    {
        var link = ctx.Graph.FindLinkTo(nodeId, socketName);
        if (link == null)
            return new GeoPayload();
        return EvalGeometry(ctx, link.FromNodeId, link.FromSocket, depth + 1);
    }

    private static GeoPayload EvalGeometry(EvalContext ctx, int nodeId, string outputSocket, int depth)
    {
        if (depth > MaxRecursionDepth)
            return new GeoPayload();

        var cacheKey = (nodeId, outputSocket);
        if (ctx.GeoCache.TryGetValue(cacheKey, out var cached))
            return cached.Clone();

        var node = ctx.Graph.FindNode(nodeId);
        if (node == null)
            return new GeoPayload();

        var result = EvaluateGeometryNodeInternal(ctx, node, outputSocket, depth);
        ctx.GeoCache[cacheKey] = result;
        return result.Clone();
    }

    private static GeoPayload EvaluateGeometryNodeInternal(EvalContext ctx, GeoNodeData node, string outputSocket, int depth)
    {
        var fCtx = CreateDefaultFieldCtx(ctx);
        switch (node.Type)
        {
            case GeoNodeType.GroupInput:
                return new GeoPayload { Mesh = ctx.GroupInputMesh.Clone() };

            // ── Mesh Primitives ──
            case GeoNodeType.MeshCube:
            {
                Vector3 size = EvalVectorInput(ctx, node, "Size", fCtx, depth);
                int vx = Math.Clamp(EvalIntInput(ctx, node, "VerticesX", fCtx, depth), 2, 32);
                int vy = Math.Clamp(EvalIntInput(ctx, node, "VerticesY", fCtx, depth), 2, 32);
                int vz = Math.Clamp(EvalIntInput(ctx, node, "VerticesZ", fCtx, depth), 2, 32);
                var mesh = BuildSubdividedBox(size, vx, vy, vz, DefaultMaterial(ctx));
                return new GeoPayload { Mesh = mesh };
            }

            case GeoNodeType.MeshUvSphere:
            {
                int seg = Math.Clamp(EvalIntInput(ctx, node, "Segments", fCtx, depth), 3, 64);
                int rings = Math.Clamp(EvalIntInput(ctx, node, "Rings", fCtx, depth), 3, 48);
                float r = Math.Clamp(EvalFloatInput(ctx, node, "Radius", fCtx, depth), 0.01f, 50f);
                var mesh = EditableMesh.CreatePrimitive(EditablePrimitiveType.UvSphere, r * 2f, seg, rings, 2, 0.35f, true, DefaultMaterial(ctx));
                if (ctx.UseBlenderAxis) ConvertMeshToBlenderZUp(mesh);
                return new GeoPayload { Mesh = mesh };
            }

            case GeoNodeType.MeshIcoSphere:
            {
                float r = Math.Clamp(EvalFloatInput(ctx, node, "Radius", fCtx, depth), 0.01f, 50f);
                int sub = Math.Clamp(EvalIntInput(ctx, node, "Subdivisions", fCtx, depth), 0, 4);
                var mesh = EditableMesh.CreatePrimitive(EditablePrimitiveType.IcoSphere, r * 2f, 24, 16, sub, 0.35f, true, DefaultMaterial(ctx));
                if (ctx.UseBlenderAxis) ConvertMeshToBlenderZUp(mesh);
                return new GeoPayload { Mesh = mesh };
            }

            case GeoNodeType.MeshCylinder:
            {
                int verts = Math.Clamp(EvalIntInput(ctx, node, "Vertices", fCtx, depth), 3, 64);
                float r = Math.Clamp(EvalFloatInput(ctx, node, "Radius", fCtx, depth), 0.01f, 50f);
                float h = Math.Clamp(EvalFloatInput(ctx, node, "Depth", fCtx, depth), 0.01f, 100f);
                var mesh = EditableMesh.CreatePrimitive(EditablePrimitiveType.Cylinder, 1f, verts, 16, 2, 0.35f, true, DefaultMaterial(ctx));
                ScaleMeshUniformAxes(mesh, new Vector3(r * 2f, h, r * 2f));
                if (ctx.UseBlenderAxis) ConvertMeshToBlenderZUp(mesh);
                return new GeoPayload { Mesh = mesh };
            }

            case GeoNodeType.MeshCone:
            {
                int verts = Math.Clamp(EvalIntInput(ctx, node, "Vertices", fCtx, depth), 3, 64);
                float r = Math.Clamp(EvalFloatInput(ctx, node, "Radius", fCtx, depth), 0.01f, 50f);
                float h = Math.Clamp(EvalFloatInput(ctx, node, "Depth", fCtx, depth), 0.01f, 100f);
                var mesh = EditableMesh.CreatePrimitive(EditablePrimitiveType.Cone, 1f, verts, 16, 2, 0.35f, true, DefaultMaterial(ctx));
                ScaleMeshUniformAxes(mesh, new Vector3(r * 2f, h, r * 2f));
                if (ctx.UseBlenderAxis) ConvertMeshToBlenderZUp(mesh);
                return new GeoPayload { Mesh = mesh };
            }

            case GeoNodeType.MeshTorus:
            {
                int maj = Math.Clamp(EvalIntInput(ctx, node, "MajorSegments", fCtx, depth), 3, 64);
                int min = Math.Clamp(EvalIntInput(ctx, node, "MinorSegments", fCtx, depth), 3, 32);
                float r = Math.Clamp(EvalFloatInput(ctx, node, "Radius", fCtx, depth), 0.01f, 50f);
                float tr = Math.Clamp(EvalFloatInput(ctx, node, "TubeRatio", fCtx, depth), 0.05f, 0.95f);
                var mesh = EditableMesh.CreatePrimitive(EditablePrimitiveType.Torus, r * 2f, maj, min, 2, tr, true, DefaultMaterial(ctx));
                if (ctx.UseBlenderAxis) ConvertMeshToBlenderZUp(mesh);
                return new GeoPayload { Mesh = mesh };
            }

            case GeoNodeType.MeshGrid:
            {
                float sx = Math.Clamp(EvalFloatInput(ctx, node, "SizeX", fCtx, depth), 0.01f, 100f);
                float sy = Math.Clamp(EvalFloatInput(ctx, node, "SizeY", fCtx, depth), 0.01f, 100f);
                int vx = Math.Clamp(EvalIntInput(ctx, node, "VerticesX", fCtx, depth), 2, 96);
                int vy = Math.Clamp(EvalIntInput(ctx, node, "VerticesY", fCtx, depth), 2, 96);
                var mesh = BuildMeshGrid(sx, sy, vx, vy, DefaultMaterial(ctx));
                if (ctx.UseBlenderAxis) ConvertMeshToBlenderZUp(mesh);
                return new GeoPayload { Mesh = mesh };
            }

            case GeoNodeType.MeshCircle:
            {
                int verts = Math.Clamp(EvalIntInput(ctx, node, "Vertices", fCtx, depth), 3, 64);
                float r = Math.Clamp(EvalFloatInput(ctx, node, "Radius", fCtx, depth), 0.01f, 50f);
                var mesh = EditableMesh.CreatePrimitive(EditablePrimitiveType.Circle, r * 2f, verts, 16, 2, 0.35f, false, DefaultMaterial(ctx));
                if (ctx.UseBlenderAxis) ConvertMeshToBlenderZUp(mesh);
                return new GeoPayload { Mesh = mesh };
            }

            // ── Curve Point Generators ──
            case GeoNodeType.CurveLine:
            {
                Vector3 p0 = EvalVectorInput(ctx, node, "Start", fCtx, depth);
                Vector3 p1 = EvalVectorInput(ctx, node, "End", fCtx, depth);
                int cnt = Math.Clamp(EvalIntInput(ctx, node, "Count", fCtx, depth), 2, MaxPoints);
                Vector3 dir = p1 - p0;
                Vector3 tang = dir.LengthSquared() > 1e-8f ? Vector3.Normalize(dir) : Vector3.UnitX;
                Vector3 rotDeg = DirectionToEulerDeg(tang);
                var pts = new List<GeoPoint>(cnt);
                for (int i = 0; i < cnt; i++)
                {
                    float t = cnt > 1 ? (float)i / (cnt - 1) : 0f;
                    pts.Add(new GeoPoint
                    {
                        Position = Vector3.Lerp(p0, p1, t),
                        Normal = tang,
                        RotationDeg = rotDeg,
                        Scale = Vector3.One,
                        Index = i,
                    });
                }
                return new GeoPayload { Points = pts };
            }

            case GeoNodeType.CurveCircle:
            {
                int res = Math.Clamp(EvalIntInput(ctx, node, "Resolution", fCtx, depth), 3, MaxPoints);
                float r = Math.Clamp(EvalFloatInput(ctx, node, "Radius", fCtx, depth), 0.01f, 100f);
                var pts = new List<GeoPoint>(res);
                for (int i = 0; i < res; i++)
                {
                    float ang = MathF.Tau * i / res;
                    Vector3 radial = ctx.UseBlenderAxis
                        ? new(MathF.Cos(ang), MathF.Sin(ang), 0f)
                        : new(MathF.Cos(ang), 0f, MathF.Sin(ang));
                    Vector3 tang = ctx.UseBlenderAxis
                        ? new(-MathF.Sin(ang), MathF.Cos(ang), 0f)
                        : new(-MathF.Sin(ang), 0f, MathF.Cos(ang));
                    pts.Add(new GeoPoint
                    {
                        Position = radial * r,
                        Normal = radial,
                        RotationDeg = DirectionToEulerDeg(tang),
                        Scale = Vector3.One,
                        Index = i,
                    });
                }
                return new GeoPayload { Points = pts };
            }

            case GeoNodeType.CurveSpiral:
            {
                int res = Math.Clamp(EvalIntInput(ctx, node, "Resolution", fCtx, depth), 3, MaxPoints);
                float rots = Math.Clamp(EvalFloatInput(ctx, node, "Rotations", fCtx, depth), 0.05f, 50f);
                float r0 = EvalFloatInput(ctx, node, "StartRadius", fCtx, depth);
                float r1 = EvalFloatInput(ctx, node, "EndRadius", fCtx, depth);
                float h = EvalFloatInput(ctx, node, "Height", fCtx, depth);
                var pts = new List<GeoPoint>(res);
                for (int i = 0; i < res; i++)
                {
                    float t = res > 1 ? (float)i / (res - 1) : 0f;
                    float ang = MathF.Tau * rots * t;
                    float r = r0 + (r1 - r0) * t;
                    Vector3 pos = ctx.UseBlenderAxis
                        ? new(MathF.Cos(ang) * r, MathF.Sin(ang) * r, (t - 0.5f) * h)
                        : new(MathF.Cos(ang) * r, (t - 0.5f) * h, MathF.Sin(ang) * r);
                    Vector3 tang = ctx.UseBlenderAxis
                        ? new(-MathF.Sin(ang), MathF.Cos(ang), 0f)
                        : new(-MathF.Sin(ang), 0f, MathF.Cos(ang));
                    Vector3 norm = ctx.UseBlenderAxis
                        ? new(MathF.Cos(ang), MathF.Sin(ang), 0f)
                        : new(MathF.Cos(ang), 0f, MathF.Sin(ang));
                    pts.Add(new GeoPoint
                    {
                        Position = pos,
                        Normal = norm,
                        RotationDeg = DirectionToEulerDeg(tang),
                        Scale = Vector3.One,
                        Index = i,
                    });
                }
                return new GeoPayload { Points = pts };
            }

            // ── Geometry Operations ──
            case GeoNodeType.TransformGeometry:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Geometry", depth);
                Vector3 tr = EvalVectorInput(ctx, node, "Translation", fCtx, depth);
                Vector3 rot = EvalVectorInput(ctx, node, "Rotation", fCtx, depth);
                Vector3 sc = EvalVectorInput(ctx, node, "Scale", fCtx, depth);
                var mat = Matrix4x4.CreateScale(NonZero(sc.X), NonZero(sc.Y), NonZero(sc.Z))
                        * Matrix4x4.CreateRotationX(rot.X * Deg2Rad)
                        * Matrix4x4.CreateRotationY(rot.Y * Deg2Rad)
                        * Matrix4x4.CreateRotationZ(rot.Z * Deg2Rad)
                        * Matrix4x4.CreateTranslation(tr);

                if (geo.Mesh.Vertices.Count > 0)
                    SceneModifierContext.TransformMeshInPlace(geo.Mesh, mat);

                for (int i = 0; i < geo.Points.Count; i++)
                {
                    var p = geo.Points[i];
                    p.Position = Vector3.Transform(p.Position, mat);
                    Vector3 n = Vector3.TransformNormal(p.Normal, mat);
                    p.Normal = n.LengthSquared() > 1e-8f ? Vector3.Normalize(n) : (ctx.UseBlenderAxis ? Vector3.UnitZ : Vector3.UnitY);
                    p.RotationDeg += rot;
                    p.Scale *= sc;
                    geo.Points[i] = p;
                }
                return geo;
            }

            case GeoNodeType.JoinGeometry:
            {
                var result = new GeoPayload();
                string[] inputs = { "GeoA", "GeoB", "GeoC", "GeoD" };
                foreach (string name in inputs)
                {
                    var part = EvalGeoInput(ctx, node.Id, name, depth);
                    if (part.Mesh.Vertices.Count > 0 && part.Mesh.Faces.Count > 0)
                    {
                        if (result.Mesh.Faces.Count + part.Mesh.Faces.Count <= MaxOutputFaces &&
                            result.Mesh.Vertices.Count + part.Mesh.Vertices.Count <= MaxOutputVertices)
                        {
                            AppendMesh(result.Mesh, part.Mesh);
                        }
                    }
                    if (part.Points.Count > 0 && result.Points.Count < MaxPoints)
                    {
                        int remain = MaxPoints - result.Points.Count;
                        int take = Math.Min(remain, part.Points.Count);
                        int baseIdx = result.Points.Count;
                        for (int k = 0; k < take; k++)
                        {
                            var pt = part.Points[k];
                            pt.Index = baseIdx + k;
                            result.Points.Add(pt);
                        }
                    }
                }
                return result;
            }

            case GeoNodeType.SetPosition:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Geometry", depth);
                bool hasPosLink = ctx.Graph.FindLinkTo(node.Id, "Position") != null;
                bool hasSelLink = ctx.Graph.FindLinkTo(node.Id, "Selection") != null;
                bool defaultSel = node.GetBool("Selection", true);

                int vCount = geo.Mesh.Vertices.Count;
                for (int i = 0; i < vCount; i++)
                {
                    var v = geo.Mesh.Vertices[i];
                    var vc = new GeoFieldContext
                    {
                        Position = v.Position,
                        Normal = v.Normal,
                        UV = v.UV,
                        PointRotationDeg = Vector3.Zero,
                        Index = i,
                        Count = vCount,
                        TimeSeconds = ctx.Time.Seconds,
                        Frame = ctx.Time.Frame,
                        Progress = ctx.Time.Progress,
                    };
                    bool sel = hasSelLink ? EvalBoolInput(ctx, node, "Selection", vc, depth) : defaultSel;
                    if (!sel) continue;

                    Vector3 basePos = hasPosLink ? EvalVectorInput(ctx, node, "Position", vc, depth) : v.Position;
                    Vector3 offset = EvalVectorInput(ctx, node, "Offset", vc, depth);
                    Vector3 np = basePos + offset;
                    if (IsFiniteVec3(np)) v.Position = np;
                }
                if (geo.Mesh.Faces.Count > 0)
                    geo.Mesh.RecalculateNormals();

                int pCount = geo.Points.Count;
                for (int i = 0; i < pCount; i++)
                {
                    var p = geo.Points[i];
                    var pc = new GeoFieldContext
                    {
                        Position = p.Position,
                        Normal = p.Normal,
                        PointRotationDeg = p.RotationDeg,
                        Index = i,
                        Count = pCount,
                        TimeSeconds = ctx.Time.Seconds,
                        Frame = ctx.Time.Frame,
                        Progress = ctx.Time.Progress,
                    };
                    bool sel = hasSelLink ? EvalBoolInput(ctx, node, "Selection", pc, depth) : defaultSel;
                    if (!sel) continue;

                    Vector3 basePos = hasPosLink ? EvalVectorInput(ctx, node, "Position", pc, depth) : p.Position;
                    Vector3 offset = EvalVectorInput(ctx, node, "Offset", pc, depth);
                    Vector3 np = basePos + offset;
                    if (IsFiniteVec3(np)) p.Position = np;
                    geo.Points[i] = p;
                }
                return geo;
            }

            case GeoNodeType.SubdivideMesh:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Mesh", depth);
                int levels = Math.Clamp(EvalIntInput(ctx, node, "Level", fCtx, depth), 0, 3);
                if (levels <= 0 || geo.Mesh.Faces.Count == 0) return geo;
                bool catmull = !string.Equals(node.GetString("Mode", "Catmull"), "Simple", StringComparison.OrdinalIgnoreCase);
                var mod = new MeshModifierItem
                {
                    Type = catmull ? MeshModifierType.SubdivisionCatmullClark : MeshModifierType.SubdivisionSimple,
                    SubdivLevels = levels,
                    SubdivSmoothShading = catmull,
                    SubdivKeepCorners = true,
                };
                geo.Mesh = MeshModifierEvaluator.EvaluateSingle(geo.Mesh, mod, ignoreEnabled: true);
                return geo;
            }

            case GeoNodeType.ExtrudeMesh:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Mesh", depth);
                if (geo.Mesh.Faces.Count == 0) return geo;
                bool individual = EvalBoolInput(ctx, node, "Individual", fCtx, depth);
                geo.Mesh = ApplyExtrudeMesh(ctx, node, geo.Mesh, individual, depth);
                return geo;
            }

            case GeoNodeType.SetShadeSmooth:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Geometry", depth);
                bool hasSel = ctx.Graph.FindLinkTo(node.Id, "Selection") != null;
                bool defSel = node.GetBool("Selection", true);
                bool smooth = node.GetBool("ShadeSmooth", true);
                for (int fi = 0; fi < geo.Mesh.Faces.Count; fi++)
                {
                    var face = geo.Mesh.Faces[fi];
                    bool sel = defSel;
                    if (hasSel)
                    {
                        var fc = BuildFaceContext(ctx, geo.Mesh, face, fi);
                        sel = EvalBoolInput(ctx, node, "Selection", fc, depth);
                        smooth = EvalBoolInput(ctx, node, "ShadeSmooth", fc, depth);
                    }
                    if (sel)
                    {
                        face.Smooth = smooth;
                        if (smooth) face.FaceCornerNormals = null;
                    }
                }
                return geo;
            }

            case GeoNodeType.FlipFaces:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Mesh", depth);
                bool hasSel = ctx.Graph.FindLinkTo(node.Id, "Selection") != null;
                bool defSel = node.GetBool("Selection", true);
                for (int fi = 0; fi < geo.Mesh.Faces.Count; fi++)
                {
                    var face = geo.Mesh.Faces[fi];
                    bool sel = hasSel ? EvalBoolInput(ctx, node, "Selection", BuildFaceContext(ctx, geo.Mesh, face, fi), depth) : defSel;
                    if (!sel) continue;
                    face.VertexIndices.Reverse();
                    face.FaceUVs.Reverse();
                    face.FaceCornerNormals?.Reverse();
                }
                geo.Mesh.RecalculateNormals();
                return geo;
            }

            case GeoNodeType.SetMaterialIndex:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Geometry", depth);
                int matIdx = Math.Clamp(EvalIntInput(ctx, node, "MaterialIndex", fCtx, depth), 0, Math.Max(0, geo.Mesh.Materials.Count - 1));
                bool hasSel = ctx.Graph.FindLinkTo(node.Id, "Selection") != null;
                bool defSel = node.GetBool("Selection", true);
                for (int fi = 0; fi < geo.Mesh.Faces.Count; fi++)
                {
                    var face = geo.Mesh.Faces[fi];
                    if (hasSel)
                    {
                        var fc = BuildFaceContext(ctx, geo.Mesh, face, fi);
                        if (!EvalBoolInput(ctx, node, "Selection", fc, depth)) continue;
                        matIdx = Math.Clamp(EvalIntInput(ctx, node, "MaterialIndex", fc, depth), 0, Math.Max(0, geo.Mesh.Materials.Count - 1));
                    }
                    else if (!defSel) continue;
                    face.MaterialIndex = matIdx;
                }
                return geo;
            }

            case GeoNodeType.Triangulate:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Mesh", depth);
                if (geo.Mesh.Faces.Count == 0) return geo;
                var mod = new MeshModifierItem { Type = MeshModifierType.Triangulate };
                geo.Mesh = MeshModifierEvaluator.EvaluateSingle(geo.Mesh, mod, ignoreEnabled: true);
                return geo;
            }

            case GeoNodeType.Solidify:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Mesh", depth);
                if (geo.Mesh.Faces.Count == 0) return geo;
                float thick = EvalFloatInput(ctx, node, "Thickness", fCtx, depth);
                float off = EvalFloatInput(ctx, node, "Offset", fCtx, depth);
                var mod = new MeshModifierItem
                {
                    Type = MeshModifierType.Solidify,
                    SolidifyThickness = thick,
                    SolidifyOffset = off,
                };
                geo.Mesh = MeshModifierEvaluator.EvaluateSingle(geo.Mesh, mod, ignoreEnabled: true);
                return geo;
            }

            case GeoNodeType.SimpleDeform:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Mesh", depth);
                if (geo.Mesh.Faces.Count == 0) return geo;
                string modeStr = node.GetString("DeformMode", "Twist");
                string axisStr = node.GetString("Axis", "Y");
                float angle = EvalFloatInput(ctx, node, "Angle", fCtx, depth);
                var mode = modeStr switch
                {
                    "Bend" => SimpleDeformModeKind.Bend,
                    "Taper" => SimpleDeformModeKind.Taper,
                    "Stretch" => SimpleDeformModeKind.Stretch,
                    _ => SimpleDeformModeKind.Twist,
                };
                var axis = axisStr switch
                {
                    "X" => SimpleDeformAxisKind.X,
                    "Z" => SimpleDeformAxisKind.Z,
                    _ => SimpleDeformAxisKind.Y,
                };
                var mod = new MeshModifierItem
                {
                    Type = MeshModifierType.SimpleDeform,
                    SimpleDeformMode = mode,
                    SimpleDeformAxis = axis,
                    SimpleDeformAngleDeg = angle,
                    SimpleDeformFactor = angle * (MathF.PI / 180f),
                };
                geo.Mesh = MeshModifierEvaluator.EvaluateSingle(geo.Mesh, mod, ignoreEnabled: true);
                return geo;
            }

            case GeoNodeType.MeshBoolean:
            {
                var g1 = EvalGeoInput(ctx, node.Id, "Mesh1", depth);
                var g2 = EvalGeoInput(ctx, node.Id, "Mesh2", depth);
                if (g1.Mesh.Faces.Count == 0) return g1;
                if (g2.Mesh.Faces.Count == 0) return g1;
                var op = node.GetString("BoolOp", "Difference") switch
                {
                    "Union" => BooleanOperationKind.Union,
                    "Intersect" => BooleanOperationKind.Intersect,
                    _ => BooleanOperationKind.Difference,
                };
                var solved = MeshBooleanSolver.Solve(g1.Mesh, g2.Mesh, op, mapBMaterialsToA: false);
                return new GeoPayload { Mesh = solved };
            }

            case GeoNodeType.ObjectInfo:
            {
                if (ctx.SceneContext == null) return new GeoPayload();
                int targetLayer = EvalIntInput(ctx, node, "Layer", fCtx, depth);
                bool originalSpace = string.Equals(node.GetString("TransformSpace", "Relative"), "Original", StringComparison.OrdinalIgnoreCase);

                EditableMesh? resolved = null;
                if (originalSpace)
                {
                    ctx.SceneContext.TryResolveTargetMeshOriginalSpace(targetLayer, ctx.SelfLayer, out resolved, ctx.VisitingLayers);
                }
                else
                {
                    ctx.SceneContext.TryResolveTargetMeshInLocalSpace(targetLayer, ctx.SelfLayer, ctx.SelfModelToWorld, out resolved, out _, ctx.VisitingLayers);
                }
                if (resolved != null && ctx.UseBlenderAxis)
                    ConvertMeshToBlenderZUp(resolved);
                return resolved != null ? new GeoPayload { Mesh = resolved } : new GeoPayload();
            }

            case GeoNodeType.CurveToMesh:
                return EvalCurveToMesh(ctx, node, fCtx, depth);

            case GeoNodeType.DeleteGeometry:
                return EvalDeleteGeometry(ctx, node, fCtx, depth);

            case GeoNodeType.ScaleElements:
                return EvalScaleElements(ctx, node, fCtx, depth);

            case GeoNodeType.SplitEdges:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Mesh", depth);
                if (geo.Mesh.Faces.Count == 0) return geo;
                return new GeoPayload { Mesh = BuildSplitFacesMesh(geo.Mesh) };
            }

            case GeoNodeType.BoundingBox:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Geometry", depth);
                var (min, max) = ComputeBounds(geo);
                Vector3 center = (min + max) * 0.5f;
                Vector3 size = max - min;
                var boxMat = geo.Mesh.Materials.Count > 0 ? geo.Mesh.Materials[0].Clone() : new EditableMaterial { Name = "Bounds" };
                var box = BuildSubdividedBox(
                    new Vector3(MathF.Max(1e-4f, size.X), MathF.Max(1e-4f, size.Y), MathF.Max(1e-4f, size.Z)),
                    2, 2, 2, boxMat);
                for (int vi = 0; vi < box.Vertices.Count; vi++)
                    box.Vertices[vi].Position += center;
                box.RecalculateNormals();
                return new GeoPayload { Mesh = box };
            }

            case GeoNodeType.ResampleCurve:
                return EvalResampleCurve(ctx, node, fCtx, depth);

            case GeoNodeType.SetCurveRadius:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Curve", depth);
                List<GeoPoint> pts = ExtractOrInitPoints(geo);
                bool hasSel = ctx.Graph.FindLinkTo(node.Id, "Selection") != null;
                bool defSel = node.GetBool("Selection", true);
                for (int i = 0; i < pts.Count; i++)
                {
                    var p = pts[i];
                    var pc = new GeoFieldContext
                    {
                        Position = p.Position,
                        Normal = p.Normal,
                        PointRotationDeg = p.RotationDeg,
                        Index = i,
                        Count = pts.Count,
                        TimeSeconds = ctx.Time.Seconds,
                        Frame = ctx.Time.Frame,
                        Progress = ctx.Time.Progress,
                    };
                    bool sel = hasSel ? EvalBoolInput(ctx, node, "Selection", pc, depth) : defSel;
                    if (sel)
                    {
                        p.Radius = MathF.Max(0.001f, EvalFloatInput(ctx, node, "Radius", pc, depth));
                        pts[i] = p;
                    }
                }
                geo.Points = pts;
                return geo;
            }

            case GeoNodeType.MergeByDistance:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Geometry", depth);
                float dist = MathF.Max(0f, EvalFloatInput(ctx, node, "Distance", fCtx, depth));
                if (dist <= 0f || geo.Mesh.Vertices.Count == 0) return geo;
                geo.Mesh = MergeVerticesByDistance(geo.Mesh, dist);
                return geo;
            }

            case GeoNodeType.SeparateGeometry:
                return EvalSeparateGeometry(ctx, node, outputSocket, depth);

            case GeoNodeType.RealizeInstances:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Geometry", depth);
                if (geo.Mesh.Faces.Count == 0 && geo.Points.Count > 0)
                    geo.Mesh = BuildPointPreviewMarkers(geo.Points, ctx.GroupInputMesh.Materials);
                if (geo.Mesh.Faces.Count > 0)
                {
                    geo.Mesh.RebuildEdges(false);
                    geo.Mesh.RecalculateNormals();
                }
                geo.Points.Clear();
                return geo;
            }

            case GeoNodeType.Switch:
            {
                bool cond = EvalBoolInput(ctx, node, "Switch", fCtx, depth);
                return EvalGeoInput(ctx, node.Id, cond ? "TrueGeo" : "FalseGeo", depth);
            }

            case GeoNodeType.CameraFollowCurve:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Geometry", depth);
                EvaluateCameraFollowCurveNode(ctx, node, geo, fCtx, depth);
                return geo;
            }

            // ── Points / Instances ──
            case GeoNodeType.DistributePointsOnFaces:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Mesh", depth);
                int count = Math.Clamp(EvalIntInput(ctx, node, "Count", fCtx, depth), 1, MaxPoints);
                int seed = EvalIntInput(ctx, node, "Seed", fCtx, depth);
                var pts = DistributeOnMesh(geo.Mesh, count, seed);
                return new GeoPayload { Points = pts };
            }

            case GeoNodeType.MeshToPoints:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Mesh", depth);
                bool facesMode = string.Equals(node.GetString("Mode", "Vertices"), "Faces", StringComparison.OrdinalIgnoreCase);
                bool hasSel = ctx.Graph.FindLinkTo(node.Id, "Selection") != null;
                bool defSel = node.GetBool("Selection", true);
                var pts = new List<GeoPoint>();

                if (facesMode)
                {
                    for (int fi = 0; fi < geo.Mesh.Faces.Count && pts.Count < MaxPoints; fi++)
                    {
                        var f = geo.Mesh.Faces[fi];
                        var fc = BuildFaceContext(ctx, geo.Mesh, f, fi);
                        bool sel = hasSel ? EvalBoolInput(ctx, node, "Selection", fc, depth) : defSel;
                        if (!sel) continue;
                        pts.Add(new GeoPoint
                        {
                            Position = fc.Position,
                            Normal = fc.Normal,
                            RotationDeg = DirectionToEulerDeg(fc.Normal),
                            Scale = Vector3.One,
                            Index = pts.Count,
                        });
                    }
                }
                else
                {
                    for (int vi = 0; vi < geo.Mesh.Vertices.Count && pts.Count < MaxPoints; vi++)
                    {
                        var v = geo.Mesh.Vertices[vi];
                        var vc = new GeoFieldContext
                        {
                            Position = v.Position,
                            Normal = v.Normal,
                            Index = vi,
                            Count = geo.Mesh.Vertices.Count,
                            TimeSeconds = ctx.Time.Seconds,
                            Frame = ctx.Time.Frame,
                            Progress = ctx.Time.Progress,
                        };
                        bool sel = hasSel ? EvalBoolInput(ctx, node, "Selection", vc, depth) : defSel;
                        if (!sel) continue;
                        pts.Add(new GeoPoint
                        {
                            Position = v.Position,
                            Normal = v.Normal,
                            RotationDeg = DirectionToEulerDeg(v.Normal),
                            Scale = Vector3.One,
                            Index = pts.Count,
                        });
                    }
                }
                return new GeoPayload { Points = pts };
            }

            case GeoNodeType.InstanceOnPoints:
            {
                var pointsGeo = EvalGeoInput(ctx, node.Id, "Points", depth);
                var instGeo = EvalGeoInput(ctx, node.Id, "Instance", depth);
                if (instGeo.Mesh.Faces.Count == 0 || instGeo.Mesh.Vertices.Count == 0)
                    return new GeoPayload();

                List<GeoPoint> points = pointsGeo.Points;
                if (points.Count == 0 && pointsGeo.Mesh.Vertices.Count > 0)
                {
                    int cap = Math.Min(pointsGeo.Mesh.Vertices.Count, MaxPoints);
                    points = new List<GeoPoint>(cap);
                    for (int vi = 0; vi < cap; vi++)
                    {
                        var v = pointsGeo.Mesh.Vertices[vi];
                        Vector3 n = NormalizeOrDefault(v.Normal, Vector3.UnitY);
                        points.Add(new GeoPoint
                        {
                            Position = v.Position,
                            Normal = n,
                            RotationDeg = DirectionToEulerDeg(n),
                            Scale = Vector3.One,
                            Index = vi,
                        });
                    }
                }
                if (points.Count == 0)
                    return new GeoPayload();

                bool alignRot = EvalBoolInput(ctx, node, "AlignRotation", fCtx, depth);
                bool hasSel = ctx.Graph.FindLinkTo(node.Id, "Selection") != null;
                bool defSel = node.GetBool("Selection", true);

                var outMesh = new EditableMesh();
                CopyMaterials(instGeo.Mesh, outMesh);

                int pCount = points.Count;
                for (int i = 0; i < pCount; i++)
                {
                    if (outMesh.Faces.Count + instGeo.Mesh.Faces.Count > MaxOutputFaces ||
                        outMesh.Vertices.Count + instGeo.Mesh.Vertices.Count > MaxOutputVertices)
                    {
                        break;
                    }

                    var pt = points[i];
                    var pc = new GeoFieldContext
                    {
                        Position = pt.Position,
                        Normal = pt.Normal,
                        PointRotationDeg = pt.RotationDeg,
                        Index = i,
                        Count = pCount,
                        TimeSeconds = ctx.Time.Seconds,
                        Frame = ctx.Time.Frame,
                        Progress = ctx.Time.Progress,
                    };

                    bool sel = hasSel ? EvalBoolInput(ctx, node, "Selection", pc, depth) : defSel;
                    if (!sel) continue;

                    Vector3 addRot = EvalVectorInput(ctx, node, "Rotation", pc, depth);
                    Vector3 scale = EvalVectorInput(ctx, node, "Scale", pc, depth);
                    Vector3 totalScale = pt.Scale * scale;
                    Vector3 totalRot = (alignRot ? pt.RotationDeg : Vector3.Zero) + addRot;

                    var mat = Matrix4x4.CreateScale(NonZero(totalScale.X), NonZero(totalScale.Y), NonZero(totalScale.Z))
                            * Matrix4x4.CreateRotationX(totalRot.X * Deg2Rad)
                            * Matrix4x4.CreateRotationY(totalRot.Y * Deg2Rad)
                            * Matrix4x4.CreateRotationZ(totalRot.Z * Deg2Rad)
                            * Matrix4x4.CreateTranslation(pt.Position);

                    AppendMeshTransformed(outMesh, instGeo.Mesh, mat);
                }
                return new GeoPayload { Mesh = outMesh };
            }
        }

        return new GeoPayload();
    }

    // ── Field Evaluation ──

    private static float EvalFloatInput(EvalContext ctx, GeoNodeData node, string socketName, in GeoFieldContext fCtx, int depth)
    {
        var link = ctx.Graph.FindLinkTo(node.Id, socketName);
        if (link == null)
        {
            var spec = GeoNodeRegistry.GetSpec(node.Type);
            var def = FindInputDef(spec, socketName);
            return def?.Kind == GeoSocketKind.Int
                ? node.GetInt(socketName, def.DefaultInt)
                : node.GetFloat(socketName, def?.DefaultFloat ?? 0f);
        }
        return EvalOutputFloat(ctx, link.FromNodeId, link.FromSocket, fCtx, depth + 1);
    }

    private static int EvalIntInput(EvalContext ctx, GeoNodeData node, string socketName, in GeoFieldContext fCtx, int depth)
    {
        var link = ctx.Graph.FindLinkTo(node.Id, socketName);
        if (link == null)
        {
            var spec = GeoNodeRegistry.GetSpec(node.Type);
            var def = FindInputDef(spec, socketName);
            return node.GetInt(socketName, def?.DefaultInt ?? 0);
        }
        return (int)MathF.Round(EvalOutputFloat(ctx, link.FromNodeId, link.FromSocket, fCtx, depth + 1));
    }

    private static bool EvalBoolInput(EvalContext ctx, GeoNodeData node, string socketName, in GeoFieldContext fCtx, int depth)
    {
        var link = ctx.Graph.FindLinkTo(node.Id, socketName);
        if (link == null)
        {
            var spec = GeoNodeRegistry.GetSpec(node.Type);
            var def = FindInputDef(spec, socketName);
            return node.GetBool(socketName, def?.DefaultBool ?? false);
        }
        return EvalOutputFloat(ctx, link.FromNodeId, link.FromSocket, fCtx, depth + 1) >= 0.5f;
    }

    private static Vector3 EvalVectorInput(EvalContext ctx, GeoNodeData node, string socketName, in GeoFieldContext fCtx, int depth)
    {
        var link = ctx.Graph.FindLinkTo(node.Id, socketName);
        if (link == null)
        {
            var spec = GeoNodeRegistry.GetSpec(node.Type);
            var def = FindInputDef(spec, socketName);
            Vector3 fb = def != null && def.DefaultVector.Length >= 3
                ? new Vector3(def.DefaultVector[0], def.DefaultVector[1], def.DefaultVector[2])
                : Vector3.Zero;
            return node.GetVector(socketName, fb);
        }
        return EvalOutputVector(ctx, link.FromNodeId, link.FromSocket, fCtx, depth + 1);
    }

    private static float EvalOutputFloat(EvalContext ctx, int nodeId, string socketName, in GeoFieldContext fCtx, int depth)
    {
        if (depth > MaxRecursionDepth) return 0f;
        var node = ctx.Graph.FindNode(nodeId);
        if (node == null) return 0f;

        switch (node.Type)
        {
            case GeoNodeType.SceneTime:
                return socketName switch
                {
                    "Frame" => fCtx.Frame,
                    "Progress" => fCtx.Progress,
                    _ => fCtx.TimeSeconds,
                };
            case GeoNodeType.Index:
                return fCtx.Index;
            case GeoNodeType.Value:
                return EvalFloatInput(ctx, node, "Value", fCtx, depth);
            case GeoNodeType.Integer:
                return EvalIntInput(ctx, node, "Value", fCtx, depth);
            case GeoNodeType.RandomValue:
            {
                float min = EvalFloatInput(ctx, node, "Min", fCtx, depth);
                float max = EvalFloatInput(ctx, node, "Max", fCtx, depth);
                int id = ctx.Graph.FindLinkTo(node.Id, "ID") != null
                    ? EvalIntInput(ctx, node, "ID", fCtx, depth)
                    : fCtx.Index;
                int seed = EvalIntInput(ctx, node, "Seed", fCtx, depth);
                return min + (max - min) * Hash01(id, seed, 0);
            }
            case GeoNodeType.NoiseTexture:
            {
                Vector3 p = ctx.Graph.FindLinkTo(node.Id, "Vector") != null
                    ? EvalVectorInput(ctx, node, "Vector", fCtx, depth)
                    : fCtx.Position;
                float w = EvalFloatInput(ctx, node, "W", fCtx, depth);
                float scale = MathF.Max(0.001f, EvalFloatInput(ctx, node, "Scale", fCtx, depth));
                int detail = Math.Clamp((int)MathF.Round(EvalFloatInput(ctx, node, "Detail", fCtx, depth)), 1, 6);
                return FbmNoise3D(p * scale + new Vector3(w * 0.37f, w * 0.71f, w * 0.53f), detail);
            }
            case GeoNodeType.WaveTexture:
            {
                Vector3 p = ctx.Graph.FindLinkTo(node.Id, "Vector") != null
                    ? EvalVectorInput(ctx, node, "Vector", fCtx, depth)
                    : fCtx.Position;
                float scale = EvalFloatInput(ctx, node, "Scale", fCtx, depth);
                float distort = EvalFloatInput(ctx, node, "Distortion", fCtx, depth);
                float phase = EvalFloatInput(ctx, node, "PhaseOffset", fCtx, depth);
                string dir = node.GetString("Direction", "X");
                string prof = node.GetString("Profile", "Sin");
                float coord = dir switch
                {
                    "Y" => p.Y,
                    "Z" => p.Z,
                    "Spherical" => p.Length(),
                    _ => p.X,
                };
                if (MathF.Abs(distort) > 1e-4f)
                    coord += (FbmNoise3D(p * 2f, 2) - 0.5f) * distort;
                float n = coord * scale + phase;
                return prof switch
                {
                    "Saw" => n - MathF.Floor(n),
                    "Tri" => 1f - MathF.Abs(((n - MathF.Floor(n)) * 2f) - 1f),
                    _ => 0.5f + 0.5f * MathF.Sin(n * MathF.PI * 2f),
                };
            }
            case GeoNodeType.VoronoiTexture:
            {
                Vector3 p = ctx.Graph.FindLinkTo(node.Id, "Vector") != null
                    ? EvalVectorInput(ctx, node, "Vector", fCtx, depth)
                    : fCtx.Position;
                float scale = MathF.Max(0.001f, EvalFloatInput(ctx, node, "Scale", fCtx, depth));
                float rnd = Math.Clamp(EvalFloatInput(ctx, node, "Randomness", fCtx, depth), 0f, 1f);
                return VoronoiDistance3D(p * scale, rnd);
            }
            case GeoNodeType.Math:
            {
                float a = EvalFloatInput(ctx, node, "A", fCtx, depth);
                float b = EvalFloatInput(ctx, node, "B", fCtx, depth);
                return EvalMathOp(node.GetString("Op", "Add"), a, b);
            }
            case GeoNodeType.MapRange:
            {
                float val = EvalFloatInput(ctx, node, "Value", fCtx, depth);
                float fMin = EvalFloatInput(ctx, node, "FromMin", fCtx, depth);
                float fMax = EvalFloatInput(ctx, node, "FromMax", fCtx, depth);
                float tMin = EvalFloatInput(ctx, node, "ToMin", fCtx, depth);
                float tMax = EvalFloatInput(ctx, node, "ToMax", fCtx, depth);
                bool clamp = EvalBoolInput(ctx, node, "Clamp", fCtx, depth);
                float span = fMax - fMin;
                float t = MathF.Abs(span) > 1e-6f ? (val - fMin) / span : 0f;
                if (clamp) t = Math.Clamp(t, 0f, 1f);
                return tMin + (tMax - tMin) * t;
            }
            case GeoNodeType.Compare:
            {
                float a = EvalFloatInput(ctx, node, "A", fCtx, depth);
                float b = EvalFloatInput(ctx, node, "B", fCtx, depth);
                float eps = MathF.Max(0f, EvalFloatInput(ctx, node, "Epsilon", fCtx, depth));
                bool ok = node.GetString("Op", "Greater") switch
                {
                    "GreaterEqual" => a >= b - eps,
                    "Less" => a < b,
                    "LessEqual" => a <= b + eps,
                    "Equal" => MathF.Abs(a - b) <= eps,
                    "NotEqual" => MathF.Abs(a - b) > eps,
                    _ => a > b,
                };
                return ok ? 1f : 0f;
            }
            case GeoNodeType.SeparateXyz:
            {
                Vector3 v = EvalVectorInput(ctx, node, "Vector", fCtx, depth);
                return socketName switch
                {
                    "X" => v.X,
                    "Y" => v.Y,
                    _ => v.Z,
                };
            }
            case GeoNodeType.VectorMath:
            {
                var (vec, scalar) = EvalVectorMathNode(ctx, node, fCtx, depth);
                return socketName == "Value" ? scalar : vec.X;
            }
            case GeoNodeType.ColorRamp:
            {
                float fac = EvalFloatInput(ctx, node, "Fac", fCtx, depth);
                var stops = GeoRampStop.ParseRampStops(node.GetString("RampStops", ""));
                var (val, col) = GeoRampStop.EvaluateRamp(stops, node.GetString("Interpolation", "Linear"), fac);
                return socketName == "Color" ? (col.X + col.Y + col.Z) / 3f : val;
            }
            case GeoNodeType.Mix:
            {
                float factor = EvalFloatInput(ctx, node, "Factor", fCtx, depth);
                if (EvalBoolInput(ctx, node, "Clamp", fCtx, depth))
                    factor = Math.Clamp(factor, 0f, 1f);
                if (string.Equals(node.GetString("DataType", "Float"), "Vector", StringComparison.OrdinalIgnoreCase) ||
                    socketName == "VecResult")
                {
                    Vector3 va = EvalVectorInput(ctx, node, "VecA", fCtx, depth);
                    Vector3 vb = EvalVectorInput(ctx, node, "VecB", fCtx, depth);
                    Vector3 vr = Vector3.Lerp(va, vb, factor);
                    return (vr.X + vr.Y + vr.Z) / 3f;
                }
                float fa = EvalFloatInput(ctx, node, "A", fCtx, depth);
                float fb = EvalFloatInput(ctx, node, "B", fCtx, depth);
                return fa + (fb - fa) * factor;
            }
            case GeoNodeType.LayerTexture:
            {
                var (val, alpha, col) = EvalLayerTextureSample(ctx, node, fCtx, depth);
                return socketName switch
                {
                    "Alpha" => alpha,
                    "Color" => (col.X + col.Y + col.Z) / 3f,
                    _ => val,
                };
            }
            case GeoNodeType.AudioReactive:
                return EvalAudioReactiveFloat(ctx, node, socketName, fCtx, depth);
            case GeoNodeType.CameraInfo:
            {
                if (socketName == "Distance")
                {
                    Vector3 camPos = EvalCameraInfoVector(ctx, node, "Position", fCtx, depth);
                    return Vector3.Distance(fCtx.Position, camPos);
                }
                Vector3 cv = EvalCameraInfoVector(ctx, node, socketName, fCtx, depth);
                return (cv.X + cv.Y + cv.Z) / 3f;
            }
            case GeoNodeType.GeometryProximity:
            {
                var (pos, dist) = EvalGeometryProximityNode(ctx, node, fCtx, depth);
                return socketName == "Position" ? (pos.X + pos.Y + pos.Z) / 3f : dist;
            }
            case GeoNodeType.BooleanMath:
            {
                bool a = EvalBoolInput(ctx, node, "A", fCtx, depth);
                bool b = EvalBoolInput(ctx, node, "B", fCtx, depth);
                bool res = node.GetString("Op", "And") switch
                {
                    "Or" => a || b,
                    "Not" => !a,
                    "Xor" => a ^ b,
                    "Nand" => !(a && b),
                    "Nor" => !(a || b),
                    _ => a && b,
                };
                return res ? 1f : 0f;
            }
            case GeoNodeType.Switch:
            {
                bool cond = EvalBoolInput(ctx, node, "Switch", fCtx, depth);
                if (string.Equals(node.GetString("DataType", "Geometry"), "Vector", StringComparison.OrdinalIgnoreCase) ||
                    socketName == "OutputVec")
                {
                    Vector3 v = EvalVectorInput(ctx, node, cond ? "TrueVec" : "FalseVec", fCtx, depth);
                    return (v.X + v.Y + v.Z) / 3f;
                }
                return EvalFloatInput(ctx, node, cond ? "TrueFloat" : "FalseFloat", fCtx, depth);
            }
            case GeoNodeType.Position:
            case GeoNodeType.Normal:
            case GeoNodeType.UvMap:
            case GeoNodeType.VectorInput:
            case GeoNodeType.CombineXyz:
            case GeoNodeType.DistributePointsOnFaces:
            case GeoNodeType.AlignEulerToVector:
            case GeoNodeType.ObjectInfo:
            case GeoNodeType.BoundingBox:
            case GeoNodeType.CameraFollowCurve:
            {
                Vector3 v = EvalOutputVector(ctx, nodeId, socketName, fCtx, depth);
                return (v.X + v.Y + v.Z) / 3f;
            }
        }
        return 0f;
    }

    private static Vector3 EvalOutputVector(EvalContext ctx, int nodeId, string socketName, in GeoFieldContext fCtx, int depth)
    {
        if (depth > MaxRecursionDepth) return Vector3.Zero;
        var node = ctx.Graph.FindNode(nodeId);
        if (node == null) return Vector3.Zero;

        switch (node.Type)
        {
            case GeoNodeType.Position:
                return fCtx.Position;
            case GeoNodeType.Normal:
                return fCtx.Normal;
            case GeoNodeType.UvMap:
                return new Vector3(fCtx.UV.X, fCtx.UV.Y, 0f);
            case GeoNodeType.ObjectInfo:
            {
                if (ctx.SceneContext == null)
                    return socketName == "Scale" ? Vector3.One : Vector3.Zero;

                int targetLayer = EvalIntInput(ctx, node, "Layer", fCtx, depth);
                if (!ctx.SceneContext.TryGetTarget(targetLayer, out var tgt) || tgt == null)
                    return socketName == "Scale" ? Vector3.One : Vector3.Zero;

                bool originalSpace = string.Equals(node.GetString("TransformSpace", "Relative"), "Original", StringComparison.OrdinalIgnoreCase);
                Matrix4x4 mat = tgt.ModelToWorld;
                if (originalSpace)
                {
                    bool hadNegativeDet = tgt.ModelToWorld.GetDeterminant() < 0f;
                    if (hadNegativeDet)
                        mat = Matrix4x4.CreateScale(1f, -1f, 1f) * tgt.ModelToWorld;

                    if (!Matrix4x4.Decompose(mat, out var sc, out var rot, out var tr))
                        return socketName == "Scale" ? Vector3.One : Vector3.Zero;

                    float unitPx = MathF.Max(1e-4f, tgt.UnitPixelScale);
                    if (BlenderAxisContext.IsBlenderAxisActive)
                    {
                        Vector3 worldLoc = new(tr.X, hadNegativeDet ? -tr.Y : tr.Y, tr.Z);
                        Vector3 eu = QuaternionToEulerDeg(rot);
                        return socketName switch
                        {
                            "Scale" => new Vector3(MathF.Abs(sc.X) / unitPx, MathF.Abs(sc.Z) / unitPx, MathF.Abs(sc.Y) / unitPx),
                            "Rotation" => new Vector3(eu.X, -eu.Z, eu.Y),
                            _ => BlenderAxisMath.WorldToBlender(worldLoc) / unitPx,
                        };
                    }
                    return socketName switch
                    {
                        "Scale" => new Vector3(MathF.Abs(sc.X) / unitPx, MathF.Abs(sc.Y) / unitPx, MathF.Abs(sc.Z) / unitPx),
                        "Rotation" => QuaternionToEulerDeg(rot),
                        _ => new Vector3(tr.X / unitPx, (hadNegativeDet ? -tr.Y : tr.Y) / unitPx, tr.Z / unitPx),
                    };
                }

                if (Matrix4x4.Invert(ctx.SelfModelToWorld, out var invSelf))
                    mat = tgt.ModelToWorld * invSelf;

                if (!Matrix4x4.Decompose(mat, out var relSc, out var relRot, out var relTr))
                    return socketName == "Scale" ? Vector3.One : Vector3.Zero;

                if (ctx.UseBlenderAxis)
                {
                    Vector3 eu = QuaternionToEulerDeg(relRot);
                    return socketName switch
                    {
                        "Scale" => BlenderAxisMath.SwapAbsYZ(relSc),
                        "Rotation" => new Vector3(eu.X, -eu.Z, eu.Y),
                        _ => BlenderAxisMath.ModelLocalToBlender(relTr),
                    };
                }
                return socketName switch
                {
                    "Scale" => relSc,
                    "Rotation" => QuaternionToEulerDeg(relRot),
                    _ => relTr,
                };
            }
            case GeoNodeType.BoundingBox:
            {
                var geo = EvalGeoInput(ctx, node.Id, "Geometry", depth);
                var (min, max) = ComputeBounds(geo);
                return socketName == "Max" ? max : min;
            }
            case GeoNodeType.LayerTexture:
            {
                var (val, alpha, col) = EvalLayerTextureSample(ctx, node, fCtx, depth);
                return socketName switch
                {
                    "Value" => new Vector3(val),
                    "Alpha" => new Vector3(alpha),
                    _ => col,
                };
            }
            case GeoNodeType.ColorRamp:
            {
                float fac = EvalFloatInput(ctx, node, "Fac", fCtx, depth);
                var stops = GeoRampStop.ParseRampStops(node.GetString("RampStops", ""));
                var (val, col) = GeoRampStop.EvaluateRamp(stops, node.GetString("Interpolation", "Linear"), fac);
                return socketName == "Value" ? new Vector3(val) : col;
            }
            case GeoNodeType.Mix:
            {
                float factor = EvalFloatInput(ctx, node, "Factor", fCtx, depth);
                if (EvalBoolInput(ctx, node, "Clamp", fCtx, depth))
                    factor = Math.Clamp(factor, 0f, 1f);
                if (string.Equals(node.GetString("DataType", "Float"), "Vector", StringComparison.OrdinalIgnoreCase) ||
                    socketName == "VecResult")
                {
                    Vector3 va = EvalVectorInput(ctx, node, "VecA", fCtx, depth);
                    Vector3 vb = EvalVectorInput(ctx, node, "VecB", fCtx, depth);
                    return Vector3.Lerp(va, vb, factor);
                }
                float fa = EvalFloatInput(ctx, node, "A", fCtx, depth);
                float fb = EvalFloatInput(ctx, node, "B", fCtx, depth);
                return new Vector3(fa + (fb - fa) * factor);
            }
            case GeoNodeType.CameraInfo:
                return EvalCameraInfoVector(ctx, node, socketName, fCtx, depth);
            case GeoNodeType.GeometryProximity:
            {
                var (pos, dist) = EvalGeometryProximityNode(ctx, node, fCtx, depth);
                return socketName == "Distance" ? new Vector3(dist) : pos;
            }
            case GeoNodeType.CameraFollowCurve:
            {
                if (!ctx.CameraFollowCache.TryGetValue(node.Id, out var camState))
                {
                    var geo = EvalGeoInput(ctx, node.Id, "Geometry", depth);
                    camState = EvaluateCameraFollowCurveNode(ctx, node, geo, fCtx, depth);
                }
                return socketName == "Direction" ? camState.Dir : camState.Pos;
            }
            case GeoNodeType.Switch:
            {
                bool cond = EvalBoolInput(ctx, node, "Switch", fCtx, depth);
                if (string.Equals(node.GetString("DataType", "Geometry"), "Float", StringComparison.OrdinalIgnoreCase) ||
                    socketName == "OutputFloat")
                {
                    return new Vector3(EvalFloatInput(ctx, node, cond ? "TrueFloat" : "FalseFloat", fCtx, depth));
                }
                return EvalVectorInput(ctx, node, cond ? "TrueVec" : "FalseVec", fCtx, depth);
            }
            case GeoNodeType.AlignEulerToVector:
            {
                Vector3 dir = EvalVectorInput(ctx, node, "Vector", fCtx, depth);
                float factor = Math.Clamp(EvalFloatInput(ctx, node, "Factor", fCtx, depth), 0f, 1f);
                Vector3 srcAxis = node.GetString("Axis", "Y") switch
                {
                    "X" => Vector3.UnitX,
                    "Z" => Vector3.UnitZ,
                    _ => Vector3.UnitY,
                };
                Vector3 dstAxis = NormalizeOrDefault(dir, srcAxis);
                Quaternion q = QuaternionBetweenUnitVectors(srcAxis, dstAxis);
                if (factor < 1f) q = Quaternion.Slerp(Quaternion.Identity, q, factor);
                return QuaternionToEulerDeg(q);
            }
            case GeoNodeType.VectorInput:
                return EvalVectorInput(ctx, node, "Vector", fCtx, depth);
            case GeoNodeType.CombineXyz:
                return new Vector3(
                    EvalFloatInput(ctx, node, "X", fCtx, depth),
                    EvalFloatInput(ctx, node, "Y", fCtx, depth),
                    EvalFloatInput(ctx, node, "Z", fCtx, depth));
            case GeoNodeType.VectorMath:
            {
                var (vec, scalar) = EvalVectorMathNode(ctx, node, fCtx, depth);
                return socketName == "Value" ? new Vector3(scalar) : vec;
            }
            case GeoNodeType.RandomValue:
            {
                float min = EvalFloatInput(ctx, node, "Min", fCtx, depth);
                float max = EvalFloatInput(ctx, node, "Max", fCtx, depth);
                int id = ctx.Graph.FindLinkTo(node.Id, "ID") != null
                    ? EvalIntInput(ctx, node, "ID", fCtx, depth)
                    : fCtx.Index;
                int seed = EvalIntInput(ctx, node, "Seed", fCtx, depth);
                if (socketName == "Value")
                    return new Vector3(min + (max - min) * Hash01(id, seed, 0));
                return new Vector3(
                    min + (max - min) * Hash01(id, seed, 1),
                    min + (max - min) * Hash01(id, seed, 2),
                    min + (max - min) * Hash01(id, seed, 3));
            }
            case GeoNodeType.DistributePointsOnFaces:
                return socketName == "Rotation" ? fCtx.PointRotationDeg : fCtx.Normal;
            case GeoNodeType.NoiseTexture:
            {
                Vector3 p = ctx.Graph.FindLinkTo(node.Id, "Vector") != null
                    ? EvalVectorInput(ctx, node, "Vector", fCtx, depth)
                    : fCtx.Position;
                float w = EvalFloatInput(ctx, node, "W", fCtx, depth);
                float scale = MathF.Max(0.001f, EvalFloatInput(ctx, node, "Scale", fCtx, depth));
                int detail = Math.Clamp((int)MathF.Round(EvalFloatInput(ctx, node, "Detail", fCtx, depth)), 1, 6);
                Vector3 sp = p * scale + new Vector3(w * 0.37f, w * 0.71f, w * 0.53f);
                if (socketName == "Fac") return new Vector3(FbmNoise3D(sp, detail));
                return new Vector3(
                    FbmNoise3D(sp + new Vector3(13.1f, 0f, 0f), detail),
                    FbmNoise3D(sp + new Vector3(0f, 29.7f, 0f), detail),
                    FbmNoise3D(sp + new Vector3(0f, 0f, 47.3f), detail));
            }
            default:
                return new Vector3(EvalOutputFloat(ctx, nodeId, socketName, fCtx, depth));
        }
    }

    private static (Vector3 Vec, float Scalar) EvalVectorMathNode(EvalContext ctx, GeoNodeData node, in GeoFieldContext fCtx, int depth)
    {
        Vector3 a = EvalVectorInput(ctx, node, "A", fCtx, depth);
        Vector3 b = EvalVectorInput(ctx, node, "B", fCtx, depth);
        float sc = EvalFloatInput(ctx, node, "Scale", fCtx, depth);
        switch (node.GetString("Op", "Add"))
        {
            case "Subtract": return (a - b, 0f);
            case "Multiply": return (a * b, 0f);
            case "Scale": return (a * sc, 0f);
            case "Normalize":
            {
                float l = a.Length();
                return (l > 1e-6f ? a / l : Vector3.Zero, l);
            }
            case "Length":
            {
                float l = a.Length();
                return (new Vector3(l), l);
            }
            case "Distance":
            {
                float d = Vector3.Distance(a, b);
                return (new Vector3(d), d);
            }
            case "Dot":
            {
                float d = Vector3.Dot(a, b);
                return (new Vector3(d), d);
            }
            case "Cross":
                return (Vector3.Cross(a, b), 0f);
            case "Modulo":
                return (new Vector3(SafeMod(a.X, b.X), SafeMod(a.Y, b.Y), SafeMod(a.Z, b.Z)), 0f);
            case "Sine":
                return (new Vector3(MathF.Sin(a.X), MathF.Sin(a.Y), MathF.Sin(a.Z)), 0f);
            case "Cosine":
                return (new Vector3(MathF.Cos(a.X), MathF.Cos(a.Y), MathF.Cos(a.Z)), 0f);
            default:
                return (a + b, 0f);
        }
    }

    private static float EvalMathOp(string op, float a, float b)
    {
        float res = op switch
        {
            "Subtract" => a - b,
            "Multiply" => a * b,
            "Divide" => MathF.Abs(b) > 1e-6f ? a / b : 0f,
            "Power" => (a < 0f && MathF.Abs(b - MathF.Round(b)) > 1e-4f) ? 0f : MathF.Pow(a, b),
            "Sine" => MathF.Sin(a),
            "Cosine" => MathF.Cos(a),
            "Abs" => MathF.Abs(a),
            "Min" => MathF.Min(a, b),
            "Max" => MathF.Max(a, b),
            "Modulo" => SafeMod(a, b),
            "Floor" => MathF.Floor(a),
            "Round" => MathF.Round(a),
            "Sqrt" => a >= 0f ? MathF.Sqrt(a) : 0f,
            "PingPong" => MathF.Abs(b) > 1e-6f ? MathF.Abs(SafeMod(a - b, 2f * b) - b) : 0f,
            "SmoothMin" => SmoothMin(a, b, 0.5f),
            _ => a + b,
        };
        return float.IsFinite(res) ? res : 0f;
    }

    private static float SafeMod(float a, float b)
        => MathF.Abs(b) > 1e-6f ? (a - b * MathF.Floor(a / b)) : 0f;

    private static float SmoothMin(float a, float b, float k)
    {
        float h = Math.Clamp(0.5f + 0.5f * (b - a) / MathF.Max(k, 1e-4f), 0f, 1f);
        return b * (1f - h) + a * h - k * h * (1f - h);
    }

    // ── Geometry Construction Helpers ──

    private static EditableMaterial DefaultMaterial(EvalContext ctx)
        => ctx.GroupInputMesh.Materials.Count > 0
            ? ctx.GroupInputMesh.Materials[0].Clone()
            : new EditableMaterial { Name = "Default" };

    private static EditableMesh BuildMeshGrid(float sx, float sy, int vx, int vy, EditableMaterial mat)
    {
        var mesh = new EditableMesh();
        mesh.Materials.Add(mat);

        for (int iy = 0; iy < vy; iy++)
        {
            float v = (float)iy / (vy - 1);
            float pz = (v - 0.5f) * sy;
            for (int ix = 0; ix < vx; ix++)
            {
                float u = (float)ix / (vx - 1);
                float px = (u - 0.5f) * sx;
                mesh.Vertices.Add(new EditableVertex
                {
                    Position = new Vector3(px, 0f, pz),
                    Normal = Vector3.UnitY,
                    UV = new Vector2(u, v),
                });
            }
        }

        for (int iy = 0; iy < vy - 1; iy++)
        {
            for (int ix = 0; ix < vx - 1; ix++)
            {
                int i00 = iy * vx + ix;
                int i10 = i00 + 1;
                int i01 = i00 + vx;
                int i11 = i01 + 1;
                mesh.Faces.Add(new EditableFace
                {
                    VertexIndices = new List<int> { i00, i01, i11, i10 },
                    FaceUVs = new List<Vector2>
                    {
                        mesh.Vertices[i00].UV,
                        mesh.Vertices[i01].UV,
                        mesh.Vertices[i11].UV,
                        mesh.Vertices[i10].UV,
                    },
                    MaterialIndex = 0,
                    Smooth = false,
                    FaceNormal = Vector3.UnitY,
                });
            }
        }

        mesh.RebuildEdges(false);
        mesh.CaptureRefBoundsFromCurrentGeometry();
        return mesh;
    }

    private static EditableMesh BuildSubdividedBox(Vector3 size, int vx, int vy, int vz, EditableMaterial mat)
    {
        if (vx == 2 && vy == 2 && vz == 2)
        {
            var box = EditableMesh.CreatePrimitive(EditablePrimitiveType.Cube, 1f, 24, 16, 2, 0.35f, false, mat);
            ScaleMeshUniformAxes(box, size);
            return box;
        }

        var mesh = new EditableMesh();
        mesh.Materials.Add(mat);
        float hx = MathF.Max(0.005f, MathF.Abs(size.X)) * 0.5f;
        float hy = MathF.Max(0.005f, MathF.Abs(size.Y)) * 0.5f;
        float hz = MathF.Max(0.005f, MathF.Abs(size.Z)) * 0.5f;

        void AddPlane(Vector3 origin, Vector3 uAxis, Vector3 vAxis, Vector3 n, int cu, int cv)
        {
            int baseV = mesh.Vertices.Count;
            for (int j = 0; j < cv; j++)
            {
                float tv = (float)j / (cv - 1);
                for (int i = 0; i < cu; i++)
                {
                    float tu = (float)i / (cu - 1);
                    mesh.Vertices.Add(new EditableVertex
                    {
                        Position = origin + uAxis * tu + vAxis * tv,
                        Normal = n,
                        UV = new Vector2(tu, tv),
                    });
                }
            }
            for (int j = 0; j < cv - 1; j++)
            {
                for (int i = 0; i < cu - 1; i++)
                {
                    int i00 = baseV + j * cu + i;
                    int i10 = i00 + 1;
                    int i01 = i00 + cu;
                    int i11 = i01 + 1;
                    mesh.Faces.Add(new EditableFace
                    {
                        VertexIndices = new List<int> { i00, i10, i11, i01 },
                        FaceUVs = new List<Vector2>
                        {
                            mesh.Vertices[i00].UV,
                            mesh.Vertices[i10].UV,
                            mesh.Vertices[i11].UV,
                            mesh.Vertices[i01].UV,
                        },
                        MaterialIndex = 0,
                        FaceNormal = n,
                    });
                }
            }
        }

        AddPlane(new Vector3(-hx, -hy, hz), new Vector3(2f * hx, 0, 0), new Vector3(0, 2f * hy, 0), Vector3.UnitZ, vx, vy);
        AddPlane(new Vector3(hx, -hy, -hz), new Vector3(-2f * hx, 0, 0), new Vector3(0, 2f * hy, 0), -Vector3.UnitZ, vx, vy);
        AddPlane(new Vector3(hx, -hy, hz), new Vector3(0, 0, -2f * hz), new Vector3(0, 2f * hy, 0), Vector3.UnitX, vz, vy);
        AddPlane(new Vector3(-hx, -hy, -hz), new Vector3(0, 0, 2f * hz), new Vector3(0, 2f * hy, 0), -Vector3.UnitX, vz, vy);
        AddPlane(new Vector3(-hx, hy, hz), new Vector3(2f * hx, 0, 0), new Vector3(0, 0, -2f * hz), Vector3.UnitY, vx, vz);
        AddPlane(new Vector3(-hx, -hy, -hz), new Vector3(2f * hx, 0, 0), new Vector3(0, 0, 2f * hz), -Vector3.UnitY, vx, vz);

        mesh.RebuildEdges(false);
        mesh.CaptureRefBoundsFromCurrentGeometry();
        return mesh;
    }

    private static void ScaleMeshUniformAxes(EditableMesh mesh, Vector3 scale)
    {
        Vector3 s = new(NonZero(scale.X), NonZero(scale.Y), NonZero(scale.Z));
        SceneModifierContext.TransformMeshInPlace(mesh, Matrix4x4.CreateScale(s));
    }

    private static EditableMesh ApplyExtrudeMesh(EvalContext ctx, GeoNodeData node, EditableMesh src, bool individual, int depth)
    {
        bool hasSel = ctx.Graph.FindLinkTo(node.Id, "Selection") != null;
        bool defSel = node.GetBool("Selection", true);
        if (!hasSel && !defSel) return src;

        var dst = new EditableMesh();
        CopyMaterials(src, dst);
        foreach (var v in src.Vertices) dst.Vertices.Add(v.Clone());

        for (int fi = 0; fi < src.Faces.Count; fi++)
        {
            var face = src.Faces[fi];
            var fc = BuildFaceContext(ctx, src, face, fi);
            bool sel = hasSel ? EvalBoolInput(ctx, node, "Selection", fc, depth) : defSel;
            if (!sel || face.VertexIndices.Count < 3)
            {
                dst.Faces.Add(face.Clone());
                continue;
            }

            float dist = EvalFloatInput(ctx, node, "OffsetScale", fc, depth);
            Vector3 push = fc.Normal * dist;
            int n = face.VertexIndices.Count;
            var capIndices = new List<int>(n);
            var capUvs = new List<Vector2>(n);

            for (int k = 0; k < n; k++)
            {
                int origIdx = face.VertexIndices[k];
                var vOrig = src.Vertices[origIdx];
                Vector2 uv = k < face.FaceUVs.Count ? face.FaceUVs[k] : vOrig.UV;
                capIndices.Add(dst.Vertices.Count);
                capUvs.Add(uv);
                dst.Vertices.Add(new EditableVertex
                {
                    Position = vOrig.Position + push,
                    Normal = fc.Normal,
                    UV = uv,
                    Color = vOrig.Color,
                });
            }

            // Cap face
            dst.Faces.Add(new EditableFace
            {
                VertexIndices = capIndices,
                FaceUVs = capUvs,
                MaterialIndex = face.MaterialIndex,
                Smooth = face.Smooth,
                FaceNormal = fc.Normal,
            });

            // Side quads
            if (individual || MathF.Abs(dist) > 1e-6f)
            {
                for (int k = 0; k < n; k++)
                {
                    int kNext = (k + 1) % n;
                    int b0 = face.VertexIndices[k];
                    int b1 = face.VertexIndices[kNext];
                    int t1 = capIndices[kNext];
                    int t0 = capIndices[k];
                    Vector2 uv0 = k < face.FaceUVs.Count ? face.FaceUVs[k] : Vector2.Zero;
                    Vector2 uv1 = kNext < face.FaceUVs.Count ? face.FaceUVs[kNext] : Vector2.Zero;
                    dst.Faces.Add(new EditableFace
                    {
                        VertexIndices = new List<int> { b0, b1, t1, t0 },
                        FaceUVs = new List<Vector2> { uv0, uv1, uv1, uv0 },
                        MaterialIndex = face.MaterialIndex,
                        Smooth = false,
                    });
                }
            }

            if (dst.Faces.Count >= MaxOutputFaces || dst.Vertices.Count >= MaxOutputVertices)
                break;
        }

        dst.RebuildEdges(false);
        dst.RecalculateNormals();
        return dst;
    }

    private static List<GeoPoint> DistributeOnMesh(EditableMesh mesh, int count, int seed)
    {
        var pts = new List<GeoPoint>(count);
        if (mesh.Faces.Count == 0 || mesh.Vertices.Count == 0) return pts;

        var tris = new List<(Vector3 A, Vector3 B, Vector3 C, Vector3 N, float CumArea)>();
        float totalArea = 0f;

        for (int fi = 0; fi < mesh.Faces.Count; fi++)
        {
            var f = mesh.Faces[fi];
            if (f.VertexIndices.Count < 3) continue;
            Vector3 p0 = mesh.Vertices[f.VertexIndices[0]].Position;
            for (int k = 1; k + 1 < f.VertexIndices.Count; k++)
            {
                Vector3 p1 = mesh.Vertices[f.VertexIndices[k]].Position;
                Vector3 p2 = mesh.Vertices[f.VertexIndices[k + 1]].Position;
                Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
                float len = cross.Length();
                float area = len * 0.5f;
                if (area <= 1e-8f) continue;
                Vector3 n = cross / len;
                totalArea += area;
                tris.Add((p0, p1, p2, n, totalArea));
            }
        }

        if (tris.Count == 0 || totalArea <= 1e-8f) return pts;

        for (int i = 0; i < count; i++)
        {
            float pick = Hash01(i, seed, 10) * totalArea;
            int lo = 0, hi = tris.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (tris[mid].CumArea < pick) lo = mid + 1;
                else hi = mid;
            }
            var tri = tris[lo];
            float u = Hash01(i, seed, 11);
            float v = Hash01(i, seed, 12);
            if (u + v > 1f) { u = 1f - u; v = 1f - v; }
            float w = 1f - u - v;
            Vector3 pos = tri.A * w + tri.B * u + tri.C * v;
            pts.Add(new GeoPoint
            {
                Position = pos,
                Normal = tri.N,
                RotationDeg = DirectionToEulerDeg(tri.N),
                Scale = Vector3.One,
                Index = i,
            });
        }
        return pts;
    }

    private static EditableMesh BuildPointPreviewMarkers(List<GeoPoint> points, List<EditableMaterial> materials)
    {
        var outMesh = new EditableMesh();
        if (materials.Count > 0) outMesh.Materials.Add(materials[0].Clone());
        else outMesh.Materials.Add(new EditableMaterial { Name = "Default" });

        var marker = EditableMesh.CreatePrimitive(EditablePrimitiveType.IcoSphere, 0.08f, 12, 8, 0, 0.35f, false, outMesh.Materials[0]);
        int cap = Math.Min(points.Count, 1000);
        for (int i = 0; i < cap; i++)
        {
            var pt = points[i];
            var mat = Matrix4x4.CreateScale(NonZero(pt.Scale.X), NonZero(pt.Scale.Y), NonZero(pt.Scale.Z))
                    * Matrix4x4.CreateTranslation(pt.Position);
            AppendMeshTransformed(outMesh, marker, mat);
        }
        return outMesh;
    }

    private static void AppendMesh(EditableMesh dst, EditableMesh src)
        => AppendMeshTransformed(dst, src, Matrix4x4.Identity);

    private static void AppendMeshTransformed(EditableMesh dst, EditableMesh src, in Matrix4x4 mat)
    {
        int matOffset = MergeMaterials(dst, src);
        int vertOffset = dst.Vertices.Count;
        bool isIdentity = mat == Matrix4x4.Identity;
        bool flipWinding = !isIdentity && mat.GetDeterminant() < 0f;

        for (int i = 0; i < src.Vertices.Count; i++)
        {
            var v = src.Vertices[i];
            Vector3 pos = isIdentity ? v.Position : Vector3.Transform(v.Position, mat);
            Vector3 nrm = isIdentity ? v.Normal : NormalizeOrDefault(Vector3.TransformNormal(v.Normal, mat), Vector3.UnitY);
            dst.Vertices.Add(new EditableVertex
            {
                Position = pos,
                Normal = nrm,
                UV = v.UV,
                Color = v.Color,
            });
        }

        for (int fi = 0; fi < src.Faces.Count; fi++)
        {
            var f = src.Faces[fi];
            var nf = new EditableFace
            {
                VertexIndices = new List<int>(f.VertexIndices.Count),
                FaceUVs = new List<Vector2>(f.FaceUVs),
                MaterialIndex = Math.Clamp(f.MaterialIndex + matOffset, 0, Math.Max(0, dst.Materials.Count - 1)),
                Smooth = f.Smooth,
                FaceNormal = isIdentity ? f.FaceNormal : NormalizeOrDefault(Vector3.TransformNormal(f.FaceNormal, mat), Vector3.UnitY),
            };
            for (int k = 0; k < f.VertexIndices.Count; k++)
                nf.VertexIndices.Add(f.VertexIndices[k] + vertOffset);
            if (flipWinding)
            {
                nf.VertexIndices.Reverse();
                nf.FaceUVs.Reverse();
            }
            dst.Faces.Add(nf);
        }
    }

    private static void CopyMaterials(EditableMesh src, EditableMesh dst)
    {
        if (src.Materials.Count == 0)
        {
            dst.Materials.Add(new EditableMaterial { Name = "Default" });
            return;
        }
        foreach (var m in src.Materials)
            dst.Materials.Add(m.Clone());
    }

    private static int MergeMaterials(EditableMesh dst, EditableMesh src)
    {
        if (dst.Materials.Count == 0)
        {
            CopyMaterials(src, dst);
            return 0;
        }
        if (src.Materials.Count == 0) return 0;
        // If src has only a single default material compatible with slot 0, reuse slot 0 to avoid bloating slots on InstanceOnPoints
        if (src.Materials.Count == 1 && dst.Materials.Count >= 1 &&
            Vector4.DistanceSquared(src.Materials[0].BaseColor, dst.Materials[0].BaseColor) < 1e-4f)
        {
            return 0;
        }
        int offset = dst.Materials.Count;
        foreach (var m in src.Materials)
            dst.Materials.Add(m.Clone());
        return offset;
    }

    private static GeoFieldContext BuildFaceContext(EvalContext ctx, EditableMesh mesh, EditableFace face, int faceIndex)
    {
        Vector3 sum = Vector3.Zero;
        Vector2 uvSum = Vector2.Zero;
        int cnt = 0;
        for (int k = 0; k < face.VertexIndices.Count; k++)
        {
            int vi = face.VertexIndices[k];
            if ((uint)vi < (uint)mesh.Vertices.Count)
            {
                sum += mesh.Vertices[vi].Position;
                uvSum += k < face.FaceUVs.Count ? face.FaceUVs[k] : mesh.Vertices[vi].UV;
                cnt++;
            }
        }
        Vector3 center = cnt > 0 ? sum / cnt : Vector3.Zero;
        Vector2 uv = cnt > 0 ? uvSum / cnt : Vector2.Zero;
        Vector3 nrm = face.FaceNormal.LengthSquared() > 1e-6f ? Vector3.Normalize(face.FaceNormal) : Vector3.UnitY;
        return new GeoFieldContext
        {
            Position = center,
            Normal = nrm,
            UV = uv,
            PointRotationDeg = DirectionToEulerDeg(nrm),
            Index = faceIndex,
            Count = mesh.Faces.Count,
            TimeSeconds = ctx.Time.Seconds,
            Frame = ctx.Time.Frame,
            Progress = ctx.Time.Progress,
        };
    }

    private static GeoSocketDef? FindInputDef(GeoNodeSpec spec, string socketName)
    {
        for (int i = 0; i < spec.Inputs.Count; i++)
            if (spec.Inputs[i].Name == socketName) return spec.Inputs[i];
        return null;
    }

    private static Vector3 DirectionToEulerDeg(Vector3 dir)
    {
        Vector3 d = NormalizeOrDefault(dir, Vector3.UnitY);
        if (Vector3.DistanceSquared(d, Vector3.UnitY) < 1e-6f)
            return Vector3.Zero;
        if (Vector3.DistanceSquared(d, -Vector3.UnitY) < 1e-6f)
            return new Vector3(180f, 0f, 0f);

        Vector3 axis = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, d));
        float angle = MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.UnitY, d), -1f, 1f));
        var q = Quaternion.CreateFromAxisAngle(axis, angle);
        var m = Matrix4x4.CreateFromQuaternion(q);
        float sinX = Math.Clamp(-m.M32, -1f, 1f);
        float rx = MathF.Asin(sinX);
        float ry, rz;
        if (MathF.Abs(MathF.Cos(rx)) > 1e-4f)
        {
            ry = MathF.Atan2(m.M31, m.M33);
            rz = MathF.Atan2(m.M12, m.M22);
        }
        else
        {
            ry = MathF.Atan2(-m.M13, m.M11);
            rz = 0f;
        }
        return new Vector3(rx * Rad2Deg, ry * Rad2Deg, rz * Rad2Deg);
    }

    private static float Hash01(int a, int b, int c)
    {
        unchecked
        {
            uint h = (uint)a * 374761393u + (uint)b * 668265263u + (uint)c * 2147483647u + 0x9e3779b9u;
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;
            return (h & 0x00FFFFFFu) / 16777216f;
        }
    }

    private static float ValueNoise3D(Vector3 p)
    {
        int ix = (int)MathF.Floor(p.X);
        int iy = (int)MathF.Floor(p.Y);
        int iz = (int)MathF.Floor(p.Z);
        float fx = p.X - ix; fx = fx * fx * (3f - 2f * fx);
        float fy = p.Y - iy; fy = fy * fy * (3f - 2f * fy);
        float fz = p.Z - iz; fz = fz * fz * (3f - 2f * fz);

        float c000 = Hash01(ix, iy, iz);
        float c100 = Hash01(ix + 1, iy, iz);
        float c010 = Hash01(ix, iy + 1, iz);
        float c110 = Hash01(ix + 1, iy + 1, iz);
        float c001 = Hash01(ix, iy, iz + 1);
        float c101 = Hash01(ix + 1, iy, iz + 1);
        float c011 = Hash01(ix, iy + 1, iz + 1);
        float c111 = Hash01(ix + 1, iy + 1, iz + 1);

        float x00 = c000 + (c100 - c000) * fx;
        float x10 = c010 + (c110 - c010) * fx;
        float x01 = c001 + (c101 - c001) * fx;
        float x11 = c011 + (c111 - c011) * fx;
        float y0 = x00 + (x10 - x00) * fy;
        float y1 = x01 + (x11 - x01) * fy;
        return y0 + (y1 - y0) * fz;
    }

    private static float FbmNoise3D(Vector3 p, int octaves)
    {
        float sum = 0f;
        float amp = 0.5f;
        float norm = 0f;
        Vector3 q = p;
        for (int i = 0; i < octaves; i++)
        {
            sum += ValueNoise3D(q) * amp;
            norm += amp;
            q *= 2.03f;
            amp *= 0.5f;
        }
        return norm > 0f ? sum / norm : 0.5f;
    }

    private static float VoronoiDistance3D(Vector3 p, float randomness)
    {
        int ix = (int)MathF.Floor(p.X);
        int iy = (int)MathF.Floor(p.Y);
        int iz = (int)MathF.Floor(p.Z);
        float minD2 = float.MaxValue;
        for (int dz = -1; dz <= 1; dz++)
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    int cx = ix + dx, cy = iy + dy, cz = iz + dz;
                    Vector3 rnd = new(
                        Hash01(cx, cy, cz),
                        Hash01(cx + 17, cy - 31, cz + 7),
                        Hash01(cx - 11, cy + 53, cz - 19));
                    Vector3 pt = new Vector3(cx, cy, cz) + Vector3.Lerp(new Vector3(0.5f), rnd, randomness);
                    float d2 = Vector3.DistanceSquared(p, pt);
                    if (d2 < minD2) minD2 = d2;
                }
            }
        }
        return MathF.Sqrt(minD2);
    }

    private static Vector3 NormalizeOrDefault(Vector3 v, Vector3 fb)
    {
        float l = v.Length();
        return l > 1e-6f ? v / l : fb;
    }

    private static bool IsFiniteVec3(Vector3 v)
        => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static float NonZero(float v)
        => MathF.Abs(v) < 1e-4f ? (v >= 0f ? 1e-4f : -1e-4f) : v;

    private static (Vector3 Min, Vector3 Max) ComputeBounds(GeoPayload geo)
    {
        if (geo.Mesh.Vertices.Count == 0 && geo.Points.Count == 0)
            return (Vector3.Zero, Vector3.Zero);

        Vector3 min = new(float.MaxValue);
        Vector3 max = new(float.MinValue);
        for (int i = 0; i < geo.Mesh.Vertices.Count; i++)
        {
            var p = geo.Mesh.Vertices[i].Position;
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        for (int i = 0; i < geo.Points.Count; i++)
        {
            var p = geo.Points[i].Position;
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        return (min, max);
    }

    private static EditableMesh BuildSplitFacesMesh(EditableMesh src)
    {
        var dst = new EditableMesh();
        CopyMaterials(src, dst);
        for (int fi = 0; fi < src.Faces.Count; fi++)
        {
            var f = src.Faces[fi];
            if (f.VertexIndices.Count < 3) continue;
            var newVerts = new List<int>(f.VertexIndices.Count);
            var newUvs = new List<Vector2>(f.VertexIndices.Count);
            for (int k = 0; k < f.VertexIndices.Count; k++)
            {
                int oldIdx = f.VertexIndices[k];
                if ((uint)oldIdx >= (uint)src.Vertices.Count) continue;
                var ov = src.Vertices[oldIdx].Clone();
                Vector2 uv = k < f.FaceUVs.Count ? f.FaceUVs[k] : ov.UV;
                ov.UV = uv;
                newVerts.Add(dst.Vertices.Count);
                newUvs.Add(uv);
                dst.Vertices.Add(ov);
            }
            if (newVerts.Count >= 3)
            {
                dst.Faces.Add(new EditableFace
                {
                    VertexIndices = newVerts,
                    FaceUVs = newUvs,
                    MaterialIndex = f.MaterialIndex,
                    Smooth = f.Smooth,
                    FaceNormal = f.FaceNormal,
                });
            }
        }
        dst.RebuildEdges(false);
        dst.RecalculateNormals();
        return dst;
    }

    private static GeoPayload EvalScaleElements(EvalContext ctx, GeoNodeData node, in GeoFieldContext fCtx, int depth)
    {
        var geo = EvalGeoInput(ctx, node.Id, "Geometry", depth);
        if (geo.Mesh.Faces.Count == 0) return geo;

        var dst = BuildSplitFacesMesh(geo.Mesh);
        bool hasSel = ctx.Graph.FindLinkTo(node.Id, "Selection") != null;
        bool defSel = node.GetBool("Selection", true);

        for (int fi = 0; fi < dst.Faces.Count; fi++)
        {
            var face = dst.Faces[fi];
            var fc = BuildFaceContext(ctx, dst, face, fi);
            bool sel = hasSel ? EvalBoolInput(ctx, node, "Selection", fc, depth) : defSel;
            if (!sel) continue;

            float scale = Math.Clamp(EvalFloatInput(ctx, node, "Scale", fc, depth), 0f, 10f);
            for (int k = 0; k < face.VertexIndices.Count; k++)
            {
                int vi = face.VertexIndices[k];
                if ((uint)vi < (uint)dst.Vertices.Count)
                {
                    dst.Vertices[vi].Position = fc.Position + (dst.Vertices[vi].Position - fc.Position) * scale;
                }
            }
        }

        dst.RebuildEdges(false);
        dst.RecalculateNormals();
        return new GeoPayload { Mesh = dst, Points = geo.Points };
    }

    private static GeoPayload EvalDeleteGeometry(EvalContext ctx, GeoNodeData node, in GeoFieldContext fCtx, int depth)
    {
        var geo = EvalGeoInput(ctx, node.Id, "Geometry", depth);
        bool hasSel = ctx.Graph.FindLinkTo(node.Id, "Selection") != null;
        bool defSel = node.GetBool("Selection", false);
        bool pointDomain = string.Equals(node.GetString("Domain", "Face"), "Point", StringComparison.OrdinalIgnoreCase);

        if (!pointDomain)
        {
            var outMesh = new EditableMesh();
            CopyMaterials(geo.Mesh, outMesh);
            var vertMap = new Dictionary<int, int>();

            for (int fi = 0; fi < geo.Mesh.Faces.Count; fi++)
            {
                var face = geo.Mesh.Faces[fi];
                var fc = BuildFaceContext(ctx, geo.Mesh, face, fi);
                bool del = hasSel ? EvalBoolInput(ctx, node, "Selection", fc, depth) : defSel;
                if (del) continue;

                var nf = new EditableFace
                {
                    VertexIndices = new List<int>(face.VertexIndices.Count),
                    FaceUVs = new List<Vector2>(face.FaceUVs),
                    MaterialIndex = face.MaterialIndex,
                    Smooth = face.Smooth,
                    FaceNormal = face.FaceNormal,
                };
                for (int k = 0; k < face.VertexIndices.Count; k++)
                {
                    int oldIdx = face.VertexIndices[k];
                    if ((uint)oldIdx >= (uint)geo.Mesh.Vertices.Count) continue;
                    if (!vertMap.TryGetValue(oldIdx, out int newIdx))
                    {
                        newIdx = outMesh.Vertices.Count;
                        vertMap[oldIdx] = newIdx;
                        outMesh.Vertices.Add(geo.Mesh.Vertices[oldIdx].Clone());
                    }
                    nf.VertexIndices.Add(newIdx);
                }
                if (nf.VertexIndices.Count >= 3)
                    outMesh.Faces.Add(nf);
            }
            outMesh.RebuildEdges(false);
            outMesh.RecalculateNormals();
            return new GeoPayload { Mesh = outMesh, Points = new List<GeoPoint>(geo.Points) };
        }
        else
        {
            var keepVert = new bool[geo.Mesh.Vertices.Count];
            var vertMap = new int[geo.Mesh.Vertices.Count];
            Array.Fill(vertMap, -1);
            var outMesh = new EditableMesh();
            CopyMaterials(geo.Mesh, outMesh);

            for (int vi = 0; vi < geo.Mesh.Vertices.Count; vi++)
            {
                var v = geo.Mesh.Vertices[vi];
                var vc = new GeoFieldContext
                {
                    Position = v.Position,
                    Normal = v.Normal,
                    UV = v.UV,
                    PointRotationDeg = Vector3.Zero,
                    Index = vi,
                    Count = geo.Mesh.Vertices.Count,
                    TimeSeconds = ctx.Time.Seconds,
                    Frame = ctx.Time.Frame,
                    Progress = ctx.Time.Progress,
                };
                bool del = hasSel ? EvalBoolInput(ctx, node, "Selection", vc, depth) : defSel;
                if (!del)
                {
                    keepVert[vi] = true;
                    vertMap[vi] = outMesh.Vertices.Count;
                    outMesh.Vertices.Add(v.Clone());
                }
            }

            for (int fi = 0; fi < geo.Mesh.Faces.Count; fi++)
            {
                var f = geo.Mesh.Faces[fi];
                if (f.VertexIndices.Count < 3) continue;
                bool anyRemoved = false;
                for (int k = 0; k < f.VertexIndices.Count; k++)
                {
                    int vi = f.VertexIndices[k];
                    if ((uint)vi >= (uint)keepVert.Length || !keepVert[vi])
                    {
                        anyRemoved = true;
                        break;
                    }
                }
                if (anyRemoved) continue;
                var nf = new EditableFace
                {
                    VertexIndices = f.VertexIndices.Select(vi => vertMap[vi]).ToList(),
                    FaceUVs = new List<Vector2>(f.FaceUVs),
                    MaterialIndex = f.MaterialIndex,
                    Smooth = f.Smooth,
                    FaceNormal = f.FaceNormal,
                };
                outMesh.Faces.Add(nf);
            }
            outMesh.RebuildEdges(false);
            outMesh.RecalculateNormals();

            var keptPts = new List<GeoPoint>(geo.Points.Count);
            for (int pi = 0; pi < geo.Points.Count; pi++)
            {
                var p = geo.Points[pi];
                var pc = new GeoFieldContext
                {
                    Position = p.Position,
                    Normal = p.Normal,
                    PointRotationDeg = p.RotationDeg,
                    Index = pi,
                    Count = geo.Points.Count,
                    TimeSeconds = ctx.Time.Seconds,
                    Frame = ctx.Time.Frame,
                    Progress = ctx.Time.Progress,
                };
                bool del = hasSel ? EvalBoolInput(ctx, node, "Selection", pc, depth) : defSel;
                if (!del) keptPts.Add(p);
            }
            return new GeoPayload { Mesh = outMesh, Points = keptPts };
        }
    }

    private static GeoPayload EvalCurveToMesh(EvalContext ctx, GeoNodeData node, in GeoFieldContext fCtx, int depth)
    {
        var curveGeo = EvalGeoInput(ctx, node.Id, "Curve", depth);
        var pathPts = new List<Vector3>();
        if (curveGeo.Points.Count >= 2)
        {
            for (int i = 0; i < curveGeo.Points.Count; i++) pathPts.Add(curveGeo.Points[i].Position);
        }
        else if (curveGeo.Mesh.Vertices.Count >= 2)
        {
            for (int i = 0; i < curveGeo.Mesh.Vertices.Count; i++) pathPts.Add(curveGeo.Mesh.Vertices[i].Position);
        }
        if (pathPts.Count < 2) return new GeoPayload();

        bool closed = Vector3.DistanceSquared(pathPts[0], pathPts[^1]) < 1e-6f;
        if (closed && pathPts.Count >= 3) pathPts.RemoveAt(pathPts.Count - 1);

        var profile = new List<Vector2>();
        if (ctx.Graph.FindLinkTo(node.Id, "ProfileCurve") != null)
        {
            var profGeo = EvalGeoInput(ctx, node.Id, "ProfileCurve", depth);
            if (profGeo.Points.Count >= 3)
            {
                for (int i = 0; i < profGeo.Points.Count; i++)
                    profile.Add(new Vector2(profGeo.Points[i].Position.X, profGeo.Points[i].Position.Y));
            }
            else if (profGeo.Mesh.Vertices.Count >= 3)
            {
                for (int i = 0; i < profGeo.Mesh.Vertices.Count && i < 64; i++)
                    profile.Add(new Vector2(profGeo.Mesh.Vertices[i].Position.X, profGeo.Mesh.Vertices[i].Position.Y));
            }
        }
        if (profile.Count < 3)
        {
            int res = Math.Clamp(EvalIntInput(ctx, node, "Resolution", fCtx, depth), 3, 48);
            float rad = MathF.Max(0.001f, EvalFloatInput(ctx, node, "Radius", fCtx, depth));
            for (int k = 0; k < res; k++)
            {
                float ang = (float)k / res * MathF.PI * 2f;
                profile.Add(new Vector2(MathF.Cos(ang) * rad, MathF.Sin(ang) * rad));
            }
        }
        float baseRadForCurve = MathF.Max(0.001f, EvalFloatInput(ctx, node, "Radius", fCtx, depth));

        bool fillCaps = EvalBoolInput(ctx, node, "FillCaps", fCtx, depth);
        var mesh = new EditableMesh();
        mesh.Materials.Add(ctx.GroupInputMesh.Materials.Count > 0
            ? ctx.GroupInputMesh.Materials[0].Clone()
            : new EditableMaterial { Name = "Default" });

        int pLen = pathPts.Count;
        int profLen = profile.Count;
        Vector3 prevTangent = NormalizeOrDefault(pathPts[1] - pathPts[0], Vector3.UnitZ);
        Vector3 refUp = MathF.Abs(Vector3.Dot(prevTangent, Vector3.UnitY)) > 0.92f ? Vector3.UnitX : Vector3.UnitY;
        Vector3 right = Vector3.Normalize(Vector3.Cross(refUp, prevTangent));
        Vector3 up = Vector3.Normalize(Vector3.Cross(prevTangent, right));

        var ringStarts = new int[pLen];
        for (int i = 0; i < pLen; i++)
        {
            Vector3 tan;
            if (closed)
                tan = NormalizeOrDefault(pathPts[(i + 1) % pLen] - pathPts[(i - 1 + pLen) % pLen], prevTangent);
            else if (i == 0)
                tan = NormalizeOrDefault(pathPts[1] - pathPts[0], prevTangent);
            else if (i == pLen - 1)
                tan = NormalizeOrDefault(pathPts[i] - pathPts[i - 1], prevTangent);
            else
                tan = NormalizeOrDefault(pathPts[i + 1] - pathPts[i - 1], prevTangent);

            Quaternion rot = QuaternionBetweenUnitVectors(prevTangent, tan);
            right = NormalizeOrDefault(Vector3.Transform(right, rot), right);
            up = NormalizeOrDefault(Vector3.Cross(tan, right), up);
            right = NormalizeOrDefault(Vector3.Cross(up, tan), right);
            prevTangent = tan;

            float radFactor = (curveGeo.Points.Count == pLen && curveGeo.Points[i].Radius > 0f)
                ? curveGeo.Points[i].Radius / baseRadForCurve
                : 1f;

            ringStarts[i] = mesh.Vertices.Count;
            float uCoord = pLen > 1 ? (float)i / (closed ? pLen : pLen - 1) : 0f;
            for (int k = 0; k < profLen; k++)
            {
                Vector2 p2 = profile[k] * radFactor;
                Vector3 pos = pathPts[i] + right * p2.X + up * p2.Y;
                Vector3 nrm = NormalizeOrDefault(right * p2.X + up * p2.Y, Vector3.UnitY);
                mesh.Vertices.Add(new EditableVertex
                {
                    Position = pos,
                    Normal = nrm,
                    UV = new Vector2(uCoord, (float)k / profLen),
                });
            }
        }

        int segCount = closed ? pLen : pLen - 1;
        for (int i = 0; i < segCount; i++)
        {
            int nextRing = ringStarts[(i + 1) % pLen];
            int curRing = ringStarts[i];
            for (int k = 0; k < profLen; k++)
            {
                int kNext = (k + 1) % profLen;
                int v00 = curRing + k;
                int v01 = curRing + kNext;
                int v11 = nextRing + kNext;
                int v10 = nextRing + k;
                mesh.Faces.Add(new EditableFace
                {
                    VertexIndices = new List<int> { v00, v10, v11, v01 },
                    FaceUVs = new List<Vector2> { mesh.Vertices[v00].UV, mesh.Vertices[v10].UV, mesh.Vertices[v11].UV, mesh.Vertices[v01].UV },
                    MaterialIndex = 0,
                    Smooth = true,
                });
            }
        }

        if (!closed && fillCaps && profLen >= 3)
        {
            var startCap = new EditableFace { MaterialIndex = 0, Smooth = false };
            for (int k = profLen - 1; k >= 0; k--)
            {
                int vi = ringStarts[0] + k;
                startCap.VertexIndices.Add(vi);
                startCap.FaceUVs.Add(mesh.Vertices[vi].UV);
            }
            mesh.Faces.Add(startCap);

            var endCap = new EditableFace { MaterialIndex = 0, Smooth = false };
            for (int k = 0; k < profLen; k++)
            {
                int vi = ringStarts[pLen - 1] + k;
                endCap.VertexIndices.Add(vi);
                endCap.FaceUVs.Add(mesh.Vertices[vi].UV);
            }
            mesh.Faces.Add(endCap);
        }

        mesh.RebuildEdges(false);
        mesh.RecalculateNormals();
        return new GeoPayload { Mesh = mesh };
    }

    private static (float Value, float Alpha, Vector3 Color) EvalLayerTextureSample(
        EvalContext ctx, GeoNodeData node, in GeoFieldContext fCtx, int depth)
    {
        int layerIdx = Math.Clamp(EvalIntInput(ctx, node, "Layer", fCtx, depth), 0, 99);
        if (!ctx.LayerSampleCache.TryGetValue(layerIdx, out var sample))
        {
            if (ctx.SceneContext?.Device != null &&
                ctx.SceneContext?.DeviceContext != null &&
                LayerTextureRegistry.TryGetCpuSample(ctx.SceneContext.Device, ctx.SceneContext.DeviceContext, layerIdx, out int w, out int h, out var bgra) &&
                bgra != null && w > 0 && h > 0)
            {
                sample = (w, h, bgra);
            }
            else
            {
                sample = (-1, -1, Array.Empty<byte>());
            }
            ctx.LayerSampleCache[layerIdx] = sample;
        }

        if (sample.Width <= 0 || sample.Height <= 0 || sample.Bgra.Length < sample.Width * sample.Height * 4)
            return (0f, 0f, Vector3.Zero);

        float u, v;
        if (ctx.Graph.FindLinkTo(node.Id, "Vector") != null)
        {
            Vector3 c = EvalVectorInput(ctx, node, "Vector", fCtx, depth);
            u = c.X;
            v = c.Y;
        }
        else
        {
            switch (node.GetString("CoordMode", "UV"))
            {
                case "XY":
                    u = fCtx.Position.X + 0.5f;
                    v = 0.5f - fCtx.Position.Y;
                    break;
                case "XZ":
                    u = fCtx.Position.X + 0.5f;
                    v = fCtx.Position.Z + 0.5f;
                    break;
                default:
                    u = fCtx.UV.X;
                    v = fCtx.UV.Y;
                    break;
            }
        }

        float scale = MathF.Max(0.001f, EvalFloatInput(ctx, node, "Scale", fCtx, depth));
        float ox = EvalFloatInput(ctx, node, "OffsetX", fCtx, depth);
        float oy = EvalFloatInput(ctx, node, "OffsetY", fCtx, depth);
        u = u * scale + ox;
        v = v * scale + oy;

        if (string.Equals(node.GetString("ExtendMode", "Clamp"), "Repeat", StringComparison.OrdinalIgnoreCase))
        {
            u -= MathF.Floor(u);
            v -= MathF.Floor(v);
        }
        else
        {
            u = Math.Clamp(u, 0f, 1f);
            v = Math.Clamp(v, 0f, 1f);
        }

        float fx = u * (sample.Width - 1);
        float fy = v * (sample.Height - 1);
        int x0 = Math.Clamp((int)MathF.Floor(fx), 0, sample.Width - 1);
        int y0 = Math.Clamp((int)MathF.Floor(fy), 0, sample.Height - 1);
        int x1 = Math.Min(x0 + 1, sample.Width - 1);
        int y1 = Math.Min(y0 + 1, sample.Height - 1);
        float tx = fx - x0;
        float ty = fy - y0;

        Vector4 SamplePx(int px, int py)
        {
            int idx = (py * sample.Width + px) * 4;
            return new Vector4(
                sample.Bgra[idx + 2] / 255f,
                sample.Bgra[idx + 1] / 255f,
                sample.Bgra[idx + 0] / 255f,
                sample.Bgra[idx + 3] / 255f);
        }

        var c00 = SamplePx(x0, y0);
        var c10 = SamplePx(x1, y0);
        var c01 = SamplePx(x0, y1);
        var c11 = SamplePx(x1, y1);
        var top = Vector4.Lerp(c00, c10, tx);
        var bot = Vector4.Lerp(c01, c11, tx);
        var rgba = Vector4.Lerp(top, bot, ty);
        float lum = 0.2126f * rgba.X + 0.7152f * rgba.Y + 0.0722f * rgba.Z;
        return (lum, rgba.W, new Vector3(rgba.X, rgba.Y, rgba.Z));
    }

    private static Quaternion QuaternionBetweenUnitVectors(Vector3 from, Vector3 to)
    {
        float dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        if (dot > 0.99999f) return Quaternion.Identity;
        if (dot < -0.99999f)
        {
            Vector3 ortho = MathF.Abs(from.X) < 0.9f
                ? Vector3.Normalize(Vector3.Cross(from, Vector3.UnitX))
                : Vector3.Normalize(Vector3.Cross(from, Vector3.UnitY));
            return Quaternion.CreateFromAxisAngle(ortho, MathF.PI);
        }
        Vector3 axis = Vector3.Normalize(Vector3.Cross(from, to));
        float angle = MathF.Acos(dot);
        return Quaternion.CreateFromAxisAngle(axis, angle);
    }

    private static Vector3 QuaternionToEulerDeg(Quaternion q)
    {
        var m = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(q));
        float sinX = Math.Clamp(-m.M32, -1f, 1f);
        float rx = MathF.Asin(sinX);
        float ry, rz;
        if (MathF.Abs(MathF.Cos(rx)) > 1e-4f)
        {
            ry = MathF.Atan2(m.M31, m.M33);
            rz = MathF.Atan2(m.M12, m.M22);
        }
        else
        {
            ry = MathF.Atan2(-m.M13, m.M11);
            rz = 0f;
        }
        return new Vector3(rx * Rad2Deg, ry * Rad2Deg, rz * Rad2Deg);
    }

    private static List<GeoPoint> ExtractOrInitPoints(GeoPayload geo)
    {
        if (geo.Points.Count > 0)
            return new List<GeoPoint>(geo.Points);

        var pts = new List<GeoPoint>(Math.Min(geo.Mesh.Vertices.Count, MaxPoints));
        for (int i = 0; i < geo.Mesh.Vertices.Count && i < MaxPoints; i++)
        {
            var v = geo.Mesh.Vertices[i];
            Vector3 n = NormalizeOrDefault(v.Normal, Vector3.UnitY);
            pts.Add(new GeoPoint
            {
                Position = v.Position,
                Normal = n,
                RotationDeg = DirectionToEulerDeg(n),
                Scale = Vector3.One,
                Index = i,
            });
        }
        return pts;
    }

    private static float EvalAudioReactiveFloat(EvalContext ctx, GeoNodeData node, string socketName, in GeoFieldContext fCtx, int depth)
    {
        var m = ctx.SceneContext?.AudioMetrics ?? TimelineAudioAnalyzer.LatestMetrics;
        float gain = MathF.Max(0f, EvalFloatInput(ctx, node, "Gain", fCtx, depth));
        switch (socketName)
        {
            case "Peak": return Math.Clamp(m.Peak * gain, 0f, 1f);
            case "Bass": return Math.Clamp(m.Bass * gain, 0f, 1f);
            case "Mid": return Math.Clamp(m.Mid * gain, 0f, 1f);
            case "Treble": return Math.Clamp(m.Treble * gain, 0f, 1f);
            case "BandValue":
            {
                float band = EvalFloatInput(ctx, node, "Band", fCtx, depth);
                return Math.Clamp(m.SampleBand(band) * gain, 0f, 1f);
            }
            case "Wave":
            {
                float wPos = EvalFloatInput(ctx, node, "WavePos", fCtx, depth);
                float wVal = ctx.Graph.FindLinkTo(node.Id, "WavePos") != null ? m.SampleWave(wPos) : m.Wave;
                return Math.Clamp(wVal * gain, -1f, 1f);
            }
            default:
                return Math.Clamp(m.Level * gain, 0f, 1f);
        }
    }

    private static Vector3 EvalCameraInfoVector(EvalContext ctx, GeoNodeData node, string socketName, in GeoFieldContext fCtx, int depth)
    {
        Matrix4x4 camMat = ctx.SceneContext?.SceneCameraMatrix ?? Matrix4x4.Identity;
        if (!Matrix4x4.Invert(camMat, out var invCam))
            invCam = Matrix4x4.Identity;

        Vector3 eyeWorld = Vector3.Transform(new Vector3(0f, 0f, 1000f), invCam);
        Vector3 forwardWorld = NormalizeOrDefault(Vector3.TransformNormal(new Vector3(0f, 0f, -1f), invCam), new Vector3(0f, 0f, -1f));
        Vector3 upWorld = NormalizeOrDefault(Vector3.TransformNormal(new Vector3(0f, -1f, 0f), invCam), new Vector3(0f, -1f, 0f));
        Vector3 rightWorld = NormalizeOrDefault(Vector3.TransformNormal(Vector3.UnitX, invCam), Vector3.UnitX);

        bool originalSpace = string.Equals(node.GetString("TransformSpace", "Relative"), "Original", StringComparison.OrdinalIgnoreCase);
        if (!originalSpace && Matrix4x4.Invert(ctx.SelfModelToWorld, out var invSelf))
        {
            Vector3 eyeLocal = Vector3.Transform(eyeWorld, invSelf);
            Vector3 fwdLocal = NormalizeOrDefault(Vector3.TransformNormal(forwardWorld, invSelf), forwardWorld);
            Vector3 upLocal = NormalizeOrDefault(Vector3.TransformNormal(upWorld, invSelf), upWorld);
            Vector3 rightLocal = NormalizeOrDefault(Vector3.TransformNormal(rightWorld, invSelf), rightWorld);
            if (ctx.UseBlenderAxis)
            {
                return socketName switch
                {
                    "Forward" => BlenderAxisMath.ModelLocalToBlender(fwdLocal),
                    "Up" => BlenderAxisMath.ModelLocalToBlender(upLocal),
                    "Right" => BlenderAxisMath.ModelLocalToBlender(rightLocal),
                    _ => BlenderAxisMath.ModelLocalToBlender(eyeLocal),
                };
            }
            return socketName switch
            {
                "Forward" => fwdLocal,
                "Up" => upLocal,
                "Right" => rightLocal,
                _ => eyeLocal,
            };
        }

        const float invUnit = 0.01f; // YMM4 pixel -> 100px=1 unit
        if (BlenderAxisContext.IsBlenderAxisActive)
        {
            return socketName switch
            {
                "Forward" => BlenderAxisMath.WorldToBlender(forwardWorld),
                "Up" => BlenderAxisMath.WorldToBlender(upWorld),
                "Right" => BlenderAxisMath.WorldToBlender(rightWorld),
                _ => BlenderAxisMath.WorldToBlender(eyeWorld) * invUnit,
            };
        }
        return socketName switch
        {
            "Forward" => new Vector3(forwardWorld.X, -forwardWorld.Y, forwardWorld.Z),
            "Up" => new Vector3(upWorld.X, -upWorld.Y, upWorld.Z),
            "Right" => new Vector3(rightWorld.X, -rightWorld.Y, rightWorld.Z),
            _ => new Vector3(eyeWorld.X * invUnit, -eyeWorld.Y * invUnit, eyeWorld.Z * invUnit),
        };
    }

    private static (Vector3 Position, float Distance) EvalGeometryProximityNode(
        EvalContext ctx, GeoNodeData node, in GeoFieldContext fCtx, int depth)
    {
        var link = ctx.Graph.FindLinkTo(node.Id, "Target");
        if (link == null)
            return (fCtx.Position, 0f);

        if (!ctx.ProximityCache.TryGetValue(node.Id, out var pData))
        {
            var targetGeo = EvalGeometry(ctx, link.FromNodeId, link.FromSocket, depth + 1);
            pData = new ProximityTargetData();
            for (int i = 0; i < targetGeo.Points.Count; i++)
                pData.Points.Add(targetGeo.Points[i].Position);
            for (int i = 0; i < targetGeo.Mesh.Vertices.Count; i++)
                pData.Points.Add(targetGeo.Mesh.Vertices[i].Position);

            for (int fi = 0; fi < targetGeo.Mesh.Faces.Count; fi++)
            {
                var f = targetGeo.Mesh.Faces[fi];
                if (f.VertexIndices.Count < 3) continue;
                Vector3 a = targetGeo.Mesh.Vertices[f.VertexIndices[0]].Position;
                for (int k = 1; k + 1 < f.VertexIndices.Count; k++)
                {
                    Vector3 b = targetGeo.Mesh.Vertices[f.VertexIndices[k]].Position;
                    Vector3 c = targetGeo.Mesh.Vertices[f.VertexIndices[k + 1]].Position;
                    pData.Triangles.Add((a, b, c));
                }
            }
            ctx.ProximityCache[node.Id] = pData;
        }

        Vector3 srcPos = ctx.Graph.FindLinkTo(node.Id, "SourcePosition") != null
            ? EvalVectorInput(ctx, node, "SourcePosition", fCtx, depth)
            : fCtx.Position;

        bool pointsOnly = string.Equals(node.GetString("TargetElement", "Faces"), "Points", StringComparison.OrdinalIgnoreCase);
        float bestDistSq = float.MaxValue;
        Vector3 bestPt = srcPos;

        if (!pointsOnly && pData.Triangles.Count > 0)
        {
            for (int i = 0; i < pData.Triangles.Count; i++)
            {
                var tri = pData.Triangles[i];
                Vector3 cp = ClosestPointOnTriangle(srcPos, tri.A, tri.B, tri.C);
                float d2 = Vector3.DistanceSquared(srcPos, cp);
                if (d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    bestPt = cp;
                }
            }
            return (bestPt, MathF.Sqrt(bestDistSq));
        }

        if (pData.Points.Count > 0)
        {
            for (int i = 0; i < pData.Points.Count; i++)
            {
                Vector3 p = pData.Points[i];
                float d2 = Vector3.DistanceSquared(srcPos, p);
                if (d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    bestPt = p;
                }
            }
            return (bestPt, MathF.Sqrt(bestDistSq));
        }

        return (srcPos, 0f);
    }

    private static Vector3 ClosestPointOnTriangle(in Vector3 p, in Vector3 a, in Vector3 b, in Vector3 c)
    {
        Vector3 ab = b - a;
        Vector3 ac = c - a;
        Vector3 ap = p - a;

        float d1 = Vector3.Dot(ab, ap);
        float d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0f && d2 <= 0f) return a;

        Vector3 bp = p - b;
        float d3 = Vector3.Dot(ab, bp);
        float d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0f && d4 <= d3) return b;

        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f)
        {
            float v = d1 / (d1 - d3);
            return a + ab * v;
        }

        Vector3 cp = p - c;
        float d5 = Vector3.Dot(ab, cp);
        float d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0f && d5 <= d6) return c;

        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f)
        {
            float w = d2 / (d2 - d6);
            return a + ac * w;
        }

        float va = d3 * d6 - d5 * d4;
        if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
        {
            float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
            return b + (c - b) * w;
        }

        float denom = 1f / (va + vb + vc);
        float v2 = vb * denom;
        float w2 = vc * denom;
        return a + ab * v2 + ac * w2;
    }

    private static GeoPayload EvalResampleCurve(EvalContext ctx, GeoNodeData node, in GeoFieldContext fCtx, int depth)
    {
        var geo = EvalGeoInput(ctx, node.Id, "Curve", depth);
        List<GeoPoint> srcPts = ExtractOrInitPoints(geo);
        if (srcPts.Count < 2) return geo;

        var cumLen = new float[srcPts.Count];
        float totalLen = 0f;
        for (int i = 1; i < srcPts.Count; i++)
        {
            totalLen += Vector3.Distance(srcPts[i - 1].Position, srcPts[i].Position);
            cumLen[i] = totalLen;
        }
        if (totalLen <= 1e-6f) return geo;

        int targetCount;
        if (string.Equals(node.GetString("Mode", "Count"), "Length", StringComparison.OrdinalIgnoreCase))
        {
            float step = MathF.Max(0.005f, EvalFloatInput(ctx, node, "Length", fCtx, depth));
            targetCount = Math.Clamp((int)MathF.Ceiling(totalLen / step) + 1, 2, MaxPoints);
        }
        else
        {
            targetCount = Math.Clamp(EvalIntInput(ctx, node, "Count", fCtx, depth), 2, MaxPoints);
        }

        var outPts = new List<GeoPoint>(targetCount);
        int seg = 0;
        for (int i = 0; i < targetCount; i++)
        {
            float dist = targetCount > 1 ? totalLen * i / (targetCount - 1) : 0f;
            while (seg + 1 < cumLen.Length - 1 && cumLen[seg + 1] < dist)
                seg++;

            float s0 = cumLen[seg];
            float s1 = cumLen[Math.Min(seg + 1, cumLen.Length - 1)];
            float span = s1 - s0;
            float t = span > 1e-6f ? Math.Clamp((dist - s0) / span, 0f, 1f) : 0f;
            var a = srcPts[seg];
            var b = srcPts[Math.Min(seg + 1, srcPts.Count - 1)];

            Vector3 pos = Vector3.Lerp(a.Position, b.Position, t);
            Vector3 nrm = NormalizeOrDefault(Vector3.Lerp(a.Normal, b.Normal, t), Vector3.UnitY);
            outPts.Add(new GeoPoint
            {
                Position = pos,
                Normal = nrm,
                RotationDeg = Vector3.Lerp(a.RotationDeg, b.RotationDeg, t),
                Scale = Vector3.Lerp(a.Scale, b.Scale, t),
                Radius = a.Radius + (b.Radius - a.Radius) * t,
                Index = i,
            });
        }

        return new GeoPayload { Points = outPts };
    }

    private static EditableMesh MergeVerticesByDistance(EditableMesh src, float dist)
    {
        float cell = MathF.Max(1e-5f, dist);
        float invCell = 1f / cell;
        float distSq = dist * dist;

        var buckets = new Dictionary<(int X, int Y, int Z), List<int>>();
        var dst = new EditableMesh();
        CopyMaterials(src, dst);
        var remap = new int[src.Vertices.Count];

        for (int i = 0; i < src.Vertices.Count; i++)
        {
            Vector3 p = src.Vertices[i].Position;
            int gx = (int)MathF.Floor(p.X * invCell);
            int gy = (int)MathF.Floor(p.Y * invCell);
            int gz = (int)MathF.Floor(p.Z * invCell);

            int matched = -1;
            float bestD2 = distSq;
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dy = -1; dy <= 1; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (!buckets.TryGetValue((gx + dx, gy + dy, gz + dz), out var list))
                            continue;
                        for (int k = 0; k < list.Count; k++)
                        {
                            int cand = list[k];
                            float d2 = Vector3.DistanceSquared(p, dst.Vertices[cand].Position);
                            if (d2 <= bestD2)
                            {
                                bestD2 = d2;
                                matched = cand;
                            }
                        }
                    }
                }
            }

            if (matched >= 0)
            {
                remap[i] = matched;
            }
            else
            {
                int newIdx = dst.Vertices.Count;
                dst.Vertices.Add(src.Vertices[i].Clone());
                remap[i] = newIdx;
                var key = (gx, gy, gz);
                if (!buckets.TryGetValue(key, out var list))
                {
                    list = new List<int>(2);
                    buckets[key] = list;
                }
                list.Add(newIdx);
            }
        }

        for (int fi = 0; fi < src.Faces.Count; fi++)
        {
            var f = src.Faces[fi];
            if (f.VertexIndices.Count < 3) continue;
            var newVis = new List<int>(f.VertexIndices.Count);
            var newUvs = new List<Vector2>(f.VertexIndices.Count);
            for (int k = 0; k < f.VertexIndices.Count; k++)
            {
                int oldVi = f.VertexIndices[k];
                if ((uint)oldVi >= (uint)remap.Length) continue;
                int mapped = remap[oldVi];
                if (newVis.Count > 0 && newVis[^1] == mapped) continue;
                newVis.Add(mapped);
                newUvs.Add(k < f.FaceUVs.Count ? f.FaceUVs[k] : Vector2.Zero);
            }
            if (newVis.Count >= 2 && newVis[^1] == newVis[0])
            {
                newVis.RemoveAt(newVis.Count - 1);
                newUvs.RemoveAt(newUvs.Count - 1);
            }
            if (newVis.Count >= 3)
            {
                dst.Faces.Add(new EditableFace
                {
                    VertexIndices = newVis,
                    FaceUVs = newUvs,
                    MaterialIndex = f.MaterialIndex,
                    Smooth = f.Smooth,
                    FaceNormal = f.FaceNormal,
                });
            }
        }

        dst.RebuildEdges(false);
        dst.RecalculateNormals();
        return dst;
    }

    private static GeoPayload EvalSeparateGeometry(EvalContext ctx, GeoNodeData node, string outputSocket, int depth)
    {
        var geo = EvalGeoInput(ctx, node.Id, "Geometry", depth);
        bool wantSelection = !string.Equals(outputSocket, "Inverted", StringComparison.OrdinalIgnoreCase);
        bool hasSel = ctx.Graph.FindLinkTo(node.Id, "Selection") != null;
        bool defSel = node.GetBool("Selection", true);
        bool pointDomain = string.Equals(node.GetString("Domain", "Face"), "Point", StringComparison.OrdinalIgnoreCase);

        if (!pointDomain)
        {
            var outMesh = new EditableMesh();
            CopyMaterials(geo.Mesh, outMesh);
            var vertMap = new Dictionary<int, int>();

            for (int fi = 0; fi < geo.Mesh.Faces.Count; fi++)
            {
                var face = geo.Mesh.Faces[fi];
                var fc = BuildFaceContext(ctx, geo.Mesh, face, fi);
                bool sel = hasSel ? EvalBoolInput(ctx, node, "Selection", fc, depth) : defSel;
                if (sel != wantSelection) continue;

                var nf = new EditableFace
                {
                    VertexIndices = new List<int>(face.VertexIndices.Count),
                    FaceUVs = new List<Vector2>(face.FaceUVs),
                    MaterialIndex = face.MaterialIndex,
                    Smooth = face.Smooth,
                    FaceNormal = face.FaceNormal,
                };
                for (int k = 0; k < face.VertexIndices.Count; k++)
                {
                    int oldIdx = face.VertexIndices[k];
                    if ((uint)oldIdx >= (uint)geo.Mesh.Vertices.Count) continue;
                    if (!vertMap.TryGetValue(oldIdx, out int newIdx))
                    {
                        newIdx = outMesh.Vertices.Count;
                        vertMap[oldIdx] = newIdx;
                        outMesh.Vertices.Add(geo.Mesh.Vertices[oldIdx].Clone());
                    }
                    nf.VertexIndices.Add(newIdx);
                }
                if (nf.VertexIndices.Count >= 3)
                    outMesh.Faces.Add(nf);
            }
            outMesh.RebuildEdges(false);
            outMesh.RecalculateNormals();
            return new GeoPayload { Mesh = outMesh, Points = wantSelection ? new List<GeoPoint>(geo.Points) : new List<GeoPoint>() };
        }
        else
        {
            var keepVert = new bool[geo.Mesh.Vertices.Count];
            var vertMap = new int[geo.Mesh.Vertices.Count];
            Array.Fill(vertMap, -1);
            var outMesh = new EditableMesh();
            CopyMaterials(geo.Mesh, outMesh);

            for (int vi = 0; vi < geo.Mesh.Vertices.Count; vi++)
            {
                var v = geo.Mesh.Vertices[vi];
                var vc = new GeoFieldContext
                {
                    Position = v.Position,
                    Normal = v.Normal,
                    UV = v.UV,
                    PointRotationDeg = Vector3.Zero,
                    Index = vi,
                    Count = geo.Mesh.Vertices.Count,
                    TimeSeconds = ctx.Time.Seconds,
                    Frame = ctx.Time.Frame,
                    Progress = ctx.Time.Progress,
                };
                bool sel = hasSel ? EvalBoolInput(ctx, node, "Selection", vc, depth) : defSel;
                if (sel == wantSelection)
                {
                    keepVert[vi] = true;
                    vertMap[vi] = outMesh.Vertices.Count;
                    outMesh.Vertices.Add(v.Clone());
                }
            }

            for (int fi = 0; fi < geo.Mesh.Faces.Count; fi++)
            {
                var f = geo.Mesh.Faces[fi];
                if (f.VertexIndices.Count < 3) continue;
                bool anyMissing = false;
                for (int k = 0; k < f.VertexIndices.Count; k++)
                {
                    int vi = f.VertexIndices[k];
                    if ((uint)vi >= (uint)keepVert.Length || !keepVert[vi])
                    {
                        anyMissing = true;
                        break;
                    }
                }
                if (anyMissing) continue;
                outMesh.Faces.Add(new EditableFace
                {
                    VertexIndices = f.VertexIndices.Select(vi => vertMap[vi]).ToList(),
                    FaceUVs = new List<Vector2>(f.FaceUVs),
                    MaterialIndex = f.MaterialIndex,
                    Smooth = f.Smooth,
                    FaceNormal = f.FaceNormal,
                });
            }
            outMesh.RebuildEdges(false);
            outMesh.RecalculateNormals();

            var keptPts = new List<GeoPoint>(geo.Points.Count);
            for (int pi = 0; pi < geo.Points.Count; pi++)
            {
                var p = geo.Points[pi];
                var pc = new GeoFieldContext
                {
                    Position = p.Position,
                    Normal = p.Normal,
                    PointRotationDeg = p.RotationDeg,
                    Index = pi,
                    Count = geo.Points.Count,
                    TimeSeconds = ctx.Time.Seconds,
                    Frame = ctx.Time.Frame,
                    Progress = ctx.Time.Progress,
                };
                bool sel = hasSel ? EvalBoolInput(ctx, node, "Selection", pc, depth) : defSel;
                if (sel == wantSelection) keptPts.Add(p);
            }
            return new GeoPayload { Mesh = outMesh, Points = keptPts };
        }
    }

    private static (Vector3 Pos, Vector3 Dir) EvaluateCameraFollowCurveNode(
        EvalContext ctx, GeoNodeData node, GeoPayload geo, in GeoFieldContext fCtx, int depth)
    {
        if (ctx.CameraFollowCache.TryGetValue(node.Id, out var cached))
            return cached;

        var path = new List<Vector3>();
        if (geo.Points.Count >= 2)
        {
            for (int i = 0; i < geo.Points.Count; i++) path.Add(geo.Points[i].Position);
        }
        else if (geo.Mesh.Vertices.Count >= 2)
        {
            for (int i = 0; i < geo.Mesh.Vertices.Count; i++) path.Add(geo.Mesh.Vertices[i].Position);
        }

        if (path.Count < 2)
        {
            var fb = (Vector3.Zero, Vector3.UnitZ);
            ctx.CameraFollowCache[node.Id] = fb;
            return fb;
        }

        bool loop = EvalBoolInput(ctx, node, "Loop", fCtx, depth);
        float tNorm = EvalFloatInput(ctx, node, "Progress", fCtx, depth);
        tNorm = loop ? tNorm - MathF.Floor(tNorm) : Math.Clamp(tNorm, 0f, 1f);

        int segCount = loop ? path.Count : path.Count - 1;
        var cumLen = new float[segCount + 1];
        float totalLen = 0f;
        for (int i = 0; i < segCount; i++)
        {
            Vector3 pA = path[i];
            Vector3 pB = path[(i + 1) % path.Count];
            totalLen += Vector3.Distance(pA, pB);
            cumLen[i + 1] = totalLen;
        }

        Vector3 sampledPos = path[0];
        Vector3 tangent = NormalizeOrDefault(path[1] - path[0], Vector3.UnitZ);
        if (totalLen > 1e-6f)
        {
            float targetDist = totalLen * tNorm;
            int segIdx = 0;
            while (segIdx < segCount - 1 && cumLen[segIdx + 1] < targetDist)
                segIdx++;
            float s0 = cumLen[segIdx];
            float s1 = cumLen[segIdx + 1];
            float span = s1 - s0;
            float frac = span > 1e-6f ? Math.Clamp((targetDist - s0) / span, 0f, 1f) : 0f;

            Vector3 pA = path[segIdx];
            Vector3 pB = path[(segIdx + 1) % path.Count];
            sampledPos = Vector3.Lerp(pA, pB, frac);

            Vector3 prevA = path[Math.Max(0, segIdx - 1)];
            Vector3 nextB = path[Math.Min(path.Count - 1, (segIdx + 2) % path.Count)];
            Vector3 t0 = NormalizeOrDefault(pB - prevA, pB - pA);
            Vector3 t1 = NormalizeOrDefault(nextB - pA, pB - pA);
            tangent = NormalizeOrDefault(Vector3.Lerp(t0, t1, frac), NormalizeOrDefault(pB - pA, Vector3.UnitZ));
        }

        Vector3 offset = EvalVectorInput(ctx, node, "Offset", fCtx, depth);
        Vector3 eyeLocal = sampledPos + offset;

        string lookMode = node.GetString("LookMode", "Tangent");
        Vector3 lookTargetLocal = lookMode switch
        {
            "Target" => EvalVectorInput(ctx, node, "Target", fCtx, depth),
            "Origin" => Vector3.Zero,
            _ => eyeLocal + tangent,
        };
        Vector3 dirLocal = NormalizeOrDefault(lookTargetLocal - eyeLocal, tangent);

        var outState = (eyeLocal, dirLocal);
        ctx.CameraFollowCache[node.Id] = outState;

        bool enabled = EvalBoolInput(ctx, node, "Enable", fCtx, depth);
        if (enabled && ctx.SceneContext != null)
        {
            Vector3 eyeM = ctx.UseBlenderAxis ? BlenderAxisMath.BlenderToModelLocal(eyeLocal) : eyeLocal;
            Vector3 lookM = ctx.UseBlenderAxis ? BlenderAxisMath.BlenderToModelLocal(lookTargetLocal) : lookTargetLocal;
            Vector3 eyeWorld = Vector3.Transform(eyeM, ctx.SelfModelToWorld);
            Vector3 lookWorld = Vector3.Transform(lookM, ctx.SelfModelToWorld);
            Vector3 upWorld = NormalizeOrDefault(
                Vector3.TransformNormal(Vector3.UnitY, ctx.SelfModelToWorld),
                new Vector3(0f, -1f, 0f));

            Vector3 forwardWorld = NormalizeOrDefault(lookWorld - eyeWorld, new Vector3(0f, 0f, -1f));
            if (MathF.Abs(Vector3.Dot(forwardWorld, upWorld)) > 0.99f)
            {
                upWorld = NormalizeOrDefault(
                    Vector3.TransformNormal(Vector3.UnitZ, ctx.SelfModelToWorld),
                    Vector3.UnitX);
            }

            Vector3 rightWorld = NormalizeOrDefault(Vector3.Cross(forwardWorld, upWorld), Vector3.UnitX);
            upWorld = NormalizeOrDefault(Vector3.Cross(rightWorld, forwardWorld), upWorld);

            float rollRad = EvalFloatInput(ctx, node, "Roll", fCtx, depth) * Deg2Rad;
            if (MathF.Abs(rollRad) > 1e-5f)
            {
                var rollQ = Quaternion.CreateFromAxisAngle(forwardWorld, rollRad);
                rightWorld = NormalizeOrDefault(Vector3.Transform(rightWorld, rollQ), rightWorld);
                upWorld = NormalizeOrDefault(Vector3.Transform(upWorld, rollQ), upWorld);
            }

            var invCam = new Matrix4x4(
                rightWorld.X, rightWorld.Y, rightWorld.Z, 0f,
                -upWorld.X, -upWorld.Y, -upWorld.Z, 0f,
                -forwardWorld.X, -forwardWorld.Y, -forwardWorld.Z, 0f,
                eyeWorld.X + forwardWorld.X * 1000f,
                eyeWorld.Y + forwardWorld.Y * 1000f,
                eyeWorld.Z + forwardWorld.Z * 1000f,
                1f);

            if (Matrix4x4.Invert(invCam, out var camMat))
            {
                ctx.SceneContext.CameraOverrideMatrix = camMat;
            }
        }

        return outState;
    }
}
