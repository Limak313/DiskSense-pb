// DiskSense 图标生成器：从 icon-source.png（选定母版）裁切/缩放，输出多尺寸 app.ico + 尺寸检查图
// 用法：dotnet run tools/make-icon.cs        （在仓库根目录执行；输出到 tools\app.ico 与 tools\icon-sizes.png）
#:property JsonSerializerIsReflectionEnabledByDefault=true
#:package System.Drawing.Common@9.0.0
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

const int Master = 1024;      // 母版边长（裁切后统一到此尺寸）
const int MarginRatio = 6;    // 四周留白（占边长百分比）：留白越大，16px 下图形越小
int[] sizes = [256, 128, 64, 48, 32, 24, 16];

string root = FindRepoRoot();
string sourcePath = Path.Combine(root, "tools", "icon-source.png");
string icoPath = Path.Combine(root, "tools", "app.ico");
string previewPath = Path.Combine(root, "tools", "icon-sizes.png");

// ---- 1. 读母版：按 alpha 裁到内容框，再补成正方形并留边 ----
using var source = new Bitmap(sourcePath);
var box = ContentBox(source);
int side = Math.Max(box.Width, box.Height);
int margin = Math.Max(1, side * MarginRatio / 100);

using var master = new Bitmap(Master, Master, PixelFormat.Format32bppArgb);
using (var g = Graphics.FromImage(master))
{
    g.Clear(Color.Transparent);
    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
    g.CompositingQuality = CompositingQuality.HighQuality;
    int draw = Master - 2 * (Master * MarginRatio / 100);
    g.DrawImage(source, new Rectangle(
        (Master - draw) / 2, (Master - draw) / 2, draw, draw),
        box.X - margin, box.Y - margin, side + 2 * margin, side + 2 * margin,
        GraphicsUnit.Pixel);
}

// ---- 2. 写 app.ico：7 个尺寸的 PNG 帧 ----
var entries = new List<(int Size, byte[] Png)>();
foreach (int size in sizes)
{
    using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
    using (var g = Graphics.FromImage(bmp))
    {
        g.Clear(Color.Transparent);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.DrawImage(master, new Rectangle(0, 0, size, size));
    }
    using var ms = new MemoryStream();
    bmp.Save(ms, ImageFormat.Png);
    entries.Add((size, ms.ToArray()));
}

using (var bw = new BinaryWriter(File.Create(icoPath)))
{
    bw.Write((ushort)0); bw.Write((ushort)1); bw.Write((ushort)entries.Count);
    int offset = 6 + 16 * entries.Count;
    foreach (var (size, png) in entries)
    {
        bw.Write((byte)(size >= 256 ? 0 : size));
        bw.Write((byte)(size >= 256 ? 0 : size));
        bw.Write((byte)0); bw.Write((byte)0);
        bw.Write((ushort)1); bw.Write((ushort)32);
        bw.Write((uint)png.Length);
        bw.Write((uint)offset);
        offset += png.Length;
    }
    foreach (var (_, png) in entries) bw.Write(png);
}

// ---- 3. 尺寸检查图：浅底/深底真实尺寸 + 小尺寸 4x 放大，看 16/32 是否还认得出 ----
var shown = new[] { 256, 128, 64, 48, 32, 24, 16 };
int pad = 24;
int rowW = pad + shown.Sum(s => s + pad);
int rowH = 256 + 44;
int upW = pad + (16 + 32 + 48) * 4 + pad * 3;
int upH = 48 * 4 + 44;
using var preview = new Bitmap(Math.Max(rowW, upW), rowH * 2 + upH + pad);
using (var g = Graphics.FromImage(preview))
{
    using var font = new Font("Microsoft YaHei", 9);
    using var lightInk = new SolidBrush(Color.FromArgb(0xFF, 0x37, 0x41, 0x51));
    using var darkInk = new SolidBrush(Color.FromArgb(0xFF, 0xE5, 0xE7, 0xEB));
    g.Clear(Color.FromArgb(0xFF, 0xF3, 0xF4, 0xF6));

    void Row(int top, Color bg, Brush ink)
    {
        g.FillRectangle(new SolidBrush(bg), 0, top, preview.Width, rowH);
        int x = pad;
        foreach (int s in shown)
        {
            using var frame = FrameOf(icoPath, s);
            g.DrawImage(frame, new Rectangle(x, top + pad, s, s));
            g.DrawString($"{s}px", font, ink, x, top + pad + s + 4);
            x += s + pad;
        }
    }

    Row(0, Color.FromArgb(0xFF, 0xF3, 0xF4, 0xF6), lightInk);
    Row(rowH, Color.FromArgb(0xFF, 0x1F, 0x24, 0x30), darkInk);

    // 底部：小尺寸 4x 最近邻放大
    int top3 = rowH * 2 + pad;
    g.InterpolationMode = InterpolationMode.NearestNeighbor;
    g.PixelOffsetMode = PixelOffsetMode.Half;
    int x = pad;
    foreach (int s in new[] { 16, 32, 48 })
    {
        using var frame = FrameOf(icoPath, s);
        g.DrawImage(frame, new Rectangle(x, top3, s * 4, s * 4));
        g.DrawString($"{s}px ×4", font, lightInk, x, top3 + s * 4 + 4);
        x += s * 4 + pad;
    }
}
preview.Save(previewPath, ImageFormat.Png);

Console.WriteLine($"app.ico  -> {icoPath} ({new FileInfo(icoPath).Length} 字节, {entries.Count} 个尺寸)");
Console.WriteLine($"尺寸检查 -> {previewPath}");

// ---------- 辅助 ----------
static string FindRepoRoot()
{
    string? dir = Directory.GetCurrentDirectory();
    while (dir is not null && !File.Exists(Path.Combine(dir, "DiskSense.slnx")))
        dir = Path.GetDirectoryName(dir);
    return dir ?? throw new InvalidOperationException("请在仓库目录内运行（找不到 DiskSense.slnx）");
}

static Rectangle ContentBox(Bitmap bmp)
{
    int minX = bmp.Width, minY = bmp.Height, maxX = -1, maxY = -1;
    for (int y = 0; y < bmp.Height; y++)
    for (int x = 0; x < bmp.Width; x++)
    {
        if (bmp.GetPixel(x, y).A < 32) continue;
        if (x < minX) minX = x;
        if (x > maxX) maxX = x;
        if (y < minY) minY = y;
        if (y > maxY) maxY = y;
    }
    if (maxX < 0) throw new InvalidOperationException("icon-source.png 是全透明的");
    return Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
}

static Bitmap FrameOf(string icoPath, int wantedSize)
{
    using var fs = File.OpenRead(icoPath);
    using var br = new BinaryReader(fs);
    br.ReadUInt16(); br.ReadUInt16();
    int count = br.ReadUInt16();
    int offset = 6 + 16 * count;
    var frames = new List<(int size, byte[] data)>();
    for (int i = 0; i < count; i++)
    {
        byte w = br.ReadByte(); byte h = br.ReadByte();
        br.ReadByte(); br.ReadByte();
        br.ReadUInt16(); br.ReadUInt16();
        uint len = br.ReadUInt32(); uint off = br.ReadUInt32();
        int size = w == 0 ? 256 : w;
        long back = fs.Position;
        fs.Position = off;
        frames.Add((size, br.ReadBytes((int)len)));
        fs.Position = back;
    }
    var pick = frames.First(f => f.size == wantedSize);
    using var ms = new MemoryStream(pick.data);
    return new Bitmap(ms);
}
