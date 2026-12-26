namespace DesktopPallet.Host.Rendering;

/// <summary>
/// 一个声明式动画的运行状态。
/// 宿主只维护「这个动画现在走到哪了（相位）」：声明由组件给出（类型 + 速率 + 触发条件），
/// 渲染器用相位做通用变换；宿主不认识任何插件语义（黑胶、跑马灯只是 type 的两个取值）。
/// </summary>
internal sealed class AnimState
{
    /// <summary>动画稳定键：布局重建时用它把上一帧的相位续上（条目/元素顺序变化时不丢相位）。</summary>
    public string Key { get; set; } = "";
    /// <summary>动画类型（rotate / marquee / pulse …）；渲染器按此选择变换。</summary>
    public string Type { get; set; } = "";
    /// <summary>每拍推进量：rotate 为度，marquee/pulse 为相位（0..1）。</summary>
    public float Speed { get; set; }
    /// <summary>该动画当前是否运行（由触发条件决定；false 时相位冻结在当前位置）。</summary>
    public bool Running { get; set; } = true;
    /// <summary>当前相位：rotate 为 0..360 度，其余为 0..1。</summary>
    public float Phase { get; set; }
}

/// <summary>
/// 通用动画时钟：按拍（约 30fps）推进场景中所有动画的相位。
/// 没有任何活动动画时调用方应停表（不空转），保持空闲降载语义。
/// </summary>
internal static class AnimClock
{
    public const int IntervalMs = 33;

    /// <summary>推进一拍：对每个 Running 的动画按 Speed 累进相位（rotate 回绕到 360，其余回绕到 1）。</summary>
    public static void Step(IReadOnlyList<AnimState> list)
    {
        for (int i = 0; i < list.Count; i++)
        {
            var a = list[i];
            if (!a.Running) continue;
            if (a.Type == AnimType.Rotate)
                a.Phase = (a.Phase + a.Speed) % 360f;
            else
                a.Phase = (a.Phase + a.Speed) % 1f;
        }
    }

    public static bool AnyRunning(IReadOnlyList<AnimState> list)
    {
        for (int i = 0; i < list.Count; i++)
            if (list[i].Running) return true;
        return false;
    }
}

/// <summary>动画类型常量（声明值）。</summary>
internal static class AnimType
{
    public const string Rotate = "rotate";
    public const string Marquee = "marquee";
    public const string Pulse = "pulse";
}
