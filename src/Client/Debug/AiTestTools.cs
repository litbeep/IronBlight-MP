using System;
using System.Collections.Generic;
using Il2Cpp;
using IronBlightMP.Hooks;

namespace IronBlightMP.Debugging
{
    internal static unsafe partial class AiTest
    {
        /// <summary>The game's animation library: is its loop alive, how full is it, what did TweenGuard cut.</summary>
        private static Dictionary<string, object> CmdTweens(Args args)
        {
            int used = 0;
            var all = LeanTween.tweens;
            var list = new List<string>();
            for (int i = 0; all != null && i < all.Length; i++)
            {
                if (all[i] == null || !all[i].toggle) continue;
                used++;
                if (args.Bool("list", false)) list.Add($"{i}: {TweenGuard.Describe(all[i])} {all[i].passed:F2}/{all[i].time:F2}");
            }
            var cur = LeanTween.tween;
            var ui = InventoryUI.instance;
            return new Dictionary<string, object>
            {
                ["behind"] = TweenGuard.Behind, ["used"] = used, ["max"] = LeanTween.maxTweens, ["cut"] = TweenGuard.Cut, ["list"] = list,
                ["current"] = cur != null && cur.toggle ? TweenGuard.Describe(cur) : null,
                ["inventory"] = ui != null && ui.isBackpackToggled, ["canToggle"] = ui != null && ui.canToggle,
            };
        }

        /// <summary>Take a tool in hand as a click on it in the open inventory does (that closes the inventory); then what the lock would do.</summary>
        private static Dictionary<string, object> CmdToolHand(Args args)
        {
            var h = PuzzleKeyHandler.instance ?? throw new InvalidOperationException("no PuzzleKeyHandler");
            if (args.Has("type")) { h.currentKeyType = (PuzzleKey.KeyType)(int)args.Float("type", 0f); h.SetKeyStates(); }
            var res = CmdKeyState(args);
            foreach (var k in h.puzzleKeys)
                if (k != null && k.keyType == h.currentKeyType) { res["inHand"] = k.itemObject != null && k.itemObject.activeSelf; res["unlockTime"] = k.unlockTime; }
            if (args.Has("lock"))
                foreach (var pl in SceneAll<PuzzleLock>())
                    if (Sync.LootSync.GuidOf(pl.gameObject) == args.Str("lock"))
                    { res["movesPlayer"] = pl.isMovePlayer; res["movePos"] = pl.playerMovePos != null ? V(pl.playerMovePos.position) : null; res["unlocked"] = pl.isUnlocked; }
            return res;
        }
    }
}
