using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;

namespace BossRules;

internal static class ForsakenPowerSelectionRuntime
{
    internal const string PowerButton = "GP";
    internal static bool InputEnabled { get; set; }
    private const float GuardianPowerHintOffsetDown = 16f;

    private static readonly Dictionary<string, int> GuardianPowerOrder = new(StringComparer.OrdinalIgnoreCase)
    {
        { "GP_Eikthyr", 0 },
        { "GP_TheElder", 1 },
        { "GP_Bonemass", 2 },
        { "GP_Moder", 3 },
        { "GP_Yagluth", 4 },
        { "GP_Queen", 5 },
        { "GP_Fader", 6 },
        { "GP_DeepNorth", 7 },
        { "SE_Boss_Brutalis", 8 },
        { "SE_Boss_Gorr", 9 },
        { "SE_Boss_StormHerald", 10 },
        { "SE_Boss_Sythrak", 11 }
    };

    private static TMP_Text? _guardianPowerHintText;
    private static int _guardianPowerHintHudInstanceId;
    private static readonly List<string> CachedUnlockedGuardianPowers = new();
    private static int _cachedUnlockedGuardianPowersPlayerInstanceId;
    private static bool _unlockedGuardianPowersDirty = true;
    private static int _cachedUnlockedGuardianPowersObjectDbInstanceId;
    private static readonly ForsakenPowerShortcutInput ShortcutInput = new();
    private static Player? _pressedPlayer;
    private static Hud? _pressedHud;
    private static string? _pressedBinding;
    private static int _lastPowerInputFrame;
    private static string? _cachedHintBinding;
    private static string _cachedHintLabel = "";
    private static bool _cachedHintRadialOpen;
    private static string _cachedHintText = "";

    internal static void InvalidateGuardianPowerCache()
    {
        _unlockedGuardianPowersDirty = true;
    }

    internal static void Shutdown()
    {
        InputEnabled = false;
        CancelInput();
        DestroyGuardianPowerHint();
        CachedUnlockedGuardianPowers.Clear();
        _cachedUnlockedGuardianPowersPlayerInstanceId = 0;
        _cachedUnlockedGuardianPowersObjectDbInstanceId = 0;
        _unlockedGuardianPowersDirty = true;
        _cachedHintBinding = null;
        _cachedHintLabel = "";
        _cachedHintText = "";
    }

    private static string? PowerBinding => ZInput.instance?.GetButtonDef(PowerButton)?.GetActionPath();

    // Called only at the original GP check in Player.Update. Returning true lets
    // vanilla start the power, including its action, cooldown and animation checks.
    internal static bool ReadPowerButton(Player player)
    {
        bool down = ZInput.GetButtonDown(PowerButton);
        if (ShortcutInput.IsIdle && !down) return false;
        if (!InputEnabled || player != Player.m_localPlayer) return down;
        if (ShortcutInput.IsOpen) return false;

        Hud? hud = Hud.instance;
        if (ShortcutInput.IsIdle)
        {
            string? binding = PowerBinding;
            if (string.IsNullOrEmpty(binding) || !CanUseSelection(player, hud) ||
                player.InPlaceMode() || hud!.m_radialMenu == null || ZInput.IsExclusiveGamepadActive())
                return down;

            // A previously empty hint cache must not hide a newly granted power.
            if (CachedUnlockedGuardianPowers.Count == 0) InvalidateGuardianPowerCache();
            if (GetCachedUnlockedGuardianPowers(player).Count == 0) return down;

            _pressedPlayer = player;
            _pressedHud = hud;
            _pressedBinding = binding;
        }
        else if (!CanContinueInput(player, hud))
        {
            CancelInput();
            return false;
        }

        _lastPowerInputFrame = Time.frameCount;
        bool activate = ShortcutInput.ReadPower(down, ZInput.GetButton(PowerButton),
            ZInput.GetButtonUp(PowerButton), Time.unscaledTimeAsDouble);
        if (ShortcutInput.IsIdle) ClearPress();
        return activate;
    }

    private static bool CanContinueInput(Player? player, Hud? hud) =>
        player == _pressedPlayer && hud == _pressedHud && PowerBinding == _pressedBinding &&
        CanUseSelection(player, hud) && !player!.InPlaceMode() &&
        !Input.GetKeyDown(KeyCode.Escape) && !ZInput.IsExclusiveGamepadActive() &&
        !ZInput.GetButton("OpenRadial") && !ZInput.GetButton("OpenEmote") &&
        !ZInput.GetButtonDown("JoyRadial");

    internal static void UpdateInput()
    {
        ForsakenPowerRadial.PollLifetime();
        if (ShortcutInput.IsIdle) return;

        Player? player = Player.m_localPlayer;
        Hud? hud = Hud.instance;
        // When vanilla skips its GP check (e.g. chat gained focus), discard the
        // press. Once open, the menu itself suppresses that check.
        bool allowed = (ShortcutInput.IsOpen ? ForsakenPowerRadial.IsOpen : _lastPowerInputFrame == Time.frameCount) &&
                       CanContinueInput(player, hud);
        // A mouse-bound GP must not steal the selection click or close the
        // menu on release of the button that opened it.
        bool cancel = (ZInput.GetButtonDown(PowerButton) &&
                       _pressedBinding?.EndsWith("/leftButton", StringComparison.OrdinalIgnoreCase) != true) ||
                      (Input.GetMouseButtonUp(1) &&
                       _pressedBinding?.EndsWith("/rightButton", StringComparison.OrdinalIgnoreCase) != true);
        var action = ShortcutInput.UpdateMenu(allowed, cancel, Input.GetMouseButtonDown(0), Input.GetMouseButtonUp(0));
        switch (action)
        {
            case ForsakenPowerShortcutInput.Action.Open:
                InvalidateGuardianPowerCache();
                List<string> powers = GetCachedUnlockedGuardianPowers(player!);
                if (powers.Count == 0)
                {
                    ShowNoUnlockedPowers(player!);
                    CancelInput();
                }
                else if (!ForsakenPowerRadial.TryOpen(hud!, player!, powers))
                {
                    CancelInput();
                }
                break;
            case ForsakenPowerShortcutInput.Action.Commit:
                ForsakenPowerRadial.SelectAndClose(player!);
                break;
            case ForsakenPowerShortcutInput.Action.Cancel:
                ForsakenPowerRadial.Close();
                break;
        }
        ForsakenPowerRadial.UpdateDescription();
        if (ShortcutInput.IsIdle) ClearPress();
    }

    private static void ClearPress()
    {
        _pressedPlayer = null;
        _pressedHud = null;
        _pressedBinding = null;
    }

    internal static void CancelInput()
    {
        ShortcutInput.Reset();
        ForsakenPowerRadial.Close();
        ClearPress();
    }

    internal static bool TrySelectPower(Player player, string power)
    {
        if (!CanUseSelection(player, Hud.instance) ||
            ObjectDB.instance?.GetStatusEffect(power.GetStableHashCode()) == null ||
            !BossStonePerPlayerRuntime.GetUnlockedGuardianPowerNames(player).Contains(power))
        {
            return false;
        }
        if (!string.Equals(player.GetGuardianPowerName(), power, StringComparison.OrdinalIgnoreCase))
        {
            player.SetGuardianPower(power);
            player.Message(MessageHud.MessageType.TopLeft,
                BossRulesLocalization.Text(BossRulesLocalization.MessageForsakenPowerSelectedKey)
                    .Replace("{name}", GetDisplayName(power)));
        }
        return true;
    }

    private static void ShowNoUnlockedPowers(Player player) => player.Message(MessageHud.MessageType.TopLeft,
        BossRulesLocalization.Text(BossRulesLocalization.MessageForsakenPowerNoneKey));

    internal static void UpdateHudHint(Hud? hud, Player? player)
    {
        if (hud == null)
        {
            return;
        }

        string? binding = ShouldShowHudHint(hud, player) ? PowerBinding : null;
        if (string.IsNullOrEmpty(binding))
        {
            HideGuardianPowerHint(hud);
            return;
        }

        TMP_Text hintText = EnsureGuardianPowerHint(hud);
        if (!hintText.gameObject.activeSelf)
        {
            hintText.gameObject.SetActive(true);
        }

        ApplyGuardianPowerHintLayout(hud, hintText);
        string hint = GetCachedHintText(binding!);
        if (!string.Equals(hintText.text, hint, StringComparison.Ordinal))
        {
            hintText.text = hint;
        }
    }

    private static bool CanUseSelection(Player? player, Hud? hud)
    {
        if (!BossRulesConfig.IsRemoteForsakenPowerSelectionEnabled() ||
            player == null ||
            player != Player.m_localPlayer || !Application.isFocused ||
            hud == null || !hud.isActiveAndEnabled || ObjectDB.instance == null)
        {
            return false;
        }

        if (player.IsDead() || player.InCutscene() || player.IsTeleporting() || player.IsSleeping())
        {
            return false;
        }

        if ((Chat.instance != null && Chat.instance.HasFocus()) ||
            Console.IsVisible() ||
            TextInput.IsVisible() ||
            StoreGui.IsVisible() ||
            InventoryGui.IsVisible() ||
            Menu.IsVisible() ||
            (TextViewer.instance != null && TextViewer.instance.IsVisible()) ||
            Minimap.IsOpen() ||
            Minimap.InTextInput() ||
            GameCamera.InFreeFly() ||
            PlayerCustomizaton.IsBarberGuiVisible() ||
            UnifiedPopup.IsVisible() ||
            (Hud.InRadial() && !ForsakenPowerRadial.Owns(hud.m_radialMenu)) ||
            Hud.IsPieceSelectionVisible())
        {
            return false;
        }

        return true;
    }

    private static List<string> BuildUnlockedGuardianPowers(Player player)
    {
        List<string> unlockedPowers = BossStonePerPlayerRuntime.GetUnlockedGuardianPowerNames(player);
        unlockedPowers.RemoveAll(powerName => powerName.Length == 0 || ObjectDB.instance?.GetStatusEffect(powerName.GetStableHashCode()) == null);
        unlockedPowers.Sort(CompareGuardianPowerNames);
        return unlockedPowers;
    }

    private static List<string> GetCachedUnlockedGuardianPowers(Player player)
    {
        int playerInstanceId = player.GetInstanceID();
        int objectDbInstanceId = ObjectDB.instance != null ? ObjectDB.instance.GetInstanceID() : 0;
        if (_unlockedGuardianPowersDirty ||
            _cachedUnlockedGuardianPowersPlayerInstanceId != playerInstanceId ||
            _cachedUnlockedGuardianPowersObjectDbInstanceId != objectDbInstanceId)
        {
            CachedUnlockedGuardianPowers.Clear();
            CachedUnlockedGuardianPowers.AddRange(BuildUnlockedGuardianPowers(player));
            _cachedUnlockedGuardianPowersPlayerInstanceId = playerInstanceId;
            _cachedUnlockedGuardianPowersObjectDbInstanceId = objectDbInstanceId;
            _unlockedGuardianPowersDirty = false;
        }

        return CachedUnlockedGuardianPowers;
    }

    private static int CompareGuardianPowerNames(string left, string right)
    {
        int leftOrder = GetGuardianPowerOrder(left);
        int rightOrder = GetGuardianPowerOrder(right);
        int orderComparison = leftOrder.CompareTo(rightOrder);
        if (orderComparison != 0)
        {
            return orderComparison;
        }

        return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static int GetGuardianPowerOrder(string guardianPowerName)
    {
        return GuardianPowerOrder.TryGetValue(guardianPowerName ?? "", out int order) ? order : int.MaxValue;
    }

    internal static string GetDisplayName(string guardianPowerName)
    {
        string displayName = ObjectDB.instance?.GetStatusEffect(guardianPowerName.GetStableHashCode())?.m_name ?? guardianPowerName;
        return Localization.instance != null ? Localization.instance.Localize(displayName) : displayName;
    }

    private static bool ShouldShowHudHint(Hud hud, Player? player)
    {
        if (!BossRulesConfig.ShouldShowForsakenPowerShortcutHint())
        {
            return false;
        }

        if (!InputEnabled || !PlayerGuardianPowerInputPatch.Installed ||
            !BossRulesConfig.IsRemoteForsakenPowerSelectionEnabled() ||
            player == null || player != Player.m_localPlayer ||
            hud.m_gpRoot == null ||
            !hud.m_gpRoot.gameObject.activeSelf)
        {
            return false;
        }

        return GetCachedUnlockedGuardianPowers(player).Count > 0;
    }

    private static TMP_Text EnsureGuardianPowerHint(Hud hud)
    {
        int hudInstanceId = hud.GetInstanceID();
        if (_guardianPowerHintText != null &&
            _guardianPowerHintHudInstanceId == hudInstanceId &&
            _guardianPowerHintText.gameObject != null)
        {
            return _guardianPowerHintText;
        }

        DestroyGuardianPowerHint();
        TMP_Text hintTemplate = hud.m_gpCooldown != null ? hud.m_gpCooldown : hud.m_gpName;
        _guardianPowerHintText = UnityEngine.Object.Instantiate(hintTemplate, hud.m_gpRoot);
        _guardianPowerHintText.name = "BossRules_ForsakenRotateHint";
        _guardianPowerHintText.text = "";
        _guardianPowerHintText.textWrappingMode = TextWrappingModes.NoWrap;
        _guardianPowerHintText.fontSize = Mathf.Max(12f, hintTemplate.fontSize - 2f);
        _guardianPowerHintText.alignment = TextAlignmentOptions.Center;

        RectTransform hintRect = _guardianPowerHintText.rectTransform;
        hintRect.SetParent(hud.m_gpRoot, false);
        _guardianPowerHintHudInstanceId = hudInstanceId;
        return _guardianPowerHintText;
    }

    private static void DestroyGuardianPowerHint()
    {
        if (_guardianPowerHintText != null && _guardianPowerHintText.gameObject != null)
        {
            _guardianPowerHintText.gameObject.SetActive(false);
            UnityEngine.Object.Destroy(_guardianPowerHintText.gameObject);
        }

        _guardianPowerHintText = null;
        _guardianPowerHintHudInstanceId = 0;
    }

    private static void HideGuardianPowerHint(Hud hud)
    {
        if (_guardianPowerHintText != null &&
            _guardianPowerHintHudInstanceId == hud.GetInstanceID() &&
            _guardianPowerHintText.gameObject != null &&
            _guardianPowerHintText.gameObject.activeSelf)
        {
            _guardianPowerHintText.gameObject.SetActive(false);
        }
    }

    private static void ApplyGuardianPowerHintLayout(Hud hud, TMP_Text hintText)
    {
        RectTransform hintRect = hintText.rectTransform;
        RectTransform iconRect = hud.m_gpIcon.rectTransform;
        hintRect.anchorMin = iconRect.anchorMin;
        hintRect.anchorMax = iconRect.anchorMax;
        hintRect.pivot = new Vector2(0.5f, 1f);
        hintRect.anchoredPosition = new Vector2(
            iconRect.anchoredPosition.x,
            iconRect.anchoredPosition.y - iconRect.rect.height * 0.5f - GuardianPowerHintOffsetDown);
        hintRect.sizeDelta = new Vector2(Mathf.Max(iconRect.rect.width + 72f, 128f), hintRect.sizeDelta.y);
    }

    private static string GetCachedHintText(string binding)
    {
        bool radialOpen = ForsakenPowerRadial.IsOpen;
        string label = BossRulesLocalization.Text(radialOpen
            ? BossRulesLocalization.MessageForsakenPowerControlsKey
            : BossRulesLocalization.MessageForsakenPowerOpenKey);
        if (_cachedHintText.Length == 0 || _cachedHintBinding != binding ||
            _cachedHintRadialOpen != radialOpen || _cachedHintLabel != label)
        {
            _cachedHintBinding = binding;
            _cachedHintRadialOpen = radialOpen;
            _cachedHintLabel = label;
            string key = Localization.instance != null
                ? Localization.instance.GetBoundKeyString(PowerButton, true)
                : ZInput.instance.GetBoundKeyString(PowerButton, true);
            string keyLabel = $"[{key}]";
            _cachedHintText = label.Contains("{key}") ? label.Replace("{key}", keyLabel) : $"{keyLabel} {label}";
        }
        return _cachedHintText;
    }
}

// ReadPower runs inside vanilla's input gate. Menu actions run in LateUpdate,
// after the native radial has sampled the pointer.
internal sealed class ForsakenPowerShortcutInput
{
    private const double HoldSeconds = 0.33;
    internal enum Action { None, Open, Commit, Cancel }
    private enum Phase { Idle, Pressed, Opening, Open }
    private Phase _phase;
    private double _openAt;
    private bool _confirmPressed;
    internal bool IsIdle => _phase == Phase.Idle;
    internal bool IsOpen => _phase == Phase.Open;

    internal bool ReadPower(bool down, bool held, bool released, double now)
    {
        if (IsIdle && down)
        {
            _phase = Phase.Pressed;
            _openAt = now + HoldSeconds;
        }
        if (_phase != Phase.Pressed) return false;
        if (!held && !released)
        {
            Reset(); // Lost input is not a tap.
            return false;
        }
        if (now >= _openAt)
        {
            _phase = Phase.Opening;
            return false;
        }
        if (!released) return false;
        Reset();
        return true;
    }

    internal Action UpdateMenu(bool allowed, bool cancel, bool confirmDown, bool confirmUp)
    {
        if (IsIdle) return Action.None;
        if (!allowed || (IsOpen && cancel))
        {
            Reset();
            return Action.Cancel;
        }
        if (_phase == Phase.Opening)
        {
            _phase = Phase.Open;
            return Action.Open;
        }
        if (!IsOpen) return Action.None;
        if (confirmDown) _confirmPressed = true;
        // A click must start after opening and finish before control returns to the player.
        if (confirmUp && _confirmPressed)
        {
            Reset();
            return Action.Commit;
        }
        return Action.None;
    }

    internal void Reset() { _phase = Phase.Idle; _confirmPressed = false; }
}
