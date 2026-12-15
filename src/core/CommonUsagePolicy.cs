using System;
using System.Collections.Generic;

namespace Clover
{
    /// <summary>Eligibility only: page rendering and controls never belong in this policy.</summary>
    static class CommonUsagePolicy
    {
        public static bool CanPin(AppItem app)
        {
            return app != null && !app.Hidden && !app.ExcludedEntry && app.Role == AppRole.User
                && !app.LowValue && !string.IsNullOrEmpty(app.Path);
        }

        public static bool IsPinned(List<string> pins, string path)
        {
            return pins != null && !string.IsNullOrEmpty(path) && pins.Exists(p =>
                string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        }

        // Keep order, normalize duplicates only for this entry, never change usage history.
        public static bool SetPinned(List<string> pins, string path, bool pinned)
        {
            if (pins == null || string.IsNullOrEmpty(path)) return false;
            if (pinned && IsPinned(pins, path)) return false;
            int removed = pins.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            if (pinned) pins.Add(path);
            return pinned || removed > 0;
        }

        public static bool IsEligible(AppItem app, long dismissedAt, long nowTicks)
        {
            return IsEligible(app, dismissedAt, nowTicks, 3);
        }

        public static bool IsEligible(AppItem app, long dismissedAt, long nowTicks, int retentionDays)
        {
            if (!CanPin(app) || app.Usage <= 0) return false;
            if (dismissedAt > 0 && app.LastUsed <= dismissedAt) return false;
            if (retentionDays <= 0) return app.LastUsed > 0 && app.LastUsed <= nowTicks;
            long windowTicks = retentionDays == 3 ? UsageStore.RecentWindowTicks : TimeSpan.FromDays(retentionDays).Ticks;
            return app.LastUsed > nowTicks - windowTicks && app.LastUsed <= nowTicks;
        }
    }
}
