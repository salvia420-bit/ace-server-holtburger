using System;
using System.Collections.Generic;
using System.Numerics;
using ACE.DatLoader;
using ACE.DatLoader.FileTypes;
using ACE.Entity;
using ACE.Server.Managers;
using ACE.Server.Physics;
using ACE.Server.Physics.Animation;
using ACE.Server.Physics.BSP;
using ACE.Server.Physics.Common;
using ACE.Server.Physics.Entity;

namespace ACE.Server.Vehicles
{
    public struct BridgeSupport
    {
        public bool Found;
        public double DeckZ;
        public double Nx, Ny, Nz;
    }

    public struct TreeObstacle
    {
        public bool Collided;
        public double Nx, Ny;
        public double NudgeSign;
    }

    /// <summary>
    /// Static collision queries for vehicles: walkable bridge deck queries bypassing deep water halt,
    /// and scenery tree trunk deflection.
    /// </summary>
    public static class VehicleColliderCache
    {
        const float LbM = 192.0f;
        const float FloorZ = 0.66417415f;
        const float DefaultChassisRadius = 0.84f;

        public static Func<float, float, float, BridgeSupport> BridgeSupportOverride;

        public static BridgeSupport GetBridgeSupport(float worldX, float worldY, float worldZ)
        {
            if (BridgeSupportOverride != null)
                return BridgeSupportOverride(worldX, worldY, worldZ);

            if (!float.IsFinite(worldX) || !float.IsFinite(worldY) || !float.IsFinite(worldZ))
                return default;

            // Search current and adjacent landblocks within 100m cutoff
            var minDiff = double.MaxValue;
            BridgeSupport best = default;

            // 1. Dynamic ISO Shipping Containers (Dereth & Dericost)
            foreach (var d in Deployables.DeployableManager.GetAll())
            {
                if (d is Deployables.IsoContainerDeployable c && !c.IsPacked && c.IsActive)
                {
                    var cPos = c.Position;
                    var dx = worldX - cPos.X;
                    var dy = worldY - cPos.Y;
                    if (dx * dx + dy * dy > 225.0f) // 15m radius filter
                        continue;

                    var supp = c.ProbeWalkableSupport(worldX, worldY, worldZ);
                    if (supp.Found)
                    {
                        var diff = Math.Abs(supp.DeckZ - worldZ);
                        if (diff < minDiff)
                        {
                            minDiff = diff;
                            best = supp;
                        }
                    }
                }
            }

            if (DatManager.CellDat != null && !(worldY >= LandblockManager.OceanCorridorYMin && worldY < Vehicle.DericostYOffset))
            {
                var continent = worldY >= (float)Vehicle.DericostYOffset ? 1u : 0u;
                var yOffset = continent == 1u ? (float)Vehicle.DericostYOffset : 0.0f;
                var localWorldY = worldY - yOffset;
                var lbX = (int)MathF.Floor(worldX / LbM);
                var lbY = (int)MathF.Floor(localWorldY / LbM);
                if (lbX >= 0 && lbX < 255 && lbY >= 0 && lbY < 255)
                {
                    var minLbX = Math.Max(0, (int)MathF.Floor((worldX - 100.0f) / LbM));
                    var maxLbX = Math.Min(254, (int)MathF.Floor((worldX + 100.0f) / LbM));
                    var minLbY = Math.Max(0, (int)MathF.Floor((localWorldY - 100.0f) / LbM));
                    var maxLbY = Math.Min(254, (int)MathF.Floor((localWorldY + 100.0f) / LbM));

                    for (var cx = minLbX; cx <= maxLbX; cx++)
                    {
                        for (var cy = minLbY; cy <= maxLbY; cy++)
                        {
                            var lbId = new LandblockId(((uint)cx << 24) | ((uint)cy << 16) | (continent << 15));
                            var lb = LandblockManager.GetLandblock(lbId, false);
                            var plb = lb?.PhysicsLandblock;
                            if (plb?.Buildings == null) continue;

                            foreach (var bld in plb.Buildings)
                            {
                                if (bld?.PartArray == null || bld.PartArray.Parts.Count == 0) continue;

                                // World position of the building origin
                                var bldWorldX = (float)bld.Position.LandblockX * LbM + bld.Position.Frame.Origin.X;
                                var bldWorldY = yOffset + (float)bld.Position.LandblockY * LbM + bld.Position.Frame.Origin.Y;
                                var bldWorldZ = bld.Position.Frame.Origin.Z;

                                var dx = worldX - bldWorldX;
                                var dy = worldY - bldWorldY;
                                if (dx * dx + dy * dy > 10000.0f) continue; // 100m cutoff

                                var root = bld.PartArray.Parts[0].GfxObj?.PhysicsBSP?.RootNode;
                                if (root == null) continue;

                                // Transform world query point into building local model coordinate frame
                                var dWorld = new Vector3(dx, dy, worldZ - bldWorldZ);
                                var localPos = bld.Position.Frame.GlobalToLocalVec(dWorld);

                                var bldWorldOrigin = new Vector3(bldWorldX, bldWorldY, bldWorldZ);
                                var supp = ProbeBspWalkable(root, localPos, worldZ, bldWorldOrigin, bld.Position.Frame);
                                if (supp.Found)
                                {
                                    var diff = Math.Abs(supp.DeckZ - worldZ);
                                    if (diff < minDiff)
                                    {
                                        minDiff = diff;
                                        best = supp;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            return best;
        }

        static BridgeSupport ProbeBspWalkable(ACE.Server.Physics.BSP.BSPNode node, Vector3 localPos, float worldZ, Vector3 bldWorldOrigin, AFrame bldFrame)
        {
            if (node == null) return default;

            BridgeSupport best = default;
            var minDiff = double.MaxValue;

            if (node.Polygons != null)
            {
                foreach (var poly in node.Polygons)
                {
                    if (poly.Vertices == null || poly.Vertices.Count < 3) continue;

                    // World surface normal check (must be walkable: normal.Z >= FloorZ)
                    var worldNormal = bldFrame.LocalToGlobalVec(poly.Plane.Normal);
                    if (worldNormal.Z < FloorZ) continue;
                    if (Math.Abs(poly.Plane.Normal.Z) < 1e-6f) continue;

                    // 1. Authentic 2D Point-in-Polygon containment check in local plane
                    if (!IsPointInPolygon2D(localPos.X, localPos.Y, poly.Vertices))
                        continue;

                    // 2. Local plane height: Nz * pz = -d - (Nx * px + Ny * py)
                    var pzLocal = (-poly.Plane.D - (poly.Plane.Normal.X * localPos.X + poly.Plane.Normal.Y * localPos.Y)) / poly.Plane.Normal.Z;

                    // 3. Transform deck contact point back to world space
                    var deckLocal = new Vector3(localPos.X, localPos.Y, pzLocal);
                    var deckWorld = bldWorldOrigin + bldFrame.LocalToGlobalVec(deckLocal);

                    // 4. Proximity check in world altitude
                    var diff = Math.Abs(deckWorld.Z - worldZ);
                    if (diff <= 3.5f && diff < minDiff)
                    {
                        minDiff = diff;
                        best = new BridgeSupport
                        {
                            Found = true,
                            DeckZ = deckWorld.Z,
                            Nx = worldNormal.X,
                            Ny = worldNormal.Y,
                            Nz = worldNormal.Z
                        };
                    }
                }
            }

            if (node.PosNode != null)
            {
                var s = ProbeBspWalkable(node.PosNode, localPos, worldZ, bldWorldOrigin, bldFrame);
                if (s.Found && Math.Abs(s.DeckZ - worldZ) < minDiff)
                {
                    minDiff = Math.Abs(s.DeckZ - worldZ);
                    best = s;
                }
            }
            if (node.NegNode != null)
            {
                var s = ProbeBspWalkable(node.NegNode, localPos, worldZ, bldWorldOrigin, bldFrame);
                if (s.Found && Math.Abs(s.DeckZ - worldZ) < minDiff)
                {
                    best = s;
                }
            }

            return best;
        }

        /// <summary>
        /// Exact 2D point-in-polygon containment test using horizontal ray casting (Jordan Curve Theorem).
        /// Handles arbitrary vertex count and any winding direction (CW or CCW) with initial AABB culling.
        /// </summary>
        public static bool IsPointInPolygon2D(float px, float py, List<Vertex> vertices)
        {
            if (vertices == null || vertices.Count < 3)
                return false;

            // Bounding box early cull
            float minX = float.MaxValue, maxX = float.MinValue;
            float minY = float.MaxValue, maxY = float.MinValue;
            for (int k = 0; k < vertices.Count; k++)
            {
                var vo = vertices[k].Origin;
                if (vo.X < minX) minX = vo.X;
                if (vo.X > maxX) maxX = vo.X;
                if (vo.Y < minY) minY = vo.Y;
                if (vo.Y > maxY) maxY = vo.Y;
            }
            if (px < minX - 0.05f || px > maxX + 0.05f || py < minY - 0.05f || py > maxY + 0.05f)
                return false;

            bool inside = false;
            int count = vertices.Count;
            for (int i = 0, j = count - 1; i < count; j = i++)
            {
                var xi = vertices[i].Origin.X;
                var yi = vertices[i].Origin.Y;
                var xj = vertices[j].Origin.X;
                var yj = vertices[j].Origin.Y;

                bool intersect = ((yi > py) != (yj > py)) &&
                                 (px < (xj - xi) * (py - yi) / (yj - yi) + xi);
                if (intersect)
                    inside = !inside;
            }

            return inside;
        }

        public static TreeObstacle GetTreeObstacle(double worldX, double worldY, double speed, double heading, double chassisRadius = DefaultChassisRadius)
        {
            if (DatManager.CellDat == null || !double.IsFinite(worldX) || !double.IsFinite(worldY))
                return default;
            if (worldY >= LandblockManager.OceanCorridorYMin && worldY < Vehicle.DericostYOffset)
                return default;

            var continent = worldY >= Vehicle.DericostYOffset ? 1u : 0u;
            var yOffset = continent == 1u ? Vehicle.DericostYOffset : 0.0;
            var localWorldY = worldY - yOffset;
            var lbX = (int)Math.Floor(worldX / LbM);
            var lbY = (int)Math.Floor(localWorldY / LbM);
            if (lbX < 0 || lbX >= 255 || lbY < 0 || lbY >= 255)
                return default;

            var lbId = new LandblockId(((uint)lbX << 24) | ((uint)lbY << 16) | (continent << 15));
            var lb = LandblockManager.GetLandblock(lbId, false);
            var plb = lb?.PhysicsLandblock;
            if (plb?.Scenery == null)
                return default;

            var fx = Math.Sin(heading);
            var fy = Math.Cos(heading);

            foreach (var sc in plb.Scenery)
            {
                if (sc == null || sc.WeenieObj?.WorldObject != null) continue;

                // Scenery tree origin in world coordinates
                var treeWorldX = (double)sc.Position.LandblockX * LbM + sc.Position.Frame.Origin.X;
                var treeWorldY = yOffset + (double)sc.Position.LandblockY * LbM + sc.Position.Frame.Origin.Y;

                var dx = worldX - treeWorldX;
                var dy = worldY - treeWorldY;
                var distSq = dx * dx + dy * dy;

                var trunkRadius = (double)sc.GetPhysicsRadius();
                if (trunkRadius <= 0.05) trunkRadius = sc.GetRadius();
                if (trunkRadius <= 0.05) trunkRadius = 0.4;
                var hitDist = trunkRadius + chassisRadius;

                if (distSq < hitDist * hitDist && distSq > 1e-6)
                {
                    var dist = Math.Sqrt(distSq);
                    var nx = dx / dist;
                    var ny = dy / dist;

                    // 2D cross product to determine glance nudge sign away from tree center
                    var cross = fx * ny - fy * nx;
                    var nudgeSign = cross >= 0 ? -1.0 : 1.0;

                    return new TreeObstacle
                    {
                        Collided = true,
                        Nx = nx,
                        Ny = ny,
                        NudgeSign = nudgeSign
                    };
                }
            }

            return default;
        }
    }
}
