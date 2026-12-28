using System;
using EFT;
using EFT.Interactive;
using EFT.InventoryLogic;
using Il2CppInterop.Runtime.InteropTypes;

namespace AsterMasterKey;

/// <summary>
/// KeycardDoor.UnlockOperation 是对 WorldInteractiveObject.UnlockOperation 的独立重写，
/// 补丁基类方法拦不到它（v2.0.0 失败原因之一）。
/// 这里对声明在 KeycardDoor 上的重写方法前后夹击：玩家刷的是生物识别卡时，
/// 临时把门 KeyId 对齐为卡的 KeyId，让原生校验通过、原生动画/开门流程完整执行，结束后恢复。
/// </summary>
public static class KeycardDoorPatch
{
    public static void UnlockPrefix(KeycardDoor __instance, KeyComponent __0, Player __1,
        WorldInteractiveObject __2, ref UnlockState __state)
    {
        try
        {
            if (__0 == null) return;

            string keyId = null;
            try { keyId = __0.Template?.KeyId; } catch { }
            string itemTpl = null;
            try { itemTpl = __0.Item?.TemplateId; } catch { }
            if (keyId != KeycardMasterPatch.BiometricTpl && itemTpl != KeycardMasterPatch.BiometricTpl) return;

            // 对齐值优先用卡的 Template.KeyId（原生校验比较的就是它），取不到退回模板 id
            if (string.IsNullOrEmpty(keyId)) keyId = itemTpl ?? KeycardMasterPatch.BiometricTpl;

            __state = new UnlockState { ForTpl = keyId };

            if (__2 != null && __2.KeyId != keyId)
            {
                __state.ChangedWio = true;
                __state.WioOriginalKeyId = __2.KeyId;
                __2.KeyId = keyId;
            }
            if (__instance != null && (__2 == null || ((Il2CppObjectBase)__instance).Pointer != ((Il2CppObjectBase)__2).Pointer)
                && __instance.KeyId != keyId)
            {
                __state.ChangedInst = true;
                __state.InstOriginalKeyId = __instance.KeyId;
                __instance.KeyId = keyId;
            }
            __state.Applied = true;

            Plugin.LogInfo($"[Keycard] KeycardDoor.UnlockOperation 拦截: KeyId -> {keyId}");
        }
        catch (Exception e)
        {
            Plugin.LogError("[Keycard] KeycardDoor prefix 异常: " + e);
        }
    }

    public static void UnlockPostfix(KeycardDoor __instance, KeyComponent __0, Player __1,
        WorldInteractiveObject __2, UnlockState __state)
    {
        if (__state == null || !__state.Applied) return;
        try
        {
            if (__state.ChangedWio && __2 != null) __2.KeyId = __state.WioOriginalKeyId;
            if (__state.ChangedInst && __instance != null) __instance.KeyId = __state.InstOriginalKeyId;
        }
        catch (Exception e)
        {
            Plugin.LogError("[Keycard] KeycardDoor 恢复 KeyId 异常: " + e);
        }
    }
}
