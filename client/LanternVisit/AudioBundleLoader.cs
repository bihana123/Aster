using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace LanternVisit;

// v4.7.5：AudioClip / AssetBundle 音乐加载器（manifest 驱动，只认 clipName）。
// 规则文件：<mediaDir>\bundles\manifest.json（Aster / Leaf / Lantern 三套插件共用同一套 JSON 结构）：
// {
//   "version": 1,
//   "media": "media/aster",
//   "containerRoot": "assets/aster/audio",
//   "tracks": [
//     { "source": "原曲名（仅溯源备注，代码不读）", "aliases": [], "clipName": "aster_xxx",
//       "bundle": "aster_xxx.bundle", "containerPath": "assets/aster/audio/aster_xxx.wav" }
//   ]
// }
// 引用规范：config 的 BgmFile 与 rules 的 music / steps[].music 只允许写 manifest 里登记的 clipName
// （纯名字，无扩展名、无路径，如 aster_hinorefune）。不再接受原 mp3/wav 文件名、别名或带扩展名的写法；
// manifest 是唯一权威，未登记 / bundle 缺失都会报 error 日志。
internal static class AudioBundleLoader
{
    private const string BundleDirName = "bundles";
    private const string ManifestFileName = "manifest.json";

    private sealed class ClipEntry
    {
        public string ClipName;
        public string BundleFile;
        public string ContainerPath;
    }

    private sealed class ManifestData
    {
        public string Ticks;
        public Dictionary<string, ClipEntry> Map = new Dictionary<string, ClipEntry>(StringComparer.OrdinalIgnoreCase);
        public int TrackCount;
    }

    private static readonly Dictionary<string, ManifestData> Manifests =
        new Dictionary<string, ManifestData>(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, AssetBundle> Bundles =
        new Dictionary<string, AssetBundle>(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, AudioClip> Clips =
        new Dictionary<string, AudioClip>(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<int> ManagedClipIds = new HashSet<int>();

    private static string BundleDirFor(string audioPath)
    {
        try
        {
            string dir = Path.GetDirectoryName(audioPath) ?? "";
            return Path.Combine(dir, BundleDirName);
        }
        catch { return BundleDirName; }
    }

    // ---------------- manifest（JSON 规则）读取 ----------------

    private static ManifestData EnsureManifest(string bundleDir)
    {
        string manifestPath = Path.Combine(bundleDir, ManifestFileName);
        string ticks = "missing";
        try
        {
            if (File.Exists(manifestPath))
                ticks = File.GetLastWriteTimeUtc(manifestPath).Ticks + ":" + new FileInfo(manifestPath).Length;
        }
        catch { }

        if (Manifests.TryGetValue(bundleDir, out ManifestData cached) && cached.Ticks == ticks)
            return cached;

        var md = new ManifestData { Ticks = ticks };
        try
        {
            if (File.Exists(manifestPath))
            {
                ParseManifest(File.ReadAllText(manifestPath), md, bundleDir);
                Plugin.LogInfo("[音频][Bundle] manifest 规则已加载: " + manifestPath + " 曲目=" + md.TrackCount);
            }
            else
            {
                Plugin.LogError("[音频][Bundle] manifest 规则文件不存在: " + manifestPath);
            }
        }
        catch (Exception e)
        {
            Plugin.LogError("[音频][Bundle] manifest 规则解析失败: " + manifestPath + " : " + e.Message);
        }
        Manifests[bundleDir] = md;
        return md;
    }

    private static void ParseManifest(string json, ManifestData md, string bundleDir)
    {
        string body = ArrayBody(json, "tracks");
        if (body == null) return;
        foreach (string block in BraceBlocks(body))
        {
            string clipName = Str(block, "clipName");
            if (string.IsNullOrEmpty(clipName)) continue;
            string bundleFile = Str(block, "bundle");
            if (string.IsNullOrEmpty(bundleFile)) bundleFile = clipName + ".bundle";
            string containerPath = Str(block, "containerPath");
            if (string.IsNullOrEmpty(containerPath)) containerPath = "assets/" + clipName + "/audio/" + clipName + ".wav";

            var entry = new ClipEntry
            {
                ClipName = clipName,
                BundleFile = bundleFile,
                ContainerPath = containerPath,
            };
            md.TrackCount++;

            // 规范：只登记 clipName（source / aliases / bundle 文件名一律不作引用键）
            md.Map[clipName.Trim()] = entry;

            try
            {
                string bundlePath = Path.Combine(bundleDir, bundleFile);
                if (!File.Exists(bundlePath))
                    Plugin.LogError("[音频][Bundle] manifest 登记的 bundle 文件不存在: " + bundlePath + " (clipName=" + clipName + ")");
            }
            catch { }
        }
    }

    // 取 "key" 指向的 [...] 数组体（不含外层括号），跳过字符串字面量。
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

    // 读 "key": "值"（转义仅处理 \" 与 \\）。
    private static string Str(string json, string key)
    {
        int ki = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
        if (ki < 0) return "";
        int c = json.IndexOf(':', ki + key.Length + 2);
        if (c < 0) return "";
        int i = c + 1;
        while (i < json.Length && (json[i] == ' ' || json[i] == '\t' || json[i] == '\r' || json[i] == '\n')) i++;
        if (i >= json.Length || json[i] != '"') return "";
        i++;
        var sb = new System.Text.StringBuilder();
        while (i < json.Length)
        {
            char ch = json[i];
            if (ch == '\\' && i + 1 < json.Length) { sb.Append(json[i + 1]); i += 2; continue; }
            if (ch == '"') break;
            sb.Append(ch);
            i++;
        }
        return sb.ToString();
    }

    // 读 "key": ["a", "b"] 字符串数组。
    private static List<string> StrArray(string json, string key)
    {
        var res = new List<string>();
        int ki = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
        if (ki < 0) return res;
        int ab = json.IndexOf('[', ki);
        if (ab < 0) return res;
        int i = ab + 1;
        while (i < json.Length)
        {
            char ch = json[i];
            if (ch == ']') break;
            if (ch == '"')
            {
                i++;
                var sb = new System.Text.StringBuilder();
                while (i < json.Length)
                {
                    char c = json[i];
                    if (c == '\\' && i + 1 < json.Length) { sb.Append(json[i + 1]); i += 2; continue; }
                    if (c == '"') { i++; break; }
                    sb.Append(c);
                    i++;
                }
                res.Add(sb.ToString());
                continue;
            }
            i++;
        }
        return res;
    }

    // ---------------- 解析 / 加载 ----------------

    private static bool TryResolve(string audioPath, out string bundleDir, out ClipEntry entry)
    {
        bundleDir = null;
        entry = null;
        try
        {
            if (string.IsNullOrEmpty(audioPath)) return false;
            // 规范：只接受纯 clipName（取末段文件名后不得带扩展名 / 路径分隔符）
            string clip = Path.GetFileName(audioPath.Trim());
            if (string.IsNullOrEmpty(clip)) return false;
            if (clip.IndexOf('.') >= 0 || clip.IndexOf('/') >= 0 || clip.IndexOf('\\') >= 0) return false;
            bundleDir = BundleDirFor(audioPath);
            var md = EnsureManifest(bundleDir);
            if (md.Map.TryGetValue(clip, out ClipEntry mapped))
            {
                entry = mapped;
                return true;
            }
            // 不再有"bundles 目录有同名 .bundle 就当 clip"的兜底：manifest 未登记 = 无效
        }
        catch { }
        return false;
    }

    // 启动/加载期校验：配置 BgmFile、规则 music / steps[].music 必须是 manifest 已登记的 clipName。
    // mediaDirFull = 插件目录 + MediaDir（如 ...\media\aster）。
    public static bool ValidateMusicRef(string mediaDirFull, string refValue, string where)
    {
        try
        {
            if (string.IsNullOrEmpty(refValue)) return true;
            string audioPath = Path.Combine(mediaDirFull, refValue.Trim());
            if (HasBundleFor(audioPath)) return true;
            Plugin.LogError("[音频] 引用了未登记的 clipName（只允许写 bundles\\manifest.json 的 clipName）: \""
                + refValue + "\"  @ " + where);
            return false;
        }
        catch { return false; }
    }

    public static bool TryResolveClip(string audioPath, out string clipName)
    {
        clipName = null;
        if (!TryResolve(audioPath, out _, out ClipEntry entry)) return false;
        clipName = entry.ClipName;
        return true;
    }

    public static bool HasBundleFor(string audioPath)
    {
        try
        {
            if (!TryResolve(audioPath, out string bundleDir, out ClipEntry entry)) return false;
            return File.Exists(Path.Combine(bundleDir, entry.BundleFile));
        }
        catch { return false; }
    }

    public static bool IsManagedClip(AudioClip clip)
    {
        try
        {
            if (clip == null || clip.Equals(null)) return false;
            return ManagedClipIds.Contains(clip.GetInstanceID());
        }
        catch { return false; }
    }

    // 主线程同步加载（AssetBundle.LoadFromFile 很快，AudioClip 用 Streaming 不整段读入内存）。
    public static AudioClip LoadForAudioPath(string audioPath, string tag)
    {
        try
        {
            if (!TryResolve(audioPath, out string bundleDir, out ClipEntry entry))
            {
                Plugin.LogError(tag + " [音频][Bundle] 未找到音频对应的 AudioBundle 映射(检查 bundles\\manifest.json): " + audioPath);
                return null;
            }
            string bundlePath = Path.Combine(bundleDir, entry.BundleFile);
            if (!File.Exists(bundlePath))
            {
                Plugin.LogError(tag + " [音频][Bundle] bundle 文件不存在: " + bundlePath);
                return null;
            }

            // 同一次游戏进程内缓存 AssetBundle 与 AudioClip（不 Unload，避免场景切换后重复加载/引用失效）
            if (!Bundles.TryGetValue(bundlePath, out AssetBundle bundle) || bundle == null || bundle.Equals(null))
            {
                bundle = AssetBundle.LoadFromFile(bundlePath);
                if (bundle == null || bundle.Equals(null))
                {
                    Plugin.LogError(tag + " [音频][Bundle] AssetBundle.LoadFromFile 返回空: " + bundlePath);
                    return null;
                }
                Bundles[bundlePath] = bundle;
                Plugin.LogInfo(tag + " [音频][Bundle] AssetBundle 已加载: " + Path.GetFileName(bundlePath));
            }

            if (Clips.TryGetValue(bundlePath, out AudioClip cached) && cached != null && !cached.Equals(null))
                return cached;

            AudioClip clip = null;
            try
            {
                var obj = bundle.LoadAsset(entry.ClipName);
                if (obj != null && !obj.Equals(null)) clip = obj.TryCast<AudioClip>();
            }
            catch (Exception e) { Plugin.LogError(tag + " [音频][Bundle] LoadAsset(" + entry.ClipName + ") 异常: " + e.Message); }

            if (clip == null || clip.Equals(null))
            {
                try
                {
                    var obj = bundle.LoadAsset(entry.ContainerPath);
                    if (obj != null && !obj.Equals(null)) clip = obj.TryCast<AudioClip>();
                }
                catch (Exception e) { Plugin.LogError(tag + " [音频][Bundle] LoadAsset(" + entry.ContainerPath + ") 异常: " + e.Message); }
            }

            if (clip == null || clip.Equals(null))
            {
                Plugin.LogError(tag + " [音频][Bundle] 加载 AudioClip 失败: " + entry.ClipName + " (bundle=" + bundlePath + ")");
                return null;
            }

            Clips[bundlePath] = clip;
            try { ManagedClipIds.Add(clip.GetInstanceID()); } catch { }
            Plugin.LogInfo(tag + " [音频][Bundle] 加载成功: " + entry.ClipName
                + " 时长=" + clip.length.ToString("0.0") + "s 声道=" + clip.channels
                + " 源=" + Path.GetFileName(bundlePath));
            return clip;
        }
        catch (Exception e)
        {
            Plugin.LogError(tag + " [音频][Bundle] LoadForAudioPath 异常: " + e);
            return null;
        }
    }
}