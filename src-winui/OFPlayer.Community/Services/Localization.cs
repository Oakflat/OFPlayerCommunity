namespace OFPlayer_WinUI.Services;

/// <summary>
/// Localization strings are read explicitly by each surface and refreshed on
/// <see cref="Localization.LanguageChanged"/>. English and Simplified Chinese
/// retain the typed source table; Japanese, French and German use embedded JSON
/// catalogs with exact key and named-parameter validation.
/// </summary>
public static partial class Localization
{
    /// <summary>`system` | `en` | `zh-CN` | `ja` | `fr` | `de` — the same domain as the old LanguageOption.</summary>
    public static event Action? LanguageChanged;

    private static string preference = "system";

    /// <summary>Raised when the active language changes so views can re-read strings.</summary>
    public static string Preference => preference;

    /// <summary>
    /// The language actually in effect. `system` resolves from the OS UI language,
    /// matching the old client's getResolvedLocalePreference behavior.
    /// </summary>
    public static string Resolved => Resolve(preference, System.Globalization.CultureInfo.CurrentUICulture);

    public static System.Globalization.CultureInfo Culture => preference == "system"
        ? System.Globalization.CultureInfo.CurrentCulture
        : System.Globalization.CultureInfo.GetCultureInfo(Resolved switch
    {
        "ja" => "ja-JP", "fr" => "fr-FR", "de" => "de-DE", "zh-CN" => "zh-CN", _ => "en-US",
    });

    public static string Resolve(string value, System.Globalization.CultureInfo systemCulture) => value switch
    {
        "en" or "zh-CN" or "ja" or "fr" or "de" => value,
        _ => systemCulture.TwoLetterISOLanguageName.ToLowerInvariant() switch
        {
            "zh" => "zh-CN", "ja" => "ja", "fr" => "fr", "de" => "de", _ => "en",
        },
    };

    public static bool IsChinese => Resolved == "zh-CN";

    /// <summary>Applies a language preference. Unknown values keep the current language.</summary>
    public static void ApplyPreference(string? value)
    {
        var next = value is "system" or "en" or "zh-CN" or "ja" or "fr" or "de" ? value : preference;

        if (next == preference)
        {
            return;
        }

        preference = next;
        LanguageChanged?.Invoke();
    }

    /// <summary>
    /// Looks up <paramref name="key"/>. An unknown key returns the key itself — visible
    /// in the UI rather than silently blank, which makes a missed string obvious.
    /// </summary>
    public static string Get(string key)
    {
        if (!Strings.TryGetValue(key, out var entry))
        {
            return key;
        }

        return Resolved switch
        {
            "zh-CN" => entry.Zh,
            "ja" or "fr" or "de" => AdditionalLocales.Value[Resolved][key],
            _ => entry.En,
        };
    }

    public static string Format(string key, params (string Name, string Value)[] arguments)
    {
        var text = Get(key);

        foreach (var (name, value) in arguments)
        {
            text = text.Replace("{" + name + "}", value, StringComparison.Ordinal);
        }

        return text;
    }

    private readonly record struct Entry(string En, string Zh);

    private static readonly Dictionary<string, Entry> Strings = CreateStrings();

    private static Dictionary<string, Entry> CreateStrings()
    {
        var strings = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["video.endSessionFirst"] = new("End shared listening or remote playback before playing a video.", "结束一起听或远程播放会话后再播放视频。"),
            ["video.openFailed"] = new("Video couldn't be opened. Try again.", "视频暂时无法打开，请重试。"),
            ["app.alreadyRunning"] = new("OFPlayer is already open. Please use the existing window.", "OFPlayer 已打开，请使用已有窗口。"),
            ["sidebar.libraries.local"] = new("Local Library", "本机曲库"),
            ["sidebar.librarySection"] = new("Libraries", "曲库"),
            // ---- 设置导航 / 分类 ----
            ["settings.title"] = new("Settings", "设置"),
            ["settings.category.appearance"] = new("Appearance", "外观"),
            ["settings.category.playback"] = new("Playback", "播放"),
            ["settings.category.privacy"] = new("Privacy", "隐私"),
            ["settings.category.about"] = new("About & privacy", "关于与隐私"),

            ["settings.general.on"] = new("On", "开"),
            ["settings.general.off"] = new("Off", "关"),

            // ---- 外观 ----
            ["settings.appearance.theme"] = new("Theme", "主题"),
            ["settings.appearance.theme.system"] = new("Follow system", "跟随系统"),
            ["settings.appearance.theme.light"] = new("Light", "浅色"),
            ["settings.appearance.theme.dark"] = new("Dark", "深色"),
            ["settings.appearance.christmas"] = new("Christmas theme", "圣诞主题"),
            ["settings.appearance.christmas.hint"] = new(
                "Turns on automatically from December 1 to 26. Turn it off anytime or preview it year-round.",
                "12 月 1 日至 26 日自动开启；可随时关闭，或在非节日手动预览。"),
            ["settings.appearance.christmas.badge"] = new("Christmas", "圣诞"),
            ["settings.appearance.language"] = new("Language", "语言"),
            ["settings.appearance.language.system"] = new("Follow system", "跟随系统"),
            ["settings.appearance.language.en"] = new("English", "English"),
            ["settings.appearance.language.zh-CN"] = new("简体中文", "简体中文"),
            ["settings.appearance.taskbar"] = new("Taskbar in immersive view", "沉浸模式下的任务栏"),
            ["settings.appearance.taskbar.show"] = new("Show taskbar", "显示任务栏"),
            ["settings.appearance.taskbar.hide"] = new("Hide taskbar", "隐藏任务栏"),
            ["settings.appearance.taskbar.hint"] = new(
                "Hiding it lets the immersive view fill the whole screen.",
                "隐藏后，沉浸模式会占满整个屏幕。"),
            ["settings.appearance.smartPlaylists"] = new("Smart playlists", "智能歌单"),
            ["settings.appearance.smartPlaylists.expanded"] = new("Expanded", "展开"),
            ["settings.appearance.smartPlaylists.collapsed"] = new("Collapsed", "收起"),
            ["settings.appearance.smartPlaylists.hint"] = new("When collapsed, point at them or tap to open.", "收起后，指到或轻点即可展开。"),
            ["settings.appearance.capsule"] = new("Lyric capsule", "歌词胶囊"),
            ["settings.appearance.capsule.hint"] = new("Changes show on the desktop capsule right away.", "改动会立刻显示在桌面的歌词胶囊上。"),
            ["settings.appearance.capsule.theme"] = new("Theme", "主题"),
            ["settings.appearance.capsule.theme.dark"] = new("Dark", "深色"),
            ["settings.appearance.capsule.theme.light"] = new("Light", "浅色"),
            ["settings.appearance.capsule.theme.cover"] = new("Cover tint", "封面色调"),
            ["settings.appearance.capsule.accent"] = new("Accent color", "强调色"),
            ["settings.appearance.capsule.accent.hint"] = new("Used for progress, the waveform and the play button.", "用于进度、波形和播放按钮。"),
            ["settings.appearance.capsule.accent.cover"] = new("Follow cover", "跟随封面"),
            ["settings.appearance.capsule.accent.blue"] = new("Brand blue", "品牌蓝"),
            ["settings.appearance.capsule.accent.coral"] = new("Coral", "珊瑚"),
            ["settings.appearance.capsule.accent.teal"] = new("Teal", "青绿"),
            ["settings.appearance.capsule.accent.amber"] = new("Amber", "琥珀"),
            ["settings.appearance.capsule.accent.lavender"] = new("Lavender", "薰衣草"),
            ["settings.appearance.capsule.opacity"] = new("Opacity", "不透明度"),
            ["settings.appearance.capsule.spin"] = new("Spinning record", "唱片旋转"),
            ["settings.appearance.capsule.spin.hint"] = new("The cover turns slowly while playing and stops when paused.", "播放时封面缓慢转动，暂停时停下。"),
            ["settings.appearance.capsule.fontSize"] = new("Text size", "字号"),
            ["settings.appearance.capsule.fontSize.small"] = new("Small", "小"),
            ["settings.appearance.capsule.fontSize.medium"] = new("Medium", "中"),
            ["settings.appearance.capsule.fontSize.large"] = new("Large", "大"),
            ["settings.appearance.capsule.secondLine"] = new("Second line", "第二行"),
            ["settings.appearance.capsule.secondLine.hint"] = new("Songs without a translation show the artist and title.", "没有翻译的歌曲会显示艺术家与歌名。"),
            ["settings.appearance.capsule.secondLine.meta"] = new("Artist and title", "艺术家与歌名"),
            ["settings.appearance.capsule.secondLine.next"] = new("Next line", "下一句"),
            ["settings.appearance.capsule.secondLine.translation"] = new("Translation", "翻译"),
            ["settings.appearance.capsule.secondLine.none"] = new("Don't show", "不显示"),
            ["settings.appearance.capsule.align"] = new("Alignment", "对齐"),
            ["settings.appearance.capsule.align.left"] = new("Left", "靠左"),
            ["settings.appearance.capsule.align.center"] = new("Center", "居中"),
            ["settings.appearance.capsule.wave"] = new("Waveform", "波形"),
            ["settings.appearance.capsule.wave.hint"] = new("Echo: the last few seconds of loudness drift to the left.", "回声：最近几秒的响度向左流走。"),
            ["settings.appearance.capsule.wave.echo"] = new("Echo", "回声"),
            ["settings.appearance.capsule.wave.spectrum"] = new("Spectrum", "频谱"),
            ["settings.appearance.capsule.wave.off"] = new("Off", "关闭"),
            ["settings.appearance.capsule.width"] = new("Width", "宽度"),
            ["settings.appearance.capsule.width.hint"] = new("Follow lyrics: the capsule widens and narrows with each line.", "跟随歌词：胶囊随每句歌词伸缩。"),
            ["settings.appearance.capsule.width.line"] = new("Follow lyrics", "跟随歌词"),
            ["settings.appearance.capsule.width.fixed"] = new("Fixed", "固定"),
            ["settings.appearance.capsule.controls"] = new("Playback buttons", "控制按钮"),
            ["settings.appearance.capsule.controls.hover"] = new("Show on hover", "悬停显示"),
            ["settings.appearance.capsule.controls.always"] = new("Always show", "始终显示"),
            ["settings.appearance.capsule.whenPaused"] = new("When paused", "暂停时"),
            ["settings.appearance.capsule.whenPaused.keep"] = new("Keep as is", "保持"),
            ["settings.appearance.capsule.whenPaused.mini"] = new("Shrink to cover", "收起为封面"),
            ["settings.appearance.capsule.reset"] = new("Default position", "恢复默认位置"),
            ["settings.appearance.capsule.reset.hint"] = new("Moves the capsule back to the top center of the main screen.", "回到主屏幕顶部居中。"),
            ["settings.appearance.capsule.reset.action"] = new("Restore", "恢复"),
            ["settings.appearance.backdrop"] = new("Content background", "内容区背景"),
            ["settings.appearance.backdrop.hint"] = new("Changes only the pages on the right. The sidebar and title bar keep the system's frosted glass.", "只改变右侧的内容区，侧栏和标题栏保持系统的毛玻璃。"),
            ["settings.appearance.backdrop.kind"] = new("Background", "背景"),
            ["settings.appearance.backdrop.kind.plain"] = new("Plain", "纯净"),
            ["settings.appearance.backdrop.kind.cover"] = new("Album art glow", "封面氛围"),
            ["settings.appearance.backdrop.kind.image"] = new("Your picture", "自选图片"),
            ["settings.appearance.backdrop.kind.cover.hint"] = new("Takes its colours from the artwork of the song that's playing.", "取正在播放歌曲的封面色彩。"),
            ["settings.appearance.backdrop.kind.image.paused"] = new("Shown as album art glow until Pro is active again. Your picture is kept.", "Pro 恢复前先显示为封面氛围，图片会一直保留。"),
            ["settings.appearance.backdrop.image"] = new("Picture", "图片"),
            ["settings.appearance.backdrop.image.none"] = new("No picture chosen yet.", "还没有选择图片。"),
            ["settings.appearance.backdrop.image.choose"] = new("Choose…", "选择图片"),
            ["settings.appearance.backdrop.image.change"] = new("Change", "换一张"),
            ["settings.appearance.backdrop.image.failed"] = new("This picture can't be used. Try another one.", "这张图片无法使用，请换一张。"),
            ["settings.appearance.backdrop.strength"] = new("Background strength", "背景浓淡"),
            ["settings.appearance.backdrop.blur"] = new("Blur", "模糊"),
            ["settings.appearance.backdrop.bar"] = new("Playback bar transparency", "播放栏通透度"),
            ["settings.appearance.backdrop.bar.hint"] = new("Higher lets more of the songs beneath show through.", "数值越高，越能透出下方的歌曲。"),
            ["settings.appearance.backdrop.preview"] = new("You're previewing a Pro look. Get Pro to keep it.", "正在预览 Pro 外观。购买 Pro 后会一直保留。"),
            ["settings.appearance.backdrop.preview.revert"] = new("Switch back", "换回原来的"),

            // ---- 播放 ----
            ["settings.playback.rememberVolume"] = new("Remember volume between sessions", "下次启动时沿用这个音量"),
            ["settings.playback.volume"] = new("Volume", "音量"),
            ["settings.playback.output"] = new("Output device", "输出设备"),
            ["settings.playback.audioEngine"] = new("Output method", "输出方式"),
            ["settings.playback.audioEngine.default"] = new("System shared output", "系统共享输出"),
            ["settings.playback.audioEngine.xaudio2"] = new("XAudio2 (system default device)", "XAudio2（系统默认设备）"),
            ["settings.playback.audioEngine.exclusive"] = new("WASAPI exclusive (local only)", "WASAPI 独占（仅本地）"),
            ["settings.playback.audioEngine.exclusiveHint"] = new("Available for local tracks on the system default output device.", "仅适用于本地曲目，使用系统默认输出设备。"),
            ["settings.playback.audioEngine.exclusiveFallback"] = new("Exclusive output could not open, so system shared output is in use.", "独占输出未能打开，已改用系统共享输出。"),
            ["settings.playback.audioEngine.unavailable"] = new("Unavailable", "不可用"),
            ["settings.playback.audioEngine.noOutput"] = new("No audio playing right now", "当前未在播放音频"),
            ["settings.playback.audioEngine.loading"] = new("Reading output status…", "正在读取输出状态…"),
            ["settings.playback.audioEngine.active"] = new("In use: {name}", "正在使用：{name}"),
            ["settings.playback.audioEngine.failed"] = new("Switch failed", "切换失败"),

            // ---- 隐私 / 诊断 ----
            ["settings.privacy.telemetry"] = new("Automatic diagnostics", "自动诊断"),
            ["settings.privacy.telemetry.allow"] = new("Allow", "允许"),
            ["settings.privacy.telemetry.deny"] = new("Do not allow", "不允许"),
            ["settings.privacy.notLoaded"] = new("Not loaded yet", "尚未加载"),

            // ---- 关于 ----
            ["settings.about.reset"] = new("Reset all data…", "重置全部数据…"),
            ["settings.storage.dataRoot"] = new("Saved data folder: {path}", "数据保存位置：{path}"),
            // ---- Settings ----
            ["settings.notReady"] = new("OFPlayer isn't ready yet, so settings can't be saved right now.", "OFPlayer 还没准备好，设置暂时无法保存。"),
            ["settings.category.library"] = new("Library", "曲库"),
            ["settings.category.devices"] = new("Connections", "互联"),
            ["settings.category.licenses"] = new("Licenses", "许可证"),
            ["settings.playback.close"] = new("When I close the window", "关闭窗口时"),
            ["settings.playback.close.ask"] = new("Ask every time", "每次询问"),
            ["settings.playback.close.minimize"] = new("Minimize to tray and keep playing", "缩到托盘，音乐继续播放"),
            ["settings.playback.close.exit"] = new("Quit OFPlayer", "退出 OFPlayer"),
            ["settings.playback.close.hint"] = new("You can change this anytime in Settings.", "你可随时在设置中修改关闭窗口的行为。"),
            ["settings.library.folders"] = new("Music folders", "音乐文件夹"),
            ["settings.library.folders.note"] = new("OFPlayer scans these folders, including subfolders, and adds new music to the current library.", "OFPlayer 会扫描这些文件夹（包括子文件夹），把新音乐加入当前曲库。"),
            ["settings.library.addFolder"] = new("Add folder…", "添加文件夹…"),
            ["settings.library.removeFolder"] = new("Remove", "移除"),
            ["settings.library.selectFolderFirst"] = new("Select the folder to remove first.", "请先选中要移除的文件夹。"),
            ["settings.library.scanNow"] = new("Scan now", "立即扫描"),
            ["settings.library.scanning"] = new("Scanning…", "正在扫描…"),
            ["settings.library.autoScan"] = new("Scan when OFPlayer starts and watch for changes", "启动时扫描，并留意文件夹变化"),
            ["settings.library.lyricFolders"] = new("Lyric folders", "歌词文件夹"),
            ["settings.library.lyricFolders.note"] = new("Used to find matching .ttml, .lrc, and .txt files when a song has no embedded lyrics.", "歌曲无内嵌歌词时，从这里匹配 .ttml、.lrc 和 .txt 文件。"),
            ["settings.library.storage"] = new("Storage", "存储空间"),
            ["settings.library.storage.note"] = new("View app storage usage and clear rebuildable caches.", "查看空间占用并清理缓存。"),
            ["settings.library.storage.open"] = new("View storage", "查看存储占用"),
            ["settings.library.stats"] = new("Listening history", "收听记录"),
            ["settings.library.stats.empty"] = new("Nothing played yet.", "还没有播放记录。"),
            ["settings.library.stats.open"] = new("View listening stats", "查看收听统计"),
            ["settings.library.data"] = new("Data", "数据"),
            ["settings.library.reset.note"] = new("Clears libraries, playlists, favorites, history, and settings without touching your music files.", "清空曲库、歌单、收藏、播放记录和设置，不影响音乐文件。"),
            ["settings.library.reset.title"] = new("Reset all data?", "重置全部数据？"),
            ["settings.library.reset.body"] = new("Libraries, playlists, favorites, play history and settings will be cleared. This can't be undone.", "曲库、歌单、收藏、播放记录和设置都会被清空，而且无法恢复。"),
            ["settings.library.reset.confirm"] = new("Reset", "重置"),
            ["settings.privacy.telemetry.note"] = new("Sends error reports, response times and connection quality data to help improve OFPlayer — never file locations, song titles, lyrics or sign-in details.", "发送错误报告、响应耗时与连接质量数据以帮助改进 OFPlayer，绝不包含文件位置、歌名、歌词或登录信息。"),
            ["settings.privacy.training"] = new("Help train Hummingbird", "帮助训练蜂鸟"),
            ["settings.privacy.training.note"] = new("Shares song titles, artists, albums, durations and track order from your playlists to help Hummingbird improve music metadata recognition. Never includes audio or playlist names; turning this off withdraws shared data.", "分享歌单中的歌名、艺术家、专辑、时长和曲序，帮助蜂鸟提升音乐信息识别准确度；不含音频和歌单名称，关闭后会撤回已分享内容。"),
            ["settings.privacy.sharing.notice"] = new("These two optional sharing features start once you confirm. Turning either off never affects playback or what you've bought.", "这两项可选共享在确认后才开始。关闭任一项都不影响播放和已购功能。"),
            ["settings.privacy.sharing.confirm"] = new("Confirm choices", "确认选择"),
            ["settings.privacy.sharing.error"] = new("Could not save your choices. Please try again.", "未能保存选择，请重试。"),
            ["settings.privacy.diagnostics"] = new("Diagnostic log", "诊断日志"),
            ["settings.privacy.upload"] = new("Upload report…", "上传诊断报告…"),
            ["settings.privacy.upload.title"] = new("Upload a diagnostic report?", "上传诊断报告？"),
            ["settings.privacy.upload.body"] = new("Recent diagnostic events from this computer, with personal details removed, will be sent to OFPlayer.", "这台电脑上最近的诊断记录（已去除个人信息）会发送给 OFPlayer。"),
            ["settings.privacy.upload.confirm"] = new("Upload", "上传"),
            ["settings.about.version"] = new("Version {version} for Windows", "Windows 版 · 版本 {version}"),
            ["settings.about.platform"] = new("For Windows", "Windows 版"),
            ["settings.about.license.proSandbox"] = new("Pro perpetual license · test license", "Pro 买断版 · 测试许可证"),
            ["status.commandFailed"] = new("That didn't finish. {reason}", "操作没有完成。{reason}"),
            ["status.proRequired"] = new("This needs an OFPlayer Pro license.", "这项功能需要 OFPlayer Pro 许可证。"),

            // ---- R4-5 更新面板 ----
            ["settings.about.update"] = new("Updates", "更新"),
            ["settings.about.update.startupTitle"] = new("OFPlayer update available", "OFPlayer 有新版本"),
            ["settings.about.update.review"] = new("View update", "查看更新"),
            ["settings.about.update.later"] = new("Later", "稍后"),
            ["settings.about.update.idle"] = new("No update check has run yet.", "尚未检查更新。"),
            ["settings.about.update.storeTarget"] = new("Updates from Microsoft Store", "由 Microsoft Store 提供更新"),
            ["settings.about.update.developmentTarget"] = new("Development build · Check and verify releases; installation disabled", "开发构建 · 可检查、下载验证正式版，不安装"),
            ["settings.about.update.developmentAvailable"] = new("Release {version} is available (development build: {current}). Download and verify it without replacing this build.", "发现正式版 {version}（当前开发构建 {current}）。可下载验证，不会替换当前开发版。"),
            ["settings.about.update.developmentUnverified"] = new("Release {version} is available (development build: {current}), but its installer cannot be verified. Installation is disabled in this build.", "发现正式版 {version}（当前开发构建 {current}），但无法验证安装包。开发版不会安装正式包。"),
            ["settings.about.update.developmentWebsite"] = new("Website release: {version}. Development build: {current}. Installation is disabled in this build.", "官网正式版 {version}，当前开发构建 {current}。当前开发版不会安装正式包。"),
            ["settings.about.update.developmentReady"] = new("Version {version} was downloaded and verified. This development build will not launch the installer. You can remove the download.", "版本 {version} 已下载并通过验证。开发版不会启动安装程序；可移除下载。"),
            ["settings.about.update.downloadVerify"] = new("Download and verify (no development installation)", "下载并验证（开发版不安装）"),
            ["settings.about.update.discard"] = new("Remove download", "移除下载"),
            ["settings.about.update.verifying"] = new("Verifying the installer again…", "正在再次验证安装包…"),
            ["settings.about.update.store"] = new("Check for updates in Microsoft Store.", "请在 Microsoft Store 中检查更新。"),
            ["settings.about.update.storeOpenFailed"] = new("Open Microsoft Store manually to check for updates.", "请手动打开 Microsoft Store 检查更新。"),
            ["settings.about.update.noAvailable"] = new("No update is available right now.", "现在没有可用的更新。"),
            ["settings.about.update.signingUnavailable"] = new("Version {version} is available. Open the official website to download and install it manually.", "发现版本 {version}，请前往官网下载安装。"),
            ["settings.about.update.website"] = new("Download from website", "前往官网下载"),
            ["settings.about.update.websiteAvailable"] = new("Version {version} is available (current: {current}). Download it from the official website and install it manually.", "官网已发布 {version}（当前 {current}），请前往官网下载并安装。"),
            ["settings.about.update.websiteCurrent"] = new("Current version: {current}. Website release: {version}. No update is needed.", "当前版本 {current}，官网发布版本 {version}，无需更新。"),
            ["settings.about.update.websiteOpenFailed"] = new("Couldn't open your browser. Visit ofplayer.org to download the update, or try again.", "未能打开浏览器，请访问 ofplayer.org 下载更新，或重试。"),
            ["settings.about.update.downloading"] = new("Downloading and verifying the installer…", "正在下载并验证安装包…"),
            ["settings.about.update.ready"] = new("Version {version} is verified and ready to install.", "版本 {version} 已通过验证，可以安装。"),
            ["settings.about.update.changed"] = new("The update changed or expired. Check again before installing.", "更新内容有变化或已过期，请重新检查后再安装。"),
            ["settings.about.update.confirmTitle"] = new("Install update", "安装更新"),
            ["settings.about.update.confirmBody"] = new("Install version {version}? After you approve the Windows permission prompt, OFPlayer will close to update. Your libraries and settings will be kept.", "安装版本 {version}？在 Windows 权限窗口确认后，OFPlayer 将退出并完成更新，曲库和设置都会保留。"),
            ["settings.about.update.confirm"] = new("Install and close OFPlayer", "安装并退出 OFPlayer"),
            ["settings.about.update.launchFailed"] = new("The installer was not started. OFPlayer is still open. Check again to retry.", "未能启动安装程序，OFPlayer 仍在运行，可重新检查后重试。"),
            ["settings.about.update.check"] = new("Check for updates", "检查更新"),
            ["settings.about.update.install"] = new("Download and install", "下载并安装"),
            ["settings.about.update.cancel"] = new("Cancel", "取消"),
            ["settings.about.update.policyRequired"] = new("Update required", "需要更新"),
            ["settings.about.update.policyPending"] = new("An update is required before continuing.", "请更新后继续使用。"),
            ["settings.about.update.policyFeatures"] = new("Update to keep using {features}", "更新后才能继续使用{features}"),
            ["settings.about.update.policyHub"] = new("Hub and invited libraries", "Hub 和邀请曲库"),
            ["settings.about.update.policyTogether"] = new("Together", "一起听"),
            ["settings.about.update.policyCloud"] = new("Cloud library", "云曲库"),
            ["settings.about.update.policyExit"] = new("Exit OFPlayer", "退出 OFPlayer"),
            ["settings.about.update.notes"] = new("Release notes", "发行说明"),
            ["settings.about.update.target"] = new(
                "Official website · Windows {arch} · {channel}",
                "官网渠道 · Windows {arch} · {channel} 稳定版"),
            ["settings.about.update.checking"] = new("Checking for updates…", "正在检查更新…"),
            ["settings.about.update.cancelled"] = new("Update operation cancelled.", "已取消更新操作。"),
            ["settings.about.update.noFeed"] = new(
                "Online update checks aren't available for this version yet. This does not mean the current version is the latest.",
                "这个版本暂时还不能在线检查更新。这不表示当前已是最新版本。"),
            ["settings.about.update.failed"] = new("Could not check for updates: {reason}. Please check your network connection and try again later.", "暂时无法检查更新：{reason}。请检查网络连接后稍后再试。"),
            ["settings.about.update.unavailableTitle"] = new(
                "Automatic install isn't available yet",
                "暂时不能自动安装更新"),
            ["settings.about.update.unavailableBody"] = new("An automatic update package isn't ready for download yet. Open the release notes to download the new version.", "自动更新安装包尚未就绪，可打开发行说明前往官网下载新版本。"),

            // ---- R4-5 许可 / 版本 ----
            ["settings.about.license.beta"] = new(
                "Beta build (free beta access, no feature limits)",
                "体验版（内测免费体验，功能不做限制）"),
            ["settings.about.license.pro"] = new("Pro perpetual license", "Pro 买断版"),
            ["settings.about.license.lifetime"] = new("Pro perpetual license", "Pro 买断版"),
            ["settings.about.license.free"] = new("Free", "免费版"),
            ["settings.about.license.usage.library"] = new("Libraries", "曲库"),
            ["settings.about.license.usage.playlist"] = new("Playlists", "歌单"),
            ["settings.about.license.usage.count"] = new("{used} / {limit}", "{used} / {limit}"),
            ["settings.about.license.usage.unlimitedCount"] = new("{used} used · Unlimited", "已用 {used} · 不限"),
            ["settings.about.license.usage.remaining"] = new("{count} remaining", "剩余 {count}"),
            ["settings.about.license.usage.unlimitedRemaining"] = new("Unlimited remaining", "剩余不限"),
            ["settings.about.license.usage.accessibility"] = new(
                "{name}: {used} of {limit} used, {remaining} remaining",
                "{name}：已用 {used} / {limit}，剩余 {remaining}"),
            ["settings.about.license.usage.accessibilityUnlimited"] = new(
                "{name}: {used} used, unlimited",
                "{name}：已用 {used}，不限"),
            ["settings.about.license.usage.limitHint"] = new(
                "Existing content is kept. Reaching a limit prevents adding more.",
                "已有内容保留，达到额度后限制新增。"),
            ["settings.about.license.freeHint"] = new("Free OFPlayer supports up to {libraryLimit} libraries and {playlistLimit} playlists. Pro removes these limits permanently.", "免费版最多支持 {libraryLimit} 个曲库、{playlistLimit} 个歌单。购买 Pro 可永久解除限制。"),
            ["settings.about.license.limitLibrary"] = new("The free plan uses up to {limit} libraries at a time. Pro and Hub have no limit.", "免费版最多同时使用 {limit} 个曲库。Pro 和 Hub 不限数量。"),
            ["settings.about.license.limitPlaylist"] = new("The free plan supports up to {limit} playlists at a time. Pro and Hub have no limit.", "免费版最多支持 {limit} 个歌单。Pro 和 Hub 不限数量。"),

            // ---- R4-5 首次运行引导 ----
            ["onboarding.title"] = new("Quick Start", "快速入门"),
            ["onboarding.close"] = new("Skip", "跳过"),
            ["onboarding.prev"] = new("Previous", "上一步"),
            ["onboarding.next"] = new("Next", "下一步"),
            ["onboarding.done"] = new("Get started", "开始使用"),
            ["onboarding.progress"] = new("Step {index} of {count}", "第 {index} 步，共 {count} 步"),
            ["onboarding.replay"] = new("Play again", "再看一遍"),
            // The phone in the guide's scenes uses the Android app's own wording.
            ["onboarding.scene.phoneJoin"] = new("Join with a code", "用邀请码加入"),
            ["onboarding.scene.phoneJoinButton"] = new("Join", "加入"),
            ["onboarding.scene.phoneConnectTitle"] = new("Connect a computer", "连接电脑"),
            ["onboarding.scene.phoneNearby"] = new("Nearby computers", "附近的电脑"),
            ["onboarding.scene.phoneComputer"] = new("Computer", "电脑"),
            ["onboarding.scene.phoneConnect"] = new("Connect", "连接"),
            ["onboarding.scene.phoneComputerPlaying"] = new("Playing on Computer", "电脑 正在播放"),
            ["onboarding.scene.phonePlayHere"] = new("Play here", "在手机上播放"),
            ["onboarding.privacyNote"] = new(
                "You choose whether to share diagnostics and help train Hummingbird in Settings › About & privacy.",
                "是否共享诊断数据、帮助训练蜂鸟，都可以在“设置 › 关于与隐私”里选择。"),

            ["onboarding.stepLibraryEyebrow"] = new("Library", "曲库"),
            ["onboarding.stepLibraryTitle"] = new("Start by adding your music", "先把音乐放进来"),
            ["onboarding.stepLibraryBody"] = new(
                "Add a folder and OFPlayer turns the songs in it into a library. Your files stay where they are; nothing is moved or copied.",
                "添加一个文件夹，OFPlayer 会把里面的歌整理成曲库。文件留在原处，不会被移动或复制。"),
            ["onboarding.stepLibraryBullet0"] = new(
                "Add music folders in Settings › Library and new songs come in by themselves.",
                "在“设置 › 曲库”里登记音乐文件夹，新歌会自动收录。"),
            ["onboarding.stepLibraryBullet1"] = new(
                "To keep work and everyday music apart, add another library from the top of the sidebar.",
                "想把工作和日常听的分开，可以在侧栏顶部再建一个曲库。"),

            ["onboarding.stepLyricsEyebrow"] = new("Lyrics", "歌词"),
            ["onboarding.stepLyricsTitle"] = new("Follow the words as you listen", "边听边看歌词"),
            ["onboarding.stepLyricsBody"] = new(
                "Lyrics come from your own files: built into the song, or a matching .lrc, .ttml or .txt file. Nothing is downloaded from the internet.",
                "歌词来自你自己的文件：歌曲里自带的，或同名的 .lrc、.ttml、.txt 文件，不会从网上下载。"),
            ["onboarding.stepLyricsBullet0"] = new(
                "Choose Immersive view on the playback bar to fill the window with lyrics and artwork.",
                "点播放栏的“沉浸模式”，歌词和封面会铺满整个窗口。"),
            ["onboarding.stepLyricsBullet1"] = new(
                "The lyric capsule keeps the current line on your desktop. Open it from More on the playback bar.",
                "歌词胶囊把当前这句放在桌面上，在播放栏的“更多”里打开。"),

            ["onboarding.stepTogetherEyebrow"] = new("Listen together", "一起听"),
            ["onboarding.stepTogetherTitle"] = new("Listen in sync with a friend", "和朋友同步听歌"),
            ["onboarding.stepTogetherBody"] = new(
                "Choose Listen together on the right of the title bar and give your friend the 6-digit code. Once they join, you both hear your current song and queue in sync.",
                "点标题栏右侧的“一起听”，把 6 位邀请码告诉朋友。对方加入后，你们同步听你正在播放的歌和队列。"),
            ["onboarding.stepTogetherBullet0"] = new(
                "Inviting needs an account with Hub. Joining is free.",
                "发出邀请需要登录并订阅 Hub，加入是免费的。"),
            ["onboarding.stepTogetherBullet1"] = new(
                "You can let your friend control playback too.",
                "你可以允许对方一起控制播放。"),

            ["onboarding.stepShareEyebrow"] = new("Shared library", "共享曲库"),
            ["onboarding.stepShareTitle"] = new("Play this library on another device", "在别的设备上听这里的歌"),
            ["onboarding.stepShareBody"] = new(
                "In Listen together, choose Share this device’s library. Your phone or another computer enters the code and plays music from this computer.",
                "在“一起听”里选择“共享此设备的曲库”。手机或另一台电脑输入邀请码，就能播放这台电脑上的音乐。"),
            ["onboarding.stepShareBullet0"] = new(
                "Playback on this computer isn't affected.",
                "这台电脑上的播放不受影响。"),
            ["onboarding.stepShareBullet1"] = new(
                "It works the other way too: share from your phone to play its music here.",
                "反过来也行：在手机上共享，就能在这里播放手机里的歌。"),

            ["onboarding.stepDevicesEyebrow"] = new("Connections", "互联"),
            ["onboarding.stepDevicesTitle"] = new("Connect your phone to this computer", "让手机连上这台电脑"),
            ["onboarding.stepDevicesBody"] = new(
                "Turn on pairing in Settings › Connections. On the same Wi-Fi, OFPlayer on your phone finds this computer and plays its library.",
                "在“设置 › 互联”里开启配对。同一 Wi-Fi 下的手机打开 OFPlayer 就能找到这台电脑，播放这里的曲库。"),
            ["onboarding.stepDevicesBullet0"] = new("Switch playback between phone and computer: back at your desk, pick up right where your phone left off.", "在手机和电脑之间切换播放：回到电脑前，从手机刚才的进度接着听。"),
            ["onboarding.stepDevicesBullet1"] = new("Play and switch across devices on Wi‑Fi needs Pro or Hub.", "同一 Wi‑Fi 下跨设备播放与切换需要 Pro 或 Hub。"),
            // ---- Shared verbs ----
            ["common.cancel"] = new("Cancel", "取消"),
            ["common.close"] = new("Close", "关闭"),
            ["common.back"] = new("Back", "返回"),
            ["common.retry"] = new("Try again", "重试"),
            ["common.create"] = new("Create", "创建"),
            ["common.rename"] = new("Rename", "重命名"),
            ["common.delete"] = new("Delete", "删除"),
            ["common.remove"] = new("Remove", "移出"),
            ["common.save"] = new("Save", "保存"),
            ["common.done"] = new("Done", "完成"),
            ["common.more"] = new("More", "更多"),
            ["common.refresh"] = new("Refresh", "刷新"),
            ["common.loadMore"] = new("Load more", "加载更多"),
            ["common.moveUp"] = new("Move up", "上移"),
            ["common.moveDown"] = new("Move down", "下移"),

            // ---- Window ----
            ["close.title"] = new("Close {app}?", "关闭 {app}？"),
            ["close.body"] = new("Music keeps playing in the system tray. Click the OFPlayer tray icon to reopen the window, or right-click it to quit.", "缩到托盘后，音乐会继续播放。点击托盘中的 OFPlayer 图标可以恢复窗口，右键菜单可以退出。"),
            ["close.body.session"] = new("Music and your session keep going in the system tray. Click the OFPlayer tray icon to reopen the window. Quitting ends the session.", "缩到托盘后，音乐和正在进行的一起听或共享会继续。点击托盘中的 OFPlayer 图标可以恢复窗口；退出会结束会话。"),
            ["close.minimize"] = new("Minimize to tray", "缩到托盘"),
            ["tray.open"] = new("Open OFPlayer", "打开 OFPlayer"),
            ["tray.capsule"] = new("Lyric capsule", "歌词胶囊"),
            ["tray.capsule.loading"] = new("Opening lyric capsule…", "正在打开歌词胶囊…"),
            ["close.quit"] = new("Quit OFPlayer", "退出 OFPlayer"),
            ["close.remember"] = new("Remember my choice and don't ask again", "记住我的选择，以后不再询问"),
            ["close.remember.hint"] = new("You can change this later in Settings › Playback.", "之后可以在“设置 › 播放”里更改。"),
            ["status.starting"] = new("Getting your library ready…", "正在准备曲库…"),
            ["status.startFailed"] = new("OFPlayer couldn't start playback. Try again.", "OFPlayer 没能启动播放功能，请重试。"),
            ["status.lost"] = new("Playback stopped unexpectedly. Try again.", "播放功能意外停止了，请重试。"),
            ["status.limit.title"] = new("Free plan limit", "免费版额度"),

            // ---- Sidebar ----
            ["nav.collapse"] = new("Collapse sidebar", "收起侧栏"),
            ["nav.expand"] = new("Expand sidebar", "展开侧栏"),
            ["nav.library"] = new("Library", "曲库"),
            ["nav.playlists"] = new("Playlists", "歌单"),
            ["nav.playlist"] = new("Playlist", "歌单"),
            ["nav.allSongs"] = new("All songs", "全部歌曲"),
            ["nav.albums"] = new("Albums", "专辑"),
            ["nav.artists"] = new("Artists", "艺术家"),
            ["nav.favorites"] = new("Favorites", "收藏"),
            ["nav.recentPlays"] = new("Recently played", "最近播放"),
            ["nav.recentImports"] = new("Recently added", "最近添加"),
            ["nav.queue"] = new("Play queue", "播放队列"),
            ["nav.newPlaylist"] = new("New playlist", "新建歌单"),
            ["nav.smartPlaylists"] = new("Smart playlists", "智能歌单"),
            ["nav.tip.songs"] = new("{name} · {count} songs", "{name} · {count} 首"),
            ["nav.tip.groups"] = new("{name} · {count}", "{name} · {count} 个"),
            ["settings.library.newTracksFirst"] = new("Put newly imported songs first in custom order", "自定义顺序下，新导入的歌曲置顶"),

            // ---- Results shown in the status line ----
            ["status.notReady"] = new("OFPlayer isn't ready yet. Try again in a moment.", "OFPlayer 还没准备好，请稍后再试。"),
            ["assistant.updated"] = new("The assistant updated your library", "助手已更新曲库"),
            ["assistant.refreshFailed"] = new("Your library was updated, but this page couldn't refresh. Open it again.", "曲库已更新，但这个页面没能刷新，请重新打开。"),
            ["settings.appearance.language.ja"] = new("日本語", "日本語"),
            ["settings.appearance.language.fr"] = new("Français", "Français"),
            ["settings.appearance.language.de"] = new("Deutsch", "Deutsch"),
            ["settings.about.update.current"] = new("You're up to date ({version}).", "当前已是最新版本（{version}）。"),
            ["settings.about.update.available"] = new("Version {version} is available (current: {current}).", "发现新版本 {version}（当前 {current}）。"),
            ["settings.about.update.invalidTarget"] = new("Updates aren't available for this installation right now.", "当前安装环境暂不支持在线检查更新。"),
            ["settings.about.update.otherTarget"] = new("This update package is for a different system edition and doesn't apply here.", "此更新包适用于其他系统版本，无需在此安装。"),
            ["settings.about.update.incomplete"] = new("This update package is incomplete. Please try checking again later or download from the website.", "更新包信息不完整，请稍后重试或前往官网下载。"),
            ["settings.about.update.unsigned"] = new("This update package didn't pass security verification and won't be installed.", "此更新包未通过安全验证，已停止安装。"),
            ["settings.about.update.versionInvalid"] = new("Could not read the new version information. Please try again later.", "暂时无法识别新版本信息，请稍后再试。"),
            ["settings.about.update.noMatching"] = new("No update is available for your system right now.", "当前暂无适用于此电脑的更新。"),
            ["settings.about.update.unverified"] = new("The update could not be verified. Try again later.", "无法验证更新，请稍后重试。"),
            ["diagnostics.notReady"] = new("The diagnostic log is not ready yet", "诊断日志尚未就绪"),
            ["diagnostics.location"] = new("Log file: {path}\n{directory} ({kind})", "日志文件：{path}\n{directory}（{kind}）"),
            ["diagnostics.statusFailed"] = new("Could not load diagnostic status. {reason}", "诊断状态加载失败：{reason}"),
            ["diagnostics.consentRequired"] = new("Turn on Automatic diagnostics before uploading.", "请先开启「自动诊断」再上传。"),
            ["diagnostics.uploading"] = new("Uploading diagnostic report…", "正在上传诊断报告…"),
            ["diagnostics.uploadDone"] = new("Diagnostic report sent ({events} items, {bytes} bytes)", "诊断报告已发送（共 {events} 条记录，{bytes} 字节）"),
            ["diagnostics.uploadIncomplete"] = new("Upload incomplete", "上传未完成"),
            ["diagnostics.uploadFailed"] = new("Upload failed. {reason}", "上传失败：{reason}"),
            ["failure.network"] = new("Check your network connection and try again.", "请检查网络连接后重试。"),
            ["failure.credentials"] = new("Sign-in expired or didn't match. Sign in again or check your password.", "登录已过期或密码有误，请重新登录或检查连接密码。"),
            ["failure.notFound"] = new("That address or path wasn't found. Check it and try again.", "没找到这个地址或路径，请检查后重试。"),
            ["failure.audio"] = new("This audio file can't be played. It may be damaged or in an unsupported format.", "这个音频文件无法播放，可能已损坏或格式不受支持。"),
            ["failure.file"] = new("The file may be missing, moved or in use by another program.", "文件可能已被移走，或正被其他程序占用。"),
            ["failure.generic"] = new("Something went wrong. Please try again in a moment.", "出了点意外问题，请稍后再试。"),
            ["failure.hostTimeout"] = new("The player took too long to respond. Check what's playing before trying again.", "播放器响应较慢，请先看看当前播放状态再决定是否重试。"),
            ["failure.hostUnavailable"] = new("Playback isn't ready right now. Please try again in a moment.", "播放功能暂未就绪，请稍后再试。"),
            ["failure.protocol"] = new("Received unexpected data. Please try again.", "收到的数据格式不兼容，请重试。"),
            ["failure.invalidInput"] = new("Please check what you entered and try again.", "输入的内容格式不正确，请检查后重试。"),
            ["failure.permission"] = new("Permission was denied. Check folder or system access settings.", "没有访问权限，请检查文件夹或系统权限设置。"),
            ["failure.conflict"] = new("Something changed just now. Refresh and try again.", "内容刚刚有变化，请刷新后再试。"),
            ["failure.rateLimited"] = new("Too many requests in a short time. Wait a moment and try again.", "操作过于频繁，请稍等片刻再试。"),
            ["failure.serviceUnavailable"] = new("The online service is busy right now. Please try again later.", "在线服务暂时繁忙，请稍后再试。"),
            ["failure.timeout"] = new("The request timed out. Check whether it already went through before trying again.", "连接等待超时，请先看看刚才的操作是否已生效再试。"),
            ["failure.cancelled"] = new("The operation was canceled.", "操作已取消。"),
            ["failure.diskFull"] = new("There is not enough disk space. Free some space before trying again.", "磁盘空间不足，请释放空间后重试。"),
            ["failure.withReference"] = new("{reason} Reference: {reference}.", "{reason} 参考编号：{reference}。"),
            ["failure.operation.navigation"] = new("Could not refresh the page", "未能刷新页面"),
            ["failure.operation.diagnostics"] = new("Could not complete diagnostic action", "未能完成诊断操作"),
            ["failure.operation.licensing"] = new("Could not update license", "未能更新许可证"),
            ["failure.operation.account"] = new("Could not update account", "未能完成账号操作"),
            ["failure.operation.lyrics"] = new("Could not load or update lyrics", "未能读取或更新歌词"),
            ["failure.operation.settings"] = new("Could not save settings", "未能保存设置"),
            ["failure.operation.import"] = new("Could not finish adding music", "添加或扫描音乐未完成"),
            ["failure.operation.playback"] = new("Could not play right now", "暂时无法完成播放"),
            ["failure.operation.library"] = new("Could not update library", "未能更新曲库"),
            ["failure.operation.action"] = new("That didn't go through", "刚才的操作未能完成"),
            ["failure.details.open"] = new("Error details", "错误详情"),
            ["failure.details.title"] = new("Error details", "错误详情"),
            ["failure.details.copy"] = new("Copy details", "复制详情"),
            ["failure.details.note"] = new("These details identify the failed operation and its cause. Review local paths and other personal information before sharing.", "这里包含失败操作及其具体原因。分享前请检查其中的本地路径和其他个人信息。"),
        };
        AddLibraryStrings(strings);
        AddMediaStrings(strings);
        return strings;
    }
}
