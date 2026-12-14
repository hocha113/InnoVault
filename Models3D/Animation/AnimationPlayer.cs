using InnoVault.Models3D.Runtime;
using InnoVault.Models3D.Skinning;
using Microsoft.Xna.Framework;
using System;

namespace InnoVault.Models3D.Animation
{
    /// <summary>
    /// 实例级的动画播放头
    /// <br/>负责推进时间、采样 <see cref="Model3DAnimationClip"/> 到所属 <see cref="Vault3DModel"/> 的每个骨架，
    /// 并把结果写入 <see cref="SkinningPalette"/>，供渲染器读取做 CPU 蒙皮
    /// <br/>支持两段 Clip 之间的线性 cross-fade：调用 <see cref="Play(string, float, bool)"/> 传入
    /// <c>fadeIn &gt; 0</c> 即可在 <c>fadeIn</c> 秒内从旧姿态过渡到新姿态
    /// <br/>默认随绘制推进；将 <see cref="UpdateMode"/> 设为 <see cref="AnimationUpdateMode.Manual"/> 后由逻辑层推进
    /// </summary>
    public sealed class AnimationPlayer
    {
        /// <summary>
        /// 关联的模型
        /// <br/>必须含 <see cref="Vault3DModel.Skeletons"/>，否则播放无效但不抛异常
        /// </summary>
        public Vault3DModel Model { get; }

        /// <summary>
        /// 当前正在播放的 Clip；未调用 <see cref="Play(string, float, bool)"/> 时为 <see langword="null"/>
        /// </summary>
        public Model3DAnimationClip Current { get; private set; }
        /// <summary>
        /// 当前 Clip 已播放的时间，单位秒
        /// <br/>Loop 时会按 <see cref="Model3DAnimationClip.Duration"/> 取模
        /// </summary>
        public float Time;
        /// <summary>
        /// 播放速率
        /// <br/>负值用于反向播放
        /// </summary>
        public float Speed = 1f;
        /// <summary>
        /// 是否循环
        /// <br/>false 时播放到末尾会停在末帧
        /// </summary>
        public bool Loop = true;
        /// <summary>
        /// 是否暂停
        /// <br/>true 时 <see cref="Update(float)"/> 不推进时间，但 <see cref="Tick(float)"/> 仍然有效
        /// </summary>
        public bool Paused;

        /// <summary>默认由渲染器驱动。手动模式下绘制只采样，不会再次推进时间。</summary>
        public AnimationUpdateMode UpdateMode {
            get => _updateMode;
            set {
                if (value != _updateMode) {
                    _updateMode = value;
                    LastDriverTotalSeconds = -1;
                }
            }
        }

        /// <summary>当前片段的归一化进度。设置进度不会触发完成事件。</summary>
        public float Progress {
            get => Current?.Duration > 0f ? Math.Clamp(Time / Current.Duration, 0f, 1f) : 0f;
            set => Time = (Current?.Duration ?? 0f) * Math.Clamp(value, 0f, 1f);
        }

        /// <summary>非循环播放从片段内部抵达终点（倒放时为起点）时触发一次。</summary>
        public event Action<Model3DAnimationClip> Completed;

        private AnimationUpdateMode _updateMode;
        private (Model3DAnimationClip current, float time, Model3DAnimationClip previous, float previousTime, float weight) _sampledPose;
        internal ulong PoseVersion { get; private set; }

        /// <summary>
        /// 临时调试开关：开启后会通过 <see cref="VaultMod"/> 日志输出一次性的骨架/IBM/bindGlobal/skinMatrix 信息，
        /// 并按帧间隔输出 Time 与 leaf joint 当前 TRS / skinMatrix，用于诊断动画静止类问题
        /// <br/>非诊断场景下应保持 false
        /// </summary>
        public bool Diagnostic;

        /// <summary>
        /// 渲染器跨帧追踪的上次推进所用全局时刻，单位秒
        /// <br/>由 <see cref="Runtime.Model3DRenderer.DrawInstance"/> 在调用 <see cref="Update"/> 之前
        /// 写入，用差值方式得到稳定的 deltaSeconds。负值表示尚未被任何渲染帧驱动过
        /// <br/>外部无需读写；手动调度请使用 <see cref="UpdateMode"/>
        /// </summary>
        public double LastDriverTotalSeconds = -1.0;
        //诊断状态：首帧 dump 标记 + SamplePose 计数器
        private bool _diagHeaderLogged;
        private int _diagSampleCount;
        //周期：每 N 次 SamplePose 打印一次运行时摘要，60 ≈ 1 秒
        private const int DiagPeriodSamples = 60;

        /// <summary>
        /// 上一段 Clip，仅在 cross-fade 期间非空
        /// </summary>
        public Model3DAnimationClip Previous { get; private set; }
        /// <summary>
        /// 上一段 Clip 的播放时间（cross-fade 期间继续推进，使过渡期间上一段保持连续）
        /// </summary>
        public float PreviousTime;
        /// <summary>
        /// 上一段 Clip 的速率
        /// </summary>
        public float PreviousSpeed = 1f;
        /// <summary>
        /// 上一段 Clip 是否循环
        /// </summary>
        public bool PreviousLoop = true;
        /// <summary>
        /// Cross-fade 总时长，单位秒
        /// </summary>
        public float FadeDuration;
        /// <summary>
        /// Cross-fade 已经走过的时间
        /// </summary>
        public float FadeElapsed;

        /// <summary>
        /// 是否处于 cross-fade 阶段
        /// </summary>
        public bool IsFading => Previous != null && FadeDuration > 0f && FadeElapsed < FadeDuration;

        //每个骨架一个调色板，索引与 Vault3DModel.Skeletons 对齐
        private readonly SkinningPalette[] _palettes;
        //每个骨架一份 scratch：当前帧采样得到的 TRS（按 joint 顺序）
        private readonly Vector3[][] _curTranslations;
        private readonly Quaternion[][] _curRotations;
        private readonly Vector3[][] _curScales;
        private readonly Vector3[][] _prevTranslations;
        private readonly Quaternion[][] _prevRotations;
        private readonly Vector3[][] _prevScales;
        //本地矩阵与世界矩阵 scratch
        private readonly Matrix[][] _localMatrices;
        private readonly Matrix[][] _globalMatrices;

        /// <summary>
        /// 构造一个绑定到给定模型的播放头
        /// <br/>会按模型骨架数量预分配 scratch；不立即开始播放
        /// </summary>
        /// <param name="model">关联模型；不能为 <see langword="null"/></param>
        public AnimationPlayer(Vault3DModel model) {
            Model = model ?? throw new ArgumentNullException(nameof(model));
            int skeletonCount = Model.Skeletons.Count;
            _palettes = new SkinningPalette[skeletonCount];
            _curTranslations = new Vector3[skeletonCount][];
            _curRotations = new Quaternion[skeletonCount][];
            _curScales = new Vector3[skeletonCount][];
            _prevTranslations = new Vector3[skeletonCount][];
            _prevRotations = new Quaternion[skeletonCount][];
            _prevScales = new Vector3[skeletonCount][];
            _localMatrices = new Matrix[skeletonCount][];
            _globalMatrices = new Matrix[skeletonCount][];
            for (int s = 0; s < skeletonCount; s++) {
                Model3DSkeleton skel = Model.Skeletons[s];
                int jointCount = skel.JointCount;
                _palettes[s] = new SkinningPalette(skel);
                _curTranslations[s] = new Vector3[jointCount];
                _curRotations[s] = new Quaternion[jointCount];
                _curScales[s] = new Vector3[jointCount];
                _prevTranslations[s] = new Vector3[jointCount];
                _prevRotations[s] = new Quaternion[jointCount];
                _prevScales[s] = new Vector3[jointCount];
                _localMatrices[s] = new Matrix[jointCount];
                _globalMatrices[s] = new Matrix[jointCount];
            }
        }

        /// <summary>
        /// 拿到指定骨架的调色板
        /// <br/>渲染器按 <see cref="Model3DMeshGroup.SkinIndex"/> 读取
        /// </summary>
        /// <param name="skeletonIndex">骨架索引</param>
        /// <returns>调色板；索引越界时返回 <see langword="null"/></returns>
        public SkinningPalette GetPalette(int skeletonIndex) {
            if (skeletonIndex < 0 || skeletonIndex >= _palettes.Length) {
                return null;
            }
            return _palettes[skeletonIndex];
        }

        /// <summary>
        /// 按名称播放 Clip
        /// </summary>
        /// <param name="clipName">Clip 名（区分大小写）</param>
        /// <param name="fadeIn">从当前姿态线性 cross-fade 到新 Clip 的秒数；0 表示立即切换</param>
        /// <param name="restart">即使是同一 Clip 也强制从头播</param>
        /// <returns>是否成功切换到给定 Clip</returns>
        public bool Play(string clipName, float fadeIn = 0f, bool restart = false) {
            if (string.IsNullOrEmpty(clipName) || Model == null) {
                return false;
            }
            if (!Model.TryGetClip(clipName, out Model3DAnimationClip clip)) {
                return false;
            }
            Play(clip, fadeIn, restart);
            return true;
        }

        /// <summary>
        /// 直接播放给定 Clip
        /// <br/>当 <paramref name="fadeIn"/> &gt; 0 时，先把当前姿态（Clip + Time + Speed）拍快照到 Previous，
        /// 再切换 Current。哪怕新旧 Clip 是同一段，也会触发 cross-fade，
        /// 用于实现反向或平滑过渡（旧速率继续衰减，新速率同步淡入）
        /// </summary>
        /// <param name="clip">目标 Clip</param>
        /// <param name="fadeIn">cross-fade 时长</param>
        /// <param name="restart">是否强制重置 Time（包括同 Clip 切换）</param>
        public void Play(Model3DAnimationClip clip, float fadeIn = 0f, bool restart = false) {
            if (clip == null) {
                return;
            }

            //无 fade 时切到同一 Clip 且不要求 restart：保持当前状态不动
            if (fadeIn <= 0f && Current == clip && !restart) {
                return;
            }

            if (fadeIn > 0f && Current != null) {
                Previous = Current;
                PreviousTime = Time;
                PreviousSpeed = Speed;
                PreviousLoop = Loop;
                FadeDuration = fadeIn;
                FadeElapsed = 0f;
            }
            else {
                Previous = null;
                FadeDuration = 0f;
                FadeElapsed = 0f;
            }
            //同 Clip 时若未要求 restart 则保留 Time，从当前位置继续推进
            if (Current != clip || restart) {
                Time = !Loop && Speed < 0f ? clip.Duration : 0f;
            }
            Current = clip;
        }

        /// <summary>
        /// 停止播放并清理所有状态
        /// <br/>下次绘制将退回 bind pose
        /// </summary>
        public void Stop() {
            Current = null;
            Previous = null;
            Time = 0f;
            PreviousTime = 0f;
            FadeDuration = 0f;
            FadeElapsed = 0f;
        }

        /// <summary>
        /// 按 <see cref="Speed"/> 推进时间；<see cref="Paused"/> 为 true 时不推进
        /// <br/>由 <see cref="Runtime.Model3DRenderer.DrawInstance"/> 在每帧自动调用一次
        /// </summary>
        /// <param name="deltaSeconds">距离上一帧的秒数</param>
        public void Update(float deltaSeconds) {
            if (Paused) {
                return;
            }
            Tick(deltaSeconds);
        }

        /// <summary>
        /// 不论暂停状态，按 <see cref="Speed"/> 推进时间
        /// <br/>用于外部逻辑驱动；先设为 <see cref="AnimationUpdateMode.Manual"/>，防止渲染器重复推进
        /// </summary>
        /// <param name="deltaSeconds">推进的秒数</param>
        public void Tick(float deltaSeconds) {
            if (Current == null) {
                return;
            }
            float prior = Time;
            Time = AdvanceTime(Time, deltaSeconds * Speed, Current.Duration, Loop);
            if (Previous != null) {
                PreviousTime = AdvanceTime(PreviousTime, deltaSeconds * PreviousSpeed, Previous.Duration, PreviousLoop);
                if (FadeDuration > 0f) {
                    FadeElapsed += MathF.Abs(deltaSeconds);
                    if (FadeElapsed >= FadeDuration) {
                        Previous = null;
                        FadeDuration = 0f;
                        FadeElapsed = 0f;
                    }
                }
                else {
                    Previous = null;
                }
            }
            if (!Loop && Current.Duration > 0f
                && ((prior < Current.Duration && Time >= Current.Duration) || (prior > 0f && Time <= 0f))) {
                Completed?.Invoke(Current);
            }
        }

        /// <summary>读取当前姿态的关节全局矩阵（模型源空间，不含逆绑定矩阵、导入变换和实例变换）。不推进时间。</summary>
        public bool TryGetJointTransform(int skeletonIndex, int jointIndex, out Matrix transform) {
            transform = Matrix.Identity;
            if ((uint)skeletonIndex >= (uint)_globalMatrices.Length
                || (uint)jointIndex >= (uint)_globalMatrices[skeletonIndex].Length) {
                return false;
            }
            EnsurePose();
            transform = _globalMatrices[skeletonIndex][jointIndex];
            return true;
        }

        private float FadeWeight => IsFading ? MathHelper.Clamp(FadeElapsed / FadeDuration, 0f, 1f) : 1f;

        internal void EnsurePose() {
            if (PoseVersion == 0 || _sampledPose != (Current, Time, Previous, PreviousTime, FadeWeight)) {
                SamplePose();
            }
        }

        /// <summary>
        /// 把当前姿态采样写入每个骨架的 <see cref="SkinningPalette"/>
        /// <br/>渲染和挂点查询会按需采样。直接修改关键帧数组后可调用此方法强制刷新
        /// </summary>
        public void SamplePose() {
            int skeletonCount = _palettes.Length;
            float fadeWeight = FadeWeight;

            for (int s = 0; s < skeletonCount; s++) {
                Model3DSkeleton skel = Model.Skeletons[s];
                FillBindPose(skel, _curTranslations[s], _curRotations[s], _curScales[s]);
                ApplyClipToScratch(s, Current, Time, _curTranslations[s], _curRotations[s], _curScales[s]);

                if (Previous != null && fadeWeight < 1f) {
                    FillBindPose(skel, _prevTranslations[s], _prevRotations[s], _prevScales[s]);
                    ApplyClipToScratch(s, Previous, PreviousTime, _prevTranslations[s], _prevRotations[s], _prevScales[s]);
                    BlendScratch(skel.JointCount, _prevTranslations[s], _prevRotations[s], _prevScales[s]
                        , _curTranslations[s], _curRotations[s], _curScales[s], fadeWeight);
                }

                BuildLocalAndGlobal(skel, _curTranslations[s], _curRotations[s], _curScales[s]
                    , _localMatrices[s], _globalMatrices[s]);
                BuildPalette(skel, _globalMatrices[s], _palettes[s]);
            }

            _sampledPose = (Current, Time, Previous, PreviousTime, fadeWeight);
            PoseVersion++;
            if (Diagnostic) {
                if (!_diagHeaderLogged) {
                    LogDiagnosticHeader();
                    _diagHeaderLogged = true;
                }
                if ((_diagSampleCount % DiagPeriodSamples) == 0) {
                    LogDiagnosticTick();
                }
                _diagSampleCount++;
            }
        }

        //首帧一次性 dump：每骨架的 prefix / bindLocal / bindGlobal_ours / IBM / IBM*bindGlobal_ours
        //如果 IBM*bindGlobal_ours 非单位阵，说明 bindGlobal 与 IBM 不在同一空间，蒙皮在 bind pose 就已经发生形变
        private void LogDiagnosticHeader() {
            VaultMod vm = VaultMod.Instance;
            if (vm == null || vm.Logger == null) {
                return;
            }
            int skelCount = Model?.Skeletons?.Count ?? 0;
            string clipName = Current?.Name ?? "<null>";
            float clipDur = Current?.Duration ?? 0f;
            vm.Logger.Info(
                $"[AnimPlayer DIAG] Header model='{Model?.Name}' skeletons={skelCount} clip='{clipName}' dur={clipDur:F3}s Speed={Speed} Loop={Loop}");

            for (int s = 0; s < skelCount; s++) {
                Model3DSkeleton skel = Model.Skeletons[s];
                int jc = skel.JointCount;
                vm.Logger.Info($"[AnimPlayer DIAG] Skel[{s}] name='{skel.Name}' jointCount={jc}");

                Matrix[] bindLocals = new Matrix[jc];
                Matrix[] bindGlobals = new Matrix[jc];
                for (int j = 0; j < jc; j++) {
                    Model3DJoint joint = skel.Joints[j];
                    bindLocals[j] = Matrix.CreateScale(joint.BindScale)
                        * Matrix.CreateFromQuaternion(joint.BindRotation)
                        * Matrix.CreateTranslation(joint.BindTranslation);
                }
                int[] order = skel.EvaluationOrder;
                Matrix[] prefixes = skel.RootAncestorMatrices;
                for (int k = 0; k < order.Length; k++) {
                    int j = order[k];
                    int p = skel.ParentIndices[j];
                    if (p < 0 || p >= jc) {
                        Matrix prefix = prefixes != null && (uint)j < (uint)prefixes.Length ? prefixes[j] : Matrix.Identity;
                        bindGlobals[j] = bindLocals[j] * prefix;
                    }
                    else {
                        bindGlobals[j] = bindLocals[j] * bindGlobals[p];
                    }
                }

                int leaf = jc - 1;
                int[] inspect = jc switch {
                    0 => Array.Empty<int>(),
                    1 => new[] { 0 },
                    2 => new[] { 0, 1 },
                    _ => new[] { 0, 1, 2, leaf },
                };
                foreach (int j in inspect) {
                    int p = skel.ParentIndices[j];
                    Matrix ibm = skel.InverseBindMatrices[j];
                    Matrix bg = bindGlobals[j];
                    Matrix skinBind = ibm * bg;
                    Matrix prefix = (skel.ParentIndices[j] < 0 && prefixes != null && (uint)j < (uint)prefixes.Length)
                        ? prefixes[j] : Matrix.Identity;
                    vm.Logger.Info(
                        $"[AnimPlayer DIAG]  J[{j}] name='{skel.Joints[j].Name}' parent={p} bindT={Fmt(skel.Joints[j].BindTranslation)} bindR={Fmt(skel.Joints[j].BindRotation)} bindS={Fmt(skel.Joints[j].BindScale)}");
                    if (p < 0) {
                        vm.Logger.Info($"[AnimPlayer DIAG]    prefix       = {Fmt(prefix)}");
                    }
                    vm.Logger.Info($"[AnimPlayer DIAG]    bindLocal    = {Fmt(bindLocals[j])}");
                    vm.Logger.Info($"[AnimPlayer DIAG]    bindGlobal   = {Fmt(bg)}");
                    vm.Logger.Info($"[AnimPlayer DIAG]    IBM          = {Fmt(ibm)}");
                    vm.Logger.Info($"[AnimPlayer DIAG]    IBM*bindGlob = {Fmt(skinBind)}  (期望 = 单位阵)");
                }
            }
        }

        //周期性摘要：Time 是否在推进、leaf joint 的 TRS 是否被采样到、当前 skinMatrix 是否随时间变化
        private void LogDiagnosticTick() {
            VaultMod vm = VaultMod.Instance;
            if (vm == null || vm.Logger == null) {
                return;
            }
            int skelCount = _palettes.Length;
            string clipName = Current?.Name ?? "<null>";
            float clipDur = Current?.Duration ?? 0f;
            vm.Logger.Info(
                $"[AnimPlayer DIAG] Tick#{_diagSampleCount / DiagPeriodSamples} Time={Time:F3}/{clipDur:F3}s clip='{clipName}' Speed={Speed} Paused={Paused} Fading={IsFading} (FadeElapsed={FadeElapsed:F3}/{FadeDuration:F3})");

            for (int s = 0; s < skelCount; s++) {
                Model3DSkeleton skel = Model.Skeletons[s];
                int jc = skel.JointCount;
                if (jc == 0) {
                    continue;
                }
                int leaf = jc - 1;
                Vector3 t = _curTranslations[s][leaf];
                Quaternion r = _curRotations[s][leaf];
                Vector3 sc = _curScales[s][leaf];
                Matrix skinMtx = _palettes[s].Matrices[leaf];
                Matrix global = _globalMatrices[s][leaf];
                vm.Logger.Info(
                    $"[AnimPlayer DIAG]  Skel[{s}] leaf J[{leaf}] T={Fmt(t)} R={Fmt(r)} S={Fmt(sc)}");
                vm.Logger.Info(
                    $"[AnimPlayer DIAG]    global   = {Fmt(global)}");
                vm.Logger.Info(
                    $"[AnimPlayer DIAG]    skinMtx  = {Fmt(skinMtx)}");
            }
        }

        //紧凑格式化，避免 4 行一矩阵导致日志过长；单行 16 数字（行优先）
        private static string Fmt(Matrix m) {
            return $"[{m.M11:F3} {m.M12:F3} {m.M13:F3} {m.M14:F3} | {m.M21:F3} {m.M22:F3} {m.M23:F3} {m.M24:F3} | {m.M31:F3} {m.M32:F3} {m.M33:F3} {m.M34:F3} | {m.M41:F3} {m.M42:F3} {m.M43:F3} {m.M44:F3}]";
        }
        private static string Fmt(Vector3 v) => $"({v.X:F3},{v.Y:F3},{v.Z:F3})";
        private static string Fmt(Quaternion q) => $"({q.X:F3},{q.Y:F3},{q.Z:F3},{q.W:F3})";

        private static void FillBindPose(Model3DSkeleton skel, Vector3[] t, Quaternion[] r, Vector3[] sc) {
            for (int j = 0; j < skel.JointCount; j++) {
                Model3DJoint joint = skel.Joints[j];
                t[j] = joint.BindTranslation;
                r[j] = joint.BindRotation;
                sc[j] = joint.BindScale;
            }
        }

        private static void ApplyClipToScratch(int skeletonIndex, Model3DAnimationClip clip, float time
            , Vector3[] t, Quaternion[] r, Vector3[] sc) {
            if (clip == null) {
                return;
            }
            Model3DAnimationChannel[] channels = clip.Channels;
            for (int c = 0; c < channels.Length; c++) {
                Model3DAnimationChannel ch = channels[c];
                if (ch == null || ch.SkeletonIndex != skeletonIndex) {
                    continue;
                }
                int j = ch.JointIndex;
                if ((uint)j >= (uint)t.Length) {
                    continue;
                }
                switch (ch.Path) {
                    case Model3DAnimationPath.Translation:
                        t[j] = ch.Sampler.SampleVec3(time);
                        break;
                    case Model3DAnimationPath.Rotation:
                        Quaternion q = ch.Sampler.SampleQuat(time);
                        if (q.LengthSquared() > 1e-8f) {
                            q.Normalize();
                        }
                        else {
                            q = Quaternion.Identity;
                        }
                        r[j] = q;
                        break;
                    case Model3DAnimationPath.Scale:
                        sc[j] = ch.Sampler.SampleVec3(time);
                        break;
                }
            }
        }

        //prev * (1 - w) + cur * w，注意旋转用 Slerp
        private static void BlendScratch(int count
            , Vector3[] prevT, Quaternion[] prevR, Vector3[] prevS
            , Vector3[] curT, Quaternion[] curR, Vector3[] curS, float w) {
            for (int j = 0; j < count; j++) {
                curT[j] = Vector3.Lerp(prevT[j], curT[j], w);
                curS[j] = Vector3.Lerp(prevS[j], curS[j], w);
                curR[j] = Quaternion.Slerp(prevR[j], curR[j], w);
            }
        }

        private static void BuildLocalAndGlobal(Model3DSkeleton skel
            , Vector3[] t, Quaternion[] r, Vector3[] sc
            , Matrix[] local, Matrix[] global) {
            int count = skel.JointCount;
            for (int j = 0; j < count; j++) {
                local[j] = Matrix.CreateScale(sc[j]) * Matrix.CreateFromQuaternion(r[j]) * Matrix.CreateTranslation(t[j]);
            }
            //按 EvaluationOrder 遍历可以保证父矩阵先被计算
            int[] order = skel.EvaluationOrder;
            Matrix[] prefixes = skel.RootAncestorMatrices;
            for (int k = 0; k < order.Length; k++) {
                int j = order[k];
                int parent = skel.ParentIndices[j];
                if (parent < 0 || parent >= count) {
                    //root joint：起点是场景图中非 joint 祖先链的世界矩阵
                    //在 XNA row-vector 约定下，global = local * prefix，保证蒙皮结果与 IBM 同处 scene-root 空间
                    Matrix prefix = prefixes != null && (uint)j < (uint)prefixes.Length ? prefixes[j] : Matrix.Identity;
                    global[j] = local[j] * prefix;
                }
                else {
                    global[j] = local[j] * global[parent];
                }
            }
        }

        private static void BuildPalette(Model3DSkeleton skel, Matrix[] global, SkinningPalette palette) {
            Matrix[] ibm = skel.InverseBindMatrices;
            Matrix[] dst = palette.Matrices;
            int count = skel.JointCount;
            for (int j = 0; j < count; j++) {
                dst[j] = ibm[j] * global[j];
            }
        }

        private static float AdvanceTime(float current, float delta, float duration, bool loop) {
            if (duration <= 0f) {
                return 0f;
            }
            float next = current + delta;
            if (loop) {
                next %= duration;
                if (next < 0f) {
                    next += duration;
                }
                return next;
            }
            if (next < 0f) {
                return 0f;
            }
            if (next > duration) {
                return duration;
            }
            return next;
        }
    }
}
