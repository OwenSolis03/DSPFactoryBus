using System;
using DSPCalculator.Bp;
using UnityEngine;

namespace DSPCalculator.UI
{
    /// <summary>
    /// Compact, draggable IMGUI Defense Line Builder window for generating range-optimized
    /// Dark Fog turret batteries (Gauss, Laser, Implosion, Missile, Plasma + BAB, Signal Tower,
    /// Storage Mk.I ammo buffers, Tesla power grid, and optional Supply PLS).
    /// </summary>
    public static class UIDefensePanel
    {
        public static bool IsOpen = false;
        private static Rect _windowRect = new Rect(140, 120, 440, 490);
        private static readonly DefensePlanConfig _cfg = new DefensePlanConfig();
        private static UICalcWindow _callerWindow;

        private static readonly (int id, string label)[] GaussAmmos = { (1601, "Copper"), (1602, "Titanium"), (1603, "Superalloy") };
        private static readonly (int id, string label)[] ImplosionAmmos = { (1604, "Shell"), (1605, "High-Exp"), (1606, "Crystal") };
        private static readonly (int id, string label)[] MissileAmmos = { (1609, "Missile"), (1610, "Supersonic"), (1611, "Gravity") };
        private static readonly (int id, string label)[] PlasmaAmmos = { (1607, "Plasma"), (1608, "Antimatter") };

        public static void Toggle(UICalcWindow caller)
        {
            _callerWindow = caller;
            IsOpen = !IsOpen;
        }

        public static void OnGUI()
        {
            if (!IsOpen) return;
            _windowRect = GUI.Window(99402, _windowRect, DrawWindow, "DSPFactoryBus - Defense Line Builder");
        }

        private static void DrawWindow(int id)
        {
            GUILayout.BeginVertical();

            GUILayout.Label("Frontline Width (tiles): " + _cfg.LineWidth);
            GUILayout.BeginHorizontal();
            _cfg.LineWidth = Mathf.RoundToInt(GUILayout.HorizontalSlider(_cfg.LineWidth, 16, 80));
            if (GUILayout.Button("24", GUILayout.Width(32))) _cfg.LineWidth = 24;
            if (GUILayout.Button("36", GUILayout.Width(32))) _cfg.LineWidth = 36;
            if (GUILayout.Button("48", GUILayout.Width(32))) _cfg.LineWidth = 48;
            if (GUILayout.Button("64", GUILayout.Width(32))) _cfg.LineWidth = 64;
            GUILayout.EndHorizontal();

            GUILayout.Space(8);
            GUILayout.Label("Turret Layers (auto-sorted Front -> Back by range):");

            _cfg.UseLaser = GUILayout.Toggle(_cfg.UseLaser, " Laser Turret (Front, ~30m, Power only)");
            DrawTurretAmmoRow(ref _cfg.UseGauss, "Gauss (~36m)", ref _cfg.GaussAmmoId, GaussAmmos);
            DrawTurretAmmoRow(ref _cfg.UseImplosion, "Implosion (~55m)", ref _cfg.ImplosionAmmoId, ImplosionAmmos);
            DrawTurretAmmoRow(ref _cfg.UseMissile, "Missile (~75m)", ref _cfg.MissileAmmoId, MissileAmmos);
            DrawTurretAmmoRow(ref _cfg.UsePlasma, "Plasma (~80m)", ref _cfg.PlasmaAmmoId, PlasmaAmmos);

            GUILayout.Space(8);
            GUILayout.Label("Support & Protected Rear Logistics:");
            _cfg.IncludeBAB = GUILayout.Toggle(_cfg.IncludeBAB, " Battlefield Analysis Base (BAB, protected behind turrets)");
            _cfg.IncludeSignalTower = GUILayout.Toggle(_cfg.IncludeSignalTower, " Signal Tower (protected center, Missile range boost)");
            _cfg.IncludeStorageBuffer = GUILayout.Toggle(_cfg.IncludeStorageBuffer, " Rear Storage Mk.I Ammo Buffers (protected behind BABs)");
            _cfg.IncludeLogisticsDistributors = GUILayout.Toggle(_cfg.IncludeLogisticsDistributors, " Logistics Distributors (Spinner Bots on Boxes & BABs)");
            _cfg.IncludeTeslaTowers = GUILayout.Toggle(_cfg.IncludeTeslaTowers, " Tesla Towers (protected rear power grid)");
            _cfg.IncludePLS = GUILayout.Toggle(_cfg.IncludePLS, " Attach Supply PLS (auto-demands selected ammo)");

            GUILayout.Space(12);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Generate Defense Blueprint", GUILayout.Height(34)))
            {
                GenerateAndPaste();
            }
            if (GUILayout.Button("Close", GUILayout.Width(70), GUILayout.Height(34)))
            {
                IsOpen = false;
            }
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
            GUI.DragWindow(new Rect(0, 0, 10000, 24));
        }

        private static void DrawTurretAmmoRow(ref bool enabled, string label, ref int ammoId, (int id, string label)[] options)
        {
            GUILayout.BeginHorizontal();
            enabled = GUILayout.Toggle(enabled, " " + label, GUILayout.Width(165));
            GUI.enabled = enabled;
            for (int i = 0; i < options.Length; i++)
            {
                bool selected = ammoId == options[i].id;
                string txt = selected ? "[" + options[i].label + "]" : options[i].label;
                if (GUILayout.Button(txt))
                {
                    ammoId = options[i].id;
                }
            }
            GUI.enabled = true;
            GUILayout.EndHorizontal();
        }

        private static void GenerateAndPaste()
        {
            if (GameMain.localPlanet == null)
            {
                UIRealtimeTip.Popup("You must be on a planet to paste blueprints!", true, 0);
                return;
            }

            try
            {
                bool origPls = _cfg.IncludePLS;
                if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift))
                {
                    _cfg.IncludePLS = true;
                }

                BlueprintData bp = DefenseBlueprintGenerator.Generate(_cfg);
                _cfg.IncludePLS = origPls;

                if (bp == null || bp.buildings == null || bp.buildings.Length == 0)
                {
                    UIRealtimeTip.Popup("Select at least one turret or combat building!", true, 0);
                    return;
                }

                IsOpen = false;
                if (_callerWindow != null)
                {
                    _callerWindow.CloseWindow();
                    WindowsManager.temporaryCloseBecausePasteBp = true;
                }
                GameMain.mainPlayer.controller.OpenBlueprintPasteMode(bp, GameConfig.blueprintFolder + "DSPCalcDefenseTemp.txt", true);
            }
            catch (Exception ex)
            {
                DSPCalculatorPlugin.logger?.LogError($"DefenseBlueprintGenerator failed:\n{ex}");
            }
        }
    }
}
