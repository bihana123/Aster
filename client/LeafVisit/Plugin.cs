using System;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;
using EFT;
using EFT.UI;
using EFT.UI.Chat;
using ChatShared;
using EFT.Dialogs;
using ETraderType = EFT.Profile.ETraderType;
using DialogSystem;

namespace LeafVisit;

[BepInPlugin("com.custom.leafvisit", "LeafVisit", "1.0.0")]
public class Plugin : BasePlugin
{
    internal static ManualLogSource LogSrc;
    private static StreamWriter _logFile;
    private static string _pluginDir;
    private Harmony _harmony;

    public static string PluginDir => _pluginDir;

    public override void Load()
    {
        LogSrc = Log;
        try
        {
            string asmDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            // v1.6.0：Mods 目录整合——插件数据（config/rules/media/logs）以 dll 所在目录为根
            _pluginDir = string.IsNullOrEmpty(asmDir)
                ? Path.Combine(BepInEx.Paths.PluginPath, "Mods") : asmDir;
        }
        catch { _pluginDir = Path.Combine(BepInEx.Paths.PluginPath, "Mods"); }

        var cfg = VisitConfig.Load(_pluginDir); // 修：Load 内部自己拼 config.json，这里必须传目录
        VisitDirector.Cfg = cfg;
        VisitDirector.PluginDir = _pluginDir;

        if (cfg.LogToFile)
        {
            try
            {
                Directory.CreateDirectory(Path.Combine(_pluginDir, "logs"));
                _logFile = new StreamWriter(Path.Combine(Path.Combine(_pluginDir, "logs"), "leafvisit.log"), true) { AutoFlush = true };
            }
            catch { }
        }

        LogInfo("====================================================");
        LogInfo("[LeafVisit] v1.11.2-bundle 加载（纯黑机制还原旧版：RawImage.texture=null + color=Color.black；逐行规则精确 lineId，keepImage/stopMusic/textEquals；音乐走 AudioBundle）");
        LogInfo("[LeafVisit] 插件目录=" + _pluginDir + "  TraderId=" + cfg.TraderId
            + "  壳=type" + cfg.ShellTraderType
            + "  Leaf默认BGM=" + (string.IsNullOrEmpty(cfg.BgmFile) ? "(空)" : cfg.BgmFile));
        if (!string.IsNullOrEmpty(cfg.BgmFile))
            AudioBundleLoader.ValidateMusicRef(System.IO.Path.Combine(_pluginDir, cfg.MediaDir), cfg.BgmFile, "config\\leafvisit.json BgmFile");

        ClassInjector.RegisterTypeInIl2Cpp<VisitDirector>();
        var host = new GameObject("LeafVisitHost");
        UnityEngine.Object.DontDestroyOnLoad(host);
        host.AddComponent<VisitDirector>();
        host.hideFlags = HideFlags.HideAndDontSave;
        VisitDirector.Instance?.Boot();

        _harmony = new Harmony("com.custom.leafvisit");
        try
        {
            Type tMongo = typeof(MongoID);
            Type tNullableMongo = typeof(Il2CppSystem.Nullable<MongoID>);
            Type tEType = typeof(ETraderType);
            Type tNpc = typeof(NPCObject);
            Type tAnim = typeof(ITraderAnimationController);
            Type[] dialogArgs = { tMongo, tNullableMongo, tAnim };

            Type tNarrate = typeof(TarkovApplication.NarrateController);
            BindPrefix(tNarrate, "Show", new[] { tEType, tNullableMongo }, nameof(VisitPatches.NarrateShowPrefix));
            BindPrefix(tNarrate, "Hide", new[] { typeof(bool) }, nameof(VisitPatches.NarrateHidePrefix));
            BindPrefix(tNarrate, "Unload", Type.EmptyTypes, nameof(VisitPatches.NarrateUnloadPrefix));

            Type tMainMenu = typeof(MainMenuShowOperation);
            BindPrefix(tMainMenu, "ShowTraderDialogScreen", dialogArgs, nameof(VisitPatches.ShowTraderDialogScreenPrefix));
            BindPrefix(tMainMenu, "FinishNarrate", Type.EmptyTypes, nameof(VisitPatches.FinishNarratePrefix));
            BindPostfix(tMainMenu, "ShowTradersScreen", Type.EmptyTypes, nameof(VisitPatches.ShowTradersScreenPostfix));
            BindPrefix(tMainMenu, "LoadNarrateScene", new[] { tMongo }, nameof(VisitPatches.LoadNarrateScenePrefix));

            Type tDialog = typeof(ClientBackendDialogController);
            BindPrefix(tDialog, "StartDialog", dialogArgs, nameof(VisitPatches.StartDialogPrefix));
            BindPrefix(tDialog, "StartDialogAsync", dialogArgs, nameof(VisitPatches.StartDialogAsyncPrefix));
            BindPostfix(tDialog, "StartDialog", dialogArgs, nameof(VisitPatches.StartDialogPostfix));

            Type tLoad = typeof(NarrateLoadingScreen);
            BindPrefix(tLoad, "Show", new[] { typeof(string) }, nameof(VisitPatches.LoadingScreenShowPrefix));
            BindPostfix(tLoad, "Close", Type.EmptyTypes, nameof(VisitPatches.LoadingScreenClosePostfix));

            BindPostfix(typeof(TraderScreensGroup), "SelectTrader", null, nameof(VisitPatches.SelectTraderPostfix));
            BindPrefix(typeof(DialogStartButton), "Init", new[] { typeof(bool), typeof(bool) }, nameof(VisitPatches.DialogButtonInitPrefix));
            BindPrefix(typeof(DialogStartButton), "OnClickHandler", Type.EmptyTypes, nameof(VisitPatches.DialogButtonClickPrefix));
            BindPrefix(typeof(ChatScreen), "_DialogueSelected_b__56_0",
                new[] { typeof(ChatShared.DialogInvitationMessageData) }, nameof(VisitPatches.InviteClickPrefix));

            LogInfo("[LeafVisit] Harmony 补丁全部绑定完成");
        }
        catch (Exception ex)
        {
            LogError("[LeafVisit] 补丁绑定失败: " + ex);
        }
    }

    private void BindPrefix(Type type, string method, Type[] args, string name)
    {
        try
        {
            var m = AccessTools.Method(type, method, args);
            if (m == null) { LogError("[LeafVisit] 找不到方法: " + type.FullName + "::" + method); return; }
            _harmony.Patch(m, prefix: new HarmonyMethod(typeof(VisitPatches), name));
            LogInfo("[LeafVisit] 已补丁 prefix -> " + type.Name + "::" + method);
        }
        catch (Exception ex) { LogError("[LeafVisit] 补丁失败(跳过) " + type.Name + "::" + method + " : " + ex.Message); }
    }

    private void BindPostfix(Type type, string method, Type[] args, string name)
    {
        try
        {
            var m = AccessTools.Method(type, method, args);
            if (m == null) { LogError("[LeafVisit] 找不到方法: " + type.FullName + "::" + method); return; }
            _harmony.Patch(m, postfix: new HarmonyMethod(typeof(VisitPatches), name));
            LogInfo("[LeafVisit] 已补丁 postfix -> " + type.Name + "::" + method);
        }
        catch (Exception ex) { LogError("[LeafVisit] 补丁失败(跳过) " + type.Name + "::" + method + " : " + ex.Message); }
    }

    public static void LogInfo(string msg) { LogSrc?.LogInfo(msg); FileLog(msg); }
    public static void LogError(string msg) { LogSrc?.LogError(msg); FileLog("[ERROR] " + msg); }

    private static void FileLog(string msg)
    {
        if (_logFile == null) return;
        try { _logFile.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + msg); } catch { }
    }
}
