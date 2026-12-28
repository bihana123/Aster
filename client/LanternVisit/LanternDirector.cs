using System;
using System.Collections.Generic;
using ChatShared;
using EFT;
using EFT.Dialogs;
using ETraderType = EFT.Profile.ETraderType;
using EFT.Trading;
using EFT.UI;
using EFT.UI.Chat;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Video;
using Object = UnityEngine.Object;

namespace LanternVisit;

// 访问阶段机：Idle → Entering → InDialog → Exiting → Idle，转换顺序确定、清理只跑一次。
public enum VisitPhase { Idle, Entering, InDialog, Exiting }

// Lantern 访问导演：入口=主界面邀请访问按钮（q232 EntryPoint=InLobby）。
// 与 LeafVisit 完全独立的插件/dll/数据文件；借壳 Skier type8（与 Aster=Ragman / Leaf=Therapist 分开）与 media 目录文件本体。
// 意图生命周期：邀请点击武装 → Narrate.Show(壳) 进入 → 对话入口壳id改写消费 → 退出/超时作废。
public class LanternDirector : MonoBehaviour
{
    public static LanternDirector Instance;
    public static VisitConfig Cfg;
    public static string PluginDir;

    private VisitPhase _phase = VisitPhase.Idle;
    // 当前激活访问的商人 id（ec），空=无。
    private string _activeTraderId = "";

    // 访问会话号：每轮进入/退出递增，异步回调据此判断是否属于本轮。
    private int _sessionSeq;

    // ===== 邀请意图 =====
    // 主界面邀请访问按钮点击时武装；对话入口（壳id改写）消费；SelectTrader/退出/超时作废。
    private bool _intent;
    private float _intentAt;

    // 媒体背景
    private GameObject _bgGo;
    private RawImage _raw;
    private VideoPlayer _vp;
    private MediaLoader _media;
    private bool _usesVideo;
    private bool _vpPlaying;           // isPrepared 达成后才真正 Play
    private Texture2D _imgTex;
    private RenderTexture _rt;
    private AudioSource _keeper;   // v1.2.1：常驻持有 BGM clip，防场景 UnloadUnusedAssets 回收（节点音乐会把 BGM 顶出 _music.clip）
    private AudioSource _music;
    private AudioClip _bgmClip;
    // 统一音乐淡入/淡出：单 AudioSource，1 秒渐变；切歌 = 淡出 → 换 clip → 淡入
    private const float MusicFadeSeconds = 1.0f;
    private bool _musicFading;
    private bool _musicFadingOut;
    private float _musicFadeElapsed;
    private float _musicFadeFrom;
    private float _musicFadeTo;
    private AudioClip _pendingMusicClip;
    private float _pendingMusicVolume;
    // "请求在途"标志替代一次性锁：失败可重试，不锁死整局。
    private bool _bgmLoading;
    private int _bgmLoadSeq = -1;
    private string _bgmPath;
    private DialogMediaRule _activeRule;
    private Texture2D _taskTex;
    private bool _videoPausedForTask;

    // 对话
    private ClientBackendDialogController _dialogCtrl;
    private System.Action<BaseTraderDialog> _dialogChangedHandler;
    private bool _dialogChangedSubscribed;

    // 对话内逐行切图（BaseTraderDialog.OnExecuteLine）
    private System.Action<BaseTraderDialogLine> _lineHandler;
    private BaseTraderDialog _lineDialog;
    private Texture2D _stepTex;
    private int _musicReqSeq;              // 音乐请求代数：停歌/新切歌会作废在途异步回调

    // 退出时序
    private float _phaseAt;
    private bool _cleaned = true;
    private float _enterHold;          // Entering 阶段兜底秒数

    public bool Selected => !string.IsNullOrEmpty(Cfg?.TraderId) && _activeTraderId == Cfg.TraderId;
    public bool HasIntent => _intent;
    private string AnyActive => string.IsNullOrEmpty(_activeTraderId) ? "(无)" : _activeTraderId;

    private string DefaultBgmFile => string.IsNullOrEmpty(Cfg.BgmFile) ? null : Cfg.BgmFile;
    private string DefaultImageFile => string.IsNullOrEmpty(Cfg.ImageFile) ? null : Cfg.ImageFile;
    private string ActiveDisplayName => Cfg.DisplayName;
    private bool ActiveVisit => _phase == VisitPhase.Entering || _phase == VisitPhase.InDialog;

    public LanternDirector(IntPtr ptr) : base(ptr) { }
    public LanternDirector() { }

    private void Awake()
    {
        Instance = this;
        DontDestroyOnLoad(gameObject);
    }

    public void Boot()
    {
        _enterHold = (float)Math.Max(15.0, Cfg.ExitHoldSeconds + 8.0);
        DialogMediaRules.EnsureLoaded(PluginDir);
        Plugin.LogInfo("[LanternVisit] v1.1.0 初始化（独立插件：邀请访问入口 + 借壳底座 + 意图生命周期 + 状态机 + 映射自愈 + BGM自愈 + 防串台；v1.1.0 OGG 音频）。"
            + "Lantern=" + Cfg.TraderId + "(壳type" + Cfg.ShellTraderType + ") 主对话=" + Cfg.MainDialogId);
        TryEarlyMapping("Boot");
    }

    // Load 时尽力注入一次（Profile 可能未就绪，失败等事件重试）
    public void TryEarlyMapping(string where)
    {
        try { EnsureMapping(); Plugin.LogInfo("[LanternVisit] 早期映射注入完成(" + where + ")"); }
        catch (Exception ex) { if (Cfg.VerboseLog) Plugin.LogInfo("[LanternVisit] 早期映射注入暂缓(" + where + "): " + ex.Message); }
    }

    // ============ 邀请意图 ============

    // 邀请点击武装：确保 TraderIdToType[ec]=壳类型 已注入（聊天链路按类型反解商人 id 前必须在场）。
    public void ArmIntent(string where)
    {
        try
        {
            EnsureMapping();
            if (!_intent)
            {
                _intent = true;
                _intentAt = Time.unscaledTime;
                Plugin.LogInfo("[LanternVisit] 邀请意图武装(" + where + ")，等待对话链路（超时 " + Cfg.IntentTimeoutSeconds + "s）");
            }
            else if (Cfg.VerboseLog)
            {
                Plugin.LogInfo("[LanternVisit] 邀请意图已在武装(" + where + ")");
            }
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LanternVisit] ArmIntent 异常: " + ex);
        }
    }

    public void ClearIntent(string why)
    {
        if (!_intent) return;
        _intent = false;
        Plugin.LogInfo("[LanternVisit] 邀请意图作废(" + why + ")");
    }

    // 邀请点击回调包装（防御层）：ChatScreen._DialogueSelected_b__56_0 prefix 是主意图源；
    // 若编译器方法名失效，这里兜底武装。武装先于原回调（原回调随即触发 ShowTraderDialogScreen 链路）。
    public void WrapInviteClick(DialogueInviteMessageView view,
        Il2CppSystem.Action<ChatShared.DialogInvitationMessageData> original)
    {
        try
        {
            if (view == null || view.Equals(null)) return;
            if (original == null || original.Equals(null)) return;
            Il2CppSystem.Action<ChatShared.DialogInvitationMessageData> captured = original;
            System.Action<ChatShared.DialogInvitationMessageData> managed = d =>
            {
                // v1.1.1：武装前校验邀请归属——只有 Lantern 自己的邀请（TraderId=ec）才武装意图。
                // 无条件武装会把 Leaf(q211)/Aster 的邀请点击也劫持成 Lantern：新档 Leaf 邀请被改写
                // 跳 Lantern 后落进 Aster 的根源。主意图源（ChatScreen prefix）本就带归属校验，这里对齐。
                try
                {
                    if (d != null && !d.Equals(null))
                    {
                        string tid;
                        try { tid = d.TraderId; } catch { tid = null; }
                        if (tid == Cfg.TraderId)
                        {
                            ArmIntent("邀请点击(Show 回调包装)");
                        }
                        else
                        {
                            ClearIntent("其他邀请点击(包装层) TraderId=" + (tid ?? "<null>"));
                            if (Cfg.VerboseLog)
                                Plugin.LogInfo("[LanternVisit] [诊断] 邀请点击(包装层) TraderId=" + (tid ?? "<null>") + "（非 Lantern，不武装）");
                        }
                    }
                }
                catch { }
                try { captured.Invoke(d); }
                catch (Exception ex) { Plugin.LogError("[LanternVisit] 原邀请回调执行异常: " + ex); }
            };
            var wrapped = Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Il2CppSystem.Action<ChatShared.DialogInvitationMessageData>>(managed);
            view._startDialogueButtonClickAction = wrapped;
            Plugin.LogInfo("[LanternVisit] 邀请回调已包装（点击时将先武装意图再执行原回调）");
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LanternVisit] WrapInviteClick 异常: " + ex);
        }
    }

    // ============ 商人选中（卡片流）============

    // 任何商人卡被选中（TraderScreensGroup.SelectTrader）：
    // 1) 必然作废邀请意图——卡片流与邀请流互斥，Leaf 的访问链路由此与 Lantern 意图彻底解耦；
    // 2) 若上一轮 Lantern 访问残留背景/状态，立即清场。
    public void OnAnyTraderSelected(string traderId)
    {
        try
        {
            ClearIntent("TraderScreensGroup.SelectTrader(" + traderId + ")");
            if (traderId == Cfg.TraderId)
            {
                Plugin.LogInfo("[LanternVisit] SelectTrader 直接选中 Lantern（异常路径），保持现状");
                return;
            }
            ForceCleanupIfDirty("其他商人选中(" + traderId + ")");
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LanternVisit] OnAnyTraderSelected 异常: " + ex);
        }
    }

    // 只要状态机非 Idle 或背景层还在，就强制清理并复位到 Idle。
    private void ForceCleanupIfDirty(string why)
    {
        bool dirty = _phase != VisitPhase.Idle
            || (_bgGo != null && !_bgGo.Equals(null))
            || _activeRule != null;
        if (dirty)
        {
            Plugin.LogInfo("[LanternVisit] 清场(" + why + ")：phase=" + _phase + " bgGo=" + (_bgGo != null));
            try { StopMusicNow(); } catch { }
            _activeTraderId = "";
            CleanupNow();
        }
        VisitShared.VisitArbiter.Release("LanternVisit"); // v1.4.0：清场即让位（幂等）
    }

    // ============ 借壳映射 ============

    // 借壳映射：ec → ShellTraderType(Skier=8)。与 LeafVisit(e9→5)/AsterVisit(a2→2) 分开，互不抢壳。
    // TraderIdToType 可能被游戏/其他插件整体重建，每次事件读最新字典实例 → 校验 → 缺则回注。
    public void EnsureMapping()
    {
        try
        {
            var ro = Profile.TraderInfo.TraderIdToType;
            if (ro == null) return; // 主菜单/profile 尚未就绪，等下一个事件再试
            var dict = new Il2CppSystem.Collections.Generic.Dictionary<MongoID, ETraderType>(ro.Pointer);
            EnsureOneMapping(dict, Cfg.TraderId, Cfg.ShellTraderType);
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LanternVisit] 借壳映射注入异常(下次事件重试): " + ex);
        }
    }

    private static void EnsureOneMapping(Il2CppSystem.Collections.Generic.Dictionary<MongoID, ETraderType> dict, string traderId, int shellType)
    {
        var id = new MongoID(traderId);
        var st = (ETraderType)shellType;
        if (!dict.ContainsKey(id))
        {
            dict.Add(id, st);
            Plugin.LogInfo("[LanternVisit] 借壳映射注入/回注: " + traderId + " → " + st + "（TraderIdToType 总数=" + dict.Count + "）");
        }
        else if (dict[id] != st)
        {
            dict[id] = st;
            Plugin.LogInfo("[LanternVisit] 借壳映射被外部改写，已校正: " + traderId + " → " + st);
        }
    }

    // ============ 进入：NarrateController.Show ============

    public void OnNarrateStart(ETraderType vendor)
    {
        try
        {
            EnsureMapping();
            if (Cfg.VerboseLog) Plugin.LogInfo($"[LanternVisit] NarrateController.Show vendor={vendor} phase={_phase} intent={_intent} active={AnyActive}");

            if (ActiveVisit) return; // 会话内重复 Show，不动

            if (vendor == (ETraderType)Cfg.ShellTraderType && _intent)
            {
                // 邀请意图在武装 + 借壳 3D 场景启动 → 确凿 Lantern 访问进入
                BeginEnter(vendor);
                return;
            }

            // 无意图：非我方场景（Leaf/Aster/原版商人），清掉可能残留
            ForceCleanupIfDirty("NarrateStart vendor=" + vendor
                + (vendor == (ETraderType)Cfg.ShellTraderType ? "(壳场景但无邀请意图)" : ""));
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LanternVisit] OnNarrateStart 异常: " + ex);
        }
    }

    private void BeginEnter(ETraderType vendor)
    {
        try
        {
            // v1.4.0：跨插件访问互斥——锁被其他访问插件持有时本次 Show 不激活
            if (!VisitShared.VisitArbiter.TryClaim("LanternVisit"))
            {
                Plugin.LogInfo("[LanternVisit] 访问锁被 " + VisitShared.VisitArbiter.CurrentOwner
                    + " 持有 → 本次 Show 不激活（借壳=" + vendor + "）");
                ForceCleanupIfDirty("访问锁被他者持有");
                ClearIntent("锁被他者持有");
                return;
            }
            if (_phase == VisitPhase.Exiting)
            {
                CleanupNow();
            }
            else if (_phase != VisitPhase.Idle || (_bgGo != null && !_bgGo.Equals(null)))
            {
                try { DestroyBackground(); } catch { }
            }

            _sessionSeq++;
            _activeRule = null;
            _dialogChangedSubscribed = false;
            DialogMediaRules.EnsureLoaded(PluginDir);
            Plugin.LogInfo("[LanternVisit] ===== 开始 Lantern 访问（借壳=" + vendor + "，邀请意图→部署背景/BGM） =====");
            _activeTraderId = Cfg.TraderId;
            DeployBackground();
            StartBgm("进入访问");
            _phase = VisitPhase.Entering;
            _phaseAt = Time.unscaledTime;
            _cleaned = false;
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LanternVisit] BeginEnter 异常: " + ex);
        }
    }

    public void OnDialogShown()
    {
        if (ActiveVisit && _phase == VisitPhase.Entering)
        {
            _phase = VisitPhase.InDialog;
            Plugin.LogInfo("[LanternVisit] 对话界面已显示，进入 InDialog");
        }
        if (_phase == VisitPhase.InDialog) StartBgm("对话界面已显示");
    }

    // 加载屏 Show：InDialog 期间再弹加载屏 = 离开 → 进入退出。
    public void OnLoadingScreenShow()
    {
        if (_phase == VisitPhase.InDialog)
        {
            Plugin.LogInfo("[LanternVisit] 检测到退出加载屏（对话中）");
            OnExit("退出加载屏");
        }
        // Entering 期间的加载屏属于正常进入流程，不动作。
    }

    // ============ traderId 权威路由：补激活 + 借壳改写 ============

    public void VerifyTraderId(ref MongoID id, string where)
    {
        try
        {
            string s = SafeId(id);

            if (s == Cfg.TraderId)
            {
                // 确凿 Lantern 对话：激活状态必须与之一致。
                if (!(Selected && ActiveVisit))
                {
                    Plugin.LogInfo("[LanternVisit] [" + where + "] 收到商人id=" + s + " 当前激活=" + AnyActive + " → 激活/切换");
                    LateActivate(s, where);
                }
            }
            else if (s == Cfg.ShellTraderId && _intent)
            {
                // v1.4.0：意图武装中仍需锁裁决——锁被别人持有说明这次壳 id 属于别人的对话
                // （三家同借壳 Ragman），绝不改写 → 清场+作废意图让位。
                string lockHolder = VisitShared.VisitArbiter.HeldByOther("LanternVisit");
                if (lockHolder != null)
                {
                    Plugin.LogInfo("[LanternVisit] [" + where + "] 意图武装中但访问锁被 " + lockHolder + " 持有 → 不改写，清场让位");
                    ForceCleanupIfDirty("壳id属于他人对话(锁=" + lockHolder + ")");
                    ClearIntent("壳id属于他人对话");
                    return;
                }
                // 邀请意图武装中 + 壟商(Ragman) id 泄漏 → 确凿 Lantern 对话：补激活 + 改写 + 消费意图。
                if (!(Selected && ActiveVisit))
                    LateActivate(Cfg.TraderId, where + "(壳id)");
                id = new MongoID(Cfg.TraderId);
                _intent = false;
                Plugin.LogInfo("[LanternVisit] [" + where + "] 壟商id泄漏=" + s + " → 改写为 " + Cfg.TraderId);
            }
            else if (s == Cfg.ShellTraderId && ActiveVisit)
            {
                // 会话已在进行（意图已消费）：后续壳 id 泄漏一律改写回 ec。
                // v1.4.0：锁被别人持有则不改写——自己可能处于误激活残留态，让位。
                string lockHolder = VisitShared.VisitArbiter.HeldByOther("LanternVisit");
                if (lockHolder != null)
                {
                    Plugin.LogInfo("[LanternVisit] [" + where + "] 会话中但访问锁被 " + lockHolder + " 持有 → 不改写，清场让位");
                    ForceCleanupIfDirty("壳id属于他人对话(锁=" + lockHolder + ")");
                    return;
                }
                id = new MongoID(Cfg.TraderId);
                if (Cfg.VerboseLog) Plugin.LogInfo("[LanternVisit] [" + where + "] 壟商id泄漏=" + s + " → 改写为 " + Cfg.TraderId + "（会话进行中）");
            }
            else if (s == Cfg.ShellTraderId && Cfg.VerboseLog)
            {
                Plugin.LogInfo("[LanternVisit] [" + where + "] 壟商id=" + s + " 无邀请意图且无会话 → 原样放行（Leaf/Aster/原版流量）");
            }
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LanternVisit] VerifyTraderId(" + where + ") 异常: " + ex);
        }
    }

    // 晚期补激活：对话数据入口（traderId 已确定为我方商人）发现状态机没激活时，
    // 立即把背景/音乐/状态补齐。此时 3D 场景已在加载或已显示，全屏背景一旦部署即可盖住。
    private void LateActivate(string traderId, string where)
    {
        try
        {
            // v1.4.0：补激活同样必须先拿锁
            if (!VisitShared.VisitArbiter.TryClaim("LanternVisit"))
            {
                Plugin.LogInfo("[LanternVisit] [" + where + "] 访问锁被 " + VisitShared.VisitArbiter.CurrentOwner
                    + " 持有 → 放弃补激活");
                ForceCleanupIfDirty("补激活时锁被他者持有");
                ClearIntent("锁被他者持有");
                return;
            }
            EnsureMapping();
            _activeTraderId = traderId;

            // 清掉上一轮任何残留
            if (_phase == VisitPhase.Exiting)
            {
                CleanupNow();
            }
            else if (_phase != VisitPhase.Idle || (_bgGo != null && !_bgGo.Equals(null)))
            {
                try { DestroyBackground(); } catch { }
            }

            _sessionSeq++;
            _activeRule = null;
            _dialogChangedSubscribed = false;
            DialogMediaRules.EnsureLoaded(PluginDir);
            Plugin.LogInfo("[LanternVisit] ===== 晚期补激活(" + where + ")：" + traderId + " 部署背景/BGM，进入 InDialog =====");
            DeployBackground();
            _phase = VisitPhase.InDialog;
            _phaseAt = Time.unscaledTime;
            _cleaned = false;
            StartBgm("补激活 " + where);
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LanternVisit] LateActivate 异常: " + ex);
        }
    }

    public static string SafeId(MongoID id)
    {
        if (ReferenceEquals(id, null)) return "<null>";
        try { return id.ToString(); } catch { return "<err>"; }
    }

    // ============ 对话控制器 / 节点媒体 ============

    public void OnDialogControllerReady(ClientBackendDialogController ctrl)
    {
        if (!ActiveVisit || ctrl == null || ctrl.Equals(null)) return;
        _dialogCtrl = ctrl;
        if (!_dialogChangedSubscribed)
        {
            try
            {
                _dialogChangedHandler = new System.Action<BaseTraderDialog>(OnDialogChangedEvent);
                ((BaseTraderDialogController)ctrl).OnDialogChanged += _dialogChangedHandler;
                _dialogChangedSubscribed = true;
                Plugin.LogInfo("[LanternVisit] 已订阅 OnDialogChanged");
            }
            catch (Exception ex)
            {
                Plugin.LogError("[LanternVisit] 订阅 OnDialogChanged 失败: " + ex);
            }
        }
        try
        {
            var cur = ((BaseTraderDialogController)ctrl).CurrentDialog;
            if (cur != null && !cur.Equals(null)) OnDialogChanged(cur);
        }
        catch { }
    }

    private void OnDialogChangedEvent(BaseTraderDialog dialog)
    {
        try { OnDialogChanged(dialog); }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] OnDialogChangedEvent 异常: " + ex); }
    }

    // 会话内收到什么对话就查 lantern_rules.json；无规则则还原默认媒体。
    private void OnDialogChanged(BaseTraderDialog dialog)
    {
        if (dialog == null || dialog.Equals(null)) return;
        if (!ActiveVisit) return;

        string id;
        try { id = SafeId(dialog.Id); } catch { return; }
        var rule = DialogMediaRules.Find(id);
        if (rule != null)
        {
            if (_activeRule != rule) ApplyTaskMedia(rule);
        }
        else if (_activeRule != null)
        {
            RevertTaskMedia("对话切走 " + id);
        }
        SubscribeLineSteps(dialog, rule);
    }

    // ============ 对话内逐行切图 ============

    private void SubscribeLineSteps(BaseTraderDialog dialog, DialogMediaRule rule)
    {
        if (_lineDialog != null && !_lineDialog.Equals(null) && _lineHandler != null)
        {
            try { _lineDialog.OnExecuteLine -= _lineHandler; } catch { }
        }
        _lineDialog = null;
        _lineHandler = null;

        if (rule == null || rule.Steps.Count == 0 || dialog == null || dialog.Equals(null)) return;

        try
        {
            System.Action<BaseTraderDialogLine> h = OnLineExecuted;
            _lineHandler = h;
            _lineDialog = dialog;
            // interop 代理把 OnExecuteLine 重写为托管委托事件（System.Action<BaseTraderDialogLine>）
            dialog.OnExecuteLine += h;
            Plugin.LogInfo("[LanternVisit] 已订阅逐行切图: dialog=" + SafeId(dialog.Id) + " steps=" + rule.Steps.Count);
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LanternVisit] 订阅 OnExecuteLine 失败: " + ex);
            _lineDialog = null;
            _lineHandler = null;
        }
    }

    private void OnLineExecuted(BaseTraderDialogLine line)
    {
        try
        {
            var rule = _activeRule;
            if (rule == null || rule.Steps.Count == 0 || _raw == null || _raw.Equals(null)) return;
            if (line == null || line.Equals(null)) return;
            string lineId;
            try { lineId = SafeId(line.Template.Id); } catch { return; }
            var step = rule.FindStep(lineId);
            if (step == null)
            {
                if (Cfg != null && Cfg.VerboseLog) Plugin.LogInfo("[LanternVisit] [逐行] 行=" + lineId);
                return;
            }
            ApplyStep(step, lineId);
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LanternVisit] OnLineExecuted 异常: " + ex);
        }
    }

    private void ApplyStep(DialogMediaStep step, string lineId)
    {
        try
        {
            // ---- 图片 ----
            bool changeImage = step.HasImage && !step.KeepImage;
            if (changeImage && _raw != null && !_raw.Equals(null))
            {
                if (_stepTex != null && !_stepTex.Equals(null)) { Destroy(_stepTex); _stepTex = null; }
                if (string.IsNullOrEmpty(step.Image))
                {
                    // v1.6.0：纯黑 = Unity 内置 blackTexture，确保真正不透明黑屏
                    _raw.texture = Texture2D.blackTexture;
                    _raw.color = Color.white;
                    Plugin.LogInfo("[LanternVisit] 逐行切图[纯黑] 行=" + lineId);
                }
                else
                {
                    var tex = MediaLoader.LoadImageTexture(System.IO.Path.Combine(System.IO.Path.Combine(PluginDir, Cfg.MediaDir), step.Image));
                    if (tex == null || tex.Equals(null))
                    {
                        Plugin.LogError("[LanternVisit] 逐行切图图片加载失败，退回纯黑: " + step.Image);
                        _raw.texture = Texture2D.blackTexture;
                        _raw.color = Color.white;
                    }
                    else
                    {
                        _stepTex = tex;
                        _raw.texture = tex;
                        _raw.color = Color.white;
                        Plugin.LogInfo("[LanternVisit] 逐行切图[" + step.Image + "] 行=" + lineId);
                    }
                }
            }

            // ---- 音乐 ----
            if (step.StopMusic)
            {
                StopMusic();
                Plugin.LogInfo("[LanternVisit] 逐行音乐[停止] 行=" + lineId);
            }
            else if (!string.IsNullOrEmpty(step.Music))
            {
                string p = System.IO.Path.Combine(System.IO.Path.Combine(PluginDir, Cfg.MediaDir), step.Music);
                string rp = AudioClipLoader.Resolve(p);
                if (rp != null)
                {
                    StopMusic();
                    LoadMusicAsync(rp, step.Volume);
                    Plugin.LogInfo("[LanternVisit] 逐行切歌[" + step.Music + "] 行=" + lineId);
                }
                else
                {
                    Plugin.LogError("[LanternVisit] 逐行音乐对应的 AudioBundle 不存在(检查 bundles/manifest.json): " + p);
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LanternVisit] ApplyStep 异常: " + ex);
        }
    }

    private void UnsubscribeLineSteps()
    {
        if (_lineDialog != null && !_lineDialog.Equals(null) && _lineHandler != null)
        {
            try { _lineDialog.OnExecuteLine -= _lineHandler; } catch { }
        }
        _lineDialog = null;
        _lineHandler = null;
        if (_stepTex != null && !_stepTex.Equals(null)) { Destroy(_stepTex); _stepTex = null; }
    }

    // ============ 退出：确定性 ============

    public void OnExit(string why)
    {
        if (!ActiveVisit) return;
        RevertTaskMedia("访问结束", false);
        StopMusic();
        UnsubscribeDialogChanged();
        ClearIntent("访问结束");
        _activeTraderId = "";           // 退出即脱离当前商人；重新访问必然重新武装意图
        VisitShared.VisitArbiter.Release("LanternVisit"); // v1.4.0：逻辑访问结束即释放锁
        _phase = VisitPhase.Exiting;
        _phaseAt = Time.unscaledTime;
        _cleaned = false;
        Plugin.LogInfo("[LanternVisit] ===== 访问结束(" + why + ")，等待场景返回后清理 =====");
    }

    // 场景切回主菜单（LoadingScreenClose / ShowTradersScreen）→ 立即清理
    public void OnStableReturn(string why)
    {
        if (_phase == VisitPhase.Exiting)
        {
            Plugin.LogInfo("[LanternVisit] 场景返回信号(" + why + ")，清理背景");
            CleanupNow();
        }
    }

    private void CleanupNow()
    {
        if (_cleaned) return;
        try
        {
            _sessionSeq++;               // 本轮在途的音频请求全部作废
            StopMusic();
            DestroyBackground();
            UnsubscribeDialogChanged();
            UnsubscribeLineSteps();
            Plugin.LogInfo("[LanternVisit] 退出清理完成（背景/媒体已销毁）");
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LanternVisit] CleanupNow 异常: " + ex);
        }
        finally
        {
            _cleaned = true;
            _phase = VisitPhase.Idle;
            VisitShared.VisitArbiter.Release("LanternVisit"); // v1.4.0：兜底清场也释放（幂等）
        }
    }

    private void Update()
    {
        AudioClipLoader.Pump(); // v1.2.0：音频两层异步管线的每帧推进（主线程收割回调）
        TickMusicFade();
        // 邀请意图超时：武装后一直没走到对话链路 → 作废
        if (_intent && !ActiveVisit
            && Time.unscaledTime - _intentAt > Mathf.Max(5f, Cfg.IntentTimeoutSeconds))
        {
            ClearIntent("超时（" + Cfg.IntentTimeoutSeconds + "s 未进入对话链路）");
        }

        if (_phase == VisitPhase.Exiting && !_cleaned
            && Time.unscaledTime - _phaseAt > Mathf.Max(10f, (float)Cfg.ExitHoldSeconds + 6f))
        {
            Plugin.LogInfo("[LanternVisit] Exiting 退出信号超时兜底，强制清理");
            CleanupNow();
        }
        else if (_phase == VisitPhase.Entering && !_cleaned
            && Time.unscaledTime - _phaseAt > _enterHold)
        {
            Plugin.LogInfo("[LanternVisit] Entering 兜底超时(" + _enterHold + "s)，强制回 Idle");
            CleanupNow();
        }

        // 视频背景：等 prepare 就绪再首播，避免黑屏首帧。
        if (_usesVideo && !_vpPlaying && _vp != null && !_vp.Equals(null))
        {
            try { if (_vp.isPrepared) { _vp.Play(); _vpPlaying = true; } } catch { }
        }
    }

    private void OnDestroy()
    {
        try { UnsubscribeDialogChanged(); } catch { }
    }

    private void UnsubscribeDialogChanged()
    {
        try
        {
            if (_dialogCtrl != null && !_dialogCtrl.Equals(null) && _dialogChangedHandler != null)
                ((BaseTraderDialogController)_dialogCtrl).OnDialogChanged -= _dialogChangedHandler;
        }
        catch { }
        _dialogChangedHandler = null;
        _dialogChangedSubscribed = false;
    }

    // ============ 加载屏名字改写 ============

    public void MaybeRewriteLoadingName(ref string name)
    {
        if (string.IsNullOrEmpty(_activeTraderId)) return;
        // v1.4.0：锁被其他访问插件持有时绝不抢改名（三家共享同一加载屏入参）
        string lockHolder = VisitShared.VisitArbiter.HeldByOther("LanternVisit");
        if (lockHolder != null)
        {
            if (Cfg.VerboseLog) Plugin.LogInfo("[LanternVisit] 加载屏改名跳过（访问锁被 " + lockHolder + " 持有）");
            return;
        }
        string want = ActiveDisplayName;
        if (name != want)
        {
            if (Cfg.VerboseLog) Plugin.LogInfo("[LanternVisit] 加载屏名 '" + name + "' → '" + want + "'");
            name = want;
        }
    }

    // ============ 背景部署 / 销毁 ============

    private void DeployBackground()
    {
        try
        {
            _media = new MediaLoader(System.IO.Path.Combine(PluginDir, Cfg.MediaDir));
            _media.Scan();
            Plugin.LogInfo("[LanternVisit] 媒体扫描: 图片 " + _media.Images.Count + " 视频 " + _media.Videos.Count);

            _bgGo = new GameObject("LanternVisitBg");
            DontDestroyOnLoad(_bgGo);
            try { _bgGo.transform.SetParent(transform, false); } catch { }

            var canvas = _bgGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = -500;
            var scaler = _bgGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;

            var imgGo = new GameObject("LanternBgImage");
            imgGo.transform.SetParent(_bgGo.transform, false);
            _raw = imgGo.AddComponent<RawImage>();
            _raw.raycastTarget = false;
            var rt = _raw.rectTransform;
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;

            if (_music == null || _music.Equals(null))
            {
                _music = gameObject.AddComponent<AudioSource>();
                _music.playOnAwake = false;
                _music.loop = true;
            }
            if (_keeper == null || _keeper.Equals(null))
            {
                _keeper = gameObject.AddComponent<AudioSource>();
                _keeper.playOnAwake = false;
                _keeper.loop = false;
                _keeper.mute = true;      // 只做 clip 引用锚，永不发声
                _keeper.volume = 0f;
            }

            bool hasContent = false;
            // 配置指定默认背景图（Lantern.png；media 目录已有多张图，不再用 Images[0] 碰运气）
            string defImg = DefaultImageFile;
            string mediaDir = System.IO.Path.Combine(PluginDir, Cfg.MediaDir);
            if (!string.IsNullOrEmpty(defImg))
            {
                _imgTex = MediaLoader.LoadImageTexture(System.IO.Path.Combine(mediaDir, defImg));
                if (_imgTex != null && !_imgTex.Equals(null))
                {
                    _raw.texture = _imgTex;
                    _raw.color = Color.white;
                    hasContent = true;
                    Plugin.LogInfo("[LanternVisit] 图片背景(配置指定): " + defImg);
                }
                else
                {
                    Plugin.LogError("[LanternVisit] 配置默认背景图加载失败(退回媒体目录扫描): " + defImg);
                }
            }
            if (!hasContent && _media.Videos.Count > 0)
            {
                string vpath = _media.Videos[0];
                _usesVideo = true;
                _vpPlaying = false;
                _rt = new RenderTexture(1920, 1080, 0, RenderTextureFormat.Default);
                _rt.Create();
                _vp = MediaLoader.SetupVideoPlayer(_bgGo, vpath, _rt);
                if (_vp != null && !_vp.Equals(null)) { _raw.texture = _rt; hasContent = true; }
                _raw.color = ParseColor();
                Plugin.LogInfo("[LanternVisit] 视频背景: " + System.IO.Path.GetFileName(vpath));
            }
            else if (!hasContent && _media.Images.Count > 0)
            {
                string ipath = _media.Images[0];
                _imgTex = MediaLoader.LoadImageTexture(ipath);
                if (_imgTex != null && !_imgTex.Equals(null))
                {
                    _raw.texture = _imgTex;
                    _raw.color = Color.white;
                    hasContent = true;
                }
                Plugin.LogInfo("[LanternVisit] 图片背景: " + System.IO.Path.GetFileName(ipath));
            }
            if (!hasContent) _raw.color = ParseColor();
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LanternVisit] DeployBackground 异常: " + ex);
        }
    }

    private Color ParseColor()
    {
        ColorUtility.TryParseHtmlString(Cfg.BackgroundColor, out var c);
        return c;
    }

    private void DestroyBackground()
    {
        try
        {
            _activeRule = null;
            try { UnsubscribeLineSteps(); } catch { }
            if (_taskTex != null && !_taskTex.Equals(null)) { Destroy(_taskTex); _taskTex = null; }
            _videoPausedForTask = false;
            if (_vp != null && !_vp.Equals(null)) { try { _vp.Stop(); } catch { } _vp = null; }
            _usesVideo = false;
            _vpPlaying = false;
            if (_rt != null && !_rt.Equals(null)) { try { _rt.Release(); } catch { } Destroy(_rt); _rt = null; }
            if (_bgGo != null && !_bgGo.Equals(null)) { Destroy(_bgGo); _bgGo = null; }
            if (_imgTex != null && !_imgTex.Equals(null)) { Destroy(_imgTex); _imgTex = null; }
            _raw = null;
            _media = null;
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LanternVisit] DestroyBackground 异常: " + ex);
        }
    }

    // ============ BGM / 节点音乐 ============

    private void StartBgm(string reason)
    {
        try
        {
            if (_music == null || _music.Equals(null) || _bgGo == null
                || _activeRule != null) return;

            string file = DefaultBgmFile;
            // 配置里清空了 BGM：停掉缓存的旧歌，不再播放。
            if (string.IsNullOrEmpty(file))
            {
                StopMusic();
                return;
            }

            string p = System.IO.Path.Combine(System.IO.Path.Combine(PluginDir, Cfg.MediaDir), file);

            // clip 已缓存、对应同一文件且有效 → 直接播放
            if (_bgmClip != null && !_bgmClip.Equals(null) && _bgmPath == p && ClipAlive(_bgmClip))
            {
                TryPlayBgm(reason);
                return;
            }
            if (_bgmClip != null && !_bgmClip.Equals(null))
            {
                Plugin.LogInfo("[LanternVisit] 缓存 BGM clip 已失效（被场景卸载回收），丢弃后重新加载");
                _bgmClip = null;
            }

            if (_bgmLoading) return;
            _bgmClip = null;
            // v1.5.0-bundle：只走 AudioClip/AssetBundle（media/leaf/bundles + manifest.json 规则），不再运行时解码
            string rp = AudioClipLoader.Resolve(p);
            if (rp == null)
            {
                // 不锁死：玩家可能中途把 bundle/manifest 放进去，每次访问重新探测。
                Plugin.LogError("[LanternVisit] 默认 BGM 对应的 AudioBundle 不存在(检查 media/leaf/bundles/manifest.json；本次跳过，下次访问会再探测): " + p);
                return;
            }
            p = rp;
            _bgmLoading = true;
            _bgmLoadSeq = _sessionSeq;
            Plugin.LogInfo("[LanternVisit] 开始异步加载默认 BGM(AudioBundle): " + file);
            LoadBgmAsync(p);
        }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] StartBgm 异常: " + ex); }
    }

    private void TryPlayBgm(string reason)
    {
        if (_music == null || _music.Equals(null) || _bgGo == null || _activeRule != null
            || _bgmClip == null || _bgmClip.Equals(null) || !ClipAlive(_bgmClip) || _phase != VisitPhase.InDialog) return;
        try
        {
            bool same = _music.clip != null && !_music.clip.Equals(null) && ReferenceEquals(_music.clip, _bgmClip);
            bool playing = _music.isPlaying;
            float target = Mathf.Clamp01(Cfg.MusicVolume / 100f);
            PlayMusicWithFade(_bgmClip, target);
            if (!same)
                Plugin.LogInfo("[LanternVisit] 默认 BGM 播放(" + reason + "): " + System.IO.Path.GetFileName(_bgmPath ?? "") + " 时长=" + _bgmClip.length.ToString("0.0") + "s 音量=" + Cfg.MusicVolume);
            else if (!playing)
                Plugin.LogInfo("[LanternVisit] 默认 BGM 恢复(" + reason + "): " + System.IO.Path.GetFileName(_bgmPath ?? "") + " 时长=" + _bgmClip.length.ToString("0.0") + "s");
        }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] TryPlayBgm 异常: " + ex); }
    }

    private void LoadBgmAsync(string path)
    {
        _bgmLoadSeq = _sessionSeq;
        int seq = _bgmLoadSeq;
        try
        {
            // v1.5.0-bundle：主线程 AssetBundle.LoadFromFile 加载，Pump 下一帧回调。
            AudioClipLoader.Begin(path, "[LanternVisit]", clip =>
            {
                if (clip == null || clip.Equals(null))
                {
                    _bgmLoading = false;
                    _bgmClip = null;
                    return;
                }
                _bgmClip = clip;
                _bgmPath = path;
                _bgmLoading = false;
                TryBindBgmClip(clip);
                if (seq == _sessionSeq) TryPlayBgm("BGM加载完成");
            });
        }
        catch (Exception ex)
        {
            _bgmLoading = false;
            Plugin.LogError("[LanternVisit] LoadBgmAsync 异常(已复位在途标志): " + ex);
        }
    }

    private void TryBindBgmClip(AudioClip clip)
    {
        try
        {
            if (_keeper == null || _keeper.Equals(null)) return;
            if (_keeper.clip == null || _keeper.clip.Equals(null) || !ReferenceEquals(_keeper.clip, clip))
                _keeper.clip = clip;   // 常驻 native 引用锚：一次解码终身复用
        }
        catch { }
    }

    private static bool ClipAlive(AudioClip clip)
    {
        try
        {
            if (clip == null || clip.Equals(null)) return false;
            return clip.length > 0f;
        }
        catch { return false; }
    }

    private void ApplyTaskMedia(DialogMediaRule rule)
    {
        try
        {
            _activeRule = rule;
            if (!string.IsNullOrEmpty(rule.Image) && _raw != null && !_raw.Equals(null))
            {
                var tex = MediaLoader.LoadImageTexture(
                    System.IO.Path.Combine(System.IO.Path.Combine(PluginDir, Cfg.MediaDir), rule.Image));
                if (tex != null && !tex.Equals(null))
                {
                    if (_usesVideo && _vpPlaying && _vp != null && !_vp.Equals(null))
                    {
                        try { _vp.Pause(); _videoPausedForTask = true; } catch { }
                    }
                    if (_taskTex != null && !_taskTex.Equals(null)) Destroy(_taskTex);
                    _taskTex = tex;
                    _raw.texture = tex;
                    _raw.color = Color.white;
                    Plugin.LogInfo("[LanternVisit] 节点媒体: 背景→" + rule.Image);
                }
            }
            StopMusic();
            if (!string.IsNullOrEmpty(rule.Music))
            {
                string p = System.IO.Path.Combine(System.IO.Path.Combine(PluginDir, Cfg.MediaDir), rule.Music);
                // v1.5.0-bundle：Resolve 只认 bundles/manifest.json 登记的 bundle
                string rp = AudioClipLoader.Resolve(p);
                if (rp != null) LoadMusicAsync(rp, rule.Volume);
                else Plugin.LogError("[LanternVisit] 节点音乐对应的 AudioBundle 不存在(检查 media/leaf/bundles/manifest.json): " + p);
            }
        }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] ApplyTaskMedia 异常: " + ex); }
    }

    private void RevertTaskMedia(string why, bool backToBgm = true)
    {
        if (_activeRule == null) return;
        _activeRule = null;
        UnsubscribeLineSteps();
        try
        {
            StopMusic();
            if (backToBgm) StartBgm("规则还原(" + why + ")");
            if (_raw != null && !_raw.Equals(null))
            {
                if (_usesVideo && _vp != null && !_vp.Equals(null))
                {
                    if (_videoPausedForTask) { try { _vp.Play(); } catch { } _videoPausedForTask = false; }
                    _raw.texture = _rt;
                }
                else if (_imgTex != null && !_imgTex.Equals(null))
                {
                    _raw.texture = _imgTex;
                    _raw.color = Color.white;
                }
            }
            if (_taskTex != null && !_taskTex.Equals(null)) { Destroy(_taskTex); _taskTex = null; }
        }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] RevertTaskMedia 异常: " + ex); }
    }

    // 立刻停歌（仅用于非我方路径清场，避免淡出音频串进其他商人）；普通退出/切歌走 StopMusic 淡出
    private void StopMusicNow()
    {
        _musicReqSeq++;
        _pendingMusicClip = null;
        _pendingMusicVolume = 0f;
        _musicFading = false;
        _musicFadingOut = false;
        try
        {
            if (_music != null && !_music.Equals(null)) { _music.Stop(); _music.volume = 0f; }
        }
        catch { }
    }

    private void StopMusic()
    {
        _musicReqSeq++;
        _pendingMusicClip = null;
        _pendingMusicVolume = 0f;
        try
        {
            if (_music == null || _music.Equals(null))
            {
                _musicFading = false;
                _musicFadingOut = false;
                return;
            }
            if (!_music.isPlaying)
            {
                _musicFading = false;
                _musicFadingOut = false;
                _music.volume = 0f;
                return;
            }
            if (_musicFading && _musicFadingOut) return; // 淡出中不重置进度
            _musicFadeFrom = Mathf.Clamp01(_music.volume);
            _musicFadeTo = 0f;
            _musicFadeElapsed = 0f;
            _musicFadingOut = true;
            _musicFading = true;
        }
        catch
        {
            _musicFading = false;
            _musicFadingOut = false;
        }
    }

    // 切到目标曲：无歌在播直接淡入；同曲在播平滑回目标音量；异曲在播先淡出旧曲，完成后换 clip 淡入
    private void PlayMusicWithFade(AudioClip clip, float targetVolume)
    {
        if (_music == null || _music.Equals(null) || clip == null || clip.Equals(null)) return;
        targetVolume = Mathf.Clamp01(targetVolume);
        try
        {
            bool playing = _music.isPlaying;
            AudioClip current = _music.clip;
            bool sameClip = current != null && !current.Equals(null) && ReferenceEquals(current, clip);

            if (!playing)
            {
                _musicFading = false;
                _musicFadingOut = false;
                _pendingMusicClip = null;
                PlayClipWithFadeIn(clip, targetVolume);
                return;
            }
            if (sameClip)
            {
                _pendingMusicClip = null;
                float cur = Mathf.Clamp01(_music.volume);
                if (!_musicFading && Mathf.Abs(cur - targetVolume) < 0.001f) return;
                if (_musicFading && !_musicFadingOut && Mathf.Abs(_musicFadeTo - targetVolume) < 0.001f) return;
                _musicFadeFrom = cur;
                _musicFadeTo = targetVolume;
                _musicFadeElapsed = 0f;
                _musicFadingOut = false;
                _musicFading = true;
                return;
            }
            _pendingMusicClip = clip;
            _pendingMusicVolume = targetVolume;
            if (_musicFading && _musicFadingOut) return;
            _musicFadeFrom = Mathf.Clamp01(_music.volume);
            _musicFadeTo = 0f;
            _musicFadeElapsed = 0f;
            _musicFadingOut = true;
            _musicFading = true;
        }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] PlayMusicWithFade 异常: " + ex); }
    }

    private void PlayClipWithFadeIn(AudioClip clip, float targetVolume)
    {
        if (_music == null || _music.Equals(null) || clip == null || clip.Equals(null)) return;
        try
        {
            AudioClip old = _music.clip;
            if (old != null && !old.Equals(null) && !ReferenceEquals(old, clip)
                && !ReferenceEquals(old, _bgmClip) && !AudioBundleLoader.IsManagedClip(old))
                Destroy(old);
            _music.clip = clip;
            _music.loop = true;
            targetVolume = Mathf.Clamp01(targetVolume);
            _music.volume = 0f;
            _music.Play();
            _musicFadeFrom = 0f;
            _musicFadeTo = targetVolume;
            _musicFadeElapsed = 0f;
            _musicFadingOut = false;
            _musicFading = MusicFadeSeconds > 0f;
            if (!_musicFading) _music.volume = targetVolume;
        }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] PlayClipWithFadeIn 异常: " + ex); }
    }

    private void TickMusicFade()
    {
        if (!_musicFading) return;
        try
        {
            if (_music == null || _music.Equals(null))
            {
                _musicFading = false;
                _musicFadingOut = false;
                _pendingMusicClip = null;
                return;
            }
            _musicFadeElapsed += Mathf.Max(0f, Time.unscaledDeltaTime);
            float k = MusicFadeSeconds <= 0f ? 1f : Mathf.Clamp01(_musicFadeElapsed / MusicFadeSeconds);
            _music.volume = Mathf.Lerp(_musicFadeFrom, _musicFadeTo, k);
            if (k < 1f) return;
            bool wasOut = _musicFadingOut;
            _musicFading = false;
            _musicFadingOut = false;
            if (!wasOut)
            {
                _music.volume = _musicFadeTo;
                return;
            }
            try { _music.Stop(); } catch { }
            _music.volume = 0f;
            AudioClip next = _pendingMusicClip;
            float nextVol = _pendingMusicVolume;
            _pendingMusicClip = null;
            _pendingMusicVolume = 0f;
            if (next != null && !next.Equals(null)) PlayClipWithFadeIn(next, nextVol);
        }
        catch (Exception ex)
        {
            _musicFading = false;
            _musicFadingOut = false;
            _pendingMusicClip = null;
            Plugin.LogError("[LanternVisit] TickMusicFade 异常: " + ex);
        }
    }

    private void LoadMusicAsync(string path, int volume)
    {
        int seq = _sessionSeq;
        int req = ++_musicReqSeq;
        try
        {
            // v1.5.0-bundle：主线程加载 AudioBundle，回调在主线程触发。
            AudioClipLoader.Begin(path, "[LanternVisit]", clip =>
            {
                if (clip == null || clip.Equals(null)) return;
                if (seq != _sessionSeq || req != _musicReqSeq || _activeRule == null || _music == null || _music.Equals(null))
                {
                    if (!AudioBundleLoader.IsManagedClip(clip)) Destroy(clip);
                    return;
                }
                PlayMusicWithFade(clip, Mathf.Clamp01(volume / 100f));
                Plugin.LogInfo("[LanternVisit] 节点音乐: " + System.IO.Path.GetFileName(path));
            });
        }
        catch (Exception ex) { Plugin.LogError("[LanternVisit] LoadMusicAsync 异常: " + ex); }
    }
}
