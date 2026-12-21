namespace OFPlayer_WinUI.Services;

public static partial class Localization
{
    private static readonly Dictionary<string, (string En, string Zh, string Ja, string Fr, string De)> CommunityStrings = new()
    {
        ["order.overwriteCustom.title"] = (
            "Overwrite custom order?", "覆盖自定义顺序？", "カスタム順序を上書きしますか？",
            "Remplacer l’ordre personnalisé ?", "Benutzerdefinierte Reihenfolge überschreiben?"),
        ["order.overwriteCustom.body"] = (
            "Saving this arrangement will replace the collection’s existing custom track order.",
            "保存此排列会替换此集合现有的自定义曲目顺序。",
            "この並びを保存すると、コレクションの既存のカスタム曲順が置き換わります。",
            "Enregistrer cet ordre remplacera l’ordre personnalisé actuel des pistes de la collection.",
            "Beim Speichern wird die bisherige benutzerdefinierte Titelreihenfolge der Sammlung ersetzt."),
        ["order.overwriteCustom.confirm"] = ("Overwrite", "覆盖", "上書き", "Remplacer", "Überschreiben"),
        ["order.overwriteCustom.cancel"] = ("Cancel", "取消", "キャンセル", "Annuler", "Abbrechen"),
        ["stats.topArtists"] = ("Top Artists", "常听艺术家", "よく聴くアーティスト", "Top artistes", "Top-Interpreten"),
        ["stats.artistTracks"] = ("{count} tracks", "{count} 首曲目", "{count} 曲", "{count} pistes", "{count} Titel"),
        ["settings.appearance.capsule.locked"] = (
            "Lock capsule", "锁定胶囊", "カプセルをロック", "Verrouiller la capsule", "Kapsel sperren"),
        ["settings.appearance.capsule.locked.hint"] = (
            "Prevent the lyric capsule from being moved accidentally.", "防止意外移动歌词胶囊。",
            "歌詞カプセルを誤って移動しないようにします。", "Empêche de déplacer la capsule de paroles par mégarde.",
            "Verhindert, dass die Liedtextkapsel versehentlich verschoben wird."),
        ["settings.appearance.capsule.whenPaused.always"] = (
            "Shrink to cover (always)", "始终收起为封面", "常にカバー表示に縮小",
            "Toujours réduire en pochette", "Immer auf Cover verkleinern"),
        ["lyrics.offset.seconds"] = ("s", "秒", "秒", " s", " s"),
        ["lyrics.offset.reset"] = ("Reset lyrics offset", "重置歌词偏移", "歌詞のずれをリセット", "Réinitialiser le décalage des paroles", "Liedtextversatz zurücksetzen"),
        ["lyrics.offset.done"] = ("Done", "完成", "完了", "Appliquer", "Übernehmen"),
        ["lyrics.offset.write"] = ("Write to LRC", "写入 LRC", "LRC に書き込む", "Écrire dans le LRC", "In LRC schreiben"),
        ["taskbar.media.previous"] = ("Previous track", "上一首", "前の曲", "Piste précédente", "Vorheriger Titel"),
        ["taskbar.media.play"] = ("Play", "播放", "再生", "Lire", "Wiedergabe"),
        ["taskbar.media.pause"] = ("Pause", "暂停", "一時停止", "Pause", "Pause"),
        ["taskbar.media.next"] = ("Next track", "下一首", "次の曲", "Piste suivante", "Nächster Titel"),
        ["settings.appearance.backdrop.kind.deep-acrylic"] = ("Deep acrylic", "深色亚克力", "深みのあるアクリル", "Acrylique foncé", "Dunkles Acryl"),
        ["settings.appearance.backdrop.kind.deep-acrylic.hint"] = (
            "Deepens the frosted acrylic glass behind the sidebar and title bar; use Strength to adjust depth.",
            "加深侧栏与标题栏的透明亚克力磨砂玻璃，降低桌面透出干扰；可用「背景浓淡」微调深浅。",
            "サイドバーとタイトルバーのすりガラスをより深く落ち着かせます。「背景の濃さ」で強さを調整できます。",
            "Assombrit le verre acrylique dépoli de la barre latérale et de titre ; ajustez l’intensité ci-dessous.",
            "Vertieft das Acrylglas von Seitenleiste und Titelleiste; die Tiefe lässt sich über die Stärke regeln."),
        ["settings.appearance.trackFormat"] = (
            "Show audio format column in track list", "在曲目列表中显示音频格式列", "曲一覧に音声形式の列を表示",
            "Afficher la colonne du format audio dans la liste des pistes", "Audioformat-Spalte in der Titelliste anzeigen"),
        ["settings.appearance.trackFormat.hint"] = (
            "Show FLAC, MP3 and other format labels in track lists; when off, inspect them in Track Details.",
            "开启后在曲目列表中显示 FLAC、MP3 等格式列；关闭后仅在曲目详情中查看。",
            "オンにすると曲一覧に FLAC や MP3 などの形式列を表示します。オフの場合は曲の詳細で確認できます。",
            "Affiche les formats FLAC, MP3, etc. dans les listes ; désactivé, ils restent visibles dans les détails.",
            "Zeigt FLAC, MP3 usw. in Titellisten an; deaktiviert bleiben sie in den Titeldetails sichtbar."),
        ["settings.appearance.trackFormat.on"] = ("On", "开", "オン", "Activé", "Ein"),
        ["settings.appearance.trackFormat.off"] = ("Off", "关", "オフ", "Désactivé", "Aus"),
        ["community.about.summary"] = (
            "Free, open-source local music and video player for Windows — no account needed.",
            "面向 Windows 的免费开源本地音乐与视频播放器，无需登录账号。",
            "Windows 向けの無料・オープンソースの音楽・動画プレーヤー。アカウントは不要です。",
            "Lecteur audio et vidéo local, gratuit et open source pour Windows — sans compte.",
            "Kostenloser, quelloffener Musik- und Videoplayer für Windows – ganz ohne Konto."),
        ["community.about.license"] = (
            "Open source under MIT & Apache-2.0 licenses.",
            "基于 MIT 与 Apache-2.0 协议开源。",
            "MIT および Apache-2.0 ライセンスのオープンソース。",
            "Open source sous licences MIT et Apache-2.0.",
            "Open Source unter MIT- & Apache-2.0-Lizenz."),
        ["community.privacy.title"] = (
            "Local & private",
            "本机隐私",
            "ローカルとプライバシー",
            "Local et privé",
            "Lokal & privat"),
        ["community.privacy.body"] = (
            "Your library, lyrics, history, and third-party servers stay on this device — no OFPlayer account or cloud involved.",
            "曲库、歌词、播放记录与外部音乐服务均保存在本机，不经过 OFPlayer 账号或云端。",
            "ライブラリ、歌詞、再生履歴、外部サーバーの情報はすべてこの PC に保存され、OFPlayer のアカウントやクラウドは経由しません。",
            "Votre bibliothèque, vos paroles, votre historique et vos serveurs tiers restent sur cet appareil, sans compte ni cloud OFPlayer.",
            "Mediathek, Liedtexte, Verlauf und eigene Server bleiben auf diesem Gerät – ohne OFPlayer-Konto oder Cloud."),
        ["community.privacy.activity"] = (
            "Sends one anonymous daily active count during playback — never your songs or files, and works offline.",
            "播放时每天仅发送一次匿名活跃计数，绝不上传歌曲或文件信息；离线照常使用。",
            "再生中のみ 1 日 1 回の匿名アクティブ数だけを送信し、曲名やファイル情報は一切送りません。オフラインでもそのまま使えます。",
            "Envoie un seul comptage quotidien anonyme pendant la lecture, jamais vos titres ni vos fichiers. Fonctionne hors ligne.",
            "Sendet bei der Wiedergabe einmal täglich einen anonymen Aktivitätszähler – niemals Titel oder Dateien. Funktioniert auch offline."),
    };

    public static bool TryGetCommunity(string key, out string value)
    {
        if (!CommunityStrings.TryGetValue(key, out var entry))
        {
            value = string.Empty;
            return false;
        }

        value = Resolved switch
        {
            "zh-CN" => entry.Zh,
            "ja" => entry.Ja,
            "fr" => entry.Fr,
            "de" => entry.De,
            _ => entry.En,
        };
        return true;
    }

    public static string GetCommunity(string key) => TryGetCommunity(key, out var value) ? value : Get(key);

    public static string FormatCommunity(string key, params (string Name, string Value)[] arguments)
    {
        var text = GetCommunity(key);
        foreach (var (name, value) in arguments)
            text = text.Replace("{" + name + "}", value, StringComparison.Ordinal);
        return text;
    }
}
