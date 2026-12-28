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
using DialogSystem;
using ETraderType = EFT.Profile.ETraderType;

namespace LanternVisit;

// LanternVisit v1.0.0：Lantern 独立访问插件。
// 入口=主界面邀请访问按钮（q232 EntryPoint=InLobby）；借壳 Ragman type2（与 LeafVisit/AsterVisit 共壳，
// 各注各的 TraderIdToType 条目）；数据文件 lanternvisit.json / lantern_rules.json / lanternvisit.log 与 LeafVisit 零共享。
[BepInPlugin("com.custom.lanternvisit", "LanternVisit", "1.6.0")]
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
            // v1.3.0：Mods 目录整合——数据文件以 dll 所在目录为根的子目录存放
            _pluginDir = string.IsNullOrEmpty(asmDir)
                ? Path.Combine(BepInEx.Paths.PluginPath, "Mods") : asmDir;
        }
        catch { _pluginDir = Path.Combine(BepInEx.Paths.PluginPath, "Mods"); }

        var cfg = VisitConfig.Load(_pluginDir); // 内部拼 lanternvisit.json
        LanternDirector.Cfg = cfg;
        LanternDirector.PluginDir = _pluginDir;

        if (cfg.LogToFile)
        {
            try
            {
                Directory.CreateDirectory(Path.Combine(_pluginDir, "logs"));
                _logFile = new StreamWriter(Path.Combine(Path.Combine(_pluginDir, "logs"), "lanternvisit.log"), true) { AutoFlush = true };
            }
            catch { }
        }

        LogInfo("====================================================");
        LogInfo("[LanternVisit] v1.6.1-bundle 加载（借壳改为 Skier type8；邀请点击按 TraderId 分流，其他邀请点击会清掉 Lantern 残留意图）");
        LogInfo("[LanternVisit] 插件目录=" + _pluginDir + "  TraderId=" + cfg.TraderId
            + "  壳=type" + cfg.ShellTraderType + "(" + cfg.ShellTraderId + ")"
            + "  主对话=" + cfg.MainDialogId
            + "  默认背景图=" + (string.IsNullOrEmpty(cfg.ImageFile) ? "(空)" : cfg.ImageFile)
            + "  默认BGM=" + (string.IsNullOrEmpty(cfg.BgmFile) ? "(空)" : cfg.BgmFile));
        if (!string.IsNullOrEmpty(cfg.BgmFile))
            AudioBundleLoader.ValidateMusicRef(System.IO.Path.Combine(_pluginDir, cfg.MediaDir), cfg.BgmFile, "config\\lanternvisit.json BgmFile");

        ClassInjector.RegisterTypeInIl2Cpp<LanternDirector>();
        var host = new GameObject("LanternVisitHost");
        UnityEngine.Object.DontDestroyOnLoad(host);
        host.AddComponent<LanternDirector>();
        host.hideFlags = HideFlags.HideAndDontSave;
        LanternDirector.Instance?.Boot();

        _harmony = new Harmony("com.custom.lanternvisit");
        try
        {
            Type tMongo = typeof(MongoID);
            Type tNullableMongo = typeof(Il2CppSystem.Nullable<MongoID>);
            Type tEType = typeof(ETraderType);
            Type tAnim = typeof(ITraderAnimationController);
            Type[] dialogArgs = { tMongo, tNullableMongo, tAnim };

            // ===== 对话链（与 LeafVisit 同款）=====
            Type tNarrate = typeof(TarkovApplication.NarrateController);
            BindPrefix(tNarrate, "Show", new[] { tEType, tNullableMongo }, nameof(LanternPatches.NarrateShowPrefix));
            BindPrefix(tNarrate, "Hide", new[] { typeof(bool) }, nameof(LanternPatches.NarrateHidePrefix));
            BindPrefix(tNarrate, "Unload", Type.EmptyTypes, nameof(LanternPatches.NarrateUnloadPrefix));

            Type tMainMenu = typeof(MainMenuShowOperation);
            BindPrefix(tMainMenu, "ShowTraderDialogScreen", dialogArgs, nameof(LanternPatches.ShowTraderDialogScreenPrefix));
            BindPrefix(tMainMenu, "FinishNarrate", Type.EmptyTypes, nameof(LanternPatches.FinishNarratePrefix));
            BindPostfix(tMainMenu, "ShowTradersScreen", Type.EmptyTypes, nameof(LanternPatches.ShowTradersScreenPostfix));
            BindPrefix(tMainMenu, "LoadNarrateScene", new[] { tMongo }, nameof(LanternPatches.LoadNarrateScenePrefix));

            Type tDialog = typeof(ClientBackendDialogController);
            BindPrefix(tDialog, "StartDialog", dialogArgs, nameof(LanternPatches.StartDialogPrefix));
            BindPrefix(tDialog, "StartDialogAsync", dialogArgs, nameof(LanternPatches.StartDialogAsyncPrefix));
            BindPostfix(tDialog, "StartDialog", dialogArgs, nameof(LanternPatches.StartDialogPostfix));

            Type tLoad = typeof(NarrateLoadingScreen);
            BindPrefix(tLoad, "Show", new[] { typeof(string) }, nameof(LanternPatches.LoadingScreenShowPrefix));
            BindPostfix(tLoad, "Close", Type.EmptyTypes, nameof(LanternPatches.LoadingScreenClosePostfix));

            BindPostfix(typeof(TraderScreensGroup), "SelectTrader", null, nameof(LanternPatches.SelectTraderPostfix));

            // ===== 邀请链（v1.0.0 意图源头）=====
            // ChatScreen 的编译器 lambda（参数类型 ChatShared.DialogInvitationMessageData）
            BindPrefix(typeof(ChatScreen), "_DialogueSelected_b__56_0",
                new[] { typeof(ChatShared.DialogInvitationMessageData) }, nameof(LanternPatches.InviteClickPrefix));
            // 邀请视图 Show（按名字绑定：第一参是 Nullable 泛型实例，不在本插件源码里具名）
            BindPostfix(typeof(DialogueInviteMessageView), "Show", null, nameof(LanternPatches.InviteShowPostfix));
            // 邀请消息入库诊断
            BindPostfix(typeof(SocialNetwork), "AddTraderDialogueInviteMessage",
                new[] { typeof(string), typeof(ChatShared.DialogInvitationMessageData) }, nameof(LanternPatches.AddInvitePostfix));

            LogInfo("[LanternVisit] Harmony 补丁全部绑定完成");
        }
        catch (Exception ex)
        {
            LogError("[LanternVisit] 补丁绑定失败: " + ex);
        }
    }

    private void BindPrefix(Type type, string method, Type[] args, string name)
    {
        try
        {
            var m = AccessTools.Method(type, method, args);
            if (m == null) { LogError("[LanternVisit] 找不到方法: " + type.FullName + "::" + method); return; }
            _harmony.Patch(m, prefix: new HarmonyMethod(typeof(LanternPatches), name));
            LogInfo("[LanternVisit] 已补丁 prefix -> " + type.Name + "::" + method);
        }
        catch (Exception ex) { LogError("[LanternVisit] 补丁失败(跳过) " + type.Name + "::" + method + " : " + ex.Message); }
    }

    private void BindPostfix(Type type, string method, Type[] args, string name)
    {
        try
        {
            var m = AccessTools.Method(type, method, args);
            if (m == null) { LogError("[LanternVisit] 找不到方法: " + type.FullName + "::" + method); return; }
            _harmony.Patch(m, postfix: new HarmonyMethod(typeof(LanternPatches), name));
            LogInfo("[LanternVisit] 已补丁 postfix -> " + type.Name + "::" + method);
        }
        catch (Exception ex) { LogError("[LanternVisit] 补丁失败(跳过) " + type.Name + "::" + method + " : " + ex.Message); }
    }

    public static void LogInfo(string msg) { LogSrc?.LogInfo(msg); FileLog(msg); }
    public static void LogError(string msg) { LogSrc?.LogError(msg); FileLog("[ERROR] " + msg); }

    private static void FileLog(string msg)
    {
        if (_logFile == null) return;
        try { _logFile.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + msg); } catch { }
    }
}
