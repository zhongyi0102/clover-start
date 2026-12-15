using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using Confidence = Clover.SoftwareInventory.Confidence;
using Instance = Clover.SoftwareInventory.Instance;
using Location = Clover.SoftwareInventory.Location;
using Purpose = Clover.SoftwareInventory.Purpose;
using Snapshot = Clover.SoftwareInventory.Snapshot;

namespace Clover
{
    static class SoftwareUserLocations
    {
        internal sealed class Record
        {
            public string Instance { get; set; }
            public string Path { get; set; }
            public string Purpose { get; set; }
        }

        sealed class Store
        {
            public int Version { get; set; }
            public List<Record> Items { get; set; }
        }

        static string Config(string baseDir) { return Path.Combine(baseDir, "config", "software-user-locations.json"); }

        static Store Read(string path)
        {
            var file = JsonIO.ReadDetailed(path);
            if (!file.Success)
            {
                if (!File.Exists(path) && !File.Exists(path + ".bak") && !Directory.Exists(path)) return new Store { Version = 1, Items = new List<Record>() };
                throw new IOException("补充位置配置无法读取。");
            }
            if (file.UsedBackup) throw new IOException("补充位置配置需要核对备份。");
            var store = new JavaScriptSerializer().Deserialize<Store>(file.Text);
            if (store == null || store.Version != 1 || store.Items == null || store.Items.Count > 2000 || store.Items.Any(InvalidRecord))
                throw new IOException("补充位置配置格式无法识别。");
            return store;
        }

        static bool ValidPurpose(Purpose purpose)
        { return purpose == Purpose.Data || purpose == Purpose.Configuration || purpose == Purpose.Cache || purpose == Purpose.Logs; }

        static bool TryPurpose(string text, out Purpose purpose)
        { return Enum.TryParse(text, out purpose) && ValidPurpose(purpose); }

        internal static void Apply(string baseDir, Snapshot snapshot)
        {
            try
            {
                string config = Config(baseDir);
                Store store;
                lock (JsonIO.GateFor(config)) store = Read(config);
                var byId = store.Items.ToLookup(record => record.Instance, StringComparer.OrdinalIgnoreCase);
                foreach (Instance row in snapshot.Items.Where(row => !row.Stale && !row.IsComponent))
                foreach (Record record in byId[row.Id])
                {
                    Purpose purpose;
                    if (!TryPurpose(record.Purpose, out purpose) || !SoftwareInventory.SpecificDirectory(record.Path) || ReservedDirectory(record.Path)
                        || row.Locations.Any(p => SoftwareInventory.Equal(p.Path, record.Path))) continue;
                    var restricted = DeskStorage.Problem(record.Path) != null;
                    row.Locations.Add(new Location { Path = record.Path, Directory = true, Purpose = purpose, FromUser = true, Use = "用户补充",
                        Evidence = "手动关联，仅用于查看和统计", Status = restricted ? Confidence.Restricted : Confidence.Confirmed, NoFilePreview = true });
                }
            }
            catch (Exception ex) { snapshot.Warn("用户补充位置"); Log.Hook(ex, "读取用户补充位置"); }
        }

        internal static void Change(string baseDir, Instance row, Purpose purpose, string path, bool remove)
        {
            path = SoftwareInventory.LocalPath(path);
            if (row == null || row.Stale || row.IsComponent || !ValidPurpose(purpose) || path.Length == 0 || string.IsNullOrWhiteSpace(row.Id))
                throw new IOException("此软件或位置暂不能登记。");
            if (!remove && (!SoftwareInventory.SpecificDirectory(path) || new DriveInfo(Path.GetPathRoot(path)).DriveType != DriveType.Fixed
                || DeskStorage.Problem(path) != null || ReservedDirectory(path)))
                throw new IOException("请选择本机上可读取的具体数据文件夹。磁盘根目录、系统目录和同步占位路径不适用。");
            string config = Config(baseDir);
            lock (JsonIO.GateFor(config))
            {
                var store = Read(config);
                int at = store.Items.FindIndex(record => SoftwareInventory.Equal(record.Instance, row.Id) && SoftwareInventory.Equal(record.Path, path));
                if (remove)
                {
                    if (at < 0) return;
                    store.Items.RemoveAt(at);
                }
                else
                {
                    if (at >= 0 || row.Locations.Any(p => SoftwareInventory.Equal(p.Path, path))) throw new IOException("这个位置已经关联到本软件。");
                    if (store.Items.Count >= 2000 || store.Items.Count(record => SoftwareInventory.Equal(record.Instance, row.Id)) >= 24)
                        throw new IOException("已达到补充位置上限。");
                    store.Items.Add(new Record { Instance = row.Id, Path = path, Purpose = purpose.ToString() });
                }
                var result = JsonIO.WriteAtomicStrict(config, new JavaScriptSerializer().Serialize(store));
                if (!result.Success) throw new IOException("没有保存补充位置：" + result.ErrorMessage);
            }
        }

        static bool InvalidRecord(Record record)
        {
            Purpose purpose;
            return record == null || string.IsNullOrEmpty(record.Instance) || string.IsNullOrEmpty(record.Path)
                || !SoftwareInventory.Equal(record.Path, SoftwareInventory.LocalPath(record.Path)) || !TryPurpose(record.Purpose, out purpose);
        }

        static bool ReservedDirectory(string path)
        {
            return new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
                .Any(folder => DeskStorage.Under(Environment.GetFolderPath(folder), path));
        }
    }
}
