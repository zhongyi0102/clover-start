using System;

namespace Clover
{
    static class PanelHotkey
    {
        internal const string Default = "Ctrl+Alt+Space";

        internal static bool Parse(string value, out uint modifiers, out uint key)
        {
            modifiers = key = 0;
            string[] parts = (value ?? "").Split('+');
            if (parts.Length < 2 || parts.Length > 4) return false;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                string part = parts[i].Trim().ToUpperInvariant();
                uint modifier = part == "CTRL" ? Native.MOD_CONTROL : part == "ALT" ? Native.MOD_ALT : part == "SHIFT" ? 4u : 0u;
                if (modifier == 0 || (modifiers & modifier) != 0) return false;
                modifiers |= modifier;
            }
            if ((modifiers & (Native.MOD_CONTROL | Native.MOD_ALT)) == 0) return false;
            string last = parts[parts.Length - 1].Trim().ToUpperInvariant();
            if (last == "SPACE" || last == "空格") key = 0x20;
            else if (last.Length == 1 && (last[0] >= 'A' && last[0] <= 'Z' || last[0] >= '0' && last[0] <= '9')) key = last[0];
            else
            {
                int number;
                if (!last.StartsWith("F", StringComparison.Ordinal) || !int.TryParse(last.Substring(1), out number)
                    || number < 1 || number > 11) return false;
                key = (uint)(0x70 + number - 1);
            }
            return true;
        }

        internal static string Canonical(uint modifiers, uint key)
        {
            return ((modifiers & Native.MOD_CONTROL) != 0 ? "Ctrl+" : "") + ((modifiers & Native.MOD_ALT) != 0 ? "Alt+" : "")
                + ((modifiers & 4) != 0 ? "Shift+" : "") + (key == 0x20 ? "Space" : key >= 0x70 ? "F" + (key - 0x70 + 1) : ((char)key).ToString());
        }

        internal static string Display(string value) { return value.Replace("Space", "空格").Replace("+", " + "); }
    }
}
