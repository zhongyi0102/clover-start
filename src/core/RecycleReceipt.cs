using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Principal;
using System.Text;

namespace Clover
{
    // $I is read-only evidence. Never infer a recycled item from its display name.
    public sealed class RecycleReceipt
    {
        public string OriginalPath;
        public string MetadataPath;
        public string PayloadPath;
        public long DeletedUtcTicks;
        public long Size;

        public void Store(Dictionary<string, object> record)
        {
            record["recycleMetadata"] = MetadataPath;
            record["recyclePayload"] = PayloadPath;
            record["recycleTime"] = DeletedUtcTicks;
            record["recycleSize"] = Size;
        }

        public static RecycleReceipt FromRecord(Dictionary<string, object> record)
        {
            try
            {
                return new RecycleReceipt { OriginalPath = Convert.ToString(record["lnkPath"]),
                    MetadataPath = Convert.ToString(record["recycleMetadata"]), PayloadPath = Convert.ToString(record["recyclePayload"]),
                    DeletedUtcTicks = Convert.ToInt64(record["recycleTime"]), Size = Convert.ToInt64(record["recycleSize"]) };
            }
            catch { return null; }
        }

        internal static RecycleReceipt Read(string metadata)
        {
            try
            {
                if (!Path.GetFileName(metadata).StartsWith("$I", StringComparison.OrdinalIgnoreCase)) return null;
                using (FileStream stream = new FileStream(metadata, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                using (BinaryReader reader = new BinaryReader(stream, Encoding.Unicode))
                {
                    if (stream.Length < 26 || stream.Length > 65536) return null;
                    long version = reader.ReadInt64(), size = reader.ReadInt64(), time = reader.ReadInt64();
                    if (size < 0) return null;
                    int bytes;
                    if (version == 1) bytes = (int)(stream.Length - 24);
                    else if (version == 2)
                    {
                        int characters = reader.ReadInt32();
                        if (characters <= 0 || characters > 32760) return null;
                        bytes = checked(characters * 2);
                    }
                    else return null;
                    if (bytes > stream.Length - stream.Position || bytes % 2 != 0) return null;
                    string original = Encoding.Unicode.GetString(reader.ReadBytes(bytes)).TrimEnd('\0');
                    if (!Path.IsPathRooted(original) || original.IndexOf('\0') >= 0) return null;
                    return new RecycleReceipt { OriginalPath = Path.GetFullPath(original),
                        MetadataPath = metadata,
                        PayloadPath = Path.Combine(Path.GetDirectoryName(metadata), "$R" + Path.GetFileName(metadata).Substring(2)),
                        DeletedUtcTicks = DateTime.FromFileTimeUtc(time).Ticks, Size = size };
                }
            }
            catch { return null; }
        }

        internal static RecycleReceipt FromPayload(string originalPath, string payloadPath)
        {
            try
            {
                if (string.IsNullOrEmpty(originalPath) || string.IsNullOrEmpty(payloadPath)) return null;
                string name = Path.GetFileName(payloadPath);
                if (string.IsNullOrEmpty(name) || !name.StartsWith("$R", StringComparison.OrdinalIgnoreCase)) return null;
                string metadata = Path.Combine(Path.GetDirectoryName(payloadPath), "$I" + name.Substring(2));
                RecycleReceipt receipt = Read(metadata);
                if (receipt == null || !SamePath(receipt.OriginalPath, originalPath)
                    || !SamePath(receipt.PayloadPath, payloadPath) || !receipt.IsCurrent()) return null;
                return receipt;
            }
            catch { return null; }
        }

        internal bool IsCurrent()
        {
            RecycleReceipt current = Read(MetadataPath);
            return current != null && SamePath(current.OriginalPath, OriginalPath)
                && SamePath(current.PayloadPath, PayloadPath) && current.DeletedUtcTicks == DeletedUtcTicks
                && current.Size == Size && (File.Exists(PayloadPath) || Directory.Exists(PayloadPath));
        }

        internal static bool SamePath(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        internal static RecycleReceipt Match(string path, DateTime start, DateTime end, IEnumerable<RecycleReceipt> candidates)
        {
            RecycleReceipt found = null;
            foreach (RecycleReceipt candidate in candidates)
            {
                if (candidate == null || !SamePath(candidate.OriginalPath, path)
                    || candidate.DeletedUtcTicks < start.Ticks || candidate.DeletedUtcTicks > end.Ticks) continue;
                if (found != null) return null; // Ambiguous identity: never guess newest.
                found = candidate;
            }
            return found;
        }

        internal static List<RecycleReceipt> Capture(List<string> paths, DateTime start, DateTime end)
        {
            List<RecycleReceipt> candidates = new List<RecycleReceipt>();
            try
            {
                string sid = WindowsIdentity.GetCurrent().User.Value;
                HashSet<string> roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string path in paths) roots.Add(Path.GetPathRoot(path));
                foreach (string root in roots)
                {
                    string bin = Path.Combine(root, "$Recycle.Bin", sid);
                    if (!Directory.Exists(bin)) continue;
                    int count = 0;
                    foreach (string metadata in Directory.EnumerateFiles(bin, "$I*", SearchOption.TopDirectoryOnly))
                    {
                        if (++count > 10000) return new List<RecycleReceipt>();
                        RecycleReceipt candidate = Read(metadata);
                        if (candidate != null) candidates.Add(candidate);
                    }
                }
            }
            catch { return new List<RecycleReceipt>(); }
            List<RecycleReceipt> result = new List<RecycleReceipt>();
            foreach (string path in paths)
            {
                RecycleReceipt match = Match(path, start, end, candidates);
                if (match != null && match.IsCurrent()) result.Add(match);
            }
            return result;
        }
    }
}
