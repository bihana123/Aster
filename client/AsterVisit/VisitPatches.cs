using System;
using ChatShared;
using EFT;
using EFT.Dialogs;
using EFT.UI.Chat;
using DialogSystem;
using HarmonyLib;

namespace AsterVisit;

// 真实访问链路（由 v2.0 运行日志 + 探针 dump 证实）：
//   选中 Aster -> 点访问
//   -> NarrateController.Show(vendor=借壳, dialogId=null)     // 加载 3D 场景（约数秒）
//   -> [NPCObject.Awake 借壳模型]
//   -> NarrateController.ShowDialogScreen(vendor, npc, null)  // 对话 UI 即将显示
//   -> MainMenuShowOperation.ShowTraderDialogScreen(traderId, ...)
//   -> ClientBackendDialogController.StartDialog(traderId, ...)  // 按 traderId 拉对话数据
//
// 关键：3D 场景/动画以 ETraderType 驱动（借壳 Ragman），
//       对话数据以 traderId 驱动（必须是 Aster）。
//       借壳会让上游把 traderId 反查成借壳 id，故在所有 traderId 入口
//       一旦发现借壳 id 泄漏就改写回 AsterId（仅 Aster 访问期间）。
public static class VisitPatches
{
    private static VisitDirector D => VisitDirector.Instance;

    // ---- NarrateController.Show(vendor, dialogId)：权威激活点 ----
    public static void ShowPrefix(EFT.Profile.ETraderType __0)
    {
        try { D?.OnNarrateStart(__0); }
        catch (Exception e) { Plugin.LogError("[AsterVisit] ShowPrefix 异常: " + e); }
    }

    // ---- NarrateController.ShowDialogScreen(source, npc, dialogId)：对话 UI 即将显示 ----
    public static void ShowDialogScreenPrefix(EFT.Profile.ETraderType __0)
    {
        try { D?.OnShowDialogScreen(__0); }
        catch (Exception e) { Plugin.LogError("[AsterVisit] ShowDialogScreenPrefix 异常: " + e); }
    }

    // ---- MainMenuShowOperation.ShowTraderDialogScreen(traderId, ...) ----
    public static void ShowTraderDialogScreenPrefix(ref MongoID __0)
    {
        try
        {
            D?.MaybeRewriteTraderId(ref __0, "ShowTraderDialogScreen");
            // 47888：ShowDialogScreen 不再被调用，用此方法作为"对话 UI 已显示"的可靠信号
            D?.OnDialogUIShown();
        }
        catch (Exception e) { Plugin.LogError("[AsterVisit] ShowTraderDialogScreenPrefix 异常: " + e); }
    }

    // ---- ClientBackendDialogController.StartDialog(traderId, ...)：对话数据最终入口 ----
    public static void StartDialogPrefix(ref MongoID __0)
    {
        try { D?.MaybeRewriteTraderId(ref __0, "StartDialog"); }
        catch (Exception e) { Plugin.LogError("[AsterVisit] StartDialogPrefix 异常: " + e); }
    }

    // ---- ClientBackendDialogController.StartDialogAsync(traderId, ...)：异步入口 ----
    public static void StartDialogAsyncPrefix(ref MongoID __0)
    {
        try { D?.MaybeRewriteTraderId(ref __0, "StartDialogAsync"); }
        catch (Exception e) { Plugin.LogError("[AsterVisit] StartDialogAsyncPrefix 异常: " + e); }
    }

    // ---- v4.1.0：ClientBackendDialogController.StartDialog postfix。
    // 捕获对话控制器，订阅原生 OnDialogChanged 事件以驱动对话级媒体（替代 SetCurrentDialog 补丁）。
    public static void StartDialogPostfix(ClientBackendDialogController __instance)
    {
        try { D?.OnDialogControllerReady(__instance); }
        catch (Exception e) { Plugin.LogError("[AsterVisit] StartDialogPostfix 异常: " + e); }
    }

    // ---- MainMenuShowOperation.LoadNarrateScene(traderId)：本版本未被调用，仅记录 ----
    public static void LoadNarrateScenePrefix(MongoID __0)
    {
        try { D?.LogTraderId(__0, "LoadNarrateScene"); }
        catch (Exception e) { Plugin.LogError("[AsterVisit] LoadNarrateScenePrefix 异常: " + e); }
    }

    // ---- NarrateLoadingScreen.Show(string dialogueOwnerName)：加载界面商人名字 + 退出开始判定 ----
    public static void LoadingScreenShowPrefix(ref string __0)
    {
        try
        {
            // 先判定是否退出那次 Show（对话 UI 已显示过）→ 驱动 OnNarrateEnding
            D?.OnLoadingScreenShowing();
            // 再改名（prefix 同步修改）
            D?.MaybeRewriteLoadingName(ref __0);
        }
        catch (Exception e) { Plugin.LogError("[AsterVisit] LoadingScreenShowPrefix 异常: " + e); }
    }

    // ---- NPCObject.Awake() postfix：借壳商人 NPC 创建事件。
    // v2.7 事件驱动隐藏模型——替代旧的 FindObjectsOfType<NPCObject> 轮询。
    // 仅在 Aster 访问期间且是借壳商人时生效，其他情况直接返回，不影响原版。
    public static void NpcAwakePostfix(EFT.NPCObject __instance)
    {
        try { D?.OnShellNpcAwaked(__instance); }
        catch (Exception e) { Plugin.LogError("[AsterVisit] NpcAwakePostfix 异常: " + e); }
    }

    // ---- NarrateLoadingScreen.Close()：加载界面关闭。
    // v2.5 事件驱动主路径：退出时原版会再次显示加载界面，其 Close 即
    // "场景切换完成、借壳场景已卸载"的信号——此刻清理，既不会露 Ragman，
    // 也不会用固定秒数盖住主菜单；不做任何周期检测。
    public static void LoadingScreenClosePostfix()
    {
        try { D?.OnLoadingScreenClosed(); }
        catch (Exception e) { Plugin.LogError("[AsterVisit] LoadingScreenClosePostfix 异常: " + e); }
    }

    // ---- TraderScreensGroup.SelectTrader(Trader next, ...)：记录当前选中商人 ----
    public static void SelectTraderPostfix(EFT.Trading.Trader __0, EFT.UI.TraderScreensGroup __instance)
    {
        try
        {
            if (!ReferenceEquals(__0, null)) D?.SetTraderSelected(__0.Id);
            if (__instance != null) D?.CaptureQuestController(__instance);
            // v4.2.1 诊断：选中商人后，读一下场景里访问按钮的真实 Interactable 状态
            try
            {
                var btns = UnityEngine.Object.FindObjectsOfType<EFT.UI.DialogStartButton>();
                foreach (var b in btns)
                {
                    if (ReferenceEquals(b, null)) continue;
                    var du = b._defaultUIButton;
                    bool cur = du != null && du.Interactable;
                    Plugin.LogInfo($"[AsterVisit][诊断] SelectTrader 后 trader={__0.Id} 按钮 Interactable={cur}");
                }
            }
            catch (Exception e2) { Plugin.LogError("[AsterVisit][诊断] 读按钮状态异常: " + e2); }
        }
        catch (Exception e) { Plugin.LogError("[AsterVisit] SelectTraderPostfix 异常: " + e); }
    }

    // ---- DialogStartButton.Init(bool interactable, bool attention)：
    //      v4.2.0：保留 interactable=true 强制作为兜底（仅在选中 Aster 时触发，有 AsterSelected 保护，
    //      切到别的商人时 AsterSelected=false 直接 return，不会泄漏）。
    //      v4.8.0 起服务端已在 profile 返回前补 TradersInfo[AsterId].DialogueAvailable=true，
    //      若该字段被客户端采纳，原版传入的 interactable 本就为 true，下面 if(!__0) 不会触发，
    //      兜底自动失效；若客户端还看别的字段导致 Aster 仍判不可访问，这里保证 Aster 仍可点开访问。
    //      泄漏源 ForceButtonInteractable()（直接 FindObjectsOfType 改底层 _defaultUIButton.Interactable）
    //      已在 VisitDirector 中移除。
    public static void DialogButtonInitPrefix(ref bool __0, ref bool __1)
    {
        try
        {
            var d = D;
            // v4.2.2：按钮初始化时顺便自愈借壳映射（防字典被重建后点击报 KeyNotFound）
            if (d != null) d.EnsureMapping();
            // v4.2.1 诊断：无条件记录每次 Init 的原版参数，确认切商人时 Init 有没有被重新调用
            Plugin.LogInfo($"[AsterVisit][诊断] DialogStartButton.Init 原版参数 interactable={__0} attention={__1} asterSelected={d?.AsterSelected}");
            if (d == null || !d.AsterSelected) return;
            if (!__0)
            {
                __0 = true;
                Plugin.LogInfo("[AsterVisit] Init: 兜底强制 Aster 访问按钮 interactable=true");
            }
            if (!__1 && d.AsterHasImportantContent())
            {
                __1 = true;
                Plugin.LogInfo("[AsterVisit] Init: Aster 有可接/进行中任务，访问按钮置金(attention)");
            }
        }
        catch { }
    }

    // ---- DialogStartButton.OnClickHandler()：点击"访问"按钮的最早托管入口。
    // v4.2.2：游戏的点击链路会在 TraderIdToType 里查当前商人 id，Aster 条目
    // 缺失时抛 KeyNotFoundException: '<AsterId>'，表现为"访问按钮点了没反应"。
    // 此前缀在点击处理前再自愈一次映射，保证 Aster 条目一定在场。
    public static void OnClickHandlerPrefix()
    {
        try
        {
            var d = D;
            if (d != null)
            {
                d.EnsureMapping();
                d.OnAccessButtonClicked();
            }
        }
        catch (Exception e) { Plugin.LogError("[AsterVisit] OnClickHandlerPrefix 异常: " + e); }
    }

    // 邀请消息点击：只有 TraderId 是 Aster 才武装 Aster 意图；其他邀请点击清掉 Aster 残留意图。
    public static void InviteClickPrefix(DialogInvitationMessageData data)
    {
        try
        {
            if (data == null || data.Equals(null)) return;
            string tid;
            try { tid = data.TraderId; } catch { return; }
            D?.OnInviteClicked(tid);
        }
        catch (Exception e) { Plugin.LogError("[AsterVisit] InviteClickPrefix 异常: " + e); }
    }

    // ---- narrate 退出/清理 ----
    public static void HidePrefix()
    {
        try { D?.OnNarrateEnding(); } catch { }
    }

    public static void UnloadPrefix()
    {
        try { D?.OnNarrateEnding(); } catch { }
    }

    public static void FinishNarratePrefix()
    {
        try { D?.OnNarrateEnding(); } catch { }
    }
}
