// TOR Chance Modifier - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

global using Il2CppInterop.Runtime;
global using Il2CppInterop.Runtime.Attributes;
global using Il2CppInterop.Runtime.InteropTypes;
global using Il2CppInterop.Runtime.InteropTypes.Arrays;
global using Il2CppInterop.Runtime.Injection;

using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using TheOtherRoles;
using UnityEngine;
using Types = TheOtherRoles.CustomOption.CustomOptionType;

namespace TOR_ChanceModifier {
    [BepInPlugin(Id, "TOR - Unknown Chaos", VersionString)]
    [BepInDependency("me.eisbison.theotherroles")]
    [BepInProcess("Among Us.exe")]
    public class ChancePlugin : BasePlugin {
        public const string Id = "com.tormod.chancemodifier";
        public const string VersionString = "1.4.0.3";
        public static System.Version Version = System.Version.Parse(VersionString);

        public static BepInEx.Logging.ManualLogSource Logger;

        // Vote-Diagnose-Logging (P0.5): defaultet AUS, ohne Rebuild umschaltbar. Von
        // ChanceVoteMultiplierPatch.DebugVotes gelesen.
        public static ConfigEntry<bool> VoteLogging;

        internal static HarmonyLib.Harmony Harmony = new HarmonyLib.Harmony(Id);

        public override void Load() {
            Logger = Log;

            // Check if this mod is enabled.
            var enabled = Config.Bind("General", "Enabled", true, "Enable this mod");
            VoteLogging = Config.Bind("Debug", "VoteLogging", false,
                "Log per-voter vote multiplier diagnostics each meeting (default off).");

            // Im Mod-Manager registrieren — auch wenn deaktiviert, damit der Mod dort sichtbar
            // bleibt und wieder aktiviert werden kann. RuntimeEnabled spiegelt den echten Ladezustand.
            try {
                var modData = new System.Collections.Generic.Dictionary<string, object> {
                    { "Guid", Id },
                    { "Name", "TOR - Unknown Chaos" },
                    { "Version", Version },
                    { "RepositoryOwner", "DaUnknown-0" },
                    { "RepositoryName", "TOR-Chance" },
                    { "ButtonColor", Color.yellow },
                    { "Enabled", enabled },
                    { "RuntimeEnabled", enabled.Value }
                };
                AppDomain.CurrentDomain.SetData($"ModManager.RegisteredMod.{Id}", modData);
                Logger.LogInfo($"Registered ChanceMod in Mod Manager registry (runtime={enabled.Value}).");
            } catch (System.Exception ex) {
                Logger.LogError($"Failed to register ChanceMod: {ex}");
            }

            // Early return wenn deaktiviert (Registrierung ist oben bereits erfolgt).
            if (!enabled.Value) {
                Logger.LogInfo("ChanceMod is disabled in config — skipping load.");
                return;
            }

            // Every option created from here to ChanceCrates is this mod's (HostOptionGate).
            var optionsBefore = HostOptionGate.Snapshot();

            // Create options here – TOR has already called CustomOptionHolder.Load()
            string[] rates     = CustomOptionHolder.rates;
            string[] quantities = CustomOptionHolder.ratesModifier;

            ChanceOptions.modifierChance = CustomOption.Create(
                1110, Types.Modifier,
                CustomOptionHolder.cs(Color.yellow, "Chance"),
                rates, null, true);

            ChanceOptions.modifierChanceQuantity = CustomOption.Create(
                1111, Types.Modifier,
                CustomOptionHolder.cs(Color.yellow, "Chance Quantity"),
                quantities, ChanceOptions.modifierChance);

            ChanceOptions.modifierChanceSpeedMin = CustomOption.Create(
                1112, Types.Modifier, "Min Speed",
                0.5f, 0.25f, 3f, 0.25f, ChanceOptions.modifierChance, false, Chance.OnSpeedMinChanged);

            ChanceOptions.modifierChanceSpeedMax = CustomOption.Create(
                1113, Types.Modifier, "Max Speed",
                2.5f, 0.25f, 3f, 0.25f, ChanceOptions.modifierChance, false, Chance.OnSpeedMaxChanged);

            ChanceOptions.modifierChanceCooldownMin = CustomOption.Create(
                1114, Types.Modifier, "Min Kill Cooldown (Impostor roles)",
                5f, 2.5f, 60f, 2.5f, ChanceOptions.modifierChance, false, Chance.OnCooldownMinChanged);

            ChanceOptions.modifierChanceCooldownMax = CustomOption.Create(
                1115, Types.Modifier, "Max Kill Cooldown (Impostor roles)",
                60f, 2.5f, 60f, 2.5f, ChanceOptions.modifierChance, false, Chance.OnCooldownMaxChanged);

            ChanceOptions.modifierChanceTasksMin = CustomOption.Create(
                1116, Types.Modifier, "Min Tasks",
                1f, 1f, 10f, 1f, ChanceOptions.modifierChance, false, Chance.OnTasksMinChanged);

            ChanceOptions.modifierChanceTasksMax = CustomOption.Create(
                1117, Types.Modifier, "Max Tasks",
                10f, 1f, 10f, 1f, ChanceOptions.modifierChance, false, Chance.OnTasksMaxChanged);

            ChanceOptions.modifierChanceKillDeathChance = CustomOption.Create(
                1118, Types.Modifier, "Kill Success Chance %",
                30f, 0f, 100f, 5f, ChanceOptions.modifierChance);

            ChanceOptions.modifierChanceReportChance = CustomOption.Create(
                1126, Types.Modifier, "Auto-Report Chance % (per second)",
                10f, 0f, 100f, 5f, ChanceOptions.modifierChance);

            ChanceOptions.modifierChanceVisionMin = CustomOption.Create(
                1119, Types.Modifier, "Min Vision",
                0.25f, 0.25f, 5f, 0.25f, ChanceOptions.modifierChance, false, Chance.OnVisionMinChanged);

            ChanceOptions.modifierChanceVisionMax = CustomOption.Create(
                1120, Types.Modifier, "Max Vision",
                5f, 0.25f, 5f, 0.25f, ChanceOptions.modifierChance, false, Chance.OnVisionMaxChanged);

            ChanceOptions.modifierChanceVentChance = CustomOption.Create(
                1129, Types.Modifier, "Vent Access Chance %",
                0f, 0f, 100f, 5f, ChanceOptions.modifierChance);

            ChanceOptions.modifierChanceVoteMultMin = CustomOption.Create(
                1130, Types.Modifier, "Min Vote Multiplier",
                1f, 0f, 3f, 1f, ChanceOptions.modifierChance, false, Chance.OnVoteMultMinChanged);

            ChanceOptions.modifierChanceVoteMultMax = CustomOption.Create(
                1131, Types.Modifier, "Max Vote Multiplier",
                1f, 0f, 3f, 1f, ChanceOptions.modifierChance, false, Chance.OnVoteMultMaxChanged);

            ChanceOptions.modifierChanceKillDistanceMin = CustomOption.Create(
                1132, Types.Modifier, "Min Kill Distance",
                1f, 0.5f, 2.5f, 0.25f, ChanceOptions.modifierChance, false, Chance.OnKillDistanceMinChanged);

            ChanceOptions.modifierChanceKillDistanceMax = CustomOption.Create(
                1133, Types.Modifier, "Max Kill Distance",
                1.75f, 0.5f, 2.5f, 0.25f, ChanceOptions.modifierChance, false, Chance.OnKillDistanceMaxChanged);

            ChanceOptions.modifierChanceSabotageCdMin = CustomOption.Create(
                1134, Types.Modifier, "Min Sabotage Cooldown (Impostor)",
                5f, 0f, 60f, 5f, ChanceOptions.modifierChance, false, Chance.OnSabotageCdMinChanged);

            ChanceOptions.modifierChanceSabotageCdMax = CustomOption.Create(
                1135, Types.Modifier, "Max Sabotage Cooldown (Impostor)",
                30f, 0f, 60f, 5f, ChanceOptions.modifierChance, false, Chance.OnSabotageCdMaxChanged);

            ChanceOptions.modifierChanceActivationMode = new CustomOption(
                1121, Types.Modifier, "Activation Delay Mode",
                new string[] { "Immediate", "Delayed" }, "Delayed", ChanceOptions.modifierChance, false);

            // Tasks can only be trimmed at game start, so the task options are meaningless for a
            // delayed Chance. Re-parent them under the activation mode with invertedParent, which
            // shows a child only when the parent's selection is 0 ("Immediate").
            ChanceOptions.modifierChanceTasksMin.parent = ChanceOptions.modifierChanceActivationMode;
            ChanceOptions.modifierChanceTasksMin.invertedParent = true;
            ChanceOptions.modifierChanceTasksMax.parent = ChanceOptions.modifierChanceActivationMode;
            ChanceOptions.modifierChanceTasksMax.invertedParent = true;

            ChanceOptions.modifierChanceActivationUnit = new CustomOption(
                1122, Types.Modifier, "Activation Delay Unit",
                new string[] { "Meetings", "Seconds" }, "Meetings", ChanceOptions.modifierChanceActivationMode, false);

            ChanceOptions.modifierChanceActivationMeetings = CustomOption.Create(
                1123, Types.Modifier, "Activate After Meetings",
                1f, 0f, 10f, 1f, ChanceOptions.modifierChanceActivationUnit, false, null, "", true);

            ChanceOptions.modifierChanceActivationSeconds = CustomOption.Create(
                1124, Types.Modifier, "Activate After Seconds",
                30f, 0f, 600f, 5f, ChanceOptions.modifierChanceActivationUnit);

            ChanceOptions.chaosMode = new CustomOption(
                1125, Types.Modifier, "Chaos Mode (reroll roles each meeting)",
                new string[] { "Off", "On" }, "Off", null, true);

            ChanceOptions.chaosRolePool = new CustomOption(
                1127, Types.Modifier, "Chaos: Role Pool",
                new string[] { "All enabled roles", "Only roles already in play" }, "All enabled roles",
                ChanceOptions.chaosMode, false);

            ChanceOptions.chaosScope = new CustomOption(
                1128, Types.Modifier, "Chaos: Affected Players",
                new string[] { "All players", "Only Chance players" }, "All players",
                ChanceOptions.chaosMode, false);

            ChanceOptions.chaosModifierReroll = new CustomOption(
                1146, Types.Modifier, "Chaos: Reroll Modifiers Too",
                new string[] { "Off", "On" }, "Off", ChanceOptions.chaosMode, false);

            ChanceOptions.chaosModifierScope = new CustomOption(
                1147, Types.Modifier, "Chaos: Modifier Reroll Affects",
                new string[] { "All players", "Only Chance players" }, "All players",
                ChanceOptions.chaosModifierReroll, false);

            // Per-effect enable toggles (default Off → that effect stays vanilla). Each toggle is a
            // direct child of the Chance modifier, and its value option(s) are re-parented under the
            // toggle so they only appear once the effect is enabled. TOR's options menu hides an
            // option when its parent OR grandparent is at selection 0 (CustomOptions.cs:725-726), so
            // the chain value → toggle → modifierChance renders correctly (exactly two parent levels).
            ChanceOptions.modifierChanceSpeedEnabled = CustomOption.Create(
                1136, Types.Modifier, "Enable Speed Randomization", false, ChanceOptions.modifierChance);
            ChanceOptions.modifierChanceSpeedMin.parent = ChanceOptions.modifierChanceSpeedEnabled;
            ChanceOptions.modifierChanceSpeedMax.parent = ChanceOptions.modifierChanceSpeedEnabled;

            ChanceOptions.modifierChanceCooldownEnabled = CustomOption.Create(
                1137, Types.Modifier, "Enable Kill Cooldown Randomization", false, ChanceOptions.modifierChance);
            ChanceOptions.modifierChanceCooldownMin.parent = ChanceOptions.modifierChanceCooldownEnabled;
            ChanceOptions.modifierChanceCooldownMax.parent = ChanceOptions.modifierChanceCooldownEnabled;

            ChanceOptions.modifierChanceKillSuccessEnabled = CustomOption.Create(
                1139, Types.Modifier, "Enable Kill Success Chance", false, ChanceOptions.modifierChance);
            ChanceOptions.modifierChanceKillDeathChance.parent = ChanceOptions.modifierChanceKillSuccessEnabled;

            ChanceOptions.modifierChanceReportEnabled = CustomOption.Create(
                1140, Types.Modifier, "Enable Auto-Report", false, ChanceOptions.modifierChance);
            ChanceOptions.modifierChanceReportChance.parent = ChanceOptions.modifierChanceReportEnabled;

            ChanceOptions.modifierChanceVisionEnabled = CustomOption.Create(
                1141, Types.Modifier, "Enable Vision Randomization", false, ChanceOptions.modifierChance);
            ChanceOptions.modifierChanceVisionMin.parent = ChanceOptions.modifierChanceVisionEnabled;
            ChanceOptions.modifierChanceVisionMax.parent = ChanceOptions.modifierChanceVisionEnabled;

            ChanceOptions.modifierChanceVentEnabled = CustomOption.Create(
                1142, Types.Modifier, "Enable Vent Access", false, ChanceOptions.modifierChance);
            ChanceOptions.modifierChanceVentChance.parent = ChanceOptions.modifierChanceVentEnabled;

            ChanceOptions.modifierChanceVoteEnabled = CustomOption.Create(
                1143, Types.Modifier, "Enable Vote Multiplier", false, ChanceOptions.modifierChance);
            ChanceOptions.modifierChanceVoteMultMin.parent = ChanceOptions.modifierChanceVoteEnabled;
            ChanceOptions.modifierChanceVoteMultMax.parent = ChanceOptions.modifierChanceVoteEnabled;

            ChanceOptions.modifierChanceKillDistanceEnabled = CustomOption.Create(
                1144, Types.Modifier, "Enable Kill Distance", false, ChanceOptions.modifierChance);
            ChanceOptions.modifierChanceKillDistanceMin.parent = ChanceOptions.modifierChanceKillDistanceEnabled;
            ChanceOptions.modifierChanceKillDistanceMax.parent = ChanceOptions.modifierChanceKillDistanceEnabled;

            ChanceOptions.modifierChanceSabotageEnabled = CustomOption.Create(
                1145, Types.Modifier, "Enable Sabotage Cooldown", false, ChanceOptions.modifierChance);
            ChanceOptions.modifierChanceSabotageCdMin.parent = ChanceOptions.modifierChanceSabotageEnabled;
            ChanceOptions.modifierChanceSabotageCdMax.parent = ChanceOptions.modifierChanceSabotageEnabled;

            // Tasks are special: they can only be trimmed under "Immediate" activation, so TasksMin/Max
            // keep their existing invertedParent visibility under the activation mode (set above). The
            // enable toggle therefore also lives as an invertedParent child of the activation mode (so
            // it appears alongside the task options in Immediate mode) and only gates the EFFECT in
            // code — TOR's 2-level visibility can't express modifierChance→mode→toggle→min/max.
            ChanceOptions.modifierChanceTasksEnabled = CustomOption.Create(
                1138, Types.Modifier, "Enable Task Reduction", false,
                ChanceOptions.modifierChanceActivationMode, false, null, "", true);

            // Round and meeting extras: options 1150-1155, callId 225 (ChanceExtras).
            ChanceEvents.CreateOptions();
            ChanceTwists.CreateOptions();
            ChanceCrates.CreateOptions();
            HostOptionGate.AddNewSince(optionsBefore);

            Harmony.PatchAll(typeof(ChancePlugin).Assembly);
            // Vote multiplier targets a private nested TOR method, so it is patched manually
            // (isolated from PatchAll so a lookup failure can't abort the other patches).
            ChanceVoteMultiplierPatch.TryPatch(Harmony);
            // Vote DISPLAY likewise wraps TOR's nested PopulateVotes prefix directly, so the
            // rewritten VoterState[] is guaranteed to reach the icon renderer.
            ChanceVoteMultiplierDisplayPatch.TryPatch(Harmony);

            AddComponent<ChanceModUpdater>();

            // Lobby-Passwortsperre. Ist UsefulTORStuff geladen, überlässt dieses Gate
            // ihm die Anzeige und liest nur dessen AppDomain-Unlock-Status.
            AddComponent<ChanceLobbyPasswordGate>();
        }
    }

    // Show the Chance Modifier version directly below the "TheOtherRoles vX" line in the
    // top corner version display. Runs after TOR's own PingTracker postfix.
    [HarmonyPatch(typeof(PingTracker), nameof(PingTracker.Update))]
    static class ChanceVersionDisplayPatch {
        // PERF: constant name plus constant version, so this was the same string sixty times a
        // second. Built once and held; nothing here can invalidate it.
        private static string cachedLine;

        [HarmonyPriority(Priority.Low)]
        public static void Postfix(PingTracker __instance) {
            if (ReferenceEquals(__instance, null) || ReferenceEquals(__instance.text, null) || __instance.text.m_CachedPtr == System.IntPtr.Zero) return;   // no Unity ==: it boxes a bool per call (il2cpp heap), every frame in every mod
            if (PingMemo.Serve(__instance.text)) return;
            string text = __instance.text.text, before = text;
            if (string.IsNullOrEmpty(text)) return;

            cachedLine ??= $"<color=#FF8C00>TOR - Unknown Chaos</color> v{VersionDisplay.Format(ChancePlugin.Version)}";
            UnknownsCollective.Contribute(ChancePlugin.Id, cachedLine);
            text = UnknownsCollective.Render(__instance.text, text);

            // PERF: TextMeshPro rebuilds its mesh on EVERY assignment to .text, even for an
            // identical string. Six of our mods write this same field one after another each
            // frame and Render() is idempotent within a frame, so at most one of those writes
            // carries a change. See the same guard in the other five plugins.
            if (!string.Equals(before, text, StringComparison.Ordinal))
                __instance.text.text = text;
            PingMemo.Remember(__instance.text, before, text);
        }
    }
}
