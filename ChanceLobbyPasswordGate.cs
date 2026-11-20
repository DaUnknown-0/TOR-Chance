// TOR Chance Modifier - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * ChanceLobbyPasswordGate — lobby password gate for the ChanceMod.
 *
 * If UsefulTORStuff is loaded, that mod's gate takes full control — this gate shows no panel
 * and reads the unlock state from AppDomain. If UsefulTORStuff is NOT loaded, this gate fetches
 * the hash independently from the same file and shows its own panel.
 *
 * Once unlocked, the gate stays open for the entire game session (until the process exits).
 *
 * To change the password: update password_hash.txt in DaUnknown-0/Useful-TOR-stuff and push.
 *
 * Trusted players: same rule as UsefulTORStuff's gate. While a player whose PUID hash is listed in
 * trusted_hashes.txt (same repo, fallback: the built-in list below) is in the lobby, the host needs no
 * password. With UsefulTORStuff loaded its Unlocked flag already includes this; this copy only matters
 * when UsefulTORStuff is missing. Hashes only, never a plain PUID; logs show the player name.
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using BepInEx.Unity.IL2CPP.Utils;
using HarmonyLib;
using Il2CppInterop.Runtime.Attributes;
using TMPro;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.UI;

namespace TOR_ChanceModifier
{
    public class ChanceLobbyPasswordGate : MonoBehaviour
    {
        // Same file as UsefulTORStuff — one hash controls both mods.
        private const string HashFileUrl =
            "https://raw.githubusercontent.com/DaUnknown-0/Useful-TOR-stuff/main/password_hash.txt";

        private const string TrustedFileUrl =
            "https://raw.githubusercontent.com/DaUnknown-0/Useful-TOR-stuff/main/trusted_hashes.txt";

        // Fallback when trusted_hashes.txt cannot be fetched (SHA-256 of the PUIDs: Mo and one friend).
        private static readonly string[] BuiltInTrusted =
        {
            "d10f0e308524211c45d93ec3300efca28e35488ea35598196c67b1ababb7fc19",
            "6000e7a041af292fa9c437cf6d85c0c0d813f67d354b55298fe25f5cb9c8a124",
        };

        private static HashSet<string> _trustedHashes = new HashSet<string>(BuiltInTrusted);
        private static bool _trustedPresent;
        private static float _nextTrustCheck;
        private static string _trustedWho;

        // AppDomain keys set by UsefulTORStuff (identical strings).
        private const string AppKeyActive   = "LobbyPasswordGate.Active";
        private const string AppKeyUnlocked = "LobbyPasswordGate.Unlocked";

        private static bool UsefulStuffActive =>
            AppDomain.CurrentDomain.GetData(AppKeyActive) is bool b && b;
        private static bool UsefulStuffUnlocked =>
            AppDomain.CurrentDomain.GetData(AppKeyUnlocked) is bool b && b;

        private enum FetchState { Loading, Ready, Failed }

        public static ChanceLobbyPasswordGate Instance { get; private set; }

        private bool _unlocked;
        private FetchState _fetchState = FetchState.Loading;
        private float _nextFetchRetry;    // Failed state: the hash is fetched again from here on
        private string _fetchedHash;
        private System.Threading.Tasks.Task<bool> _passwordCheck;
        private string _passwordCheckRecord;

        private GameObject _panel;
        private TextMeshProUGUI _hintLabel;
        private TextMeshProUGUI _maskedLabel;
        private TextMeshProUGUI _statusLabel;
        private string _inputBuffer = "";
        private float _errorClearTimer;
        // True only while WE are holding the player frozen, so we restore moveable exactly once (never
        // every frame) and don't fight the game's lobby walk-in animation control.
        private bool _frozen;

        public ChanceLobbyPasswordGate(IntPtr ptr) : base(ptr) { }

        // NEVER read GameStartManager.Instance as a question. The getter is Among Us' own
        // DestroyableSingleton and CONSTRUCTS an instance when none exists — a blank
        // GameStartManager with every serialized field null, whose Start()/Update() then throw
        // natively every frame (see UsefulTORStuff/LobbyLeakGuard.cs, LobbyScreen.Exists for the
        // full writeup). InstanceExists reads the backing field and constructs nothing.
        private static bool LobbyExists()
        {
            try { return DestroyableSingleton<GameStartManager>.InstanceExists; }
            catch { return false; }
        }

        public void Awake()
        {
            if (Instance != null) Destroy(Instance);
            Instance = this;
            DontDestroyOnLoad(gameObject);

            // Only fetch independently when UsefulTORStuff is not handling the gate.
            if (!UsefulStuffActive)
            {
                this.StartCoroutine(CoFetchHash());
                this.StartCoroutine(CoFetchTrusted());
            }
        }

        public void Update()
        {
            if (UsefulStuffActive) return;

            PollPasswordCheck();
            TrustTick(false);

            // Left the lobby / returned to the menu: the GameStartManager.Update postfix that drives
            // this panel stops firing, so close it here and unfreeze. Unlock state is kept.
            if (_panel != null && _panel.activeSelf && !LobbyExists())
            {
                HidePanel();
                return;
            }

            // A failed hash fetch is retried every 15 s instead of blocking the lobby until it is
            // left and made anew (audit 2026-10-04, same as UsefulTORStuff's gate).
            if (_fetchState == FetchState.Failed)
            {
                if (_nextFetchRetry <= 0f) _nextFetchRetry = Time.unscaledTime + 15f;
                else if (Time.unscaledTime >= _nextFetchRetry)
                {
                    _nextFetchRetry = Time.unscaledTime + 15f;
                    try { this.StartCoroutine(CoFetchHash()); } catch { }
                }
            }

            if (_panel == null || !_panel.activeSelf) return;

            // The overlay only blocks the mouse — freeze the bean so the host can't walk around or
            // interact with the lobby while the gate is locked.
            FreezeLocalPlayer();

            // Escape → leave lobby.
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                LeaveGame();
                return;
            }

            if (_fetchState != FetchState.Ready) return;

            if (_errorClearTimer > 0f)
            {
                _errorClearTimer -= Time.deltaTime;
                if (_errorClearTimer <= 0f && _statusLabel != null)
                    _statusLabel.text = "";
            }

            // Ctrl+V / Shift+Insert → paste from clipboard.
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if ((ctrl && Input.GetKeyDown(KeyCode.V)) ||
                (Input.GetKey(KeyCode.LeftShift) && Input.GetKeyDown(KeyCode.Insert)))
            {
                string paste = GUIUtility.systemCopyBuffer ?? "";
                bool pasted = false;
                foreach (char c in paste)
                    if (!char.IsControl(c)) { _inputBuffer += c; pasted = true; }
                if (pasted && _maskedLabel != null)
                    _maskedLabel.text = new string('●', _inputBuffer.Length);
                return;
            }

            string typed = Input.inputString;
            if (string.IsNullOrEmpty(typed)) return;

            bool bufferChanged = false;
            foreach (char c in typed)
            {
                if (c == '\b')
                {
                    if (_inputBuffer.Length > 0)
                    {
                        _inputBuffer = _inputBuffer.Substring(0, _inputBuffer.Length - 1);
                        bufferChanged = true;
                    }
                }
                else if (c == '\n' || c == '\r')
                {
                    TryUnlock();
                    return;
                }
                else if (!char.IsControl(c))
                {
                    _inputBuffer += c;
                    bufferChanged = true;
                }
            }

            if (bufferChanged && _maskedLabel != null)
                _maskedLabel.text = new string('●', _inputBuffer.Length);
        }

        public void ShowPanel()
        {
            if (UsefulStuffActive) return;
            if (_trustedPresent) return;
            if (_panel != null) { _panel.SetActive(true); return; }
            BuildPanel();
        }

        public void HidePanel()
        {
            if (_panel != null) _panel.SetActive(false);
            // Restore movement whenever the gate is dismissed (unlocked, left, etc.).
            UnfreezeLocalPlayer();
        }

        // The overlay can't block keyboard movement, so we pin moveable=false each frame while the
        // panel is up (the same field TOR's Hacker/Trap/etc. use to freeze a player).
        private void FreezeLocalPlayer()
        {
            try { if (PlayerControl.LocalPlayer != null) PlayerControl.LocalPlayer.moveable = false; }
            catch { }
            _frozen = true;
        }

        // Restore movement ONCE — only if we actually froze. Setting moveable=true every frame would
        // override the game's own moveable=false during the lobby walk-in animation and freeze the bean.
        private void UnfreezeLocalPlayer()
        {
            if (!_frozen) return;
            _frozen = false;
            try { if (PlayerControl.LocalPlayer != null) PlayerControl.LocalPlayer.moveable = true; }
            catch { }
        }

        private void LeaveGame()
        {
            try
            {
                HidePanel();
                AmongUsClient.Instance?.ExitGame(DisconnectReasons.ExitGame);
            }
            catch (Exception ex) { ChancePlugin.Logger?.LogError($"[ChanceLobbyPasswordGate] LeaveGame failed: {ex}"); }
        }

        private static bool IsUnlocked() =>
            UsefulStuffActive ? UsefulStuffUnlocked : ((Instance != null && Instance._unlocked) || _trustedPresent);

        // ── Trusted players (only used when UsefulTORStuff is not loaded) ─────────────────────

        // Host-side check of all connected players, at most twice a second unless forced.
        private static void TrustTick(bool force)
        {
            float now = Time.unscaledTime;
            if (!force && now < _nextTrustCheck) return;
            _nextTrustCheck = now + 0.5f;

            // Während der Runde und auf dem Endbildschirm gibt es keine Lobby: Zustand nicht anfassen,
            // sonst kippt er bei jedem Rundenstart auf "weg" und nach der Runde wieder zurück (nur Log).
            try
            {
                var state = AmongUsClient.Instance?.GameState;
                if (state == InnerNet.InnerNetClient.GameStates.Started
                    || state == InnerNet.InnerNetClient.GameStates.Ended) return;
            }
            catch { }

            string who = null;
            try
            {
                var ac = AmongUsClient.Instance;
                if (ac != null && ac.AmHost && LobbyExists())
                {
                    foreach (var p in PlayerControl.AllPlayerControls.ToArray())
                    {
                        if (p == null || p.Data == null) continue;
                        if (IsTrustedPuid(p.Data.Puid)) { who = p.Data.PlayerName ?? "?"; break; }
                    }
                }
            }
            catch { who = null; }

            bool present = who != null;
            if (present == _trustedPresent) return;

            _trustedPresent = present;
            if (present)
            {
                _trustedWho = who;
                ChancePlugin.Logger?.LogInfo($"[ChanceLobbyPasswordGate] Trusted player '{who}' in the lobby, password gate off.");
                Instance?.HidePanel();
            }
            else
            {
                ChancePlugin.Logger?.LogInfo($"[ChanceLobbyPasswordGate] Trusted player '{_trustedWho}' gone, password gate back on unless unlocked.");
                _trustedWho = null;
            }
        }

        // SHA-256 of the UTF-8 bytes, hex, lower case (same scheme as UsefulTORStuff's EasterEggCoding).
        private static bool IsTrustedPuid(string puid)
        {
            if (string.IsNullOrEmpty(puid)) return false;
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(puid));
            var sb = new StringBuilder(64);
            foreach (byte b in hash) sb.Append(b.ToString("x2"));
            return _trustedHashes.Contains(sb.ToString());
        }

        private static HashSet<string> ParseTrusted(string text)
        {
            var set = new HashSet<string>();
            foreach (string rawLine in (text ?? "").Split('\n'))
            {
                string line = rawLine;
                int c = line.IndexOf('#');
                if (c >= 0) line = line.Substring(0, c);
                line = line.Trim().TrimStart('﻿').Trim();
                if (line.Length == 64 && IsValidHex(line)) set.Add(line.ToLowerInvariant());
            }
            return set;
        }

        // A failed fetch or a file without a valid hash keeps the current list (built-in at first).
        [HideFromIl2Cpp]
        private IEnumerator CoFetchTrusted()
        {
            var www = new UnityWebRequest();
            www.SetMethod(UnityWebRequest.UnityWebRequestMethod.Get);
            www.SetUrl(TrustedFileUrl);
            www.SetRequestHeader("User-Agent", $"TOR-ChanceModifier/{ChancePlugin.VersionString}");
            www.downloadHandler = new DownloadHandlerBuffer();
            www.timeout = 15;
            var op = www.SendWebRequest();

            while (!op.isDone)
                yield return new WaitForEndOfFrame();

            if (www.isNetworkError || www.isHttpError)
            {
                ChancePlugin.Logger?.LogWarning(
                    $"[ChanceLobbyPasswordGate] trusted_hashes.txt unreachable ({www.error}), keeping the current list.");
                www.downloadHandler.Dispose();
                www.Dispose();
                yield break;
            }

            string raw = www.downloadHandler.text ?? "";
            www.downloadHandler.Dispose();
            www.Dispose();

            var set = ParseTrusted(raw);
            if (set.Count == 0)
            {
                ChancePlugin.Logger?.LogWarning("[ChanceLobbyPasswordGate] trusted_hashes.txt has no valid hash, keeping the current list.");
                yield break;
            }

            _trustedHashes = set;
            _nextTrustCheck = 0f;
            ChancePlugin.Logger?.LogInfo($"[ChanceLobbyPasswordGate] Trusted list loaded ({set.Count} entries).");
        }

        // ── Fetch hash from GitHub ────────────────────────────────────────────────────────────

        [HideFromIl2Cpp]
        private IEnumerator CoFetchHash()
        {
            _fetchState = FetchState.Loading;
            ApplyFetchStateToPanel();

            var www = new UnityWebRequest();
            www.SetMethod(UnityWebRequest.UnityWebRequestMethod.Get);
            www.SetUrl(HashFileUrl);
            www.SetRequestHeader("User-Agent", $"TOR-ChanceModifier/{ChancePlugin.VersionString}");
            www.downloadHandler = new DownloadHandlerBuffer();
            www.timeout = 15; // a hanging request would otherwise keep the state on Loading forever
            var op = www.SendWebRequest();

            while (!op.isDone)
                yield return new WaitForEndOfFrame();

            if (www.isNetworkError || www.isHttpError)
            {
                ChancePlugin.Logger?.LogError(
                    $"[ChanceLobbyPasswordGate] Hash file unreachable ({www.error}).");
                www.downloadHandler.Dispose();
                www.Dispose();
                _fetchState = FetchState.Failed;
                ApplyFetchStateToPanel();
                yield break;
            }

            string raw = www.downloadHandler.text?.Trim() ?? "";
            www.downloadHandler.Dispose();
            www.Dispose();

            if (HostGuardSecurity.HostPasswordHash.IsSupported(raw))
            {
                _fetchedHash = HostGuardSecurity.HostPasswordHash.Normalize(raw);
                _fetchState = FetchState.Ready;
                ChancePlugin.Logger?.LogInfo("[ChanceLobbyPasswordGate] Hash loaded successfully.");
            }
            else
            {
                ChancePlugin.Logger?.LogError(
                    $"[ChanceLobbyPasswordGate] Invalid hash file (length {raw.Length}).");
                _fetchState = FetchState.Failed;
            }

            ApplyFetchStateToPanel();
        }

        // Re-check on each lobby join: if the published hash changed, require the password again.
        // ANY error (network/HTTP failure or invalid file) skips the re-check — current hash and
        // unlock state are kept, so a transient hiccup never locks the host out.
        [HideFromIl2Cpp]
        private IEnumerator CoRecheckHash()
        {
            var www = new UnityWebRequest();
            www.SetMethod(UnityWebRequest.UnityWebRequestMethod.Get);
            www.SetUrl(HashFileUrl);
            www.SetRequestHeader("User-Agent", $"TOR-ChanceModifier/{ChancePlugin.VersionString}");
            www.downloadHandler = new DownloadHandlerBuffer();
            www.timeout = 15; // a hanging request would otherwise keep the state on Loading forever
            var op = www.SendWebRequest();

            while (!op.isDone)
                yield return new WaitForEndOfFrame();

            if (www.isNetworkError || www.isHttpError)
            {
                ChancePlugin.Logger?.LogWarning(
                    $"[ChanceLobbyPasswordGate] Re-check skipped — hash file unreachable ({www.error}).");
                www.downloadHandler.Dispose();
                www.Dispose();
                yield break; // skip: keep current hash + unlock state
            }

            string raw = www.downloadHandler.text?.Trim() ?? "";
            www.downloadHandler.Dispose();
            www.Dispose();

            if (!HostGuardSecurity.HostPasswordHash.IsSupported(raw))
            {
                ChancePlugin.Logger?.LogWarning(
                    $"[ChanceLobbyPasswordGate] Re-check skipped — invalid hash file (length {raw.Length}).");
                yield break; // skip
            }

            string newHash = HostGuardSecurity.HostPasswordHash.Normalize(raw);

            // If the initial load had failed, treat this success as the (now recovered) initial load.
            if (_fetchState != FetchState.Ready || _fetchedHash == null)
            {
                _fetchedHash = newHash;
                _fetchState = FetchState.Ready;
                ApplyFetchStateToPanel();
                ChancePlugin.Logger?.LogInfo("[ChanceLobbyPasswordGate] Hash recovered on re-check.");
                yield break;
            }

            if (newHash != _fetchedHash)
            {
                _fetchedHash = newHash;
                _unlocked = false;
                _inputBuffer = "";
                if (_maskedLabel != null) _maskedLabel.text = "";
                ApplyFetchStateToPanel();
                ChancePlugin.Logger?.LogInfo("[ChanceLobbyPasswordGate] Password changed — re-locked, re-entry required.");
            }
            // else: unchanged → keep current state.
        }

        private static bool IsValidHex(string s)
        {
            foreach (char c in s)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                    return false;
            return true;
        }

        // ── Password check ────────────────────────────────────────────────────────────────────

        private void TryUnlock()
        {
            if (_fetchState != FetchState.Ready || _fetchedHash == null) { return; }
            if (_passwordCheck != null)
            {
                _inputBuffer = "";
                if (_maskedLabel != null) _maskedLabel.text = "";
                return;
            }
            _errorClearTimer = 0f;
            string submitted = _inputBuffer;
            _inputBuffer = "";
            if (_maskedLabel != null) _maskedLabel.text = "";
            _passwordCheckRecord = _fetchedHash;
            _passwordCheck = HostGuardSecurity.HostPasswordHash.VerifyAsync(submitted, _passwordCheckRecord);
            if (_statusLabel != null)
            {
                _statusLabel.text = "Checking password...";
                _statusLabel.color = new Color(1f, 0.85f, 0.4f);
            }
        }

        private void PollPasswordCheck()
        {
            var check = _passwordCheck;
            if (check == null || !check.IsCompleted) return;
            string record = _passwordCheckRecord;
            _passwordCheck = null;
            _passwordCheckRecord = null;
            if (check.IsFaulted) _ = check.Exception;
            // Results for a rotated verifier must never unlock the current gate.
            if (_fetchState != FetchState.Ready || !string.Equals(record, _fetchedHash, StringComparison.Ordinal))
            { return; }
            if (check.IsFaulted)
            {
                _ = check.Exception;
                ShowError("Password check unavailable. Try again.");
                return;
            }
            if (check.IsCompletedSuccessfully && check.Result)
            {
                _unlocked = true;
                HidePanel();
            }
            else
            {
                ShowError("Wrong password.");
            }
        }

        private void ShowError(string message)
        {
            if (_statusLabel != null)
            {
                _statusLabel.text = message;
                _statusLabel.color = new Color(1f, 0.3f, 0.3f);
            }
            _errorClearTimer = 2f;
        }

        // ── Panel UI ──────────────────────────────────────────────────────────────────────────

        private void BuildPanel()
        {
            _panel = new GameObject("ChanceLobbyPasswordGatePanel");
            DontDestroyOnLoad(_panel);

            var canvas = _panel.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 8000;

            var scaler = _panel.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            scaler.matchWidthOrHeight = 0.5f;

            _panel.AddComponent<GraphicRaycaster>();

            // Full-screen overlay — blocks all mouse input from reaching the lobby behind it.
            var overlay = new GameObject("Overlay");
            overlay.transform.SetParent(_panel.transform, false);
            var overlayRect = overlay.AddComponent<RectTransform>();
            overlayRect.anchorMin = Vector2.zero;
            overlayRect.anchorMax = Vector2.one;
            overlayRect.sizeDelta = Vector2.zero;
            overlay.AddComponent<Image>().color = new Color(0f, 0f, 0f, 0.72f);

            // Centered dialog box.
            var box = new GameObject("Box");
            box.transform.SetParent(_panel.transform, false);
            var boxRect = box.AddComponent<RectTransform>();
            boxRect.anchorMin = new Vector2(0.5f, 0.5f);
            boxRect.anchorMax = new Vector2(0.5f, 0.5f);
            boxRect.pivot     = new Vector2(0.5f, 0.5f);
            boxRect.sizeDelta = new Vector2(560, 310);
            box.AddComponent<Image>().color = new Color(0.08f, 0.08f, 0.14f, 0.98f);

            MakeLabel(box, "Title", new Vector2(0, -22), new Vector2(-20, 52),
                "LOBBY PASSWORD", 30, FontStyles.Bold, new Color(0.3f, 0.7f, 1f));

            _hintLabel = MakeLabel(box, "Hint", new Vector2(0, -82), new Vector2(-30, 30),
                "", 17, FontStyles.Normal, new Color(0.82f, 0.82f, 0.82f));

            var inputBox = new GameObject("InputBox");
            inputBox.transform.SetParent(box.transform, false);
            var inputBoxRect = inputBox.AddComponent<RectTransform>();
            inputBoxRect.anchorMin = new Vector2(0.08f, 1f);
            inputBoxRect.anchorMax = new Vector2(0.92f, 1f);
            inputBoxRect.pivot     = new Vector2(0.5f, 1f);
            inputBoxRect.anchoredPosition = new Vector2(0, -122);
            inputBoxRect.sizeDelta = new Vector2(0, 48);
            inputBox.AddComponent<Image>().color = new Color(0.14f, 0.14f, 0.22f);

            var maskedObj = new GameObject("MaskedText");
            maskedObj.transform.SetParent(inputBox.transform, false);
            var maskedRect = maskedObj.AddComponent<RectTransform>();
            maskedRect.anchorMin = Vector2.zero;
            maskedRect.anchorMax = Vector2.one;
            maskedRect.offsetMin = new Vector2(10, 0);
            maskedRect.offsetMax = new Vector2(-10, 0);
            _maskedLabel = maskedObj.AddComponent<TextMeshProUGUI>();
            _maskedLabel.text      = "";
            _maskedLabel.fontSize  = 28;
            _maskedLabel.alignment = TextAlignmentOptions.Center;
            _maskedLabel.color     = Color.white;
            // Keep the dots inside the box for any password length: single line, shrink to fit, and
            // truncate with an ellipsis if even the minimum size would still overflow.
            _maskedLabel.enableWordWrapping = false;
            _maskedLabel.overflowMode  = TextOverflowModes.Ellipsis;
            _maskedLabel.enableAutoSizing = true;
            _maskedLabel.fontSizeMin   = 10;
            _maskedLabel.fontSizeMax   = 28;

            var statusObj = new GameObject("Status");
            statusObj.transform.SetParent(box.transform, false);
            var statusRect = statusObj.AddComponent<RectTransform>();
            statusRect.anchorMin = new Vector2(0, 1);
            statusRect.anchorMax = new Vector2(1, 1);
            statusRect.pivot     = new Vector2(0.5f, 1);
            statusRect.anchoredPosition = new Vector2(0, -183);
            statusRect.sizeDelta = new Vector2(-20, 28);
            _statusLabel = statusObj.AddComponent<TextMeshProUGUI>();
            _statusLabel.text      = "";
            _statusLabel.fontSize  = 18;
            _statusLabel.alignment = TextAlignmentOptions.Center;
            _statusLabel.color     = new Color(1f, 0.3f, 0.3f);

            MakeLabel(box, "Footer", new Vector2(0, -240), new Vector2(-20, 24),
                "[Enter] confirm    [Backspace] delete    [Esc] leave lobby", 14, FontStyles.Normal,
                new Color(0.5f, 0.5f, 0.5f));

            _panel.SetActive(true);
            ApplyFetchStateToPanel();
        }

        private void ApplyFetchStateToPanel()
        {
            if (_panel == null) return;
            switch (_fetchState)
            {
                case FetchState.Loading:
                    if (_hintLabel != null) { _hintLabel.text = "Loading configuration..."; _hintLabel.color = new Color(0.9f, 0.9f, 0.4f); }
                    if (_maskedLabel != null) _maskedLabel.text = "";
                    if (_statusLabel != null) _statusLabel.text = "";
                    break;
                case FetchState.Failed:
                    if (_hintLabel != null) { _hintLabel.text = "Error: password_hash.txt not reachable."; _hintLabel.color = new Color(1f, 0.35f, 0.35f); }
                    if (_maskedLabel != null) _maskedLabel.text = "";
                    if (_statusLabel != null) { _statusLabel.text = "Start blocked until reachable (retry every 15 s)."; _statusLabel.color = new Color(1f, 0.35f, 0.35f); }
                    break;
                case FetchState.Ready:
                    if (_hintLabel != null) { _hintLabel.text = "Enter password and confirm with Enter:"; _hintLabel.color = new Color(0.82f, 0.82f, 0.82f); }
                    if (_statusLabel != null) _statusLabel.text = "";
                    break;
            }
        }

        private static TextMeshProUGUI MakeLabel(GameObject parent, string name,
            Vector2 anchoredPos, Vector2 sizeDelta,
            string text, float fontSize, FontStyles style, Color color)
        {
            var obj = new GameObject(name);
            obj.transform.SetParent(parent.transform, false);
            var rect = obj.AddComponent<RectTransform>();
            rect.anchorMin = new Vector2(0, 1);
            rect.anchorMax = new Vector2(1, 1);
            rect.pivot     = new Vector2(0.5f, 1);
            rect.anchoredPosition = anchoredPos;
            rect.sizeDelta = sizeDelta;
            var tmp = obj.AddComponent<TextMeshProUGUI>();
            tmp.text      = text;
            tmp.fontSize  = fontSize;
            tmp.fontStyle = style;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color     = color;
            return tmp;
        }

        // ── Harmony patches ───────────────────────────────────────────────────────────────────

        // On each lobby join, re-check whether the published hash changed (re-lock if so). Skipped
        // entirely when UsefulTORStuff drives the gate (it does its own re-check). Wrapped in
        // try/catch so any failure to start the re-check is swallowed.
        [HarmonyPatch(typeof(AmongUsClient), nameof(AmongUsClient.OnGameJoined))]
        static class OnGameJoinedPatch
        {
            public static void Postfix()
            {
                if (Instance == null || UsefulStuffActive) return;
                try { Instance.StartCoroutine(Instance.CoRecheckHash()); }
                catch (Exception ex)
                {
                    ChancePlugin.Logger?.LogWarning($"[ChanceLobbyPasswordGate] Re-check not started: {ex.Message}");
                }
                try { Instance.StartCoroutine(Instance.CoFetchTrusted()); }
                catch (Exception ex)
                {
                    ChancePlugin.Logger?.LogWarning($"[ChanceLobbyPasswordGate] Trusted list refresh not started: {ex.Message}");
                }
            }
        }

        [HarmonyPatch(typeof(GameStartManager), nameof(GameStartManager.Update))]
        static class GameStartManagerUpdatePatch
        {
            [HarmonyPriority(Priority.Low)]
            public static void Postfix()
            {
                if (Instance == null) return;
                if (AmongUsClient.Instance == null || !AmongUsClient.Instance.AmHost) return;
                if (UsefulStuffActive) return;

                TrustTick(false);   // before deciding, so the panel never flashes up for a trusted player

                if (!IsUnlocked())
                    Instance.ShowPanel();
                else
                    Instance.HidePanel();
            }
        }

        [HarmonyPatch(typeof(GameStartManager), nameof(GameStartManager.BeginGame))]
        static class GameStartManagerBeginGamePatch
        {
            public static bool Prefix()
            {
                if (AmongUsClient.Instance == null || !AmongUsClient.Instance.AmHost) return true;
                if (!UsefulStuffActive) TrustTick(true);   // fresh answer for the start button
                if (IsUnlocked()) return true;

                Instance?.ShowPanel();
                ChancePlugin.Logger?.LogInfo("[ChanceLobbyPasswordGate] Game start blocked — password required.");
                return false;
            }
        }
    }
}
