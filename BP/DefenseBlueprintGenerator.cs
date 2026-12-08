using System;
using System.Collections.Generic;
using System.Linq;
using DSPCalculator.Logic;
using UnityEngine;

namespace DSPCalculator.Bp
{
    public class DefensePlanConfig
    {
        public int LineWidth = 36; // horizontal width in grid tiles

        public bool UseGauss = true;
        public int GaussAmmoId = 1601; // 1601 Copper, 1602 Titanium, 1603 Superalloy

        public bool UseLaser = true;

        public bool UseImplosion = true;
        public int ImplosionAmmoId = 1604; // 1604 Shell, 1605 High-Explosive, 1606 Crystal

        public bool UseMissile = true;
        public int MissileAmmoId = 1609; // 1609 Missile, 1610 Supersonic, 1611 Gravity

        public bool UsePlasma = false;
        public int PlasmaAmmoId = 1607; // 1607 Plasma, 1608 Antimatter

        public bool IncludeBAB = true;
        public bool IncludeSignalTower = true;
        public bool IncludeStorageBuffer = true;
        public bool IncludeTeslaTowers = true;
        public bool IncludePLS = false;
    }

    /// <summary>
    /// Generates a layered, range-optimized Dark Fog defense line blueprint:
    ///   - Automatically sorts enabled turret rows Front (North, +Y) -> Back (South, -Y)
    ///     by real LDB PrefabDesc attack ranges (shortest range in front, min-range AoE behind,
    ///     long-range missiles & anti-space plasma in the back).
    ///   - Places ammo belts protected BEHIND each ammo-fed turret row with Storage Mk.I buffers.
    ///   - Auto-spaces Battlefield Analysis Bases (BAB) by repair radius, Signal Towers at front-center,
    ///     and Tesla Towers so the entire defense line is powered and repaired.
    ///   - Optionally attaches a Supply PLS configured to demand all required ammo types.
    /// </summary>
    public static class DefenseBlueprintGenerator
    {
        public const int GaussId = 3001;
        public const int LaserId = 3002;
        public const int ImplosionId = 3003;
        public const int PlasmaId = 3004;
        public const int MissileId = 3005;
        public const int SignalTowerId = 3007;
        public const int BABId = 3009;
        public const int TeslaTowerId = 2201;
        public const int StorageMk1Id = 2101;
        public const int PLSId = 2103;

        private class TurretRowSpec
        {
            public int ItemId;
            public int AmmoId; // 0 for energy-only (Laser)
            public string Name;
            public float MinRange;
            public float MaxRange;
            public int HalfW;
            public int HalfH;
            public int StepX;
            public int SouthSlot;
            public PrefabDesc Desc;
        }

        private class AmmoLineTerminal
        {
            public int AmmoId;
            public int BeltY;
            public BlueprintBuilding LeftBelt;
        }

        public static BlueprintData Generate(DefensePlanConfig cfg)
        {
            List<TurretRowSpec> rows = BuildRangeSortedRows(cfg);
            if (rows.Count == 0 && !cfg.IncludeBAB && !cfg.IncludeSignalTower)
            {
                return null;
            }

            int beltItemId = PickBestUnlockedBeltId();
            int sorterItemId = PickBestUnlockedSorterId();
            short beltModelIdx = (short)LDB.items.Select(beltItemId).prefabDesc.modelIndex;

            List<BlueprintBuilding> buildings = new List<BlueprintBuilding>();
            List<AmmoLineTerminal> ammoTerminals = new List<AmmoLineTerminal>();

            int lineWidth = Mathf.Clamp(cfg.LineWidth, 16, 120);
            int leftMargin = cfg.IncludeStorageBuffer ? 6 : 2;
            int turretsStartX = leftMargin;
            int turretsEndX = turretsStartX + lineWidth;

            // We build from FRONT (North, Y = 0) going BACKWARD (South, decreasing Y)
            // so the front-most row always faces North (+Y) toward incoming Dark Fog waves.
            int curY = 0;

            // 1. Optional Signal Tower at Front-Center (extends Missile range & pulls Dark Fog aggro)
            if (cfg.IncludeSignalTower && TryGetBuildingFootprint(SignalTowerId, out PrefabDesc sigDesc, out int sigHW, out int sigHH))
            {
                int sigY = curY - sigHH;
                int spacing = 32;
                int count = Math.Max(1, (lineWidth + spacing - 1) / spacing);
                for (int i = 0; i < count; i++)
                {
                    int sx = turretsStartX + (int)Math.Round((i + 0.5) * lineWidth / count);
                    AddStaticBuilding(buildings, SignalTowerId, sigDesc, sx, sigY, 0f);
                }
                curY = sigY - sigHH - 2;
            }

            // 2. Place Turret Rows sorted by attack range (shortest in front -> longest in back)
            bool babPlaced = false;
            int midRowIndex = Math.Max(0, (rows.Count - 1) / 2);

            for (int r = 0; r < rows.Count; r++)
            {
                TurretRowSpec spec = rows[r];
                int turretY = curY - spec.HalfH;

                List<int> turretXs = new List<int>();
                List<BlueprintBuilding> rowTurrets = new List<BlueprintBuilding>();

                for (int x = turretsStartX + spec.HalfW; x <= turretsEndX - spec.HalfW; x += spec.StepX)
                {
                    BlueprintBuilding t = AddStaticBuilding(buildings, spec.ItemId, spec.Desc, x, turretY, 0f);
                    turretXs.Add(x);
                    rowTurrets.Add(t);
                }

                if (spec.AmmoId > 0 && rowTurrets.Count > 0)
                {
                    // Place ammo belt cleanly BEHIND (South of) this turret row
                    int beltY = turretY - spec.HalfH - 1;
                    int beltStartX = cfg.IncludeStorageBuffer ? 0 : (turretXs[0] - 2);
                    int beltEndX = turretXs[turretXs.Count - 1] + 1;

                    Dictionary<int, BlueprintBuilding> beltByX = new Dictionary<int, BlueprintBuilding>();
                    BlueprintBuilding prev = null;
                    BlueprintBuilding firstBelt = null;

                    for (int x = beltStartX; x <= beltEndX; x++)
                    {
                        int icon = (x == beltStartX) ? spec.AmmoId : 0;
                        BlueprintBuilding node = CreateBeltNode(buildings, (short)beltItemId, beltModelIdx, x, beltY, 0f, 90f, icon);
                        if (prev != null)
                        {
                            prev.outputObj = node;
                            prev.outputToSlot = 1;
                        }
                        else
                        {
                            firstBelt = node;
                        }
                        beltByX[x] = node;
                        prev = node;
                    }

                    // Connect each turret to the ammo belt via South-facing sorter
                    bool hasSlotPoses = spec.Desc.slotPoses != null && spec.Desc.slotPoses.Length > 0 && spec.SouthSlot >= 0 && spec.SouthSlot < spec.Desc.slotPoses.Length;
                    int slotXOffset = hasSlotPoses ? (int)Math.Round(spec.Desc.slotPoses[spec.SouthSlot].position.x * 0.8f) : 0;
                    for (int i = 0; i < rowTurrets.Count; i++)
                    {
                        int bx = turretXs[i] + slotXOffset;
                        if (beltByX.TryGetValue(bx, out BlueprintBuilding beltNode))
                        {
                            AddSorterToBuilding(buildings, sorterItemId, beltNode, rowTurrets[i], hasSlotPoses ? spec.SouthSlot : -1, spec.Desc, yaw: 0f, fallbackHalfH: spec.HalfH);
                        }
                    }

                    // Attach Storage Mk.I ammo buffer right beside the left end of the ammo belt (South of belt)
                    int rowBottomY = beltY - 1;
                    if (cfg.IncludeStorageBuffer && TryGetBuildingFootprint(StorageMk1Id, out PrefabDesc boxDesc, out int boxHW, out int boxHH))
                    {
                        int boxX = 2;
                        int boxY = beltY - boxHH - 1;
                        AddAmmoStorageBuffer(buildings, boxDesc, boxX, boxY, beltByX, sorterItemId);
                        rowBottomY = Math.Min(rowBottomY, boxY - boxHH - 1);
                    }

                    ammoTerminals.Add(new AmmoLineTerminal
                    {
                        AmmoId = spec.AmmoId,
                        BeltY = beltY,
                        LeftBelt = firstBelt
                    });

                    curY = rowBottomY;
                }
                else
                {
                    // Energy-only row (Laser Turret): place Tesla Towers cleanly behind if enabled
                    curY = turretY - spec.HalfH - 1;
                }

                // Insert Tesla Towers between rows to keep power coverage 100%
                if (cfg.IncludeTeslaTowers && (r == 0 || r == rows.Count - 1))
                {
                    int teslaY = curY - 1;
                    PlaceTeslaRow(buildings, turretsStartX + 2, turretsEndX - 2, teslaY, spacing: 14);
                    curY = teslaY - 2;
                }

                // Insert Battlefield Analysis Base (BAB) row right behind the front/mid lines
                // so its ~24m repair drone radius covers both front & back turret rows!
                if (cfg.IncludeBAB && !babPlaced && r == midRowIndex)
                {
                    curY = PlaceBABRow(buildings, turretsStartX, turretsEndX, curY);
                    babPlaced = true;
                }
            }

            if (cfg.IncludeBAB && !babPlaced)
            {
                curY = PlaceBABRow(buildings, turretsStartX, turretsEndX, curY);
            }

            // Ensure power coverage if no turret rows triggered Tesla placement
            if (cfg.IncludeTeslaTowers && rows.Count == 0)
            {
                PlaceTeslaRow(buildings, turretsStartX + 2, turretsEndX - 2, curY - 1, spacing: 14);
                curY -= 3;
            }

            // 3. Optional Supply PLS behind the defense line (auto-configured to demand all required ammo)
            if (cfg.IncludePLS && ammoTerminals.Count > 0)
            {
                AttachSupplyPLS(buildings, ammoTerminals, beltItemId, beltModelIdx, curY);
            }

            return FinalizeBlueprint(buildings, "DSPCalc_Defense");
        }

        private static List<TurretRowSpec> BuildRangeSortedRows(DefensePlanConfig cfg)
        {
            List<TurretRowSpec> list = new List<TurretRowSpec>();

            void TryAdd(bool enabled, int itemId, int ammoId)
            {
                if (!enabled) return;
                if (!TryGetBuildingFootprint(itemId, out PrefabDesc desc, out int hw, out int hh)) return;

                int southSlot = -1;
                if (ammoId > 0 && desc.slotPoses != null && desc.slotPoses.Length > 0)
                {
                    float bestScore = float.MaxValue;
                    for (int s = 0; s < desc.slotPoses.Length; s++)
                    {
                        Vector3 p = desc.slotPoses[s].position;
                        // Prefer South-facing (z < 0) slot closest to center X
                        float score = (p.z < -0.1f ? 0f : 100f) + Math.Abs(p.x);
                        if (score < bestScore)
                        {
                            bestScore = score;
                            southSlot = s;
                        }
                    }
                }
                DSPCalculatorPlugin.logger?.LogInfo(
                    $"Defense turret {itemId}: slotPoses={(desc.slotPoses?.Length ?? 0)}, portPoses={(desc.portPoses?.Length ?? 0)}, half=({hw},{hh}), range=({desc.turretMinAttackRange:F0}-{desc.turretMaxAttackRange:F0})");

                float maxR = desc.turretMaxAttackRange > 0 ? desc.turretMaxAttackRange : desc.turretSpaceAttackRange;
                list.Add(new TurretRowSpec
                {
                    ItemId = itemId,
                    AmmoId = ammoId,
                    Name = LDB.items.Select(itemId)?.name ?? itemId.ToString(),
                    MinRange = desc.turretMinAttackRange,
                    MaxRange = maxR,
                    HalfW = hw,
                    HalfH = hh,
                    StepX = hw * 2 + 1,
                    SouthSlot = southSlot,
                    Desc = desc
                });
            }

            TryAdd(cfg.UseLaser, LaserId, 0);
            TryAdd(cfg.UseGauss, GaussId, cfg.GaussAmmoId);
            TryAdd(cfg.UseImplosion, ImplosionId, cfg.ImplosionAmmoId);
            TryAdd(cfg.UseMissile, MissileId, cfg.MissileAmmoId);
            TryAdd(cfg.UsePlasma, PlasmaId, cfg.PlasmaAmmoId);

            // Sort shortest max-range first (Front line) -> longest max-range last (Back line)
            return list
                .OrderBy(r => r.MaxRange)
                .ThenBy(r => r.MinRange)
                .ToList();
        }

        private static bool TryGetBuildingFootprint(int itemId, out PrefabDesc desc, out int halfW, out int halfH)
        {
            desc = null;
            halfW = 1;
            halfH = 1;
            ItemProto item = LDB.items.Select(itemId);
            if (item == null || item.prefabDesc == null) return false;
            desc = item.prefabDesc;

            float extX = desc.buildCollider.ext.x;
            float extZ = desc.buildCollider.ext.z;
            if (extX < 0.1f) extX = 1.5f;
            if (extZ < 0.1f) extZ = 1.5f;

            halfW = Math.Max(1, (int)Math.Ceiling(extX * 0.8f));
            halfH = Math.Max(1, (int)Math.Ceiling(extZ * 0.8f));
            return true;
        }

        private static int PlaceBABRow(List<BlueprintBuilding> buildings, int startX, int endX, int curY)
        {
            if (!TryGetBuildingFootprint(BABId, out PrefabDesc babDesc, out int hw, out int hh))
            {
                return curY;
            }

            int babY = curY - hh - 1;
            int width = Math.Max(1, endX - startX);
            // BAB repair drone coverage radius is ~24m (~19 grid tiles), space every 20 tiles for overlapping coverage
            int spacing = 20;
            int count = Math.Max(1, (width + spacing - 1) / spacing);

            for (int i = 0; i < count; i++)
            {
                int bx = startX + (int)Math.Round((i + 0.5) * width / count);
                AddStaticBuilding(buildings, BABId, babDesc, bx, babY, 0f);
            }

            return babY - hh - 2;
        }

        private static void PlaceTeslaRow(List<BlueprintBuilding> buildings, int startX, int endX, int y, int spacing)
        {
            ItemProto tesla = LDB.items.Select(TeslaTowerId);
            if (tesla == null || tesla.prefabDesc == null) return;

            for (int x = startX; x <= endX; x += spacing)
            {
                AddStaticBuilding(buildings, TeslaTowerId, tesla.prefabDesc, x, y, 0f);
            }
            if ((endX - startX) % spacing > spacing / 2)
            {
                AddStaticBuilding(buildings, TeslaTowerId, tesla.prefabDesc, endX, y, 0f);
            }
        }

        private static void AddAmmoStorageBuffer(
            List<BlueprintBuilding> buildings,
            PrefabDesc boxDesc,
            int boxX,
            int boxY,
            Dictionary<int, BlueprintBuilding> beltByX,
            int sorterItemId)
        {
            BlueprintBuilding box = AddStaticBuilding(buildings, StorageMk1Id, boxDesc, boxX, boxY, 0f);
            if (boxDesc.slotPoses == null || boxDesc.slotPoses.Length == 0) return;

            // Find North-facing slots (z > 0.2) to connect with the ammo belt directly North of the box
            List<int> northSlots = new List<int>();
            for (int s = 0; s < boxDesc.slotPoses.Length; s++)
            {
                if (boxDesc.slotPoses[s].position.z > 0.2f)
                    northSlots.Add(s);
            }
            if (northSlots.Count < 2) return;
            northSlots.Sort((a, b) => boxDesc.slotPoses[a].position.x.CompareTo(boxDesc.slotPoses[b].position.x));

            int inSlot = northSlots[0];
            int outSlot = northSlots[northSlots.Count - 1];

            int inX = boxX + (int)Math.Round(boxDesc.slotPoses[inSlot].position.x * 0.8f);
            int outX = boxX + (int)Math.Round(boxDesc.slotPoses[outSlot].position.x * 0.8f);

            if (beltByX.TryGetValue(inX, out BlueprintBuilding inBelt))
            {
                AddSorterToBuilding(buildings, sorterItemId, inBelt, box, inSlot, boxDesc, yaw: 180f);
            }
            if (beltByX.TryGetValue(outX, out BlueprintBuilding outBelt))
            {
                AddSorterFromBuilding(buildings, sorterItemId, box, outSlot, outBelt, boxDesc, yaw: 0f);
            }
        }

        private static void AttachSupplyPLS(
            List<BlueprintBuilding> buildings,
            List<AmmoLineTerminal> terminals,
            int beltItemId,
            short beltModelIdx,
            int curY)
        {
            ItemProto plsItem = LDB.items.Select(PLSId);
            PrefabDesc plsDesc = plsItem?.prefabDesc;
            if (plsItem == null || plsDesc == null || plsDesc.portPoses == null) return;

            // Deduplicate ammo types (up to 4 storage kinds per PLS)
            List<int> uniqueAmmos = terminals.Select(t => t.AmmoId).Distinct().Take(BpDB.PLSMaxStorageKinds).ToList();

            int plsX = -6;
            int plsY = curY - 4;

            BlueprintBuilding pls = new BlueprintBuilding
            {
                index = buildings.Count,
                areaIndex = 0,
                localOffset_x = plsX,
                localOffset_y = plsY,
                localOffset_z = 0f,
                localOffset_x2 = plsX,
                localOffset_y2 = plsY,
                localOffset_z2 = 0f,
                itemId = PLSId,
                modelIndex = (short)plsDesc.modelIndex,
                parameters = new int[2048]
            };
            pls.parameters[320] = BpDB.stationParam320;
            pls.parameters[321] = BpDB.stationParam321;
            pls.parameters[322] = BpDB.stationParam322;
            pls.parameters[323] = BpDB.stationParam323;
            pls.parameters[324] = BpDB.stationParam324;
            pls.parameters[325] = BpDB.stationParam325;
            pls.parameters[326] = BpDB.stationParam326;
            pls.parameters[327] = BpDB.stationParam327;

            Dictionary<int, int> storageIdxByAmmo = new Dictionary<int, int>();
            for (int i = 0; i < uniqueAmmos.Count; i++)
            {
                int ammoId = uniqueAmmos[i];
                pls.parameters[i * 6] = ammoId;
                pls.parameters[i * 6 + 1] = 2; // Local Demand
                pls.parameters[i * 6 + 3] = 2000;
                storageIdxByAmmo[ammoId] = i;
            }
            buildings.Add(pls);

            // Pick North-facing ports on PLS (z > 1.5) sorted left-to-right
            List<int> northSlots = new List<int>();
            for (int s = 0; s < plsDesc.portPoses.Length; s++)
            {
                if (plsDesc.portPoses[s].position.z > 1.5f) northSlots.Add(s);
            }
            northSlots.Sort((a, b) => plsDesc.portPoses[a].position.x.CompareTo(plsDesc.portPoses[b].position.x));

            // Sort terminals bottom-to-top so inner lanes don't cross outer lanes
            List<AmmoLineTerminal> sortedTerms = terminals.OrderBy(t => t.BeltY).ToList();
            for (int i = 0; i < sortedTerms.Count && i < northSlots.Count; i++)
            {
                AmmoLineTerminal term = sortedTerms[i];
                if (!storageIdxByAmmo.TryGetValue(term.AmmoId, out int sIdx)) continue;

                // Rightmost PLS port goes to bottom-most ammo row -> planar, zero crossings!
                int slot = northSlots[northSlots.Count - 1 - i];
                pls.parameters[192 + slot * 4] = 1; // output from PLS
                pls.parameters[192 + slot * 4 + 1] = sIdx + 1;

                float px = plsX + plsDesc.portPoses[slot].position.x * 0.8f;
                float py = plsY + plsDesc.portPoses[slot].position.z * 0.8f;
                int laneX = (int)Math.Round(px);
                int startY = (int)Math.Ceiling(py + 0.01f);
                int targetX = (int)Math.Round(term.LeftBelt.localOffset_x);

                // Vertical run North from PLS port to term.BeltY, then East into term.LeftBelt
                BlueprintBuilding portBelt = CreateBeltNode(buildings, (short)beltItemId, beltModelIdx, px, py, 0f, 0f, term.AmmoId);
                portBelt.inputObj = pls;
                portBelt.inputFromSlot = slot;
                BlueprintBuilding prev = portBelt;

                for (int y = startY; y <= term.BeltY; y++)
                {
                    BlueprintBuilding node = CreateBeltNode(buildings, (short)beltItemId, beltModelIdx, laneX, y, 0f, (y == term.BeltY ? 90f : 0f), 0);
                    prev.outputObj = node;
                    prev.outputToSlot = 1;
                    prev = node;
                }

                for (int x = laneX + 1; x < targetX; x++)
                {
                    BlueprintBuilding node = CreateBeltNode(buildings, (short)beltItemId, beltModelIdx, x, term.BeltY, 0f, 90f, 0);
                    prev.outputObj = node;
                    prev.outputToSlot = 1;
                    prev = node;
                }

                prev.outputObj = term.LeftBelt;
                prev.outputToSlot = 1;
            }
        }

        private static BlueprintBuilding AddStaticBuilding(List<BlueprintBuilding> buildings, int itemId, PrefabDesc desc, int x, int y, float yaw)
        {
            BlueprintBuilding b = new BlueprintBuilding
            {
                index = buildings.Count,
                areaIndex = 0,
                localOffset_x = x,
                localOffset_y = y,
                localOffset_z = 0f,
                localOffset_x2 = x,
                localOffset_y2 = y,
                localOffset_z2 = 0f,
                yaw = yaw,
                yaw2 = yaw,
                itemId = (short)itemId,
                modelIndex = (short)desc.modelIndex,
                parameters = new int[0]
            };
            buildings.Add(b);
            return b;
        }

        private static BlueprintBuilding CreateBeltNode(
            List<BlueprintBuilding> buildings,
            short itemId,
            short modelIndex,
            float x,
            float y,
            float z,
            float yaw,
            int icon)
        {
            BlueprintBuilding b = new BlueprintBuilding
            {
                index = buildings.Count,
                areaIndex = 0,
                localOffset_x = x,
                localOffset_y = y,
                localOffset_z = z,
                localOffset_x2 = x,
                localOffset_y2 = y,
                localOffset_z2 = z,
                yaw = yaw,
                yaw2 = yaw,
                inputToSlot = 1,
                itemId = itemId,
                modelIndex = modelIndex,
                parameters = icon > 0 ? new int[] { icon, 0 } : new int[0]
            };
            buildings.Add(b);
            return b;
        }

        private static void AddSorterToBuilding(
            List<BlueprintBuilding> buildings,
            int sorterItemId,
            BlueprintBuilding fromBelt,
            BlueprintBuilding toBuilding,
            int toSlot,
            PrefabDesc targetDesc,
            float yaw,
            int fallbackHalfH = 1)
        {
            float sx2;
            float sy2;
            if (toSlot >= 0 && targetDesc.slotPoses != null && toSlot < targetDesc.slotPoses.Length)
            {
                sx2 = toBuilding.localOffset_x + targetDesc.slotPoses[toSlot].position.x * 0.8f;
                sy2 = toBuilding.localOffset_y + targetDesc.slotPoses[toSlot].position.z * 0.8f;
            }
            else
            {
                sx2 = toBuilding.localOffset_x;
                sy2 = toBuilding.localOffset_y - fallbackHalfH;
                toSlot = 0;
            }
            float sy1 = fromBelt.localOffset_y;
            int dist = Math.Max(1, (int)Math.Round(Math.Abs(sy2 - sy1)));

            BlueprintBuilding s = new BlueprintBuilding
            {
                index = buildings.Count,
                areaIndex = 0,
                localOffset_x = sx2,
                localOffset_y = sy1,
                localOffset_z = 0f,
                localOffset_x2 = sx2,
                localOffset_y2 = sy2,
                localOffset_z2 = 0f,
                yaw = yaw,
                yaw2 = yaw,
                inputToSlot = 1,
                inputFromSlot = -1,
                outputToSlot = toSlot,
                inputObj = fromBelt,
                outputObj = toBuilding,
                itemId = (short)sorterItemId,
                modelIndex = (short)LDB.items.Select(sorterItemId).prefabDesc.modelIndex,
                parameters = new int[] { dist }
            };
            buildings.Add(s);
        }

        private static void AddSorterFromBuilding(
            List<BlueprintBuilding> buildings,
            int sorterItemId,
            BlueprintBuilding fromBuilding,
            int fromSlot,
            BlueprintBuilding toBelt,
            PrefabDesc sourceDesc,
            float yaw)
        {
            float sx1 = fromBuilding.localOffset_x + sourceDesc.slotPoses[fromSlot].position.x * 0.8f;
            float sy1 = fromBuilding.localOffset_y + sourceDesc.slotPoses[fromSlot].position.z * 0.8f;
            float sy2 = toBelt.localOffset_y;
            int dist = Math.Max(1, (int)Math.Round(Math.Abs(sy2 - sy1)));

            BlueprintBuilding s = new BlueprintBuilding
            {
                index = buildings.Count,
                areaIndex = 0,
                localOffset_x = sx1,
                localOffset_y = sy1,
                localOffset_z = 0f,
                localOffset_x2 = sx1,
                localOffset_y2 = sy2,
                localOffset_z2 = 0f,
                yaw = yaw,
                yaw2 = yaw,
                inputToSlot = 1,
                inputFromSlot = fromSlot,
                outputToSlot = -1,
                inputObj = fromBuilding,
                outputObj = toBelt,
                itemId = (short)sorterItemId,
                modelIndex = (short)LDB.items.Select(sorterItemId).prefabDesc.modelIndex,
                parameters = new int[] { dist }
            };
            buildings.Add(s);
        }

        private static int PickBestUnlockedBeltId()
        {
            int maxTier = DSPCalculatorPlugin.CleanBusMaxBeltTier?.Value ?? 0;
            int[] beltIds = new int[] { 2001, 2002, 2003 };
            int best = 2001;
            for (int i = 0; i < beltIds.Length; i++)
            {
                if (maxTier > 0 && (i + 1) > maxTier) break;
                if (GameMain.history != null && GameMain.history.ItemUnlocked(beltIds[i]))
                {
                    best = beltIds[i];
                }
            }
            return best;
        }

        private static int PickBestUnlockedSorterId()
        {
            int maxTier = DSPCalculatorPlugin.CleanBusMaxSorterTier?.Value ?? 0;
            int[] sorterIds = new int[] { 2011, 2012, 2013 };
            int best = 2011;
            for (int i = 0; i < sorterIds.Length; i++)
            {
                if (maxTier > 0 && (i + 1) > maxTier) break;
                if (GameMain.history != null && GameMain.history.ItemUnlocked(sorterIds[i]))
                {
                    best = sorterIds[i];
                }
            }
            return best;
        }

        private static BlueprintData FinalizeBlueprint(List<BlueprintBuilding> buildings, string desc)
        {
            BlueprintData bp = BpBuilder.CreateEmpty();
            if (buildings.Count == 0) return bp;

            float minX = float.MaxValue, maxX = float.MinValue;
            float minY = float.MaxValue, maxY = float.MinValue;

            foreach (BlueprintBuilding b in buildings)
            {
                minX = Math.Min(minX, Math.Min(b.localOffset_x, b.localOffset_x2));
                maxX = Math.Max(maxX, Math.Max(b.localOffset_x, b.localOffset_x2));
                minY = Math.Min(minY, Math.Min(b.localOffset_y, b.localOffset_y2));
                maxY = Math.Max(maxY, Math.Max(b.localOffset_y, b.localOffset_y2));
            }

            float shiftX = (float)Math.Floor(minX);
            float shiftY = (float)Math.Floor(minY);

            foreach (BlueprintBuilding b in buildings)
            {
                b.localOffset_x -= shiftX;
                b.localOffset_x2 -= shiftX;
                b.localOffset_y -= shiftY;
                b.localOffset_y2 -= shiftY;
            }

            int w = (int)Math.Ceiling(maxX - shiftX) + 1;
            int h = (int)Math.Ceiling(maxY - shiftY) + 1;

            bp.shortDesc = desc;
            bp.dragBoxSize_x = w;
            bp.dragBoxSize_y = h;
            bp.areas[0].width = w;
            bp.areas[0].height = h;
            bp.buildings = buildings.ToArray();
            return bp;
        }
    }
}
