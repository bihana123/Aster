using Comfort.Common;
using EFT;
using EFT.Interactive;
using EFT.InventoryLogic;
using EFT.UI;

namespace AsterMasterKey;

/// <summary>
/// 生物识别卡（万能钥匙卡 305）的诊断观察补丁（v2.2.0 起不再改写任何动作）。
///
/// v2.1.0 曾在这里把已锁门上的全部刷卡动作回调替换为"用生物卡开锁"，
/// 结果是：只要背包里有生物卡，任何卡的刷卡动作都能开任何钥匙卡门，
/// 且原生刷卡判定（原卡开原门/错卡拒绝）被完全覆盖——已按需求移除。
///
/// 现在的万能卡开锁完全走原生路径：
///   GetKey 后置（MasterKeyPatch）让"尝试 生物识别卡"动作出现
///   → 点击后原生调用 KeycardDoor/CardReader.UnlockOperation
///   → KeycardDoorPatch / CardReaderPatch / MasterKeyPatch 只在刷的是生物卡时放行。
/// 原卡开原门、错卡拒绝等原生行为不受影响，只有生物卡是万能的。
///
/// 本补丁仅保留首次观察日志，便于排查。
/// </summary>
public static class KeycardMasterPatch
{
    public const string BiometricTpl = "65a000000000000000000305";

    private static bool _loggedKeycardDoor;
    private static bool _loggedCardReader;

    // ===== Harmony Postfix：KeycardDoor =====
    public static void KeycardDoorPostfix(AvailableInteractionState __result, GamePlayerOwner owner, KeycardDoor door, bool isProxy)
    {
        Observe(__result, owner, door, ref _loggedKeycardDoor, "KeycardDoor");
    }

    // ===== Harmony Postfix：CardReader =====
    public static void CardReaderPostfix(AvailableInteractionState __result, GamePlayerOwner owner, CardReader reader, bool isProxy)
    {
        Observe(__result, owner, reader, ref _loggedCardReader, "CardReader");
    }

    private static void Observe(AvailableInteractionState state, GamePlayerOwner owner, WorldInteractiveObject wio,
        ref bool logged, string kind)
    {
        try
        {
            if (logged || state == null || owner == null || wio == null) return;
            if (wio.DoorState != EDoorState.Locked) return;

            Player player = owner.Player;
            if (player == null) return;
            var gw = Singleton<GameWorld>.Instance;
            if (gw == null || gw.MainPlayer == null || player.Id != gw.MainPlayer.Id) return;

            logged = true;
            Plugin.LogInfo($"[Keycard] 首次观察 {kind}: door.KeyId={wio.KeyId}, 持有生物卡={FindMasterKey(player) != null}, 动作={DescribeActions(state)}");
        }
        catch
        {
            // 诊断日志，任何异常都不影响游戏
        }
    }

    // 在背包里找生物识别卡上仍可用的 KeyComponent（v2.4.0 起供 TransitPassPatch 复用）
    internal static KeyComponent FindMasterKey(Player player)
    {
        try
        {
            Inventory inventory = player.Inventory;
            if (inventory == null) return null;

            Il2CppSystem.Collections.Generic.IEnumerable<Item> matches = inventory.GetAllItemByTemplate(BiometricTpl);
            if (matches == null) return null;

            foreach (Item item in matches)
            {
                if (item == null) continue;
                KeyComponent key = item.GetItemComponent<KeyComponent>();
                if (key == null) continue;

                IKeyComponentTemplate template = key.Template;
                int used = key.NumberOfUsages;
                int max = template != null ? template.MaximumNumberOfUsage : 0;
                if (max > 0 && used >= max) continue;

                return key;
            }
        }
        catch
        {
        }
        return null;
    }

    private static string DescribeActions(AvailableInteractionState state)
    {
        try
        {
            var parts = new System.Collections.Generic.List<string>();
            foreach (var a in state.Actions)
            {
                if (a == null) continue;
                parts.Add($"\"{a.Name}\"(disabled={a.Disabled})");
            }
            return "[" + string.Join(", ", parts) + "]";
        }
        catch { return "<describe failed>"; }
    }
}
