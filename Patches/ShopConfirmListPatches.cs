using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using UnityEngine;

namespace MerchantStacker.Patches;

/// <summary>
/// Show-confirm intercepts (separate class so a bad event patch can't disable these).
/// Open-qty via ActivateGameObject / CallMethodProper only — never patch GameObject.SetActive
/// (Harmony on every SetActive in the game hitchs the whole UI).
/// </summary>
[HarmonyPatch]
internal static class ShopConfirmShowPatches
{
    /// <summary>When true, PlayMaker must not re-activate Yes/No/Costs (qty owns the pad).</summary>
    internal static bool LockConfirmChrome;

    /// <summary>
    /// While building the qty HUD we briefly wake Yes/Pointer to clone a live mesh —
    /// hooks must not Suppress chrome mid-clone.
    /// </summary>
    internal static bool BuildingQtyHud;

    /// <summary>
    /// Block FSM ActivateGameObject for confirm chrome only while qty owns the pad.
    /// </summary>
    [HarmonyPrefix]
    [HarmonyPatch(typeof(ActivateGameObject), nameof(ActivateGameObject.OnEnter))]
    private static bool ActivateGameObjectPrefix(ActivateGameObject __instance)
    {
        if (!LockConfirmChrome || BuildingQtyHud
            || __instance.activate == null || !__instance.activate.Value)
        {
            return true;
        }

        try
        {
            GameObject? go = __instance.Fsm?.GetOwnerDefaultTarget(__instance.gameObject);
            if (go != null && IsConfirmChromeName(go.name))
            {
                return false;
            }
        }
        catch
        {
            // fall through
        }

        return true;
    }

    private static bool IsConfirmChromeName(string n) =>
        n == "UI List" || n == "Yes" || n == "No" || n == "Confirm msg" || n == "Costs"
        || n == "Thankyou" || n == "Money" || n == "Item cost" || n == "Geo Sprite";

    [HarmonyPostfix]
    [HarmonyPatch(typeof(ActivateGameObject), nameof(ActivateGameObject.OnEnter))]
    private static void ActivateGameObjectPostfix(ActivateGameObject __instance)
    {
        try
        {
            if (BuildingQtyHud || LockConfirmChrome
                || __instance.activate == null || !__instance.activate.Value || __instance.Fsm == null)
            {
                return;
            }

            GameObject? go = __instance.Fsm.GetOwnerDefaultTarget(__instance.gameObject);
            if (go == null)
            {
                return;
            }

            GameObject? confirmGroup = ShopConfirmListPatches.FindConfirmGroupObjectPublic(go);
            if (confirmGroup == null)
            {
                return;
            }

            // Map-only shops (Shakra): never RestoreConfirmChrome — that woke her UI early.
            if (!ShopConfirmListPatches.IsStackableMerchantConfirmPublic(confirmGroup))
            {
                return;
            }

            if (QuantityPicker.Instance != null && QuantityPicker.Instance.IsOpen)
            {
                return;
            }

            bool opened = ShopConfirmListPatches.TryOpenQtyForConfirmGroupPublic(
                confirmGroup, reason: "ActivateGameObject");
            if (opened && QuantityPicker.Instance != null && QuantityPicker.Instance.IsOpen)
            {
                ShopConfirmListPatches.SuppressConfirmChromePublic(confirmGroup.transform);
            }
            else
            {
                ShopConfirmListPatches.RestoreConfirmChromePublic();
            }
        }
        catch (Exception ex)
        {
            MerchantStackerPlugin.Log.LogWarning($"ActivateGameObject hook: {ex.Message}");
        }
    }

    /// <summary>Block CallMethodProper SetActive(true) on Yes/No while qty is taking over (same as ActivateGameObject).</summary>
    [HarmonyPrefix]
    [HarmonyPatch(typeof(CallMethodProper), nameof(CallMethodProper.OnEnter))]
    private static bool CallMethodProperPrefix(CallMethodProper __instance)
    {
        if (!LockConfirmChrome || BuildingQtyHud
            || __instance.methodName == null
            || !string.Equals(__instance.methodName.Value, "SetActive", StringComparison.Ordinal))
        {
            return true;
        }

        try
        {
            GameObject? go = __instance.Fsm?.GetOwnerDefaultTarget(__instance.gameObject);
            if (go != null && IsConfirmChromeName(go.name))
            {
                return false;
            }
        }
        catch
        {
            // fall through
        }

        return true;
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(CallMethodProper), nameof(CallMethodProper.OnEnter))]
    private static void CallMethodProperPostfix(CallMethodProper __instance)
    {
        try
        {
            if (__instance.methodName == null || __instance.Fsm == null)
            {
                return;
            }

            if (BuildingQtyHud || LockConfirmChrome)
            {
                return;
            }

            if (!string.Equals(__instance.methodName.Value, "SetActive", StringComparison.Ordinal))
            {
                return;
            }

            GameObject? go = __instance.Fsm.GetOwnerDefaultTarget(__instance.gameObject);
            if (go == null)
            {
                return;
            }

            GameObject? confirmGroup = ShopConfirmListPatches.FindConfirmGroupObjectPublic(go);
            if (confirmGroup == null
                || !ShopConfirmListPatches.IsStackableMerchantConfirmPublic(confirmGroup))
            {
                return;
            }

            ShopConfirmListPatches.TryOpenQtyForConfirmGroupPublic(
                confirmGroup, reason: "CallMethodProper.SetActive");
        }
        catch (Exception ex)
        {
            MerchantStackerPlugin.Log.LogWarning($"CallMethodProper hook: {ex.Message}");
        }
    }
}

/// <summary>
/// Replace the shop's vanilla Yes/No "Purchase item?" confirm with qty UI for bulk items.
/// </summary>
[HarmonyPatch]
internal static class ShopConfirmListPatches
{
    private static bool _pendingQtyOpen;
    /// <summary>Bulk row remembered at UI CONFIRM — used when SetActive(Confirm) runs before FSM vars update.</summary>
    private static ShopItemStats? _armedBulkStats;

    /// <summary>Confirm chrome MS switched off, so restore can never activate anything else.</summary>
    private static readonly HashSet<GameObject> HiddenChrome = new HashSet<GameObject>();

    /// <summary>Consecutive idle frames where Yes/No stayed hidden but no qty opened.</summary>
    private static int _blankConfirmFrames;

    /// <summary>Idle frames to tolerate before the watchdog restores vanilla Yes/No.</summary>
    private const int BlankConfirmRestoreFrames = 20;

    /// <summary>Ignore UI CONFIRM until this unscaled time (avoids ResetShopWindow phantom arms).</summary>
    private static float _ignoreUiConfirmUntil;

    /// <summary>Active UI CONFIRM.wait coroutine — restarted on each fresh arm.</summary>
    private static Coroutine? _confirmWaitCo;

    /// <summary>
    /// Safety net: only when WE hid chrome (HiddenChrome) and qty never opened.
    /// Do not scan resting confirm trees — Frey's Item Confirm Group often exists with Yes/No
    /// off on the item list; treating that as "blank" fought PreHide and softlocked re-entry.
    /// </summary>
    internal static void PumpBlankConfirmWatchdog()
    {
        // Any of these means the hidden chrome is expected (qty owns the pad, a buy is settling,
        // or an open is still in flight) — never fight those transitions.
        bool busy = _pendingQtyOpen
            || (QuantityPicker.Instance != null && QuantityPicker.Instance.IsOpen)
            || PurchaseBatcher.IsBatching
            || PurchaseBatcher.BlockShopPurchases
            || PurchaseBatcher.ExpectingFsmPurchase;
        if (busy || HiddenChrome.Count == 0)
        {
            _blankConfirmFrames = 0;
            return;
        }

        if (++_blankConfirmFrames < BlankConfirmRestoreFrames)
        {
            return;
        }

        _blankConfirmFrames = 0;
        MerchantStackerPlugin.Log.LogWarning(
            "Blank confirm watchdog → restoring vanilla Yes/No (qty never opened)");
        RestoreConfirmChrome();
        ForceEnableConfirmYesNo();
        ClearPendingQtyOpen();
    }

    /// <summary>
    /// Call after our ResetShopWindow so FSM echo UI CONFIRMs do not start a dead wait.
    /// Default 0.75s: long enough for rebuild echoes, short enough that a real re-confirm works.
    /// </summary>
    internal static void BeginUiConfirmGrace(float seconds = 0.75f)
    {
        _ignoreUiConfirmUntil = Time.unscaledTime + Math.Max(0.05f, seconds);
        StopConfirmWaitCoroutine();
        _pendingQtyOpen = false;
        _armedBulkStats = null;
        _blankConfirmFrames = 0;
    }

    /// <summary>
    /// True when Yes/No (or Confirm UI List) is actually showing; not Frey's resting Item Confirm Group which can stay activeInHierarchy on the item list.
    /// </summary>
    private static bool HasLiveConfirmChrome()
    {
        foreach (Transform group in FindActiveConfirmGroups())
        {
            if (group == null)
            {
                continue;
            }

            foreach (Transform t in group.GetComponentsInChildren<Transform>(true))
            {
                if (t == null || !t.gameObject.activeInHierarchy)
                {
                    continue;
                }

                string n = t.name;
                if (n == "Yes" || n == "No")
                {
                    return true;
                }

                if (n == "UI List" && t.parent != null && t.parent.name == "Confirm")
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Re-enable Yes/No/UI List under confirm groups by name (incl. inactive parents).</summary>
    private static void ForceEnableConfirmYesNo()
    {
        foreach (ShopMenuStock stock in UnityEngine.Object.FindObjectsByType<ShopMenuStock>(
                     FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (stock == null || !Eligibility.StockHasStackableOffers(stock))
            {
                continue;
            }

            foreach (Transform t in stock.transform.root.GetComponentsInChildren<Transform>(true))
            {
                if (t == null || t.name != "Item Confirm Group")
                {
                    continue;
                }

                ForceEnableConfirmChildren(t);
            }
        }
    }

    private static void ForceEnableConfirmChildren(Transform confirmGroup)
    {
        foreach (Transform t in confirmGroup.GetComponentsInChildren<Transform>(true))
        {
            if (t == null)
            {
                continue;
            }

            string n = t.name;
            bool confirmUiList = n == "UI List" && t.parent != null && t.parent.name == "Confirm";
            if (!confirmUiList && n != "Yes" && n != "No" && n != "Confirm msg" && n != "Costs")
            {
                continue;
            }

            if ((n == "Yes" || n == "No") && !IsUnderShopConfirmTransform(t))
            {
                continue;
            }

            if (!t.gameObject.activeSelf)
            {
                t.gameObject.SetActive(true);
            }
        }
    }

    private static void StopConfirmWaitCoroutine()
    {
        if (_confirmWaitCo != null && QuantityPicker.Instance != null)
        {
            try
            {
                QuantityPicker.Instance.StopCoroutine(_confirmWaitCo);
            }
            catch
            {
                // ignored
            }
        }

        _confirmWaitCo = null;
    }

    internal static void ClearPendingQtyOpen()
    {
        StopConfirmWaitCoroutine();
        _pendingQtyOpen = false;
        _armedBulkStats = null;
    }

    /// <summary>
    /// Full qty/confirm flag reset for every open and every back-out.
    /// Incomplete cancel left HiddenChrome / LockConfirmChrome / pending-wait armed and softlocked the next stackable re-entry or a non-stackable confirm (issue #8 class).
    /// </summary>
    /// <param name="clearChromeLock">
    /// False while opening qty after we already locked Yes/No (BeginSession must not unlock mid-open or vanilla flashes for a frame).
    /// </param>
    internal static void ResetQtySessionFlags(bool restoreChrome = true, bool clearChromeLock = true)
    {
        _blankConfirmFrames = 0;
        ClearPendingQtyOpen();
        if (clearChromeLock)
        {
            ShopConfirmShowPatches.LockConfirmChrome = false;
        }

        ShopConfirmShowPatches.BuildingQtyHud = false;
        if (restoreChrome)
        {
            RestoreConfirmChrome();
            ForceEnableConfirmYesNo();
        }
        else
        {
            HiddenChrome.Clear();
        }
    }

    internal static bool CanInterceptConfirmInputPublic() => CanInterceptConfirmInput();

    internal static GameObject? FindConfirmGroupObjectPublic(GameObject go) => FindConfirmGroupObject(go);

    internal static bool TryOpenQtyForConfirmGroupPublic(GameObject confirmGroup, string reason) =>
        TryOpenQtyForConfirmGroup(confirmGroup, reason);

    internal static void SuppressConfirmChromePublic(Transform root) => PreHideConfirmChrome(root);

    internal static void RestoreConfirmChromePublic() => RestoreConfirmChrome();

    /// <summary>Cancel/fail path: re-enable Yes/No by name under live confirm (HiddenChrome may be stale).</summary>
    internal static void ForceEnableConfirmYesNoPublic() => ForceEnableConfirmYesNo();

    internal static bool IsUnderShopConfirmPublic(Transform? t) => IsUnderShopConfirmTransform(t);

    /// <summary>Confirm UI under a merchant that sells infinite stackables (not Shakra maps).</summary>
    internal static bool IsStackableMerchantConfirmPublic(GameObject confirmGroup)
    {
        var stock = confirmGroup.GetComponentInParent<ShopMenuStock>(true);
        return Eligibility.StockHasStackableOffers(stock);
    }

    [HarmonyPrefix]
    [HarmonyPatch(
        typeof(FSMUtility),
        nameof(FSMUtility.SendEventToGameObject),
        new[] { typeof(GameObject), typeof(string), typeof(bool) })]
    private static bool SendEventToGameObjectPrefix(GameObject go, string eventName)
    {
        // Hot path — most events are unrelated; never call HandleConfirmEvent blindly.
        if (!IsShopConfirmRelevantEvent(eventName))
        {
            return true;
        }

        return HandleConfirmEvent(go, eventName);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(PlayMakerFSM), nameof(PlayMakerFSM.SendEvent), typeof(string))]
    private static void PlayMakerSendEventPrefix(PlayMakerFSM __instance, string eventName)
    {
        if (!IsShopConfirmRelevantEvent(eventName))
        {
            return;
        }

        HandleConfirmEvent(__instance != null ? __instance.gameObject : null, eventName);
    }

    /// <summary>
    /// Shop idle/Yes use ListenForMenuActions → Fsm.Event → ProcessEvent.
    /// Do not also patch Fsm.Event(string) — wrong param names abort the whole class.
    /// </summary>
    [HarmonyPrefix]
    [HarmonyPatch(typeof(Fsm), nameof(Fsm.ProcessEvent), typeof(FsmEvent), typeof(FsmEventData))]
    private static bool FsmProcessEventPrefix(Fsm __instance, FsmEvent fsmEvent)
    {
        if (fsmEvent == null || string.IsNullOrEmpty(fsmEvent.Name))
        {
            return true;
        }

        string eventName = fsmEvent.Name;
        bool qtyOpen = QuantityPicker.Instance != null && QuantityPicker.Instance.IsOpen;

        // Cheap name filter before any GameObject / component walks.
        if (qtyOpen)
        {
            if (!IsConfirmNavOrSubmitEvent(eventName))
            {
                return true;
            }
        }
        else if (eventName != "UI CONFIRM" && eventName != "TO CONFIRM" && eventName != "UI SELECTION MADE")
        {
            return true;
        }

        GameObject? ownerGo = null;
        try
        {
            ownerGo = __instance.GameObject;
        }
        catch
        {
            return true;
        }

        if (ownerGo == null || !IsShopFsmOwner(ownerGo))
        {
            return true;
        }

        // Qty owns the pad — swallow confirm-list navigation / submit so Yes/No can't move.
        if (qtyOpen && IsConfirmNavOrSubmitEvent(eventName))
        {
            return false;
        }

        return HandleConfirmEvent(ownerGo, eventName);
    }

    private static bool IsShopConfirmRelevantEvent(string? eventName)
    {
        if (string.IsNullOrEmpty(eventName))
        {
            return false;
        }

        return eventName == "UI CONFIRM"
            || eventName == "TO CONFIRM"
            || eventName == "UI SELECTION MADE"
            || eventName == "RESET SHOP WINDOW"
            || eventName == "RESET SHOP";
    }

    private static bool IsConfirmNavOrSubmitEvent(string eventName)
    {
        return eventName == "UI CONFIRM"
            || eventName == "TO CONFIRM"
            || eventName == "UI SELECTION MADE"
            || eventName == "UI CANCEL"
            || eventName == "CANCEL"
            || eventName == "UI UP"
            || eventName == "UI DOWN"
            || eventName == "UI LEFT"
            || eventName == "UI RIGHT"
            || eventName == "UP"
            || eventName == "DOWN"
            || eventName == "LEFT"
            || eventName == "RIGHT"
            || eventName == "UI MOVE VERTICAL"
            || eventName == "UI MOVE HORIZONTAL";
    }

    /// <summary>
    /// Confirm Yes/No list reads left-stick in its own Update — mute it while qty is open.
    /// Do not SetActive here (FSM fight → hitch); list is already hidden at qty open.
    /// </summary>
    [HarmonyPrefix]
    [HarmonyPatch(typeof(UISelectionList), "Update")]
    private static bool ConfirmListUpdatePrefix(UISelectionList __instance)
    {
        if (QuantityPicker.Instance == null || !QuantityPicker.Instance.IsOpen)
        {
            return true;
        }

        // Name-only check — avoid parent walks every frame on every list in the game.
        Transform? p = __instance.transform.parent;
        if (p == null || p.name != "Confirm")
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Block vanilla Yes on the confirm list — open qty instead (safety net if A uses Submit).
    /// </summary>
    [HarmonyPrefix]
    [HarmonyPatch(typeof(UISelectionListItem), nameof(UISelectionListItem.Submit))]
    private static bool ConfirmYesSubmitPrefix(UISelectionListItem __instance)
    {
        if (QuantityPicker.Instance != null && QuantityPicker.Instance.IsOpen
            && IsShopConfirmYes(__instance))
        {
            return false;
        }

        if (!CanInterceptConfirmInput())
        {
            return true;
        }

        if (!IsShopConfirmYes(__instance))
        {
            return true;
        }

        ShopItemStats? stats = ResolveBulkStatsNear(null)
            ?? ResolveBulkStatsNear(__instance.gameObject);
        if (stats == null || stats.Item == null)
        {
            return true;
        }

        if (QuantityPicker.Instance!.IsOpen)
        {
            return false;
        }

        MerchantStackerPlugin.Log.LogInfo(
            $"Confirm Yes Submit → qty: {stats.Item.DisplayName}");
        OpenQtyForStats(stats, reason: "YesSubmit");
        return false;
    }

    /// <summary>
    /// Confirm Yes/No list becoming active — secondary steal if ActivateGameObject missed.
    /// </summary>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(UISelectionList), nameof(UISelectionList.SetActive))]
    private static void ConfirmListSetActivePostfix(UISelectionList __instance, bool value)
    {
        if (!value || !CanInterceptConfirmInput() || QuantityPicker.Instance!.IsOpen)
        {
            return;
        }

        if (!IsUnderShopConfirmList(__instance))
        {
            return;
        }

        ShopMenuStock? stock = __instance.GetComponentInParent<ShopMenuStock>(true);
        if (stock != null && !IsLiveOpenShopStock(stock))
        {
            // Confirm chrome under a dormant NPC shop (e.g. Shakra in-room prefab) — ignore.
            return;
        }

        stock ??= FindActiveShopStock();
        ShopItemStats? stats = ResolveStatsFromStock(stock)
            ?? ResolveBulkStatsNear(__instance.gameObject);

        if (stats == null || stats.Item == null || !Eligibility.ShouldOfferBulkQty(stats.Item))
        {
            return;
        }

        MerchantStackerPlugin.Log.LogInfo(
            $"Confirm UI List SetActive → open qty: {stats.Item.DisplayName}");
        if (OpenQtyForStats(stats, reason: "SetActive(UI List)", stockHint: stock)
            && QuantityPicker.Instance != null
            && QuantityPicker.Instance.IsOpen)
        {
            __instance.gameObject.SetActive(false);
            PreHideConfirmChrome(__instance.transform.root);
        }
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(ShopMenuStock), "BuildItemList")]
    private static void BuildItemListPostfix(ShopMenuStock __instance)
    {
        // Only merchants with infinite stackables (rosary strings, shard pouches, etc.).
        // Never touch map-only shops — RestoreConfirmChrome woke Shakra before dialogue.
        if (!Eligibility.StockHasStackableOffers(__instance))
        {
            return;
        }

        if (!IsLiveOpenShopStock(__instance))
        {
            return;
        }

        // ResetShopWindow rebuilds the list — clear post-buy block so qty can open again.
        PurchaseBatcher.EndShopPurchaseBlock();
        ClearPendingQtyOpen();
        RestoreConfirmChrome();

        MerchantStackerPlugin.Log.LogInfo(
            $"Shop stock built (stackable): '{__instance.name}' items={DescribeStock(__instance)}");
    }

    /// <summary>Item names for logs — identifies which merchant MS engaged.</summary>
    private static string DescribeStock(ShopMenuStock stock)
    {
        var names = new List<string>();
        int count = stock.GetItemCount();
        for (int i = 0; i < count; i++)
        {
            names.Add(stock.GetName(i));
        }

        return string.Join(", ", names);
    }

    /// <returns>False to suppress the FSM event.</returns>
    private static bool HandleConfirmEvent(GameObject? go, string? eventName)
    {
        if (string.IsNullOrEmpty(eventName))
        {
            return true;
        }

        if (eventName == "RESET SHOP WINDOW" || eventName == "RESET SHOP")
        {
            PurchaseBatcher.EndShopPurchaseBlock();
            ClearPendingQtyOpen();
            ShopSelectionCache.Clear();
        }

        if (!CanInterceptConfirmInput())
        {
            // Still block confirm spam while qty owns the pad.
            if (QuantityPicker.Instance != null && QuantityPicker.Instance.IsOpen
                && (eventName == "UI CONFIRM" || eventName == "TO CONFIRM"
                    || eventName == "UI SELECTION MADE"))
            {
                return false;
            }

            return true;
        }

        ShopItemStats? stats = ResolveBulkStatsNear(go) ?? ResolveBulkStatsNear(null);

        // Yes/No while confirm is up — never let bulk Yes purchase; open qty instead.
        if (eventName == "UI SELECTION MADE")
        {
            if (QuantityPicker.Instance != null && QuantityPicker.Instance.IsOpen)
            {
                return false;
            }

            if (stats != null && stats.Item != null
                && Eligibility.ShouldOfferBulkQty(stats.Item)
                && HasActiveConfirmGroup())
            {
                MerchantStackerPlugin.Log.LogInfo(
                    $"UI SELECTION MADE → qty (block Yes): {stats.Item.DisplayName}");
                OpenQtyForStats(stats, reason: "UI SELECTION MADE");
                return false;
            }

            return true;
        }

        if (eventName != "TO CONFIRM" && eventName != "UI CONFIRM")
        {
            return true;
        }

        // UI CONFIRM is before Can Buy — never open or PreHide here.
        // Arm + poll for confirm chrome: Frey's shop (and others) activate Confirm via
        // GameObject.SetActive, which we do not Harmony-patch (global hitch). Without this
        // wait, qty only opened on UI SELECTION MADE after the player pressed vanilla Yes.
        if (eventName == "UI CONFIRM")
        {
            // ResetShopWindow echoes UI CONFIRM on the item list. Frey often keeps Item Confirm Group activeInHierarchy there; require live Yes/No before treating as real confirm.
            if (Time.unscaledTime < _ignoreUiConfirmUntil && !HasLiveConfirmChrome())
            {
                MerchantStackerPlugin.Log.LogInfo(
                    "Fsm 'UI CONFIRM' swallowed (post-cancel/reset grace, no live Yes/No)");
                return true;
            }

            ShopItemStats? current = ResolveCurrentShopStats(go);
            if (current?.Item != null && Eligibility.ShouldOfferBulkQty(current.Item))
            {
                ShopSelectionCache.Remember(current);
                _armedBulkStats = current;
                MerchantStackerPlugin.Log.LogInfo(
                    $"Fsm 'UI CONFIRM' → armed qty for {current.Item.DisplayName}");
                // Yes/No already showing; lock + PreHide then open (avoid vanilla flash).
                if (HasLiveConfirmChrome())
                {
                    ShopConfirmShowPatches.LockConfirmChrome = true;
                    foreach (Transform g in FindActiveConfirmGroups())
                    {
                        PreHideConfirmChrome(g);
                        break;
                    }

                    OpenQtyForStats(current, reason: "UI CONFIRM.immediate");
                }
                else
                {
                    // Normal path: wait until confirm group is up, then PreHide once and open qty.
                    ScheduleOpenWhenConfirmShows(current);
                }
            }
            else
            {
                _armedBulkStats = null;
                StopConfirmWaitCoroutine();
                _pendingQtyOpen = false;
            }

            return true;
        }

        // Sub-item path → confirm (after can-buy checks in that flow).
        if (eventName == "TO CONFIRM" && stats != null && stats.Item != null
            && Eligibility.ShouldOfferBulkQty(stats.Item))
        {
            _armedBulkStats = stats;
            MerchantStackerPlugin.Log.LogInfo(
                $"Fsm '{eventName}' → arm qty for {stats.Item.DisplayName}");
            OpenQtyForStats(stats, reason: eventName!);
        }

        return true;
    }

    private static bool TryOpenQtyForConfirmGroup(GameObject confirmGroup, string reason)
    {
        if (!CanInterceptConfirmInput() || QuantityPicker.Instance == null || QuantityPicker.Instance.IsOpen)
        {
            return QuantityPicker.Instance != null && QuantityPicker.Instance.IsOpen;
        }

        ShopMenuStock? stock = confirmGroup.GetComponentInParent<ShopMenuStock>(true);
        if (stock != null && !IsLiveOpenShopStock(stock))
        {
            return false;
        }

        stock ??= FindActiveShopStock();
        // Live selection, then row armed at UI CONFIRM (not an unrelated stale cache).
        ShopItemStats? current = ResolveCurrentShopStats(confirmGroup)
            ?? ResolveStatsFromStock(stock)
            ?? _armedBulkStats;

        if (current?.Item != null)
        {
            ShopSelectionCache.Remember(current);
        }

        if (current == null || current.Item == null)
        {
            // Selection not readable this frame — retry if UI CONFIRM armed a bulk row.
            if (!_pendingQtyOpen && _armedBulkStats != null && QuantityPicker.Instance != null)
            {
                _pendingQtyOpen = true;
                QuantityPicker.Instance.StartCoroutine(
                    RetryOpenFromConfirmGroup(confirmGroup, stock));
            }

            return false;
        }

        if (!Eligibility.ShouldOfferBulkQty(current.Item))
        {
            _pendingQtyOpen = false;
            _armedBulkStats = null;
            return false;
        }

        // FSM already reached Confirm (Can Buy passed) — do not re-check CanBuy here.

        MerchantStackerPlugin.Log.LogInfo(
            $"{reason} → open qty: {current.Item.DisplayName}");
        bool opened = OpenQtyForStats(current, reason: reason, stockHint: stock);
        if (opened)
        {
            _armedBulkStats = null;
        }

        return opened;
    }

    /// <summary>
    /// ActivateGameObject often targets Confirm / UI List — walk children and parents for the group.
    /// </summary>
    private static GameObject? FindConfirmGroupObject(GameObject go)
    {
        if (go == null)
        {
            return null;
        }

        if (go.name == "Item Confirm Group")
        {
            return go;
        }

        foreach (Transform t in go.GetComponentsInChildren<Transform>(true))
        {
            if (t != null && t.name == "Item Confirm Group")
            {
                return t.gameObject;
            }
        }

        Transform? p = go.transform.parent;
        int guard = 0;
        while (p != null && guard++ < 12)
        {
            if (p.name == "Item Confirm Group")
            {
                return p.gameObject;
            }

            p = p.parent;
        }

        return null;
    }

    private static bool IsShopFsmOwner(GameObject ownerGo)
    {
        if (ownerGo == null)
        {
            return false;
        }

        // Parent-only — GetComponentInChildren here was hitching (every FSM event).
        if (ownerGo.GetComponentInParent<ShopMenuStock>(true) != null)
        {
            return true;
        }

        string n = ownerGo.name;
        return n.IndexOf("Shop", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    internal static bool TryOpenQtyImmediate(ShopItemStats stats)
    {
        return OpenQtyForStats(stats, reason: "immediate");
    }

    internal static bool TryOpenQtyFromVisibleConfirm(GameObject? eventSource, string reason)
    {
        ShopItemStats? stats = ResolveBulkStatsNear(eventSource) ?? ResolveBulkStatsNear(null);
        return stats?.Item != null && OpenQtyForStats(stats, reason);
    }

    private static bool CanInterceptConfirmInput()
    {
        // Do not gate on PendingQuantity — BeginSession used to set it to 1 and
        // permanently blocked the next confirm open after a buy.
        return MerchantStackerPlugin.Enabled.Value
            && !PurchaseBatcher.IsBatching
            && !PurchaseBatcher.BlockShopPurchases
            && !PurchaseBatcher.ExpectingFsmPurchase
            && QuantityPicker.Instance != null
            && !QuantityPicker.Instance.IsOpen;
    }

    private static bool OpenQtyForStats(ShopItemStats? stats, string reason, ShopMenuStock? stockHint = null)
    {
        if (QuantityPicker.Instance == null || QuantityPicker.Instance.IsOpen)
        {
            return false;
        }

        // Must use Unity's overloaded == (destroyed objects are "null").
        if (stats == null)
        {
            return false;
        }

        ShopItem? item = stats.Item;
        if (item == null || !Eligibility.ShouldOfferBulkQty(item))
        {
            return false;
        }

        ShopMenuStock? stock = stockHint;
        if (stock == null)
        {
            try
            {
                stock = stats.GetComponentInParent<ShopMenuStock>(true);
            }
            catch
            {
                stock = null;
            }
        }

        // Drop dormant NPC stock hints (Shakra prefab) — never open qty against them.
        if (stock != null && !IsLiveOpenShopStock(stock))
        {
            stock = null;
        }

        stock ??= FindActiveShopStock();
        if (stock == null || !IsLiveOpenShopStock(stock))
        {
            MerchantStackerPlugin.Log.LogWarning(
                $"Confirm qty: no live ShopMenuStock (via '{reason}') for {item.DisplayName}");
            return false;
        }

        // Never open on UI CONFIRM (before Can Buy) or because leftover confirm chrome is visible.
        bool openNow = reason.StartsWith("SetActive", StringComparison.Ordinal)
            || reason.StartsWith("Activate", StringComparison.Ordinal)
            || reason.StartsWith("CallMethod", StringComparison.Ordinal)
            || reason == "TO CONFIRM"
            || reason == "UI SELECTION MADE"
            || reason == "UI CONFIRM.immediate"
            || reason == "YesSubmit"
            || reason == "immediate"
            || reason == "ConfirmWait"
            || reason.IndexOf("retry", StringComparison.OrdinalIgnoreCase) >= 0;

        if (!openNow)
        {
            return false;
        }

        ShopSelectionCache.Remember(stats);

        _pendingQtyOpen = false;
        // Open first — only hide Yes/No after qty owns the pad (avoids blank softlock).
        OpenQtyReplacingConfirm(stock, stats);
        if (QuantityPicker.Instance.IsOpen)
        {
            PreHideConfirmChrome(stock.transform.root);
            MerchantStackerPlugin.Log.LogInfo(
                $"Confirm → qty replace: {item.DisplayName} (via '{reason}')");
            return true;
        }

        MerchantStackerPlugin.Log.LogWarning(
            $"Confirm qty: OpenInShop failed for {item.DisplayName} (via '{reason}') — left vanilla confirm");
        return false;
    }

    /// <summary>
    /// After UI CONFIRM arms a bulk row, wait until Item Confirm Group is live (post Can Buy),
    /// then replace Yes/No with qty. Covers shops that SetActive Confirm outside our hooks.
    /// </summary>
    private static void ScheduleOpenWhenConfirmShows(ShopItemStats stats)
    {
        if (QuantityPicker.Instance == null || stats?.Item == null)
        {
            return;
        }

        ShopMenuStock? stock = null;
        try
        {
            stock = stats.GetComponentInParent<ShopMenuStock>(true);
        }
        catch
        {
            stock = null;
        }

        if (stock != null && !IsLiveOpenShopStock(stock))
        {
            stock = null;
        }

        stock ??= FindActiveShopStock();
        if (stock == null || !IsLiveOpenShopStock(stock))
        {
            MerchantStackerPlugin.Log.LogWarning(
                $"Confirm qty wait: no live stock for {stats.Item.DisplayName}");
            return;
        }

        // Always restart; a phantom arm from ResetShopWindow must not block the real one.
        // Do not Lock/PreHide until the confirm group is actually up (arm-time PreHide fights the FSM every frame and flickers Yes/No madly under an inactive parent).
        StopConfirmWaitCoroutine();
        _pendingQtyOpen = true;
        _confirmWaitCo = QuantityPicker.Instance.StartCoroutine(
            OpenQtyAfterConfirmShows(stock, stats, "UI CONFIRM.wait"));
        MerchantStackerPlugin.Log.LogInfo(
            $"Confirm qty wait armed for {stats.Item.DisplayName}");
    }

    private static IEnumerator OpenQtyAfterConfirmShows(ShopMenuStock stock, ShopItemStats stats, string reason)
    {
        // 90 frames max once chrome appears. Echo arms (no chrome) abort much sooner.
        const int maxFrames = 90;
        const int abortWithoutChromeFrames = 40;
        int framesWithoutChrome = 0;

        for (int i = 0; i < maxFrames; i++)
        {
            yield return null;
            if (QuantityPicker.Instance == null || QuantityPicker.Instance.IsOpen)
            {
                _pendingQtyOpen = false;
                _confirmWaitCo = null;
                yield break;
            }

            if (stats == null)
            {
                ShopConfirmShowPatches.LockConfirmChrome = false;
                _pendingQtyOpen = false;
                _confirmWaitCo = null;
                yield break;
            }

            // Re-resolve live stock/confirm each frame — ResetShopWindow can replace the
            // hierarchy captured at UI CONFIRM, leaving stock.transform.root stale.
            ShopMenuStock? liveStock = FindActiveShopStock() ?? stock;
            if (liveStock != null && !IsLiveOpenShopStock(liveStock))
            {
                liveStock = FindActiveShopStock();
            }

            Transform? confirmGroup = null;
            if (liveStock != null)
            {
                confirmGroup = FindActiveConfirmGroup(liveStock.transform.root);
            }

            if (confirmGroup == null)
            {
                foreach (Transform g in FindActiveConfirmGroups())
                {
                    confirmGroup = g;
                    break;
                }
            }

            // Only once confirm chrome is up (after Can Buy). Never open on a bare frame wait.
            if (confirmGroup == null)
            {
                framesWithoutChrome++;
                if (framesWithoutChrome >= abortWithoutChromeFrames)
                {
                    // ResetShopWindow echo armed us with no confirm UI; bail cleanly.
                    // Do not ForceEnable Yes/No on the item list (that softlocked input).
                    ShopConfirmShowPatches.LockConfirmChrome = false;
                    _pendingQtyOpen = false;
                    _confirmWaitCo = null;
                    _armedBulkStats = null;
                    HiddenChrome.Clear();
                    MerchantStackerPlugin.Log.LogWarning(
                        $"Confirm qty wait aborted (no chrome after {framesWithoutChrome}f via '{reason}') — likely reset echo");
                    yield break;
                }

                continue;
            }

            framesWithoutChrome = 0;

            liveStock ??= confirmGroup.GetComponentInParent<ShopMenuStock>(true) ?? stock;
            if (liveStock == null)
            {
                continue;
            }

            // Prefer the live selected row; echo arms often carry a stale stats ref.
            ShopItemStats? liveStats = ResolveCurrentShopStats(confirmGroup.gameObject)
                ?? stats;
            if (liveStats?.Item == null || !Eligibility.ShouldOfferBulkQty(liveStats.Item))
            {
                ShopConfirmShowPatches.LockConfirmChrome = false;
                RestoreConfirmChrome();
                ForceEnableConfirmYesNo();
                _pendingQtyOpen = false;
                _confirmWaitCo = null;
                MerchantStackerPlugin.Log.LogInfo(
                    $"{reason}: confirm up but row not bulk — left vanilla Yes/No");
                yield break;
            }

            // Confirm group is live; lock+PreHide once, then open qty (no per-frame PreHide fight).
            ShopConfirmShowPatches.LockConfirmChrome = true;
            PreHideConfirmChrome(confirmGroup);
            MerchantStackerPlugin.Log.LogInfo(
                $"{reason} → open qty: {liveStats.Item.DisplayName}");
            OpenQtyReplacingConfirm(liveStock, liveStats);
            _pendingQtyOpen = false;
            _confirmWaitCo = null;
            if (QuantityPicker.Instance != null && QuantityPicker.Instance.IsOpen)
            {
                _armedBulkStats = null;
                yield break;
            }

            // Open failed after PreHide; put Yes/No back immediately, don't keep looping hidden.
            ShopConfirmShowPatches.LockConfirmChrome = false;
            RestoreConfirmChrome();
            ForceEnableConfirmYesNo();
            MerchantStackerPlugin.Log.LogWarning(
                $"Confirm qty: OpenInShop failed mid-wait (via '{reason}') — restored vanilla confirm");
            yield break;
        }

        _pendingQtyOpen = false;
        _confirmWaitCo = null;
        _armedBulkStats = null;
        ShopConfirmShowPatches.LockConfirmChrome = false;
        // Timed out after chrome should have appeared; hard-reset shop so the player is not stuck.
        RestoreConfirmChrome();
        ForceEnableConfirmYesNo();
        try
        {
            InventoryPaneInput.IsInputBlocked = false;
        }
        catch
        {
            // ignored
        }

        EventRegister.SendEvent(EventRegisterEvents.ResetShopWindow);
        GameCameras.instance?.HUDIn();
        BeginUiConfirmGrace(1f);
        MerchantStackerPlugin.Log.LogWarning(
            $"Confirm qty: failed to open (via '{reason}'); reset shop window to recover");
    }

    /// <summary>UI CONFIRM before cache/FSM vars are warm; open when confirm chrome appears.</summary>
    private static IEnumerator WaitForConfirmThenOpen(GameObject? eventSource)
    {
        for (int i = 0; i < 45; i++)
        {
            yield return null;
            if (QuantityPicker.Instance == null || QuantityPicker.Instance.IsOpen)
            {
                _pendingQtyOpen = false;
                yield break;
            }

            Transform? group = null;
            foreach (Transform t in FindActiveConfirmGroups())
            {
                group = t;
                break;
            }

            if (group == null)
            {
                continue;
            }

            ShopItemStats? stats = ResolveBulkStatsNear(eventSource) ?? ResolveBulkStatsNear(group.gameObject);
            if (stats == null || stats.Item == null)
            {
                continue;
            }

            _pendingQtyOpen = false;
            MerchantStackerPlugin.Log.LogInfo(
                $"Confirm wait → open qty: {stats.Item.DisplayName}");
            OpenQtyForStats(stats, reason: "ConfirmWait", stockHint: FindShopStock(group.gameObject));
            yield break;
        }

        _pendingQtyOpen = false;
    }

    private static void OpenQtyReplacingConfirm(ShopMenuStock stock, ShopItemStats stats)
    {
        if (QuantityPicker.Instance == null || QuantityPicker.Instance.IsOpen || stats?.Item == null)
        {
            return;
        }

        Transform shopRoot = stock.transform;
        var pane = stock.GetComponentInParent<InventoryPaneBase>();
        if (pane != null)
        {
            shopRoot = pane.transform;
        }

        MerchantStackerPlugin.Log.LogInfo($"Replace confirm with qty: {stats.Item.DisplayName}");

        QuantityPicker.Instance.ArmShopPurchaseSession(
            onPurchaseComplete: null,
            // Finish already sends one UI CANCEL; only reset the window here.
            onCancelPurchase: () =>
            {
                PurchaseBatcher.EndShopPurchaseBlock();
                EventRegister.SendEvent(EventRegisterEvents.ResetShopWindow);
                GameCameras.instance?.HUDIn();
            });

        QuantityPicker.Instance.OpenInShop(
            shopRoot: shopRoot,
            title: stats.Item.DisplayName,
            item: stats.Item.Item as CollectableItem,
            unitCost: stats.Item.Cost,
            currency: stats.Item.CurrencyType,
            maxQuantity: Eligibility.GetMaxQuantity(stats.Item),
            stats: stats);
    }

    private static IEnumerator RetryOpenFromConfirmGroup(GameObject confirmGroup, ShopMenuStock? stockHint)
    {
        ShopMenuStock? stock = stockHint;
        for (int i = 0; i < 12; i++)
        {
            yield return null;
            if (QuantityPicker.Instance == null || QuantityPicker.Instance.IsOpen)
            {
                _pendingQtyOpen = false;
                yield break;
            }

            if (confirmGroup == null || !confirmGroup.activeInHierarchy)
            {
                _pendingQtyOpen = false;
                _armedBulkStats = null;
                yield break;
            }

            stock ??= confirmGroup.GetComponentInParent<ShopMenuStock>(true) ?? FindActiveShopStock();
            if (stock != null && !IsLiveOpenShopStock(stock))
            {
                stock = FindActiveShopStock();
            }
            ShopItemStats? stats = ResolveCurrentShopStats(confirmGroup)
                ?? ResolveStatsFromStock(stock)
                ?? _armedBulkStats;

            if (stats == null || stats.Item == null || !Eligibility.ShouldOfferBulkQty(stats.Item))
            {
                continue;
            }

            _pendingQtyOpen = false;
            MerchantStackerPlugin.Log.LogInfo(
                $"Item Confirm Group retry → open qty: {stats.Item.DisplayName}");
            if (OpenQtyForStats(stats, reason: "ItemConfirmGroup.retry", stockHint: stock))
            {
                _armedBulkStats = null;
                PreHideConfirmChrome(confirmGroup.transform);
                yield break;
            }
        }

        _pendingQtyOpen = false;
        if (confirmGroup != null)
        {
            RestoreConfirmChrome();
            ForceEnableConfirmYesNo();
        }
    }

    private static void PreHideConfirmChrome(Transform root)
    {
        if (root == null || !RootHasStackableMerchant(root))
        {
            return;
        }

        foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
        {
            if (t == null)
            {
                continue;
            }

            string n = t.name;
            bool confirmUiList = n == "UI List" && t.parent != null && t.parent.name == "Confirm";
            // Thankyou = vanilla "Item Purchased" leftover after a prior buy.
            if (confirmUiList || n == "Confirm msg" || n == "Costs" || n == "Yes" || n == "No"
                || n == "Thankyou")
            {
                // Only kill Yes/No under the shop confirm list (not unrelated nodes).
                if ((n == "Yes" || n == "No") && !IsUnderShopConfirmTransform(t))
                {
                    continue;
                }

                // Track even if already inactive; LockConfirmChrome blocks re-activation.
                HiddenChrome.Add(t.gameObject);
                if (t.gameObject.activeSelf)
                {
                    t.gameObject.SetActive(false);
                }
            }
        }
    }

    /// <summary>
    /// Undo our own hides only. Blindly re-activating Confirm/Yes/No by name woke shops we
    /// never opened (Shakra's stall appeared during other NPCs' dialogue).
    /// </summary>
    private static void RestoreConfirmChrome()
    {
        if (HiddenChrome.Count == 0)
        {
            return;
        }

        foreach (GameObject go in HiddenChrome)
        {
            if (go != null && !go.activeSelf)
            {
                go.SetActive(true);
            }
        }

        HiddenChrome.Clear();
    }

    /// <summary>Refuse chrome SetActive on map-only / non-stackable shop hierarchies.</summary>
    private static bool RootHasStackableMerchant(Transform root)
    {
        foreach (ShopMenuStock stock in root.GetComponentsInChildren<ShopMenuStock>(true))
        {
            if (Eligibility.StockHasStackableOffers(stock))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasActiveConfirmGroup()
    {
        return FindActiveConfirmGroups().Count > 0;
    }

    /// <summary>
    /// Stocks under an open shop pane (stock GO itself is often inactive during confirm).
    /// </summary>
    private static List<Transform> FindActiveConfirmGroups()
    {
        var list = new List<Transform>();
        foreach (ShopMenuStock stock in UnityEngine.Object.FindObjectsByType<ShopMenuStock>(
                     FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (!IsLiveOpenShopStock(stock))
            {
                continue;
            }

            Transform? group = FindActiveConfirmGroup(stock.transform.root);
            if (group != null)
            {
                list.Add(group);
            }
        }

        return list;
    }

    private static Transform? FindActiveConfirmGroup(Transform root)
    {
        if (root == null)
        {
            return null;
        }

        foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
        {
            if (t != null && t.name == "Item Confirm Group" && t.gameObject.activeInHierarchy)
            {
                return t;
            }
        }

        return null;
    }

    /// <summary>Live highlighted shop row from FSM/stock — ignores stale cache.</summary>
    private static ShopItemStats? ResolveCurrentShopStats(GameObject? go)
    {
        ShopMenuStock? stock = FindShopStock(go);
        if (stock != null && !IsLiveOpenShopStock(stock))
        {
            stock = null;
        }

        stock ??= FindActiveShopStock();
        ShopItemStats? current = ResolveStatsFromStock(stock);
        if (current == null && go != null)
        {
            current = ShopSelectionCache.GetStatsFromGameObject(go);
        }

        current ??= FindHighlightedBulk();
        if (current == null || current.Item == null)
        {
            return null;
        }

        return current;
    }

    private static ShopItemStats? ResolveBulkStatsNear(GameObject? go)
    {
        // Prefer live selection. Only accept cache if it matches that row.
        ShopItemStats? current = ResolveCurrentShopStats(go);
        if (current?.Item != null)
        {
            ShopSelectionCache.Remember(current);
            if (!Eligibility.ShouldOfferBulkQty(current.Item))
            {
                return null;
            }

            return current;
        }

        return null;
    }

    private static ShopItemStats? ResolveStatsFromStock(ShopMenuStock? stock)
    {
        if (stock == null)
        {
            return null;
        }

        try
        {
            // FSMs often live on Shop Menu root, not only under Item List.
            var fsms = stock.transform.root.GetComponentsInChildren<PlayMakerFSM>(true);
            foreach (PlayMakerFSM fsm in fsms)
            {
                if (fsm?.FsmVariables == null)
                {
                    continue;
                }

                foreach (string name in new[] { "Shop Item", "Item", "Selected Item" })
                {
                    var goVar = fsm.FsmVariables.FindFsmGameObject(name);
                    var stats = ShopSelectionCache.GetStatsFromGameObject(goVar?.Value);
                    if (stats?.Item != null)
                    {
                        return stats;
                    }
                }

                foreach (string name in new[] { "Current Item", "Item Number", "Selected Index", "Initial Item" })
                {
                    var indexVar = fsm.FsmVariables.FindFsmInt(name);
                    if (indexVar == null)
                    {
                        continue;
                    }

                    ShopItemStats? stats = StatsFromStockIndex(stock, indexVar.Value);
                    if (stats?.Item != null)
                    {
                        return stats;
                    }
                }
            }
        }
        catch
        {
            // ignored
        }

        return null;
    }

    private static ShopItemStats? StatsFromStockIndex(ShopMenuStock stock, int index)
    {
        int count = stock.GetItemCount();
        // Try 0-based, then 1-based (FSM often stores 1..N).
        foreach (int i in new[] { index, index - 1 })
        {
            if (i < 0 || i >= count)
            {
                continue;
            }

            var stats = ShopSelectionCache.GetStatsFromGameObject(stock.GetItemGameObject(i));
            if (stats?.Item != null)
            {
                return stats;
            }
        }

        return null;
    }

    private static bool IsShopConfirmYes(UISelectionListItem item)
    {
        if (item == null)
        {
            return false;
        }

        string n = item.gameObject.name;
        if (!n.Equals("Yes", StringComparison.OrdinalIgnoreCase)
            && n.IndexOf("yes", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return false;
        }

        return IsUnderShopConfirmTransform(item.transform);
    }

    private static bool IsUnderShopConfirmList(UISelectionList list)
    {
        return list != null && IsUnderShopConfirmTransform(list.transform);
    }

    private static bool IsUnderShopConfirmTransform(Transform? t)
    {
        bool underConfirm = false;
        while (t != null)
        {
            if (t.name == "Confirm" || t.name == "Item Confirm Group" || t.name == "UI List")
            {
                if (t.name == "Confirm" || t.name == "Item Confirm Group")
                {
                    underConfirm = true;
                }
            }

            if (underConfirm
                && (t.GetComponent<ShopMenuStock>() != null
                    || t.GetComponentInParent<ShopMenuStock>(true) != null
                    || t.GetComponent<InventoryPaneBase>() != null
                    || t.GetComponentInParent<InventoryPaneBase>(true) != null))
            {
                return true;
            }

            t = t.parent;
        }

        return underConfirm && FindActiveShopStock() != null;
    }

    private static ShopMenuStock? FindShopStock(GameObject? go)
    {
        if (go == null)
        {
            return null;
        }

        return go.GetComponent<ShopMenuStock>()
            ?? go.GetComponentInChildren<ShopMenuStock>(true)
            ?? go.GetComponentInParent<ShopMenuStock>()
            ?? go.transform.root.GetComponentInChildren<ShopMenuStock>(true);
    }

    /// <summary>
    /// Only the shop the player is actually in. Never fall back to dormant prefabs
    /// (Shakra's map shop often sits in rooms where she isn't present).
    /// Stock GO is frequently inactive while Item Confirm Group is up — use Include.
    /// </summary>
    private static ShopMenuStock? FindActiveShopStock()
    {
        foreach (ShopMenuStock stock in UnityEngine.Object.FindObjectsByType<ShopMenuStock>(
                     FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (IsLiveOpenShopStock(stock))
            {
                return stock;
            }
        }

        return null;
    }

    /// <summary>
    /// True when this stock is an MS target (has stackables) and its shop UI is open.
    /// Map-only / dormant NPC shops (Shakra) are never live for us.
    /// Stock itself may be inactive during confirm; the inventory pane must still be live.
    /// </summary>
    internal static bool IsLiveOpenShopStock(ShopMenuStock? stock)
    {
        if (stock == null || !Eligibility.StockHasStackableOffers(stock))
        {
            return false;
        }

        try
        {
            if (!stock.gameObject.scene.IsValid())
            {
                return false;
            }

            if (stock.GetItemCount() <= 0)
            {
                return false;
            }

            // Pane open = player is in this shop. Stock GO alone can flicker during SetStock.
            var pane = stock.GetComponentInParent<InventoryPaneBase>(true);
            if (pane != null)
            {
                return pane.gameObject.activeInHierarchy;
            }

            // No pane wrapper: require stock or its confirm group visible in hierarchy.
            if (stock.gameObject.activeInHierarchy)
            {
                return true;
            }

            return FindActiveConfirmGroup(stock.transform.root) != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Legacy name — active shop only (never inactive fallbacks).</summary>
    private static ShopMenuStock? FindAnyShopStock() => FindActiveShopStock();

    private static ShopItemStats? FindHighlightedBulk()
    {
        foreach (InventoryItemManager manager in UnityEngine.Object.FindObjectsByType<InventoryItemManager>(FindObjectsSortMode.None))
        {
            if (manager?.CurrentSelected == null || !manager.isActiveAndEnabled)
            {
                continue;
            }

            // Must be under a live open shop, not a dormant Shakra prefab selection.
            var stock = manager.GetComponentInParent<ShopMenuStock>(true);
            if (stock != null && !IsLiveOpenShopStock(stock))
            {
                continue;
            }

            var stats = ShopSelectionCache.GetStatsFromGameObject(manager.CurrentSelected.gameObject);
            if (stats?.Item != null && Eligibility.ShouldOfferBulkQty(stats.Item))
            {
                return stats;
            }
        }

        return null;
    }
}
