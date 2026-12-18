using System;
using System.Collections.Generic;
using System.Globalization;

namespace Clover
{
    partial class Settings
    {
        // ---------- 带校验的读取辅助（外观参数用）----------
        //
        // 共同原则：任何非法值都回退默认 + 写 error.log，绝不抛异常。
        // 用户明确要求「越界/颜色格式错 → 回退默认并写 error.log，不得崩溃」。

        /// <summary>读布尔。缺键 / 类型不对 → 用默认值。</summary>
        static bool ReadBool(Dictionary<string, object> d, string key, bool def)
        {
            try
            {
                object v;
                if (!d.TryGetValue(key, out v) || v == null) return def;
                if (v is bool) return (bool)v;
                string s = v as string;
                if (s != null)
                {
                    s = s.Trim().ToLowerInvariant();
                    if (s == "true" || s == "1") return true;
                    if (s == "false" || s == "0") return false;
                }
                return def;
            }
            catch { return def; }
        }

        /// <summary>读对象数组（每条是 Dictionary）。缺键 / 格式不对 → 空列表。</summary>
        static List<object> ReadObjectList(Dictionary<string, object> d, string key)
        {
            List<object> list = new List<object>();
            try
            {
                object arr;
                if (!d.TryGetValue(key, out arr) || arr == null) return list;

                System.Collections.IEnumerable en = arr as System.Collections.IEnumerable;
                if (en == null) return list;

                foreach (object o in en)
                {
                    if (o == null) continue;
                    list.Add(o);
                }
            }
            catch { }
            return list;
        }

        /// <summary>读 path → ticks 字典；坏条目逐条跳过，缺键返回空表。</summary>
        static Dictionary<string, long> ReadLongDictionary(Dictionary<string, object> d, string key)
        {
            Dictionary<string, long> map =
                new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            try
            {
                object raw;
                if (!d.TryGetValue(key, out raw) || raw == null) return map;
                Dictionary<string, object> obj = raw as Dictionary<string, object>;
                if (obj == null) return map;
                foreach (KeyValuePair<string, object> kv in obj)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null) continue;
                    long ticks;
                    try { ticks = Convert.ToInt64(kv.Value); }
                    catch { continue; }
                    if (ticks < 0) continue;
                    map[kv.Key.Trim()] = ticks;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("settings." + key + " 读取失败（" + ex.Message + "），已用空字典");
            }
            return map;
        }

        static string ReadString(Dictionary<string, object> d, string key, string def, string[] allowed)
        {
            try
            {
                object v;
                if (!d.TryGetValue(key, out v) || v == null) return def;
                string s = Convert.ToString(v);
                if (string.IsNullOrWhiteSpace(s)) return def;
                s = s.Trim();
                if (allowed != null)
                {
                    bool ok = false;
                    foreach (string a in allowed)
                    {
                        if (string.Equals(a, s, StringComparison.OrdinalIgnoreCase)) { ok = true; break; }
                    }
                    if (!ok)
                    {
                        Log.Warn("settings." + key + " 值非法（" + s + "），已回退默认 " + def);
                        return def;
                    }
                }
                return s;
            }
            catch (Exception ex)
            {
                Log.Warn("settings." + key + " 读取失败（" + ex.Message + "），已回退默认 " + def);
                return def;
            }
        }

        static double ReadDoubleClamped(Dictionary<string, object> d, string key, double def, double min, double max)
        {
            try
            {
                object v;
                if (!d.TryGetValue(key, out v) || v == null) return def;
                double x = Convert.ToDouble(v);
                if (double.IsNaN(x) || double.IsInfinity(x))
                {
                    Log.Warn("settings." + key + " 不是有限数，已回退默认 " + def);
                    return def;
                }
                if (x < min || x > max)
                {
                    Log.Warn("settings." + key + " = " + x + " 越界 [" + min + ", " + max + "]，已回退默认 " + def);
                    return def;
                }
                return x;
            }
            catch (Exception ex)
            {
                Log.Warn("settings." + key + " 读取失败（" + ex.Message + "），已回退默认 " + def);
                return def;
            }
        }

        static int ReadIntClamped(Dictionary<string, object> d, string key, int def, int min, int max)
        {
            try
            {
                object v;
                if (!d.TryGetValue(key, out v) || v == null) return def;
                int x = Convert.ToInt32(v);
                if (x < min || x > max)
                {
                    Log.Warn("settings." + key + " = " + x + " 越界 [" + min + ", " + max + "]，已回退默认 " + def);
                    return def;
                }
                return x;
            }
            catch (Exception ex)
            {
                Log.Warn("settings." + key + " 读取失败（" + ex.Message + "），已回退默认 " + def);
                return def;
            }
        }

        /// <summary>
        /// 读 #RRGGBB 颜色。空串是合法值（表示"用默认"），格式错则回退 def。
        /// </summary>
        static string ReadColor(Dictionary<string, object> d, string key, string def)
        {
            try
            {
                object v;
                if (!d.TryGetValue(key, out v) || v == null) return def;
                string s = Convert.ToString(v);
                if (s == null) return def;
                s = s.Trim();
                if (s.Length == 0) return "";   // 空 = 用默认，合法

                if (!IsHexColor(s))
                {
                    Log.Warn("settings." + key + " 不是合法颜色（" + s + "），已回退默认 " + (def.Length == 0 ? "空" : def));
                    return def;
                }
                return "#" + s.TrimStart('#').ToUpperInvariant();
            }
            catch (Exception ex)
            {
                Log.Warn("settings." + key + " 读取失败（" + ex.Message + "），已回退默认");
                return def;
            }
        }

        /// <summary>读字符串数组（缺键/类型错 → 空列表，不抛）。</summary>
        static List<string> ReadStringList(Dictionary<string, object> d, string key)
        {
            List<string> list = new List<string>();
            try
            {
                object v;
                if (!d.TryGetValue(key, out v) || v == null) return list;
                foreach (object o in JsonIO.AsArray(v))
                {
                    if (o == null) continue;
                    string s = Convert.ToString(o);
                    if (!string.IsNullOrWhiteSpace(s)) list.Add(s.Trim());
                }
            }
            catch (Exception ex)
            {
                Log.Warn("settings." + key + " 读取失败（" + ex.Message + "），已用空列表");
            }
            return list;
        }

        static string ReadPresetName(Dictionary<string, object> d, string key, string def)
        {
            try
            {
                object v;
                if (!d.TryGetValue(key, out v) || v == null) return def;
                string s = Convert.ToString(v);
                if (string.IsNullOrWhiteSpace(s)) return def;
                s = s.Trim();

                if (AppearancePresets.IsValidKey(s))
                    return AppearancePresets.Find(s).Key;   // 规范化成内部名（小写）

                Log.Warn("settings." + key + " 不是已知预设（" + s + "），已回退 " + def);
                return def;
            }
            catch (Exception ex)
            {
                Log.Warn("settings." + key + " 读取失败（" + ex.Message + "），已回退 " + def);
                return def;
            }
        }

        /// <summary>是不是 #RRGGBB / RRGGBB 格式（大小写不敏感）。</summary>
        public static bool IsHexColor(string s)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(s)) return false;
                string h = s.Trim().TrimStart('#');
                if (h.Length != 6) return false;
                foreach (char c in h)
                {
                    if (!Uri.IsHexDigit(c)) return false;
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>把 #RRGGBB 解析成 (r,g,b)。格式错返回 false。</summary>
        public static bool TryParseHexColor(string s, out byte r, out byte g, out byte b)
        {
            r = 0; g = 0; b = 0;
            try
            {
                if (!IsHexColor(s)) return false;
                string h = s.Trim().TrimStart('#');
                r = Convert.ToByte(h.Substring(0, 2), 16);
                g = Convert.ToByte(h.Substring(2, 2), 16);
                b = Convert.ToByte(h.Substring(4, 2), 16);
                return true;
            }
            catch { return false; }
        }
    }
}
