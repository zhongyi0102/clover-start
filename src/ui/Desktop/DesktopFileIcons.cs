using System;
using System.Windows;
using System.Windows.Media;

namespace Clover
{
    static class DesktopFileIcons
    {
        static readonly object gate = new object();
        static readonly FileIconWorker worker = new FileIconWorker(_ => IconCache.GetFolderIcon(), 2000);
        static ImageSource folderIcon;
        static bool resolved;

        internal static void GetFolderAsync(Action<ImageSource> completed)
        {
            ImageSource cached;
            lock (gate)
            {
                if (!resolved)
                {
                    worker.Enqueue("folder", icon =>
                    {
                        lock (gate) { folderIcon = icon; resolved = true; }
                        completed(icon);
                    });
                    return;
                }
                cached = folderIcon;
            }
            completed(cached);
        }

        // 矢量轮廓不依赖系统图标字体，Shell 图标还未返回时也能辨认文件夹。
        internal static FrameworkElement MakeOutline(bool folder)
        {
            return new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(folder
                    ? "M1,5 L1,3 L8,3 L10,5 L19,5 L19,17 L1,17 Z M1,7 L19,7"
                    : "M4,1 L12,1 L17,6 L17,19 L4,19 Z M12,1 L12,6 L17,6"),
                Stroke = folder ? Ui.Accent : Ui.Sub, StrokeThickness = 1.3,
                Fill = folder ? Ui.AccentSoft : Brushes.Transparent, Width = 24, Height = 24,
                Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center, Tag = folder ? "file-icon:folder" : "file-icon:document",
            };
        }
    }
}
