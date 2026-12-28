using System;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using EFT;
using EFT.InventoryLogic;
using EFT.Trading;
using EFT.UI;
using HarmonyLib;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LeafSupply;

/// <summary>
/// Leaf 寄卖「右键下架」（从 Aster v3.6.0 的 AsterSupply 迁移，只换标识）：
/// 补丁 ItemUiContext.GetItemContextInteractions 后补，往 ContextInteractions 的 _dynamicInteractions 塞一条
/// 「下架商品」DynamicContextInteraction；只有 Leaf 商人、物品 Id 以 65b 开头才加。
///
/// 后端链路：从启动命令行取 BackendUrl 与 -token=，线程池 POST {backend}/leaf-supply/remove/{entryId}，
/// header: Cookie: PHPSESSID=&lt;token&gt;；成功后回主线程 RefreshAssortment。
/// </summary>
[BepInPlugin("com.leaf.supply", "Leaf Supply", "1.0.1")]
public class LeafSupplyPlugin : BasePlugin
{
    public static BepInEx.Logging.ManualLogSource LogSrc;

    public LeafSupplyPlugin()
    {
        LogSrc = Log;
    }

    public override void Load()
    {
        var harmony = new Harmony("com.leaf.supply");
        int hooks = 0, missed = 0;

        void Patch(string label, MethodBase target, HarmonyMethod postfix)
        {
            if (target == null)
            {
                LogError("[LeafSupply] hook MISS: " + label);
                missed++;
                return;
            }
            try
            {
                harmony.Patch(target, postfix: postfix);
                hooks++;
                LogInfo("[LeafSupply] hook OK: " + label);
            }
            catch (Exception e)
            {
                missed++;
                LogError("[LeafSupply] hook FAIL: " + label + " -> " + e.Message);
            }
        }

        Patch("TraderDealScreen.Show", AccessTools.Method(typeof(TraderDealScreen), "Show"),
            new HarmonyMethod(typeof(LeafSupplyContextHook), nameof(LeafSupplyContextHook.ShowPostfix)));

        Patch("ItemUiContext.GetItemContextInteractions", AccessTools.Method(typeof(ItemUiContext), "GetItemContextInteractions"),
            new HarmonyMethod(typeof(LeafSupplyContextHook), nameof(LeafSupplyContextHook.ItemContextPostfix)));

        LogInfo("[LeafSupply] Leaf Supply v1.0.1 loaded, hooks=" + hooks + " missed=" + missed);
        var (url, token) = LeafSupplyRequester.ResolveBackend();
        LogInfo("[LeafSupply] backend=" + (url ?? "NULL") + " | token=" + (token != null ? "set(" + token.Length + ")" : "NULL"));
    }

    public static void LogInfo(string msg) => LogSrc?.LogInfo(msg);
    public static void LogError(string msg) => LogSrc?.LogError(msg);
}

public static class LeafSupplyContextHook
{
    public const string LeafTraderId = "65a0000000000000000000e9";
    private const string SupplyIdPrefix = "65b";
    private const string DynKey = "leaf_unshelf";

    private static Trader _currentTrader;

    public static void ShowPostfix(TraderDealScreen __instance, Trader trader)
    {
        _currentTrader = trader;
    }

    public static void ItemContextPostfix(ContextInteractions<EItemInfoButton> __result, ItemContext itemContext)
    {
        try
        {
            if (__result == null || itemContext == null)
            {
                return;
            }
            // 在主线程上下文里确保刷新宿主已建好（不能从后台线程建 GameObject）
            LeafSupplyDrainHost.Ensure();
            if (_currentTrader == null ||
                !string.Equals(_currentTrader.Id, LeafTraderId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Item item = itemContext.Item;
            if (item == null)
            {
                return;
            }

            string itemId = item.Id?.ToString() ?? "";
            if (!itemId.StartsWith(SupplyIdPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (__result._dynamicInteractions.ContainsKey(DynKey))
            {
                return;
            }

            string entryId = itemId;
            __result._dynamicInteractions[DynKey] = new DynamicContextInteraction(
                DynKey,
                "下架商品",
                (System.Action)delegate
                {
                    LeafSupplyPlugin.LogInfo("[LeafSupply] >>> 按钮被点击 -> " + entryId);
                    LeafSupplyRequester.SendRemove(entryId);
                },
                (Sprite)null,
                null,
                null);
            LeafSupplyPlugin.LogInfo("[LeafSupply] unshelf button attached -> " + entryId);
        }
        catch (Exception e)
        {
            LeafSupplyPlugin.LogError("[LeafSupply] item context postfix failed: " + e);
        }
    }

    public static void OnRemoveResult(string entryId, bool ok)
    {
        if (ok)
        {
            // 必须在 Unity 主线程刷新货架
            LeafSupplyMainThread.RunOnMain(() =>
            {
                try
                {
                    _currentTrader?.RefreshAssortment(true, true);
                    LeafSupplyPlugin.LogInfo("[LeafSupply] assortment refresh fired after " + entryId);
                }
                catch (Exception e)
                {
                    LeafSupplyPlugin.LogInfo("[LeafSupply] refresh failed: " + e.Message);
                }
            });
        }
        else
        {
            LeafSupplyPlugin.LogError("[LeafSupply] remove rejected: " + entryId);
        }
    }
}

public static class LeafSupplyRequester
{
    private static readonly HttpClient _http = new HttpClient(new HttpClientHandler
    {
        UseCookies = false,
        ServerCertificateCustomValidationCallback = (_, _, _, _) => true
    })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    public static (string url, string token) ResolveBackend()
    {
        string host = null, token = null;
        try
        {
            foreach (string arg in Environment.GetCommandLineArgs())
            {
                if (arg.Contains("BackendUrl"))
                {
                    string json = arg.Replace("-config=", string.Empty).Replace('\'', '"');
                    var cfg = JsonSerializer.Deserialize<LaunchConfig>(json);
                    host = cfg?.BackendUrl;
                }
                if (arg.StartsWith("-token=", StringComparison.Ordinal))
                {
                    token = arg.Substring("-token=".Length);
                }
            }
        }
        catch (Exception e)
        {
            LeafSupplyPlugin.LogError("[LeafSupply] ResolveBackend parse failed: " + e.Message);
        }
        return (host, token);
    }

    public static void SendRemove(string entryId)
    {
        Task.Run(async () =>
        {
            try
            {
                var (baseUrl, token) = ResolveBackend();
                LeafSupplyPlugin.LogInfo("[LeafSupply] POST remove " + entryId + " -> " + baseUrl + " | tokenLen=" + (token?.Length ?? 0));
                if (string.IsNullOrEmpty(baseUrl))
                {
                    LeafSupplyPlugin.LogError("[LeafSupply] 拿不到后端地址，放弃");
                    return;
                }

                string url = baseUrl.TrimEnd('/') + "/leaf-supply/remove/" + entryId;
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Add("Cookie", "PHPSESSID=" + (token ?? ""));
                req.Headers.Add("requestcompressed", "0");
                req.Headers.Add("responsecompressed", "0");
                req.Content = new ByteArrayContent(Array.Empty<byte>());

                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                LeafSupplyPlugin.LogInfo("[LeafSupply] " + url + " -> " + (int)resp.StatusCode + " | body=" + body);

                bool ok = resp.IsSuccessStatusCode && body != null && body.Contains("\"ok\":true");
                LeafSupplyContextHook.OnRemoveResult(entryId, ok);
            }
            catch (Exception e)
            {
                LeafSupplyPlugin.LogError("[LeafSupply] SendRemove http failed: " + e);
            }
        });
    }

    private class LaunchConfig
    {
        [JsonPropertyName("BackendUrl")]
        public string BackendUrl { get; set; }
    }
}

/// <summary>把回主线程的 action 排到一个常驻 MonoBehaviour 的 Update 里执行。</summary>
public static class LeafSupplyMainThread
{
    private static readonly ConcurrentQueue<Action> _queue = new ConcurrentQueue<Action>();

    public static void RunOnMain(Action a)
    {
        _queue.Enqueue(a);
    }

    public static void Drain()
    {
        while (_queue.TryDequeue(out var a))
        {
            try { a(); } catch (Exception e) { LeafSupplyPlugin.LogError("[LeafSupply] main action failed: " + e.Message); }
        }
    }
}

public class LeafSupplyDrainHost : MonoBehaviour
{
    public static void Ensure()
    {
        if (_go != null)
        {
            return;
        }
        ClassInjector.RegisterTypeInIl2Cpp<LeafSupplyDrainHost>();
        _go = new GameObject("LeafSupplyMain");
        Object.DontDestroyOnLoad(_go);
        _go.AddComponent<LeafSupplyDrainHost>();
        LeafSupplyPlugin.LogInfo("[LeafSupply] main-thread host created");
    }

    private static GameObject _go;

    private void Update()
    {
        LeafSupplyMainThread.Drain();
    }
}
