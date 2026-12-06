using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

// 图标链的唯一实现（不再依赖 Python/Pillow）：
//   1) 默认模式：用 WebView2 渲染 assets/icon.html 并截图为 PNG（保留透明）。
//      IconRenderer <html> <输出png> [尺寸]
//   2) --assets 模式：由 icon-render.png 导出 app.ico / app-1024.png / app-256.png / splash.png。
//      IconRenderer --assets <assets目录>
internal static class Program
{
    private static int _result = 1;
    private static readonly ManualResetEventSlim Done = new(false);

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 1 && args[0] == "--assets")
            return BuildAssets(args.Length >= 2 ? Path.GetFullPath(args[1]) : "assets");

        if (args.Length < 2) return 2;
        var html = Path.GetFullPath(args[0]);
        var output = Path.GetFullPath(args[1]);
        var size = args.Length >= 3 && int.TryParse(args[2], out var s) ? s : 1024;

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();

        using var form = new Form
        {
            FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-4000, -4000),
            Size = new Size(size, size),
        };
        var web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Transparent };
        form.Controls.Add(web);

        form.Load += async (_, _) =>
        {
            try
            {
                // 受限沙箱里工作区内的 exe 不能往工作区外写：用户数据目录放在工具目录下
                var dataDir = Path.Combine(AppContext.BaseDirectory, "webview2");
                Directory.CreateDirectory(dataDir);
                var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
                await web.EnsureCoreWebView2Async(env);
                web.CoreWebView2.NavigationCompleted += async (_, e) =>
                {
                    try
                    {
                        if (!e.IsSuccess) throw new InvalidOperationException("navigation failed");
                        await Task.Delay(400);
                        await using var ms = new MemoryStream();
                        await web.CoreWebView2.CapturePreviewAsync(
                            CoreWebView2CapturePreviewImageFormat.Png, ms);
                        File.WriteAllBytes(output, ms.ToArray());
                        _result = 0;
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine(ex);
                    }
                    finally
                    {
                        Done.Set();
                        form.Close();
                    }
                };
                web.CoreWebView2.Navigate(new Uri(html).AbsoluteUri);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                Done.Set();
                form.Close();
            }
        };

        var timer = new System.Windows.Forms.Timer { Interval = 40000 };
        timer.Tick += (_, _) => { Console.Error.WriteLine("render timeout"); form.Close(); };
        timer.Start();

        Application.Run(form);
        timer.Stop();
        return _result;
    }

    // ---- 资产导出（原 csharp/tools/make_assets.py 的等价实现） ----

    private static int BuildAssets(string dir)
    {
        var srcPath = Path.Combine(dir, "icon-render.png");
        if (!File.Exists(srcPath))
        {
            Console.Error.WriteLine($"缺少 {srcPath}，请先运行渲染模式（build_icon.ps1 会自动完成）");
            return 3;
        }

        using var src = new Bitmap(srcPath);
        src.Save(Path.Combine(dir, "app-1024.png"), ImageFormat.Png);

        using (var small = Resize(src, 256))
            small.Save(Path.Combine(dir, "app-256.png"), ImageFormat.Png);

        WriteIco(src, Path.Combine(dir, "app.ico"), new[] { 16, 24, 32, 48, 64, 128, 256 });
        DrawSplash(src, Path.Combine(dir, "splash.png"));

        Console.WriteLine($"assets 已重新生成：{dir}");
        return 0;
    }

    /// <summary>逐级减半再落到目标尺寸，避免一次大比例缩小导致的模糊。</summary>
    private static Bitmap Resize(Bitmap src, int target)
    {
        var steps = new List<int>();
        var size = src.Width;
        while (size / 2 >= target)
        {
            size /= 2;
            steps.Add(size);
        }
        if (size != target) steps.Add(target);

        Bitmap current = src;
        foreach (var step in steps)
        {
            var next = ScaleOnce(current, step);
            if (!ReferenceEquals(current, src)) current.Dispose();
            current = next;
        }
        return current;
    }

    private static Bitmap ScaleOnce(Bitmap src, int side)
    {
        var dst = new Bitmap(side, side, PixelFormat.Format32bppArgb);
        dst.SetResolution(96f, 96f);
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.DrawImage(src, new Rectangle(0, 0, side, side));
        return dst;
    }

    /// <summary>手写 ICO 容器：每个尺寸存一张 PNG（Vista+ 原生支持，体积也最小）。</summary>
    private static void WriteIco(Bitmap src, string path, int[] sizes)
    {
        var payloads = new List<(int Size, byte[] Png)>();
        foreach (var side in sizes)
        {
            using var bmp = side == src.Width ? new Bitmap(src) : Resize(src, side);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            payloads.Add((side, ms.ToArray()));
        }

        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write((ushort)0);              // reserved
        bw.Write((ushort)1);              // type = icon
        bw.Write((ushort)payloads.Count);

        var offset = 6 + 16 * payloads.Count;
        foreach (var (side, png) in payloads)
        {
            // 256 尺寸在 ICO 目录项里用 0 表示
            bw.Write((byte)(side >= 256 ? 0 : side));
            bw.Write((byte)(side >= 256 ? 0 : side));
            bw.Write((byte)0);            // 调色板色数
            bw.Write((byte)0);            // reserved
            bw.Write((ushort)1);          // color planes
            bw.Write((ushort)32);         // bits per pixel
            bw.Write((uint)png.Length);
            bw.Write((uint)offset);
            offset += png.Length;
        }

        foreach (var (_, png) in payloads) bw.Write(png);
    }

    /// <summary>安装引导图：浅色底 + 图标 + 标题 + 品牌蓝底边（与 UI 同风格）。</summary>
    private static void DrawSplash(Bitmap src, string path)
    {
        const int width = 920, height = 240, iconSide = 168;
        using var img = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(img))
        {
            g.Clear(Color.FromArgb(245, 245, 247));
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;

            using (var icon = Resize(src, iconSide))
                g.DrawImage(icon, new Rectangle(44, (height - iconSide) / 2, iconSide, iconSide));

            using var bold = new Font("Microsoft YaHei UI", 46f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var sub = new Font("Microsoft YaHei UI", 24f, FontStyle.Regular, GraphicsUnit.Pixel);
            using var titleBrush = new SolidBrush(Color.FromArgb(29, 29, 31));
            using var subBrush = new SolidBrush(Color.FromArgb(95, 95, 102));
            g.DrawString("CampusNetAuth", bold, titleBrush, 244f, 52f);
            g.DrawString("校园网无感认证 · 安装", sub, subBrush, 246f, 128f);

            using var accent = new SolidBrush(Color.FromArgb(0, 122, 255));
            g.FillRectangle(accent, 0, height - 6, width, 6);
        }
        img.Save(path, ImageFormat.Png);
    }
}
