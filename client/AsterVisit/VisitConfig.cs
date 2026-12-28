using System;
using System.IO;
using UnityEngine;

namespace AsterVisit;

// 运行时配置：从插件目录 config\astervisit.json 读取（v4.3.0 Mods 目录整合），可自行修改，无需重新编译。
public class VisitConfig
{
    // Aster 自定义商人 ID（服务端 AsterTrader base.json 的 _id）
    public string AsterTraderId = "65a0000000000000000000a2";

    // 借壳商人：Aster 没有自己的 3D 访问场景，复用该商人的 3D 场景/动画，
    // 但对话数据仍走 Aster 自己的 traderId。
    // 默认 Ragman（服装商，ETraderType=2，场景 Vendors_Ragman）。
    public string ShellTraderId = "5ac3b934156ae10c4430e83c";
    public int ShellTraderType = 2; // ETraderType: Ragman=2, Prapor=4, Terapevt=5, Mechanic=7, Skier=8, Jaeger=12 ...

    // 隐藏借壳商人的 3D 模型（NPC），避免任何边缘穿帮
    public bool HideShellNpc = true;
    // 是否额外隐藏借壳场景环境（家具/灯光）。媒体层本就不透明铺满、盖住 3D，
    // 默认 false 更稳；如发现背景仍有穿帮可改为 true。
    public bool HideShellEnvironment = false;

    // 无媒体文件时的背景色（十六进制，默认纯黑）
    public string BackgroundColor = "#000000";

    // 是否把背景铺满（视频/图片拉伸到全屏）
    public bool StretchToFill = true;

    // 视频音量（0-100）
    public int VideoVolume = 0;

    // v2.8.2 访问界面默认背景音乐（只写 media\<归属>\bundles\manifest.json 里登记的 clipName，如 aster_hinorefune；留空 "" = 不播放默认音乐）。
    // 进入访问即循环播放；对话级媒体规则命中时让位给规则音乐，对话切走自动切回；离开访问停止。
    public string BgmFile = "aster_hinorefune";
    // v2.8.2 默认背景音乐音量（0-100；对话级媒体规则的音量仍在 media_rules.json 各规则里）
    public int MusicVolume = 40;

    // 加载界面（"正在前往 XXX"）上显示的名字。借壳时原版会显示借壳商人的名字，
    // 这里改成 Aster 的名字（可自行改成中文名，如 "阿斯特"）。
    public string AsterDisplayName = "Aster";

    // 离开对话后，媒体层继续保持多少秒，用来盖住场景卸载过程中短暂露出的借壳 3D 场景。
    // v2.7 该字段为「兜底上限秒」：正常由 LoadingScreen.Close 事件驱动立即清理；
    // 仅当事件丢失时按此秒数强制清理（一次性协程，非每秒轮询）。慢机器可调大到 5~6。
    public double ExitHoldSeconds = 4.0;

    // 调试日志（写入插件目录 astervisit.log）。默认关：避免每次写日志都同步落盘造成卡顿。
    public bool LogToFile = false;

    // 媒体目录（插件目录下），里面放图片(png/jpg)或视频(mp4/webm)，可自行替换。
    // v4.3.0：Mods 目录整合——Aster 媒体收进 media\aster\（json 里 MediaDir 仍可覆盖）。
    [NonSerialized] public string MediaDir = "media\\aster";

    public static VisitConfig Load(string dir)
    {
        var cfg = new VisitConfig();
        try
        {
            string path = Path.Combine(Path.Combine(dir, "config"), "astervisit.json");
            try { Directory.CreateDirectory(Path.Combine(dir, "config")); } catch { }
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                SimpleJson(cfg, json);
            }
            else
            {
                File.WriteAllText(path, DefaultJson());
            }
        }
        catch (Exception e)
        {
            Debug.LogError("[AsterVisit] config load failed: " + e);
        }
        return cfg;
    }

    // 极简 JSON 解析（只处理本配置的平铺字段，避免引入额外依赖）
    private static void SimpleJson(VisitConfig c, string json)
    {
        c.AsterTraderId = Str(json, "AsterTraderId", c.AsterTraderId);
        c.ShellTraderId = Str(json, "ShellTraderId", c.ShellTraderId);
        c.ShellTraderType = Int(json, "ShellTraderType", c.ShellTraderType);
        c.HideShellNpc = Bool(json, "HideShellNpc", c.HideShellNpc);
        c.HideShellEnvironment = Bool(json, "HideShellEnvironment", c.HideShellEnvironment);
        c.BackgroundColor = Str(json, "BackgroundColor", c.BackgroundColor);
        c.StretchToFill = Bool(json, "StretchToFill", c.StretchToFill);
        c.VideoVolume = Int(json, "VideoVolume", c.VideoVolume);
        c.BgmFile = Str(json, "BgmFile", c.BgmFile);
        c.MusicVolume = Int(json, "MusicVolume", c.MusicVolume);
        c.AsterDisplayName = Str(json, "AsterDisplayName", c.AsterDisplayName);
        c.ExitHoldSeconds = Double(json, "ExitHoldSeconds", c.ExitHoldSeconds);
        c.LogToFile = Bool(json, "LogToFile", c.LogToFile);
    }

    public static string DefaultJson()
    {
        return
            "{\n" +
            "  \"AsterTraderId\": \"65a0000000000000000000a2\",\n" +
            "  \"ShellTraderId\": \"5ac3b934156ae10c4430e83c\",\n" +
            "  \"ShellTraderType\": 2,\n" +
            "  \"_comment_ShellTraderType\": \"Ragman=2 Prapor=4 Terapevt=5 Mechanic=7 Skier=8 Jaeger=12\",\n" +
            "  \"HideShellNpc\": true,\n" +
            "  \"HideShellEnvironment\": false,\n" +
            "  \"BackgroundColor\": \"#000000\",\n" +
            "  \"StretchToFill\": true,\n" +
            "  \"VideoVolume\": 0,\n" +
            "  \"BgmFile\": \"aster_hinorefune\",\n" +
            "  \"_comment_BgmFile\": \"访问界面默认背景音乐，只写 bundles\\\\manifest.json 里登记的 clipName（如 aster_hinorefune），留空则不播放\",\n" +
            "  \"MusicVolume\": 40,\n" +
            "  \"_comment_MusicVolume\": \"默认背景音乐音量 0-100\",\n" +
            "  \"AsterDisplayName\": \"Aster\",\n" +
            "  \"_comment_AsterDisplayName\": \"加载界面显示的名字，可改成中文\",\n" +
            "  \"ExitHoldSeconds\": 4.0,\n" +
            "  \"_comment_ExitHoldSeconds\": \"兜底上限秒（正常由事件驱动清理，此值仅在事件丢失时兜底；慢机器可调5-6）\",\n" +
            "  \"LogToFile\": false\n" +
            "}\n";
    }

    private static double Double(string json, string key, double def)
    {
        string m = Find(json, key);
        if (m == null) return def;
        return double.TryParse(m.Trim().TrimEnd(','), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : def;
    }

    private static string Str(string json, string key, string def)
    {
        string m = Find(json, key);
        if (m == null) return def;
        m = m.Trim();
        if (m.StartsWith("\"")) m = m.Substring(1);
        if (m.EndsWith("\"")) m = m.Substring(0, m.Length - 1);
        return m;
    }

    private static int Int(string json, string key, int def)
    {
        string m = Find(json, key);
        if (m == null) return def;
        return int.TryParse(m.Trim().TrimEnd(','), out int v) ? v : def;
    }

    private static bool Bool(string json, string key, bool def)
    {
        string m = Find(json, key);
        if (m == null) return def;
        m = m.Trim().TrimEnd(',').ToLowerInvariant();
        if (m.StartsWith("\"")) return m.Contains("true");
        return m.StartsWith("true") || m == "1";
    }

    // 返回 key 冒号后的原始内容（到行尾/逗号）
    private static string Find(string json, string key)
    {
        string pat = "\"" + key + "\"";
        int i = json.IndexOf(pat, StringComparison.Ordinal);
        if (i < 0) return null;
        int colon = json.IndexOf(':', i + pat.Length);
        if (colon < 0) return null;
        int end = json.IndexOfAny(new[] { ',', '\n', '\r' }, colon + 1);
        if (end < 0) end = json.Length;
        return json.Substring(colon + 1, end - colon - 1).Trim();
    }
}
