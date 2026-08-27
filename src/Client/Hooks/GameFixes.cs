using HarmonyLib;
using Il2Cpp;

// Defensive patches for latent *vanilla* Iron Blight bugs (not co-op logic). Kept separate
// from SanityHooks so it's clear these harden the base game, not add multiplayer behavior.

namespace IronBlightMP.Hooks
{
    /// <summary>
    /// Vanilla bug: Player.SetHealthColor() calls Renderer.set_material on a null Renderer,
    /// throwing a NullReferenceException. It fires every frame from Player.Update() (hundreds
    /// of times per session), spamming the log. The material-set already fails today (Iron Blight
    /// is first-person — there's no visible player body renderer to tint), so the method does no
    /// useful work; we skip it entirely.
    ///
    /// This was a Finalizer (swallow the NRE), but on Iron Blight 1.01 the MelonLoader/Il2CppInterop
    /// finalizer/postfix trampoline access-violates, so we use a Prefix that skips the original —
    /// same net effect (no NRE, no spam), and it avoids the crashing post-original code path.
    /// </summary>
    [HarmonyPatch(typeof(Player), "SetHealthColor")]
    internal static class Player_SetHealthColor_Guard
    {
        private static bool Prefix() => false; // skip vanilla's null-Renderer no-op
    }
}
