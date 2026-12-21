namespace OFPlayer_WinUI.Services;

public static partial class Localization
{
    static Localization()
    {
        Strings.Add("immersive.connecting", new("Preparing view…", "正在准备画面…"));
        Strings.Add("immersive.unavailable", new("Open this page in the OFPlayer immersive view.", "请在 OFPlayer 沉浸视图中打开此页面。"));
        Strings.Add("immersive.unknownTrack", new("Unknown track", "未知曲目"));
        Strings.Add("immersive.trackError", new("Could not load track: {error}", "无法加载曲目：{error}"));
        Strings.Add("immersive.lyricError", new("Could not read lyrics: {error}", "无法读取歌词：{error}"));
        Strings.Add("immersive.stateError", new("Could not read playback status: {error}", "无法读取播放状态：{error}"));
        Strings.Add("immersive.seekError", new("Could not change playback position: {error}", "无法调整播放进度：{error}"));
        Strings.Add("immersive.controlError", new("Could not complete playback action: {error}", "无法执行播放操作：{error}"));
        Strings.Add("immersive.volumeError", new("Could not adjust volume: {error}", "无法调节音量：{error}"));
        Strings.Add("immersive.bridgeUnavailable", new("Unable to connect to the player right now", "暂时无法连接播放器"));
        Strings.Add("immersive.requestTimeout", new("The player took too long to respond. Try again.", "播放器响应较慢，请稍后再试。"));
        Strings.Add("immersive.pinControls", new("Pin bottom controls", "固定底部控制条"));
        Strings.Add("immersive.unpinControls", new("Unpin controls", "取消固定控制条"));
        Strings.Add("immersive.exitTip", new("Close immersive view (Esc)", "收起沉浸式（Esc）"));
        Strings.Add("immersive.musicReady", new("Music is ready", "音乐已就绪"));
        Strings.Add("immersive.syncing", new("SYNC", "同步中"));
        Strings.Add("immersive.ready", new("READY", "就绪"));
        Strings.Add("immersive.live", new("LIVE", "播放中"));
        Strings.Add("immersive.paused", new("PAUSED", "已暂停"));
        Strings.Add("immersive.title", new("OFPlayer Immersive", "OFPlayer 沉浸式"));
        Strings.Add("upNext.label", new("Up next · {count}", "接下来 · {count} 首"));
        Strings.Add("upNext.searchHint", new("Search songs", "搜索歌曲"));
        Strings.Add("upNext.open", new("Up next and search (/)", "接下来与搜索（/）"));
        Strings.Add("upNext.openWith", new("Open up next and search. Next: {title}", "打开接下来与搜索，下一首：{title}"));
        Strings.Add("upNext.collapse", new("Close up next", "收起列表"));
        Strings.Add("upNext.collapseShort", new("Close", "收起"));
        Strings.Add("upNext.placeholder", new("Search songs, artists, albums", "搜索歌曲、艺人、专辑"));
        Strings.Add("upNext.clear", new("Clear search", "清除关键词"));
        Strings.Add("upNext.scope", new("Search in", "搜索范围"));
        Strings.Add("upNext.scopeQueue", new("Queue", "列表"));
        Strings.Add("upNext.scopeLibrary", new("Library", "曲库"));
        Strings.Add("upNext.heading", new("Up next", "接下来"));
        Strings.Add("upNext.count", new("{count} songs", "{count} 首"));
        Strings.Add("upNext.queueResults", new("In the queue", "列表中的结果"));
        Strings.Add("upNext.libraryResults", new("In the library", "曲库中的结果"));
        Strings.Add("upNext.searching", new("Searching…", "正在搜索…"));
        Strings.Add("upNext.more", new("See {count} matches in the library", "在曲库中查看 {count} 首匹配"));
        Strings.Add("upNext.noMatch", new("No results for “{query}”", "没有找到「{query}」"));
        Strings.Add("upNext.noMatchQueue", new("“{query}” isn’t in the queue", "列表中没有「{query}」"));
        Strings.Add("upNext.noMatchBody", new("Try part of a title, an artist or an album.", "试试歌名的一部分、艺人名或专辑名。"));
        Strings.Add("upNext.libraryFound", new("{count} matching songs are in the library.", "曲库中找到 {count} 首相关歌曲。"));
        Strings.Add("upNext.viewInLibrary", new("Search the library", "在曲库中查看"));
        Strings.Add("upNext.queueEmpty", new("Nothing else is queued. Search to add a song.", "接下来没有歌曲了，可以搜索后添加。"));
        Strings.Add("upNext.libraryIdle", new("Search the whole library by title, artist or album.", "按歌名、艺人或专辑搜索全部曲库。"));
        Strings.Add("upNext.playNextTip", new("Play next (Ctrl+Enter)", "下一首播放（Ctrl+Enter）"));
        Strings.Add("upNext.playTrack", new("Play {title}", "播放：{title}"));
        Strings.Add("upNext.nowPlayingTrack", new("Now playing: {title}", "正在播放：{title}"));
        Strings.Add("upNext.playing", new("Playing · {title}", "开始播放 · {title}"));
        Strings.Add("upNext.queued", new("Plays next · {title}", "已设为下一首 · {title}"));
        Strings.Add("upNext.unavailable", new("The queue can’t be changed right now.", "当前无法修改播放列表。"));
        Strings.Add("upNext.actionFailed", new("That didn’t work. Try again.", "操作未完成，请再试一次。"));
        Strings.Add("upNext.searchFailed", new("Search isn’t available right now.", "暂时无法搜索。"));
        Strings.Add("upNext.pet", new("Pet the cat", "摸摸它"));
    }
}
