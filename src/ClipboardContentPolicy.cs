using System;
using System.Collections.Generic;
using System.IO;

namespace Shengyi;

// 0.13.0 · 剪贴板同时含多种格式时，按哪一种入库。零依赖纯逻辑，可在 _verify 断言。
//
// 旧实现是 ContainsFileDropList() 命中就直接存文件卡；钉钉 / 微信复制图片时会同时放
// CF_HDROP（缓存文件路径）和位图，于是被存成文件卡。资源管理器复制文件从不附带位图，
// 所以「有文件且有位图」应判为图片。反过来 Office 复制表格会附带一张渲染图，应按文本记。
// 与 PastePlus 的 ClipboardContentPolicy 语义一致，但不含任何 Win32 / WPF 依赖。
enum ClipChoice { None, Text, Image, ImageFile, Files }

static class ClipboardContentPolicy
{
    static readonly string[] ImageExtensions =
        { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".tif", ".tiff" };

    public static bool IsImageFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        foreach (var e in ImageExtensions)
            if (string.Equals(ext, e, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // 只有位于 %TEMP% / LocalAppData / RoamingAppData 的图片才算「应用缓存里的图片」。
    // 用户从下载目录复制的 png 仍然是文件卡。
    public static bool IsCachedImage(string? path, IEnumerable<string>? cacheFolders)
    {
        if (!IsImageFile(path) || cacheFolders == null) return false;
        string full;
        try { full = Path.GetFullPath(path!); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        foreach (var folder in cacheFolders)
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            string root;
            try { root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar; }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static ClipChoice Choose(int fileCount, bool hasText, bool hasImage, bool isRichText,
                                    bool singleFileIsCachedImage)
    {
        if (fileCount > 0)
        {
            if (hasImage) return ClipChoice.Image;
            return fileCount == 1 && singleFileIsCachedImage ? ClipChoice.ImageFile : ClipChoice.Files;
        }
        if (hasText && (!hasImage || isRichText)) return ClipChoice.Text;
        return hasImage ? ClipChoice.Image : ClipChoice.None;
    }
}
