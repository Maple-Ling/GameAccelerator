using System.Drawing;
using System.Drawing.Drawing2D;

namespace GameAccelerator;

/// <summary>
/// 用纯 GDI+ 画国家/地区旗帜（矢量，不依赖 emoji 字体）。
///
/// 为什么不用 emoji：旗帜 emoji 是两个区域指示符合成的，Windows 的 GDI 文本渲染
/// 在 ListView 行高（23px）下会把 16×16 的旗帜图案插值成一团灰白，肉眼就是“看不见”。
/// 实测换成 Segoe UI Emoji 字体、调 TextRenderingHint 都无效 —— 限制来自物理尺寸。
/// 矢量绘制则在任何尺寸下都清晰，且完全离线、不依赖系统装了哪些字体。
///
/// 未收录的地区返回 null，调用方回退到“只显示中文名”。
/// </summary>
public static class RegionFlags
{
    /// <summary>旗帜宽高比（大多数国旗是 3:2 或 2:1，这里取折中）</summary>
    private const float Aspect = 1.45f;

    private static readonly Dictionary<string, Bitmap> _cache = new();
    private static readonly object _lock = new();

    /// <summary>取指定尺寸的旗帜位图（按 region+size 缓存；未知地区返回 null）</summary>
    public static Bitmap? Get(string? region, int width = 20, int height = 14)
    {
        var code = (region ?? "").Trim().ToUpperInvariant();
        if (code.Length == 0) return null;

        var key = $"{code}_{width}x{height}";
        lock (_lock)
        {
            if (_cache.TryGetValue(key, out var cached)) return cached;
            var bmp = Draw(code, width, height);
            if (bmp != null) _cache[key] = bmp;
            return bmp;
        }
    }

    /// <summary>有没有这个地区的矢量旗帜</summary>
    public static bool Has(string? region)
    {
        var code = (region ?? "").Trim().ToUpperInvariant();
        return code.Length == 2 && code != "?" && KnownFlags.Contains(code);
    }

    private static readonly HashSet<string> KnownFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "HK", "MO", "TW", "CN", "JP", "KR", "SG", "MY", "TH", "VN", "PH", "ID", "IN", "AE",
        "US", "CA", "MX", "BR", "AR", "CL",
        "DE", "UK", "GB", "FR", "NL", "SE", "NO", "FI", "DK", "IT", "ES", "PT", "CH", "AT",
        "IE", "BE", "PL", "CZ", "HU", "RO", "RU", "UA", "TR", "MA", "EG", "ZA",
        "AU", "NZ", "KZ", "IL", "SA",
    };

    private static Bitmap? Draw(string code, int w, int h)
    {
        if (!KnownFlags.Contains(code)) return null;
        var bmp = new Bitmap(w, h);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        var rect = new RectangleF(0, 0, w, h);
        // 圆角裁剪 + 细边框：小尺寸下更像“图标”而不是色块
        using (var path = RoundedRect(rect, 2f))
        {
            g.SetClip(path);
            Paint(g, code, rect);
            g.ResetClip();
            using var pen = new Pen(Color.FromArgb(70, 0, 0, 0), 1f);
            g.DrawPath(pen, path);
        }
        return bmp;
    }

    /// <summary>按地区绘制旗帜图案</summary>
    private static void Paint(Graphics g, string code, RectangleF r)
    {
        float w = r.Width, h = r.Height;
        switch (code)
        {
            // ---- 单色 + 图案 ----
            case "HK":
                g.Clear(Color.FromArgb(222, 32, 41));
                Star(g, w * 0.5f, h * 0.5f, h * 0.26f, Color.White);
                break;
            case "MO":
                g.Clear(Color.FromArgb(0, 120, 80));
                Star(g, w * 0.5f, h * 0.5f, h * 0.22f, Color.FromArgb(255, 255, 220));
                break;
            case "TW":
                g.Clear(Color.FromArgb(0, 60, 150));
                g.FillRectangle(new SolidBrush(Color.FromArgb(230, 30, 45)), 0, 0, w * 0.55f, h * 0.52f);
                Sun(g, w * 0.275f, h * 0.26f, h * 0.17f, Color.White);
                break;
            case "CN":
                g.Clear(Color.FromArgb(222, 32, 41));
                Star(g, w * 0.20f, h * 0.30f, h * 0.20f, Color.FromArgb(255, 220, 60));
                Star(g, w * 0.40f, h * 0.14f, h * 0.07f, Color.FromArgb(255, 220, 60));
                Star(g, w * 0.44f, h * 0.32f, h * 0.07f, Color.FromArgb(255, 220, 60));
                Star(g, w * 0.42f, h * 0.52f, h * 0.07f, Color.FromArgb(255, 220, 60));
                Star(g, w * 0.36f, h * 0.68f, h * 0.07f, Color.FromArgb(255, 220, 60));
                break;
            case "JP":
                g.Clear(Color.White);
                g.FillEllipse(new SolidBrush(Color.FromArgb(190, 20, 40)), w * 0.5f - h * 0.30f, h * 0.5f - h * 0.30f, h * 0.60f, h * 0.60f);
                break;
            case "KR":
                g.Clear(Color.White);
                g.FillEllipse(new SolidBrush(Color.FromArgb(200, 30, 50)), w * 0.5f - h * 0.24f, h * 0.5f - h * 0.24f, h * 0.48f, h * 0.48f);
                g.FillEllipse(new SolidBrush(Color.FromArgb(20, 60, 150)), w * 0.5f - h * 0.24f, h * 0.5f - h * 0.12f, h * 0.48f, h * 0.24f);
                break;
            case "SG":
                g.Clear(Color.FromArgb(220, 40, 50));
                g.FillRectangle(Brushes.White, 0, 0, w, h * 0.5f);
                g.FillEllipse(new SolidBrush(Color.FromArgb(220, 40, 50)), w * 0.12f, h * 0.08f, h * 0.30f, h * 0.30f);
                g.FillEllipse(Brushes.White, w * 0.18f, h * 0.08f, h * 0.30f, h * 0.30f);
                break;
            case "MY":
                Stripes(g, r, 7, Color.FromArgb(200, 30, 45), Color.White);
                g.FillRectangle(new SolidBrush(Color.FromArgb(0, 60, 140)), 0, 0, w * 0.55f, h * 0.52f);
                Star(g, w * 0.28f, h * 0.26f, h * 0.16f, Color.FromArgb(255, 210, 60));
                break;
            case "TH":
                Stripes(g, r, 5, Color.FromArgb(190, 30, 45), Color.White);
                g.FillRectangle(new SolidBrush(Color.FromArgb(20, 60, 140)), 0, h * 0.30f, w, h * 0.40f);
                break;
            case "VN":
                g.Clear(Color.FromArgb(210, 30, 40));
                Star(g, w * 0.5f, h * 0.5f, h * 0.28f, Color.FromArgb(255, 220, 60));
                break;
            case "PH":
                g.FillRectangle(new SolidBrush(Color.FromArgb(0, 60, 150)), 0, 0, w, h * 0.5f);
                g.FillRectangle(new SolidBrush(Color.FromArgb(200, 30, 45)), 0, h * 0.5f, w, h * 0.5f);
                g.FillPolygon(Brushes.White, new[]
                {
                    new PointF(0, 0), new PointF(w * 0.42f, h * 0.5f), new PointF(0, h)
                });
                break;
            case "ID":
                g.FillRectangle(new SolidBrush(Color.FromArgb(210, 30, 40)), 0, 0, w, h * 0.5f);
                g.FillRectangle(Brushes.White, 0, h * 0.5f, w, h * 0.5f);
                break;
            case "IN":
                g.FillRectangle(new SolidBrush(Color.FromArgb(255, 153, 51)), 0, 0, w, h / 3f);
                g.FillRectangle(Brushes.White, 0, h / 3f, w, h / 3f);
                g.FillRectangle(new SolidBrush(Color.FromArgb(19, 136, 8)), 0, h * 2 / 3f, w, h / 3f);
                g.DrawEllipse(new Pen(Color.FromArgb(0, 0, 128), Math.Max(1f, h / 12f)), w * 0.5f - h / 6f, h * 0.5f - h / 6f, h / 3f, h / 3f);
                break;
            case "AE":
                g.FillRectangle(new SolidBrush(Color.FromArgb(0, 115, 60)), 0, 0, w, h / 3f);
                g.FillRectangle(Brushes.White, 0, h / 3f, w, h / 3f);
                g.FillRectangle(Brushes.Black, 0, h * 2 / 3f, w, h / 3f);
                g.FillRectangle(new SolidBrush(Color.FromArgb(200, 30, 45)), 0, 0, w * 0.28f, h);
                break;
            case "US":
                Stripes(g, r, 13, Color.FromArgb(180, 30, 45), Color.White);
                g.FillRectangle(new SolidBrush(Color.FromArgb(0, 40, 100)), 0, 0, w * 0.42f, h * 0.54f);
                break;
            case "CA":
                g.Clear(Color.White);
                g.FillRectangle(new SolidBrush(Color.FromArgb(210, 30, 45)), 0, 0, w * 0.25f, h);
                g.FillRectangle(new SolidBrush(Color.FromArgb(210, 30, 45)), w * 0.75f, 0, w * 0.25f, h);
                Leaf(g, w * 0.5f, h * 0.5f, h * 0.34f, Color.FromArgb(210, 30, 45));
                break;
            case "MX":
                g.FillRectangle(new SolidBrush(Color.FromArgb(0, 100, 60)), 0, 0, w / 3f, h);
                g.FillRectangle(Brushes.White, w / 3f, 0, w / 3f, h);
                g.FillRectangle(new SolidBrush(Color.FromArgb(200, 30, 45)), w * 2 / 3f, 0, w / 3f, h);
                break;
            case "BR":
                g.Clear(Color.FromArgb(0, 150, 70));
                g.FillPolygon(new SolidBrush(Color.FromArgb(255, 210, 60)), new[]
                {
                    new PointF(w * 0.5f, h * 0.12f), new PointF(w * 0.92f, h * 0.5f),
                    new PointF(w * 0.5f, h * 0.88f), new PointF(w * 0.08f, h * 0.5f)
                });
                g.FillEllipse(new SolidBrush(Color.FromArgb(0, 60, 150)), w * 0.5f - h * 0.20f, h * 0.5f - h * 0.20f, h * 0.40f, h * 0.40f);
                break;
            case "AR":
                g.FillRectangle(new SolidBrush(Color.FromArgb(110, 170, 220)), 0, 0, w, h / 3f);
                g.FillRectangle(Brushes.White, 0, h / 3f, w, h / 3f);
                g.FillRectangle(new SolidBrush(Color.FromArgb(110, 170, 220)), 0, h * 2 / 3f, w, h / 3f);
                g.FillEllipse(new SolidBrush(Color.FromArgb(240, 190, 60)), w * 0.5f - h / 9f, h * 0.5f - h / 9f, h / 4.5f, h / 4.5f);
                break;
            case "CL":
                g.FillRectangle(Brushes.White, 0, 0, w, h * 0.5f);
                g.FillRectangle(new SolidBrush(Color.FromArgb(200, 30, 45)), 0, h * 0.5f, w, h * 0.5f);
                g.FillRectangle(new SolidBrush(Color.FromArgb(0, 60, 140)), 0, 0, w * 0.35f, h * 0.5f);
                Star(g, w * 0.175f, h * 0.25f, h * 0.15f, Color.White);
                break;

            // ---- 横三色 ----
            case "DE":
                HorzTri(g, r, Color.Black, Color.FromArgb(200, 30, 40), Color.FromArgb(255, 200, 40));
                break;
            case "NL":
                HorzTri(g, r, Color.FromArgb(200, 30, 45), Color.White, Color.FromArgb(0, 70, 150));
                break;
            case "RU":
                HorzTri(g, r, Color.White, Color.FromArgb(0, 60, 150), Color.FromArgb(200, 30, 45));
                break;
            case "AT":
                HorzTri(g, r, Color.FromArgb(200, 30, 45), Color.White, Color.FromArgb(200, 30, 45));
                break;
            case "HU":
                HorzTri(g, r, Color.FromArgb(200, 40, 50), Color.White, Color.FromArgb(30, 130, 70));
                break;
            case "BG":
                HorzTri(g, r, Color.White, Color.FromArgb(0, 120, 70), Color.FromArgb(200, 40, 50));
                break;
            case "EG":
                HorzTri(g, r, Color.FromArgb(200, 30, 45), Color.White, Color.Black);
                break;
            case "SA":
                g.Clear(Color.FromArgb(0, 130, 70));
                g.FillRectangle(Brushes.White, w * 0.18f, h * 0.55f, w * 0.64f, h * 0.08f);
                break;

            // ---- 竖三色 ----
            case "FR":
                VertTri(g, r, Color.FromArgb(0, 50, 150), Color.White, Color.FromArgb(210, 30, 45));
                break;
            case "IT":
                VertTri(g, r, Color.FromArgb(0, 140, 70), Color.White, Color.FromArgb(200, 30, 45));
                break;
            case "IE":
                VertTri(g, r, Color.FromArgb(0, 150, 80), Color.White, Color.FromArgb(255, 150, 40));
                break;
            case "BE":
                VertTri(g, r, Color.Black, Color.FromArgb(255, 200, 40), Color.FromArgb(200, 30, 45));
                break;
            case "RO":
                VertTri(g, r, Color.FromArgb(0, 60, 150), Color.FromArgb(255, 210, 40), Color.FromArgb(200, 30, 45));
                break;

            // ---- 北欧十字 ----
            case "SE":
                Nordic(g, r, Color.FromArgb(0, 90, 170), Color.FromArgb(255, 200, 40));
                break;
            case "NO":
                Nordic(g, r, Color.FromArgb(200, 30, 45), Color.White, Color.FromArgb(0, 50, 140));
                break;
            case "FI":
                Nordic(g, r, Color.White, Color.FromArgb(0, 90, 170));
                break;
            case "DK":
                Nordic(g, r, Color.FromArgb(200, 30, 45), Color.White);
                break;
            case "CH":
                g.Clear(Color.FromArgb(210, 30, 45));
                g.FillRectangle(Brushes.White, w * 0.40f, h * 0.20f, w * 0.20f, h * 0.60f);
                g.FillRectangle(Brushes.White, w * 0.25f, h * 0.38f, w * 0.50f, h * 0.24f);
                break;

            // ---- 十字系 ----
            case "UK":
            case "GB":
                UnionJack(g, r);
                break;
            case "AU":
                g.Clear(Color.FromArgb(0, 50, 130));
                UnionJack(g, new RectangleF(0, 0, w * 0.45f, h * 0.55f), small: true);
                Star(g, w * 0.72f, h * 0.62f, h * 0.16f, Color.White);
                Star(g, w * 0.80f, h * 0.30f, h * 0.07f, Color.White);
                Star(g, w * 0.60f, h * 0.28f, h * 0.07f, Color.White);
                break;
            case "NZ":
                g.Clear(Color.FromArgb(0, 50, 130));
                UnionJack(g, new RectangleF(0, 0, w * 0.45f, h * 0.55f), small: true);
                Star(g, w * 0.74f, h * 0.55f, h * 0.14f, Color.FromArgb(220, 30, 45));
                break;

            // ---- 其他 ----
            case "PL":
                g.FillRectangle(Brushes.White, 0, 0, w, h * 0.5f);
                g.FillRectangle(new SolidBrush(Color.FromArgb(210, 30, 45)), 0, h * 0.5f, w, h * 0.5f);
                break;
            case "CZ":
                g.FillRectangle(Brushes.White, 0, 0, w, h * 0.5f);
                g.FillRectangle(new SolidBrush(Color.FromArgb(200, 30, 45)), 0, h * 0.5f, w, h * 0.5f);
                g.FillPolygon(new SolidBrush(Color.FromArgb(0, 60, 140)), new[]
                {
                    new PointF(0, 0), new PointF(w * 0.45f, h * 0.5f), new PointF(0, h)
                });
                break;
            case "ES":
                g.FillRectangle(new SolidBrush(Color.FromArgb(200, 30, 45)), 0, 0, w, h * 0.25f);
                g.FillRectangle(new SolidBrush(Color.FromArgb(255, 200, 40)), 0, h * 0.25f, w, h * 0.5f);
                g.FillRectangle(new SolidBrush(Color.FromArgb(200, 30, 45)), 0, h * 0.75f, w, h * 0.25f);
                break;
            case "PT":
                g.FillRectangle(new SolidBrush(Color.FromArgb(0, 130, 70)), 0, 0, w * 0.40f, h);
                g.FillRectangle(new SolidBrush(Color.FromArgb(200, 30, 45)), w * 0.40f, 0, w * 0.60f, h);
                g.FillEllipse(new SolidBrush(Color.FromArgb(255, 200, 40)), w * 0.40f - h * 0.16f, h * 0.5f - h * 0.16f, h * 0.32f, h * 0.32f);
                break;
            case "TR":
                g.Clear(Color.FromArgb(210, 30, 45));
                g.FillEllipse(Brushes.White, w * 0.28f, h * 0.28f, h * 0.44f, h * 0.44f);
                g.FillEllipse(new SolidBrush(Color.FromArgb(210, 30, 45)), w * 0.36f, h * 0.31f, h * 0.38f, h * 0.38f);
                Star(g, w * 0.62f, h * 0.50f, h * 0.14f, Color.White);
                break;
            case "MA":
                g.Clear(Color.FromArgb(190, 30, 45));
                Star(g, w * 0.5f, h * 0.5f, h * 0.26f, Color.FromArgb(20, 110, 60), outline: true);
                break;
            case "ZA":
                g.FillRectangle(new SolidBrush(Color.FromArgb(0, 120, 70)), 0, 0, w, h * 0.5f);
                g.FillRectangle(new SolidBrush(Color.FromArgb(200, 30, 45)), 0, h * 0.5f, w, h * 0.5f);
                g.FillPolygon(new SolidBrush(Color.FromArgb(255, 200, 40)), new[]
                {
                    new PointF(0, 0), new PointF(w * 0.38f, h * 0.5f), new PointF(0, h)
                });
                g.FillPolygon(Brushes.Black, new[]
                {
                    new PointF(0, h * 0.18f), new PointF(w * 0.30f, h * 0.5f), new PointF(0, h * 0.82f)
                });
                break;
            case "KZ":
                g.Clear(Color.FromArgb(60, 170, 210));
                g.FillEllipse(new SolidBrush(Color.FromArgb(255, 200, 40)), w * 0.5f - h * 0.16f, h * 0.5f - h * 0.16f, h * 0.32f, h * 0.32f);
                break;
            case "IL":
                g.FillRectangle(Brushes.White, 0, 0, w, h);
                g.FillRectangle(new SolidBrush(Color.FromArgb(0, 70, 160)), 0, h * 0.12f, w, h * 0.12f);
                g.FillRectangle(new SolidBrush(Color.FromArgb(0, 70, 160)), 0, h * 0.76f, w, h * 0.12f);
                g.FillPolygon(new SolidBrush(Color.FromArgb(0, 70, 160)), new[]
                {
                    new PointF(w * 0.5f, h * 0.34f), new PointF(w * 0.40f, h * 0.62f), new PointF(w * 0.60f, h * 0.62f)
                });
                break;
            case "UA":
                g.FillRectangle(new SolidBrush(Color.FromArgb(0, 90, 170)), 0, 0, w, h * 0.5f);
                g.FillRectangle(new SolidBrush(Color.FromArgb(255, 210, 40)), 0, h * 0.5f, w, h * 0.5f);
                break;
            default:
                g.Clear(Color.FromArgb(150, 150, 150));
                break;
        }
    }

    // ================= 绘制辅助 =================

    private static void HorzTri(Graphics g, RectangleF r, Color a, Color b, Color c)
    {
        float h3 = r.Height / 3f;
        g.FillRectangle(new SolidBrush(a), 0, 0, r.Width, h3 + 0.5f);
        g.FillRectangle(new SolidBrush(b), 0, h3, r.Width, h3 + 0.5f);
        g.FillRectangle(new SolidBrush(c), 0, h3 * 2, r.Width, h3 + 0.5f);
    }

    private static void VertTri(Graphics g, RectangleF r, Color a, Color b, Color c)
    {
        float w3 = r.Width / 3f;
        g.FillRectangle(new SolidBrush(a), 0, 0, w3 + 0.5f, r.Height);
        g.FillRectangle(new SolidBrush(b), w3, 0, w3 + 0.5f, r.Height);
        g.FillRectangle(new SolidBrush(c), w3 * 2, 0, w3 + 0.5f, r.Height);
    }

    private static void Stripes(Graphics g, RectangleF r, int count, Color a, Color b)
    {
        float sh = r.Height / count;
        for (int i = 0; i < count; i++)
            g.FillRectangle(new SolidBrush(i % 2 == 0 ? a : b), 0, i * sh, r.Width, sh + 0.5f);
    }

    /// <summary>北欧十字：竖条偏左</summary>
    private static void Nordic(Graphics g, RectangleF r, Color bg, Color cross, Color? inner = null)
    {
        g.Clear(bg);
        float cw = r.Height * 0.22f;
        float cx = r.Width * 0.36f;
        g.FillRectangle(new SolidBrush(cross), cx - cw / 2, 0, cw, r.Height);
        g.FillRectangle(new SolidBrush(cross), 0, r.Height / 2 - cw / 2, r.Width, cw);
        if (inner != null)
        {
            float iw = cw * 0.45f;
            g.FillRectangle(new SolidBrush(inner.Value), cx - iw / 2, 0, iw, r.Height);
            g.FillRectangle(new SolidBrush(inner.Value), 0, r.Height / 2 - iw / 2, r.Width, iw);
        }
    }

    private static void UnionJack(Graphics g, RectangleF r, bool small = false)
    {
        float w = r.Width, h = r.Height;
        float x0 = r.X, y0 = r.Y;
        g.FillRectangle(new SolidBrush(Color.FromArgb(0, 50, 130)), x0, y0, w, h);
        float t = small ? h * 0.16f : h * 0.20f;   // 白/红斜条粗
        using var whitePen = new Pen(Color.White, t);
        using var redPen = new Pen(Color.FromArgb(200, 30, 45), t * 0.45f);
        g.DrawLine(whitePen, x0, y0, x0 + w, y0 + h);
        g.DrawLine(whitePen, x0 + w, y0, x0, y0 + h);
        g.DrawLine(redPen, x0, y0, x0 + w, y0 + h);
        g.DrawLine(redPen, x0 + w, y0, x0, y0 + h);
        // 正十字
        float cw = small ? h * 0.22f : h * 0.28f;
        g.FillRectangle(Brushes.White, x0, y0 + h / 2 - cw / 2, w, cw);
        g.FillRectangle(Brushes.White, x0 + w / 2 - cw / 2, y0, cw, h);
        g.FillRectangle(new SolidBrush(Color.FromArgb(200, 30, 45)), x0, y0 + h / 2 - cw * 0.28f, w, cw * 0.56f);
        g.FillRectangle(new SolidBrush(Color.FromArgb(200, 30, 45)), x0 + w / 2 - cw * 0.28f, y0, cw * 0.56f, h);
    }

    /// <summary>五角星</summary>
    private static void Star(Graphics g, float cx, float cy, float radius, Color color, bool outline = false)
    {
        var pts = new PointF[10];
        for (int i = 0; i < 10; i++)
        {
            double ang = -Math.PI / 2 + i * Math.PI / 5;
            float rr = (i % 2 == 0) ? radius : radius * 0.42f;
            pts[i] = new PointF(cx + (float)Math.Cos(ang) * rr, cy + (float)Math.Sin(ang) * rr);
        }
        if (outline)
            g.DrawPolygon(new Pen(color, Math.Max(1f, radius * 0.22f)), pts);
        else
            g.FillPolygon(new SolidBrush(color), pts);
    }

    /// <summary>简化太阳（台/韩用不到细节，画成多角圆盘）</summary>
    private static void Sun(Graphics g, float cx, float cy, float radius, Color color)
    {
        using var brush = new SolidBrush(color);
        g.FillEllipse(brush, cx - radius * 0.55f, cy - radius * 0.55f, radius * 1.1f, radius * 1.1f);
        using var pen = new Pen(color, Math.Max(1f, radius * 0.18f));
        for (int i = 0; i < 12; i++)
        {
            double a = i * Math.PI / 6;
            g.DrawLine(pen, cx + (float)Math.Cos(a) * radius * 0.75f, cy + (float)Math.Sin(a) * radius * 0.75f,
                            cx + (float)Math.Cos(a) * radius * 1.05f, cy + (float)Math.Sin(a) * radius * 1.05f);
        }
    }

    /// <summary>枫叶（简化为锯齿多边形）</summary>
    private static void Leaf(Graphics g, float cx, float cy, float radius, Color color)
    {
        var pts = new List<PointF>();
        for (int i = 0; i < 11; i++)
        {
            double a = -Math.PI / 2 + i * (2 * Math.PI / 11);
            float rr = i % 2 == 0 ? radius : radius * 0.45f;
            pts.Add(new PointF(cx + (float)Math.Cos(a) * rr, cy + (float)Math.Sin(a) * rr));
        }
        g.FillPolygon(new SolidBrush(color), pts.ToArray());
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
