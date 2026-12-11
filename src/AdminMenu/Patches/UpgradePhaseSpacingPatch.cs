using HarmonyLib;
using Mirror;
using UnityEngine;

namespace AdminMenu.Patches
{
    /// <summary>
    /// Host side: keeps a new level-up from opening while players' upgrade screens are still closing.
    ///
    /// When a phase completes, each player's menu runs a hide animation (about 0.65 s) that ends by applying
    /// the pick and closing the menu. <see cref="RogueLikeUpgradeMenu"/> doesn't stop that animation when the
    /// next draft arrives, so a level-up landing inside it shows the new cards and then closes them unpicked.
    /// That player never answers, and the server waits for them forever: the session stays blocked in
    /// RogueUpgrade. Quick offer's chained levels start the next phase in the same frame as the close, so this
    /// hit every time, and fast mining can hit it too. Vanilla also restarts a phase that's still running,
    /// throwing away the draft players are looking at.
    ///
    /// So the host holds a level-up back while a phase is running or one closed less than
    /// <see cref="CloseGap"/> ago, and starts the held ones one by one. The level and charge are already spent
    /// by the caller; only the draft waits. No mod is needed on the clients.
    /// </summary>
    [HarmonyPatch]
    internal static class UpgradePhaseSpacingPatch
    {
        // The hide animation plus slack for the close and level-up messages arriving unevenly.
        private const float CloseGap = 1.5f;

        private static readonly AccessTools.FieldRef<NetworkHelper, bool> PhaseActive =
            AccessTools.FieldRefAccess<NetworkHelper, bool>("isRogueUpgradePhaseActive");

        private static float _lastClosedAt = float.NegativeInfinity;
        private static int _held;
        private static bool _releasing;
        private static Releaser _releaser;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(NetworkHelper), nameof(NetworkHelper.StartRogueUpgradePhase))]
        private static bool HoldIfTooSoon(NetworkHelper __instance)
        {
            if (_releasing || !NetworkServer.active)
                return true;
            if (_held == 0 && CanStart(__instance))
                return true;
            _held++;
            Plugin.Log.LogInfo($"Holding a level-up until players' upgrade screens have closed ({_held} held)");
            EnsureReleaser();
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(NetworkHelper), nameof(NetworkHelper.CheckRogueUpgradeCompletion))]
        private static void RememberActive(NetworkHelper __instance, out bool __state) =>
            __state = NetworkServer.active && PhaseActive(__instance);

        // First, so the close time is set before ForgeBulkCreditPatch.DrawNextLevel starts the next level.
        [HarmonyPostfix]
        [HarmonyPriority(Priority.First)]
        [HarmonyPatch(typeof(NetworkHelper), nameof(NetworkHelper.CheckRogueUpgradeCompletion))]
        private static void RecordClose(NetworkHelper __instance, bool __state)
        {
            if (__state && !PhaseActive(__instance))
                _lastClosedAt = Time.realtimeSinceStartup;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MetaProgressManager), nameof(MetaProgressManager.StartRun))]
        private static void ResetOnRunStart() => Reset();

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MetaProgressManager), nameof(MetaProgressManager.EndRun))]
        private static void ResetOnRunEnd() => Reset();

        private static void Reset()
        {
            _held = 0;
            _lastClosedAt = float.NegativeInfinity;
        }

        private static bool CanStart(NetworkHelper helper) =>
            !PhaseActive(helper) && Time.realtimeSinceStartup - _lastClosedAt >= CloseGap;

        private static void EnsureReleaser()
        {
            if (_releaser != null)
                return;
            var go = new GameObject("AdminMenu.UpgradePhaseSpacing");
            Object.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            _releaser = go.AddComponent<Releaser>();
        }

        private sealed class Releaser : MonoBehaviour
        {
            private void Update()
            {
                if (_held == 0)
                    return;
                if (!NetworkServer.active)
                {
                    _held = 0;
                    return;
                }
                var helper = NetworkHelper.Instance;
                if (helper == null || !CanStart(helper))
                    return;
                _held--;
                _releasing = true;
                try
                {
                    helper.StartRogueUpgradePhase();
                }
                finally
                {
                    _releasing = false;
                }
            }
        }
    }
}
