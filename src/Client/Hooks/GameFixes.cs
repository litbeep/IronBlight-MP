using HarmonyLib;
using Il2Cpp;

// Defensive patches for latent *vanilla* Iron Blight bugs (not co-op logic). Kept separate
// from SanityHooks so it's clear these harden the base game, not add multiplayer behavior.

namespace IronBlightMP.Hooks
{
    /// <summary>
    /// Vanilla bug: Player.SetHealthColor() calls Renderer.set_material on a null Renderer,
    /// throwing a NullReferenceException. It fires every frame from Player.Update() (hundreds
    /// of times per session), spamming the log. The material-set already fails today, so
    /// swallowing the exception changes no intended behavior — it just stops the spam that
    /// would otherwise bury our own logs, and hardens a path co-op leans on harder.
    /// (Confirmed vanilla: the same NRE floods Unity's Player.log via the Update() path,
    /// which the mod never touches.)
    /// </summary>
    [HarmonyPatch(typeof(Player), "SetHealthColor")]
    internal static class Player_SetHealthColor_Guard
    {
        private static System.Exception Finalizer(System.Exception __exception) => null;
    }
}
