using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WWYoloSuite;

/// <summary>
/// 文件列表缩略图生成器：
/// 以较小的解码宽度异步生成缩略图并缓存，避免为每张图加载完整分辨率位图。
/// 缓存为有界 LRU（<see cref="MaxCacheEntries"/> 张），长会话浏览大量图片时不会无限增长；
/// 切目录 / 重新加载时可通过 isStale 丢弃过期回调，避免旧目录的缩略图回填到已丢弃的行。
/// </summary>
internal static class ThumbnailCache
{
    /// <summary>缩略图的目标解码宽度（像素）。</summary>
    private const int DecodeWidth = 96;

    /// <summary>最多缓存的缩略图数量，超出后淘汰最久未访问的条目。</summary>
    private const int MaxCacheEntries = 400;

    private sealed class CacheEntry
    {
        public required ImageSource Source { get; init; }
        public required LinkedListNode<string> Node { get; init; }
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<string> LruOrder = new();

    /// <summary>已经排队生成过的路径，避免重复排队。</summary>
    private static readonly ConcurrentDictionary<string, byte> Pending = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 取缩略图：命中缓存直接返回，否则在后台生成并通过回调回填。
    /// </summary>
    /// <param name="path">图片完整路径。</param>
    /// <param name="onReady">缩略图就绪后的回调（后台线程触发；命中缓存时在调用线程同步触发）。</param>
    /// <param name="isStale">可选的过期判断：返回 true 时丢弃本次结果（不写缓存、不回调），用于切目录/取消加载。</param>
    public static void Request(string path, Action<ImageSource?> onReady, Func<bool>? isStale = null)
    {
        if (string.IsNullOrEmpty(path)) return;

        ImageSource? cached = null;
        lock (Gate)
        {
            if (Cache.TryGetValue(path, out CacheEntry? entry))
            {
                // 命中：移到 LRU 末尾（最近使用）
                LruOrder.Remove(entry.Node);
                LruOrder.AddLast(entry.Node);
                cached = entry.Source;
            }
        }

        if (cached != null)
        {
            onReady(cached);
            return;
        }

        if (!Pending.TryAdd(path, 0)) return;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            ImageSource? source = null;
            try
            {
                source = LoadThumbnail(path);
            }
            catch
            {
                // 缩略图生成失败不影响主流程，列表里留空即可
            }
            finally
            {
                Pending.TryRemove(path, out byte _);
            }

            // 目录已切换 / 加载已取消：不写入缓存、不回调旧行
            if (isStale?.Invoke() == true) return;

            if (source != null)
            {
                lock (Gate)
                {
                    // 竞态下可能已被其它任务写入，避免重复
                    if (!Cache.ContainsKey(path))
                    {
                        var node = new LinkedListNode<string>(path);
                        Cache[path] = new CacheEntry { Source = source, Node = node };
                        LruOrder.AddLast(node);

                        while (Cache.Count > MaxCacheEntries && LruOrder.First != null)
                        {
                            string oldest = LruOrder.First.Value;
                            LruOrder.RemoveFirst();
                            Cache.Remove(oldest);
                        }
                    }
                }
            }

            onReady(source);
        });
    }

    /// <summary>
    /// 以缩小的解码宽度读取图片并冻结，便于跨线程安全使用。
    /// </summary>
    private static ImageSource? LoadThumbnail(string path)
    {
        if (!File.Exists(path)) return null;

        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = DecodeWidth;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bitmap.UriSource = new Uri(path, UriKind.Absolute);
        bitmap.EndInit();
        bitmap.Freeze();

        return bitmap;
    }
}
