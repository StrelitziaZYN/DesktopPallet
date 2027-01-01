using System.Diagnostics;

namespace DesktopPallet.Host.Rendering;

/// <summary>
/// 帧间过渡调度器（R2）：按元素稳定 key 维护当前值，目标变化时从当前插值位置重新瞄准，
/// 只对发生变化的变换启动过渡；全部收敛后由窗口停表。不分配逐帧对象（状态池按 key 复用）。
/// 首帧直接到位、不做入场动画；旋转支持 wrap 周期（通常 360°）取最短路径。
/// </summary>
internal sealed class TransitionScheduler
{
    private sealed class State
    {
        public float CurR, CurS = 1f, CurTx, CurTy, CurO = 1f;
        public float RawTargetR, TargetR, TargetS = 1f, TargetTx, TargetTy, TargetO = 1f;
        public float FromR, FromS = 1f, FromTx, FromTy, FromO = 1f;
        public double StartMs;
        public int Ms;
        public string Easing = "linear";
        public bool Active;
    }

    private readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);
    private readonly HashSet<string> _alive = new(StringComparer.Ordinal);
    private readonly List<string> _dead = new();
    private readonly List<WidgetSceneElement> _tracked = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>是否仍有元素处于过渡中（决定宿主是否保持 16ms 过渡定时器）。</summary>
    public bool HasActive { get; private set; }

    /// <summary>本帧是否有插值变化或正好收敛（本帧必须绘制，避免跳过最终帧）。</summary>
    public bool NeedsRender { get; private set; }

    /// <summary>
    /// 用当前场景的元素目标值推进调度：新 key 直接到位；目标变化且有 transition 时启动过渡；
    /// 结果写回每个元素的 Runtime* 字段。每帧绘制前调用。
    /// </summary>
    public void Apply(WidgetScene scene)
    {
        double nowMs = _clock.Elapsed.TotalMilliseconds;
        _alive.Clear();
        _tracked.Clear();
        for (int i = 0; i < scene.Items.Count; i++)
        {
            var els = scene.Items[i].Elements;
            if (els == null) continue;
            for (int e = 0; e < els.Count; e++)
            {
                var el = els[e];
                if (!el.HasTransform) continue;
                _tracked.Add(el);
                _alive.Add(el.Key);
            }
        }
        // 清理本帧不再存在的 key（元素被移除或关闭了变换）。
        _dead.Clear();
        foreach (var kv in _states)
            if (!_alive.Contains(kv.Key)) _dead.Add(kv.Key);
        for (int i = 0; i < _dead.Count; i++) _states.Remove(_dead[i]);

        bool anyActive = false;
        bool anyChanged = false;
        for (int i = 0; i < _tracked.Count; i++)
        {
            var el = _tracked[i];
            if (!_states.TryGetValue(el.Key, out var st))
            {
                st = new State
                {
                    CurR = el.Rotate, CurS = el.Scale, CurTx = el.TranslateX, CurTy = el.TranslateY, CurO = el.TransformOpacity,
                    RawTargetR = el.Rotate, TargetR = el.Rotate, TargetS = el.Scale, TargetTx = el.TranslateX,
                    TargetTy = el.TranslateY, TargetO = el.TransformOpacity,
                };
                _states[el.Key] = st;
            }
            else
            {
                bool changed = Math.Abs(st.RawTargetR - el.Rotate) > 0.0005f
                    || Math.Abs(st.TargetS - el.Scale) > 0.0005f
                    || Math.Abs(st.TargetTx - el.TranslateX) > 0.0005f
                    || Math.Abs(st.TargetTy - el.TranslateY) > 0.0005f
                    || Math.Abs(st.TargetO - el.TransformOpacity) > 0.0005f;
                if (changed)
                {
                    if (el.TransitionMs > 0)
                    {
                        // 从当前插值位置重新瞄准；角度环绕时取最短路径。
                        st.FromR = st.CurR; st.FromS = st.CurS; st.FromTx = st.CurTx; st.FromTy = st.CurTy; st.FromO = st.CurO;
                        float targetR = el.Rotate;
                        if (el.Wrap > 0f)
                        {
                            float wrap = el.Wrap;
                            float delta = targetR - st.CurR;
                            delta %= wrap;
                            if (delta > wrap * 0.5f) delta -= wrap;
                            else if (delta < -wrap * 0.5f) delta += wrap;
                            targetR = st.CurR + delta;
                        }
                        st.RawTargetR = el.Rotate;
                        st.TargetR = targetR;
                        st.TargetS = el.Scale; st.TargetTx = el.TranslateX; st.TargetTy = el.TranslateY; st.TargetO = el.TransformOpacity;
                        st.StartMs = nowMs;
                        st.Ms = el.TransitionMs;
                        st.Easing = el.Easing;
                        st.Active = true;
                        anyChanged = true;
                    }
                    else
                    {
                        st.RawTargetR = el.Rotate; st.TargetR = el.Rotate;
                        st.TargetS = el.Scale; st.TargetTx = el.TranslateX; st.TargetTy = el.TranslateY; st.TargetO = el.TransformOpacity;
                        st.CurR = st.TargetR; st.CurS = st.TargetS; st.CurTx = st.TargetTx; st.CurTy = st.TargetTy; st.CurO = st.TargetO;
                        st.Active = false;
                    }
                }
            }

            if (st.Active)
            {
                double t = st.Ms > 0 ? (nowMs - st.StartMs) / st.Ms : 1.0;
                if (t >= 1.0)
                {
                    st.CurR = st.TargetR; st.CurS = st.TargetS; st.CurTx = st.TargetTx; st.CurTy = st.TargetTy; st.CurO = st.TargetO;
                    st.Active = false;
                    anyChanged = true;
                }
                else
                {
                    float k = Ease((float)Math.Max(0.0, t), st.Easing);
                    st.CurR = st.FromR + (st.TargetR - st.FromR) * k;
                    st.CurS = st.FromS + (st.TargetS - st.FromS) * k;
                    st.CurTx = st.FromTx + (st.TargetTx - st.FromTx) * k;
                    st.CurTy = st.FromTy + (st.TargetTy - st.FromTy) * k;
                    st.CurO = st.FromO + (st.TargetO - st.FromO) * k;
                    anyActive = true;
                    anyChanged = true;
                }
            }
            el.RuntimeRotate = st.CurR;
            el.RuntimeScale = st.CurS;
            el.RuntimeTranslateX = st.CurTx;
            el.RuntimeTranslateY = st.CurTy;
            el.RuntimeOpacity = st.CurO;
        }
        HasActive = anyActive;
        NeedsRender = anyActive || anyChanged;
    }

    private static float Ease(float t, string? easing)
    {
        t = Math.Clamp(t, 0f, 1f);
        switch ((easing ?? "").Trim().ToLowerInvariant())
        {
            case "easein": return t * t * t;
            case "easeout": { float u = 1f - t; return 1f - u * u * u; }
            case "easeinout": return t < 0.5f ? 4f * t * t * t : 1f - MathF.Pow(-2f * t + 2f, 3f) / 2f;
            default: return t;
        }
    }
}
