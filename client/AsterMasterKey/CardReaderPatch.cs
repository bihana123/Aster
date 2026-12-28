using System;
using System.Collections.Generic;
using System.Text;
using EFT;
using EFT.Interactive;
using EFT.InventoryLogic;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace AsterMasterKey;

// Harmony Prefix->Postfix 之间保存 CardReader 原始 keyMap
public sealed class CardReaderState
{
    public bool Applied;
    public Il2CppReferenceArray<CardReader.KeyTriggerPair> OrigMap;
}

// 生物识别钥匙卡（AsterBiometricKeycard，无限次）。
//
// 机制说明（SPT 5.0 / IL2CPP）：
// 钥匙卡读卡器 CardReader 内部用 _keyMap（KeyTriggerPair: KeyId/TriggerId/Success）
// 判断玩家手里的卡是否被接受——GetInteractionParameters 决定是否显示刷卡按钮，
// UnlockOperation 决定刷卡后是否开门（不匹配即播放"未能识别"拒绝播报）。
//
// v2.6.0（读卡器多候选放行）：
// 原生比对卡用的字段无法静态确定（IKeyComponentTemplate.KeyId 还是 Item.TemplateId），
// 单一对齐可能仍然错配。刷卡（UnlockOperation）刷的是生物识别卡时：
// 原 keyMap 条目保持原样，追加覆盖所有可能比对值的 Success 条目——
// 候选 = 卡运行时 Template.KeyId / 物品 TemplateId / 生物卡模板 id（去重），
// TriggerId 沿用该读卡器原配成功条目（没有则用 _defaultTriggerId），刷卡后立即恢复。
// 原卡刷卡完全不受影响；GetInteractionParameters 按钮显示逻辑不变（v2.1.0 注入）。
// 每个读卡器首次刷卡输出诊断日志，便于万一仍被拒时定位。
public static class CardReaderPatch
{
    public const string BiometricTpl = "65a000000000000000000305";

    private static readonly HashSet<string> _loggedReaders = new HashSet<string>();
    private static bool _loggedInject;

    // GetInteractionParameters：让刷卡按钮出现（维持 v2.1.0 注入逻辑）
    public static void GetParamsPrefix(CardReader __instance, ref CardReaderState __state)
    {
        __state = Inject(__instance);
    }

    public static void GetParamsPostfix(CardReader __instance, CardReaderState __state)
    {
        Restore(__instance, __state);
    }

    // UnlockOperation：刷卡放行（v2.5.0 对齐改写）
    public static void UnlockPrefix(CardReader __instance, KeyComponent __0, Player __1,
        WorldInteractiveObject __2, ref CardReaderState __state)
    {
        __state = InjectUnlock(__instance, __0);
    }

    public static void UnlockPostfix(CardReader __instance, CardReaderState __state)
    {
        Restore(__instance, __state);
    }

    // 刷卡执行（v2.8.0 最终方案）：
    // 原生反汇编实锤 —— CardReader.Interact 内部直接调 ResolveReaction 做 keyMap 匹配
    // （UnlockOperation 对读卡器是死代码），命中后拿【被命中条目自己的 Success/TriggerId】
    // 走后续：StartCoroutine(PlayResultSound) + 仅当 TriggerId 非空时转发给门禁控制器。
    //
    // v2.7.0 教训：追加新条目（KeyId=生物卡tpl）虽然能命中（成功音效已出现），
    // 但新条目的 TriggerId 来自"原配 Success 条目或 _defaultTriggerId"——
    // 实测门未开、无成功播报，说明该读卡器取到的触发器为空。
    //
    // v2.8.0 改为【对齐改写】：把原条目的 KeyId 临时改写为生物卡模板id，
    // TriggerId/Success 一字不动。命中的是原始条目本身 → 返回场景原配的
    // Success/TriggerId → 与克鲁格洛夫门票刷卡行为逐字节一致。判定后立即恢复。
    // keyMap 为空时才退回合成条目（旧行为）。
    // 每读卡器首次执行转储完整 keyMap，供万一仍异常时定位。
    // v2.9.0 修正：只对【刷的是生物识别卡】的 Interact 做对齐改写。
    // v2.8.0 对所有刷卡都改写，会破坏原版卡（如克鲁格洛夫门票）在所有读卡器的原生刷卡。
    public static void InteractPrefix(CardReader __instance, InteractionResult __0, ref CardReaderState __state)
    {
        __state = null;
        try
        {
            if (__instance == null || ReferenceEquals(__instance, null) || __0 == null) return;
            var ur = __0.TryCast<UnlockResult>();
            if (ur == null || ReferenceEquals(ur, null)) return;
            KeyComponent key = null;
            try { key = ur.Key; } catch { }
            if (key == null || ReferenceEquals(key, null)) return;

            string itemTpl = null;
            try { itemTpl = key.Item?.TemplateId; } catch { }
            if (itemTpl != BiometricTpl) return;

            __state = InjectAlign(__instance);
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterMasterKey] InteractPrefix 异常: " + e);
        }
    }

    public static void InteractPostfix(CardReader __instance, CardReaderState __state)
    {
        Restore(__instance, __state);
    }

    private static CardReaderState InjectAlign(CardReader reader)
    {
        CardReaderState st = new CardReaderState();
        try
        {
            if (reader == null || ReferenceEquals(reader, null)) return st;

            Il2CppReferenceArray<CardReader.KeyTriggerPair> orig = reader._keyMap;
            int n = orig?.Length ?? 0;

            // 诊断（每读卡器一次）：完整 keyMap + 默认触发器
            string rk;
            try { rk = reader.Id; } catch { rk = "?"; }
            if (_loggedReaders.Add(rk))
            {
                var sb = new StringBuilder();
                sb.Append($"[CardReader] 刷卡执行(Interact) reader={rk} keyMap={n} defaultTrig='{reader._defaultTriggerId}'");
                for (int i = 0; i < n; i++)
                {
                    CardReader.KeyTriggerPair p = orig[i];
                    if (p == null) { sb.Append($" | [{i}]=null"); continue; }
                    string pk = null, pt = null;
                    bool ps = false;
                    try { pk = p.KeyId; } catch { }
                    try { pt = p.TriggerId; } catch { }
                    try { ps = p.Success; } catch { }
                    sb.Append($" | [{i}] KeyId='{pk}' Trig='{pt}' Success={ps}");
                }
                Plugin.LogInfo(sb.ToString());
            }

            if (n == 0)
            {
                // 空 keyMap：退回合成条目（v2.7.0 行为）
                CardReader.KeyTriggerPair np = new CardReader.KeyTriggerPair();
                np.KeyId = BiometricTpl;
                np.TriggerId = reader._defaultTriggerId;
                np.Success = true;
                var arr0 = new Il2CppReferenceArray<CardReader.KeyTriggerPair>(1);
                arr0[0] = np;
                reader._keyMap = arr0;
                st.Applied = true;
                st.OrigMap = orig;
                return st;
            }

            // 对齐改写（v2.10.0）：只改写原配【Success=True】的条目——生物卡刷卡会命中
            // 其中第一条，返回该条目原配的 TriggerId（如封锁线的 for_hum），与有效结局卡
            // 刷卡完全同构。Success=False 的条目（如封锁线的“破卡”播报条目）保持原样，
            // 避免生物卡被当作无效卡处理。窗口内其他卡仍按各自 KeyId 原生判定。
            var arr = new Il2CppReferenceArray<CardReader.KeyTriggerPair>(n);
            for (int i = 0; i < n; i++)
            {
                CardReader.KeyTriggerPair p = orig[i];
                if (p == null) continue;
                bool success = false;
                try { success = p.Success; } catch { }
                if (success)
                {
                    try { if (p.KeyId != BiometricTpl) p.KeyId = BiometricTpl; } catch { }
                }
                arr[i] = p;
            }
            reader._keyMap = arr;
            st.Applied = true;
            st.OrigMap = orig;
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterMasterKey] CardReader InjectAlign 异常: " + e);
        }
        return st;
    }

    private static CardReaderState Inject(CardReader reader)
    {
        CardReaderState st = new CardReaderState();
        try
        {
            Il2CppReferenceArray<CardReader.KeyTriggerPair> orig = reader._keyMap;
            if (orig == null) return st;

            int n = orig.Length;

            // 已含生物识别卡 pair 则不重复注入
            for (int i = 0; i < n; i++)
            {
                CardReader.KeyTriggerPair p = orig[i];
                if (p != null && p.KeyId == BiometricTpl) return st;
            }

            // 选一个原配成功开门 trigger；没有则回退 _defaultTriggerId
            string trig = reader._defaultTriggerId;
            for (int i = 0; i < n; i++)
            {
                CardReader.KeyTriggerPair p = orig[i];
                if (p != null && p.Success && !string.IsNullOrEmpty(p.TriggerId))
                {
                    trig = p.TriggerId;
                    break;
                }
            }

            Il2CppReferenceArray<CardReader.KeyTriggerPair> arr =
                new Il2CppReferenceArray<CardReader.KeyTriggerPair>(n + 1);
            for (int i = 0; i < n; i++)
            {
                arr[i] = orig[i];
            }

            CardReader.KeyTriggerPair np = new CardReader.KeyTriggerPair();
            np.KeyId = BiometricTpl;
            np.TriggerId = trig;
            np.Success = true;
            arr[n] = np;

            reader._keyMap = arr;
            st.Applied = true;
            st.OrigMap = orig;
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterMasterKey] CardReader Inject 异常: " + e);
        }
        return st;
    }

    // 刷卡放行：追加覆盖所有可能比对值的多候选 Success 条目
    private static CardReaderState InjectUnlock(CardReader reader, KeyComponent key)
    {
        CardReaderState st = new CardReaderState();
        try
        {
            if (reader == null || ReferenceEquals(reader, null) || key == null || ReferenceEquals(key, null))
                return st;

            string itemTpl = null;
            try { itemTpl = key.Item?.TemplateId; } catch { }
            string keyId = null;
            try { keyId = key.Template?.KeyId; } catch { }

            // 只对生物识别卡的刷卡做改写，原卡刷卡保持原生行为
            if (itemTpl != BiometricTpl && keyId != BiometricTpl) return st;

            Il2CppReferenceArray<CardReader.KeyTriggerPair> orig = reader._keyMap;
            int n = orig?.Length ?? 0;

            // 沿用原配成功开门 trigger；没有则回退 _defaultTriggerId
            string trig = reader._defaultTriggerId;
            for (int i = 0; i < n; i++)
            {
                CardReader.KeyTriggerPair p = orig[i];
                if (p == null) continue;
                bool ok = false;
                string t = null;
                try { ok = p.Success; t = p.TriggerId; } catch { }
                if (ok && !string.IsNullOrEmpty(t)) { trig = t; break; }
            }

            // 诊断日志（每读卡器一次）：keyMap 原内容 + 卡的候选比对值
            string readerKey = null;
            try { readerKey = reader.Id; } catch { }
            if (readerKey == null) readerKey = reader.GetInstanceID().ToString();
            if (_loggedReaders.Add(readerKey))
            {
                var sb = new StringBuilder();
                sb.Append($"[CardReader] 门禁读卡器 keyMap={n}, defaultTrig='{reader._defaultTriggerId}', bestTrig='{trig}', cardKeyId='{keyId}', cardTpl='{itemTpl}'");
                for (int i = 0; i < n; i++)
                {
                    CardReader.KeyTriggerPair p = orig[i];
                    if (p == null) { sb.Append($" | [{i}]=null"); continue; }
                    string pk = null;
                    try { pk = p.KeyId; } catch { }
                    string pt = null;
                    try { pt = p.TriggerId; } catch { }
                    bool ps = false;
                    try { ps = p.Success; } catch { }
                    sb.Append($" | [{i}] KeyId='{pk}' Trig='{pt}' Success={ps}");
                }
                Plugin.LogInfo(sb.ToString());
            }

            // 原 keyMap 条目保持原样 + 追加多候选条目（去重，跳过空值）
            var pairs = new List<CardReader.KeyTriggerPair>();
            var existing = new HashSet<string>();
            for (int i = 0; i < n; i++)
            {
                CardReader.KeyTriggerPair p = orig[i];
                if (p == null) continue;
                pairs.Add(p);
                try { existing.Add(p.KeyId); } catch { }
            }

            var candidates = new List<string>();
            foreach (string c in new[] { keyId, itemTpl, BiometricTpl })
            {
                if (string.IsNullOrEmpty(c)) continue;
                if (candidates.Contains(c)) continue;
                candidates.Add(c);
            }
            foreach (string c in candidates)
            {
                if (existing.Contains(c)) continue;
                CardReader.KeyTriggerPair np = new CardReader.KeyTriggerPair();
                np.KeyId = c;
                np.TriggerId = trig;
                np.Success = true;
                pairs.Add(np);
                existing.Add(c);
            }

            if (pairs.Count == n && candidates.Count > 0)
            {
                // 没有任何新条目可加（keyMap 原本就含全部候选），无需改写
                return st;
            }

            Il2CppReferenceArray<CardReader.KeyTriggerPair> arr =
                new Il2CppReferenceArray<CardReader.KeyTriggerPair>(pairs.Count);
            for (int i = 0; i < pairs.Count; i++)
            {
                arr[i] = pairs[i];
            }
            reader._keyMap = arr;
            st.Applied = true;
            st.OrigMap = orig;

            if (!_loggedInject)
            {
                _loggedInject = true;
                Plugin.LogInfo($"[CardReader] 生物卡刷卡放行条目: 候选=[{string.Join(", ", candidates)}] Trig='{trig}'（共 {pairs.Count} 条）");
            }
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterMasterKey] CardReader InjectUnlock 异常: " + e);
        }
        return st;
    }

    private static void Restore(CardReader reader, CardReaderState st)
    {
        if (st == null || !st.Applied) return;
        try
        {
            reader._keyMap = st.OrigMap;
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterMasterKey] CardReader Restore 异常: " + e);
        }
    }
}
