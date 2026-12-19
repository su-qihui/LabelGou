using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace LabelGou.App.Controls;

/// <summary>
/// 要按住满 <see cref="HoldSeconds"/> 秒才触发 Click/Command 的按钮；<see cref="HoldRequired"/> = false 时
/// 就是一颗普通按钮。
/// <para>
/// 用户 2026-12-19：「打印输送过程容易被打断……打断会弹窗，需要长按按键 2 秒才能停止输送打印」。
/// 所以打印输送中这颗按钮<strong>只认长按</strong>：普通单击、空格/回车、自动化点按一律不触发（<see cref="OnClick"/> 里吞掉）。
/// 满时长后还要<strong>松手</strong>才走真点击——确认框不会在鼠标还按着的时候弹出来。
/// </para>
/// <para>
/// 视觉反馈走三个只读依赖属性：<see cref="HoldProgress"/>（0~1，进度条用）、<see cref="HoldHint"/>
/// （"继续按住… 1.4 秒" / "松开即停止…"）与 <see cref="IsHolding"/>（进度与提示的显隐）。
/// </para>
/// </summary>
public sealed class LongPressButton : Button
{
    public static readonly DependencyProperty HoldRequiredProperty =
        DependencyProperty.Register(nameof(HoldRequired), typeof(bool), typeof(LongPressButton),
            new PropertyMetadata(true, OnHoldRequiredChanged));

    public static readonly DependencyProperty HoldSecondsProperty =
        DependencyProperty.Register(nameof(HoldSeconds), typeof(double), typeof(LongPressButton),
            new PropertyMetadata(2.0));

    private static readonly DependencyPropertyKey HoldProgressKey =
        DependencyProperty.RegisterReadOnly(nameof(HoldProgress), typeof(double), typeof(LongPressButton),
            new PropertyMetadata(0.0));

    public static readonly DependencyProperty HoldProgressProperty = HoldProgressKey.DependencyProperty;

    private static readonly DependencyPropertyKey HoldHintKey =
        DependencyProperty.RegisterReadOnly(nameof(HoldHint), typeof(string), typeof(LongPressButton),
            new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty HoldHintProperty = HoldHintKey.DependencyProperty;

    private static readonly DependencyPropertyKey IsHoldingKey =
        DependencyProperty.RegisterReadOnly(nameof(IsHolding), typeof(bool), typeof(LongPressButton),
            new PropertyMetadata(false));

    public static readonly DependencyProperty IsHoldingProperty = IsHoldingKey.DependencyProperty;

    private DispatcherTimer? _timer;
    private DateTime _startedAt;
    private bool _counting;
    private bool _satisfied;

    public LongPressButton()
    {
        // 派生类拿不到隐式 Button 样式（WPF 按精确类型找），这里挂回基类那份：
        // 专业版是 App.xaml 的全局样式，简洁版是窗级 SimpleTokens——按元素树动态解析，换肤也跟得上。
        SetResourceReference(StyleProperty, typeof(Button));
        // 任务跑完/命令失效时按钮会被禁用：按住的那半截不能留在那儿继续走
        IsEnabledChanged += (_, _) =>
        {
            if (!IsEnabled) ResetHold();
        };
    }

    /// <summary>true = 必须按住满时长再松手才触发；false = 普通按钮。</summary>
    public bool HoldRequired
    {
        get => (bool)GetValue(HoldRequiredProperty);
        set => SetValue(HoldRequiredProperty, value);
    }

    /// <summary>要按住的秒数，默认 2 秒。</summary>
    public double HoldSeconds
    {
        get => (double)GetValue(HoldSecondsProperty);
        set => SetValue(HoldSecondsProperty, value);
    }

    /// <summary>按住进度 0~1（只读，进度条绑它）。</summary>
    public double HoldProgress => (double)GetValue(HoldProgressProperty);

    /// <summary>按住过程中的提示（只读；没在按就是空串）。</summary>
    public string HoldHint => (string)GetValue(HoldHintProperty);

    /// <summary>此刻是不是正按着计时或已满时长等松手（只读，给进度条/提示的显隐用）。</summary>
    public bool IsHolding => (bool)GetValue(IsHoldingProperty);

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        if (IsEnabled && HoldRequired) BeginHold();
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (HoldRequired)
        {
            if (_satisfied && IsMouseOver)
            {
                // 满时长后松手 = 用户确认"我要停"：这时才走真点击（弹确认框时手上已经没有按着的键）
                ResetHold();
                base.OnClick();
            }
            else
            {
                ResetHold();   // 提前松手、或满时长但松在按钮外：都不算
            }
        }
        base.OnPreviewMouseLeftButtonUp(e);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        ResetHold();           // 拖出去/被别的窗口抢走：已满时长也不算数，必须松在按钮上
        base.OnLostMouseCapture(e);
    }

    /// <summary>
    /// 长按模式下吞掉所有"非长按"的点击来源：鼠标松手（ButtonBase 自己的那一次）、空格/回车、自动化 Invoke
    /// 都走这里。真正的动作在预览层松手时由 <see cref="OnPreviewMouseLeftButtonUp"/> 调 <c>base.OnClick()</c>。
    /// </summary>
    protected override void OnClick()
    {
        if (HoldRequired) return;
        base.OnClick();
    }

    private void BeginHold()
    {
        ResetHold();
        _counting = true;
        _startedAt = DateTime.UtcNow;
        SetValue(IsHoldingKey, true);
        SetValue(HoldProgressKey, 0.0);
        SetValue(HoldHintKey, $"按住不放，满 {HoldSeconds:0.#} 秒才停…");

        _timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += OnTimerTick;
        _timer.Start();
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (!_counting) return;
        // 按住时把指针拖出按钮 = 放弃（与普通按钮"拖出去再松开不算点击"一致）
        if (!IsMouseOver)
        {
            ResetHold();
            return;
        }
        AdvanceHold((DateTime.UtcNow - _startedAt).TotalSeconds);
    }

    private void AdvanceHold(double elapsedSeconds)
    {
        if (!_counting) return;

        var seconds = HoldSeconds <= 0 ? 0 : HoldSeconds;
        if (elapsedSeconds + 1e-6 >= seconds)
        {
            _counting = false;
            _satisfied = true;
            StopTimer();
            SetValue(HoldProgressKey, 1.0);
            SetValue(HoldHintKey, "松开即停止…");
            return;
        }

        SetValue(HoldProgressKey, Math.Clamp(elapsedSeconds / seconds, 0, 1));
        SetValue(HoldHintKey, $"继续按住… {seconds - elapsedSeconds:0.0} 秒");
    }

    private void ResetHold()
    {
        _counting = false;
        _satisfied = false;
        StopTimer();
        SetValue(IsHoldingKey, false);
        SetValue(HoldProgressKey, 0.0);
        SetValue(HoldHintKey, string.Empty);
    }

    private void StopTimer()
    {
        if (_timer is null) return;
        _timer.Stop();
        _timer.Tick -= OnTimerTick;
        _timer = null;
    }

    private static void OnHoldRequiredChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // 打印刚结束（HoldRequired 落回 false）时正按着的那半截不算数
        if (d is LongPressButton button && e.NewValue is false) button.ResetHold();
    }

    // 测试缝：计时器只是把"已经按住多久"喂进来，判据可以直接喂秒数（不依赖真实鼠标与真实 2 秒）；
    // 键盘/鼠标松手/自动化最终都汇到 OnClick，点击缝就直接走那一道闸；松手缝走预览层那条真出口。
    internal void BeginHoldForTests() => BeginHold();

    internal void AdvanceHoldForTests(double elapsedSeconds) => AdvanceHold(elapsedSeconds);

    internal bool HoldSatisfiedForTests => _satisfied;

    internal void ReleaseHoldForTests()
    {
        if (!_satisfied) { ResetHold(); return; }
        ResetHold();
        base.OnClick();
    }

    internal void ClickWithoutHoldForTests() => OnClick();
}