using System;
using System.Collections.Generic;
using System.IO;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Video;

namespace AsterVisit;

// 负责扫描媒体目录、加载图片、配置视频。媒体目录为空时返回纯黑背景。
// 用户只需把图片(png/jpg/bmp...)或视频(mp4/webm/mov...)放进 media/ 目录即可替换。
public class MediaLoader
{
    private static readonly string[] ImageExt =
        { ".png", ".jpg", ".jpeg", ".bmp", ".tga", ".gif", ".psd", ".exr", ".hdr", ".tiff", ".tif" };

    private static readonly string[] VideoExt =
        { ".mp4", ".webm", ".mov", ".m4v", ".avi", ".wmv", ".ogv", ".vp8", ".mpg", ".mpeg" };

    public readonly string MediaDir;
    public List<string> Images = new List<string>();
    public List<string> Videos = new List<string>();

    public MediaLoader(string mediaDir)
    {
        MediaDir = mediaDir;
    }

    public bool HasMedia => Images.Count > 0 || Videos.Count > 0;

    public void Scan()
    {
        Images = new List<string>();
        Videos = new List<string>();
        try
        {
            Directory.CreateDirectory(MediaDir);
            foreach (string file in Directory.GetFiles(MediaDir))
            {
                string ext = Path.GetExtension(file);
                if (ext == null) continue;
                ext = ext.ToLowerInvariant();
                if (Array.IndexOf(ImageExt, ext) >= 0) Images.Add(file);
                else if (Array.IndexOf(VideoExt, ext) >= 0) Videos.Add(file);
            }
            Images.Sort(StringComparer.OrdinalIgnoreCase);
            Videos.Sort(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] media scan failed: " + e);
        }
    }

    // 同步加载一张图片为 Texture2D（读文件 + LoadImage，避免协程互操作）
    public static Texture2D LoadImageTexture(string path)
    {
        try
        {
            Il2CppStructArray<byte> data = Il2CppSystem.IO.File.ReadAllBytes(path);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            bool ok = UnityEngine.ImageConversion.LoadImage(tex, data, false);
            if (!ok)
            {
                Plugin.LogError("[AsterVisit] LoadImage failed (not an image?): " + path);
                return null;
            }
            tex.wrapMode = TextureWrapMode.Clamp;
            return tex;
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] LoadImageTexture exception: " + path + " :: " + e);
            return null;
        }
    }

    // 在指定 GameObject 上配置 VideoPlayer，返回它。
    // v2.7：rt 非空 -> renderMode=RenderTexture 并渲染进该 RT（Director 把 RT 一次性赋给 RawImage，
    //       不再每帧轮询 texture）；rt 为空 -> APIOnly（旧方式，需调用方自行取 texture）。
    public static VideoPlayer SetupVideoPlayer(GameObject host, string filePath, int volume, RenderTexture rt = null)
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
                vp.renderMode = VideoRenderMode.APIOnly;
            }
            vp.audioOutputMode = VideoAudioOutputMode.Direct;
            vp.SetDirectAudioVolume(0, Mathf.Clamp01(volume / 100f));
            vp.url = filePath;
            vp.enabled = true;
            vp.Prepare();
            vp.Play();
            return vp;
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] SetupVideoPlayer exception: " + e);
            return null;
        }
    }
}
