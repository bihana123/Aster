using System;
using EFT;
using EFT.Interactive;
using EFT.InventoryLogic;
using HarmonyLib;

namespace AsterMasterKey;

// Harmony Prefix->Postfix 之间传递的开锁现场状态
public sealed class UnlockState
{
    public bool ChangedWio;
    public string WioOriginalKeyId;
    public bool ChangedInst;
    public string InstOriginalKeyId;
    public bool Applied;
    public string ForTpl;
}

// 伊琳娜的万能开锁器（机械钥匙）+ 生物识别钥匙卡（钥匙卡）。
//
// 机制说明（SPT 5.0 / IL2CPP）：
// 1. 玩家瞄准任何 WorldInteractiveObject（门锁/锁箱/后备箱/读卡器）时，客户端统一调用
//    PlayerOwner.GetKey(WIO) 在背包里找匹配的 KeyComponent，找不到则不显示开锁/刷卡按钮。
//    本补丁在该方法上挂 Postfix：原配钥匙缺失时——
//      · 门/锁箱/后备箱 -> 返回万能机械开锁器；
//      · CardReader / KeycardDoor -> 返回生物识别钥匙卡。
//    原配钥匙优先，不影响原配钥匙。
// 2. 实际开锁的二次校验：
//      · 机械门/箱（WorldInteractiveObject.UnlockOperation）用 key.Template.KeyId == wio.KeyId，
//        本补丁在调用栈内临时把 wio.KeyId 对齐为所用万能钥匙 TemplateId，执行后恢复；
//      · CardReader.UnlockOperation 用 _keyMap，由 CardReaderPatch 临时注入接受生物识别卡的 pair；
//      · KeycardDoor 若走 WorldInteractiveObject.UnlockOperation，则同样临时对齐 KeyId。
// 3. 钥匙/卡次数由原生逻辑消耗（MaximumNumberOfUsage=0 即无限次）。
//
// 注意：IL2CPP 下 Harmony 回传对象声明为基类 WorldInteractiveObject，
// 必须用 TryCast<T>() 按 native 实际类型判断，不能用 C# 的 is/as。
public static class MasterKeyPatch
{
    public const string MasterKeyTpl = "65a0000000000000000001ab";
    public const string BiometricTpl = CardReaderPatch.BiometricTpl;

    // ---------------- 1) 让开锁/刷卡按钮出现：GetKey ----------------

    public static void GetKeyPostfix(PlayerOwner __instance, WorldInteractiveObject __0, ref KeyComponent __result)
    {
        if (__result != null) return; // 原配钥匙已找到，优先使用
        if (__0 == null) return;

        try
        {
            // 钥匙卡：读卡器 CardReader / 钥匙卡门 KeycardDoor -> 生物识别卡
            bool isCardReader = __0.TryCast<CardReader>() != null;
            bool isCardDoor = __0.TryCast<KeycardDoor>() != null;
            if (isCardReader || isCardDoor)
            {
                TryReturnKey(__instance, BiometricTpl, ref __result);
                return;
            }

            // 机械：门 / 上锁箱子 / 后备箱 -> 万能机械开锁器
            bool supported = __0.TryCast<Door>() != null
                || __0.TryCast<LootableContainer>() != null
                || __0.TryCast<Trunk>() != null;
            if (!supported) return;

            string requiredKeyId = __0.KeyId;
            if (string.IsNullOrEmpty(requiredKeyId)) return; // 未上锁

            TryReturnKey(__instance, MasterKeyTpl, ref __result);
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterMasterKey] GetKey Postfix 异常: " + e);
        }
    }

    // 在背包里找指定 tpl、仍有次数的 KeyComponent 并返回
    private static void TryReturnKey(PlayerOwner owner, string tpl, ref KeyComponent result)
    {
        Player player = owner.Player;
        Inventory inventory = player?.Inventory;
        if (inventory == null) return;

        Il2CppSystem.Collections.Generic.IEnumerable<Item> matches = inventory.GetAllItemByTemplate(tpl);
        if (matches == null) return;

        foreach (Item item in matches)
        {
            if (item == null) continue;
            KeyComponent key = item.GetItemComponent<KeyComponent>();
            if (key == null) continue;

            IKeyComponentTemplate template = key.Template;
            int used = key.NumberOfUsages;
            int max = template != null ? template.MaximumNumberOfUsage : 0;
            if (max > 0 && used >= max) continue; // 已耗尽（0 = 无限次）

            result = key;
            return;
        }
    }

    // ---------------- 2) 实际开锁：临时对齐 KeyId（机械门 / KeycardDoor） ----------------

    public static void UnlockOpPrefix(WorldInteractiveObject __instance, KeyComponent __0, Player __1,
        WorldInteractiveObject __2, ref UnlockState __state)
    {
        try
        {
            if (__0 == null) return;
            var wio = __2 != null ? __2 : __instance;
            if (wio == null) return;

            string keyTpl = null;
            try { keyTpl = __0.Template?.KeyId; } catch { }
            string itemTpl = null;
            try { itemTpl = __0.Item?.TemplateId; } catch { }
            bool isMaster = keyTpl == MasterKeyTpl || itemTpl == MasterKeyTpl;
            bool isBiometric = keyTpl == BiometricTpl || itemTpl == BiometricTpl;
            if (!isMaster && !isBiometric) return;

            // 对齐值优先用 Template.KeyId（原生校验比较的就是它），取不到退回模板 id
            if (string.IsNullOrEmpty(keyTpl)) keyTpl = itemTpl ?? BiometricTpl;

            // CardReader 的二次校验走 _keyMap，由 CardReaderPatch 处理，这里不做 KeyId 对齐。
            if (wio.TryCast<CardReader>() != null) return;

            __state = new UnlockState { ForTpl = keyTpl };
            if (__2 != null && __2.KeyId != keyTpl)
            {
                __state.ChangedWio = true;
                __state.WioOriginalKeyId = __2.KeyId;
                __2.KeyId = keyTpl;
            }
            if (__instance != null && (__2 == null || __instance.Pointer != __2.Pointer)
                && __instance.KeyId != keyTpl)
            {
                __state.ChangedInst = true;
                __state.InstOriginalKeyId = __instance.KeyId;
                __instance.KeyId = keyTpl;
            }
            __state.Applied = true;
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterMasterKey] UnlockOperation Prefix 异常: " + e);
        }
    }

    public static void UnlockOpPostfix(WorldInteractiveObject __instance, KeyComponent __0, Player __1,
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
            Plugin.LogError("[AsterMasterKey] 恢复 KeyId 异常: " + e);
        }
    }
}
