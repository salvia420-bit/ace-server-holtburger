using System;
using System.Collections.Generic;
using System.Numerics;

using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Network.GameEvent.Events;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WorldObjects;

namespace ACE.Server.Vehicles
{
    /// <summary>
    /// Vehicle guns vs monsters (DESIGN.md §4.7). The server owns the rate (accumulator per mount), the spread (a seeded
    /// RNG the clients can replay from VehicleFire.Seed) and the ammo. No per-bolt projectile objects: each bolt is a ray
    /// from the muzzle, tested against the cylinders of the creatures the pilot already tracks, occluded by the terrain
    /// heightmap. Damage goes through ACE's normal creature path (Creature.TakeDamage with the pilot as the source), so
    /// aggro, death, XP and loot behave as for any player attack and retail clients see monsters take damage and die.
    /// </summary>
    public static class VehicleWeapons
    {
        /// <summary>Seconds after the magazine empties before it is full again (demo: effectively unlimited ammo).</summary>
        public const double ReloadSeconds = 2.0;
        const double OcclusionStep = 4.0;

        /// <summary>xorshift32 — the spread RNG, mirrored by the client's tracer code (scene3d/vehicle/weapons.js).</summary>
        public static uint XorShift(ref uint s)
        {
            unchecked
            {
                s ^= s << 13;
                s ^= s >> 17;
                s ^= s << 5;
                return s;
            }
        }

        /// <summary>Unit float in [0, 1) from the RNG (24 bits, exact in f32 and double).</summary>
        public static double Unit(ref uint s) => (XorShift(ref s) >> 8) * (1.0 / 16777216.0);

        /// <summary>
        /// The k-th bolt's spread offsets (radians, right / up) for a burst seed: uniform over the cone's disc.
        /// The client replays exactly this to draw the tracers.
        /// </summary>
        public static (double dRight, double dUp) SpreadOffset(ref uint rng, double spread)
        {
            var r = spread * Math.Sqrt(Unit(ref rng));
            var a = 2.0 * Math.PI * Unit(ref rng);
            return (r * Math.Cos(a), r * Math.Sin(a));
        }

        public static void StepFire(Vehicle v, Player pilot)
        {
            if (v.Profile.Weapons.Count == 0 || v.State.Mode != VehicleMode.Flight)
            {
                v.FireAccumulator = 0;
                return;
            }
            var wpn = v.Profile.Weapons[0];
            if (v.Ammo <= 0)
            {
                if (v.ReloadAtUtc == DateTime.MinValue)
                    v.ReloadAtUtc = DateTime.UtcNow.AddSeconds(ReloadSeconds);
                if (DateTime.UtcNow < v.ReloadAtUtc)
                    return;
                v.Ammo = (int)wpn.Magazine;
                v.ReloadAtUtc = DateTime.MinValue;
            }

            v.FireAccumulator += wpn.RoundsPerSecond * FlightModel.Dt;
            var count = 0;
            while (v.FireAccumulator >= 1.0 && v.Ammo > 0)
            {
                v.FireAccumulator -= 1.0;
                v.Ammo--;
                count++;
            }
            if (count == 0)
                return;

            var q = v.CurrentOrientation;
            var fwd = Vector3.Normalize(Vector3.Transform(Vector3.UnitY, q));
            var right = Vector3.Normalize(Vector3.Transform(Vector3.UnitX, q));
            var up = Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, q));
            var (mx, my, mz) = v.LocalToWorld(wpn.Muzzle);
            var muzzle = new Vector3((float)mx, (float)my, (float)mz);

            var seed = v.FireSeed;
            if (seed == 0) seed = 0x9E3779B9;
            var burstSeed = seed;
            var rng = seed;

            var candidates = Candidates(pilot, muzzle, wpn.Range);
            for (var i = 0; i < count; i++)
            {
                var (dr, du) = SpreadOffset(ref rng, wpn.Spread);
                var dir = Vector3.Normalize(fwd + right * (float)Math.Tan(dr) + up * (float)Math.Tan(du));
                v.Costs.BoltsFired++;
                var hit = Resolve(candidates, muzzle, dir, wpn.Range);
                if (hit != null)
                    ApplyHit(v, pilot, hit, wpn);
            }
            // next burst continues the stream
            v.FireSeed = XorShift(ref rng) | 1u;

            // tracers for capable clients (pilot included)
            var pos = Vehicle.ToPosition(mx, my, mz, q);
            var fire = new VehicleFireMsg
            {
                Vehicle = v.Guid.Full, Step = v.SimStep, Mount = 0, Count = (ushort)count, Cell = pos.Cell, Muzzle = pos.Pos,
                DirX = (short)Math.Round(fwd.X * 32767f), DirY = (short)Math.Round(fwd.Y * 32767f), DirZ = (short)Math.Round(fwd.Z * 32767f),
                Seed = burstSeed,
            };
            VehicleManager.BroadcastFire(v, fire);
        }

        struct Candidate
        {
            public Creature Creature;
            public Vector3 Base;
            public float Radius, Height;
        }

        static List<Candidate> Candidates(Player pilot, Vector3 muzzle, float range)
        {
            var list = new List<Candidate>();
            if (pilot?.PhysicsObj == null)
                return list;
            var gunPlayers = GunHitsPlayers;
            foreach (var c in pilot.PhysicsObj.ObjMaint.GetKnownObjectsValuesAsCreature())
            {
                if (c == null || c.IsDead || c.PhysicsObj == null || c.Location == null || c.Location.Indoors)
                    continue;
                // players only with vehicle_gun_players, and never the pilot, a seated player or a player in a server-owned fall
                if (c is Player p)
                {
                    if (!gunPlayers || p == pilot || VehicleManager.IsSeated(p) || VehicleBailout.IsFalling(p))
                        continue;
                }
                else if (!c.Attackable)
                    continue;
                var (cx, cy, cz) = Vehicle.ToGlobal(c.Location);
                var b = new Vector3((float)cx, (float)cy, (float)cz);
                var radius = Math.Max(0.3f, c.PhysicsObj.GetRadius());
                var height = Math.Max(0.5f, c.PhysicsObj.GetHeight());
                if (Vector3.Distance(muzzle, b) > range + radius + height)
                    continue;
                list.Add(new Candidate { Creature = c, Base = b, Radius = radius, Height = height });
            }
            return list;
        }

        /// <summary>Nearest creature cylinder the ray enters within range, unless the terrain is in the way.</summary>
        static Creature Resolve(List<Candidate> candidates, Vector3 o, Vector3 d, float range)
        {
            Creature best = null;
            var bestT = double.MaxValue;
            foreach (var c in candidates)
            {
                if (!RayCylinder(o, d, c.Base, c.Radius, c.Height, range, out var t) || t >= bestT)
                    continue;
                if (TerrainOccludes(o, d, t))
                    continue;
                best = c.Creature;
                bestT = t;
            }
            return best;
        }

        /// <summary>Ray (unit d) vs an upright cylinder [base.z, base.z + h]; first entry distance in [0, range].</summary>
        public static bool RayCylinder(Vector3 o, Vector3 d, Vector3 b, float r, float h, float range, out double tEnter)
        {
            tEnter = 0;
            double t0 = 0, t1 = range;
            // horizontal: |(o.xy - b.xy) + t d.xy| <= r
            double px = o.X - b.X, py = o.Y - b.Y;
            double a = d.X * d.X + d.Y * d.Y;
            double c = px * px + py * py - (double)r * r;
            if (a < 1e-12)
            {
                if (c > 0) return false;
            }
            else
            {
                double bq = 2 * (px * d.X + py * d.Y);
                double disc = bq * bq - 4 * a * c;
                if (disc < 0) return false;
                var sq = Math.Sqrt(disc);
                var ta = (-bq - sq) / (2 * a);
                var tb = (-bq + sq) / (2 * a);
                t0 = Math.Max(t0, ta);
                t1 = Math.Min(t1, tb);
            }
            // vertical band
            if (Math.Abs(d.Z) < 1e-9)
            {
                if (o.Z < b.Z || o.Z > b.Z + h) return false;
            }
            else
            {
                var za = (b.Z - o.Z) / d.Z;
                var zb = (b.Z + h - o.Z) / d.Z;
                t0 = Math.Max(t0, Math.Min(za, zb));
                t1 = Math.Min(t1, Math.Max(za, zb));
            }
            if (t0 > t1) return false;
            tEnter = t0;
            return true;
        }

        static bool TerrainOccludes(Vector3 o, Vector3 d, double tHit)
        {
            for (var t = OcclusionStep; t < tHit - 0.5; t += OcclusionStep)
            {
                var p = o + d * (float)t;
                var g = VehicleTerrain.HeightAt(p.X, p.Y);
                if (!float.IsNaN(g) && p.Z < g)
                    return true;
            }
            return false;
        }

        /// <summary>vehicle_gun_players (default off): the gun also hits players on foot (filming vehicle PvP).</summary>
        public static bool GunHitsPlayers => ACE.Server.Managers.PropertyManager.GetBool("vehicle_gun_players", false).Item;

        static void ApplyHit(Vehicle v, Player pilot, Creature target, VehicleWeaponDef wpn)
        {
            v.Costs.BoltsHit++;
            var amount = wpn.Damage * (float)(0.85 + 0.3 * VehicleRng.NextDouble());
            if (target is Player victim)
            {
                // the player's own path: invincibility, lifestone protection, hit sound / splatter, death, corpse
                var taken = victim.TakeDamage(pilot, DamageType.Pierce, amount, BodyPart.Chest, false);
                VehicleManager.BroadcastEvent(v, VehicleEventKind.Hit, victim.Guid.Full, (uint)Math.Max(0, taken));
                return;
            }
            var dealt = target.TakeDamage(pilot, DamageType.Pierce, amount, false);

            if (target.IsAlive && dealt > 0)
            {
                pilot.Session.Network.EnqueueSend(new GameEventAttackerNotification(pilot.Session, target.Name, DamageType.Pierce,
                    (float)dealt / Math.Max(1u, target.Health.MaxValue), dealt, false, AttackConditions.None));
                // visible to everyone around the target (retail included)
                target.EnqueueBroadcast(new GameMessageSound(target.Guid, Sound.HitFlesh1, 0.5f));
                target.EmoteManager.OnDamage(pilot);
            }
            pilot.OnAttackMonster(target);
            VehicleManager.BroadcastEvent(v, VehicleEventKind.Hit, target.Guid.Full, dealt);
        }

        /// <summary>Server-only randomness (damage variance), not replayed by clients.</summary>
        static class VehicleRng
        {
            [ThreadStatic] static Random rng;
            public static double NextDouble() => (rng ??= new Random()).NextDouble();
        }
    }
}
