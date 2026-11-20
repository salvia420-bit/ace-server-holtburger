using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;

using log4net;

using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WorldObjects;

using Position = ACE.Entity.Position;

namespace ACE.Server.Vehicles
{
    /// <summary>
    /// Bail-out (DESIGN.md §4.8, milestone M4): the seat empties and the player becomes a falling body SIMULATED BY
    /// THE SERVER (so ACE's own falling logic never applies twice): gravity, drag to a 50 m/s terminal speed, the
    /// inherited horizontal speed decaying; the parachute opens at 150 m above the ground (or on command: VehicleExit
    /// mode 2) → 5 m/s descent, 8 m/s glide along the heading; touchdown → on foot (ACE rules again). No fall damage on a
    /// parachute landing (vertical speed ≤ 6 m/s); without the chute ACE's falling-damage formula applies.
    /// The empty vehicle goes derelict (glide, crash, despawn after 10 s — VehicleManager).
    /// Retail clients see the body fall and land through standard UpdatePositions; capable clients get Bail / Chute /
    /// Touchdown events and run the same model locally (scene3d/vehicle/fall_model.js), re-anchored on each event.
    /// </summary>
    public static class VehicleBailout
    {
        static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public const double Gravity = 9.8;
        public const double TerminalSpeed = 50.0;
        public const double HorizontalTau = 4.0;
        public const double ChuteAgl = 150.0;
        public const double ChuteSink = 5.0;
        public const double ChuteGlide = 8.0;
        public const double ChuteDecel = 15.0;
        public const double SafeLandingSpeed = 6.0;
        const double Dt = FlightModel.Dt;
        const double UpdatePositionHz = 10.0;

        public sealed class FallState
        {
            public Player Player;
            public uint Vehicle;
            public double X, Y, Z, Vx, Vy, Vz, Heading;
            public bool Chute;
            public double Acc, UpdAcc;
            public uint Steps;
            public DateTime StartedUtc = DateTime.UtcNow;
            public double StartAgl;
            /// <summary>The Falling motion went out for this fall (vehicle_fall_motion): Ready follows at its end.</summary>
            public bool FallMotionSent;
        }

        /// <summary>
        /// `vehicle_fall_motion` (default off): the falling body is broadcast in the retail airborne motion,
        /// MotionCommand.Falling (0x40000015) — the one motion retail plays for every body off the ground, jumping or
        /// falling (CMotionInterp::apply_interpreted_movement, acclient.c:344193) — and back to Ready when the fall
        /// ends (touchdown, logout, teleport). Standard UpdateMotion messages only: every client shows it, retail and
        /// non-capable ones included, and a client that first sees the faller mid-fall gets it in the CreateObject
        /// (CurrentMotionState). Off: the bail broadcasts Ready only (VehicleManager.Unseat), as before.
        /// </summary>
        public static bool FallMotion => PropertyManager.GetBool("vehicle_fall_motion", false).Item;

        static void BroadcastFallMotion(Player p, MotionCommand command)
        {
            var motion = new Motion(MotionStance.NonCombat, command);
            p.CurrentMotionState = motion;
            p.EnqueueBroadcastMotion(motion);
        }

        /// <summary>The fall is over: Ready again for everyone (never on a corpse: its Dead motion stands).</summary>
        static void EndFallMotion(FallState f)
        {
            var p = f.Player;
            if (!f.FallMotionSent || p == null || p.IsDead)
                return;
            f.FallMotionSent = false;
            BroadcastFallMotion(p, MotionCommand.Ready);
        }

        // concurrent: IsFalling is read from landblock-group threads (damage / collision guards), and a teleport's unseat
        // (Cancel) may run on one; a plain Dictionary read during a world-thread write can throw or loop
        static readonly ConcurrentDictionary<uint, FallState> falls = new ConcurrentDictionary<uint, FallState>();
        static readonly Stopwatch clock = Stopwatch.StartNew();
        static double last;

        public static int Count => falls.Count;

        public static bool IsFalling(Player player) => player != null && falls.ContainsKey(player.Guid.Full);

        static double MoveToward(double cur, double target, double maxDelta) => FlightModel.MoveToward(cur, target, maxDelta);

        /// <summary>One step of the fall model (mirrored by the client's fall_model.js).</summary>
        public static void StepFall(ref double x, ref double y, ref double z, ref double vx, ref double vy, ref double vz,
            double heading, bool chute, double dt)
        {
            if (!chute)
            {
                vz -= Gravity * dt;
                if (vz < -TerminalSpeed) vz = -TerminalSpeed;
                var k = Math.Exp(-dt / HorizontalTau);
                vx *= k;
                vy *= k;
            }
            else
            {
                vz = MoveToward(vz, -ChuteSink, ChuteDecel * dt);
                vx = MoveToward(vx, Math.Sin(heading) * ChuteGlide, ChuteDecel * 0.5 * dt);
                vy = MoveToward(vy, Math.Cos(heading) * ChuteGlide, ChuteDecel * 0.5 * dt);
            }
            bool isDericost = y >= Vehicle.DericostYOffset;
            x = VehicleManager.ClampBodyX(x + vx * dt);
            y = VehicleManager.ClampBodyY(y + vy * dt, isDericost);
            z += vz * dt;
        }

        public static void Bail(Vehicle v, Player player)
        {
            var seat = v.SeatPosition(0);
            var (sx, sy, sz) = Vehicle.ToGlobal(seat);
            // inside the safe landblock 1..253 bounds (row/col 0 and 254 cannot load adjacents)
            bool isDericost = VehicleManager.IsDericostCell(seat.Cell) || sy >= Vehicle.DericostYOffset;
            sx = VehicleManager.ClampBodyX(sx);
            sy = VehicleManager.ClampBodyY(sy, isDericost);
            var vel = v.WorldVelocity();
            var heading = v.State.Heading;
            VehicleManager.Unseat(v, player, placeOnGround: false);
            var g = VehicleTerrain.Ground(sx, sy);
            var f = new FallState
            {
                Player = player, Vehicle = v.Guid.Full, X = sx, Y = sy, Z = sz, Vx = vel.X, Vy = vel.Y, Vz = vel.Z,
                Heading = heading, StartAgl = double.IsNaN(g) ? 0 : sz - g,
            };
            falls[player.Guid.Full] = f;
            VehicleManager.MarkAirborne(player, true); // a crash mid-fall: the login puts the body on the ground
            // after Unseat's Ready: the airborne motion for every client (vehicle_fall_motion, default off)
            if (FallMotion)
            {
                BroadcastFallMotion(player, MotionCommand.Falling);
                f.FallMotionSent = true;
            }
            // Value = the vehicle's heading at the bail: the chute glides along it (the client needs the same number)
            VehicleManager.BroadcastEvent(v, VehicleEventKind.Bail, player.Guid.Full, (float)heading, seat, player);
            log.Info($"[VEHICLE] {player.Name} bailed out of {v.Name} 0x{v.Guid.Full:X8} at {f.StartAgl:0} m AGL");
        }

        /// <summary>VehicleExit mode 2 while falling: open the parachute now.</summary>
        public static void OpenChute(Player player)
        {
            if (!falls.TryGetValue(player.Guid.Full, out var f) || f.Chute)
                return;
            OpenChute(f);
        }

        static void OpenChute(FallState f)
        {
            f.Chute = true;
            var pos = Vehicle.ToPosition(f.X, f.Y, f.Z, Vehicle.YawOnly(f.Heading));
            var v = VehicleManager.Get(f.Vehicle);
            if (v != null && !v.IsDestroyed && v.PhysicsObj != null)
                VehicleManager.BroadcastEvent(v, VehicleEventKind.Chute, f.Player.Guid.Full, (float)f.Vz, pos, f.Player);
            else
                VehicleManager.SendEventTo(f.Player, f.Vehicle, VehicleEventKind.Chute, (float)f.Vz, pos);
        }

        public static void Tick()
        {
            var now = clock.Elapsed.TotalSeconds;
            var elapsed = Math.Min(0.5, now - last);
            last = now;
            if (falls.Count == 0)
                return;
            List<FallState> done = null;
            foreach (var f in falls.Values)
            {
                var p = f.Player;
                if (p == null || p.PhysicsObj == null || p.IsLoggingOut)
                {
                    (done ??= new List<FallState>()).Add(f);
                    continue;
                }
                f.Acc += elapsed;
                var landed = false;
                while (f.Acc >= Dt && !landed)
                {
                    f.Acc -= Dt;
                    StepFall(ref f.X, ref f.Y, ref f.Z, ref f.Vx, ref f.Vy, ref f.Vz, f.Heading, f.Chute, Dt);
                    f.Steps++;
                    var g = VehicleTerrain.Ground(f.X, f.Y);
                    if (!double.IsNaN(g))
                    {
                        if (!f.Chute && f.Z - g <= ChuteAgl)
                            OpenChute(f);
                        if (f.Z <= g)
                        {
                            f.Z = g;
                            landed = true;
                        }
                    }
                }
                var pos = Vehicle.ToPosition(f.X, f.Y, f.Z + (landed ? 0.05 : 0), Vehicle.YawOnly(f.Heading));
                VehicleManager.MoveBody(p, pos);
                if (landed)
                {
                    Land(f, pos);
                    (done ??= new List<FallState>()).Add(f);
                    continue;
                }
                f.UpdAcc += elapsed * UpdatePositionHz;
                if (f.UpdAcc >= 1.0)
                {
                    f.UpdAcc = Math.Min(f.UpdAcc - 1.0, 1.0);
                    // to everyone else: the capable client of the falling player runs the model itself
                    p.EnqueueBroadcast(false, new GameMessageVehicleUpdatePosition(p, new Vector3((float)f.Vx, (float)f.Vy, (float)f.Vz), false));
                }
            }
            if (done != null)
                foreach (var f in done)
                    falls.TryRemove(f.Player?.Guid.Full ?? 0, out _);
        }

        static void Land(FallState f, Position pos)
        {
            var p = f.Player;
            VehicleManager.MarkAirborne(p, false);
            var impact = -f.Vz;
            VehicleManager.PlaceBody(p, pos);
            if (!f.Chute && impact > SafeLandingSpeed)
            {
                // ACE's falling-damage formula (Player.HandleFallingDamage): overspeed beyond a jump's velocity
                var jumpVelocity = 11.25434;
                var overspeed = jumpVelocity - impact + 4.5;
                var ratio = -overspeed / jumpVelocity;
                if (ratio > 0)
                    p.TakeDamage_Falling((float)(ratio * 87.293810));
            }
            EndFallMotion(f); // back to Ready (after the damage: a body the landing killed keeps its Dead motion)
            var v = VehicleManager.Get(f.Vehicle);
            if (v != null && !v.IsDestroyed && v.PhysicsObj != null)
                VehicleManager.BroadcastEvent(v, VehicleEventKind.Touchdown, p.Guid.Full, (float)impact, pos, p);
            else
                VehicleManager.SendEventTo(p, f.Vehicle, VehicleEventKind.Touchdown, (float)impact, pos);
            log.Info($"[VEHICLE] {p.Name} touched down at {impact:0.0} m/s (chute={f.Chute}) after {f.Steps / 30.0:0.0} s from {f.StartAgl:0} m AGL");
        }

        /// <summary>Logout while falling: put the body on the ground under it now (never saved in the air).</summary>
        public static void LandNow(Player player)
        {
            if (!falls.TryGetValue(player.Guid.Full, out var f))
                return;
            var g = VehicleTerrain.Ground(f.X, f.Y);
            f.Z = double.IsNaN(g) ? f.Z : g;
            f.Vz = -ChuteSink;
            f.Chute = true;
            Land(f, Vehicle.ToPosition(f.X, f.Y, f.Z + 0.05, Vehicle.YawOnly(f.Heading)));
            falls.TryRemove(player.Guid.Full, out _);
        }

        /// <summary>
        /// A teleport while falling ends the fall (the teleport places the body). The capable faller gets a Touchdown
        /// with no placement (cell 0, value -1): its client ends the fall twin and releases the seat lock (the wasm only
        /// snaps to a non-zero cell), instead of holding the body in the air until its own bound — the client's bound
        /// is long now (up to ~20 min for a 5 km bail). With vehicle_fall_motion the body is back in Ready before the
        /// teleport re-creates it at the destination.
        /// </summary>
        public static void Cancel(Player player)
        {
            if (player == null || !falls.TryGetValue(player.Guid.Full, out var f))
                return;
            falls.TryRemove(player.Guid.Full, out _);
            VehicleManager.MarkAirborne(player, false);
            EndFallMotion(f);
            VehicleManager.SendEventTo(player, f.Vehicle, VehicleEventKind.Touchdown, -1f, new Position());
        }

        public static string Report() => $"falling: {falls.Count}";
    }
}
