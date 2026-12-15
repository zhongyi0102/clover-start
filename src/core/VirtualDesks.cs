using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace Clover
{
    /// <summary>
    /// 虚拟桌面的存储：每个自定义标签对应磁盘上一个真实文件夹，
    /// 外加一份「图标坐标」清单。
    ///
    /// ── 职责边界 ──
    ///
    /// 只管「文件夹在哪」和「每个文件图标放在哪」。
    /// 不搬文件、不读图标、不画界面 —— 那些分别是 FileOps / ShellIcons / DesktopView 的事。
    ///
    /// ── 存储 ──
    ///
    /// 坐标存在 `config\virtual-desks.json`：
    /// <code>
    /// {
    ///   "root": "E:\\CloverStart\\config\\desks",
    ///   "desks": {
    ///     "工作": {
    ///       "items": [
    ///         { "name": "报告.docx", "x": 40,  "y": 30 },
    ///         { "name": "预算.xlsx", "x": 140, "y": 30 }
    ///       ]
    ///     }
    ///   }
    /// }
    /// </code>
    ///
    /// 为什么用「文件名」而不是完整路径做键：桌面文件夹是用户可能整体搬走的，
    /// 存绝对路径一搬就全失效；存文件名，换目录也还认得出。
    ///
    /// ── 安全 ──
    ///
    /// 文件名是**外部数据**（用户可能手动改磁盘上的文件名）。所有用到的地方
    /// 都必须过 `IsSafeName`：拒绝路径分隔符、`..`、绝对路径。
    /// </summary>
    public class VirtualDesks
    {
        /// <summary>一个图标的坐标（设备无关单位，相对内容区左上角）。</summary>
        public class Pos
        {
            public double X;
            public double Y;
        }

        /// <summary>一个虚拟桌面。</summary>
        public class Desk
        {
            /// <summary>标签名（同时也是文件夹名）。</summary>
            public string Name = "";

            /// <summary>文件名 → 坐标。</summary>
            public Dictionary<string, Pos> Items =
                new Dictionary<string, Pos>(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>所有虚拟桌面，按标签名索引。</summary>
        public Dictionary<string, Desk> Desks =
            new Dictionary<string, Desk>(StringComparer.OrdinalIgnoreCase);

        /// <summary>存放根目录（设置里可改）。</summary>
        public string Root = "";
        internal string VolumeId = "";

        string configPath;
        string baseDirectory;
        bool registeredRoot;
        internal bool WriteSuspended;
        public bool IsReadOnly { get { return WriteSuspended || (!string.IsNullOrEmpty(baseDirectory) && DeskMigrationJournal.IsPending(baseDirectory)); } }
        public VirtualDesks Snapshot()
        {
            VirtualDesks copy = new VirtualDesks(baseDirectory) { Root = Root, VolumeId = VolumeId, registeredRoot = registeredRoot };
            foreach (KeyValuePair<string, Desk> pair in Desks)
            {
                Desk desk = new Desk { Name = pair.Value.Name };
                foreach (KeyValuePair<string, Pos> item in pair.Value.Items) desk.Items[item.Key] = new Pos { X = item.Value.X, Y = item.Value.Y };
                copy.Desks[pair.Key] = desk;
            }
            return copy;
        }

        public VirtualDesks(string baseDir)
        {
            baseDirectory = baseDir;
            try
            {
                if (!string.IsNullOrEmpty(baseDir))
                    configPath = Path.Combine(baseDir, "config", "virtual-desks.json");
            }
            catch { configPath = null; }
        }

        // ========== 根目录 ==========

        /// <summary>
        /// 默认存放根目录：程序目录下的 `desks`（与 config 同级）。
        ///
        /// 不用 `D:\四叶草\桌面` 那种绝对路径：程序可能被放到任何盘、
        /// 任何目录，写死盘符换台机器就找不到。
        /// </summary>
        public static string DefaultRoot(string baseDir)
        {
            try
            {
                if (string.IsNullOrEmpty(baseDir)) return "";
                return Path.Combine(baseDir, "desks");
            }
            catch { return ""; }
        }

        /// <summary>某个虚拟桌面的真实文件夹路径。</summary>
        public string FolderOf(string deskName)
        {
            try
            {
                if (string.IsNullOrEmpty(Root)) return null;
                if (!IsSafeName(deskName)) return null;
                return Path.Combine(Root, deskName);
            }
            catch { return null; }
        }

        // ========== 读 ==========

        public void Load()
        {
            Root = VolumeId = "";
            registeredRoot = false;
            Desks = new Dictionary<string, Desk>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (string.IsNullOrEmpty(configPath) || !File.Exists(configPath)) return;

                string json = JsonIO.Read(configPath);
                if (string.IsNullOrEmpty(json)) return;

                JavaScriptSerializer ser = new JavaScriptSerializer();
                ser.MaxJsonLength = int.MaxValue;
                Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(json);
                if (d == null) return;

                object rv;
                if (d.TryGetValue("root", out rv) && rv != null)
                {
                    Root = Convert.ToString(rv);
                    registeredRoot = !string.IsNullOrWhiteSpace(Root);
                }
                if (d.TryGetValue("volumeId", out rv) && rv != null)
                    VolumeId = Convert.ToString(rv);

                object dv;
                if (!d.TryGetValue("desks", out dv) || dv == null) return;

                Dictionary<string, object> dm = dv as Dictionary<string, object>;
                if (dm == null) return;

                foreach (KeyValuePair<string, object> kv in dm)
                {
                    string name = kv.Key;
                    if (!IsSafeName(name)) continue;

                    Desk desk = new Desk();
                    desk.Name = name;

                    Dictionary<string, object> one = kv.Value as Dictionary<string, object>;
                    if (one != null)
                    {
                        object iv;
                        if (one.TryGetValue("items", out iv) && iv != null)
                        {
                            // JsonIO.AsArray 能正确处理 ArrayList（JavaScriptSerializer 的返回类型）
                            foreach (object o in JsonIO.AsArray(iv))
                            {
                                Dictionary<string, object> item = o as Dictionary<string, object>;
                                if (item == null) continue;

                                object nv;
                                if (!item.TryGetValue("name", out nv) || nv == null) continue;

                                string fn = Convert.ToString(nv);
                                if (!IsSafeName(fn)) continue;

                                double x = 0, y = 0;
                                ReadNum(item, "x", ref x);
                                ReadNum(item, "y", ref y);

                                desk.Items[fn] = new Pos { X = x, Y = y };
                            }
                        }
                    }

                    Desks[name] = desk;
                }
            }
            catch (Exception ex)
            {
                try { Log.Warn("读取 virtual-desks.json 失败，按空处理: " + ex.Message); } catch { }
                Desks = new Dictionary<string, Desk>(StringComparer.OrdinalIgnoreCase);
            }

            WarnIfRootLooksLikeDeskFolder();
        }

        static void ReadNum(Dictionary<string, object> d, string key, ref double v)
        {
            try
            {
                object o;
                if (d == null || !d.TryGetValue(key, out o) || o == null) return;

                if (o is int) { v = (int)o; return; }
                if (o is long) { v = (long)o; return; }
                if (o is double) { v = (double)o; return; }

                double parsed;
                if (double.TryParse(Convert.ToString(o), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out parsed)) v = parsed;
            }
            catch { }
        }

        /// <summary>
        /// 只读检查：root 是否被误设成了某个桌面文件夹（而不是存放根目录）。
        ///
        /// ── 为什么要检查 ──
        ///
        /// root 的语义是「所有桌面的父目录」，`FolderOf` 会在其下拼标签名。
        /// 若 root 直接指向了某个桌面文件夹，就会多拼一层（
        /// `...\测试台\测试台`），表现为「载入 0 项」。
        ///
        /// ── 为什么只警告不改路径 ──
        ///
        /// 静默改用户配置比报错更糟：用户会在不知情的情况下发现文件"换了地方"。
        /// 这里只记一条警告；真正的提示放在「设置里选目录」的交互中
        /// （选定前告知 + 确认）。
        /// </summary>
        void WarnIfRootLooksLikeDeskFolder()
        {
            try
            {
                if (string.IsNullOrEmpty(Root)) return;
                if (Desks == null || Desks.Count == 0) return;

                string trimmed = Root.TrimEnd('\\', '/');
                string leaf = Path.GetFileName(trimmed);
                if (string.IsNullOrEmpty(leaf)) return;

                // root 的最后一段恰好等于某个桌面名 → 很可能选错层级
                if (Desks.ContainsKey(leaf))
                {
                    try
                    {
                        Log.Warn("虚拟桌面存放目录可能选错了层级：root=\"" + Root
                            + "\" 的最后一段与桌面「" + leaf + "」同名，"
                            + "实际路径会变成 \"" + Path.Combine(Root, leaf) + "\"。"
                            + "建议在设置里改为它的上级目录。");
                    }
                    catch { }
                }
            }
            catch { }
        }

        // ========== 写 ==========

        public void Save()
        { SaveChecked(); }

        public bool SaveChecked(bool strict = false)
        { return SaveCore(strict, false); }

        internal bool SaveMigrationCommit()
        { return DeskMigrationJournal.CanCommit(baseDirectory, Root) && SaveCore(true, true); }

        bool SaveCore(bool strict, bool migrationCommit)
        {
            try
            {
                if (IsReadOnly && !migrationCommit) return false;
                if (string.IsNullOrEmpty(configPath)) return false;

                Dictionary<string, object> root = new Dictionary<string, object>();
                root["root"] = Root ?? "";
                if (!string.IsNullOrEmpty(VolumeId)) root["volumeId"] = VolumeId;

                Dictionary<string, object> dm = new Dictionary<string, object>();
                foreach (KeyValuePair<string, Desk> kv in Desks)
                {
                    Desk desk = kv.Value;
                    if (desk == null || !IsSafeName(desk.Name)) continue;

                    List<Dictionary<string, object>> arr = new List<Dictionary<string, object>>();
                    foreach (KeyValuePair<string, Pos> it in desk.Items)
                    {
                        if (!IsSafeName(it.Key)) continue;
                        Dictionary<string, object> one = new Dictionary<string, object>();
                        one["name"] = it.Key;
                        one["x"] = Math.Round(it.Value.X, 1);
                        one["y"] = Math.Round(it.Value.Y, 1);
                        arr.Add(one);
                    }

                    Dictionary<string, object> body = new Dictionary<string, object>();
                    body["items"] = arr.ToArray();
                    dm[desk.Name] = body;
                }
                root["desks"] = dm;

                JavaScriptSerializer ser = new JavaScriptSerializer();
                ser.MaxJsonLength = int.MaxValue;
                string content = ser.Serialize(root);
                bool saved = (strict ? JsonIO.WriteAtomicStrict(configPath, content) : JsonIO.WriteAtomic(configPath, content)).Success;
                if (saved) registeredRoot = !string.IsNullOrWhiteSpace(Root);
                return saved;
            }
            catch (Exception ex)
            {
                try { Log.Warn("保存 virtual-desks.json 失败: " + ex.Message); } catch { }
                return false;
            }
        }

        // ========== 桌面管理 ==========

        /// <summary>
        /// 取（或建）一个虚拟桌面对象，并在磁盘上建出对应文件夹。
        ///
        /// 返回 null 表示名字非法或目录建不出来。
        /// </summary>
        internal string StorageProblem(string name)
        {
            return DeskStorage.Problem(Root, VolumeId) ?? DeskStorage.Problem(FolderOf(name), VolumeId);
        }

        internal string Relink(string newRoot, string name, string expectedVolume)
        {
            if (IsReadOnly) return "收纳目录正在迁移或待核对。";
            if (!IsSafeName(name)) return "收纳名称无效。";
            expectedVolume = expectedVolume ?? VolumeId;
            string problem = DeskStorage.Problem(newRoot, expectedVolume)
                ?? DeskStorage.Problem(Path.Combine(newRoot, name), expectedVolume);
            if (problem != null) return problem + "。请选择包含「" + name + "」的原收纳根目录。";
            string previous = Root, previousVolume = VolumeId;
            Root = newRoot;
            VolumeId = DeskStorage.Volume(newRoot);
            if (SaveChecked(true)) return null;
            Root = previous;
            VolumeId = previousVolume;
            return "目录关联未能保存，仍保留原位置。";
        }

        public Desk EnsureDesk(string name)
        { return EnsureDesk(name, false); }

        internal Desk EnsureDesk(string name, bool newLocation)
        {
            try
            {
                if (!IsSafeName(name)) return null;
                if (string.IsNullOrEmpty(Root)) return null;

                if (IsReadOnly)
                {
                    Desk existing;
                    return Desks.TryGetValue(name, out existing) ? existing : null;
                }

                Desk desk;
                bool registered = Desks.TryGetValue(name, out desk) && desk != null;
                string dir = FolderOf(name);
                // A previously used path can be offline or have been reassigned to a different drive.
                // Recreating an empty folder there would conceal the loss of access and accept new moves.
                if (DeskStorage.Problem(Root, VolumeId) != null)
                {
                    if (registeredRoot || Desks.Count != 0 || !string.IsNullOrEmpty(VolumeId) || Directory.Exists(Root)
                        || !Path.IsPathRooted(Root) || FileOps.CheckPathSafety(Root) != FileOps.PathSafety.Safe) return null;
                    Directory.CreateDirectory(Root);
                    if (DeskStorage.Problem(Root) != null) return null;
                }
                if (!Directory.Exists(dir))
                {
                    if ((registered && !newLocation) || FileOps.CheckPathSafety(dir) != FileOps.PathSafety.Safe) return null;
                    DeskStorage.RequireDirectory(Root, VolumeId);
                    VerifiedFileMove.CreateNewDirectory(dir);
                }
                if (StorageProblem(name) != null) return null;
                if (!registered) Desks[name] = desk = new Desk { Name = name };
                if (string.IsNullOrEmpty(VolumeId)) VolumeId = DeskStorage.Volume(Root);
                return desk;
            }
            catch (Exception ex)
            {
                try { Log.Warn("创建虚拟桌面失败: " + ex.Message); } catch { }
                return null;
            }
        }

        /// <summary>
        /// 删除一个虚拟桌面的**记录**（不动磁盘文件）。
        ///
        /// 磁盘文件由调用方决定：放回真实桌面 / 保留在原文件夹。
        /// </summary>
        public void ForgetDesk(string name)
        {
            if (IsReadOnly) return;
            try
            {
                if (string.IsNullOrEmpty(name)) return;
                Desks.Remove(name);
                Save();
            }
            catch { }
        }

        /// <summary>把标签名改掉，同时把磁盘文件夹一起改名。</summary>
        public string RenameDesk(string oldName, string newName)
        {
            if (IsReadOnly) return "目录迁移待核对，当前只读；请先核对新旧位置";
            try
            {
                if (!IsSafeName(oldName) || !IsSafeName(newName)) return "名称不合法。";
                if (string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase)) return null;
                if (Desks.ContainsKey(newName)) return "已经有同名标签了。";

                Desk desk;
                if (!Desks.TryGetValue(oldName, out desk) || desk == null) return "找不到这个标签。";

                string oldDir = FolderOf(oldName);
                string newDir = FolderOf(newName);

                string problem = StorageProblem(oldName);
                if (problem != null) return problem + "。请先重新连接收纳位置。";
                // 使用核对式移动：目标完整发布后才删除源；失败保留旧目录与记录。
                VerifiedFileMove.Result moved = VerifiedFileMove.Move(oldDir, newDir, () => StorageProblem(oldName));
                if (!moved.Ok) return "文件夹改名失败：" + moved.Message;

                Desks.Remove(oldName);
                desk.Name = newName;
                Desks[newName] = desk;
                Save();
                return null;
            }
            catch (Exception ex) { return "改名失败：" + ex.Message; }
        }

        // ========== 坐标 ==========

        /// <summary>取坐标；没有记录返回 false。</summary>
        public bool TryGetPos(string deskName, string fileName, out double x, out double y)
        {
            x = 0; y = 0;
            try
            {
                Desk desk;
                if (string.IsNullOrEmpty(deskName)) return false;
                if (!Desks.TryGetValue(deskName, out desk) || desk == null) return false;
                if (!IsSafeName(fileName)) return false;

                Pos p;
                if (!desk.Items.TryGetValue(fileName, out p) || p == null) return false;

                x = p.X; y = p.Y;
                return true;
            }
            catch { return false; }
        }

        /// <summary>记录一个图标的坐标（不自动写盘，调用方批量改完再 Save）。</summary>
        public void SetPos(string deskName, string fileName, double x, double y)
        {
            if (IsReadOnly) return;
            try
            {
                if (string.IsNullOrEmpty(deskName)) return;
                if (!IsSafeName(fileName)) return;

                Desk desk;
                if (!Desks.TryGetValue(deskName, out desk) || desk == null) return;

                if (x < 0) x = 0;
                if (y < 0) y = 0;

                desk.Items[fileName] = new Pos { X = x, Y = y };
            }
            catch { }
        }

        /// <summary>去掉一个已不存在文件的坐标记录。</summary>
        public void RemovePos(string deskName, string fileName)
        {
            if (IsReadOnly) return;
            try
            {
                Desk desk;
                if (string.IsNullOrEmpty(deskName)) return;
                if (!Desks.TryGetValue(deskName, out desk) || desk == null) return;
                if (string.IsNullOrEmpty(fileName)) return;
                desk.Items.Remove(fileName);
            }
            catch { }
        }

        // ========== 安全 ==========

        /// <summary>
        /// 文件名 / 标签名是否安全。
        ///
        /// 这些名字会拼进路径，所以必须拒绝：空、路径分隔符、`..`、
        /// 绝对路径特征、以及 Windows 保留字符。
        /// </summary>
        public static bool IsSafeName(string name)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(name)) return false;
                if (name.Length > 64) return false;
                if (name == "." || name == "..") return false;

                // 路径分隔符 / 盘符 / 保留字符
                if (name.IndexOf('\\') >= 0) return false;
                if (name.IndexOf('/') >= 0) return false;
                if (name.IndexOf(':') >= 0) return false;
                if (name.IndexOfAny(new char[] { '*', '?', '"', '<', '>', '|' }) >= 0) return false;

                // 控制字符
                foreach (char c in name)
                {
                    if (c < 32) return false;
                }

                // 首尾空格 / 点（Windows 会自动裁掉，导致名字对不上）
                if (name != name.Trim()) return false;
                if (name.EndsWith(".", StringComparison.Ordinal)) return false;

                return true;
            }
            catch { return false; }
        }
    }
}
