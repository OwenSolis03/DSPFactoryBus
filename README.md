# DSPFactoryBus

A fork of [jinxOAO/DSPCalculator](https://github.com/jinxOAO/DSPCalculator) that replaces the experimental blackbox blueprint generator (which used vertical belt-pillar exploits and diagonal flying belts) with a **clean, ordered Main Bus + Splitter/Merger blueprint generator**.

### What's New in DSPFactoryBus
- **Topological Main Bus Layout:** Production blocks are ordered bottom-to-top following the real dependency flow (raw smelting → intermediates → final products & labs).
- **2-Layer Cross Splitters & Pure Belt Turns:** Splitters/Mergers are placed only where an actual split or merge occurs. 1-to-1 endpoints use flat `z = 0` 90° turns or smooth 2-tile elevated belt ramp turns (`z = 0 → 0.5 → 1`), with **zero vertical pillar exploits** and **zero diagonal belts** (no Vertical Construction tech required).
- **Column Reuse (Interval Packing):** Short-lived intermediate items share bus columns when their vertical lifetimes do not overlap, keeping the bus narrow and compact.
- **Multi-Belt Auto-Splitting:** Large recipes and high-throughput raw materials (e.g., 4,800 Stone/min → 80 Smelters) automatically split into balanced parallel blocks and parallel bus lanes instead of aborting.
- **Dynamic Per-Segment Belt Tiering:** Automatically steps belt tiers up/down after every splitter and merger based on exact segment flow (e.g., Mk.II 12/s stepping down to Mk.I 6/s after a split), plus optional `MaxBeltTier` / `MaxSorterTier` config caps.
- **Trimmed Block Belts & Clean PLS Rows:** Unused leading/trailing belt stubs on production blocks are trimmed flush to the sorters. Hold **Shift** to include neat Input/Output PLS rows; hold **Alt** to temporarily fall back to the classic generator.
- **Power Generation (MW) & Self-Power Mode:** Click the new power plant icon next to *Target Product* to calculate continuous electrical output in **MW** using Thermal Power Plants, Mini Fusion Power Plants, or Artificial Stars (with full fuel chains and blueprint generation!). Hold **Shift + Click** to automatically add enough Power (MW) to **self-power** your current factory.
- **Research (Hash/s) & Science Storage Buffer:** Click the Matrix Lab icon next to Power (MW) to calculate continuous **Hash/s** scaled by your current *Research Speed* tech, cycling through White, Blue, Red, Yellow, Purple, and Green matrices. Generated blueprints automatically stack Research Mode Matrix Labs and attach a **Storage Mk.I buffer box** (6,000 matrices) with input/output sorters so science production keeps running even when research pauses.
- **Defense Line Builder (Dark Fog):** Click the Gauss Turret icon in the toolbar to configure and generate range-layered combat defense blueprints (Laser, Gauss, Implosion Cannon, Missile, Plasma — automatically ordered Front → Back by real weapon attack ranges), complete with protected rear ammo belts, **Storage Mk.I** ammo buffers, auto-spaced **Battlefield Analysis Bases (BAB)**, **Signal Towers**, **Tesla Towers**, and optional **Supply PLS**.

---

# DSP Calculator  量化计算器

- Press 'Q' to open the calculator.
- 按下Q打开量化计算器。   
 

![calc1.png](https://s2.loli.net/2024/12/31/Alp65wtH8sUESnh.png)

![calc2.png](https://s2.loli.net/2024/12/31/blJrqumX9h2U6zY.png)

### How To Use 如何使用

- Press 'Q' to open the calculator. Set the target product in the upper left corner. 
- 按下Q打开量化计算器。在左上角设置目标产物。
- You can open multiple window at the same time.
- 你可以同时打开多个窗口。
- Press 'Tab' to fold/unfold the window.
- 按下Tab折叠/还原窗口。
- The hotkey can be changed in the game settings.
- 快捷键可以在游戏设置中更改。

### Compatibility 兼容性
- This mod can be used in vanilla, and is compatible with Genesis book, They come from void, and More megastructure.
- 此mod可在原版使用，且与创世之书、深空来敌、更多巨构兼容。

### Installation (If Manually)  如果手动安装

1. Install BepInEx.
1. 安装BepInex.
2. Intsall LDBTool, DSPModSave and CommonAPI.    
2. 安装LDBTool,DSPModSave 和 CommonAPI.
3. Drag DSPCalculator.dll into "Dyson Sphere Program/BepInEx/plugins/". 
3. 将DSPCalculator.dll拖入Dyson Sphere Program/BepInEx/plugins/。

### Change log
v0.1.0:
 - Initial release. 

