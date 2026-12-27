using System.Collections.ObjectModel;
using VPetLLM.UI.Windows;
using SystemDateTime = System.DateTime;
using SystemText = System.Text;
#if VPET_AVALONIA
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Application = Avalonia.Application;
#else
using System.Windows.Controls;
using SystemWindows = System.Windows;
using Application = System.Windows.Application;
#endif

namespace VPetLLM.Utils.System
{
    public static class Logger
    {
        public static ObservableCollection<string> Logs { get; } = new ObservableCollection<string>();

        // 一次只排一个 UI 回调。清空操作与写入共用队列，保证清空后的新日志不会被旧回调删除。
        private static readonly Queue<string> Pending = new();
        private static bool _clearPending;
        private static bool _scheduled;
        private const int BatchSize = 64;
        private static int MaxCount => VPetLLM.Instance?.Settings?.MaxLogCount is > 0 and int count ? count : 1000;
        private static WeakReference<ScrollViewer>? _cachedLogScroller;
        private static DateTime _lastScrollUtc = DateTime.MinValue;
        private static readonly TimeSpan ScrollThrottle = TimeSpan.FromMilliseconds(250);

        /// <summary>
        /// 角色设定含 VPetLLM_DeBug 时才写热路径明细。
        /// </summary>
        public static bool VerboseEnabled =>
            VPetLLM.Instance?.Settings is not null
            && ErrorMessageHelper.IsDebugMode(VPetLLM.Instance.Settings);

        public static void LogVerbose(string message)
        {
            if (!VerboseEnabled)
                return;
            Log(message);
        }

        public static void Log(string message)
        {
            if (Application.Current is { } app) Enqueue(app, FormatLogMessage(message));
        }

        public static void Clear()
        {
            if (Application.Current is { } app) Enqueue(app, null);
        }

        private static void Enqueue(Application app, string? line)
        {
            lock (Pending)
            {
                if (line is null)
                {
                    Pending.Clear();
                    _clearPending = true;
                }
                else
                {
                    // UI 忙时也只保留最近 MaxCount 条，避免后台队列无限增长。
                    int limit = MaxCount;
                    while (Pending.Count >= limit)
                    {
                        Pending.Dequeue();
                        _clearPending = true;
                    }
                    Pending.Enqueue(line);
                }
                if (_scheduled) return;
                _scheduled = true;
            }
            ScheduleFlush(app);
        }

        private static void ScheduleFlush(Application app)
        {
#if VPET_AVALONIA
            Dispatcher.UIThread.Post(() => Flush(app), DispatcherPriority.Background);
#else
            app.Dispatcher.BeginInvoke(SystemWindows.Threading.DispatcherPriority.Background, new Action(() => Flush(app)));
#endif
        }

        private static void Flush(Application app)
        {
            try
            {
                int maxCount = MaxCount;
                for (int i = 0; i < BatchSize; i++)
                {
                    string? line;
                    lock (Pending)
                    {
                        if (_clearPending)
                        {
                            line = null;
                            _clearPending = false;
                        }
                        else if (!Pending.TryDequeue(out line)) break;
                    }
                    // 集合通知会调用外部代码，不能持有队列锁。
                    if (line is null) { Logs.Clear(); continue; }
                    Logs.Add(line);
                    if (Logs.Count <= maxCount) continue;
                    int remove = Math.Min(Logs.Count - maxCount + Math.Max(32, maxCount / 20), Logs.Count - 1);
                    for (int j = 0; j < remove; j++) Logs.RemoveAt(0);
                }

                if (VPetLLM.Instance?.Settings?.LogAutoScroll == true && Logs.Count > 0)
                    TryScrollLogBox(app);
            }
            finally
            {
                bool more;
                lock (Pending) _scheduled = more = _clearPending || Pending.Count != 0;
                if (more) ScheduleFlush(app);
            }
        }

        private static void TryScrollLogBox(Application app)
        {
            var now = DateTime.UtcNow;
            if (now - _lastScrollUtc < ScrollThrottle)
                return;
            _lastScrollUtc = now;

            if (_cachedLogScroller is not null
                && _cachedLogScroller.TryGetTarget(out var cached)
                && cached.IsLoaded)
            {
                ScrollAfterLayout(app, cached);
                return;
            }

            ScrollViewer? scrollViewer = null;
#if VPET_AVALONIA
            if (app.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
                return;
            foreach (var window in desktop.Windows)
#else
            foreach (var window in app.Windows)
#endif
            {
                if (window is not winSettingNew settingWindow || !settingWindow.IsLoaded)
                    continue;

#if VPET_AVALONIA
                if (settingWindow.FindControl<ListBox>("LogBox") is { } logBox)
                    scrollViewer = logBox.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
#else
                if (settingWindow.FindName("LogBox") is ListBox logBox)
                    scrollViewer = FindScrollViewer(logBox);
#endif

                if (scrollViewer is not null)
                    break;
            }

            if (scrollViewer is null)
                return;

            _cachedLogScroller = new WeakReference<ScrollViewer>(scrollViewer);
            ScrollAfterLayout(app, scrollViewer);
        }

        /// <summary>
        /// 必须等布局跑完再滚：此刻刚 Add 进 Logs 的那条还没被 ItemsPanel 实现，
        /// ScrollToEnd 读到的 ExtentHeight 是旧值，直接调会永远停在倒数第二条。
        /// </summary>
        private static void ScrollAfterLayout(Application app, ScrollViewer scrollViewer)
        {
#if VPET_AVALONIA
            Dispatcher.UIThread.Post(Scroll, DispatcherPriority.Background);
#else
            app.Dispatcher.BeginInvoke(SystemWindows.Threading.DispatcherPriority.Background, new Action(Scroll));
#endif

            void Scroll()
            {
                if (Logs.Count > 0)
                    scrollViewer.ScrollToEnd();
            }
        }

        /// <summary>
        /// 格式化日志消息，添加时间戳
        /// </summary>
        /// <param name="message">原始消息</param>
        /// <returns>格式化后的消息</returns>
        public static string FormatLogMessage(string message)
        {
            return $"[{SystemDateTime.Now:G}] {message}";
        }

        /// <summary>
        /// 解析格式化的日志消息，提取时间戳和内容
        /// </summary>
        /// <param name="formattedMessage">格式化的日志消息</param>
        /// <returns>时间戳和消息内容的元组，解析失败时返回默认值</returns>
        public static (DateTime timestamp, string content) ParseLogMessage(string formattedMessage)
        {
            if (string.IsNullOrEmpty(formattedMessage))
                return (DateTime.MinValue, string.Empty);

            // 格式: [timestamp] message
            var match = SystemText.RegularExpressions.Regex.Match(formattedMessage, @"^\[(.+?)\]\s*(.*)$");
            if (match.Success)
            {
                if (DateTime.TryParse(match.Groups[1].Value, out var timestamp))
                {
                    return (timestamp, match.Groups[2].Value);
                }
            }

            // 解析失败，返回原始消息作为内容
            return (DateTime.MinValue, formattedMessage);
        }

#if !VPET_AVALONIA
        /// <summary>
        /// 查找控件内部的 ScrollViewer
        /// </summary>
        private static ScrollViewer FindScrollViewer(SystemWindows.DependencyObject obj)
        {
            if (obj is null) return null;

            for (int i = 0; i < SystemWindows.Media.VisualTreeHelper.GetChildrenCount(obj); i++)
            {
                var child = SystemWindows.Media.VisualTreeHelper.GetChild(obj, i);
                if (child is ScrollViewer scrollViewer)
                {
                    return scrollViewer;
                }

                var result = FindScrollViewer(child);
                if (result is not null)
                {
                    return result;
                }
            }

            return null;
        }
#endif

    }
}
