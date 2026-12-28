using System;

namespace LeafVisit;

public class VisitConfig
{
    public string TraderId = "65a0000000000000000000e9";
    // 借壳改为医师 Therapist（type 5），与 Aster(Ragman)/Lantern(Skier) 各自独立。
    public string ShellTraderId = "54cb57776803fa99248b456e";
    public int ShellTraderType = 5;
    public string BackgroundColor = "#000000";
    // 只写 media\leaf\bundles\manifest.json 里登记的 clipName（如 leaf_thin_snow）
    public string BgmFile = "leaf_thin_snow";
    public int MusicVolume = 30;
    public string DisplayName = "Leaf";
    // Leaf 默认背景图显式化（media 目录有多张图，不能再用 Images[0] 碰运气）。
    // v1.3.0：Lantern 全部剥离——Lantern 由独立插件 LanternVisit 负责，本插件回归 Leaf 专属。
    public string ImageFile = "Leaf.png";
    public double ExitHoldSeconds = 4.0;       // 退出后兜底清理上限（正常由场景返回信号触发）
    public bool VerboseLog = false;
    public bool LogToFile = true;

    // v1.6.0：Mods 目录整合——媒体收进 media\leaf\（Leaf/Lantern 共用），配置收进 config\、规则收进 rules\、日志收进 logs\。
    [NonSerialized] public string MediaDir = "media\\leaf";

    public static VisitConfig Load(string dir)
    {
        var c = new VisitConfig();
        // 容错：调用方如果误传了 "…\config.json"（文件全路径），自动退回到它所在目录，
        // 避免拼成 config.json\config.json
        if (dir != null && dir.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            dir = System.IO.Path.GetDirectoryName(dir) ?? dir;
        }
        string path = System.IO.Path.Combine(System.IO.Path.Combine(dir, "config"), "leafvisit.json");
        try { System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)); } catch { }
        string json = SmallJson.ReadFileOrTemplate(path, DefaultJson(),
            (p, err) => UnityEngine.Debug.LogError("[LeafVisit] config load failed: " + err));
        SimpleJson(c, json);
        return c;
    }

    private static void SimpleJson(VisitConfig c, string json)
    {
        c.TraderId = SmallJson.Str(json, "TraderId", c.TraderId);
        c.ShellTraderId = SmallJson.Str(json, "ShellTraderId", c.ShellTraderId);
        c.ShellTraderType = SmallJson.Int(json, "ShellTraderType", c.ShellTraderType);
        c.BackgroundColor = SmallJson.Str(json, "BackgroundColor", c.BackgroundColor);
        c.BgmFile = SmallJson.Str(json, "BgmFile", c.BgmFile);
        c.MusicVolume = SmallJson.Int(json, "MusicVolume", c.MusicVolume);
        c.DisplayName = SmallJson.Str(json, "DisplayName", c.DisplayName);
        c.ImageFile = SmallJson.Str(json, "ImageFile", c.ImageFile);
        c.ExitHoldSeconds = SmallJson.Dbl(json, "ExitHoldSeconds", c.ExitHoldSeconds);
        c.VerboseLog = SmallJson.Bool(json, "VerboseLog", c.VerboseLog);
        c.LogToFile = SmallJson.Bool(json, "LogToFile", c.LogToFile);
    }

    public static string DefaultJson()
    {
        return "{\n" +
               "  \"TraderId\": \"65a0000000000000000000e9\",\n" +
               "  \"ShellTraderId\": \"54cb57776803fa99248b456e\",\n" +
               "  \"ShellTraderType\": 5,\n" +
               "  \"_comment_ShellTraderType\": \"Ragman=2 Prapor=4 Terapevt=5 Mechanic=7 Skier=8 Jaeger=12\",\n" +
               "  \"BackgroundColor\": \"#000000\",\n" +
               "  \"BgmFile\": \"leaf_thin_snow\",\n" +
               "  \"_comment_BgmFile\": \"访问界面默认背景音乐，只写 bundles\\\\manifest.json 里登记的 clipName（如 leaf_thin_snow），留空则不播放\",\n" +
               "  \"MusicVolume\": 20,\n" +
               "  \"_comment_MusicVolume\": \"默认背景音乐音量 0-100；对话任务里的音乐音量在 media_rules.json 里各管各的\",\n" +
               "  \"DisplayName\": \"Leaf\",\n" +
               "  \"_comment_DisplayName\": \"加载界面显示的名字，可改成中文\",\n" +
               "  \"ImageFile\": \"Leaf.png\",\n" +
               "  \"_comment_ImageFile\": \"Leaf 访问默认背景图（media 目录下文件名），留空则退回媒体目录第一张图\",\n" +
               "  \"ExitHoldSeconds\": 4.0,\n" +
               "  \"_comment_ExitHoldSeconds\": \"兜底上限秒（正常由事件驱动清理，此值仅在事件丢失时兜底）\",\n" +
               "  \"LogToFile\": true,\n" +
               "  \"VerboseLog\": false,\n" +
               "  \"_comment_VerboseLog\": \"true=打印每个事件诊断日志；排查问题时打开\"\n" +
               "}\n";
    }
}
