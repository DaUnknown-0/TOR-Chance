// TOR Chance Modifier - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * ChanceTwists: a random twist for a meeting. When a meeting opens, the host may roll one
 * Meeting Twist; everyone with the mod sees a banner over the meeting ("MEETING TWIST / Overtime / +30 s to vote")
 * and a reminder line under the title for the rest of the meeting.
 *   1 Secret Ballot    votes are anonymous this meeting (grey vote icons)
 *   2 Overtime         +30 s on the meeting clock
 *   3 Lightning Round  the meeting is 40 % shorter (only with a voting time limit)
 *   4 Musical Plates   the vote plates are shuffled, find your friends again
 *   5 Mystery Plates   no names on the plates, only the colours
 * The host rolls and sends [225][1][twist][seed] (seed = plate order, identical on every client). The meeting clock
 * is driven by the host, so Overtime and Lightning Round count for everyone; the others only change what each
 * client shows. The twist ends with the meeting.
 * Options: 1152 "Meeting Twists" (Modifier tab, default off), 1153 "Meeting Twist Chance %" (default 50).
 * Diagnostics: CHANCE_PROTO_DIAG=twists (freeplay on the Skeld, one meeting, every twist once, screenshots in
 * BepInEx/ChanceTwistShots).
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
    internal static class ChanceTwists {
        // Shared callId of the round and meeting extras (see ChanceExtras): [225][sub][payload]. Sub 1 = Meeting Twist.
        internal const byte CallId = ChanceExtras.CallId;
        internal const byte SubTwist = 1;

        internal static CustomOption OptEnabled;
        internal static CustomOption OptChance;

        internal static readonly string DiagMode = Environment.GetEnvironmentVariable("CHANCE_PROTO_DIAG") ?? "";

        internal static readonly string[] Names = { "", "Secret Ballot", "Overtime", "Lightning Round", "Musical Plates", "Mystery Plates" };
        private static readonly string[] Blurbs = {
            "", "all votes are anonymous", "+30 s to talk and vote", "40 % less time, hurry up",
            "the plates got shuffled", "no names, only colours" };
        private static readonly System.Random rng = new();

        internal static int Current;               // twist of the running meeting, 0 = none
        private static int pendingTwist, pendingSeed;   // received/rolled, applied once the meeting HUD is up
        private static bool rollArmed;             // host: roll once for this meeting
        private static float rollAt;
        private static GameObject banner, reminder;
        private static TextMeshPro reminderText;
        private static readonly Dictionary<byte, Vector3> platePos = new();
        internal static bool diagNoAutoRoll;

        internal static void CreateOptions() {
            OptEnabled = new CustomOption(1152, Types.Modifier, CustomOptionHolder.cs(Color.yellow, "Meeting Twists"),
                new string[] { "Off", "On" }, "Off", null, true);
            OptChance = CustomOption.Create(1153, Types.Modifier, "Meeting Twist Chance %", 50f, 10f, 100f, 10f, OptEnabled);
        }

        private static bool Enabled => OptEnabled != null && OptEnabled.getSelection() > 0;

        // The value MeetingHud itself counts with. Not GameOptionsManager.CurrentGameOptions: the two can differ
        // (freeplay), and Lightning Round would then cut the wrong share of the meeting.
        private static float VotingTime {
            get { try { return GameManager.Instance.LogicOptions.Cast<LogicOptionsNormal>().GetVotingTime(); } catch { return 0f; } }
        }

        // ------------------------------------------------------------------ host side

        /// <summary>Host: roll (or force) a twist for the open meeting and tell everyone. force 0 = by option chance.</summary>
        internal static void HostRoll(int force = 0) {
            if (AmongUsClient.Instance == null || !AmongUsClient.Instance.AmHost || PlayerControl.LocalPlayer == null) return;
            int tw = force;
            if (tw == 0) {
                if (!Enabled) return;
                float chance = OptChance != null ? OptChance.getFloat() : 50f;
                if (rng.NextDouble() * 100.0 >= chance) { Log($"no twist this meeting (chance {chance:0}%)"); return; }
                tw = rng.Next(1, Names.Length);
                if (tw == 3 && VotingTime <= 0f) tw = 2;   // unlimited voting time: nothing to shorten
            }
            int seed = rng.Next();
            try {
                var w = AmongUsClient.Instance.StartRpcImmediately(PlayerControl.LocalPlayer.NetId, CallId, SendOption.Reliable, -1);
                w.Write(SubTwist);
                w.Write((byte)tw);
                w.Write(seed);
                AmongUsClient.Instance.FinishRpcImmediately(w);
            } catch (Exception e) { Log($"send failed: {e.Message}"); }
            pendingTwist = tw; pendingSeed = seed;   // the host does not receive its own RPC
        }

        // ------------------------------------------------------------------ every client

        private static void Apply(int tw, int seed) {
            var mh = MeetingHud.Instance;
            if (mh == null) return;
            Clear();
            Current = tw;
            Log($"twist {tw} {Names[tw]}");
            try { ChanceAssets.PlayChaos(0.5f); } catch { }
            switch (tw) {
                case 2:
                    mh.discussionTimer -= 30f;
                    break;
                case 3:
                    if (VotingTime > 0f) mh.discussionTimer += VotingTime * 0.4f;
                    break;
                case 4: {
                    // By player id, not by array order: the array differs between clients, the ids do not.
                    var plates = mh.playerStates.ToArray().Where(p => p != null).OrderBy(p => p.TargetPlayerId).ToList();
                    var spots = plates.Select(p => p.transform.localPosition).ToList();
                    for (int i = 0; i < plates.Count; i++) platePos[plates[i].TargetPlayerId] = spots[i];
                    // Sattolo shuffle (one single cycle), so every plate moves: a plain shuffle leaves three plates
                    // where they were one time in six.
                    var r = new System.Random(seed);
                    var order = Enumerable.Range(0, plates.Count).ToArray();
                    for (int i = order.Length - 1; i > 0; i--) { int j = r.Next(i); (order[i], order[j]) = (order[j], order[i]); }
                    for (int i = 0; i < plates.Count; i++) plates[i].transform.localPosition = spots[order[i]];
                    break;
                }
            }
            mh.StartCoroutine(CoBanner(tw).WrapToIl2Cpp());
        }

        internal static void Clear() {
            if (Current == 4 && MeetingHud.Instance != null) {
                foreach (var p in MeetingHud.Instance.playerStates)
                    if (p != null && platePos.TryGetValue(p.TargetPlayerId, out var pos)) p.transform.localPosition = pos;
            }
            if (Current == 5 && MeetingHud.Instance != null) {
                foreach (var p in MeetingHud.Instance.playerStates) {
                    var info = p != null ? GameData.Instance?.GetPlayerById(p.TargetPlayerId) : null;
                    if (info != null && p.NameText != null) p.NameText.text = info.PlayerName;
                }
            }
            platePos.Clear();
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

        private static IEnumerator CoBanner(int tw) {
            var mh = MeetingHud.Instance;
            TextMeshPro t = null;
            try {
                if (banner != null) UnityEngine.Object.Destroy(banner);
                t = MakeText(mh.transform, "ChanceTwistBanner", new Vector3(0f, 0.2f, -40f), 4.5f);
                banner = t.transform.parent.gameObject;
                t.text = $"<size=55%><color=#FF8C00>MEETING TWIST</color></size>\n<color=#FFD23F>{Names[tw]}</color>\n<size=45%>{Blurbs[tw]}</size>";
                t.outlineWidth = 0.25f;
                t.outlineColor = Color.black;

                reminderText = MakeText(mh.transform, "ChanceTwistReminder", new Vector3(0f, 1.9f, -40f), 1.6f);
                reminder = reminderText.transform.parent.gameObject;
                reminderText.text = $"<color=#FF8C00>Twist:</color> <color=#FFD23F>{Names[tw]}</color> <size=80%>({Blurbs[tw]})</size>";
            } catch (Exception e) { Log($"banner: {e.Message}"); yield break; }

            var go = banner;
            float f = 0f;
            while (f < 0.25f && go != null) { f += Time.deltaTime; go.transform.localScale = Vector3.one * Mathf.Lerp(0.3f, 1f, f / 0.25f); yield return null; }
            yield return new WaitForSeconds(2.8f);
            f = 0f;
            while (f < 0.5f && go != null && t != null) { f += Time.deltaTime; t.alpha = 1f - f / 0.5f; yield return null; }
            if (go != null) UnityEngine.Object.Destroy(go);
        }

        // ------------------------------------------------------------------ patches

        // Secret Ballot: the game (and TOR's vote icons) ask the options whether votes are anonymous.
        [HarmonyPatch(typeof(LogicOptionsNormal), nameof(LogicOptionsNormal.GetAnonymousVotes))]
        private static class AnonymousPatch {
            public static void Postfix(ref bool __result) {
                if (Current == 1 && MeetingHud.Instance != null) __result = true;
            }
        }

        [HarmonyPatch(typeof(MeetingHud), nameof(MeetingHud.Start))]
        private static class MeetingStartPatch {
            public static void Postfix() {
                Clear();
                rollArmed = !diagNoAutoRoll;
                rollAt = Time.time + 1.0f;   // after the other mods have laid out the plates
            }
        }

        [HarmonyPatch(typeof(MeetingHud), nameof(MeetingHud.Update))]
        private static class MeetingTickPatch {
            [HarmonyPriority(Priority.Last)]
            public static void Postfix(MeetingHud __instance) {
                try {
                    if (rollArmed && Time.time >= rollAt && AmongUsClient.Instance != null && AmongUsClient.Instance.AmHost) {
                        rollArmed = false;
                        HostRoll();
                    }
                    if (pendingTwist != 0 && __instance.state != MeetingHud.VoteStates.Animating) {
                        int tw = pendingTwist; pendingTwist = 0;
                        Apply(tw, pendingSeed);
                    }
                    // Mystery Plates: written every frame after TOR has rebuilt the names.
                    if (Current == 5 && __instance.state != MeetingHud.VoteStates.Results && __instance.state != MeetingHud.VoteStates.Proceeding)
                        foreach (var p in __instance.playerStates)
                            if (p != null && p.NameText != null && p.NameText.text != "???") p.NameText.text = "???";
                } catch (Exception e) { pendingTwist = 0; Log($"tick: {e.Message}"); }
            }
        }

        // The results show the real names again (the reveal is part of the joke).
        [HarmonyPatch(typeof(MeetingHud), nameof(MeetingHud.PopulateResults))]
        private static class ResultsPatch {
            public static void Postfix(MeetingHud __instance) {
                if (Current != 5) return;
                foreach (var p in __instance.playerStates) {
                    var info = p != null ? GameData.Instance?.GetPlayerById(p.TargetPlayerId) : null;
                    if (info != null) p.NameText.text = info.PlayerName;
                }
            }
        }

        // Close, not OnDestroy: MeetingHud inherits OnDestroy from the generic DestroyableSingleton base.
        [HarmonyPatch(typeof(MeetingHud), nameof(MeetingHud.Close))]
        private static class MeetingEndPatch {
            public static void Postfix() { Current = 0; platePos.Clear(); pendingTwist = 0; rollArmed = false; reminder = null; reminderText = null; banner = null; }
        }

        /// <summary>A Sub 1 packet (the sub byte is already read, see ChanceExtras).</summary>
        internal static void Receive(PlayerControl sender, MessageReader reader) {
            if (!UnknownsNet.SenderIsHost(sender)) { Log($"rejected twist from non-host {sender?.PlayerId}"); return; }
            int tw = reader.ReadByte();
            int seed = reader.ReadInt32();
            if (tw >= 1 && tw < Names.Length) { pendingTwist = tw; pendingSeed = seed; }
        }

        // ------------------------------------------------------------------ diagnostics

        private static void Log(string s) => ChancePlugin.Logger?.LogInfo("[ChanceTwists] " + s);

        [HarmonyPatch(typeof(MainMenuManager), nameof(MainMenuManager.Start))]
        private static class DiagMenuPatch {
            private static bool fired;
            public static bool Prepare() => DiagMode == "twists";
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
            string dir = Path.Combine(BepInEx.Paths.BepInExRootPath, "ChanceTwistShots");
            Directory.CreateDirectory(dir);
            var lp = PlayerControl.LocalPlayer;

            // Meeting 1 with the option on at 100 %: the automatic roll picks a twist.
            OptEnabled.updateSelection(1, false);
            OptChance.updateSelection(OptChance.selections.Length - 1, false);
            try { lp.CmdReportDeadBody(null); } catch (Exception e) { Log($"diag: FAIL report {e.Message}"); }
            t0 = Time.time;
            while (MeetingHud.Instance == null && Time.time - t0 < 15f) yield return null;
            var mh = MeetingHud.Instance;
            if (mh == null) { Log("diag: FAIL no meeting"); Log("diag: all done"); yield break; }
            t0 = Time.time;
            while (Current == 0 && Time.time - t0 < 10f) yield return null;
            Log(Current != 0 ? $"diag: OK automatic roll picked {Current} {Names[Current]}" : "diag: FAIL no automatic twist");
            Log($"diag: info meeting clock voting time {VotingTime:0}, current options {GameOptionsManager.Instance.CurrentGameOptions.GetInt(AmongUs.GameOptions.Int32OptionNames.VotingTime)} (normal options {GameOptionsManager.Instance.currentNormalGameOptions.VotingTime}, discussion {GameOptionsManager.Instance.CurrentGameOptions.GetInt(AmongUs.GameOptions.Int32OptionNames.DiscussionTime)}), discussion timer {mh.discussionTimer:0.0}, state {mh.state}, timer text {mh.TimerText?.text}");
            yield return new WaitForSeconds(1.5f);

            // Option off: no roll.
            Clear();
            OptEnabled.updateSelection(0, false);
            HostRoll();
            yield return null; yield return null;
            Log(Current == 0 && pendingTwist == 0 ? "diag: OK option off rolls nothing" : $"diag: FAIL option off rolled {Current}/{pendingTwist}");
            OptEnabled.updateSelection(1, false);

            for (int tw = 2; tw <= 5; tw++) {
                Clear();
                var before = mh.playerStates.ToArray().Where(p => p != null).ToDictionary(p => p.TargetPlayerId, p => p.transform.localPosition);
                float timerBefore = mh.discussionTimer;
                HostRoll(tw);
                t0 = Time.time;
                while (Current != tw && Time.time - t0 < 3f) yield return null;
                float timerAfter = mh.discussionTimer;
                yield return new WaitForSeconds(0.9f);
                ScreenCapture.CaptureScreenshot(Path.Combine(dir, $"twist{tw}_{Names[tw].Replace(" ", "")}.png"));
                yield return new WaitForSeconds(0.3f);
                bool ok;
                string detail;
                switch (tw) {
                    case 2:
                        ok = timerAfter - timerBefore < -29f;
                        detail = $"clock {timerBefore:0.0} -> {timerAfter:0.0}";
                        break;
                    case 3:
                        ok = VotingTime <= 0f || timerAfter - timerBefore > VotingTime * 0.39f;
                        detail = $"clock {timerBefore:0.0} -> {timerAfter:0.0} (voting {VotingTime:0})";
                        break;
                    case 4: {
                        int moved = mh.playerStates.ToArray().Count(p => p != null && before.TryGetValue(p.TargetPlayerId, out var b) && (p.transform.localPosition - b).magnitude > 0.1f);
                        ok = moved >= 2;
                        detail = $"{moved} of {before.Count} plates moved";
                        break;
                    }
                    default: {
                        int hidden = mh.playerStates.ToArray().Count(p => p?.NameText != null && p.NameText.text == "???");
                        ok = hidden == mh.playerStates.Length;
                        detail = $"{hidden} of {mh.playerStates.Length} names hidden";
                        break;
                    }
                }
                bool shown = reminderText != null && reminderText.text.Contains(Names[tw]);
                Log($"diag: {(ok && shown ? "OK" : "FAIL")} twist {tw} {Names[tw]}: {detail}, reminder {(shown ? "shown" : "missing")}");
                if (tw == 4) {
                    Clear();
                    int back = mh.playerStates.ToArray().Count(p => p != null && before.TryGetValue(p.TargetPlayerId, out var b) && (p.transform.localPosition - b).magnitude < 0.01f);
                    Log(back == before.Count ? "diag: OK plates back in place after the twist" : $"diag: FAIL only {back} plates back");
                }
                yield return new WaitForSeconds(1.5f);
            }

            // Secret Ballot last: everyone votes, the results must show grey icons.
            Clear();
            bool anonBefore = GameManager.Instance.LogicOptions.GetAnonymousVotes();
            HostRoll(1);
            t0 = Time.time;
            while (Current != 1 && Time.time - t0 < 3f) yield return null;
            bool anonNow = GameManager.Instance.LogicOptions.GetAnonymousVotes();
            Log(!anonBefore && anonNow ? "diag: OK secret ballot makes the votes anonymous" : $"diag: FAIL anonymous {anonBefore} -> {anonNow}");
            yield return new WaitForSeconds(0.9f);
            ScreenCapture.CaptureScreenshot(Path.Combine(dir, "twist1_SecretBallot.png"));
            // Skip the rest of the discussion, then everyone votes for the first dummy.
            float disc = 0f;
            try { disc = GameOptionsManager.Instance.CurrentGameOptions.GetInt(AmongUs.GameOptions.Int32OptionNames.DiscussionTime); } catch { }
            if (mh.discussionTimer < disc) mh.discussionTimer = disc;
            t0 = Time.time;
            while (mh.state == MeetingHud.VoteStates.Discussion || mh.state == MeetingHud.VoteStates.Animating) {
                if (Time.time - t0 > 20f) break;
                yield return null;
            }
            var target = mh.playerStates.ToArray().FirstOrDefault(p => p != null && p.TargetPlayerId != lp.PlayerId);
            byte targetId = target != null ? target.TargetPlayerId : (byte)253;
            foreach (var p in mh.playerStates.ToArray()) {
                if (p == null) continue;
                try { mh.CmdCastVote(p.TargetPlayerId, targetId); } catch (Exception e) { Log($"vote {p.TargetPlayerId}: {e.Message}"); }
            }
            t0 = Time.time;
            while (mh != null && mh.state != MeetingHud.VoteStates.Results && Time.time - t0 < 15f) yield return null;
            yield return new WaitForSeconds(2.5f);
            ScreenCapture.CaptureScreenshot(Path.Combine(dir, "twist1_results.png"));
            Log(mh != null && mh.state == MeetingHud.VoteStates.Results ? "diag: OK votes counted with the secret ballot (see twist1_results.png)" : $"diag: FAIL no results, state {mh?.state}");
            yield return new WaitForSeconds(0.5f);
            if (!chained) Log("diag: all done");
        }
    }
}
