using System;
using System.Collections.Generic;
using UnityEngine;

namespace DSPCalculator.Logic
{
    /// <summary>
    /// Registers a virtual "Power (MW)" item (ID 99901) and real fuel-burning recipes for
    /// Thermal Power Plant (2204), Mini Fusion Power Plant (2211), and Artificial Star (2210)
    /// directly from LDB.items HeatValue and PrefabDesc power generation specs.
    /// Does NOT mutate LDB.items.dataArray or save files.
    /// </summary>
    public static class PowerGenDB
    {
        public const int PowerMWItemId = 99901;
        public const int ThermalPlantId = 2204;
        public const int ArtificialStarId = 2210;
        public const int MiniFusionPlantId = 2211;
        public const int StrangeFuelRodId = 1804;

        public static readonly HashSet<int> PowerGeneratorIds = new HashSet<int>
        {
            ThermalPlantId,
            MiniFusionPlantId,
            ArtificialStarId
        };

        private static ItemProto _virtualPowerItem;

        public static bool IsPowerGenerator(int buildingItemId)
        {
            return PowerGeneratorIds.Contains(buildingItemId);
        }

        public static Sprite GetPowerIconSprite()
        {
            return LDB.items.Select(ThermalPlantId)?.iconSprite
                ?? LDB.items.Select(2207)?.iconSprite;
        }

        public static Sprite GetItemSprite(int itemId)
        {
            if (itemId == PowerMWItemId)
            {
                return GetPowerIconSprite();
            }
            if (itemId == ResearchHashDB.HashSecItemId)
            {
                return ResearchHashDB.GetHashIconSprite();
            }
            return LDB.items.Select(itemId)?.iconSprite;
        }

        public static ItemProto GetVirtualPowerItem()
        {
            if (_virtualPowerItem != null)
            {
                return _virtualPowerItem;
            }

            ItemProto iconSource = LDB.items.Select(ThermalPlantId) ?? LDB.items.Select(2207);
            _virtualPowerItem = new ItemProto
            {
                ID = PowerMWItemId,
                Name = "Power (MW)",
                Description = "Continuous electrical power output in Megawatts (MW). Target value = MW.",
                HpMax = 1,
                StackSize = 100,
                prefabDesc = PrefabDesc.none
            };
            if (iconSource != null)
            {
                _virtualPowerItem.IconPath = iconSource.IconPath;
                _virtualPowerItem._iconSprite = iconSource.iconSprite;
            }
            return _virtualPowerItem;
        }

        /// <summary>
        /// Called at the end of CalcDB.TryInit() to register virtual Power (MW) recipes
        /// for all fuel-burning power plants.
        /// </summary>
        public static void InitPowerRecipes()
        {
            // Reset cached virtual item so iconSprite refreshes if LDB reloaded
            _virtualPowerItem = null;

            if (!CalcDB.itemDict.ContainsKey(PowerMWItemId))
            {
                CalcDB.itemDict[PowerMWItemId] = new ItemData(PowerMWItemId);
            }
            CalcDB.itemDict[PowerMWItemId].defaultAsOre = false;

            // Preferred default fuels first (Energetic Graphite, Coal, Hydrogen, Deuteron, Antimatter)
            int[] preferredFuelOrder = new int[] { 1109, 1006, 1120, 1801, 1802, 1803, 1804, 1114, 1007 };
            Dictionary<int, int> fuelPriority = new Dictionary<int, int>();
            for (int i = 0; i < preferredFuelOrder.Length; i++)
            {
                fuelPriority[preferredFuelOrder[i]] = i;
            }

            // Collect all valid fuel items from LDB.items
            List<ItemProto> fuels = new List<ItemProto>();
            int itemLen = LDB.items.Length;
            for (int i = 0; i < itemLen; i++)
            {
                ItemProto item = LDB.items.dataArray[i];
                if (item != null && item.HeatValue > 0 && item.FuelType > 0)
                {
                    fuels.Add(item);
                }
            }

            fuels.Sort((a, b) =>
            {
                int pa = fuelPriority.TryGetValue(a.ID, out int ia) ? ia : 999;
                int pb = fuelPriority.TryGetValue(b.ID, out int ib) ? ib : 999;
                if (pa != pb) return pa.CompareTo(pb);
                return a.ID.CompareTo(b.ID);
            });

            int[] generatorIds = new int[] { ThermalPlantId, MiniFusionPlantId, ArtificialStarId };
            int nextRecipeId = 99000; // Must be > 0 so SolutionTree & LP solver honor user recipeID overrides!

            foreach (int genId in generatorIds)
            {
                ItemProto genItem = LDB.items.Select(genId);
                if (genItem == null) continue;

                ModelProto genModel = LDB.models.Select(genItem.ModelIndex);
                PrefabDesc desc = genModel?.prefabDesc;
                if (desc == null || desc.genEnergyPerTick <= 0 || desc.useFuelPerTick <= 0 || desc.fuelMask <= 0)
                {
                    continue;
                }

                // Register generator building as a recipe machine type (matching energyNexusID pattern)
                AssemblerData genData = new AssemblerData(genItem, desc);
                genData.workEnergyW = 0; // produces power instead of consuming it
                genData.idleEnergyW = 0;
                genData.speed = 1.0;
                CalcDB.assemblerListByType[genId] = new List<AssemblerData> { genData };
                CalcDB.assemblerDict[genId] = genData;

                double baseGenMW = desc.genEnergyPerTick * 60.0 / 1_000_000.0;
                double baseUseFuelJPerSec = desc.useFuelPerTick * 60.0;

                foreach (ItemProto fuel in fuels)
                {
                    if ((fuel.FuelType & desc.fuelMask) == 0) continue;

                    // Strange Annihilation Fuel Rod doubles Artificial Star output (144 MW) and burn rate
                    double mult = (genId == ArtificialStarId && fuel.ID == StrangeFuelRodId) ? 2.0 : 1.0;
                    double genMW = baseGenMW * mult;
                    double useFuelJPerSec = baseUseFuelJPerSec * mult;

                    double burnTimeSec = fuel.HeatValue / useFuelJPerSec;
                    if (burnTimeSec <= 0.001) continue;

                    PickExactIntegerCounts(genMW, burnTimeSec, out int fuelCount, out int powerResultCount, out double cycleTimeSec);

                    RecipeProto rp = new RecipeProto
                    {
                        ID = nextRecipeId++,
                        Name = $"{genItem.name}: {fuel.name}",
                        Items = new int[] { fuel.ID },
                        ItemCounts = new int[] { fuelCount },
                        Results = new int[] { PowerMWItemId },
                        ResultCounts = new int[] { powerResultCount },
                        TimeSpend = Math.Max(1, (int)Math.Round(cycleTimeSec * 60.0)),
                        NonProductive = true // in DSP, proliferated fuel boosts power output (speedup mode)
                    };

                    NormalizedRecipe normed = new NormalizedRecipe(rp);
                    normed.type = genId;
                    normed.time = cycleTimeSec;
                    normed.productive = false;

                    CalcDB.recipeDict[rp.ID] = normed;
                }
            }
        }

        /// <summary>
        /// Finds clean integer (fuelCount, powerResultCount) and cycleTimeSec so that:
        ///   - Output rate = powerResultCount / cycleTimeSec * 60 == genMW (exact MW!)
        ///   - Fuel rate   = fuelCount / cycleTimeSec * 60 == 60 / burnTimeSec (exact fuel/min!)
        /// </summary>
        private static void PickExactIntegerCounts(
            double genMW,
            double burnTimeSec,
            out int fuelCount,
            out int powerResultCount,
            out double cycleTimeSec)
        {
            int[] candidates = new int[] { 1, 2, 3, 4, 5, 10, 15, 20, 25, 30, 50, 60, 100, 250 };
            foreach (int fc in candidates)
            {
                double exactRes = genMW * fc * burnTimeSec / 60.0;
                double rounded = Math.Round(exactRes);
                if (rounded >= 1.0 && Math.Abs(exactRes - rounded) < 0.005)
                {
                    fuelCount = fc;
                    powerResultCount = (int)rounded;
                    cycleTimeSec = fc * burnTimeSec;
                    return;
                }
            }

            fuelCount = 100;
            powerResultCount = Math.Max(1, (int)Math.Round(genMW * fuelCount * burnTimeSec / 60.0));
            cycleTimeSec = fuelCount * burnTimeSec;
        }
    }
}
