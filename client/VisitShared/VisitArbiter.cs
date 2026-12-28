using System;

namespace VisitShared;

// v1.0.0 访问互斥仲裁（12-05 双音乐事故的结构性修复）。
//
// 背景：LeafVisit / LanternVisit / AsterVisit 三个插件都借壳 Ragman(type2)，
// NarrateController.Show(vendor=Ragman) 是三家共享的激活点。此前各插件用局部信号判活
// （Leaf=激活商人、Lantern=邀请意图、Aster=选中状态），q232「Leaf 对话内呼叫 Lantern」
// 这类对话切换链路会让局部信号过时 → 双激活 → 双 BGM、背景抢部署、加载名抢改。
//
// 规则：
//   1. 任何插件要进入访问状态，必须先 TryClaim(自己的名字)；拿到锁才允许激活。
//      锁被别人持有时本次 Show 直接不激活（各自打日志留证）。
//   2. 退出/清场时必须 Release(自己的名字)。
//   3. 泄漏自愈：锁持有者若异常退出没释放，超过 HoldTimeoutMs 后允许其他插件强夺
//      （正常一次访问含加载不会超过几分钟，15 分钟视为死锁）。
//
// 部署形态：VisitShared.dll 为纯托管共享库（无 BepInPlugin 特性），三个插件引用同一份，
// 静态状态天然跨程序集共享——与 NVorbis/NLayer 同性质，全场只放一份。
public static class VisitArbiter
{
    // 死锁自愈窗口：超过该时长仍无人 Release，视为持有者已异常死亡，允许强夺。
    public const long HoldTimeoutMs = 15 * 60 * 1000;

    private static readonly object _gate = new object();
    private static string _owner;
    private static long _claimedAtMs;

    /// <summary>当前持锁者（诊断用）；null = 空闲。</summary>
    public static string CurrentOwner { get { lock (_gate) return _owner; } }

    /// <summary>
    /// 尝试取得访问锁（必须在自己进入激活状态之前调用）。
    /// 返回 true = 拿到锁（或本来就是自己持有）；false = 被别的插件持有，本次不得激活。
    /// </summary>
    public static bool TryClaim(string owner)
    {
        lock (_gate)
        {
            long now = Environment.TickCount64;
            if (_owner == null)
            {
                _owner = owner;
                _claimedAtMs = now;
                return true;
            }
            if (_owner == owner) return true; // 幂等：重复 claim 自己
            if (now - _claimedAtMs > HoldTimeoutMs)
            {
                // 泄漏自愈：持有者超时未释放，视为已死，强夺。
                string dead = _owner;
                _owner = owner;
                _claimedAtMs = now;
                Console.WriteLine("[VisitArbiter] 访问锁泄漏自愈: " + dead + " 持有超时(>"
                    + (HoldTimeoutMs / 60000) + "min)，已被 " + owner + " 强夺");
                return true;
            }
            return false;
        }
    }

    /// <summary>释放访问锁（退出/清场时调用）。非持有者调用无效果。</summary>
    public static void Release(string owner)
    {
        lock (_gate)
        {
            if (_owner == owner)
            {
                _owner = null;
                _claimedAtMs = 0;
            }
        }
    }

    /// <summary>锁是否被指定插件以外的对象持有（激活期间用于「别人抢到了锁」的快速探测）。</summary>
    public static string HeldByOther(string owner)
    {
        lock (_gate)
        {
            if (_owner != null && _owner != owner) return _owner;
            return null;
        }
    }
}
