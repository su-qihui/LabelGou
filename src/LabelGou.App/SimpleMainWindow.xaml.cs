using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using LabelGou.App.Services;
using LabelGou.App.ViewModels;

namespace LabelGou.App;

/// <summary>
/// 简洁版壳窗（第 91 棒开这一刀，第 94 棒改成三栏）：<strong>左=这张表 / 中=预览（主导）/ 右=AI 指令岛</strong>，
/// 外加出纸全屏确认。左右两根栏随时开关、能拖宽，收起来中间自己补位（用户 2026-09-21 指着 Qoder 界面定的口径）。
/// <para><strong>它和主窗共享同一个 <see cref="MainViewModel"/> 实例</strong>（构造时递进来），
/// 所以两代界面之间没有"同步"这回事——只有一份状态。开关动作由主窗的「视图 → 简洁版工作台」发起；
/// 点「回专业版」才是关掉本窗把主窗掀回来，直接关窗 = 整个软件退出（<see cref="SwitchingToPro"/> 分这两种）。</para>
/// <para>本窗不许长出第二条业务路：打印/导出/翻页/缩放全是 VM 现成命令；
/// 左栏那张表与 ① 步共用 <see cref="PreviewGridColumns"/>（列名带斜杠也不许整列变空，§五-177）。</para>
/// </summary>
public partial class SimpleMainWindow : Window
{
    private readonly MainViewModel _vm;
    // 「编辑模板…」这件事归专业版那份唯一的实现（第 100 棒，A 案）：壳窗只递一句"主人是我"，
    // 守卫、内置模板存副本、保存后 ReloadTemplates 全在 MainWindow 那一处，不在这里抄第二份。
    private readonly Action<Window>? _editTemplate;
    private bool _leftOpen;
    private bool _rightOpen = true;
    private double _leftWidth = SimpleShellFlow.LeftPaneDefaultWidth;
    private double _rightWidth = SimpleShellFlow.RightPaneDefaultWidth;
    // 按下那一刻的起点（当时的宽 + 指针 X）——拖拽全程照它算**总位移**，不吃 DragDelta 的累计量（第 93 棒那条教训）
    private (double W, double X) _leftGrab;
    private (double W, double X) _rightGrab;
    // 中间那张纸自动显示全（用户 2026-09-21 ④）。默认开着；点 −/＋ 就交回他手上，点「适应」再要回来。
    private bool _autoFit = true;
    // 顶栏「首页」那颗钮按下去的状态（还没导数据时首页本来就在，不需要它）
    private bool _homeToggled;
    // 这一身深浅色（第 98 棒）：唯一来源是他点的那一颗，没记过就是浅色——系统的深浅设置不再插手。
    // ☀/☾ 写成转义：这两个字形跟中文混排时肉眼分不出 U+263D 还是 U+263E，转义不会骗人。
    private bool _dark;
    private const string SunGlyph = "\u2600";     // ☀ = 浅色
    private const string MoonGlyph = "\u263E";    // ☾ = 深色

    /// <summary>指令岛的宿主：主窗把 AI 面板本体搬进这里（<see cref="SimpleShellFlow.Park"/>）。</summary>
    public ContentControl IslandHost => Island;

    /// <summary>左栏（这张表）开没开。判据与测试都读这一处，不另存第二份。</summary>
    public bool LeftPaneOpen => _leftOpen;

    /// <summary>右栏（AI）开没开。</summary>
    public bool RightPaneOpen => _rightOpen;

    /// <summary>中间预览是不是"自动显示全"（第 95 棒④）。手动 −/＋ 会把它关掉。</summary>
    public bool AutoFitPreview => _autoFit;

    /// <summary>这扇窗是被「回专业版」关掉的，还是用户直接关窗：前者要把主窗掀回来，后者整个软件退出（用户 2026-09-21：关两次不算关完）。</summary>
    public bool SwitchingToPro { get; private set; }

    public SimpleMainWindow(MainViewModel vm, Action<Window>? editTemplate = null)
    {
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        _editTemplate = editTemplate;
        InitializeComponent();
        // 深浅色只认他点过的那一颗（第 98 棒：系统设置不再当默认，没记过就是浅色）。
        // 放在 InitializeComponent 之后才有效——样式里的颜色一律走 DynamicResource，晚压进去也追得上。
        _dark = _vm.LoadDarkMode();
        SimpleTheme.ApplyInto(this, _dark);
        RefreshThemeButton();
        // 简洁版给短标题：主窗那句（含五步向导提示）不该原样搬来——壳窗没有五步摊开的样子
        Title = $"LabelGou 简洁版 · v{AppInfo.Version}";
        DataContext = _vm;
        // 两根栏上次多宽、开没开（0 / null = 没记过 = 默认档：左关右开，中间才留得住看纸的地方）
        var (leftW, rightW, leftOpen, rightOpen) = _vm.LoadShellPanes();
        _leftWidth = SimpleShellFlow.ClampLeftPaneWidth(leftW > 0 ? leftW : SimpleShellFlow.LeftPaneDefaultWidth);
        _rightWidth = SimpleShellFlow.ClampRightPaneWidth(rightW > 0 ? rightW : SimpleShellFlow.RightPaneDefaultWidth);
        _leftOpen = leftOpen ?? false;
        _rightOpen = rightOpen ?? true;
        // 第 102 棒：那两档小调优从设置里读回来（没记过 = 56 / 248，界面上一个像素都不变）。
        // 卡片宽走一份窗级资源：海报墙那个 DataTemplate 吃 DynamicResource，设置关掉时改一次值就全墙跟。
        _paperMargin = _vm.LoadPaperMargin();
        Resources["PosterCardWidthKey"] = _vm.LoadPosterCardWidth();
        ApplyPaneLayout();
        // 整版控件靠回调取标签版面（Func 没法在 XAML 里绑）——与主窗同一句接线，不开第二套取数
        ShellSheetView.LayoutProvider = index => _vm.Sheet.LayoutFor(index);
        TableToggleBtn.Click += (_, _) => SetLeftPane(SimpleShellFlow.TogglePane(_leftOpen));
        TableCloseBtn.Click += (_, _) => SetLeftPane(false);
        AiToggleBtn.Click += (_, _) => SetRightPane(SimpleShellFlow.TogglePane(_rightOpen));
        AiCloseBtn.Click += (_, _) => SetRightPane(false);
        HomeBtn.Click += (_, _) =>
        {
            _homeToggled = !_homeToggled;
            RefreshHome();
        };
        ThemeToggleBtn.Click += (_, _) => SetDarkMode(!_dark);
        EditTemplateBtn.Click += (_, _) => _editTemplate?.Invoke(this);
        EditTemplateBtn.IsEnabled = _editTemplate is not null;   // 没人接就别摆一颗点了没反应的钮（§五-80 那一族）
        SettingsBtn.Click += (_, _) => OpenSettings();
        LeftSplitThumb.DragStarted += (_, _) => _leftGrab = (LeftPane.Width, Mouse.GetPosition(Stage).X);
        LeftSplitThumb.DragDelta += (_, _) =>
        {
            _leftWidth = SimpleShellFlow.ClampLeftPaneWidth(_leftGrab.W + (Mouse.GetPosition(Stage).X - _leftGrab.X));
            ApplyPaneLayout();
        };
        RightSplitThumb.DragStarted += (_, _) => _rightGrab = (RightPane.Width, Mouse.GetPosition(Stage).X);
        RightSplitThumb.DragDelta += (_, _) =>
        {
            // 右栏钉在右边：往右拖是**变窄**，所以位移取反
            _rightWidth = SimpleShellFlow.ClampRightPaneWidth(_rightGrab.W - (Mouse.GetPosition(Stage).X - _rightGrab.X));
            ApplyPaneLayout();
        };
        PrintAskBtn.Click += (_, _) => PrintOverlay.Visibility = Visibility.Visible;
        PrintBackBtn.Click += (_, _) => PrintOverlay.Visibility = Visibility.Collapsed;
        BackToProBtn.Click += (_, _) =>
        {
            SwitchingToPro = true;
            Close();
        };
        _vm.PropertyChanged += OnVmPropertyChanged;
        Loaded += (_, _) =>
        {
            // 直达简洁版的用户第一次开「打印整版」，打印机下拉不能是空的——主窗那句预热在这条路上不会跑，这里补一次
            Dispatcher.BeginInvoke(new Action(_vm.Export.WarmUpPrinters), System.Windows.Threading.DispatcherPriority.Background);
        };
        Closing += (_, _) => _vm.SaveShellPanes(_leftWidth, _rightWidth, _leftOpen, _rightOpen);
        RefreshFlow();
        RefreshHome();
        AppLog.Info("简洁版壳窗已构造（与专业版共享同一份 MainViewModel）");
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.StepIndex)) RefreshFlow();
        // 导完数据首页就该让位给预览（第 97 棒 A 案：预览才是工作台）
        if (e.PropertyName == nameof(MainViewModel.HasData)) RefreshHome();
    }

    /// <summary>首页在不在中间那一格：判据归 <see cref="SimpleShellFlow.HomeShown"/>，这里只画。</summary>
    private void RefreshHome()
        => HomePanel.Visibility = SimpleShellFlow.HomeShown(_vm.HasData, _homeToggled)
            ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>顶栏那颗「编辑模板…」有没有人接（第 100 棒）。没人接就是颗假旋钮——判据读这一处。</summary>
    public bool CanEditTemplate => _editTemplate is not null;

    /// <summary>首页可见性（判据与测试都读这一处）。</summary>
    public bool HomeVisible => HomePanel.Visibility == Visibility.Visible;

    /// <summary>这一身深浅色（判据与测试都读这一处，状态只存这一份）。</summary>
    public bool DarkMode => _dark;

    /// <summary>换到那一身：当场加/摘深色调色板 + 落盘（不等关窗）。点钮和启动时恢复走的是同一条路。</summary>
    public void SetDarkMode(bool dark)
    {
        _dark = dark;
        // 先拍旧那一身，再换皮——顺序反了拍到的就是新皮，淡出时看不出任何过渡
        var before = CaptureLook();
        SimpleTheme.ApplyInto(this, dark);
        _vm.SaveDarkMode(dark);
        RefreshThemeButton();
        // 活件流那四颗点的颜色是代码里现取 brush 涂上去的（不是 DynamicResource）——不重涂会留着旧那一身
        RefreshFlow();
        PlayDissolve(before);
    }

    /// <summary>换肤溶解走多长（跟栏弹入同一档手感：180ms，快得看得见、慢到不挡事）。</summary>
    private const int ThemeFadeMs = 180;

    /// <summary>把画面现在这一身拍成一张图。拍不到（还没 Show、DPI 拿不到、显存抽风）就返回 null——
    /// 那时换皮照旧生效，只是少了那一下溶解，不该为此把功能扣住。</summary>
    private ImageSource? CaptureLook()
    {
        var w = RootGrid.ActualWidth;
        var h = RootGrid.ActualHeight;
        if (!RootGrid.IsLoaded || w < 1 || h < 1) return null;
        try
        {
            var scale = VisualTreeHelper.GetDpi(RootGrid).PixelsPerDip;
            var frame = new RenderTargetBitmap((int)Math.Ceiling(w * scale), (int)Math.Ceiling(h * scale),
                                               96 * scale, 96 * scale, PixelFormats.Pbgra32);
            frame.Render(RootGrid);
            frame.Freeze();
            return frame;
        }
        catch (Exception ex)
        {
            AppLog.Warning($"换肤过渡拍不到画面，这一身直接切过去：{ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private void PlayDissolve(ImageSource? snapshot)
    {
        if (snapshot is null) return;
        ThemeFade.Source = snapshot;
        ThemeFade.Opacity = 1;
        ThemeFade.Visibility = Visibility.Visible;
        var anim = new DoubleAnimation(0d, new Duration(TimeSpan.FromMilliseconds(ThemeFadeMs)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        anim.Completed += (_, _) =>
        {
            ThemeFade.Visibility = Visibility.Collapsed;
            ThemeFade.BeginAnimation(UIElement.OpacityProperty, null);   // 动画收手，别把 Opacity 一直锁在 0
            ThemeFade.Source = null;                                     // 这张图是整窗大小，别留在内存里
        };
        ThemeFade.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    /// <summary>钮上的图案说的是"现在在哪一身"，不是"点过去会变成什么"（用户 2026-09-22 的语序）。</summary>
    private void RefreshThemeButton()
    {
        ThemeToggleBtn.Content = _dark ? MoonGlyph : SunGlyph;
        ThemeToggleBtn.ToolTip = _dark ? "当前深色 · 点一下换回浅色" : "当前浅色 · 点一下换深色";
    }

    /// <summary>
    /// 「设置…」（第 102 棒）：模态开一扇，关掉那一刻一次性落回——留白改了就重新自适应一次，
    /// 卡片宽改了就换那份窗级资源让整面海报墙跟着走。取消什么都不动。
    /// </summary>
    private void OpenSettings()
    {
        var dlg = new SimpleSettingsWindow(_vm, _dark) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        _paperMargin = dlg.PaperMargin;
        Resources["PosterCardWidthKey"] = dlg.PosterCardWidth;
        _vm.SaveShellTweaks(dlg.PaperMargin, dlg.PosterCardWidth);
        if (_autoFit) FitNow();
        AppLog.Info($"设置已更新：纸张留白 {dlg.PaperMargin:0}px、海报墙卡片宽 {dlg.PosterCardWidth:0}px");
    }

    private void OnDropZoneClick(object sender, RoutedEventArgs e) => _vm.OpenFileCommand.Execute(null);

    /// <summary>海报墙点一下＝换模板：走专业版同一颗 <c>SelectedTemplate</c>，不在壳窗里另开第二条选模板路。</summary>
    private void OnPosterCardClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not PosterCard card) return;
        var option = _vm.TemplateOptions.FirstOrDefault(t => t.Id == card.Id);
        if (option is null) return;
        _vm.SelectedTemplate = option;
        AppLog.Info($"首页海报墙换上模板：{card.Name}（{card.SizeText}）");
    }

    private void OnHomeDragOver(object sender, DragEventArgs e)
    {
        var ok = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        if (ok) DropZone.BorderBrush = (Brush)Resources["BrandBrush"]!;
    }

    private void OnHomeDragLeave(object sender, DragEventArgs e) => DropZone.BorderBrush = (Brush)Resources["LineBrush"]!;

    /// <summary>扔进来一份表：交给 <see cref="MainViewModel.TryOpenFileAt"/>——与对话框完全同一条导入链。</summary>
    private void OnHomeDrop(object sender, DragEventArgs e)
    {
        DropZone.BorderBrush = (Brush)Resources["LineBrush"]!;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files) return;
        if (!_vm.TryOpenFileAt(files[0])) return;
        _homeToggled = false;
        RefreshHome();
    }

    /// <summary>
    /// 按 <see cref="SimpleShellFlow"/> 的判据刷活件流四节点：过了的绿、正在的蓝且加粗、没轮到的灰。
    /// <para>档位算式不在这里——窗口只负责把算出来的档画上去，判据归静态方法（测试读得到）。</para>
    /// </summary>
    private void RefreshFlow()
    {
        var brand = (Brush)Resources["BrandBrush"];
        var ok = (Brush)Resources["OkBrush"];
        var line = (Brush)Resources["LineBrush"];
        var ink = (Brush)Resources["InkBrush"];
        var sub = (Brush)Resources["SubInkBrush"];
        for (var node = 0; node < SimpleShellFlow.NodeCount; node++)
        {
            var dot = (System.Windows.Shapes.Ellipse)FindName($"FlowDot{node}")!;
            var label = (TextBlock)FindName($"FlowLabel{node}")!;
            switch (SimpleShellFlow.StateOf(_vm.StepIndex, node))
            {
                case SimpleShellFlow.NodeState.Done:
                    dot.Fill = ok; label.Foreground = ok; label.FontWeight = FontWeights.Normal;
                    break;
                case SimpleShellFlow.NodeState.Now:
                    dot.Fill = brand; label.Foreground = brand; label.FontWeight = FontWeights.Bold;
                    break;
                default:
                    dot.Fill = line; label.Foreground = sub; label.FontWeight = FontWeights.Normal;
                    break;
            }
        }
    }

    /// <summary>左栏开关：收起时占 0（连竖柄一起藏），中间那格自己补位——用户 2026-09-21 要的就是
    /// 「左右可以随时关闭或开启，中间为主导界面」。</summary>
    private void SetLeftPane(bool open)
    {
        _leftOpen = open;
        ApplyPaneLayout(animate: true);
    }

    private void SetRightPane(bool open)
    {
        _rightOpen = open;
        ApplyPaneLayout(animate: true);
    }

    /// <summary>把两根栏的开关与宽度落到版面上。占多宽这件事归 <see cref="SimpleShellFlow.PaneRevealWidth"/>（判据读得到），这里只画。</summary>
    private void ApplyPaneLayout(bool animate = false)
    {
        LeftPane.Width = _leftWidth;
        RightPane.Width = _rightWidth;
        RevealTo(LeftPaneReveal, SimpleShellFlow.PaneRevealWidth(_leftWidth, _leftOpen), _leftOpen, animate);
        RevealTo(RightPaneReveal, SimpleShellFlow.PaneRevealWidth(_rightWidth, _rightOpen), _rightOpen, animate);
        // 竖柄跟着栏走：栏收起就没有"这一格的边"可拖了（想再开走顶栏那颗钮）
        LeftSplitThumb.Visibility = _leftOpen ? Visibility.Visible : Visibility.Collapsed;
        RightSplitThumb.Visibility = _rightOpen ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>弹入/弹出一帧一帧走：过渡打在 Reveal 那层（两侧列宽是 Auto，跟着它走），
    /// 栏本体钉在目标宽上被裁边——所以内容不重排，只是从屏幕外一点点推进来（用户 2026-09-21 ①：
    /// 「应该是从屏幕外弹进画面的感觉」）。收起时等动画走完再藏，免得半路 Visibility 把它掐断。</summary>
    /// <summary>弹入/弹出一帧一帧走：过渡打在 Reveal 这层（两侧列宽是 Auto，跟着它走），
    /// 栏本体钉在目标宽上贴边对齐——内容不重排，是一点点从屏幕边缘外被露出来（用户 2026-09-21 ①：
    /// 「应该是从屏幕外弹进画面的感觉」）。裁边只在动画这几帧开：停住时关掉，白卡那圈投影才是完整的。</summary>
    private static void RevealTo(Border reveal, double target, bool open, bool animate)
    {
        if (!animate || !reveal.IsLoaded || Math.Abs(reveal.Width - target) < 0.5)
        {
            reveal.Width = target;
            reveal.ClipToBounds = false;      // 停着的时候不裁：白卡那圈投影是完整的（用户 2026-09-21 圈出来"外框被切平"）
            reveal.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        if (open) reveal.Visibility = Visibility.Visible;
        reveal.ClipToBounds = true;           // 只在弹入/弹出这几帧里裁边——内容不重排，是一点点被露出来
        var anim = new DoubleAnimation(target, new Duration(TimeSpan.FromMilliseconds(180)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        anim.Completed += (_, _) =>
        {
            reveal.ClipToBounds = false;
            if (!open) reveal.Visibility = Visibility.Collapsed;
        };
        reveal.BeginAnimation(FrameworkElement.WidthProperty, anim);
        reveal.Width = target;      // 本地值也落到目标：动画收手后不会弹回旧数
    }

    /// <summary>预览那一格尺寸变了（开关栏、拖竖柄、改窗口）→ 报视口宽 + 走专业版同一条自适应
    /// （<see cref="MainViewModel.FitTo"/>，留 24 像素边）。壳窗压根没接这条线，纸才会被裁一半。</summary>
    private void OnPreviewHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _vm.SetPreviewViewport(PreviewHost.ActualWidth);
        if (_autoFit) FitNow();
    }

    /// <summary>
    /// 纸要"看得全也看得出台面"：`FitTo` 自己只留 24 像素，用户 2026-09-21 说再小一点点、
    /// 纸张边框要多看见一些——这里替壳窗多要一份边（专业版那条 24 一个字不动，两版各有各的口味）。
    /// 第 102 棒起这一档可以在「设置…」里调，默认仍是 56。
    /// </summary>
    private double PaperFitMargin => _paperMargin;

    private double _paperMargin = SimpleShellFlow.PaperMarginDefault;

    private void FitNow()
        => _vm.FitTo(PreviewHost.ActualWidth - PaperFitMargin, PreviewHost.ActualHeight - PaperFitMargin);

    private void OnFitClick(object sender, RoutedEventArgs e)
    {
        _autoFit = true;
        FitNow();
    }

    /// <summary>手动 −/＋ 就是"这一下我自己定"：自动显示全就此让位，点「适应」按回去。</summary>
    private void OnManualZoomClick(object sender, RoutedEventArgs e) => _autoFit = false;

    /// <summary>① 步那张表的列在这里也是自动生成的——换绑口径必须与主窗同一份（§五-177）。</summary>
    private void TableGrid_AutoGeneratingColumn(object? sender, DataGridAutoGeneratingColumnEventArgs e)
        => PreviewGridColumns.AutoGenerating(sender, e);

    /// <summary>
    /// 关壳窗分两种：<strong>「回专业版」是换窗口不是退出</strong>（打印照旧在跑，不许拦）；
    /// 直接关窗才是整个软件退出——打印输送中一律拦下（第 110 棒），导出仍问一句（第 90 棒③同款文案）。
    /// </summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (SwitchingToPro)
        {
            base.OnClosing(e);      // 换窗口：SaveShellPanes 照旧，不弹任何框
            return;
        }

        if (_vm.Export.IsPrinting)
        {
            // 停止键在出纸全屏确认那一层：先把那层打开，他照着提示就能按到它
            PrintOverlay.Visibility = Visibility.Visible;
            MessageBox.Show(this, ExportViewModel.ComposeExitBlockedDuringPrintText(),
                "LabelGou 正在输送打印", MessageBoxButton.OK, MessageBoxImage.Warning);
            e.Cancel = true;
            AppLog.Info("简洁版：打印输送中点了关闭：拦下不退出（要停必须长按「停止输送」满 2 秒并确认）");
            return;
        }

        if (_vm.Export.IsBusy)
        {
            var answer = MessageBox.Show(this,
                ExportViewModel.ComposeExitDuringJobText(_vm.Export.RunningJob),
                "LabelGou 正在输出", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.OK)
            {
                e.Cancel = true;
                return;
            }
            _vm.Export.Cancel();
            AppLog.Info("用户在输出任务进行中确认关闭简洁版壳窗：已请求停止当前任务");
        }
        base.OnClosing(e);
    }
}
