using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Collections.Generic;

namespace InnoVault.Models3D.Wavefront
{
    /// <summary>
    /// 把 <see cref="ObjRawData"/> 与材质表组合成 GPU 可用的 <see cref="ObjMeshGroup"/> 列表
    /// <br/>负责坐标系转换、缺失法线生成、UV 翻转、按材质分桶、唯一顶点去重、包围盒统计
    /// </summary>
    public static class ObjMeshBuilder
    {
        /// <summary>
        /// 顶点拆分阈值上限：受 16 位索引限制，每个分组最多 65535 个唯一顶点
        /// </summary>
        public const int MaxVerticesPerGroup = 65535;

        /// <summary>
        /// 构造网格分组
        /// </summary>
        /// <param name="raw">OBJ 原始数据</param>
        /// <param name="materials">材质表（可为空字典）</param>
        /// <param name="options">导入选项</param>
        /// <param name="diagnostic">诊断收集器</param>
        /// <param name="source">用于诊断输出的源标识</param>
        /// <param name="bounds">输出整个模型的包围盒</param>
        /// <returns>按材质分组后的网格列表</returns>
        public static List<ObjMeshGroup> Build(ObjRawData raw, IReadOnlyDictionary<string, ObjMaterial> materials
            , ObjImportOptions options, ObjDiagnostic diagnostic, string source, out BoundingBox bounds) {
            bounds = new BoundingBox(Vector3.Zero, Vector3.Zero);
            if (raw == null || raw.Faces.Count == 0) {
                return new List<ObjMeshGroup>();
            }

            options ??= ObjImportOptions.Default;
            diagnostic ??= new ObjDiagnostic();

            //按材质名分桶面索引
            Dictionary<string, List<ObjFace>> facesByMaterial = new();
            for (int i = 0; i < raw.Faces.Count; i++) {
                ObjFace face = raw.Faces[i];
                if (!facesByMaterial.TryGetValue(face.MaterialName, out List<ObjFace> list)) {
                    list = new List<ObjFace>();
                    facesByMaterial[face.MaterialName] = list;
                }
                list.Add(face);
            }

            List<ObjMeshGroup> groups = new();
            Vector3 min = new Vector3(float.PositiveInfinity);
            Vector3 max = new Vector3(float.NegativeInfinity);
            bool boundsTouched = false;

            foreach (KeyValuePair<string, List<ObjFace>> bucket in facesByMaterial) {
                BuildBucket(bucket.Key, bucket.Value, raw, materials, options, diagnostic, source
                    , groups, ref min, ref max, ref boundsTouched);
            }

            if (boundsTouched) {
                bounds = new BoundingBox(min, max);
            }

            return groups;
        }

        private static void BuildBucket(string materialName, List<ObjFace> faces, ObjRawData raw
            , IReadOnlyDictionary<string, ObjMaterial> materials, ObjImportOptions options
            , ObjDiagnostic diagnostic, string source
            , List<ObjMeshGroup> groups, ref Vector3 min, ref Vector3 max, ref bool boundsTouched) {

            ObjMaterial material = null;
            if (!string.IsNullOrEmpty(materialName) && materials != null) {
                materials.TryGetValue(materialName, out material);
                if (material == null) {
                    diagnostic.Warn(source, 0, $"Material '{materialName}' referenced by face but not declared in any MTL");
                }
            }

            int capacity = Math.Min(faces.Count, MaxVerticesPerGroup / 3) * 3;
            Dictionary<ObjFaceVertex, int> dedup = new(capacity);
            List<VertexPositionNormalTexture> verts = new(capacity);
            List<short> indices = new(capacity);

            int positionCount = raw.Positions.Count;
            int texCoordCount = raw.TexCoords.Count;
            int normalCount = raw.Normals.Count;

            Span<int> triIndices = stackalloc int[3];
            Span<Vector3> triPositions = stackalloc Vector3[3];
            Vector3 scale = options.ApplyAxis(Vector3.One);
            bool mirrored = scale.X * scale.Y * scale.Z < 0f;

            for (int f = 0; f < faces.Count; f++) {
                ObjFace face = faces[f];
                if (face.Vertices == null || face.Vertices.Length != 3) {
                    diagnostic.Warn(source, 0, "Non-triangle face encountered after triangulation, skipped");
                    continue;
                }

                if ((uint)face.Vertices[0].Position >= positionCount
                    || (uint)face.Vertices[1].Position >= positionCount
                    || (uint)face.Vertices[2].Position >= positionCount) {
                    diagnostic.Warn(source, 0, "Face references invalid position index, face skipped");
                    continue;
                }

                //ObjMeshGroup 公开 16 位索引；只在完整三角形之间切分，构建期间一律用 int 寻址。
                if (verts.Count > MaxVerticesPerGroup - 3) {
                    int needed = 0;
                    foreach (ObjFaceVertex vertex in face.Vertices) {
                        if (!dedup.ContainsKey(vertex)) {
                            needed++;
                        }
                    }
                    if (verts.Count + needed > MaxVerticesPerGroup) {
                        FlushGroup();
                    }
                }

                for (int i = 0; i < 3; i++) {
                    ObjFaceVertex fv = face.Vertices[i];
                    Vector3 rawPos = raw.Positions[fv.Position];
                    Vector3 pos = options.ApplyAxis(rawPos);
                    triPositions[i] = pos;

                    Vector2 uv = Vector2.Zero;
                    if (fv.TexCoord >= 0 && fv.TexCoord < texCoordCount) {
                        uv = raw.TexCoords[fv.TexCoord];
                        if (options.FlipTextureV) {
                            uv.Y = 1f - uv.Y;
                        }
                    }

                    Vector3 normal = Vector3.Zero;
                    if (fv.Normal >= 0 && fv.Normal < normalCount) {
                        Vector3 rawNormal = raw.Normals[fv.Normal];
                        normal = scale.X != 0f && scale.Y != 0f && scale.Z != 0f
                            ? rawNormal / scale : options.ApplyAxisNormal(rawNormal);
                    }

                    if (!dedup.TryGetValue(fv, out int newIndex)) {
                        verts.Add(new VertexPositionNormalTexture(pos, normal, uv));
                        newIndex = verts.Count - 1;
                        dedup[fv] = newIndex;
                    }
                    triIndices[i] = newIndex;

                    //累计包围盒
                    if (!boundsTouched) {
                        min = pos;
                        max = pos;
                        boundsTouched = true;
                    }
                    else {
                        min = Vector3.Min(min, pos);
                        max = Vector3.Max(max, pos);
                    }
                }

                for (int i = 0; i < 3; i++) {
                    indices.Add(unchecked((short)triIndices[i]));
                }

                //仅为缺失法线的顶点补上面法线
                if (options.GenerateMissingNormals) {
                    bool needGenerate = false;
                    for (int i = 0; i < 3; i++) {
                        if (face.Vertices[i].Normal < 0 || face.Vertices[i].Normal >= normalCount) {
                            needGenerate = true;
                            break;
                        }
                    }
                    if (needGenerate) {
                        Vector3 faceNormal = ComputeFaceNormal(triPositions[0], triPositions[1], triPositions[2]);
                        if (mirrored) {
                            faceNormal = -faceNormal;
                        }
                        for (int i = 0; i < 3; i++) {
                            int vIdx = triIndices[i];
                            VertexPositionNormalTexture v = verts[vIdx];
                            //仅在原法线为 0 时填充，避免覆盖共享顶点已经写入的有效法线
                            if (v.Normal.LengthSquared() <= 1e-6f) {
                                v.Normal = faceNormal;
                                verts[vIdx] = v;
                            }
                        }
                    }
                }
            }
            FlushGroup();

            void FlushGroup() {
                if (indices.Count == 0) {
                    return;
                }
                for (int i = 0; i < verts.Count; i++) {
                    VertexPositionNormalTexture v = verts[i];
                    v.Normal = v.Normal.LengthSquared() <= 1e-6f ? Vector3.UnitZ : Vector3.Normalize(v.Normal);
                    verts[i] = v;
                }
                groups.Add(new ObjMeshGroup(materialName, verts.ToArray(), indices.ToArray()) { Material = material });
                dedup.Clear();
                verts.Clear();
                indices.Clear();
            }
        }

        private static Vector3 ComputeFaceNormal(Vector3 a, Vector3 b, Vector3 c) {
            Vector3 ab = b - a;
            Vector3 ac = c - a;
            Vector3 cross = Vector3.Cross(ab, ac);
            float len = cross.Length();
            if (len <= 1e-6f) {
                return Vector3.UnitZ;
            }
            return cross / len;
        }
    }
}
