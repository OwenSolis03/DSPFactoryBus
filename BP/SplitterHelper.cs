using System;
using System.Collections.Generic;
using UnityEngine;

namespace DSPCalculator.Bp
{
    /// <summary>
    /// Resolves DSP's 2-layer Cross Splitter prefab (item 2020) at runtime from LDB,
    /// computing exact yaw and port slots so ground ports (z=0) align North/South
    /// and upper ports (z=1) align East/West.
    /// </summary>
    internal static class SplitterHelper
    {
        public const int SplitterItemId = 2020;

        public struct PortInfo
        {
            public int Slot;
            public float OffsetX;
            public float OffsetY;
            public float OffsetZ;
        }

        public static bool IsInitialized { get; private set; }
        public static short Cross2LayerModelIndex { get; private set; }
        public static float Cross2LayerYaw { get; private set; }

        public static PortInfo SouthPort { get; private set; }
        public static PortInfo NorthPort { get; private set; }
        public static PortInfo EastPort { get; private set; }
        public static PortInfo WestPort { get; private set; }

        public static bool EnsureInitialized()
        {
            if (IsInitialized)
            {
                return true;
            }

            ItemProto item = LDB.items.Select(SplitterItemId);
            if (item == null)
            {
                DSPCalculatorPlugin.logger.LogError("Could not find Splitter item (2020) in LDB.items.");
                return false;
            }

            int baseModel = item.ModelIndex;
            int modelCount = Math.Max(3, item.ModelCount);

            for (int offset = 0; offset < modelCount; offset++)
            {
                int modelIdx = baseModel + offset;
                ModelProto model = LDB.models.Select(modelIdx);
                if (model == null || model.prefabDesc == null || model.prefabDesc.portPoses == null)
                {
                    DSPCalculatorPlugin.logger.LogInfo($"Splitter model {modelIdx}: null or no portPoses");
                    continue;
                }

                Pose[] poses = model.prefabDesc.portPoses;
                string poseSummary = string.Join(", ", Array.ConvertAll(poses, p => $"({p.position.x:F2},{p.position.y:F2},{p.position.z:F2})"));
                DSPCalculatorPlugin.logger.LogInfo($"Splitter model {modelIdx}: {poses.Length} ports: {poseSummary}");

                if (poses.Length < 4)
                {
                    continue;
                }

                // Check for 2 ground ports and 2 upper ports using median height
                float minY = float.MaxValue, maxY = float.MinValue;
                for (int i = 0; i < 4; i++)
                {
                    minY = Math.Min(minY, poses[i].position.y);
                    maxY = Math.Max(maxY, poses[i].position.y);
                }
                if (maxY - minY < 0.5f)
                {
                    // Flat 4-way splitter (all ports at same height)
                    continue;
                }
                float midY = 0.5f * (minY + maxY);

                List<int> lowSlots = new List<int>();
                List<int> highSlots = new List<int>();
                for (int i = 0; i < 4; i++)
                {
                    if (poses[i].position.y < midY)
                        lowSlots.Add(i);
                    else
                        highSlots.Add(i);
                }

                if (lowSlots.Count != 2 || highSlots.Count != 2)
                {
                    continue;
                }

                Vector2 lowDir = new Vector2(
                    poses[lowSlots[1]].position.x - poses[lowSlots[0]].position.x,
                    poses[lowSlots[1]].position.z - poses[lowSlots[0]].position.z).normalized;
                Vector2 highDir = new Vector2(
                    poses[highSlots[1]].position.x - poses[highSlots[0]].position.x,
                    poses[highSlots[1]].position.z - poses[highSlots[0]].position.z).normalized;

                if (Math.Abs(Vector2.Dot(lowDir, highDir)) > 0.25f)
                {
                    // Parallel 2-layer splitter, not cross
                    continue;
                }

                // Found the 2-layer cross splitter! Pick yaw (0 or 90) so low ports are North/South (|ox| < |oy|)
                foreach (float candidateYaw in new[] { 0f, 90f })
                {
                    PortInfo? s = null, n = null, e = null, w = null;
                    for (int slot = 0; slot < 4; slot++)
                    {
                        Vector3 p = poses[slot].position;
                        RotateByYaw(p.x * 0.8f, p.z * 0.8f, candidateYaw, out float ox, out float oy);
                        float oz = p.y >= midY ? 1f : 0f;

                        PortInfo info = new PortInfo
                        {
                            Slot = slot,
                            OffsetX = (float)Math.Round(ox, 3),
                            OffsetY = (float)Math.Round(oy, 3),
                            OffsetZ = oz
                        };

                        if (oz < 0.5f)
                        {
                            if (Math.Abs(ox) < Math.Abs(oy) && oy < 0f) s = info;
                            else if (Math.Abs(ox) < Math.Abs(oy) && oy > 0f) n = info;
                        }
                        else
                        {
                            if (Math.Abs(oy) < Math.Abs(ox) && ox > 0f) e = info;
                            else if (Math.Abs(oy) < Math.Abs(ox) && ox < 0f) w = info;
                        }
                    }

                    if (s.HasValue && n.HasValue && e.HasValue && w.HasValue)
                    {
                        Cross2LayerModelIndex = (short)modelIdx;
                        Cross2LayerYaw = candidateYaw;
                        SouthPort = s.Value;
                        NorthPort = n.Value;
                        EastPort = e.Value;
                        WestPort = w.Value;
                        IsInitialized = true;
                        DSPCalculatorPlugin.logger.LogInfo(
                            $"Resolved 2-layer Cross Splitter: model={modelIdx}, yaw={candidateYaw}, " +
                            $"S=slot{SouthPort.Slot}({SouthPort.OffsetX},{SouthPort.OffsetY},{SouthPort.OffsetZ}), " +
                            $"N=slot{NorthPort.Slot}({NorthPort.OffsetX},{NorthPort.OffsetY},{NorthPort.OffsetZ}), " +
                            $"E=slot{EastPort.Slot}({EastPort.OffsetX},{EastPort.OffsetY},{EastPort.OffsetZ}), " +
                            $"W=slot{WestPort.Slot}({WestPort.OffsetX},{WestPort.OffsetY},{WestPort.OffsetZ})");
                        return true;
                    }
                }
            }

            DSPCalculatorPlugin.logger.LogError("Could not resolve 2-layer Cross Splitter prefab ports from LDB.models.");
            return false;
        }

        private static void RotateByYaw(float x, float y, float yawDeg, out float rx, out float ry)
        {
            if (Math.Abs(yawDeg - 90f) < 1f)
            {
                // Matches DSPCalculator BpBuilder.AddSorter yaw=90 convention
                rx = y;
                ry = -x;
            }
            else
            {
                rx = x;
                ry = y;
            }
        }

        public static BlueprintBuilding AddCrossSplitter(List<BlueprintBuilding> buildings, int sx, int sy)
        {
            BlueprintBuilding sp = new BlueprintBuilding
            {
                index = buildings.Count,
                areaIndex = 0,
                localOffset_x = sx,
                localOffset_y = sy,
                localOffset_z = 0f,
                localOffset_x2 = sx,
                localOffset_y2 = sy,
                localOffset_z2 = 0f,
                yaw = Cross2LayerYaw,
                yaw2 = Cross2LayerYaw,
                itemId = SplitterItemId,
                modelIndex = Cross2LayerModelIndex,
                parameters = new int[0]
            };
            buildings.Add(sp);
            return sp;
        }
    }
}
