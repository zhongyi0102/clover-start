using System;
using System.Collections.Generic;
using System.IO;

namespace Clover
{
    /// <summary>
    /// 从单个已收纳文件快速沉淀「按扩展名归类」的桌面整理规则（纯 Core，无 WPF 依赖）。
    /// 支持自动去重与合并到同目标的已有扩展名规则，避免规则列表膨胀。
    /// </summary>
    public static class DeskRuleQuickBuilder
    {
        public sealed class Result
        {
            public bool Saved;
            public bool Added;
            public bool Merged;
            public string Extension = "";
            public string TargetDesk = "";
            public string Message = "";
        }

        public static string NormalizeExtension(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return "";
            try
            {
                string ext = Path.GetExtension(filePath.Trim());
                if (string.IsNullOrWhiteSpace(ext)) return "";
                ext = ext.Trim().ToLowerInvariant();
                if (!ext.StartsWith(".")) ext = "." + ext;
                return ext.Length > 1 ? ext : "";
            }
            catch { return ""; }
        }

        public static bool IsBlockedExtension(string ext)
        {
            if (string.IsNullOrEmpty(ext)) return true;
            return string.Equals(ext, ".lnk", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".url", StringComparison.OrdinalIgnoreCase);
        }

        public static Result AddExtensionRule(string baseDir, string filePath, string targetDeskName)
        {
            Result res = new Result();
            string ext = NormalizeExtension(filePath);
            string target = (targetDeskName ?? "").Trim();
            res.Extension = ext;
            res.TargetDesk = target;

            if (string.IsNullOrEmpty(ext))
            {
                res.Message = "该文件没有扩展名，无法按扩展名生成规则。";
                return res;
            }
            if (IsBlockedExtension(ext))
            {
                res.Message = "快捷方式（" + ext + "）不支持按扩展名批量归类，以免误收桌面应用入口。";
                return res;
            }
            if (string.IsNullOrEmpty(target))
            {
                res.Message = "未指定有效的目标收纳分类。";
                return res;
            }

            DesktopOrganizeRules store = DesktopOrganizeRules.Load(baseDir);
            DesktopOrganizeRule mergeCandidate = null;

            foreach (DesktopOrganizeRule rule in store.Items)
            {
                if (rule == null || !rule.Enabled) continue;
                if (rule.Action != DesktopRuleAction.Move) continue;
                if (rule.TargetKind != DesktopRuleTargetKind.Desk) continue;
                if (!string.Equals((rule.Target ?? "").Trim(), target, StringComparison.OrdinalIgnoreCase)) continue;
                if (!IsPureExtensionRule(rule)) continue;

                List<string> exts = SplitExtensions(rule.Extensions);
                if (ContainsExtension(exts, ext))
                {
                    res.Saved = true;
                    res.Message = "已有整理规则覆盖 " + ext + " → 「" + target + "」。";
                    return res;
                }
                if (mergeCandidate == null) mergeCandidate = rule;
            }

            if (mergeCandidate != null)
            {
                List<string> exts = SplitExtensions(mergeCandidate.Extensions);
                exts.Add(ext);
                mergeCandidate.Extensions = string.Join(", ", exts.ToArray());
                res.Merged = true;
            }
            else
            {
                if (store.Items.Count >= DesktopOrganizeRules.MaxRules)
                {
                    res.Message = "整理规则数量已达上限（" + DesktopOrganizeRules.MaxRules + " 条）。";
                    return res;
                }
                DesktopOrganizeRule created = new DesktopOrganizeRule
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = "按后缀归入 " + target,
                    Enabled = true,
                    NamePattern = "*",
                    Extensions = ext,
                    Action = DesktopRuleAction.Move,
                    TargetKind = DesktopRuleTargetKind.Desk,
                    Target = target
                };
                store.Items.Add(created);
                res.Added = true;
            }

            string err;
            if (!store.Save(out err))
            {
                res.Saved = false;
                res.Added = false;
                res.Merged = false;
                res.Message = "保存整理规则失败：" + (string.IsNullOrEmpty(err) ? "未知错误" : err);
                return res;
            }

            res.Saved = true;
            res.Message = res.Merged
                ? "已将 " + ext + " 合并到「" + target + "」的整理规则。"
                : "已新建整理规则：" + ext + " → 「" + target + "」。";
            return res;
        }

        static bool IsPureExtensionRule(DesktopOrganizeRule rule)
        {
            string pattern = (rule.NamePattern ?? "").Trim();
            if (pattern.Length > 0 && pattern != "*") return false;
            if (rule.MinSizeBytes >= 0 || rule.MaxSizeBytes >= 0) return false;
            if (!string.IsNullOrWhiteSpace(rule.ModifiedAfter)) return false;
            if (!string.IsNullOrWhiteSpace(rule.ModifiedBefore)) return false;
            return !string.IsNullOrWhiteSpace(rule.Extensions);
        }

        static List<string> SplitExtensions(string raw)
        {
            List<string> list = new List<string>();
            if (string.IsNullOrWhiteSpace(raw)) return list;
            string[] parts = raw.Split(new char[] { ',', ';', ' ', '\t', '，', '；' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string part in parts)
            {
                string s = part.Trim().ToLowerInvariant();
                if (s.Length == 0) continue;
                if (!s.StartsWith(".")) s = "." + s;
                if (!ContainsExtension(list, s)) list.Add(s);
            }
            return list;
        }

        static bool ContainsExtension(List<string> list, string ext)
        {
            foreach (string item in list)
                if (string.Equals(item, ext, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }
}
