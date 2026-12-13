// TOR Chance Modifier - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * ChanceExtras: what the three round and meeting extras share (Chaos Events, Meeting Twists, Chance Crates).
 *
 * Network: one own callId for all of them, [225][sub][payload] with Sub 0 = Chaos Event (ChanceEvents),
 * Sub 1 = Meeting Twist (ChanceTwists), Sub 2 = Chance Crate (ChanceCrates). There is exactly ONE HandleRpc prefix
 * (here) that reads the sub byte once and passes the packet on. Keep it that way: HarmonyX runs every prefix even
 * after one of them returned false, so a second prefix on the same callId would read on behind the end of the packet
 * (Hazel does not check bounds) and could take whatever lies there for an event or a twist.
 * Not 210-214: Submerged uses those as its own callIds (214 = OxygenDeath, and its HandleRpc prefix turns 214 into
 * MurderPlayer before anybody else sees it). 225 is used by no other mod and not by TOR.
 * ID-Registry.md (TOR Mod folder) must list 225 = Chance and 210-214 = Submerged when this is taken over.
 *
 * Diagnostics: CHANCE_PROTO_DIAG=all runs the self tests of all three extras in one freeplay on the Skeld
 * (events, crate, twists; the meetings in between end with everyone skipping). The single modes
 * CHANCE_PROTO_DIAG=events|twists|crate still work on their own.
 */

using System;
using System.Collections;
using System.Linq;
using BepInEx.Unity.IL2CPP.Utils.Collections;
using HarmonyLib;
using Hazel;
using UnityEngine;

namespace TOR_ChanceModifier {
    internal static class ChanceExtras {
        internal const byte CallId = 225;

        // SnapTo/RpcSnapTo place the transform, GetTruePosition is the feet (collider) position about 0.36 lower.
        // A spot that was measured as feet has to be shifted up before snapping, or the player lands below it.
        internal static Vector2 FeetToTransform(PlayerControl p, Vector2 feet) {
            if (p == null) return feet;
            return feet - (p.GetTruePosition() - (Vector2)p.transform.position);
        }

        // ------------------------------------------------------------------ network

        [HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.HandleRpc))]
        private static class RpcPatch {
            [HarmonyPriority(Priority.High)]
            public static bool Prefix(PlayerControl __instance, byte callId, MessageReader reader) {
                if (callId != CallId) return true;
                try {
                    switch (reader.ReadByte()) {
                        case ChanceEvents.SubEvent: ChanceEvents.Receive(__instance, reader); break;
                        case ChanceTwists.SubTwist: ChanceTwists.Receive(__instance, reader); break;
                        case ChanceCrates.SubCrate: ChanceCrates.Receive(__instance, reader); break;
                    }
                } catch (Exception e) { Log($"receive: {e.Message}"); }
                return false;
            }
        }

        // ------------------------------------------------------------------ diagnostics

        private static readonly string DiagMode = Environment.GetEnvironmentVariable("CHANCE_PROTO_DIAG") ?? "";

        private static void Log(string s) => ChancePlugin.Logger?.LogInfo("[ChanceExtras] " + s);

        [HarmonyPatch(typeof(MainMenuManager), nameof(MainMenuManager.Start))]
        private static class DiagMenuPatch {
            private static bool fired;
            public static bool Prepare() => DiagMode == "all";
            public static void Postfix() {
                if (fired || ChanceModUpdater.Instance == null) return;
                fired = true;
                ChanceModUpdater.Instance.StartCoroutine(DiagAll().WrapToIl2Cpp());
            }
        }

        private static IEnumerator DiagAll() {
            float t0 = Time.time;
            while (true) {
                bool ok = false;
                try { ok = EOSManager.Instance != null && EOSManager.Instance.HasFinishedLoginFlow(); } catch { }
                if (ok) break;
                if (Time.time - t0 > 60f) { Log("diag: FAIL login timeout"); Log("diag: all done"); yield break; }
                yield return null;
            }
            try {
                var popover = UnityEngine.Object.FindObjectOfType<FreeplayPopover>(true);
                for (var tr = popover.transform; tr != null; tr = tr.parent) if (!tr.gameObject.activeSelf) tr.gameObject.SetActive(true);
                popover.Show();
                popover.PlayMap(MapNames.Skeld);
                Log("diag: freeplay started");
            } catch (Exception e) { Log($"diag: FAIL freeplay {e.Message}"); Log("diag: all done"); yield break; }

            t0 = Time.time;
            while (ShipStatus.Instance == null || PlayerControl.LocalPlayer == null || HudManager.Instance == null) {
                if (Time.time - t0 > 60f) { Log("diag: FAIL no ship"); Log("diag: all done"); yield break; }
                yield return null;
            }
            yield return new WaitForSeconds(5f);

            Log("diag: part events");
            var e1 = ChanceEvents.Diag(true);
            while (e1.MoveNext()) yield return e1.Current;
            ChanceEvents.OptEnabled.updateSelection(0, false);   // no new event after this meeting
            var m1 = EndMeeting();
            while (m1.MoveNext()) yield return m1.Current;

            Log("diag: part crate");
            var e2 = ChanceCrates.Diag(true);
            while (e2.MoveNext()) yield return e2.Current;
            ChanceCrates.OptEnabled.updateSelection(0, false);
            var m2 = EndMeeting();
            while (m2.MoveNext()) yield return m2.Current;

            Log("diag: part twists");
            var e3 = ChanceTwists.Diag(true);
            while (e3.MoveNext()) yield return e3.Current;
            yield return new WaitForSeconds(0.5f);
            Log("diag: all done");
        }

        // Ends an open meeting: discussion skipped, everyone votes skip, wait until the game runs again.
        private static IEnumerator EndMeeting() {
            var mh = MeetingHud.Instance;
            if (mh == null) yield break;
            float disc = 0f;
            try { disc = GameOptionsManager.Instance.CurrentGameOptions.GetInt(AmongUs.GameOptions.Int32OptionNames.DiscussionTime); } catch { }
            if (mh.discussionTimer < disc) mh.discussionTimer = disc;
            float t0 = Time.time;
            while (mh != null && (mh.state == MeetingHud.VoteStates.Discussion || mh.state == MeetingHud.VoteStates.Animating)) {
                if (Time.time - t0 > 20f) break;
                yield return null;
            }
            if (mh != null) {
                foreach (var p in mh.playerStates.ToArray()) {
                    if (p == null) continue;
                    try { mh.CmdCastVote(p.TargetPlayerId, 253); } catch (Exception e) { Log($"skip vote {p.TargetPlayerId}: {e.Message}"); }
                }
            }
            // In freeplay the results wait for the PROCEED button (local game): press it like a player would.
            t0 = Time.time;
            while (mh != null && mh.state != MeetingHud.VoteStates.Results && Time.time - t0 < 15f) yield return null;
            yield return new WaitForSeconds(2f);
            if (MeetingHud.Instance != null) {
                try {
                    var m = MeetingHud.Instance;
                    if (m.ProceedButton != null && m.ProceedButton.gameObject.activeInHierarchy) m.ProceedButton.OnClick.Invoke();
                    else m.HandleProceed();
                } catch (Exception e) { Log($"proceed: {e.Message}"); }
            }
            t0 = Time.time;
            while ((MeetingHud.Instance != null || ExileController.Instance != null) && Time.time - t0 < 40f) yield return null;
            bool back = MeetingHud.Instance == null && ExileController.Instance == null;
            Log(back ? $"diag: info meeting ended after {Time.time - t0:0.0} s" : "diag: FAIL meeting did not end");
            yield return new WaitForSeconds(3f);
        }
    }
}
