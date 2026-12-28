using System;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.DragAndDrop;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace AsterPouch;

/// <summary>
/// Aster的小包客户端补丁（2026-09-29 依据实机 il2cpp dump 重建）。
///
/// 服务端已保证：小包（tpl 65a0000000000000000001a0，SimpleContainer 类）装进 ArmBand 槽；
/// 死亡/失联/左局不掉落由 lostondeath.json equipment.ArmBand=false + 子树删除规则保证。
///
/// 这里补的是原版客户端对“臂带槽容器”缺失的支持：
///  1. 把 ArmBand(=14) 追加进静态槽位数组（FastAccess/BindAvailable/TraderServices/ContainersPanel）；
///  2. IsAtBindablePlace postfix —— 小包内物品可绑定快捷栏；
///  3. IsAtReachablePlace postfix —— 战局内可按键使用包内药品/雷、用包内弹匣换弹；
///  4. ContainerSlots/PaymentSlots/GrenadeThrowingSlots 追加臂带槽（付款用包内钱、雷优先级等）；
///  5. GetPrioritizedGridsForUnloadedObject 追加臂带网格（卸弹匣可进小包）；
///  6. ContainersPanel.InstantiateSlotView 对 ArmBand 强制默认槽模板 —— 修复容器在臂带槽
///     被直接展开渲染、遮挡其他 UI 的问题（WTT/Trenchfoot-BeltSlot 的做法移植）。
/// </summary>
public static class AsterPouchPatches
{
    private const string PouchTemplateId = "65a0000000000000000001a0";

    public static void ExtendSlotArrays()
    {
        ExtendArray(v => Inventory.FastAccessSlots = v, Inventory.FastAccessSlots);
        ExtendArray(v => Inventory.BindAvailableSlotsExtended = v, Inventory.BindAvailableSlotsExtended);
        ExtendArray(v => InventoryEquipment.TraderServicesEligibleSlots = v, InventoryEquipment.TraderServicesEligibleSlots);
        ExtendArray(v => ContainersPanel._slotNames = v, ContainersPanel._slotNames);
        AsterPouchPlugin.LogInfo("[小包] 槽位静态数组已加入 ArmBand");
    }

    private static void ExtendArray(Action<Il2CppStructArray<EquipmentSlot>> setter, Il2CppStructArray<EquipmentSlot> array)
    {
        if (array == null) return;
        foreach (EquipmentSlot s in array)
        {
            if (s == EquipmentSlot.ArmBand) return;
        }
        var merged = new Il2CppStructArray<EquipmentSlot>(array.Length + 1);
        for (int i = 0; i < array.Length; i++) merged[i] = array[i];
        merged[array.Length] = EquipmentSlot.ArmBand;
        setter(merged);
    }

    /// <summary>物品是否在可绑定槽（含臂带）的容器内 —— 移植 PackNStrap IsItemInReachableLocation。</summary>
    private static bool IsItemInReachableLocation(Item item, InventoryController controller)
    {
        if (item == null || controller == null || controller.Inventory?.Equipment == null) return false;
        InventoryEquipment equipment = controller.Inventory.Equipment;
        Il2CppStructArray<EquipmentSlot> slots = Inventory.BindAvailableSlotsExtended;
        if (slots == null) return false;

        foreach (EquipmentSlot slotType in slots)
        {
            Slot slot = equipment.GetSlot(slotType);
            Item container = slot?.ContainedItem;
            if (container == null) continue;
            if (container.Id == item.Id) return true;

            CompoundItem compound = container.TryCast<CompoundItem>();
            if (compound == null) continue;
            // 第一层：容器网格里的顶层物品（小包内容物即在此层命中）
            if (GridItemsContain(compound, item)) return true;
            // 第二层：顶层物品自身的子容器（如胸挂里的弹匣袋）
            foreach (Grid grid in compound.Grids)
            {
                foreach (Item top in grid.Items)
                {
                    CompoundItem sub = top?.TryCast<CompoundItem>();
                    if (sub != null && GridItemsContain(sub, item)) return true;
                }
            }
        }
        return false;
    }

    private static bool GridItemsContain(CompoundItem container, Item item)
    {
        if (container?.Grids == null) return false;
        foreach (Grid grid in container.Grids)
        {
            if (grid == null) continue;
            foreach (Item it in grid.Items)
            {
                if (it != null && it.Id == item.Id) return true;
            }
        }
        return false;
    }

    /// <summary>哪些物品类型允许绑快捷栏 —— 与 PackNStrap IsValidItemForBinding 一致。</summary>
    private static bool IsValidForBinding(Item item)
    {
        if (item.TryCast<Weapon>() != null) return true;
        if (item.TryCast<ThrowWeap>() != null) return true;
        if (item.TryCast<Meds>() != null) return true;
        if (item.TryCast<Food>() != null) return true;
        if (item.TryCast<EFT.InventoryLogic.Compass>() != null) return true;
        if (item.TryCast<PortableRangeFinder>() != null) return true;
        if (item.TryCast<RadioTransmitter>() != null) return true;
        return item.TryCast<KnifeComponent>() != null;
    }

    [HarmonyPatch(typeof(InventoryController), nameof(InventoryController.IsAtBindablePlace))]
    public static class PouchIsAtBindablePlacePatch
    {
        public static void Postfix(InventoryController __instance, Item item, ref bool __result)
        {
            try
            {
                if (__result || item == null) return;
                // 缺关键部件的武器不可绑定（与 PackNStrap 一致）
                CompoundItem compound = item.TryCast<CompoundItem>();
                if (compound != null)
                {
                    foreach (Slot _ in compound.MissingVitalParts) return;
                }
                if (!__instance.Examined(item)) return;
                if (!IsValidForBinding(item)) return;
                if (IsItemInReachableLocation(item, __instance)) __result = true;
            }
            catch (Exception e)
            {
                AsterPouchPlugin.LogError("[小包] IsAtBindablePlace postfix 失败: " + e);
            }
        }
    }

    [HarmonyPatch(typeof(InventoryController), nameof(InventoryController.IsAtReachablePlace))]
    public static class PouchIsAtReachablePlacePatch
    {
        public static void Postfix(InventoryController __instance, Item item, ref bool __result)
        {
            try
            {
                if (__result || item == null) return;
                if (IsItemInReachableLocation(item, __instance)) __result = true;
            }
            catch (Exception e)
            {
                AsterPouchPlugin.LogError("[小包] IsAtReachablePlace postfix 失败: " + e);
            }
        }
    }

    [HarmonyPatch(typeof(InventoryEquipment), "ContainerSlots", MethodType.Getter)]
    public static class PouchContainerSlotsPatch
    {
        public static void Postfix(InventoryEquipment __instance, ref Il2CppSystem.Collections.Generic.IReadOnlyList<Slot> __result)
        {
            AppendArmBandSlot(__instance, ref __result);
        }
    }

    [HarmonyPatch(typeof(InventoryEquipment), "PaymentSlots", MethodType.Getter)]
    public static class PouchPaymentSlotsPatch
    {
        public static void Postfix(InventoryEquipment __instance, ref Il2CppSystem.Collections.Generic.IReadOnlyList<Slot> __result)
        {
            AppendArmBandSlot(__instance, ref __result);
        }
    }

    [HarmonyPatch(typeof(InventoryEquipment), "GrenadeThrowingSlots", MethodType.Getter)]
    public static class PouchGrenadeThrowingSlotsPatch
    {
        public static void Postfix(InventoryEquipment __instance, ref Il2CppSystem.Collections.Generic.IReadOnlyList<Slot> __result)
        {
            AppendArmBandSlot(__instance, ref __result);
        }
    }

    private static void AppendArmBandSlot(InventoryEquipment equipment, ref Il2CppSystem.Collections.Generic.IReadOnlyList<Slot> __result)
    {
        try
        {
            if (equipment == null) return;
            Slot armBand = equipment.GetSlot(EquipmentSlot.ArmBand);
            if (armBand == null) return;
            foreach (Slot s in __result)
            {
                if (s != null && s.ID == "ArmBand") return;
            }
            var list = new Il2CppSystem.Collections.Generic.List<Slot>();
            foreach (Slot s in __result)
            {
                if (s != null) list.Add(s);
            }
            list.Add(armBand);
            __result = list;
        }
        catch (Exception e)
        {
            AsterPouchPlugin.LogError("[小包] 槽位 getter postfix 失败: " + e);
        }
    }

    [HarmonyPatch(typeof(InventoryEquipmentExtension), "GetPrioritizedGridsForUnloadedObject")]
    public static class PouchUnloadGridsPatch
    {
        public static void Postfix(InventoryEquipment equipment, ref Il2CppSystem.Collections.Generic.IEnumerable<Grid> __result)
        {
            try
            {
                if (equipment == null) return;
                Slot armBand = equipment.GetSlot(EquipmentSlot.ArmBand);
                CompoundItem container = armBand?.ContainedItem?.TryCast<CompoundItem>();
                if (container == null) return;
                var list = new Il2CppSystem.Collections.Generic.List<Grid>();
                foreach (Grid g in __result)
                {
                    if (g != null) list.Add(g);
                }
                foreach (Grid g in container.Grids)
                {
                    if (g != null) list.Add(g);
                }
                __result = list;
            }
            catch (Exception e)
            {
                AsterPouchPlugin.LogError("[小包] 卸弹网格 postfix 失败: " + e);
            }
        }
    }

    /// <summary>
    /// 修复臂带槽容器在容器面板被直接展开渲染、遮挡 UI 的问题：
    /// ArmBand 槽强制使用默认（折叠）槽模板，其他槽走原逻辑。
    /// </summary>
    [HarmonyPatch(typeof(ContainersPanel), "InstantiateSlotView")]
    public static class PouchContainersPanelPatch
    {
        public static bool Prefix(ContainersPanel __instance, EquipmentSlot slotName, ref SlotView __result)
        {
            try
            {
                if (slotName != EquipmentSlot.ArmBand) return true;
                SlotView template = __instance._defaultSlotTemplate;
                if (template == null) return true;
                __result = UnityEngine.Object.Instantiate(template);
                return false;
            }
            catch (Exception e)
            {
                AsterPouchPlugin.LogError("[小包] ContainersPanel prefix 失败（回退原逻辑）: " + e);
                return true;
            }
        }
    }

    /// <summary>
    /// 隐藏角色身上的 Aster 小包模型：小包 prefab 没有原版臂章的 ArmBandView/蒙皮结构，
    /// 装在 ArmBand 槽会被挂到颈部/后脑；保留物品栏图标与容器逻辑，只在模型创建后关闭渲染。
    /// </summary>
    [HarmonyPatch(typeof(EFT.PlayerBody.SlotView), "CreateAndParent")]
    public static class PouchHideEquippedModelPatch
    {
        private static bool IsAsterPouchModel(EFT.PlayerBody.SlotView slotView, GameObject model)
        {
            try
            {
                Item item = slotView?.ContainedItem?.Value;
                if (item != null && item.StringTemplateId == PouchTemplateId) return true;
            }
            catch
            {
            }
            return model != null && model.name.IndexOf("aster_pouch", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static void Postfix(EFT.PlayerBody.SlotView __instance, GameObject model)
        {
            try
            {
                if (__instance == null || model == null) return;
                if (__instance.EquipmentSlot != EquipmentSlot.ArmBand) return;
                if (!IsAsterPouchModel(__instance, model)) return;

                foreach (LODGroup lodGroup in model.GetComponentsInChildren<LODGroup>(true))
                {
                    if (lodGroup != null) lodGroup.enabled = false;
                }

                int hidden = 0;
                foreach (Renderer renderer in model.GetComponentsInChildren<Renderer>(true))
                {
                    if (renderer == null) continue;
                    renderer.enabled = false;
                    renderer.forceRenderingOff = true;
                    hidden++;
                }
                AsterPouchPlugin.LogInfo("[小包] 已隐藏角色身上的小包模型，Renderer=" + hidden);
            }
            catch (Exception e)
            {
                AsterPouchPlugin.LogError("[小包] 隐藏小包模型失败: " + e);
            }
        }
    }
}
