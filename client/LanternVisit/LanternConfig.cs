using System;
using System.IO;

namespace LanternVisit;

// Lantern 访问插件配置。文件 = plugins\Leaf\lanternvisit.json（与 LeafVisit 的 config.json 完全独立，互不读写）。
public class VisitConfig
{
    // Lantern 真身商人 id（服务端 LeafTrader 建的隐藏商人）
    public const string DefaultTraderId = "65a0000000000000000000ec";
    // 借壳目标：Skier（type 8），与 Aster(Ragman)/Leaf(Therapist) 各自独立。
    public const string DefaultShellTraderId = "58330581ace78e27b8b10cee";
    public const int DefaultShellTraderType = 8; // ETraderType.Skier
    // Lantern 主对话节点（q232 对话元素）
    public const string DefaultMainDialogId = "65a00000000000000000f4e0";
    public const string DefaultImageFile = "Lantern.png";
    public const string DefaultBgmFile = "leaf_prospect";
    public const string DefaultDisplayName = "Lantern";

    public string TraderId = DefaultTraderId;
    public string ShellTraderId = DefaultShellTraderId;
    public int ShellTraderType = DefaultShellTraderType;
    public string MainDialogId = DefaultMainDialogId;
    public string ImageFile = DefaultImageFile;
    public string BgmFile = DefaultBgmFile;
    public int MusicVolume = 20;
    public string DisplayName = DefaultDisplayName;
    public string BackgroundColor = "#000000";
    // v1.3.0：Mods 目录整合——媒体收进 media\leaf（与 LeafVisit 共用），json 里 MediaDir 仍可覆盖
    public string MediaDir = "media\\leaf";
    public float ExitHoldSeconds = 4.0f;
    public bool LogToFile = true;
    public bool VerboseLog = false;
    // 意图武装后多久没等到对话链路就自动作废（秒）
    public float IntentTimeoutSeconds = 20f;

    public static VisitConfig Load(string pluginDir)
    {
        // v1.3.0：配置收进 config\ 子目录，改名 lanternvisit.json
        string path = Path.Combine(Path.Combine(pluginDir, "config"), "lanternvisit.json");
        try { Directory.CreateDirectory(Path.Combine(pluginDir, "config")); } catch { }
        string template =
            "{\n"
            + "  \"_comment\": \"LanternVisit 独立配置（借壳 Skier=type8，入口=主界面邀请访问按钮）。ImageFile/BgmFile 相对 media 目录。\",\n"
            + "  \"TraderId\": \"" + DefaultTraderId + "\",\n"
            + "  \"ShellTraderId\": \"" + DefaultShellTraderId + "\",\n"
            + "  \"ShellTraderType\": " + DefaultShellTraderType + ",\n"
            + "  \"MainDialogId\": \"" + DefaultMainDialogId + "\",\n"
            + "  \"ImageFile\": \"" + DefaultImageFile + "\",\n"
            + "  \"BgmFile\": \"" + DefaultBgmFile + "\",\n"
            + "  \"MusicVolume\": 20,\n"
            + "  \"DisplayName\": \"" + DefaultDisplayName + "\",\n"
            + "  \"BackgroundColor\": \"#000000\",\n"
            + "  \"MediaDir\": \"media/leaf\",\n"
            + "  \"ExitHoldSeconds\": 4.0,\n"
            + "  \"IntentTimeoutSeconds\": 20.0,\n"
            + "  \"LogToFile\": true,\n"
            + "  \"VerboseLog\": false\n"
            + "}\n";
        string json;
        try
        {
            json = File.Exists(path) ? File.ReadAllText(path) : template;
            if (!File.Exists(path)) File.WriteAllText(path, template);
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LanternVisit] 读取 lanternvisit.json 失败，使用内置默认: " + ex.Message);
            json = template;
        }

        var c = new VisitConfig
        {
            TraderId = SmallJson.Str(json, "TraderId", DefaultTraderId),
            ShellTraderId = SmallJson.Str(json, "ShellTraderId", DefaultShellTraderId),
            ShellTraderType = SmallJson.Int(json, "ShellTraderType", DefaultShellTraderType),
            MainDialogId = SmallJson.Str(json, "MainDialogId", DefaultMainDialogId),
            ImageFile = SmallJson.Str(json, "ImageFile", DefaultImageFile),
            BgmFile = SmallJson.Str(json, "BgmFile", DefaultBgmFile),
            MusicVolume = SmallJson.Int(json, "MusicVolume", 20),
            DisplayName = SmallJson.Str(json, "DisplayName", DefaultDisplayName),
            BackgroundColor = SmallJson.Str(json, "BackgroundColor", "#000000"),
            MediaDir = SmallJson.Str(json, "MediaDir", "media\\leaf"),
            ExitHoldSeconds = (float)SmallJson.Dbl(json, "ExitHoldSeconds", 4.0),
            IntentTimeoutSeconds = (float)SmallJson.Dbl(json, "IntentTimeoutSeconds", 20.0),
            LogToFile = SmallJson.Bool(json, "LogToFile", true),
            VerboseLog = SmallJson.Bool(json, "VerboseLog", false),
        };
        if (c.MusicVolume < 0) c.MusicVolume = 0;
        if (c.MusicVolume > 100) c.MusicVolume = 100;
        if (string.IsNullOrEmpty(c.MediaDir)) c.MediaDir = "media\\leaf";
        return c;
    }
}
