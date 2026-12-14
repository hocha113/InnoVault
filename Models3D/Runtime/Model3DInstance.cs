using InnoVault.Models3D.Animation;
using InnoVault.Models3D.Skinning;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Collections.Generic;

namespace InnoVault.Models3D.Runtime
{
    /// <summary>
    /// 一个用于绘制的 3D 模型实例
    /// <br/>仅描述单个对象的绘制参数，不包含游戏逻辑
    /// </summary>
    /// <remarks>
    /// 使用方式：
    /// <list type="bullet">
    /// <item>临时绘制：在每个绘制帧的目标层之前调用 <see cref="Model3DRenderer.Submit"/>，动画实例请跨帧复用</item>
    /// <item>持久绘制：构造好实例后调用 <see cref="Model3DRenderer.RegisterPersistent"/>，不再使用时调用 <see cref="Model3DRenderer.UnregisterPersistent"/></item>
    /// </list>
    /// 高级扩展（按需，全为可选）：
    /// <list type="bullet">
    /// <item><see cref="PrepareDraw"/>：在裁剪之前更新位置、旋转及其他实例状态</item>
    /// <item><see cref="Effect"/> / <see cref="EffectProvider"/>：通过提供者或 <see cref="ConfigureEffect"/> 配置自定义 shader 参数</item>
    /// <item><see cref="RenderStateOverride"/>：实例级的 Blend / Depth / Rasterizer / Sampler 覆盖；
    /// 把 Blend 设为非 Opaque 会让实例自动归入透明桶</item>
    /// <item><see cref="PreDrawInstance"/> / <see cref="PostDrawInstance"/>：一次提交只调用一对。不同实例的回调可能交错，设备状态请在分组钩子中设置</item>
    /// <item><see cref="PreDrawGroup"/> / <see cref="PostDrawGroup"/>：每个 mesh group 的生命周期钩子，
    /// 适合在不接管整个 Effect 的前提下修改 emissive / tint 等少量参数</item>
    /// </list>
    /// 解析优先级：实例字段 &gt; <see cref="Model3DMaterial"/> 上的同名字段 &gt; 框架默认
    /// </remarks>
    /// <example>
    /// <code>
    /// var instance = new Model3DInstance(model) { Layer = Model3DLayer.AfterPlayers };
    /// if (instance.TryOverrideMaterial("Glass", out var glass)) {
    ///     glass.Opacity = 0.5f;
    /// }
    /// if (instance.Play("Idle")) {
    ///     instance.Animation.UpdateMode = AnimationUpdateMode.Manual;
    /// }
    /// //逻辑更新时推进；渲染时只采样，不重复计时
    /// instance.Animation?.Update(1f / 60f);
    /// if (instance.TryGetJointWorld("Hand", out var hand)) {
    ///     Vector2 position = new Vector2(hand.M41, hand.M42);
    /// }
    /// </code>
    /// </example>
    public sealed class Model3DInstance
    {
        private Vault3DModel _model;
        private AnimationPlayer _animation;
        private InstanceSkinScratch _skinScratch;
        private Dictionary<string, Model3DMaterial> _materials;

        /// <summary>
        /// 关联的模型资源。更换模型会清除旧材质覆盖、蒙皮缓存及不匹配的播放头
        /// </summary>
        public Vault3DModel Model {
            get => _model;
            set {
                if (ReferenceEquals(value, _model)) {
                    return;
                }
                _model = value;
                _skinScratch = null;
                _materials = null;
                if (_animation?.Model != value) {
                    _animation = null;
                }
            }
        }

        /// <summary>为本实例复制并覆盖指定材质，重复调用返回同一份副本。纹理、Effect 和委托仍然共享。</summary>
        public bool TryOverrideMaterial(string name, out Model3DMaterial material) {
            material = null;
            if (name == null || Model == null || !Model.Materials.TryGetValue(name, out var source)) {
                return false;
            }
            _materials ??= new(StringComparer.Ordinal);
            if (!_materials.TryGetValue(name, out material)) {
                material = source.Clone();
                _materials.Add(name, material);
            }
            return true;
        }

        /// <summary>撤销指定材质覆盖；传入 null 撤销所有覆盖。</summary>
        public void ResetMaterial(string name = null) {
            if (name == null) {
                _materials = null;
            }
            else {
                _materials?.Remove(name);
            }
        }

        /// <summary>查找绘制该网格时的实际材质，优先取当前实例的覆盖。</summary>
        public Model3DMaterial GetMaterial(Model3DMeshGroup group) {
            if (group == null) {
                return null;
            }
            return _materials != null && _materials.TryGetValue(group.MaterialName, out var material)
                ? material : group.Material;
        }

        /// <summary>
        /// 世界空间位置（按 Terraria 屏幕坐标系，单位为像素）
        /// <br/>对应屏幕渲染时会自动减去 <see cref="Terraria.Main.screenPosition"/>
        /// </summary>
        public Vector2 Position { get; set; }

        /// <summary>
        /// 沿 Z 轴的附加深度偏移，默认正交投影下值越大越靠近观察者
        /// <br/>用于让模型相对于地面/玩家平面错位
        /// </summary>
        public float Depth { get; set; }

        /// <summary>
        /// 三轴欧拉旋转（弧度），按 X、Y、Z 顺序应用
        /// </summary>
        public Vector3 Rotation { get; set; } = Vector3.Zero;

        /// <summary>
        /// 三轴缩放
        /// </summary>
        public Vector3 Scale { get; set; } = Vector3.One;

        /// <summary>
        /// 整体颜色 tint，会与材质的漫反射颜色相乘
        /// </summary>
        public Color Tint { get; set; } = Color.White;

        /// <summary>
        /// 整体不透明度，会与 <see cref="Tint"/> 的 alpha 相乘
        /// </summary>
        public float Opacity { get; set; } = 1f;

        /// <summary>
        /// 绘制层级，决定模型与 Terraria 各阶段的遮挡关系。常驻实例在下一次收集时自动采用新层
        /// </summary>
        public Model3DLayer Layer { get; set; } = Model3DLayer.AfterTiles;

        /// <summary>
        /// 是否启用 <see cref="Microsoft.Xna.Framework.Graphics.BasicEffect"/> 的内置定向光照
        /// <br/>关闭时使用纯色/贴图渲染
        /// </summary>
        public bool LightingEnabled { get; set; } = false;

        /// <summary>
        /// 实例级光照覆盖配置；<see langword="null"/> 时使用 <see cref="Model3DRenderer.GlobalLighting"/>
        /// <br/>仅在 <see cref="LightingEnabled"/> 为 <see langword="true"/> 时生效
        /// <br/>注意：传入的对象会被渲染器拷贝到内部 scratch 后再交给 <see cref="Model3DRenderer.ResolveLighting"/>，
        /// 因此订阅者的修改不会污染该对象，可放心在多实例间共享同一份配置
        /// </summary>
        public Model3DLightingConfig LightingOverride { get; set; }

        /// <summary>
        /// 是否在未来的阴影系统中作为投影者参与
        /// <br/>当前渲染管线尚未实现阴影，此字段暂不生效，仅作为前向兼容预留
        /// </summary>
        public bool CastShadow { get; set; } = false;

        /// <summary>
        /// 是否在未来的阴影系统中接收阴影
        /// <br/>当前渲染管线尚未实现阴影，此字段暂不生效，仅作为前向兼容预留
        /// </summary>
        public bool ReceiveShadow { get; set; } = true;

        /// <summary>
        /// 是否启用深度测试（多个模型相互重叠时可能需要打开）
        /// </summary>
        public bool DepthEnabled { get; set; } = true;

        /// <summary>
        /// 是否进行背面剔除，OBJ 来源不一致时建议保持 <see langword="false"/>
        /// </summary>
        public bool CullBackface { get; set; } = false;

        /// <summary>
        /// 是否强制将该实例视为半透明，即使材质 / <see cref="Tint"/> / <see cref="Opacity"/> 都满 1
        /// <br/>开启后该实例会进入透明桶：使用 alpha blend、只读深度、按距离 back-to-front 排序
        /// <br/>适合发光罩、玻璃外壳等需要透视内部的半透明外层场景
        /// </summary>
        public bool ForceTransparent { get; set; } = false;

        /// <summary>
        /// 自定义排序权重（越大越后绘制），同 <see cref="Layer"/> 的实例间排序使用
        /// </summary>
        public float SortKey { get; set; }

        /// <summary>
        /// 是否参与绘制
        /// </summary>
        public bool Visible { get; set; } = true;

        /// <summary>在渲染器采样动画、计算矩阵、解析光照和排序之前调用，可更新当前帧的实例参数。</summary>
        public Action<Model3DInstance> PrepareDraw { get; set; }

        /// <summary>在队列路径按静态包围盒剔除屏幕外实例。默认关闭；有骨架或 PreDrawInstance 时跳过，动态位置请在 PrepareDraw 中更新。</summary>
        public bool CullOffscreen { get; set; }

        //========================================================================
        // 高级扩展：Effect / RenderState / 生命周期回调
        //========================================================================

        /// <summary>
        /// 实例级自定义 <see cref="Microsoft.Xna.Framework.Graphics.Effect"/> 覆盖
        /// <br/>非 <see langword="null"/> 时，渲染器会用它而不是默认 <see cref="BasicEffect"/> 绘制该实例
        /// <br/>解析优先级：<see cref="Effect"/> &gt; <see cref="EffectProvider"/>.Resolve &gt; <see cref="Model3DMaterial.Effect"/>
        /// &gt; <see cref="Model3DMaterial.EffectProvider"/>.Resolve &gt; 渲染器自带 <see cref="BasicEffect"/>
        /// <br/>注意：当使用自定义 Effect 时，渲染器不会自动写入光照 / Tint / Texture / Diffuse 等参数，
        /// 这些参数全部由 <see cref="ConfigureEffect"/>（或 <see cref="EffectProvider"/>.Configure）负责
        /// <br/>World / View / Projection 矩阵会被自动写入（仅当 Effect 实现 <see cref="IEffectMatrices"/>），
        /// 之后仍可被 <see cref="ConfigureEffect"/> 覆盖
        /// </summary>
        public Effect Effect { get; set; }

        /// <summary>
        /// 实例级 Effect 提供者；只有 <see cref="Effect"/> 为空时才尝试解析
        /// <br/>适合跨实例共享的 shader 封装，参考 <see cref="IModel3DEffectProvider"/> 文档
        /// </summary>
        public IModel3DEffectProvider EffectProvider { get; set; }

        /// <summary>
        /// 实例级 Effect 参数配置回调；每个 mesh group 绘制前调用一次
        /// <br/>调用顺序：本回调 → <see cref="Model3DMaterial.ConfigureEffect"/>
        /// <br/>未实现 IEffectMatrices 的自定义 Effect 需由此回调或被选中的 Provider 填充矩阵
        /// </summary>
        public Model3DConfigureEffect ConfigureEffect { get; set; }

        /// <summary>
        /// 实例级渲染状态覆盖；不为 <see langword="null"/> 的字段会覆盖材质级与桶级默认
        /// <br/>把 <see cref="Model3DRenderState.Blend"/> 设为非 <see cref="BlendState.Opaque"/> 时，
        /// 该实例会被自动归入透明桶（启用 alpha blend、只读深度、按距离排序）
        /// </summary>
        public Model3DRenderState RenderStateOverride { get; set; }

        /// <summary>
        /// 在光照解析后、分组收集前调用。上下文为回调前快照，修改 Tint / Rotation 等参数对本次分组绘制生效
        /// <br/>需要更换模型、切换动画或更新光照配置时请使用 <see cref="PrepareDraw"/>
        /// <br/>注意：回调中 <see cref="Model3DDrawContext.Group"/> 为 <see langword="null"/>
        /// </summary>
        public Model3DDrawCallback PreDrawInstance { get; set; }

        /// <summary>
        /// 实例绘制完成后的回调；在所有 group 都画完之后调用
        /// <br/>注意：回调中 <see cref="Model3DDrawContext.Group"/> 为 <see langword="null"/>
        /// </summary>
        public Model3DDrawCallback PostDrawInstance { get; set; }

        /// <summary>
        /// 每个 mesh group 绘制前的回调；在 <see cref="ConfigureEffect"/> 之后、提交几何之前调用
        /// <br/>可用于按 group 修改额外的 shader 参数
        /// </summary>
        public Model3DDrawCallback PreDrawGroup { get; set; }

        /// <summary>
        /// 每个 mesh group 绘制后的回调
        /// </summary>
        public Model3DDrawCallback PostDrawGroup { get; set; }

        /// <summary>
        /// 实例级动画播放头
        /// <br/>绑定到带骨架的 <see cref="Vault3DModel"/> 时才会生效；不为 <see langword="null"/> 时
        /// 渲染器会根据 <see cref="AnimationPlayer.UpdateMode"/> 推进时间，按需采样姿态，
        /// 并把蒙皮结果写入实例自身的 scratch 缓冲
        /// <br/>多个实例共享同一模型时各自需要一个独立 Player（保存自己的播放时间）
        /// </summary>
        public AnimationPlayer Animation {
            get => _animation;
            set {
                if (!ReferenceEquals(_animation, value)) {
                    _animation = value;
                    _skinScratch = null;
                }
            }
        }

        /// <summary>创建或复用绑定本模型的播放头并播放动画。不存在该片段时不改变当前播放状态。</summary>
        public bool Play(string clipName, float fadeIn = 0f, bool restart = false) {
            if (Model == null || !Model.IsSkinned || !Model.TryGetClip(clipName, out var clip)) {
                return false;
            }
            if (Animation?.Model != Model) {
                Animation = new AnimationPlayer(Model);
            }
            Animation.Play(clip, fadeIn, restart);
            return true;
        }

        /// <summary>取挂点的 Terraria 世界矩阵，XY 为世界像素，Z 为模型深度，未扣除屏幕偏移。需要绑定播放头。</summary>
        public bool TryGetJointWorld(int skeletonIndex, int jointIndex, out Matrix world) {
            world = Matrix.Identity;
            if (Animation == null || Animation.Model != Model
                || !Animation.TryGetJointTransform(skeletonIndex, jointIndex, out Matrix joint)) {
                return false;
            }
            world = joint * Model3DRenderer.BuildModelMatrix(this);
            return true;
        }

        /// <summary>按关节名取挂点世界矩阵。高频使用时可缓存 FindJoint 结果，改用索引重载。</summary>
        public bool TryGetJointWorld(string name, out Matrix world, int skeletonIndex = 0) {
            world = Matrix.Identity;
            return Model != null && (uint)skeletonIndex < (uint)Model.Skeletons.Count
                && TryGetJointWorld(skeletonIndex, Model.Skeletons[skeletonIndex].FindJoint(name), out world);
        }

        /// <summary>
        /// 蒙皮 scratch 缓冲
        /// <br/>渲染器使用；外部一般无需访问
        /// </summary>
        internal InstanceSkinScratch SkinScratch => _skinScratch ??= new InstanceSkinScratch();

        /// <summary>
        /// 构造一个未绑定模型的空实例
        /// </summary>
        public Model3DInstance() { }

        /// <summary>
        /// 用指定模型构造实例
        /// </summary>
        public Model3DInstance(Vault3DModel model) {
            Model = model;
        }
    }
}
