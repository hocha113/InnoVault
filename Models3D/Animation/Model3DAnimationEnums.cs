namespace InnoVault.Models3D.Animation
{
    /// <summary>动画的时间来源。两种模式均在绘制前按需采样姿态。</summary>
    public enum AnimationUpdateMode
    {
        /// <summary>由渲染器自动推进时间。</summary>
        Automatic,
        /// <summary>由调用方通过 Update、Tick 或直接设置 Time 推进时间。</summary>
        Manual,
    }

    /// <summary>
    /// 动画通道目标属性类型
    /// <br/>对应 glTF <c>animation.channels[*].target.path</c>
    /// </summary>
    public enum Model3DAnimationPath
    {
        /// <summary>
        /// 平移
        /// </summary>
        Translation,
        /// <summary>
        /// 旋转（四元数）
        /// </summary>
        Rotation,
        /// <summary>
        /// 缩放
        /// </summary>
        Scale,
        /// <summary>
        /// Morph target 权重
        /// <br/>当前版本暂不支持，加载阶段会被归并为无效通道
        /// </summary>
        Weights,
    }

    /// <summary>
    /// 动画采样器插值方式
    /// <br/>对应 glTF <c>animation.samplers[*].interpolation</c>
    /// </summary>
    public enum Model3DInterpolation
    {
        /// <summary>
        /// 阶梯插值（沿用前一个关键帧值，到下一个时间点突变）
        /// </summary>
        Step,
        /// <summary>
        /// 线性插值
        /// </summary>
        Linear,
        /// <summary>
        /// 立方样条插值
        /// <br/>按 glTF 的输入切线、值、输出切线做 Hermite 插值
        /// </summary>
        CubicSpline,
    }
}
