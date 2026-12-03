using System.Windows.Media.Imaging;
using WeCapture.Annotations;
using WeCapture.Capture;
using WeCapture.Core;
using WeCapture.Export;
using WeCapture.Overlay;
using WeCapture.Pin;
using WeCapture.Session;
using WeCapture.Toolbar;
using WeCapture.Translation;

namespace WeCapture.Session;

/// <summary>
/// 一次截图会话的生命周期：截屏 → 覆盖层 → 交互 → 导出。
/// 全局单例（Active 非空表示正在截图）。
/// </summary>
public sealed class CaptureSession : Annotations.IMosaicSource
{
    private static CaptureSession? _active;
    public static bool IsActive => _active != null;

    private readonly AppSettings _settings;
    private readonly MonitorSet _monitors;
    private readonly SessionModel _model;
    private readonly HoverDetector _hoverDetector = new();
    private readonly List<OverlayWindow> _windows = new();
    private readonly Dictionary<int, BitmapSource> _mosaicCache = new();
    private RectI _mosaicCacheSel;
    private bool _closing;
    private bool _longShotRunning;
    private CancellationTokenSource? _translationCancellation;
    private int _textLayerRequest;
    private TranslationAnnotation? _mosaicTranslation;

    public SessionModel Model => _model;
    public MonitorSet Monitors => _monitors;

    public static void Start(AppSettings settings)
    {
        if (_active != null) return;
        try
        {
            _active = new CaptureSession(settings);
        }
        catch (Exception ex)
        {
            _active = null;
            Core.TraceLog.Log($"CaptureSession.Start FAILED: {ex}");
            MessageBox.Show($"启动截图失败：{ex.Message}", "WeCapture",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    private CaptureSession(AppSettings settings) : this(settings, MonitorSet.CaptureAll(), true) { }

    private CaptureSession(AppSettings settings, MonitorSet monitors, bool createWindows)
    {
        Core.TraceLog.Log("CaptureSession ctor begin");
        _settings = settings;
        _monitors = monitors;
        _model = new SessionModel(_monitors.VirtualBounds)
        {
            AutoTextSelect = settings.AutoTextSelect,
            Shortcuts = ShortcutMap.FromDictionary(settings.Shortcuts),
        };

        _model.CopyConfirmed += DoCopyAndExit;
        _model.ExitRequested += ExitAll;
        _model.TextEditRequested += OnTextEditRequested;
        _model.TextLayerRequested += OnTextLayerRequested;
        _model.TextCopyRequested += OnTextCopyRequested;

        // 快捷键与工具条按钮走同一套动作
        _model.SaveRequested += DoSaveAndExit;
        _model.PinRequested += DoPinAndExit;
        _model.OcrRequested += DoOcr;
        _model.LongShotRequested += DoLongShot;
        _model.TranslationCancelRequested += () => _translationCancellation?.Cancel();

        if (createWindows) CreateWindows();

        // 只有确定这次会用到 OCR 才预热。自动取字关着的时候，多数截图根本不识别，
        // 无条件预热等于每次截图都白搭 43MB 的模型常驻；真要识别时按需加载约 150ms，
        // 而且发生在后台。
        if (settings.AutoTextSelect)
            Ocr.OcrService.Warmup();

        // 整屏 BGRA 缓冲（3840x2160 就是 31.6MB）不再无条件预取。
        // 它只有马赛克真正需要，取色走单像素读取即可——实测单像素 0.0038ms，
        // 每秒 125 次鼠标移动也只占 0.05% 的一个核，而预取要为每次截图付 31.6MB。
        // 马赛克首次使用时 Lazy 会现建，9ms，一帧都算不上。

        Core.TraceLog.Log($"CaptureSession ctor done, windows={_windows.Count}");
    }

    private void CreateWindows()
    {
        foreach (var mon in _monitors.Monitors)
            _windows.Add(new OverlayWindow(this, mon, _hoverDetector));

        foreach (var w in _windows)
        {
            w.PlaceExactly();
            _hoverDetector.AddExcludeHwnd(w.Hwnd);
            WireToolbar(w.Toolbar);
        }

        var primary = _windows.FirstOrDefault(w => w.Monitor.IsPrimary) ?? _windows[0];
        primary.FocusOverlay();
    }

    private void WireToolbar(ToolbarControl tb)
    {
        tb.ToolSelected += _model.SetTool;
        tb.UndoClicked += _model.Undo;
        tb.OcrClicked += DoOcr;
        tb.TranslateClicked += DoTranslate;
        tb.LongShotClicked += DoLongShot;
        tb.PinClicked += DoPinAndExit;
        tb.SaveClicked += DoSaveAndExit;
        tb.CopyClicked += DoCopyAndExit;
        tb.ExitClicked += ExitAll;
        tb.ColorSelected += _model.SetDrawColor;
        tb.ThicknessSelected += _model.SetThickness;
        tb.FontSizeSelected += _model.SetFontSize;
        tb.MosaicBlockSelected += _model.SetMosaicBlock;
    }

    private void OnTextEditRequested(PointI pos)
    {
        var win = _windows.FirstOrDefault(w => w.Monitor.BoundsPx.Contains(pos)) ?? _windows[0];
        win.ShowTextEdit(pos);
    }

    // ================= 图上选字 =================

    /// <summary>进入取字模式：识别当前选区（包含已完成的翻译），完成后装入模型。</summary>
    private void OnTextLayerRequested()
    {
        if (_model.Selection is not RectI sel || sel.IsEmpty) return;

        // RenderTargetBitmap / BitmapSource 有线程亲和性，像素必须在 UI 线程取出
        int request = ++_textLayerRequest;
        var translation = _model.Annotations.OfType<TranslationAnnotation>().LastOrDefault();
        var raw = RenderSelection();
        var snapshot = Ocr.OcrImage.From(raw);
        var origin = sel.Location;
        var dispatcher = System.Windows.Application.Current.Dispatcher;

        Task.Run(() =>
        {
            try
            {
                var result = Ocr.OcrService.Recognize(snapshot);
                var layer = Ocr.TextLayer.Build(result, origin);
                dispatcher.BeginInvoke(() =>
                {
                    if (!_closing && request == _textLayerRequest && !_model.IsTranslating &&
                        ReferenceEquals(translation, _model.Annotations.OfType<TranslationAnnotation>().LastOrDefault()))
                        _model.SetTextLayer(layer, sel);
                });
            }
            catch (Exception ex)
            {
                Core.TraceLog.Log($"TextLayer build failed: {ex}");
                dispatcher.BeginInvoke(() =>
                {
                    if (!_closing && request == _textLayerRequest && !_model.IsTranslating &&
                        ReferenceEquals(translation, _model.Annotations.OfType<TranslationAnnotation>().LastOrDefault()))
                        _model.SetTextLayerFailed();
                });
            }
        });
    }

    /// <summary>复制选中的文字并结束会话。</summary>
    private void OnTextCopyRequested(string text)
    {
        ExitAll();
        try
        {
            System.Windows.Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            Core.TraceLog.Log($"Clipboard.SetText failed: {ex.Message}");
            MessageBox.Show("复制到剪贴板失败（剪贴板可能被其他程序占用）", "WeCapture",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
    }

    // ================= 导出 =================

    /// <summary>按当前选区 + 标注渲染最终图（物理像素）。</summary>
    public BitmapSource RenderSelection()
    {
        if (_model.Selection is not RectI sel || sel.IsEmpty)
            throw new InvalidOperationException("当前无有效选区");
        return ImageExporter.Render(_monitors, sel, _model.Annotations, this);
    }

    /// <summary>
    /// 马赛克底图：按 选区 × 块大小 缓存。
    /// 只有真的有那个粒度的马赛克要画时才会来问，所以不需要额外的"需不需要"判断——
    /// 没人问就不会生成。选区一变整批作废。
    /// </summary>
    public BitmapSource? GetMosaic(int blockPx)
    {
        if (_model.Selection is not RectI sel || sel.IsEmpty) return null;

        var translation = _model.Annotations.OfType<TranslationAnnotation>().LastOrDefault();
        if (_mosaicCacheSel != sel || !ReferenceEquals(_mosaicTranslation, translation))
        {
            _mosaicCache.Clear();
            _mosaicCacheSel = sel;
            _mosaicTranslation = translation;
        }

        if (!_mosaicCache.TryGetValue(blockPx, out var img))
        {
            if (translation == null) img = MosaicImageFactory.Create(_monitors, sel, blockPx);
            else
            {
                var translated = ImageExporter.Render(_monitors, sel,
                    _model.Annotations.OfType<TranslationAnnotation>().ToArray(), null);
                var pixels = Ocr.OcrImage.From(translated);
                img = MosaicImageFactory.CreateFrom(pixels.Bgra, pixels.Width, pixels.Height, blockPx);
            }
            _mosaicCache[blockPx] = img;
        }
        return img;
    }

    // ================= 动作 =================

    private void DoCopyAndExit()
    {
        if (_model.IsTranslating || _closing) return;
        // 取字模式下选中了文字：复制按钮/双击复制的是文字而不是图片
        if (_model.ActiveTool == Tool.TextSelect && _model.HasTextSelection)
        {
            _model.CopyTextSelection();
            return;
        }

        if (_model.Selection == null) return;
        var img = RenderSelection();
        ExitAll();
        if (!ClipboardHelper.SetImage(img))
            MessageBox.Show("复制到剪贴板失败（剪贴板可能被其他程序占用）", "WeCapture",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
    }

    private void DoSaveAndExit()
    {
        if (_model.IsTranslating || _closing) return;
        if (_model.Selection == null) return;
        var img = RenderSelection();

        // 写文件可能因目录只读/磁盘满/文件被占用而抛异常。不接住的话
        // 未处理异常会终结整个常驻进程——用户不仅没保存成功，截图内容也一起没了。
        try
        {
            if (SaveHelper.SaveImage(img, _settings))
                ExitAll();
        }
        catch (Exception ex)
        {
            Core.TraceLog.Log($"Save failed: {ex}");
            MessageBox.Show($"保存失败：{ex.Message}\n\n截图仍保留，可以改存到别处或直接复制。", "WeCapture",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
    }

    private void DoPinAndExit()
    {
        if (_model.IsTranslating || _closing) return;
        if (_model.Selection == null) return;
        var img = RenderSelection();
        ExitAll();
        new PinWindow(img).Show();
    }

    /// <summary>
    /// 识别全部文字：结束截图，把图片交给通用查看窗（与长截图同一个窗），
    /// 并立即对整图识别，结果窗停靠在旁边。图片仍可继续缩放、标注、保存。
    /// </summary>
    private void DoOcr()
    {
        if (_model.IsTranslating || _closing) return;
        if (_model.Selection == null) return;
        var img = RenderSelection();
        ExitAll();

        var viewer = new Viewer.ImageViewerWindow(img, _settings, "截图");
        viewer.Show();
        viewer.RecognizeAll();
    }

    private async void DoTranslate()
    {
        if (_translationCancellation != null) { _translationCancellation.Cancel(); return; }
        if (_closing || _longShotRunning) return;
        foreach (var window in _windows) window.CommitTextIfEditing(restoreFocus: false);
        if (!_model.BeginTranslation()) return;
        var selection = _model.Selection!.Value;
        ++_textLayerRequest; // 已在后台运行的旧取字结果不能覆盖译文文字层。
        using var cancellation = new CancellationTokenSource();
        _translationCancellation = cancellation;
        var token = cancellation.Token;
        string status = "翻译已取消，选区保留。";
        TranslationAnnotation? annotation = null;
        try
        {
            try { _settings.Translation.Validate(); }
            catch (Exception)
            {
                var owner = _windows.FirstOrDefault(w => w.Monitor.BoundsPx.Contains(selection.Center));
                var dialog = new TranslationSettingsWindow(_settings) { Owner = owner, Topmost = true };
                if (dialog.ShowDialog() != true) return;
            }
            token.ThrowIfCancellationRequested();
            var snapshot = Ocr.OcrImage.From(RenderSelection());
            var settings = System.Text.Json.JsonSerializer.Deserialize<TranslationSettings>(
                System.Text.Json.JsonSerializer.Serialize(_settings.Translation))!;
            var ocr = await Task.Run(() => Ocr.OcrService.Recognize(snapshot, locateText: true), token);
            token.ThrowIfCancellationRequested();
            var lines = ocr.Lines.Where(l => !string.IsNullOrWhiteSpace(l.Text)).ToArray();
            if (lines.Length == 0) { status = "未识别到文字，选区未改动。"; return; }
            var progress = new Progress<string>(message =>
            {
                if (!_closing && _translationCancellation == cancellation && !token.IsCancellationRequested)
                    _model.ReportTranslation(message);
            });
            var translated = await new TranslationClient().TranslateAsync(lines.Select(l => l.Text).ToArray(), settings, token, progress);
            _model.ReportTranslation("正在修复背景并排版译文…");
            var result = await Task.Run(() => TranslationRenderer.Create(snapshot, lines, translated, token), token);
            token.ThrowIfCancellationRequested();
            if (_closing) return;
            annotation = result.At(selection.Location);
            status = $"已翻译 {lines.Length} 行，可直接复制、保存或撤销。";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            status = "翻译失败：" + ex.Message;
            TraceLog.Log($"Selection translation failed: {ex.GetType().Name}");
        }
        finally
        {
            _translationCancellation = null;
            ++_textLayerRequest;
            if (!_closing) _model.FinishTranslation(status, annotation);
        }
    }

    // ================= 长截图 =================

    /// <summary>
    /// 长截图：隐藏覆盖层 → 应用自己驱动滚动并逐帧拼接 → 结果复制到剪贴板并钉出来。
    /// 覆盖层必须先隐藏，因为拼接看的是滚动中的实时画面，不是会话开始时的冻结截图。
    /// </summary>
    private async void DoLongShot()
    {
        if (_model.IsTranslating || _closing) return;
        if (_model.Selection is not RectI sel || sel.IsEmpty) return;
        if (_longShotRunning) return;
        _longShotRunning = true;

        var cts = new CancellationTokenSource();
        var tip = new LongShot.LongShotProgressWindow();
        tip.Cancelled += cts.Cancel;

        foreach (var w in _windows) w.Hide();

        double scale = _windows.FirstOrDefault(w => w.Monitor.BoundsPx.Contains(sel.Location))?.Monitor.DpiScale
                       ?? _windows[0].Monitor.DpiScale;
        tip.Show();
        tip.PlaceNear(sel, scale);

        LongShot.LongShotOutcome? outcome = null;
        try
        {
            // 让隐藏动作先落到屏幕上，否则第一帧会把覆盖层自己拍进去
            await Task.Delay(180, cts.Token);
            var progress = new Progress<string>(tip.Report);
            outcome = await LongShot.LongShotRunner.RunAsync(sel, progress, cts.Token);
        }
        catch (OperationCanceledException)
        {
            Core.TraceLog.Log("LongShot cancelled by user");
        }
        catch (Exception ex)
        {
            Core.TraceLog.Log($"LongShot error: {ex}");
            MessageBox.Show($"长截图失败：{ex.Message}", "WeCapture",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
        finally
        {
            tip.Close();
            cts.Dispose();
            _longShotRunning = false;
        }

        ExitAll();

        if (outcome is { Success: true, Image: not null })
        {
            // 长图不能直接钉出来：几千像素高会被整体缩到看不清，用带缩放的查看窗
            ClipboardHelper.SetImage(outcome.Image);
            new Viewer.ImageViewerWindow(outcome.Image, _settings, "长截图").Show();
        }
        else if (outcome is { Success: false })
        {
            // 明确报错，绝不给出一张静默拼错的图
            MessageBox.Show(outcome.Message, "长截图未完成",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
    }

    // ================= 结束 =================

    public void ExitAll()
    {
        if (_closing) return;
        _closing = true;
        _translationCancellation?.Cancel();
        ++_textLayerRequest;
        Core.TraceLog.Log("ExitAll called");

        foreach (var w in _windows)
            w.Close();
        _windows.Clear();

        _monitors.Dispose();
        _mosaicCache.Clear();

        if (ReferenceEquals(_active, this))
            _active = null;

        // 冻结截图/导出位图/OCR 张量到这里已经全是垃圾，趁着空闲把它们还回去
        Core.MemoryTrim.Schedule(() => IsActive);
    }
}
