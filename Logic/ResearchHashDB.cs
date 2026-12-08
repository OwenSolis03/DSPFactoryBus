using System;
using System.Collections.Generic;
using UnityEngine;

namespace DSPCalculator.Logic
{
    /// <summary>
    /// Registers a virtual "Research (Hash/s)" item (ID 99902) and Research Mode Matrix Lab
    /// recipes (White, Blue, Red, Yellow, Purple, Green matrices) scaled by current techSpeed.
    /// Does NOT mutate LDB.items.dataArray or save files.
    /// </summary>
    public static class ResearchHashDB
    {
        public const int HashSecItemId = 99902;
        public const int FirstHashRecipeId = 99500;
        public const int LastHashRecipeId = 99599;
        public const int MatrixLabId = 2901;
        public const int SelfEvolutionLabId = 2902;
        public const int StorageMk1Id = 2101;
        public const int ResearchHashRecipeType = 99500;

        private static ItemProto _virtualHashItem;

        public static bool IsHashRecipe(int recipeId)
        {
            return recipeId >= FirstHashRecipeId && recipeId <= LastHashRecipeId;
        }

        public static Sprite GetHashIconSprite()
        {
            return LDB.items.Select(MatrixLabId)?.iconSprite
                ?? LDB.items.Select(6006)?.iconSprite;
        }

        public static ItemProto GetVirtualHashItem()
        {
            if (_virtualHashItem != null)
            {
                return _virtualHashItem;
            }

            ItemProto iconSource = LDB.items.Select(MatrixLabId) ?? LDB.items.Select(6006);
            _virtualHashItem = new ItemProto
            {
                ID = HashSecItemId,
                Name = "Research (Hash/s)",
                Description = "Continuous research speed in Hash/s using Matrix Labs in Research Mode.",
                HpMax = 1,
                StackSize = 100,
                prefabDesc = PrefabDesc.none
            };
            if (iconSource != null)
            {
                _virtualHashItem.IconPath = iconSource.IconPath;
                _virtualHashItem._iconSprite = iconSource.iconSprite;
            }
            return _virtualHashItem;
        }

        /// <summary>
        /// Called at the end of CalcDB.TryInit() to register Research (Hash/s) recipes.
        /// Base Matrix Lab (2901) = 60 Hash/s * techSpeed; Self-evolution Lab (2902) = 180 Hash/s * techSpeed.
        /// </summary>
        public static void InitHashRecipes()
        {
            _virtualHashItem = null;

            if (!CalcDB.itemDict.ContainsKey(HashSecItemId))
            {
                CalcDB.itemDict[HashSecItemId] = new ItemData(HashSecItemId);
            }
            CalcDB.itemDict[HashSecItemId].defaultAsOre = false;

            float techSpeed = 1f;
            if (GameMain.history != null && GameMain.history.techSpeed > 0.01f)
            {
                techSpeed = GameMain.history.techSpeed;
            }

            // Register Matrix Lab (2901) and Self-evolution Lab (2902) as research-mode machines
            List<AssemblerData> researchLabs = new List<AssemblerData>();
            int[] labIds = new int[] { MatrixLabId, SelfEvolutionLabId };
            foreach (int labId in labIds)
            {
                ItemProto labItem = LDB.items.Select(labId);
                if (labItem == null) continue;
                ModelProto labModel = LDB.models.Select(labItem.ModelIndex);
                PrefabDesc desc = labModel?.prefabDesc;
                if (desc == null || !desc.isLab) continue;

                AssemblerData labData = new AssemblerData(labItem, desc);
                // 2901 has labResearchSpeed = 1 (60 hash/s base), 2902 has 3 (180 hash/s base)
                double labMult = desc.labResearchSpeed > 0 ? desc.labResearchSpeed : (labId == SelfEvolutionLabId ? 3.0 : 1.0);
                labData.speed = labMult * techSpeed;
                researchLabs.Add(labData);
            }

            if (researchLabs.Count == 0) return;
            CalcDB.assemblerListByType[ResearchHashRecipeType] = researchLabs;

            // Standard DSP matrix hash ratios:
            // At 1x speed (60 Hash/s = 1 base Lab):
            //   Universe (6006): 3600 Hash/matrix -> 1/min = 60 Hash/s (all infinite repeatable techs)
            //   Blue     (6001):   60 Hash/matrix -> 60/min = 60 Hash/s
            //   Red      (6002):  120 Hash/matrix -> 30/min = 60 Hash/s
            //   Yellow   (6003):  240 Hash/matrix -> 15/min = 60 Hash/s
            //   Purple   (6004):  480 Hash/matrix -> 7.5/min = 60 Hash/s
            //   Green    (6005):  960 Hash/matrix -> 3.75/min = 60 Hash/s
            var presets = new (int matrixId, int itemCount, int hashSecResult, double cycleSec)[]
            {
                (6006, 1,  60, 60.0), // White (Universe Matrix): 1/min -> 60 Hash/s
                (6001, 1,   1,  1.0), // Blue:   60/min -> 60 Hash/s
                (6002, 1,   2,  2.0), // Red:    30/min -> 60 Hash/s
                (6003, 1,   4,  4.0), // Yellow: 15/min -> 60 Hash/s
                (6004, 1,   8,  8.0), // Purple: 7.5/min -> 60 Hash/s
                (6005, 1,  16, 16.0), // Green:  3.75/min -> 60 Hash/s
            };

            int nextRecipeId = FirstHashRecipeId;
            int gridCol = 1;
            foreach (var p in presets)
            {
                ItemProto matItem = LDB.items.Select(p.matrixId);
                if (matItem == null) continue;

                RecipeProto rp = new RecipeProto
                {
                    ID = nextRecipeId++,
                    Name = $"Research: {matItem.name}",
                    GridIndex = 1100 + (gridCol++),
                    Items = new int[] { p.matrixId },
                    ItemCounts = new int[] { p.itemCount },
                    Results = new int[] { HashSecItemId },
                    ResultCounts = new int[] { p.hashSecResult },
                    TimeSpend = Math.Max(1, (int)Math.Round(p.cycleSec * 60.0)),
                    NonProductive = false // proliferated matrices give extra hash (Extra Products mode)!
                };

                NormalizedRecipe normed = new NormalizedRecipe(rp);
                normed.type = ResearchHashRecipeType;
                normed.time = p.cycleSec;
                normed.productive = true;

                CalcDB.recipeDict[rp.ID] = normed;
            }
        }
    }
}
