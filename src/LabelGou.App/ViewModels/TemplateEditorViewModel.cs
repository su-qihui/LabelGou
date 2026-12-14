using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LabelGou.App.Mvvm;
using LabelGou.App.Rendering;
using LabelGou.App.Services;
using LabelGou.Core.Barcodes;
using LabelGou.Core.Colors;
using LabelGou.Core.Data;
using LabelGou.Core.Editing;
using LabelGou.Core.Layout;
using LabelGou.Core.Marks;
using LabelGou.Core.Templates;
using LabelGou.Core.Units;

namespace LabelGou.App.ViewModels;

/// <summary>
/// B 类模板编辑器的大脑：持有在编模板、选中项、撤销栈、实时校验结果，
/// 并把画布上的鼠标动作翻译成 <see cref="EditGeometry"/> 的毫米运算。
/// <para>
/// 分工原则：<strong>所有几何判断在 Core，本类只管状态与命令，控件只管像素与鼠标事件</strong>。
/// 这样"拖动会不会印出界"这类问题能靠单测覆盖，不依赖手点。
/// </para>
/// </summary>
public sealed class TemplateEditorViewModel : ObservableObject
{
    private readonly TemplateStore _store;
    private readonly TemplateHistory _history = new();
    private readonly LabelTemplate _template;
    private string? _savedFileName;
    private bool _suppressCapture;

    private DragMode _dragMode = DragMode.None;
    private int _dragIndex = -1;
    private ResizeHandle _dragHandle = ResizeHandle.None;
    private TemplateElement? _dragSnapshot;
    private (double X, double Y) _dragStart;

    private string _name;
    private string _note;
    private double _widthMm;
    private double _heightMm;
    private double _paddingMm;
    private double _borderMm;
    private ElementRow? _selectedRow;
    private string _statusText = "拖一拖看效果，改完记得保存。";
    private bool _showGrid = true;
    private bool _snapEnabled = true;
    private bool _snapToGrid = true;
    private double _gridStepMm = 1;
    private bool _showPreviewText = true;
    private bool _showElementBoxes = true;
    private bool _showCenterLines = true;
    private IReadOnlyList<GuideLine> _activeGuides = Array.Empty<GuideLine>();

    public TemplateEditorViewModel(LabelTemplate working, TemplateStore store, string? savedFileName = null)
    {
        _template = working ?? throw new ArgumentNullException(nameof(working));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _savedFileName = savedFileName;
        _name = working.Name;
        _note = working.Note;
        _widthMm = working.WidthMm;
        _heightMm = working.HeightMm;
        _paddingMm = working.PaddingMm;
        _borderMm = working.BorderMm;

        RefreshElements();
        RebuildSample();
        RecomputeIssues();
        BuildCommands();
    }

    /// <summary>
    /// 弹窗里报给用户的那个文件名（第 57 棒）：存过就是磁盘上的那份，<strong>还没存过</strong>就报
    /// 「保存后会得到的名字」——名字只认 <see cref="TemplateStore.MakeFileName"/> 这一处算法，不在这里再拼一遍。
    /// </summary>
    internal string DocumentFileName => IsSnapshotMode
        // 定稿不落盘，退出弹窗里报一个"不会存在的文件名"就是骗人（第 57 棒那句问话在这要换成说的是哪一张）。
        ? Snapshot!.Title + "（单张定稿，不写进模板库）"
        : _savedFileName ?? TemplateStore.MakeFileName(_template);

    // ---------- 第 73 棒 · 单张定稿模式 ----------

    /// <summary>
    /// 非 null 就是<strong>只改这一张</strong>：保存写回主窗的行定稿，一个字节都不进模板库。
    /// <para>为什么要有这个模式（用户 2026-09-16）：「我理解的单张编辑是对那一张进行更改编辑而不是全部，
    /// 目前就是我在单张编辑更改后还是进行全部跟随了」。第 70 棒那一步只做到"画布照这一行的数据画"，
    /// 保存仍写库里的模板，所以跟着变的是全部——差的不是手势，是一份能挂在这一行上的版式副本。</para>
    /// </summary>
    internal MainViewModel.RowSnapshotTarget? Snapshot { get; set; }

    /// <summary>定稿模式下要顶在元素上的一句提醒（烤成空白的占位符）。</summary>
    internal IReadOnlyList<string>? SnapshotWarnings { get; set; }

    public bool IsSnapshotMode => Snapshot is not null;

    /// <summary>
    /// 标签宽高与另存副本在定稿模式下不许动：<c>ImpositionEngine.Build</c> 只吃
    /// 一个标量尺寸，改了这一张的宽高就会让整版的格子与实际画出来的对不上（多一页或装不下），
    /// 而"另存为副本"会把写死的字带进模板库，别的行拿它去印就全印成这一行的货。
    /// </summary>
    public bool SizeFieldsLocked => IsSnapshotMode;

    /// <summary>顶栏那两格与模板名绑 <c>IsEnabled</c> 用（窗口里没有布尔取反转换器，提示条那个只管显示）。</summary>
    public bool SizeFieldsEditable => !IsSnapshotMode;

    /// <summary>「另存为副本」那颗按钮的可点性：定稿模式里它是灰的，原因写在按钮的 ToolTip 与顶栏提示里。</summary>
    public bool SaveAsCopyEnabled => !IsSnapshotMode;

    /// <summary>顶栏那句"现在改的是谁"。</summary>
    public string ScopeNote => IsSnapshotMode
        ? $"正在改的是 {Snapshot!.Title} 这一张：保存只影响它，不写模板库，标签尺寸不能改。"
        : "正在改的是这份模板本身：用它的标签会一起变。";

    /// <summary>定稿保存成功（主窗据此写回行定稿并刷新预览）。</summary>
    internal event Action<LabelTemplate>? SnapshotSaved;

    private MarkRecord? _previewRecord;

    /// <summary>
    /// 画布上"印出来长什么样"那一层用的记录（第 59 棒③，用户：「条码在外栏设置好时，内部要显示表格里
    /// 第一个条码，而不是『EAN-13 只能编…』那句错误」）。主窗口打开编辑器时把表里第一行递进来；
    /// 没递（还没导表、或单测直接 new）就退回 <see cref="TemplateSample"/> 编的样例值。
    /// <para>为什么非得递真值：<c>TemplateSample</c> 给 <c>{{col:X}}</c> 补的是<strong>列名本身</strong>——
    /// 文字行看着挺像那么回事，条码却拿"国际条码"四个字去编 EAN-13，当场被判"只能编数字"，
    /// 画布上就只剩那句红字（他截图里那条）。</para>
    /// </summary>
    public MarkRecord? PreviewRecord
    {
        get => _previewRecord;
        set
        {
            if (Set(ref _previewRecord, value))
            {
                RebuildSample();
                RecomputeIssues();     // 画布换了真值，问题列表也得跟着按同一份重量（否则一边真一边假）
            }
        }
    }

    /// <summary>画布需要重绘。</summary>
    public event Action? CanvasChanged;

    /// <summary>当前这份保存成功（主窗口据此刷新模板列表，编辑器也可以安心关窗）。</summary>
    public event Action<LabelTemplate>? Saved;

    /// <summary>
    /// 另存出了一份新副本。与 <see cref="Saved"/> 的语义分开：库里多了一个模板，
    /// 但当前这份的未保存改动并没存进去，不能顺手把「关窗不必再问」的守卫解掉。
    /// </summary>
    public event Action<LabelTemplate>? SavedAsCopy;

    /// <summary>需要弹窗级别提醒的错误。</summary>
    public event Action<string>? ErrorRaised;

    /// <summary>
    /// 存盘被校验拦下时问那一句（<strong>确定／跳过</strong>，第 60 棒②）：返回 true＝这些问题先不管、照样存盘。
    /// <para>留成可替换：没接（单测、别的宿主）就还是老行为——拦住不存，只报问题。</para>
    /// </summary>
    internal Func<IReadOnlyList<string>, bool>? AskSkipIssues { get; set; }

    /// <summary>请求关闭窗口（由 View 执行）。</summary>
    public event Action? CloseRequested;

    public LabelTemplate Template => _template;

    public bool IsBuiltInSource { get; set; }

    public ObservableCollection<ElementRow> Elements { get; } = new();

    /// <summary>
    /// 图层列表显示用的那份次序（第 59 棒④）：<strong>最上面的对象排在最上面</strong>——照 CorelDRAW 的
    /// 「对象管理器」，也照用户的直觉（他报「编辑面板显示在上面的，外面预览却画在下面 ✗」）。
    /// <para>只是显示次序，<see cref="Elements"/> 的落位下标不动（0 = 最底层 = 最先画），
    /// 所以五出口、命令、命中、撤销全都不必翻；拖动落位经 <see cref="MoveLayerToRow"/> 翻译回下标。</para>
    /// </summary>
    public IReadOnlyList<ElementRow> LayerRows { get; private set; } = Array.Empty<ElementRow>();

    /// <summary>
    /// 「插入字段」下拉的候选：标准字段 + 内置计算量；接上当前表之后（<see cref="SetColumnHeaders"/>）
    /// 再加一组「表格 A列 · 表头」。
    /// </summary>
    public ObservableCollection<FieldOption> FieldOptions { get; } = new(BuildFieldOptions());

    /// <summary>
    /// 把当前表的列接进「插入字段」下拉（2026-12-14，用户：「模板编辑里添加自动映射A列B列C列等，
    /// 这样人跟直观的能映射对应列」）。没导表就什么都不加。
    /// <para>令牌写 <c>col:列号</c>——映射层给每一列都留了这份别名键，手输 <c>{{col:B}}</c> 早就能用，
    /// 只是下拉里没有，得人去记那个写法。<strong>表头占先</strong>：真有一列表头就叫 "B" 时那个键归它，
    /// 这一列改用表头原样，别的列才用列号。</para>
    /// </summary>
    public void SetColumnHeaders(IReadOnlyList<string>? headers)
    {
        foreach (var option in FieldOptions.Where(o => o.IsColumn).ToList()) FieldOptions.Remove(option);
        if (headers is null || headers.Count == 0) return;

        var namedByHeader = new HashSet<string>(
            headers.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()),
            StringComparer.OrdinalIgnoreCase);

        for (var c = 0; c < headers.Count; c++)
        {
            var header = headers[c] ?? string.Empty;
            var letter = HeaderRowDetector.ColumnLetter(c);
            var token = namedByHeader.Contains(letter) && !string.IsNullOrWhiteSpace(header)
                ? "col:" + header
                : "col:" + letter;
            var shown = string.IsNullOrWhiteSpace(header) ? "（这一列没有表头）" : ColumnLabel.SingleLine(header);
            FieldOptions.Add(new FieldOption(token, $"表格 {letter} 列 · {shown}", IsColumn: true));
        }
    }

    /// <summary>本机已安装的系统字体名，属性面板「字体」下拉用。枚举一次即可（字体不会中途变）。</summary>
    public IReadOnlyList<string> SystemFonts { get; } = BuildSystemFonts();

    private FieldOption? _selectedFieldOption;

    /// <summary>「插入字段」下拉的当前项。</summary>
    public FieldOption? SelectedFieldOption
    {
        get => _selectedFieldOption;
        set => Set(ref _selectedFieldOption, value);
    }

    public IReadOnlyList<GuideLine> ActiveGuides => _activeGuides;

    /// <summary>样例数据排出来的版面，画布据此画出"印出来长什么样"。</summary>
    public LabelLayout SampleLayout { get; private set; } = new();

    public ICommand AddTextCommand { get; private set; } = null!;

    /// <summary>「条码」工具（第 55 棒）：没有条码就放一只 Code128 占位供摆位，已有就选中来调。</summary>
    public ICommand AddBarcodeCommand { get; private set; } = null!;
    public ICommand AddImageCommand { get; private set; } = null!;

    /// <summary>粘贴剪贴板里的图片或文字（第 81 棒⑤，与 Ctrl+V 同一个命令）。</summary>
    public ICommand PasteCommand { get; private set; } = null!;
    public ICommand RemoveCommand { get; private set; } = null!;
    public ICommand DuplicateCommand { get; private set; } = null!;
    public ICommand BringToFrontCommand { get; private set; } = null!;
    public ICommand SendToBackCommand { get; private set; } = null!;
    public ICommand MoveUpCommand { get; private set; } = null!;
    public ICommand MoveDownCommand { get; private set; } = null!;
    public ICommand UndoCommand { get; private set; } = null!;
    public ICommand RedoCommand { get; private set; } = null!;
    public ICommand SaveCommand { get; private set; } = null!;
    public ICommand SaveAsCopyCommand { get; private set; } = null!;
    public ICommand RevertCommand { get; private set; } = null!;
    public ICommand InsertFieldCommand { get; private set; } = null!;
    public RelayCommand AlignCommand { get; private set; } = null!;

    /// <summary>第 46 棒：永不折行的文字可能排到纸外，一键把字号与位置收回内容区。</summary>
    public RelayCommand ShrinkIntoLabelCommand { get; private set; } = null!;
    public RelayCommand PaddingCommand { get; private set; } = null!;

    // ---------- 模板级属性 ----------

    public string Title => IsSnapshotMode
        ? $"单张定稿：{Snapshot!.Title}（只改这一张）"
        : IsBuiltInSource
            ? $"编辑模板（内置模板的副本）：{_template.Name}"
            : $"编辑模板：{_template.Name}";

    public string Name
    {
        get => _name;
        set
        {
            if (Set(ref _name, value))
            {
                Capture();
                _template.Name = string.IsNullOrWhiteSpace(value) ? "未命名模板" : value.Trim();
                Raise(nameof(Title));
                Touch();
            }
        }
    }

    public string Note
    {
        get => _note;
        set
        {
            if (Set(ref _note, value))
            {
                Capture();
                _template.Note = value;
                Touch();
            }
        }
    }

    public double WidthMm
    {
        get => _widthMm;
        set
        {
            if (Set(ref _widthMm, value))
            {
                Capture();
                _template.WidthMm = Math.Max(1, value);
                ClampAllElements();
                Touch();
            }
        }
    }

    public double HeightMm
    {
        get => _heightMm;
        set
        {
            if (Set(ref _heightMm, value))
            {
                Capture();
                _template.HeightMm = Math.Max(1, value);
                ClampAllElements();
                Touch();
            }
        }
    }

    public double PaddingMm
    {
        get => _paddingMm;
        set
        {
            if (Set(ref _paddingMm, value))
            {
                Capture();
                _template.PaddingMm = Math.Max(0, value);
                Touch();
            }
        }
    }

    public double BorderMm
    {
        get => _borderMm;
        set
        {
            if (Set(ref _borderMm, value))
            {
                Capture();
                _template.BorderMm = Math.Max(0, value);
                Touch();
            }
        }
    }

    public bool ShowGrid
    {
        get => _showGrid;
        set { if (Set(ref _showGrid, value)) CanvasChanged?.Invoke(); }
    }

    public bool SnapEnabled
    {
        get => _snapEnabled;
        set { Set(ref _snapEnabled, value); }
    }

    public bool SnapToGrid
    {
        get => _snapToGrid;
        set { Set(ref _snapToGrid, value); }
    }

    public double GridStepMm
    {
        get => _gridStepMm;
        set { Set(ref _gridStepMm, Math.Max(0.1, value)); CanvasChanged?.Invoke(); }
    }

    /// <summary>true 时画布画样例数据排版结果，false 时只画元素框（摆位置更快）。</summary>
    public bool ShowPreviewText
    {
        get => _showPreviewText;
        set { if (Set(ref _showPreviewText, value)) CanvasChanged?.Invoke(); }
    }

    /// <summary>
    /// 要不要画那些"编辑期才有"的元素框（第 81 棒③，用户：「墨迹框可以选择关闭显示」）。
    /// <para>关掉之后<strong>未选中的元素不再画框，选中的那一只连句柄照画</strong>——一句"全不画"看起来更干净，
    /// 但换来的是看不见在改谁、句柄也抓不到，那等于把编辑层关掉。CorelDRAW 也是这个口径：
    /// 未选中的对象不显示边界，选中的显示包围框与手柄。</para>
    /// <para>它与 <see cref="ShowPreviewText"/> 正好相反的一对：那个管"印出来长什么样"，这个管"编辑期的辅助框"。</para>
    /// </summary>
    public bool ShowElementBoxes
    {
        get => _showElementBoxes;
        set { if (Set(ref _showElementBoxes, value)) CanvasChanged?.Invoke(); }
    }

    /// <summary>
    /// 画布上过<strong>纸的中心</strong>画横竖两条常驻虚线（第 82 棒②，用户拿 CorelDRAW 的截图说「添加显示横/竖中心虚线」）。
    /// <para>它与「吸附」不是一回事：那颗管的是"拖到中线附近吸过去、当时闪一条粉色辅助线"（<see cref="ActiveGuides"/>），
    /// 松手就没；这两条是<strong>一直在</strong>的定位参照——想知道"这只元素在整张纸上正不正"不必先拖一下。</para>
    /// <para>只活在编辑期：画法（<c>LabelRenderer</c>）一个字不动，五出口拿不到它。</para>
    /// </summary>
    public bool ShowCenterLines
    {
        get => _showCenterLines;
        set { if (Set(ref _showCenterLines, value)) CanvasChanged?.Invoke(); }
    }

    public string StatusText
    {
        get => _statusText;
        private set { if (Set(ref _statusText, value)) { /* 状态栏 */ } }
    }

    public bool IsDirty { get; private set; }

    public IReadOnlyList<string> Issues { get; private set; } = Array.Empty<string>();

    public bool HasIssues => Issues.Count > 0;

    public bool HasError { get; private set; }

    public ElementRow? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (Set(ref _selectedRow, value))
            {
                Editing = value is null ? null : new EditableElement(value.Element, Capture, OnElementEdited, this);
                Raise(nameof(Editing));
                Raise(nameof(HasSelection));
                CanvasChanged?.Invoke();
            }
        }
    }

    public bool HasSelection => SelectedRow is not null;

    /// <summary>右侧属性面板的绑定源。</summary>
    public EditableElement? Editing { get; private set; }

    /// <summary>
    /// 圆角泊坞窗那颗「全部圆角」锁（补正四）。这是**面板状态**，不住元素也不进 JSON：
    /// 窗口活着就记得，换选一只框再换回来不必重新开锁。默认锁上（＝四个角一起调）。
    /// </summary>
    public bool CornersLinked { get; set; } = true;

    // ---------- 命令实现 ----------

    /// <summary>命令在这里装配（构造完就能直接用，单测也走同一条路）。</summary>
    public void BuildCommands()
    {
        AddTextCommand = new RelayCommand(() => AddElement(TemplateFactory.NewText("新文本", _template.PaddingMm, _template.PaddingMm, 30, 6), "文本"));
        AddBarcodeCommand = new RelayCommand(AddBarcode);
        BuildNodeCommands();
        AddImageCommand = new RelayCommand(AddImage);
        PasteCommand = new RelayCommand(Paste);
        RemoveCommand = new RelayCommand(RemoveSelected, () => SelectedRow is not null);
        DuplicateCommand = new RelayCommand(DuplicateSelected, () => SelectedRow is not null);
        BringToFrontCommand = new RelayCommand(() => ChangeLayer(999), () => SelectedRow is not null);
        SendToBackCommand = new RelayCommand(() => ChangeLayer(-999), () => SelectedRow is not null);
        // 逐层档：原来只有「置最上/置最下」两个极端，想微调一层只能一步到顶，看着就像"图层动不了"。
        MoveUpCommand = new RelayCommand(() => ChangeLayer(1), () => SelectedRow is not null);
        MoveDownCommand = new RelayCommand(() => ChangeLayer(-1), () => SelectedRow is not null);
        UndoCommand = new RelayCommand(Undo, () => _history.CanUndo);
        RedoCommand = new RelayCommand(Redo, () => _history.CanRedo);
        SaveCommand = new RelayCommand(Save);
        SaveAsCopyCommand = new RelayCommand(SaveAsCopy);
        RevertCommand = new RelayCommand(Revert, () => IsDirty);
        InsertFieldCommand = new RelayCommand(parameter => InsertField(parameter as string));
        AlignCommand = new RelayCommand(parameter => AlignSelected(parameter as string));
        ShrinkIntoLabelCommand = new RelayCommand(_ => ShrinkIntoLabel());
        PaddingCommand = new RelayCommand(parameter => PadSelected(parameter as string));
    }

    private void AddElement(TemplateElement element, string kindText)
    {
        Capture();
        var added = TemplateFactory.AddElement(_template, element, _template.PaddingMm, _template.PaddingMm);
        if (added is null)
        {
            ReleaseCapture();
            // 这句只在真撞上限时才出现。第 42 棒之前「纸面没空位」也报这一句，
            // 于是用户对着只有 4 个元素的模板看到「最多 80 个元素」——两种失败混成一句谎话。
            Report($"加不下了：这张标签已经有 {_template.Elements.Count} 个元素，上限是 {TemplateValidator.MaxElements} 个。先删掉不用的再加。");
            return;
        }
        RefreshElements();
        SelectedRow = Elements[Math.Min(added.Index, Elements.Count - 1)];
        Touch();
        // 第 42 棒补：原来这里漏了 RebuildSample —— 元素框画出来了，但画布上"印出来长什么样"那一层
        // 仍取自旧的 SampleLayout，于是刚加的文字看不见，要等下一次别的操作才冒出来。
        RebuildSample();
        // 叠放是正常结局不是失败：AI 的行式模板每行都是全宽行带，纸面上本来就没有"空位"可言。
        StatusText = added.Overlapped
            ? $"已添加{kindText}（第 {added.Index + 1} 个），它叠在现有内容上，拖到想要的位置即可。"
            : $"已添加{kindText}（第 {added.Index + 1} 个），拖动即可摆位置。";
    }

    /// <summary>
    /// 条码工具（第 55 棒，融入左侧工具箱）：模板里还没有条码就放一只 <strong>Code128 / 123456789 占位条码</strong>
    /// ——它只为先把位置摆对；等 ③ 步把条码列对接（或在「内容」栏填 <c>{{col:条码列}}</c>），换的就是真条码。
    /// 已有条码的不重复放，直接选中那一只来调整——工具箱里这颗按钮因此永远"有的调、没有的给"。
    /// </summary>
    private void AddBarcode()
    {
        var existing = _template.Elements.FirstOrDefault(e => e.Kind == ElementKind.Barcode);
        if (existing is not null)
        {
            RefreshElements();
            SelectedRow = Elements.FirstOrDefault(r => ReferenceEquals(r.Element, existing));
            StatusText = "这份模板已经有一条条码，已选中它——要换内容就在右边「内容」栏改（对接条码列后填那列的字段）。";
            return;
        }
        var margin = Math.Min(4, _template.WidthMm * 0.04);
        var availW = Math.Max(20, _template.WidthMm - margin * 2);
        var availH = Math.Max(6, _template.HeightMm - margin * 2);
        // 尺寸照 CorelDRAW 的账：X 由「打印分辨率 × 缩放比例」定，框由「窄元素数 × X」算出来——
        // 不再"通栏宽 + 写死 12 mm 高"（那只正是他报的扁码）。塞不下就降 X，不压扁条。
        var encoding = BarcodeEncoder.Encode(BarcodePlaceholder, BarcodeSymbology.Code128);
        var sizing = new BarcodeSizing().FittedTo(encoding, availW, availH);
        var (barW, barH) = sizing.BoxOf(encoding);
        var element = new TemplateElement
        {
            Kind = ElementKind.Barcode,
            Text = BarcodePlaceholder,
            Symbology = BarcodeSymbology.Code128,
            ShowBarcodeText = true,
            FontSizePt = 8,
            ThicknessMm = 0.35,
            BarcodeSize = sizing,
            X = margin + Math.Max(0, (availW - barW) / 2),
            Y = Math.Max(margin, _template.HeightMm - barH - margin),
            Width = barW,
            Height = barH,
        };
        AddElement(element, "条码（Code128 占位）");
        StatusText = $"已放一只 {BarcodeSymbology.Code128} 占位条码（{BarcodePlaceholder}）：" +
                     $"X = {sizing.ModuleMm:0.###} mm，条码带 {barW:0.##} × {barH:0.##} mm（照 CorelDRAW 向导那四格算的）。" +
                     "先摆位置，条码列对接后把「内容」改成那一列的字段就是真条码。";
    }

    /// <summary>占位条码的内容——只为摆位，不代表任何真货。</summary>
    public const string BarcodePlaceholder = "123456789";

    private void AddImage()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要放进标签的图片（Logo / 条码图）",
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.gif|所有文件|*.*",
        };
        if (dialog.ShowDialog() != true) return;
        AddImageFile(dialog.FileName);
    }

    /// <summary>
    /// 把一张图片文件加进模板（「图片」那颗按钮与单测共用的这一步）。
    /// <para>第 82 棒①：尺寸不再写死 20×12——那是用户报「导入图片比例显示不正常」的真因：
    /// 渲染端把位图填满框（CDR 的语义），框是扁的图就是扁的。现在按文件自己的像素与 DPI 走
    /// <see cref="ImageSizing"/>，与「粘贴」同一条算式（同一件事不许有两份代码）。</para>
    /// </summary>
    internal void AddImageFile(string pickedPath)
    {
        var targetDirectory = Path.Combine(_store.UserDirectory, "assets");
        Directory.CreateDirectory(targetDirectory);
        var target = Path.Combine(targetDirectory, Path.GetFileName(pickedPath));
        try
        {
            File.Copy(pickedPath, target, overwrite: true);
        }
        catch (Exception ex)
        {
            Report("图片没能复制到模板目录：" + ex.Message);
            return;
        }

        var (widthMm, heightMm) = NaturalSizeIntoContentArea(pickedPath);
        AddElement(TemplateFactory.NewImage(
            Path.Combine("assets", Path.GetFileName(pickedPath)),
            _template.PaddingMm, _template.PaddingMm, widthMm, heightMm), "图片");
    }

    /// <summary>这张图在现在这份标签上该占多大（原样大，装不下才等比缩到内容区）。</summary>
    private (double Width, double Height) NaturalSizeIntoContentArea(string path)
    {
        var (px, py, dpiX, dpiY) = ImageFile.ReadDimensions(path);
        return ImageSizing.PlacementFor(px, py, dpiX, dpiY, ContentWidthMm, ContentHeightMm);
    }

    /// <summary>内容区（纸面减掉内边距）的宽高——图片、粘贴进来的图都按它兜底。</summary>
    private (double Width, double Height) ContentArea()
        => (Math.Max(1, _template.WidthMm - 2 * _template.PaddingMm),
            Math.Max(1, _template.HeightMm - 2 * _template.PaddingMm));

    private double ContentWidthMm => ContentArea().Width;

    private double ContentHeightMm => ContentArea().Height;

    /// <summary>
    /// 粘贴（第 81 棒⑤，用户：「添加粘贴——可以粘贴其他软件复制的图片文字等」）。
    /// <para>分派只看剪贴板里<strong>真有什么</strong>：有位图先当图片（截图工具、看图器、Word 里复制的图都走这一路），
    /// 否则有文字就落一条文本元素（内容原样，换行留着——从 Excel 单元格复制来的常是多行）。</para>
    /// <para>两样都没有要把话说出口，不许静默：这软件从前根本没有粘贴，"点了没反应"和"没这个功能"在用户那边是同一件事。</para>
    /// </summary>
    private void Paste()
    {
        if (Clipboard.ContainsImage())
        {
            PasteImage();
            return;
        }
        if (Clipboard.ContainsText())
        {
            var text = Clipboard.GetText().TrimEnd('\r', '\n');   // 末尾那个换行是复制时带上的，不是内容
            if (string.IsNullOrWhiteSpace(text))
            {
                SayNothingToPaste();
                return;
            }
            AddElement(TemplateFactory.NewText(text, _template.PaddingMm, _template.PaddingMm, 30, 6), "粘贴的文字");
            return;
        }
        SayNothingToPaste();
    }

    private void SayNothingToPaste() =>
        StatusText = "剪贴板里没有可粘贴的图片或文字。在别的软件里先复制一次（截图、看图器里复制图片、" +
                     "或选中文字 Ctrl+C），再回这里按 Ctrl+V。";

    /// <summary>
    /// 把剪贴板里那张图落成模板自带的 PNG，再加一只图片元素。
    /// <para>为什么必须落盘而不是"记在内存里"：图片元素存的是<strong>相对路径</strong>
    /// （<c>assets\xxx.png</c>，见 <see cref="AddImage"/>），模板拷到店里另一台电脑才带得走；
    /// 不落盘的话这份模板换机器就只剩一个空框。</para>
    /// <para>尺寸按图片自己的 DPI 换成毫米＝它的"原样大"，<strong>不凭空放大</strong>（放大只会糊）；
    /// 只有比内容区还大才等比缩到装得下——一张屏幕截图按原样大是 200 多毫米，任何唛头纸都装不下。</para>
    /// </summary>
    private void PasteImage()
    {
        BitmapSource? source;
        try
        {
            source = Clipboard.GetImage();
        }
        catch (Exception ex)
        {
            Report($"剪贴板里那张图没能取出来：{ex.Message}");
            return;
        }
        if (source is null or { PixelWidth: 0 } or { PixelHeight: 0 })
        {
            SayNothingToPaste();
            return;
        }

        var name = $"pasted-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}.png";
        var assetsDirectory = Path.Combine(_store.UserDirectory, "assets");
        var relative = Path.Combine("assets", name);
        try
        {
            Directory.CreateDirectory(assetsDirectory);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var stream = File.Create(Path.Combine(assetsDirectory, name));
            encoder.Save(stream);
        }
        catch (Exception ex)
        {
            Report($"粘贴的图片没能存进模板目录：{ex.Message}");
            return;
        }

        // 尺寸口径与「图片」那颗按钮同一条算式（Core 的 ImageSizing）：原样大、装不下才等比缩
        var (widthMm, heightMm) = ImageSizing.PlacementFor(source.PixelWidth, source.PixelHeight,
            source.DpiX, source.DpiY, ContentWidthMm, ContentHeightMm);
        AddElement(TemplateFactory.NewImage(relative, _template.PaddingMm, _template.PaddingMm,
            Math.Round(widthMm, 2), Math.Round(heightMm, 2)), "粘贴的图片");
    }

    /// <summary>
    /// 双击画布：这一点上该就地编辑的那条文字（点到的不是文字、或没命中 → null）。
    /// <para>命中走 <see cref="EditGeometry.TopmostAt"/> 那两遍（第 83 棒①）：<strong>谁的字看得见就选谁</strong>，
    /// 不再让上面那条通栏行带把别人的字抢走。</para>
    /// </summary>
    public TemplateElement? TextAtForEdit(double xMm, double yMm)
    {
        var index = EditGeometry.TopmostAt(_template, xMm, yMm, inkBoxes: DisplayBoxOf);
        if (index < 0) return null;
        var element = _template.Elements[index];
        return element.Kind == ElementKind.Text && element.Visible ? element : null;
    }

    /// <summary>
    /// 就地编辑框里放什么：<strong>模板原文</strong>（含 <c>{{col:货号}}</c> 这类占位符），不是屏幕上那份样例值。
    /// <para>画布平时显示的是样例数据排出来的结果（"QTY:48PCS"），双击后要改的是这一格的<strong>模板</strong>
    /// （"QTY:{{col:QTY}}PCS"）。编辑框里给样例值，用户就会把字段整个写死成数字——那是第 73 棒定稿之后
    /// 最不该再犯的一次（进库会印到别的行的货上）。</para>
    /// </summary>
    public string InlineEditDraftFor(TemplateElement element) => element.Text ?? string.Empty;

    /// <summary>
    /// 提交就地编辑：先选中这一行，再走属性面板「内容」那同一格写入口（<c>Prepare/Done</c>：一步撤销、置脏、重建样例）。
    /// <para>不开第二条写路径——内容这个字段以前就有两个写家（面板与插入字段），第三个只会让它们再漂移。</para>
    /// </summary>
    public bool CommitInlineEdit(TemplateElement element, string text)
    {
        var row = Elements.FirstOrDefault(r => ReferenceEquals(r.Element, element));
        if (row is null) return false;
        SelectedRow = row;
        if (Editing is null || string.Equals(text, Editing.Text, StringComparison.Ordinal)) return false;

        Editing.Text = text;
        StatusText = "已改这一行的内容（画布上显示的是样例数据排出来的结果；占位符写回模板里了）。" +
                     "Ctrl+Z 可退。";
        return true;
    }

    private void RemoveSelected()
    {
        var row = SelectedRow;
        if (row is null) return;
        var index = _template.Elements.IndexOf(row.Element);
        if (index < 0) return;

        Capture();
        _template.Elements.RemoveAt(index);
        RefreshElements();
        SelectedRow = index < Elements.Count ? Elements[index] : Elements.LastOrDefault();
        Touch();
        RebuildSample();
        RecomputeIssues();
        StatusText = $"已删除第 {index + 1} 个元素，可点「撤销」找回。";
    }

    private void DuplicateSelected()
    {
        var row = SelectedRow;
        if (row is null) return;
        var index = _template.Elements.IndexOf(row.Element);
        if (index < 0) return;

        Capture();
        var copy = TemplateFactory.Duplicate(_template, index, 2);
        var added = TemplateFactory.AddElement(_template, copy, copy.X, copy.Y);
        if (added is null)
        {
            ReleaseCapture();
            Report($"复制不了：这张标签已经有 {_template.Elements.Count} 个元素，上限是 {TemplateValidator.MaxElements} 个。");
            return;
        }
        RefreshElements();
        SelectedRow = Elements[added.Index];
        Touch();
        RebuildSample();
        // 复制的东西故意偏移 2mm 落在原件旁边，纸面满了就会压在原件上 —— 那是叠放不是失败，说清楚就行。
        if (added.Overlapped) StatusText = "已复制一份，它叠在原件上，拖开即可。";
    }

    private void ChangeLayer(int delta)
    {
        var row = SelectedRow;
        if (row is null) return;
        var index = _template.Elements.IndexOf(row.Element);
        if (index < 0) return;

        // 到顶/到底的极值档用 ±元素数（MoveLayer 内部夹到边界），逐层档用 ±1。
        // 原来只有极值档，用户想「往上挪一层」只能一下子弹到最顶，看着就像图层"被固定"了。
        var step = Math.Abs(delta) >= 999 ? delta : Math.Sign(delta);
        Capture();
        var before = index;
        var target = EditGeometry.MoveLayer(_template, index, step);
        RefreshElements();
        SelectedRow = target < Elements.Count ? Elements[target] : null;
        Touch();
        RebuildSample();
        StatusText = LayerStatus(delta, before, target);
    }

    /// <summary>图层拖动起手录一次撤销快照（第 55 棒：一次越过几行也只退一步——撤销按手势数，第 49 棒口径）。</summary>
    public void CaptureLayerDrag() => Capture();

    /// <summary>
    /// 把某个元素直接挪到指定的落位下标（第 55 棒：图层行按住上下拖——拖到哪一层就落到哪一层）。
    /// <para>一次拖动里每越过一行调一次这里；撤销快照由调用方在拖起时录一次——
    /// 撤销按手势数不按越过次数（第 49 棒立的口径）。返回值只说"这次真的动了没有"。</para>
    /// </summary>
    public bool MoveLayerTo(TemplateElement element, int targetIndex)
    {
        var from = _template.Elements.IndexOf(element);
        if (from < 0) return false;
        targetIndex = Math.Clamp(targetIndex, 0, _template.Elements.Count - 1);
        if (targetIndex == from) return false;
        var moved = EditGeometry.MoveLayer(_template, from, targetIndex - from);
        RefreshElements();
        SelectedRow = Elements.FirstOrDefault(r => ReferenceEquals(r.Element, element));
        Touch();
        RebuildSample();
        StatusText = moved > from ? "已把这一层往上挪（盖在别的元素上面）。" : "已把这一层往下挪（垫到别的元素下面）。";
        return true;
    }

    /// <summary>
    /// 列表行号 → 落位下标的唯一翻译口（第 59 棒④：图层列表倒过来显示后，拖动手势拿到的行号不再是下标）。
    /// <para>翻译只允许存在这一处——窗口那边只管"拖到列表第几行"，不知道底下是正序还是倒序。</para>
    /// </summary>
    public bool MoveLayerToRow(TemplateElement element, int rowIndex)
        => MoveLayerTo(element, Elements.Count - 1 - rowIndex);

    private static string LayerStatus(int delta, int from, int to)
    {
        var up = delta > 0;
        if (to == from) return up ? "已经在最上层了，再点也不会动。" : "已经在最下层了，再点也不会动。";
        if (Math.Abs(delta) >= 999) return up ? "已移到最上层。" : "已移到最下层。";
        return up ? $"已上移一层（现在第 {to + 1} 层）。" : $"已下移一层（现在第 {to + 1} 层）。";
    }

    private void AlignSelected(string? mode)
    {
        var row = SelectedRow;
        if (row is null || string.IsNullOrEmpty(mode)) return;
        var index = _template.Elements.IndexOf(row.Element);
        if (index < 0) return;

        Capture();
        // 六个按钮各管一个轴：上一版把两个轴一起给了（点「顶对齐」会把水平位置甩到最左），
        // 结果是「想贴顶就得重贴一次左」。
        AlignHorizontal? h = null;
        AlignVertical? v = null;
        switch (mode)
        {
            case "Left": h = AlignHorizontal.Left; break;
            case "Center": h = AlignHorizontal.Center; break;
            case "Right": h = AlignHorizontal.Right; break;
            case "Top": v = AlignVertical.Top; break;
            case "Middle":
            case "CenterV": v = AlignVertical.Middle; break;
            case "Bottom": v = AlignVertical.Bottom; break;
        }
        if (h is null && v is null)
        {
            ReleaseCapture();
            return;
        }
        EditGeometry.AlignToLabel(_template, index, h, v, OccupancyOf(_template.Elements[index]));
        Touch();
        RebuildSample();
        StatusText = "已按标签对齐（" + mode + "）。";
    }

    private void PadSelected(string? mode)
    {
        var row = SelectedRow;
        if (row is null || string.IsNullOrEmpty(mode)) return;
        var index = _template.Elements.IndexOf(row.Element);
        if (index < 0) return;

        Capture();
        var (h, v) = mode switch
        {
            "Left" => (AlignHorizontal.Left, AlignVertical.Top),
            "Center" => (AlignHorizontal.Center, AlignVertical.Top),
            "Right" => (AlignHorizontal.Right, AlignVertical.Top),
            "Top" => (AlignHorizontal.Left, AlignVertical.Top),
            "Middle" => (AlignHorizontal.Left, AlignVertical.Middle),
            "Bottom" => (AlignHorizontal.Left, AlignVertical.Bottom),
            _ => ((AlignHorizontal?)null, (AlignVertical?)null),
        };
        if (h is null || v is null)
        {
            ReleaseCapture();
            return;
        }
        EditGeometry.SnapToPadding(_template, index, h.Value, v.Value, OccupancyOf(_template.Elements[index]));
        Touch();
        RebuildSample();
        StatusText = "已贴到内边距线（" + mode + "）。";
    }

    /// <summary>
    /// 「缩回纸内」（第 46 棒配套）：把选中文字的墨迹收回到内容区——字号与盒高按能容下的最大倍率一起缩，
    /// 再按缩完的新墨迹做最小平移归位。
    /// <para>为什么要有这颗键：折行边界从隐形行带手里交出去之后，长值会照实排到纸外（这是用户要的"看得见超出去"），
    /// 收回来这件事得有人办。缩到多少算在软件里，不让人手挑字号试。</para>
    /// <para>它只按屏幕上这份样例量（编辑器手上没有真表）——真数据更长时出纸前那道闸还会再拦一次，
    /// 状态栏把这件事说明白，不假装包办。</para>
    /// </summary>
    private void ShrinkIntoLabel()
    {
        var row = SelectedRow;
        if (row is null) return;
        var element = row.Element;
        var index = _template.Elements.IndexOf(element);
        if (index < 0) return;
        if (element.Kind != ElementKind.Text)
        {
            StatusText = "只有文字需要缩回纸内——图片、矩形和线条的框就是它自己，直接拖或拖角即可。";
            return;
        }
        var ink = DisplayBoxOf(element);
        if (ink is null)
        {
            StatusText = "这一行现在没有可见文字（被隐藏或变量都空），不需要缩回。";
            return;
        }
        if (InkOverflowMm(element) <= TemplateValidator.ToleranceMm)
        {
            StatusText = "这一行已经在纸内，不用缩。";
            return;
        }

        var left = Math.Clamp(_template.PaddingMm, 0, _template.WidthMm);
        var top = Math.Clamp(_template.PaddingMm, 0, _template.HeightMm);
        var availW = Math.Max(1, _template.WidthMm - 2 * left);
        var availH = Math.Max(1, _template.HeightMm - 2 * top);
        var factor = Math.Min(1, Math.Min(
            availW / Math.Max(0.1, ink.Value.Width),
            availH / Math.Max(0.1, ink.Value.Height)));

        Capture();
        element.FontSizePt = Math.Max(TemplateValidator.MinFontPt, Math.Round(element.FontSizePt * factor, 2));
        element.Height = Math.Max(EditGeometry.MinSideMm, Math.Round(element.Height * factor, 3));
        RebuildSample();

        var shrunk = DisplayBoxOf(element);
        if (shrunk is not null)
        {
            var dx = shrunk.Value.X < left ? left - shrunk.Value.X
                : _template.WidthMm - left - (shrunk.Value.X + shrunk.Value.Width) < 0
                    ? _template.WidthMm - left - (shrunk.Value.X + shrunk.Value.Width) : 0;
            var dy = shrunk.Value.Y < top ? top - shrunk.Value.Y
                : _template.HeightMm - top - (shrunk.Value.Y + shrunk.Value.Height) < 0
                    ? _template.HeightMm - top - (shrunk.Value.Y + shrunk.Value.Height) : 0;
            if (dx != 0 || dy != 0)
            {
                EditGeometry.MoveBy(_template, index, dx, dy, shrunk);
                RebuildSample();
            }
        }
        Touch();
        RecomputeIssues();
        CanvasChanged?.Invoke();

        var still = InkOverflowMm(element);
        StatusText = still > TemplateValidator.ToleranceMm
            ? $"已经缩到可印下限 {element.FontSizePt:0.#}pt，还是探出 {still:0.#} mm——这一行的内容比纸还宽，" +
              "要么改数据，要么在右侧给它填一个「折行宽度(mm)」让它折行。"
            : $"已按屏幕上这份样例缩回纸内（字号 {element.FontSizePt:0.#}pt）。真表里的值更长时，出纸前还会再拦你一次。";
    }

    private void InsertField(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        var editing = Editing;
        if (editing is not null && editing.Kind == ElementKind.Text)
        {
            // 有选中的文本元素 → 把字段插到它内容末尾
            Capture();
            editing.Text = (editing.Text ?? string.Empty) + "{{" + token + "}}";
            // 第 42 棒补：原来这一支直接 return，状态栏还停在上一次操作的话上 ——
            // 用户点了「插入字段」，画布里的文字明明变了，底下却一个字没说。
            StatusText = $"已把 {{{{{token}}}}} 接到选中的那行文字末尾。";
            return;
        }

        Capture();
        var added = TemplateFactory.AddFieldText(_template, token);
        if (added is null)
        {
            ReleaseCapture();
            Report($"字段 {token} 加不进去了：这张标签已经有 {_template.Elements.Count} 个元素，上限是 {TemplateValidator.MaxElements} 个。");
            return;
        }
        RefreshElements();
        SelectedRow = Elements[added.Index];
        Touch();
        RebuildSample();
        StatusText = added.Overlapped
            ? $"已插入字段 {{{{{token}}}}}，它叠在现有内容上，拖开即可；打印时会自动填对应列的值。"
            : $"已插入字段 {{{{{token}}}}}，打印时会自动填对应列的值。";
    }

    // ---------- 画布交互（控件调用，坐标一律毫米） ----------

    /// <summary>画布当前用什么工具点。第 49 棒：「线条」从"两点直线"升级成贝塞尔曲线。</summary>
    public enum EditorTool
    {
        /// <summary>选择/移动/缩放（从前那把箭头）。</summary>
        Select = 0,

        /// <summary>贝塞尔：按下拖出节点的控制柄，松开定下一点；<strong>单击＝尖角＝直线</strong>。</summary>
        Bezier = 1,

        /// <summary>矩形：按下拖出一只框（CorelDRAW 的矩形工具原文就是"绘制矩形"），松手定形。</summary>
        Rect = 2,

        /// <summary>椭圆/圆：同一套拖动机械，只是落下来的 kind 不同（CDR「绘制椭圆形和圆形」）。</summary>
        Ellipse = 3,

        /// <summary>正多边形：同上；边数在属性面板改（CDR「绘制多边形」+「多边形的边数」）。</summary>
        Polygon = 4,

        /// <summary>形状工具（第 53 棒，CDR 原文「编辑对象的节点」）：拖点改形、双击段加点、选中点 Delete 删点。</summary>
        Shape = 5,
    }

    public enum DragMode
    {
        None = 0,
        Move = 1,
        Resize = 2,

        /// <summary>拖曲线的某个节点（整段弯度跟着平移）。</summary>
        Node = 3,

        /// <summary>拖某根控制柄（节点不动，只改切线方向）。</summary>
        Handle = 4,
    }

    /// <summary>当前工具。贝塞尔模式下画布上的按下/拖动都走 <see cref="BeginPath"/> 那一路。</summary>
    public EditorTool Tool
    {
        get => _tool;
        set
        {
            if (_tool == value) return;
            // 切走之前把没画完的这条收尾：不然画布上会留一条半截曲线/一只零尺寸框，而人已经去点别的东西了。
            if (_tool == EditorTool.Bezier && IsDrawingPath) FinishPath();
            if (IsDrawShapeTool(_tool) && IsDrawingShape) EndShape();
            _tool = value;
            Raise(nameof(Tool));
            Raise(nameof(IsBezierTool));
            Raise(nameof(IsRectTool));
            Raise(nameof(IsEllipseTool));
            Raise(nameof(IsPolygonTool));
            Raise(nameof(IsNodeTool));
            StatusText = value switch
            {
                EditorTool.Bezier => "曲线工具：点一下＝一个尖角（这一笔是直线）；按下拖开＝这一点带柄，刚画的那一段跟着弯。" +
                                      "接着点下一处续画，双击或回车收尾，Esc 取消。",
                EditorTool.Shape => "编辑工具（默认）：拖节点的方框改形；双击曲线段加一个点；点住一个点后按 Delete 删它。" +
                                    "多边形/矩形抓顶点会先「转换为曲线」（可撤销）；其余照旧——点选、挪位置、拖句柄缩放。",
                _ => "已切回选择/移动工具（不编辑节点）。",
            };
            CanvasChanged?.Invoke();
        }
    }
    private EditorTool _tool = EditorTool.Shape;   // 第 63 棒⑤：「编辑」是常态（普通鼠标 + 选中就能调节点），不再要人每次去点

    /// <summary>那颗「曲线」按钮绑的就是它（双向）。</summary>
    public bool IsBezierTool
    {
        get => Tool == EditorTool.Bezier;
        set => Tool = value ? EditorTool.Bezier : EditorTool.Select;
    }

    /// <summary>那颗「矩形框」按钮绑的就是它（双向）：按下拖动画一只框，松手定形。</summary>
    public bool IsRectTool
    {
        get => Tool == EditorTool.Rect;
        set => Tool = value ? EditorTool.Rect : EditorTool.Select;
    }

    /// <summary>那颗「椭圆」按钮（第 51 棒）。</summary>
    public bool IsEllipseTool
    {
        get => Tool == EditorTool.Ellipse;
        set => Tool = value ? EditorTool.Ellipse : EditorTool.Select;
    }

    /// <summary>那颗「多边形」按钮（第 51 棒）。</summary>
    public bool IsPolygonTool
    {
        get => Tool == EditorTool.Polygon;
        set => Tool = value ? EditorTool.Polygon : EditorTool.Select;
    }

    /// <summary>那颗「形状」按钮（第 53 棒，转换点工具）。</summary>
    public bool IsNodeTool
    {
        get => Tool == EditorTool.Shape;
        set => Tool = value ? EditorTool.Shape : EditorTool.Select;
    }

    /// <summary>是不是三种"按下拖出一只形状"的工具之一——画布的拖动/松手/Esc 走同一份机械，别再各判各的。</summary>
    public bool IsShapeTool => IsDrawShapeTool(Tool);

    private static bool IsDrawShapeTool(EditorTool tool) => tool is EditorTool.Rect or EditorTool.Ellipse or EditorTool.Polygon;

    // ---------- 贝塞尔：正在画的那条路径（第 49 棒）----------

    /// <summary>正在画的节点表（绝对毫米 + 各自两根柄）。</summary>
    private readonly List<CurveNode> _path = new();

    /// <summary>画布上是否有一条正在画的曲线（决定 Enter/Esc 归谁、以及要不要画节点标记）。</summary>
    public bool IsDrawingPath => _path.Count > 0;

    /// <summary>正在画的那条路径的节点（控件画圈用；柄已经在元素本体里）。</summary>
    public IReadOnlyList<CurveNode> PathNodes => _path;

    /// <summary>正在画的元素下标（-1 = 还没落地）。</summary>
    public int PathIndex { get; private set; } = -1;

    /// <summary>
    /// 正在画的那一条元素的<strong>引用</strong>。<see cref="PathIndex"/> 只是下标：中途撤销会把元素换成克隆体、
    /// 删除会让它变短，于是下一个落点就可能写进占同一下标的无关元素里（第 62 棒审计）。写回前用它对身份。
    /// </summary>
    private TemplateElement? _pathElement;

    /// <summary>
    /// 贝塞尔工具下按下鼠标：落下一个节点。<strong>只点不按＝尖角＝这一笔是直线段</strong>
    /// （CorelDRAW 的口径，2026-09-13 用户看图更正：不按 Shift 本来就是直线，只有把点拖开才弯）。
    /// <para>第一个点会真的建一个元素（走 <see cref="TemplateFactory.AddElement"/> 那一路，
    /// 所以撤销栈、越界校验、重叠提醒都与其他元素同一套），之后每个点只改这个元素的节点表。</para>
    /// </summary>
    public bool BeginPath(double xMm, double yMm, bool constrain = false)
    {
        if (constrain && _path.Count > 0)
        {
            // CorelDRAW 的贝塞尔工具写着"按住 Ctrl 键单击可限制线条"（VGCoreIntl.dll 自带文案，实测挖出来的）。
            // 这里按同一口径实现：这一笔被夹成水平或垂直，跟选择工具里 Ctrl 锁轴是一个意思。
            (xMm, yMm) = ConstrainFrom(_path[^1], xMm, yMm);
        }
        if (_path.Count == 0)
        {
            var element = TemplateFactory.NewLine(xMm, yMm, xMm, yMm, DefaultLineThicknessMm);
            Capture();                       // 必须在加入之前录：快照里带着这个新元素的话，Esc/撤销会把它原样放回来
            // 第 81 棒④：画布上这一下是用户下的手，不找空位、不夹进纸内——AI 行式模板满纸通栏行带，
            // 从前每一次按下都被 FindFreeSpot 搬到 2mm 网格上的别处，看起来就是"起点不是点的那一下"。
            var outcome = TemplateFactory.AddElement(_template, element, xMm, yMm, exactlyWhereAsked: true);
            if (outcome is null)
            {
                StatusText = "元素数量已到上限，画不下去了。";
                ReleaseCapture();
                return false;
            }
            PathIndex = outcome.Index;
            // 行列表得先刷新，否则下面这句查不到新建的那一行：查不到就不选，
            // 而节点与方向线只在"选中"时才画——用户看到的就是"拖第二下什么预览都没有"。
            RefreshElements();
            var placed = _template.Elements[outcome.Index];
            _pathElement = placed;           // 下标会漂（撤销换对象、删元素变短），写回前拿这个引用对一下
            SelectedRow = Elements.FirstOrDefault(r => ReferenceEquals(r.Element, placed));
            // 仍以元素为准（它是唯一事实）：第 81 棒起这一条不再搬位置，两者必然相等。
            _path.Add(new CurveNode(placed.X, placed.Y, 0, 0, 0, 0));
        }
        else
        {
            // 新节点一律先当"单击＝尖角"。刻意不把上一节点的出柄镜像过来：那样等于替用户决定"这段要平滑"，
            // 几笔下来柄互相牵着走，画出来的就是乱绕的圈（2026-09-13 用户实拍的那张乱画）。
              // 每一个点录一步撤销：Ctrl+Z 该退一个落点（CorelDRAW 就是这样），而不是把整条线删掉。
            Capture();
            _path.Add(new CurveNode(xMm, yMm, 0, 0, 0, 0));
        }
        CurrentNodeIndex = _path.Count - 1;  // 画的过程中也要看得见方向线，否则"这一拖会把上一段弯成什么样"全靠猜
        WritePath();
        return true;
    }

    /// <summary>
    /// 拖动中：<strong>拖的是"刚画出来的那一段"</strong>（CorelDRAW / 通用钢笔的语义，用户 2026-09-13 看图纠正）。
    /// <para>第一个点后面还没有段可弯，所以它拖的是<strong>出柄</strong>；从第二个点起，拖的是这一点的
    /// <strong>进柄</strong>（它决定上一段怎么进到这个点），出柄按镜像跟着走，节点保持平滑。</para>
    /// </summary>
    public void DragPath(double xMm, double yMm, bool constrain = false)
    {
        if (_path.Count == 0) return;
        var n = _path[^1];
        if (constrain)
        {
            (xMm, yMm) = ConstrainFrom(n, xMm, yMm);
        }
        var dx = xMm - n.X;
        var dy = yMm - n.Y;
        _path[^1] = _path.Count == 1
            ? n with { OutX = dx, OutY = dy }
            : n with { InX = dx, InY = dy, OutX = -dx, OutY = -dy };
        WritePath();
    }

    /// <summary>把目标点夹到参照点的正上/正下/正左/正右（位移更大的那根轴说了算）。</summary>
    private static (double X, double Y) ConstrainFrom(CurveNode from, double xMm, double yMm)
        => Math.Abs(xMm - from.X) >= Math.Abs(yMm - from.Y)
            ? (xMm, from.Y)
            : (from.X, yMm);

    /// <summary>松开鼠标：这一节的柄定下来了（此时才允许下一段接上去）。</summary>
    public void EndPathSegment()
    {
        if (_path.Count == 0) return;
        SnapPathForStorage();
        Touch();
        RebuildSample();
        RecomputeIssues();
        CanvasChanged?.Invoke();
    }

    /// <summary>
    /// 收尾（双击或回车）：最后一个节点没有出柄，路径变成一条完整的曲线元素。
    /// <para>只点了一下就收尾（不足两点）时把刚建的那个元素撤掉——留一条零长度线在列表里是垃圾。</para>
    /// </summary>
    public bool FinishPath()
    {
        if (_path.Count < 2)
        {
            AbandonPath();
            return false;
        }
        var keep = _path[^1] with { OutX = 0, OutY = 0 };
        _path[^1] = keep;
        WritePath();
        _path.Clear();
        PathIndex = -1;
        _pathElement = null;
        Touch();
        RebuildSample();
        RecomputeIssues();
        CanvasChanged?.Invoke();
        StatusText = "曲线画好了。拖节点或拖柄可以继续调。";
        return true;
    }

    /// <summary>Esc：丢掉正在画的这条路径（含刚建出来的那个元素），撤销栈一起收回。</summary>
    public void CancelPath()
    {
        if (_path.Count == 0) return;
        _path.Clear();
        if (PathIndex >= 0 && PathIndex < _template.Elements.Count) _template.Elements.RemoveAt(PathIndex);
        PathIndex = -1;
        _pathElement = null;
        ReleaseCapture();
        RefreshElements();
        RebuildSample();
        RecomputeIssues();
        CanvasChanged?.Invoke();
        StatusText = "取消这条曲线。";
    }

    private void AbandonPath()
    {
        var index = PathIndex;
        _path.Clear();
        if (index >= 0 && index < _template.Elements.Count) _template.Elements.RemoveAt(index);
        PathIndex = -1;
        _pathElement = null;
        ReleaseCapture();
        RefreshElements();
        RebuildSample();
        RecomputeIssues();
        CanvasChanged?.Invoke();
    }

    /// <summary>把节点表写回元素（唯一的写入口，见 <see cref="CurveGeometry.ApplyNodes"/>）。</summary>
    private void WritePath()
    {
        if (PathIndex < 0 || PathIndex >= _template.Elements.Count || _path.Count < 1) return;
        if (_pathElement is null || !ReferenceEquals(_template.Elements[PathIndex], _pathElement))
        {
            // 画到一半撤销/删过元素：下标处已经不是我那一条了，把节点写进去就是毁别人的元素。干净收尾。
            AbandonPath();
            StatusText = "这条曲线画到一半时被撤销/删掉了，已放弃这一笔（没写进别的元素）。";
            return;
        }
        var pts = _path.Count == 1
            ? new List<CurveNode> { _path[0], _path[0] }          // 只点了一下：零长度线，等下一个点
            : new List<CurveNode>(_path);
        CurveGeometry.ApplyNodes(_template.Elements[PathIndex], pts);
          // 画布上那条曲线吃的是 SampleLayout（覆盖层吃的是模板），只刷 CanvasChanged 的话
          // 节点和方向线会跟着动、线本身不动——用户看到的就是"拖的时候是空的，松手才出现"。
        RebuildSample();
    }

    private void SnapPathForStorage()
    {
        for (var i = 0; i < _path.Count; i++)
        {
            var n = _path[i];
            _path[i] = n with
            {
                X = Math.Round(n.X, 3), Y = Math.Round(n.Y, 3),
                InX = Math.Round(n.InX, 3), InY = Math.Round(n.InY, 3),
                OutX = Math.Round(n.OutX, 3), OutY = Math.Round(n.OutY, 3),
            };
        }
        if (PathIndex >= 0 && PathIndex < _template.Elements.Count) CurveGeometry.SnapForStorage(_template.Elements[PathIndex]);
    }

    /// <summary>新画曲线的默认线宽（与「添加线条」那颗按钮同源，不另定一份）。</summary>
    public const double DefaultLineThicknessMm = 0.35;

    // ---------- 形状：按下拖出一只矩形/椭圆/多边形（第 50 棒矩形，第 51 棒泛化成三种，机械只有一份）----------

    /// <summary>正在画的形状在模板里的下标（-1 = 没在画）。</summary>
    private int _shapeIndex = -1;

    private double _shapeAnchorX;
    private double _shapeAnchorY;
    private EditorTool _shapeTool = EditorTool.Rect;
    private bool _shapeFromCenter;      // Shift＝从中心绘制（CorelDRAW「按住 Shift 键并拖动可从中心绘制」）
    private bool _shapeSquare;          // Ctrl＝限制为圆/正方（「按住 Ctrl 键拖动可限制为圆形」）

    /// <summary>画布上是否有一只拖到一半的形状（决定 Esc 归谁）。</summary>
    public bool IsDrawingShape => _shapeIndex >= 0;

    /// <summary>旧名照用（第 50 棒那些钉子与 Esc 路还在叫它）：正在画的是不是矩形。</summary>
    public bool IsDrawingRect => IsDrawingShape && _shapeTool == EditorTool.Rect;

    /// <summary>拖动小于这个距离就按"只点了一下"算，给一只默认尺寸的形状，别留一只看不见的零尺寸元素。</summary>
    public const double MinDragToSizeMm = 2;

    /// <summary>默认框尺寸（点一下不拖时用，与从前那颗按钮给的尺寸同源）。</summary>
    public const double DefaultRectWidthMm = 30;

    public const double DefaultRectHeightMm = 14;

    /// <summary>椭圆/多边形的默认边长：点一下就给一只看得见的圆——形状不比矩形写死 30×14 那个扁样。</summary>
    public const double DefaultShapeSideMm = 20;

    /// <summary>按下：落下这只形状（第一个点）。撤销快照必须在加入之前录，否则 Esc/撤销退不干净。</summary>
    public bool BeginShape(EditorTool tool, double xMm, double yMm, bool fromCenter = false, bool square = false)
    {
        Capture();
        var kind = tool switch
        {
            EditorTool.Ellipse => ElementKind.Ellipse,
            EditorTool.Polygon => ElementKind.Polygon,
            _ => ElementKind.Rect,
        };
        var element = TemplateFactory.NewShape(kind, xMm, yMm, EditGeometry.MinSideMm, EditGeometry.MinSideMm);
        // 第 81 棒④：按下那一点就是这只形状的起点，不许被"找空位"搬走（与 BeginPath 同一条路）。
        var outcome = TemplateFactory.AddElement(_template, element, xMm, yMm, exactlyWhereAsked: true);
        if (outcome is null)
        {
            StatusText = "元素数量已到上限，画不下去了。";
            ReleaseCapture();
            return false;
        }
        _shapeIndex = outcome.Index;
        _shapeTool = tool;
        _shapeFromCenter = fromCenter;
        _shapeSquare = square;
        var placed = _template.Elements[outcome.Index];
        _shapeAnchorX = placed.X;
        _shapeAnchorY = placed.Y;
        RefreshElements();
        SelectedRow = Elements.FirstOrDefault(r => ReferenceEquals(r.Element, placed));
        DragShape(xMm, yMm);
        return true;
    }

    /// <summary>旧名：矩形工具按下起画（第 50 棒的钉子还在直接叫它）。</summary>
    public bool BeginRect(double xMm, double yMm) => BeginShape(EditorTool.Rect, xMm, yMm);

    /// <summary>拖动中：按下那刻定好的锚点/中心与修饰键说了算，实时改这只形状（本体走 SampleLayout，所以必须重建，见 §五-148）。</summary>
    public void DragShape(double xMm, double yMm)
    {
        if (_shapeIndex < 0 || _shapeIndex >= _template.Elements.Count) return;
        var element = _template.Elements[_shapeIndex];
        var (x, y, w, h) = TemplateFactory.BoxFromCorners(_shapeAnchorX, _shapeAnchorY, xMm, yMm, _shapeFromCenter, _shapeSquare);
        element.X = x;
        element.Y = y;
        element.Width = w;
        element.Height = h;
        RebuildSample();
    }

    public void DragRect(double xMm, double yMm) => DragShape(xMm, yMm);

    /// <summary>松手定形；只点没拖就给一只默认尺寸的形状（不留一只零尺寸的东西让人以为没画上）。</summary>
    public void EndShape()
    {
        if (_shapeIndex < 0) return;
        if (_shapeIndex < _template.Elements.Count)
        {
            var element = _template.Elements[_shapeIndex];
            if (element.Width < MinDragToSizeMm || element.Height < MinDragToSizeMm)
            {
                if (_shapeTool == EditorTool.Rect)
                {
                    element.Width = DefaultRectWidthMm;
                    element.Height = DefaultRectHeightMm;
                }
                else
                {
                    element.Width = DefaultShapeSideMm;
                    element.Height = DefaultShapeSideMm;
                }
            }
        }
        StatusText = _shapeTool switch
        {
            EditorTool.Rect => "矩形画好了。属性面板可以改线宽、填充和圆角。",
            EditorTool.Ellipse => "椭圆画好了。属性面板可以改线宽和填充；要正圆，重画时按住 Ctrl。",
            _ => "多边形画好了。属性面板可以改边数、线宽和填充。",
        };
        _shapeIndex = -1;
        Touch();
        RebuildSample();
        RecomputeIssues();
    }

    public void EndRect() => EndShape();

    /// <summary>Esc：丢掉这只拖到一半的形状（连元素一起撤，撤销栈同步收回）。</summary>
    public void CancelShape()
    {
        if (_shapeIndex < 0) return;
        if (_shapeIndex < _template.Elements.Count) _template.Elements.RemoveAt(_shapeIndex);
        _shapeIndex = -1;
        ReleaseCapture();
        RefreshElements();
        RebuildSample();
        RecomputeIssues();
        StatusText = "取消这个形状。";
    }

    public void CancelRect() => CancelShape();

    // ---------- 形状工具：编辑对象的点（第 53 棒，CDR 原文「编辑对象的节点」）----------

    /// <summary>形状工具下这一按的结果：None＝交给常规路径（选中/挪动/拖点本来就有）；Handled＝吃掉这一下；Drag＝开始拖点。</summary>
    public enum NodeDown { None, Handled, Drag }

    /// <summary>
    /// 按下/双击（形状工具）。分工照 CDR 的语义：
    /// <list type="bullet">
    /// <item><description>曲线：双击段＝在最近的段上加一个点（分裂不改变形状）；单点拖点/拖柄走常规路径——那套第 49 棒就有了；</description></item>
    /// <item><description>多边形：抓到顶点才<strong>先转成闭合曲线</strong>（CDR 的「转换为曲线，以便进行更灵活的编辑」就是这个前提），再拖这一点；
    /// 双击边＝转完在落点补一个点；</description></item>
    /// <item><description>矩形：直接交给常规路径——四角八向的句柄本来就是它的点编辑，不再造第二套机械。</description></item>
    /// </list>
    /// </summary>
    public NodeDown ShapeDown(double xMm, double yMm, bool doubleClick, double radiusMm)
    {
        var element = SelectedRow?.Element;
        if (element is null) return NodeDown.None;

        if (doubleClick)
        {
            if (element.Kind == ElementKind.Line && CurveGeometry.IsCurved(element))
                return AddNodeAt(element, xMm, yMm) ? NodeDown.Handled : NodeDown.None;
            if (element.Kind == ElementKind.Polygon)
            {
                if (!TryConvertToCurve(out var converted)) return NodeDown.None;
                return AddNodeAt(converted, xMm, yMm) ? NodeDown.Handled : NodeDown.None;
            }
            return NodeDown.None;
        }

        if (element.Kind == ElementKind.Polygon)
        {
            var verts = ShapeGeometry.PolygonPoints(element);
            var near = false;
            foreach (var v in verts)
                if (Math.Max(Math.Abs(v.X - xMm), Math.Abs(v.Y - yMm)) <= radiusMm) { near = true; break; }
            if (!near) return NodeDown.None;                       // 没抓到顶点就照常：整只挪动，不逼谁先转换
            if (!TryConvertToCurve(out _)) return NodeDown.None;
            // 转换已经录过快照——"抓顶点→转→拖这一点"是**一个手势**，撤销按手势数（第 49 棒立的口径），
            // BeginDrag 里那次 Capture 必须压掉，否则 Ctrl+Z 只退回"刚转完"，退不回多边形。
            var drag = DragMode.None;
            WithoutCapture(() => drag = BeginDrag(xMm, yMm, radiusMm));
            return drag == DragMode.None ? NodeDown.Handled : NodeDown.Drag;
        }
        return NodeDown.None;
    }

    /// <summary>在最近的一段上加一个点（de Castejau 分裂，原曲线逐点同形）。加不上就如实说。</summary>
    private bool AddNodeAt(TemplateElement element, double xMm, double yMm)
    {
        Capture();
        var index = CurveGeometry.AddNode(element, xMm, yMm);
        if (index < 0)
        {
            ReleaseCapture();
            StatusText = "没找到能加点的那一段——离曲线太远或它已到头。";
            return false;
        }
        CurrentNodeIndex = index;
        Touch();
        RebuildSample();
        RecomputeIssues();
        StatusText = "加了一个点（曲线形状没变，新点落在原线上）。拖它改形，选中它按 Delete 撤掉。";
        return true;
    }

    /// <summary>
    /// 把选中的多边形/矩形<strong>转成闭合曲线</strong>（CDR「转换为曲线」同义，一步可撤销）。
    /// 带圆角的矩形拒绝并说原因——圆角是四段弧，硬转会把圆角静默丢掉，那比不给转更坏。
    /// </summary>
    public bool TryConvertToCurve(out TemplateElement result)
    {
        result = null!;
        var index = SelectedRow is null ? -1 : _template.Elements.IndexOf(SelectedRow.Element);
        if (index < 0)
        {
            StatusText = "还没选中要转换的元素。";
            return false;
        }
        var converted = ShapeGeometry.ToClosedCurve(_template.Elements[index]);
        if (converted is null)
        {
            StatusText = _template.Elements[index].Kind == ElementKind.Rect && _template.Elements[index].CornerRadii() is var r
                && (r.TopLeft > 1e-9 || r.TopRight > 1e-9 || r.BottomRight > 1e-9 || r.BottomLeft > 1e-9)
                ? "带圆角的矩形暂不转换——圆角是四段弧，直接转会把圆角丢掉（先把四格圆角清 0 再转）。"
                : "这个元素转不成曲线。";
            return false;
        }
        Capture();
        _template.Elements[index] = converted;
        RefreshElements();
        SelectedRow = Elements.FirstOrDefault(r => ReferenceEquals(r.Element, converted));
        Touch();
        RebuildSample();
        RecomputeIssues();
        StatusText = "已转为曲线：顶点可拖、双击段可加点、选中点可按 Delete 删；整只框的拖角缩放与「宽(mm)/高(mm)」照旧可用。"
            + "边数不再起作用（要改边数请 Ctrl+Z 退回多边形）。";
        result = converted;
        return true;
    }

    /// <summary>删掉当前节点（形状工具下的 Delete）。护栏说不许删就照实说，不闷头不动。</summary>
    public void RemoveCurrentNode()
    {
        var element = SelectedRow?.Element;
        if (element is null || element.Kind != ElementKind.Line || CurrentNodeIndex < 0)
        {
            StatusText = "还没选中要删的点——先点它一下。";
            return;
        }
        Capture();
        if (!CurveGeometry.RemoveNode(element, CurrentNodeIndex))
        {
            ReleaseCapture();
            StatusText = CurveGeometry.IsClosed(element)
                ? "闭合曲线至少得留三个点，首尾那个点也不能删。"
                : "两端不能删——那条线就没方向了。";
            return;
        }
        CurrentNodeIndex = -1;
        Touch();
        RebuildSample();
        RecomputeIssues();
        StatusText = "点删掉了。";
    }

    // ---------- 当前节点与三态（CorelDRAW：使节点成为尖突 / 平滑节点 / 生成对称节点）----------

    /// <summary>
    /// 刚抓过的那个节点（<see cref="CurveGeometry.NodesOf"/> 那张全节点表里的下标，0 = 起点）。
    /// <para>画布上"哪个方块是实心的"、方向线画在谁身上、那三颗按钮能不能点，全看这一个数。</para>
    /// </summary>
    public int CurrentNodeIndex
    {
        get => _currentNode;
        internal set
        {
            if (_currentNode == value) return;
            _currentNode = value;
            Raise(nameof(CurrentNodeIndex));
            Raise(nameof(HasCurrentNode));
            CanvasChanged?.Invoke();
        }
    }
    private int _currentNode = -1;

    public bool HasCurrentNode => _currentNode >= 0;

    /// <summary>使当前节点成为尖突（两柄收掉，曲线在此折断）。</summary>
    public RelayCommand NodeCornerCommand { get; private set; } = null!;

    /// <summary>平滑当前节点：两柄共线、各留原长。</summary>
    public RelayCommand NodeSmoothCommand { get; private set; } = null!;

    /// <summary>给当前节点生成对称柄：共线且等长。</summary>
    public RelayCommand NodeSymmetricCommand { get; private set; } = null!;

    /// <summary>三态命令共用的一步编辑：录撤销 → 改当前节点 → 刷新（与拖动那几处同一套口径）。</summary>
    private void ApplyNodeType(Action<TemplateElement, int> edit)
    {
        var element = SelectedRow?.Element;
        if (element is null || _currentNode < 0) return;
        Capture();
        edit(element, _currentNode);
        Touch();
        RebuildSample();
        RecomputeIssues();
        CanvasChanged?.Invoke();
    }

    private void BuildNodeCommands()
    {
        bool Can() => HasCurrentNode && SelectedRow?.Element is { Kind: ElementKind.Line } e && CurveGeometry.IsCurved(e);
        NodeCornerCommand = new RelayCommand(() => ApplyNodeType(CurveGeometry.MakeCorner), Can);
        NodeSmoothCommand = new RelayCommand(() => ApplyNodeType(CurveGeometry.MakeSmooth), Can);
        NodeSymmetricCommand = new RelayCommand(() => ApplyNodeType(CurveGeometry.MakeSymmetric), Can);
    }

    /// <summary>
    /// 按下鼠标：<paramref name="handleRadiusMm"/> 由控件按当前缩放换算（屏幕上约 8 像素）。
    /// 命中元素即选中并准备拖动；点空白则取消选中。
    /// <para><paramref name="anchor"/> = 按住 Shift 时的锚点（<see cref="ResizeAnchor.Center"/> = 绕中心向四周，
    /// 与 CorelDRAW 同口径，第 45 棒实测）；<paramref name="lockAxis"/> = 按住 Ctrl，
    /// 移动时锁到水平或垂直一根轴上。</para>
    /// <para><strong>贝塞尔工具不走这条路</strong>：那颗工具切过去之后，控件直接调
    /// <see cref="BeginPath"/>/<see cref="DragPath"/>/<see cref="EndPathSegment"/>。</para>
    /// </summary>
    public DragMode BeginDrag(double xMm, double yMm, double handleRadiusMm,
        ResizeAnchor anchor = ResizeAnchor.Opposite, bool lockAxis = false, bool shiftHeld = false)
    {
        // 命中【不】用墨迹盒：AI 行式模板每行是一条全宽行带，只认墨迹会让"点文字旁边的空白选不中这一行"，
        // 比改之前更难选。分工是刻意的：**点得中 = 行带（宽容）**，**看得见框、抓得到句柄 = 墨迹（精确）**。
        // 第 63 棒①补一条：命中范围还要并上量出来的墨迹盒——永不折行的字能排出行带右端，
        // 只认行带就抓不住那一段（用户："右半段无法移动"）。墨迹盒只有 App 量得了（Core 不许碰 WPF）。
        var index = EditGeometry.TopmostAt(_template, xMm, yMm, inkBoxes: DisplayBoxOf);
        if (index < 0 && SelectedRow?.Element is { Kind: ElementKind.Line } selected && CurveGeometry.IsCurved(selected)
            && CurveGeometry.HandleAt(selected, xMm, yMm, handleRadiusMm) is not null)
        {
            // 柄头常常伸在弧的外面：先按"元素本体命中"拦一道就永远抓不到它（CDR 同样是先选中物件、再拖节点）。
            index = _template.Elements.IndexOf(selected);
        }
        _dragMode = DragMode.None;
        _dragIndex = -1;
        _dragSnapshot = null;
        _dragAnchor = anchor;
        _dragLockAxis = lockAxis;
        _activeGuides = Array.Empty<GuideLine>();

        if (index < 0)
        {
            SelectedRow = null;
            CurrentNodeIndex = -1;
            return DragMode.None;
        }

        var element = _template.Elements[index];
        if (!ReferenceEquals(SelectedRow?.Element, element)) CurrentNodeIndex = -1;  // 换了一个元素，别把上一个的当前节点带过去
        SelectedRow = Elements.FirstOrDefault(r => ReferenceEquals(r.Element, element));

        Capture();
        _dragSnapshot = element.CloneTemplate();
        // 墨迹盒"相对排版盒"的偏移与尺寸，按下这一刻量一次就够（此时缓存与版面都是新鲜的）。
        // 拖动中若每帧再去读 DisplayBoxOf，拿到的是**上一帧位置**量出来的盒：RestoreGeometry 把元素
        // 搬回快照后，那个盒还留在上一帧的地方，钳制基准逐帧错位 —— 用户看到的就是抖动 + 莫名被限制。
        _dragInkRel = RelativeInkOf(element);
        _dragStart = (xMm, yMm);
        _dragIndex = index;

        // 曲线上的节点/柄优先：抓中它们时动的是那一个点，不是整条元素。
        if (element.Kind == ElementKind.Line && CurveGeometry.IsCurved(element)
            && CurveGeometry.HandleAt(element, xMm, yMm, handleRadiusMm) is { } hit)
        {
            _curveHit = hit;
            CurrentNodeIndex = hit.Index;  // 抓到的这个点就是当前节点：方向线与三态按钮都作用在它身上
            _dragMode = hit.Part == CurvePart.Node ? DragMode.Node : DragMode.Handle;
            _dragHandle = ResizeHandle.None;
            return _dragMode;
        }

        var handle = EditGeometry.HandleAt(element, xMm, yMm, handleRadiusMm, DisplayBoxOf(element));
        _dragHandle = handle;
        _dragMode = handle == ResizeHandle.None ? DragMode.Move : DragMode.Resize;
        // 第 63 棒⑥：按住 Shift 移动 = 只沿水平或垂直一根轴走（缩放那一档 Shift 仍是"绕中心"，不动）。
        if (_dragMode == DragMode.Move && shiftHeld) _dragLockAxis = true;
        return _dragMode;
    }

    // ---------- 显示盒（第 44 棒：选中框贴文字墨迹，不再框整条行带） ----------

    private readonly Dictionary<TemplateElement, (double X, double Y, double Width, double Height)?> _displayBoxes = new();
    private ResizeAnchor _dragAnchor;
    private bool _dragLockAxis;
    private (double X, double Y, double Width, double Height)? _dragInkRel;
    private CurveHit? _curveHit;

    /// <summary>
    /// 元素"看得见的那一块"（毫米、未旋转）：文本 = <see cref="TextFit"/> 实测的墨迹盒按字面拉伸
    /// 绕排版盒中心放大（与渲染同一锚点同一顺序）；其余元素返回 null = 用默认 VisualBoxOf。
    /// <para>结果随 <see cref="SampleLayout"/> 一起作废（RebuildSample 里清缓存）——量的是"这一版排出来
    /// 什么样"，内容/字号/拉伸一变墨迹就变。命中、句柄、选择框三处共用它，不许各量各的。</para>
    /// </summary>
    public (double X, double Y, double Width, double Height)? DisplayBoxOf(TemplateElement element)
    {
        if (_displayBoxes.TryGetValue(element, out var cached)) return cached;
        var box = ComputeDisplayBox(element);
        _displayBoxes[element] = box;
        return box;
    }

    private (double X, double Y, double Width, double Height)? ComputeDisplayBox(TemplateElement element)
    {
        if (element.Kind != ElementKind.Text) return null;

        // 按引用找回这一元素排出来的那条文本项（被隐藏的文本行没有版面项 → 退回默认盒）。
        var item = SampleLayout.Items.OfType<LabelGou.Core.Layout.TextItem>()
            .FirstOrDefault(i => ReferenceEquals(i.Source, element));
        if (item is null) return null;

        // 量法只有一份（TextInkBox）：编辑器画框、摆位钳制、越界检查共用它，不许各推一遍。
        return LabelGou.App.Rendering.TextInkBox.Measure(item);
    }

    /// <summary>拖动中：每次都从按下时的快照重算，保证不累积误差、也不会越界。</summary>
    public void DragTo(double xMm, double yMm)
    {
        if (_dragMode == DragMode.None || _dragSnapshot is null || _dragIndex < 0) return;
        if (_dragIndex >= _template.Elements.Count) return;

        var element = _template.Elements[_dragIndex];
        RestoreGeometry(element, _dragSnapshot);
        var dx = xMm - _dragStart.X;
        var dy = yMm - _dragStart.Y;

        if ((_dragMode == DragMode.Node || _dragMode == DragMode.Handle) && _curveHit is { } hit)
        {
            // 每帧从按下时的快照重算（与 Move/Resize 同一口径）：不累积误差，也保证 Esc 一次回到原位。
            var pts = CurveGeometry.NodesOf(_dragSnapshot);
            if (hit.Index >= pts.Count) return;
            var n = pts[hit.Index];
            if (_dragMode == DragMode.Node)
            {
                pts[hit.Index] = n with { X = n.X + dx, Y = n.Y + dy };
                // 闭合曲线的接缝【只在首尾真重合时】才是同一个可见点：拖一个另一个跟着走
                // （与 CurveGeometry.MoveNode 同口径，不然"拖顶点转出来的闭合曲线"一拖就裂口——第 53 棒）。
                // 「转为曲线」产的那一种首尾是两个不同的角，无条件同步会把末点叠到首点上、当场塌一角（第 85 棒）。
                if (CurveGeometry.IsClosed(element) && CurveGeometry.SeamCoincides(_dragSnapshot)
                    && (hit.Index == 0 || hit.Index == pts.Count - 1))
                {
                    var twin = hit.Index == 0 ? pts.Count - 1 : 0;
                    pts[twin] = pts[twin] with { X = n.X + dx, Y = n.Y + dy };
                }
            }
            else
            {
                var (hx, hy) = hit.Part == CurvePart.Out ? (n.OutX + dx, n.OutY + dy) : (n.InX + dx, n.InY + dy);
                // 平滑节点（两根柄成一直线）拖一边另一边跟着镜像——这是"类 CDR"里最常用的一半手感；
                // 尖角节点（两柄不在一条线上，或只有一根）只动这一根，不然调不动单侧切线。
                var smooth = CurveGeometry.IsSmooth(n);
                pts[hit.Index] = hit.Part == CurvePart.Out
                    ? n with { OutX = hx, OutY = hy, InX = smooth ? -hx : n.InX, InY = smooth ? -hy : n.InY }
                    : n with { InX = hx, InY = hy, OutX = smooth ? -hx : n.OutX, OutY = smooth ? -hy : n.OutY };
            }
            CurveGeometry.ApplyNodes(element, pts);
            RebuildSample();
            CanvasChanged?.Invoke();
            return;
        }

        if (_dragMode == DragMode.Move)
        {
            if (_dragLockAxis)
            {
                // Ctrl = 只沿一根轴走（CorelDRAW 实测：Ctrl+移动锁水平或垂直），位移更大的那根说了算。
                if (Math.Abs(dx) >= Math.Abs(dy)) dy = 0; else dx = 0;
            }
            // proposed 用的是【包围盒左上角】而不是元素原点：MoveTo/Snap 的坐标口径是盒。
            // 两者对直线以下元素并不相同（从右往左画的线、或弧身凸出两端的曲线），差多少就跳多少。
            var boxAtStart = EditGeometry.BoxOf(_dragSnapshot);
            var proposed = (X: boxAtStart.X + dx, Y: boxAtStart.Y + dy);
            var occupancy = DragInk(element);
            if (_snapEnabled)
            {
                var snapped = EditGeometry.Snap(_template, _dragIndex, proposed.X, proposed.Y, new SnapOptions
                {
                    Enabled = true,
                    SnapToGrid = _snapToGrid,
                    GridStepMm = _gridStepMm,
                    SnapNeighbors = true,
                }, occupancy);
                _activeGuides = snapped.Guides;
                EditGeometry.MoveTo(_template, _dragIndex, snapped.X, snapped.Y, occupancy);
            }
            else
            {
                _activeGuides = Array.Empty<GuideLine>();
                EditGeometry.MoveBy(_template, _dragIndex, dx, dy, occupancy);
            }
        }
        else
        {
            // 第 45 棒的根治口：**锚点闭环**。Core 量不了字（不许碰 WPF），所以在这里用生产量具
            // 量出拖前/拖后两块墨迹盒，把"该钉住的那个点"的残差用**纯平移**补掉。
            // 不这么做，文本的拉伸就永远绕着排版盒中心长（中心 = X + Width/2 会随宽度自己搬走），
            // 用户看到的永远是"每拖一次缩放，位置就偏一次"。
            var before = DragInk(element) ?? MeasuredBox(element);
            EditGeometry.ResizeBy(_template, _dragIndex, _dragHandle, dx, dy, _dragAnchor, before);
            RebuildSample();
            var after = MeasuredBox(element);
            var (shiftX, shiftY) = EditGeometry.AnchorShift(before, after, _dragHandle, _dragAnchor);
            if (Math.Abs(shiftX) > 0.002 || Math.Abs(shiftY) > 0.002)
            {
                element.X += shiftX;
                element.Y += shiftY;
                RebuildSample();
            }
            WarnWhenScalingCappedByBandWidth(element, before, after, dx, dy);
            if (element.Kind == ElementKind.Barcode) SyncBarcodeSizing(element, before);
        }

        RebuildSample();
        CanvasChanged?.Invoke();
    }

    /// <summary>元素"看得见的那一块"：文本 = 实测墨迹盒，其余 = 视觉盒（含拉伸）。量不到就退回视觉盒，不猜。</summary>
    private (double X, double Y, double Width, double Height) MeasuredBox(TemplateElement element)
        => DisplayBoxOf(element) ?? EditGeometry.VisualBoxOf(element);

    /// <summary>
    /// 摆位/吸附/对齐该看哪个盒（第 46 棒）：文本 = 看得见的墨迹；其余返回 null = 沿用排版盒（两者本就相同）。
    /// <para>不这么分，一行 20mm 的字会被一条 130mm 的隐形行带顶住——纸 140 时整行只有 5mm 活动量。</para>
    /// </summary>
    private (double X, double Y, double Width, double Height)? OccupancyOf(TemplateElement element)
        => element.Kind == ElementKind.Text ? MeasuredBox(element) : null;

    /// <summary>墨迹盒相对排版盒的偏移与尺寸（按下那一刻量一次；两者永远同幅，只差一个平移）。</summary>
    private (double X, double Y, double Width, double Height)? RelativeInkOf(TemplateElement element)
    {
        var ink = OccupancyOf(element);
        if (ink is null) return null;
        var box = EditGeometry.BoxOf(element);
        return (ink.Value.X - box.X, ink.Value.Y - box.Y, ink.Value.Width, ink.Value.Height);
    }

    /// <summary>这一帧该用的占位盒：排版盒当前位置 + 按下时记下的相对偏移。不读缓存，避免拿到上一帧的盒。</summary>
    private (double X, double Y, double Width, double Height)? DragInk(TemplateElement element)
    {
        var rel = _dragInkRel;
        if (rel is null) return null;
        return (element.X + rel.Value.X, element.Y + rel.Value.Y, rel.Value.Width, rel.Value.Height);
    }

    /// <summary>
    /// 条码拖完之后，把框的变化翻译回 CorelDRAW 向导那两格（第 59 棒①，用户：「拖右下角等比放大时
    /// 只对条码进行拉长，并没有等比放大」）。
    /// <para>病根：X 尺寸来自参数、条高来自框，所以拖角只是把框拉大——条只跟着变高，看着就是"拉长"。
    /// 翻译规则照 CDR：<strong>宽说了算</strong>——框宽变成几倍，缩放比例就乘几倍（条真的变粗）；
    /// 拖<strong>角</strong>时高跟着同比例走（等比）；拖<strong>上下边</strong>＝那格「条形码高度」；
    /// 拖<strong>左右边</strong>＝只改 X。高度倍数按拖完的框高回写，否则下一次按 <c>BoxOf</c> 算会把用户拖出来的高又改回去。</para>
    /// </summary>
    private void SyncBarcodeSizing(TemplateElement element,
        (double X, double Y, double Width, double Height) before)
    {
        if (element.BarcodeSize is not { } sizing || before.Width <= 0 || element.Width <= 0) return;
        var ratio = element.Width / before.Width;
        var isCorner = (_dragHandle & (ResizeHandle.Left | ResizeHandle.Right)) != 0
                       && (_dragHandle & (ResizeHandle.Top | ResizeHandle.Bottom)) != 0;
        if (isCorner && before.Height > 0)
            element.Height = Math.Min(before.Height * ratio, _template.HeightMm);   // ResizeBy 的夹紧管不到这一步（第 62 棒：拖角放大能把框顶出纸外）

        var units = element.ShowBarcodeText
            ? BarcodeBars.HeightUnits
            : BarcodeBars.HeightUnits - BarcodeBars.TopMarginUnits - BarcodeBars.TextBandUnits;
        var scaled = sizing with { ScalePercent = Math.Clamp(sizing.ScalePercent * ratio, 1, 1000) };
        var fullHeightMm = units * scaled.ModuleMm;
        element.BarcodeSize = fullHeightMm > 0
            ? scaled with { HeightFactor = Math.Clamp(element.Height / fullHeightMm, 0.05, 20) }
            : scaled;
    }

    /// <summary>
    /// 文本角柄放大被行带宽度顶住时说一句人话（第 45 棒）。
    /// <para>为什么需要：<c>ShrinkToFit</c>（自动缩字）在"字号撑到比盒宽还宽"时会把字号压回去，
    /// 于是拖了角却不见得变大——那是设计（宁可缩字也不让字折出去印糊），不是坏了。
    /// 不说清楚，用户只会以为手势失灵（同族：§十-A 的"点了没反应"那一类）。</para>
    /// </summary>
    private void WarnWhenScalingCappedByBandWidth(TemplateElement element,
        (double X, double Y, double Width, double Height) before,
        (double X, double Y, double Width, double Height) after, double dxMm, double dyMm)
    {
        if (element.Kind != ElementKind.Text) return;
        var isCorner = (dxMm != 0 || dyMm != 0)
            && (_dragHandle & (ResizeHandle.Left | ResizeHandle.Right)) != 0
            && (_dragHandle & (ResizeHandle.Top | ResizeHandle.Bottom)) != 0;
        if (!isCorner || before.Width <= 0) return;

        var (ldx, ldy) = EditGeometry.ToLocalDelta(element, dxMm, dyMm);
        var wanted = EditGeometry.UniformRatio(before, _dragHandle, _dragAnchor, ldx, ldy);
        var got = after.Width / before.Width;
        if (wanted - got > 0.02)
            StatusText = $"这行已经撑满行带宽度，只能到 {got:0.##} 倍——要再大，先在右侧把「宽(mm)」加宽（加宽会改折行判定，所以不代你动）。";
    }

    public void EndDrag()
    {
        if (_dragMode == DragMode.None) return;
        // 只点了一下、什么都没挪：不置脏，也不留一步空撤销（第 62 棒审计——点选几下就"未保存"，
        // 而撤销栈上限 50 会被这些空步吃光，真历史反而挤掉了）。
        if (_dragSnapshot is not null && _dragIndex >= 0 && _dragIndex < _template.Elements.Count
            && TemplateHistory.Same(_dragSnapshot, _template.Elements[_dragIndex]))
        {
            _dragMode = DragMode.None;
            _dragIndex = -1;
            _dragSnapshot = null;
            _dragHandle = ResizeHandle.None;
            _curveHit = null;
            _activeGuides = Array.Empty<GuideLine>();
            _history.DiscardTop();
            Editing?.Reload();
            CanvasChanged?.Invoke();
            return;
        }
        _dragMode = DragMode.None;
        _dragIndex = -1;
        _dragSnapshot = null;
        _dragHandle = ResizeHandle.None;
        _curveHit = null;
        _activeGuides = Array.Empty<GuideLine>();
        Editing?.Reload();
        Touch();
        RecomputeIssues();
        CanvasChanged?.Invoke();
    }

    /// <summary>Esc 取消本次拖动：元素回到按下时的位置，刚录的那步历史也收回去。</summary>
    public void CancelDrag()
    {
        if (_dragMode == DragMode.None) return;
        if (_dragSnapshot is not null && _dragIndex >= 0 && _dragIndex < _template.Elements.Count)
            RestoreGeometry(_template.Elements[_dragIndex], _dragSnapshot);
        _dragMode = DragMode.None;
        _dragIndex = -1;
        _dragSnapshot = null;
        _dragHandle = ResizeHandle.None;
        _curveHit = null;
        _activeGuides = Array.Empty<GuideLine>();
        ReleaseCapture();
        Editing?.Reload();       // 元素已回原位，面板那几格也得跟着回去（EndDrag 有这一步，这里原来漏了）
        StatusText = "已取消这次拖动。";
    }

    /// <summary>方向键微调：一步 <paramref name="stepMm"/> 毫米。</summary>
    public void Nudge(double dxMm, double dyMm)
    {
        var row = SelectedRow;
        if (row is null) return;
        var index = _template.Elements.IndexOf(row.Element);
        if (index < 0) return;

        Capture();
        EditGeometry.MoveBy(_template, index, dxMm, dyMm, OccupancyOf(row.Element));
        Touch();
        RebuildSample();
        RecomputeIssues();
        CanvasChanged?.Invoke();
    }

    // ---------- 撤销 / 保存 ----------

    public void Undo()
    {
        if (!_history.Undo(_template)) return;
        AfterHistoryChange("已撤销一步。");
    }

    public void Redo()
    {
        if (!_history.Redo(_template)) return;
        AfterHistoryChange("已重做一步。");
    }

    private void AfterHistoryChange(string message)
    {
        _suppressCapture = true;
        try
        {
            SyncTemplateLevel();
            RefreshElements();
        }
        finally
        {
            _suppressCapture = false;
        }
        Touch();
        RebuildSample();
        RecomputeIssues();
        StatusText = message;
    }

    private void SyncTemplateLevel()
    {
        _name = _template.Name;
        _note = _template.Note;
        _widthMm = _template.WidthMm;
        _heightMm = _template.HeightMm;
        _paddingMm = _template.PaddingMm;
        _borderMm = _template.BorderMm;
        foreach (var property in new[] { nameof(Name), nameof(Note), nameof(WidthMm), nameof(HeightMm), nameof(PaddingMm), nameof(BorderMm), nameof(Title) })
        {
            Raise(property);
        }
    }

    /// <summary>
    /// 存盘前的闸门：Core 的校验器量不到墨迹（不许碰 WPF），所以"字排到纸外"这一条只能由编辑器把。
    /// <para>第 46 棒：不加这道闸，永不折行的文字就能带着出纸的版面存进模板库——正是"会印错且看不见"那一类。</para>
    /// <para>第 60 棒②（用户：「文本或其他元素处于边缘时会触发——改成确定／跳过」）：拦下之后不止"回去改"一条路，
    /// 多给一颗「跳过」。<strong>跳过只降级"探出纸"这一族</strong>（<c>allowOffLabel</c> 一路传到 <see cref="TemplateStore.Save"/>），
    /// 未知字段、制式不认识、宽高为 0 那些照拦；④⑤ 步出纸前那道按真数据量的闸也不认这个参数。</para>
    /// </summary>
    private bool GateSave(out bool allowOffLabel)
    {
        allowOffLabel = false;
        RecomputeIssues();
        if (!HasError) return false;
        var first = Issues.FirstOrDefault(m => m.Contains("探出标签")) ?? Issues.FirstOrDefault();
        if (AskSkipIssues is not null && AskSkipIssues(Issues))
        {
            allowOffLabel = true;
            AppLog.Warning($"编辑器按「跳过」放行存盘（只降级探出纸这一族）：{first}");
            StatusText = "这些问题先不管，继续存盘（越界那几条会降成提示；出纸前那道闸照旧会拦）。";
            return false;
        }
        Report("模板还有问题，先解决再存：" + Environment.NewLine + string.Join(Environment.NewLine, Issues));
        AppLog.Warning($"编辑器拒绝存盘：{first}");
        return true;
    }

    public void Save()
    {
        SyncIntoTemplate();
        if (GateSave(out var allowOffLabel)) return;

        if (Snapshot is { } target)
        {
            // 定稿只写主窗那份内存里的行覆盖：模板库、③ 步下拉、纸规、张数、页数一个都不动。
            // 刻意不发 Saved——主窗订阅的是「库里存好了，去刷新 ③ 步列表并选中」，这里库里什么都没多。
            IsDirty = false;
            Raise(nameof(IsDirty));
            RecomputeIssues();
            SnapshotSaved?.Invoke(_template);
            StatusText = $"已只给{target.Title}定稿；这份模板本身没动，其他行不受影响。";
            AppLog.Info($"单张定稿保存：{target.Title}（未写模板库）");
            CloseRequested?.Invoke();
            return;
        }

        var stale = _savedFileName is null ? null : Path.Combine(_store.UserDirectory, _savedFileName);
        var (saved, fileName, issues) = _store.Save(_template, allowOffLabel: allowOffLabel);
        if (!saved)
        {
            RecomputeIssues(issues);
            Report("模板还没存上，先解决下面这些问题：" + Environment.NewLine + string.Join(Environment.NewLine, issues.ErrorMessages()));
            return;
        }

        _savedFileName = fileName;
        if (stale is not null && File.Exists(stale) && !string.Equals(Path.GetFileName(stale), fileName, StringComparison.Ordinal))
        {
            try
            {
                File.Delete(stale);   // 改过名 → 删掉旧文件，免得列表里出现两个同名模板
            }
            catch (Exception ex)
            {
                AppLog.Warning("删除改名前的模板文件失败：" + ex.Message);
            }
        }

        IsDirty = false;
        Raise(nameof(IsDirty));
        RecomputeIssues(issues);
        Saved?.Invoke(_template);
        StatusText = $"已保存到 {fileName}，主窗口选它就能用了。";
        CloseRequested?.Invoke();
    }

    /// <summary>另存为用户副本（内置模板或想留底时用）。</summary>
    public void SaveAsCopy()
    {
        if (IsSnapshotMode)
        {
            // 顶栏那颗按钮在定稿模式里是灰的；这一道兜住任何绕过界面的调用（脚本、快捷键、以后加的入口）。
            Report("这一张的定稿不能另存成模板：里面的文字已经写死，别的行拿它去印会全印成这一行的货。要留底请在③ 步「编辑模板…」里改模板。");
            return;
        }

        SyncIntoTemplate();
        if (GateSave(out var allowOffLabel)) return;
        var copy = TemplateFactory.CopyOf(_template, string.IsNullOrWhiteSpace(Name) ? _template.Name + " 副本" : Name.Trim() + " 副本");
        var (saved, fileName, issues) = _store.Save(copy, allowOffLabel: allowOffLabel);
        if (!saved)
        {
            RecomputeIssues(issues);
            Report("副本没存上：" + Environment.NewLine + string.Join(Environment.NewLine, issues.ErrorMessages()));
            return;
        }

        RefreshElements();
        RecomputeIssues(issues);
        // 走 SavedAsCopy 而不是 Saved：存到盘上的是一份新副本，当前这份的未保存改动还在窗口里。
        // 上一版在这里发 Saved，界面就把「关窗不必再问」的守卫解了，用户接着关窗就静默丢了原模板的改动。
        SavedAsCopy?.Invoke(copy);
        StatusText = $"已另存为用户模板 {fileName}。";
    }

    /// <summary>丢弃未保存的改动，回到上次保存的样子。</summary>
    public void Revert()
    {
        if (IsSnapshotMode)
        {
            Report("这一张的定稿不存文件，没有「上次保存的版本」可回退：窗内改错了用「撤销」(Ctrl+Z)；" +
                   "要整张回到模板的样子，关掉这扇窗后在缩略一览里点那一格的「恢复成跟模板一致」。");
            return;
        }

        if (_savedFileName is null)
        {
            Report("这份模板还没保存过，没有可回退的版本。");
            return;
        }
        var path = Path.Combine(_store.UserDirectory, _savedFileName);
        if (!File.Exists(path))
        {
            Report("找不到上次保存的文件，无法回退。");
            return;
        }

        var (template, issues) = _store.ReadFile(path);
        if (template is null)
        {
            RecomputeIssues(issues);
            Report("上次保存的文件读不回来了。");
            return;
        }

        _history.Clear();
        _suppressCapture = true;
        try
        {
            template.CopyInto(_template);
            SyncTemplateLevel();
            RefreshElements();
        }
        finally
        {
            _suppressCapture = false;
        }
        IsDirty = false;
        Raise(nameof(IsDirty));
        RebuildSample();
        RecomputeIssues();
        StatusText = "已回退到上次保存的版本。";
        CanvasChanged?.Invoke();
    }

    private void SyncIntoTemplate()
    {
        _template.Name = string.IsNullOrWhiteSpace(Name) ? "未命名模板" : Name.Trim();
        _template.Note = Note;
        _template.WidthMm = Math.Max(1, WidthMm);
        _template.HeightMm = Math.Max(1, HeightMm);
        _template.PaddingMm = Math.Max(0, PaddingMm);
        _template.BorderMm = Math.Max(0, BorderMm);
        _template.BuiltIn = false;   // 存进去的一律是用户模板；内置不可覆盖由 Store 再兜一道
    }

    // ---------- 内部支撑 ----------

    private void ClampAllElements()
    {
        foreach (var element in _template.Elements)
        {
            var box = EditGeometry.BoxOf(element);
            element.Width = Math.Min(Math.Max(EditGeometry.MinSideMm, element.Width), Math.Max(EditGeometry.MinSideMm, _template.WidthMm));
            element.Height = Math.Min(Math.Max(EditGeometry.MinSideMm, element.Height), Math.Max(EditGeometry.MinSideMm, _template.HeightMm));
            EditGeometry.MoveTo(_template, _template.Elements.IndexOf(element),
                Math.Min(box.X, Math.Max(0, _template.WidthMm - box.Width)),
                Math.Min(box.Y, Math.Max(0, _template.HeightMm - box.Height)));
            if (element.Kind == ElementKind.Line)
            {
                element.X2 = Math.Clamp(element.X2, 0, _template.WidthMm);
                element.Y2 = Math.Clamp(element.Y2, 0, _template.HeightMm);
            }
        }
        RebuildSample();
        RecomputeIssues();
        CanvasChanged?.Invoke();
    }

    private static void RestoreGeometry(TemplateElement target, TemplateElement snapshot)
    {
        target.X = snapshot.X;
        target.Y = snapshot.Y;
        target.Width = snapshot.Width;
        target.Height = snapshot.Height;
        target.X2 = snapshot.X2;
        target.Y2 = snapshot.Y2;
        // 第 42 棒补：拖角柄时字号会跟着等比缩放，而 DragTo 是「每帧从快照重算」的写法 ——
        // 不把字号一起恢复，缩放就会逐帧累积（拖一下字大得离谱，撤销也只能退回拖动前）。
        target.FontSizePt = snapshot.FontSizePt;
        // 第 43 棒同因：文本边柄拖的是字面拉伸倍率（RotationDeg 由面板改、拖动不碰，一并带上以防别的改动漏恢复）。
        target.TextScaleX = snapshot.TextScaleX;
        target.TextScaleY = snapshot.TextScaleY;
        // 第 49 棒：曲线三个字段必须一起恢复。DragTo 是"每帧从快照重算"，漏了节点就会出现
        // 拖一下节点、弧身留在原地，而且误差逐帧累积。列表要拷一份，不能与快照共用同一个 List。
        target.Nodes = snapshot.Nodes is { } nodes ? new List<CurveNode>(nodes) : null;
        target.StartOut = snapshot.StartOut;
        target.EndIn = snapshot.EndIn;
        // 第 62 棒审计：条码那四格尺寸参数也在这族里——不恢复，拖角每帧把缩放比例自乘一次（一次拖动就能顶到
        // 1000 % 上限、条粗得像栅栏，且撤销只能退回拖动前）。
        target.BarcodeSize = snapshot.BarcodeSize;
    }

    /// <summary>改动之前录一步快照（同一属性的连续输入只录第一次，避免打字打出一个栈）。</summary>
    private void Capture()
    {
        if (_suppressCapture) return;
        _history.Capture(_template);
    }

    /// <summary>把这段操作里所有 <see cref="Capture"/> 压成"不录"——一个手势已经录过第一步时用它。</summary>
    private void WithoutCapture(Action work)
    {
        var was = _suppressCapture;
        _suppressCapture = true;
        try { work(); }
        finally { _suppressCapture = was; }
    }

    /// <summary>操作发现做不下去时把刚录的快照丢掉，免得撤销时跳过一个空步。</summary>
    private void ReleaseCapture()
    {
        if (_history.CanUndo) _history.Undo(_template);
        _suppressCapture = true;
        try
        {
            SyncTemplateLevel();
            RefreshElements();
        }
        finally
        {
            _suppressCapture = false;
        }
        RebuildSample();
        RecomputeIssues();
        CanvasChanged?.Invoke();
    }

    private void OnElementEdited()
    {
        Touch();
        RebuildSample();
        RecomputeIssues();
        CanvasChanged?.Invoke();
    }

    private void Touch()
    {
        if (!IsDirty)
        {
            IsDirty = true;
            Raise(nameof(IsDirty));
        }
        CommandManager.InvalidateRequerySuggested();
    }

    public void RefreshElements()
    {
        var keep = SelectedRow?.Element;
        var keepOrdinal = SelectedRow?.Ordinal ?? -1;      // 撤销/重做会把元素换成克隆体，引用必然找不回（第 62 棒）
        Elements.Clear();
        for (var i = 0; i < _template.Elements.Count; i++) Elements.Add(new ElementRow(i, _template.Elements[i]));
        SelectedRow = Elements.Count == 0 ? null
            : keep is null ? null
            : Elements.FirstOrDefault(r => ReferenceEquals(r.Element, keep))
              ?? (keepOrdinal >= 0 && keepOrdinal < Elements.Count ? Elements[keepOrdinal] : Elements.LastOrDefault());
        LayerRows = Elements.Reverse().ToList();
        Raise(nameof(LayerRows));
        CanvasChanged?.Invoke();
    }

    public void RebuildSample()
    {
        // 显示盒量的是"这一版排出来什么样"，版面一变缓存必须作废（命中/句柄/选择框三处共用它）。
        _displayBoxes.Clear();
        try
        {
            // 编辑器的职责就是”照参考图对齐”，所以画布里得看得见那张不上纸的底图（includeReference:true）。
            // 第 42 棒：样例记录改用 TemplateSample.ForTemplate —— 按这份模板实际引用的列补样例值，
            // 否则 AI 行式模板里那些 {{col:列名}} 全取不到值、整行被隐藏，画布就成了”框在字没了”
            // （用户报的第三条）。这条只服务”给人看版面”，出纸闸那条路一律不用它（见 TemplateSample 注释）。
            SampleLayout = LayoutEngine.Build(_template, PreviewRecord ?? TemplateSample.ForTemplate(_template),
                new LayoutContext(1, 1, "样例数据.xlsx", IncludeReference: true));
        }
        catch (Exception ex)
        {
            AppLog.Warning("样例版面构建失败，画布退回空白：" + ex.Message);
            SampleLayout = new LabelLayout();
            // 第 42 棒补：原来异常被悄悄吞成空白，用户分不清”模板本来就是空的”还是”画布坏了”。
            // 状态栏说一句人话，让人知道该去看日志、而不是以为模板丢了。
            StatusText = "画布渲染出了问题，这一版显示为空白（详见诊断日志）。";
        }
        CanvasChanged?.Invoke();
    }

    public void RecomputeIssues() => RecomputeIssues(WithUnresolvedTokens(WithInkOverflow(TemplateValidator.Validate(_template))));

    /// <summary>
    /// 预览用的这条数据里<strong>取不到值的占位符</strong>，逐条点名（第 66 棒，用户：「我和你说不见了是你把这个调好，
    /// 你直接给他删了还留空墨迹」——他那行只有框没有字，右边却写着「目前没有问题，可以保存」）。
    /// <para>「变量全空整条隐藏」是刻意的口径（那格空着就别印），但**别印**不等于**别说**：
    /// 这里只报 Warning（不拦存盘），说清是哪几个元素、哪几个占位符，让人当场知道这一行会是空的。</para>
    /// </summary>
    private IReadOnlyList<TemplateIssue> WithUnresolvedTokens(IReadOnlyList<TemplateIssue> issues)
    {
        if (SampleLayout.UnresolvedTokens.Count == 0) return issues;

        var list = issues.ToList();
        foreach (var token in SampleLayout.UnresolvedTokens)
        {
            var braces = "{{" + token + "}}";
            var refs = new List<string>();
            var firstRef = -1;
            for (var i = 0; i < _template.Elements.Count; i++)
                if ((_template.Elements[i].Text ?? string.Empty).Contains(braces, StringComparison.OrdinalIgnoreCase))
                {
                    refs.Add($"第 {i + 1} 个");
                    if (firstRef < 0) firstRef = i;
                }
            if (refs.Count == 0) continue;      // 版面报的令牌没有元素直接引用（字段别名一类），不硬编给某个元素
            list.Add(new TemplateIssue(IssueLevel.Warning,
                $"{string.Join("、", refs)}引用的 {braces} 在预览用的这条数据里没有值——那一行印出来会是空的（整条会被隐藏）。" +
                "④ 步编号后才有这个推算量，或者检查列名对不对。", firstRef));
        }
        return list;
    }

    /// <summary>
    /// 文本的墨迹探出纸边，按<strong>屏幕上这份样例</strong>量出来提醒（第 46 棒接手行带那份保护，第 81 棒放开摆位后扩到全部文本）。
    /// <para><strong>为什么是 Warning 不是 Error</strong>：这里量的是样例值，不是这批货的真值——
    /// 拿样例拦存盘等于冤枉一份好模板（真值更长时 ④⑤ 步那道按真数据量的闸会再拦一次，那才是该拦的地方）。
    /// 而本棒把文本摆位从纸边放开之后，再留成 Error 就是"能拖出去、存不进来"的死路（§五 记过这条）。</para>
    /// <para>三处共用 <see cref="Rendering.TextInkBox"/> 同一份量法：编辑器画框、这里提醒、出纸前闸门。</para>
    /// </summary>
    private IReadOnlyList<TemplateIssue> WithInkOverflow(IReadOnlyList<TemplateIssue> issues)
    {
        var list = issues.ToList();
        for (var i = 0; i < _template.Elements.Count; i++)
        {
            var element = _template.Elements[i];
            if (element.Kind != ElementKind.Text || !element.Visible) continue;
            var over = InkOverflowMm(element);
            if (over <= TemplateValidator.ToleranceMm) continue;
            list.Add(new TemplateIssue(IssueLevel.Warning,
                $"第 {i + 1} 个元素的字排出来探出标签约 {over:0.#} mm（屏幕上这份样例量的）。" +
                "印到纸上那一截会被刀模裁掉——请挪回纸内、改小字号，或点工具栏「缩回纸内」。", i));
        }
        list.AddRange(ArtworkDegradations());
        return list;
    }

    /// <summary>
    /// 矢量底稿的降级告警（第 48 棒）。<c>SvgRenderPlan.Issues</c> 从前只有导出摘要里说一次：
    /// 同一份底稿，画布上看着正常、渐变被抹成纯色这件事要到出片才看得见，那就是静默降级。
    /// 底稿路径与缓存都走 <see cref="SampleLayout"/> 那份（与上面按墨迹量越界同一条来源）。
    /// </summary>
    private IEnumerable<TemplateIssue> ArtworkDegradations()
    {
        for (var i = 0; i < _template.Elements.Count; i++)
        {
            var element = _template.Elements[i];
            if (element.Kind != ElementKind.Vector || !element.Visible) continue;
            var vector = SampleLayout.Items.OfType<VectorItem>().FirstOrDefault(v =>
                v.X == element.X && v.Y == element.Y && v.Width == element.Width && v.Height == element.Height);
            if (vector is null) continue;
            var plan = Rendering.SvgDrawableBuilder.Load(vector.AbsolutePath);
            if (plan is null) continue;
            foreach (var issue in plan.Issues.Distinct())
            {
                yield return new TemplateIssue(IssueLevel.Warning, $"第 {i + 1} 个元素的底稿：{issue}", i);
            }
        }
    }

    /// <summary>这一元素看得见墨迹（含旋转外接）探出纸边几毫米；量不到就返回 0（不猜）。</summary>
    private double InkOverflowMm(TemplateElement element)
    {
        var ink = DisplayBoxOf(element);
        if (ink is null) return 0;
        var item = SampleLayout.Items.OfType<LabelGou.Core.Layout.TextItem>()
            .FirstOrDefault(t => ReferenceEquals(t.Source, element));
        if (item is null) return 0;
        var occ = Rendering.TextInkBox.RotatedOf(item, ink.Value);
        return Math.Max(
            Math.Max(occ.Right - _template.WidthMm, occ.Bottom - _template.HeightMm),
            Math.Max(-occ.X, -occ.Y));
    }

    private void RecomputeIssues(IReadOnlyList<TemplateIssue> issues)
    {
        // Core 量不到墨迹，"字排到纸外"那条只能由这里补——补在唯一的写入口上，
        // 否则存盘后拿 Store 的结果一覆盖，那条提示就凭空消失（第 62 棒审计）。
        issues = WithInkOverflow(issues);
        var lines = issues.Select(i => i.Message).ToList();
        // 定稿模式：这一行哪些值本来就取不到（被烤成空白）必须点名——第 66 棒那条「空行必须点名」
        // 在定稿这里更容易被忘掉，因为令牌已经没了，校验器再也没机会替我们说这句话。
        if (SnapshotWarnings is { Count: > 0 }) lines.AddRange(SnapshotWarnings);
        Issues = lines;
        HasError = issues.HasError();
        Raise(nameof(Issues));
        Raise(nameof(HasIssues));
        Raise(nameof(HasError));
    }

    private void Report(string message)
    {
        AppLog.Warning(message.Replace(Environment.NewLine, " / "));
        StatusText = message.Split('\n')[0];
        ErrorRaised?.Invoke(message);
    }

    private static IReadOnlyList<FieldOption> BuildFieldOptions()
    {
        var list = new List<FieldOption>();
        foreach (var field in MarkFieldCatalog.All)
        {
            list.Add(new FieldOption(field.Key.ToString(), $"{field.ChineseName}　{field.EnglishLabel}"));
        }
        // 内置计算量由 TemplateTokenizer 那份清单生成：上一版这里手写名单，写了 TotalCarton / TotalQty
        // 两个引擎根本不认的名字，插进去就是校验 Error（而且只有这一处有它们）。
        foreach (var (token, description) in TemplateTokenizer.BuiltInTokens)
        {
            if (list.Any(f => string.Equals(f.Token, token, StringComparison.Ordinal))) continue;
            list.Add(new FieldOption(token, $"内置计算量 {token}（{description}）"));
        }
        return list;
    }

    /// <summary>
    /// 枚举本机系统字体名（WPF <c>Fonts.SystemFontFamilies</c>，含用户字体目录），按名字排序。
    /// <para>模板默认字体（微软雅黑）无论枚举结果如何都保证在列——缺字体的机器上让用户仍能看到
    /// "当前用的是谁"，渲染端 <c>RenderRules.SafeFontFamily</c> 本来就有回退兜底。</para>
    /// </summary>
    private static IReadOnlyList<string> BuildSystemFonts()
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var family in System.Windows.Media.Fonts.SystemFontFamilies)
        {
            if (!string.IsNullOrWhiteSpace(family.Source)) names.Add(family.Source);
        }
        names.Add(TemplateElement.DefaultFont);
        return names.ToList();
    }
}

/// <summary>「插入字段」下拉的一项。<paramref name="IsColumn"/> = 这一项是当前表里的某一列（按 Excel 列号）。</summary>
public sealed record FieldOption(string Token, string Display, bool IsColumn = false)
{
    public override string ToString() => Display;
}

/// <summary>右侧图层列表的一行（按引用认元素，重排后仍能保持选中）。列表按落位顺序显示（01=最下层在最上，第 55 棒按用户要求换回原序），行可以直接按住上下拖换位。</summary>
public sealed class ElementRow
{
    public ElementRow(int ordinal, TemplateElement element)
    {
        Ordinal = ordinal;
        Element = element;
    }

    public int Ordinal { get; internal set; }

    public TemplateElement Element { get; }

    public string KindText => Element.Kind switch
    {
        ElementKind.Text => "文本",
        ElementKind.Barcode => "条码",
        ElementKind.Line => "线条",
        ElementKind.Rect => "矩形框",
        ElementKind.Ellipse => "椭圆",
        ElementKind.Polygon => "多边形",
        ElementKind.Image => "图片",
        ElementKind.Placeholder => "占位对象",
        _ => "元素",
    };

    public string Display => $"{Ordinal + 1:00}　{KindText}　{Summary}";

    private string Summary
    {
        get
        {
            if (Element.Kind == ElementKind.Text)
                return Truncate(string.IsNullOrWhiteSpace(Element.Text) ? "（空文本）" : Element.Text);
            if (Element.Kind == ElementKind.Image)
                return Truncate(Path.GetFileName(Element.ImagePath ?? "未选图片"));
            if (Element.Kind == ElementKind.Placeholder)
                // 图层行上就把"为什么画不出"说出来：它在纸上确实占着一块，但只是个占位框。
                // 只说"占位对象"会让人以为软件弄丢了东西（第 88 棒：降级不许静默）。
                return Element.SourceNotes is { Count: > 0 } notes ? Truncate(notes[0]) : "本通道拿不出画法";
            var box = EditGeometry.BoxOf(Element);
            return $"{box.Width:0.#} × {box.Height:0.#} mm";
        }
    }

    public string GeometryText
    {
        get
        {
            var box = EditGeometry.BoxOf(Element);
            return $"X {box.X:0.#}　Y {box.Y:0.#} mm" + (Element.Visible ? string.Empty : "（已隐藏）");
        }
    }

    private static string Truncate(string text)
        => text.Length <= 22 ? text : text[..22] + "…";
}

/// <summary>
/// 右侧属性面板的绑定包装：读写直接落在 <see cref="TemplateElement"/> 上，
/// 写之前录一次历史快照（同一属性连续输入只录一次）。
/// </summary>
public sealed class EditableElement : ObservableObject
{
    private readonly TemplateElement _element;
    private readonly Action _capture;
    private readonly Action _changed;
    private string _lastCapturedFor = string.Empty;
    private DateTime _lastCaptureAt = DateTime.MinValue;

    /// <summary>取色弹层开着的与否。<strong>两颗色块（描边、填充）共用这一个弹层</strong>，所以开合状态放在这儿，不挂在某颗按钮上。</summary>
    public bool InkPopupOpen
    {
        get => _inkPopupOpen;
        set
        {
            if (_inkPopupOpen == value) return;
            _inkPopupOpen = value;
            Done();
        }
    }

    private bool _inkPopupOpen;

    /// <summary>宿主编辑器 VM：只为放「全部圆角」锁（面板状态，重选元素不该把它清掉）。单测直接构造时可空，锁退回本行自带的一份。</summary>
    private readonly TemplateEditorViewModel? _owner;

    public EditableElement(TemplateElement element, Action capture, Action changed, TemplateEditorViewModel? owner = null)
    {
        _element = element ?? throw new ArgumentNullException(nameof(element));
        _capture = capture;
        _changed = changed;
        _owner = owner;
        ApplyInkPresetCommand = new RelayCommand(p => { if (p is InkPreset preset) InkColor = preset.Color; });
        ResetInkCommand = new RelayCommand(() => InkColor = null, () => TargetInk is not null);
        OpenPenEditorCommand = new RelayCommand(() => OpenInkEditor(false));
        NoInkCommand = new RelayCommand(ApplyNoInk, () => EditingFill ? _element.FillColor is not null : _element.ShowsStroke);
        OpenFillEditorCommand = new RelayCommand(() => OpenInkEditor(true));
        StraightenCommand = new RelayCommand(() => CurveEdit(CurveGeometry.Straighten), () => IsCurve);
        FlattenToEndsCommand = new RelayCommand(() => CurveEdit(Flatten), () => IsCurve);
        // 「转为曲线」（第 53 棒，CDR 同名命令）：多边形/矩形在面板上的显式入口，与形状工具抓顶点走同一个方法。
        ConvertToCurveCommand = new RelayCommand(() => _owner?.TryConvertToCurve(out _),
            () => _owner is not null && _element.Kind is ElementKind.Polygon or ElementKind.Rect);
        SyncPickerFromColour();   // 选中一行时调色盘要停在那支墨真正的位置，别默认给左上角
    }

    /// <summary>只留两端：中间节点与柄全清掉，ApplyNodes 会把三个曲线字段一起置空（与老文件里一条直线同形）。</summary>
    private static void Flatten(TemplateElement element) => CurveGeometry.ApplyNodes(element, new[]
    {
        new CurveNode(element.X, element.Y, 0, 0, 0, 0),
        new CurveNode(element.X2, element.Y2, 0, 0, 0, 0),
    });

    public TemplateElement Element => _element;

    public ElementKind Kind => _element.Kind;

    public bool IsText => _element.Kind == ElementKind.Text;

    public bool IsLine => _element.Kind == ElementKind.Line;

    public bool IsImage => _element.Kind == ElementKind.Image;

    /// <summary>
    /// 这只元素有没有"整只框"（决定「宽(mm)/高(mm)」那两格显不显示）。
    /// <para>第 85 棒：曲线也算有——它的外接框是<strong>量出来的</strong>（<c>EditGeometry.BoxOf</c> 对曲线走
    /// <c>CurveGeometry.BoundsMm</c>）。从前这里写死 <c>Kind != Line</c>，于是「转为曲线」后的多边形
    /// 连宽高两格一起没了，加上画布上不画八向句柄，用户报的就是"删角之后没法拉伸扭曲"。
    /// 一条没有节点也没有柄的直线仍然不给（它的"缩放"就是拖那两个端点）。</para>
    /// </summary>
    public bool HasBox => _element.Kind != ElementKind.Line || EditGeometry.HasMeasuredBox(_element);

    /// <summary>只有文本才有「折行宽度」这一格（第 46 棒）。</summary>
    public bool HasText => _element.Kind == ElementKind.Text;

    /// <summary>
    /// 折行宽度（毫米）。<strong>0 = 这一行不按宽度断行</strong>：内容多长排多长，排到纸外由「缩回纸内」收回。
    /// <para>它同时是<strong>缩字号的目标宽度</strong>——第 85 棒把这两件事拆开了：从前只有"允许折行"开着时它才起作用，
    /// 关掉折行就连字也不缩了，长值只能原字号伸出去被裁。现在不管折不折行，它都照量。</para>
    /// <para>别与「宽(mm)」混为一谈——后者只管字在哪对齐。要老行为（按这个宽度折行）就填一个正值并把下面那颗
    /// 「允许折行」勾上。</para>
    /// </summary>
    public double WrapWidthMm
    {
        get => _element.WrapWidthMm;
        set
        {
            if (Near(value, _element.WrapWidthMm)) return;
            Prepare(nameof(WrapWidthMm));
            _element.WrapWidthMm = Math.Max(0, Math.Round(value, 2));
            Done();
        }
    }

    /// <summary>
    /// 允许折行（第 85 棒，用户 2026-09-19：「即使超出也不折行」）。勾上 = 按「折行宽度」断行（老行为）；
    /// 关掉 = 这一行<strong>永不折行、也永不出省略号</strong>，装不下先缩字号，缩到下限仍装不下就单行伸出纸外，
    /// 由裁切与越界提醒接手。
    /// <para>行式骨架与 AI 出的版式默认是<strong>关</strong>（一行就是一行，不许把下一格压住）；
    /// 客户名/地址那种确实要排两行的，勾上它。</para>
    /// </summary>
    public bool AllowWrap
    {
        get => _element.AllowWrap ?? true;
        set
        {
            if (value == AllowWrap) return;
            Prepare(nameof(AllowWrap));
            _element.AllowWrap = value ? null : false;   // 勾上就撤掉字段：与 v12 老文件逐字一样（与 Stroked 同一写法）
            Done();
        }
    }

    /// <summary>
    /// 面板这一整组颜色控件（色块、CMYK/RGB 两档、调色盘、常用墨）现在编辑的是哪一支墨：
    /// 笔色还是填充色。<strong>只是面板的指向，不额外落盘</strong>——真正的颜色存在元素自己身上。
    /// <para>第 50 棒给矩形加了填充，若把填充色另抄一套控件，就是 90 行 XAML 抄两遍、两份迟早各改各的；
    /// 所以改成一组控件、两个目标。</para>
    /// </summary>
    public bool EditingFill
    {
        get => _editingFill;
        set
        {
            if (_editingFill == value) return;
            _editingFill = value;
            SyncPickerFromColour();
            Done();
        }
    }

    private bool _editingFill;

    /// <summary>当前那组颜色控件读写的是元素上的哪个字段。</summary>
    private LabelColor? TargetInk
    {
        get => _editingFill ? _element.FillColor : _element.InkColor;
        set
        {
            if (_editingFill) _element.FillColor = value;
            else
            {
                _element.InkColor = value;
                // 关掉的描边又被选了一支墨＝重新画边框（CorelDRAW 对 X 掉的线框盒选色就是这个行为）。
                // 不这样就是"选了色却什么都没画"的骗人按钮。
                if (value is not null && ShapeGeometry.IsBoxShape(_element) && !_element.ShowsStroke)
                    _element.Stroked = null;
            }
        }
    }

    /// <summary>
    /// 面板上看到的那一支墨（第 47 棒）。<strong>null = 黑</strong> = 老模板的观感，不填就不写进 JSON。
    /// <para> getter/setter 都走 <see cref="TargetInk"/>，所以这一格名字没变、XAML 不用动，
    /// 但选中矩形并切到"填充"时它管的是填充。</para>
    /// <para>CMYK 与 RGB 两档改的是<em>同一个</em> <see cref="LabelColor"/>：两端分量本来就并存，
    /// 换档不换数（切过去看到的仍是这支墨在另一档的写法），所以不会有"切一下档颜色就变了"的怪事。</para>
    /// </summary>
    public LabelColor? InkColor
    {
        get => TargetInk;
        set
        {
            if (Equals(value, TargetInk)) return;
            Prepare(nameof(InkColor));
            TargetInk = value;
            if (!_applyingPicker) SyncPickerFromColour();    // 调色盘自己拖出来的那一路以面板为准，别反推回去
            Done();
        }
    }

    private LabelColor InkOrBlack => TargetInk ?? LabelColor.Black;

    /// <summary>
    /// 面板上那两颗色块与它们旁边那行字，<strong>永远各自显示自己那支墨</strong>（描边那颗看 <c>InkColor</c>、
    /// 填充那颗看 <c>FillColor</c>），与"弹层此刻在编辑谁"无关——否则两行会同时变成同一个颜色。
    /// <para>补正四（照 CorelDRAW）：矩形<strong>没填充就白底叠一颗斜杠"无颜色"块</strong>，不再画一支
    /// 骗人的黑；关掉描边同理。斜杠本体在 XAML 里（与弹层那颗同款），这里只给"该不该画斜杠"。</para>
    /// </summary>
    public Brush PenSwatch => PenShowsSlash ? System.Windows.Media.Brushes.White : RenderRules.InkOf(_element.InkColor);
    public Brush FillSwatch => FillShowsSlash ? System.Windows.Media.Brushes.White : RenderRules.InkOf(_element.FillColor);

    /// <summary>填充那颗该画斜杠＝盒状形状（矩形/椭圆/多边形）且没填充。</summary>
    public bool FillShowsSlash => ShapeGeometry.IsBoxShape(_element) && _element.FillColor is null;

    /// <summary>笔色那颗该画斜杠＝盒状形状且描边被关掉（文本/线/条码的 null 笔色是"黑"，不是"无颜色"）。</summary>
    public bool PenShowsSlash => ShapeGeometry.IsBoxShape(_element) && !_element.ShowsStroke;

    public string PenSummary => PenShowsSlash ? "不描边" : InkText(_element.InkColor, "黑（默认）");
    public string FillSummary => InkText(_element.FillColor, "不填充");

    private static string InkText(LabelColor? ink, string whenNone)
        => ink is { } v ? $"{v.ToPrintText()}　{v.ToHex()}" : whenNone;

    /// <summary>弹层顶部那行字：说清楚这一组控件现在改的是谁（从哪颗色块进来就改谁）。</summary>
    public string InkTargetText => EditingFill ? "正在编辑：填充" : "正在编辑：描边（笔色）";

    /// <summary>那颗色块按下去要编辑谁，并把弹层打开。弹层只有一份，两行共用——抄两份迟早各改各的。</summary>
    private void OpenInkEditor(bool fill)
    {
        EditingFill = fill;                               // 同目标时 setter 会早退，所以下面无条件同步一次
        SyncPickerFromColour();
        InkPopupOpen = true;
    }


    /// <summary>色块画成什么色。<paramref name="InkColor"/> 为空时也画黑——面板上要看得见"这支是黑"，不许留白。</summary>
    public Brush InkSwatch => RenderRules.InkOf(TargetInk);

    /// <summary>色块旁边那行字：印刷口径的分量打头（他跟印刷店就是这么说话的），十六进制跟着。</summary>
    public string InkSummary => TargetInk is { } ink ? $"{ink.ToPrintText()}　{ink.ToHex()}"
        : (_editingFill ? "不填充" : "黑（默认）");

    /// <summary>面板当前给 CMYK 档。没填过颜色时默认给 CMYK——这活是印刷活。</summary>
    public bool InkUsesCmyk
    {
        get => TargetInk?.Entry != ColorEntrySpace.Srgb;
        set
        {
            if (value == InkUsesCmyk) return;
            var ink = InkOrBlack;
            InkColor = value
                ? LabelColor.FromCmyk(ink.C, ink.M, ink.Y, ink.K)
                : LabelColor.FromSrgb(ink.R, ink.G, ink.B);
        }
    }

    /// <summary>RGB 档那颗单选钮（与 <see cref="InkUsesCmyk"/> 互为反面，绑到同一对 GroupName 上会打架，所以单开一格）。</summary>
    public bool InkUsesRgb
    {
        get => !InkUsesCmyk;
        set => InkUsesCmyk = !value;
    }

    public int InkC
    {
        get => InkOrBlack.C;
        set => SetCmyk(value, InkOrBlack.M, InkOrBlack.Y, InkOrBlack.K);
    }

    public int InkM
    {
        get => InkOrBlack.M;
        set => SetCmyk(InkOrBlack.C, value, InkOrBlack.Y, InkOrBlack.K);
    }

    public int InkY
    {
        get => InkOrBlack.Y;
        set => SetCmyk(InkOrBlack.C, InkOrBlack.M, value, InkOrBlack.K);
    }

    public int InkK
    {
        get => InkOrBlack.K;
        set => SetCmyk(InkOrBlack.C, InkOrBlack.M, InkOrBlack.Y, value);
    }

    public int InkR
    {
        get => InkOrBlack.R;
        set => SetRgb(value, InkOrBlack.G, InkOrBlack.B);
    }

    public int InkG
    {
        get => InkOrBlack.G;
        set => SetRgb(InkOrBlack.R, value, InkOrBlack.B);
    }

    public int InkB
    {
        get => InkOrBlack.B;
        set => SetRgb(InkOrBlack.R, InkOrBlack.G, value);
    }

    /// <summary>十六进制那一格：认 <c>#rrggbb</c>、<c>#rgb</c>，也认 <c>cmyk(0 91 90 0)</c> 与 <c>device-cmyk(...)</c>。</summary>
    public string InkHex
    {
        get => InkOrBlack.ToHex();
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (!LabelColor.TryParse(value.Trim(), out var parsed) || parsed is null) return;   // 打字打一半先不当真
            InkColor = parsed;
        }
    }

    /// <summary>
    /// 调色盘（第 47 棒补刀）：一方块 + 一条色相带，见 <see cref="PickerSaturation"/>。
    /// 尺寸常量给 XAML 与拇指坐标共用，别在两处各写一个数字。
    /// </summary>
    public const double PickerSquareW = 250;

    public const double PickerSquareH = 200;

    /// <summary>色相条与方块同高，好对齐。</summary>
    public const double PickerHueBarH = PickerSquareH;

    /// <summary>
    /// 调色盘自己记的那三值（<strong>界面状态，不落盘</strong>）。
    /// <para>为什么不能每次从当前墨色反推：黑色上饱和度没有定义（<see cref="HsvMath.FromRgb"/> 交回 0），
    /// 圈一旦拖到方块底边那条黑线上，再往上拖就变成白的了——手感受到了"颜色丢了"。
    /// 所以拖方块期间这三值以面板为准，只有<em>别的</em>口子改颜色（墨量滑条、常用预设、十六进制、撤销、换选中行）
    /// 时才反推一次同步过来，见 <see cref="SyncPickerFromColour"/>。</para>
    /// </summary>
    private double _pickerHueDeg;

    private double _pickerSat;

    private double _pickerVal;

    private bool _applyingPicker;

    /// <summary>当前色相（0~360），对应方块右边那条色相带。</summary>
    public double PickerHueDeg
    {
        get => _pickerHueDeg;
        set
        {
            var hue = HsvMath.NormalizeHue(value);
            if (Near(hue, _pickerHueDeg)) return;
            _pickerHueDeg = hue;
            ApplyPicker();
            RaisePicker();        // 灰上加色相不改变颜色，InkColor 那条链会静默，这里必须自己刷一次
        }
    }

    /// <summary>方块横轴＝饱和度（左白右纯）。</summary>
    public double PickerSaturation
    {
        get => _pickerSat;
        set
        {
            var s = Math.Clamp(value, 0, 1);
            if (Near(s, _pickerSat)) return;
            _pickerSat = s;
            ApplyPicker();
            RaisePicker();
        }
    }

    /// <summary>方块纵轴＝明度（上亮下黑）。鼠标在下方，所以与 <see cref="PickerThumbY"/> 反号。</summary>
    public double PickerValue
    {
        get => _pickerVal;
        set
        {
            var v = Math.Clamp(value, 0, 1);
            if (Near(v, _pickerVal)) return;
            _pickerVal = v;
            ApplyPicker();
            RaisePicker();
        }
    }

    private void ApplyPicker()
    {
        var (r, g, b) = HsvMath.ToRgb(_pickerHueDeg, _pickerSat, _pickerVal);
        ApplyPickerRgb(r, g, b);
    }

    /// <summary>
    /// 调色盘交回来的是屏幕色，但<strong>面板停在哪一档就不跳档</strong>：CMYK 档下先把屏幕色折成
    /// naive 印刷分量、再按分量录进去（<c>Entry</c> 仍是 Cmyk）。两条公式互逆，折回来的 RGB 与原值
    /// 至多差 1/255，换来的是"拖完方块四格墨量立刻能读能改"，而不是面板突然换成 RGB 滑条。
    /// </summary>
    private void ApplyPickerRgb(int r, int g, int b)
    {
        var byScreen = LabelColor.FromSrgb(r, g, b);
        _applyingPicker = true;
        try
        {
            InkColor = InkUsesCmyk
                ? LabelColor.FromCmyk(byScreen.C, byScreen.M, byScreen.Y, byScreen.K)
                : byScreen;
        }
        finally
        {
            _applyingPicker = false;
        }
    }

    public double PickerThumbX => _pickerSat * PickerSquareW;

    public double PickerThumbY => (1 - _pickerVal) * PickerSquareH;

    public double PickerHueThumbY => _pickerHueDeg / HsvMath.HueMax * PickerHueBarH;

    /// <summary>方块底色：左白 → 右当前色相的纯色。上面再叠一层 XAML 里写死的"透明→黑"，就是截图那种方块。</summary>
    public Brush PickerSvFill
    {
        get
        {
            var (r, g, b) = HsvMath.ToRgb(_pickerHueDeg, 1, 1);
            var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
            brush.GradientStops.Add(new GradientStop(Colors.White, 0));
            brush.GradientStops.Add(new GradientStop(Color.FromRgb(r, g, b), 1));
            brush.Freeze();
            return brush;
        }
    }

    /// <summary>颜色从调色盘以外的口子变了（墨量滑条、预设、十六进制、撤销、换选中行）之后，把面板上的圈搬回那支墨真正的位置。</summary>
    private void SyncPickerFromColour()
    {
        var ink = InkOrBlack;
        var (hue, sat, val) = HsvMath.FromRgb(ink.R, ink.G, ink.B);
        if (!double.IsNaN(hue)) _pickerHueDeg = hue;      // 无彩时保留上一次选的色相
        _pickerSat = sat;
        _pickerVal = val;
    }

    private void RaisePicker()
    {
        foreach (var name in new[]
        {
            nameof(PickerHueDeg), nameof(PickerSaturation), nameof(PickerValue),
            nameof(PickerThumbX), nameof(PickerThumbY), nameof(PickerHueThumbY), nameof(PickerSvFill),
        })
        {
            Raise(name);
        }
    }

    /// <summary>「恢复默认（黑）」＝把这格清空（null），存盘时这个字段整个不写，与老模板逐字同形。</summary>
    public ICommand ResetInkCommand { get; }

    /// <summary>面板上那两颗色块（描边、填充）各自按下去做的事：定好目标再开弹层。</summary>
    public ICommand OpenPenEditorCommand { get; }

    /// <summary>
    /// 弹层里那颗"无颜色"（斜杠块，CorelDRAW 的写法）：<strong>关掉此刻在编辑的这一支</strong>——
    /// 从填充那颗进来就取消填充，从描边那颗进来就不画边框。已经关着时这颗是灰的，不给一颗点了没反应的按钮。
    /// </summary>
    public ICommand NoInkCommand { get; }

    private void ApplyNoInk()
    {
        if (EditingFill) ClearFill();
        else ShowsStroke = false;
    }
    public ICommand OpenFillEditorCommand { get; }

    // ---------- 描边宽度（面板上写成 "5.0 mm"，与 CorelDRAW 那颗组合框同形）----------

    /// <summary>常用线宽（毫米）。唛头这活就那几档，给出来省得每次打字。</summary>
    public static IReadOnlyList<double> ThicknessPresets { get; } =
        new double[] { 0.1, 0.2, 0.35, 0.5, 0.75, 1, 1.5, 2, 3, 5 };

    /// <summary>
    /// 线宽那一格的文本。<strong>set 只在读得出数时才落值</strong>：读不出（"abc"、空、负数）就原样退回
    /// 上一个数并重画这一格——不许把用户的框悄悄清成 0，那是静默降级。
    /// </summary>
    public string ThicknessText
    {
        get => _element.ThicknessMm.ToString("0.##", CultureInfo.InvariantCulture) + " mm";
        set
        {
            var v = ParseMm(value);
            if (v is null || Near(v.Value, _element.ThicknessMm))
            {
                Done();                                       // 含解析失败：把这一格刷回真值，别留一个假数字在框里
                return;
            }
            Prepare(nameof(ThicknessMm));
            _element.ThicknessMm = Math.Max(0.01, Math.Round(v.Value, 3));
            Done();
        }
    }

    /// <summary>"0.35"、"0.35 mm"、"0.35毫米"、全角小数点都认；认不出返回 null。</summary>
    private static double? ParseMm(string? raw)
    {
        if (raw is null) return null;
        var t = raw.Replace("毫米", " ").Replace("mm", " ").Replace("。", ".").Trim();
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
    }

    // ---------- 矩形外观：填充 / 描边 / 圆角（第 50 棒；补正四把圆角改成逐角）----------

    /// <summary>这只元素是不是矩形（决定圆角那一块显不显示）。</summary>
    public bool IsRect => _element.Kind == ElementKind.Rect;

    /// <summary>是不是椭圆（第 51 棒）。</summary>
    public bool IsEllipse => _element.Kind == ElementKind.Ellipse;

    /// <summary>是不是多边形（第 51 棒，决定「边数」那一格可不可改）。</summary>
    public bool IsPolygon => _element.Kind == ElementKind.Polygon;

    /// <summary>
    /// 「边数」那一格显不显示（第 85 棒⑥）。多边形照旧；<strong>已转为闭合曲线</strong>的那只也显示、但是灰的。
    /// <para>从前它直接消失，用户只知道"边数没了"、不知道为什么也找不回（他 2026-09-19 拍的：不做回转，
    /// 但要说清）。开口曲线（曲线工具画的那条）不给——它本来就没有"边数"这件事。</para>
    /// </summary>
    public bool ShowsPolygonSides => IsPolygon || CurveGeometry.IsClosed(_element);

    /// <summary>「边数」那一格此刻该说什么（灰掉时把原因写在原地，不让人去猜）。</summary>
    public string PolygonSidesHint => IsPolygon
        ? "CorelDRAW 的「多边形的边数」：3 起步，100 封顶（再多画出来就是圆）。"
        : "这只已经是闭合曲线了：形状由节点决定，边数不再起作用。要改边数请 Ctrl+Z 退回多边形再改。";

    /// <summary>「转为曲线」那颗给谁看（第 53 棒）：多边形与矩形；椭圆这棒不给（转它要用四段弧，还没做）。</summary>
    public bool ShowsConvertToCurve => _element.Kind is ElementKind.Polygon or ElementKind.Rect;

    /// <summary>填充 / 描边那两行对哪些元素开：矩形、椭圆、多边形共用同一套外观字段（第 51 棒）。</summary>
    public bool HasShapeAppearance => ShapeGeometry.IsBoxShape(_element);

    /// <summary>
    /// 多边形的边数（第 51 棒，CorelDRAW 的「多边形的边数」）。夹进 3~100：
    /// 少于三条不叫多边形，多于 100 条画出来就是圆——认不出的输入退回上一个数，不悄悄清 0。
    /// </summary>
    public int PolygonSides
    {
        get => _element.PolygonSides ?? TemplateElement.DefaultPolygonSides;
        set
        {
            var v = Math.Clamp(value, ShapeGeometry.MinSides, ShapeGeometry.MaxSides);
            if ((v == TemplateElement.DefaultPolygonSides ? (int?)null : v) == _element.PolygonSides) return;
            Prepare(nameof(PolygonSides));
            // 填回 5 就存 null：默认值不占一行，与"全圆角回到缺 RoundedCorners"同一条纪律。
            _element.PolygonSides = v == TemplateElement.DefaultPolygonSides ? null : v;
            Done();
        }
    }

    /// <summary>
    /// 描边开不开。默认开；关掉时存 <c>"stroked": false</c>（开着不写，老文件不变多一行）。
    /// <para>补正四起面板上没有勾选框了：关掉＝笔色那颗显示斜杠"无颜色"，从弹层再选一支墨
    /// 就自动把描边叫回来（<c>TargetInk</c> 里那条）。它现在只剩弹层"无颜色"一个消费者，
    /// 但仍是那份数据的唯一写入口。</para>
    /// </summary>
    public bool ShowsStroke
    {
        get => _element.ShowsStroke;
        set
        {
            if (value == _element.ShowsStroke) return;
            Prepare(nameof(ShowsStroke));
            _element.Stroked = value ? null : false;
            Done();
        }
    }

    /// <summary>关掉填充（弹层那颗"无颜色"从填充进来走这里）。斜杠块就是它的全部 UI，不再有勾选框。</summary>
    private void ClearFill()
    {
        if (_element.FillColor is null) return;
        Prepare(nameof(FillSwatch));
        _element.FillColor = null;
        Done();
    }

    // ---------- 逐角圆角（补正四，照 CorelDRAW 圆角泊坞窗：四格各填数 + 一颗「全部圆角」锁）----------

    /// <summary>
    /// 「全部圆角」锁：锁上＝改任何一格，四格同数；打开＝四角各管各的。
    /// <para>这是面板状态，不是元素数据——存在编辑器 VM 里（窗口活着就记得，重选同一只框不必再开一次锁），
    /// 不进 JSON、不影响出纸。</para>
    /// </summary>
    public bool CornersLinked
    {
        get => _owner?.CornersLinked ?? _cornersLinkedLocal;
        set
        {
            if (CornersLinked == value) return;
            if (_owner is not null) _owner.CornersLinked = value;
            else _cornersLinkedLocal = value;
            Done();       // 锁一跳，四格数字与"改一格带动不带得动四格"一起刷新
        }
    }
    private bool _cornersLinkedLocal;

    /// <summary>左上角圆滑度（毫米）。锁上时改这里＝四个角一起改成这个数。</summary>
    public double CornerRadiusTopLeftMm
    {
        get => _element.CornerRadii().TopLeft;
        set => SetCornerRadii(nameof(CornerRadiusTopLeftMm), value, null, null, null);
    }

    /// <summary>右上角圆滑度（毫米）。</summary>
    public double CornerRadiusTopRightMm
    {
        get => _element.CornerRadii().TopRight;
        set => SetCornerRadii(nameof(CornerRadiusTopRightMm), null, value, null, null);
    }

    /// <summary>右下角圆滑度（毫米）。</summary>
    public double CornerRadiusBottomRightMm
    {
        get => _element.CornerRadii().BottomRight;
        set => SetCornerRadii(nameof(CornerRadiusBottomRightMm), null, null, value, null);
    }

    /// <summary>左下角圆滑度（毫米）。</summary>
    public double CornerRadiusBottomLeftMm
    {
        get => _element.CornerRadii().BottomLeft;
        set => SetCornerRadii(nameof(CornerRadiusBottomLeftMm), null, null, null, value);
    }

    /// <summary>
    /// 四格里某一格改了：算出新的四角半径（锁上＝以这格的数四角同数；打开＝只动这一角），
    /// 交 <c>TemplateElement.SetCornerRadii</c> 那份唯一写入口落盘——均匀时仍写老字段，
    /// 面板改手势不该把老文件撑成新形态。
    /// </summary>
    private void SetCornerRadii(string source, double? topLeft, double? topRight, double? bottomRight, double? bottomLeft)
    {
        var now = _element.CornerRadii();
        static double Clamp(double? v, double current) => v is null ? current : Math.Max(0, Math.Round(v.Value, 2));
        var tl = Clamp(topLeft, now.TopLeft);
        var tr = Clamp(topRight, now.TopRight);
        var br = Clamp(bottomRight, now.BottomRight);
        var bl = Clamp(bottomLeft, now.BottomLeft);
        if (CornersLinked)
        {
            var v = topLeft ?? topRight ?? bottomRight ?? bottomLeft ?? now.TopLeft;
            tl = tr = br = bl = v;
        }
        if (Near(tl, now.TopLeft) && Near(tr, now.TopRight) && Near(br, now.BottomRight) && Near(bl, now.BottomLeft)) return;
        Prepare(source);
        _element.SetCornerRadii(tl, tr, br, bl);
        Done();
    }

    // ---------- 曲线（第 49 棒）----------

    /// <summary>这条元素是曲线：线条带了中间节点或控制柄才算（两点直线不算）。</summary>
    public bool IsCurve => _element.Kind == ElementKind.Line && CurveGeometry.IsCurved(_element);

    /// <summary>节点总数（含两端）。两点直线交回 2。</summary>
    public int NodeCount => _element.Kind == ElementKind.Line ? CurveGeometry.NodesOf(_element).Count : 0;

    /// <summary>拉直：所有柄归零，节点位置不动（拖歪了想退回直线段，比删了重画快）。</summary>
    public ICommand StraightenCommand { get; }

    /// <summary>只留两端：删掉所有中间节点与柄，回到从前那条两点直线。</summary>
    public ICommand FlattenToEndsCommand { get; }

    /// <summary>「转为曲线」（第 53 棒）：多边形/矩形 → 闭合曲线，之后才能自由拖点/加点/删点。</summary>
    public ICommand ConvertToCurveCommand { get; }

    /// <summary>曲线编辑的撤销括号：与墨色、摆位那几处同一套（Prepare 录快照、Done 刷新并置脏）。</summary>
    private void CurveEdit(Action<TemplateElement> work)
    {
        Prepare(nameof(IsCurve));
        work(_element);
        Done();
    }

    /// <summary>常用墨色（印刷口径的整数百分数）。唛头常用的就这几支，一键选比手打数字快。</summary>
    public static IReadOnlyList<InkPreset> InkPresets { get; } = new[]
    {
        new InkPreset("黑", LabelColor.FromCmyk(0, 0, 0, 100)),
        new InkPreset("红", LabelColor.FromCmyk(0, 100, 100, 0)),
        new InkPreset("蓝", LabelColor.FromCmyk(100, 100, 0, 0)),
        new InkPreset("绿", LabelColor.FromCmyk(100, 0, 100, 0)),
        new InkPreset("橙", LabelColor.FromCmyk(0, 40, 100, 0)),
    };

    public ICommand ApplyInkPresetCommand { get; }

    private void SetCmyk(int c, int m, int y, int k) => InkColor = LabelColor.FromCmyk(c, m, y, k);

    private void SetRgb(int r, int g, int b) => InkColor = LabelColor.FromSrgb(r, g, b);

    public string KindText => _element.Kind switch
    {
        ElementKind.Text => "文本",
        ElementKind.Barcode => "条码",
        ElementKind.Line => "线条",
        ElementKind.Rect => "矩形框",
        ElementKind.Ellipse => "椭圆",
        ElementKind.Polygon => "多边形",
        ElementKind.Image => "图片",
        ElementKind.Placeholder => "占位对象",
        _ => "元素",
    };

    public double X { get => _element.X; set { if (Near(value, _element.X)) return; Prepare(nameof(X)); _element.X = value; Done(); } }

    public double Y { get => _element.Y; set { if (Near(value, _element.Y)) return; Prepare(nameof(Y)); _element.Y = value; Done(); } }

    /// <summary>
    /// 盒宽（毫米）。曲线那一只读的是<strong>量出来的</strong>外接框，写回去走整体缩放
    /// （<see cref="EditGeometry.SetBoxSize"/>）——直接写 <c>_element.Width</c> 对它是空操作（第 85 棒）。
    /// 文本仍读排版盒（不是拉伸后的视觉盒）：面板这一格改的是折行判定，与「字面拉伸」两码事（第 43 棒口径）。
    /// </summary>
    public double Width
    {
        get => EditGeometry.HasMeasuredBox(_element) ? EditGeometry.VisualBoxOf(_element).Width : _element.Width;
        set
        {
            var want = Math.Max(EditGeometry.MinSideMm, value);
            if (Near(want, Width)) return;
            Prepare(nameof(Width));
            EditGeometry.SetBoxSize(_element, want, null);
            Done();
        }
    }

    /// <summary>盒高（毫米）。口径同 <see cref="Width"/>。</summary>
    public double Height
    {
        get => EditGeometry.HasMeasuredBox(_element) ? EditGeometry.VisualBoxOf(_element).Height : _element.Height;
        set
        {
            var want = Math.Max(EditGeometry.MinSideMm, value);
            if (Near(want, Height)) return;
            Prepare(nameof(Height));
            EditGeometry.SetBoxSize(_element, null, want);
            Done();
        }
    }

    public double X2 { get => _element.X2; set { if (Near(value, _element.X2)) return; Prepare(nameof(X2)); _element.X2 = value; Done(); } }

    public double Y2 { get => _element.Y2; set { if (Near(value, _element.Y2)) return; Prepare(nameof(Y2)); _element.Y2 = value; Done(); } }

    public string Text { get => _element.Text ?? string.Empty; set { if (string.Equals(value, _element.Text, StringComparison.Ordinal)) return; Prepare(nameof(Text)); _element.Text = value; Done(); } }

    public string ImagePath { get => _element.ImagePath ?? string.Empty; set { if (string.Equals(value, _element.ImagePath, StringComparison.Ordinal)) return; Prepare(nameof(ImagePath)); _element.ImagePath = value; Done(); } }

    public string FontFamily { get => _element.FontFamily; set { if (string.Equals(value, _element.FontFamily, StringComparison.Ordinal)) return; Prepare(nameof(FontFamily)); _element.FontFamily = string.IsNullOrWhiteSpace(value) ? TemplateElement.DefaultFont : value; Done(); } }

    public double FontSizePt { get => _element.FontSizePt; set { if (Near(value, _element.FontSizePt)) return; Prepare(nameof(FontSizePt)); _element.FontSizePt = value; Done(); } }

    public bool Bold { get => _element.Bold; set { if (value == _element.Bold) return; Prepare(nameof(Bold)); _element.Bold = value; Done(); } }

    public double ThicknessMm { get => _element.ThicknessMm; set { if (Near(value, _element.ThicknessMm)) return; Prepare(nameof(ThicknessMm)); _element.ThicknessMm = Math.Max(0.05, value); Done(); } }

    public int MaxLines { get => _element.MaxLines; set { if (value == _element.MaxLines) return; Prepare(nameof(MaxLines)); _element.MaxLines = Math.Max(0, value); Done(); } }

    public bool ShrinkToFit { get => _element.ShrinkToFit; set { if (value == _element.ShrinkToFit) return; Prepare(nameof(ShrinkToFit)); _element.ShrinkToFit = value; Done(); } }

    public bool Visible { get => _element.Visible; set { if (value == _element.Visible) return; Prepare(nameof(Visible)); _element.Visible = value; Done(); } }

    public HorizontalAlign Align
    {
        get => _element.Align;
        set
        {
            if (value == _element.Align) return;
            Prepare(nameof(Align));
            _element.Align = value;
            Done();
        }
    }

    /// <summary>绕元素中心旋转角度（度，顺时针）。第 43 棒：变换叠在 TextFit 决定之后，五出口共用。</summary>
    public double RotationDeg
    {
        get => _element.RotationDeg;
        set
        {
            if (Near(value, _element.RotationDeg)) return;
            Prepare(nameof(RotationDeg));
            _element.RotationDeg = value;
            Done();
        }
    }

    /// <summary>字面横向放大倍率（1=原样，把字身抻宽/压扁）。仅文本用。</summary>
    public double TextScaleX
    {
        get => _element.TextScaleX;
        set
        {
            if (Near(value, _element.TextScaleX)) return;
            Prepare(nameof(TextScaleX));
            _element.TextScaleX = Math.Max(0.05, value);
            Done();
        }
    }

    /// <summary>字面纵向放大倍率（1=原样）。仅文本用。</summary>
    public double TextScaleY
    {
        get => _element.TextScaleY;
        set
        {
            if (Near(value, _element.TextScaleY)) return;
            Prepare(nameof(TextScaleY));
            _element.TextScaleY = Math.Max(0.05, value);
            Done();
        }
    }

    /// <summary>当前元素能否旋转（条码不许转，线段由两端点决定）。面板按它显隐旋转框。</summary>
    public bool CanRotate => _element.Kind is ElementKind.Text or ElementKind.Rect or ElementKind.Ellipse or ElementKind.Polygon
        or ElementKind.Image or ElementKind.Vector;

    /// <summary>当前元素能否用"字面拉伸"（只文本有；图片的拉伸就是它的宽高，不设倍率字段）。</summary>
    public bool CanStretchText => _element.Kind == ElementKind.Text;

    /// <summary>字体行只对带文字的元素有意义（文本 + 条码的可读数字）。</summary>
    public bool CanSetFont => _element.Kind is ElementKind.Text or ElementKind.Barcode;

    /// <summary>
    /// 「墨色」这一格对哪些元素有效（第 47 棒）：只有我们<em>自己落墨</em>的那几类——文本、线条、矩形框、条码。
    /// <para>图片与矢量底图自带颜色（一张 Logo、一份 CDR 底稿），给它们一支笔色只会让人以为能改，
    /// 而改了什么都没发生，那种格子宁可不给。</para>
    /// </summary>
    public bool CanTintInk => _element.Kind is ElementKind.Text or ElementKind.Line or ElementKind.Rect
        or ElementKind.Ellipse or ElementKind.Polygon or ElementKind.Barcode;

    private bool Near(double value, double current)
        => Math.Abs(value - current) < 1e-6 || double.IsNaN(value);

    /// <summary>1.5 秒内同一属性的连续改动算一步（拖滑块、连续打字不至于塞满撤销栈）。</summary>
    private void Prepare(string property)
    {
        var now = DateTime.UtcNow;
        if (!string.Equals(_lastCapturedFor, property, StringComparison.Ordinal) || (now - _lastCaptureAt).TotalSeconds > 1.5)
        {
            _capture();
            _lastCapturedFor = property;
            _lastCaptureAt = now;
        }
    }

    private void Done()
    {
        RaiseAll();
        _changed();
    }

    /// <summary>撤销/外部改动之后把面板上的数字刷回来。</summary>
    public void Reload()
    {
        _lastCapturedFor = string.Empty;
        SyncPickerFromColour();   // 撤销之后按这支墨真正的颜色重摆，不能留在刚才手拖的位置
        RaiseAll();
    }

    private void RaiseAll()
    {
        foreach (var name in new[]
        {
            nameof(X), nameof(Y), nameof(Width), nameof(Height), nameof(X2), nameof(Y2), nameof(Text), nameof(ImagePath),
            nameof(FontFamily), nameof(FontSizePt), nameof(Bold), nameof(ThicknessMm), nameof(MaxLines),
            nameof(ShrinkToFit), nameof(Visible), nameof(Align), nameof(WrapWidthMm), nameof(AllowWrap),
            nameof(RotationDeg), nameof(TextScaleX), nameof(TextScaleY), nameof(CanRotate), nameof(CanStretchText), nameof(CanSetFont), nameof(CanTintInk),
            // 第 47 棒：墨色那一整组。撤销之后面板上还得刷回真值，漏一个就是一格数字在骗人。
            nameof(InkColor), nameof(InkSwatch), nameof(InkSummary), nameof(InkUsesCmyk), nameof(InkUsesRgb),
            nameof(InkC), nameof(InkM), nameof(InkY), nameof(InkK),
            nameof(InkR), nameof(InkG), nameof(InkB), nameof(InkHex),
            nameof(IsCurve), nameof(NodeCount),
            // 第 50 棒：矩形外观那一组（填充/描边/圆角）。漏一个就是一格显示在骗人。
            // 补正四：勾选框与"单半径+四颗角开关"没了，换成逐角四格 + 一颗锁 + 两颗斜杠判据。
            nameof(EditingFill), nameof(ShowsStroke), nameof(CornersLinked),
            nameof(CornerRadiusTopLeftMm), nameof(CornerRadiusTopRightMm),
            nameof(CornerRadiusBottomRightMm), nameof(CornerRadiusBottomLeftMm),
            nameof(FillShowsSlash), nameof(PenShowsSlash), nameof(IsRect),
            nameof(IsEllipse), nameof(IsPolygon), nameof(HasShapeAppearance), nameof(PolygonSides), nameof(ShowsConvertToCurve),
            // 第 85 棒：曲线也吃"整只框"了——转曲线/撤销回多边形这两下，宽高格与边数格的显隐必须刷回真值。
            nameof(HasBox), nameof(ShowsPolygonSides), nameof(PolygonSidesHint),
            nameof(PenSwatch), nameof(FillSwatch), nameof(PenSummary), nameof(FillSummary),
            nameof(InkTargetText), nameof(InkPopupOpen), nameof(ThicknessText),
        })
        {
            Raise(name);
        }
        RaisePicker();        // 调色盘那一组跟着一起刷：漏了就是数字变了、圈还停在老地方
    }
}

/// <summary>
/// 面板上的一枚常用墨（第 47 棒）：名字 + 那支色。色块画笔与预览/导出读的是<em>同一个</em>
/// <see cref="RenderRules.InkOf"/>，不另开一份颜色定义。
/// </summary>
public sealed record InkPreset(string Name, LabelColor Color)
{
    public Brush Swatch => RenderRules.InkOf(Color);
}
