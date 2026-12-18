using System;
using System.Collections.Generic;

namespace Clover
{
    /// <summary>
    /// 面板内高频内置动作的统一检索目录（零 WPF 依赖，可独立单测）。
    /// 支持中文、英文、全拼与首字母匹配，输入「收纳 / 启动项 / 体检 / 外观 / 设置 / 扫描」即可回车直达。
    /// </summary>
    static class BuiltInActions
    {
        public const string PathPrefix = "action://";
        public const string SourceLabel = "快捷动作";

        public sealed class Definition
        {
            public string Id;
            public string Title;
            public string Keywords;
        }

        static readonly Definition[] All = new Definition[]
        {
            new Definition { Id = "collect-desktop", Title = "一键收纳桌面", Keywords = "收纳 整理 清理桌面 shouna zhengli" },
            new Definition { Id = "health-check", Title = "归位体检（只读诊断）", Keywords = "体检 检查 死链 重复 诊断 tijian jiancha" },
            new Definition { Id = "startup-manager", Title = "打开启动项管理", Keywords = "启动项 自启 开机自启 qidongxiang ziqi startup" },
            new Definition { Id = "software-tab", Title = "打开软件管理", Keywords = "软件管理 卸载 路径 占用 ruanjianguanli software" },
            new Definition { Id = "desk-tab", Title = "打开桌面收纳", Keywords = "桌面收纳 临时文件 固定文件 zhuomianshouna desk" },
            new Definition { Id = "appearance", Title = "打开外观设置", Keywords = "外观 壁纸 毛玻璃 主题 waiguan bizhi zhuti theme" },
            new Definition { Id = "settings", Title = "打开系统设置", Keywords = "设置 备份 恢复 快捷键 shezhi beifen settings" },
            new Definition { Id = "rescan-apps", Title = "重新扫描应用", Keywords = "重新扫描 刷新应用 saomiao shuaxin rescan" }
        };

        public static bool IsActionPath(string path)
        {
            return !string.IsNullOrEmpty(path)
                && path.StartsWith(PathPrefix, StringComparison.OrdinalIgnoreCase);
        }

        public static string ActionIdOf(string path)
        {
            if (!IsActionPath(path)) return "";
            return path.Substring(PathPrefix.Length);
        }

        public static List<SearchResult> Match(string query)
        {
            List<SearchResult> hits = new List<SearchResult>();
            if (string.IsNullOrWhiteSpace(query)) return hits;
            string q = query.Trim();
            // 单字母 ASCII 模糊输入不让内置动作抢占高频应用位置；中文单字或 >=2 字符首字母才匹配
            if (q.Length == 1 && q[0] < 128) return hits;
            foreach (Definition def in All)
            {
                if (!SearchRanking.Matches(def.Title, q) && !MatchesKeywords(def.Keywords, q)) continue;
                hits.Add(new SearchResult
                {
                    Name = def.Title,
                    Path = PathPrefix + def.Id,
                    IsFolder = false,
                    Ext = "",
                    Source = SourceLabel,
                    RoleRank = 0
                });
            }
            return hits;
        }

        static bool MatchesKeywords(string keywords, string query)
        {
            if (string.IsNullOrEmpty(keywords)) return false;
            string[] tokens = keywords.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string token in tokens)
                if (SearchRanking.Matches(token, query)) return true;
            return false;
        }
    }
}
