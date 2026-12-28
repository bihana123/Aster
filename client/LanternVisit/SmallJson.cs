using System;
using System.Globalization;
using System.IO;

namespace LanternVisit;

// 极简 JSON 字段读取：只服务于本插件的两份配置，键不存在返回默认值。（与 LeafVisit 的 SmallJson 同款实现，独立拷贝）
public static class SmallJson
{
    public static string ReadFileOrTemplate(string path, string template, Action<string, string> onError)
    {
        try
        {
            if (!File.Exists(path))
            {
                File.WriteAllText(path, template);
                return template;
            }
            return File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            onError?.Invoke(path, ex.Message);
            return template;
        }
    }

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
        return int.TryParse(t.Trim().TrimEnd(','), NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) ? r : def;
    }

    public static double Dbl(string json, string key, double def)
    {
        string t = Find(json, key);
        if (t == null) return def;
        return double.TryParse(t.Trim().TrimEnd(','), NumberStyles.Float, CultureInfo.InvariantCulture, out var r) ? r : def;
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
