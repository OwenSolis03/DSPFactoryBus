using DSPCalculator.Compatibility;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

namespace DSPCalculator.Logic
{
    public class RecipePickerPatcher
    {
        public static int itemIdFilter = 0;

        /// <summary>
        /// 通过将filter设置为255，用来表示只显示某些物品的配方
        /// </summary>
        /// <param name="__instance"></param>
        /// <returns></returns>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(UIRecipePicker), "RefreshIcons")]
        public static bool RecipePickerPrefix(ref UIRecipePicker __instance)
        {
            if ((int)__instance.filter != 255) // 255为计算器特别调用用于过滤特定物品的标志
                return true;

            int itemId = itemIdFilter; 

            if(itemId == 0) 
                return true;

            Array.Clear(__instance.indexArray, 0, __instance.indexArray.Length);
            Array.Clear(__instance.protoArray, 0, __instance.protoArray.Length);
            int columnCount = CompatManager.GB ? 17 : 14;
            int rowCount = CompatManager.GB ? 7 : 8;
            IconSet iconSet = GameMain.iconSet;
            List<NormalizedRecipe> recipes = CalcDB.itemDict[itemId].recipes;
            for (int i = 0; i < recipes.Count; i++)
            {
                RecipeProto recipeProto = recipes[i].oriProto;
                if (recipeProto.GridIndex >= 1101)
                {
                    int num = recipeProto.GridIndex / 1000;
                    int num2 = (recipeProto.GridIndex - num * 1000) / 100 - 1;
                    int num3 = recipeProto.GridIndex % 100 - 1;
                    if (num2 >= 0 && num3 >= 0 && num2 < rowCount && num3 < columnCount)
                    {
                        int num4 = num2 * columnCount + num3;
                        if (num4 >= 0 && num4 < __instance.indexArray.Length && num == __instance.currentType)
                        {
                            uint iconIdx = 0;
                            if (recipeProto.ID >= 0 && recipeProto.ID < iconSet.recipeIconIndex.Length && iconSet.recipeIconIndex[recipeProto.ID] > 0)
                            {
                                iconIdx = iconSet.recipeIconIndex[recipeProto.ID];
                            }
                            else if (recipeProto.Items != null && recipeProto.Items.Length > 0)
                            {
                                // Virtual/synthetic recipes (e.g. Power fuels, Research matrices): display the input item's native icon!
                                int inputItemId = recipeProto.Items[0];
                                if (inputItemId >= 0 && inputItemId < iconSet.itemIconIndex.Length)
                                {
                                    iconIdx = iconSet.itemIconIndex[inputItemId];
                                }
                            }
                            __instance.indexArray[num4] = iconIdx;
                            __instance.protoArray[num4] = recipeProto;
                        }
                    }
                }
            }
            return false;
        }


        
    }
}
