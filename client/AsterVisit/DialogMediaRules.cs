using System;
using System.Collections.Generic;
using System.IO;

namespace AsterVisit;

public class DialogMediaStep
{
    public string LineId = "";
    // v4.7.0：image 省略(null) = 不改图；image="" = 纯黑；其余为图片文件名。
    public bool HasImage;
    public string Image = "";
    public bool KeepImage;       // true = 本条只切歌/停歌，不动当前图（等价于省略 image）
    public string TextEquals = "";
    public string TextContains = "";
    public string Music = "";
    public bool StopMusic;
    public int Volume = 20;
}

public class DialogMediaRule
{
    public string DialogId = "";
    public string Image = "";
    public string Music = "";
    public int Volume = 80;
    // v4.7.0：对话内逐行规则（优先按服务端编译器分配的行 id 精确匹配）
    public List<DialogMediaStep> Steps = new List<DialogMediaStep>();

    public DialogMediaStep FindStep(string lineId)
    {
        for (int i = 0; i < Steps.Count; i++)
            if (Steps[i].LineId == lineId) return Steps[i];
        return null;
    }

    // ① lineId 精确 → ② textEquals 整行精确 → ③ textContains 子串兜底（仅对声明了文本锚点的生效）。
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
    private const string RulesFileName = "aster_rules.json";
    private static readonly List<DialogMediaRule> Rules = new List<DialogMediaRule>();
    private static string _lastChangedUtcTicks; // null=未加载

    public static void Load(string pluginDir)
    {
        // 2026-12-27：规则文件与 config 合并，统一放插件目录的 config\ 下
        string path = Path.Combine(Path.Combine(pluginDir, "config"), RulesFileName);
        try
        {
            if (!File.Exists(path))
            {
                Rules.Clear();
                _lastChangedUtcTicks = null;
                Plugin.LogError("[AsterVisit] " + RulesFileName + " 不存在: " + path);
                return;
            }
            string ticks = File.GetLastWriteTimeUtc(path).Ticks.ToString();
            if (ticks == _lastChangedUtcTicks) return;
            Rules.Clear();
            _lastChangedUtcTicks = ticks;
            Parse(File.ReadAllText(path));
            int stepCount = 0;
            foreach (var r in Rules) stepCount += r.Steps.Count;
            Plugin.LogInfo("[AsterVisit] " + RulesFileName + " 已加载: " + Rules.Count + " 条规则, " + stepCount + " 个逐行锚点");
            ValidateMusic(pluginDir);
        }
        catch (Exception ex)
        {
            Plugin.LogError("[AsterVisit] " + RulesFileName + " 加载失败: " + ex);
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
            string mediaDir = VisitDirector.Cfg != null ? VisitDirector.Cfg.MediaDir : "media\\aster";
            string mediaRoot = Path.Combine(pluginDir, mediaDir);
            int total = 0, bad = 0;
            foreach (var r in Rules)
            {
                if (!string.IsNullOrEmpty(r.Music))
                {
                    total++;
                    if (!AudioBundleLoader.ValidateMusicRef(mediaRoot, r.Music, RulesFileName + " dialogId=" + r.DialogId)) bad++;
                }
                foreach (var s in r.Steps)
                {
                    if (string.IsNullOrEmpty(s.Music)) continue;
                    total++;
                    if (!AudioBundleLoader.ValidateMusicRef(mediaRoot, s.Music, RulesFileName + " dialogId=" + r.DialogId + " lineId=" + s.LineId)) bad++;
                }
            }
            if (bad > 0) Plugin.LogError("[AsterVisit] " + RulesFileName + " 音乐引用校验: " + bad + " / " + total + " 处无效（只允许写 manifest 的 clipName）");
            else if (total > 0) Plugin.LogInfo("[AsterVisit] 音乐引用校验通过: " + total + " 处 clipName");
        }
        catch (Exception ex) { Plugin.LogError("[AsterVisit] 音乐引用校验异常: " + ex.Message); }
    }

    private static void Parse(string json)
    {
        string rulesBody = ArrayBody(json, "rules");
        if (rulesBody == null) return;
        foreach (string block in BraceBlocks(rulesBody))
        {
            string id = Small.Str(block, "dialogId", "");
            if (string.IsNullOrEmpty(id)) continue;
            var rule = new DialogMediaRule
            {
                DialogId = id,
                Image = Small.Str(block, "image", ""),
                Music = Small.Str(block, "music", ""),
                Volume = Small.Int(block, "volume", 80),
            };
            string stepsBody = ArrayBody(block, "steps");
            if (stepsBody != null)
            {
                foreach (string sb in BraceBlocks(stepsBody))
                {
                    string lineId = Small.Str(sb, "lineId", "");
                    string textEquals = Small.Str(sb, "textEquals", "");
                    string textContains = Small.Str(sb, "textContains", "");
                    if (string.IsNullOrEmpty(lineId) && string.IsNullOrEmpty(textEquals) && string.IsNullOrEmpty(textContains)) continue;
                    bool hasImage = HasKey(sb, "image");
                    rule.Steps.Add(new DialogMediaStep
                    {
                        LineId = lineId,
                        HasImage = hasImage,
                        Image = Small.Str(sb, "image", ""),
                        KeepImage = Small.Bool(sb, "keepImage", false),
                        TextEquals = textEquals,
                        TextContains = textContains,
                        Music = Small.Str(sb, "music", ""),
                        StopMusic = Small.Bool(sb, "stopMusic", false),
                        Volume = Small.Int(sb, "volume", 20),
                    });
                }
            }
            Rules.Add(rule);
        }
    }

    private static bool HasKey(string json, string key)
    {
        string token = "\"" + key + "\"";
        int i = json.IndexOf(token, StringComparison.Ordinal);
        if (i < 0) return false;
        int c = json.IndexOf(':', i + token.Length);
        return c > 0;
    }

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

    private static class Small
    {
        public static string Str(string json, string key, string def)
        {
            string t = Find(json, key);
            if (t == null) return def;
            t = t.Trim();
            if (t.StartsWith("\"")) t = t.Substring(1);
            if (t.EndsWith("\"")) t = t.Substring(0, t.Length - 1);
            return t;
        }

        public static int Int(string json, string key, int def)
        {
            string t = Find(json, key);
            if (t == null) return def;
            return int.TryParse(t.Trim().TrimEnd(','), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var r) ? r : def;
        }

        public static bool Bool(string json, string key, bool def)
        {
            string t = Find(json, key);
            if (t == null) return def;
            t = t.Trim().TrimEnd(',').ToLowerInvariant();
            if (t.StartsWith("\"")) return t.Contains("true");
            return t == "true" || t == "1";
        }

        private static string Find(string json, string key)
        {
            string token = "\"" + key + "\"";
            int i = json.IndexOf(token, StringComparison.Ordinal);
            if (i < 0) return null;
            int c = json.IndexOf(':', i + token.Length);
            if (c < 0) return null;
            int e = json.IndexOfAny(new[] { ',', '\n', '\r' }, c + 1);
            if (e < 0) e = json.Length;
            return json.Substring(c + 1, e - c - 1).Trim();
        }
    }
}