using InnoVault.Models3D.Runtime;
using Microsoft.Xna.Framework.Graphics;
using System.Collections.Generic;

namespace InnoVault.Models3D.Skinning
{
    /// <summary>
    /// 单个 <see cref="Model3DInstance"/> 持有的蒙皮 scratch 缓冲
    /// <br/>按 mesh group 缓存蒙皮后的顶点数组，让同模型的多个实例可以拥有独立姿态
    /// <br/>仅供框架内部使用；外部代码无需关心
    /// </summary>
    internal sealed class InstanceSkinScratch
    {
        private readonly Dictionary<Model3DMeshGroup, (ulong Version, VertexPositionNormalTexture[] Vertices)> _groupBuffers = new();

        /// <summary>
        /// 复用同一播放头同一姿态的蒙皮结果
        /// <br/>返回的数组长度与 <see cref="Model3DMeshGroup.BindVertices"/> 一致
        /// </summary>
        /// <param name="group">蒙皮目标 group</param>
        /// <param name="palette">当前调色板</param>
        /// <param name="version">当前姿态版本</param>
        public VertexPositionNormalTexture[] Resolve(Model3DMeshGroup group, SkinningPalette palette, ulong version) {
            if (_groupBuffers.TryGetValue(group, out var cached) && cached.Version == version) {
                return cached.Vertices;
            }
            var vertices = cached.Vertices ?? new VertexPositionNormalTexture[group.BindVertices.Length];
            SkinningPalette.ApplyToVertices(group, palette, vertices);
            _groupBuffers[group] = (version, vertices);
            return vertices;
        }
    }
}
