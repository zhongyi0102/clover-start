namespace Clover
{
    public static class DropCursor
    {
        public enum Effect { None, Copy, Move }

        /// <summary>桌面转移：尊重拖出方允许的操作，Ctrl 复制，不擅自回退到移动。</summary>
        public static Effect ResolveDesktop(bool fromDesktop, bool busy, bool control,
            bool allowsCopy, bool allowsMove)
        {
            if (!fromDesktop || busy) return Effect.None;
            if (control) return allowsCopy ? Effect.Copy : Effect.None;
            if (allowsMove) return Effect.Move;
            return allowsCopy ? Effect.Copy : Effect.None;
        }
    }
}
