// Portions adapted from YMM4-ObjLoader (Copyright (c) 2025 routersys, MIT License)
// and YMM43D (Copyright (c) 2026 いるかぁぁ, MIT License).
// Static mesh + material loader for .pmx and .pmd (skips bones/morphs/physics).

using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

#nullable enable
namespace Iyahon_D3D11Renderer_Core.Model3D.Parsers;

internal static class PmxPmdParser
{
    public static ParsedModel? ParsePmx(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        string fullPath = Path.GetFullPath(filePath);
        string baseDir = Path.GetDirectoryName(fullPath) ?? string.Empty;

        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        using var br = new BinaryReader(fs);

        if (fs.Length < 36) return null;
        byte[] magic = br.ReadBytes(4);
        if (Encoding.ASCII.GetString(magic) != "PMX ") return null;

        float ver = br.ReadSingle();
        if (ver < 2.0f)
        {
            ModelLoadHelper.Log($"PMX {ver:F1} は未対応です（2.0以降対応）: {filePath}");
            return null;
        }

        byte globalCount = br.ReadByte();
        byte[] rawGlobals = br.ReadBytes(globalCount);
        Span<byte> g = stackalloc byte[8];
        rawGlobals.AsSpan(0, Math.Min(8, rawGlobals.Length)).CopyTo(g);

        Encoding enc = g[0] == 0 ? Encoding.Unicode : Encoding.UTF8;
        int addUvCount = g[1];
        int vertexIdxSize = g[2];
        int textureIdxSize = g[3];
        int materialIdxSize = g[4];
        int boneIdxSize = g[5];
        int morphIdxSize = g[6];
        int rigidBodyIdxSize = g[7];

        // 名前・コメント（日・英）4文字列をスキップ
        for (int i = 0; i < 4; i++)
        {
            int sl = br.ReadInt32();
            if (sl > 0) fs.Seek(sl, SeekOrigin.Current);
        }

        int vCount = br.ReadInt32();
        if (vCount <= 0) return null;

        var vertices = new ModelVertex[vCount];
        var skinWeights = new Rigging.VertexSkinData[vCount];
        int addUvSkipBytes = addUvCount * 16;

        for (int i = 0; i < vCount; i++)
        {
            var pos = new Vector3(br.ReadSingle(), br.ReadSingle(), -br.ReadSingle());
            var norm = new Vector3(br.ReadSingle(), br.ReadSingle(), -br.ReadSingle());
            var uv = new Vector2(br.ReadSingle(), br.ReadSingle());

            if (addUvSkipBytes > 0) fs.Seek(addUvSkipBytes, SeekOrigin.Current);

            byte weightType = br.ReadByte();
            Rigging.VertexSkinData sw = default;
            switch (weightType)
            {
                case 0: // BDEF1
                {
                    int b0 = ReadSignedIndex(br, boneIdxSize);
                    if (b0 >= 0) sw.AddWeight(b0, 1.0f);
                    break;
                }
                case 1: // BDEF2
                {
                    int b0 = ReadSignedIndex(br, boneIdxSize);
                    int b1 = ReadSignedIndex(br, boneIdxSize);
                    float w0 = br.ReadSingle();
                    if (b0 >= 0) sw.AddWeight(b0, w0);
                    if (b1 >= 0) sw.AddWeight(b1, 1.0f - w0);
                    break;
                }
                case 2: // BDEF4
                case 4: // QDEF
                {
                    int b0 = ReadSignedIndex(br, boneIdxSize);
                    int b1 = ReadSignedIndex(br, boneIdxSize);
                    int b2 = ReadSignedIndex(br, boneIdxSize);
                    int b3 = ReadSignedIndex(br, boneIdxSize);
                    float w0 = br.ReadSingle();
                    float w1 = br.ReadSingle();
                    float w2 = br.ReadSingle();
                    float w3 = br.ReadSingle();
                    if (b0 >= 0) sw.AddWeight(b0, w0);
                    if (b1 >= 0) sw.AddWeight(b1, w1);
                    if (b2 >= 0) sw.AddWeight(b2, w2);
                    if (b3 >= 0) sw.AddWeight(b3, w3);
                    break;
                }
                case 3: // SDEF (linear fallback using b0/b1/w0)
                {
                    int b0 = ReadSignedIndex(br, boneIdxSize);
                    int b1 = ReadSignedIndex(br, boneIdxSize);
                    float w0 = br.ReadSingle();
                    fs.Seek(36, SeekOrigin.Current); // C, R0, R1
                    if (b0 >= 0) sw.AddWeight(b0, w0);
                    if (b1 >= 0) sw.AddWeight(b1, 1.0f - w0);
                    break;
                }
                default:
                    fs.Seek(boneIdxSize, SeekOrigin.Current);
                    break;
            }
            sw.Normalize();
            skinWeights[i] = sw;

            br.ReadSingle(); // edgeScale

            vertices[i] = new ModelVertex
            {
                Position = pos,
                Normal = norm,
                TexCoord = uv,
                Color = Vector4.One,
            };
        }

        int iCount = br.ReadInt32();
        if (iCount < 3) return null;

        var indices = new uint[iCount];
        if (vertexIdxSize == 1)
        {
            for (int i = 0; i < iCount; i++) indices[i] = br.ReadByte();
        }
        else if (vertexIdxSize == 2)
        {
            for (int i = 0; i < iCount; i++) indices[i] = br.ReadUInt16();
        }
        else
        {
            for (int i = 0; i < iCount; i++) indices[i] = br.ReadUInt32();
        }
        // Flip triangle winding under Z-reflection (x, y, -z) to preserve outward normals
        for (int i = 0; i + 2 < iCount; i += 3)
            (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);

        int tCount = br.ReadInt32();
        var textures = new string?[Math.Max(0, tCount)];
        for (int i = 0; i < tCount; i++)
        {
            int tLen = br.ReadInt32();
            if (tLen > 0)
            {
                string rel = enc.GetString(br.ReadBytes(tLen)).Trim('\0');
                textures[i] = ModelLoadHelper.ResolveTexturePath(rel, baseDir);
            }
        }

        int mCount = br.ReadInt32();
        var parts = new List<ParsedModelPart>(Math.Max(0, mCount));
        int offset = 0;

        for (int i = 0; i < mCount; i++)
        {
            string matName = ReadPmxText(br, enc);
            string matNameEn = ReadPmxText(br, enc);
            if (string.IsNullOrEmpty(matName)) matName = matNameEn;

            var diffuse = new Vector4(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            br.ReadSingle(); br.ReadSingle(); br.ReadSingle(); // specular RGB
            float specPow = br.ReadSingle();
            br.ReadSingle(); br.ReadSingle(); br.ReadSingle(); // ambient RGB
            br.ReadByte(); // drawing flags
            fs.Seek(16 + 4, SeekOrigin.Current); // edgeColor + edgeSize

            int texIdx = ReadSignedIndex(br, textureIdxSize);
            ReadSignedIndex(br, textureIdxSize); // sphere texture index
            br.ReadByte(); // sphere mode

            byte toonFlag = br.ReadByte();
            if (toonFlag == 0)
                ReadSignedIndex(br, textureIdxSize);
            else
                br.ReadByte();

            // memo
            int memoLen = br.ReadInt32();
            if (memoLen > 0) fs.Seek(memoLen, SeekOrigin.Current);

            int faceVertCount = br.ReadInt32();
            string? texPath = (uint)texIdx < (uint)textures.Length ? textures[texIdx] : null;
            float roughness = specPow > 0f
                ? Math.Clamp(MathF.Sqrt(2f / (specPow + 2f)), 0.15f, 0.92f)
                : -1f;

            if (faceVertCount > 0 && offset + faceVertCount <= indices.Length)
            {
                parts.Add(new ParsedModelPart
                {
                    Name = matName,
                    IndexOffset = offset,
                    IndexCount = faceVertCount,
                    BaseColor = diffuse,
                    Roughness = roughness,
                    TexturePath = texPath,
                    ForceOpaque = texPath == null && diffuse.W >= 0.999f,
                });
            }
            offset += Math.Max(0, faceVertCount);
        }

        // Parse full PMX Bones section (with Append & IK data) then Morphs section
        ShapeKeys.ShapeKeyData[]? shapeKeys = null;
        Rigging.SkeletonData? skeleton = null;
        try
        {
            if (fs.Position + 4 <= fs.Length)
            {
                skeleton = ReadPmxBones(br, fs, enc, boneIdxSize, skinWeights);
            }

            if (fs.Position + 4 <= fs.Length)
            {
                shapeKeys = ReadPmxMorphs(br, fs, enc, vCount, vertexIdxSize, materialIdxSize, boneIdxSize, morphIdxSize, rigidBodyIdxSize);
            }

            if (skeleton != null && fs.Position + 4 <= fs.Length)
            {
                ReadPmxPhysics(br, fs, enc, boneIdxSize, morphIdxSize, rigidBodyIdxSize, skeleton);
            }
        }
        catch (Exception ex)
        {
            ModelLoadHelper.Log($"PMX bone/morph/physics parse skipped: {ex.Message}");
        }

        ModelLoadHelper.CalculateBounds(vertices, out var bMin, out var bMax, out var center, out float scale);
        return new ParsedModel
        {
            Vertices = vertices,
            Indices = indices,
            Parts = parts,
            BoundsMin = bMin,
            BoundsMax = bMax,
            ModelCenter = center,
            ModelScale = scale,
            ShapeKeys = shapeKeys is { Length: > 0 } ? shapeKeys : null,
            Skeleton = skeleton,
        };
    }

    private static Rigging.SkeletonData? ReadPmxBones(
        BinaryReader br,
        Stream fs,
        Encoding enc,
        int boneIdxSize,
        Rigging.VertexSkinData[] skinWeights)
    {
        int boneCount = br.ReadInt32();
        if (boneCount <= 0) return null;

        var bones = new Rigging.SkeletonBone[boneCount];
        var worldPos = new Vector3[boneCount];

        for (int bi = 0; bi < boneCount && fs.Position < fs.Length; bi++)
        {
            string name = ReadPmxText(br, enc);
            string nameEn = ReadPmxText(br, enc);
            var pos = new Vector3(br.ReadSingle(), br.ReadSingle(), -br.ReadSingle());
            int parentIdx = ReadSignedIndex(br, boneIdxSize);
            int layer = br.ReadInt32();
            ushort flags = br.ReadUInt16();

            int tailBoneIdx = -1;
            bool hasExplicitTail = false;
            Vector3 tailOffset = Vector3.Zero;
            if ((flags & 0x0001) != 0)
            {
                tailBoneIdx = ReadSignedIndex(br, boneIdxSize);
            }
            else
            {
                hasExplicitTail = true;
                tailOffset = new Vector3(br.ReadSingle(), br.ReadSingle(), -br.ReadSingle());
            }

            bool appendRot = (flags & 0x0100) != 0;
            bool appendTrans = (flags & 0x0200) != 0;
            int appendParentIdx = -1;
            float appendRatio = 0f;
            if (appendRot || appendTrans)
            {
                appendParentIdx = ReadSignedIndex(br, boneIdxSize);
                appendRatio = br.ReadSingle();
            }

            if ((flags & 0x0400) != 0)
                fs.Seek(12, SeekOrigin.Current); // fixed axis
            if ((flags & 0x0800) != 0)
                fs.Seek(24, SeekOrigin.Current); // local axis X, Z
            if ((flags & 0x2000) != 0)
                fs.Seek(4, SeekOrigin.Current); // external parent key

            Rigging.PmxIkData? ikData = null;
            if ((flags & 0x0020) != 0)
            {
                int targetIdx = ReadSignedIndex(br, boneIdxSize);
                int loopCount = br.ReadInt32();
                float limitAngle = br.ReadSingle();
                int linkCount = br.ReadInt32();
                var links = new Rigging.PmxIkLink[Math.Max(0, linkCount)];
                for (int li = 0; li < linkCount; li++)
                {
                    int linkBone = ReadSignedIndex(br, boneIdxSize);
                    byte hasLimit = br.ReadByte();
                    Vector3 minLim = Vector3.Zero, maxLim = Vector3.Zero;
                    if (hasLimit != 0)
                    {
                        var rawMin = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                        var rawMax = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                        minLim = new Vector3(-rawMax.X, -rawMax.Y, rawMin.Z);
                        maxLim = new Vector3(-rawMin.X, -rawMin.Y, rawMax.Z);
                    }
                    links[li] = new Rigging.PmxIkLink
                    {
                        BoneIndex = linkBone,
                        HasLimits = hasLimit != 0,
                        LimitMinRad = minLim,
                        LimitMaxRad = maxLim,
                    };
                }
                ikData = new Rigging.PmxIkData
                {
                    TargetBoneIndex = targetIdx,
                    LoopCount = loopCount,
                    LimitAngleRad = limitAngle,
                    Links = links,
                };
            }

            worldPos[bi] = pos;
            bones[bi] = new Rigging.SkeletonBone
            {
                Index = bi,
                Name = string.IsNullOrEmpty(name) ? nameEn : name,
                EnglishName = nameEn,
                ParentIndex = parentIdx >= 0 && parentIdx < boneCount && parentIdx != bi ? parentIdx : -1,
                Layer = layer,
                IsRotatable = (flags & 0x0002) != 0,
                IsMovable = (flags & 0x0004) != 0,
                IsVisible = (flags & 0x0008) != 0,
                IsIk = (flags & 0x0020) != 0,
                TailBoneIndex = tailBoneIdx,
                HasExplicitTailOffset = hasExplicitTail,
                ExplicitTailOffset = tailOffset,
                AppendParentIndex = appendParentIdx,
                AppendRatio = appendRatio,
                AppendRotation = appendRot,
                AppendTranslation = appendTrans,
                IkData = ikData,
                InverseBindMatrix = Matrix4x4.CreateTranslation(-pos),
            };
        }

        for (int bi = 0; bi < boneCount; bi++)
        {
            var b = bones[bi];
            if (b == null) continue;
            b.BindLocalPosition = b.ParentIndex >= 0
                ? worldPos[bi] - worldPos[b.ParentIndex]
                : worldPos[bi];
            b.BindLocalRotation = Quaternion.Identity;
            b.BindLocalScale = Vector3.One;
        }

        var skel = new Rigging.SkeletonData
        {
            Bones = bones,
            VertexWeights = skinWeights,
            IsRightHandedSource = false,
        };
        skel.FinalizeSkeleton();
        return skel;
    }

    public static ParsedModel? ParsePmd(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        string fullPath = Path.GetFullPath(filePath);
        string baseDir = Path.GetDirectoryName(fullPath) ?? string.Empty;

        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
        Encoding sjis;
        try { sjis = Encoding.GetEncoding(932); }
        catch { sjis = Encoding.UTF8; }

        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        using var br = new BinaryReader(fs);

        if (fs.Length < 283) return null;
        if (Encoding.ASCII.GetString(br.ReadBytes(3)) != "Pmd") return null;

        br.ReadSingle(); // version
        fs.Seek(20 + 256, SeekOrigin.Current); // name + comment

        int vCount = br.ReadInt32();
        if (vCount <= 0) return null;

        var vertices = new ModelVertex[vCount];
        for (int i = 0; i < vCount; i++)
        {
            var pos = new Vector3(br.ReadSingle(), br.ReadSingle(), -br.ReadSingle());
            var norm = new Vector3(br.ReadSingle(), br.ReadSingle(), -br.ReadSingle());
            var uv = new Vector2(br.ReadSingle(), br.ReadSingle());
            fs.Seek(6, SeekOrigin.Current); // bone0, bone1, weight, edge

            vertices[i] = new ModelVertex
            {
                Position = pos,
                Normal = norm,
                TexCoord = uv,
                Color = Vector4.One,
            };
        }

        int iCount = br.ReadInt32();
        if (iCount < 3) return null;

        var indices = new uint[iCount];
        for (int i = 0; i < iCount; i++)
        {
            indices[i] = br.ReadUInt16();
        }
        // Flip triangle winding under Z-reflection (x, y, -z) to preserve outward normals
        for (int i = 0; i + 2 < iCount; i += 3)
            (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);

        int mCount = br.ReadInt32();
        var parts = new List<ParsedModelPart>(Math.Max(0, mCount));
        int offset = 0;

        for (int i = 0; i < mCount; i++)
        {
            var diffuse = new Vector4(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            float specPow = br.ReadSingle();
            br.ReadSingle(); br.ReadSingle(); br.ReadSingle(); // spec
            br.ReadSingle(); br.ReadSingle(); br.ReadSingle(); // amb
            br.ReadByte(); // toon
            br.ReadByte(); // edge
            int faceCount = br.ReadInt32();

            byte[] texBuf = br.ReadBytes(20);
            int zeroIdx = Array.IndexOf(texBuf, (byte)0);
            string texRaw = sjis.GetString(texBuf, 0, zeroIdx >= 0 ? zeroIdx : texBuf.Length).Trim();
            int starIdx = texRaw.IndexOf('*');
            if (starIdx >= 0) texRaw = texRaw.Substring(0, starIdx);

            string? texPath = ModelLoadHelper.ResolveTexturePath(texRaw, baseDir);
            float roughness = specPow > 0f
                ? Math.Clamp(MathF.Sqrt(2f / (specPow + 2f)), 0.15f, 0.92f)
                : -1f;

            if (faceCount > 0 && offset + faceCount <= indices.Length)
            {
                parts.Add(new ParsedModelPart
                {
                    Name = $"Mat_{i}",
                    IndexOffset = offset,
                    IndexCount = faceCount,
                    BaseColor = diffuse,
                    Roughness = roughness,
                    TexturePath = texPath,
                    ForceOpaque = texPath == null && diffuse.W >= 0.999f,
                });
            }
            offset += Math.Max(0, faceCount);
        }

        ModelLoadHelper.CalculateBounds(vertices, out var bMin, out var bMax, out var center, out float scale);
        return new ParsedModel
        {
            Vertices = vertices,
            Indices = indices,
            Parts = parts,
            BoundsMin = bMin,
            BoundsMax = bMax,
            ModelCenter = center,
            ModelScale = scale,
        };
    }

    private static void SkipPmxText(BinaryReader br)
    {
        int len = br.ReadInt32();
        if (len > 0) br.BaseStream.Seek(len, SeekOrigin.Current);
    }

    private static int ReadUnsignedIndex(BinaryReader br, int size) => size switch
    {
        1 => br.ReadByte(),
        2 => br.ReadUInt16(),
        4 => br.ReadInt32(),
        _ => -1,
    };

    private sealed class RawPmxMorph
    {
        public string Name = string.Empty;
        public byte Panel;
        public byte Type;
        public List<(int Index, Vector3 Offset)>? VertexOffsets;
        public List<(int MorphIdx, float Weight)>? GroupRefs;
    }

    private static ShapeKeys.ShapeKeyData[]? ReadPmxMorphs(
        BinaryReader br,
        FileStream fs,
        Encoding enc,
        int vCount,
        int vertexIdxSize,
        int materialIdxSize,
        int boneIdxSize,
        int morphIdxSize,
        int rigidBodyIdxSize)
    {
        int morphCount = br.ReadInt32();
        if (morphCount <= 0 || morphCount > 20000) return null;

        var raw = new List<RawPmxMorph>(morphCount);
        for (int mi = 0; mi < morphCount && fs.Position < fs.Length; mi++)
        {
            string name = ReadPmxText(br, enc);
            string nameEn = ReadPmxText(br, enc);
            if (string.IsNullOrEmpty(name)) name = nameEn;

            byte panel = br.ReadByte();
            byte morphType = br.ReadByte();
            int offsetCount = br.ReadInt32();
            if (offsetCount < 0) break;

            var rm = new RawPmxMorph { Name = name, Panel = panel, Type = morphType };
            if (morphType == 1) // Vertex morph
            {
                rm.VertexOffsets = new List<(int, Vector3)>(Math.Min(offsetCount, vCount));
                for (int oi = 0; oi < offsetCount; oi++)
                {
                    int vi = ReadUnsignedIndex(br, vertexIdxSize);
                    var off = new Vector3(br.ReadSingle(), br.ReadSingle(), -br.ReadSingle());
                    if ((uint)vi < (uint)vCount && off.LengthSquared() > 1e-10f)
                        rm.VertexOffsets.Add((vi, off));
                }
            }
            else if (morphType == 0) // Group morph
            {
                rm.GroupRefs = new List<(int, float)>(offsetCount);
                for (int oi = 0; oi < offsetCount; oi++)
                {
                    int subIdx = ReadSignedIndex(br, morphIdxSize);
                    float wt = br.ReadSingle();
                    if (subIdx >= 0 && MathF.Abs(wt) > 1e-5f)
                        rm.GroupRefs.Add((subIdx, wt));
                }
            }
            else
            {
                int skipBytes = morphType switch
                {
                    2 => boneIdxSize + 28,          // Bone
                    3 or 4 or 5 or 6 or 7 => vertexIdxSize + 16, // UV / AddUV
                    8 => materialIdxSize + 113,     // Material
                    9 => morphIdxSize + 4,          // Flip (PMX 2.1)
                    10 => rigidBodyIdxSize + 25,    // Impulse (PMX 2.1)
                    _ => 0,
                };
                if (skipBytes <= 0) break;
                fs.Seek((long)offsetCount * skipBytes, SeekOrigin.Current);
            }
            raw.Add(rm);
        }

        // Resolve vertex + recursive group morphs into ShapeKeyData[]
        var result = new List<ShapeKeys.ShapeKeyData>();
        var scratch = new Dictionary<int, Vector3>();

        void AccumMorph(int idx, float scale, int depth)
        {
            if (depth > 8 || (uint)idx >= (uint)raw.Count) return;
            var rm = raw[idx];
            if (rm.Type == 1 && rm.VertexOffsets != null)
            {
                for (int i = 0; i < rm.VertexOffsets.Count; i++)
                {
                    var (vi, off) = rm.VertexOffsets[i];
                    Vector3 d = off * scale;
                    if (scratch.TryGetValue(vi, out var cur))
                        scratch[vi] = cur + d;
                    else
                        scratch[vi] = d;
                }
            }
            else if (rm.Type == 0 && rm.GroupRefs != null)
            {
                for (int i = 0; i < rm.GroupRefs.Count; i++)
                {
                    var (subIdx, wt) = rm.GroupRefs[i];
                    if (subIdx != idx)
                        AccumMorph(subIdx, scale * wt, depth + 1);
                }
            }
        }

        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < raw.Count; i++)
        {
            var rm = raw[i];
            if (rm.Type != 0 && rm.Type != 1) continue;
            if (string.IsNullOrWhiteSpace(rm.Name)) continue;

            scratch.Clear();
            AccumMorph(i, 1f, 0);
            if (scratch.Count == 0) continue;

            string keyName = rm.Name;
            if (!usedNames.Add(keyName))
            {
                int suffix = 2;
                while (!usedNames.Add($"{rm.Name}_{suffix}")) suffix++;
                keyName = $"{rm.Name}_{suffix}";
            }

            var vIdx = new int[scratch.Count];
            var pDel = new Vector3[scratch.Count];
            int k = 0;
            foreach (var kv in scratch)
            {
                vIdx[k] = kv.Key;
                pDel[k] = kv.Value;
                k++;
            }

            result.Add(new ShapeKeys.ShapeKeyData
            {
                Name = keyName,
                Category = ShapeKeys.ShapeKeyData.Classify(rm.Name, rm.Panel),
                IsCustom = false,
                SourceVertexCount = vCount,
                VertexIndices = vIdx,
                PositionDeltas = pDel,
                NormalDeltas = null,
            });
        }

        return result.Count > 0 ? result.ToArray() : null;
    }

    private sealed class RawPmxRigidBody
    {
        public string Name = string.Empty;
        public int BoneIndex;
        public byte Group;
        public ushort CollisionMask;
        public byte Shape;
        public Vector3 Size;
        public float Mass;
        public float LinDamp;
        public float AngDamp;
        public byte Mode;
    }

    private sealed class RawPmxJoint
    {
        public int RbA;
        public int RbB;
        public Vector3 RotMin;
        public Vector3 RotMax;
        public Vector3 SpringRot;
    }

    private static void ReadPmxPhysics(
        BinaryReader br,
        FileStream fs,
        Encoding enc,
        int boneIdxSize,
        int morphIdxSize,
        int rigidBodyIdxSize,
        Rigging.SkeletonData skeleton)
    {
        // 1. Skip Display Frames section
        if (fs.Position + 4 > fs.Length) return;
        int frameCount = br.ReadInt32();
        if (frameCount < 0 || frameCount > 10000) return;

        for (int fi = 0; fi < frameCount && fs.Position < fs.Length; fi++)
        {
            SkipPmxText(br);
            SkipPmxText(br);
            if (fs.Position + 5 > fs.Length) return;
            br.ReadByte(); // special flag
            int elemCount = br.ReadInt32();
            if (elemCount < 0 || elemCount > 100000) return;
            for (int ei = 0; ei < elemCount && fs.Position < fs.Length; ei++)
            {
                byte kind = br.ReadByte();
                int skip = kind == 0 ? boneIdxSize : morphIdxSize;
                if (skip > 0) fs.Seek(skip, SeekOrigin.Current);
            }
        }

        // 2. Read Rigid Bodies section
        if (fs.Position + 4 > fs.Length) return;
        int bodyCount = br.ReadInt32();
        if (bodyCount <= 0 || bodyCount > 20000) return;

        int boneCount = skeleton.Bones.Length;
        float modelH = Rigging.SpringBone.SpringBoneBuilder.ComputeSkeletonHeight(skeleton);
        float mScale = modelH / 1.5f;

        var rawBodies = new List<RawPmxRigidBody>(bodyCount);
        var colliders = new List<Rigging.SpringBone.SpringCollider>();

        for (int ri = 0; ri < bodyCount && fs.Position < fs.Length; ri++)
        {
            string rbName = ReadPmxText(br, enc);
            SkipPmxText(br);
            if (fs.Position + boneIdxSize + 1 + 2 + 1 + 12 + 12 + 12 + 20 + 1 > fs.Length)
                break;

            int boneIdx = ReadSignedIndex(br, boneIdxSize);
            byte group = br.ReadByte();
            ushort collisionMask = br.ReadUInt16();
            byte shape = br.ReadByte();
            var size = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            var pos = new Vector3(br.ReadSingle(), br.ReadSingle(), -br.ReadSingle());
            var rot = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            float mass = br.ReadSingle();
            float linDamp = br.ReadSingle();
            float angDamp = br.ReadSingle();
            br.ReadSingle(); // restitution
            br.ReadSingle(); // friction
            byte mode = br.ReadByte();

            rawBodies.Add(new RawPmxRigidBody
            {
                Name = rbName,
                BoneIndex = boneIdx,
                Group = group,
                CollisionMask = collisionMask,
                Shape = shape,
                Size = size,
                Mass = MathF.Max(0.01f, mass),
                LinDamp = Math.Clamp(linDamp, 0.0f, 1.0f),
                AngDamp = Math.Clamp(angDamp, 0.0f, 1.0f),
                Mode = mode,
            });

            bool isDynBreastCollider = false;
            if (mode != 0 && (uint)boneIdx < (uint)boneCount && (shape == 0 || shape == 2) && size.X >= 0.03f * mScale)
            {
                string rbLabel = $"{rbName} {skeleton.Bones[boneIdx].Name}";
                string rbLow = rbLabel.ToLowerInvariant();
                bool hasBreastKw = rbLow.Contains("胸", StringComparison.Ordinal) ||
                                   rbLow.Contains("乳", StringComparison.Ordinal) ||
                                   rbLow.Contains("breast", StringComparison.Ordinal) ||
                                   rbLow.Contains("bust", StringComparison.Ordinal);
                bool isExcluded = rbLow.Contains("錘", StringComparison.Ordinal) ||
                                  rbLow.Contains("補", StringComparison.Ordinal) ||
                                  rbLow.Contains("ダミー", StringComparison.Ordinal) ||
                                  rbLow.Contains("chest", StringComparison.Ordinal);
                isDynBreastCollider = hasBreastKw && !isExcluded;
            }

            if ((mode == 0 || isDynBreastCollider) && (uint)boneIdx < (uint)boneCount) // Static collider or dynamic breast collider
            {
                Vector3 boneRestPos = skeleton.Bones[boneIdx].RestWorldPosition;
                Vector3 offset = pos - boneRestPos;
                if (shape == 0 && size.X > 1e-4f) // Sphere
                {
                    colliders.Add(new Rigging.SpringBone.SpringCollider(boneIdx, offset, size.X, Vector3.Zero, false, group));
                }
                else if (shape == 1) // Box -> approximate sphere
                {
                    float r = (size.X + size.Y + size.Z) / 3f;
                    if (r > 1e-4f)
                        colliders.Add(new Rigging.SpringBone.SpringCollider(boneIdx, offset, r, Vector3.Zero, false, group));
                }
                else if (shape == 2 && size.X > 1e-4f) // Capsule
                {
                    var rotM = Matrix4x4.CreateFromYawPitchRoll(rot.Y, rot.X, rot.Z);
                    Vector3 up = Vector3.TransformNormal(Vector3.UnitY, rotM);
                    Vector3 half = new Vector3(up.X, up.Y, -up.Z) * (MathF.Max(0f, size.Y) * 0.5f);
                    colliders.Add(new Rigging.SpringBone.SpringCollider(boneIdx, offset - half, size.X, offset + half, true, group));
                }
            }
        }

        // 3. Read Joints section to obtain real creator-authored stiffness & angular limits per rigid body
        var primaryJointByRbB = new Dictionary<int, RawPmxJoint>();
        if (fs.Position + 4 <= fs.Length)
        {
            int jointCount = br.ReadInt32();
            if (jointCount > 0 && jointCount <= 50000)
            {
                bool IsAncestorBone(int ancBone, int descBone)
                {
                    if ((uint)ancBone >= (uint)boneCount || (uint)descBone >= (uint)boneCount) return false;
                    int cur = skeleton.Bones[descBone].ParentIndex;
                    int guard = 0;
                    while (cur >= 0 && cur < boneCount && guard++ < 64)
                    {
                        if (cur == ancBone) return true;
                        cur = skeleton.Bones[cur].ParentIndex;
                    }
                    return false;
                }

                int jPayloadBytes = 1 + rigidBodyIdxSize * 2 + 24 + 72;
                for (int ji = 0; ji < jointCount && fs.Position < fs.Length; ji++)
                {
                    SkipPmxText(br);
                    SkipPmxText(br);
                    if (fs.Position + jPayloadBytes > fs.Length) break;

                    br.ReadByte(); // joint type
                    int rbA = ReadSignedIndex(br, rigidBodyIdxSize);
                    int rbB = ReadSignedIndex(br, rigidBodyIdxSize);
                    fs.Seek(24, SeekOrigin.Current); // pos + rot
                    fs.Seek(24, SeekOrigin.Current); // transMin + transMax
                    var rotMin = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    var rotMax = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    fs.Seek(12, SeekOrigin.Current); // springTrans
                    var springRot = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

                    if ((uint)rbB >= (uint)rawBodies.Count) continue;
                    var j = new RawPmxJoint
                    {
                        RbA = rbA,
                        RbB = rbB,
                        RotMin = rotMin,
                        RotMax = rotMax,
                        SpringRot = springRot,
                    };

                    if (!primaryJointByRbB.TryGetValue(rbB, out var existing))
                    {
                        primaryJointByRbB[rbB] = j;
                    }
                    else
                    {
                        int boneB = rawBodies[rbB].BoneIndex;
                        bool oldIsAnc = (uint)existing.RbA < (uint)rawBodies.Count && IsAncestorBone(rawBodies[existing.RbA].BoneIndex, boneB);
                        bool newIsAnc = (uint)rbA < (uint)rawBodies.Count && IsAncestorBone(rawBodies[rbA].BoneIndex, boneB);
                        if (!oldIsAnc && newIsAnc)
                            primaryJointByRbB[rbB] = j;
                    }
                }
            }
        }

        // 4. Filter dynamic bodies (skip core bones & locked 錘/補/ダミー helper anchors) & extract per-joint physics
        var dynamicMap = new Dictionary<int, (RawPmxRigidBody Rb, RawPmxJoint? Joint, float HitRadius)>();
        for (int ri = 0; ri < rawBodies.Count; ri++)
        {
            var rb = rawBodies[ri];
            if (rb.Mode == 0 || (uint)rb.BoneIndex >= (uint)boneCount) continue;

            var bone = skeleton.Bones[rb.BoneIndex];
            if (Rigging.SpringBone.SpringBoneBuilder.IsCoreBodyHumanoid(bone.HumanoidId))
                continue;

            string nm = rb.Name ?? string.Empty;
            string bnm = bone.Name ?? string.Empty;
            if (nm.Contains("錘", StringComparison.Ordinal) ||
                nm.Contains("補", StringComparison.Ordinal) ||
                nm.Contains("ダミー", StringComparison.Ordinal) ||
                bnm.Contains("錘", StringComparison.Ordinal) ||
                bnm.Contains("補", StringComparison.Ordinal))
            {
                continue;
            }

            primaryJointByRbB.TryGetValue(ri, out var pj);
            if (pj != null)
            {
                float maxRange = MathF.Max(
                    MathF.Max(MathF.Abs(pj.RotMax.X - pj.RotMin.X), MathF.Abs(pj.RotMax.Y - pj.RotMin.Y)),
                    MathF.Abs(pj.RotMax.Z - pj.RotMin.Z));
                bool validRange = pj.RotMin.X <= pj.RotMax.X && pj.RotMin.Y <= pj.RotMax.Y && pj.RotMin.Z <= pj.RotMax.Z;
                if (validRange && maxRange < 0.009f && pj.SpringRot.Length() > 500f)
                    continue;
            }

            float hitR = rb.Shape == 2
                ? rb.Size.X
                : (rb.Shape == 1
                    ? MathF.Max(MathF.Min(rb.Size.X, MathF.Min(rb.Size.Y, rb.Size.Z)), 0.015f * mScale)
                    : MathF.Max(rb.Size.X, 0.015f * mScale));
            if (!dynamicMap.ContainsKey(rb.BoneIndex))
            {
                dynamicMap[rb.BoneIndex] = (rb, pj, MathF.Max(0.005f * mScale, hitR * 0.65f));
            }
        }

        var colArr = colliders.ToArray();
        skeleton.SpringColliders = colArr;
        if (dynamicMap.Count == 0) return;

        // Build direct children lists for grouping connected dynamic chains
        var children = new List<int>?[boneCount];
        for (int i = 0; i < boneCount; i++)
        {
            int p = skeleton.Bones[i].ParentIndex;
            if (p >= 0 && p < boneCount)
                (children[p] ??= new List<int>(2)).Add(i);
        }

        // Exclude multi-strand branching hub bones (e.g. Bn_l_hairBH_001 with 38 descendants across multiple strands)
        var dynSubtreeSize = new Dictionary<int, int>(dynamicMap.Count);
        int ComputeDynSubtree(int bi)
        {
            if (dynSubtreeSize.TryGetValue(bi, out int cached)) return cached;
            int total = 1;
            var kids = children[bi];
            if (kids != null)
            {
                for (int k = 0; k < kids.Count; k++)
                {
                    int ci = kids[k];
                    if (dynamicMap.ContainsKey(ci))
                        total += ComputeDynSubtree(ci);
                }
            }
            dynSubtreeSize[bi] = total;
            return total;
        }
        var hubBones = new List<int>();
        foreach (var kv in dynamicMap)
        {
            int bi = kv.Key;
            var kids = children[bi];
            if (kids == null) continue;
            int dynKids = 0;
            int bigDynKids = 0;
            for (int k = 0; k < kids.Count; k++)
            {
                int ci = kids[k];
                if (!dynamicMap.ContainsKey(ci)) continue;
                dynKids++;
                if (ComputeDynSubtree(ci) >= 3)
                    bigDynKids++;
            }
            if (dynKids >= 3 || (dynKids >= 2 && bigDynKids >= 2))
                hubBones.Add(bi);
        }
        var hubAncestors = new HashSet<int>();
        for (int i = 0; i < hubBones.Count; i++)
        {
            int p = skeleton.Bones[hubBones[i]].ParentIndex;
            int guard = 0;
            while (p >= 0 && p < boneCount && dynamicMap.ContainsKey(p) && guard++ < 16)
            {
                hubAncestors.Add(p);
                p = skeleton.Bones[p].ParentIndex;
            }
        }
        for (int i = 0; i < hubBones.Count; i++)
            dynamicMap.Remove(hubBones[i]);

        var chains = new List<Rigging.SpringBone.SpringChain>();
        var visited = new HashSet<int>();
        var pendingRoots = new Queue<int>();
        const float Deg2Rad = MathF.PI / 180f;

        foreach (var kv in dynamicMap)
        {
            int rootIdx = kv.Key;
            int p = skeleton.Bones[rootIdx].ParentIndex;
            if (p < 0 || !dynamicMap.ContainsKey(p))
                pendingRoots.Enqueue(rootIdx);
        }

        while (pendingRoots.Count > 0)
        {
            int rootIdx = pendingRoots.Dequeue();
            if (!visited.Add(rootIdx)) continue;

            var joints = new List<Rigging.SpringBone.SpringJoint>(8);
            bool chainIsHair = false;
            bool chainIsSkirt = false;
            int curBi = rootIdx;

            while (curBi >= 0)
            {
                int bi = curBi;
                curBi = -1;
                var reach = Rigging.SpringBone.SpringBoneBuilder.ComputeJointReach(skeleton, bi);
                if (reach != null && dynamicMap.TryGetValue(bi, out var info))
                {
                    var rb = info.Rb;
                    var pj = info.Joint;
                    string lbl = $"{rb.Name} {skeleton.Bones[bi].Name}".ToLowerInvariant();

                    bool hasLimits = false;
                    Vector3 limMinRh = Vector3.Zero;
                    Vector3 limMaxRh = Vector3.Zero;
                    float spRMag = 0f;
                    float maxSwingRad = 35f * Deg2Rad;

                    if (pj != null)
                    {
                        spRMag = MathF.Max(MathF.Max(MathF.Abs(pj.SpringRot.X), MathF.Abs(pj.SpringRot.Y)), MathF.Abs(pj.SpringRot.Z));
                        bool validLim =
                            float.IsFinite(pj.RotMin.X) && float.IsFinite(pj.RotMax.X) &&
                            float.IsFinite(pj.RotMin.Y) && float.IsFinite(pj.RotMax.Y) &&
                            float.IsFinite(pj.RotMin.Z) && float.IsFinite(pj.RotMax.Z) &&
                            pj.RotMin.X <= pj.RotMax.X && pj.RotMin.Y <= pj.RotMax.Y && pj.RotMin.Z <= pj.RotMax.Z;
                        if (validLim)
                        {
                            hasLimits = true;
                            // PMX joint Euler conversion to RH (+X=L, +Y=Up, +Z=Fwd): keep X/Y sign, negate Z
                            limMinRh = new Vector3(pj.RotMin.X, pj.RotMin.Y, -pj.RotMax.Z);
                            limMaxRh = new Vector3(pj.RotMax.X, pj.RotMax.Y, -pj.RotMin.Z);
                            float maxAbsLim = MathF.Max(
                                MathF.Max(MathF.Max(MathF.Abs(limMinRh.X), MathF.Abs(limMaxRh.X)),
                                          MathF.Max(MathF.Abs(limMinRh.Y), MathF.Abs(limMaxRh.Y))),
                                MathF.Max(MathF.Abs(limMinRh.Z), MathF.Abs(limMaxRh.Z)));
                            maxSwingRad = Math.Clamp(maxAbsLim, 3f * Deg2Rad, 65f * Deg2Rad);
                        }
                    }

                    bool isHair = lbl.Contains("hair", StringComparison.Ordinal) ||
                                  lbl.Contains("髪", StringComparison.Ordinal) ||
                                  lbl.Contains("前髪", StringComparison.Ordinal) ||
                                  lbl.Contains("後髪", StringComparison.Ordinal) ||
                                  lbl.Contains("横髪", StringComparison.Ordinal) ||
                                  lbl.Contains("ツインテ", StringComparison.Ordinal) ||
                                  lbl.Contains("ポニテ", StringComparison.Ordinal) ||
                                  lbl.Contains("アホ毛", StringComparison.Ordinal) ||
                                  lbl.Contains("braid", StringComparison.Ordinal) ||
                                  lbl.Contains("bang", StringComparison.Ordinal) ||
                                  lbl.Contains("toufa", StringComparison.Ordinal);
                    bool isSkirt = lbl.Contains("スカート", StringComparison.Ordinal) ||
                                   lbl.Contains("qun", StringComparison.Ordinal) ||
                                   lbl.Contains("裙", StringComparison.Ordinal) ||
                                   lbl.Contains("skirt", StringComparison.Ordinal);
                    bool isBreast = lbl.Contains("胸", StringComparison.Ordinal) ||
                                    lbl.Contains("乳", StringComparison.Ordinal) ||
                                    lbl.Contains("breast", StringComparison.Ordinal) ||
                                    lbl.Contains("bust", StringComparison.Ordinal) ||
                                    (!isHair && !isSkirt && spRMag >= 40f && maxSwingRad <= 22f * Deg2Rad);
                    bool isChestCloth = !isBreast && !isHair && lbl.Contains("chest", StringComparison.Ordinal);

                    float stiff;
                    float drag;
                    float grav;
                    float windSens;
                    float worldInertia = 0.30f;
                    float maxGlobalRad = 60f * Deg2Rad;

                    if (joints.Count == 0)
                    {
                        chainIsHair = isHair;
                        chainIsSkirt = isSkirt;
                    }

                    if (isHair)
                    {
                        stiff = spRMag > 0.5f
                            ? Math.Clamp(1.30f + MathF.Log10(1f + spRMag) * 0.85f, 1.30f, 3.0f)
                            : 1.45f;
                        drag = Math.Clamp(0.50f + rb.LinDamp * 0.18f + rb.AngDamp * 0.04f, 0.50f, 0.72f);
                        grav = 0.20f;
                        windSens = 0.24f;
                        maxSwingRad = Math.Clamp(MathF.Max(maxSwingRad, 18f * Deg2Rad), 18f * Deg2Rad, 28f * Deg2Rad);
                        hasLimits = false;
                        worldInertia = 0.24f;
                        maxGlobalRad = 48f * Deg2Rad;
                        if (hubAncestors.Contains(bi) || (joints.Count == 0 && rb.LinDamp >= 0.85f))
                        {
                            // Keep hub-ancestor & scalp root joints calm so multi-strand hair trees never swing rigidly at the root
                            stiff = MathF.Max(stiff * 1.45f, 2.8f);
                            drag = MathF.Max(drag, 0.72f);
                            maxSwingRad = MathF.Min(maxSwingRad, 10f * Deg2Rad);
                            maxGlobalRad = 16f * Deg2Rad;
                            worldInertia = 0.08f;
                            windSens *= 0.35f;
                        }
                        else if (joints.Count == 0)
                        {
                            stiff *= 1.35f;
                            maxSwingRad *= 0.75f;
                        }
                    }
                    else if (isSkirt)
                    {
                        stiff = spRMag > 0.5f
                            ? Math.Clamp(0.55f + MathF.Log10(1f + spRMag) * 1.2f, 0.55f, 4.0f)
                            : 0.55f;
                        drag = Math.Clamp(0.16f + rb.LinDamp * 0.20f + rb.AngDamp * 0.06f, 0.16f, 0.42f);
                        grav = 0.18f;
                        windSens = 0.65f;
                        worldInertia = 0.50f;
                        maxGlobalRad = 85f * Deg2Rad;
                    }
                    else if (isBreast)
                    {
                        stiff = spRMag > 0.5f
                            ? Math.Clamp(1.0f + MathF.Log10(1f + spRMag) * 2.2f, 4.5f, 8.0f)
                            : 4.5f;
                        drag = Math.Clamp(0.55f + rb.LinDamp * 0.18f, 0.55f, 0.78f);
                        grav = 0.06f;
                        windSens = 0.08f;
                        maxSwingRad = MathF.Min(maxSwingRad, 16f * Deg2Rad);
                        worldInertia = 0.22f;
                        maxGlobalRad = 22f * Deg2Rad;
                    }
                    else if (isChestCloth)
                    {
                        stiff = spRMag > 0.5f
                            ? Math.Clamp(1.0f + MathF.Log10(1f + spRMag) * 2.2f, 5.5f, 8.5f)
                            : 5.5f;
                        drag = Math.Clamp(0.55f + rb.LinDamp * 0.23f, 0.55f, 0.78f);
                        grav = 0.06f;
                        windSens = 0.04f;
                        worldInertia = 0.22f;
                        maxGlobalRad = 22f * Deg2Rad;
                    }
                    else
                    {
                        stiff = spRMag > 0.5f
                            ? Math.Clamp(0.85f + MathF.Log10(1f + spRMag) * 1.3f, 0.85f, 5.5f)
                            : 0.95f;
                        drag = Math.Clamp(0.32f + rb.LinDamp * 0.18f + rb.AngDamp * 0.06f, 0.32f, 0.56f);
                        grav = 0.16f;
                        windSens = spRMag >= 20f ? 0.20f : (rb.LinDamp < 0.3f ? 0.55f : 0.42f);
                        worldInertia = 0.25f;
                        maxGlobalRad = 45f * Deg2Rad;
                    }

                    ushort effMask = isSkirt
                        ? (ushort)(rb.CollisionMask | 0x0003)
                        : (isHair ? (ushort)(rb.CollisionMask | 0x0001) : rb.CollisionMask);

                    joints.Add(new Rigging.SpringBone.SpringJoint(
                        bi,
                        reach.Value.LocalAxis,
                        reach.Value.Length,
                        stiff,
                        drag,
                        new Vector3(0f, -1f, 0f),
                        grav,
                        info.HitRadius,
                        0f,
                        effMask,
                        maxSwingRad,
                        windSens,
                        hasLimits,
                        limMinRh,
                        limMaxRh,
                        worldInertia,
                        maxGlobalRad));
                }

                var kids = children[bi];
                if (kids == null) continue;
                int firstDynKid = -1;
                for (int k = 0; k < kids.Count; k++)
                {
                    int ci = kids[k];
                    if (!dynamicMap.ContainsKey(ci)) continue;
                    if (firstDynKid < 0)
                    {
                        if (visited.Add(ci))
                            firstDynKid = ci;
                    }
                    else
                    {
                        pendingRoots.Enqueue(ci);
                    }
                }
                curBi = firstDynKid;
            }

            if (joints.Count > 0)
            {
                if (joints.Count >= 4 && !chainIsSkirt)
                {
                    // Normalize cumulative arc, world inertia, and global tilt across true linear strand length
                    int nJoints = joints.Count;
                    float totalArcRad = chainIsHair
                        ? Math.Clamp(48f + nJoints * 4.5f, 48f, 88f) * Deg2Rad
                        : Math.Clamp(45f + nJoints * 4f, 45f, 75f) * Deg2Rad;
                    for (int ji = 0; ji < nJoints; ji++)
                    {
                        var j = joints[ji];
                        float frac = ji / (float)(nJoints - 1);
                        float taper = 0.78f + 0.44f * frac;
                        float perJointCap = MathF.Max(7f * Deg2Rad, (totalArcRad / nJoints) * taper);
                        float progInertia = chainIsHair ? (0.10f + 0.10f * frac) : (0.14f + 0.10f * frac);
                        float progGlobal = (chainIsHair ? (28f + 26f * frac) : (26f + 22f * frac)) * Deg2Rad;
                        joints[ji] = j with
                        {
                            MaxSwingRad = MathF.Min(j.MaxSwingRad, perJointCap),
                            WorldInertia = MathF.Min(j.WorldInertia, progInertia),
                            MaxGlobalRad = MathF.Min(j.MaxGlobalRad, progGlobal),
                        };
                    }
                }

                var chain = new Rigging.SpringBone.SpringChain
                {
                    Name = skeleton.Bones[rootIdx].Name,
                    Joints = joints.ToArray(),
                    Colliders = colArr,
                };
                Rigging.SpringBone.SpringBoneBuilder.PrepareChainColliders(skeleton, chain);
                chains.Add(chain);
            }
        }

        if (chains.Count > 0)
            skeleton.SpringChains = chains.ToArray();
    }

    private static string ReadPmxText(BinaryReader br, Encoding enc)
    {
        int len = br.ReadInt32();
        if (len <= 0) return string.Empty;
        return enc.GetString(br.ReadBytes(len)).Trim('\0');
    }

    private static int ReadSignedIndex(BinaryReader br, int size) => size switch
    {
        1 => br.ReadSByte(),
        2 => br.ReadInt16(),
        4 => br.ReadInt32(),
        _ => -1,
    };
}
