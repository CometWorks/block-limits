using HarmonyLib;
using Sandbox.Game.Entities.Cube;

namespace ServerPlugin.Patches;

// A block moving to another builder's counts, as when a grid is given to a player.
// Grids raise no event for it.
[HarmonyPatch(typeof(MySlimBlock), nameof(MySlimBlock.TransferAuthorship))]
public static class AuthorshipPatch
{
    // ReSharper disable once UnusedMember.Local
    private static void Postfix(MySlimBlock __instance)
    {
        if (__instance.CubeGrid != null)
            Plugin.Instance?.Limits?.MarkChanged(__instance.CubeGrid);
    }
}
