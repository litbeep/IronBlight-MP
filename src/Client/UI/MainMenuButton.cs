using System;
using System.Collections.Generic;
using MelonLoader;
using UnityEngine;
using UnityEngine.UI;
using IronBlightMP.Net;

namespace IronBlightMP.UI
{
    /// <summary>
    /// Adds a "Multiplayer" button cloned from "Load Game" to the MainMenu Button Grid.
    /// </summary>
    internal static class MainMenuButton
    {
        private const string GridPath = "3d GUI/MainMenu/Button Grid";
        private const string LoadGamePath = "3d GUI/MainMenu/Button Grid/Load Game";
        private const string ButtonName = "IBMP_Multiplayer";

        private static bool _armed;
        private static readonly HashSet<int> _shiftedGrids = new HashSet<int>();
        private static readonly Dictionary<int, Vector2> _origGridPos = new Dictionary<int, Vector2>();

        public static void OnScene(string sceneName)
        {
            _armed = !CoopSession.Disabled && sceneName == "MainMenu";
        }

        public static void Tick()
        {
            if (!_armed || CoopSession.Disabled) return;
            var grid = MenuClone.Find(GridPath);
            if (grid == null) return;
            if (grid.Find(ButtonName) != null)
            {
                _armed = false;
                return;
            }
            var loadGame = MenuClone.Find(LoadGamePath);
            if (loadGame == null) return;

            try
            {
                var go = MenuClone.Clone(loadGame.gameObject, grid, ButtonName);
                if (go == null) return;
                go.transform.SetSiblingIndex(loadGame.GetSiblingIndex() + 1);
                MenuClone.SetText(go.transform, "Multiplayer");
                var btn = go.GetComponent<Button>();
                MenuClone.OnClick(btn, LobbyMenu.OpenFromMainMenu);
                go.SetActive(true);

                var rt = grid.GetComponent<RectTransform>();
                if (rt != null)
                {
                    int id = grid.GetInstanceID();
                    if (_shiftedGrids.Add(id))
                    {
                        Vector2 orig = rt.anchoredPosition;
                        _origGridPos[id] = orig;
                        rt.anchoredPosition = new Vector2(orig.x, orig.y + 45f);
                    }
                }

                _armed = false;
                MelonLogger.Msg("[lobby-ui] MainMenu Multiplayer button installed");
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[lobby-ui] MainMenuButton install threw: " + e.Message);
            }
        }
    }
}
