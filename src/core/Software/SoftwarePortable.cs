using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Web.Script.Serialization;

namespace Clover
{
    static class SoftwarePortable
    {
        internal sealed class Registration
        {
            public string Path, Name, Version, Publisher;
        }

        internal static List<Registration> Read(string baseDir, Action<string> warning)
        {
            string file = Path.Combine(baseDir, "config", "software-portable.json");
            lock (JsonIO.GateFor(file)) return ReadFile(file, warning, false);
        }

        static List<Registration> ReadFile(string file, Action<string> warning, bool writing)
        {
            try
            {
                // Only the primary file is writable. A backup is useful for display and recovery.
                JsonIO.ReadResult read = JsonIO.ReadDetailed(file);
                if (read.UsedBackup)
                {
                    if (writing) throw new IOException("便携登记主文件需核对，已保留原配置。");
                    warning("便携登记（正在读取备份）");
                }
                if (!read.Success)
                {
                    if (Absent(file) && Absent(file + ".bak")) return new List<Registration>();
                    throw new IOException("无法读取便携登记，原配置已保留。");
                }
                var settings = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(read.Text);
                object version, items;
                if (settings == null || !settings.TryGetValue("version", out version) || !Equals(version, 1)
                    || !settings.TryGetValue("items", out items) || !(items is System.Collections.IList))
                    throw new IOException("便携登记格式不支持，原配置已保留。");
                var result = new List<Registration>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (object item in JsonIO.AsArray(items))
                {
                    var values = item as Dictionary<string, object>;
                    string path = values == null ? "" : SoftwareInventory.LocalPath(Value(values, "Path"));
                    string name = values == null ? "" : Value(values, "Name");
                    if (path.Length == 0 || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || name.Length == 0 || !seen.Add(path))
                    {
                        if (writing) throw new IOException("便携登记记录需核对，已保留原配置。");
                        warning("便携登记（部分记录无法读取）");
                        continue;
                    }
                    result.Add(new Registration { Path = path, Name = name, Version = Value(values, "Version"), Publisher = Value(values, "Publisher") });
                }
                return result;
            }
            catch (Exception ex)
            {
                if (writing) throw;
                warning("便携登记");
                Log.Hook(ex, "读取便携登记");
                return new List<Registration>();
            }
        }

        static bool Absent(string path)
        {
            try { File.GetAttributes(path); return false; }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
        }

        static string Value(Dictionary<string, object> row, string key)
        {
            object value;
            return row.TryGetValue(key, out value) ? value as string ?? "" : "";
        }

        internal static Registration Register(string baseDir, string selection, out bool existing)
        {
            string path = SoftwareInventory.LocalPath(selection);
            if (path.Length == 0 || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                throw new IOException("请选择一个现有的本地 EXE 文件。");
            VerifyExecutable(path);

            string file = Path.Combine(baseDir, "config", "software-portable.json");
            lock (JsonIO.GateFor(file))
            {
                var records = ReadFile(file, null, true);
                var previous = records.Find(item => SoftwareInventory.Equal(item.Path, path));
                existing = previous != null;
                if (existing) return previous;

                var record = new Registration { Path = path, Name = Path.GetFileNameWithoutExtension(path), Version = "", Publisher = "" };
                try
                {
                    FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
                    if (!string.IsNullOrWhiteSpace(info.FileDescription)) record.Name = info.FileDescription.Trim();
                    record.Version = info.ProductVersion ?? info.FileVersion ?? "";
                    record.Publisher = info.CompanyName ?? "";
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                records.Add(record);
                var data = new Dictionary<string, object> { { "version", 1 }, { "items", records } };
                JsonIO.WriteResult result = JsonIO.WriteAtomicStrict(file, new JavaScriptSerializer().Serialize(data));
                if (!result.Success) throw new IOException("便携登记未保存：" + result.ErrorMessage);
                return record;
            }
        }

        internal static void VerifyExecutable(string path)
        {
            if (!EqualLocalExe(path)) throw new IOException("请选择一个现有的本地 EXE 文件。");
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new BinaryReader(stream))
            {
                if (stream.Length < 64 || reader.ReadUInt16() != 0x5A4D) throw new IOException("此文件没有有效的 Windows EXE 标头。");
                stream.Position = 60;
                int header = reader.ReadInt32();
                if (header < 64 || header > stream.Length - 24) throw new IOException("此文件没有有效的 Windows EXE 标头。");
                stream.Position = header;
                if (reader.ReadUInt32() != 0x4550) throw new IOException("此文件没有有效的 Windows EXE 标头。");
                stream.Position = header + 22;
                ushort characteristics = reader.ReadUInt16();
                if ((characteristics & 2) == 0 || (characteristics & 0x2000) != 0)
                    throw new IOException("请选择可执行程序文件。");
            }
        }

        static bool EqualLocalExe(string path)
        {
            return !string.IsNullOrEmpty(path) && SoftwareInventory.Equal(path, SoftwareInventory.LocalPath(path))
                && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        }
    }
}
