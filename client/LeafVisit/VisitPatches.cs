using System;
using ChatShared;
using EFT;
using EFT.Dialogs;
using ETraderType = EFT.Profile.ETraderType;
using EFT.Trading;
using EFT.UI;
using EFT.UI.Chat;
using UnityEngine;

namespace LeafVisit;

// 游戏钩子的静态转发层：逻辑全部在 VisitDirector。
public static class VisitPatches
{
    private static VisitDirector D => VisitDirector.Instance;

    public static void NarrateShowPrefix(ETraderType __0)
    {
        try { D?.OnNarrateStart(__0); }
        catch (Exception ex) { Plugin.LogError("[LeafVisit] NarrateShowPrefix 异常: " + ex); }
    }

    public static void ShowTraderDialogScreenPrefix(ref MongoID __0)
    {
        try
        {
            // v1.0.0：权威路由（含漏激活补激活），再标记对话 UI 显示
            D?.VerifyTraderId(ref __0, "ShowTraderDialogScreen");
            D?.OnDialogShown();
        }
        catch (Exception ex) { Plugin.LogError("[LeafVisit] ShowTraderDialogScreenPrefix 异常: " + ex); }
    }

    public static void StartDialogPrefix(ref MongoID __0)
    {
        try { D?.VerifyTraderId(ref __0, "StartDialog"); }
        catch (Exception ex) { Plugin.LogError("[LeafVisit] StartDialogPrefix 异常: " + ex); }
    }

    public static void StartDialogAsyncPrefix(ref MongoID __0)
    {
        try { D?.VerifyTraderId(ref __0, "StartDialogAsync"); }
        catch (Exception ex) { Plugin.LogError("[LeafVisit] StartDialogAsyncPrefix 异常: " + ex); }
    }

    public static void StartDialogPostfix(ClientBackendDialogController __instance)
    {
        try { D?.OnDialogControllerReady(__instance); }
        catch (Exception ex) { Plugin.LogError("[LeafVisit] StartDialogPostfix 异常: " + ex); }
    }

    public static void LoadNarrateScenePrefix(MongoID __0)
    {
        if (VisitDirector.Cfg != null && VisitDirector.Cfg.VerboseLog)
            Plugin.LogInfo("[LeafVisit] [诊断] LoadNarrateScene id=" + VisitDirector.SafeId(__0));
    }

    // 加载屏 Show：若此时已在 InDialog，说明是「离开」加载屏 → 触发退出；否则是进入。
    // [加载屏] 探针：无条件记录原始入参（含不可见字符码点），用于定位显示问题。
    public static void LoadingScreenShowPrefix(ref string __0)
    {
        try
        {
            var d = D;
            Plugin.LogInfo("[LeafVisit] [加载屏] Show 原始入参= " + RenderStr(__0)
                + "  leafSelected=" + (d?.LeafSelected ?? false));
            d?.OnLoadingScreenShow();
            d?.MaybeRewriteLoadingName(ref __0);
        }
        catch (Exception ex) { Plugin.LogError("[LeafVisit] LoadingScreenShowPrefix 异常: " + ex); }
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
        catch (Exception ex) { Plugin.LogError("[LeafVisit] LoadingScreenClosePostfix 异常: " + ex); }
    }

    public static void SelectTraderPostfix(Trader __0, TraderScreensGroup __instance)
    {
        try
        {
            D?.CaptureQuestController(__instance);
            if (__0 != null && !__0.Equals(null))
                D?.SetTraderSelected(__0.Id);
            if (D != null && !D.LeafSelected && __0 != null && !__0.Equals(null))
                D.RefreshButtonStateForTrader(__0);
        }
        catch (Exception ex) { Plugin.LogError("[LeafVisit] SelectTraderPostfix 异常: " + ex); }
    }

    // 只保证 Leaf 的访问按钮可点；本版不含金色任务提示。
    public static void DialogButtonInitPrefix(ref bool __0)
    {
        try
        {
            var d = D;
            if (d == null || !d.LeafIsSelected) return;
            if (!__0) __0 = true;
        }
        catch { }
    }

    // 点击"访问"按钮的最早托管入口。游戏的点击链路会在 TraderIdToType 里查
    // 当前商人 id，Leaf 条目缺失时抛 KeyNotFoundException，表现为按钮点了
    // 没反应。此 prefix 在点击处理前再自愈一次映射，保证 Leaf 条目在场。
    public static void DialogButtonClickPrefix()
    {
        try
        {
            var d = D;
            if (d != null) d.OnAccessButtonClicked();
            d?.EnsureMapping();
        }
        catch (Exception ex) { Plugin.LogError("[LeafVisit] DialogButtonClickPrefix 异常: " + ex); }
    }

    // 邀请消息点击：只有 TraderId 是 Leaf 才武装 Leaf 意图；其他邀请点击会清掉 Leaf 残留意图。
    public static void InviteClickPrefix(DialogInvitationMessageData data)
    {
        try
        {
            if (data == null || data.Equals(null)) return;
            string tid;
            try { tid = data.TraderId; } catch { return; }
            D?.OnInviteClicked(tid);
        }
        catch (Exception ex) { Plugin.LogError("[LeafVisit] InviteClickPrefix 异常: " + ex); }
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
        catch (Exception ex) { Plugin.LogError("[LeafVisit] ShowTradersScreenPostfix 异常: " + ex); }
    }
}
