using System;
using System.Collections.Generic;
using System.IO;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Video;

namespace LanternVisit;

// 媒体加载器：media 目录扫描 + 图片解码 + 视频播放器装配。（与 LeafVisit 的 MediaLoader 同款实现，独立拷贝，日志 tag 区分）
public class MediaLoader
{
    private static readonly string[] ImageExt = { ".png",".jpg",".jpeg",".bmp",".tga",".gif",".psd",".exr",".hdr",".tiff",".tif" };
    private static readonly string[] VideoExt = { ".mp4",".webm",".mov",".m4v",".avi",".wmv",".ogv",".vp8",".mpg",".mpeg" };

    public readonly string MediaDir;
    public List<string> Images = new List<string>();
    public List<string> Videos = new List<string>();

    public MediaLoader(string mediaDir) { MediaDir = mediaDir; }

    public void Scan()
    {
        Images = new List<string>();
        Videos = new List<string>();
        try
        {
            Directory.CreateDirectory(MediaDir);
            foreach (string path in Directory.GetFiles(MediaDir))
            {
                string ext = Path.GetExtension(path)?.ToLowerInvariant();
                if (ext == null) continue;
                if (Array.IndexOf(ImageExt, ext) >= 0) Images.Add(path);
                else if (Array.IndexOf(VideoExt, ext) >= 0) Videos.Add(path);
            }
            Images.Sort(StringComparer.OrdinalIgnoreCase);
            Videos.Sort(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LanternVisit] media scan failed: " + ex);
        }
    }

    public static Texture2D LoadImageTexture(string path)
    {
        try
        {
            Il2CppStructArray<byte> bytes = Il2CppSystem.IO.File.ReadAllBytes(path);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            // 13.5 上三参重载 LoadImage(tex, bytes, markNonReadable) 走未注册的 icall 委托（解析失败）；
            // 二参重载走元数据 token 调用原生方法（与游戏内原生纹理加载同路径），可用。
            if (!ImageConversion.LoadImage(tex, bytes))
            {
                Plugin.LogError("[LanternVisit] LoadImage failed (not an image?): " + path);
                return null;
            }
            tex.wrapMode = TextureWrapMode.Clamp;
            return tex;
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LanternVisit] LoadImageTexture exception: " + path + " :: " + ex);
            return null;
        }
    }

    public static VideoPlayer SetupVideoPlayer(GameObject host, string filePath, RenderTexture rt = null)
    {
        try
        {
            var vp = host.GetComponent<VideoPlayer>();
            if (vp == null) vp = host.AddComponent<VideoPlayer>();
            vp.playOnAwake = false;
            vp.isLooping = true;
            if (rt != null)
            {
                vp.renderMode = VideoRenderMode.RenderTexture;
                vp.targetTexture = rt;
            }
            else
            {
                vp.renderMode = VideoRenderMode.MaterialOverride;
            }
            vp.audioOutputMode = VideoAudioOutputMode.AudioSource;
            vp.SetDirectAudioVolume(0, 0f); // 视频自带音轨静音：声音统一走 BGM/节点音乐
            vp.url = filePath;
            ((Behaviour)vp).enabled = true;
            vp.Prepare(); // 就绪由 LanternDirector.Update 检测 isPrepared 后再 Play
            return vp;
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LanternVisit] SetupVideoPlayer exception: " + ex);
            return null;
        }
    }
}
