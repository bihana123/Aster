using System;
using ChatShared;
using EFT;
using EFT.Dialogs;
using ETraderType = EFT.Profile.ETraderType;
using EFT.Trading;
using EFT.UI;
using EFT.UI.Chat;
using UnityEngine;

namespace LanternVisit;

// 游戏钩子的静态转发层：逻辑全部在 LanternDirector。
public static class LanternPatches
{
    private static LanternDirector D => LanternDirector.Instance;

    // ===== 对话链（与 LeafVisit 同款挂点，两插件并存）=====

    public static void NarrateShowPrefix(ETraderType __0)
    {
        try { D?.OnNarrateStart(__0); }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] NarrateShowPrefix 异常: " + ex); }
    }

    public static void ShowTraderDialogScreenPrefix(ref MongoID __0)
    {
        try
        {
            // 权威路由（邀请意图 → 壟商改写/补激活），再标记对话 UI 显示
            D?.VerifyTraderId(ref __0, "ShowTraderDialogScreen");
            D?.OnDialogShown();
        }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] ShowTraderDialogScreenPrefix 异常: " + ex); }
    }

    public static void StartDialogPrefix(ref MongoID __0)
    {
        try { D?.VerifyTraderId(ref __0, "StartDialog"); }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] StartDialogPrefix 异常: " + ex); }
    }

    public static void StartDialogAsyncPrefix(ref MongoID __0)
    {
        try { D?.VerifyTraderId(ref __0, "StartDialogAsync"); }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] StartDialogAsyncPrefix 异常: " + ex); }
    }

    public static void StartDialogPostfix(ClientBackendDialogController __instance)
    {
        try { D?.OnDialogControllerReady(__instance); }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] StartDialogPostfix 异常: " + ex); }
    }

    public static void LoadNarrateScenePrefix(MongoID __0)
    {
        if (LanternDirector.Cfg != null && LanternDirector.Cfg.VerboseLog)
            Plugin.LogInfo("[LanternVisit] [诊断] LoadNarrateScene id=" + LanternDirector.SafeId(__0));
    }

    // 加载屏 Show：若此时已在 InDialog，说明是「离开」加载屏 → 触发退出；否则是进入。
    public static void LoadingScreenShowPrefix(ref string __0)
    {
        try
        {
            var d = D;
            Plugin.LogInfo("[LanternVisit] [加载屏] Show 原始入参= " + RenderStr(__0)
                + "  lanternActive=" + (d?.Selected ?? false));
            d?.OnLoadingScreenShow();
            d?.MaybeRewriteLoadingName(ref __0);
        }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] LoadingScreenShowPrefix 异常: " + ex); }
    }

    private static string RenderStr(string s)
    {
        if (s == null) return "<null>";
        var sb = new System.Text.StringBuilder();
        sb.Append('"').Append(s).Append('"').Append(" [");
        foreach (char c in s)
        {
            if (c >= 0x20 && c < 0x7F) sb.Append(c);
            else sb.Append("\\u").Append(((int)c).ToString("x4"));
        }
        sb.Append(']');
        return sb.ToString();
    }

    public static void LoadingScreenClosePostfix()
    {
        try { D?.OnStableReturn("LoadingScreenClose"); }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] LoadingScreenClosePostfix 异常: " + ex); }
    }

    public static void NarrateHidePrefix()
    {
        try { D?.OnExit("Narrate.Hide"); } catch { }
    }

    public static void NarrateUnloadPrefix()
    {
        try { D?.OnExit("Narrate.Unload"); } catch { }
    }

    public static void FinishNarratePrefix()
    {
        try { D?.OnExit("FinishNarrate"); } catch { }
    }

    public static void ShowTradersScreenPostfix()
    {
        try { D?.OnStableReturn("ShowTradersScreen"); }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] ShowTradersScreenPostfix 异常: " + ex); }
    }

    // 卡片流选中任何商人 → 作废邀请意图 + 残留清场
    public static void SelectTraderPostfix(Trader __0)
    {
        try
        {
            if (__0 != null && !__0.Equals(null))
                D?.OnAnyTraderSelected(__0.Id);
        }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] SelectTraderPostfix 异常: " + ex); }
    }

    // ===== 邀请链（v1.0.0 新挂点：意图源头）=====

    // 主意图源：邀请访问点击的第一跳（ChatScreen 编译器方法）。只有 Lantern 的邀请（TraderId=ec）武装意图。
    public static void InviteClickPrefix(ChatShared.DialogInvitationMessageData data)
    {
        try
        {
            if (data == null || data.Equals(null)) return;
            string tid;
            try { tid = data.TraderId; } catch { return; }
            if (tid == LanternDirector.Cfg?.TraderId)
            {
                D?.ArmIntent("邀请点击(ChatScreen._DialogueSelected_b__56_0 TraderId=" + tid + ")");
            }
            else
            {
                D?.ClearIntent("其他邀请点击 TraderId=" + tid);
                if (LanternDirector.Cfg?.VerboseLog == true)
                    Plugin.LogInfo("[LanternVisit] [诊断] 邀请点击 TraderId=" + tid + "（非 Lantern，不武装）");
            }
        }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] InviteClickPrefix 异常: " + ex); }
    }

    // 防御层：邀请视图 Show 后把点击回调包一层（点击时先武装意图再执行原回调）。
    public static void InviteShowPostfix(DialogueInviteMessageView __instance,
        Il2CppSystem.Action<ChatShared.DialogInvitationMessageData> startDialogueButtonClickedAction)
    {
        try { D?.WrapInviteClick(__instance, startDialogueButtonClickedAction); }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] InviteShowPostfix 异常: " + ex); }
    }

    // 诊断：邀请消息入库（任务出现时）。确认 q232 的邀请确实以 ec 身份进链路。
    public static void AddInvitePostfix(string chatId, ChatShared.DialogInvitationMessageData invitationMessageData)
    {
        try
        {
            if (invitationMessageData == null || invitationMessageData.Equals(null))
            {
                Plugin.LogInfo("[LanternVisit] [诊断] AddTraderDialogueInviteMessage chatId=" + (chatId ?? "<null>") + " data=<null>");
                return;
            }
            string tid = "<err>";
            EDialogEntryPoint ep = default;
            string quest = "<err>";
            string dlg = "<err>";
            try { tid = invitationMessageData.TraderId; } catch { }
            try { ep = invitationMessageData.EntryPoint; } catch { }
            try { quest = invitationMessageData.QuestId; } catch { }
            try { dlg = invitationMessageData.DialogId?.ToString() ?? "<null>"; } catch { }
            Plugin.LogInfo("[LanternVisit] [诊断] 邀请消息入库 chatId=" + (chatId ?? "<null>")
                + " TraderId=" + tid + " EntryPoint=" + ep + " QuestId=" + quest + " DialogId=" + dlg
                + (tid == LanternDirector.Cfg?.TraderId ? "（Lantern）" : "（非 Lantern）"));
        }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] AddInvitePostfix 异常: " + ex); }
    }
}
