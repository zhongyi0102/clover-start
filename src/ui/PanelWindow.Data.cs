using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Web.Script.Serialization;

namespace Clover
{
    /// <summary>数据层：目录/配置的加载与保存、刷新、对外接口（供 TriggerWindow 与 AppWatcher 调用）。</summary>
    partial class PanelWindow
    {
        public void AttachWatcher(AppWatcher w)
        {
            watcher = w;
        }

        public void AttachMiniBar(MiniTaskbarWindow bar)
        {
            miniBar = bar;
        }

        /// <summary>注册迷你任务栏工厂；默认关闭时不构造窗口和刷新定时器。</summary>
        public void AttachMiniBarFactory(Func<MiniTaskbarWindow> factory)
        {
            miniBarFactory = factory;
        }

        MiniTaskbarWindow EnsureMiniBar()
        {
            if (miniBar != null) return miniBar;
            if (settings == null || !settings.EffectiveMiniTaskbar) return null;
            if (miniBarFactory == null) return null;
            miniBar = miniBarFactory();
            return miniBar;
        }

        internal bool TestHasMiniBar()
        {
            return miniBar != null;
        }

        /// <summary>当前版本不创建隐藏任务列表；验收测试据此防止后台枚举复活。</summary>
        internal bool TestHiddenTaskListDormant()
        {
            return taskStack == null;
        }

        public bool CatalogHasPath(string path)
        {
            return catalog != null && catalog.ContainsPath(path);
        }

        public bool CatalogHasName(string name)
        {
            return catalog != null && catalog.ContainsName(name);
        }

        /// <summary>后台扫描完成后调用：重新读目录并刷新界面（不抛异常）。</summary>
        public void RefreshCatalogQuiet()
        {
            try
            {
                ReloadCatalog();
                if (softwareView != null) softwareView.CatalogChanged();
                if (IsDeskTab(current) || current == SoftwareCategory)
                {
                    // 应用目录变动不应重载用户正在选择/拖动的桌面内容。
                    renderedSig = "";
                    RefreshNavCountsInPlace();
                    return;
                }
                RefreshNavCountsInPlace();
                if (searchBox != null && searchBox.Text.Trim().Length > 0)
                { if (IsVisible && !panelClosed) searchResults.Search(searchBox.Text.Trim()); renderedSig = ""; return; }
                if (!TryRefreshCurrentTilesInPlace()) RenderApps();
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "刷新面板");
            }
        }

        public void Rescan()
        {
            try
            {
                // 手动重新扫描也走后台，避免界面卡住；完成后自动刷新
                Ui.Log("手动重新扫描");
                ScanService.RunAsync(baseDir, "手动", delegate(ScanResult result)
                {
                    if (result == null) return;
                    if (!result.Success)
                    {
                        Dispatcher.BeginInvoke(new Action(delegate { ShowToast("应用扫描未完成，原清单已保留"); }));
                        return;
                    }
                    CatalogPreloader.Invalidate();
                    SystemSearch.Invalidate();
                    try
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            try
                            {
                                Pinyin.ClearCache();
                                RefreshCatalogQuiet();
                                ShowToast(result.Changed ? "应用扫描完成，分类和顺序已保留" : "应用扫描完成，已重新核对启动入口");
                            }
                            catch (Exception ex) { Ui.LogError(ex, "重新扫描后刷新"); }
                        }));
                    }
                    catch (Exception ex) { Ui.LogError(ex, "重新扫描回调"); }
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show("重新扫描失败: " + ex.Message, AppBrand.Text("四叶草面板"));
            }
        }
        void ReloadCatalog()
        {
            Catalog next = CatalogPreloader.TakeOrLoad(baseDir);
            // 磁贴的事件闭包绑定 AppItem；按路径复用对象才能真正局部更新。
            if (catalog != null && next != null)
            {
                foreach (AppItem incoming in next.Apps)
                {
                    AppItem existing = catalog.Apps.Find(a => string.Equals(a.Path, incoming.Path, StringComparison.OrdinalIgnoreCase));
                    if (existing != null)
                    {
                        existing.Name = incoming.Name; existing.Category = incoming.Category;
                        existing.Source = incoming.Source; existing.Version = incoming.Version;
                        existing.Publisher = incoming.Publisher; existing.InstallDate = incoming.InstallDate;
                        existing.InstallLocation = incoming.InstallLocation; existing.Aumid = incoming.Aumid;
                        existing.InstallationTarget = incoming.InstallationTarget;
                        existing.ScannedLaunchTarget = incoming.ScannedLaunchTarget;
                        existing.Launchable = incoming.Launchable;
                        existing.LaunchExecutable = incoming.LaunchExecutable; existing.LaunchArguments = incoming.LaunchArguments;
                        existing.LaunchDirectory = incoming.LaunchDirectory; existing.EntryPurpose = incoming.EntryPurpose;
                        existing.EntryOwner = incoming.EntryOwner; existing.EntryIcon = incoming.EntryIcon;
                        existing.EntryFingerprint = incoming.EntryFingerprint; existing.EntryRevision = incoming.EntryRevision;
                        existing.AliasPaths = incoming.AliasPaths;
                        existing.AliasNames = incoming.AliasNames;
                        existing.MergedSources = incoming.MergedSources;
                        existing.DisplayQualifier = incoming.DisplayQualifier; existing.ReviewNotice = incoming.ReviewNotice;
                        existing.HasCompanionCandidate = incoming.HasCompanionCandidate; existing.PanelSuppressed = incoming.PanelSuppressed;
                        existing.EntryVariants = incoming.EntryVariants;
                        existing.DefaultEntryPath = incoming.DefaultEntryPath;
                        existing.DefaultEntryLabel = incoming.DefaultEntryLabel;
                        existing.NeedsEntryChoice = incoming.NeedsEntryChoice;
                        existing.GroupedIntoParent = incoming.GroupedIntoParent;
                    }
                }
                for (int i = 0; i < next.Apps.Count; i++)
                {
                    AppItem existing = catalog.Apps.Find(a => string.Equals(a.Path, next.Apps[i].Path, StringComparison.OrdinalIgnoreCase));
                    if (existing != null) next.Apps[i] = existing;
                }
            }
            catalog = next;
            if (tileControlPool.Count > 0 && catalog != null)
            {
                HashSet<string> alive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (AppItem a in catalog.Apps)
                    if (a != null && !string.IsNullOrEmpty(a.Path)) alive.Add(AppPaths.Normalize(a.Path));
                List<string> dead = new List<string>();
                foreach (string k in tileControlPool.Keys)
                    if (!alive.Contains(k)) dead.Add(k);
                foreach (string k in dead) tileControlPool.Remove(k);
            }
            if (usage != null) catalog.ApplyUsage(usage);
            hiddenApps = HiddenApps.Load(baseDir);
            ApplyAutomaticAppHiding();
            hiddenCats = new List<string>();   // 分类系统已下线，不再从 settings 读
            catalog.HideCategories(hiddenCats);
        }

        void ApplyAutomaticAppHiding()
        {
            if (catalog == null) return;
            if (appClassification == null) appClassification = new AppClassification(baseDir);
            if (appClassification.NeedsBaseline)
            {
                // 首次重新分类连系统搜索中的旧入口一起建立基线，避免只改面板已有条目。
                foreach (SearchResult entry in SystemSearch.Snapshot())
                    appClassification.SeedExisting(entry.Name, entry.Path);
            }
            appClassification.Apply(catalog.Apps, settings, hiddenApps);
        }

        /// <summary>
        /// 丢弃 GlassBackdrop 里缓存的自定义背景图，让下次重读。
        ///
        /// 导入新图 / 清除后必须调，否则面板还显示旧图。
        /// </summary>
        public void InvalidateCustomBackground()
        {
            try
            {
                if (glassBackdrop != null) glassBackdrop.InvalidateCustomCache();
            }
            catch (Exception ex) { Ui.LogError(ex, "刷新自定义背景"); }
        }

        /// <summary>
        /// 应用 WE 壁纸背景（`GlassMode == "we"`）。
        ///
        /// ── 只引用，不复制 ──
        ///
        /// 每次调用按「ID + 相对路径」重新定位文件。Steam 库换盘、加库、
        /// WE 更新壁纸都能自动跟上；取消订阅则定位失败 → 回退。
        ///
        /// ── 失效处理 ──
        ///
        /// 目录不存在 / 文件缺失 / 无法播放 → **静默回退内置固定图**，只记日志。
        /// 设置界面会显示「所选壁纸已不可用，请重新选择」。
        /// </summary>
        void ApplyWeBackdrop()
        {
            try
            {
                if (settings == null) return;

                bool wantWe = string.Equals(settings.GlassMode, "we", StringComparison.OrdinalIgnoreCase)
                    && EffectiveGlassOpacity > 0;

                if (!wantWe)
                {
                    if (videoBackdrop != null) videoBackdrop.Unload();
                    if (glassBackdrop != null)
                    {
                        glassBackdrop.UseWeImage = false;
                        glassBackdrop.UseCustomImage = false;
                    }
                    return;
                }

                // ---- 按 ID 定位 ----
                WallpaperEngine.Resolved res = WallpaperEngine.ResolveById(
                    settings.WeWallpaperId, settings.WeWallpaperFile, settings.WeWallpaperType);

                if (!res.Ok)
                {
                    // 回退到内置固定图；**首次**失效时提示用户（避免反复弹）
                    Ui.Log("WE 壁纸不可用，回退内置固定图: " + (res.Error ?? "未知"));
                    if (videoBackdrop != null) videoBackdrop.Unload();
                    if (glassBackdrop != null)
                    {
                        glassBackdrop.UseWeImage = false;
                        glassBackdrop.UseCustomImage = false;
                    }
                    bool firstTime = !weUnavailable;
                    weUnavailable = true;
                    if (firstTime) NotifyWeUnavailable(res.Error);
                    return;
                }

                weUnavailable = false;

                bool isVideo = string.Equals(res.Type, "video", StringComparison.OrdinalIgnoreCase);

                if (isVideo)
                {
                    // ---- video：MediaElement 播原 mp4 ----
                    if (glassBackdrop != null)
                    {
                        glassBackdrop.UseWeImage = false;
                        glassBackdrop.UseCustomImage = false;
                    }

                    if (videoBackdrop == null) return;

                    if (videoBackdrop.OnFailed == null)
                    {
                        videoBackdrop.OnFailed = delegate
                        {
                            try
                            {
                                Ui.Log("WE 视频壁纸播放失败，回退内置固定图");
                                bool wasOk = !weUnavailable;
                                weUnavailable = true;
                                if (wasOk) NotifyWeUnavailable("视频无法播放");
                            videoBackdrop.Unload();
                            glassBackdrop.InvalidateSource();
                            automaticAppearance = null; lastAnalyzedBackground = null;
                            glassBackdrop.RefreshSoon();
                            }
                            catch { }
                        };
                    }

                    videoBackdrop.SetSource(res.File);
                    videoBackdrop.ApplyPolicy(IsVisible, OverlayGate.Fullscreen, VideoBackdrop.IsOnBattery());
                }
                else
                {
                    // ---- scene：优先用 scene.pkg 里的真实贴图 ----
                    //
                    // preview.* 只是创意工坊缩略图（实测最大 1024、最小 160），
                    // 铺到面板上必然马赛克。scene.pkg 里的贴图是 2880x5120 级别。
                    //
                    // 提取失败（包损坏 / 格式不认 / 无 scene.pkg）→ 回退 preview。
                    if (videoBackdrop != null) videoBackdrop.Unload();

                    if (glassBackdrop != null)
                    {
                        glassBackdrop.BaseDir = baseDir;
                        glassBackdrop.UseCustomImage = false;

                        string hdPath = ResolveSceneHdImage(res.Dir, settings.WeWallpaperId);
                        glassBackdrop.WeImagePath = string.IsNullOrEmpty(hdPath) ? res.File : hdPath;
                        glassBackdrop.UseWeImage = true;
                        glassBackdrop.InvalidateWeCache();
                        glassBackdrop.Refresh();
                    }
                }
            }
            catch (Exception ex) { Ui.LogError(ex, "应用 WE 壁纸"); }
        }

        /// <summary>
        /// 解析 scene 壁纸的高清背景图路径。
        ///
        /// 优先从 `scene.pkg` 提取真实贴图（2880×5120 级别）并缓存到
        /// `config\background\scene-&lt;id&gt;.png`；失败返回 null，
        /// 调用方回退到同目录的 `preview.*` 缩略图。
        ///
        /// **只读 WE 目录**：提取后写的是我们自己的 config，不动原文件。
        /// </summary>
        string ResolveSceneHdImage(string wallpaperDir, string wallpaperId)
        {
            try
            {
                if (string.IsNullOrEmpty(wallpaperDir)) return null;

                string pkg = ScenePkg.FindPackage(wallpaperDir);
                if (string.IsNullOrEmpty(pkg)) return null;

                string cached = ScenePkg.ExtractToCache(baseDir, wallpaperId, pkg);
                if (!string.IsNullOrEmpty(cached) && System.IO.File.Exists(cached))
                    return cached;

                return null;
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "解析 scene 高清图");
                return null;
            }
        }
        /// <summary>
        /// 提示「WE 壁纸已不可用」。
        ///
        /// **只在首次失效时弹**（`weUnavailable` 从 false 变 true 那一刻）——
        /// 否则每次 ApplyGlassSetting 都会弹一个框，没法用。
        ///
        /// 用面板内的轻提示条（`UndoBar`）而不是 MessageBox：
        /// 这是"背景悄悄回退了"的通知，不该打断用户当前操作。
        /// </summary>
        void NotifyWeUnavailable(string reason)
        {
            try
            {
                string title = settings == null ? "" : (settings.WeWallpaperTitle ?? "");
                string msg = string.IsNullOrEmpty(title)
                    ? "所选壁纸已不可用，已回退内置背景"
                    : ("所选壁纸「" + title + "」已不可用，已回退内置背景");

                Ui.Log("WE 壁纸失效提示: " + msg + (string.IsNullOrEmpty(reason) ? "" : "（" + reason + "）"));

                UndoBar generalBar = EnsureGeneralUndoBar();
                if (generalBar != null) generalBar.Show(msg, null);
            }
            catch (Exception ex) { Ui.LogError(ex, "提示 WE 壁纸失效"); }
        }

        /// <summary>上次应用 WE 壁纸时是否失败（供设置界面显示提示）。</summary>
        public bool WeWallpaperUnavailable
        {
            get { return weUnavailable; }
        }

        bool weUnavailable;

        /// <summary>
        /// custom 模式的视频背景（`config\background\custom-video.*`，本地复制的那份）。
        ///
        /// 与 WE 引用模式不同：这里的文件已经复制到程序目录，不依赖外部软件。
        /// </summary>
        void ApplyVideoBackdrop()
        {
            try
            {
                if (videoBackdrop == null) return;

                bool wantVideo = settings != null
                    && string.Equals(settings.GlassMode, "custom", StringComparison.OrdinalIgnoreCase)
                    && EffectiveGlassOpacity > 0;

                string vid = wantVideo ? BackgroundStore.FindVideo(baseDir) : null;

                if (string.IsNullOrEmpty(vid))
                {
                    videoBackdrop.Unload();
                    return;
                }

                if (videoBackdrop.OnFailed == null)
                {
                    videoBackdrop.OnFailed = delegate
                    {
                        try
                        {
                            Ui.Log("视频背景不可用，回退到静态图");
                            try
                            {
                                UndoBar generalBar = EnsureGeneralUndoBar();
                                if (generalBar != null)
                                    generalBar.Show("视频背景无法播放，已回退内置背景", null);
                            }
                            catch { }
                            if (videoBackdrop != null) videoBackdrop.Unload();
                            if (glassBackdrop != null) glassBackdrop.Refresh();
                        }
                        catch { }
                    };
                }

                videoBackdrop.SetSource(vid);
                videoBackdrop.ApplyPolicy(IsVisible, OverlayGate.Fullscreen, VideoBackdrop.IsOnBattery());
            }
            catch (Exception ex) { Ui.LogError(ex, "应用视频背景"); }
        }

        /// <summary>
        /// 应用背景暗度遮罩。
        ///
        /// 值域 0~60（%），映射成 Border.Opacity 的 0~0.6。
        /// **只改一个属性**，不重算毛玻璃 → 拖滑块能即时看到效果。
        /// </summary>
        public void ApplyDarkness()
        {
            try
            {
                if (darkOverlay == null) return;

                double d = settings == null || settings.AutoAppearance ? 0 : settings.GlassDarkness;
                if (d < 0) d = 0;
                if (d > 60) d = 60;

                // 毛玻璃整体关闭时不需要遮罩
                bool glassOn = settings != null && settings.GlassOpacity > 0;

                darkOverlay.Opacity = glassOn ? (d / 100.0) : 0;
                darkOverlay.Visibility = (glassOn && d > 0)
                    ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception ex) { Ui.LogError(ex, "应用背景暗度"); }
        }

        /// <summary>按当前状态刷新视频的播放/暂停（面板显示隐藏、全屏切换时调）。</summary>
        public void RefreshVideoPolicy()
        {
            try
            {
                if (videoBackdrop == null) return;
                videoBackdrop.ApplyPolicy(IsVisible, OverlayGate.Fullscreen, VideoBackdrop.IsOnBattery());
            }
            catch { }
        }

        /// <summary>切换“启用迷你任务栏”后调用：关掉时清空并隐藏整条迷你任务栏。</summary>
        public void ApplyMiniTaskbarSetting()
        {
            try
            {
                bool enabled = settings != null && settings.EffectiveMiniTaskbar;
                MiniTaskbarWindow bar = enabled ? EnsureMiniBar() : miniBar;
                if (bar == null) return;
                bar.Enabled = enabled;   // 安全模式下自动为 false
                if (!bar.Enabled) bar.Clear();
                OverlayGate.Refresh();
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "应用迷你任务栏开关");
            }
        }

        /// <summary>
        /// 外观窗口拖动滑块时的**轻量预览**。
        ///
        /// 与 ApplyGlassSetting 的区别：
        ///   · 只重跑 Attach（合成），**不重新截屏**（cached 原图还在）
        ///   · 不写盘（写盘由调用方在松手时做）
        ///   · 异常只写日志，绝不抛给界面
        ///
        /// 为什么这样够快：外观参数（blur/tint/brightness）只影响 Attach 阶段，
        /// 而截屏结果缓存在 glassBackdrop.cached 里。所以拖动滑块时
        /// 每次只花几毫秒重新合成，不是 50-150ms 重新截屏。
        /// </summary>
        /// <summary>当前文字保底的补偿 alpha（0 = 未补偿）。供外观窗口显示提示用。</summary>
        public double CurrentGuardAlpha
        {
            get { try { return glassBackdrop == null ? 0 : glassBackdrop.GuardAlpha; } catch { return 0; } }
        }

        public void ApplyGlassPreview()
        {
            try
            {
                if (glassBackdrop == null || settings == null) return;

                InjectGlassParams();

                // 浓度 0 → 关掉玻璃（与正式路径一致）
                if (EffectiveGlassOpacity <= 0)
                {
                    glassBackdrop.Clear();
                    glassBackdrop.OpacityPercent = 0;
                    ApplyGlassTint();
                    return;
                }

                glassBackdrop.OpacityPercent = EffectiveGlassOpacity;
                glassBackdrop.CornerRadius = Ui.R.Lg;
                ApplyGlassTint();

                // 关键：直接 Refresh 会走「重截」分支吗？
                // 不会 —— Refresh 里先比 cacheKey，条件没变就只调 Attach。
                // 所以这里调 Refresh 是安全的，开销只有合成那几毫秒。
                if (IsVisible) glassBackdrop.Refresh();
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "毛玻璃预览");
            }
        }

        /// <summary>
        /// 把 settings 里的外观参数注入 GlassBackdrop。启动、显示、切主题与
        /// 设置预览都走这里，参数只影响合成，不需要重新截屏。
        /// </summary>
        void InjectGlassParams()
        {
            try
            {
                if (glassBackdrop == null || settings == null) return;

                glassBackdrop.BlurRadius = settings.GlassBlur;
                glassBackdrop.TintStrength = settings.GlassTintStrength / 100.0;
                glassBackdrop.Brightness = settings.GlassBrightness;
                glassBackdrop.ContrastGuardEnabled = settings.TextContrastGuard;

                // 染色色：空 = 用强调色（改动前的行为）
                byte tr, tg, tb;
                if (!string.IsNullOrEmpty(settings.GlassTint)
                    && Settings.TryParseHexColor(settings.GlassTint, out tr, out tg, out tb))
                {
                    glassBackdrop.TintColor = System.Windows.Media.Color.FromRgb(tr, tg, tb);
                }
                else
                {
                    glassBackdrop.TintColor = null;   // 用 Ui.Accent
                }
                ConfigureAutomaticAppearance();
            }
            catch { }
        }

        /// <summary>切换毛玻璃设置后立即应用；关闭时主动卸下背景层。</summary>
        public void ApplyGlassSetting()
        {
            try
            {
                if (glassBackdrop == null) return;

                // 先同步背景模式（fixed / screen）—— 它决定 OpacityPercent 之外
                // 的另一半行为：读固定图还是截屏。
                glassBackdrop.FollowWallpaper = settings != null
                    && string.Equals(settings.GlassMode, "screen", StringComparison.OrdinalIgnoreCase);

                // 自定义图模式：读 config\background\custom.*（缺失会自动回退内置固定图）
                glassBackdrop.BaseDir = baseDir;
                glassBackdrop.UseCustomImage = settings != null
                    && string.Equals(settings.GlassMode, "custom", StringComparison.OrdinalIgnoreCase);

                // ---- 视频背景（模式互斥）----
                //
                // WE 模式与 custom 模式必须二选一：
                // 以前先 ApplyWeBackdrop() 成功挂上 WE 视频，紧接着又无条件
                // ApplyVideoBackdrop()；后者发现不是 custom 模式便 Unload()，
                // 于是出现"提示已选用，但背景完全没变化"。
                if (settings != null
                    && string.Equals(settings.GlassMode, "we", StringComparison.OrdinalIgnoreCase))
                {
                    ApplyWeBackdrop();
                }
                else
                {
                    ApplyVideoBackdrop();
                }

                // ---- 背景暗度遮罩（所有模式通用）----
                ApplyDarkness();

                // 外观参数注入（抽成独立方法，启动/切主题/改设置三条路径都调）
                InjectGlassParams();

                if (EffectiveGlassOpacity <= 0)
                {
                    glassBackdrop.Clear();
                    glassBackdrop.OpacityPercent = 0;
                    ApplyGlassTint();     // 底色恢复不透明
                    return;
                }

                glassBackdrop.OpacityPercent = EffectiveGlassOpacity;
                glassBackdrop.CornerRadius = Ui.R.Lg;
                ApplyGlassTint();         // 底色改半透明

                // 面板没显示时先记下设置，等 ShowPanel 再取背景
                if (IsVisible) RefreshGlassSoon(50);

                // 层级保险：GlassBackdrop.Attach 可能把毛玻璃层插到视频前面
                if (videoBackdrop != null) videoBackdrop.VerifyLayer();
            }
            catch (Exception ex)
            {
                Ui.LogError(ex, "应用毛玻璃设置");
            }
        }
        /// <summary>测试用：当前视频是否被策略暂停。</summary>
        internal bool TestVideoIsPaused()
        {
            try { return videoBackdrop != null && videoBackdrop.IsPaused; }
            catch { return false; }
        }

    }
}
