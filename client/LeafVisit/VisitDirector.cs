using System;
using System.Collections.Generic;
using EFT;
using EFT.Dialogs;
using EFT.Quests;
using ETraderType = EFT.Profile.ETraderType;
using EFT.Trading;
using EFT.UI;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Video;
using Object = UnityEngine.Object;

namespace LeafVisit;

// 访问阶段机：Idle → Entering → InDialog → Exiting → Idle，转换顺序确定、清理只跑一次。
public enum VisitPhase { Idle, Entering, InDialog, Exiting }

public class VisitDirector : MonoBehaviour
{
    public static VisitDirector Instance;
    public static VisitConfig Cfg;
    public static string PluginDir;

    private VisitPhase _phase = VisitPhase.Idle;
    // 当前激活访问的商人 id（Leaf），空=无。
    private string _activeTraderId = "";
    // 商人卡片流当前选中的商人（仅用于访问按钮识别；与"正在访问"分离，避免退出后陈旧状态劫持邀请）。
    private string _selectedTraderId = "";
    // 一次性入口意图：邀请点击 / 点击访问按钮后 20s 内有效，Show 激活时消费。
    private const float EntryIntentWindow = 20f;
    private float _inviteIntentUntil;
    private float _buttonIntentUntil;
    private string _lastInviteTraderId = "";
    private float _lastInviteAt = -999f;

    // 访问会话号：每轮进入/退出递增，异步回调据此判断是否属于本轮。
    private int _sessionSeq;

    // 媒体背景
    private GameObject _bgGo;
    private RawImage _raw;
    private VideoPlayer _vp;
    private MediaLoader _media;
    private bool _usesVideo;
    private bool _vpPlaying;           // isPrepared 达成后才真正 Play
    private Texture2D _imgTex;
    private RenderTexture _rt;
    private AudioSource _music;
    private int _musicReqSeq;      // v1.11.0：逐行音乐请求代数；StopMusic/新请求递增，过期异步回调直接丢弃
    // 统一音乐淡入/淡出：单 AudioSource，1 秒渐变；切歌 = 淡出 → 换 clip → 淡入
    private const float MusicFadeSeconds = 1.0f;
    private bool _musicFading;
    private bool _musicFadingOut;
    private float _musicFadeElapsed;
    private float _musicFadeFrom;
    private float _musicFadeTo;
    private AudioClip _pendingMusicClip;
    private float _pendingMusicVolume;
    private AudioSource _keeper;   // v1.5.1：常驻持有 BGM clip——节点音乐会把 BGM 顶出 _music.clip，
                                   // 场景 UnloadUnusedAssets 时 BGM 失去 native 引用被回收，导致每次访问
                                   // 都重新解码。keeper 挂在 DontDestroyOnLoad host 上永不释放 clip。
    private AudioClip _bgmClip;
    // v1.0.0：用"请求在途"标志替代旧的"一次性锁"。
    // 旧版 _bgmLoadTried 一旦置 true 永不复位，若首次加载因快速进出/解码失败/文件未就绪而没拿到
    // clip，整局游戏都不再尝试（重启才恢复）。现在 _bgmLoading 只在请求在途时为 true，请求结束
    // （成功/失败/异常/会话过期）一律复位，下次访问可重新加载；文件是否存在每次访问都重新探测。
    private bool _bgmLoading;
    private int _bgmLoadSeq = -1;
    private string _bgmPath;           // v1.2.0：缓存 clip 对应的文件全路径
    private DialogMediaRule _activeRule;
    private Texture2D _taskTex;
    private bool _videoPausedForTask;

    // 对话
    private ClientBackendDialogController _dialogCtrl;
    private System.Action<BaseTraderDialog> _dialogChangedHandler;
    private bool _dialogChangedSubscribed;

    // v1.1.0：对话内逐行切图（BaseTraderDialog.OnExecuteLine，每行执行时触发）
    private System.Action<BaseTraderDialogLine> _lineHandler;
    private BaseTraderDialog _lineDialog;
    private Texture2D _stepTex;

    // v1.9.0：缓存商人界面的 QuestController，按任务完成进度切阶段访问图（Leaf2/Leaf3）。
    private QuestController _questController;
    private const string StageQuest235Id = "65a00000000000000000f054"; // q235 海边的回响
    private const string StageQuest240Id = "65a00000000000000000f065"; // q240 新衣

    // 退出时序
    private float _phaseAt;            // 当前阶段开始的时间
    private bool _cleaned = true;
    private float _enterHold;          // Entering 阶段兜底秒数

    // LeafSelected：Leaf 正在访问中；LeafIsSelected：商人卡片流当前选中 Leaf（访问按钮用）。
    public bool LeafSelected => !string.IsNullOrEmpty(Cfg?.TraderId) && _activeTraderId == Cfg.TraderId;
    public bool LeafIsSelected => !string.IsNullOrEmpty(Cfg?.TraderId) && _selectedTraderId == Cfg.TraderId;
    private string AnyTraderActive => string.IsNullOrEmpty(_activeTraderId) ? "(无)" : _activeTraderId;

    // 默认媒体：Leaf 专属配置。
    private string DefaultBgmFile => string.IsNullOrEmpty(Cfg.BgmFile) ? null : Cfg.BgmFile;
    private string DefaultImageFile => string.IsNullOrEmpty(Cfg.ImageFile) ? null : Cfg.ImageFile;
    private string ActiveDisplayName => Cfg.DisplayName;
    private bool ActiveVisit => _phase == VisitPhase.Entering || _phase == VisitPhase.InDialog;

    public VisitDirector(IntPtr ptr) : base(ptr) { }
    public VisitDirector() { }

    private void Awake()
    {
        Instance = this;
        DontDestroyOnLoad(gameObject);
    }

    public void Boot()
    {
        _enterHold = (float)Math.Max(15.0, Cfg.ExitHoldSeconds + 8.0);
        DialogMediaRules.EnsureLoaded(PluginDir);
        Plugin.LogInfo("[LeafVisit] v1.3.0 初始化（Leaf 专属：借壳底座 + 确定性状态机 + 映射自愈 + BGM自愈 + 防串台 + 入口兜底）。"
            + "Leaf=" + Cfg.TraderId + "(壳type" + Cfg.ShellTraderType + ")。Lantern 由独立插件 LanternVisit 负责。");
    }

    // ============ 选中商人 / 借壳映射 ============

    public void SetTraderSelected(string traderId)
    {
        if (string.IsNullOrEmpty(traderId)) return;
        bool ours = traderId == Cfg.TraderId;
        if (ours != LeafIsSelected)
            Plugin.LogInfo("[LeafVisit] 选中商人=" + traderId + " → " + (ours ? traderId : "(非我方商人)"));
        _selectedTraderId = ours ? traderId : "";
        _inviteIntentUntil = 0f;
        _buttonIntentUntil = 0f;
        _lastInviteTraderId = "";
        if (ours)
        {
            EnsureMapping();
        }
        else
        {
            // 切到任何其他商人时，若上一轮访问背景/状态残留，立即确定性清掉。
            ForceCleanupIfDirty("切到其他商人(" + traderId + ")");
        }
    }

    // 邀请点击：只有 TraderId 指向 Leaf 的邀请才武装意图；点击其他邀请会作废可能残留的 Leaf 意图。
    public void OnInviteClicked(string traderId)
    {
        if (string.IsNullOrEmpty(traderId)) return;
        _lastInviteTraderId = traderId;
        _lastInviteAt = Time.unscaledTime;
        if (traderId == Cfg.TraderId)
        {
            _inviteIntentUntil = Time.unscaledTime + EntryIntentWindow;
            _buttonIntentUntil = 0f;
            Plugin.LogInfo("[LeafVisit] 邀请入口武装(TraderId=" + traderId + ")，等待对话链路（" + EntryIntentWindow + "s）");
        }
        else
        {
            if (_inviteIntentUntil > 0f)
                Plugin.LogInfo("[LeafVisit] 其他邀请点击(TraderId=" + traderId + ")，作废旧邀请意图");
            _inviteIntentUntil = 0f;
        }
    }

    // 点击访问按钮：仅当前卡片流选中的是 Leaf 才武装按钮意图；点其他商人的访问按钮时清掉残留。
    public void OnAccessButtonClicked()
    {
        if (LeafIsSelected)
        {
            _buttonIntentUntil = Time.unscaledTime + EntryIntentWindow;
            _inviteIntentUntil = 0f;
            _lastInviteTraderId = "";
            Plugin.LogInfo("[LeafVisit] 访问按钮入口武装(TraderId=" + Cfg.TraderId + ")");
        }
        else
        {
            _buttonIntentUntil = 0f;
        }
    }

    private bool RecentOtherInvite()
    {
        return !string.IsNullOrEmpty(_lastInviteTraderId)
            && _lastInviteTraderId != Cfg.TraderId
            && (Time.unscaledTime - _lastInviteAt) < 5f;
    }

    // 只要状态机非 Idle 或背景层还在，就强制清理并复位到 Idle。任何"非我方商人"路径都可安全调用。
    // 这是防止访问背景/音乐串到其他商人的确定性兜底。
    private void ForceCleanupIfDirty(string why)
    {
        bool dirty = _phase != VisitPhase.Idle
            || (_bgGo != null && !_bgGo.Equals(null))
            || _activeRule != null;
        if (dirty)
        {
            Plugin.LogInfo("[LeafVisit] 非我方路径清场(" + why + ")：phase=" + _phase + " bgGo=" + (_bgGo != null));
            try { StopMusicNow(); } catch { }
            _activeTraderId = "";
            CleanupNow();
        }
        VisitShared.VisitArbiter.Release("LeafVisit"); // v1.7.0：清场即让位（幂等；未持锁时无效果）
    }

    // 借壳映射：Leaf → ShellTraderType(Therapist=5)。
    // TraderIdToType 是游戏的静态字典，可能被游戏自身或其他插件在任意时刻
    // 整体重建（条目缺失后打开对话即抛 KeyNotFoundException）。所以不能
    // "成功一次就不再查"：每次事件读最新字典实例 → 校验 → 缺则回注，
    // 事件驱动、无轮询、可自愈。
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
            Plugin.LogError("[LeafVisit] 借壳映射注入异常(下次事件重试): " + ex);
        }
    }

    private static void EnsureOneMapping(Il2CppSystem.Collections.Generic.Dictionary<MongoID, ETraderType> dict, string traderId, int shellType)
    {
        var id = new MongoID(traderId);
        var st = (ETraderType)shellType;
        if (!dict.ContainsKey(id))
        {
            dict.Add(id, st);
            Plugin.LogInfo("[LeafVisit] 借壳映射注入/回注: " + traderId + " → " + st + "（TraderIdToType 总数=" + dict.Count + "）");
        }
        else if (dict[id] != st)
        {
            dict[id] = st;
            Plugin.LogInfo("[LeafVisit] 借壳映射被外部改写，已校正: " + traderId + " → " + st);
        }
    }

    // ============ 进入：NarrateController.Show ============

    public void OnNarrateStart(ETraderType vendor)
    {
        EnsureMapping();
        float now = Time.unscaledTime;
        bool byInvite = now < _inviteIntentUntil;
        bool byButton = now < _buttonIntentUntil;
        bool bySelect = _selectedTraderId == Cfg.TraderId && !RecentOtherInvite();
        if (Cfg.VerboseLog)
            Plugin.LogInfo($"[LeafVisit] NarrateController.Show vendor={vendor} phase={_phase} selected={_selectedTraderId} invite={byInvite} button={byButton}");

        // 只有壳类型是 Leaf 的新借壳（Therapist=5）才可能是 Leaf；其他壳/原版商人直接忽略并清残留。
        if (vendor != (ETraderType)Cfg.ShellTraderType)
        {
            ForceCleanupIfDirty("NarrateStart vendor=" + vendor + "(非 Leaf 壳)");
            return;
        }
        if (!(byInvite || byButton || bySelect))
        {
            ForceCleanupIfDirty("NarrateStart vendor=" + vendor + "(无 Leaf 入口意图)");
            return;
        }
        if (_phase == VisitPhase.Entering || _phase == VisitPhase.InDialog) return;
        if (_phase == VisitPhase.Exiting) CleanupNow(); // 快速重进：先清干净上一轮

        // 跨插件互斥保险：现在三家壳已拆开（Ragman/Therapist/Skier），仍保留锁防异常残留并存。
        if (!VisitShared.VisitArbiter.TryClaim("LeafVisit"))
        {
            Plugin.LogInfo("[LeafVisit] 访问锁被 " + VisitShared.VisitArbiter.CurrentOwner
                + " 持有 → 本次 Show 不激活（借壳=" + vendor + "）");
            ForceCleanupIfDirty("访问锁被他者持有");
            return;
        }

        _inviteIntentUntil = 0f;
        _buttonIntentUntil = 0f;
        _lastInviteTraderId = "";
        _activeTraderId = Cfg.TraderId;

        // 新一轮
        _sessionSeq++;
        _activeRule = null;
        _dialogChangedSubscribed = false;
        DialogMediaRules.EnsureLoaded(PluginDir);
        Plugin.LogInfo("[LeafVisit] ===== 开始 " + _activeTraderId + " 访问（借壳=" + vendor + "，对话数据=激活商人） =====");
        DeployBackground();
        StartBgm("进入访问");
        _phase = VisitPhase.Entering;
        _phaseAt = Time.unscaledTime;
    }

    public void OnDialogShown()
    {
        if (ActiveVisit && _phase == VisitPhase.Entering)
        {
            _phase = VisitPhase.InDialog;
            Plugin.LogInfo("[LeafVisit] 对话界面已显示，进入 InDialog");
        }
        if (_phase == VisitPhase.InDialog) StartBgm("对话界面已显示");
    }

    // 加载屏 Show：InDialog 期间再弹加载屏 = 离开 → 进入退出。
    public void OnLoadingScreenShow()
    {
        if (_phase == VisitPhase.InDialog)
        {
            Plugin.LogInfo("[LeafVisit] 检测到退出加载屏（对话中）");
            OnExit("退出加载屏");
        }
        // Entering 期间的加载屏属于正常进入流程，不动作。
    }

    // ============ traderId 权威路由（v1.0.0）：补激活 + 借壳改写 ============

    public void VerifyTraderId(ref MongoID id, string where)
    {
        try
        {
            string s = SafeId(id);

            if (s == Cfg.TraderId)
            {
                _inviteIntentUntil = 0f;
                _buttonIntentUntil = 0f;
                _lastInviteTraderId = "";
                // 确凿 Leaf 对话：激活状态必须与之一致。
                if (!(LeafSelected && ActiveVisit))
                {
                    Plugin.LogInfo("[LeafVisit] [" + where + "] 收到商人id=" + s + " 当前激活=" + AnyTraderActive + " → 激活/切换");
                    LateActivate(s, where);
                }
            }
            else if (s == Cfg.ShellTraderId &&
                (Time.unscaledTime < _inviteIntentUntil
                 || Time.unscaledTime < _buttonIntentUntil
                 || (_selectedTraderId == Cfg.TraderId && !RecentOtherInvite())
                 || !string.IsNullOrEmpty(_activeTraderId)
                 || ActiveVisit))
            {
                // 锁被其他访问插件持有时，不改写、清场让位。
                string lockHolder = VisitShared.VisitArbiter.HeldByOther("LeafVisit");
                if (lockHolder != null)
                {
                    Plugin.LogInfo("[LeafVisit] [" + where + "] 壳id泄漏但访问锁被 " + lockHolder + " 持有 → 不改写，清场让位");
                    ForceCleanupIfDirty("壳id属于他人对话(锁=" + lockHolder + ")");
                    return;
                }
                // Leaf 的壳（Therapist）id 泄漏：改写为 Leaf。
                string target = Cfg.TraderId;
                if (!(LeafSelected && ActiveVisit))
                    LateActivate(target, where + "(壳id)");
                id = new MongoID(target);
                _inviteIntentUntil = 0f;
                _buttonIntentUntil = 0f;
                _lastInviteTraderId = "";
                Plugin.LogInfo("[LeafVisit] [" + where + "] 借壳id泄漏=" + s + " → 改写为 " + target);
            }
            else if (!string.IsNullOrEmpty(s) && s != Cfg.ShellTraderId)
            {
                // v1.7.0：对话数据归属确凿是其他商人（Lantern/Aster 的自定义 id 或原版商人）。
                // traderId 是唯一权威归属信号——若自己仍处于访问状态（激活商人信号过时
                // 导致的误激活），立即清场让位，绝不与之并存。
                if (ActiveVisit || _phase != VisitPhase.Idle || (_bgGo != null && !_bgGo.Equals(null)))
                {
                    Plugin.LogInfo("[LeafVisit] [" + where + "] 对话数据归属其他商人 " + s + " → 清场让位");
                    ForceCleanupIfDirty("对话归属其他商人 " + s);
                }
                VisitShared.VisitArbiter.Release("LeafVisit");
            }
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LeafVisit] VerifyTraderId(" + where + ") 异常: " + ex);
        }
    }

    // 晚期补激活：在对话数据入口（traderId 已确定为我方商人）发现状态机没激活时，
    // 立即把背景/音乐/状态补齐。此时 3D 场景已在加载或已显示，全屏背景一旦部署即可盖住。
    private void LateActivate(string traderId, string where)
    {
        try
        {
            // v1.7.0：补激活同样必须先拿锁
            if (!VisitShared.VisitArbiter.TryClaim("LeafVisit"))
            {
                Plugin.LogInfo("[LeafVisit] [" + where + "] 访问锁被 " + VisitShared.VisitArbiter.CurrentOwner
                    + " 持有 → 放弃补激活");
                ForceCleanupIfDirty("补激活时锁被他者持有");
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
            Plugin.LogInfo("[LeafVisit] ===== 晚期补激活(" + where + ")：" + traderId + " 部署背景/BGM，进入 InDialog =====");
            DeployBackground();
            // 对话数据入口已触发，对话 UI 随即显示，直接进入 InDialog
            _phase = VisitPhase.InDialog;
            _phaseAt = Time.unscaledTime;
            _cleaned = false;
            StartBgm("补激活 " + where);
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LeafVisit] LateActivate 异常: " + ex);
        }
    }

    // 兼容保留：旧名转发到权威路由。
    public void MaybeRewriteTraderId(ref MongoID id, string where) => VerifyTraderId(ref id, where);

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
                Plugin.LogInfo("[LeafVisit] 已订阅 OnDialogChanged");
            }
            catch (Exception ex)
            {
                Plugin.LogError("[LeafVisit] 订阅 OnDialogChanged 失败: " + ex);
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
        catch (Exception ex) { Plugin.LogError("[LeafVisit] OnDialogChangedEvent 异常: " + ex); }
    }

    // 对话元素媒体规则查找（v1.3.0：无归属切换逻辑，Leaf 激活期间收到什么对话就查什么规则）。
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

    // ============ v1.1.0 对话内逐行切图 ============

    // 对话元素切换时管理逐行订阅：规则带 steps 才订阅 OnExecuteLine，否则解除旧订阅。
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
            Plugin.LogInfo("[LeafVisit] 已订阅逐行切图: dialog=" + SafeId(dialog.Id) + " steps=" + rule.Steps.Count);
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LeafVisit] 订阅 OnExecuteLine 失败: " + ex);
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
            // v1.11.0：规则里有 textEquals/textContains 锚点才取行文本，纯 lineId 规则零开销。
            string lineText = null;
            bool needText = false;
            try
            {
                foreach (var s in rule.Steps)
                    if (!string.IsNullOrEmpty(s.TextEquals) || !string.IsNullOrEmpty(s.TextContains)) { needText = true; break; }
            }
            catch { }
            if (needText) lineText = TryGetLineText(line, lineId);
            var step = rule.FindStep(lineId, lineText);
            if (step == null)
            {
                if (Cfg != null && Cfg.VerboseLog) Plugin.LogInfo("[LeafVisit] [逐行] 行=" + lineId);
                return;
            }
            if (!string.IsNullOrEmpty(step.TextEquals))
                Plugin.LogInfo("[LeafVisit] [逐行] textEquals 命中: \"" + step.TextEquals + "\" 行=" + lineId);
            else if (!string.IsNullOrEmpty(step.TextContains))
                Plugin.LogInfo("[LeafVisit] [逐行] textContains 命中: \"" + step.TextContains + "\" 行=" + lineId);
            // v1.11.0：keepImage / 省略 image 的步骤只处理音乐，不动当前背景图（避免“只停歌”被误当纯黑）
            if (!step.KeepImage && (step.HasImage || !string.IsNullOrEmpty(step.Image)))
                ApplyStepImage(step.Image, lineId);
            if (step.StopMusic) StopMusic();
            else if (!string.IsNullOrEmpty(step.Music)) ApplyStepMusic(step.Music, step.Volume);
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LeafVisit] OnLineExecuted 异常: " + ex);
        }
    }

    // v1.8.0：取当前行文本用于 textContains 匹配。DescriptionLocalized → GetLocalizedLineDescription() → dialog.Lines 同 id 行，全失败返回 null（仅 lineId 匹配）。
    private string TryGetLineText(BaseTraderDialogLine line, string lineId)
    {
        string t = TryLineTextOnce(line);
        if (!string.IsNullOrEmpty(t)) return t;
        try
        {
            if (_lineDialog != null && !_lineDialog.Equals(null) && _lineDialog.Lines != null)
            {
                foreach (var l in _lineDialog.Lines)
                {
                    if (l == null || l.Equals(null)) continue;
                    string id = null;
                    try { id = SafeId(l.Template.Id); } catch { }
                    if (id != lineId) continue;
                    t = TryLineTextOnce(l);
                    if (!string.IsNullOrEmpty(t)) return t;
                }
            }
        }
        catch { }
        return null;
    }

    private string TryLineTextOnce(BaseTraderDialogLine line)
    {
        try { var d = line.Template.DescriptionLocalized; if (!string.IsNullOrEmpty(d)) return d; } catch { }
        try { var d = line.Template.GetLocalizedLineDescription(); if (!string.IsNullOrEmpty(d)) return d; } catch { }
        return null;
    }

    // image 留空 = 纯黑铺满；否则从 media 目录同步加载图片。
    private void ApplyStepImage(string image, string lineId)
    {
        try
        {
            if (_raw == null || _raw.Equals(null)) return;
            if (_stepTex != null && !_stepTex.Equals(null)) { Destroy(_stepTex); _stepTex = null; }
            if (string.IsNullOrEmpty(image))
            {
                // 还原旧版 q235 机制：RawImage.texture=null 会回退到内置白贴图，再由 color=黑色 铺满整屏；
                // 不依赖 Texture2D.blackTexture，也不额外建 Image 遮挡层。
                _raw.texture = null;
                _raw.color = Color.black;
                Plugin.LogInfo("[LeafVisit] 逐行切图[纯黑] 行=" + lineId);
                return;
            }
            var tex = MediaLoader.LoadImageTexture(System.IO.Path.Combine(System.IO.Path.Combine(PluginDir, Cfg.MediaDir), image));
            if (tex == null || tex.Equals(null))
            {
                // 加载失败不能停留在上一张图（会造成“乱换/错图”错觉），退回纯黑并报错。
                _raw.texture = null;
                _raw.color = Color.black;
                Plugin.LogError("[LeafVisit] 逐行切图图片加载失败(已切纯黑): " + image + " 行=" + lineId);
                return;
            }
            _stepTex = tex;
            _raw.texture = tex;
            _raw.color = Color.white;
            Plugin.LogInfo("[LeafVisit] 逐行切图[" + image + "] 行=" + lineId);
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LeafVisit] ApplyStepImage 异常: " + ex);
        }
    }

    // v1.9.0：逐行音乐锚点命中时切歌（复用节点音乐异步管线；对话切走/访问结束由 RevertTaskMedia/StopMusic 还原）。
    private void ApplyStepMusic(string music, int volume)
    {
        try
        {
            string p = System.IO.Path.Combine(System.IO.Path.Combine(PluginDir, Cfg.MediaDir), music);
            string rp = AudioClipLoader.Resolve(p);
            if (rp != null) LoadMusicAsync(rp, volume);
            else Plugin.LogError("[LeafVisit] 逐行音乐对应的 AudioBundle 不存在(检查 media/leaf/bundles/manifest.json): " + p);
        }
        catch (Exception ex) { Plugin.LogError("[LeafVisit] ApplyStepMusic 异常: " + ex); }
    }

    private void UnsubscribeLineSteps()    {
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
        _activeTraderId = "";           // 退出即脱离当前商人；重新访问必然重新激活
        _inviteIntentUntil = 0f;
        _buttonIntentUntil = 0f;
        _lastInviteTraderId = "";
        VisitShared.VisitArbiter.Release("LeafVisit"); // v1.7.0：逻辑访问结束即释放锁，让位其他访问插件
        _phase = VisitPhase.Exiting;
        _phaseAt = Time.unscaledTime;
        _cleaned = false;
        Plugin.LogInfo("[LeafVisit] ===== 访问结束(" + why + ")，等待场景返回后清理 =====");
    }

    // 场景切回主菜单（LoadingScreenClose / ShowTradersScreen）→ 立即清理
    public void OnStableReturn(string why)
    {
        if (_phase == VisitPhase.Exiting)
        {
            Plugin.LogInfo("[LeafVisit] 场景返回信号(" + why + ")，清理背景");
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
            Plugin.LogInfo("[LeafVisit] 退出清理完成（背景/媒体已销毁）");
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LeafVisit] CleanupNow 异常: " + ex);
        }
        finally
        {
            _cleaned = true;
            _phase = VisitPhase.Idle;
            VisitShared.VisitArbiter.Release("LeafVisit"); // v1.7.0：兜底清场也释放（幂等）
        }
    }

    private void Update()
    {
        AudioClipLoader.Pump(); // v1.5.0：音频两层异步管线的每帧推进（主线程收割回调）
        TickMusicFade();
        if (_phase == VisitPhase.Exiting && !_cleaned
            && Time.unscaledTime - _phaseAt > Mathf.Max(10f, (float)Cfg.ExitHoldSeconds + 6f))
        {
            Plugin.LogInfo("[LeafVisit] Exiting 退出信号超时兜底，强制清理");
            CleanupNow();
        }
        else if (_phase == VisitPhase.Entering && !_cleaned
            && Time.unscaledTime - _phaseAt > _enterHold)
        {
            // 进入流程被游戏打断/取消：背景不能永远挂在界面上。
            Plugin.LogInfo("[LeafVisit] Entering 兜底超时(" + _enterHold + "s)，强制回 Idle");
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
        if (string.IsNullOrEmpty(_activeTraderId))
        {
            Plugin.LogInfo("[LeafVisit] [加载屏名] 跳过改写（无激活商人） 入参=" + (name ?? "<null>"));
            return;
        }
        // v1.7.0：锁被其他访问插件持有时绝不抢改名（三家共享同一加载屏入参）
        string lockHolder = VisitShared.VisitArbiter.HeldByOther("LeafVisit");
        if (lockHolder != null)
        {
            Plugin.LogInfo("[LeafVisit] [加载屏名] 跳过改写（访问锁被 " + lockHolder + " 持有） 入参=" + (name ?? "<null>"));
            return;
        }
        string want = ActiveDisplayName;
        if (name != want)
        {
            Plugin.LogInfo("[LeafVisit] [加载屏名] '" + name + "' → '" + want + "'（改写生效）");
            name = want;
        }
        else
        {
            Plugin.LogInfo("[LeafVisit] [加载屏名] 入参已是 '" + want + "'（无需改写）");
        }
    }

    // ============ 访问按钮可用性（非 Leaf 商人走游戏默认）============

    // v1.9.0：从商人界面缓存 QuestController（与 AsterVisit 同一反射路径）。
    public void CaptureQuestController(object screensGroup)
    {
        try
        {
            var captured = Traverse.Create(screensGroup).Property("QuestController").GetValue<QuestController>();
            if (captured == null || captured.Equals(null))
            {
                Plugin.LogInfo("[LeafVisit] QuestController 缓存: null");
                return;
            }
            bool changed = _questController == null || !ReferenceEquals(_questController, captured);
            _questController = captured;
            if (changed) Plugin.LogInfo("[LeafVisit] QuestController 缓存: 成功");
        }
        catch (Exception e)
        {
            Plugin.LogError("[LeafVisit] CaptureQuestController 异常: " + e);
        }
    }

    // v1.9.0：按任务完成进度选阶段主图：q240 完成 → Leaf3.png；否则 q235 完成 → Leaf2.png；默认 Leaf.png。
    // 状态枚举：4 = Success（客户端 EQuestStatus，直接按 int 比较避免依赖枚举成员名）。
    private string ResolveStageImage()
    {
        string fallback = DefaultImageFile;
        try
        {
            QuestController qc = _questController;
            if (qc == null || qc.Equals(null))
            {
                Plugin.LogInfo("[LeafVisit] 阶段图判定跳过: QuestController 未缓存 -> " + fallback);
                return fallback;
            }
            QuestBook book = qc.Quests;
            if (book == null)
            {
                Plugin.LogInfo("[LeafVisit] 阶段图判定跳过: QuestBook 为空 -> " + fallback);
                return fallback;
            }

            // QuestBook 继承 Diz.Binding.BindableList<Quest>，直接用 Count + 索引器遍历。
            // 不能用 IEnumerator<T> 反射：il2cpp 返回的接口代理(IEnumerator<T>+Il2CppProxy)把 MoveNext/Current
            // 放在接口默认实现里，类的 GetMethod/GetProperty 找不到，会静默拿不到枚举器而退回默认图。
            int count = book.Count;
            bool q235Done = false, q240Done = false;
            int leafVisited = 0;
            for (int i = 0; i < count; i++)
            {
                try
                {
                    Quest q = book[i];
                    if (q == null || ReferenceEquals(q, null)) continue;
                    QuestTemplate tpl = q.Template;
                    if (tpl == null || ReferenceEquals(tpl, null)) continue;
                    string id = tpl.Id.ToString();
                    int st = (int)q.QuestStatus;
                    if (id == StageQuest235Id || id == StageQuest240Id)
                    {
                        leafVisited++;
                        Plugin.LogInfo($"[LeafVisit] 阶段图判定: {id} status={st}");
                    }
                    if (id == StageQuest235Id && st == 4) q235Done = true;
                    if (id == StageQuest240Id && st == 4) q240Done = true;
                }
                catch { }
            }
            Plugin.LogInfo($"[LeafVisit] 阶段图判定完成: 任务总数={count} 命中 Leaf 任务={leafVisited} q235Done={q235Done} q240Done={q240Done} -> {(q240Done ? "Leaf3.png" : q235Done ? "Leaf2.png" : fallback)}");
            if (q240Done) return "Leaf3.png";
            if (q235Done) return "Leaf2.png";
        }
        catch (Exception ex) { Plugin.LogError("[LeafVisit] ResolveStageImage 异常: " + ex); }
        return fallback;
    }

    public void RefreshButtonStateForTrader(Trader trader)
    {
        try
        {
            if (trader == null || trader.Equals(null)) return;
            var info = trader.Info;
            bool available = info != null && !info.Equals(null) && info.DialogAvailable;
            foreach (var btn in FindObjectsOfType<DialogStartButton>())
            {
                if (btn == null || btn.Equals(null)) continue;
                var ui = btn._defaultUIButton;
                if (ui != null && !ui.Equals(null))
                    ((InteractableElement)ui).Interactable = available;
            }
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LeafVisit] RefreshButtonStateForTrader 异常: " + ex);
        }
    }

    // ============ 背景部署 / 销毁 ============

    private void DeployBackground()
    {
        try
        {
            _media = new MediaLoader(System.IO.Path.Combine(PluginDir, Cfg.MediaDir));
            _media.Scan();
            Plugin.LogInfo("[LeafVisit] 媒体扫描: 图片 " + _media.Images.Count + " 视频 " + _media.Videos.Count);

            _bgGo = new GameObject("LeafVisitBg");
            DontDestroyOnLoad(_bgGo);
            try { _bgGo.transform.SetParent(transform, false); } catch { }

            var canvas = _bgGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = -500;
            var scaler = _bgGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;

            var imgGo = new GameObject("LeafBgImage");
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
            // v1.9.0：阶段主图按任务完成进度选（q235→Leaf2，q240→Leaf3）；配置默认图作兜底。
            string defImg = ResolveStageImage();
            string mediaDir = System.IO.Path.Combine(PluginDir, Cfg.MediaDir);
            if (!string.IsNullOrEmpty(defImg))
            {
                _imgTex = MediaLoader.LoadImageTexture(System.IO.Path.Combine(mediaDir, defImg));
                if (_imgTex != null && !_imgTex.Equals(null))
                {
                    _raw.texture = _imgTex;
                    _raw.color = Color.white;
                    hasContent = true;
                    Plugin.LogInfo("[LeafVisit] 图片背景(配置指定): " + defImg);
                }
                else
                {
                    Plugin.LogError("[LeafVisit] 配置默认背景图加载失败(退回媒体目录扫描): " + defImg);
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
                Plugin.LogInfo("[LeafVisit] 视频背景: " + System.IO.Path.GetFileName(vpath));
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
                Plugin.LogInfo("[LeafVisit] 图片背景: " + System.IO.Path.GetFileName(ipath));
            }
            if (!hasContent) _raw.color = ParseColor();
        }
        catch (Exception ex)
        {
            Plugin.LogError("[LeafVisit] DeployBackground 异常: " + ex);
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
            Plugin.LogError("[LeafVisit] DestroyBackground 异常: " + ex);
        }
    }

    // ============ BGM / 节点音乐 ============

    private void StartBgm(string reason)
    {
        try
        {
            if (_music == null || _music.Equals(null) || _bgGo == null
                || _activeRule != null) return;

            // v1.3.0：Leaf 专属默认 BGM（Lantern 的默认曲在独立插件 LanternVisit 的 lanternvisit.json）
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
                Plugin.LogInfo("[LeafVisit] 缓存 BGM clip 已失效（被场景卸载回收），丢弃后重新加载");
                _bgmClip = null;
            }

            // clip 为空/失效或切换了文件：若上一次请求已结束（成功/失败/异常），允许重新发起。
            // 只有在途请求期间才跳过，避免重复发请求。
            if (_bgmLoading) return;
            _bgmClip = null;
            // v1.10.0-bundle：只走 AudioClip/AssetBundle（media/leaf/bundles + manifest.json 规则），不再运行时解码
            string rp = AudioClipLoader.Resolve(p);
            if (rp == null)
            {
                // 不锁死：玩家可能中途把 bundle/manifest 放进去，每次访问重新探测。
                Plugin.LogError("[LeafVisit] 默认 BGM 对应的 AudioBundle 不存在(检查 media/leaf/bundles/manifest.json；本次跳过，下次访问会再探测): " + p);
                return;
            }
            p = rp;
            _bgmLoading = true;
            _bgmLoadSeq = _sessionSeq;
            Plugin.LogInfo("[LeafVisit] 开始异步加载默认 BGM(AudioBundle): " + file);
            LoadBgmAsync(p);
        }
        catch (Exception ex) { Plugin.LogError("[LeafVisit] StartBgm 异常: " + ex); }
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
                Plugin.LogInfo("[LeafVisit] 默认 BGM 播放(" + reason + "): " + System.IO.Path.GetFileName(_bgmPath ?? "") + " 时长=" + _bgmClip.length.ToString("0.0") + "s 音量=" + Cfg.MusicVolume);
            else if (!playing)
                Plugin.LogInfo("[LeafVisit] 默认 BGM 恢复(" + reason + "): " + System.IO.Path.GetFileName(_bgmPath ?? "") + " 时长=" + _bgmClip.length.ToString("0.0") + "s");
        }
        catch (Exception ex) { Plugin.LogError("[LeafVisit] TryPlayBgm 异常: " + ex); }
    }

    private void LoadBgmAsync(string path)
    {
        _bgmLoadSeq = _sessionSeq;
        int seq = _bgmLoadSeq;
        try
        {
            // v1.10.0-bundle：主线程 AssetBundle.LoadFromFile 加载，Pump 下一帧回调。
            AudioClipLoader.Begin(path, "[LeafVisit]", clip =>
            {
                if (clip == null || clip.Equals(null))
                {
                    _bgmLoading = false;
                    _bgmClip = null;
                    return;
                }
                // BGM 是跨访问通用资源，无论会话是否过期都缓存，绝不丢已解码的 clip。
                _bgmClip = clip;
                _bgmPath = path;
                _bgmLoading = false;
                // 立刻绑定到常驻 AudioSource 并持有引用，避免 UnloadUnusedAssets 回收。
                TryBindBgmClip(clip);
                if (seq == _sessionSeq) TryPlayBgm("BGM加载完成");
            });
        }
        catch (Exception ex)
        {
            // 解码失败也要复位，否则 _bgmLoading 永久 true 再也无法加载
            _bgmLoading = false;
            Plugin.LogError("[LeafVisit] LoadBgmAsync 异常(已复位在途标志): " + ex);
        }
    }

    // 把加载好的 BGM clip 挂到常驻 keeper AudioSource（host 上，DontDestroyOnLoad）：
    // _music.clip 会被任务节点音乐临时顶掉，BGM 必须另有 native 引用锚，否则
    // 场景 UnloadUnusedAssets 会把它当无引用资源回收，下次访问被迫重新解码。
    private void TryBindBgmClip(AudioClip clip)
    {
        try
        {
            if (_keeper == null || _keeper.Equals(null)) return;
            if (_keeper.clip == null || _keeper.clip.Equals(null) || !ReferenceEquals(_keeper.clip, clip))
                _keeper.clip = clip;   // 一次解码终身复用；回收只发生在会话卸载（Unload 场景）
        }
        catch { }
    }

    // 缓存的 AudioClip 可能被场景 UnloadUnusedAssets 回收：托管包装仍非 null（Equals(null) 为 false），
    // 但 native 已释放，绑上去 Play 无声。这里创建的是 AudioClip.Create 回调喂 PCM 的 clip，
    // 其 loadState 不一定回读为 Loaded，故只做非空 + 时长判活（与 Aster 侧一致）。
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
                    Plugin.LogInfo("[LeafVisit] 节点媒体: 背景→" + rule.Image);
                }
            }
            StopMusic();
            if (!string.IsNullOrEmpty(rule.Music))
            {
                string p = System.IO.Path.Combine(System.IO.Path.Combine(PluginDir, Cfg.MediaDir), rule.Music);
                // v1.10.0-bundle：Resolve 只认 bundles/manifest.json 登记的 bundle
                string rp = AudioClipLoader.Resolve(p);
                if (rp != null) LoadMusicAsync(rp, rule.Volume);
                else Plugin.LogError("[LeafVisit] 节点音乐对应的 AudioBundle 不存在(检查 media/leaf/bundles/manifest.json): " + p);
            }
        }
        catch (Exception ex) { Plugin.LogError("[LeafVisit] ApplyTaskMedia 异常: " + ex); }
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
        catch (Exception ex) { Plugin.LogError("[LeafVisit] RevertTaskMedia 异常: " + ex); }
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
        // v1.11.0：递增代数，作废任何在途的异步加载回调，避免停歌后旧请求回调又把歌播起来。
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
            // 异曲在播：待播目标挂起，等淡出完成由 TickMusicFade 换 clip 淡入
            _pendingMusicClip = clip;
            _pendingMusicVolume = targetVolume;
            if (_musicFading && _musicFadingOut) return;
            _musicFadeFrom = Mathf.Clamp01(_music.volume);
            _musicFadeTo = 0f;
            _musicFadeElapsed = 0f;
            _musicFadingOut = true;
            _musicFading = true;
        }
        catch (Exception ex) { Plugin.LogError("[LeafVisit] PlayMusicWithFade 异常: " + ex); }
    }

    // 真正换 clip 并从 0 淡入到目标音量（调用前旧曲已停/本就没播）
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
        catch (Exception ex) { Plugin.LogError("[LeafVisit] PlayClipWithFadeIn 异常: " + ex); }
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
            Plugin.LogError("[LeafVisit] TickMusicFade 异常: " + ex);
        }
    }

    private void LoadMusicAsync(string path, int volume)
    {
        int seq = _sessionSeq;
        int req = ++_musicReqSeq;
        try
        {
            // v1.10.0-bundle：主线程加载 AudioBundle，回调在主线程触发。
            AudioClipLoader.Begin(path, "[LeafVisit]", clip =>
            {
                if (clip == null || clip.Equals(null)) return;
                // 会话已结束/已进入新访问、规则已还原/音乐源缺失、或请求已被更新的切歌/停歌作废则丢弃
                if (seq != _sessionSeq || req != _musicReqSeq || _activeRule == null || _music == null || _music.Equals(null))
                {
                    if (!AudioBundleLoader.IsManagedClip(clip)) Destroy(clip);
                    return;
                }
                PlayMusicWithFade(clip, Mathf.Clamp01(volume / 100f));
                Plugin.LogInfo("[LeafVisit] 节点音乐: " + System.IO.Path.GetFileName(path));
            });
        }
        catch (Exception ex) { Plugin.LogError("[LeafVisit] LoadMusicAsync 异常: " + ex); }
    }
}
