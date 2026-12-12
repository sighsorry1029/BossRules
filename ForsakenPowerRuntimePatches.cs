using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;

namespace BossRules;

[HarmonyPatch(typeof(Player), "Update", new Type[0])]
internal static class PlayerGuardianPowerInputPatch
{
    internal static bool Installed { get; private set; }

    // Change only the keyboard action that branches to the native power start.
    // The game's input guards, controller alternatives and activation stay intact.
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        var down = AccessTools.Method(typeof(ZInput), nameof(ZInput.GetButtonDown), new[] { typeof(string) });
        var start = AccessTools.Method(typeof(Player), nameof(Player.StartGuardianPower), Type.EmptyTypes);
        int match = -1;
        for (int i = 0; i + 2 < code.Count; i++)
        {
            if (!code[i].Is(OpCodes.Ldstr, ForsakenPowerSelectionRuntime.PowerButton) || !code[i + 1].Calls(down))
                continue;

            var branch = code[i + 2];
            if (match >= 0 || (branch.opcode != OpCodes.Brtrue && branch.opcode != OpCodes.Brtrue_S) ||
                branch.operand is not Label target)
                return KeepVanilla(code);

            int destination = code.FindIndex(instruction => instruction.labels.Contains(target));
            if (destination < 0 || destination + 1 >= code.Count ||
                code[destination].opcode != OpCodes.Ldarg_0 || !code[destination + 1].Calls(start))
                return KeepVanilla(code);
            match = i;
        }

        if (match < 0) return KeepVanilla(code);
        // Preserve labels and exception boundaries on both original instructions.
        code[match].opcode = OpCodes.Ldarg_0;
        code[match].operand = null;
        code[match + 1].operand = AccessTools.Method(typeof(ForsakenPowerSelectionRuntime),
            nameof(ForsakenPowerSelectionRuntime.ReadPowerButton));
        Installed = true;
        return code;
    }

    private static IEnumerable<CodeInstruction> KeepVanilla(List<CodeInstruction> code)
    {
        Installed = false;
        BossRulesPlugin.BossRulesLogger.LogWarning("Could not identify the Forsaken Power input in Player.Update. Keeping vanilla input and disabling radial selection.");
        return code;
    }
}

[HarmonyPatch(typeof(Player), nameof(Player.ActivateGuardianPower))]
internal static class PlayerActivateGuardianPowerForsakenPowerPatch
{
    private static void Prefix(Player __instance, out float? __state)
    {
        __state = null;
        if (ForsakenPowerRuntime.TryOverrideGuardianPowerAdrenalineGain(__instance, out float originalValue) &&
            !float.IsNaN(originalValue))
        {
            __state = originalValue;
        }
    }

    private static void Postfix(Player __instance, ref float? __state)
    {
        RestoreGuardianPowerAdrenaline(__instance, ref __state);
    }

    private static Exception? Finalizer(Player __instance, ref float? __state, Exception? __exception)
    {
        RestoreGuardianPowerAdrenaline(__instance, ref __state);
        return __exception;
    }

    private static void RestoreGuardianPowerAdrenaline(Player player, ref float? state)
    {
        if (state.HasValue)
        {
            ForsakenPowerRuntime.GuardianPowerAdrenalineRef(player) = state.Value;
            state = null;
        }
    }
}

[HarmonyPatch(typeof(Hud), "UpdateGuardianPower")]
internal static class HudUpdateGuardianPowerForsakenPowerSelectionPatch
{
    private static void Postfix(Player player)
    {
        ForsakenPowerSelectionRuntime.UpdateHudHint(Hud.instance, player);
    }
}
