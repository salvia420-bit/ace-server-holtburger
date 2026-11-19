using System;
using System.Collections.Generic;
using System.Numerics;

using log4net;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.Factories;
using ACE.Server.Managers;
using ACE.Server.Network.GameEvent.Events;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WorldObjects;

namespace ACE.Server.Vehicles
{
    /// <summary>
    /// The vehicle's armament (DESIGN.md §4.7, decisions 62-): the server owns every rate, spread, ammo count and hit.
    /// <list type="bullet">
    /// <item><b>Guns</b> (kind 1, repeating crossbows): every gun mount fires together, `count` quarrels each per step, from
    /// its own muzzle, harmonized on the boresight point `Convergence` m ahead. Spread comes from a seeded xorshift32 that
    /// capable clients replay from VehicleFire.Seed (mount-major, round-minor), so everyone draws the same quarrels. No
    /// per-quarrel world objects: each quarrel is a ray tested against the cylinders of the creatures the pilot tracks,
    /// occluded by the terrain heightmap; its damage lands when the quarrel would arrive (distance / its speed over the
    /// ground), through ACE's normal creature damage path.</item>
    /// <item><b>Rails</b> (kind 2): each launches one real war-magic projectile (a Lightning Bolt spell) — an ACE
    /// SpellProjectile every client sees, retail included — with the aircraft's velocity added. The vehicle is the
    /// launcher (IsWeaponSpell): ACE resists it by the vehicle's ItemSpellcraft, so a pilot who is no war mage still
    /// lands bolts. Held, the next rail fires every 0.3 s.</item>
    /// <item><b>Bombs</b> (kind 3): a rising edge releases the next station (heaviest first); the bomb falls under gravity
    /// and drag on the server (VehicleOrdnance) and explodes on the ground.</item>
    /// </list>
    /// Everything here runs on the world thread inside VehicleManager's vehicle loop: never spawn / despawn a vehicle here.
    /// </summary>
    public static class VehicleWeapons
    {
        static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>Steps between two rail launches while the missile button is held (0.3 s).</summary>
        public const int MissileIntervalSteps = 9;
        const double OcclusionStep = 4.0;
        /// <summary>Quarrel hits still in flight per vehicle, at most (a guard; ~30 quarrels/s × &lt; 2 s).</summary>
        const int MaxPendingHits = 256;

        /// <summary>xorshift32 — the spread RNG, mirrored by the client's quarrel code (scene3d/vehicle/weapons.js).</summary>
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
        /// The k-th round's spread offsets (radians, right / up) for a burst seed: uniform over the cone's disc.
        /// The client replays exactly this to draw the quarrels.
        /// </summary>
        public static (double dRight, double dUp) SpreadOffset(ref uint rng, double spread)
        {
            var r = spread * Math.Sqrt(Unit(ref rng));
            var a = 2.0 * Math.PI * Unit(ref rng);
            return (r * Math.Cos(a), r * Math.Sin(a));
        }

        /// <summary>
        /// A gun's aim in the vehicle frame: from its muzzle to the boresight point `Convergence` m ahead (in the plane of
        /// the guns, on the centreline) — the guns toe in. Mirrored by weapons.js gunDirLocal.
        /// </summary>
        public static Vector3 GunDirLocal(in VehicleWeaponDef w, in VehicleWeaponExt ext)
        {
            if (!(ext.Convergence > 0f))
                return Vector3.UnitY;
            return Vector3.Normalize(new Vector3(-w.Muzzle.X, ext.Convergence, 0f));
        }

        /// <summary>A quarrel that hit: its damage lands at DueStep (the quarrel's flight time).</summary>
        public struct PendingHit
        {
            public uint DueStep;
            public Creature Target;
            public float Amount;
        }

        /// <summary>
        /// One step of the pilot's armament, after the flight step (StepVehicle). `buttons` = this step's input buttons
        /// (0 when the pilot's client went quiet).
        /// </summary>
        public static void Step(Vehicle v, Player pilot, byte buttons)
        {
            var prev = v.PrevButtons;
            v.PrevButtons = buttons;
            ApplyDueHits(v, pilot);
            if (v.MissileCooldownSteps > 0)
                v.MissileCooldownSteps--;
            var armed = pilot != null && !pilot.IsDead && (v.State.Mode == VehicleMode.Flight || v.State.Mode == VehicleMode.Landing);
            if (armed && (buttons & VehicleInputFrame.ButtonFire) != 0)
                StepGuns(v, pilot);
            else
                v.FireAccumulator = 0;
            if (armed && (buttons & VehicleInputFrame.ButtonMissile) != 0 && v.MissileCooldownSteps == 0)
                FireMissile(v, pilot);
            if (armed && (buttons & VehicleInputFrame.ButtonBomb) != 0 && (prev & VehicleInputFrame.ButtonBomb) == 0)
                ReleaseBomb(v, pilot);
            if ((v.GunIdx.Length > 0 || v.RailIdx.Length > 0 || v.BombIdx.Length > 0) && InfiniteAmmo)
                v.TopUp();
        }

        /// <summary>vehicle_infinite_ammo (default off; cheat): guns, rails and bomb stations refill after every step
        /// (rates and the rail cooldown still apply). Toggle: @vehicle infammo on|off, or @modifybool.</summary>
        public static bool InfiniteAmmo => PropertyManager.GetBool("vehicle_infinite_ammo", false).Item;

        // ------------------------------------------------------------------------------------------------ guns

        static void StepGuns(Vehicle v, Player pilot)
        {
            var guns = v.GunIdx;
            if (guns.Length == 0 || v.GunRounds <= 0)
            {
                v.FireAccumulator = 0;
                return;
            }
            var w0 = v.Profile.Weapons[guns[0]];
            v.FireAccumulator += w0.RoundsPerSecond * FlightModel.Dt;
            var count = 0;
            while (v.FireAccumulator >= 1.0 && v.GunRounds > 0)
            {
                v.FireAccumulator -= 1.0;
                v.GunRounds--;
                count++;
            }
            if (v.GunRounds == 0)
                v.FireAccumulator = 0;
            if (count == 0)
                return;

            var q = v.CurrentOrientation;
            var fwd = Vector3.Normalize(Vector3.Transform(Vector3.UnitY, q));
            var right = Vector3.Normalize(Vector3.Transform(Vector3.UnitX, q));
            var up = Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, q));
            var ext0 = v.Profile.ExtOf(guns[0]);
            // the quarrels' speed over the ground (launched along the flight path: the aircraft's speed adds)
            var speed = (float)Math.Max(0.0, v.State.Speed) + Math.Max(1f, ext0.MuzzleVelocity);

            var seed = v.FireSeed;
            if (seed == 0) seed = 0x9E3779B9;
            var rng = seed;

            var maxRange = 0f;
            foreach (var gi in guns)
                maxRange = Math.Max(maxRange, v.Profile.Weapons[gi].Range);
            var cands = Candidates(v, pilot, maxRange + 8f);

            for (var m = 0; m < guns.Length; m++)
            {
                var w = v.Profile.Weapons[guns[m]];
                var baseDir = Vector3.Normalize(Vector3.Transform(GunDirLocal(w, v.Profile.ExtOf(guns[m])), q));
                var (mx, my, mz) = v.LocalToWorld(w.Muzzle);
                var muzzle = new Vector3((float)mx, (float)my, (float)mz);
                for (var k = 0; k < count; k++)
                {
                    var (dr, du) = SpreadOffset(ref rng, w.Spread);
                    var dir = Vector3.Normalize(baseDir + right * (float)Math.Tan(dr) + up * (float)Math.Tan(du));
                    v.Costs.BoltsFired++;
                    var hit = Resolve(cands, muzzle, dir, w.Range, out var t);
                    if (hit == null)
                        continue;
                    if (v.PendingHits.Count >= MaxPendingHits)
                        v.PendingHits.RemoveAt(0);
                    var flightSteps = (int)Math.Ceiling(t / speed / FlightModel.Dt);
                    v.PendingHits.Add(new PendingHit
                    {
                        DueStep = v.SimStep + (uint)Math.Clamp(flightSteps, 0, 300),
                        Target = hit,
                        Amount = w.Damage * (float)(0.85 + 0.3 * VehicleRng.NextDouble()),
                    });
                }
            }
            // the next salvo continues the stream
            v.FireSeed = XorShift(ref rng) | 1u;

            // one message for the salvo (capable clients, the pilot included): every gun fired `count` quarrels
            var (ox, oy, oz) = v.LocalToWorld(w0.Muzzle);
            var pos = Vehicle.ToPosition(ox, oy, oz, q);
            VehicleManager.BroadcastFire(v, new VehicleFireMsg
            {
                Vehicle = v.Guid.Full, Step = v.SimStep, Mount = (ushort)guns[0], Count = (ushort)count, MountCount = (ushort)guns.Length,
                Cell = pos.Cell, Muzzle = pos.Pos,
                DirX = (short)Math.Round(fwd.X * 32767f), DirY = (short)Math.Round(fwd.Y * 32767f), DirZ = (short)Math.Round(fwd.Z * 32767f),
                Seed = seed, Speed = speed,
            });
        }

        static void ApplyDueHits(Vehicle v, Player pilot)
        {
            var list = v.PendingHits;
            if (list.Count == 0)
                return;
            for (var i = 0; i < list.Count;)
            {
                var h = list[i];
                if (h.DueStep > v.SimStep)
                {
                    i++;
                    continue;
                }
                list.RemoveAt(i);
                var target = h.Target;
                // the pilot may have bailed / died / logged out, the target died or left the world in flight
                if (pilot == null || pilot.IsDead || pilot.Session == null || target == null || target.IsDestroyed || target.IsDead
                    || target.PhysicsObj == null || target.CurrentLandblock == null)
                    continue;
                ApplyHit(v, pilot, target, h.Amount);
            }
        }

        struct Candidate
        {
            public Creature Creature;
            public Vector3 Base;
            public float Radius, Height;
        }

        // reused every world tick (world thread only): the pilot's known creatures in reach of the guns
        static readonly List<Creature> knownBuffer = new List<Creature>();
        static readonly List<Candidate> candidateBuffer = new List<Candidate>();
        static Vehicle candidatesFor;
        static long candidatesTick = -1;

        /// <summary>
        /// The creatures the pilot tracks within `reach` of the vehicle, built once per world tick per vehicle (a tick runs
        /// up to 18 steps; monsters do not move far in 0.6 s) into a reused buffer.
        /// </summary>
        static List<Candidate> Candidates(Vehicle v, Player pilot, float reach)
        {
            if (candidatesFor == v && candidatesTick == VehicleManager.TickNumber)
                return candidateBuffer;
            candidatesFor = v;
            candidatesTick = VehicleManager.TickNumber;
            candidateBuffer.Clear();
            if (pilot?.PhysicsObj == null)
                return candidateBuffer;
            var gunPlayers = VehicleManager.GunPlayersThisTick;
            var center = new Vector3((float)v.State.X, (float)v.State.Y, (float)v.State.Z);
            pilot.PhysicsObj.ObjMaint.CopyKnownCreaturesTo(knownBuffer);
            foreach (var c in knownBuffer)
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
                if (Vector3.Distance(center, b) > reach + radius + height)
                    continue;
                candidateBuffer.Add(new Candidate { Creature = c, Base = b, Radius = radius, Height = height });
            }
            knownBuffer.Clear();
            return candidateBuffer;
        }

        /// <summary>Nearest creature cylinder the ray enters within range, unless the terrain is in the way.</summary>
        static Creature Resolve(List<Candidate> candidates, Vector3 o, Vector3 d, float range, out double tHit)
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
            tHit = best != null ? bestT : 0;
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

        /// <summary>vehicle_gun_players (default off): the guns, rails and bombs also hit players on foot (filming vehicle PvP).</summary>
        public static bool GunHitsPlayers => PropertyManager.GetBool("vehicle_gun_players", false).Item;

        static void ApplyHit(Vehicle v, Player pilot, Creature target, float amount)
        {
            v.Costs.BoltsHit++;
            if (target is Player victim)
            {
                // re-checked at arrival: the victim may have boarded or bailed since the quarrel left
                if (!VehicleManager.GunPlayersThisTick || victim == pilot || VehicleManager.IsSeated(victim) || VehicleBailout.IsFalling(victim))
                    return;
                // the player's own path: invincibility, lifestone protection, hit sound / splatter, death, corpse
                var taken = victim.TakeDamage(pilot, DamageType.Pierce, amount, BodyPart.Chest, false);
                VehicleManager.BroadcastEvent(v, VehicleEventKind.Hit, victim.Guid.Full, (uint)Math.Max(0, taken));
                return;
            }
            var dealt = target.TakeDamage(pilot, DamageType.Pierce, amount, false);

            if (target.IsAlive && dealt > 0)
            {
                pilot.Session?.Network.EnqueueSend(new GameEventAttackerNotification(pilot.Session, target.Name, DamageType.Pierce,
                    (float)dealt / Math.Max(1u, target.Health.MaxValue), dealt, false, AttackConditions.None));
                // visible to everyone around the target (retail included)
                target.EnqueueBroadcast(new GameMessageSound(target.Guid, Sound.HitFlesh1, 0.5f));
                target.EmoteManager.OnDamage(pilot);
            }
            pilot.OnAttackMonster(target);
            VehicleManager.BroadcastEvent(v, VehicleEventKind.Hit, target.Guid.Full, dealt);
        }

        // ------------------------------------------------------------------------------------------------ rails

        /// <summary>Within this cone of the boresight a rail's bolt is aimed at a tracked creature (ACE bolts track: they lead).</summary>
        const float MissileAssistCos = 0.9962f; // 5°
        const float MissileAssistRange = 400f;

        static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, Spell> spellCache = new System.Collections.Concurrent.ConcurrentDictionary<uint, Spell>();

        public static Spell GetSpell(uint id) => spellCache.GetOrAdd(id, k => new Spell(k));

        static void FireMissile(Vehicle v, Player pilot)
        {
            var ordinal = -1;
            foreach (var o in v.RailOrder)
                if ((v.MissileMask & (1 << o)) != 0) { ordinal = o; break; }
            if (ordinal < 0)
                return;
            var gi = v.RailIdx[ordinal];
            var w = v.Profile.Weapons[gi];
            var ext = v.Profile.ExtOf(gi);
            v.MissileCooldownSteps = MissileIntervalSteps;
            v.MissileMask &= (byte)~(1 << ordinal);
            v.Costs.MissilesFired++;

            var spell = GetSpell(ext.SpellId);
            if (spell == null || spell.NotFound || spell.Wcid == 0)
            {
                log.Warn($"[VEHICLE] {v.Name}: rail spell {ext.SpellId} not found");
                return;
            }
            var q = v.CurrentOrientation;
            var fwd = Vector3.Normalize(Vector3.Transform(Vector3.UnitY, q));
            var (mx, my, mz) = v.LocalToWorld(w.Muzzle);
            var muzzle = new Vector3((float)mx, (float)my, (float)mz);
            var vVel = v.WorldVelocity();
            var launch = Math.Max(1f, ext.MuzzleVelocity);

            // aim: the tracked creature nearest the boresight within 5°, else straight ahead
            Creature target = null;
            var bestCos = MissileAssistCos;
            Vector3 aimPoint = default;
            foreach (var c in Candidates(v, pilot, MissileAssistRange + 10f))
            {
                var centre = c.Base + new Vector3(0, 0, c.Height * 0.5f);
                var to = centre - muzzle;
                var dist = to.Length();
                if (dist < 5f || dist > MissileAssistRange)
                    continue;
                var cos = Vector3.Dot(to / dist, fwd);
                if (cos <= bestCos)
                    continue;
                bestCos = cos;
                target = c.Creature;
                aimPoint = centre;
            }
            Vector3 velocity;
            if (target != null)
            {
                // straight at the target, at the speed the bolt leaves the aircraft with, leading a moving target once
                var speed = Math.Max(launch, Vector3.Dot(vVel, fwd) + launch);
                var tFlight = Vector3.Distance(aimPoint, muzzle) / speed;
                var lead = target.PhysicsObj?.CachedVelocity ?? Vector3.Zero;
                velocity = Vector3.Normalize(aimPoint + lead * tFlight - muzzle) * speed;
            }
            else
                velocity = vVel + fwd * launch;

            var sp = WorldObjectFactory.CreateNewWorldObject(spell.Wcid) as SpellProjectile;
            if (sp == null)
            {
                log.Warn($"[VEHICLE] {v.Name}: could not create the rail projectile (wcid {spell.Wcid})");
                return;
            }
            sp.Setup(spell, ProjectileSpellType.Bolt);
            sp.Location = Vehicle.ToPosition(mx, my, mz, q);
            sp.PhysicsObj.Velocity = velocity;
            var dir = Vector3.Normalize(velocity);
            sp.PhysicsObj.Position.Frame.set_vector_heading(dir);
            sp.Location.Rotation = sp.PhysicsObj.Position.Frame.Orientation;
            sp.ProjectileSource = pilot;
            sp.ProjectileTarget = target;
            sp.ProjectileLauncher = v;   // resisted by the vehicle's ItemSpellcraft (VehicleProfile.RailSpellcraft)
            sp.IsWeaponSpell = true;
            sp.FromProc = false;
            sp.SetProjectilePhysicsState(target, false);
            sp.SpawnPos = new Position(sp.Location);
            if (!LandblockManager.AddObject(sp))
            {
                sp.Destroy();
                return;
            }
            sp.EnqueueBroadcast(new GameMessageScript(sp.Guid, PlayScript.Launch, sp.GetProjectileScriptIntensity(ProjectileSpellType.Bolt)));

            // a bolt that hits nothing within the rail's range bursts there (ACE bolts otherwise fly until they hit something)
            var life = Math.Clamp(w.Range / Math.Max(1f, velocity.Length()), 0.5f, 20f);
            var chain = new ActionChain();
            chain.AddDelaySeconds(life);
            chain.AddAction(sp, () =>
            {
                if (!sp.IsDestroyed && sp.PhysicsObj != null && sp.PhysicsObj.is_active())
                    sp.ProjectileImpact();
            });
            chain.EnqueueChain();

            // the launch for capable clients (the rail's wand empties; a flash at the muzzle)
            var pos = Vehicle.ToPosition(mx, my, mz, q);
            VehicleManager.BroadcastFire(v, new VehicleFireMsg
            {
                Vehicle = v.Guid.Full, Step = v.SimStep, Mount = (ushort)gi, Count = 1, MountCount = 1, Cell = pos.Cell, Muzzle = pos.Pos,
                DirX = (short)Math.Round(dir.X * 32767f), DirY = (short)Math.Round(dir.Y * 32767f), DirZ = (short)Math.Round(dir.Z * 32767f),
                Seed = target?.Guid.Full ?? 0, Speed = velocity.Length(),
            });
        }

        // ------------------------------------------------------------------------------------------------ bombs

        /// <summary>The bomb leaves the rack with this extra downward speed (m/s): it falls clear of the airframe.</summary>
        const float BombEjectSpeed = 1.5f;

        static void ReleaseBomb(Vehicle v, Player pilot)
        {
            var ordinal = -1;
            foreach (var o in v.BombOrder)
                if ((v.BombMask & (1 << o)) != 0) { ordinal = o; break; }
            if (ordinal < 0)
                return;
            var gi = v.BombIdx[ordinal];
            var w = v.Profile.Weapons[gi];
            var ext = v.Profile.ExtOf(gi);
            v.BombMask &= (byte)~(1 << ordinal);
            v.Costs.BombsDropped++;

            var (x, y, z) = v.LocalToWorld(w.Muzzle);
            var vel = v.WorldVelocity() - Vector3.UnitZ * BombEjectSpeed;
            var lb = VehicleOrdnance.MassLb(ext.MassKg);
            VehicleOrdnance.Release(v, pilot, gi, x, y, z, vel, ext, w);
            var pos = Vehicle.ToPosition(x, y, z, v.CurrentOrientation);
            VehicleManager.BroadcastEvent(v, VehicleEventKind.BombRelease, pilot.Guid.Full, lb, pos, pilot, (uint)gi, vel);
            log.Info($"[VEHICLE] {pilot.Name} released a {lb:0} lb bomb from {v.Name} 0x{v.Guid.Full:X8} at {VehicleManager.AglOf(v):0} m AGL, {v.State.Speed * 3.6:0} km/h");
        }

        /// <summary>Server-only randomness (damage variance), not replayed by clients.</summary>
        internal static class VehicleRng
        {
            [ThreadStatic] static Random rng;
            public static double NextDouble() => (rng ??= new Random()).NextDouble();
        }
    }
}
