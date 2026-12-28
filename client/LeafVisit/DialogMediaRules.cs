using System;
using System.Collections.Generic;
using System.IO;

namespace LeafVisit;

public class DialogMediaStep
{
    public string LineId = "";
    // v1.11.0：image 省略(null) = 不改图；image="" = 纯黑；其余为图片文件名。
    public bool HasImage;
    public string Image = "";
    public bool KeepImage;       // true = 本条只切歌/停歌，不动当前图（等价于省略 image）
    // v1.8.0：文本锚点——按行文本匹配。v1.11.0 起优先精确整行 TextEquals，TextContains 仅作兜底。
    public string TextEquals = "";
    public string TextContains = "";
    // v1.9.0：逐行音乐（留空 = 不切歌）。命中锚点行时切换 BGM，对话切走/访问结束自动还原默认曲。
    public string Music = "";
    public bool StopMusic;       // v1.11.0：命中该行时停止当前音乐（可与 KeepImage 搭配成“只停歌”）
    public int Volume = 20;
}

public class DialogMediaRule
{
    public string DialogId = "";
    public string Image = "";
    public string Music = "";
    public int Volume = 80;
    // v1.1.0：对话内逐行规则（优先按服务端编译器分配的行 id 精确匹配）
    public List<DialogMediaStep> Steps = new List<DialogMediaStep>();

    public DialogMediaStep FindStep(string lineId)
    {
        for (int i = 0; i < Steps.Count; i++)
            if (Steps[i].LineId == lineId) return Steps[i];
        return null;
    }

    // v1.11.0：① lineId 精确 → ② textEquals 整行精确 → ③ textContains 子串兜底（仅对声明了文本锚点的生效）。
    public DialogMediaStep FindStep(string lineId, string lineText)
    {
        for (int i = 0; i < Steps.Count; i++)
        {
            var s = Steps[i];
            if (!string.IsNullOrEmpty(s.LineId) && s.LineId == lineId) return s;
        }
        if (string.IsNullOrEmpty(lineText)) return null;
        for (int i = 0; i < Steps.Count; i++)
        {
            var s = Steps[i];
            if (!string.IsNullOrEmpty(s.TextEquals) && lineText == s.TextEquals) return s;
        }
        for (int i = 0; i < Steps.Count; i++)
        {
            var s = Steps[i];
            if (!string.IsNullOrEmpty(s.TextContains) && lineText.Contains(s.TextContains)) return s;
        }
        return null;
    }
}

public static class DialogMediaRules
{
    private static readonly List<DialogMediaRule> Rules = new List<DialogMediaRule>();
    private static string _lastChangedUtcTicks; // null=未加载

    // 只要文件没改过就复用缓存，避免每次进入访问都重读磁盘。
    public static void EnsureLoaded(string pluginDir)
    {
        // 2026-12-27：规则文件与 config 合并，统一放插件目录的 config\ 下（leaf_rules.json，与三份 *visit.json 并列）
        string path = Path.Combine(Path.Combine(pluginDir, "config"), "leaf_rules.json");
        try
        {
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, DefaultJson());
                Rules.Clear();
                _lastChangedUtcTicks = null;
                Plugin.LogInfo("[LeafVisit] leaf_rules.json 不存在，已写入默认模板（rules 目录）");
                return;
            }
            string ticks = File.GetLastWriteTimeUtc(path).Ticks.ToString();
            if (ticks == _lastChangedUtcTicks) return;
            Rules.Clear();
            _lastChangedUtcTicks = ticks;
            Parse(File.ReadAllText(path));
            int stepCount = 0;
            foreach (var r in Rules) stepCount += r.Steps.Count;
            Plugin.LogInfo("[LeafVisit] leaf_rules.json 已加载: " + Rules.Count + " 条规则, " + stepCount + " 个逐行锚点");
            ValidateMusic(pluginDir);
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LeafVisit] leaf_rules.json 加载失败: " + ex);
            _lastChangedUtcTicks = null;
        }
    }

    public static DialogMediaRule Find(string dialogId)
    {
        foreach (var r in Rules)
            if (r.DialogId == dialogId) return r;
        return null;
    }

    // 音乐引用校验：规则里的 music / steps[].music 只允许写 manifest 已登记的 clipName。
    private static void ValidateMusic(string pluginDir)
    {
        try
        {
            string mediaDir = VisitDirector.Cfg != null ? VisitDirector.Cfg.MediaDir : "media\\leaf";
            string mediaRoot = Path.Combine(pluginDir, mediaDir);
            int total = 0, bad = 0;
            foreach (var r in Rules)
            {
                if (!string.IsNullOrEmpty(r.Music))
                {
                    total++;
                    if (!AudioBundleLoader.ValidateMusicRef(mediaRoot, r.Music, "leaf_rules.json dialogId=" + r.DialogId)) bad++;
                }
                foreach (var s in r.Steps)
                {
                    if (string.IsNullOrEmpty(s.Music)) continue;
                    total++;
                    if (!AudioBundleLoader.ValidateMusicRef(mediaRoot, s.Music, "leaf_rules.json dialogId=" + r.DialogId + " lineId=" + s.LineId)) bad++;
                }
            }
            if (bad > 0) Plugin.LogError("[LeafVisit] leaf_rules.json 音乐引用校验: " + bad + " / " + total + " 处无效（只允许写 manifest 的 clipName）");
            else if (total > 0) Plugin.LogInfo("[LeafVisit] 音乐引用校验通过: " + total + " 处 clipName");
        }
        catch (Exception ex) { Plugin.LogError("[LeafVisit] 音乐引用校验异常: " + ex.Message); }
    }

    // v1.1.0：steps 数组带嵌套 {}，原"找下一个 }"的解析器不再适用。
    // 改为括号深度感知扫描：先取 "rules" 数组体，再在其中提取顶层 {...} 规则块。
    private static void Parse(string json)
    {
        string rulesBody = ArrayBody(json, "rules");
        if (rulesBody == null) return;
        foreach (string block in BraceBlocks(rulesBody))
        {
            string id = SmallJson.Str(block, "dialogId", "");
            if (string.IsNullOrEmpty(id)) continue;
            var rule = new DialogMediaRule
            {
                DialogId = id,
                Image = SmallJson.Str(block, "image", ""),
                Music = SmallJson.Str(block, "music", ""),
                Volume = SmallJson.Int(block, "volume", 80),
            };
            string stepsBody = ArrayBody(block, "steps");
            if (stepsBody != null)
            {
                foreach (string sb in BraceBlocks(stepsBody))
                {
                    string lineId = SmallJson.Str(sb, "lineId", "");
                    string textEquals = SmallJson.Str(sb, "textEquals", "");
                    string textContains = SmallJson.Str(sb, "textContains", "");
                    if (string.IsNullOrEmpty(lineId) && string.IsNullOrEmpty(textEquals) && string.IsNullOrEmpty(textContains)) continue;
                    bool hasImage = HasKey(sb, "image");
                    rule.Steps.Add(new DialogMediaStep
                    {
                        LineId = lineId,
                        HasImage = hasImage,
                        Image = SmallJson.Str(sb, "image", ""),
                        KeepImage = SmallJson.Bool(sb, "keepImage", false),
                        TextEquals = textEquals,
                        TextContains = textContains,
                        Music = SmallJson.Str(sb, "music", ""),
                        StopMusic = SmallJson.Bool(sb, "stopMusic", false),
                        Volume = SmallJson.Int(sb, "volume", 20),
                    });
                }
            }
            Rules.Add(rule);
        }
    }

    // 取 "key" 指向的 [...] 数组体（不含外层括号）；不支持嵌套同名键，跳过字符串字面量。
    private static bool HasKey(string json, string key)
    {
        string token = "\"" + key + "\"";
        int i = json.IndexOf(token, StringComparison.Ordinal);
        if (i < 0) return false;
        int c = json.IndexOf(':', i + token.Length);
        return c > 0;
    }

    // 取 "key" 指向的 [...] 数组体（不含外层括号）；不支持嵌套同名键，跳过字符串字面量。
    private static string ArrayBody(string json, string key)
    {
        int ki = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
        if (ki < 0) return null;
        int ab = json.IndexOf('[', ki);
        if (ab < 0) return null;
        int depth = 0;
        bool inStr = false;
        for (int i = ab; i < json.Length; i++)
        {
            char ch = json[i];
            if (inStr) { if (ch == '\\') i++; else if (ch == '"') inStr = false; continue; }
            if (ch == '"') inStr = true;
            else if (ch == '[') depth++;
            else if (ch == ']') { depth--; if (depth == 0) return json.Substring(ab + 1, i - ab - 1); }
        }
        return null;
    }

    // 提取 body 中所有顶层 {...} 块（不含外层大括号），深度感知。
    private static List<string> BraceBlocks(string body)
    {
        var res = new List<string>();
        int depth = 0, st = -1;
        bool inStr = false;
        for (int i = 0; i < body.Length; i++)
        {
            char ch = body[i];
            if (inStr) { if (ch == '\\') i++; else if (ch == '"') inStr = false; continue; }
            if (ch == '"') inStr = true;
            else if (ch == '{') { if (depth == 0) st = i; depth++; }
            else if (ch == '}')
            {
                depth--;
                if (depth == 0 && st >= 0) { res.Add(body.Substring(st + 1, i - st - 1)); st = -1; }
                if (depth < 0) depth = 0;
            }
        }
        return res;
    }

    private static string DefaultJson()
    {
        return "{\n"
            + "  \"_comment\": \"对话级媒体规则（image/music 相对 media 目录，music 留空则停掉当前音乐）。steps=对话内逐行切图锚点：lineId 为服务端编译器分配的行 id，或 textContains 为行文本子串（节点增删不会失效，推荐）；image 留空表示纯黑铺满，其余行保持当前图。\",\n"
            + "  \"rules\": [\n"
            + "    {\n"
            + "      \"dialogId\": \"请替换成对话节点Id\", \"image\": \"q26.png\", \"music\": \"\", \"volume\": 80,\n"
            + "      \"steps\": [\n"
            + "        { \"textContains\": \"行文本子串\", \"image\": \"\" },\n"
            + "        { \"textContains\": \"行文本子串\", \"image\": \"另一张图.png\" }\n"
            + "      ]\n"
            + "    }\n"
            + "  ]\n"
            + "}\n";
    }
}
