using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Clover
{
    static class SoftwareMsiEvidence
    {
        [DllImport("msi.dll", CharSet = CharSet.Unicode)]
        static extern uint MsiOpenDatabase(string path, IntPtr mode, out uint database);
        [DllImport("msi.dll", CharSet = CharSet.Unicode)]
        static extern uint MsiDatabaseOpenView(uint database, string query, out uint view);
        [DllImport("msi.dll")]
        static extern uint MsiViewExecute(uint view, uint record);
        [DllImport("msi.dll")]
        static extern uint MsiViewFetch(uint view, out uint record);
        [DllImport("msi.dll", CharSet = CharSet.Unicode)]
        static extern uint MsiRecordGetString(uint record, uint field, StringBuilder text, ref uint length);
        [DllImport("msi.dll", CharSet = CharSet.Unicode)]
        static extern int MsiGetComponentPathEx(string product, string component, string sid, uint context, StringBuilder path, ref uint length);
        [DllImport("msi.dll")]
        static extern uint MsiCloseHandle(uint handle);

        internal static bool OwnsExecutable(RegistryScanner.Installation record, string executable)
        {
            Guid id;
            if (!record.Msi || !Guid.TryParseExact(record.Key, "B", out id)) return false;
            string product = id.ToString("B").ToUpperInvariant();
            string name = Path.GetFileName(executable);
            string windowsCache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer");
            foreach (uint context in record.Scope == "当前用户" ? new uint[] { 2, 1 } : new uint[] { 4 })
            {
                string cache = SoftwareInventory.LocalPath(RegistryScanner.MsiProperty(product, context, "LocalPackage"));
                if (!cache.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) || !SoftwareStorage.Contains(windowsCache, cache)
                    || FileOps.CheckPathSafety(cache) != FileOps.PathSafety.Safe) continue;
                uint database = 0, view = 0;
                try
                {
                    // Read the key files from the system's cached database. No repair or install is requested.
                    const string query = "SELECT `File`.`FileName`, `Component`.`ComponentId` FROM `File`, `Component` "
                        + "WHERE `File`.`Component_` = `Component`.`Component` AND `File`.`File` = `Component`.`KeyPath`";
                    if (MsiOpenDatabase(cache, IntPtr.Zero, out database) != 0 || MsiDatabaseOpenView(database, query, out view) != 0
                        || MsiViewExecute(view, 0) != 0) continue;
                    for (int i = 0; i < 20000; i++)
                    {
                        uint field;
                        if (MsiViewFetch(view, out field) != 0) break;
                        try
                        {
                            string file = RecordText(field, 1);
                            if (!SoftwareInventory.Equal(file.Substring(file.LastIndexOf('|') + 1), name)) continue;
                            string component = RecordText(field, 2);
                            Guid componentId;
                            if (!Guid.TryParseExact(component, "B", out componentId)) continue;
                            uint length = 1024;
                            var installed = new StringBuilder((int)length);
                            if (MsiGetComponentPathEx(product, component, null, context, installed, ref length) == 3 // INSTALLSTATE_LOCAL
                                && SoftwareInventory.Equal(SoftwareInventory.LocalPath(installed.ToString()), executable)) return true;
                        }
                        finally { MsiCloseHandle(field); }
                    }
                }
                finally
                {
                    if (view != 0) MsiCloseHandle(view);
                    if (database != 0) MsiCloseHandle(database);
                }
            }
            return false;
        }

        static string RecordText(uint record, uint field)
        {
            uint length = 260;
            var value = new StringBuilder((int)length);
            return MsiRecordGetString(record, field, value, ref length) == 0 ? value.ToString() : "";
        }
    }
}
