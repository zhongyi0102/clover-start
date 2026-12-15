using System;

namespace Clover
{
    static class DropCursorTest
    {
        static int Main()
        {
            int passed = 0, failed = 0;
            for (int bits = 0; bits < 32; bits++)
            {
                bool desktop = (bits & 1) != 0, busy = (bits & 2) != 0, ctrl = (bits & 4) != 0;
                bool allowsCopy = (bits & 8) != 0, allowsMove = (bits & 16) != 0;
                var expected = DropCursor.Effect.None;
                if (desktop && !busy)
                {
                    if (!ctrl && allowsMove) expected = DropCursor.Effect.Move;
                    else if (allowsCopy) expected = DropCursor.Effect.Copy;
                }
                if (DropCursor.ResolveDesktop(desktop, busy, ctrl, allowsCopy, allowsMove) == expected) passed++;
                else { failed++; Console.WriteLine("FAIL  桌面拖入组合 " + bits + " 应为 " + expected); }
            }
            Console.WriteLine("通过 " + passed + " / 失败 " + failed);
            return failed == 0 ? 0 : 1;
        }
    }
}
