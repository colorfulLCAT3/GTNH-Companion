"""Offline unit tests for tools/build_ore_vein_catalog.py using synthetic javap fixtures."""

from __future__ import annotations

import unittest

from tools.build_ore_vein_catalog import (
    build_catalog_from_javap,
    compute_possible_y_range,
)

SAMPLE_DIM_DEFS = """
Compiled from "DimensionDef.java"
public final class galacticgreg.api.enums.DimensionDef {
  static {};
    Code:
       0: new           #2 // class galacticgreg/api/enums/DimensionDef
       4: ldc_w         #1 // String Overworld
       8: new           #3 // class galacticgreg/api/ModDimensionDef
      12: ldc_w         #2 // String Overworld
      18: getstatic     #4 // Field galacticgreg/api/Enums$DimensionType.Planet:Lgalacticgreg/api/Enums$DimensionType;
      27: putstatic     #5 // Field Overworld:Lgalacticgreg/api/enums/DimensionDef;
      30: new           #2 // class galacticgreg/api/enums/DimensionDef
      34: ldc_w         #6 // String TwilightForest
      38: new           #3 // class galacticgreg/api/ModDimensionDef
      42: ldc_w         #7 // String Twilight Forest
      48: getstatic     #4 // Field galacticgreg/api/Enums$DimensionType.Planet:Lgalacticgreg/api/Enums$DimensionType;
      57: putstatic     #8 // Field TwilightForest:Lgalacticgreg/api/enums/DimensionDef;
      60: new           #2 // class galacticgreg/api/enums/DimensionDef
      64: ldc_w         #9 // String EndAsteroids
      68: new           #3 // class galacticgreg/api/ModDimensionDef
      72: ldc_w         #10 // String EndAsteroid
      78: getstatic     #11 // Field galacticgreg/api/Enums$DimensionType.Asteroid:Lgalacticgreg/api/Enums$DimensionType;
      87: putstatic     #12 // Field EndAsteroids:Lgalacticgreg/api/enums/DimensionDef;
}
"""

SAMPLE_MAT_ID_MAP = """
public class gregtech.api.enums.MaterialsIDMap {
  gregtech.api.enums.MaterialsIDMap();
    Code:
       5: bipush        32
       6: getstatic     #1 // Field gregtech/api/enums/Materials.Iron:Lgregtech/api/enums/Materials;
       9: invokevirtual #2 // Method r:(ILgregtech/api/enums/Materials;)V
      15: bipush        35
      16: getstatic     #3 // Field gregtech/api/enums/Materials.Copper:Lgregtech/api/enums/Materials;
      19: invokevirtual #2 // Method r:(ILgregtech/api/enums/Materials;)V
      25: sipush        535
      26: getstatic     #4 // Field gregtech/api/enums/Materials.Coal:Lgregtech/api/enums/Materials;
      29: invokevirtual #2 // Method r:(ILgregtech/api/enums/Materials;)V
      35: sipush        834
      36: getstatic     #5 // Field gregtech/api/enums/Materials.Pyrite:Lgregtech/api/enums/Materials;
      39: invokevirtual #2 // Method r:(ILgregtech/api/enums/Materials;)V
      45: sipush        855
      46: getstatic     #6 // Field gregtech/api/enums/Materials.Chalcopyrite:Lgregtech/api/enums/Materials;
      49: invokevirtual #2 // Method r:(ILgregtech/api/enums/Materials;)V
}
"""

SAMPLE_MAT_INIT = """
public class gregtech.loaders.materials.MaterialsInit {
  private static void loadAll();
    Code:
       1: invokestatic  #1 // Method loadIron:()Lgregtech/api/enums/Materials;
       2: putstatic     #2 // Field gregtech/api/enums/Materials.Iron:Lgregtech/api/enums/Materials;
       3: invokestatic  #3 // Method loadCopper:()Lgregtech/api/enums/Materials;
       4: putstatic     #4 // Field gregtech/api/enums/Materials.Copper:Lgregtech/api/enums/Materials;
       5: invokestatic  #5 // Method loadCoal:()Lgregtech/api/enums/Materials;
       6: putstatic     #6 // Field gregtech/api/enums/Materials.Coal:Lgregtech/api/enums/Materials;
       7: invokestatic  #7 // Method loadPyrite:()Lgregtech/api/enums/Materials;
       8: putstatic     #8 // Field gregtech/api/enums/Materials.Pyrite:Lgregtech/api/enums/Materials;
       9: invokestatic  #9 // Method loadChalcopyrite:()Lgregtech/api/enums/Materials;
      10: putstatic     #10 // Field gregtech/api/enums/Materials.Chalcopyrite:Lgregtech/api/enums/Materials;

  private static gregtech.api.enums.Materials loadIron();
    Code:
       1: ldc_w         #1 // String Iron
       2: invokevirtual #2 // Method gregtech/api/enums/MaterialBuilder.setName:(Ljava/lang/String;)Lgregtech/api/enums/MaterialBuilder;
       3: sipush        256
       4: iconst_2
       5: ldc           #3 // float 6.0f
       6: invokevirtual #4 // Method gregtech/api/enums/MaterialBuilder.setTool:(IIF)Lgregtech/api/enums/MaterialBuilder;
       7: invokevirtual #5 // Method gregtech/api/enums/MaterialBuilder.addOreItems:()Lgregtech/api/enums/MaterialBuilder;
       8: invokevirtual #6 // Method gregtech/api/enums/MaterialBuilder.constructMaterial:()Lgregtech/api/enums/Materials;

  private static gregtech.api.enums.Materials loadCopper();
    Code:
       1: ldc_w         #1 // String Copper
       2: invokevirtual #2 // Method gregtech/api/enums/MaterialBuilder.setName:(Ljava/lang/String;)Lgregtech/api/enums/MaterialBuilder;
       3: iconst_1
       4: invokevirtual #3 // Method gregtech/api/enums/MaterialBuilder.setMiningLevel:(I)Lgregtech/api/enums/MaterialBuilder;
       5: invokevirtual #5 // Method gregtech/api/enums/MaterialBuilder.addOreItems:()Lgregtech/api/enums/MaterialBuilder;
       6: invokevirtual #6 // Method gregtech/api/enums/MaterialBuilder.constructMaterial:()Lgregtech/api/enums/Materials;

  private static gregtech.api.enums.Materials loadCoal();
    Code:
       1: ldc_w         #1 // String Coal
       2: invokevirtual #2 // Method gregtech/api/enums/MaterialBuilder.setName:(Ljava/lang/String;)Lgregtech/api/enums/MaterialBuilder;
       3: iconst_1
       4: invokevirtual #3 // Method gregtech/api/enums/MaterialBuilder.setMiningLevel:(I)Lgregtech/api/enums/MaterialBuilder;
       5: invokevirtual #5 // Method gregtech/api/enums/MaterialBuilder.addOreItems:()Lgregtech/api/enums/MaterialBuilder;
       6: invokevirtual #6 // Method gregtech/api/enums/MaterialBuilder.constructMaterial:()Lgregtech/api/enums/Materials;

  private static gregtech.api.enums.Materials loadPyrite();
    Code:
       1: ldc_w         #1 // String Pyrite
       2: invokevirtual #2 // Method gregtech/api/enums/MaterialBuilder.setName:(Ljava/lang/String;)Lgregtech/api/enums/MaterialBuilder;
       3: iconst_1
       4: invokevirtual #3 // Method gregtech/api/enums/MaterialBuilder.setMiningLevel:(I)Lgregtech/api/enums/MaterialBuilder;
       5: invokevirtual #5 // Method gregtech/api/enums/MaterialBuilder.addOreItems:()Lgregtech/api/enums/MaterialBuilder;
       6: invokevirtual #6 // Method gregtech/api/enums/MaterialBuilder.constructMaterial:()Lgregtech/api/enums/Materials;

  private static gregtech.api.enums.Materials loadChalcopyrite();
    Code:
       1: ldc_w         #1 // String Chalcopyrite
       2: invokevirtual #2 // Method gregtech/api/enums/MaterialBuilder.setName:(Ljava/lang/String;)Lgregtech/api/enums/MaterialBuilder;
       3: iconst_1
       4: invokevirtual #3 // Method gregtech/api/enums/MaterialBuilder.setMiningLevel:(I)Lgregtech/api/enums/MaterialBuilder;
       5: invokevirtual #5 // Method gregtech/api/enums/MaterialBuilder.addOreItems:()Lgregtech/api/enums/MaterialBuilder;
       6: invokevirtual #6 // Method gregtech/api/enums/MaterialBuilder.constructMaterial:()Lgregtech/api/enums/Materials;
}
"""

SAMPLE_ORE_ADAPTER = """
public final class gregtech.common.ores.GTOreAdapter {
  public void init();
    Code:
       0: new           #59 // class gregtech/common/blocks/GTBlockOre
       4: iconst_2
       7: anewarray     #50 // class gregtech/api/enums/StoneType
      11: iconst_0
      12: getstatic     #63 // Field gregtech/api/enums/StoneType.Stone:Lgregtech/api/enums/StoneType;
      17: iconst_1
      18: getstatic     #66 // Field gregtech/api/enums/StoneType.Netherrack:Lgregtech/api/enums/StoneType;
      23: iconst_3
      24: getstatic     #82 // Field gregtech/api/enums/StoneType.BlackGranite:Lgregtech/api/enums/StoneType;
      30: invokespecial #107 // Method gregtech/common/blocks/GTBlockOre."<init>":(I[Lgregtech/api/enums/StoneType;)V
      40: new           #59 // class gregtech/common/blocks/GTBlockOre
      44: bipush        7
      47: anewarray     #50 // class gregtech/api/enums/StoneType
      51: iconst_1
      52: getstatic     #191 // Field gregtech/api/enums/StoneType.PackedIce:Lgregtech/api/enums/StoneType;
      55: invokespecial #107 // Method gregtech/common/blocks/GTBlockOre."<init>":(I[Lgregtech/api/enums/StoneType;)V
  public void other();
}
"""

SAMPLE_ORE_MIXES = """
public final class gregtech.api.enums.OreMixes {
  static {};
    Code:
       0: new           #2 // class gregtech/api/enums/OreMixes
       4: ldc_w         #1 // String Copper
      15: ldc_w         #2 // String ore.mix.copper
      18: invokevirtual #3 // Method gregtech/common/OreMixBuilder.name:(Ljava/lang/String;)Lgregtech/common/OreMixBuilder;
      21: iconst_5
      23: bipush        60
      25: invokevirtual #4 // Method gregtech/common/OreMixBuilder.heightRange:(II)Lgregtech/common/OreMixBuilder;
      28: bipush        80
      30: invokevirtual #5 // Method gregtech/common/OreMixBuilder.weight:(I)Lgregtech/common/OreMixBuilder;
      33: iconst_4
      34: invokevirtual #6 // Method gregtech/common/OreMixBuilder.density:(I)Lgregtech/common/OreMixBuilder;
      37: bipush        24
      39: invokevirtual #7 // Method gregtech/common/OreMixBuilder.size:(I)Lgregtech/common/OreMixBuilder;
      44: anewarray     #10 // class galacticgreg/api/enums/DimensionDef
      49: getstatic     #11 // Field galacticgreg/api/enums/DimensionDef.Overworld:Lgalacticgreg/api/enums/DimensionDef;
      55: getstatic     #12 // Field galacticgreg/api/enums/DimensionDef.EndAsteroids:Lgalacticgreg/api/enums/DimensionDef;
      60: invokevirtual #13 // Method gregtech/common/OreMixBuilder.enableInDim:([Lgalacticgreg/api/enums/DimensionDef;)Lgregtech/common/OreMixBuilder;
      65: getstatic     #14 // Field gregtech/api/enums/Materials.Chalcopyrite:Lgregtech/api/enums/Materials;
      68: invokevirtual #15 // Method gregtech/common/OreMixBuilder.primary:(Lgregtech/api/interfaces/IOreMaterial;)Lgregtech/common/OreMixBuilder;
      71: getstatic     #16 // Field gregtech/api/enums/Materials.Iron:Lgregtech/api/enums/Materials;
      74: invokevirtual #17 // Method gregtech/common/OreMixBuilder.secondary:(Lgregtech/api/interfaces/IOreMaterial;)Lgregtech/common/OreMixBuilder;
      77: getstatic     #18 // Field gregtech/api/enums/Materials.Pyrite:Lgregtech/api/enums/Materials;
      80: invokevirtual #19 // Method gregtech/common/OreMixBuilder.inBetween:(Lgregtech/api/interfaces/IOreMaterial;)Lgregtech/common/OreMixBuilder;
      83: getstatic     #20 // Field gregtech/api/enums/Materials.Copper:Lgregtech/api/enums/Materials;
      86: invokevirtual #21 // Method gregtech/common/OreMixBuilder.sporadic:(Lgregtech/api/interfaces/IOreMaterial;)Lgregtech/common/OreMixBuilder;
      90: putstatic     #22 // Field Copper:Lgregtech/api/enums/OreMixes;

     100: new           #2 // class gregtech/api/enums/OreMixes
     104: ldc_w         #23 // String Coal
     115: ldc_w         #24 // String ore.mix.coal
     118: invokevirtual #3 // Method gregtech/common/OreMixBuilder.name:(Ljava/lang/String;)Lgregtech/common/OreMixBuilder;
     121: bipush        30
     123: bipush        80
     125: invokevirtual #4 // Method gregtech/common/OreMixBuilder.heightRange:(II)Lgregtech/common/OreMixBuilder;
     128: anewarray     #10 // class galacticgreg/api/enums/DimensionDef
     130: getstatic     #11 // Field galacticgreg/api/enums/DimensionDef.Overworld:Lgalacticgreg/api/enums/DimensionDef;
     132: getstatic     #25 // Field galacticgreg/api/enums/DimensionDef.TwilightForest:Lgalacticgreg/api/enums/DimensionDef;
     135: invokevirtual #13 // Method gregtech/common/OreMixBuilder.enableInDim:([Lgalacticgreg/api/enums/DimensionDef;)Lgregtech/common/OreMixBuilder;
     138: getstatic     #25 // Field galacticgreg/api/enums/DimensionDef.TwilightForest:Lgalacticgreg/api/enums/DimensionDef;
     140: bipush        15
     142: bipush        40
     145: invokevirtual #26 // Method gregtech/common/OreMixBuilder.heightRangeOverride:(Lgalacticgreg/api/enums/DimensionDef;II)Lgregtech/common/OreMixBuilder;
     150: getstatic     #27 // Field gregtech/api/enums/Materials.Coal:Lgregtech/api/enums/Materials;
     152: invokevirtual #15 // Method gregtech/common/OreMixBuilder.primary:(Lgregtech/api/interfaces/IOreMaterial;)Lgregtech/common/OreMixBuilder;
     160: putstatic     #28 // Field Coal:Lgregtech/api/enums/OreMixes;
}
"""


class BuildOreVeinCatalogTests(unittest.TestCase):
    def test_possible_y_range_matches_worldgen_gt_ore_layer(self):
        # Copper: config 5..60 -> base 5..54, 9 layers b-1..b+7 -> possible 4..61
        r = compute_possible_y_range(5, 60)
        self.assertEqual(r["config_min_y"], 5)
        self.assertEqual(r["config_max_y"], 60)
        self.assertEqual(r["base_min_y"], 5)
        self.assertEqual(r["base_max_y"], 54)
        self.assertEqual(r["possible_min_y"], 4)
        self.assertEqual(r["possible_max_y"], 61)

        # Narrow range enforces maxY >= minY + 9
        narrow = compute_possible_y_range(10, 12)
        self.assertEqual(narrow["config_max_y"], 19)
        self.assertEqual(narrow["base_max_y"], 13)
        self.assertEqual(narrow["possible_max_y"], 20)

    def test_catalog_extraction_veins_overrides_materials_and_ore_blocks(self):
        cat = build_catalog_from_javap(
            ore_mixes_javap=SAMPLE_ORE_MIXES,
            dim_defs_javap=SAMPLE_DIM_DEFS,
            materials_id_javap=SAMPLE_MAT_ID_MAP,
            materials_init_javap=SAMPLE_MAT_INIT,
            ore_adapter_javap=SAMPLE_ORE_ADAPTER,
            vein_zh={"ore.mix.copper": "铜", "ore.mix.coal": "煤"},
            mat_zh={"iron": "铁", "copper": "铜", "chalcopyrite": "黄铜矿", "pyrite": "黄铁矿", "coal": "煤"},
            gt_cfg={"maxHarvestLevel": 7, "enableBlackGraniteOres": False},
        )
        veins = {v["key"]: v for v in cat["veins"]}
        self.assertIn("ore.mix.copper", veins)
        self.assertIn("ore.mix.coal", veins)

        copper = veins["ore.mix.copper"]
        self.assertEqual(copper["default_height"]["possible_min_y"], 4)
        self.assertEqual(copper["default_height"]["possible_max_y"], 61)
        self.assertEqual(copper["components"]["primary"]["material_key"], "Chalcopyrite")
        self.assertEqual(copper["components"]["secondary"]["material_key"], "Iron")
        self.assertEqual(copper["components"]["between"]["material_key"], "Pyrite")
        self.assertEqual(copper["components"]["sporadic"]["material_key"], "Copper")

        # EndAsteroid does not follow regular planet default height
        dims = {d["dimension_name"]: d for d in copper["dimensions"]}
        self.assertEqual(dims["Overworld"]["dimension_id"], 0)
        self.assertTrue(dims["Overworld"]["follows_default_height"])
        self.assertFalse(dims["EndAsteroid"]["follows_default_height"])

        # Coal Twilight Forest override 15..40
        coal = veins["ore.mix.coal"]
        self.assertEqual(coal["default_height"]["config_min_y"], 30)
        self.assertEqual(coal["default_height"]["config_max_y"], 80)
        tf = coal["dimension_height_overrides"]["Twilight Forest"]
        self.assertEqual(tf["dimension_id"], 7)
        self.assertEqual(tf["config_min_y"], 15)
        self.assertEqual(tf["config_max_y"], 40)
        self.assertEqual(tf["possible_min_y"], 14)
        self.assertEqual(tf["possible_max_y"], 41)

        # Materials harvest levels
        self.assertEqual(cat["materials"]["Iron"]["ore_harvest_level"], 2)
        self.assertEqual(cat["materials"]["Iron"]["small_ore_harvest_level"], 1)
        self.assertEqual(cat["materials"]["Copper"]["ore_harvest_level"], 1)
        self.assertEqual(cat["materials"]["Copper"]["small_ore_harvest_level"], 0)

        # GTOreAdapter blockores2 & blockores7 with ice and disabled BlackGranite
        b2 = cat["ore_blocks"]["gregtech:gt.blockores2"]["stone_types"]
        self.assertEqual(b2[0]["stone_type"], "Stone")
        self.assertTrue(b2[0]["enabled"])
        self.assertEqual(b2[3]["stone_type"], "BlackGranite")
        self.assertFalse(b2[3]["enabled"])
        b7 = cat["ore_blocks"]["gregtech:gt.blockores7"]["stone_types"]
        self.assertTrue(b7[1]["is_ice"])


if __name__ == "__main__":
    unittest.main()
