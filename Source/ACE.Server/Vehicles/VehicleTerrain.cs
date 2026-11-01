using System;
using System.Collections.Concurrent;

using ACE.DatLoader;
using ACE.DatLoader.FileTypes;

namespace ACE.Server.Vehicles
{
    /// <summary>
    /// Retail terrain height straight from the cell DAT — the vehicle flight model's `ground(x, y)`.
    ///
    /// Mirrors holtburger's `WorldState::terrain_height_at` / `SessionHandle.terrainHeightAt` operation for operation
    /// (f32 throughout, the retail per-cell split diagonal `cell_swto_ne_cut`, the per-cell triangle interpolation),
    /// so the server and the pilot's predictor clamp against the same surface. It never loads a landblock (no world
    /// objects, no DB): only the CellLandblock heightmap record (DatManager caches it) and the region's height table.
    /// </summary>
    public static class VehicleTerrain
    {
        const float LbM = 192.0f;
        const float VertM = 24.0f;

        static readonly ConcurrentDictionary<uint, float[]> grids = new ConcurrentDictionary<uint, float[]>();
        static float[] landHeightTable;

        public static int CachedLandblocks => grids.Count;

        static float[] HeightTable()
        {
            if (landHeightTable == null)
                landHeightTable = DatManager.PortalDat.RegionDesc.LandDefs.LandHeightTable.ToArray();
            return landHeightTable;
        }

        /// <summary>9×9 vertex heights, index vx * 9 + vy (CellLandblock layout). Null if the landblock has no record.</summary>
        public static float[] Grid(int lbX, int lbY)
        {
            var key = ((uint)lbX << 24) | ((uint)lbY << 16);
            if (grids.TryGetValue(key, out var g))
                return g;
            float[] grid = null;
            try
            {
                var cl = DatManager.CellDat.ReadFromDat<CellLandblock>(key | 0xFFFF);
                if (cl?.Height != null && cl.Height.Count >= 81)
                {
                    var table = HeightTable();
                    grid = new float[81];
                    for (var i = 0; i < 81; i++)
                        grid[i] = table[cl.Height[i]];
                }
            }
            catch (Exception)
            {
                grid = null;
            }
            grids[key] = grid;
            return grid;
        }

        /// <summary>Terrain height at world (x, y) in AC metres, or NaN outside the map / without terrain data.</summary>
        public static float HeightAt(float worldX, float worldY)
        {
            if (!float.IsFinite(worldX) || !float.IsFinite(worldY))
                return float.NaN;
            var lbX = (int)MathF.Floor(worldX / LbM);
            var lbY = (int)MathF.Floor(worldY / LbM);
            if (lbX < 0 || lbX >= 256 || lbY < 0 || lbY >= 256)
                return float.NaN;
            var grid = Grid(lbX, lbY);
            if (grid == null)
                return float.NaN;

            var localX = worldX - (float)lbX * LbM;
            var localY = worldY - (float)lbY * LbM;
            var cellX = Math.Clamp(localX / VertM, 0.0f, 8.0f);
            var cellY = Math.Clamp(localY / VertM, 0.0f, 8.0f);
            var cx0 = (int)MathF.Floor(cellX);
            var cy0 = (int)MathF.Floor(cellY);
            var cx1 = Math.Min(cx0 + 1, 8);
            var cy1 = Math.Min(cy0 + 1, 8);
            var fx = cellX - (float)cx0;
            var fy = cellY - (float)cy0;
            var z00 = grid[cx0 * 9 + cy0];
            var z10 = grid[cx1 * 9 + cy0];
            var z01 = grid[cx0 * 9 + cy1];
            var z11 = grid[cx1 * 9 + cy1];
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

        /// <summary>The flight model's ground function: double in, double out (NaN = unknown).</summary>
        public static double Ground(double x, double y) => HeightAt((float)x, (float)y);
    }
}
