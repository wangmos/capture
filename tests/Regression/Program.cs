using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WeCapture.Annotations;
using WeCapture.Capture;
using WeCapture.Core;
using WeCapture.LongShot;
using WeCapture.Ocr;
using WeCapture.Session;
using WeCapture.Translation;
using WeCapture.Viewer;
using WeCapture.Toolbar;
using WeCapture.Overlay;

internal static class Program
{
    private static int _checks;
    private static readonly string Artifacts = Path.Combine(Path.GetTempPath(), "WeCapture-translation-tests");

    [STAThread]
    public static int Main(string[] args)
    {
        Directory.CreateDirectory(Artifacts);
        try
        {
            if (args.Contains("--ui")) { RunUiHost(); return 0; }
            if (args.Contains("--capture-ui")) { RunCaptureUiHost(); return 0; }
            if (args.Contains("--capture-only"))
            {
                CaptureTranslationTests();
                Console.WriteLine($"PASS: {_checks} capture translation assertions");
                return 0;
            }
            ApiTests().GetAwaiter().GetResult();
            RenderTests();
            if (!args.Contains("--translation-only")) { RegressionTests(); CaptureTranslationTests(); }
            Console.WriteLine($"PASS: {_checks} assertions; artifacts: {Artifacts}");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception("FAIL: " + message);
        _checks++;
    }

    private static void Throws(Action action, string message)
    {
        try { action(); }
        catch { _checks++; return; }
        throw new Exception("Expected rejection: " + message);
    }

    private static async Task ApiTests()
    {
        var profile = new ApiProfile();
        profile.WriteKey("test-only-key");
        Check(profile.ReadKey() == "test-only-key", "DPAPI roundtrip");
        Check(!JsonSerializer.Serialize(profile).Contains("test-only-key"), "no plaintext key");
        Check(TranslationClient.Endpoint("https://example.com/v1/").AbsolutePath == "/v1/chat/completions", "base path");
        Check(TranslationClient.Endpoint("https://example.com/v1/chat/completions").AbsolutePath == "/v1/chat/completions", "complete path");
        Throws(() => TranslationClient.Endpoint("file:///tmp/test"), "bad scheme");
        Throws(() => TranslationClient.Endpoint("https://user:password@example.com"), "credentials in url");
        var parsed = TranslationClient.ParseTranslations("```json\n{\"translations\":[{\"id\":1,\"text\":\"二\"},{\"id\":0,\"text\":\"一\"}]}\n```", 2);
        Check(parsed.SequenceEqual(new[] { "一", "二" }), "id matching instead of response order");
        Throws(() => TranslationClient.ParseTranslations("{\"translations\":[]}", 1), "missing line");
        Throws(() => TranslationClient.ParseTranslations("{\"translations\":[{\"id\":0,\"text\":\"a\"},{\"id\":0,\"text\":\"b\"}]}", 2), "duplicate id");
        Throws(() => TranslationClient.ParseTranslations("{\"translations\":[{\"id\":9,\"text\":\"a\"}]}", 1), "out of range");
        Throws(() => TranslationClient.ParseTranslations("{\"translations\":[{\"id\":0,\"text\":\" \"}]}", 1), "empty translation");
        using var server = new MockApi();
        var settings = server.Settings();
        settings.CurrentProfile().WriteKey("test-only-key");
        var client = new TranslationClient();
        var result = await client.TranslateAsync(Enumerable.Range(0, 25).Select(i => "Hello " + i).ToArray(), settings, default);
        Check(result.Count == 25 && server.Requests == 2, "batch boundary");
        Check(server.LastAuthorization == "Bearer test-only-key", "bearer header");
        Check(server.LastPath == "/v1/chat/completions", "HTTP path");
        server.Mode = "unauthorized";
        try { await client.TranslateAsync(new[] { "Hello" }, settings, default); throw new Exception("not rejected"); }
        catch (InvalidOperationException ex) { Check(ex.Message.Contains("401") && !ex.Message.Contains("test-only-key"), "safe HTTP error"); }
        Check(server.Requests == 3, "no retry on authentication error");
        server.Mode = "truncated";
        try { await client.TranslateAsync(new[] { "Hello" }, settings, default); throw new Exception("not rejected"); }
        catch (InvalidDataException) { _checks++; }
        server.Mode = "slow";
        using var cancel = new CancellationTokenSource(100);
        try { await client.TranslateAsync(new[] { "Hello" }, settings, cancel.Token); throw new Exception("not cancelled"); }
        catch (OperationCanceledException) { _checks++; }
    }

    internal static BitmapSource Sample(bool dark = false, bool gradient = false)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            Brush bg = gradient ? new LinearGradientBrush(Colors.LightSkyBlue, Colors.LightGoldenrodYellow, 0) : dark ? Brushes.Black : Brushes.White;
            dc.DrawRectangle(bg, null, new Rect(0, 0, 640, 240));
            dc.DrawText(new FormattedText("Hello world", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface("Arial"), 30, dark ? Brushes.White : Brushes.Black, 1), new Point(40, 40));
            dc.DrawText(new FormattedText("Save image", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface("Arial"), 30, dark ? Brushes.White : Brushes.Black, 1), new Point(40, 130));
        }
        var image = new RenderTargetBitmap(640, 240, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual); image.Freeze(); return image;
    }

    private static OcrLine Line(Rect rect, string text) => new()
    {
        Bounds = rect, Text = text, DetScore = 1, RecScore = 1,
        Quad = new[] { rect.TopLeft, rect.TopRight, rect.BottomRight, rect.BottomLeft }
    };

    private static BitmapSource Render(BitmapSource source, Annotation annotation)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(source, new Rect(0, 0, source.PixelWidth, source.PixelHeight));
            annotation.Render(dc, new RenderEnv(new RectI(0, 0, source.PixelWidth, source.PixelHeight), null, 1));
        }
        var image = new RenderTargetBitmap(source.PixelWidth, source.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual); image.Freeze(); return image;
    }

    private static void Save(BitmapSource image, string name)
    {
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(Artifacts, name)); encoder.Save(file);
    }

    private static void RenderTests()
    {
        var lines = new[] { Line(new Rect(38, 38, 180, 40), "Hello world"), Line(new Rect(38, 128, 180, 40), "Save image") };
        foreach (var (dark, gradient, name) in new[] { (false, false, "light"), (true, false, "dark"), (false, true, "gradient") })
        {
            var source = Sample(dark, gradient);
            var snapshot = OcrImage.From(source);
            var annotation = TranslationRenderer.Create(snapshot, lines, new[] { "你好，世界", "保存图片" });
            var output = Render(source, annotation);
            Save(source, name + "-before.png"); Save(output, name + "-after.png");
            var rendered = OcrImage.From(output);
            int changed = 0, outside = 0;
            for (int y = 0; y < snapshot.Height; y++)
                for (int x = 0; x < snapshot.Width; x++)
                {
                    bool inBox = lines.Any(l => { var r = l.Bounds; r.Inflate(1, 1); return r.Contains(x + 0.5, y + 0.5); });
                    int p = (y * snapshot.Width + x) * 4;
                    bool different = !snapshot.Bgra.AsSpan(p, 4).SequenceEqual(rendered.Bgra.AsSpan(p, 4));
                    if (different) { changed++; if (!inBox) outside++; }
                }
            Check(changed > 300 && outside == 0, name + " changes only text boxes");
            // 空白译文仅在渲染层探针使用：验证原字真的擦除，未被另一段文字遮掩。
            var erased = OcrImage.From(Render(source, TranslationRenderer.Create(snapshot, lines, new[] { " ", " " })));
            int residual = 0;
            for (int y = 40; y < 75; y++)
                for (int x = 40; x < 215; x++)
                {
                    int p = (y * snapshot.Width + x) * 4;
                    int bg = (y * snapshot.Width + x) * 4;
                    // 同 x、无文字区域是纯色/横向线性渐变的背景真值。
                    bg = (15 * snapshot.Width + x) * 4;
                    for (int c = 0; c < 3; c++) if (Math.Abs(erased.Bgra[p + c] - snapshot.Bgra[bg + c]) > 3) residual++;
                }
            Check(residual == 0, name + " original glyphs erased");
            var editor = new ViewerEditor();
            editor.Annotations.Add(annotation); editor.Undo();
            Check(!editor.CanUndo, "translation atomic undo");
        }
        var edge = TranslationRenderer.Create(OcrImage.From(Sample()), new[] { Line(new Rect(-2, -2, 32, 18), "edge") }, new[] { new string('长', 120) });
        Check(Render(Sample(), edge).PixelWidth == 640, "clipping and lengthy translation");
    }

    private static void RegressionTests()
    {
        var map = ShortcutMap.CreateDefault();
        Check(ShortcutMap.FromDictionary(map.ToDictionary()).Resolve(Key.R, ModifierKeys.None) == ShortcutAction.ToolRectangle, "shortcut roundtrip");
        foreach (var tool in new[] { Tool.Rectangle, Tool.Ellipse, Tool.Arrow, Tool.Pen, Tool.Mosaic, Tool.Number })
        {
            var editor = new ViewerEditor(); editor.SetTool(tool);
            editor.OnDown(new PointI(40, 40)); editor.OnMove(new PointI(100, 100)); editor.OnUp(new PointI(150, 110));
            Check(editor.CanUndo, "viewer " + tool); editor.Undo(); Check(!editor.CanUndo, "undo " + tool);
        }
        var textEditor = new ViewerEditor(); textEditor.AddText(new PointI(10, 10), "test");
        Check(textEditor.Annotations.Count == 1, "text annotation");
        var model = new SessionModel(new RectI(0, 0, 1920, 1080)) { AutoTextSelect = false };
        model.OnLeftDown(new PointI(100, 100), 1); model.OnMouseMove(new PointI(500, 400)); model.OnLeftUp(new PointI(500, 400), 1);
        Check(model.Selection == new RectI(100, 100, 400, 300), "capture selection");
        model.SetTool(Tool.Rectangle); model.OnLeftDown(new PointI(150, 150), 1); model.OnMouseMove(new PointI(200, 200)); model.OnLeftUp(new PointI(200, 200), 1);
        Check(model.CanUndo, "capture annotation"); model.Undo(); Check(!model.CanUndo, "capture undo");
        var ocr = OcrService.Recognize(OcrImage.From(Sample()), locateText: true);
        Console.WriteLine("OCR: " + ocr.ToText().Replace('\n', '|'));
        Check(ocr.Lines.Count == 2 && ocr.ToText().Contains("Hello") && ocr.ToText().Contains("Save"), "real OCR text and boxes");
        var translated = TranslationRenderer.Create(OcrImage.From(Sample()), ocr.Lines, new[] { "你好，世界", "保存图片" });
        Save(Render(Sample(), translated), "ocr-translated.png");
        var recognized = OcrService.Recognize(OcrImage.From(Render(Sample(), translated)), locateText: true).ToText();
        Console.WriteLine("Translated OCR: " + recognized.Replace('\n', '|'));
        Check(recognized.Contains("你好") && recognized.Contains("保存"), "rendered translation readable by OCR");
        const int w = 180, h = 180, step = 70;
        var random = new Random(42); var original = new byte[w * (h + step) * 4]; random.NextBytes(original);
        for (int i = 3; i < original.Length; i += 4) original[i] = 255;
        var stitcher = new ScrollStitcher(w, h);
        stitcher.AddFrame(original[..(w * h * 4)]);
        var stitched = stitcher.AddFrame(original[(w * step * 4)..]);
        Check(stitched.Delta == step && stitcher.ToBgra().SequenceEqual(original), "scroll stitching pixel exact");
    }

    private static CaptureSession SyntheticCapture(AppSettings settings)
    {
        var monitor = new MonitorShot
        {
            Handle = IntPtr.Zero, DeviceName = "synthetic", BoundsPx = new RectI(-300, 100, 640, 240),
            WorkAreaPx = new RectI(-300, 100, 640, 240), DpiScale = 1, IsPrimary = true, Image = Sample()
        };
        monitor.InitBuffer();
        var monitors = (MonitorSet)Activator.CreateInstance(typeof(MonitorSet), BindingFlags.Instance | BindingFlags.NonPublic,
            null, new object[] { new List<MonitorShot> { monitor } }, CultureInfo.InvariantCulture)!;
        var session = (CaptureSession)Activator.CreateInstance(typeof(CaptureSession), BindingFlags.Instance | BindingFlags.NonPublic,
            null, new object[] { settings, monitors, false }, CultureInfo.InvariantCulture)!;
        session.Model.OnLeftDown(new PointI(-300, 100), 1);
        session.Model.OnMouseMove(new PointI(340, 340));
        session.Model.OnLeftUp(new PointI(340, 340), 1);
        return session;
    }

    private static void CaptureTranslationTests()
    {
        var session = SyntheticCapture(new AppSettings());
        var model = session.Model;
        var selection = model.Selection;
        var original = OcrImage.From(session.RenderSelection());
        var annotation = TranslationRenderer.Create(original,
            new[] { Line(new Rect(38, 38, 180, 40), "Hello world") }, new[] { "你好，世界" }).At(selection!.Value.Location);
        Check(annotation.BoundsPx == selection, "global negative translation coordinates");
        Check(model.BeginTranslation(), "begin selection translation");
        model.OnLeftDown(new PointI(0, 0), 1); model.OnMouseMove(new PointI(60, 60)); model.OnLeftUp(new PointI(60, 60), 1);
        Check(model.Selection == selection, "selection frozen during request");
        int copies = 0, saves = 0, cancels = 0;
        model.CopyConfirmed += () => copies++; model.SaveRequested += () => saves++;
        model.TranslationCancelRequested += () => cancels++;
        model.OnKey(Key.C, ModifierKeys.Control); model.OnKey(Key.S, ModifierKeys.Control); model.OnKey(Key.Enter);
        Check(copies == 0 && saves == 0, "cannot export incomplete translation");
        model.OnKey(Key.Escape); Check(cancels == 1 && model.Selection == selection, "Esc cancels without deselecting");
        model.FinishTranslation("done", annotation);
        Check(model.State == UIState.Selected && model.Selection == selection && model.CanUndo, "translation keeps screenshot state");
        var expected = Render(Sample(), annotation.At(default));
        var result = session.RenderSelection();
        Check(OcrImage.From(result).Bgra.SequenceEqual(OcrImage.From(expected).Bgra), "selection export equals translated preview");
        Save(result, "capture-translated.png");
        var reloaded = new BitmapImage(new Uri(Path.Combine(Artifacts, "capture-translated.png")));
        Check(OcrImage.From(reloaded).Bgra.SequenceEqual(OcrImage.From(expected).Bgra), "saved PNG contains translated pixels");
        var mosaic = session.GetMosaic(12)!;
        var expectedMosaic = MosaicImageFactory.CreateFrom(OcrImage.From(expected).Bgra, 640, 240, 12);
        Check(OcrImage.From(mosaic).Bgra.SequenceEqual(OcrImage.From(expectedMosaic).Bgra), "mosaic uses translated source");
        model.Undo(); Check(OcrImage.From(session.RenderSelection()).Bgra.SequenceEqual(original.Bgra), "undo restores original screenshot");
        Check(model.BeginTranslation(), "restart translation");
        model.FinishTranslation("cancelled");
        Check(!model.CanUndo && model.Selection == selection, "cancel preserves screenshot");
        session.ExitAll();
        var textModel = new SessionModel(new RectI(0, 0, 640, 240));
        int textRequests = 0;
        textModel.TextLayerRequested += () => textRequests++;
        textModel.OnLeftDown(new PointI(0, 0), 1); textModel.OnMouseMove(new PointI(640, 240)); textModel.OnLeftUp(new PointI(640, 240), 1);
        Check(textModel.TextLayerLoading && textRequests == 1, "automatic OCR pending");
        textModel.BeginTranslation(); textModel.FinishTranslation("done");
        Check(!textModel.TextLayerLoading, "translation invalidates pending OCR loading state");
        textModel.SetTool(Tool.TextSelect);
        Check(textRequests == 2, "text selection can recognize translated image");
    }

    private static void RunCaptureUiHost()
    {
        using var server = new MockApi { DelayMilliseconds = 1500 };
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/WeCapture;component/Theme/Theme.xaml", UriKind.Relative) });
        var session = SyntheticCapture(new AppSettings { Translation = server.Settings() });
        var original = session.Model.Selection;
        var toolbar = new ToolbarControl();
        typeof(CaptureSession).GetMethod("WireToolbar", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(session, new object[] { toolbar });
        var layer = new AnnotationLayer { Width = 640, Height = 240, IsHitTestVisible = false };
        layer.Attach(session, session.Monitors.Monitors[0]);
        var imageHost = new Grid { Width = 640, Height = 240 };
        imageHost.Children.Add(new Image { Source = session.Monitors.Monitors[0].Image });
        imageHost.Children.Add(layer);
        var panel = new StackPanel(); panel.Children.Add(imageHost); panel.Children.Add(toolbar);
        var window = new Window
        {
            Title = "WeCapture Capture Translation UIA Test", Content = panel,
            SizeToContent = SizeToContent.WidthAndHeight, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        session.Model.Changed += () =>
        {
            toolbar.RefreshFrom(session.Model);
            if (!session.Model.IsTranslating && session.Model.Annotations.OfType<TranslationAnnotation>().Any())
            {
                if (session.Model.Selection != original || session.Model.State != UIState.Selected ||
                    (bool)typeof(CaptureSession).GetField("_closing", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)! ||
                    app.Windows.OfType<ImageViewerWindow>().Any())
                    throw new Exception("Translation exited capture or opened a viewer");
                Save(session.RenderSelection(), "capture-uia-result.png");
                File.WriteAllText(Path.Combine(Artifacts, "capture-uia-success.txt"), "Selected; same bounds; no viewer; translated export");
            }
        };
        toolbar.RefreshFrom(session.Model);
        window.Closed += (_, _) => { layer.Detach(); session.ExitAll(); };
        app.Run(window);
    }

    private static void RunUiHost()
    {
        using var server = new MockApi { DelayMilliseconds = 1200 };
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/WeCapture;component/Theme/Theme.xaml", UriKind.Relative) });
        var window = new ImageViewerWindow(Sample(), new AppSettings { Translation = server.Settings() }, "翻译自动化测试")
        { Title = "WeCapture Translation UIA Test", ShowActivated = false };
        window.Closed += (_, _) =>
        {
            var flatten = typeof(ImageViewerWindow).GetMethod("Flatten", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Save((BitmapSource)flatten.Invoke(window, null)!, "uia-result.png");
        };
        app.Run(window);
    }

    private sealed class MockApi : IDisposable
    {
        private readonly HttpListener _listener = new();
        public string BaseUrl { get; }
        public string Mode { get; set; } = "success";
        public int Requests;
        public int DelayMilliseconds;
        public string? LastAuthorization, LastPath;
        public MockApi()
        {
            var tcp = new TcpListener(IPAddress.Loopback, 0); tcp.Start();
            int port = ((IPEndPoint)tcp.LocalEndpoint).Port; tcp.Stop();
            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/"); _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    try { var context = await _listener.GetContextAsync(); _ = Handle(context); }
                    catch (HttpListenerException) { break; }
                    catch (ObjectDisposedException) { break; }
                }
            });
        }
        public TranslationSettings Settings()
        {
            var settings = new TranslationSettings { Provider = "custom" };
            settings.CurrentProfile().BaseUrl = BaseUrl; settings.CurrentProfile().Model = "test-model";
            return settings;
        }
        private async Task Handle(HttpListenerContext context)
        {
            try
            {
                Interlocked.Increment(ref Requests);
                LastAuthorization = context.Request.Headers["Authorization"]; LastPath = context.Request.Url!.AbsolutePath;
                if (Mode == "unauthorized") { context.Response.StatusCode = 401; return; }
                if (Mode == "slow") await Task.Delay(3000);
                else if (DelayMilliseconds > 0) await Task.Delay(DelayMilliseconds);
                using var reader = new StreamReader(context.Request.InputStream);
                using var request = JsonDocument.Parse(await reader.ReadToEndAsync());
                using var payload = JsonDocument.Parse(request.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
                var translations = payload.RootElement.GetProperty("lines").EnumerateArray().Reverse().Select(row => new
                {
                    id = row.GetProperty("id").GetInt32(),
                    text = row.GetProperty("text").GetString()!.Contains("Save", StringComparison.OrdinalIgnoreCase) ? "保存图片" : "你好，世界"
                }).ToArray();
                string body = JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = Mode == "truncated" ? "length" : "stop", message = new { content = JsonSerializer.Serialize(new { translations }) } } } });
                var bytes = Encoding.UTF8.GetBytes(body);
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(bytes);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException) { }
            finally { context.Response.Close(); }
        }
        public void Dispose() => _listener.Close();
    }
}
