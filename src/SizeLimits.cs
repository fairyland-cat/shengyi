using System;

namespace Shengyi;

// 0.13.0 · 读取剪贴板前的尺寸上限换算。零依赖纯逻辑，可在 _verify 中断言。
//
// 绳忆旧代码是「先 GetText()/GetData() 拷进内存，再检查长度」——一个 200 MB 的文本会在
// 检查发生前就把内存撑爆。PastePlus 的做法是先 GlobalSize() 读块大小、超限直接拒绝。
// 这里把换算规则抽出来：CF_UNICODETEXT 是 UTF-16，每字符至少 1 个 UTF-8 字节、最多 2 个，
// 所以按 UTF-8 上限翻倍再留一点余量；CF_DIB 未压缩，转 PNG 后通常小得多，允许 8 倍原始块。
static class SizeLimits
{
    public const int DefaultMaxTextBytes = 1_000_000;
    public const int DefaultMaxImageBytes = 32_000_000;
    public const long DefaultMaxImagePixels = 40_000_000;
    public const long DefaultMaxTotalTextBytes = 64 * BytesPerMb;
    public const long DefaultMaxImageDiskBytes = 1000 * BytesPerMb;

    // 64 KiB 给首尾空白与结尾 \0，避免刚好卡在边界的合法文本被误杀。
    const int TextSlack = 64 * 1024;
    const int DibFactor = 8;

    public static long TextDataLimit(int maxUtf8Bytes) =>
        (long)Math.Max(1, maxUtf8Bytes) * 2 + TextSlack;

    public static long DibByteLimit(int maxImageBytes) =>
        Math.Min(int.MaxValue, (long)Math.Max(1, maxImageBytes) * DibFactor);

    // 用除法比较而不是 width*height，避免恶意超大尺寸相乘溢出 long 后通过检查。
    public static bool WithinPixelLimit(long width, long height, long limit)
    {
        if (width <= 0 || height <= 0 || limit <= 0) return false;
        return width <= limit / height;
    }

    // 设置面板用十进制单位（1 MB = 1,000,000 字节），与默认值和 Product 文案一致，
    // 避免二进制换算把 1 MB 显示成 976 KB。所有输入都先 clamp 再相乘。
    public const long BytesPerMb = 1_000_000;
    public const long PixelsPerMp = 1_000_000;

    public static int Mb(long bytes, int min, int max) =>
        (int)Math.Clamp(bytes / BytesPerMb, min, max);
    public static long FromMb(int mb) => Math.Max(1, mb) * BytesPerMb;
    public static int Mp(long pixels, int min, int max) =>
        (int)Math.Clamp(pixels / PixelsPerMp, min, max);
    public static long FromMp(int mp) => Math.Max(1, mp) * PixelsPerMp;
}
