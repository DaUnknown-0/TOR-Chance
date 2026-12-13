// TOR Chance Modifier - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * ChanceEvents: a round modifier for the whole lobby. At the start of every round (after the
 * intro and after every meeting) the host may roll one Chaos Event. Every player with the mod sees a big banner
 * ("CHAOS EVENT / Sugar Rush / everyone runs faster") and a small reminder line at the top of the screen until the
 * next meeting, which ends the event.
 *   1 Sugar Rush      everyone moves x1.4               4 Floodlights     everyone sees x1.75 as far
 *   2 Slow Motion     everyone moves x0.65              5 Musical Chairs  after a 3 s countdown every living player
 *   3 Thick Fog       everyone sees x0.5 as far                           lands where someone else stood
 *                                                       6 Masquerade      no names above anyone this round
 * The host rolls and sends [225][0][event][n][(playerId, x, y) * n] (the target spots are only used by Musical Chairs).
 * Each client applies the event to itself: its own speed, its own light radius, its own name tags, and it snaps ITS
 * OWN player through the vanilla RpcSnapTo (the host cannot move other players).
 * Options: 1150 "Chaos Events" (Modifier tab, default off), 1151 "Chaos Event Chance %" (default 60).
 * Diagnostics: CHANCE_PROTO_DIAG=events (freeplay on the Skeld, every event once, screenshots in BepInEx/ChanceEventShots).
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Unity.IL2CPP.Utils.Collections;
using Hazel;
using HarmonyLib;
using TheOtherRoles;
using TMPro;
using UnityEngine;
using Types = TheOtherRoles.CustomOption.CustomOptionType;

namespace TOR_ChanceModifier {
    internal static class ChanceEvents {
        // Shared callId of the round and meeting extras (see ChanceExtras): [225][sub][payload]. Sub 0 = Chaos Event.
        internal const byte CallId = ChanceExtras.CallId;
        internal const byte SubEvent = 0;

        internal static CustomOption OptEnabled;
        internal static CustomOption OptChance;

        internal static readonly string DiagMode = Environment.GetEnvironmentVariable("CHANCE_PROTO_DIAG") ?? "";

        internal static readonly string[] Names = { "", "Sugar Rush", "Slow Motion", "Thick Fog", "Floodlights", "Musical Chairs", "Masquerade" };
        private static readonly string[] Blurbs = {
            "", "everyone runs faster", "everyone moves in slow motion", "the lights feel very far away",
            "everyone sees much farther", "in 3 seconds everyone swaps places", "nobody wears a name tag this round" };
        private static readonly System.Random rng = new();

        internal static int Current;              // running event, 0 = none
        internal static List<(byte id, Vector2 pos)> LastSpots = new();   // last Musical Chairs targets (feet), for the self test
        private static bool rollPending;          // host: roll once gameplay is back
        private static float rollAt;
        private static GameObject banner, reminder;
        private static TextMeshPro reminderText;

        internal static void CreateOptions() {
            OptEnabled = new CustomOption(1150, Types.Modifier, CustomOptionHolder.cs(Color.yellow, "Chaos Events"),
                new string[] { "Off", "On" }, "Off", null, true);
            OptChance = CustomOption.Create(1151, Types.Modifier, "Chaos Event Chance %", 60f, 10f, 100f, 10f, OptEnabled);
        }

        private static bool Enabled => OptEnabled != null && OptEnabled.getSelection() > 0;

        internal static float SpeedMultiplier => Current == 1 ? 1.4f : Current == 2 ? 0.65f : 1f;
        internal static float VisionMultiplier => Current == 3 ? 0.5f : Current == 4 ? 1.75f : 1f;

        // ------------------------------------------------------------------ host side

        /// <summary>Host: roll (or force) an event and tell everyone. force 0 = roll by the option chance.</summary>
        internal static void HostRoll(int force = 0) {
            if (AmongUsClient.Instance == null || !AmongUsClient.Instance.AmHost || PlayerControl.LocalPlayer == null) return;
            int ev = force;
            if (ev == 0) {
                if (!Enabled) return;
                float chance = OptChance != null ? OptChance.getFloat() : 60f;
                if (rng.NextDouble() * 100.0 >= chance) { Log($"no event this round (chance {chance:0}%)"); return; }
                ev = rng.Next(1, Names.Length);
            }

            // Musical Chairs: a derangement of the living, free players (nobody keeps their own spot).
            var spots = new List<(byte id, Vector2 pos)>();
            if (ev == 5) {
                var free = PlayerControl.AllPlayerControls.ToArray()
                    .Where(p => p != null && p.Data != null && !p.Data.IsDead && !p.Data.Disconnected && !p.inVent && !p.onLadder && !p.inMovingPlat)
                    .ToList();
                if (free.Count < 2) ev = 1;   // nobody to swap with: Sugar Rush instead
                else {
                    var order = free.OrderBy(_ => rng.Next()).ToList();
                    for (int i = 0; i < order.Count; i++)
                        spots.Add((order[i].PlayerId, order[(i + 1) % order.Count].GetTruePosition()));
                }
            }

            try {
                var w = AmongUsClient.Instance.StartRpcImmediately(PlayerControl.LocalPlayer.NetId, CallId, SendOption.Reliable, -1);
                w.Write(SubEvent);
                w.Write((byte)ev);
                w.Write((byte)spots.Count);
                foreach (var s in spots) { w.Write(s.id); w.Write(s.pos.x); w.Write(s.pos.y); }
                AmongUsClient.Instance.FinishRpcImmediately(w);
            } catch (Exception e) { Log($"send failed: {e.Message}"); }
            Apply(ev, spots);   // the host does not receive its own RPC
        }

        /// <summary>A Sub 0 packet (the sub byte is already read, see ChanceExtras).</summary>
        internal static void Receive(PlayerControl sender, MessageReader reader) {
            if (!UnknownsNet.SenderIsHost(sender)) { Log($"rejected event from non-host {sender?.PlayerId}"); return; }
            int ev = reader.ReadByte();
            int n = reader.ReadByte();
            var spots = new List<(byte, Vector2)>();
            for (int i = 0; i < n; i++) spots.Add((reader.ReadByte(), new Vector2(reader.ReadSingle(), reader.ReadSingle())));
            if (ev < 1 || ev >= Names.Length) return;
            Apply(ev, spots);
        }

        // ------------------------------------------------------------------ every client

        private static void Apply(int ev, List<(byte id, Vector2 pos)> spots) {
            Clear();
            Current = ev;
            LastSpots = spots;
            Log($"event {ev} {Names[ev]} ({spots.Count} spots)");
            try { ChanceAssets.PlayChaos(0.6f); } catch { }
            if (HudManager.Instance != null) {
                HudManager.Instance.StartCoroutine(CoBanner(ev).WrapToIl2Cpp());
                if (ev == 5) HudManager.Instance.StartCoroutine(CoMusicalChairs(spots).WrapToIl2Cpp());
            }
        }

        internal static void Clear() {
            if (Current == 6) ShowNames(true);
            Current = 0;
            if (reminder != null) UnityEngine.Object.Destroy(reminder);
            reminder = null; reminderText = null;
        }

        // Own TextMeshPro with the room tracker's font: a clone of a button label keeps its translator component,
        // which resets the text to "KILL" on the next frame.
        private static TextMeshPro MakeText(Transform parent, string name, Vector3 pos, float size) {
            var root = new GameObject(name) { layer = 5 };
            root.transform.SetParent(parent, false);
            root.transform.localPosition = pos;
            var go = new GameObject("Text") { layer = 5 };
            go.transform.SetParent(root.transform, false);
            var t = go.AddComponent<TextMeshPro>();
            try {
                var src = HudManager.Instance.roomTracker != null ? HudManager.Instance.roomTracker.text : null;
                if (src != null) { t.font = src.font; t.fontSharedMaterial = src.fontSharedMaterial; }
            } catch { }
            t.fontSize = size;
            t.alignment = TextAlignmentOptions.Center;
            t.enableWordWrapping = false;
            t.color = Color.white;
            t.rectTransform.sizeDelta = new Vector2(12f, 3f);
            return t;
        }

        private static IEnumerator CoBanner(int ev) {
            var hud = HudManager.Instance;
            TextMeshPro t = null;
            try {
                if (banner != null) UnityEngine.Object.Destroy(banner);
                t = MakeText(hud.transform, "ChanceEventBanner", new Vector3(0f, 1.2f, -60f), 5f);
                banner = t.transform.parent.gameObject;
                t.text = $"<size=55%><color=#FF8C00>CHAOS EVENT</color></size>\n<color=#FFD23F>{Names[ev]}</color>\n<size=45%>{Blurbs[ev]}</size>";

                if (reminder != null) UnityEngine.Object.Destroy(reminder);
                // just above the room name: at the top it lay over the HUD lines (version, ping) and the task bar
                reminderText = MakeText(hud.transform, "ChanceEventReminder", new Vector3(0f, -1.95f, -60f), 2.2f);
                reminder = reminderText.transform.parent.gameObject;
                reminderText.text = $"<color=#FF8C00>Chaos:</color> <color=#FFD23F>{Names[ev]}</color>";
            } catch (Exception e) { Log($"banner: {e.Message}"); yield break; }

            // Pop in, hold, fade.
            var go = banner;
            float f = 0f;
            while (f < 0.25f && go != null) { f += Time.deltaTime; go.transform.localScale = Vector3.one * Mathf.Lerp(0.3f, 1f, f / 0.25f); yield return null; }
            yield return new WaitForSeconds(3.2f);
            f = 0f;
            while (f < 0.5f && go != null && t != null) { f += Time.deltaTime; t.alpha = 1f - f / 0.5f; yield return null; }
            if (go != null) UnityEngine.Object.Destroy(go);
        }

        private static IEnumerator CoMusicalChairs(List<(byte id, Vector2 pos)> spots) {
            for (int s = 3; s >= 1; s--) {
                if (Current != 5) yield break;
                if (reminderText != null) reminderText.text = $"<color=#FF8C00>Chaos:</color> <color=#FFD23F>Musical Chairs</color> in {s}";
                yield return new WaitForSeconds(1f);
            }
            if (Current != 5 || MeetingHud.Instance != null) yield break;
            if (reminderText != null) reminderText.text = "<color=#FF8C00>Chaos:</color> <color=#FFD23F>Musical Chairs</color>";
            int moved = 0;
            foreach (var (id, pos) in spots) {
                var p = Helpers.playerById(id);
                // Only the own player (the host cannot move anybody else); freeplay dummies are moved by the host.
                bool dummy = p != null && p.isDummy && AmongUsClient.Instance.AmHost;
                if (p == null || (p != PlayerControl.LocalPlayer && !dummy) || p.Data == null || p.Data.IsDead) continue;
                if (p.inVent || p.onLadder || p.inMovingPlat) continue;
                try {
                    if (p == PlayerControl.LocalPlayer && Minigame.Instance != null) Minigame.Instance.Close();
                    // The spots are feet positions (GetTruePosition), SnapTo places the transform: convert, or
                    // everyone lands about 0.36 below the spot (and slowly sinks over several swaps).
                    Vector2 to = ChanceExtras.FeetToTransform(p, pos);
                    if (dummy) p.NetTransform.SnapTo(to);
                    else p.NetTransform.RpcSnapTo(to);
                    moved++;
                } catch (Exception e) { Log($"snap {id}: {e.Message}"); }
            }
            Log($"musical chairs: moved {moved}");
        }

        private static void ShowNames(bool show) {
            foreach (var p in PlayerControl.AllPlayerControls) {
                try {
                    if (p == null || p.cosmetics == null || p.cosmetics.nameText == null) continue;
                    if (p.cosmetics.nameText.gameObject.activeSelf != show) p.cosmetics.nameText.gameObject.SetActive(show);
                } catch { }
            }
        }

        // ------------------------------------------------------------------ patches

        [HarmonyPatch(typeof(PlayerPhysics), nameof(PlayerPhysics.FixedUpdate))]
        private static class SpeedPatch {
            [HarmonyPriority(Priority.Last)]
            public static void Postfix(PlayerPhysics __instance) {
                if (Current != 1 && Current != 2) return;
                if (!__instance.AmOwner || __instance.body == null || __instance.myPlayer == null) return;
                if (!__instance.myPlayer.CanMove || __instance.myPlayer.Data == null || __instance.myPlayer.Data.IsDead) return;
                __instance.body.velocity *= SpeedMultiplier;
            }
        }

        [HarmonyPatch(typeof(ShipStatus), nameof(ShipStatus.CalculateLightRadius))]
        private static class VisionPatch {
            [HarmonyPriority(Priority.Last)]
            public static void Postfix(ref float __result, [HarmonyArgument(0)] NetworkedPlayerInfo player) {
                if (Current != 3 && Current != 4) return;
                if (player == null || player.IsDead || PlayerControl.LocalPlayer == null || player.PlayerId != PlayerControl.LocalPlayer.PlayerId) return;
                __result *= VisionMultiplier;
            }
        }

        // Masquerade hides the name tags every frame, after TOR and the other mods have written them.
        [HarmonyPatch(typeof(HudManager), nameof(HudManager.Update))]
        private static class TickPatch {
            [HarmonyPriority(Priority.Last)]
            public static void Postfix() {
                try {
                    if (Current == 6 && MeetingHud.Instance == null) ShowNames(false);
                    if (!rollPending || AmongUsClient.Instance == null || !AmongUsClient.Instance.AmHost) return;
                    var lp = PlayerControl.LocalPlayer;
                    bool gameplay = ShipStatus.Instance != null && lp != null && MeetingHud.Instance == null
                                    && ExileController.Instance == null && IntroCutscene.Instance == null && lp.CanMove;
                    if (!gameplay) { rollAt = Time.time + 2f; return; }
                    if (Time.time < rollAt) return;
                    rollPending = false;
                    HostRoll();
                } catch (Exception e) { rollPending = false; Log($"tick: {e.Message}"); }
            }
        }

        // Round start: after the intro. After every meeting: once the exile scene is gone (Airship included).
        [HarmonyPatch(typeof(IntroCutscene), nameof(IntroCutscene.OnDestroy))]
        private static class IntroPatch {
            public static void Postfix() { rollPending = true; rollAt = Time.time + 2f; }
        }

        [HarmonyPatch(typeof(MeetingHud), nameof(MeetingHud.Start))]
        private static class MeetingPatch {
            public static void Postfix() {
                bool had = Current != 0;
                Clear();
                if (had) Log("meeting ends the event");
                rollPending = true;
                rollAt = Time.time + 2f;
            }
        }

        [HarmonyPatch(typeof(RPCProcedure), nameof(RPCProcedure.resetVariables))]
        private static class ResetPatch {
            public static void Postfix() { Clear(); rollPending = false; }
        }

        [HarmonyPatch(typeof(AmongUsClient), nameof(AmongUsClient.OnGameEnd))]
        private static class GameEndPatch {
            public static void Postfix() { Clear(); rollPending = false; }
        }

        // ------------------------------------------------------------------ diagnostics

        private static void Log(string s) => ChancePlugin.Logger?.LogInfo("[ChanceEvents] " + s);

        [HarmonyPatch(typeof(MainMenuManager), nameof(MainMenuManager.Start))]
        private static class DiagMenuPatch {
            private static bool fired;
            public static bool Prepare() => DiagMode == "events";
            public static void Postfix() {
                if (fired || ChanceModUpdater.Instance == null) return;
                fired = true;
                ChanceModUpdater.Instance.StartCoroutine(Diag().WrapToIl2Cpp());
            }
        }

        // chained = called from ChanceExtras (CHANCE_PROTO_DIAG=all): freeplay already runs, no "all done" mark.
        internal static IEnumerator Diag(bool chained = false) {
            float t0 = Time.time;
            if (!chained) {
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
            }
            string dir = Path.Combine(BepInEx.Paths.BepInExRootPath, "ChanceEventShots");
            Directory.CreateDirectory(dir);
            var lp = PlayerControl.LocalPlayer;
            rollPending = false;
            DiagGatherDummies(lp);

            // Option off: the automatic roll does nothing.
            OptEnabled.updateSelection(0, false);
            HostRoll();
            Log(Current == 0 ? "diag: OK option off rolls nothing" : $"diag: FAIL option off rolled {Current}");

            // Option on, 100 %: the automatic roll always picks an event.
            OptEnabled.updateSelection(1, false);
            OptChance.updateSelection(OptChance.selections.Length - 1, false);
            HostRoll();
            Log(Current >= 1 && Current <= 6 ? $"diag: OK option on rolled {Current} {Names[Current]} (chance {OptChance.getFloat():0}%)" : "diag: FAIL option on rolled nothing");
            yield return new WaitForSeconds(4.5f);   // let a rolled Musical Chairs finish before the forced runs
            Clear();

            float lightBase = ShipStatus.Instance.CalculateLightRadius(lp.Data);
            for (int ev = 1; ev <= 6; ev++) {
                if (ev == 5) { DiagGatherDummies(lp); yield return new WaitForSeconds(0.3f); }
                var dummies = PlayerControl.AllPlayerControls.ToArray().Where(p => p != null && p != lp && p.Data != null && !p.Data.IsDead).ToList();
                var before = PlayerControl.AllPlayerControls.ToArray().Where(p => p != null).ToDictionary(p => p.PlayerId, p => p.GetTruePosition());
                HostRoll(ev);
                yield return new WaitForSeconds(1.0f);
                ScreenCapture.CaptureScreenshot(Path.Combine(dir, $"event{ev}_{Names[ev].Replace(" ", "")}.png"));
                if (ev == 5) yield return new WaitForSeconds(3.0f);
                float light = ShipStatus.Instance.CalculateLightRadius(lp.Data);
                bool ok;
                string detail;
                switch (ev) {
                    case 1: case 2:
                        ok = Mathf.Approximately(SpeedMultiplier, ev == 1 ? 1.4f : 0.65f);
                        detail = $"speed x{SpeedMultiplier:0.00}";
                        break;
                    case 3: case 4:
                        ok = Mathf.Approximately(light, lightBase * (ev == 3 ? 0.5f : 1.75f));
                        detail = $"light {lightBase:0.00} -> {light:0.00}";
                        break;
                    case 5: {
                        int moved = PlayerControl.AllPlayerControls.ToArray().Count(p => p != null && before.TryGetValue(p.PlayerId, out var b) && (p.GetTruePosition() - b).magnitude > 0.3f);
                        int alive = dummies.Count + 1;
                        ok = moved >= Math.Min(2, alive);
                        detail = $"{moved} of {alive} players moved";
                        ScreenCapture.CaptureScreenshot(Path.Combine(dir, "event5_after.png"));
                        // Everyone must stand exactly on the spot (feet) of the player whose place they took.
                        float maxErr = 0f;
                        int checkedN = 0;
                        foreach (var (sid, spos) in LastSpots) {
                            var sp = Helpers.playerById(sid);
                            if (sp == null) continue;
                            maxErr = Mathf.Max(maxErr, (sp.GetTruePosition() - spos).magnitude);
                            checkedN++;
                        }
                        Log($"diag: {(checkedN >= 2 && maxErr < 0.05f ? "OK" : "FAIL")} musical chairs lands on the spot: {checkedN} players, max error {maxErr.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)} (old build about 0.36)");
                        break;
                    }
                    default: {
                        int hidden = PlayerControl.AllPlayerControls.ToArray().Count(p => p?.cosmetics?.nameText != null && !p.cosmetics.nameText.gameObject.activeSelf);
                        ok = hidden == PlayerControl.AllPlayerControls.Count;
                        detail = $"{hidden} of {PlayerControl.AllPlayerControls.Count} names hidden";
                        break;
                    }
                }
                bool banner = reminderText != null && reminderText.text.Contains(Names[ev]);
                Log($"diag: {(ok && banner ? "OK" : "FAIL")} event {ev} {Names[ev]}: {detail}, reminder {(banner ? "shown" : "missing")}");
                yield return new WaitForSeconds(2.5f);
            }

            // Sugar Rush really walks faster: same spot, 0.6 s to the right, with and without the event.
            Vector2 spot = (Vector2)ShipStatus.Instance.InitialSpawnCenter + new Vector2(-1.2f, 1.2f);
            float fast = 0f, normal = 0f;
            for (int run = 0; run < 2; run++) {
                Clear();
                lp.NetTransform.RpcSnapTo(spot);
                yield return new WaitForSeconds(0.4f);
                if (run == 0) Current = 1;
                Vector2 a = lp.GetTruePosition();
                diagWalk = true;
                yield return new WaitForSeconds(0.6f);
                diagWalk = false;
                float d = (lp.GetTruePosition() - a).magnitude;
                if (run == 0) fast = d; else normal = d;
            }
            Log(fast > normal * 1.2f ? $"diag: OK sugar rush walks farther ({fast:0.00} vs {normal:0.00} in 0.6 s)" : $"diag: FAIL sugar rush {fast:0.00} vs {normal:0.00}");

            // A meeting ends the event and gives the names back.
            HostRoll(6);
            yield return new WaitForSeconds(0.5f);
            try { lp.CmdReportDeadBody(null); } catch { }
            t0 = Time.time;
            while (MeetingHud.Instance == null && Time.time - t0 < 15f) yield return null;
            yield return new WaitForSeconds(1.5f);
            int shown = PlayerControl.AllPlayerControls.ToArray().Count(p => p?.cosmetics?.nameText != null && p.cosmetics.nameText.gameObject.activeSelf);
            Log(Current == 0 && reminder == null && shown == PlayerControl.AllPlayerControls.Count
                ? $"diag: OK meeting ends the event ({shown} names back)" : $"diag: FAIL after the meeting event {Current}, names {shown}");
            Log(rollPending ? "diag: OK next roll armed for after the meeting" : "diag: FAIL no roll armed");
            yield return new WaitForSeconds(0.5f);
            if (!chained) Log("diag: all done");
        }

        private static bool diagWalk;

        // The freeplay dummies stand all over the ship: gather them in a ring around the player for the photos.
        private static void DiagGatherDummies(PlayerControl lp) {
            var dummies = PlayerControl.AllPlayerControls.ToArray().Where(p => p != null && p != lp && p.isDummy).ToList();
            Vector2 c = lp.GetTruePosition();
            for (int i = 0; i < dummies.Count; i++) {
                float a = i * Mathf.PI * 2f / dummies.Count;
                try { dummies[i].NetTransform.SnapTo(c + new Vector2(Mathf.Cos(a) * 1.8f, Mathf.Sin(a) * 1.2f)); } catch { }
            }
        }

        [HarmonyPatch(typeof(PlayerPhysics), nameof(PlayerPhysics.FixedUpdate))]
        private static class DiagWalkPatch {
            public static bool Prepare() => DiagMode == "events" || DiagMode == "all";
            [HarmonyPriority(Priority.First)]
            public static void Postfix(PlayerPhysics __instance) {
                if (!diagWalk || __instance == null || !__instance.AmOwner || __instance.body == null) return;
                if (__instance.myPlayer != PlayerControl.LocalPlayer) return;
                __instance.body.velocity = new Vector2(2.5f, 0f);
            }
        }
    }
}
