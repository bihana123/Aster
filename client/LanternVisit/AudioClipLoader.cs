using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEngine;

namespace LanternVisit;

// v1.5.0-bundle：音乐全部改为加载预生成的 AudioClip / AssetBundle（media\leaf\bundles\*.bundle）。
// 相比 v4.4.0：
//   - 删除了 NLayer(MP3) / NVorbis(OGG) / RIFF(WAV) 的运行时后台解码管线；
//   - 插件 DLL 不再引用 NLayer.dll / NVorbis.dll；
//   - 加载在主线程走 AssetBundle.LoadFromFile（文件小且 AudioClip 为 Streaming），
//     Pump() 仍保持原来的“下一帧回调 onDone”语义，VisitDirector 侧无需大改。
internal static class AudioClipLoader
{
    private sealed class Pending
    {
        public string path;
        public string tag;
        public Action<AudioClip> onDone;
        public AudioClip clip;
        public Stopwatch sw;
    }

    private static readonly List<Pending> _pending = new List<Pending>();

    /// <summary>按路径判断是否有可用的 AudioBundle；有则返回原路径供后续映射，否则 null。</summary>
    public static string Resolve(string path)
    {
        try
        {
            if (AudioBundleLoader.HasBundleFor(path)) return path;
        }
        catch { }
        return null;
    }

    /// <summary>发起加载（必须主线程调用）。onDone 仍在 Pump 中回调，保持异步语义。</summary>
    public static void Begin(string path, string tag, Action<AudioClip> onDone)
    {
        var p = new Pending
        {
            path = path,
            tag = tag,
            onDone = onDone,
            sw = Stopwatch.StartNew(),
        };
        try
        {
            p.clip = AudioBundleLoader.LoadForAudioPath(path, tag);
        }
        catch (Exception e)
        {
            Plugin.LogError(tag + " [音频][Bundle] Begin 异常: " + path + " :: " + e);
            p.clip = null;
        }
        _pending.Add(p);
    }

    /// <summary>每帧收割完成项（必须主线程调用，Director.Update）。</summary>
    public static void Pump()
    {
        for (int i = 0; i < _pending.Count; )
        {
            var p = _pending[i];
            _pending.RemoveAt(i);
            try
            {
                if (p.clip == null || p.clip.Equals(null))
                {
                    Plugin.LogError(p.tag + " [音频][Bundle] 加载失败: " + Path.GetFileName(p.path)
                        + " 耗时=" + p.sw.ElapsedMilliseconds + "ms");
                    p.onDone(null);
                    continue;
                }
                Plugin.LogInfo(p.tag + " [音频][Bundle] 就绪: " + Path.GetFileName(p.path)
                    + " 时长=" + p.clip.length.ToString("0.0") + "s"
                    + " 耗时=" + p.sw.ElapsedMilliseconds + "ms");
                p.onDone(p.clip);
            }
            catch (Exception ex)
            {
                Plugin.LogError(p.tag + " [音频][Bundle] Pump 回调异常: " + p.path + " :: " + ex);
                try { p.onDone(null); } catch { }
            }
        }
    }
}