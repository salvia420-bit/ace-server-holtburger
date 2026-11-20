using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ACE.Entity;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Physics.Common;
using ACE.Server.Vehicles;

namespace ACE.Server.Tests.Vehicles
{
    [TestClass]
    public class DericostContinentInvariantsTests
    {
        [TestMethod]
        public void LandblockId_ContinentFlag_ExtractsBit15()
        {
            var derethId = new LandblockId(0x12340001);
            Assert.AreEqual((byte)0, derethId.Continent);

            var dericostId = new LandblockId(0x12348001);
            Assert.AreEqual((byte)1, dericostId.Continent);
        }

        [TestMethod]
        public void LandblockId_Indoors_MasksBit15_PreventsFalseIndoorsOnDericost()
        {
            // Dereth outdoor cell 1
            var derethOutdoor = new LandblockId(0x10200001);
            Assert.IsFalse(derethOutdoor.Indoors);

            // Dereth dungeon cell 0x100
            var derethDungeon = new LandblockId(0x10200100);
            Assert.IsTrue(derethDungeon.Indoors);

            // Dericost outdoor cell 1 (Bit 15 is 1, raw low 16 bits = 0x8001)
            var dericostOutdoor = new LandblockId(0x10208001);
            Assert.IsFalse(dericostOutdoor.Indoors, "Dericost outdoor cells must not be classified as indoors");

            // Dericost dungeon cell (Bit 15 is 1, raw low 16 bits = 0x8100)
            var dericostDungeon = new LandblockId(0x10208100);
            Assert.IsTrue(dericostDungeon.Indoors, "Dericost dungeon cells must still be classified as indoors");
        }

        [TestMethod]
        public void LandblockId_Equality_CrossContinentDifferentiation()
        {
            var derethBlock = new LandblockId(0x10200001);
            var dericostBlock = new LandblockId(0x10208001);

            Assert.AreNotEqual(derethBlock, dericostBlock);
            Assert.IsTrue(derethBlock != dericostBlock);
            Assert.IsFalse(derethBlock == dericostBlock);
            Assert.IsFalse(derethBlock.Equals(dericostBlock));

            var dericostSameBlock = new LandblockId(0x10208005);
            Assert.AreEqual(dericostBlock, dericostSameBlock);
            Assert.IsTrue(dericostBlock == dericostSameBlock);
            Assert.AreEqual(dericostBlock.GetHashCode(), dericostSameBlock.GetHashCode());
        }

        [TestMethod]
        public void Position_Distance_AccountsForContinentDelta()
        {
            var pDereth = new ACE.Entity.Position(0x10200001, new System.Numerics.Vector3(50.0f, 50.0f, 10.0f), System.Numerics.Quaternion.Identity);
            var pDericost = new ACE.Entity.Position(0x10208001, new System.Numerics.Vector3(50.0f, 50.0f, 10.0f), System.Numerics.Quaternion.Identity);

            var distSq = pDereth.SquaredDistanceTo(pDericost);
            var expectedDist = 68928.0;
            var expectedDistSq = (float)(expectedDist * expectedDist);

            Assert.AreEqual(expectedDistSq, distSq, 10.0f);
            Assert.AreEqual((float)expectedDist, pDereth.DistanceTo(pDericost), 0.1f);
            Assert.AreEqual((float)expectedDist, pDereth.Distance2D(pDericost), 0.1f);
        }

        [TestMethod]
        public void LandDefs_DericostOutdoorCell_ResolvesLCoordAndPreservesBit15()
        {
            uint dericostCell = 0xA6908025;
            Assert.IsTrue(LandDefs.inbound_valid_cellid(dericostCell), "Dericost outdoor cell must be valid");
            var lcoord = LandDefs.gid_to_lcoord(dericostCell);
            Assert.IsNotNull(lcoord, "Dericost outdoor cell must resolve lcoord without envCheck rejection");
            Assert.AreEqual(0xA6 * 8 + 4, (int)lcoord.Value.X);
            Assert.AreEqual(0x90 * 8 + 4, (int)lcoord.Value.Y);

            uint cell = 0xA6908001;
            var loc = new Vector3(96.0f, 96.0f, 278.0f);
            Assert.IsTrue(LandDefs.AdjustToOutside(ref cell, ref loc));
            Assert.AreEqual(0xA6908025u, cell, "AdjustToOutside must preserve Dericost bit 15");
            var physPos = new ACE.Server.Physics.Common.Position
            {
                ObjCellID = 0xA6908001,
                Frame = new ACE.Server.Physics.Animation.AFrame(loc, Quaternion.Identity),
            };
            Assert.AreEqual(0xA6908025u, physPos.GetCell(0xA6908001));
        }

        [TestMethod]
        public void VehicleTerrain_And_PhysicsLandblock_DericostGridSetsBit15AndHeight()
        {
            const int verts = 255 * 8 + 1;
            var h = new byte[verts * verts];
            var t = new byte[verts * verts];
            var table = new float[256];
            for (int i = 0; i < 256; i++) table[i] = i * 2.0f;

            // Populate Dericost landblock (166, 144) = 0xA690 with height index 139 -> 278.0m
            for (int col = 0; col <= 8; col++)
                for (int row = 0; row <= 8; row++)
                    h[(144 * 8 + row) * verts + (166 * 8 + col)] = 139;

            var prevLandHeight = LandDefs.LandHeightTable;
            var prevEng = ACE.Server.Physics.PhysicsEngine.Instance;
            const uint dericostKey = 0xA690FFFFu;
            bool hadKey = LScape.Landblocks.TryGetValue(dericostKey, out var prevLb);
            try
            {
                ACE.Server.Physics.PhysicsEngine.Instance = null;
                LandDefs.LandHeightTable = new System.Collections.Generic.List<float>(table);
                VehicleTerrain.SetDericostGridsForTesting(h, t, table);

                var grid = VehicleTerrain.GetGrid(166, 144, 1);
                Assert.IsNotNull(grid);
                Assert.AreEqual(278.0f, grid.Heights[0], 0.01f);

                float gz = VehicleTerrain.HeightAt(166 * 192.0f + 96.0f, (float)Vehicle.DericostYOffset + 144 * 192.0f + 96.0f);
                Assert.AreEqual(278.0f, gz, 0.01f);

                Assert.IsTrue(VehicleTerrain.TryGetDericostCellLandblock(166, 144, out var cl));
                var physLb = new ACE.Server.Physics.Common.Landblock(cl, isDericost: true);
                physLb.init_landcell();
                LScape.Landblocks[dericostKey] = physLb;
                Assert.IsTrue(physLb.IsDericost);
                var lc = physLb.get_landcell(0xA6908025);
                Assert.IsNotNull(lc, "PhysicsLandblock.get_landcell must find Dericost cell 0xA6908025");
                Assert.AreEqual(0xA6908025u, lc.ID);
                Assert.AreEqual(278.0f, physLb.GetZ(new Vector3(96.0f, 96.0f, 278.0f)), 0.05f);
            }
            finally
            {
                if (hadKey) LScape.Landblocks[dericostKey] = prevLb;
                else LScape.Landblocks.TryRemove(dericostKey, out _);
                ACE.Server.Physics.PhysicsEngine.Instance = prevEng;
                VehicleTerrain.SetDericostGridsForTesting(null, null, null);
                LandDefs.LandHeightTable = prevLandHeight;
            }
        }

        [TestMethod]
        public void LandDefs_And_GetBlockDist_ExcludeBlockCellSentinelAndIndoorEnvCells()
        {
            uint derethSentinel = 0x1020_FFFFu;
            var loc = new Vector3(50.0f, 50.0f, 10.0f);
            Assert.IsTrue(LandDefs.AdjustToOutside(ref derethSentinel, ref loc));
            Assert.AreEqual(0x1020_0013u, derethSentinel, "0xFFFF BlockCellID sentinel must stay on Dereth (no bit 15)");
            Assert.AreEqual(0, ACE.Server.Physics.PhysicsObj.GetBlockDist(0x1020_FFFFu, 0x1020_0001u));

            uint dericostBorder = 0xA690_8025u;
            var crossLoc = new Vector3(195.0f, 50.0f, 10.0f);
            Assert.IsTrue(LandDefs.AdjustToOutside(ref dericostBorder, ref crossLoc));
            Assert.AreEqual(0xA790_8003u, dericostBorder, "Dericost border transition must preserve bit 15");
            Assert.AreEqual(1000, ACE.Server.Physics.PhysicsObj.GetBlockDist(0xA690_8025u, 0xA690_0025u));

            // High-bit indoor EnvCell (>= 0x100 with bit 15 set) must also stay Dereth.
            uint highEnvCell = 0x1020_8100u;
            var envLoc = new Vector3(50.0f, 50.0f, 10.0f);
            Assert.IsTrue(LandDefs.AdjustToOutside(ref highEnvCell, ref envLoc));
            Assert.AreEqual(0x1020_0013u, highEnvCell, "Indoor EnvCell >= 0x100 must not be treated as Dericost");
            Assert.AreEqual(0, ACE.Server.Physics.PhysicsObj.GetBlockDist(0x1020_8100u, 0x1020_0001u));
        }

        [TestMethod]
        public void LScape_GetLandblock_NonServerFallback_UsesFFFFNot7FFF()
        {
            var prevEng = ACE.Server.Physics.PhysicsEngine.Instance;
            const uint derethKey = 0x1020_FFFFu;
            const uint bad7FffKey = 0x1020_7FFFu;
            bool hadKey = LScape.Landblocks.TryGetValue(derethKey, out var prevLb);
            try
            {
                ACE.Server.Physics.PhysicsEngine.Instance = null;
                var physLb = new ACE.Server.Physics.Common.Landblock();
                LScape.Landblocks[derethKey] = physLb;
                LScape.Landblocks.TryRemove(bad7FffKey, out _);

                var resolved = LScape.get_landblock(0x1020_FFFFu);
                Assert.AreSame(physLb, resolved, "Non-server LScape.get_landblock must preserve 0xXXYY_FFFF without rewriting to 0xXXYY_7FFF");
            }
            finally
            {
                if (hadKey) LScape.Landblocks[derethKey] = prevLb;
                else LScape.Landblocks.TryRemove(derethKey, out _);
                ACE.Server.Physics.PhysicsEngine.Instance = prevEng;
            }
        }

        [TestMethod]
        public void LandCell_AddAllOutsideCellsAndAddCellBlock_IndoorEnvCell8100AndFFFF_UseDerethCells()
        {
            var prevEng = ACE.Server.Physics.PhysicsEngine.Instance;
            uint[] keys = { 0x1020_7FFFu, 0x0F20_7FFFu, 0x0F1F_7FFFu, 0x101F_7FFFu, 0x1020_FFFFu, 0x0F20_FFFFu, 0x0F1F_FFFFu, 0x101F_FFFFu };
            var saved = new System.Collections.Generic.Dictionary<uint, (bool had, ACE.Server.Physics.Common.Landblock lb)>();
            foreach (var k in keys)
            {
                bool had = LScape.Landblocks.TryGetValue(k, out var prevLb);
                saved[k] = (had, prevLb);
            }

            try
            {
                ACE.Server.Physics.PhysicsEngine.Instance = null;
                foreach (var k in keys)
                {
                    var lb = new ACE.Server.Physics.Common.Landblock { SideCellCount = 8 };
                    for (int idx = 0; idx < 64; idx++)
                        lb.LandCells[idx] = new LandCell((k & 0xFFFF_0000u) | (uint)(idx + 1));
                    LScape.Landblocks[k] = lb;
                }

                // 1) add_cell_block with indoor EnvCell 0x1020_8100 and BlockCellID 0x1020_FFFF
                var blockArr = new ACE.Server.Physics.Common.CellArray();
                LandCell.add_cell_block(16 * 8, 32 * 8, 16 * 8 + 1, 32 * 8 + 1, blockArr, 0x1020_8100u);
                Assert.IsTrue(blockArr.Cells.Count > 0);
                foreach (var cellId in blockArr.Cells.Keys)
                {
                    Assert.IsFalse(LandDefs.IsDericostCell(cellId), $"add_cell_block(0x1020_8100) produced Dericost cell {cellId:X8}");
                    Assert.AreEqual(0u, cellId & 0x8000u, $"Expected Dereth cell without bit 15, got {cellId:X8}");
                }

                var sentinelArr = new ACE.Server.Physics.Common.CellArray();
                LandCell.add_cell_block(16 * 8, 32 * 8, 16 * 8 + 1, 32 * 8 + 1, sentinelArr, 0x1020_FFFFu);
                Assert.IsTrue(sentinelArr.Cells.Count > 0);
                foreach (var cellId in sentinelArr.Cells.Keys)
                {
                    Assert.IsFalse(LandDefs.IsDericostCell(cellId), $"add_cell_block(0x1020_FFFF) produced Dericost cell {cellId:X8}");
                    Assert.AreEqual(0u, cellId & 0x8000u, $"Expected Dereth cell without bit 15, got {cellId:X8}");
                }

                // 2) add_all_outside_cells with spheres near (0,0) corner on 0x1020_8100 and 0x1020_FFFF
                foreach (uint srcCell in new[] { 0x1020_8100u, 0x1020_FFFFu })
                {
                    var outsideArr = new ACE.Server.Physics.Common.CellArray();
                    var pos = new ACE.Server.Physics.Common.Position
                    {
                        ObjCellID = srcCell,
                        Frame = new ACE.Server.Physics.Animation.AFrame(new Vector3(1.0f, 1.0f, 10.0f), Quaternion.Identity),
                    };
                    var spheres = new System.Collections.Generic.List<ACE.Server.Physics.Sphere>
                    {
                        new ACE.Server.Physics.Sphere(new Vector3(1.0f, 1.0f, 10.0f), 2.0f)
                    };
                    LandCell.add_all_outside_cells(pos, spheres.Count, spheres, outsideArr);
                    Assert.IsTrue(outsideArr.Cells.Count > 0, $"add_all_outside_cells({srcCell:X8}) must add outside cells");
                    foreach (var cellId in outsideArr.Cells.Keys)
                    {
                        Assert.IsFalse(LandDefs.IsDericostCell(cellId), $"add_all_outside_cells({srcCell:X8}) produced Dericost cell {cellId:X8}");
                        Assert.AreEqual(0u, cellId & 0x8000u, $"Expected Dereth cell without bit 15, got {cellId:X8}");
                    }
                }
            }
            finally
            {
                foreach (var kv in saved)
                {
                    if (kv.Value.had) LScape.Landblocks[kv.Key] = kv.Value.lb;
                    else LScape.Landblocks.TryRemove(kv.Key, out _);
                }
                ACE.Server.Physics.PhysicsEngine.Instance = prevEng;
            }
        }

        [TestMethod]
        public void LandblockId_DirectionalProperties_PreserveDericostContinentBit()
        {
            var dericost = new LandblockId(0x1020_8000u);
            Assert.AreEqual((byte)1, dericost.Continent);

            var neighbors = new[]
            {
                (dericost.East, (byte)0x11, (byte)0x20),
                (dericost.West, (byte)0x0F, (byte)0x20),
                (dericost.North, (byte)0x10, (byte)0x21),
                (dericost.South, (byte)0x10, (byte)0x1F),
                (dericost.NorthEast, (byte)0x11, (byte)0x21),
                (dericost.NorthWest, (byte)0x0F, (byte)0x21),
                (dericost.SouthEast, (byte)0x11, (byte)0x1F),
                (dericost.SouthWest, (byte)0x0F, (byte)0x1F),
            };
            foreach (var (n, ex, ey) in neighbors)
            {
                Assert.AreEqual(ex, n.LandblockX);
                Assert.AreEqual(ey, n.LandblockY);
                Assert.AreEqual((byte)1, n.Continent, $"Neighbor {n} must preserve Dericost Continent == 1");
                Assert.AreNotEqual(0u, n.Raw & 0x8000u, $"Neighbor {n} must preserve bit 15");
            }

            var dereth = new LandblockId(0x1020_0000u);
            Assert.AreEqual((byte)0, dereth.East.Continent);
            Assert.AreEqual(0u, dereth.East.Raw & 0x8000u);
        }

        [TestMethod]
        public void VehicleToGlobal_IsDericostCell_And_LandblockIdContinent_ExcludeIndoorEnvCell8100AndFFFF()
        {
            // Dereth indoor EnvCell 0x10208100 and BlockCellID sentinel 0x1020FFFF must stay on Dereth (no +68928m Y offset)
            var derethOutdoor = new ACE.Entity.Position(0x1020_0001u, new Vector3(10f, 10f, 10f), Quaternion.Identity);
            var derethIndoorHi = new ACE.Entity.Position(0x1020_8100u, new Vector3(10f, 10f, 10f), Quaternion.Identity);
            var derethSentinel = new ACE.Entity.Position(0x1020_FFFFu, new Vector3(10f, 10f, 10f), Quaternion.Identity);
            var dericostOutdoor = new ACE.Entity.Position(0x1020_8001u, new Vector3(10f, 10f, 10f), Quaternion.Identity);

            Assert.IsFalse(VehicleManager.IsDericostCell(0x1020_8100u));
            Assert.IsFalse(VehicleManager.IsDericostCell(0x1020_FFFFu));
            Assert.IsTrue(VehicleManager.IsDericostCell(0x1020_8001u));

            var (_, yOut, _) = Vehicle.ToGlobal(derethOutdoor);
            var (_, yEnv, _) = Vehicle.ToGlobal(derethIndoorHi);
            var (_, yFf, _) = Vehicle.ToGlobal(derethSentinel);
            var (_, yDeri, _) = Vehicle.ToGlobal(dericostOutdoor);

            Assert.AreEqual(yOut, yEnv, 0.001, "Vehicle.ToGlobal(0x10208100) must not add DericostYOffset");
            Assert.AreEqual(yOut, yFf, 0.001, "Vehicle.ToGlobal(0x1020FFFF) must not add DericostYOffset");
            Assert.AreEqual(yOut + Vehicle.DericostYOffset, yDeri, 0.001);

            var lbEnv = new LandblockId(0x1020_8100u);
            var lbFf = new LandblockId(0x1020_FFFFu);
            var lbOut = new LandblockId(0x1020_0001u);
            Assert.AreEqual((byte)0, lbEnv.Continent);
            Assert.AreEqual((byte)0, lbFf.Continent);
            Assert.AreEqual(0x1120_0000u, lbEnv.East.Raw);
            Assert.AreEqual(0x1120_0000u, lbFf.East.Raw);
            Assert.AreEqual(lbOut.GetHashCode(), lbEnv.GetHashCode(), "Equal LandblockIds must produce identical hash codes");
            Assert.AreEqual(lbOut.GetHashCode(), lbFf.GetHashCode(), "Equal LandblockIds must produce identical hash codes");
        }

        [TestMethod]
        public void LandblockManager_UsesLandblockIdContinent_For0xFFFFSentinelAndIndoorEnvCell8100()
        {
            var landblocksField = typeof(LandblockManager).GetField("landblocks", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(landblocksField);
            var grid = (ACE.Server.Entity.Landblock[,,])landblocksField.GetValue(null);
            Assert.IsNotNull(grid);

            var getAdjacentIdMethod = typeof(LandblockManager).GetMethod("GetAdjacentID", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(getAdjacentIdMethod);

            var getAdjacentsMethod = typeof(LandblockManager).GetMethod("GetAdjacents", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(getAdjacentsMethod);

            var prevDereth7200 = grid[0, 0x72, 0x00];
            var prevDericost7200 = grid[1, 0x72, 0x00];
            var prevDereth7300 = grid[0, 0x73, 0x00];
            var prevDericost7300 = grid[1, 0x73, 0x00];

            var dereth7200 = (ACE.Server.Entity.Landblock)RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Entity.Landblock));
            typeof(ACE.Server.Entity.Landblock).GetField("<Id>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(dereth7200, new LandblockId(0x7200_FFFFu));
            typeof(ACE.Server.Entity.Landblock).GetField("isDungeon", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(dereth7200, false);

            var dericost7200 = (ACE.Server.Entity.Landblock)RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Entity.Landblock));
            var eastDereth7300 = (ACE.Server.Entity.Landblock)RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Entity.Landblock));
            var eastDericost7300 = (ACE.Server.Entity.Landblock)RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Entity.Landblock));

            var idSentinel = new LandblockId(0x7200_FFFFu);
            var idIndoor8100 = new LandblockId(0x7200_8100u);
            var idDericost = new LandblockId(0x7200_8001u);

            try
            {
                // 1. Only Dereth [0, 0x72, 0x00] populated
                grid[0, 0x72, 0x00] = dereth7200;
                grid[1, 0x72, 0x00] = null;

                Assert.IsTrue(LandblockManager.IsLoaded(idSentinel), "0x7200FFFF must resolve to Dereth slot [0, 0x72, 0x00]");
                Assert.IsTrue(LandblockManager.IsLoaded(idIndoor8100), "0x72008100 must resolve to Dereth slot [0, 0x72, 0x00]");
                Assert.IsFalse(LandblockManager.IsLoaded(idDericost), "0x72008001 must resolve to Dericost slot [1, 0x72, 0x00]");

                Assert.AreSame(dereth7200, LandblockManager.GetLandblock(idSentinel, false));
                Assert.AreSame(dereth7200, LandblockManager.GetLandblock(idIndoor8100, false));

                // 2. Only Dericost [1, 0x72, 0x00] populated
                grid[0, 0x72, 0x00] = null;
                grid[1, 0x72, 0x00] = dericost7200;

                Assert.IsFalse(LandblockManager.IsLoaded(idSentinel), "0x7200FFFF must not match Dericost slot [1, 0x72, 0x00]");
                Assert.IsFalse(LandblockManager.IsLoaded(idIndoor8100), "0x72008100 must not match Dericost slot [1, 0x72, 0x00]");
                Assert.IsTrue(LandblockManager.IsLoaded(idDericost), "0x72008001 must match Dericost slot [1, 0x72, 0x00]");
                Assert.AreSame(dericost7200, LandblockManager.GetLandblock(idDericost, false));

                // 3. GetAdjacentID must route 0x7200FFFF / 0x72008100 East to Dereth 0x73000000, and 0x72008001 East to Dericost 0x73008000
                var adjSentinel = (LandblockId?)getAdjacentIdMethod.Invoke(null, new object[] { idSentinel, Adjacency.East });
                var adjIndoor8100 = (LandblockId?)getAdjacentIdMethod.Invoke(null, new object[] { idIndoor8100, Adjacency.East });
                var adjDericost = (LandblockId?)getAdjacentIdMethod.Invoke(null, new object[] { idDericost, Adjacency.East });

                Assert.IsTrue(adjSentinel.HasValue);
                Assert.IsTrue(adjIndoor8100.HasValue);
                Assert.IsTrue(adjDericost.HasValue);
                Assert.AreEqual(0x7300_0000u, adjSentinel.Value.Raw, "East neighbor of 0x7200FFFF must be Dereth 0x73000000");
                Assert.AreEqual(0x7300_0000u, adjIndoor8100.Value.Raw, "East neighbor of 0x72008100 must be Dereth 0x73000000");
                Assert.AreEqual(0x7300_8000u, adjDericost.Value.Raw, "East neighbor of 0x72008001 must be Dericost 0x73008000");

                // 4. GetAdjacents for a 0x7200FFFF Landblock must pick Dereth [0, 0x73, 0x00] and not Dericost [1, 0x73, 0x00]
                grid[0, 0x73, 0x00] = eastDereth7300;
                grid[1, 0x73, 0x00] = eastDericost7300;
                var adjacents = (List<ACE.Server.Entity.Landblock>)getAdjacentsMethod.Invoke(null, new object[] { dereth7200 });
                Assert.IsTrue(adjacents.Contains(eastDereth7300), "GetAdjacents for 0x7200FFFF must return Dereth east neighbor");
                Assert.IsFalse(adjacents.Contains(eastDericost7300), "GetAdjacents for 0x7200FFFF must not return Dericost east neighbor");
            }
            finally
            {
                grid[0, 0x72, 0x00] = prevDereth7200;
                grid[1, 0x72, 0x00] = prevDericost7200;
                grid[0, 0x73, 0x00] = prevDereth7300;
                grid[1, 0x73, 0x00] = prevDericost7300;
            }
        }
    }
}
