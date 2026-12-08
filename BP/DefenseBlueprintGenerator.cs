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
        public bool IncludeLogisticsDistributors = true; // Spinner-drone hats (2107) on Storage boxes & BABs
        public bool IncludeTeslaTowers = true;
        public bool IncludePLS = false;
    }

    /// <summary>
    /// Generates a hardened, range-layered Dark Fog defense fortress:
    ///   FRONT (North, +Y) -> BACK (South, -Y):
    ///   1. Turret rows sorted by real LDB attack ranges (Laser/Gauss front -> Implosion mid -> Missile/Plasma back).
    ///      Ammo belts run cleanly PROTECTED behind each ammo-fed turret row.
    ///   2. Protected Rear Support Zone (behind ALL turrets):
    ///      - Battlefield Analysis Bases (BAB) auto-spaced by repair drone radius + optional Logistics Distributor hat.
    ///      - Signal Tower safely positioned behind the front line (extends Missile range without getting instantly sniped).
    ///      - Tesla Towers safely tucked behind turrets so the power grid cannot be knocked out from the front.
    ///      - Storage Mk.I Ammo Buffers in the protected rear row, feeding forward to each ammo belt,
    ///        with optional Logistics Distributor (spinner drone) hats pre-configured to Demand each ammo type!
    ///      - Optional Supply PLS behind the rear logistics row.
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
        public const int LogisticsDistributorId = 2107;

        private class TurretRowSpec
        {
            public int ItemId;
            public int AmmoId; // 0 for energy-only (Laser)
            public float MinRange;
            public float MaxRange;
            public int HalfW;
            public int HalfH;
            public int StepX;
            public int SouthSlot;
            public PrefabDesc Desc;
        }

        private class AmmoRowFeed
        {
            public int AmmoId;
            public int BeltY;
            public BlueprintBuilding LeftBelt;
            public BlueprintBuilding InputStubBelt; // south entry belt of rear Storage box (if no distributor)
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
            List<AmmoRowFeed> ammoRows = new List<AmmoRowFeed>();

            int lineWidth = Mathf.Clamp(cfg.LineWidth, 16, 120);
            // Reserve 1 vertical feed column per ammo-fed turret row on the protected left flank
            int ammoRowCount = rows.Count(r => r.AmmoId > 0);
            int leftFeedWidth = Math.Max(2, ammoRowCount * 2 + 2);
            int turretsStartX = leftFeedWidth;
            int turretsEndX = turretsStartX + lineWidth;

            // Build from FRONT (North, Y = 0) going BACKWARD (South, decreasing Y)
            int curY = 0;

            // 1. Armored Front -> Back Turret Rows (NO vulnerable Tesla/Storage exposed at the front!)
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
                    // Protected ammo belt directly BEHIND (South of) this turret row
                    int beltY = turretY - spec.HalfH - 1;
                    int beltStartX = turretsStartX;
                    int beltEndX = turretXs[turretXs.Count - 1];

                    Dictionary<int, BlueprintBuilding> beltByX = new Dictionary<int, BlueprintBuilding>();
                    BlueprintBuilding prev = null;
                    BlueprintBuilding firstBelt = null;

                    for (int x = beltStartX; x <= beltEndX; x++)
                    {
                        int icon = (!cfg.IncludeStorageBuffer && x == beltStartX) ? spec.AmmoId : 0;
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

                    // Connect each turret via South-facing sorter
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

                    ammoRows.Add(new AmmoRowFeed
                    {
                        AmmoId = spec.AmmoId,
                        BeltY = beltY,
                        LeftBelt = firstBelt
                    });

                    curY = beltY - 2;
                }
                else
                {
                    curY = turretY - spec.HalfH - 2;
                }
            }

            // 2. Protected Rear Support Row (BEHIND ALL TURRETS!):
            //    BABs + Signal Tower + Tesla Towers (safely shielded by the entire turret wall!)
            int supportTopY = curY;

            if (cfg.IncludeTeslaTowers)
            {
                // Power line tucked safely behind the turret wall (14m radius reaches front & rear!)
                int teslaY = curY - 1;
                PlaceTeslaRow(buildings, turretsStartX + 2, turretsEndX - 2, teslaY, spacing: 14);
                curY = teslaY - 2;
            }

            if (cfg.IncludeBAB || cfg.IncludeSignalTower)
            {
                curY = PlaceProtectedSupportRow(buildings, turretsStartX, turretsEndX, curY, cfg);
            }

            // 3. Protected Rear Ammo Logistics Row (Storage Mk.I + optional Logistics Distributor spinner hats!)
            //    Placed safely behind the BABs, feeding forward along the left corridor into each ammo belt.
            if (ammoRows.Count > 0 && (cfg.IncludeStorageBuffer || cfg.IncludeLogisticsDistributors))
            {
                curY = PlaceRearAmmoStorageRow(buildings, ammoRows, beltItemId, beltModelIdx, sorterItemId, curY, cfg);
            }
            else if (ammoRows.Count > 0 && cfg.IncludePLS)
            {
                // Route left ends down to rear for PLS if Storage is disabled
                foreach (AmmoRowFeed ar in ammoRows) ar.InputStubBelt = ar.LeftBelt;
            }

            // 4. Second rear Tesla row if logistics/PLS is deep so rear boxes & distributors are powered too
            if (cfg.IncludeTeslaTowers && (cfg.IncludeStorageBuffer || cfg.IncludeLogisticsDistributors || cfg.IncludePLS))
            {
                int rearTeslaY = curY - 1;
                PlaceTeslaRow(buildings, 2, turretsEndX - 2, rearTeslaY, spacing: 14);
                curY = rearTeslaY - 2;
            }

            // 5. Optional Supply PLS in the protected rear
            if (cfg.IncludePLS && ammoRows.Count > 0)
            {
                AttachSupplyPLS(buildings, ammoRows, beltItemId, beltModelIdx, curY);
            }

            return FinalizeBlueprint(buildings, "DSPCalc_Defense");
        }

        private static int PlaceProtectedSupportRow(
            List<BlueprintBuilding> buildings,
            int startX,
            int endX,
            int curY,
            DefensePlanConfig cfg)
        {
            int width = Math.Max(1, endX - startX);
            int maxHalfH = 2;

            PrefabDesc babDesc = null, sigDesc = null;
            int babHW = 0, babHH = 0, sigHW = 0, sigHH = 0;
            bool hasBab = cfg.IncludeBAB && TryGetBuildingFootprint(BABId, out babDesc, out babHW, out babHH);
            bool hasSig = cfg.IncludeSignalTower && TryGetBuildingFootprint(SignalTowerId, out sigDesc, out sigHW, out sigHH);

            if (!hasBab && !hasSig) return curY;

            if (hasBab) maxHalfH = Math.Max(maxHalfH, babHH);
            if (hasSig) maxHalfH = Math.Max(maxHalfH, sigHH);

            int rowY = curY - maxHalfH;
            int centerX = (startX + endX) / 2;

            // Place Signal Tower at protected center behind turrets
            if (hasSig)
            {
                AddStaticBuilding(buildings, SignalTowerId, sigDesc, centerX, rowY, 0f);
            }

            // Place BABs spaced every ~20 tiles, avoiding the Signal Tower center slot if present
            if (hasBab)
            {
                int spacing = 20;
                int count = Math.Max(1, (width + spacing - 1) / spacing);
                if (hasSig && count == 1)
                {
                    // Place BAB cleanly to the left of the Signal Tower
                    int bx = Math.Max(startX + babHW, centerX - babHW - sigHW - 2);
                    BlueprintBuilding bab = AddStaticBuilding(buildings, BABId, babDesc, bx, rowY, 0f);
                    if (cfg.IncludeLogisticsDistributors)
                    {
                        TryAddLogisticsDistributor(buildings, bab, babDesc, storageMode: 1, filterItemId: 0); // Supply loot
                    }
                }
                else
                {
                    for (int i = 0; i < count; i++)
                    {
                        int bx = startX + (int)Math.Round((i + 0.5) * width / count);
                        if (hasSig && Math.Abs(bx - centerX) < babHW + sigHW + 2)
                        {
                            bx = (bx <= centerX)
                                ? Math.Max(startX + babHW, centerX - babHW - sigHW - 2)
                                : Math.Min(endX - babHW, centerX + babHW + sigHW + 2);
                        }
                        BlueprintBuilding bab = AddStaticBuilding(buildings, BABId, babDesc, bx, rowY, 0f);
                        if (cfg.IncludeLogisticsDistributors)
                        {
                            TryAddLogisticsDistributor(buildings, bab, babDesc, storageMode: 1, filterItemId: 0); // Supply loot
                        }
                    }
                }
            }

            return rowY - maxHalfH - 2;
        }

        /// <summary>
        /// Places all Storage Mk.I ammo buffers in a safe rear row behind the BABs.
        /// Each box feeds forward along its own planar vertical belt column on the left flank
        /// directly into its turret row's ammo belt. ZERO red sorters!
        /// </summary>
        private static int PlaceRearAmmoStorageRow(
            List<BlueprintBuilding> buildings,
            List<AmmoRowFeed> ammoRows,
            int beltItemId,
            short beltModelIdx,
            int sorterItemId,
            int curY,
            DefensePlanConfig cfg)
        {
            if (!TryGetBuildingFootprint(StorageMk1Id, out PrefabDesc boxDesc, out int boxHW, out int boxHH))
            {
                return curY;
            }

            // Find exact ground-level North-center (output) and South-center (input) slots on Storage Mk.I
            int northCenterSlot = FindGroundWallSlot(boxDesc, northFace: true);
            int southCenterSlot = FindGroundWallSlot(boxDesc, northFace: false);

            int boxY = curY - boxHH - 2;

            // Sort ammoRows bottom-to-top by BeltY so rightmost box feeds lowest row -> 100% planar, zero crossings!
            List<AmmoRowFeed> sorted = ammoRows.OrderBy(a => a.BeltY).ToList();

            // Place boxes side-by-side at x = 2, 6, 10... (4 tiles apart for 3x3 boxes -> 1 empty tile between boxes)
            // Assign rightmost feed column to lowest BeltY so vertical runs never cross horizontal runs!
            for (int i = 0; i < sorted.Count; i++)
            {
                AmmoRowFeed feed = sorted[i];
                int boxX = 2 + (sorted.Count - 1 - i) * 4;
                int laneX = 1 + (sorted.Count - 1 - i) * 2; // planar vertical column on the left flank

                BlueprintBuilding box = AddStaticBuilding(buildings, StorageMk1Id, boxDesc, boxX, boxY, 0f);

                // Snap Logistics Distributor (spinner drone hat, 2107) on top of Storage Mk.I in Demand mode!
                if (cfg.IncludeLogisticsDistributors)
                {
                    TryAddLogisticsDistributor(buildings, box, boxDesc, storageMode: 2, filterItemId: feed.AmmoId);
                }

                // Output belt leaving North wall of Storage box (1 tile North of box wall: boxY + boxHH + 1)
                int outBeltY = boxY + boxHH + 1;
                int outSlotX = boxX + (northCenterSlot >= 0 ? (int)Math.Round(boxDesc.slotPoses[northCenterSlot].position.x * 0.8f) : 0);

                BlueprintBuilding outStart = CreateBeltNode(buildings, (short)beltItemId, beltModelIdx, outSlotX, outBeltY, 0f, 0f, 0);
                AddSorterFromBuilding(buildings, sorterItemId, box, northCenterSlot, outStart, boxDesc, yaw: 0f);

                // Route cleanly from (outSlotX, outBeltY) -> jog left to laneX -> straight North to feed.BeltY -> East into feed.LeftBelt
                BlueprintBuilding prev = outStart;
                int curX = outSlotX;
                int jogY = outBeltY + i; // stagger horizontal jogs so boxes never cross each other!

                for (int y = outBeltY + 1; y <= jogY; y++)
                {
                    BlueprintBuilding n = CreateBeltNode(buildings, (short)beltItemId, beltModelIdx, curX, y, 0f, 0f, 0);
                    prev.outputObj = n; prev.outputToSlot = 1; prev = n;
                }

                if (laneX != curX)
                {
                    int stepX = laneX > curX ? 1 : -1;
                    float hYaw = stepX > 0 ? 90f : 270f;
                    for (int x = curX + stepX; x != laneX + stepX; x += stepX)
                    {
                        BlueprintBuilding n = CreateBeltNode(buildings, (short)beltItemId, beltModelIdx, x, jogY, 0f, hYaw, 0);
                        prev.outputObj = n; prev.outputToSlot = 1; prev = n;
                    }
                    curX = laneX;
                }

                for (int y = jogY + 1; y <= feed.BeltY; y++)
                {
                    BlueprintBuilding n = CreateBeltNode(buildings, (short)beltItemId, beltModelIdx, curX, y, 0f, (y == feed.BeltY ? 90f : 0f), 0);
                    prev.outputObj = n; prev.outputToSlot = 1; prev = n;
                }

                int targetX = (int)Math.Round(feed.LeftBelt.localOffset_x);
                for (int x = curX + 1; x < targetX; x++)
                {
                    BlueprintBuilding n = CreateBeltNode(buildings, (short)beltItemId, beltModelIdx, x, feed.BeltY, 0f, 90f, 0);
                    prev.outputObj = n; prev.outputToSlot = 1; prev = n;
                }

                prev.outputObj = feed.LeftBelt;
                prev.outputToSlot = 1;

                // If NOT using Logistics Distributors (or if PLS is also attached), add a clean South input stub + sorter
                if (!cfg.IncludeLogisticsDistributors || cfg.IncludePLS)
                {
                    int inBeltY = boxY - boxHH - 1;
                    int inSlotX = boxX + (southCenterSlot >= 0 ? (int)Math.Round(boxDesc.slotPoses[southCenterSlot].position.x * 0.8f) : 0);

                    BlueprintBuilding stub0 = CreateBeltNode(buildings, (short)beltItemId, beltModelIdx, inSlotX, inBeltY - 2, 0f, 0f, feed.AmmoId);
                    BlueprintBuilding stub1 = CreateBeltNode(buildings, (short)beltItemId, beltModelIdx, inSlotX, inBeltY - 1, 0f, 0f, 0);
                    BlueprintBuilding stub2 = CreateBeltNode(buildings, (short)beltItemId, beltModelIdx, inSlotX, inBeltY, 0f, 0f, 0);
                    stub0.outputObj = stub1; stub0.outputToSlot = 1;
                    stub1.outputObj = stub2; stub1.outputToSlot = 1;

                    AddSorterToBuilding(buildings, sorterItemId, stub2, box, southCenterSlot, boxDesc, yaw: 0f, fallbackHalfH: boxHH);
                    feed.InputStubBelt = stub0;
                }
            }

            return boxY - boxHH - 4;
        }

        private static void TryAddLogisticsDistributor(
            List<BlueprintBuilding> buildings,
            BlueprintBuilding baseBuilding,
            PrefabDesc baseDesc,
            int storageMode, // 1 = Supply, 2 = Demand
            int filterItemId)
        {
            ItemProto distItem = LDB.items.Select(LogisticsDistributorId);
            PrefabDesc distDesc = distItem?.prefabDesc;
            if (distItem == null || distDesc == null) return;

            // Compute mount Z from base building's lapJoint height (Storage Mk.I = 2.667m -> 2.0f, BAB = ~4.0f)
            float zOffset = 2f;
            if (baseDesc != null && baseDesc.lapJoint.y > 0.5f)
            {
                zOffset = (float)Math.Round(baseDesc.lapJoint.y / 1.3333333f, 2);
            }
            else if (baseBuilding.itemId == BABId)
            {
                zOffset = 4f;
            }

            int[] prm = new int[128];
            prm[0] = 0; // EPlayerDeliveryMode.None
            prm[1] = storageMode; // 1 = Supply, 2 = Demand
            prm[2] = distDesc.workEnergyPerTick > 0 ? (int)distDesc.workEnergyPerTick : 30000;
            prm[3] = 1; // courierAutoReplenish = true

            BlueprintBuilding dist = new BlueprintBuilding
            {
                index = buildings.Count,
                areaIndex = 0,
                localOffset_x = baseBuilding.localOffset_x,
                localOffset_y = baseBuilding.localOffset_y,
                localOffset_z = zOffset,
                localOffset_x2 = baseBuilding.localOffset_x,
                localOffset_y2 = baseBuilding.localOffset_y,
                localOffset_z2 = zOffset,
                yaw = 0f,
                yaw2 = 0f,
                inputObj = baseBuilding,
                inputFromSlot = 15,
                inputToSlot = 0,
                itemId = LogisticsDistributorId,
                modelIndex = (short)distDesc.modelIndex,
                filterId = filterItemId,
                parameters = prm
            };
            buildings.Add(dist);
        }

        private static int FindGroundWallSlot(PrefabDesc desc, bool northFace)
        {
            if (desc == null || desc.slotPoses == null || desc.slotPoses.Length == 0) return -1;

            int bestSlot = -1;
            float bestScore = float.MaxValue;
            for (int s = 0; s < desc.slotPoses.Length; s++)
            {
                Vector3 p = desc.slotPoses[s].position;
                // Strictly ground-level wall slots (ignore upper stack slots where p.y > 0.5)
                if (Math.Abs(p.y) > 0.5f) continue;
                if (northFace && p.z < 0.4f) continue;
                if (!northFace && p.z > -0.4f) continue;

                float score = Math.Abs(p.x);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestSlot = s;
                }
            }
            return bestSlot;
        }

        private static List<TurretRowSpec> BuildRangeSortedRows(DefensePlanConfig cfg)
        {
            List<TurretRowSpec> list = new List<TurretRowSpec>();

            void TryAdd(bool enabled, int itemId, int ammoId)
            {
                if (!enabled) return;
                if (!TryGetBuildingFootprint(itemId, out PrefabDesc desc, out int hw, out int hh)) return;

                int southSlot = ammoId > 0 ? FindGroundWallSlot(desc, northFace: false) : -1;
                float maxR = desc.turretMaxAttackRange > 0 ? desc.turretMaxAttackRange : desc.turretSpaceAttackRange;

                list.Add(new TurretRowSpec
                {
                    ItemId = itemId,
                    AmmoId = ammoId,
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

            // Shortest max-range in front (North) -> longest max-range in back (South)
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

        private static void AttachSupplyPLS(
            List<BlueprintBuilding> buildings,
            List<AmmoRowFeed> feeds,
            int beltItemId,
            short beltModelIdx,
            int curY)
        {
            ItemProto plsItem = LDB.items.Select(PLSId);
            PrefabDesc plsDesc = plsItem?.prefabDesc;
            if (plsItem == null || plsDesc == null || plsDesc.portPoses == null) return;

            List<AmmoRowFeed> activeFeeds = feeds.Where(f => f.InputStubBelt != null).ToList();
            if (activeFeeds.Count == 0) return;

            List<int> uniqueAmmos = activeFeeds.Select(t => t.AmmoId).Distinct().Take(BpDB.PLSMaxStorageKinds).ToList();

            int plsX = 6;
            int plsY = curY - 6;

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

            List<int> northSlots = new List<int>();
            for (int s = 0; s < plsDesc.portPoses.Length; s++)
            {
                if (plsDesc.portPoses[s].position.z > 1.5f) northSlots.Add(s);
            }
            northSlots.Sort((a, b) => plsDesc.portPoses[a].position.x.CompareTo(plsDesc.portPoses[b].position.x));

            activeFeeds.Sort((a, b) => a.InputStubBelt.localOffset_x.CompareTo(b.InputStubBelt.localOffset_x));

            for (int i = 0; i < activeFeeds.Count && i < northSlots.Count; i++)
            {
                AmmoRowFeed feed = activeFeeds[i];
                if (!storageIdxByAmmo.TryGetValue(feed.AmmoId, out int sIdx)) continue;

                int slot = northSlots[i];
                pls.parameters[192 + slot * 4] = 1;
                pls.parameters[192 + slot * 4 + 1] = sIdx + 1;

                float px = plsX + plsDesc.portPoses[slot].position.x * 0.8f;
                float py = plsY + plsDesc.portPoses[slot].position.z * 0.8f;
                int startX = (int)Math.Round(px);
                int startY = (int)Math.Ceiling(py + 0.01f);
                int targetX = (int)Math.Round(feed.InputStubBelt.localOffset_x);
                int targetY = (int)Math.Round(feed.InputStubBelt.localOffset_y);
                int jogY = startY + i;

                BlueprintBuilding portBelt = CreateBeltNode(buildings, (short)beltItemId, beltModelIdx, px, py, 0f, 0f, feed.AmmoId);
                portBelt.inputObj = pls;
                portBelt.inputFromSlot = slot;
                BlueprintBuilding prev = portBelt;

                for (int y = startY; y <= jogY; y++)
                {
                    BlueprintBuilding n = CreateBeltNode(buildings, (short)beltItemId, beltModelIdx, startX, y, 0f, 0f, 0);
                    prev.outputObj = n; prev.outputToSlot = 1; prev = n;
                }
                if (targetX != startX)
                {
                    int stepX = targetX > startX ? 1 : -1;
                    float hYaw = stepX > 0 ? 90f : 270f;
                    for (int x = startX + stepX; x != targetX + stepX; x += stepX)
                    {
                        BlueprintBuilding n = CreateBeltNode(buildings, (short)beltItemId, beltModelIdx, x, jogY, 0f, hYaw, 0);
                        prev.outputObj = n; prev.outputToSlot = 1; prev = n;
                    }
                }
                for (int y = jogY + 1; y < targetY; y++)
                {
                    BlueprintBuilding n = CreateBeltNode(buildings, (short)beltItemId, beltModelIdx, targetX, y, 0f, 0f, 0);
                    prev.outputObj = n; prev.outputToSlot = 1; prev = n;
                }
                prev.outputObj = feed.InputStubBelt;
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
            float sx1 = (fromSlot >= 0 && sourceDesc.slotPoses != null && fromSlot < sourceDesc.slotPoses.Length)
                ? fromBuilding.localOffset_x + sourceDesc.slotPoses[fromSlot].position.x * 0.8f
                : fromBuilding.localOffset_x;
            float sy1 = (fromSlot >= 0 && sourceDesc.slotPoses != null && fromSlot < sourceDesc.slotPoses.Length)
                ? fromBuilding.localOffset_y + sourceDesc.slotPoses[fromSlot].position.z * 0.8f
                : fromBuilding.localOffset_y + 1f;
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
                inputFromSlot = fromSlot >= 0 ? fromSlot : 0,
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
