using System;
using System.Collections.Concurrent;
using System.IO;
using System.Numerics;
using System.Text.Json;

using ACE.DatLoader;
using ACE.DatLoader.FileTypes;

namespace ACE.Server.Vehicles
{
    public sealed class LandblockGrid
    {
        public float[] Heights;
        public ushort[] Terrain;
    }

    /// <summary>
    /// Retail terrain height straight from the cell DAT — the vehicle flight model's `ground(x, y)`
    /// and ground model's `Sample(x, y, z)`.
    /// </summary>
    public static class VehicleTerrain
    {
        const float LbM = 192.0f;
        const float VertM = 24.0f;
        public const float EdgeHalfWidthM = 4.3f;
        public const float DiagHalfWidthM = 4.9f;
        public const float CornerRadiusM = 3.6f;
        const float Sqrt1_2 = 0.7071067811865475244f;

        static readonly ConcurrentDictionary<uint, LandblockGrid> grids = new ConcurrentDictionary<uint, LandblockGrid>();
        static float[] landHeightTable;
        static readonly object dericostLock = new object();
        static bool dericostAttempted;
        static byte[] dericostHeights;
        static byte[] dericostTypes;
        static float[] dericostHeightTable;
        const int DericostVerts = 255 * 8 + 1; // 2041

        public static int CachedLandblocks => grids.Count;

        static string FindDericostDir()
        {
            var candidates = new[]
            {
                System.Environment.GetEnvironmentVariable("HB_DERICOST_DIR"),
                System.Environment.GetEnvironmentVariable("HOLTBURGER_DIST") is string hd && !string.IsNullOrEmpty(hd) ? Path.Combine(hd, "dericost") : null,
                "/workspace/wb/hb-serve/dist/current/dericost",
            };
            foreach (var c in candidates)
            {
                if (!string.IsNullOrEmpty(c) && File.Exists(Path.Combine(c, "dericost_height.u8")))
                    return c;
            }
            var dir = AppContext.BaseDirectory;
            for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
            {
                var p1 = Path.Combine(dir, "external", "holtburger", "dist", "dericost");
                if (File.Exists(Path.Combine(p1, "dericost_height.u8"))) return p1;
                var p2 = Path.Combine(dir, "hb-serve", "dist", "current", "dericost");
                if (File.Exists(Path.Combine(p2, "dericost_height.u8"))) return p2;
                dir = Directory.GetParent(dir)?.FullName;
            }
            return null;
        }

        static void EnsureDericostLoaded()
        {
            if (dericostAttempted) return;
            lock (dericostLock)
            {
                if (dericostAttempted) return;
                dericostAttempted = true;
                try
                {
                    var dir = FindDericostDir();
                    if (dir == null) return;
                    var hPath = Path.Combine(dir, "dericost_height.u8");
                    var hBytes = File.ReadAllBytes(hPath);
                    if (hBytes.Length != DericostVerts * DericostVerts) return;

                    byte[] tBytes = null;
                    var tPath = Path.Combine(dir, "dericost_types.u8");
                    if (File.Exists(tPath))
                    {
                        var tb = File.ReadAllBytes(tPath);
                        if (tb.Length == DericostVerts * DericostVerts)
                            tBytes = tb;
                    }

                    float[] table = null;
                    var mPath = Path.Combine(dir, "dericost_meta.json");
                    if (File.Exists(mPath))
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllBytes(mPath));
                        if (doc.RootElement.TryGetProperty("landHeightTable", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        {
                            table = new float[256];
                            int idx = 0;
                            foreach (var el in arr.EnumerateArray())
                            {
                                if (idx < 256 && el.TryGetSingle(out var fv))
                                    table[idx++] = fv;
                            }
                        }
                    }

                    dericostHeights = hBytes;
                    dericostTypes = tBytes;
                    dericostHeightTable = table;
                }
                catch (Exception)
                {
                    dericostHeights = null;
                    dericostTypes = null;
                }
            }
        }

        public static void SetDericostGridsForTesting(byte[] heightU8, byte[] typesU8 = null, float[] heightTable = null)
        {
            lock (dericostLock)
            {
                dericostAttempted = true;
                dericostHeights = heightU8;
                dericostTypes = typesU8;
                dericostHeightTable = heightTable;
                grids.Clear();
            }
        }

        public static void ClearCache()
        {
            grids.Clear();
        }

        public static bool TryGetDericostCellLandblock(int lbX, int lbY, out CellLandblock cellLandblock)
        {
            cellLandblock = null;
            if (lbX < 0 || lbX >= 255 || lbY < 0 || lbY >= 255)
                return false;
            EnsureDericostLoaded();
            var hBytes = dericostHeights;
            if (hBytes == null || hBytes.Length != DericostVerts * DericostVerts)
                return false;
            var tBytes = dericostTypes;

            var cl = new CellLandblock();
            using (var ms = new MemoryStream(256))
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write(((uint)lbX << 24) | ((uint)lbY << 16) | 0xFFFFu);
                bw.Write(0u); // HasObjects = false
                for (var col = 0; col <= 8; col++)
                {
                    var cx = lbX * 8 + col;
                    for (var row = 0; row <= 8; row++)
                    {
                        var cy = lbY * 8 + row;
                        var gIdx = cy * DericostVerts + cx;
                        ushort tVal = 0;
                        if (tBytes != null && tBytes.Length == DericostVerts * DericostVerts)
                        {
                            var t = tBytes[gIdx];
                            var code = t & 0x1F;
                            var road = (t >> 5) & 0x03;
                            tVal = (ushort)((code << 2) | road);
                        }
                        bw.Write(tVal);
                    }
                }
                for (var col = 0; col <= 8; col++)
                {
                    var cx = lbX * 8 + col;
                    for (var row = 0; row <= 8; row++)
                    {
                        var cy = lbY * 8 + row;
                        bw.Write(hBytes[cy * DericostVerts + cx]);
                    }
                }
                bw.Write((byte)0); // 4-byte align
                ms.Position = 0;
                using var br = new BinaryReader(ms);
                cl.Unpack(br);
            }
            cellLandblock = cl;
            return true;
        }

        public static readonly byte[] TerrainTypeToSurfaceFamily = new byte[32]
        {
            8,  // 0 BarrenRock -> Rock
            2,  // 1 Grassland -> Grass
            4,  // 2 Ice -> SnowIce
            2,  // 3 LushGrass -> Grass
            6,  // 4 MarshSparseSwamp -> Swamp
            1,  // 5 MudRichDirt -> Dirt
            9,  // 6 ObsidianPlain -> Obsidian
            1,  // 7 PackedDirt -> Dirt
            1,  // 8 PatchyDirt -> Dirt
            2,  // 9 PatchyGrassland -> Grass
            5,  // 10 sand-yellow -> Sand
            5,  // 11 sand-grey -> Sand
            5,  // 12 sand-rockStrewn -> Sand
            8,  // 13 SedimentaryRock -> Rock
            8,  // 14 SemiBarrenRock -> Rock
            4,  // 15 Snow -> SnowIce
            7,  // 16 WaterRunning -> ShallowFord
            7,  // 17 WaterStandingFresh -> ShallowFord
            7,  // 18 WaterShallowSea -> ShallowFord
            7,  // 19 WaterShallowStillSea -> ShallowFord
            7,  // 20 WaterDeepSea -> ShallowFord
            3,  // 21 forestfloor -> Forest
            7,  // 22 FauxWaterRunning -> ShallowFord
            6,  // 23 SeaSlime -> Swamp
            1,  // 24 Argila -> Dirt
            10, // 25 Volcano1 -> AshVolcano
            10, // 26 Volcano2 -> AshVolcano
            4,  // 27 BlueIce -> SnowIce
            2,  // 28 Moss -> Grass
            2,  // 29 DarkMoss -> Grass
            8,  // 30 olthoi -> Rock
            1,  // 31 DesolateLands -> Dirt
        };

        static float[] HeightTable(uint continent = 0)
        {
            if (continent == 1 && dericostHeightTable != null)
                return dericostHeightTable;
            if (landHeightTable == null && DatManager.PortalDat?.RegionDesc?.LandDefs?.LandHeightTable != null)
                landHeightTable = DatManager.PortalDat.RegionDesc.LandDefs.LandHeightTable.ToArray();
            return landHeightTable ?? dericostHeightTable;
        }

        public static LandblockGrid GetGrid(int lbX, int lbY) => GetGrid(lbX, lbY, 0);

        public static LandblockGrid GetGrid(int lbX, int lbY, uint continent)
        {
            var key = ((uint)lbX << 24) | ((uint)lbY << 16) | ((continent & 1u) << 15);
            if (grids.TryGetValue(key, out var g))
                return g;
            LandblockGrid grid = null;
            try
            {
                if (continent == 1)
                {
                    if (TryGetDericostCellLandblock(lbX, lbY, out var deriCl))
                    {
                        var table = HeightTable(1);
                        if (table != null)
                        {
                            var heights = new float[81];
                            var terrain = new ushort[81];
                            for (var i = 0; i < 81; i++)
                            {
                                heights[i] = table[deriCl.Height[i]];
                                terrain[i] = deriCl.Terrain[i];
                            }
                            grid = new LandblockGrid { Heights = heights, Terrain = terrain };
                        }
                    }
                    grids[key] = grid;
                    return grid;
                }

                var cl = DatManager.CellDat.ReadFromDat<CellLandblock>(key | 0xFFFF);
                if (cl?.Height != null && cl.Height.Count >= 81)
                {
                    var table = HeightTable(0);
                    var heights = new float[81];
                    for (var i = 0; i < 81; i++)
                        heights[i] = table[cl.Height[i]];

                    ushort[] terrain = null;
                    if (cl.Terrain != null && cl.Terrain.Count >= 81)
                    {
                        terrain = new ushort[81];
                        for (var i = 0; i < 81; i++)
                            terrain[i] = cl.Terrain[i];
                    }
                    grid = new LandblockGrid { Heights = heights, Terrain = terrain };
                }
            }
            catch (Exception)
            {
                grid = null;
            }
            grids[key] = grid;
            return grid;
        }

        /// <summary>9×9 vertex heights, index vx * 9 + vy (CellLandblock layout). Null if the landblock has no record.</summary>
        public static float[] Grid(int lbX, int lbY) => GetGrid(lbX, lbY)?.Heights;

        /// <summary>Terrain height at world (x, y) in AC metres, or NaN outside the map / without terrain data.</summary>
        public static float HeightAt(float worldX, float worldY)
        {
            if (!float.IsFinite(worldX) || !float.IsFinite(worldY))
                return float.NaN;
            uint continent = 0;
            var localWorldY = worldY;
            if (worldY >= (float)Vehicle.DericostYOffset)
            {
                continent = 1;
                localWorldY = worldY - (float)Vehicle.DericostYOffset;
            }
            var lbX = (int)MathF.Floor(worldX / LbM);
            var lbY = (int)MathF.Floor(localWorldY / LbM);
            if (lbX < 0 || lbX >= 256 || lbY < 0 || lbY >= 256)
                return float.NaN;
            var lbg = GetGrid(lbX, lbY, continent);
            if (lbg?.Heights == null)
                return float.NaN;

            var localX = worldX - (float)lbX * LbM;
            var localY = localWorldY - (float)lbY * LbM;
            var cellX = Math.Clamp(localX / VertM, 0.0f, 8.0f);
            var cellY = Math.Clamp(localY / VertM, 0.0f, 8.0f);
            var cx0 = (int)MathF.Floor(cellX);
            var cy0 = (int)MathF.Floor(cellY);
            var cx1 = Math.Min(cx0 + 1, 8);
            var cy1 = Math.Min(cy0 + 1, 8);
            var fx = cellX - (float)cx0;
            var fy = cellY - (float)cy0;
            var z00 = lbg.Heights[cx0 * 9 + cy0];
            var z10 = lbg.Heights[cx1 * 9 + cy0];
            var z01 = lbg.Heights[cx0 * 9 + cy1];
            var z11 = lbg.Heights[cx1 * 9 + cy1];
            var gx = (uint)lbX * 8u + (uint)cx0;
            var gy = (uint)lbY * 8u + (uint)cy0;
            return TriangleHeightInCell(z00, z10, z01, z11, fx, fy, CellSwToNeCut(gx, gy));
        }

        /// <summary>Retail per-cell split (acclient; holtburger-dat terrain_subdiv::cell_swto_ne_cut). 32-bit wrapping.</summary>
        public static bool CellSwToNeCut(uint gx, uint gy)
        {
            unchecked
            {
                var inner = 214614067u * gx + 1813693831u;
                var v8 = gy * inner - 1109124029u * gx - 1369149221u;
                return (double)v8 * 2.3283064e-10 >= 0.5;
            }
        }

        /// <summary>holtburger-dat terrain_subdiv::triangle_height_in_cell, same expression order (f32).</summary>
        public static float TriangleHeightInCell(float z00, float z10, float z01, float z11, float fx, float fy, bool swNeCut)
        {
            if (swNeCut)
            {
                if (fx >= fy)
                    return z00 + (z10 - z00) * fx + (z11 - z10) * fy;
                return z00 + (z11 - z01) * fx + (z01 - z00) * fy;
            }
            if (fx + fy <= 1.0f)
                return z00 + (z10 - z00) * fx + (z01 - z00) * fy;
            return z11 + (z01 - z11) * (1.0f - fx) + (z10 - z11) * (1.0f - fy);
        }

        public static (float nx, float ny, float nz) TriangleNormalInCell(float z00, float z10, float z01, float z11, float fx, float fy, bool swNeCut)
        {
            float gx, gy;
            if (swNeCut)
            {
                if (fx >= fy) { gx = z10 - z00; gy = z11 - z10; }
                else { gx = z11 - z01; gy = z01 - z00; }
            }
            else if (fx + fy <= 1.0f)
            {
                gx = z10 - z00; gy = z01 - z00;
            }
            else
            {
                gx = z11 - z01; gy = z11 - z10;
            }

            var dzdx = gx / VertM;
            var dzdy = gy / VertM;
            var nx = -dzdx;
            var ny = -dzdy;
            var nz = 1.0f;
            var len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
            if (!float.IsFinite(len) || len <= 1e-20f)
                return (0f, 0f, 1f);
            return (nx / len, ny / len, nz / len);
        }

        public static float RoadEdgeDistanceInCell(int r00, int r10, int r01, int r11, float fx, float fy)
        {
            var sw = r00 != 0 ? 1 : 0;
            var se = r10 != 0 ? 1 : 0;
            var nw = r01 != 0 ? 1 : 0;
            var ne = r11 != 0 ? 1 : 0;
            var n = sw + se + nw + ne;
            if (n == 0) return float.PositiveInfinity;
            if (n == 4) return -VertM;

            var px = fx * VertM;
            var py = fy * VertM;
            var qx = VertM - px;
            var qy = VertM - py;
            var edge = EdgeHalfWidthM;

            if (n == 3)
            {
                if (sw == 0) return MathF.Min(qx, qy) - edge;
                if (se == 0) return MathF.Min(px, qy) - edge;
                if (nw == 0) return MathF.Min(qx, py) - edge;
                return MathF.Min(px, py) - edge;
            }
            if (n == 2)
            {
                if (sw != 0 && se != 0) return py - edge;
                if (nw != 0 && ne != 0) return qy - edge;
                if (sw != 0 && nw != 0) return px - edge;
                if (se != 0 && ne != 0) return qx - edge;

                var d = (sw != 0 && ne != 0)
                    ? MathF.Abs(px - py) * Sqrt1_2
                    : MathF.Abs(px + py - VertM) * Sqrt1_2;
                return d - DiagHalfWidthM;
            }

            float cd;
            if (sw != 0) cd = MathF.Sqrt(px * px + py * py);
            else if (se != 0) cd = MathF.Sqrt(qx * qx + py * py);
            else if (nw != 0) cd = MathF.Sqrt(px * px + qy * qy);
            else cd = MathF.Sqrt(qx * qx + qy * qy);
            return cd - CornerRadiusM;
        }

        public static TerrainSample Sample(double worldX, double worldY, double worldZ, double heading, double speed)
        {
            var wx = (float)worldX;
            var wy = (float)worldY;
            if (!float.IsFinite(wx) || !float.IsFinite(wy))
                return default;

            uint continent = 0;
            var localWy = wy;
            if (wy >= (float)Vehicle.DericostYOffset)
            {
                continent = 1;
                localWy = wy - (float)Vehicle.DericostYOffset;
            }
            var lbX = (int)MathF.Floor(wx / LbM);
            var lbY = (int)MathF.Floor(localWy / LbM);
            if (lbX < 0 || lbX >= 256 || lbY < 0 || lbY >= 256)
                return default;

            var lbg = GetGrid(lbX, lbY, continent);
            if (lbg?.Heights == null)
                return default;

            var localX = wx - (float)lbX * LbM;
            var localY = localWy - (float)lbY * LbM;
            var cellX = Math.Clamp(localX / VertM, 0.0f, 8.0f);
            var cellY = Math.Clamp(localY / VertM, 0.0f, 8.0f);
            var cx0 = (int)MathF.Floor(cellX);
            var cy0 = (int)MathF.Floor(cellY);
            var cx1 = Math.Min(cx0 + 1, 8);
            var cy1 = Math.Min(cy0 + 1, 8);
            var fx = cellX - (float)cx0;
            var fy = cellY - (float)cy0;
            var z00 = lbg.Heights[cx0 * 9 + cy0];
            var z10 = lbg.Heights[cx1 * 9 + cy0];
            var z01 = lbg.Heights[cx0 * 9 + cy1];
            var z11 = lbg.Heights[cx1 * 9 + cy1];
            var gx = (uint)lbX * 8u + (uint)cx0;
            var gy = (uint)lbY * 8u + (uint)cy0;
            var swNeCut = CellSwToNeCut(gx, gy);

            var h = TriangleHeightInCell(z00, z10, z01, z11, fx, fy, swNeCut);
            var (nx, ny, nz) = TriangleNormalInCell(z00, z10, z01, z11, fx, fy, swNeCut);

            int r00 = 0, r10 = 0, r01 = 0, r11 = 0;
            int nearTerrainCode = 1;
            if (lbg.Terrain != null && lbg.Terrain.Length >= 81)
            {
                var t00 = lbg.Terrain[cx0 * 9 + cy0];
                var t10 = lbg.Terrain[cx1 * 9 + cy0];
                var t01 = lbg.Terrain[cx0 * 9 + cy1];
                var t11 = lbg.Terrain[cx1 * 9 + cy1];
                r00 = t00 & 0x03;
                r10 = t10 & 0x03;
                r01 = t01 & 0x03;
                r11 = t11 & 0x03;

                var nearCx = fx < 0.5f ? cx0 : cx1;
                var nearCy = fy < 0.5f ? cy0 : cy1;
                var nearT = lbg.Terrain[nearCx * 9 + nearCy];
                nearTerrainCode = (nearT >> 2) & 0x1F;
            }

            var roadEdgeM = RoadEdgeDistanceInCell(r00, r10, r01, r11, fx, fy);
            var onRoad = roadEdgeM <= 0.0f;

            SurfaceFamily surf;
            if (onRoad)
            {
                surf = GroundModel.Surfaces[0]; // Road
            }
            else
            {
                var sfId = TerrainTypeToSurfaceFamily[Math.Clamp(nearTerrainCode, 0, 31)];
                surf = GroundModel.Surfaces[sfId];
            }

            var isWaterCode = nearTerrainCode >= 16 && nearTerrainCode <= 20 || nearTerrainCode == 22;
            double waterDepth = 0.0;
            if (h < 0.0f)
            {
                waterDepth = -h;
            }
            else if (isWaterCode)
            {
                waterDepth = 0.5;
            }

            if (waterDepth > 0.0 && !onRoad)
            {
                surf = GroundModel.Surfaces[7]; // ShallowFord
            }

            var bridge = VehicleColliderCache.GetBridgeSupport(wx, wy, (float)worldZ);
            bool isBridge = false;
            double finalZ = h;
            double finalNx = nx, finalNy = ny, finalNz = nz;

            if (bridge.Found)
            {
                isBridge = true;
                finalZ = bridge.DeckZ;
                finalNx = bridge.Nx;
                finalNy = bridge.Ny;
                finalNz = bridge.Nz;
                waterDepth = 0.0;
            }

            var obs = VehicleColliderCache.GetTreeObstacle(worldX, worldY, speed, heading);

            return new TerrainSample
            {
                Z = finalZ,
                Nx = finalNx,
                Ny = finalNy,
                Nz = finalNz,
                Surface = surf,
                WaterDepth = waterDepth,
                IsBridge = isBridge,
                HasObstacle = obs.Collided,
                ObstacleNx = obs.Nx,
                ObstacleNy = obs.Ny,
                ObstacleNudgeSign = 0.0,
            };
        }

        public static TerrainSample Sample(double worldX, double worldY, double worldZ = 0.0) =>
            Sample(worldX, worldY, worldZ, 0.0, 0.0);

        /// <summary>The flight model's ground function: double in, double out (NaN = unknown).</summary>
        public static double Ground(double x, double y) => HeightAt((float)x, (float)y);

        /// <summary>
        /// Returns the 5-bit AC terrain type code (0..31; 20=deep water, 18/19=shallow water/river)
        /// at global (worldX, worldY), or -1 if terrain grid data is unavailable.
        /// </summary>
        public static int GetTerrainCodeAt(double worldX, double worldY)
        {
            var wx = (float)worldX;
            var wy = (float)worldY;
            if (!float.IsFinite(wx) || !float.IsFinite(wy))
                return -1;

            uint continent = 0;
            var localWy = wy;
            if (wy >= (float)Vehicle.DericostYOffset)
            {
                continent = 1;
                localWy = wy - (float)Vehicle.DericostYOffset;
            }

            var lbX = (int)MathF.Floor(wx / LbM);
            var lbY = (int)MathF.Floor(localWy / LbM);
            if (lbX < 0 || lbX >= 256 || lbY < 0 || lbY >= 256)
                return -1;

            var lbg = GetGrid(lbX, lbY, continent);
            if (lbg?.Terrain == null || lbg.Terrain.Length < 81)
                return -1;

            var localX = wx - (float)lbX * LbM;
            var localY = localWy - (float)lbY * LbM;
            var cellX = Math.Clamp(localX / VertM, 0.0f, 8.0f);
            var cellY = Math.Clamp(localY / VertM, 0.0f, 8.0f);
            var cx0 = (int)MathF.Floor(cellX);
            var cy0 = (int)MathF.Floor(cellY);
            var cx1 = Math.Min(cx0 + 1, 8);
            var cy1 = Math.Min(cy0 + 1, 8);
            var fx = cellX - (float)cx0;
            var fy = cellY - (float)cy0;
            var nearCx = fx < 0.5f ? cx0 : cx1;
            var nearCy = fy < 0.5f ? cy0 : cy1;
            var nearT = lbg.Terrain[nearCx * 9 + nearCy];
            return (nearT >> 2) & 0x1F;
        }

        public const float EarthRadiusM = 6371000.0f;
        public const float DefaultRadarMastHeightM = 3.1f;
        public const float DefaultTargetBeaconHeightM = 1.2f;
        public const float DefaultRaymarchStepM = 250.0f;

        /// <summary>
        /// Earth curvature sagitta drop along a chord of length D at distance s:
        /// z = s * (D - s) / (2 * R) where R = 6,371,000 meters.
        /// </summary>
        public static float ComputeEarthSagittaDrop(float s, float d, float earthRadius = EarthRadiusM)
        {
            if (d <= 0.0f || s <= 0.0f || s >= d)
                return 0.0f;
            return (s * (d - s)) / (2.0f * earthRadius);
        }

        /// <summary>
        /// 3D terrain heightmap raymarching along chord from radar to aircraft accounting for
        /// planetary curvature sagitta drop. If terrain elevation > chord elevation - z_drop
        /// at any sample step along the line, line-of-sight is occluded.
        /// </summary>
        public static bool RadarLosClear(
            double rx, double ry, double rz,
            double tx, double ty, double tz,
            float mastHeight = DefaultRadarMastHeightM,
            float targetBeaconHeight = DefaultTargetBeaconHeightM,
            float stepM = DefaultRaymarchStepM,
            Func<float, float, float> terrainLookup = null)
        {
            var dx = tx - rx;
            var dy = ty - ry;
            var d = Math.Sqrt(dx * dx + dy * dy);
            if (d < 1e-4) return true; // Zero-distance target directly overhead

            var z0 = rz + mastHeight;
            var z1 = tz + targetBeaconHeight;

            var steps = (int)Math.Ceiling(d / stepM);
            if (steps <= 1) return true;

            for (var i = 1; i < steps; i++)
            {
                var frac = (double)i / steps;
                var s = frac * d;
                var sx = rx + dx * frac;
                var sy = ry + dy * frac;

                var sagitta = ComputeEarthSagittaDrop((float)s, (float)d);
                var chordZ = z0 + frac * (z1 - z0);
                var rayZ = chordZ - sagitta;

                var terrainZ = terrainLookup != null
                    ? terrainLookup((float)sx, (float)sy)
                    : HeightAt((float)sx, (float)sy);

                if (!float.IsNaN(terrainZ) && terrainZ > rayZ)
                    return false; // Occluded by terrain
            }
            return true;
        }

        public static bool RadarLosClear(
            Vector3 radarPos,
            Vector3 targetPos,
            float mastHeight = DefaultRadarMastHeightM,
            float targetBeaconHeight = DefaultTargetBeaconHeightM,
            float stepM = DefaultRaymarchStepM,
            Func<float, float, float> terrainLookup = null)
        {
            return RadarLosClear(
                radarPos.X, radarPos.Y, radarPos.Z,
                targetPos.X, targetPos.Y, targetPos.Z,
                mastHeight, targetBeaconHeight, stepM, terrainLookup);
        }
    }
}
