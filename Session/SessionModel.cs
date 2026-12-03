using System.Windows.Media;
using WeCapture.Annotations;
using WeCapture.Core;

namespace WeCapture.Session;

/// <summary>
/// 截图会话的状态机与数据容器。
/// 所有坐标为虚拟屏全局物理像素。视图（OverlayWindow）把鼠标/键盘事件路由到这里。
/// </summary>
public sealed class SessionModel
{
    private const int MinSelectSize = 3;
    private const int MoveThreshold = 4;

    public RectI VirtualBounds { get; }

    public UIState State { get; private set; } = UIState.Idle;
    public RectI? Selection { get; private set; }
    public RectI? HoverRect { get; private set; }
    public DragMode DragMode { get; private set; } = DragMode.None;
    public Tool ActiveTool { get; private set; } = Tool.None;

    // ---------- 样式 ----------
    public Color DrawColor { get; set; } = Color.FromRgb(0xFF, 0x3B, 0x30);
    public double ThicknessPx { get; set; } = 5;
    public double FontSizePx { get; set; } = 24;
    /// <summary>马赛克块大小（物理像素）。原名 MosaicRadiusPx——它从来不是半径，
    /// 而且当时压根没被渲染读取，改名以免再被当成线宽之类的东西。</summary>
    public double MosaicBlockPx { get; set; } = WeCapture.Annotations.MosaicImageFactory.DefaultBlockPx;

    // ---------- 标注 ----------
    public List<Annotation> Annotations { get; } = new();
    public bool CanUndo => Annotations.Count > 0;
    public bool IsTranslating { get; private set; }
    public string TranslationStatus { get; private set; } = "";
    public event Action? TranslationCancelRequested;

    public bool BeginTranslation()
    {
        if (IsTranslating || State != UIState.Selected || Selection is not { IsEmpty: false }) return false;
        IsTranslating = true;
        ActiveTool = Tool.None;
        DragMode = DragMode.None;
        ClearTextLayer();
        ReportTranslation("正在识别选区文字…");
        return true;
    }

    public void ReportTranslation(string status)
    {
        TranslationStatus = status;
        RaiseChanged();
    }

    public void FinishTranslation(string status, Translation.TranslationAnnotation? annotation = null)
    {
        if (!IsTranslating) return;
        if (annotation != null) Annotations.Add(annotation);
        IsTranslating = false;
        ClearTextLayer();
        ReportTranslation(status);
    }

    // ---------- 图上选字 ----------
    /// <summary>选区确定后自动进入取字模式（来自设置）。</summary>
    public bool AutoTextSelect { get; set; } = true;

    /// <summary>当前选区的文字层；为 null 表示尚未识别。</summary>
    public Ocr.TextLayer? TextLayer { get; private set; }

    /// <summary>正在后台识别。</summary>
    public bool TextLayerLoading { get; private set; }

    private RectI? _textLayerSource;   // 文字层对应的选区，选区变了要重新识别
    private int _textAnchor;
    private int _textCaret;

    public int TextSelectionStart => Math.Min(_textAnchor, _textCaret);
    public int TextSelectionEnd => Math.Max(_textAnchor, _textCaret);
    public bool HasTextSelection => TextLayer != null && _textAnchor != _textCaret;

    // ---------- 拖拽内部状态 ----------
    private PointI _anchor;
    private RectI _moveOrigin;
    private RectI _resizeOrigin;
    private PointI _drawStart;
    private List<PointI>? _strokePoints;
    private RectI? _pendingHoverClick;
    private bool _gestureMoved;

    // ---------- 文字编辑 ----------
    public PointI TextEditPos { get; private set; }

    // ---------- 事件 ----------
    /// <summary>模型变化（重绘/工具条/提示刷新）。</summary>
    public event Action? Changed;

    /// <summary>双击选区 / Enter 确认：复制并退出。</summary>
    public event Action? CopyConfirmed;

    /// <summary>请求结束会话（右键/Esc/工具条退出）。</summary>
    public event Action? ExitRequested;

    /// <summary>请求打开文字编辑框（全局坐标）。</summary>
    public event Action<PointI>? TextEditRequested;

    /// <summary>请求对当前选区做一次 OCR，用于图上选字。</summary>
    public event Action? TextLayerRequested;

    /// <summary>请求把选中的文字复制到剪贴板（随后结束会话）。</summary>
    public event Action<string>? TextCopyRequested;

    /// <summary>快捷键触发的动作（与工具条同名按钮等价）。</summary>
    public event Action? SaveRequested;
    public event Action? PinRequested;
    public event Action? OcrRequested;
    public event Action? LongShotRequested;

    public SessionModel(RectI virtualBounds)
    {
        VirtualBounds = virtualBounds;
    }

    // ========== 悬停探测 ==========

    public void SetHover(RectI? rect)
    {
        if (State != UIState.Idle) return;
        if (HoverRect == rect) return;
        HoverRect = rect;
        RaiseChanged();
    }

    // ========== 鼠标 ==========

    public void OnLeftDown(PointI gpt, int clickCount)
    {
        if (IsTranslating) return;
        _gestureMoved = false;
        _anchor = gpt;

        // 取字模式按"是否压在文字上"分流：压中文字的手势归文字，其余一律走原有逻辑。
        // 这样取字即使默认开启，移动选区、双击复制、外部扩展也都不受影响。
        bool onText = State == UIState.Selected && IsOnText(gpt);

        // 双击选区内部 → 复制退出（Down 的 ClickCount 可靠；任意标注工具下都生效）
        // 文字上除外：那里的双击/三击是取词、取行
        if (clickCount >= 2 && State == UIState.Selected && !onText &&
            Selection is RectI dcs && dcs.Contains(gpt))
        {
            CopyConfirmed?.Invoke();
            return;
        }

        if (onText)
        {
            BeginTextSelection(gpt, clickCount);
            RaiseChanged();
            return;
        }

        switch (State)
        {
            case UIState.Idle:
                _pendingHoverClick = HoverRect is RectI hv && hv.Contains(gpt) ? hv : null;
                HoverRect = null;
                Selection = new RectI(gpt.X, gpt.Y, 0, 0);
                State = UIState.Selecting;
                DragMode = DragMode.NewSelect;
                break;

            case UIState.Selected:
            case UIState.TextEditing: // 窗口已在路由前提交文字
                if (Selection is not RectI sel) goto case UIState.Idle;
                var hit = SelectionHitTester.HitTest(sel, gpt);

                // 标号工具：单击放置序号（手柄仍可缩放；区域外单击自动扩展选区）
                if (ActiveTool == Tool.Number &&
                    hit is not (>= DragMode.ResizeLeft and <= DragMode.ResizeBottomRight))
                {
                    PlaceNumber(sel, gpt, outside: hit == DragMode.None);
                    break;
                }

                switch (hit)
                {
                    case DragMode.Move:
                        // 取字模式下没压中文字时，与"无工具"一致：拖动 = 移动选区
                        if (ActiveTool is Tool.None or Tool.TextSelect)
                        {
                            DragMode = DragMode.Move;
                            _moveOrigin = sel;
                        }
                        else if (ActiveTool == Tool.Text)
                        {
                            TextEditPos = gpt;
                            State = UIState.TextEditing;
                            TextEditRequested?.Invoke(gpt);
                        }
                        else
                        {
                            StartStroke(gpt);
                        }
                        break;

                    case DragMode.None: // 选区外按下：单击扩展选区，拖动则清空标注重开选择
                        DragMode = DragMode.ExpandPending;
                        break;

                    default: // 各方向手柄
                        DragMode = hit;
                        _resizeOrigin = sel;
                        break;
                }
                break;

            case UIState.Selecting:
                break;
        }
        RaiseChanged();
    }

    /// <summary>丢弃文字层（选区被清空/重开时调用，避免旧文字残留在新画面上）。</summary>
    private void ClearTextLayer()
    {
        TextLayer = null;
        TextLayerLoading = false;
        _textLayerSource = null;
        _textAnchor = _textCaret = 0;
    }

    /// <summary>该点是否压在已识别的文字上（取字模式下才成立）。</summary>
    private bool IsOnText(PointI gpt) =>
        ActiveTool == Tool.TextSelect &&
        TextLayer is { IsEmpty: false } layer && layer.HitsText(gpt);

    /// <summary>取字：单击定锚点，双击取词，三击取行。</summary>
    private void BeginTextSelection(PointI gpt, int clickCount)
    {
        if (TextLayer is not { IsEmpty: false } layer)
        {
            _textAnchor = _textCaret = 0;
            return;
        }

        int caret = layer.CaretAt(gpt);
        if (clickCount >= 3)
        {
            var (s, e) = layer.LineAt(caret);
            _textAnchor = s;
            _textCaret = e;
        }
        else if (clickCount == 2)
        {
            var (s, e) = layer.WordAt(caret);
            _textAnchor = s;
            _textCaret = e;
        }
        else
        {
            _textAnchor = _textCaret = caret;
            DragMode = DragMode.TextSelect;
        }
    }

    /// <summary>复制当前选中的文字；未选中时复制整层。</summary>
    public void CopyTextSelection()
    {
        if (TextLayer is not { IsEmpty: false } layer) return;

        string text = HasTextSelection
            ? layer.Slice(TextSelectionStart, TextSelectionEnd)
            : layer.FullText;

        if (!string.IsNullOrEmpty(text))
        {
            TraceLog.Log($"Text selection copied chars={text.Length}");
            TextCopyRequested?.Invoke(text);
        }
    }

    /// <summary>后台识别完成，装入文字层。</summary>
    public void SetTextLayer(Ocr.TextLayer layer, RectI source)
    {
        TextLayerLoading = false;

        // 识别期间选区又变了：这份结果作废，按新选区重来
        if (Selection is not RectI cur || cur != source)
        {
            TraceLog.Log("TextLayer discarded, selection changed during recognition");
            if (ActiveTool == Tool.TextSelect) EnterTextSelect();
            RaiseChanged();
            return;
        }

        TextLayer = layer;
        _textLayerSource = source;
        TextLayerLoading = false;
        _textAnchor = _textCaret = 0;
        TraceLog.Log($"TextLayer ready chars={layer.Length} lines={layer.LineBoxes.Count}");
        RaiseChanged();
    }

    /// <summary>识别失败或无文字：结束加载态，保留空层避免反复重试。</summary>
    public void SetTextLayerFailed()
    {
        TextLayerLoading = false;
        _textLayerSource = Selection;
        RaiseChanged();
    }

    private void StartStroke(PointI gpt)
    {
        DragMode = DragMode.Draw;
        _drawStart = gpt;
        _strokePoints = new List<PointI> { gpt };
    }

    /// <summary>标号工具：放置递增序号；点击在选区外时先把选区扩展到徽章范围。</summary>
    private void PlaceNumber(RectI sel, PointI gpt, bool outside)
    {
        int idx = 0;
        foreach (var a in Annotations)
            if (a is NumberAnnotation) idx++;
        idx++;

        var ann = new NumberAnnotation { Center = gpt, Index = idx, Color = DrawColor };

        if (outside)
        {
            var u = sel.Union(ann.BoundsPx);
            int l = Math.Max(u.Left, VirtualBounds.Left);
            int t = Math.Max(u.Top, VirtualBounds.Top);
            int r = Math.Min(u.Right, VirtualBounds.Right);
            int b = Math.Min(u.Bottom, VirtualBounds.Bottom);
            Selection = RectI.FromLTRB(l, t, r, b);
        }

        Annotations.Add(ann);
        TraceLog.Log($"Number placed idx={idx} at {gpt} outside={outside} sel={Selection}");
    }

    public void OnMouseMove(PointI gpt)
    {
        if (IsTranslating) return;
        if (DragMode != DragMode.None &&
            (Math.Abs(gpt.X - _anchor.X) > MoveThreshold || Math.Abs(gpt.Y - _anchor.Y) > MoveThreshold))
            _gestureMoved = true;

        switch (DragMode)
        {
            case DragMode.NewSelect:
                Selection = RectI.Normalize(_anchor, gpt).ClampInto(VirtualBounds);
                break;

            case DragMode.ExpandPending:
                if (_gestureMoved)
                {
                    // 拖动 → 视为重新框选（同微信：清空标注）
                    Annotations.Clear();
                    ClearTextLayer();
                    ActiveTool = Tool.None;
                    State = UIState.Selecting;
                    DragMode = DragMode.NewSelect;
                    _pendingHoverClick = null;
                    Selection = RectI.Normalize(_anchor, gpt).ClampInto(VirtualBounds);
                }
                break;

            case DragMode.Move:
                if (Selection is RectI ms)
                    Selection = _moveOrigin.Offset(gpt.X - _anchor.X, gpt.Y - _anchor.Y)
                        .ClampInto(VirtualBounds);
                break;

            case >= DragMode.ResizeLeft and <= DragMode.ResizeBottomRight:
                ApplyResize(gpt);
                break;

            case DragMode.Draw:
                if (_strokePoints != null)
                {
                    var last = _strokePoints[^1];
                    if (Math.Abs(gpt.X - last.X) >= 1 || Math.Abs(gpt.Y - last.Y) >= 1)
                        _strokePoints.Add(gpt);
                }
                break;

            case DragMode.TextSelect:
                if (TextLayer is { IsEmpty: false } layer)
                    _textCaret = layer.CaretAt(gpt);
                break;
        }

        if (DragMode != DragMode.None)
            RaiseChanged();
    }

    private void ApplyResize(PointI gpt)
    {
        int l = _resizeOrigin.Left, t = _resizeOrigin.Top;
        int r = _resizeOrigin.Right, b = _resizeOrigin.Bottom;
        var vb = VirtualBounds;

        switch (DragMode)
        {
            case DragMode.ResizeLeft: l = gpt.X; break;
            case DragMode.ResizeRight: r = gpt.X; break;
            case DragMode.ResizeTop: t = gpt.Y; break;
            case DragMode.ResizeBottom: b = gpt.Y; break;
            case DragMode.ResizeTopLeft: l = gpt.X; t = gpt.Y; break;
            case DragMode.ResizeTopRight: r = gpt.X; t = gpt.Y; break;
            case DragMode.ResizeBottomLeft: l = gpt.X; b = gpt.Y; break;
            case DragMode.ResizeBottomRight: r = gpt.X; b = gpt.Y; break;
        }

        // 限制在虚拟屏内
        l = Math.Clamp(l, vb.Left, vb.Right);
        r = Math.Clamp(r, vb.Left, vb.Right);
        t = Math.Clamp(t, vb.Top, vb.Bottom);
        b = Math.Clamp(b, vb.Top, vb.Bottom);

        // 不允许翻转，保持最小尺寸
        if (r - l < MinSelectSize) r = l == vb.Left ? l + MinSelectSize : l;
        if (l > r - MinSelectSize) l = r - MinSelectSize;
        if (b - t < MinSelectSize) b = t == vb.Top ? t + MinSelectSize : t;
        if (t > b - MinSelectSize) t = b - MinSelectSize;

        Selection = RectI.FromLTRB(l, t, r, b);
    }

    public void OnLeftUp(PointI gpt, int clickCount)
    {
        if (IsTranslating) return;
        var mode = DragMode;
        DragMode = DragMode.None;

        switch (mode)
        {
            case DragMode.NewSelect:
                if (Selection is RectI ns && ns.W >= MinSelectSize && ns.H >= MinSelectSize)
                {
                    State = UIState.Selected;
                }
                else if (_pendingHoverClick is RectI hv)
                {
                    Selection = hv.Intersect(VirtualBounds);
                    State = Selection is RectI s2 && !s2.IsEmpty ? UIState.Selected : UIState.Idle;
                }
                else
                {
                    Selection = null;
                    State = UIState.Idle;
                }
                _pendingHoverClick = null;
                break;

            case DragMode.Move:
            case >= DragMode.ResizeLeft and <= DragMode.ResizeBottomRight:
                break;

            case DragMode.ExpandPending:
                // 单击（未拖动）：把选区边界扩展到点击位置，保留标注与工具
                if (Selection is RectI es)
                    Selection = ExpandSelection(es, gpt);
                break;

            case DragMode.Draw:
                FinishStroke(gpt);
                break;

            case DragMode.TextSelect:
                break;   // 选区间已在拖动中更新，松手保留
        }

        // 双击选区内部（无工具/取字但没压中文字、未移动）→ 复制退出
        if (State == UIState.Selected && clickCount >= 2 && !_gestureMoved &&
            ActiveTool is Tool.None or Tool.TextSelect && !IsOnText(gpt) &&
            Selection is RectI ds && ds.Contains(gpt))
        {
            RaiseChanged();
            CopyConfirmed?.Invoke();
            return;
        }

        // 选区刚刚确定/调整完 → 自动进入取字并在后台识别
        if (mode is DragMode.NewSelect or DragMode.Move or DragMode.ExpandPending
            or (>= DragMode.ResizeLeft and <= DragMode.ResizeBottomRight))
            MaybeAutoTextSelect();

        RaiseChanged();
    }

    /// <summary>选区外单击：把点击位置之外的边扩展到点击点（点在角外则同时扩展两边）。</summary>
    private RectI ExpandSelection(RectI sel, PointI gpt)
    {
        int l = sel.Left, t = sel.Top, r = sel.Right, b = sel.Bottom;
        if (gpt.X < l) l = gpt.X;
        if (gpt.X > r) r = gpt.X;
        if (gpt.Y < t) t = gpt.Y;
        if (gpt.Y > b) b = gpt.Y;

        var vb = VirtualBounds;
        l = Math.Clamp(l, vb.Left, vb.Right);
        t = Math.Clamp(t, vb.Top, vb.Bottom);
        r = Math.Clamp(r, vb.Left, vb.Right);
        b = Math.Clamp(b, vb.Top, vb.Bottom);

        TraceLog.Log($"Selection expanded to ({l},{t},{r - l}x{b - t}) by click at {gpt}");
        return RectI.FromLTRB(l, t, r, b);
    }

    private void FinishStroke(PointI gpt)
    {
        var pts = _strokePoints;
        _strokePoints = null;
        if (pts == null || Selection is not RectI sel) return;

        Annotation? ann = ActiveTool switch
        {
            Tool.Rectangle when SizeOk(_anchor, gpt) => new RectAnnotation
            {
                P1 = _anchor, P2 = gpt, Color = DrawColor, ThicknessPx = ThicknessPx,
            },
            Tool.Ellipse when SizeOk(_anchor, gpt) => new EllipseAnnotation
            {
                P1 = _anchor, P2 = gpt, Color = DrawColor, ThicknessPx = ThicknessPx,
            },
            Tool.Arrow when SizeOk(_anchor, gpt) => new ArrowAnnotation
            {
                From = _anchor, To = gpt, Color = DrawColor, ThicknessPx = ThicknessPx,
            },
            Tool.Pen when pts.Count >= 2 => new FreehandAnnotation
            {
                Points = pts, Color = DrawColor, ThicknessPx = ThicknessPx,
            },
            Tool.Mosaic when SizeOk(_anchor, gpt) => new MosaicAnnotation
            {
                P1 = _anchor, P2 = gpt, BlockPx = (int)MosaicBlockPx,
            },
            _ => null,
        };

        if (ann != null)
            Annotations.Add(ann);

        static bool SizeOk(PointI a, PointI b) =>
            Math.Abs(a.X - b.X) >= MinSelectSize || Math.Abs(a.Y - b.Y) >= MinSelectSize;
    }

    public void OnRightDown()
    {
        if (IsTranslating) { TranslationCancelRequested?.Invoke(); return; }
        // 有选中的文字时，右键先撤销文字选择（取字默认开启，不能让右键直接清掉选区）
        if (State == UIState.Selected && HasTextSelection)
        {
            _textAnchor = _textCaret = 0;
            RaiseChanged();
            return;
        }

        switch (State)
        {
            case UIState.Selecting:
                State = UIState.Idle;
                Selection = null;
                DragMode = DragMode.None;
                break;

            case UIState.Selected:
            case UIState.TextEditing:
                State = UIState.Idle;
                Selection = null;
                Annotations.Clear();
                ClearTextLayer();
                ActiveTool = Tool.None;
                DragMode = DragMode.None;
                break;

            case UIState.Idle:
                ExitRequested?.Invoke();
                return;
        }
        RaiseChanged();
    }

    // ========== 键盘 ==========

    /// <summary>用户可自定义的快捷键表。</summary>
    public ShortcutMap Shortcuts { get; set; } = ShortcutMap.CreateDefault();

    /// <summary>带修饰键的入口：先查自定义快捷键表，未命中再走 Esc/Enter 的固有逻辑。</summary>
    /// <returns>是否已处理。</returns>
    public bool OnKey(System.Windows.Input.Key key, System.Windows.Input.ModifierKeys mods)
    {
        if (IsTranslating)
        {
            if (Shortcuts.Resolve(key, mods) == ShortcutAction.Exit)
            {
                TranslationCancelRequested?.Invoke();
                return true;
            }
            return OnKey(key);
        }
        if (Shortcuts.Resolve(key, mods) is ShortcutAction action && Execute(action))
            return true;

        // Esc 始终保底可用：即使用户把"取消/退出"改绑到别的键，也不该被困在覆盖层里
        return OnKey(key);
    }

    /// <summary>执行一个快捷键动作；当前状态下不适用时返回 false（交回按键让其他逻辑处理）。</summary>
    private bool Execute(ShortcutAction action)
    {
        switch (action)
        {
            case ShortcutAction.ToolRectangle:
            case ShortcutAction.ToolEllipse:
            case ShortcutAction.ToolArrow:
            case ShortcutAction.ToolPen:
            case ShortcutAction.ToolText:
            case ShortcutAction.ToolMosaic:
            case ShortcutAction.ToolNumber:
            case ShortcutAction.ToolTextSelect:
                if (State != UIState.Selected) return false;
                SetTool(ToolOf(action));
                return true;

            case ShortcutAction.Undo:
                if (!CanUndo) return false;
                Undo();
                return true;

            case ShortcutAction.SelectAllText:
                if (ActiveTool != Tool.TextSelect || TextLayer is not { IsEmpty: false } layer) return false;
                _textAnchor = 0;
                _textCaret = layer.Length;
                RaiseChanged();
                return true;

            case ShortcutAction.Copy:
                // 只有真的选中了文字才复制文字。取字是默认开启的，若"有文字层"就复制全文，
                // 用户框完选区顺手按 Ctrl+C 拿到的会是一堆文字而不是截图。
                if (ActiveTool == Tool.TextSelect && HasTextSelection)
                {
                    CopyTextSelection();
                    return true;
                }
                if (State == UIState.Selected && Selection != null)
                {
                    CopyConfirmed?.Invoke();
                    return true;
                }
                return false;

            case ShortcutAction.Save: return Raise(SaveRequested);
            case ShortcutAction.Pin: return Raise(PinRequested);
            case ShortcutAction.Ocr: return Raise(OcrRequested);
            case ShortcutAction.LongShot: return Raise(LongShotRequested);

            case ShortcutAction.Confirm: return OnKey(System.Windows.Input.Key.Enter);
            case ShortcutAction.Exit: return OnKey(System.Windows.Input.Key.Escape);
        }
        return false;
    }

    /// <summary>动作类快捷键：仅在已有选区时有效。</summary>
    private bool Raise(Action? action)
    {
        if (State != UIState.Selected || Selection == null || action == null) return false;
        action.Invoke();
        return true;
    }

    private static Tool ToolOf(ShortcutAction action) => action switch
    {
        ShortcutAction.ToolRectangle => Tool.Rectangle,
        ShortcutAction.ToolEllipse => Tool.Ellipse,
        ShortcutAction.ToolArrow => Tool.Arrow,
        ShortcutAction.ToolPen => Tool.Pen,
        ShortcutAction.ToolText => Tool.Text,
        ShortcutAction.ToolMosaic => Tool.Mosaic,
        ShortcutAction.ToolNumber => Tool.Number,
        _ => Tool.TextSelect,
    };

    /// <returns>是否已处理。</returns>
    public bool OnKey(System.Windows.Input.Key key)
    {
        if (IsTranslating)
        {
            if (key == System.Windows.Input.Key.Escape) TranslationCancelRequested?.Invoke();
            return true;
        }
        switch (key)
        {
            case System.Windows.Input.Key.Escape:
                switch (State)
                {
                    case UIState.Selecting:
                        State = UIState.Idle;
                        Selection = null;
                        DragMode = DragMode.None;
                        RaiseChanged();
                        return true;

                    case UIState.Selected:
                        // 先撤选中的文字；取字是默认模式，按 Esc 不该退出它，而是继续清选区
                        if (HasTextSelection)
                        {
                            _textAnchor = _textCaret = 0;
                            RaiseChanged();
                            return true;
                        }
                        if (ActiveTool is not (Tool.None or Tool.TextSelect))
                            SetTool(Tool.None);
                        else if (Selection != null)
                        {
                            Selection = null;
                            Annotations.Clear();
                            ClearTextLayer();
                        }
                        else
                        {
                            ExitRequested?.Invoke();
                            return true;
                        }
                        RaiseChanged();
                        return true;

                    case UIState.Idle:
                        ExitRequested?.Invoke();
                        return true;
                }
                return false;

            case System.Windows.Input.Key.Enter:
                if (State == UIState.Selected && Selection != null)
                {
                    CopyConfirmed?.Invoke();
                    return true;
                }
                return false;
        }
        return false;
    }

    // ========== 工具 / 样式 / 撤销 ==========

    public void SetTool(Tool tool)
    {
        if (IsTranslating) return;
        ActiveTool = ActiveTool == tool ? Tool.None : tool;
        TraceLog.Log($"SetTool {tool} active={ActiveTool}");

        if (ActiveTool == Tool.TextSelect)
            EnterTextSelect();

        RaiseChanged();
    }

    /// <summary>进入取字：清空已选文字，并在文字层缺失或选区变过时请求重新识别。</summary>
    private void EnterTextSelect()
    {
        ActiveTool = Tool.TextSelect;
        _textAnchor = _textCaret = 0;

        if (!TextLayerLoading && (TextLayer == null || _textLayerSource != Selection))
        {
            TextLayer = null;
            TextLayerLoading = true;
            TextLayerRequested?.Invoke();
        }
    }

    /// <summary>
    /// 选区确定后自动进入取字（等同于自动点一下工具条上的 I 图标）。
    /// 用户已经选了标注工具时不打扰。
    /// </summary>
    private void MaybeAutoTextSelect()
    {
        if (!AutoTextSelect) return;
        if (State != UIState.Selected || Selection is not RectI sel || sel.IsEmpty) return;
        if (ActiveTool is not (Tool.None or Tool.TextSelect)) return;

        TraceLog.Log($"AutoTextSelect entered sel={sel}");
        EnterTextSelect();
    }

    public void SetDrawColor(Color c)
    {
        DrawColor = c;
        RaiseChanged();
    }

    public void SetThickness(double px)
    {
        ThicknessPx = px;
        RaiseChanged();
    }

    public void SetFontSize(double px)
    {
        FontSizePx = px;
        RaiseChanged();
    }

    public void SetMosaicBlock(double px)
    {
        MosaicBlockPx = px;
        RaiseChanged();
    }

    public void Undo()
    {
        if (IsTranslating) return;
        if (Annotations.Count > 0)
        {
            if (Annotations[^1] is Translation.TranslationAnnotation)
            {
                ClearTextLayer();
                TranslationStatus = "已撤销翻译";
            }
            Annotations.RemoveAt(Annotations.Count - 1);
            RaiseChanged();
        }
    }

    // ========== 文字编辑 ==========

    public void CommitText(string text)
    {
        if (State != UIState.TextEditing) return;
        State = UIState.Selected;
        if (!string.IsNullOrWhiteSpace(text))
        {
            Annotations.Add(new TextAnnotation
            {
                Position = TextEditPos,
                Text = text.TrimEnd('\r', '\n'),
                FontSizePx = FontSizePx,
                Color = DrawColor,
            });
        }
        RaiseChanged();
    }

    public void CancelText()
    {
        if (State != UIState.TextEditing) return;
        State = UIState.Selected;
        RaiseChanged();
    }

    // ========== 预览（拖拽中的临时标注） ==========

    public Annotation? BuildPreviewAnnotation(PointI gpt)
    {
        if (DragMode != DragMode.Draw || _strokePoints == null) return null;

        return ActiveTool switch
        {
            Tool.Rectangle => new RectAnnotation { P1 = _drawStart, P2 = gpt, Color = DrawColor, ThicknessPx = ThicknessPx },
            Tool.Ellipse => new EllipseAnnotation { P1 = _drawStart, P2 = gpt, Color = DrawColor, ThicknessPx = ThicknessPx },
            Tool.Arrow => new ArrowAnnotation { From = _drawStart, To = gpt, Color = DrawColor, ThicknessPx = ThicknessPx },
            Tool.Pen => new FreehandAnnotation { Points = _strokePoints, Color = DrawColor, ThicknessPx = ThicknessPx },
            Tool.Mosaic => new MosaicAnnotation { P1 = _drawStart, P2 = gpt, BlockPx = (int)MosaicBlockPx },
            _ => null,
        };
    }

    // ========== 光标 ==========

    public System.Windows.Input.Cursor GetDesiredCursor(PointI gpt)
    {
        switch (State)
        {
            case UIState.Idle:
            case UIState.Selecting:
                return System.Windows.Input.Cursors.Cross;

            case UIState.Selected:
            case UIState.TextEditing:
                // 压在文字上显示文本光标；其余位置沿用普通光标（移动/缩放/扩展）
                if (IsOnText(gpt)) return System.Windows.Input.Cursors.IBeam;

                if (Selection is RectI sel)
                {
                    var hit = SelectionHitTester.HitTest(sel, gpt);
                    switch (hit)
                    {
                        case DragMode.ResizeLeft:
                        case DragMode.ResizeRight: return System.Windows.Input.Cursors.SizeWE;
                        case DragMode.ResizeTop:
                        case DragMode.ResizeBottom: return System.Windows.Input.Cursors.SizeNS;
                        case DragMode.ResizeTopLeft:
                        case DragMode.ResizeBottomRight: return System.Windows.Input.Cursors.SizeNWSE;
                        case DragMode.ResizeTopRight:
                        case DragMode.ResizeBottomLeft: return System.Windows.Input.Cursors.SizeNESW;
                        case DragMode.Move:
                            // 取字与"无工具"一样：选区内部是移动手势
                            return ActiveTool is Tool.None or Tool.TextSelect
                                ? System.Windows.Input.Cursors.SizeAll
                                : System.Windows.Input.Cursors.Cross;
                    }

                    // 选区外：显示扩展方向光标（<-> 水平 / 垂直 / 对角）
                    if (hit == DragMode.None && ActiveTool != Tool.Number)
                    {
                        bool lo = gpt.X < sel.Left, ro = gpt.X > sel.Right;
                        bool to = gpt.Y < sel.Top, bo = gpt.Y > sel.Bottom;
                        if ((lo && to) || (ro && bo)) return System.Windows.Input.Cursors.SizeNWSE;
                        if ((ro && to) || (lo && bo)) return System.Windows.Input.Cursors.SizeNESW;
                        if (lo || ro) return System.Windows.Input.Cursors.SizeWE;
                        if (to || bo) return System.Windows.Input.Cursors.SizeNS;
                    }
                }
                return System.Windows.Input.Cursors.Cross;
        }
        return System.Windows.Input.Cursors.Arrow;
    }

    private void RaiseChanged() => Changed?.Invoke();
}
