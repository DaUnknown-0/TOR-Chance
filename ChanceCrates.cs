// TOR Chance Modifier - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * ChanceCrates: once per round a glowing "?" gift crate appears on a random vent. Every living
 * player sees it; whoever walks into it first opens it and gets a random prize, and everyone reads who it was and what
 * came out ("Lena opened a Chance Crate: Sprint!"):
 *   1 Sprint       x1.5 speed for 10 s             4 Confetti   nothing, but a party
 *   2 Night Owl    x1.8 vision for 15 s            5 Snail      x0.6 speed for 8 s (the booby prize)
 *   3 Blink        off to a random vent
 * Network on the own callId 225 (see ChanceExtras), Sub 2: [2][0 spawn][crate][x][y] host -> all, [2][1 claim][crate] player -> host,
 * [2][2 open][crate][player][prize] host -> all. The host accepts the first claim of a living player who stands near
 * the crate. A meeting removes an unopened crate.
 * Options: 1154 "Chance Crates" (Modifier tab, default off), 1155 "Chance Crate Delay" (seconds after the round
 * starts, 10-60, default 20).
 * Diagnostics: CHANCE_PROTO_DIAG=crate (freeplay on the Skeld, screenshots in BepInEx/ChanceCrateShots).
 */

using System;
using System.Collections;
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
    internal static class ChanceCrates {
        internal const byte CallId = ChanceExtras.CallId;
        internal const byte SubCrate = 2;
        private const byte OpSpawn = 0, OpClaim = 1, OpOpen = 2;
        private const float Reach = 0.75f;

        internal static CustomOption OptEnabled;
        internal static CustomOption OptDelay;

        internal static readonly string DiagMode = Environment.GetEnvironmentVariable("CHANCE_PROTO_DIAG") ?? "";
        internal static readonly string[] Prizes = { "", "Sprint", "Night Owl", "Blink", "Confetti", "Snail" };
        private static readonly string[] Blurbs = { "", "fast for 10 s", "wide view for 15 s", "off to a random vent", "nothing, but what a party", "slow for 8 s" };
        private static readonly System.Random rng = new();

        // Crate state (every client).
        private static GameObject crate;
        private static byte crateId;
        private static Vector2 cratePos;
        private static float claimSentAt;
        // Host state.
        private static bool hostOpened;
        private static float spawnAt = -1f;
        private static byte nextId = 1;
        // Prize running on the local player.
        private static float speedMul = 1f, speedUntil, visionMul = 1f, visionUntil;
        internal static int LastPrize;
        internal static byte LastWinner = 255;
        private static Sprite crateSprite;
        private static GameObject note;

        internal static void CreateOptions() {
            OptEnabled = new CustomOption(1154, Types.Modifier, CustomOptionHolder.cs(Color.yellow, "Chance Crates"),
                new string[] { "Off", "On" }, "Off", null, true);
            OptDelay = CustomOption.Create(1155, Types.Modifier, "Chance Crate Delay", 20f, 10f, 60f, 5f, OptEnabled);
        }

        private static bool Enabled => OptEnabled != null && OptEnabled.getSelection() > 0;
        internal static bool CrateUp => crate != null;
        internal static float SpeedMultiplier => Time.time < speedUntil ? speedMul : 1f;
        internal static float VisionMultiplier => Time.time < visionUntil ? visionMul : 1f;

        // ------------------------------------------------------------------ host

        internal static void HostSpawn(Vector2? at = null) {
            if (AmongUsClient.Instance == null || !AmongUsClient.Instance.AmHost || ShipStatus.Instance == null) return;
            Vector2 pos;
            if (at.HasValue) pos = at.Value;
            else {
                var vents = ShipStatus.Instance.AllVents;
                if (vents == null || vents.Length == 0) return;
                pos = vents[rng.Next(vents.Length)].transform.position;
            }
            byte id = nextId++;
            if (nextId == 0) nextId = 1;
            Send(w => { w.Write(OpSpawn); w.Write(id); w.Write(pos.x); w.Write(pos.y); });
            hostOpened = false;
            Spawn(id, pos);
        }

        private static void HostClaim(PlayerControl who, byte id) {
            if (crate == null || id != crateId || hostOpened) return;
            if (!UnknownsNet.SenderNear(who, cratePos, Reach)) { Log($"claim by {who?.PlayerId} refused (too far)"); return; }
            hostOpened = true;
            byte prize = (byte)rng.Next(1, Prizes.Length);
            if (diagForcePrize != 0) prize = (byte)diagForcePrize;
            Send(w => { w.Write(OpOpen); w.Write(id); w.Write(who.PlayerId); w.Write(prize); });
            Open(id, who.PlayerId, prize);
        }

        private static void Send(Action<MessageWriter> body) {
            try {
                var w = AmongUsClient.Instance.StartRpcImmediately(PlayerControl.LocalPlayer.NetId, CallId, SendOption.Reliable, -1);
                w.Write(SubCrate);
                body(w);
                AmongUsClient.Instance.FinishRpcImmediately(w);
            } catch (Exception e) { Log($"send failed: {e.Message}"); }
        }

        // ------------------------------------------------------------------ every client

        private static void Spawn(byte id, Vector2 pos) {
            Despawn();
            crateId = id;
            cratePos = pos;
            claimSentAt = 0f;
            try {
                crateSprite ??= MakeCrateSprite(160, 200f);
                crate = new GameObject("ChanceCrate") { layer = 11 };
                crate.transform.position = new Vector3(pos.x, pos.y + 0.15f, pos.y / 1000f + 0.0005f);
                var sr = crate.AddComponent<SpriteRenderer>();
                sr.sprite = crateSprite;
                var glow = new GameObject("Glow") { layer = 11 };
                glow.transform.SetParent(crate.transform, false);
                glow.transform.localPosition = new Vector3(0f, 0f, 0.001f);
                glow.transform.localScale = Vector3.one * 1.35f;
                var gr = glow.AddComponent<SpriteRenderer>();
                gr.sprite = crateSprite;
                gr.color = new Color(1f, 0.85f, 0.2f, 0.35f);
            } catch (Exception e) { Log($"spawn visual: {e.Message}"); }
            Log($"crate {id} at {pos.x:0.0}/{pos.y:0.0}");
            if (HudManager.Instance != null)
                HudManager.Instance.StartCoroutine(CoNote("<color=#FFD23F>A Chance Crate appeared somewhere!</color>", 3f).WrapToIl2Cpp());
        }

        private static void Despawn() {
            if (crate != null) UnityEngine.Object.Destroy(crate);
            crate = null;
        }

        private static void Open(byte id, byte playerId, byte prize) {
            if (id != crateId) return;
            Despawn();
            LastPrize = prize; LastWinner = playerId;
            var who = Helpers.playerById(playerId);
            string name = who?.Data?.PlayerName ?? "Someone";
            Log($"crate {id} opened by {playerId}: {Prizes[prize]}");
            try { ChanceAssets.PlayChaos(0.5f); } catch { }
            if (HudManager.Instance != null)
                HudManager.Instance.StartCoroutine(CoNote($"<color=#FFD23F>{name}</color> opened a Chance Crate: <color=#FF8C00>{Prizes[prize]}!</color>\n<size=70%>{Blurbs[prize]}</size>", 3.5f).WrapToIl2Cpp());
            if (who != null && who.AmOwner && who == PlayerControl.LocalPlayer) GivePrize(who, prize);
        }

        private static void GivePrize(PlayerControl lp, byte prize) {
            switch (prize) {
                case 1: speedMul = 1.5f; speedUntil = Time.time + 10f; break;
                case 2: visionMul = 1.8f; visionUntil = Time.time + 15f; break;
                case 3: {
                    var vents = ShipStatus.Instance?.AllVents;
                    if (vents != null && vents.Length > 0 && !lp.inVent) lp.NetTransform.RpcSnapTo(ChanceExtras.FeetToTransform(lp, vents[rng.Next(vents.Length)].transform.position));
                    break;
                }
                case 5: speedMul = 0.6f; speedUntil = Time.time + 8f; break;
            }
        }

        private static void ResetLocal() { speedUntil = 0f; visionUntil = 0f; speedMul = visionMul = 1f; }

        private static IEnumerator CoNote(string text, float hold) {
            TextMeshPro t = null;
            try {
                if (note != null) UnityEngine.Object.Destroy(note);
                // Lower centre, between the player and the room name: at the top it lay over the HUD lines (version, ping)
                // and the task list.
                t = MakeText(HudManager.Instance.transform, "ChanceCrateNote", new Vector3(0f, -1.3f, -60f), 2.6f);
                note = t.transform.parent.gameObject;
                t.text = text;
            } catch (Exception e) { Log($"note: {e.Message}"); yield break; }
            var go = note;
            yield return new WaitForSeconds(hold);
            float f = 0f;
            while (f < 0.5f && go != null && t != null) { f += Time.deltaTime; t.alpha = 1f - f / 0.5f; yield return null; }
            if (go != null) UnityEngine.Object.Destroy(go);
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

        private static Sprite MakeCrateSprite(int size, float ppu) {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            var px = new Color32[size * size];
            float s = size, half = s * 0.36f, r = s * 0.08f, border = s * 0.035f, ribbon = s * 0.075f;
            var top = new Color(0.62f, 0.32f, 0.95f);
            var bottom = new Color(0.36f, 0.14f, 0.62f);
            var edge = new Color(0.12f, 0.05f, 0.20f);
            var gold = new Color(1f, 0.82f, 0.22f);
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++) {
                    float cx = x + 0.5f - s / 2f, cy = y + 0.5f - s / 2f + s * 0.04f;
                    float qx = Mathf.Abs(cx) - (half - r), qy = Mathf.Abs(cy) - (half - r);
                    float outside = new Vector2(Mathf.Max(qx, 0f), Mathf.Max(qy, 0f)).magnitude + Mathf.Min(Mathf.Max(qx, qy), 0f) - r;
                    Color c = new Color(0, 0, 0, 0);
                    // Bow on top: two gold loops.
                    float bx = Mathf.Abs(cx) - s * 0.11f, by = cy - half - s * 0.06f;
                    bool bow = (bx * bx) / (s * s * 0.010f) + (by * by) / (s * s * 0.0045f) < 1f;
                    if (outside < 0.5f) {
                        c = Color.Lerp(bottom, top, Mathf.InverseLerp(-half, half, cy));
                        if (Mathf.Abs(cx) < ribbon || Mathf.Abs(cy - half * 0.35f) < ribbon * 0.8f) c = gold;
                        // "?" in the lower panel: a ring with a gap and a dot.
                        float qcx = cx - half * 0.5f, qcy = cy + half * 0.38f;
                        float d = new Vector2(qcx, qcy - s * 0.03f).magnitude;
                        bool ring = d > s * 0.045f && d < s * 0.085f && !(qcy < s * 0.0f && qcx < 0f);
                        bool stem = Mathf.Abs(qcx) < s * 0.02f && qcy < -s * 0.04f && qcy > -s * 0.09f;
                        bool dot = new Vector2(qcx, qcy + s * 0.13f).magnitude < s * 0.022f;
                        if (ring || stem || dot) c = Color.white;
                        if (outside > -border) c = edge;
                        c.a = Mathf.Clamp01(0.5f - outside);
                    } else if (bow) {
                        c = gold;
                    } else if (outside < s * 0.03f) {
                        c = new Color(0f, 0f, 0f, 0.35f * (1f - outside / (s * 0.03f)));
                    }
                    px[y * size + x] = c;
                }
            tex.SetPixels32(px);
            tex.Apply(false, false);
            tex.hideFlags |= HideFlags.HideAndDontSave;
            var sp = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), ppu);
            sp.hideFlags |= HideFlags.HideAndDontSave;
            return sp;
        }

        // ------------------------------------------------------------------ patches

        [HarmonyPatch(typeof(HudManager), nameof(HudManager.Update))]
        private static class TickPatch {
            public static void Postfix() {
                try {
                    // Bob and pulse.
                    if (crate != null) {
                        float b = Mathf.Sin(Time.time * 3f) * 0.06f;
                        crate.transform.position = new Vector3(cratePos.x, cratePos.y + 0.15f + b, cratePos.y / 1000f + 0.0005f);
                        crate.transform.localScale = Vector3.one * (1f + Mathf.Sin(Time.time * 5f) * 0.04f);
                    }
                    var lp = PlayerControl.LocalPlayer;
                    // Touch: the local player walks into the crate.
                    if (crate != null && lp != null && lp.Data != null && !lp.Data.IsDead && !lp.inVent && MeetingHud.Instance == null
                        && Vector2.Distance(lp.GetTruePosition(), cratePos) < Reach && Time.time - claimSentAt > 1f) {
                        claimSentAt = Time.time;
                        if (AmongUsClient.Instance.AmHost) HostClaim(lp, crateId);
                        else Send(w => { w.Write(OpClaim); w.Write(crateId); });
                    }
                    // Host: spawn once per round after the delay.
                    if (spawnAt > 0f && AmongUsClient.Instance != null && AmongUsClient.Instance.AmHost && Enabled) {
                        bool gameplay = ShipStatus.Instance != null && lp != null && MeetingHud.Instance == null
                                        && ExileController.Instance == null && IntroCutscene.Instance == null;
                        if (!gameplay) return;
                        if (Time.time >= spawnAt) { spawnAt = -1f; HostSpawn(); }
                    }
                } catch (Exception e) { Log($"tick: {e.Message}"); }
            }
        }

        [HarmonyPatch(typeof(PlayerPhysics), nameof(PlayerPhysics.FixedUpdate))]
        private static class SpeedPatch {
            [HarmonyPriority(Priority.Last)]
            public static void Postfix(PlayerPhysics __instance) {
                if (speedUntil == 0f || !__instance.AmOwner || __instance.body == null || __instance.myPlayer == null) return;
                if (__instance.myPlayer != PlayerControl.LocalPlayer || !__instance.myPlayer.CanMove) return;
                float m = SpeedMultiplier;
                if (m != 1f) __instance.body.velocity *= m;
            }
        }

        [HarmonyPatch(typeof(ShipStatus), nameof(ShipStatus.CalculateLightRadius))]
        private static class VisionPatch {
            [HarmonyPriority(Priority.Last)]
            public static void Postfix(ref float __result, [HarmonyArgument(0)] NetworkedPlayerInfo player) {
                if (visionUntil == 0f || player == null || PlayerControl.LocalPlayer == null || player.PlayerId != PlayerControl.LocalPlayer.PlayerId) return;
                __result *= VisionMultiplier;
            }
        }

        private static float Delay => OptDelay != null ? OptDelay.getFloat() : 20f;

        [HarmonyPatch(typeof(IntroCutscene), nameof(IntroCutscene.OnDestroy))]
        private static class IntroPatch {
            public static void Postfix() => spawnAt = Time.time + Delay;
        }

        // Unity time does not stop during a meeting, so the delay starts when the meeting starts and gets the exile
        // scene added on top; the tick also waits for gameplay before spawning.
        [HarmonyPatch(typeof(MeetingHud), nameof(MeetingHud.Start))]
        private static class MeetingPatch {
            public static void Postfix() {
                Despawn();
                ResetLocal();
                spawnAt = Time.time + Delay + 12f;
            }
        }

        [HarmonyPatch(typeof(RPCProcedure), nameof(RPCProcedure.resetVariables))]
        private static class ResetPatch {
            public static void Postfix() { Despawn(); ResetLocal(); spawnAt = -1f; }
        }

        [HarmonyPatch(typeof(AmongUsClient), nameof(AmongUsClient.OnGameEnd))]
        private static class GameEndPatch {
            public static void Postfix() { Despawn(); ResetLocal(); spawnAt = -1f; }
        }

        /// <summary>A Sub 2 packet (the sub byte is already read, see ChanceExtras). Claims go to the host,
        /// everything else only comes from the host.</summary>
        internal static void Receive(PlayerControl sender, MessageReader reader) {
            byte op = reader.ReadByte();
            byte id = reader.ReadByte();
            if (op == OpClaim) {
                if (AmongUsClient.Instance.AmHost) HostClaim(sender, id);
                return;
            }
            if (!UnknownsNet.SenderIsHost(sender)) { Log($"rejected crate op {op} from non-host {sender?.PlayerId}"); return; }
            if (op == OpSpawn) Spawn(id, new Vector2(reader.ReadSingle(), reader.ReadSingle()));
            else if (op == OpOpen) {
                byte pid = reader.ReadByte();
                byte prize = reader.ReadByte();
                if (prize >= 1 && prize < Prizes.Length) Open(id, pid, prize);
            }
        }

        // ------------------------------------------------------------------ diagnostics

        private static void Log(string s) => ChancePlugin.Logger?.LogInfo("[ChanceCrates] " + s);
        private static int diagForcePrize;

        [HarmonyPatch(typeof(MainMenuManager), nameof(MainMenuManager.Start))]
        private static class DiagMenuPatch {
            private static bool fired;
            public static bool Prepare() => DiagMode == "crate";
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
            string dir = Path.Combine(BepInEx.Paths.BepInExRootPath, "ChanceCrateShots");
            Directory.CreateDirectory(dir);
            var lp = PlayerControl.LocalPlayer;
            Vector2 home = lp.GetTruePosition();

            // Option off: the round timer spawns nothing.
            OptEnabled.updateSelection(0, false);
            spawnAt = Time.time + 0.2f;
            yield return new WaitForSeconds(0.6f);
            Log(!CrateUp ? "diag: OK option off spawns no crate" : "diag: FAIL crate without the option");
            spawnAt = -1f;

            // Option on: the round timer spawns a crate on a vent.
            OptEnabled.updateSelection(1, false);
            spawnAt = Time.time + 0.2f;
            yield return new WaitForSeconds(0.6f);
            bool onVent = CrateUp && ShipStatus.Instance.AllVents.Any(v => Vector2.Distance(v.transform.position, cratePos) < 0.01f);
            Log(onVent ? $"diag: OK round timer spawned crate {crateId} on a vent ({cratePos.x:0.0}/{cratePos.y:0.0})" : "diag: FAIL no crate on a vent");

            // Every prize once: crate next to the player, the player walks into it.
            for (int prize = 1; prize <= 5; prize++) {
                lp.NetTransform.RpcSnapTo(ChanceExtras.FeetToTransform(lp, home));
                yield return new WaitForSeconds(0.3f);
                diagForcePrize = prize;
                ResetLocal();
                Vector2 spot = home + new Vector2(1.6f, 0f);
                HostSpawn(spot);
                yield return new WaitForSeconds(0.6f);
                if (prize == 1) {
                    ScreenCapture.CaptureScreenshot(Path.Combine(dir, "crate_spawned.png"));
                }
                float light0 = ShipStatus.Instance.CalculateLightRadius(lp.Data);
                Vector2 before = lp.GetTruePosition();
                if (CrateUp) lp.NetTransform.RpcSnapTo(spot);   // walk into it
                t0 = Time.time;
                while (CrateUp && Time.time - t0 < 3f) yield return null;
                yield return new WaitForSeconds(0.4f);
                if (prize == 1) ScreenCapture.CaptureScreenshot(Path.Combine(dir, "crate_opened.png"));
                float light1 = ShipStatus.Instance.CalculateLightRadius(lp.Data);
                bool ok = !CrateUp && LastPrize == prize && LastWinner == lp.PlayerId && prize switch {
                    1 => Mathf.Approximately(SpeedMultiplier, 1.5f),
                    2 => light1 > light0 * 1.7f,
                    3 => (lp.GetTruePosition() - spot).magnitude > 0.5f,
                    5 => Mathf.Approximately(SpeedMultiplier, 0.6f),
                    _ => true,
                };
                Log($"diag: {(ok ? "OK" : "FAIL")} prize {prize} {Prizes[prize]}: crate gone {!CrateUp}, winner {LastWinner}, speed x{SpeedMultiplier:0.00}, light {light0:0.00} -> {light1:0.00}");
                if (prize == 3) ScreenCapture.CaptureScreenshot(Path.Combine(dir, "crate_blink.png"));
                yield return new WaitForSeconds(1.5f);
            }
            diagForcePrize = 0;

            // A dummy far away cannot open it; a meeting removes an unopened crate.
            var dummy = PlayerControl.AllPlayerControls.ToArray().FirstOrDefault(p => p != null && p != lp && p.Data != null && !p.Data.IsDead);
            lp.NetTransform.RpcSnapTo(ChanceExtras.FeetToTransform(lp, home));
            yield return new WaitForSeconds(0.3f);
            HostSpawn(home + new Vector2(0f, -8f));
            yield return new WaitForSeconds(0.3f);
            if (dummy != null) {
                HostClaim(dummy, crateId);
                Log(CrateUp ? "diag: OK far claim refused" : "diag: FAIL far claim opened the crate");
            }
            try { lp.CmdReportDeadBody(null); } catch { }
            t0 = Time.time;
            while (MeetingHud.Instance == null && Time.time - t0 < 15f) yield return null;
            yield return new WaitForSeconds(1f);
            Log(!CrateUp && SpeedMultiplier == 1f ? "diag: OK meeting removes the crate and the prize" : "diag: FAIL crate or prize survives the meeting");
            Log(spawnAt > 0f ? "diag: OK next crate armed for after the meeting" : "diag: FAIL no crate armed");
            yield return new WaitForSeconds(0.5f);
            if (!chained) Log("diag: all done");
        }
    }
}
