using System.IO;
using Microsoft.ML.OnnxRuntime;
using WeCapture.Core;

namespace WeCapture.Ocr;

/// <summary>
/// PP-OCRv6 small 的 ONNX Runtime 会话管理（det / rec 各一，按需加载、进程内复用、空闲卸载）。
/// 模型随程序分发在 Models\ 目录；字典优先从 rec 模型的 metadata 读取，保证与权重严格同源。
///
/// 两个会话常驻约 43MB。对一个一天可能只识别几次的托盘程序，让它一直挂着不划算，
/// 所以空闲超过 <see cref="IdleUnload"/> 就卸掉，下次用时再加载（实测约 150ms，且在后台）。
///
/// 卸载必须绝对不能碰到正在推理的会话——识别跑在后台线程，而且可能有多个并发。
/// 因此对外只通过 <see cref="Acquire"/> 取用：租约期内会话保证有效，
/// 计时器只在租约数归零且确实闲置够久时才卸载。
/// </summary>
internal static class OnnxModels
{
    public const string DetFileName = "PP-OCRv6_det_small.onnx";
    public const string RecFileName = "PP-OCRv6_rec_small.onnx";
    public const string DictFileName = "ppocrv6_dict.txt";

    /// <summary>空闲多久后卸载模型（可调，测试里会调小）。</summary>
    public static TimeSpan IdleUnload { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>空闲检查周期：取 IdleUnload 的一半，上限 1 分钟。</summary>
    private static TimeSpan IdleCheck
    {
        get
        {
            var half = TimeSpan.FromMilliseconds(IdleUnload.TotalMilliseconds / 2);
            return half < TimeSpan.FromMinutes(1) ? half : TimeSpan.FromMinutes(1);
        }
    }

    private static readonly object Gate = new();
    private static InferenceSession? _det;
    private static InferenceSession? _rec;
    private static string[]? _charset;
    private static int _leases;
    private static long _idleSinceTicks;
    private static System.Threading.Timer? _idleTimer;

    /// <summary>
    /// 取一份租约：确保 det/rec/字符表已加载，且在租约释放前不会被卸载。
    /// 所有识别入口都必须包在租约里。
    /// </summary>
    public static Lease Acquire()
    {
        lock (Gate)
        {
            _det ??= Create(DetFileName);
            _rec ??= Create(RecFileName);
            // 字符表来自 rec 的 metadata，读一次就缓存住，卸载模型时不跟着丢——
            // 它只有几百 KB，留着能让重新加载后立刻可用
            _charset ??= LoadCharset(_rec);
            _leases++;
            _idleTimer ??= new System.Threading.Timer(OnIdleTick, null, IdleCheck, IdleCheck);
            return new Lease();
        }
    }

    private static void ReleaseLease()
    {
        lock (Gate)
        {
            if (_leases > 0) _leases--;
            if (_leases == 0) _idleSinceTicks = Environment.TickCount64;
        }
    }

    private static void OnIdleTick(object? _)
    {
        lock (Gate)
        {
            if (_leases > 0) return;                       // 正在识别
            if (_det == null && _rec == null)              // 已经卸过了，停掉计时器
            {
                _idleTimer?.Dispose();
                _idleTimer = null;
                return;
            }
            if (Environment.TickCount64 - _idleSinceTicks < IdleUnload.TotalMilliseconds) return;
            UnloadLocked();
        }
    }

    private static void UnloadLocked()
    {
        _det?.Dispose();
        _rec?.Dispose();
        _det = null;
        _rec = null;
        _idleTimer?.Dispose();
        _idleTimer = null;
        TraceLog.Log("OCR models unloaded (idle)");
    }

    /// <summary>租约。释放前 <see cref="Det"/>/<see cref="Rec"/> 保证有效。</summary>
    public sealed class Lease : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            if (_released) return;
            _released = true;
            ReleaseLease();
        }
    }

    /// <summary>仅在持有租约时访问。</summary>
    public static InferenceSession Det =>
        _det ?? throw new InvalidOperationException("OCR 会话未加载：必须在 OnnxModels.Acquire() 的租约内使用");

    /// <summary>仅在持有租约时访问。</summary>
    public static InferenceSession Rec =>
        _rec ?? throw new InvalidOperationException("OCR 会话未加载：必须在 OnnxModels.Acquire() 的租约内使用");

    /// <summary>CTC 字符表：索引 0 为 blank，末位为空格（与模型输出类别数一致）。</summary>
    public static string[] Characters =>
        _charset ?? throw new InvalidOperationException("OCR 字符表未加载：必须在 OnnxModels.Acquire() 的租约内使用");

    public static string ModelDir => Path.Combine(AppContext.BaseDirectory, "Models");

    private static InferenceSession Create(string fileName)
    {
        string path = Path.Combine(ModelDir, fileName);
        if (!File.Exists(path))
            throw new FileNotFoundException($"缺少 OCR 模型文件：{path}", path);

        var opts = new SessionOptions
        {
            // 截图区域通常不大，线程开太多反而被调度开销吃掉
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            InterOpNumThreads = 1,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
        };

        // 关掉 CPU 竞技场分配器（BFC arena）——这是本程序内存占用的头号来源。
        // 竞技场按 16/32/64/128/256/512MB 翻倍向系统要大块，且只借不还：
        // 进程活着就一直占着峰值。识别一张 2400x896 的截图峰值就是几百 MB，
        // rec 的输出张量更是 batch × steps × 18710 类，一批能到 228MB。
        // 本程序常驻托盘、每次截图都自动识别一次，于是占用只涨不落。
        // 实测（三轮 det+rec 后强制完整 GC 仍保留的私有内存）：
        //     竞技场开 → 2196MB      竞技场关 → 61MB
        // 代价只有分配本身：典型检测慢约 5%，识别批几乎无差别。
        // 对一个每次只跑几百毫秒的功能，这个交换毫无疑问是划算的。
        opts.EnableCpuMemArena = false;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var session = new InferenceSession(path, opts);
        TraceLog.Log($"OCR model loaded {fileName} in {sw.ElapsedMilliseconds}ms");
        return session;
    }

    /// <summary>
    /// 组装 CTC 字符表：blank + 字典 + 空格。
    /// 字典来源优先级：rec 模型内嵌 metadata["character"] &gt; Models\ppocrv6_dict.txt。
    /// </summary>
    private static string[] LoadCharset(InferenceSession rec)
    {
        string[]? dict = null;

        try
        {
            if (rec.ModelMetadata.CustomMetadataMap.TryGetValue("character", out var embedded) &&
                !string.IsNullOrEmpty(embedded))
            {
                dict = embedded.Split('\n');
                // 末尾换行会带出一个空项，但字典中间的空项是有效字符，只能裁掉尾部
                if (dict.Length > 0 && dict[^1].Length == 0)
                    dict = dict[..^1];
                for (int i = 0; i < dict.Length; i++)
                    dict[i] = dict[i].TrimEnd('\r');
                TraceLog.Log($"OCR charset from model metadata: {dict.Length}");
            }
        }
        catch (Exception ex)
        {
            TraceLog.Log($"OCR charset metadata read failed: {ex.Message}");
        }

        if (dict == null)
        {
            string path = Path.Combine(ModelDir, DictFileName);
            dict = File.ReadAllLines(path, System.Text.Encoding.UTF8);
            TraceLog.Log($"OCR charset from file: {dict.Length}");
        }

        // PaddleOCR 约定：0 号为 CTC blank，use_space_char 时末尾追加空格
        var chars = new string[dict.Length + 2];
        chars[0] = "";
        Array.Copy(dict, 0, chars, 1, dict.Length);
        chars[^1] = " ";
        return chars;
    }

    /// <summary>提前在后台加载模型，避免首次识别时的秒级停顿。</summary>
    public static void Warmup()
    {
        try
        {
            using var lease = Acquire();
        }
        catch (Exception ex)
        {
            TraceLog.Log($"OCR warmup failed: {ex.Message}");
        }
    }
}
