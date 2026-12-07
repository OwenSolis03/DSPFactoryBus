using System;
using System.Collections.Generic;
using System.Linq;
using DSPCalculator.Bp;
using DSPCalculator.Logic;
using UnityEngine;

namespace DSPCalculator.Bp
{
    internal static class CleanBusGenerator
    {

        private const int TapSpacing = 2; // 2 tiles between taps: z=1 branch at y1 never touches splitter at y2 (|y2-y1|>=2 -> y1 outside [y2-1,y2+1])
        private const int ColumnReuseMargin = 4; // vertical gap before reusing a bus column for a new item

        private class BlockPort
        {
            public int ItemId;
            public bool IsBlockOutput;
            public bool IsProliferator;
            public BlueprintBuilding BlockBelt;
            public double RequiredFlowPerMin; // stack-adjusted belt items/min for this block
            public int TapY;
            public BusLane AssignedLane;
            public int BeltY => (int)Math.Round(BlockBelt.localOffset_y);
            public int BeltX => (int)Math.Round(BlockBelt.localOffset_x);
        }

        private class PlacedBlock
        {
            public BpBlockProcessor Processor;
            public bool IsLab;
            public List<BlockPort> Ports = new List<BlockPort>();
            public int OriginX;
            public int OriginY;
            public int BandStartY;
            public int BandHeight;
        }

        private class BusEvent
        {
            public int Y;
            public bool IsSource;
            public bool IsSink;
            public bool IsTerminal;
            public double FlowDelta; // +items/min injected onto bus, -items/min drawn from bus
            public BlockPort Port;
            public BlueprintBuilding Splitter;
            public BlueprintBuilding TerminalBelt;
            public BlueprintBuilding FlatCornerBelt; // used when an endpoint can turn flat on z=0 without a splitter
            public BlueprintBuilding ElevatedCornerBelt; // used when an endpoint ramps vertically to z=1 and turns 90° without a splitter
            public bool UseFlatCorner;
            public bool UseElevatedCorner;
        }

        private class BusLane
        {
            public int ItemId;
            public int BeltItemId;
            public int ColumnIndex;
            public int X;
            public bool IsExternalInput;
            public bool IsExternalOutput;
            public int MinY = int.MaxValue;
            public int MaxY = int.MinValue;
            public int FirstTapY = int.MaxValue;
            public int ConsumerCount;
            public List<BusEvent> Events = new List<BusEvent>();
        }

        private class TerminalRef
        {
            public int ItemId;
            public int BeltItemId;
            public int LaneX;
            public BlueprintBuilding Belt;
            public bool IsDemand;
        }

        public static bool Generate(BpConnector connector, int genLevel)
        {
            if (!SplitterHelper.EnsureInitialized())
            {
                DSPCalculatorPlugin.logger.LogError("SplitterHelper failed to initialize; aborting CleanBus generation.");
                return false;
            }

            connector.genLevel = genLevel;
            connector.connectCoaters = connector.solution.userPreference.bpConnectBlackboxCoater;
            connector.orthogonalConnect = true;

            connector.ResetBp();

            // Temporarily clamp available belt/sorter tiers if MaxBeltTier / MaxSorterTier are configured
            List<BpBeltInfo> origBelts = connector.solution.beltsAvailable;
            List<BpSorterInfo> origSorters = connector.solution.sortersAvailable;
            try
            {
                ApplyManualTierCaps(connector.solution);

                if (!BuildItemSumInfosNoAbort(connector))
                {
                    return false;
                }

                if (!BuildProcessorsWithAutoSplit(connector))
                {
                    return false;
                }

                return GenerateInternal(connector, genLevel);
            }
            finally
            {
                connector.solution.beltsAvailable = origBelts;
                connector.solution.sortersAvailable = origSorters;
            }
        }

        private static void ApplyManualTierCaps(SolutionTree solution)
        {
            int maxBelt = DSPCalculatorPlugin.CleanBusMaxBeltTier.Value;
            if (maxBelt > 0 && solution.beltsAvailable != null && solution.beltsAvailable.Count > 1)
            {
                int keep = Math.Min(maxBelt, solution.beltsAvailable.Count);
                solution.beltsAvailable = solution.beltsAvailable.Take(keep).ToList();
            }

            int maxSorter = DSPCalculatorPlugin.CleanBusMaxSorterTier.Value;
            if (maxSorter > 0 && solution.sortersAvailable != null && solution.sortersAvailable.Count > 1)
            {
                List<BpSorterInfo> filtered = solution.sortersAvailable.Where(s => s.grade <= maxSorter).ToList();
                if (filtered.Count == 0)
                {
                    filtered.Add(solution.sortersAvailable[0]);
                }
                solution.sortersAvailable = filtered;
            }
        }

        private static int PickBeltForFlow(SolutionTree solution, double flowPerMin, int fallbackBeltId)
        {
            if (solution.beltsAvailable == null || solution.beltsAvailable.Count == 0)
            {
                return fallbackBeltId;
            }

            bool useDynamic = DSPCalculatorPlugin.CleanBusDynamicSegmentBeltTiers.Value || !solution.userPreference.bpBeltHighest;
            if (!useDynamic)
            {
                return solution.beltsAvailable.Last().itemId;
            }

            for (int i = 0; i < solution.beltsAvailable.Count; i++)
            {
                if (solution.beltsAvailable[i].Satisfy(flowPerMin))
                {
                    return solution.beltsAvailable[i].itemId;
                }
            }

            return solution.beltsAvailable.Last().itemId;
        }

        /// <summary>
        /// Multi-belt-aware replacement for BpConnector.CalcItemSumInfos().
        /// Never aborts when an item's total demand exceeds 1 belt — instead caps needBeltId to the
        /// fastest available belt and lets CleanBus split the item into multiple parallel lanes.
        /// </summary>
        private static bool BuildItemSumInfosNoAbort(BpConnector connector)
        {
            connector.itemSumInfos.Clear();
            SolutionTree solution = connector.solution;
            int bpStack = Math.Max(1, solution.userPreference.bpStack);
            int bpSorterMk4OutputStack = Math.Max(1, solution.userPreference.bpSorterMk4OutputStack);
            int maxBeltId = solution.beltsAvailable.Last().itemId;

            foreach (KeyValuePair<int, RecipeInfo> kv in solution.recipeInfos)
            {
                RecipeInfo value = kv.Value;
                if (value == null || !(value.assemblerCount > 1e-4)) continue;

                int[] results = value.recipeNorm.oriProto.Results;
                for (int i = 0; i < results.Length; i++)
                {
                    int itemId = results[i];
                    if (itemId == PowerGenDB.PowerMWItemId || itemId == ResearchHashDB.HashSecItemId) continue;
                    if (!connector.itemSumInfos.ContainsKey(itemId))
                    {
                        double fromOre = solution.itemNodes.ContainsKey(itemId)
                            ? solution.itemNodes[itemId].speedFromOre / bpStack
                            : 0.0;
                        connector.itemSumInfos[itemId] = new BpItemSumInfo(itemId, fromOre);
                    }
                    connector.itemSumInfos[itemId].needBeltSpeed += value.GetOutputSpeedOriProto(i, value.count) / bpSorterMk4OutputStack;
                }
            }

            foreach (int prolifId in CalcDB.proliferatorItemIds)
            {
                if (solution.itemNodes.ContainsKey(prolifId) && solution.itemNodes[prolifId].needSpeed > 1e-3)
                {
                    if (!connector.itemSumInfos.ContainsKey(prolifId))
                    {
                        connector.itemSumInfos[prolifId] = new BpItemSumInfo(prolifId, solution.itemNodes[prolifId].needSpeed / bpStack);
                    }
                    else
                    {
                        connector.itemSumInfos[prolifId].needBeltSpeed = Math.Max(
                            connector.itemSumInfos[prolifId].needBeltSpeed,
                            solution.itemNodes[prolifId].needSpeed / bpSorterMk4OutputStack);
                    }
                }
            }

            foreach (BpItemSumInfo sumInfo in connector.itemSumInfos.Values)
            {
                if (solution.userPreference.bpBeltHighest)
                {
                    sumInfo.needBeltId = maxBeltId;
                    continue;
                }

                int chosen = maxBeltId;
                for (int i = 0; i < solution.beltsAvailable.Count; i++)
                {
                    if (solution.beltsAvailable[i].speedPerMin >= sumInfo.needBeltSpeed - 0.001)
                    {
                        chosen = solution.beltsAvailable[i].itemId;
                        break;
                    }
                }
                sumInfo.needBeltId = chosen;
            }

            return true;
        }

        /// <summary>
        /// Multi-belt-aware replacement for BpConnector.GenProcessors().
        /// If a recipe requires more assemblers than 1 belt can support (e.g. 80 Stone->Silicon smelters),
        /// automatically splits it into N balanced parallel blocks so each block stays within 1 belt!
        /// </summary>
        private static bool BuildProcessorsWithAutoSplit(BpConnector connector)
        {
            connector.processors.Clear();
            connector.labProcessors.Clear();
            connector.processorsMap.Clear();
            connector.itemPathInfos.Clear();
            connector.proliferatorUsed.Clear();
            connector.needUserBuildOutsideRecipeIds.Clear();

            SolutionTree solution = connector.solution;

            foreach (KeyValuePair<int, RecipeInfo> kv in solution.recipeInfos)
            {
                RecipeInfo value = kv.Value;
                if (value == null || !(value.assemblerCount > 1e-4)) continue;

                BpBlockProcessor probe = new BpBlockProcessor(value, solution, connector, 1);
                if (probe.isGBMega)
                {
                    probe.processorGB = new BpProcessorGB(probe);
                    probe.PreProcessGB();
                }
                else
                {
                    probe.PreProcess();
                }

                if (!probe.canGenerate || probe.bpPrefabId > 0)
                {
                    RegisterExternalRecipe(connector, value);
                    continue;
                }

                int totalAssemblers = (int)Math.Ceiling(value.assemblerCount);
                int maxPerBlock = probe.supportAssemblerCount;

                if (maxPerBlock <= 0)
                {
                    // Even 1 single machine exceeds the fastest available belt
                    int focusItem = value.recipeNorm.oriProto.Results.Length > 0 ? value.recipeNorm.oriProto.Results[0] : -1;
                    if (focusItem > 0) connector.calcWindow.FocusTargetNode(focusItem);
                    UIMessageBox.Show(
                        Localization.Translate("蓝图生成失败"),
                        Localization.Translate("有蓝图传送带运力不够说明"),
                        Localization.Translate("calc关闭"),
                        1,
                        () => { });
                    return false;
                }

                int numChunks = (totalAssemblers + maxPerBlock - 1) / maxPerBlock;
                int baseSize = totalAssemblers / numChunks;
                int rem = totalAssemblers % numChunks;

                if (numChunks > 1)
                {
                    DSPCalculatorPlugin.logger.LogInfo(
                        $"Auto-splitting recipe {value.ID} ({totalAssemblers} machines, max {maxPerBlock}/belt) into {numChunks} parallel blocks.");
                }

                bool isLabRecipe = BpDB.assemblerInfos.ContainsKey(value.assemblerItemId) &&
                                   (int)BpDB.assemblerInfos[value.assemblerItemId].vanillaRecipeType == 15;

                bool anySucceeded = false;
                for (int c = 0; c < numChunks; c++)
                {
                    int chunkCount = baseSize + (c < rem ? 1 : 0);
                    BpBlockProcessor bp = (c == 0 && numChunks == 1) ? probe : new BpBlockProcessor(value, solution, connector, 1);
                    if (bp != probe)
                    {
                        if (bp.isGBMega)
                        {
                            bp.processorGB = new BpProcessorGB(bp);
                            bp.PreProcessGB();
                        }
                        else
                        {
                            bp.PreProcess();
                        }
                    }

                    bp.supportAssemblerCount = chunkCount;
                    bool ok = bp.GenerateBlueprint(0, connector.connectCoaters);
                    if (!ok) continue;

                    anySucceeded = true;
                    if (isLabRecipe)
                        connector.labProcessors.Add(bp);
                    else
                        connector.processors.Add(bp);

                    connector.processorsMap[value.ID] = bp;
                    if (bp.proliferatorId > 0)
                    {
                        connector.proliferatorUsed[bp.proliferatorId] = 1;
                    }

                    if (!bp.isVanilla6006())
                    {
                        RegisterBlockInItemPaths(connector, value, bp);
                    }
                    else
                    {
                        RegisterExternalRecipe(connector, value, addOutsideWarning: false);
                    }
                }

                if (!anySucceeded)
                {
                    RegisterExternalRecipe(connector, value);
                }
            }

            connector.labProcessors = connector.labProcessors.OrderBy(p => p.height).ToList();
            return connector.processors.Count > 0 || connector.labProcessors.Count > 0;
        }

        private static void RegisterBlockInItemPaths(BpConnector connector, RecipeInfo value, BpBlockProcessor bp)
        {
            RecipeProto oriProto = value.recipeNorm.oriProto;
            SolutionTree solution = connector.solution;

            foreach (int itemId in oriProto.Items)
            {
                if (!connector.itemPathInfos.ContainsKey(itemId))
                {
                    bool isOre = solution.userPreference.IsOre(itemId) &&
                                 solution.itemNodes.ContainsKey(itemId) &&
                                 solution.itemNodes[itemId].speedFromOre > 1e-3;
                    connector.itemPathInfos[itemId] = new BpItemPathInfo(itemId, isOre);
                }
                connector.itemPathInfos[itemId].AddDemander(bp);
            }

            foreach (int itemId in oriProto.Results)
            {
                if (itemId == PowerGenDB.PowerMWItemId || itemId == ResearchHashDB.HashSecItemId) continue;
                if (!connector.itemPathInfos.ContainsKey(itemId))
                {
                    bool isOre = solution.userPreference.IsOre(itemId) &&
                                 solution.itemNodes.ContainsKey(itemId) &&
                                 solution.itemNodes[itemId].speedFromOre > 1e-3;
                    connector.itemPathInfos[itemId] = new BpItemPathInfo(itemId, isOre);
                }
                connector.itemPathInfos[itemId].AddProvider(bp);
            }
        }

        private static void RegisterExternalRecipe(BpConnector connector, RecipeInfo value, bool addOutsideWarning = true)
        {
            if (addOutsideWarning)
            {
                connector.needUserBuildOutsideRecipeIds.Add(value.ID);
            }
            RecipeProto oriProto = value.recipeNorm.oriProto;
            foreach (int itemId in oriProto.Items) connector.additionalOutputItems[itemId] = 1;
            foreach (int itemId in oriProto.Results) connector.additionalInputItems[itemId] = 1;
        }

        private static bool GenerateInternal(BpConnector connector, int genLevel)
        {

            if (connector.needUserBuildOutsideRecipeIds.Count > 0)
            {
                string names = string.Join(", ", connector.needUserBuildOutsideRecipeIds
                    .Select(id => LDB.recipes.Select(id)?.name ?? id.ToString()));
                UIMessageBox.Show(
                    Localization.Translate("calc提示"),
                    Localization.Translate("部分蓝图无法生成说明") + names,
                    Localization.Translate("calc确定"),
                    1,
                    () => { });
            }

            // 1. Topological sort (bottom = raw/smelters, top = final/labs)
            List<PlacedBlock> blocks = OrderBlocksTopologically(connector);
            if (blocks.Count == 0)
            {
                UIMessageBox.Show(
                    Localization.Translate("蓝图生成失败"),
                    Localization.Translate("没有任何可以生成蓝图的产线"),
                    Localization.Translate("calc关闭"),
                    1,
                    () => { });
                return false;
            }

            int blockGap = Math.Max(0, DSPCalculatorPlugin.CleanBusBlockVerticalGap.Value);
            int laneSpacing = Math.Max(3, DSPCalculatorPlugin.CleanBusLaneSpacing.Value);

            // 2. Collect ports per block and assign compact vertical bands + spaced tap Ys
            //    (>= 2 tiles between different items; >= 3 tiles between two ports of the SAME item, e.g. X-Ray Cracking H2 loop!)
            int currentY = 0;
            int minNextTapY = int.MinValue;
            int maxNeededJogCols = 0;
            Dictionary<int, int> lastTapYByItem = new Dictionary<int, int>();

            foreach (PlacedBlock block in blocks)
            {
                TrimBlockBeltEnds(block.Processor);
                CollectBlockPorts(connector, block);
                int k = block.Ports.Count;

                int tapSpan = k > 0 ? (k - 1) * TapSpacing + 2 : 0;
                int bandH = Math.Max(block.Processor.height, tapSpan);
                block.BandStartY = currentY;
                block.BandHeight = bandH;
                block.OriginY = currentY + (bandH - block.Processor.height) / 2;

                // Center the tap cluster vertically around the block's belts, keeping >= TapSpacing from previous block's top tap
                int centeredTapStart = currentY + (bandH - Math.Max(0, (k - 1) * TapSpacing)) / 2;
                int tapStartY = Math.Max(centeredTapStart, minNextTapY);
                for (int i = 0; i < k; i++)
                {
                    BlockPort p = block.Ports[i];
                    int y = (i == 0) ? tapStartY : block.Ports[i - 1].TapY + TapSpacing;
                    if (lastTapYByItem.TryGetValue(p.ItemId, out int prevSameItemY))
                    {
                        // Two events on the SAME bus lane need >= 3 tiles so 3x3 splitters never overlap
                        y = Math.Max(y, prevSameItemY + 3);
                    }
                    p.TapY = y;
                    lastTapYByItem[p.ItemId] = y;
                }
                if (k > 0)
                {
                    minNextTapY = block.Ports[k - 1].TapY + TapSpacing;
                    // Make sure next block's band doesn't lag behind our top tap
                    int neededEnd = block.Ports[k - 1].TapY + 1;
                    if (currentY + bandH < neededEnd)
                    {
                        bandH = neededEnd - currentY;
                        block.BandHeight = bandH;
                    }
                }

                // Estimate exact jog columns needed for this block
                int upCount = 0, downCount = 0;
                foreach (BlockPort p in block.Ports)
                {
                    if (p.IsProliferator) continue;
                    int shiftedBeltY = (int)Math.Round(p.BlockBelt.localOffset_y) + block.OriginY;
                    if (shiftedBeltY > p.TapY) upCount++;
                    else if (shiftedBeltY < p.TapY) downCount++;
                }
                maxNeededJogCols = Math.Max(maxNeededJogCols, Math.Max(upCount, downCount));

                currentY += bandH + blockGap;
            }

            int totalBlocksTopY = currentY;
            int bottomTermY = -2;
            int topTermY = totalBlocksTopY + 1;

            // 3. Build Bus lanes (auto-splitting overloaded items into parallel lanes) & pack into shared columns
            List<BusLane> allLanes = BuildBusLanesWithMultiLaneSplit(connector, blocks, bottomTermY, topTermY);
            List<BusLane> orderedLanes = PackBusLanesIntoColumns(allLanes, laneSpacing, out int columnCount);

            // 4. Tight horizontal zones (ramp starts immediately after rightmost splitter port)
            int busRightX = columnCount > 0 ? (columnCount - 1) * laneSpacing + 1 : 0;
            int rampStartX = busRightX;
            int rampEndX = rampStartX + 2; // smooth 2-tile legal ramp (z = 1.0 -> 0.5 -> 0.0)
            int blockOriginX = rampEndX + Math.Max(1, maxNeededJogCols) + 1;

            // 5. Place production block buildings
            connector.buildings.Clear();
            connector.gridMap.Clear();
            connector.PLSs.Clear();

            foreach (PlacedBlock block in blocks)
            {
                block.OriginX = blockOriginX;
                BlueprintBuilding[] bBuildings = block.Processor.blueprintData.buildings;
                for (int i = 0; i < bBuildings.Length; i++)
                {
                    BlueprintBuilding b = bBuildings[i];
                    b.localOffset_x += block.OriginX;
                    b.localOffset_y += block.OriginY;
                    b.localOffset_x2 += block.OriginX;
                    b.localOffset_y2 += block.OriginY;
                    b.index = connector.buildings.Count;
                    connector.buildings.Add(b);
                }
            }

            // 6. Decide which endpoint taps can use a flat z=0 corner (no splitter needed when nothing is to their right!)
            MarkFlatCornerEndpoints(orderedLanes);

            // 7. Place Splitters / Terminals and vertical Bus belts
            List<TerminalRef> inputTerminals = new List<TerminalRef>();
            List<TerminalRef> outputTerminals = new List<TerminalRef>();

            foreach (BusLane lane in orderedLanes)
            {
                BuildLaneSplittersAndBelts(
                    connector.solution,
                    connector.buildings,
                    lane,
                    inputTerminals,
                    outputTerminals);
            }

            // 8. Route horizontal branches (z=1 over bus -> smooth 2-tile ramp -> planar z=0 L-jog -> block)
            foreach (PlacedBlock block in blocks)
            {
                RouteBlockBranches(
                    connector.solution,
                    connector.buildings,
                    block,
                    rampStartX,
                    rampEndX);
            }

            // 9. Clean Input/Output PLS rows if Shift was held (genLevel > 0)
            if (genLevel > 0)
            {
                BuildPLSRow(connector, inputTerminals, isBottomInput: true, terminalEdgeY: bottomTermY - 2);
                BuildPLSRow(connector, outputTerminals, isBottomInput: false, terminalEdgeY: topTermY + 2);
            }

            // 10. Normalize origin & finalize
            FinalizeBlueprint(connector);

            DSPCalculatorPlugin.logger.LogInfo(
                $"CleanBus generated: {blocks.Count} blocks, {orderedLanes.Count} items packed into {columnCount} bus columns, " +
                $"{connector.buildings.Count} buildings, size {connector.blueprintData.dragBoxSize_x}x{connector.blueprintData.dragBoxSize_y}.");

            return true;
        }

        private static List<PlacedBlock> OrderBlocksTopologically(BpConnector connector)
        {
            List<PlacedBlock> all = new List<PlacedBlock>();
            Dictionary<BpBlockProcessor, int> idxMap = new Dictionary<BpBlockProcessor, int>();

            foreach (BpBlockProcessor p in connector.processors)
            {
                idxMap[p] = all.Count;
                all.Add(new PlacedBlock { Processor = p, IsLab = false });
            }
            foreach (BpBlockProcessor p in connector.labProcessors)
            {
                idxMap[p] = all.Count;
                all.Add(new PlacedBlock { Processor = p, IsLab = true });
            }

            int n = all.Count;
            if (n <= 1) return all;

            HashSet<int>[] adj = new HashSet<int>[n];
            int[] inDegree = new int[n];
            for (int i = 0; i < n; i++) adj[i] = new HashSet<int>();

            foreach (KeyValuePair<int, BpItemPathInfo> kv in connector.itemPathInfos)
            {
                BpItemPathInfo info = kv.Value;
                foreach (BpBlockProcessor prov in info.provideProcessors)
                {
                    if (!idxMap.TryGetValue(prov, out int u)) continue;
                    foreach (BpBlockProcessor dem in info.demandProcessors)
                    {
                        if (!idxMap.TryGetValue(dem, out int v)) continue;
                        if (u != v && adj[u].Add(v))
                        {
                            inDegree[v]++;
                        }
                    }
                }
            }

            bool[] placed = new bool[n];
            List<PlacedBlock> result = new List<PlacedBlock>(n);

            for (int step = 0; step < n; step++)
            {
                int best = -1;
                int bestInDeg = int.MaxValue;
                bool bestIsLab = true;
                int bestRecipeId = int.MaxValue;

                for (int i = 0; i < n; i++)
                {
                    if (placed[i]) continue;
                    int deg = inDegree[i];
                    bool isLab = all[i].IsLab;
                    int recId = all[i].Processor.recipeInfo.ID;

                    bool better = false;
                    if (best < 0)
                        better = true;
                    else if ((deg == 0) != (bestInDeg == 0))
                        better = deg == 0;
                    else if (deg == 0)
                        better = (isLab != bestIsLab) ? !isLab : (recId < bestRecipeId);
                    else
                        better = (deg != bestInDeg) ? (deg < bestInDeg) : ((isLab != bestIsLab) ? !isLab : (recId < bestRecipeId));

                    if (better)
                    {
                        best = i;
                        bestInDeg = deg;
                        bestIsLab = isLab;
                        bestRecipeId = recId;
                    }
                }

                placed[best] = true;
                result.Add(all[best]);

                foreach (int v in adj[best])
                {
                    inDegree[v]--;
                }
            }

            return result;
        }

        private static void CollectBlockPorts(BpConnector connector, PlacedBlock block)
        {
            BpBlockProcessor proc = block.Processor;
            List<BlockPort> cargoPorts = new List<BlockPort>();
            HashSet<string> seen = new HashSet<string>();

            if (proc.cargoInfoOrderByNorm != null)
            {
                foreach (BpCargoInfo cargo in proc.cargoInfoOrderByNorm)
                {
                    if (cargo == null) continue;
                    int itemId = cargo.itemId;
                    if (cargo.isResource)
                    {
                        var resMap = (proc.resourceLeftBelts != null && proc.resourceLeftBelts.Count > 0) ? proc.resourceLeftBelts : proc.inputBelts;
                        if (resMap != null && resMap.TryGetValue(itemId, out BlueprintBuilding belt) && belt != null)
                        {
                            string key = $"IN_{itemId}_{belt.index}";
                            if (seen.Add(key))
                            {
                                double flow = cargo.beltSpeedRequiredPerAssembler * Math.Max(1, proc.supportAssemblerCount);
                                OptimizeBlockRowBeltTier(connector.solution, proc, belt, flow);
                                cargoPorts.Add(new BlockPort
                                {
                                    ItemId = itemId,
                                    IsBlockOutput = false,
                                    IsProliferator = false,
                                    BlockBelt = belt,
                                    RequiredFlowPerMin = flow
                                });
                            }
                        }
                    }
                    else
                    {
                        var prodMap = (proc.productLeftBelts != null && proc.productLeftBelts.Count > 0) ? proc.productLeftBelts : proc.outputBelts;
                        if (prodMap != null && prodMap.TryGetValue(itemId, out BlueprintBuilding belt) && belt != null)
                        {
                            string key = $"OUT_{itemId}_{belt.index}";
                            if (seen.Add(key))
                            {
                                double flow = cargo.beltSpeedRequiredPerAssembler * Math.Max(1, proc.supportAssemblerCount);
                                OptimizeBlockRowBeltTier(connector.solution, proc, belt, flow);
                                cargoPorts.Add(new BlockPort
                                {
                                    ItemId = itemId,
                                    IsBlockOutput = true,
                                    IsProliferator = false,
                                    BlockBelt = belt,
                                    RequiredFlowPerMin = flow
                                });
                            }
                        }
                    }
                }
            }

            cargoPorts.Sort((a, b) => a.BlockBelt.localOffset_y.CompareTo(b.BlockBelt.localOffset_y));

            if (connector.connectCoaters &&
                proc.proliferatorId > 0 &&
                proc.proliferatorInputBelts != null &&
                proc.proliferatorInputBelts.TryGetValue(proc.proliferatorId, out BlueprintBuilding prolifBelt) &&
                prolifBelt != null)
            {
                block.Ports.Add(new BlockPort
                {
                    ItemId = proc.proliferatorId,
                    IsBlockOutput = false,
                    IsProliferator = true,
                    BlockBelt = prolifBelt,
                    RequiredFlowPerMin = 60.0 // proliferator draw per block is very small
                });
            }

            block.Ports.AddRange(cargoPorts);
        }

        /// <summary>
        /// Trims unused leading AND trailing belt tiles on each row of a BpBlockProcessor
        /// so belts start at the first sorter/coater and end at the last sorter/coater.
        /// Updates proc.inputBelts / proc.outputBelts to the new leftmost belt node.
        /// </summary>
        private static void TrimBlockBeltEnds(BpBlockProcessor proc)
        {
            if (proc.blueprintData == null || proc.blueprintData.buildings == null || proc.blueprintData.buildings.Length == 0)
            {
                return;
            }

            BlueprintBuilding[] all = proc.blueprintData.buildings;

            HashSet<BlueprintBuilding> sorterBelts = new HashSet<BlueprintBuilding>();
            List<BlueprintBuilding> coaters = new List<BlueprintBuilding>();

            foreach (BlueprintBuilding b in all)
            {
                if (BpDB.sorterInfos.ContainsKey(b.itemId))
                {
                    if (b.inputObj != null) sorterBelts.Add(b.inputObj);
                    if (b.outputObj != null) sorterBelts.Add(b.outputObj);
                }
                else if (b.itemId == 2313) // Spray Coater
                {
                    coaters.Add(b);
                }
            }

            // Compute [minNeededX, maxNeededX] per ground belt row (keyed by rounded Y)
            Dictionary<int, float> minNeededXByRow = new Dictionary<int, float>();
            Dictionary<int, float> maxNeededXByRow = new Dictionary<int, float>();

            foreach (BlueprintBuilding b in all)
            {
                if (!BpDB.beltInfos.ContainsKey(b.itemId) || Math.Abs(b.localOffset_z) > 0.05f) continue;

                bool keep = sorterBelts.Contains(b);
                if (!keep)
                {
                    foreach (BlueprintBuilding c in coaters)
                    {
                        if (Math.Abs(c.localOffset_y - b.localOffset_y) < 0.05f &&
                            Math.Abs(c.localOffset_x - b.localOffset_x) <= 1.05f)
                        {
                            keep = true;
                            break;
                        }
                    }
                }

                if (keep)
                {
                    int rowY = (int)Math.Round(b.localOffset_y);
                    if (!minNeededXByRow.TryGetValue(rowY, out float curMin) || b.localOffset_x < curMin)
                        minNeededXByRow[rowY] = b.localOffset_x;
                    if (!maxNeededXByRow.TryGetValue(rowY, out float curMax) || b.localOffset_x > curMax)
                        maxNeededXByRow[rowY] = b.localOffset_x;
                }
            }

            HashSet<BlueprintBuilding> removed = new HashSet<BlueprintBuilding>();
            Dictionary<int, BlueprintBuilding> newLeftmostByRow = new Dictionary<int, BlueprintBuilding>();

            foreach (BlueprintBuilding b in all)
            {
                if (!BpDB.beltInfos.ContainsKey(b.itemId) || Math.Abs(b.localOffset_z) > 0.05f) continue;
                int rowY = (int)Math.Round(b.localOffset_y);
                if (!minNeededXByRow.TryGetValue(rowY, out float minX) || !maxNeededXByRow.TryGetValue(rowY, out float maxX))
                    continue;

                if (b.localOffset_x < minX - 0.05f || b.localOffset_x > maxX + 0.05f)
                {
                    removed.Add(b);
                }
                else
                {
                    if (!newLeftmostByRow.TryGetValue(rowY, out BlueprintBuilding curLeft) || b.localOffset_x < curLeft.localOffset_x)
                    {
                        newLeftmostByRow[rowY] = b;
                    }
                }
            }

            if (removed.Count == 0) return;

            // Update left-edge port references to the new leftmost kept belt on each row
            if (proc.cargoInfoOrderByNorm != null)
            {
                foreach (BpCargoInfo cargo in proc.cargoInfoOrderByNorm)
                {
                    if (cargo == null) continue;
                    var resMap = (proc.resourceLeftBelts != null && proc.resourceLeftBelts.Count > 0) ? proc.resourceLeftBelts : proc.inputBelts;
                    var prodMap = (proc.productLeftBelts != null && proc.productLeftBelts.Count > 0) ? proc.productLeftBelts : proc.outputBelts;

                    if (cargo.isResource && resMap != null && resMap.TryGetValue(cargo.itemId, out BlueprintBuilding oldIn) && oldIn != null)
                    {
                        int rowY = (int)Math.Round(oldIn.localOffset_y);
                        if (newLeftmostByRow.TryGetValue(rowY, out BlueprintBuilding newLeft))
                            resMap[cargo.itemId] = newLeft;
                    }
                    else if (!cargo.isResource && prodMap != null && prodMap.TryGetValue(cargo.itemId, out BlueprintBuilding oldOut) && oldOut != null)
                    {
                        int rowY = (int)Math.Round(oldOut.localOffset_y);
                        if (newLeftmostByRow.TryGetValue(rowY, out BlueprintBuilding newLeft))
                            prodMap[cargo.itemId] = newLeft;
                    }
                }
            }

            List<BlueprintBuilding> kept = new List<BlueprintBuilding>(all.Length - removed.Count);
            foreach (BlueprintBuilding b in all)
            {
                if (removed.Contains(b)) continue;
                if (b.outputObj != null && removed.Contains(b.outputObj))
                {
                    b.outputObj = null;
                    b.outputToSlot = 0;
                }
                if (b.inputObj != null && removed.Contains(b.inputObj))
                {
                    b.inputObj = null;
                    b.inputFromSlot = 0;
                }
                kept.Add(b);
            }

            // Re-shift block buildings left while keeping assembler/machine hitboxes safely at x >= 0
            float newMinX = float.MaxValue;
            foreach (BlueprintBuilding b in kept)
            {
                bool isThin = BpDB.beltInfos.ContainsKey(b.itemId) || BpDB.sorterInfos.ContainsKey(b.itemId) || b.itemId == 2313;
                float leftEdge = isThin ? Math.Min(b.localOffset_x, b.localOffset_x2) : (b.localOffset_x - 2f);
                newMinX = Math.Min(newMinX, leftEdge);
            }
            if (newMinX >= 1f && newMinX < float.MaxValue)
            {
                float shift = (float)Math.Floor(newMinX);
                foreach (BlueprintBuilding b in kept)
                {
                    b.localOffset_x -= shift;
                    b.localOffset_x2 -= shift;
                }
            }

            proc.blueprintData.buildings = kept.ToArray();
        }

        private static void OptimizeBlockRowBeltTier(
            SolutionTree solution,
            BpBlockProcessor proc,
            BlueprintBuilding rowBelt,
            double flowPerMin)
        {
            if (!DSPCalculatorPlugin.CleanBusDynamicSegmentBeltTiers.Value || proc.blueprintData == null || proc.blueprintData.buildings == null)
            {
                return;
            }

            int idealBeltId = PickBeltForFlow(solution, flowPerMin, rowBelt.itemId);
            if (idealBeltId == rowBelt.itemId) return;

            ItemProto proto = LDB.items.Select(idealBeltId);
            if (proto == null || proto.prefabDesc == null) return;

            short newItemId = (short)idealBeltId;
            short newModelIdx = (short)proto.prefabDesc.modelIndex;
            float targetY = rowBelt.localOffset_y;
            float targetZ = rowBelt.localOffset_z;

            foreach (BlueprintBuilding b in proc.blueprintData.buildings)
            {
                if (BpDB.beltInfos.ContainsKey(b.itemId) &&
                    Math.Abs(b.localOffset_y - targetY) < 0.05f &&
                    Math.Abs(b.localOffset_z - targetZ) < 0.05f)
                {
                    b.itemId = newItemId;
                    b.modelIndex = newModelIdx;
                }
            }
        }

        /// <summary>
        /// Groups ports by itemId and automatically splits any item whose peak flow exceeds
        /// maxBeltSpeed into multiple parallel BusLanes (e.g., 4,800 Stone/min -> 7 parallel Mk.II lanes).
        /// </summary>
        private static List<BusLane> BuildBusLanesWithMultiLaneSplit(
            BpConnector connector,
            List<PlacedBlock> blocks,
            int bottomTermY,
            int topTermY)
        {
            SolutionTree solution = connector.solution;
            HashSet<int> targetItems = new HashSet<int>(solution.targets.Select(t => t.itemId));
            int highestBeltId = solution.beltsAvailable.Last().itemId;
            double maxBeltSpeed = solution.beltsAvailable.Last().speedPerMin;

            // Collect all ports grouped by ItemId
            Dictionary<int, List<BlockPort>> portsByItem = new Dictionary<int, List<BlockPort>>();
            foreach (PlacedBlock block in blocks)
            {
                foreach (BlockPort port in block.Ports)
                {
                    if (!portsByItem.TryGetValue(port.ItemId, out List<BlockPort> list))
                    {
                        list = new List<BlockPort>();
                        portsByItem[port.ItemId] = list;
                    }
                    list.Add(port);
                }
            }

            List<BusLane> resultLanes = new List<BusLane>();

            foreach (KeyValuePair<int, List<BlockPort>> kv in portsByItem)
            {
                int itemId = kv.Key;
                List<BlockPort> itemPorts = kv.Value;

                List<BlockPort> producers = itemPorts.Where(p => p.IsBlockOutput).OrderBy(p => p.TapY).ToList();
                List<BlockPort> consumers = itemPorts.Where(p => !p.IsBlockOutput).OrderBy(p => p.TapY).ToList();

                double totalProd = producers.Sum(p => p.RequiredFlowPerMin);
                double totalCons = consumers.Sum(p => p.RequiredFlowPerMin);

                bool isOre = connector.itemPathInfos.TryGetValue(itemId, out BpItemPathInfo pathInfo) && pathInfo.isOre;
                bool isAddIn = connector.additionalInputItems.ContainsKey(itemId);
                bool isAddOut = connector.additionalOutputItems.ContainsKey(itemId);
                solution.itemNodes.TryGetValue(itemId, out ItemNode node);
                bool hasSurplus = node != null && node.satisfiedSpeed > node.needSpeed + 1e-4;
                bool needsOreSpeed = node != null && node.speedFromOre > 1e-3;

                bool itemNeedsExtIn = isOre || isAddIn || producers.Count == 0 || needsOreSpeed;
                bool itemNeedsExtOut = targetItems.Contains(itemId) || isAddOut || hasSurplus || consumers.Count == 0;

                double peakFlow = Math.Max(totalProd, totalCons);
                if (itemNeedsExtIn && node != null && node.speedFromOre > 1e-3)
                {
                    peakFlow = Math.Max(peakFlow, node.speedFromOre / Math.Max(1, solution.userPreference.bpStack));
                }

                int numLanes = Math.Max(1, (int)Math.Ceiling(peakFlow / (maxBeltSpeed - 0.01)));
                if (numLanes > 1)
                {
                    DSPCalculatorPlugin.logger.LogInfo(
                        $"Item {itemId} peak flow {peakFlow:F1}/min exceeds 1 belt ({maxBeltSpeed:F0}/min): creating {numLanes} parallel bus lanes.");
                }

                // Create lane buckets and bin-pack producers & consumers so each lane stays <= maxBeltSpeed
                List<BusLane> itemLanes = new List<BusLane>();
                List<double> laneProd = new List<double>();
                List<double> laneCons = new List<double>();

                Func<int> addNewLane = () =>
                {
                    int idx = itemLanes.Count;
                    itemLanes.Add(new BusLane
                    {
                        ItemId = itemId,
                        BeltItemId = highestBeltId
                    });
                    laneProd.Add(0.0);
                    laneCons.Add(0.0);
                    return idx;
                };

                for (int i = 0; i < numLanes; i++) addNewLane();

                // Assign producers (greedy least-loaded lane that fits)
                foreach (BlockPort p in producers)
                {
                    int bestIdx = -1;
                    double bestLoad = double.MaxValue;
                    for (int i = 0; i < itemLanes.Count; i++)
                    {
                        if (laneProd[i] + p.RequiredFlowPerMin <= maxBeltSpeed + 0.01 && laneProd[i] < bestLoad)
                        {
                            bestLoad = laneProd[i];
                            bestIdx = i;
                        }
                    }
                    if (bestIdx < 0) bestIdx = addNewLane();

                    laneProd[bestIdx] += p.RequiredFlowPerMin;
                    AttachPortToLane(itemLanes[bestIdx], p);
                }

                // Assign consumers (greedy least-loaded lane that fits; prefer lane with matching producer)
                foreach (BlockPort c in consumers)
                {
                    int bestIdx = -1;
                    double bestLoad = double.MaxValue;
                    for (int i = 0; i < itemLanes.Count; i++)
                    {
                        if (laneCons[i] + c.RequiredFlowPerMin <= maxBeltSpeed + 0.01 && laneCons[i] < bestLoad)
                        {
                            bestLoad = laneCons[i];
                            bestIdx = i;
                        }
                    }
                    if (bestIdx < 0) bestIdx = addNewLane();

                    laneCons[bestIdx] += c.RequiredFlowPerMin;
                    AttachPortToLane(itemLanes[bestIdx], c);
                }

                // Finalize each sub-lane's external terminals & belt tier.
                // IMPORTANT: Only add external input/output terminals if the calculator's actual
                // solution requires external supply/output — NEVER due to rounded-up machine counts!
                for (int i = 0; i < itemLanes.Count; i++)
                {
                    BusLane lane = itemLanes[i];
                    if (lane.Events.Count == 0) continue;

                    double lProd = laneProd[i];
                    double lCons = laneCons[i];

                    lane.IsExternalInput = itemNeedsExtIn && (lProd < 1e-3 || lCons > lProd + 1e-3 || itemLanes.Count == 1);
                    lane.IsExternalOutput = itemNeedsExtOut && (lCons < 1e-3 || lProd > lCons + 1e-3 || itemLanes.Count == 1);

                    // Prevent dangling 1-event lanes (e.g. lonely byproduct or unmatched consumer)
                    if (lane.Events.Count == 1 && !lane.IsExternalInput && !lane.IsExternalOutput)
                    {
                        if (lane.Events[0].IsSource) lane.IsExternalOutput = true;
                        else lane.IsExternalInput = true;
                    }

                    double lanePeak = Math.Max(lProd, lCons);
                    lane.BeltItemId = PickBeltForFlow(solution, lanePeak, highestBeltId);

                    if (lane.IsExternalInput)
                    {
                        double extInFlow = Math.Max(lCons - lProd, 60.0);
                        if (itemLanes.Count == 1 && node != null && node.speedFromOre > 1e-3)
                        {
                            extInFlow = Math.Max(extInFlow, node.speedFromOre / Math.Max(1, solution.userPreference.bpStack));
                        }
                        lane.Events.Add(new BusEvent
                        {
                            Y = bottomTermY,
                            IsSource = true,
                            IsSink = false,
                            IsTerminal = true,
                            FlowDelta = extInFlow
                        });
                    }

                    if (lane.IsExternalOutput)
                    {
                        double extOutFlow = Math.Max(lProd - lCons, 60.0);
                        lane.Events.Add(new BusEvent
                        {
                            Y = topTermY,
                            IsSource = false,
                            IsSink = true,
                            IsTerminal = true,
                            FlowDelta = -extOutFlow
                        });
                    }

                    lane.Events.Sort((a, b) => a.Y.CompareTo(b.Y));
                    lane.MinY = lane.Events[0].Y;
                    lane.MaxY = lane.Events[lane.Events.Count - 1].Y;
                    resultLanes.Add(lane);
                }
            }

            return resultLanes;
        }

        private static void AttachPortToLane(BusLane lane, BlockPort port)
        {
            port.AssignedLane = lane;
            lane.FirstTapY = Math.Min(lane.FirstTapY, port.TapY);
            if (!port.IsBlockOutput) lane.ConsumerCount++;

            lane.Events.Add(new BusEvent
            {
                Y = port.TapY,
                IsSource = port.IsBlockOutput,
                IsSink = !port.IsBlockOutput,
                IsTerminal = false,
                FlowDelta = port.IsBlockOutput ? port.RequiredFlowPerMin : -port.RequiredFlowPerMin,
                Port = port
            });
        }

        /// <summary>
        /// Interval-packs non-overlapping item lifetimes into shared bus columns so the Main Bus
        /// stays narrow and compact. External inputs go on the left; short-lived intermediates
        /// pack tightly on the right closest to the production blocks.
        /// </summary>
        private static List<BusLane> PackBusLanesIntoColumns(List<BusLane> lanes, int laneSpacing, out int columnCount)
        {
            // Sort: external inputs first (longest span first), then intermediates by MinY ascending
            List<BusLane> sorted = lanes
                .OrderBy(l => l.IsExternalInput ? 0 : 1)
                .ThenBy(l => l.MinY)
                .ThenByDescending(l => l.MaxY - l.MinY)
                .ThenBy(l => l.ItemId)
                .ToList();

            // Each column holds a list of assigned non-overlapping lanes
            List<List<BusLane>> columns = new List<List<BusLane>>();

            foreach (BusLane lane in sorted)
            {
                int chosenCol = -1;
                // Prefer rightmost compatible column for intermediates (closer to blocks!),
                // and leftmost compatible column for external inputs.
                if (lane.IsExternalInput)
                {
                    for (int c = 0; c < columns.Count; c++)
                    {
                        if (FitsInColumn(columns[c], lane))
                        {
                            chosenCol = c;
                            break;
                        }
                    }
                }
                else
                {
                    for (int c = columns.Count - 1; c >= 0; c--)
                    {
                        if (FitsInColumn(columns[c], lane))
                        {
                            chosenCol = c;
                            break;
                        }
                    }
                }

                if (chosenCol < 0)
                {
                    chosenCol = columns.Count;
                    columns.Add(new List<BusLane>());
                }

                lane.ColumnIndex = chosenCol;
                lane.X = chosenCol * laneSpacing;
                columns[chosenCol].Add(lane);
            }

            columnCount = columns.Count;
            return sorted;
        }

        private static bool FitsInColumn(List<BusLane> colLanes, BusLane candidate)
        {
            foreach (BusLane other in colLanes)
            {
                // Require at least ColumnReuseMargin vertical tiles between intervals
                if (!(candidate.MaxY + ColumnReuseMargin <= other.MinY ||
                      other.MaxY + ColumnReuseMargin <= candidate.MinY))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Replaces unnecessary 1-in-1-out endpoint splitters with pure belt turns:
        /// - Flat z=0 90-degree corner when no other bus lane is active to the right.
        /// - Elevated z=1 90-degree ramp-turn (smooth 2-tile vertical ramp along its own lane)
        ///   when bridging over bus lanes to the right, as long as there is >= 4 tiles to the neighbor.
        /// Splitters are only kept where an actual split or merge occurs!
        /// </summary>
        private static void MarkFlatCornerEndpoints(List<BusLane> lanes)
        {
            foreach (BusLane lane in lanes)
            {
                if (lane.Events.Count < 2) continue;

                for (int i = 0; i < lane.Events.Count; i++)
                {
                    BusEvent ev = lane.Events[i];
                    if (ev.IsTerminal || ev.Port == null) continue;

                    bool isEndpoint = (i == 0 || i == lane.Events.Count - 1);
                    if (!isEndpoint) continue;

                    bool blockedOnRight = false;
                    foreach (BusLane other in lanes)
                    {
                        if (other.X <= lane.X) continue;
                        if (ev.Y >= other.MinY - 1 && ev.Y <= other.MaxY + 1)
                        {
                            blockedOnRight = true;
                            break;
                        }
                    }

                    if (!blockedOnRight && !ev.Port.IsProliferator)
                    {
                        ev.UseFlatCorner = true;
                        continue;
                    }

                    BusEvent neighbor = (i == 0) ? lane.Events[1] : lane.Events[i - 1];
                    if (Math.Abs(ev.Y - neighbor.Y) >= 4)
                    {
                        ev.UseElevatedCorner = true;
                    }
                }
            }
        }

        private static void BuildLaneSplittersAndBelts(
            SolutionTree solution,
            List<BlueprintBuilding> buildings,
            BusLane lane,
            List<TerminalRef> inputTerminals,
            List<TerminalRef> outputTerminals)
        {
            if (lane.Events.Count == 0) return;

            foreach (BusEvent ev in lane.Events)
            {
                int evBeltId = PickBeltForFlow(solution, Math.Abs(ev.FlowDelta), lane.BeltItemId);
                short evBeltItem = (short)evBeltId;
                short evBeltModel = (short)LDB.items.Select(evBeltId).prefabDesc.modelIndex;

                if (!ev.IsTerminal)
                {
                    if (ev.UseFlatCorner)
                    {
                        ev.FlatCornerBelt = CreateBeltNode(buildings, evBeltItem, evBeltModel, lane.X, ev.Y, 0f, 90f, 0);
                    }
                    else if (ev.UseElevatedCorner)
                    {
                        ev.ElevatedCornerBelt = CreateBeltNode(buildings, evBeltItem, evBeltModel, lane.X, ev.Y, 1f, 90f, 0);
                    }
                    else
                    {
                        ev.Splitter = SplitterHelper.AddCrossSplitter(buildings, lane.X, ev.Y);
                    }
                }
                else if (ev.IsSource)
                {
                    BlueprintBuilding b0 = CreateBeltNode(buildings, evBeltItem, evBeltModel, lane.X, ev.Y - 2, 0f, 0f, lane.ItemId);
                    BlueprintBuilding b1 = CreateBeltNode(buildings, evBeltItem, evBeltModel, lane.X, ev.Y - 1, 0f, 0f, 0);
                    BlueprintBuilding b2 = CreateBeltNode(buildings, evBeltItem, evBeltModel, lane.X, ev.Y, 0f, 0f, 0);
                    b0.outputObj = b1; b0.outputToSlot = 1;
                    b1.outputObj = b2; b1.outputToSlot = 1;
                    ev.TerminalBelt = b2;

                    inputTerminals.Add(new TerminalRef
                    {
                        ItemId = lane.ItemId,
                        BeltItemId = evBeltId,
                        LaneX = lane.X,
                        Belt = b0,
                        IsDemand = true
                    });
                }
                else
                {
                    BlueprintBuilding b0 = CreateBeltNode(buildings, evBeltItem, evBeltModel, lane.X, ev.Y, 0f, 0f, 0);
                    BlueprintBuilding b1 = CreateBeltNode(buildings, evBeltItem, evBeltModel, lane.X, ev.Y + 1, 0f, 0f, 0);
                    BlueprintBuilding b2 = CreateBeltNode(buildings, evBeltItem, evBeltModel, lane.X, ev.Y + 2, 0f, 0f, lane.ItemId);
                    b0.outputObj = b1; b0.outputToSlot = 1;
                    b1.outputObj = b2; b1.outputToSlot = 1;
                    ev.TerminalBelt = b0;

                    outputTerminals.Add(new TerminalRef
                    {
                        ItemId = lane.ItemId,
                        BeltItemId = evBeltId,
                        LaneX = lane.X,
                        Belt = b2,
                        IsDemand = false
                    });
                }
            }

            double cumulativeFlow = 0.0;
            for (int i = 0; i < lane.Events.Count - 1; i++)
            {
                BusEvent low = lane.Events[i];
                BusEvent high = lane.Events[i + 1];
                cumulativeFlow += low.FlowDelta;

                bool sourceBelow = false;
                for (int k = 0; k <= i; k++) if (lane.Events[k].IsSource) { sourceBelow = true; break; }
                bool sinkAbove = false;
                for (int k = i + 1; k < lane.Events.Count; k++) if (lane.Events[k].IsSink) { sinkAbove = true; break; }

                bool sourceAbove = false;
                for (int k = i + 1; k < lane.Events.Count; k++) if (lane.Events[k].IsSource) { sourceAbove = true; break; }
                bool sinkBelow = false;
                for (int k = 0; k <= i; k++) if (lane.Events[k].IsSink) { sinkBelow = true; break; }

                bool flowNorth;
                if (cumulativeFlow > 1e-3 && sourceBelow && sinkAbove)
                    flowNorth = true;
                else if (cumulativeFlow < -1e-3 && sourceAbove && sinkBelow)
                    flowNorth = false;
                else if (sourceBelow && sinkAbove)
                    flowNorth = true;
                else if (sourceAbove && sinkBelow)
                    flowNorth = false;
                else
                    continue;

                // Exact flow rate through this segment (after previous splitters/mergers!)
                double segFlow = Math.Abs(cumulativeFlow);
                if (segFlow < 1e-3)
                {
                    // Fallback if rounding made cumulative near zero but segment is active
                    segFlow = Math.Max(Math.Abs(low.FlowDelta), Math.Abs(high.FlowDelta));
                }
                int segBeltId = PickBeltForFlow(solution, segFlow, lane.BeltItemId);

                bool lowIsBelt = low.IsTerminal || low.UseFlatCorner || low.UseElevatedCorner;
                bool highIsBelt = high.IsTerminal || high.UseFlatCorner || high.UseElevatedCorner;

                BlueprintBuilding lowObj = low.IsTerminal ? low.TerminalBelt
                    : (low.UseFlatCorner ? low.FlatCornerBelt
                    : (low.UseElevatedCorner ? low.ElevatedCornerBelt : low.Splitter));
                int lowSlot = lowIsBelt ? -1 : SplitterHelper.NorthPort.Slot;

                BlueprintBuilding highObj = high.IsTerminal ? high.TerminalBelt
                    : (high.UseFlatCorner ? high.FlatCornerBelt
                    : (high.UseElevatedCorner ? high.ElevatedCornerBelt : high.Splitter));
                int highSlot = highIsBelt ? -1 : SplitterHelper.SouthPort.Slot;

                // Build vertical points South -> North, including smooth 0.5-slope ramps for elevated corners
                List<Vector3> pts = new List<Vector3>();
                int flatStartY;
                if (low.UseElevatedCorner)
                {
                    pts.Add(new Vector3(lane.X, low.Y + 1, 0.5f));
                    flatStartY = low.Y + 2;
                }
                else if (lowIsBelt)
                {
                    flatStartY = low.Y + 1;
                }
                else
                {
                    float lowPortX = lane.X + SplitterHelper.NorthPort.OffsetX;
                    float lowPortY = low.Y + SplitterHelper.NorthPort.OffsetY;
                    pts.Add(new Vector3(lowPortX, lowPortY, 0f));
                    flatStartY = (int)Math.Ceiling(lowPortY + 0.01f);
                }

                int flatEndY;
                Vector3? highEndPt = null;
                if (high.UseElevatedCorner)
                {
                    flatEndY = high.Y - 2;
                    highEndPt = new Vector3(lane.X, high.Y - 1, 0.5f);
                }
                else if (highIsBelt)
                {
                    flatEndY = high.Y - 1;
                }
                else
                {
                    float highPortX = lane.X + SplitterHelper.SouthPort.OffsetX;
                    float highPortY = high.Y + SplitterHelper.SouthPort.OffsetY;
                    flatEndY = (int)Math.Floor(highPortY - 0.01f);
                    highEndPt = new Vector3(highPortX, highPortY, 0f);
                }

                for (int y = flatStartY; y <= flatEndY; y++)
                {
                    pts.Add(new Vector3(lane.X, y, 0f));
                }
                if (highEndPt.HasValue)
                {
                    pts.Add(highEndPt.Value);
                }

                if (flowNorth)
                {
                    BuildBeltChain(buildings, segBeltId, pts, lowObj, lowSlot, highObj, highSlot);
                }
                else
                {
                    pts.Reverse();
                    BuildBeltChain(buildings, segBeltId, pts, highObj, highSlot, lowObj, lowSlot);
                }
            }
        }

        private static void RouteBlockBranches(
            SolutionTree solution,
            List<BlueprintBuilding> buildings,
            PlacedBlock block,
            int rampStartX,
            int rampEndX)
        {
            Dictionary<BlockPort, int> jogXMap = new Dictionary<BlockPort, int>();

            List<BlockPort> z0Ports = block.Ports.Where(p => !p.IsProliferator).ToList();
            List<BlockPort> goingUp = z0Ports.Where(p => p.BeltY > p.TapY).OrderByDescending(p => p.TapY).ToList();
            List<BlockPort> goingDown = z0Ports.Where(p => p.BeltY < p.TapY).OrderBy(p => p.TapY).ToList();

            int col = rampEndX + 1;
            foreach (BlockPort p in goingUp) jogXMap[p] = col++;
            col = rampEndX + 1;
            foreach (BlockPort p in goingDown) jogXMap[p] = col++;

            foreach (BlockPort p in block.Ports)
            {
                BusLane lane = p.AssignedLane;
                if (lane == null) continue;
                BusEvent ev = lane.Events.First(e => !e.IsTerminal && e.Port == p);
                int beltItemId = PickBeltForFlow(solution, p.RequiredFlowPerMin, p.BlockBelt.itemId > 0 ? p.BlockBelt.itemId : lane.BeltItemId);

                List<Vector3> pts = new List<Vector3>();

                if (ev.UseFlatCorner)
                {
                    // Completely flat z=0 path from FlatCornerBelt at (lane.X, tapY) -> block belt!
                    if (p.BeltY == p.TapY)
                    {
                        for (int x = lane.X + 1; x <= p.BeltX - 1; x++)
                            pts.Add(new Vector3(x, p.BeltY, 0f));
                    }
                    else
                    {
                        int jogX = jogXMap[p];
                        for (int x = lane.X + 1; x <= jogX; x++)
                            pts.Add(new Vector3(x, p.TapY, 0f));
                        AddVerticalSegment(pts, jogX, p.TapY, p.BeltY, 0f);
                        for (int x = jogX + 1; x <= p.BeltX - 1; x++)
                            pts.Add(new Vector3(x, p.BeltY, 0f));
                    }

                    if (p.IsBlockOutput)
                    {
                        pts.Reverse();
                        BuildBeltChain(buildings, beltItemId, pts, p.BlockBelt, -1, ev.FlatCornerBelt, -1);
                    }
                    else
                    {
                        BuildBeltChain(buildings, beltItemId, pts, ev.FlatCornerBelt, -1, p.BlockBelt, -1);
                    }
                    continue;
                }

                BlueprintBuilding busAnchorObj;
                int busAnchorSlot;
                int startFlatX;

                if (ev.UseElevatedCorner)
                {
                    busAnchorObj = ev.ElevatedCornerBelt;
                    busAnchorSlot = -1;
                    startFlatX = lane.X + 1;
                }
                else
                {
                    busAnchorObj = ev.Splitter;
                    busAnchorSlot = SplitterHelper.EastPort.Slot;
                    float spPortX = lane.X + SplitterHelper.EastPort.OffsetX;
                    float spPortY = p.TapY + SplitterHelper.EastPort.OffsetY;
                    float spPortZ = SplitterHelper.EastPort.OffsetZ; // 1.0f
                    pts.Add(new Vector3(spPortX, spPortY, spPortZ));
                    startFlatX = (int)Math.Ceiling(spPortX + 0.01f);
                }

                for (int x = startFlatX; x <= rampStartX; x++)
                {
                    pts.Add(new Vector3(x, p.TapY, 1f));
                }

                if (p.IsProliferator)
                {
                    int jogX = rampEndX + 1;
                    for (int x = rampStartX + 1; x <= jogX; x++)
                        pts.Add(new Vector3(x, p.TapY, 1f));
                    AddVerticalSegment(pts, jogX, p.TapY, p.BeltY, 1f);
                    for (int x = jogX + 1; x <= p.BeltX - 1; x++)
                        pts.Add(new Vector3(x, p.BeltY, 1f));
                }
                else
                {
                    // Smooth 2-tile legal ramp (z = 1.0 -> 0.5 -> 0.0)
                    pts.Add(new Vector3(rampStartX + 1, p.TapY, 0.5f));
                    pts.Add(new Vector3(rampEndX, p.TapY, 0f));

                    if (p.BeltY == p.TapY)
                    {
                        for (int x = rampEndX + 1; x <= p.BeltX - 1; x++)
                            pts.Add(new Vector3(x, p.BeltY, 0f));
                    }
                    else
                    {
                        int jogX = jogXMap[p];
                        for (int x = rampEndX + 1; x <= jogX; x++)
                            pts.Add(new Vector3(x, p.TapY, 0f));
                        AddVerticalSegment(pts, jogX, p.TapY, p.BeltY, 0f);
                        for (int x = jogX + 1; x <= p.BeltX - 1; x++)
                            pts.Add(new Vector3(x, p.BeltY, 0f));
                    }
                }

                if (p.IsBlockOutput)
                {
                    pts.Reverse();
                    BuildBeltChain(buildings, beltItemId, pts, p.BlockBelt, -1, busAnchorObj, busAnchorSlot);
                }
                else
                {
                    BuildBeltChain(buildings, beltItemId, pts, busAnchorObj, busAnchorSlot, p.BlockBelt, -1);
                }
            }
        }

        private static void BuildPLSRow(
            BpConnector connector,
            List<TerminalRef> terminals,
            bool isBottomInput,
            int terminalEdgeY)
        {
            if (terminals.Count == 0) return;

            terminals.Sort((a, b) => a.LaneX.CompareTo(b.LaneX));

            PrefabDesc plsDesc = LDB.items.Select(BpDB.PLS).prefabDesc;
            List<int> faceSlots = new List<int>();
            for (int s = 0; s < plsDesc.portPoses.Length; s++)
            {
                float pz = plsDesc.portPoses[s].position.z;
                if (isBottomInput && pz > 1.5f) faceSlots.Add(s);
                else if (!isBottomInput && pz < -1.5f) faceSlots.Add(s);
            }
            faceSlots.Sort((a, b) => plsDesc.portPoses[a].position.x.CompareTo(plsDesc.portPoses[b].position.x));

            int portsPerPLS = Math.Min(3, Math.Min(faceSlots.Count, BpDB.PLSMaxStorageKinds));
            if (portsPerPLS <= 0) return;

            int numPLS = (terminals.Count + portsPerPLS - 1) / portsPerPLS;
            int fanOutHeight = Math.Max(3, terminals.Count + 1);
            int plsY = isBottomInput
                ? terminalEdgeY - fanOutHeight - 4
                : terminalEdgeY + fanOutHeight + 4;

            var connections = new List<(int plsIdx, int slot, int storageIdx, float portX, float portY, TerminalRef term)>();

            int prevPlsX = int.MinValue;
            for (int g = 0; g < numPLS; g++)
            {
                int startIdx = g * portsPerPLS;
                int count = Math.Min(portsPerPLS, terminals.Count - startIdx);

                int avgX = (terminals[startIdx].LaneX + terminals[startIdx + count - 1].LaneX) / 2;
                int plsX = (g == 0) ? avgX : Math.Max(avgX, prevPlsX + BpDB.PLSDistance);
                prevPlsX = plsX;

                int plsIdx = connector.AddPLS(plsX, plsY);

                for (int j = 0; j < count; j++)
                {
                    TerminalRef term = terminals[startIdx + j];
                    int slot = faceSlots[j];
                    connector.SetOrGetPLSStorage(plsIdx, term.ItemId, term.IsDemand, out int storageIdx);

                    if (term.IsDemand)
                    {
                        connector.buildings[plsIdx].parameters[192 + slot * 4] = 1;
                        connector.buildings[plsIdx].parameters[192 + slot * 4 + 1] = storageIdx + 1;
                    }
                    else
                    {
                        connector.buildings[plsIdx].parameters[192 + slot * 4] = 2;
                    }

                    float portX = plsX + plsDesc.portPoses[slot].position.x * 0.8f;
                    float portY = plsY + plsDesc.portPoses[slot].position.z * 0.8f;
                    connections.Add((plsIdx, slot, storageIdx, portX, portY, term));
                }
            }

            int dir = isBottomInput ? 1 : -1;
            int firstJogY = isBottomInput ? plsY + 4 : plsY - 4;

            var jogYMap = new Dictionary<int, int>();
            var goingRight = new List<int>();
            var goingLeft = new List<int>();

            for (int i = 0; i < connections.Count; i++)
            {
                int px = (int)Math.Round(connections[i].portX);
                if (connections[i].term.LaneX > px) goingRight.Add(i);
                else if (connections[i].term.LaneX < px) goingLeft.Add(i);
            }

            goingRight.Sort((a, b) => connections[b].portX.CompareTo(connections[a].portX));
            goingLeft.Sort((a, b) => connections[a].portX.CompareTo(connections[b].portX));

            int rowOffset = 0;
            foreach (int i in goingRight) jogYMap[i] = firstJogY + dir * (rowOffset++);
            rowOffset = 0;
            foreach (int i in goingLeft) jogYMap[i] = firstJogY + dir * (rowOffset++);

            for (int i = 0; i < connections.Count; i++)
            {
                var c = connections[i];
                int px = (int)Math.Round(c.portX);
                int py = (int)Math.Round(c.portY);
                int tx = c.term.LaneX;
                int ty = isBottomInput ? terminalEdgeY - 1 : terminalEdgeY + 1;

                List<Vector3> pts = new List<Vector3>();
                pts.Add(new Vector3(c.portX, c.portY, 0f));

                if (tx == px)
                {
                    AddVerticalSegment(pts, px, py, ty, 0f);
                }
                else
                {
                    int jogY = jogYMap[i];
                    AddVerticalSegment(pts, px, py, jogY, 0f);
                    AddHorizontalSegment(pts, px, tx, jogY, 0f);
                    AddVerticalSegment(pts, tx, jogY, ty, 0f);
                }

                if (isBottomInput)
                {
                    BuildBeltChain(
                        connector.buildings,
                        c.term.BeltItemId,
                        pts,
                        fromObj: connector.buildings[c.plsIdx],
                        fromSlot: c.slot,
                        toObj: c.term.Belt,
                        toSlot: -1,
                        startIcon: c.term.ItemId);
                }
                else
                {
                    pts.Reverse();
                    BuildBeltChain(
                        connector.buildings,
                        c.term.BeltItemId,
                        pts,
                        fromObj: c.term.Belt,
                        fromSlot: -1,
                        toObj: connector.buildings[c.plsIdx],
                        toSlot: c.slot);
                }
            }
        }

        private static void AddVerticalSegment(List<Vector3> pts, int x, int fromY, int toY, float z)
        {
            if (fromY == toY) return;
            int step = toY > fromY ? 1 : -1;
            for (int y = fromY + step; y != toY + step; y += step)
                pts.Add(new Vector3(x, y, z));
        }

        private static void AddHorizontalSegment(List<Vector3> pts, int fromX, int toX, int y, float z)
        {
            if (fromX == toX) return;
            int step = toX > fromX ? 1 : -1;
            for (int x = fromX + step; x != toX + step; x += step)
                pts.Add(new Vector3(x, y, z));
        }

        private static void BuildBeltChain(
            List<BlueprintBuilding> buildings,
            int beltItemId,
            List<Vector3> rawPoints,
            BlueprintBuilding fromObj,
            int fromSlot,
            BlueprintBuilding toObj,
            int toSlot,
            int startIcon = 0)
        {
            List<Vector3> pts = new List<Vector3>(rawPoints.Count);
            foreach (Vector3 p in rawPoints)
            {
                if (pts.Count == 0 || (pts[pts.Count - 1] - p).sqrMagnitude > 0.0004f)
                    pts.Add(p);
            }

            if (pts.Count == 0)
            {
                // Direct adjacent connection between two existing belt nodes
                if (fromObj != null && fromSlot < 0 && toObj != null && toSlot < 0)
                {
                    fromObj.outputObj = toObj;
                    fromObj.outputToSlot = 1;
                }
                return;
            }

            short itemId = (short)beltItemId;
            short modelIndex = (short)LDB.items.Select(beltItemId).prefabDesc.modelIndex;

            List<BlueprintBuilding> nodes = new List<BlueprintBuilding>(pts.Count);
            for (int i = 0; i < pts.Count; i++)
            {
                float yaw = 0f;
                if (i < pts.Count - 1) yaw = ComputeYaw(pts[i], pts[i + 1]);
                else if (i > 0) yaw = ComputeYaw(pts[i - 1], pts[i]);

                int icon = (i == 0 && startIcon > 0) ? startIcon : 0;
                nodes.Add(CreateBeltNode(buildings, itemId, modelIndex, pts[i].x, pts[i].y, pts[i].z, yaw, icon));
            }

            for (int i = 0; i < nodes.Count - 1; i++)
            {
                nodes[i].outputObj = nodes[i + 1];
                nodes[i].outputToSlot = 1;
            }

            if (fromObj != null)
            {
                if (fromSlot >= 0)
                {
                    nodes[0].inputObj = fromObj;
                    nodes[0].inputFromSlot = fromSlot;
                }
                else
                {
                    fromObj.outputObj = nodes[0];
                    fromObj.outputToSlot = 1;
                }
            }

            if (toObj != null)
            {
                if (toSlot >= 0)
                {
                    nodes[nodes.Count - 1].outputObj = toObj;
                    nodes[nodes.Count - 1].outputToSlot = toSlot;
                }
                else
                {
                    nodes[nodes.Count - 1].outputObj = toObj;
                    nodes[nodes.Count - 1].outputToSlot = 1;
                }
            }
        }

        private static float ComputeYaw(Vector3 from, Vector3 to)
        {
            float dx = to.x - from.x;
            float dy = to.y - from.y;
            if (Math.Abs(dx) >= Math.Abs(dy))
                return dx >= 0f ? 90f : 270f;
            return dy >= 0f ? 0f : 180f;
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

        private static void FinalizeBlueprint(BpConnector connector)
        {
            if (connector.buildings.Count == 0) return;

            float minX = float.MaxValue, maxX = float.MinValue;
            float minY = float.MaxValue, maxY = float.MinValue;

            foreach (BlueprintBuilding b in connector.buildings)
            {
                minX = Math.Min(minX, Math.Min(b.localOffset_x, b.localOffset_x2));
                maxX = Math.Max(maxX, Math.Max(b.localOffset_x, b.localOffset_x2));
                minY = Math.Min(minY, Math.Min(b.localOffset_y, b.localOffset_y2));
                maxY = Math.Max(maxY, Math.Max(b.localOffset_y, b.localOffset_y2));
            }

            float shiftX = (float)Math.Floor(minX);
            float shiftY = (float)Math.Floor(minY);

            foreach (BlueprintBuilding b in connector.buildings)
            {
                b.localOffset_x -= shiftX;
                b.localOffset_x2 -= shiftX;
                b.localOffset_y -= shiftY;
                b.localOffset_y2 -= shiftY;
            }

            int w = (int)Math.Ceiling(maxX - shiftX) + 1;
            int h = (int)Math.Ceiling(maxY - shiftY) + 1;

            connector.width = w;
            connector.height = h;
            connector.blueprintData.shortDesc = "DSPCalc_CleanBus";
            connector.blueprintData.dragBoxSize_x = w;
            connector.blueprintData.dragBoxSize_y = h;
            connector.blueprintData.areas[0].width = w;
            connector.blueprintData.areas[0].height = h;
            connector.blueprintData.buildings = connector.buildings.ToArray();
        }
    }
}
