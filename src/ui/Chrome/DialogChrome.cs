using System.Windows;

namespace Clover
{
    /// <summary>Compatibility entry points; behavior is defined by AppWindowKind.</summary>
    static class DialogChrome
    {
        public static void UseCloseOnlyTitleBar(Window window, UIElement content)
        { window.Content = content; AppWindows.Attach(window); }
        public static void Attach(Window window) { AppWindows.Attach(window); }
    }
}
