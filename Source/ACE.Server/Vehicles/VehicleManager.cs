using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Text;

using log4net;

using ACE.Database;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.GameEvent.Events;
using ACE.Server.Network.GameMessages;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Physics;
using ACE.Server.WorldObjects;

using Position = ACE.Entity.Position;

namespace ACE.Server.Vehicles
{
    /// <summary>
    /// The vehicle registry and simulation ("what is coming at the server", DESIGN.md §4.2).
    ///
    /// Ticked from WorldManager.UpdateGameWorld right BEFORE LandblockManager.Tick, on the world thread, so vehicles and
    /// their pilots are placed before landblock physics and visibility run. Fixed 30 Hz steps (accumulator, catch-up
    /// capped). Everything here runs on the world thread: game-action handlers (inbound queue), the tick and the
    /// in-game commands. Behind the vehicles_enabled server property: off = no vehicle can be spawned and every HBV1
    /// action is ignored.
    /// </summary>
    public static class VehicleManager
    {
        static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public const ushort SimHz = FlightModel.SimHz;
        const double Dt = FlightModel.Dt;
        const int MaxStepsPerTick = 8;
        /// <summary>VehicleState rates (DESIGN §5): pilot 20 Hz, capable observers 10 Hz; standard UpdatePosition 10 Hz.</summary>
        const double PilotStateHz = 20.0, ObserverStateHz = 10.0, UpdatePositionHz = 10.0;
        const double BoardDistance = 8.0;
        const double InputTimeoutSeconds = 3.0;
        const double CrashedDespawnSeconds = 10.0;
        /// <summary>A vehicle tick longer than this is a world-thread stall caused by a vehicle (M3 criterion: none).</summary>
        const double StallWarnMs = 50.0;

        static readonly Dictionary<uint, Vehicle> vehicles = new Dictionary<uint, Vehicle>();
        /// <summary>player guid → (vehicle guid, seat)</summary>
        // concurrent: IsSeated is read from landblock-group threads (Player.TakeDamage, tracking, the spell-collision guard)
        static readonly ConcurrentDictionary<uint, (uint vehicle, int seat)> seated = new ConcurrentDictionary<uint, (uint, int)>();
        /// <summary>Seated pilots / fallers who died (Player.OnDeath, any thread): unseated / landed on the world thread.</summary>
        static readonly ConcurrentQueue<Player> deaths = new ConcurrentQueue<Player>();
        /// <summary>World ticks run (weapon candidate caching).</summary>
        public static long TickNumber;
        /// <summary>Property reads cached once per world tick (PropertyManager allocates per call).</summary>
        public static bool GunPlayersThisTick;
        static bool retailChatThisTick;
        static double highBandThisTick, derelictHighThisTick;
        /// <summary>A parked vehicle nobody has sat in for this long despawns (DESIGN §4.3: the demo vehicle does not linger).</summary>
        const double IdleParkedDespawnMinutes = 10.0;
        static readonly Stopwatch clock = Stopwatch.StartNew();
        static double lastTickSeconds;

        // global counters
        public static long TotalSteps, TotalLandblockLoads, BackPressureEvents;
        public static double LastTickMicros, MaxTickMicros;

        public static bool? EnabledOverride;
        public static bool Enabled => EnabledOverride ?? PropertyManager.GetBool("vehicles_enabled", false).Item;
        public static float SpeedCap => EnabledOverride.HasValue ? 69.0f : (float)PropertyManager.GetDouble("vehicle_speed_cap", 69.0).Item;
        // the flight-experience high band (2026-11-01); all 0 = off
        public static double CeilingAglOverride => EnabledOverride.HasValue ? 0.0 : PropertyManager.GetDouble("vehicle_ceiling_agl", 0.0).Item;
        public static double ClimbMaxOverride => EnabledOverride.HasValue ? 0.0 : PropertyManager.GetDouble("vehicle_climb_max", 0.0).Item;
        public static double DerelictHighAgl => PropertyManager.GetDouble("vehicle_derelict_high_agl", 0.0).Item;
        public static double HighBandAgl => PropertyManager.GetDouble("vehicle_high_band_agl", 0.0).Item;
        const double DerelictHighDespawnSeconds = 30.0;
        /// <summary>First-sight radius for seated pilots (M3; 112.5 = ACE's own). Landmarks only beyond 112.5 m.</summary>
        public static float SightRadius => SafeGetSightProperty("vehicle_sight_radius", 112.5);

        private static float SafeGetSightProperty(string key, double fallback)
        {
            try
            {
                return (float)Math.Max(Physics.Common.ObjectMaint.InitialClamp_Dist, PropertyManager.GetDouble(key, fallback).Item);
            }
            catch
            {
                return (float)Math.Max(Physics.Common.ObjectMaint.InitialClamp_Dist, fallback);
            }
        }

        /// <summary>Body placement bounds: landblocks 1..253 (the edge rows cannot load their adjacents).</summary>
        public const double BodyEdgeMin = 192.0 + 1.0, BodyEdgeMax = 254.0 * 192.0 - 1.0;

        public static bool IsDericostCell(uint cell) => Physics.Common.LandDefs.IsDericostCell(cell);

        public static double ClampBodyX(double gx) => Math.Clamp(gx, BodyEdgeMin, BodyEdgeMax);

        public static double ClampBodyY(double gy, bool isDericost)
        {
            var yOff = isDericost ? Vehicle.DericostYOffset : 0.0;
            return Math.Clamp(gy, BodyEdgeMin + yOff, BodyEdgeMax + yOff);
        }

        public static double ClampBodyY(double gy) => ClampBodyY(gy, gy >= Vehicle.DericostYOffset);

        /// <summary>vehicle_observer_sight_radius (default 0 = off): the first-sight radius of a capable client on foot.</summary>
        public static float ObserverSightRadius => SafeGetSightProperty("vehicle_observer_sight_radius", 0.0);

        /// <summary>The on-foot sight radius for this player: the observer radius for a capable (observe) session, else ACE's.</summary>
        public static float OnFootSightRadius(Player player) =>
            player?.Session != null && (player.Session.VehicleCapabilities & VehicleWire.CapObserve) != 0 ? ObserverSightRadius : Physics.Common.ObjectMaint.InitialClamp_Dist;

        public static int Count => vehicles.Count;
        public static IEnumerable<Vehicle> All => vehicles.Values;

        public static Vehicle Get(uint guid) => vehicles.TryGetValue(guid, out var v) ? v : null;

        public static void RegisterForTesting(Vehicle v)
        {
            if (v != null) vehicles[v.Guid.Full] = v;
        }

        public static void UnregisterForTesting(uint guid)
        {
            vehicles.Remove(guid);
        }

        public static void SetSeatedForTesting(Player player, Vehicle v, int seat)
        {
            if (player != null && v != null)
            {
                seated[player.Guid.Full] = (v.Guid.Full, seat);
                if (seat >= 0 && seat < v.SeatOccupants.Length)
                    v.SeatOccupants[seat] = player.Guid.Full;
            }
        }

        public static void ClearSeatedForTesting(Player player)
        {
            if (player != null)
                seated.TryRemove(player.Guid.Full, out _);
        }

        public static void StepVehicleForTesting(Vehicle v, Player pilot) => StepVehicle(v, pilot);
        public static void ProcessDeathsForTesting() => ProcessDeaths();

        public static Action<WorldObject, LandblockId, LandblockId> AuxLandblockChangedObserverForTesting;

        public static bool IsSeated(Player player) => player != null && seated.ContainsKey(player.Guid.Full);

        public static Vehicle VehicleOf(Player player) =>
            player != null && seated.TryGetValue(player.Guid.Full, out var s) ? Get(s.vehicle) : null;

        public static Player OccupantOf(Vehicle v, int seat)
        {
            if (v == null || seat < 0 || seat >= v.SeatOccupants.Length) return null;
            var guid = v.SeatOccupants[seat];
            if (guid == 0) return null;
            var p = PlayerManager.GetOnlinePlayer(guid);
            if (p == null || p.PhysicsObj == null || p.IsLoggingOut || p.IsDead)
                return null;
            return p;
        }

        public static bool HasCap(Session session, uint cap) => session != null && (session.VehicleCapabilities & cap) != 0;

        // ================================================================ tick

        public static void Tick()
        {
            LandblockManager.WorldThreadId = Environment.CurrentManagedThreadId;
            CoWindowWorstMs = 0;
            CoWindowWorstDesc = "";
            if (!warmupStarted && Enabled)
                StartWarmup();
            VehicleStreaming.ResetBringUpBudget();
            VehicleStreaming.BeginTick();
            TickNumber++;
            VehicleStreaming.RefreshFlags();
            InVehicleTick = true;
            try
            {
                ProcessDeaths();
                if (vehicles.Count > 0 || VehicleOrdnance.InFlight > 0)
                {
                    GunPlayersThisTick = VehicleWeapons.GunHitsPlayers;
                    retailChatThisTick = RetailChat;
                    highBandThisTick = HighBandAgl;
                    derelictHighThisTick = DerelictHighAgl;
                }
                // bombs outlive their vehicle: stepped even when none is left
                VehicleOrdnance.Tick();
                TickInner();
            }
            finally
            {
                InVehicleTick = false;
            }
        }

        public static void Tick(double elapsed)
        {
            if (!double.IsFinite(elapsed) || elapsed <= 0.0) return;
            AirDefense.AirDefenseManager.Tick(elapsed);
            Deployables.DeployableManager.Tick(elapsed);
        }

        /// <summary>True on the world thread while VehicleManager.Tick runs (landblock loads then are vehicle-caused).</summary>
        public static bool InVehicleTick;

        static void TickInner()
        {
            var now = clock.Elapsed.TotalSeconds;
            var elapsed = now - lastTickSeconds;
            lastTickSeconds = now;
            if (!double.IsFinite(elapsed) || elapsed < 0.0) elapsed = 0.0;
            else if (elapsed > 5.0) elapsed = 5.0;

            AirDefense.AirDefenseManager.Tick(elapsed);
            Deployables.DeployableManager.Tick(elapsed);

            if (vehicles.Count == 0)
                return;

            var sw = Stopwatch.StartNew();
            var speedCap = SpeedCap;
            List<(Vehicle v, string why)> despawn = null;

            foreach (var v in vehicles.Values)
            {
                if (v.IsDestroyed || (v.PhysicsObj == null && !v.IsAutonomousLogistics))
                {
                    (despawn ??= new List<(Vehicle, string)>()).Add((v, v.IsDestroyed ? "world object destroyed" : "physics object gone"));
                    continue;
                }
                v.VCap = v.BackPressure ? Math.Min(speedCap, v.BackPressureCap) : speedCap;
                var loads0 = v.Costs.LandblockLoads;
                var gcPause0 = GC.GetTotalPauseDuration();
                var gc2Count0 = GC.CollectionCount(2);
                var tv = Stopwatch.GetTimestamp();
                TickVehicle(v, elapsed);
                var ms = (Stopwatch.GetTimestamp() - tv) * 1000.0 / Stopwatch.Frequency;
                if (ms > v.Costs.TickMsMax) v.Costs.TickMsMax = ms;
                if (ms > StallWarnMs)
                {
                    v.Costs.Stalls50++;
                    log.Warn($"[VEHICLE][STALL] {v.Name} 0x{v.Guid.Full:X8} tick took {ms:0.0} ms (landblock loads {v.Costs.LandblockLoads - loads0}, last load {v.Costs.LastLoadMs:0.0} ms, relocate {v.Costs.LastRelocateMs:0.0} ms; " +
                        $"phases: vehicle {v.Costs.PhaseVehicleMs:0.0}, pilot {v.Costs.PhasePilotMs:0.0} (reloc+monsters {v.Costs.PhasePilotRelocMonstersMs:0.0}; last visibility gather+admit {VisLastHandleMs:0.0} / CreateObjects {VisLastEnqueueMs:0.0} for {VisLastNew}; worst object this tick {CoWindowWorstMs:0.0} ms {CoWindowWorstDesc}; lock waits max {LandblockManager.LockWaitMaxMs:0.0} ms {LandblockManager.LockWaitMaxWhat}), send {v.Costs.PhaseSendMs:0.0}, streaming {v.Costs.PhaseStreamMs:0.0} ms; GC pauses during the tick {(GC.GetTotalPauseDuration() - gcPause0).TotalMilliseconds:0.0} ms, gen2 +{GC.CollectionCount(2) - gc2Count0}) at {v.Location.ToLOCString()}");
                }
                if (v.State.Mode == VehicleMode.Crashed && (DateTime.UtcNow - v.ModeSinceUtc).TotalSeconds >= CrashedDespawnSeconds)
                    (despawn ??= new List<(Vehicle, string)>()).Add((v, "crashed"));
                else if (v.State.Mode == VehicleMode.Derelict && IsDerelictHigh(v))
                    (despawn ??= new List<(Vehicle, string)>()).Add((v, "derelict high"));
                else if (!v.IsAutonomousLogistics && v.IsParked && v.IsEmpty && (DateTime.UtcNow - v.EmptySinceUtc).TotalMinutes >= IdleParkedDespawnMinutes)
                    (despawn ??= new List<(Vehicle, string)>()).Add((v, "idle parked"));
            }

            if (despawn != null)
                foreach (var (v, why) in despawn)
                {
                    if (why != "crashed" && why != "derelict high" && why != "idle parked")
                        log.Warn($"[VEHICLE] {v.Name} 0x{v.Guid.Full:X8}: {why} outside VehicleManager — despawning");
                    Despawn(v, why);
                }

            LastTickMicros = sw.Elapsed.TotalMilliseconds * 1000.0;
            if (LastTickMicros > MaxTickMicros) MaxTickMicros = LastTickMicros;
        }

        /// <summary>Height above the ground under the vehicle (NaN off the map).</summary>
        static double Agl(Vehicle v) => v.State.Z - VehicleTerrain.Ground(v.State.X, v.State.Y);

        public static double AglOf(Vehicle v) => Agl(v);

        /// <summary>
        /// vehicle_derelict_high_agl (flight experience): an empty vehicle left high in the air (its pilot bailed out of the
        /// high band) glides down at idle for many minutes — ~13 min and ~25 km from 5 km up — loading a 3×3 of landblocks
        /// at every crossing for nobody. Above the threshold it despawns 30 s after it went derelict (it is a dot by then).
        /// </summary>
        static bool IsDerelictHigh(Vehicle v)
        {
            var band = derelictHighThisTick;
            if (band <= 0 || (DateTime.UtcNow - v.ModeSinceUtc).TotalSeconds < DerelictHighDespawnSeconds)
                return false;
            var agl = Agl(v);
            return !double.IsNaN(agl) && agl > band;
        }

        /// <summary>vehicle_high_band_agl (flight experience): the pilot is above the band where the ground matters.</summary>
        public static bool InHighBand(Vehicle v)
        {
            var band = highBandThisTick;
            if (band <= 0)
                return false;
            var agl = Agl(v);
            return !double.IsNaN(agl) && agl > band;
        }

        /// <summary>
        /// The flight-experience high band (2026-11-01): vehicle_ceiling_agl / vehicle_climb_max replace the profile's
        /// ceiling and climb rate for vehicles spawned from now on (0 = the profile's own). The profile travels to capable
        /// clients in VehicleProfileMsg, so their predictors integrate with exactly the same numbers.
        /// </summary>
        static void ApplyEnvelopeOverrides(VehicleProfile p)
        {
            var ceiling = CeilingAglOverride;
            if (ceiling > 0)
                p.CeilingAgl = (float)Math.Clamp(ceiling, p.FloorAgl + 10.0, 20000.0);
            var climb = ClimbMaxOverride;
            if (climb > 0)
                p.ClimbMax = (float)Math.Clamp(climb, 1.0, 200.0);
        }

        /// <summary>A piloted vehicle steps only on the pilot's inputs: after this long without any, it steps on its own.</summary>
        const double StarvationSeconds = 2.5;
        /// <summary>Steps owed beyond this are forgiven (the pilot's client runs slower than real time).</summary>
        const int MaxStepDebt = 150;
        const int MaxCatchUpPerTick = 10;

        static void TickVehicle(Vehicle v, double elapsed)
        {
            v.StepAccumulator += elapsed;
            var budget = (int)(v.StepAccumulator / Dt);
            v.StepAccumulator -= budget * Dt;
            if (budget > MaxStepsPerTick)
            {
                // a world-thread stall: the steps beyond the cap are owed, not lost (they are repaid as catch-up)
                v.StepDebt += budget - MaxStepsPerTick;
                budget = MaxStepsPerTick;
            }

            var pilot = PilotOf(v);
            var ran = 0;
            if (pilot == null || v.State.Mode == VehicleMode.Derelict || v.State.Mode == VehicleMode.Crashed)
            {
                // nobody flying: real-time steps, a stall's excess is simply skipped
                for (var i = 0; i < budget; i++) { StepVehicle(v, pilot); ran++; }
                v.StepDebt = 0;
            }
            else
            {
                // Input-driven (decisions log #15): the server's state after step N is a function of the pilot's inputs
                // up to N only, so the pilot's prediction stays exact. A step whose input has not arrived is STALLED and
                // owed; it is repaid (up to 3 extra per tick) once the input is there. A client silent for a second
                // gets real-time steps on its last input (and is re-anchored when it comes back).
                var now = DateTime.UtcNow;
                var starving = v.Input.Starving(now, StarvationSeconds);
                for (var i = 0; i < budget; i++)
                {
                    if (starving || v.Input.HasNext()) { StepVehicle(v, pilot); ran++; }
                    else { v.StepDebt++; v.Stalls++; }
                }
                var extra = 0;
                while (v.StepDebt > 0 && extra < MaxCatchUpPerTick && v.Input.HasNext())
                {
                    StepVehicle(v, pilot);
                    v.StepDebt--;
                    extra++;
                    ran++;
                    v.CatchUps++;
                }
                if (v.StepDebt > MaxStepDebt) v.StepDebt = MaxStepDebt;
                if (starving) v.StepDebt = 0;
            }
            // a vehicle keeps its own landblock loaded (ACE unloads landblocks without players after 5 min, which would
            // destroy a parked vehicle); refreshed every 5 s, this landblock only (no adjacents)
            if ((DateTime.UtcNow - v.KeepAliveUtc).TotalSeconds > 5)
            {
                v.KeepAliveUtc = DateTime.UtcNow;
                v.CurrentLandblock?.SetActive(true);
                if (v.HitchedTrailerGuid != 0)
                {
                    var tr = Deployables.DeployableManager.GetDeployable(v.HitchedTrailerGuid) as Deployables.SemiTrailerDeployable;
                    if (tr != null)
                    {
                        tr.CurrentLandblock?.SetActive(true);
                        if (tr.MountedContainerGuid != 0)
                        {
                            var mc = Deployables.DeployableManager.GetDeployable(tr.MountedContainerGuid) as Deployables.IsoContainerDeployable;
                            mc?.CurrentLandblock?.SetActive(true);
                        }
                        if (tr.TransferContainerGuid != 0 && tr.TransferContainerGuid != tr.MountedContainerGuid)
                        {
                            var tc = Deployables.DeployableManager.GetDeployable(tr.TransferContainerGuid) as Deployables.IsoContainerDeployable;
                            tc?.CurrentLandblock?.SetActive(true);
                        }
                        if (tr.StowedPalletJackGuid != 0)
                        {
                            var pj = Deployables.DeployableManager.GetDeployable(tr.StowedPalletJackGuid) as Deployables.PalletJackDeployable;
                            pj?.CurrentLandblock?.SetActive(true);
                        }
                    }
                }
            }

            // the landing rearm: parked RearmSeconds with anything spent → guns, rails and bomb stations full again
            if (v.IsParked)
            {
                if (v.ParkedSinceUtc == DateTime.MinValue)
                    v.ParkedSinceUtc = DateTime.UtcNow;
                else if (!v.FullyArmed && (DateTime.UtcNow - v.ParkedSinceUtc).TotalSeconds >= v.Profile.RearmSeconds)
                {
                    v.Rearm();
                    v.Costs.Rearms++;
                    BroadcastEvent(v, VehicleEventKind.Rearmed, v.Pilot, 0f);
                }
            }
            else
                v.ParkedSinceUtc = DateTime.MinValue;

            if (ran == 0)
                return;

            // a parked vehicle nobody sits in never moves: place it once, then only its (rarer) observer sends
            if (pilot == null && v.IsParked)
            {
                if (v.PlacedIdle)
                {
                    SendStates(v, null, ran);
                    return;
                }
                v.PlacedIdle = true;
            }
            else
                v.PlacedIdle = false;

            ApplyToWorld(v, pilot, ran);
            var ts = Stopwatch.GetTimestamp();
            VehicleStreaming.Tick(v, pilot);
            v.Costs.PhaseStreamMs = (Stopwatch.GetTimestamp() - ts) * 1000.0 / Stopwatch.Frequency;
            if (v.PendingUnseat != null)
            {
                var who = v.PendingUnseat;
                v.PendingUnseat = null;
                Unseat(v, who, placeOnGround: true);
            }
        }

        static void StepVehicle(Vehicle v, Player pilot)
        {
            var t0 = Stopwatch.GetTimestamp();
            var substituted = false;
            byte buttons = 0;
            var prevMode = v.State.Mode;

            if (v.Profile.Locomotion == 2)
            {
                GroundInput gu;
                if (pilot != null)
                {
                    var frame = v.Input.Next(out substituted);
                    gu = GroundInput.FromFrame(frame);
                    buttons = frame.Buttons;
                    if ((DateTime.UtcNow - v.Input.LastReceivedUtc).TotalSeconds > InputTimeoutSeconds)
                    {
                        gu.Throttle = 0; gu.Steer = 0;
                        buttons = 0;
                    }
                }
                else if (v.AutonomousGroundInput.HasValue)
                {
                    gu = v.AutonomousGroundInput.Value;
                    buttons = 0;
                }
                else
                {
                    // Driver exit auto-brake
                    gu = new GroundInput { Handbrake = true };
                    buttons = 0;
                }
                v.LastStepSubstituted = substituted;
                if (substituted && v.Input.Started) v.Costs.Corrections++;

                var trailer = v.HitchedTrailerGuid != 0
                    ? Deployables.DeployableManager.GetDeployable(v.HitchedTrailerGuid) as Deployables.SemiTrailerDeployable
                    : null;
                if (v.HitchedTrailerGuid != 0 && (trailer == null || trailer.IsDestroyed || trailer.IsPacked))
                {
                    v.HitchedTrailerGuid = 0;
                    v.TrailerHeading = 0f;
                    v.TrailerPitch = 0f;
                    v.TrailerFlags = 0;
                    v.TrailerState = default;
                    trailer = null;
                }

                v.GroundState.TowMassMul = trailer == null
                    ? TrailerKinematics.TowMassBobtail
                    : (trailer.MountedContainerGuid != 0 ? TrailerKinematics.TowMassLoaded : TrailerKinematics.TowMassEmptyChassis);

                if (trailer != null && trailer.IsSidelifter && trailer.SideliftPhase != SideliftPhase.Idle)
                {
                    if (gu.Throttle != 0.0 && pilot != null && (DateTime.UtcNow - trailer.LastDriveLockAlertUtc).TotalSeconds >= 2.0)
                    {
                        trailer.LastDriveLockAlertUtc = DateTime.UtcNow;
                        BroadcastEvent(v, VehicleEventKind.SideliftRefused, pilot.Guid.Full, (float)trailer.SideliftPhase, alsoTo: pilot, aux: (uint)SideliftRefusalReason.SequenceInProgress);
                        pilot.Session?.Network?.EnqueueSend(new GameMessageSystemChat("ISO 3874: Retract sidelifter outriggers and cranes before driving.", ChatMessageType.Broadcast));
                    }
                    gu.Throttle = 0.0;
                    gu.Handbrake = true;
                }

                var prevGroundFlags = v.GroundState.GroundFlags;
                GroundModel.Step(ref v.GroundState, in gu, v.GroundParams, VehicleTerrain.Sample, Dt);
                v.State = v.GroundState.ToFlightState();

                var curGroundFlags = v.GroundState.GroundFlags;
                if ((curGroundFlags & 0x10) != (prevGroundFlags & 0x10))
                    BroadcastEvent(v, VehicleEventKind.Headlights, v.Pilot, (curGroundFlags & 0x10) != 0 ? 1f : 0f, alsoTo: pilot);
                if ((prevGroundFlags & 0x20) == 0 && (curGroundFlags & 0x20) != 0)
                    BroadcastEvent(v, VehicleEventKind.Horn, v.Pilot, 1f, alsoTo: pilot);

                if (trailer != null)
                {
                    trailer.BrakeLights = (v.GroundState.GroundFlags & 0x02) != 0;
                    var spec = trailer.Spec;
                    var muLat = v.GroundState.LastMuLat > 0.0 ? v.GroundState.LastMuLat : 1.0;
                    TrailerKinematics.StepCoupled(
                        in v.GroundState,
                        ref v.TrailerState,
                        v.Profile.FifthWheelOffsetY,
                        v.Profile.FifthWheelOffsetZ,
                        v.GroundParams.Wheelbase,
                        muLat,
                        in spec,
                        SampleTrailerTerrainZ,
                        Dt);

                    trailer.SetWorldPose(v.TrailerState.X, v.TrailerState.Y, v.TrailerState.Z, v.TrailerState.Heading, v.TrailerState.Pitch, v.TrailerState.Bank);

                    if (trailer.MountedContainerGuid != 0)
                    {
                        var container = Deployables.DeployableManager.GetDeployable(trailer.MountedContainerGuid) as Deployables.IsoContainerDeployable;
                        if (container == null || container.IsDestroyed || container.IsPacked)
                        {
                            trailer.MountedContainerGuid = 0;
                            trailer.ContainerSlot = 0;
                            trailer.ContainerExplicitCenter = false;
                            trailer.TwistlockLocked = false;
                        }
                        else
                        {
                            trailer.SyncMountedContainerPose(container);
                        }
                    }

                    if (trailer.StowedPalletJackGuid != 0)
                    {
                        var jack = Deployables.DeployableManager.GetDeployable(trailer.StowedPalletJackGuid) as Deployables.PalletJackDeployable;
                        if (jack == null || jack.IsDestroyed || jack.IsPacked)
                            trailer.StowedPalletJackGuid = 0;
                        else
                            trailer.SyncStowedPalletJackPose(jack);
                    }

                    v.TrailerHeading = (float)v.TrailerState.Heading;
                    v.TrailerPitch = (float)v.TrailerState.Pitch;
                    v.TrailerFlags = trailer.ComputeTrailerFlags();
                }
            }
            else if (v.Profile.Locomotion == VehicleLocomotion.Marine)
            {
                MarineInput mu;
                if (pilot != null)
                {
                    var frame = v.Input.Next(out substituted);
                    mu = MarineInput.FromFrame(frame);
                    buttons = frame.Buttons;
                    if ((DateTime.UtcNow - v.Input.LastReceivedUtc).TotalSeconds > InputTimeoutSeconds)
                    {
                        mu.Throttle = 0.0;
                        mu.TargetRudderRad = 0.0;
                        mu.BowThruster = 0.0;
                        mu.SternThruster = 0.0;
                        buttons = 0;
                    }
                }
                else if (v.AutonomousMarineInput.HasValue)
                {
                    mu = v.AutonomousMarineInput.Value;
                    buttons = 0;
                }
                else
                {
                    mu = default;
                    buttons = 0;
                }
                v.LastStepSubstituted = substituted;
                if (substituted && v.Input.Started) v.Costs.Corrections++;

                MarineModel.Step(ref v.MarineState, in mu, v.MarineParams, VehicleTerrain.GetTerrainCodeAt, Dt);
                v.State = v.MarineState.ToFlightState();
                v.SyncBay06ReeferPower();
            }
            else
            {
                FlightInput u = default;
                if (v.State.Mode == VehicleMode.Derelict)
                    u = FlightInput.Derelict;
                else if (pilot != null)
                {
                    var frame = v.Input.Next(out substituted);
                    u = FlightInput.FromFrame(frame);
                    buttons = frame.Buttons;
                    if ((DateTime.UtcNow - v.Input.LastReceivedUtc).TotalSeconds > InputTimeoutSeconds)
                    {
                        // the pilot's client went quiet: level the wings, hold the throttle, never fire
                        u.Pitch = 0; u.Roll = 0; u.Yaw = 0; u.Fire = false; u.Boost = false;
                        buttons = 0;
                    }
                }
                v.LastStepSubstituted = substituted;
                if (substituted && v.Input.Started) v.Costs.Corrections++;

                FlightModel.Step(ref v.State, u, v.Params, v.VCap, VehicleTerrain.Ground);
            }
            v.SimStep++;

            if (pilot != null)
                VehicleWeapons.Step(v, pilot, buttons);
            else
            {
                v.FireAccumulator = 0;
                v.PrevButtons = 0;
                v.PendingHits.Clear();
            }

            // Milestone 3: Monster Ramming Combat & Kinetic Knockback (Features 27-30)
            if (v.Profile.Locomotion == VehicleLocomotion.Ground && pilot != null && Math.Abs(v.State.Speed) >= VehicleImpact.SpeedThreshold)
            {
                VehicleImpact.Step(v, pilot);
            }

            if (v.State.Mode != prevMode)
                OnModeChanged(v, prevMode, pilot);

            var micros = (Stopwatch.GetTimestamp() - t0) * 1_000_000.0 / Stopwatch.Frequency;
            v.Costs.Steps++;
            v.Costs.StepMicrosTotal += micros;
            if (micros > v.Costs.StepMicrosMax) v.Costs.StepMicrosMax = micros;
            TotalSteps++;
        }

        static void OnModeChanged(Vehicle v, int prevMode, Player pilot)
        {
            v.ModeSinceUtc = DateTime.UtcNow;
            var kind = v.State.Mode switch
            {
                VehicleMode.Flight when prevMode == VehicleMode.Takeoff => VehicleEventKind.Takeoff,
                VehicleMode.Parked => VehicleEventKind.Landed,
                VehicleMode.Crashed => VehicleEventKind.Crashed,
                _ => (VehicleEventKind)0,
            };
            if (kind != 0)
                BroadcastEvent(v, kind, pilot?.Guid.Full ?? 0, 0f);
            if (v.State.Mode == VehicleMode.Crashed)
                log.Info($"[VEHICLE] {v.Name} 0x{v.Guid.Full:X8} crashed at {v.VehiclePosition().ToLOCString()}");
            if (v.State.Mode == VehicleMode.Parked && v.ExitPending != 0)
            {
                var who = v.ExitPending;
                v.ExitPending = 0;
                if (pilot != null && pilot.Guid.Full == who)
                    v.PendingUnseat = pilot; // after this step's world placement (TickVehicle)
            }
        }

        // ================================================================ world placement

        /// <summary>Moves the vehicle object and its occupants after this tick's steps; fans out state messages.</summary>
        static void ApplyToWorld(Vehicle v, Player pilot, int steps)
        {
            var t0 = Stopwatch.GetTimestamp();
            MoveWorldObject(v, v.VehiclePosition());
            if (v.HitchedTrailerGuid != 0)
            {
                var trailer = Deployables.DeployableManager.GetDeployable(v.HitchedTrailerGuid) as Deployables.SemiTrailerDeployable;
                if (trailer != null && !trailer.IsDestroyed)
                {
                    MoveAuxWorldObject(trailer, trailer.Location, v);
                    if (trailer.MountedContainerGuid != 0)
                    {
                        var container = Deployables.DeployableManager.GetDeployable(trailer.MountedContainerGuid) as Deployables.IsoContainerDeployable;
                        if (container != null && !container.IsDestroyed)
                            MoveAuxWorldObject(container, container.Location, v);
                    }
                    if (trailer.StowedPalletJackGuid != 0)
                    {
                        var jack = Deployables.DeployableManager.GetDeployable(trailer.StowedPalletJackGuid) as Deployables.PalletJackDeployable;
                        if (jack != null && !jack.IsDestroyed)
                            MoveAuxWorldObject(jack, jack.Location, v);
                    }
                }
            }
            var t1 = Stopwatch.GetTimestamp();
            for (var i = 0; i < v.SeatOccupants.Length; i++)
            {
                var occ = (i == 0) ? pilot : OccupantOf(v, i);
                if (occ != null)
                    MoveOccupant(v, occ, v.SeatPosition(i));
            }
            var t2 = Stopwatch.GetTimestamp();
            SendStates(v, pilot, steps);
            var t3 = Stopwatch.GetTimestamp();
            double Ms(long a, long b) => (b - a) * 1000.0 / Stopwatch.Frequency;
            v.Costs.PhaseVehicleMs = Ms(t0, t1);
            v.Costs.PhasePilotMs = Ms(t1, t2);
            v.Costs.PhaseSendMs = Ms(t2, t3);
        }

        static void MoveWorldObject(Vehicle v, Position pos)
        {
            var prevLb = v.Location.Landblock;
            bool inOceanCorridor = v.State.Y >= LandblockManager.OceanCorridorYMin && v.State.Y < LandblockManager.OceanCorridorYMax;
            if (v.PhysicsObj == null)
            {
                v.Location = pos;
                return;
            }
            if (!inOceanCorridor && pos.Landblock != prevLb)
                EnsureLoaded(pos, v);
            v.Location = pos;
            v.PhysicsObj.set_current_pos(new Physics.Common.Position(pos));
            if (pos.Landblock != prevLb)
                Relocate(v, v);
        }

        public static void MoveAuxWorldObject(WorldObject wo, Position pos, Vehicle tractor)
        {
            if (wo == null || wo.IsDestroyed || pos == null) return;

            LandblockId prevLbId;
            bool hasPrevLb;
            if (wo.CurrentLandblock != null)
            {
                prevLbId = wo.CurrentLandblock.Id;
                hasPrevLb = true;
            }
            else if (wo is Deployables.DeployableBase dep && dep.PendingRelocateFromLandblock.HasValue)
            {
                prevLbId = dep.PendingRelocateFromLandblock.Value;
                hasPrevLb = true;
            }
            else if (wo.Location != null)
            {
                prevLbId = wo.Location.LandblockId;
                hasPrevLb = true;
            }
            else
            {
                prevLbId = default;
                hasPrevLb = false;
            }

            var lbChanged = !hasPrevLb || prevLbId != pos.LandblockId;
            if (lbChanged)
                AuxLandblockChangedObserverForTesting?.Invoke(wo, prevLbId, pos.LandblockId);

            if (lbChanged && tractor != null && tractor.PhysicsObj != null && wo.PhysicsObj != null)
                EnsureLoaded(pos, tractor);

            wo.Location = pos;
            if (wo.PhysicsObj != null)
                wo.PhysicsObj.set_current_pos(new Physics.Common.Position(pos));

            if (lbChanged && wo.PhysicsObj != null)
            {
                if (tractor != null && tractor.PhysicsObj != null)
                    Relocate(wo, tractor);
                else
                    LandblockManager.RelocateObjectForPhysics(wo, true);
            }

            if (wo is Deployables.DeployableBase depClear)
                depClear.PendingRelocateFromLandblock = null;
        }

        public static double SampleTrailerTerrainZ(double x, double y, double refZ)
        {
            var groundZ = VehicleTerrain.Ground(x, y);
            var bridge = VehicleColliderCache.GetBridgeSupport((float)x, (float)y, (float)refZ);
            if (bridge.Found)
                return bridge.DeckZ;
            return groundZ;
        }

        /// <summary>
        /// Loads the landblock of `pos` and its neighbours (what the relocation would load) up front: set_current_pos
        /// would otherwise load the landblock inside LScape.get_landcell, unaccounted. With vehicle_preload on they are
        /// normally loaded already.
        /// </summary>
        static void EnsureLoaded(Position pos, Vehicle v)
        {
            if (v.State.Y >= LandblockManager.OceanCorridorYMin && v.State.Y < LandblockManager.OceanCorridorYMax)
                return;
            var continent = IsDericostCell(pos.Cell) ? 1 : 0;
            var id = new LandblockId(pos.Cell);
            var lbx = id.LandblockX;
            var lby = id.LandblockY;
            var high = InHighBand(v);
            if (high)
            {
                if (LandblockManager.GetLoadedLandblock(continent, lbx, lby) != null)
                    return;
                var tHigh = Stopwatch.GetTimestamp();
                var lbHigh = LandblockManager.GetLandblock(id, false);
                var msHigh = (Stopwatch.GetTimestamp() - tHigh) * 1000.0 / Stopwatch.Frequency;
                if (lbHigh != null) lbHigh.VehicleOnly = true;
                v.Costs.LandblockLoads++;
                TotalLandblockLoads++;
                v.Costs.RecentLoads.Enqueue(DateTime.UtcNow);
                v.Costs.LoadsLast60s(DateTime.UtcNow);
                v.Costs.LoadMsTotal += msHigh;
                v.Costs.LastLoadMs = msHigh;
                if (msHigh > v.Costs.LoadMsMax) v.Costs.LoadMsMax = msHigh;
                return;
            }
            Span<bool> before = stackalloc bool[9];
            var missing = 0;
            for (var i = 0; i < 9; i++)
            {
                before[i] = LandblockManager.GetLoadedLandblock(continent, lbx + i / 3 - 1, lby + i % 3 - 1) != null;
                if (!before[i]) missing++;
            }
            // with off-thread preload a corridor landblock may still be loading on its background task: let it finish
            // there rather than loading it here (the relocation below would block on the landblock lock anyway)
            if (missing == 0)
                return;
            var t0 = Stopwatch.GetTimestamp();
            LandblockManager.GetLandblock(id, true);
            var ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            var loaded = 0;
            for (var i = 0; i < 9; i++)
            {
                if (before[i]) continue;
                var lb = LandblockManager.GetLoadedLandblock(continent, lbx + i / 3 - 1, lby + i % 3 - 1);
                if (lb == null) continue;
                lb.VehicleOnly = true;
                loaded++;
            }
            v.Costs.LandblockLoads += loaded;
            TotalLandblockLoads += loaded;
            for (var i = 0; i < loaded; i++) v.Costs.RecentLoads.Enqueue(DateTime.UtcNow);
            v.Costs.LoadsLast60s(DateTime.UtcNow); // prune
            v.Costs.LoadMsTotal += ms;
            v.Costs.LastLoadMs = ms;
            if (ms > v.Costs.LoadMsMax) v.Costs.LoadMsMax = ms;
        }

        /// <summary>
        /// The occupant's body is slaved to the seat (DESIGN §4.3): ACE's own player machinery follows unchanged —
        /// cell-change visibility (set_current_pos → handle_visible_cells), landblock relocation, monster awareness.
        /// No AutonomousPosition is processed for a seated player, so none of ACE's step checks apply here.
        /// </summary>
        static void MoveOccupant(Vehicle v, Player occ, Position seatPos)
        {
            var prevLb = occ.Location.Landblock;
            if (seatPos.Landblock != prevLb)
                EnsureLoaded(seatPos, v);
            // vehicle_high_band_agl: high above the ground (or climbing past 200 m AGL) the occupant sees by 3D distance
            // (no ground objects from hundreds of metres up) and wakes no monsters; set BEFORE set_current_pos so
            // enter_cell_server → handle_visible_cells uses 3D distance on the cell transition itself
            var high = InHighBand(v);
            var agl = Agl(v);
            var sight3d = high || (!double.IsNaN(agl) && agl > 200.0);
            if (occ.PhysicsObj != null)
            {
                if (occ.PhysicsObj.ObjMaint != null && occ.PhysicsObj.ObjMaint.Sight3D != sight3d)
                    occ.PhysicsObj.ObjMaint.Sight3D = sight3d;
                occ.PhysicsObj.set_current_pos(new Physics.Common.Position(seatPos));
            }
            occ.Location = seatPos;
            var tc = Stopwatch.GetTimestamp();
            if (seatPos.Landblock != prevLb)
                Relocate(occ, v);
            if (v.SimStep % 6 == 0 && !high && occ.PhysicsObj != null)
                occ.CheckMonsters();
            v.Costs.PhasePilotRelocMonstersMs = (Stopwatch.GetTimestamp() - tc) * 1000.0 / Stopwatch.Frequency;
        }

        static void Relocate(WorldObject wo, Vehicle v)
        {
            var wasLoaded = LandblockManager.IsLoaded(wo.Location.LandblockId);
            var continent = IsDericostCell(wo.Location.Cell) ? 1 : 0;
            var lbx = wo.Location.LandblockId.LandblockX;
            var lby = wo.Location.LandblockId.LandblockY;
            var loadAdj = !InHighBand(v);
            Span<bool> before = stackalloc bool[9];
            for (var i = 0; i < 9; i++)
                before[i] = LandblockManager.GetLoadedLandblock(continent, lbx + i / 3 - 1, lby + i % 3 - 1) != null;
            var t0 = Stopwatch.GetTimestamp();
            LandblockManager.RelocateObjectForPhysics(wo, loadAdj);
            for (var i = 0; i < 9; i++)
            {
                if (before[i]) continue;
                var lb = LandblockManager.GetLoadedLandblock(continent, lbx + i / 3 - 1, lby + i % 3 - 1);
                if (lb != null) lb.VehicleOnly = true;
            }
            v.Costs.LastRelocateMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            v.Costs.RelocateMsTotal += v.Costs.LastRelocateMs;
            v.Costs.Relocations++;
            if (v.Costs.LastRelocateMs > v.Costs.RelocateMsMax) v.Costs.RelocateMsMax = v.Costs.LastRelocateMs;
            if (!wasLoaded)
            {
                v.Costs.LandblockLoads++;
                v.Costs.RecentLoads.Enqueue(DateTime.UtcNow);
                v.Costs.LoadsLast60s(DateTime.UtcNow); // prune
                TotalLandblockLoads++;
            }
        }

        /// <summary>Retail indication (DESIGN §5, M5): seconds between two chat lines to the same standard client.</summary>
        const double RetailChatPerPlayerSeconds = 60.0;
        const float RetailChatRange = 250f;
        static readonly Dictionary<uint, DateTime> retailChatAt = new Dictionary<uint, DateTime>();
        public static bool RetailChat => PropertyManager.GetBool("vehicle_retail_chat", false).Item;

        /// <summary>
        /// A standard (non-capable) client near a flying vehicle gets one local system line a minute — standard chat,
        /// no new opcode. Capable clients draw the vehicle and never get it.
        /// </summary>
        static void RetailIndication(Vehicle v, List<Player> observers)
        {
            if (!retailChatThisTick || (v.State.Mode != VehicleMode.Flight && v.State.Mode != VehicleMode.Derelict))
                return;
            var now = DateTime.UtcNow;
            if ((now - v.RetailChatCheckUtc).TotalSeconds < 2)
                return;
            v.RetailChatCheckUtc = now;
            if (retailChatAt.Count > 4096)
                retailChatAt.Clear();
            foreach (var p in observers)
            {
                if (p.Session == null || HasCap(p.Session, VehicleWire.CapObserve) || VehicleOf(p) == v)
                    continue;
                if (p.Location.DistanceTo(v.Location) > RetailChatRange)
                    continue;
                if (retailChatAt.TryGetValue(p.Guid.Full, out var at) && (now - at).TotalSeconds < RetailChatPerPlayerSeconds)
                    continue;
                retailChatAt[p.Guid.Full] = now;
                var text = v.State.Mode == VehicleMode.Derelict
                    ? $"An empty {v.Name} drops out of the sky."
                    : $"A {v.Name} roars overhead.";
                p.Session.Network.EnqueueSend(new GameMessageSystemChat(text, ChatMessageType.Broadcast));
            }
        }

        static readonly List<Player> observerBuffer = new List<Player>();

        internal static (double x, double y, double z) GetObserverGlobalPosition(Player p)
        {
            var seatedVeh = VehicleOf(p);
            if (seatedVeh != null && !seatedVeh.IsDestroyed)
                return (seatedVeh.State.X, seatedVeh.State.Y, seatedVeh.State.Z);
            if (p?.Location != null)
                return Vehicle.ToGlobal(p.Location);
            return (0.0, 0.0, 0.0);
        }

        internal static void SyncOceanCorridorObservers(Vehicle v, double rangeM = 480.0)
        {
            if (v == null || v.IsDestroyed)
                return;

            bool isOceanOrDetached = v.PhysicsObj == null ||
                (v.State.Y >= LandblockManager.OceanCorridorYMin && v.State.Y < LandblockManager.OceanCorridorYMax);
            if (!isOceanOrDetached)
                return;

            double effectiveRange = Math.Max(rangeM, Math.Max(SightRadius, ObserverSightRadius));
            double rangeSq = effectiveRange * effectiveRange;
            double pruneSq = (effectiveRange + 50.0) * (effectiveRange + 50.0);

            try
            {
                VehicleStateMsg msg = null;
                foreach (var p in PlayerManager.GetAllOnline())
                {
                    if (p?.Session == null || p.Location == null || p.IsLoggingOut || VehicleOf(p) == v || !HasCap(p.Session, VehicleWire.CapObserve))
                        continue;

                    var (px, py, _) = GetObserverGlobalPosition(p);
                    double dx = px - v.State.X;
                    double dy = py - v.State.Y;
                    double dSq = dx * dx + dy * dy;

                    if (dSq <= rangeSq)
                    {
                        if (v.ProfileSentTo.Add(p.Guid.Full))
                        {
                            SendIntro(p, v);
                        }
                        else
                        {
                            msg ??= v.BuildStateMsg(false);
                            SendTo(v, p.Session, msg);
                        }
                    }
                    else if (dSq > pruneSq)
                    {
                        v.ProfileSentTo.Remove(p.Guid.Full);
                    }
                }
            }
            catch
            {
                // Headless unit test without initialized PlayerManager
            }
        }

        static void SendStates(Vehicle v, Player pilot, int steps)
        {
            v.PilotStateAcc += steps * PilotStateHz / SimHz;
            v.ObserverStateAcc += steps * ObserverStateHz / SimHz;
            v.UpdatePosAcc += steps * UpdatePositionHz / SimHz;

            bool isOceanOrDetached = v.PhysicsObj == null ||
                (v.State.Y >= LandblockManager.OceanCorridorYMin && v.State.Y < LandblockManager.OceanCorridorYMax);

            // the observers, gathered only on ticks that send to them (a reused buffer, no LINQ list per tick)
            var observers = observerBuffer;
            observers.Clear();
            if (!isOceanOrDetached && (v.ObserverStateAcc >= 1.0 || retailChatThisTick))
                v.PhysicsObj?.ObjMaint?.CopyKnownPlayersTo(observers);
            RetailIndication(v, observers);

            if (v.PilotStateAcc >= 1.0)
            {
                v.PilotStateAcc = Math.Min(v.PilotStateAcc - 1.0, 1.0);
                for (var i = 0; i < v.SeatOccupants.Length; i++)
                {
                    var occ = (i == 0) ? pilot : OccupantOf(v, i);
                    if (occ != null && HasCap(occ.Session, VehicleWire.CapObserve))
                    {
                        SendTo(v, occ.Session, v.BuildStateMsg(i == 0));
                    }
                }
            }

            if (v.ObserverStateAcc >= 1.0)
            {
                v.ObserverStateAcc = Math.Min(v.ObserverStateAcc - 1.0, 1.0);
                if (isOceanOrDetached)
                {
                    SyncOceanCorridorObservers(v);
                }
                else
                {
                    VehicleStateMsg msg = null;
                    foreach (var p in observers)
                    {
                        if (VehicleOf(p) == v || !HasCap(p.Session, VehicleWire.CapObserve)) continue;
                        msg ??= v.BuildStateMsg(false);
                        SendTo(v, p.Session, msg);
                    }
                }
            }

            if (v.UpdatePosAcc >= 1.0)
            {
                v.UpdatePosAcc = Math.Min(v.UpdatePosAcc - 1.0, 1.0);
                var vel = v.WorldVelocity();
                var grounded = v.State.Mode == VehicleMode.Parked || v.State.Mode == VehicleMode.Crashed;
                v.EnqueueBroadcast(new GameMessageVehicleUpdatePosition(v, vel, grounded));
                for (var i = 0; i < v.SeatOccupants.Length; i++)
                {
                    var occ = (i == 0) ? pilot : OccupantOf(v, i);
                    if (occ != null)
                        occ.EnqueueBroadcast(false, new GameMessageVehicleUpdatePosition(occ, vel, grounded));
                }
            }
        }

        public static void SendTo(Vehicle v, Session session, VehicleS2C msg)
        {
            var ev = new GameEventVehicle(session, msg);
            if (v != null)
            {
                v.Costs.BytesSent += ev.Data.Length;
                v.Costs.MessagesSent++;
            }
            session?.Network?.EnqueueSend(ev);
        }

        static readonly List<Player> broadcastBuffer = new List<Player>();

        static void BroadcastToCapable(Vehicle v, Func<VehicleS2C> build, Player alsoTo = null)
        {
            VehicleS2C msg = null;
            var alsoSent = false;
            var list = broadcastBuffer;
            list.Clear();
            v.PhysicsObj?.ObjMaint.CopyKnownPlayersTo(list);
            foreach (var p in list)
            {
                if (!HasCap(p.Session, VehicleWire.CapObserve)) continue;
                msg ??= build();
                SendTo(v, p.Session, msg);
                if (p == alsoTo) alsoSent = true;
            }
            list.Clear();
            if (alsoTo != null && !alsoSent && HasCap(alsoTo.Session, VehicleWire.CapObserve))
                SendTo(v, alsoTo.Session, msg ?? build());
        }

        /// <summary>
        /// A message for every capable player within `range` m (horizontal) of a point, plus `alsoTo` — for events that
        /// outlive their vehicle or land outside its observers' sight (a bomb's explosion).
        /// </summary>
        public static void BroadcastNear(Position at, double range, Player alsoTo, Func<VehicleS2C> build)
        {
            VehicleS2C msg = null;
            var (ax, ay, _) = Vehicle.ToGlobal(at);
            var alsoSent = false;
            foreach (var p in PlayerManager.GetAllOnline())
            {
                if (p?.Session == null || p.Location == null || !HasCap(p.Session, VehicleWire.CapObserve)) continue;
                var (px, py, _) = Vehicle.ToGlobal(p.Location);
                if (p != alsoTo && (px - ax) * (px - ax) + (py - ay) * (py - ay) > range * range) continue;
                msg ??= build();
                SendTo(null, p.Session, msg);
                if (p == alsoTo) alsoSent = true;
            }
            if (alsoTo != null && !alsoSent && HasCap(alsoTo.Session, VehicleWire.CapObserve))
                SendTo(null, alsoTo.Session, msg ?? build());
        }

        public static void BroadcastEvent(Vehicle v, VehicleEventKind kind, uint subject, float value, Position at = null, Player alsoTo = null,
            uint aux = 0, Vector3 velocity = default)
        {
            var pos = at ?? v.VehiclePosition();
            BroadcastToCapable(v, () => new VehicleEventMsg
            {
                Vehicle = v.Guid.Full, Kind = (uint)kind, Step = v.SimStep, Subject = subject,
                Cell = pos.Cell, Position = pos.Pos, Value = value, Aux = aux, Velocity = velocity,
            }, alsoTo ?? PilotOf(v));
        }

        public static void BroadcastFire(Vehicle v, VehicleFireMsg msg) => BroadcastToCapable(v, () => msg, PilotOf(v));

        static void BroadcastSeat(Vehicle v, int seat, Player alsoTo)
        {
            BroadcastToCapable(v, () => new VehicleSeatMsg
            {
                Vehicle = v.Guid.Full, Seat = (uint)seat, Occupant = v.SeatOccupants[seat],
                State = v.SeatOccupants[seat] != 0 ? VehicleSeatMsg.StateOccupied : VehicleSeatMsg.StateEmpty,
            }, alsoTo);
        }

        static void SendDeployableStateTo(Session session, WorldObject wo)
        {
            if (!HasCap(session, VehicleWire.CapObserve) || wo == null || wo.IsDestroyed)
                return;
            if (wo is Deployables.IsoContainerDeployable ic && !ic.IsPacked)
                SendTo(null, session, ic.CreateContainerStateMsg());
            else if (wo is Deployables.SemiTrailerDeployable st && !st.IsPacked)
                SendTo(null, session, st.CreateTrailerStateMsg());
            else if (wo is Deployables.PalletJackDeployable pj && !pj.IsPacked)
                SendTo(null, session, pj.CreatePalletJackStateMsg());
            else if (wo is Deployables.DeployableBase dep && !dep.IsPacked)
                SendTo(null, session, dep.CreateStateMsg());
            else if (wo is AirDefense.RadarStation rs)
                SendTo(null, session, rs.CreateStateMsg());
        }

        /// <summary>Profile + seats + current state, the first time a capable session sees a vehicle.</summary>
        static void SendIntro(Player player, Vehicle v)
        {
            var session = player.Session;
            if (!HasCap(session, VehicleWire.CapObserve))
                return;
            SendTo(v, session, v.Profile.ToMsg(v.Guid.Full, v.VCap > 0 ? v.VCap : SpeedCap, SimHz));
            for (var i = 0; i < v.SeatOccupants.Length; i++)
                SendTo(v, session, new VehicleSeatMsg
                {
                    Vehicle = v.Guid.Full,
                    Seat = (uint)i,
                    Occupant = v.SeatOccupants[i],
                    State = v.SeatOccupants[i] != 0 ? VehicleSeatMsg.StateOccupied : VehicleSeatMsg.StateEmpty
                });
            SendTo(v, session, v.BuildStateMsg(v.Pilot == player.Guid.Full));
            if (v.HitchedTrailerGuid != 0)
            {
                var trailer = Deployables.DeployableManager.GetDeployable(v.HitchedTrailerGuid) as Deployables.SemiTrailerDeployable;
                if (trailer != null && !trailer.IsDestroyed && !trailer.IsPacked)
                {
                    SendDeployableStateTo(session, trailer);
                    if (trailer.MountedContainerGuid != 0)
                        SendDeployableStateTo(session, Deployables.DeployableManager.GetDeployable(trailer.MountedContainerGuid));
                    if (trailer.TransferContainerGuid != 0 && trailer.TransferContainerGuid != trailer.MountedContainerGuid)
                        SendDeployableStateTo(session, Deployables.DeployableManager.GetDeployable(trailer.TransferContainerGuid));
                    if (trailer.StowedPalletJackGuid != 0)
                        SendDeployableStateTo(session, Deployables.DeployableManager.GetDeployable(trailer.StowedPalletJackGuid));
                }
            }
        }

        // wide-sight visibility cost (PhysicsObj.enter_cell_server for a pilot): the last and the worst call
        public static double VisLastHandleMs, VisLastEnqueueMs, VisMaxHandleMs, VisMaxEnqueueMs;
        public static int VisLastNew, VisMaxNew;
        public static long VisCalls;

        public static void NoteVisibilityCost(double handleMs, double enqueueMs, int newlyVisible)
        {
            VisCalls++;
            VisLastHandleMs = handleMs;
            VisLastEnqueueMs = enqueueMs;
            VisLastNew = newlyVisible;
            if (handleMs > VisMaxHandleMs) VisMaxHandleMs = handleMs;
            if (enqueueMs > VisMaxEnqueueMs) VisMaxEnqueueMs = enqueueMs;
            if (newlyVisible > VisMaxNew) VisMaxNew = newlyVisible;
        }

        static bool warmupStarted;
        public static double WarmupMs = double.NaN;

        /// <summary>
        /// One-time costs a pilot would otherwise pay on the world thread, run off-thread once vehicles are enabled:
        /// HouseCell's static tables (~13,900 entries, ONE huge static constructor: 144 ms idle, 300-950 ms under load —
        /// the first villa / mansion CreateObject evaluates House.RootGuid; benches m3-e/f/g stalled on it at 0xBCAD).
        /// Vanilla ACE pays the same cost for the first player who sees a villa or mansion.
        /// </summary>
        /// <summary>
        /// The armament's first use cost 75-85 ms on the world thread (bench armament-a, 2026-11-02): the rails' war spell and the
        /// bombs' fireball spell loaded from the world DB (Spell → DatabaseManager.World), their projectile weenies fetched, and
        /// the weapon / ordnance code JIT-compiled at the first salvo, launch and explosion. Done here, off the world thread.
        /// </summary>
        static void WarmArmament()
        {
            var sw = Stopwatch.StartNew();
            var spells = new HashSet<uint> { 85 }; // VehicleOrdnance's fireball (Flame Bolt VI)
            var profile = VehicleProfile.HellcatDemo();
            foreach (var x in profile.WeaponExt)
                if (x.SpellId != 0) spells.Add(x.SpellId);
            foreach (var id in spells)
            {
                var sp = VehicleWeapons.GetSpell(id);
                if (sp == null || sp.NotFound || sp.Wcid == 0)
                    continue;
                // the projectile's weenie and the physics of its model (the fireball builds 7 of them at once)
                var w = DatabaseManager.World.GetCachedWeenie(sp.Wcid);
                if (w != null && w.PropertiesDID != null && w.PropertiesDID.TryGetValue(ACE.Entity.Enum.Properties.PropertyDataId.Setup, out var setupId))
                    VehicleStreaming.WarmPhysicsParts(ACE.DatLoader.DatManager.PortalDat.ReadFromDat<ACE.DatLoader.FileTypes.SetupModel>(setupId));
            }
            foreach (var t in new[] { typeof(VehicleWeapons), typeof(VehicleOrdnance), typeof(VehicleWire), typeof(VehicleFireMsg), typeof(VehicleEventMsg), typeof(VehicleStateMsg) })
                foreach (var m in t.GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                {
                    if (m.IsAbstract || m.ContainsGenericParameters) continue;
                    try { System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(m.MethodHandle); } catch (Exception) { /* best effort */ }
                }
            log.Info($"[VEHICLE] warm-up: armament ({spells.Count} spells, their projectile weenies, the weapon code) ready in {sw.Elapsed.TotalMilliseconds:0.0} ms (off the world thread)");
        }

        static void StartWarmup()
        {
            warmupStarted = true;
            System.Threading.Tasks.Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(HouseCell).TypeHandle);
                    WarmupMs = sw.Elapsed.TotalMilliseconds;
                    log.Info($"[VEHICLE] warm-up: HouseCell tables ready in {WarmupMs:0.0} ms (off the world thread)");
                    // villa / mansion basements under the flight path link to their outdoor house: the house-portal table
                    // (only precached with WorldDatabasePrecaching, off on this server) and the shard query House.SetLinkProperties
                    // runs (its first use compiles the EF query) — 105 ms on the landblock tick for the first basement (gc-sea-f)
                    var hsw = Stopwatch.StartNew();
                    if (!ACE.Common.ConfigManager.Config.Server.WorldDatabasePrecaching)
                        DatabaseManager.World.CacheAllHousePortals();
                    DatabaseManager.Shard.BaseDatabase.GetBiotasByWcid(0);
                    log.Info($"[VEHICLE] warm-up: house portals + the outdoor-house query ready in {hsw.Elapsed.TotalMilliseconds:0.0} ms (off the world thread)");
                    WarmArmament();
                }
                catch (Exception e)
                {
                    log.Warn($"[VEHICLE] warm-up failed: {e.Message}");
                }
            });
        }

        // a seated pilot's CreateObject cost per object: the worst since the last tick (for the stall line) and overall
        public static double CoWindowWorstMs, CoWorstMs;
        public static string CoWindowWorstDesc = "", CoWorstDesc = "";
        public static long CoOver20Ms;

        static string Describe(WorldObject wo) =>
            $"{wo.Name} 0x{wo.Guid.Full:X8} wcid {wo.WeenieClassId} {wo.WeenieType}{(wo is House h ? " " + h.HouseType : "")} at {wo.Location?.Cell ?? 0:X8}";

        public static void NoteCreateObjectCost(WorldObject wo, long t0)
        {
            var ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            if (ms < 2.0 && ms <= CoWindowWorstMs)
                return;
            if (ms > CoWindowWorstMs)
            {
                CoWindowWorstMs = ms;
                CoWindowWorstDesc = Describe(wo);
            }
            if (ms > CoWorstMs)
            {
                CoWorstMs = ms;
                CoWorstDesc = Describe(wo);
            }
            if (ms >= 20.0)
            {
                CoOver20Ms++;
                log.Warn($"[VEHICLE][CO] pilot CreateObject for {Describe(wo)} took {ms:0.0} ms");
            }
        }

        /// <summary>Player.TrackObject hook: CreateObject was just sent for this object.</summary>
        public static void OnTracked(Player player, WorldObject wo)
        {
            if (player?.Session == null || wo == null || wo.IsDestroyed)
                return;
            if (wo is Vehicle v)
                SendIntro(player, v);
            else if (wo is Deployables.DeployableBase || wo is AirDefense.RadarStation)
                SendDeployableStateTo(player.Session, wo);
        }

        /// <summary>
        /// Player.TrackObject hook for a SEATED pilot (M3 metric): the object's along-track distance ÷ the vehicle's speed
        /// at the moment the server sends its CreateObject — the warning a pilot gets, independent of client rendering.
        /// </summary>
        public static void OnFirstSight(Player pilot, WorldObject wo)
        {
            var v = VehicleOf(pilot);
            if (v == null || wo is Vehicle || v.State.Mode != VehicleMode.Flight || v.State.Speed < 20 || wo.Location == null)
                return;
            var (ox, oy, _) = Vehicle.ToGlobal(wo.Location);
            var dx = ox - v.State.X;
            var dy = oy - v.State.Y;
            var along = dx * Math.Sin(v.State.Heading) + dy * Math.Cos(v.State.Heading);
            var warn = along / v.State.Speed;
            var c = v.Costs;
            c.FirstSights++;
            if (warn >= 1.0) c.FirstSightsOver1s++;
            if (along > 0) c.FirstSightsAhead++;
            c.FirstSightDistTotal += Math.Sqrt(dx * dx + dy * dy);
            if (c.WarnSamples.Count < 20000) c.WarnSamples.Add(warn);
        }

        // ================================================================ C2S handlers (world thread)

        public static void HandleCapabilities(Session session, VehicleClientCapabilities msg)
        {
            var granted = Enabled ? msg.Flags & (VehicleWire.CapObserve | VehicleWire.CapPilot) : 0u;
            session.VehicleCapabilities = granted;
            session.Network.EnqueueSend(new GameEventVehicle(session, new VehicleCapabilitiesAck { Granted = granted, SimHz = SimHz }));
            log.Info($"[VEHICLE] {session.Player?.Name}: ClientCapabilities 0x{msg.Flags:X} → granted 0x{granted:X}");
            if ((granted & VehicleWire.CapObserve) != 0 && session.Player?.PhysicsObj != null)
            {
                // vehicle_observer_sight_radius: a capable client on foot sees aircraft (landmarks) from farther than 112.5 m
                if (!IsSeated(session.Player) && ObserverSightRadius > Physics.Common.ObjectMaint.InitialClamp_Dist)
                    session.Player.PhysicsObj.ObjMaint.SetSightRadius(ObserverSightRadius);
                foreach (var po in session.Player.PhysicsObj.ObjMaint.GetKnownObjectsValues())
                {
                    var wo = po.WeenieObj?.WorldObject;
                    if (wo is Vehicle v && !v.IsDestroyed)
                        SendIntro(session.Player, v);
                    else if (wo is Deployables.DeployableBase || wo is AirDefense.RadarStation)
                        SendDeployableStateTo(session, wo);
                }
            }
        }

        static void Refuse(Session session, uint vehicle, uint seat, VehicleRefusal reason)
        {
            session?.Network?.EnqueueSend(new GameEventVehicle(session, new VehicleSeatMsg
            {
                Vehicle = vehicle, Seat = seat, Occupant = 0, State = VehicleSeatMsg.StateRefused, Reason = (uint)reason,
            }));
        }

        public static void HandleBoard(Session session, VehicleBoard msg)
        {
            var player = session.Player;
            if (!Enabled) { Refuse(session, msg.Vehicle, msg.Seat, VehicleRefusal.Disabled); return; }
            if (!HasCap(session, VehicleWire.CapPilot)) { Refuse(session, msg.Vehicle, msg.Seat, VehicleRefusal.NoCapability); return; }
            var v = Get(msg.Vehicle);
            if (v == null || v.IsDestroyed)
            {
                log.Warn($"[VEHICLE] HandleBoard Busy for {player?.Name}: v={(v == null ? "null" : $"destroyed({v.IsDestroyed})")} guid=0x{msg.Vehicle:X8}");
                Refuse(session, msg.Vehicle, msg.Seat, VehicleRefusal.Busy);
                return;
            }
            if (VehicleBailout.IsFalling(player) || player.IsDead || player.Teleporting || player.IsBusy)
            {
                log.Warn($"[VEHICLE] HandleBoard Busy for {player?.Name}: falling={VehicleBailout.IsFalling(player)} dead={player.IsDead} teleporting={player.Teleporting} busy={player.IsBusy}");
                Refuse(session, msg.Vehicle, msg.Seat, VehicleRefusal.Busy);
                return;
            }
            if (player.CombatMode != CombatMode.NonCombat) { Refuse(session, msg.Vehicle, msg.Seat, VehicleRefusal.InCombatMode); return; }
            if (player.Location.Indoors) { Refuse(session, msg.Vehicle, msg.Seat, VehicleRefusal.Indoors); return; }

            // Speed check: parked or rolling <= 1.5 m/s
            if (!v.IsParked && Math.Abs(v.State.Speed) > 1.5f)
            { Refuse(session, msg.Vehicle, msg.Seat, VehicleRefusal.NotParked); return; }

            var targetSeat = (int)msg.Seat;
            if (targetSeat < 0 || targetSeat >= v.SeatOccupants.Length || v.SeatOccupants[targetSeat] != 0)
            { Refuse(session, msg.Vehicle, msg.Seat, VehicleRefusal.SeatTaken); return; }

            bool isSeatSwitch = seated.TryGetValue(player.Guid.Full, out var curSeat) && curSeat.vehicle == v.Guid.Full;
            if (isSeatSwitch)
            {
                if (targetSeat == curSeat.seat) return;
                var oldSeat = curSeat.seat;
                v.SeatOccupants[oldSeat] = 0;
                BroadcastSeat(v, oldSeat, null);

                v.SeatOccupants[targetSeat] = player.Guid.Full;
                seated[player.Guid.Full] = (v.Guid.Full, targetSeat);
                BroadcastSeat(v, targetSeat, player);

                if (oldSeat == 0 || targetSeat == 0)
                    v.Input.Reset();

                if (oldSeat == 0 && targetSeat != 0)
                {
                    if ((v.Profile.Locomotion == VehicleLocomotion.Ground || v.Profile.Locomotion == VehicleLocomotion.Marine) && Math.Abs(v.State.Speed) < 0.05)
                    {
                        v.State.Mode = VehicleMode.Parked;
                        if (v.Profile.Locomotion == VehicleLocomotion.Ground)
                            v.GroundState.Mode = VehicleMode.Parked;
                        else
                            v.MarineState.Mode = VehicleMode.Parked;
                    }
                }
                else if (targetSeat == 0)
                {
                    if ((v.Profile.Locomotion == VehicleLocomotion.Ground || v.Profile.Locomotion == VehicleLocomotion.Marine) && v.State.Mode == VehicleMode.Parked)
                    {
                        v.State.Mode = VehicleMode.Driving;
                        if (v.Profile.Locomotion == VehicleLocomotion.Ground)
                            v.GroundState.Mode = VehicleMode.Driving;
                        else
                            v.MarineState.Mode = VehicleMode.Driving;
                    }
                }

                MoveOccupant(v, player, v.SeatPosition(targetSeat));
                SendTo(v, session, v.BuildStateMsg(targetSeat == 0));
                log.Info($"[VEHICLE] {player.Name} switched seat from {oldSeat} to {targetSeat} on {v.Name} 0x{v.Guid.Full:X8}");
                return;
            }

            // Outside boarding
            if (IsSeated(player))
            {
                log.Warn($"[VEHICLE] HandleBoard Busy for {player?.Name}: already seated");
                Refuse(session, msg.Vehicle, msg.Seat, VehicleRefusal.Busy);
                return;
            }
            var maxBoardDist = v.Profile.VehicleClass == (byte)VehicleClass.ContainerShipFeeder
                ? 42.0
                : (v.Profile.VehicleClass == (byte)VehicleClass.HeavyTractor ? 16.0 : BoardDistance);
            if (player.Location.DistanceTo(v.Location) > maxBoardDist)
            { Refuse(session, msg.Vehicle, msg.Seat, VehicleRefusal.TooFar); return; }

            v.SeatOccupants[targetSeat] = player.Guid.Full;
            seated[player.Guid.Full] = (v.Guid.Full, targetSeat);
            v.EmptySinceUtc = DateTime.UtcNow;
            ReleasePalletJackForPlayer(player);
            v.PlacedIdle = false;
            MarkAirborne(player, true);
            player.PhysicsObj?.ObjMaint?.SetSightRadius(SightRadius);

            if (targetSeat == 0)
            {
                v.Input.Reset();
                v.PilotStateAcc = 1.0;
                if ((v.Profile.Locomotion == VehicleLocomotion.Ground || v.Profile.Locomotion == VehicleLocomotion.Marine) && v.State.Mode == VehicleMode.Parked)
                {
                    v.State.Mode = VehicleMode.Driving;
                    if (v.Profile.Locomotion == VehicleLocomotion.Ground)
                        v.GroundState.Mode = VehicleMode.Driving;
                    else
                        v.MarineState.Mode = VehicleMode.Driving;
                }
            }

            // the body: no gravity while seated (retail observers would otherwise drop it between updates), seated motion
            if (player.PhysicsObj != null)
                player.PhysicsObj.State &= ~PhysicsState.Gravity;
            player.EnqueueBroadcastPhysicsState();
            var sit = new Motion(MotionStance.NonCombat, MotionCommand.Sitting);
            player.CurrentMotionState = sit;
            player.EnqueueBroadcastMotion(sit);
            MoveOccupant(v, player, v.SeatPosition(targetSeat));

            BroadcastSeat(v, targetSeat, player);
            SendTo(v, session, v.BuildStateMsg(targetSeat == 0));
            log.Info($"[VEHICLE] {player.Name} boarded {v.Name} 0x{v.Guid.Full:X8} seat {targetSeat}");
        }

        public static void HandleExit(Session session, VehicleExit msg)
        {
            var player = session.Player;
            if (msg.Mode == VehicleExit.ModeChute)
            {
                VehicleBailout.OpenChute(player);
                return;
            }
            var v = VehicleOf(player);
            if (v == null || v.Guid.Full != msg.Vehicle)
                return;
            if (msg.Mode == VehicleExit.ModeExit && !v.IsParked)
            {
                if (v.Profile.Locomotion == VehicleLocomotion.Air)
                {
                    if (v.State.Mode == VehicleMode.Landing)
                    {
                        // the pilot's client predicted the touchdown a few steps ahead of us: exit when we park
                        v.ExitPending = player.Guid.Full;
                        return;
                    }
                    // exit only on the ground; in the air the client must bail
                    session.Network.EnqueueSend(new GameMessageSystemChat("Land first (or bail out).", ChatMessageType.Broadcast));
                    return;
                }
            }
            if (msg.Mode == VehicleExit.ModeBail && !v.IsParked)
            {
                VehicleBailout.Bail(v, player);
                return;
            }
            Unseat(v, player, placeOnGround: true);
        }

        public static void HandleInput(Session session, VehicleInput msg)
        {
            if (!HasCap(session, VehicleWire.CapPilot))
                return;
            var v = VehicleOf(session.Player);
            if (v == null || v.Guid.Full != msg.Vehicle || v.Pilot != session.Player.Guid.Full)
                return;
            v.Input.Add(msg, DateTime.UtcNow);
        }

        static bool IsPlayerDeadSafe(Player player)
        {
            if (player == null) return true;
            try { return player.Vitals != null && player.IsDead; }
            catch { return false; }
        }

        public static bool HandleCargo(Player player, VehicleCargo msg)
        {
            if (!Enabled) return false;
            if (player == null || player.Location == null || msg == null) return false;
            if (player.Session != null && !HasCap(player.Session, VehicleWire.CapPilot)) return false;
            if (IsPlayerDeadSafe(player) || player.Teleporting) return false;
            var v = Get(msg.Vehicle);
            if (v == null || v.IsDestroyed) return false;
            if (v.Profile == null || v.Profile.CargoWcid == 0) return false;

            // Requesting player must be on foot outside vehicle (not currently seated)
            if (IsSeated(player)) return false;

            // Vehicle must be stationary / near stop (|v.State.Speed| <= 0.25f)
            if (Math.Abs(v.State.Speed) > 0.25f) return false;

            var tailgatePos = v.TailgatePosition();

            if (msg.Action == VehicleCargo.ActionDeploy) // 1 = Deploy
            {
                if (!v.CargoLoaded) return false;

                // Player distance to vehicle tailgate must be <= 3.8f
                if (player.Location.DistanceTo(tailgatePos) > 3.8f) return false;

                // Allocate dynamic GUID
                ObjectGuid stationGuid;
                try
                {
                    stationGuid = GuidManager.NewDynamicGuid();
                }
                catch (NullReferenceException)
                {
                    stationGuid = new ObjectGuid(0x70000000u | (v.Guid.Full & 0x0000FFFFu) | 0x00010000u);
                }

                var weenie = AirDefense.RadarStation.BuildWeenie(v, player);
                var station = new AirDefense.RadarStation(weenie, stationGuid, v, player);

                // Snap to terrain if available
                var (gx, gy, gz) = Vehicle.ToGlobal(tailgatePos);
                var groundZ = VehicleTerrain.Ground(gx, gy);
                var targetZ = !double.IsNaN(groundZ) ? groundZ : gz;
                station.Location = Vehicle.ToPosition(gx, gy, targetZ, tailgatePos.Rotation);

                if (v.PhysicsObj != null)
                {
                    if (!station.EnterWorld())
                    {
                        try { GuidManager.RecycleDynamicGuid(stationGuid); } catch (NullReferenceException) { }
                        return false;
                    }
                }

                v.CargoLoaded = false;
                v.DeployedRadar = station;
                AirDefense.AirDefenseManager.RegisterStation(station);
                station.BroadcastState();

                BroadcastEvent(v, VehicleEventKind.CargoDeployed, player.Guid.Full, 0f, tailgatePos, player, aux: station.Guid.Full);
                return true;
            }
            else if (msg.Action == VehicleCargo.ActionPack) // 2 = Pack
            {
                if (v.CargoLoaded) return false;

                if (v.DeployedRadar == null || v.DeployedRadar.IsDestroyed)
                {
                    v.DeployedRadar = null;
                    return false;
                }

                var radarPos = v.DeployedRadar.Location ?? tailgatePos;

                if (player.Location.DistanceTo(radarPos) > 3.8f) return false;

                AirDefense.AirDefenseManager.UnregisterStation(v.DeployedRadar.Guid.Full);
                v.DeployedRadar.Destroy();
                v.DeployedRadar = null;

                v.CargoLoaded = true;
                BroadcastEvent(v, VehicleEventKind.CargoPacked, player.Guid.Full, 0f, tailgatePos, player);
                return true;
            }

            return false;
        }

        public static void HandleCargo(Session session, VehicleCargo msg)
        {
            if (!HasCap(session, VehicleWire.CapPilot)) return;
            var player = session?.Player;
            if (player == null) return;
            HandleCargo(player, msg);
        }

        public static void HandleContainerAction(Session session, VehicleContainerAction msg)
        {
            if (!HasCap(session, VehicleWire.CapPilot)) return;
            var player = session?.Player;
            if (player == null) return;
            HandleContainerAction(player, msg);
        }

        public static bool HandleContainerAction(Player player, VehicleContainerAction msg)
        {
            if (!Enabled || player == null || msg == null) return false;
            if (player.Session != null && !HasCap(player.Session, VehicleWire.CapPilot)) return false;
            if (IsPlayerDeadSafe(player) || player.Teleporting || IsSeated(player)) return false;
            var container = Deployables.DeployableManager.GetDeployable(msg.Container) as Deployables.IsoContainerDeployable;
            if (container == null || !container.IsActive || container.IsPacked) return false;

            // Player proximity check (<= 15.0m to container origin in global AC coordinates)
            if (player.Location == null) return false;
            var (px, py, pz) = Vehicle.ToGlobal(player.Location);
            var pPos = new Vector3((float)px, (float)py, (float)pz);
            if (Vector3.Distance(pPos, container.Position) > 15.0f)
                return false;

            // Block opening doors or cargo operations while mounted on a moving trailer
            if (msg.Action != 2 && !container.CanOperateDoors(out _))
                return false;

            bool ok;
            switch (msg.Action)
            {
                case 1: // OpenDoors
                    container.OpenDoors();
                    ok = true;
                    break;
                case 2: // CloseDoors
                    container.CloseDoors();
                    ok = true;
                    break;
                case 3: // Load
                    if (player.Session == null || player.Session.AccessLevel < AccessLevel.Developer)
                        return false;
                    ok = container.TryLoadWcid((int)msg.SlotIndex, msg.CargoWcid, msg.SubSlot);
                    break;
                case 4: // Pack
                    ok = container.TryPackDeployable(msg.CargoWcid);
                    break;
                case 5: // Unpack
                    ok = container.TryUnpackSlot((int)msg.SlotIndex, out WorldObject _, msg.SubSlot <= 1 ? (sbyte)msg.SubSlot : (sbyte)-1);
                    break;
                case 6: // UnpackAll
                    ok = container.UnpackAll(out List<WorldObject> _) > 0;
                    break;
                default:
                    return false;
            }

            if (!ok)
                return false;

            container.BroadcastState();
            return true;
        }

        public static void HandleTrailerAction(Session session, VehicleTrailerAction msg)
        {
            if (!HasCap(session, VehicleWire.CapPilot)) return;
            var player = session?.Player;
            if (player == null) return;
            if (!HandleTrailerAction(player, msg, out var error) && !string.IsNullOrEmpty(error))
            {
                if (msg != null && msg.Action >= (byte)TrailerActionKind.DeployOutriggers)
                {
                    var subjGuid = msg.TrailerGuid != 0 ? msg.TrailerGuid : (VehicleOf(player)?.HitchedTrailerGuid ?? 0);
                    if (player.Location != null)
                        SendEventTo(player, subjGuid, VehicleEventKind.SideliftRefused, msg.Action, player.Location, aux: ClassifySideliftRefusalReason(error));
                }
                session.Network?.EnqueueSend(new GameMessageSystemChat(error, ChatMessageType.Broadcast));
            }
        }

        public static bool HandleTrailerAction(Player player, VehicleTrailerAction msg) =>
            HandleTrailerAction(player, msg, out _);

        public static bool HandleTrailerAction(Player player, VehicleTrailerAction msg, out string error) =>
            HandleTrailerActionInternal(player, msg, bypassCapCheck: false, out error);

        internal static bool HandleTrailerActionInternal(Player player, VehicleTrailerAction msg, bool bypassCapCheck, out string error)
        {
            error = null;
            if (!Enabled) { error = "vehicles_enabled is off."; return false; }
            if (player == null || msg == null) { error = "Invalid trailer action."; return false; }
            if (!bypassCapCheck && player.Session != null && !HasCap(player.Session, VehicleWire.CapPilot))
            {
                error = "Missing vehicle pilot capability.";
                return false;
            }
            if (IsPlayerDeadSafe(player) || player.Teleporting)
            {
                error = "Cannot perform trailer actions right now.";
                return false;
            }

            var pGlobal = player.Location != null ? Vehicle.ToGlobal(player.Location) : (0.0, 0.0, 0.0);

            bool PlayerCanReach(Vehicle tractor, Deployables.SemiTrailerDeployable tr)
            {
                if (tractor != null && VehicleOf(player) == tractor)
                    return true;
                if (player.Location == null)
                    return false;
                if (tractor != null)
                {
                    var dSq = (pGlobal.Item1 - tractor.State.X) * (pGlobal.Item1 - tractor.State.X)
                            + (pGlobal.Item2 - tractor.State.Y) * (pGlobal.Item2 - tractor.State.Y)
                            + (pGlobal.Item3 - tractor.State.Z) * (pGlobal.Item3 - tractor.State.Z);
                    if (dSq <= 15.0 * 15.0)
                        return true;
                }
                if (tr != null)
                {
                    var (tx, ty, tz) = tr.GetGlobalPose();
                    var dSq = (pGlobal.Item1 - tx) * (pGlobal.Item1 - tx)
                            + (pGlobal.Item2 - ty) * (pGlobal.Item2 - ty)
                            + (pGlobal.Item3 - tz) * (pGlobal.Item3 - tz);
                    if (dSq <= 15.0 * 15.0)
                        return true;
                    var (kx, ky, kz) = tr.GetKingpinGlobalPose();
                    var kSq = (pGlobal.Item1 - kx) * (pGlobal.Item1 - kx)
                            + (pGlobal.Item2 - ky) * (pGlobal.Item2 - ky)
                            + (pGlobal.Item3 - kz) * (pGlobal.Item3 - kz);
                    if (kSq <= 15.0 * 15.0)
                        return true;
                }
                return false;
            }

            switch ((TrailerActionKind)msg.Action)
            {
                case TrailerActionKind.Hitch:
                {
                    var v = msg.VehicleGuid != 0 ? Get(msg.VehicleGuid) : VehicleOf(player);
                    if (v == null && player.Location != null)
                    {
                        double bestDistSq = 15.0 * 15.0;
                        foreach (var cand in All)
                        {
                            if (cand.IsDestroyed || cand.Profile.Locomotion != VehicleLocomotion.Ground || cand.Profile.FifthWheelOffsetY == 0f)
                                continue;
                            var dSq = (pGlobal.Item1 - cand.State.X) * (pGlobal.Item1 - cand.State.X)
                                    + (pGlobal.Item2 - cand.State.Y) * (pGlobal.Item2 - cand.State.Y)
                                    + (pGlobal.Item3 - cand.State.Z) * (pGlobal.Item3 - cand.State.Z);
                            if (dSq <= bestDistSq)
                            {
                                bestDistSq = dSq;
                                v = cand;
                            }
                        }
                    }
                    if (v == null || v.IsDestroyed) { error = "No tractor found."; return false; }
                    if (!bypassCapCheck && IsSeated(player) && (VehicleOf(player) != v || v.Pilot != player.Guid.Full))
                    {
                        error = VehicleOf(player) != v
                            ? "Exit current vehicle before hitching another tractor."
                            : "Only the driver can hitch a trailer while seated.";
                        return false;
                    }
                    if (v.Profile.Locomotion != VehicleLocomotion.Ground || v.Profile.FifthWheelOffsetY == 0f)
                    {
                        error = "Vehicle is not equipped with a fifth-wheel hitch.";
                        return false;
                    }
                    if (v.HitchedTrailerGuid != 0)
                    {
                        error = "Tractor is already hitched to a trailer.";
                        return false;
                    }

                    var trailer = msg.TrailerGuid != 0
                        ? Deployables.DeployableManager.GetDeployable(msg.TrailerGuid) as Deployables.SemiTrailerDeployable
                        : null;
                    if (trailer == null && msg.TrailerGuid == 0)
                    {
                        var fw = TrailerKinematics.ComputeFifthWheelPose(v.GroundState, v.Profile.FifthWheelOffsetY, v.Profile.FifthWheelOffsetZ);
                        double bestKpSq = 3.5 * 3.5;
                        foreach (var cand in Deployables.DeployableManager.GetAll().OfType<Deployables.SemiTrailerDeployable>())
                        {
                            if (cand.IsDestroyed || cand.IsPacked || !cand.IsActive || cand.CoupledTractorGuid != 0)
                                continue;
                            var kp = cand.GetKingpinGlobalPose();
                            var dSq = (fw.x - kp.x) * (fw.x - kp.x) + (fw.y - kp.y) * (fw.y - kp.y) + (fw.z - kp.z) * (fw.z - kp.z);
                            if (dSq <= bestKpSq)
                            {
                                bestKpSq = dSq;
                                trailer = cand;
                            }
                        }
                    }
                    if (trailer == null || trailer.IsDestroyed || trailer.IsPacked || !trailer.IsActive)
                    {
                        error = "No trailer in hitch range (<= 3.5 m).";
                        return false;
                    }
                    if (!PlayerCanReach(v, trailer))
                    {
                        error = "Too far from tractor/trailer.";
                        return false;
                    }
                    return TryHitchTrailer(v, trailer, player, out error);
                }

                case TrailerActionKind.Unhitch:
                {
                    var v = msg.VehicleGuid != 0 ? Get(msg.VehicleGuid) : VehicleOf(player);
                    Deployables.SemiTrailerDeployable trailer = null;
                    if (v == null && msg.TrailerGuid != 0)
                    {
                        trailer = Deployables.DeployableManager.GetDeployable(msg.TrailerGuid) as Deployables.SemiTrailerDeployable;
                        if (trailer != null && trailer.CoupledTractorGuid != 0)
                            v = Get(trailer.CoupledTractorGuid);
                    }
                    if (v == null || v.IsDestroyed || v.HitchedTrailerGuid == 0)
                    {
                        error = "Tractor is not hitched to a trailer.";
                        return false;
                    }
                    if (!bypassCapCheck && IsSeated(player) && (VehicleOf(player) != v || v.Pilot != player.Guid.Full))
                    {
                        error = VehicleOf(player) != v
                            ? "Exit current vehicle before unhitching another tractor."
                            : "Only the driver can unhitch a trailer while seated.";
                        return false;
                    }
                    if (!v.IsParked && Math.Max(Math.Abs(v.State.Speed), Math.Abs(v.GroundState.Speed)) > 0.25)
                    {
                        error = "Stop tractor before unhitching trailer.";
                        return false;
                    }
                    trailer ??= Deployables.DeployableManager.GetDeployable(v.HitchedTrailerGuid) as Deployables.SemiTrailerDeployable;
                    if (trailer != null && trailer.IsSidelifter && trailer.SideliftPhase != SideliftPhase.Idle)
                    {
                        error = "ISO 3874: Complete or retract sidelifter before unhitching.";
                        return false;
                    }
                    if (!PlayerCanReach(v, trailer))
                    {
                        error = "Too far from tractor/trailer.";
                        return false;
                    }
                    UnhitchTrailer(v, trailer, player, broadcastEvents: true);
                    return true;
                }

                case TrailerActionKind.ToggleTwistlock:
                {
                    var v = msg.VehicleGuid != 0 ? Get(msg.VehicleGuid) : VehicleOf(player);
                    var trailerGuid = msg.TrailerGuid != 0 ? msg.TrailerGuid : (v?.HitchedTrailerGuid ?? 0);
                    var trailer = trailerGuid != 0
                        ? Deployables.DeployableManager.GetDeployable(trailerGuid) as Deployables.SemiTrailerDeployable
                        : null;
                    if (trailer == null || trailer.IsDestroyed || trailer.IsPacked || !trailer.IsActive)
                    {
                        error = "Trailer not found.";
                        return false;
                    }
                    var coupled = trailer.CoupledTractorGuid != 0 ? Get(trailer.CoupledTractorGuid) : null;
                    if (!PlayerCanReach(coupled, trailer))
                    {
                        error = "Too far from trailer.";
                        return false;
                    }
                    if (!bypassCapCheck && IsSeated(player))
                    {
                        error = "Exit vehicle before operating trailer controls.";
                        return false;
                    }
                    if (coupled != null && !coupled.IsDestroyed && !coupled.IsParked && Math.Abs(coupled.State.Speed) > 0.25)
                    {
                        error = "Cannot toggle twistlocks while moving.";
                        return false;
                    }

                    trailer.TwistlockLocked = !trailer.TwistlockLocked;
                    if (coupled != null && coupled.HitchedTrailerGuid == trailer.Guid.Full)
                    {
                        coupled.TrailerFlags = trailer.ComputeTrailerFlags();
                        coupled.PilotStateAcc = 1.0;
                        coupled.ObserverStateAcc = 1.0;
                        BroadcastEvent(coupled, VehicleEventKind.TwistlockToggled, player.Guid.Full, trailer.TwistlockLocked ? 1f : 0f, alsoTo: player, aux: trailer.Guid.Full);
                    }
                    trailer.BroadcastState();
                    return true;
                }

                case TrailerActionKind.MountContainer:
                {
                    var v = msg.VehicleGuid != 0 ? Get(msg.VehicleGuid) : VehicleOf(player);
                    var trailerGuid = msg.TrailerGuid != 0 ? msg.TrailerGuid : (v?.HitchedTrailerGuid ?? 0);
                    var trailer = trailerGuid != 0
                        ? Deployables.DeployableManager.GetDeployable(trailerGuid) as Deployables.SemiTrailerDeployable
                        : null;
                    if (trailer == null || trailer.IsDestroyed || trailer.IsPacked || !trailer.IsActive)
                    {
                        error = "Trailer not found.";
                        return false;
                    }
                    var container = Deployables.DeployableManager.GetDeployable(msg.ContainerGuid) as Deployables.IsoContainerDeployable;
                    if (container == null || container.IsDestroyed || container.IsPacked || !container.IsActive)
                    {
                        error = "Container not found.";
                        return false;
                    }
                    var coupled = trailer.CoupledTractorGuid != 0 ? Get(trailer.CoupledTractorGuid) : null;
                    if (!PlayerCanReach(coupled, trailer))
                    {
                        error = "Too far from trailer.";
                        return false;
                    }
                    if (!bypassCapCheck && IsSeated(player))
                    {
                        error = "Exit vehicle before operating trailer controls.";
                        return false;
                    }
                    if (coupled != null && !coupled.IsDestroyed && !coupled.IsParked && Math.Abs(coupled.State.Speed) > 0.25)
                    {
                        error = "Cannot mount container while moving.";
                        return false;
                    }

                    var (tx, ty, tz) = trailer.GetGlobalPose();
                    var cPos = container.Position;
                    var distSq = (tx - cPos.X) * (tx - cPos.X) + (ty - cPos.Y) * (ty - cPos.Y) + (tz - cPos.Z) * (tz - cPos.Z);
                    if (distSq > 15.0 * 15.0)
                    {
                        error = "Container is too far from trailer (<= 15 m).";
                        return false;
                    }

                    if (!trailer.TryMountContainer(container, msg.Slot, out error))
                        return false;

                    MoveAuxWorldObject(container, container.Location, coupled);
                    if (coupled != null && coupled.HitchedTrailerGuid == trailer.Guid.Full)
                    {
                        coupled.TrailerFlags = trailer.ComputeTrailerFlags();
                        coupled.GroundState.TowMassMul = TrailerKinematics.TowMassLoaded;
                        coupled.PilotStateAcc = 1.0;
                        coupled.ObserverStateAcc = 1.0;
                    }
                    return true;
                }

                case TrailerActionKind.UnmountContainer:
                {
                    var v = msg.VehicleGuid != 0 ? Get(msg.VehicleGuid) : VehicleOf(player);
                    var trailerGuid = msg.TrailerGuid != 0 ? msg.TrailerGuid : (v?.HitchedTrailerGuid ?? 0);
                    var trailer = trailerGuid != 0
                        ? Deployables.DeployableManager.GetDeployable(trailerGuid) as Deployables.SemiTrailerDeployable
                        : null;
                    if (trailer == null || trailer.IsDestroyed || trailer.IsPacked || !trailer.IsActive)
                    {
                        error = "Trailer not found.";
                        return false;
                    }
                    var coupled = trailer.CoupledTractorGuid != 0 ? Get(trailer.CoupledTractorGuid) : null;
                    if (!PlayerCanReach(coupled, trailer))
                    {
                        error = "Too far from trailer.";
                        return false;
                    }
                    if (!bypassCapCheck && IsSeated(player))
                    {
                        error = "Exit vehicle before operating trailer controls.";
                        return false;
                    }
                    if (coupled != null && !coupled.IsDestroyed && !coupled.IsParked && Math.Abs(coupled.State.Speed) > 0.25)
                    {
                        error = "Cannot unmount container while moving.";
                        return false;
                    }

                    var mountedGuid = trailer.MountedContainerGuid;
                    var container = mountedGuid != 0
                        ? Deployables.DeployableManager.GetDeployable(mountedGuid) as Deployables.IsoContainerDeployable
                        : null;

                    if (!trailer.UnmountContainer(out error, snapToGround: true))
                        return false;

                    if (container != null && !container.IsDestroyed)
                        MoveAuxWorldObject(container, container.Location, coupled);
                    if (coupled != null && coupled.HitchedTrailerGuid == trailer.Guid.Full)
                    {
                        coupled.TrailerFlags = trailer.ComputeTrailerFlags();
                        coupled.GroundState.TowMassMul = TrailerKinematics.TowMassEmptyChassis;
                        coupled.PilotStateAcc = 1.0;
                        coupled.ObserverStateAcc = 1.0;
                    }
                    return true;
                }

                case TrailerActionKind.DeployOutriggers:
                case TrailerActionKind.RetractOutriggers:
                case TrailerActionKind.SideliftOffload:
                case TrailerActionKind.SideliftLoad:
                case TrailerActionKind.StowPalletJack:
                case TrailerActionKind.DeployPalletJack:
                case TrailerActionKind.CancelSidelift:
                case TrailerActionKind.AutoOffload:
                case TrailerActionKind.AutoLoad:
                {
                    var v = msg.VehicleGuid != 0 ? Get(msg.VehicleGuid) : VehicleOf(player);
                    var trailerGuid = msg.TrailerGuid != 0 ? msg.TrailerGuid : (v?.HitchedTrailerGuid ?? 0);
                    Deployables.SemiTrailerDeployable trailer = trailerGuid != 0
                        ? Deployables.DeployableManager.GetDeployable(trailerGuid) as Deployables.SemiTrailerDeployable
                        : null;
                    if (trailer == null && player.Location != null)
                    {
                        trailer = Deployables.DeployableManager.FindNearbyGlobal<Deployables.SemiTrailerDeployable>(
                            new Vector3((float)pGlobal.Item1, (float)pGlobal.Item2, (float)pGlobal.Item3), 15.0f);
                    }
                    if (trailer == null || trailer.IsDestroyed || trailer.IsPacked || !trailer.IsActive)
                    {
                        error = "Trailer not found.";
                        return false;
                    }
                    var coupled = trailer.CoupledTractorGuid != 0 ? Get(trailer.CoupledTractorGuid) : null;
                    if (!PlayerCanReach(coupled, trailer))
                    {
                        error = "Too far from trailer.";
                        return false;
                    }
                    if (!bypassCapCheck && IsSeated(player))
                    {
                        error = "Exit vehicle before operating trailer controls.";
                        return false;
                    }

                    sbyte side = (msg.Flags & 0x02) != 0 ? (sbyte)0 : ((msg.Flags & 0x01) != 0 ? (sbyte)-1 : (sbyte)1);
                    switch ((TrailerActionKind)msg.Action)
                    {
                        case TrailerActionKind.DeployOutriggers:
                            return trailer.TryDeployOutriggers(side, out error, player);
                        case TrailerActionKind.RetractOutriggers:
                            return trailer.TryRetractOutriggers(out error);
                        case TrailerActionKind.SideliftOffload:
                            return trailer.TryStartSideliftOffload(side, autoCycle: false, out error, player);
                        case TrailerActionKind.SideliftLoad:
                            return trailer.TryStartSideliftLoad(msg.ContainerGuid, side, autoCycle: false, out error, player);
                        case TrailerActionKind.AutoOffload:
                            return trailer.TryStartSideliftOffload(side, autoCycle: true, out error, player);
                        case TrailerActionKind.AutoLoad:
                            return trailer.TryStartSideliftLoad(msg.ContainerGuid, side, autoCycle: true, out error, player);
                        case TrailerActionKind.CancelSidelift:
                            return trailer.CancelSidelift(out error);
                        case TrailerActionKind.StowPalletJack:
                        {
                            Deployables.PalletJackDeployable jack = msg.ContainerGuid != 0
                                ? Deployables.DeployableManager.GetDeployable(msg.ContainerGuid) as Deployables.PalletJackDeployable
                                : Deployables.DeployableManager.FindNearbyGlobal<Deployables.PalletJackDeployable>(
                                    new Vector3((float)pGlobal.Item1, (float)pGlobal.Item2, (float)pGlobal.Item3), 8.0f);
                            return trailer.TryStowPalletJack(jack, out error);
                        }
                        case TrailerActionKind.DeployPalletJack:
                            return trailer.TryDeployPalletJack(player, out _, out error, side);
                    }
                    return false;
                }

                default:
                    error = $"Unknown trailer action {msg.Action}.";
                    return false;
            }
        }

        public static void HandlePalletJackAction(Session session, VehiclePalletJackAction msg)
        {
            if (!HasCap(session, VehicleWire.CapPilot)) return;
            var player = session?.Player;
            if (player == null) return;
            if (!HandlePalletJackAction(player, msg, out var error))
            {
                if (!string.IsNullOrEmpty(error))
                {
                    if (player.Location != null)
                    {
                        var subjGuid = (msg?.PalletJackGuid ?? 0) != 0 ? msg.PalletJackGuid : (msg?.TargetGuid ?? 0);
                        SendEventTo(player, subjGuid, VehicleEventKind.PalletJackEvent, msg?.Action ?? 0, player.Location, aux: ClassifyPalletJackFailureReason(error));
                    }
                    session.Network?.EnqueueSend(new GameMessageSystemChat(error, ChatMessageType.Broadcast));
                }
            }
            else if (msg != null && msg.Action != (byte)PalletJackActionKind.UpdatePose && player.Location != null)
            {
                uint pjAux = msg.Action == (byte)PalletJackActionKind.Grab
                    ? (uint)PalletJackEventReason.Grabbed
                    : (msg.Action == (byte)PalletJackActionKind.Release
                        ? (uint)PalletJackEventReason.Released
                        : (uint)PalletJackEventReason.Completed);
                SendEventTo(player, msg.PalletJackGuid != 0 ? msg.PalletJackGuid : msg.TargetGuid, VehicleEventKind.PalletJackEvent, msg.Action, player.Location, aux: pjAux);
            }
        }

        public static bool HandlePalletJackAction(Player player, VehiclePalletJackAction msg) =>
            HandlePalletJackAction(player, msg, out _);

        public static bool HandlePalletJackAction(Player player, VehiclePalletJackAction msg, out string error)
        {
            error = null;
            if (!Enabled) { error = "vehicles_enabled is off."; return false; }
            if (player == null || msg == null) { error = "Invalid pallet jack action."; return false; }
            if (player.Session != null && !HasCap(player.Session, VehicleWire.CapPilot))
            {
                error = "Missing vehicle pilot capability.";
                return false;
            }
            if (IsPlayerDeadSafe(player) || player.Teleporting)
            {
                error = "Cannot operate pallet jack right now.";
                return false;
            }
            if (IsSeated(player))
            {
                error = "Exit vehicle before operating pallet jack or deployables.";
                return false;
            }

            if (msg.Action == (byte)PalletJackActionKind.ToggleDeployableStow)
            {
                if (player.Location == null) { error = "Player location unavailable."; return false; }
                var (px, py, pz) = Vehicle.ToGlobal(player.Location);
                var pVec = new Vector3((float)px, (float)py, (float)pz);
                Deployables.DeployableBase target = msg.TargetGuid != 0
                    ? Deployables.DeployableManager.GetDeployable(msg.TargetGuid)
                    : Deployables.DeployableManager.FindNearbyGlobal<Deployables.DeployableBase>(
                        pVec, 4.5f, includeInactive: true, d => d.Pallet != PalletSize.None);
                if (target == null)
                {
                    var radar = msg.TargetGuid != 0
                        ? AirDefense.AirDefenseManager.Stations.FirstOrDefault(s => s.Guid.Full == msg.TargetGuid)
                        : AirDefense.AirDefenseManager.Stations
                            .Where(s => !s.IsDestroyed && s.Location != null)
                            .Select(s =>
                            {
                                var (rx, ry, rz) = Vehicle.ToGlobal(s.Location);
                                return (s, dist: Vector3.Distance(pVec, new Vector3((float)rx, (float)ry, (float)rz)));
                            })
                            .Where(x => x.dist <= 4.5f)
                            .OrderBy(x => x.dist)
                            .FirstOrDefault().s;
                    if (radar != null && !radar.IsDestroyed)
                    {
                        if (radar.Location == null)
                        {
                            error = "Radar station location unavailable.";
                            return false;
                        }
                        var (rx, ry, rz) = Vehicle.ToGlobal(radar.Location);
                        if (Vector3.Distance(pVec, new Vector3((float)rx, (float)ry, (float)rz)) > 4.5f)
                        {
                            error = "Move within 4.5 m of radar station to stow/activate.";
                            return false;
                        }
                        radar.IsActive = !radar.IsActive;
                        if (!radar.IsActive)
                        {
                            radar.Sensor?.ClearTracks();
                            radar.BroadcastContacts(Array.Empty<AirDefense.AirTrack>());
                        }
                        radar.BroadcastState();
                        return true;
                    }
                }
                if (target == null || target.IsDestroyed || target.IsPacked || target.Pallet == PalletSize.None)
                {
                    error = "No stowable deployable found within 4.5 m.";
                    return false;
                }
                if (target.Location != null)
                {
                    var (tx, ty, tz) = Vehicle.ToGlobal(target.Location);
                    if (Vector3.Distance(pVec, new Vector3((float)tx, (float)ty, (float)tz)) > 4.5f)
                    {
                        error = "Move within 4.5 m of deployable to stow/activate.";
                        return false;
                    }
                }
                if (!target.ToggleStow(player))
                {
                    error = "Deployable cannot be stowed.";
                    return false;
                }
                return true;
            }

            Deployables.PalletJackDeployable jack = null;
            if (msg.PalletJackGuid != 0)
            {
                jack = Deployables.DeployableManager.GetDeployable(msg.PalletJackGuid) as Deployables.PalletJackDeployable;
            }
            else if (msg.Action == (byte)PalletJackActionKind.Grab && player.Location != null)
            {
                var (px, py, pz) = Vehicle.ToGlobal(player.Location);
                jack = Deployables.DeployableManager.FindNearbyGlobal<Deployables.PalletJackDeployable>(
                    new Vector3((float)px, (float)py, (float)pz), (float)Deployables.PalletJackDeployable.MaxGrabDistanceM);
            }
            else
            {
                jack = FindOperatedPalletJack(player);
            }

            if (jack == null || jack.IsDestroyed || jack.IsPacked)
            {
                error = "Pallet jack not found.";
                return false;
            }

            switch ((PalletJackActionKind)msg.Action)
            {
                case PalletJackActionKind.Grab:
                    return jack.TryGrab(player, out error);
                case PalletJackActionKind.Release:
                    return jack.Release(player, out error);
                case PalletJackActionKind.UpdatePose:
                    return jack.ApplyPoseUpdate(player, msg.Cell, msg.Position, msg.Heading, msg.TillerAngle, out error);
                case PalletJackActionKind.RaiseForks:
                    return jack.RaiseForks(player, out error);
                case PalletJackActionKind.LowerForks:
                    return jack.LowerForks(player, out error);
                case PalletJackActionKind.PickGroundDeployable:
                    return jack.TryPickGroundDeployable(player, msg.TargetGuid, out error);
                case PalletJackActionKind.DropToGround:
                    return jack.TryDropToGround(player, out _, out error, activateOnDrop: (msg.Flags & 0x01) != 0);
                case PalletJackActionKind.PickContainerSlot:
                    return jack.TryPickContainerSlot(player, msg.TargetGuid, msg.SlotIndex, msg.SubSlot, out error);
                case PalletJackActionKind.LoadContainerSlot:
                    return jack.TryLoadContainerSlot(player, msg.TargetGuid, msg.SlotIndex, msg.SubSlot, out error);
                default:
                    error = $"Unknown pallet jack action {msg.Action}.";
                    return false;
            }
        }

        public static Deployables.PalletJackDeployable FindOperatedPalletJack(Player player)
        {
            if (player == null) return null;
            uint guid = player.Guid.Full;
            foreach (var d in Deployables.DeployableManager.GetAll())
            {
                if (d is Deployables.PalletJackDeployable pj && !pj.IsDestroyed && pj.OperatorPlayerGuid == guid)
                    return pj;
            }
            return null;
        }

        public static bool IsOperatingPalletJack(Player player) => FindOperatedPalletJack(player) != null;

        public static void ReleasePalletJackForPlayer(Player player)
        {
            if (player == null) return;
            uint guid = player.Guid.Full;
            foreach (var d in Deployables.DeployableManager.GetAll())
            {
                if (d is Deployables.PalletJackDeployable pj && !pj.IsDestroyed && pj.OperatorPlayerGuid == guid)
                    pj.ForceRelease();
            }
        }

        public static bool TryHitchTrailer(Vehicle tractor, Deployables.SemiTrailerDeployable trailer, Player actor, out string error)
        {
            error = null;
            if (tractor == null || tractor.IsDestroyed) { error = "Tractor unavailable."; return false; }
            if (tractor.Profile.Locomotion != VehicleLocomotion.Ground || tractor.Profile.FifthWheelOffsetY == 0f)
            {
                error = "Vehicle has no fifth-wheel hitch.";
                return false;
            }
            if (tractor.HitchedTrailerGuid != 0)
            {
                error = "Tractor is already hitched.";
                return false;
            }
            if (!tractor.IsParked && Math.Max(Math.Abs(tractor.State.Speed), Math.Abs(tractor.GroundState.Speed)) > 0.25)
            {
                error = "Stop tractor before hitching trailer.";
                return false;
            }
            if (trailer == null || trailer.IsDestroyed || trailer.IsPacked || !trailer.IsActive)
            {
                error = "Trailer unavailable.";
                return false;
            }
            if (trailer.CoupledTractorGuid != 0)
            {
                error = "Trailer is already coupled to another tractor.";
                return false;
            }
            if (trailer.IsSidelifter && trailer.SideliftPhase != SideliftPhase.Idle)
            {
                error = "ISO 3874: Complete or retract sidelifter before hitching.";
                return false;
            }

            var fw = TrailerKinematics.ComputeFifthWheelPose(tractor.GroundState, tractor.Profile.FifthWheelOffsetY, tractor.Profile.FifthWheelOffsetZ);
            var kp = trailer.GetKingpinGlobalPose();
            var dx = fw.x - kp.x;
            var dy = fw.y - kp.y;
            var dz = fw.z - kp.z;
            var dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (dist > 3.5)
            {
                error = $"Trailer kingpin is {dist:0.00} m from fifth wheel (must be <= 3.50 m).";
                return false;
            }

            var angleDiff = Math.Abs(TrailerKinematics.WrapPi(tractor.GroundState.Heading - trailer.HeadingRad));
            if (angleDiff > (60.0 * Math.PI / 180.0) + 1e-6)
            {
                error = $"Trailer alignment offset {angleDiff * 180.0 / Math.PI:0.0} deg exceeds 60 deg limit.";
                return false;
            }

            tractor.HitchedTrailerGuid = trailer.Guid.Full;
            trailer.CoupledTractorGuid = tractor.Guid.Full;
            trailer.LandingGearRetracted = true;
            trailer.BrakeLights = (tractor.GroundState.GroundFlags & 0x02) != 0;

            var spec = trailer.Spec;
            var muLat = tractor.GroundState.LastMuLat > 0.0 ? tractor.GroundState.LastMuLat : 1.0;
            tractor.TrailerState = new TrailerKinematicState { Heading = trailer.HeadingRad };
            TrailerKinematics.StepCoupled(
                in tractor.GroundState,
                ref tractor.TrailerState,
                tractor.Profile.FifthWheelOffsetY,
                tractor.Profile.FifthWheelOffsetZ,
                tractor.GroundParams.Wheelbase,
                muLat,
                in spec,
                SampleTrailerTerrainZ,
                0.0,
                explicitYawRate: 0.0);

            trailer.SetWorldPose(tractor.TrailerState.X, tractor.TrailerState.Y, tractor.TrailerState.Z,
                tractor.TrailerState.Heading, tractor.TrailerState.Pitch, tractor.TrailerState.Bank);
            MoveAuxWorldObject(trailer, trailer.Location, tractor);

            if (trailer.MountedContainerGuid != 0)
            {
                var container = Deployables.DeployableManager.GetDeployable(trailer.MountedContainerGuid) as Deployables.IsoContainerDeployable;
                if (container != null && !container.IsDestroyed)
                {
                    trailer.SyncMountedContainerPose(container);
                    MoveAuxWorldObject(container, container.Location, tractor);
                }
            }

            if (trailer.StowedPalletJackGuid != 0)
            {
                var jack = Deployables.DeployableManager.GetDeployable(trailer.StowedPalletJackGuid) as Deployables.PalletJackDeployable;
                if (jack != null && !jack.IsDestroyed)
                {
                    trailer.SyncStowedPalletJackPose(jack);
                    MoveAuxWorldObject(jack, jack.Location, tractor);
                }
            }

            tractor.TrailerHeading = (float)tractor.TrailerState.Heading;
            tractor.TrailerPitch = (float)tractor.TrailerState.Pitch;
            tractor.TrailerFlags = trailer.ComputeTrailerFlags();
            tractor.GroundState.TowMassMul = trailer.MountedContainerGuid != 0
                ? TrailerKinematics.TowMassLoaded
                : TrailerKinematics.TowMassEmptyChassis;
            tractor.PlacedIdle = false;
            tractor.PilotStateAcc = 1.0;
            tractor.ObserverStateAcc = 1.0;

            trailer.BroadcastState();
            BroadcastEvent(tractor, VehicleEventKind.TrailerHitched, actor?.Guid.Full ?? tractor.Pilot,
                (float)tractor.TrailerState.ArticulationRad, alsoTo: actor, aux: trailer.Guid.Full);
            return true;
        }

        public static void UnhitchTrailer(Vehicle tractor, Deployables.SemiTrailerDeployable trailer, Player actor = null, bool broadcastEvents = true)
        {
            if (tractor == null) return;

            var trailerGuid = tractor.HitchedTrailerGuid;
            trailer ??= trailerGuid != 0
                ? Deployables.DeployableManager.GetDeployable(trailerGuid) as Deployables.SemiTrailerDeployable
                : null;

            tractor.HitchedTrailerGuid = 0;
            tractor.TrailerHeading = 0f;
            tractor.TrailerPitch = 0f;
            tractor.TrailerFlags = 0;
            tractor.TrailerState = default;
            tractor.GroundState.TowMassMul = TrailerKinematics.TowMassBobtail;
            tractor.PlacedIdle = false;

            if (trailer != null && !trailer.IsDestroyed)
            {
                trailer.CoupledTractorGuid = 0;
                trailer.LandingGearRetracted = false;
                trailer.BrakeLights = false;

                var (tx, ty, tz) = trailer.GetGlobalPose();
                var gz = SampleTrailerTerrainZ(tx, ty, tz);
                var targetZ = !double.IsNaN(gz) ? gz : Math.Max(0.0, tz);
                trailer.SetWorldPose(tx, ty, targetZ, trailer.HeadingRad, trailer.PitchRadD, trailer.BankRad);
                MoveAuxWorldObject(trailer, trailer.Location, tractor);

                if (trailer.MountedContainerGuid != 0)
                {
                    var container = Deployables.DeployableManager.GetDeployable(trailer.MountedContainerGuid) as Deployables.IsoContainerDeployable;
                    if (container != null && !container.IsDestroyed)
                    {
                        trailer.SyncMountedContainerPose(container);
                        MoveAuxWorldObject(container, container.Location, tractor);
                        if (broadcastEvents) container.BroadcastState();
                    }
                }

                if (trailer.StowedPalletJackGuid != 0)
                {
                    var jack = Deployables.DeployableManager.GetDeployable(trailer.StowedPalletJackGuid) as Deployables.PalletJackDeployable;
                    if (jack != null && !jack.IsDestroyed)
                    {
                        trailer.SyncStowedPalletJackPose(jack);
                        MoveAuxWorldObject(jack, jack.Location, tractor);
                        if (broadcastEvents) jack.BroadcastState();
                    }
                }

                if (broadcastEvents)
                    trailer.BroadcastState();
            }

            if (broadcastEvents)
            {
                tractor.PilotStateAcc = 1.0;
                tractor.ObserverStateAcc = 1.0;
                BroadcastEvent(tractor, VehicleEventKind.TrailerUnhitched, actor?.Guid.Full ?? tractor.Pilot, 0f,
                    alsoTo: actor, aux: trailer?.Guid.Full ?? trailerGuid);
            }
        }

        public static void HandleRetailUse(Player player, Vehicle v)
        {
            var capable = HasCap(player.Session, VehicleWire.CapPilot);
            var text = capable
                ? $"The {v.Name} is a vehicle: board it from the vehicle controls."
                : $"The {v.Name} is a holtburger-web vehicle. You can watch it fly; flying it needs the holtburger-web client.";
            player.Session.Network.EnqueueSend(new GameMessageSystemChat(text, ChatMessageType.Broadcast));
        }

        // ================================================================ seats

        /// <summary>Empties the player's seat. placeOnGround: put the body on the terrain beside the vehicle.</summary>
        public static void Unseat(Vehicle v, Player player, bool placeOnGround, bool keepAirborne = false)
        {
            if (!seated.TryGetValue(player.Guid.Full, out var s) || s.vehicle != v.Guid.Full)
                return;
            seated.TryRemove(player.Guid.Full, out _);
            v.SeatOccupants[s.seat] = 0;
            MarkAirborne(player, false);

            if (s.seat == 0)
                v.Input.Reset();
            if (v.IsEmpty)
                v.EmptySinceUtc = DateTime.UtcNow;

            player.PhysicsObj?.ObjMaint.SetSightRadius(OnFootSightRadius(player));
            if (player.PhysicsObj != null) player.PhysicsObj.ObjMaint.Sight3D = false;

            if (!keepAirborne && player.PhysicsObj != null)
            {
                player.PhysicsObj.State |= PhysicsState.Gravity;
                if (player.Session?.Network != null)
                    player.EnqueueBroadcastPhysicsState();
            }
            // never over a dead body's Dead motion
            var isDead = false;
            try { isDead = player.IsDead; } catch { }
            if (!isDead)
            {
                var ready = new Motion(MotionStance.NonCombat, MotionCommand.Ready);
                player.CurrentMotionState = ready;
                player.EnqueueBroadcastMotion(ready);
            }

            // order matters for the capable client: seat released, then the body placed, then Touchdown (carrying the
            // placement) — the two game events share one ordered stream, the UpdatePosition does not.
            BroadcastSeat(v, s.seat, player);
            if (placeOnGround)
            {
                var pos = ProbeExitPosition(v, s.seat);
                PlaceBody(player, pos, v);
                BroadcastEvent(v, VehicleEventKind.Touchdown, player.Guid.Full, 0f, pos, player);
            }

            // Driver exit while moving
            if (s.seat == 0 && !v.IsParked && v.State.Mode != VehicleMode.Crashed && v.State.Mode != VehicleMode.Derelict)
            {
                if (v.Profile.Locomotion == VehicleLocomotion.Ground || v.Profile.Locomotion == VehicleLocomotion.Marine)
                {
                    // Ground/Marine auto-coast-down: keep remaining passengers seated
                    // StepVehicle with pilot==null decelerates to Parked
                }
                else
                {
                    v.State.Mode = VehicleMode.Derelict;
                    v.ModeSinceUtc = DateTime.UtcNow;
                }
            }
            log.Info($"[VEHICLE] {player.Name} left {v.Name} 0x{v.Guid.Full:X8} seat {s.seat} (ground={placeOnGround})");
        }

        public static Position ProbeExitPosition(Vehicle v, int seat)
        {
            var seatDef = seat < v.Profile.Seats.Count ? v.Profile.Seats[seat] : default;
            var seatY = seatDef.Offset != Vector3.Zero ? seatDef.Offset.Y : 0.0f;
            var isLeft = seatDef.Offset.X < 0;

            // Probe candidates: [ownDoorSide, oppositeDoorSide, rearTailgate, center]
            var candidates = new Vector3[]
            {
                isLeft ? new Vector3(-1.8f, seatY, 0.0f) : new Vector3(1.8f, seatY, 0.0f),  // ownDoorSide
                isLeft ? new Vector3(1.8f, seatY, 0.0f) : new Vector3(-1.8f, seatY, 0.0f),  // oppositeDoorSide
                new Vector3(0.0f, -2.4f, 0.0f),                                              // rearTailgate
                new Vector3(0.0f, 0.0f, 0.0f),                                               // center fallback
            };

            foreach (var cand in candidates)
            {
                var (wx, wy, _) = v.LocalToWorld(cand);
                bool isDericost = IsDericostCell(v.Location?.Cell ?? 0) || v.State.Y >= Vehicle.DericostYOffset || wy >= Vehicle.DericostYOffset;
                var x = ClampBodyX(wx);
                var y = ClampBodyY(wy, isDericost);

                // 1. Check for walkable bridge deck at query location
                var bridge = VehicleColliderCache.GetBridgeSupport((float)x, (float)y, (float)v.State.Z);
                double gz;
                if (bridge.Found && Math.Abs(bridge.DeckZ - v.State.Z) <= 2.5)
                {
                    gz = bridge.DeckZ;
                }
                else
                {
                    var terrainZ = VehicleTerrain.HeightAt((float)x, (float)y);
                    if (float.IsNaN(terrainZ)) continue;
                    gz = terrainZ;

                    // Deep water check (below sea level)
                    if (gz < 0.0f) continue;

                    // Wall check: ground too high relative to vehicle
                    if (gz > v.State.Z + 1.8f) continue;

                    // Cliff drop check: ground too far below vehicle
                    if (gz < v.State.Z - 2.0f) continue;

                    // Slope normal check (FloorZ = 0.66417415)
                    var gzX = VehicleTerrain.HeightAt((float)x + 0.5f, (float)y);
                    var gzY = VehicleTerrain.HeightAt((float)x, (float)y + 0.5f);
                    if (!float.IsNaN(gzX) && !float.IsNaN(gzY))
                    {
                        var normal = Vector3.Normalize(new Vector3(-(gzX - (float)gz) / 0.5f, -(gzY - (float)gz) / 0.5f, 1.0f));
                        if (normal.Z < PhysicsGlobals.FloorZ) continue;
                    }
                }

                return Vehicle.ToPosition(x, y, gz + 0.05, Vehicle.YawOnly(v.State.Heading));
            }

            // Absolute fallback: check bridge support at vehicle position before terrain fallback
            var vBridge = VehicleColliderCache.GetBridgeSupport((float)v.State.X, (float)v.State.Y, (float)v.State.Z);
            double fz = vBridge.Found && Math.Abs(vBridge.DeckZ - v.State.Z) <= 2.5
                ? vBridge.DeckZ
                : VehicleTerrain.HeightAt((float)v.State.X, (float)v.State.Y);

            if (double.IsNaN(fz) || Math.Abs(fz - v.State.Z) > 3.0) fz = v.State.Z;
            return Vehicle.ToPosition(v.State.X, v.State.Y, fz + 0.05, Vehicle.YawOnly(v.State.Heading));
        }

        /// <summary>Moves a body the server owns (a falling player): loads ahead, places, relocates. No echo to its client.</summary>
        public static void MoveBody(Player player, Position pos)
        {
            var prevLb = player.Location.Landblock;
            var id = new LandblockId(pos.Cell);
            if (pos.Landblock != prevLb && !LandblockManager.IsLoaded(id))
                LandblockManager.GetLandblock(id, true);
            player.Location = pos;
            player.PhysicsObj.set_current_pos(new Physics.Common.Position(pos));
            if (pos.Landblock != prevLb)
                LandblockManager.RelocateObjectForPhysics(player, true);
            player.NotifyLandblocks();
        }

        /// <summary>A vehicle event for one capable player, when the vehicle object is already gone.</summary>
        public static void SendEventTo(Player player, uint vehicle, VehicleEventKind kind, float value, Position at, uint aux = 0)
        {
            if (!HasCap(player?.Session, VehicleWire.CapObserve))
                return;
            SendTo(null, player.Session, new VehicleEventMsg
            {
                Vehicle = vehicle, Kind = (uint)kind, Step = 0, Subject = player.Guid.Full, Cell = at.Cell, Position = at.Pos, Value = value, Aux = aux,
            });
        }

        internal static uint ClassifySideliftRefusalReason(string error)
        {
            if (string.IsNullOrEmpty(error))
                return (uint)SideliftRefusalReason.Generic;
            if (error.Contains("door", StringComparison.OrdinalIgnoreCase))
                return (uint)SideliftRefusalReason.DoorsOpen;
            if (error.Contains("twistlock", StringComparison.OrdinalIgnoreCase))
                return (uint)SideliftRefusalReason.TwistlocksLocked;
            if (error.Contains("slope", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("6 deg", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("invalid terrain", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("underwater", StringComparison.OrdinalIgnoreCase))
                return (uint)SideliftRefusalReason.SlopeExceeded;
            if (error.Contains("Park tractor", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("Stop tractor", StringComparison.OrdinalIgnoreCase))
                return (uint)SideliftRefusalReason.TractorNotParked;
            if (error.Contains("Deploy stabilizing outriggers", StringComparison.OrdinalIgnoreCase))
                return (uint)SideliftRefusalReason.OutriggersNotPlanted;
            if (error.Contains("obstructs", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("obstructed", StringComparison.OrdinalIgnoreCase))
                return (uint)SideliftRefusalReason.ZoneObstructed;
            if (error.Contains("already in progress", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("Retract outriggers", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("while cranes are active", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("mid-air", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("while sidelifter is active", StringComparison.OrdinalIgnoreCase))
                return (uint)SideliftRefusalReason.SequenceInProgress;
            return (uint)SideliftRefusalReason.Generic;
        }

        internal static uint ClassifyPalletJackFailureReason(string error)
        {
            if (string.IsNullOrEmpty(error))
                return (uint)PalletJackEventReason.Completed;
            if (error.Contains("Stow/power-down", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("mast/turret", StringComparison.OrdinalIgnoreCase))
                return (uint)PalletJackEventReason.StowDeployableFirst;
            if (error.Contains("ISO LIFO", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("blocked by Bay", StringComparison.OrdinalIgnoreCase))
                return (uint)PalletJackEventReason.LifoBlocked;
            if (error.Contains("Open container doors", StringComparison.OrdinalIgnoreCase))
                return (uint)PalletJackEventReason.ContainerDoorsClosed;
            if (error.Contains("Lower forks", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("Too far from", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("Move within", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("Move pallet jack", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("closer to bay", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("inside container", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("within 1.6 m", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("within 4.5 m", StringComparison.OrdinalIgnoreCase))
                return (uint)PalletJackEventReason.OutOfRangeOrForks;
            if (error.Contains("another player", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("Already operating another", StringComparison.OrdinalIgnoreCase))
                return (uint)PalletJackEventReason.OperatedByOther;
            return (uint)PalletJackEventReason.Completed;
        }

        /// <summary>Server-side placement of a body with a forced position update (the client snaps to it).</summary>
        public static void PlaceBody(Player player, Position pos, Vehicle v = null)
        {
            var prevLb = player.Location.Landblock;
            player.Location = pos;
            player.PhysicsObj.set_current_pos(new Physics.Common.Position(pos));
            if (pos.Landblock != prevLb)
            {
                if (v != null) Relocate(player, v);
                else LandblockManager.RelocateObjectForPhysics(player, true);
            }
            player.LastGroundPos = new Position(pos);
            player.Sequences.GetNextSequence(Network.Sequence.SequenceType.ObjectForcePosition);
            player.SendUpdatePosition();
        }

        public static Player PilotOf(Vehicle v)
        {
            var guid = v.Pilot;
            if (guid == 0) return null;
            var p = PlayerManager.GetOnlinePlayer(guid);
            if (p == null || p.PhysicsObj == null || p.IsLoggingOut || p.IsDead)
                return null;
            return p;
        }

        /// <summary>
        /// Player.OnDeath hook (any thread: a war spell's collision kills on a landblock-group thread, a fall's landing inside
        /// VehicleBailout.Tick's loop): only queue — the unseat / landing runs on the world thread (ProcessDeaths).
        /// </summary>
        public static void OnPlayerDeath(Player player)
        {
            if (player != null && (IsSeated(player) || VehicleBailout.IsFalling(player) || IsOperatingPalletJack(player)))
                deaths.Enqueue(player);
        }

        /// <summary>A dead pilot leaves the seat (the body on the ground beside the vehicle: no corpse in the sky); a dead faller lands.</summary>
        static void ProcessDeaths()
        {
            while (deaths.TryDequeue(out var dp))
            {
                ReleasePalletJackForPlayer(dp);
                if (VehicleBailout.IsFalling(dp))
                    VehicleBailout.LandNow(dp);
                var dv = VehicleOf(dp);
                if (dv != null)
                    Unseat(dv, dp, placeOnGround: true);
            }
        }

        /// <summary>
        /// A biota bool the server sets while the character is seated in a vehicle or in a server-owned fall, and clears when the
        /// body is back on the ground: the periodic save (every 5 min) carries it, so a crash mid-flight is recognized at login.
        /// A custom id outside retail's PropertyBool range (biota property types are u16).
        /// </summary>
        public const PropertyBool AirborneSaveMark = (PropertyBool)9001;

        public static void MarkAirborne(Player p, bool on)
        {
            if (p == null) return;
            if (on) p.SetProperty(AirborneSaveMark, true);
            else if (p.GetProperty(AirborneSaveMark) != null) p.RemoveProperty(AirborneSaveMark);
        }

        /// <summary>
        /// WorldManager.DoPlayerEnterWorld hook: a character saved in the sky (the periodic save of a pilot / faller before a
        /// crash, an OOM kill or a power loss: AirborneSaveMark) or in the non-existent landblock 0xFF enters the world on the
        /// ground beneath. Saves from before the mark existed: only when more than 150 m above the ground.
        /// </summary>
        public static void SanitizeLoginLocation(Player p)
        {
            var loc = p?.Location;
            if (loc == null)
                return;
            var marked = p.GetProperty(AirborneSaveMark) == true;
            if (marked) MarkAirborne(p, false);
            if (loc.Indoors)
                return;
            var (x, y, z) = Vehicle.ToGlobal(loc);
            var offMap = loc.LandblockId.LandblockX > 254 || loc.LandblockId.LandblockY > 254;
            var g = VehicleTerrain.HeightAt((float)x, (float)y);
            var above = float.IsNaN(g) ? 0.0 : z - g;
            if (!offMap && (float.IsNaN(g) || above < (marked ? 2.0 : 150.0)))
                return;
            bool isDericost = loc.LandblockId.Continent == 1 || y >= Vehicle.DericostYOffset;
            x = ClampBodyX(x);
            y = ClampBodyY(y, isDericost);
            var gz = VehicleTerrain.HeightAt((float)x, (float)y);
            var fixedPos = Vehicle.ToPosition(x, y, (float.IsNaN(gz) ? z : gz) + 0.05, loc.Rotation);
            log.Warn($"[VEHICLE] {p.Name} was saved in the air ({loc.ToLOCString()}, {(float.IsNaN(g) ? double.NaN : z - g):0} m above the ground): entering at {fixedPos.ToLOCString()}");
            p.Location = fixedPos;
        }

        /// <summary>Player.LogOut hook: never save a pilot in the air (DESIGN §4.3).</summary>
        public static void OnPlayerLogout(Player player)
        {
            ReleasePalletJackForPlayer(player);
            if (VehicleBailout.IsFalling(player))
                VehicleBailout.LandNow(player);
            var v = VehicleOf(player);
            if (v != null)
                Unseat(v, player, placeOnGround: true);
        }

        /// <summary>
        /// Player.Teleport hook: any teleport (portal, recall, admin) leaves the vehicle first. A pilot unseated in the air
        /// also gets a Touchdown with no placement (cell 0, value -1), as VehicleBailout.Cancel sends a faller: its client
        /// otherwise takes the bare seat release for the first half of a bail (the bail hand-off) and holds the body on
        /// the empty aircraft's seat until its own bound, over the teleport's destination (the wasm movement tick snaps the
        /// body to any seat lock). Sent right after the seat release, on the same ordered game-event stream, so it reaches
        /// the client ahead of PlayerTeleport and the destination UpdatePosition; the wasm releases any lock on it.
        /// </summary>
        public static void OnPlayerTeleport(Player player)
        {
            ReleasePalletJackForPlayer(player);
            VehicleBailout.Cancel(player);
            var v = VehicleOf(player);
            if (v != null)
            {
                Unseat(v, player, placeOnGround: false);
                SendEventTo(player, v.Guid.Full, VehicleEventKind.Touchdown, -1f, new Position());
            }
        }

        // ================================================================ spawn / despawn

        public static Vehicle Spawn(Player by, VehicleProfile profile, out string error, double spawnDist = 6.0)
        {
            error = null;
            if (!Enabled) { error = "vehicles_enabled is off (@modifybool vehicles_enabled true)"; return null; }
            if (by.Location.Indoors) { error = "outdoors only"; return null; }

            var (px, py, _) = Vehicle.ToGlobal(by.Location);
            var heading = HeadingOf(by.Location.Rotation);
            // 6 m ahead: clear of the caller, inside the 8 m boarding range
            var gx = px + spawnDist * Math.Sin(heading);
            var gy = py + spawnDist * Math.Cos(heading);
            var gz = VehicleTerrain.Ground(gx, gy);
            if (double.IsNaN(gz)) { error = "no terrain there"; return null; }

            ApplyEnvelopeOverrides(profile);
            ObjectGuid guid;
            try
            {
                guid = GuidManager.NewDynamicGuid();
            }
            catch (NullReferenceException)
            {
                guid = new ObjectGuid(0x75000000u | ((uint)new Random().Next(0x00010000, 0x000FFFFF)));
            }
            var v = new Vehicle(Vehicle.BuildWeenie(profile), guid, profile);
            if (profile.Locomotion == VehicleLocomotion.Ground)
            {
                v.GroundState = new GroundState
                {
                    X = gx, Y = gy, Z = gz, Heading = GroundModel.WrapHeading(heading), Mode = VehicleMode.Parked, GroundFlags = 1, SurfaceFamily = 0
                };
                v.State = v.GroundState.ToFlightState();
            }
            else if (profile.Locomotion == VehicleLocomotion.Marine)
            {
                v.MarineState = new MarineState
                {
                    X = gx, Y = gy, Z = 0.0, Heading = FlightModel.WrapHeading(heading), Mode = VehicleMode.Parked, WaterDepthM = MarineModel.FairwayDepthM, UkcM = MarineModel.FairwayDepthM - 3.80
                };
                v.State = v.MarineState.ToFlightState();
            }
            else
            {
                v.State = new FlightState { X = gx, Y = gy, Z = gz, Heading = FlightModel.WrapHeading(heading), Mode = VehicleMode.Parked };
            }
            v.VCap = SpeedCap;
            v.SpawnedBy = by.Guid.Full;
            v.EmptySinceUtc = DateTime.UtcNow;
            v.Location = v.VehiclePosition();
            if (!Deployables.DeployableManager.TryEnterWorld(v))
            {
                try { GuidManager.RecycleDynamicGuid(guid); } catch (NullReferenceException) { }
                error = "EnterWorld failed (placement)";
                return null;
            }
            vehicles[guid.Full] = v;
            log.Info($"[VEHICLE] {by.Name} spawned {profile.Key} 0x{guid.Full:X8} at {v.Location.ToLOCString()} (ceiling {profile.CeilingAgl:0} m AGL, climb {profile.ClimbMax:0.#} m/s)");
            return v;
        }

        public static Vehicle SpawnAutonomous(VehicleProfile profile, double gx, double gy, double gz, double heading, out string error, uint ownerMonarchId = 0, string ownerMonarchName = "")
        {
            error = null;
            if (!Enabled) { error = "vehicles_enabled is off"; return null; }
            if (profile == null) { error = "vehicle profile required"; return null; }

            ApplyEnvelopeOverrides(profile);
            ObjectGuid guid;
            try
            {
                guid = GuidManager.NewDynamicGuid();
            }
            catch (NullReferenceException)
            {
                guid = new ObjectGuid(0x75000000u | ((uint)new Random().Next(0x00010000, 0x000FFFFF)));
            }

            double safeZ = profile.Locomotion == VehicleLocomotion.Marine ? 0.0 : gz;
            if (profile.Locomotion != VehicleLocomotion.Marine && !double.IsFinite(safeZ))
            {
                var sampled = VehicleTerrain.Ground(gx, gy);
                safeZ = double.IsFinite(sampled) ? sampled : 0.0;
            }

            var v = new Vehicle(Vehicle.BuildWeenie(profile), guid, profile)
            {
                IsAutonomousLogistics = true,
                OwnerMonarchId = ownerMonarchId,
                OwnerMonarchName = ownerMonarchName ?? "",
                SpawnedBy = ownerMonarchId,
                VCap = SpeedCap,
                EmptySinceUtc = DateTime.UtcNow,
            };

            if (profile.Locomotion == VehicleLocomotion.Ground)
            {
                v.GroundState = new GroundState
                {
                    X = gx, Y = gy, Z = safeZ, Heading = GroundModel.WrapHeading(heading), Mode = VehicleMode.Driving, GroundFlags = 0, SurfaceFamily = 0
                };
                v.State = v.GroundState.ToFlightState();
            }
            else if (profile.Locomotion == VehicleLocomotion.Marine)
            {
                v.MarineState = new MarineState
                {
                    X = gx, Y = gy, Z = 0.0, Heading = FlightModel.WrapHeading(heading), Mode = VehicleMode.Driving, WaterDepthM = MarineModel.FairwayDepthM, UkcM = MarineModel.FairwayDepthM - 3.80
                };
                v.State = v.MarineState.ToFlightState();
            }
            else
            {
                v.State = new FlightState { X = gx, Y = gy, Z = safeZ, Heading = FlightModel.WrapHeading(heading), Mode = VehicleMode.Flight };
            }

            v.Location = v.VehiclePosition();

            // Ocean Corridor [48960, 68928) has no Dereth/Dericost landblocks: Vehicle.ToPosition clamps lbY to 254,
            // so calling TryEnterWorld/LandblockManager.AddObject in live ACE would falsely attach the vessel to
            // Dereth's north coast up to ~20 km south of its true MarineState.Y.
            bool inOceanCorridor = gy >= LandblockManager.OceanCorridorYMin && gy < LandblockManager.OceanCorridorYMax;
            if (!inOceanCorridor || Deployables.DeployableManager.EnterWorldOverrideForTesting != null)
            {
                if (!Deployables.DeployableManager.TryEnterWorld(v))
                {
                    try { GuidManager.RecycleDynamicGuid(guid); } catch (NullReferenceException) { }
                    error = "EnterWorld failed (autonomous placement)";
                    return null;
                }
            }

            vehicles[guid.Full] = v;
            return v;
        }

        public static void Despawn(Vehicle v, string why)
        {
            if (!vehicles.Remove(v.Guid.Full))
                return;
            if (v.HitchedTrailerGuid != 0)
            {
                var trailer = Deployables.DeployableManager.GetDeployable(v.HitchedTrailerGuid) as Deployables.SemiTrailerDeployable;
                UnhitchTrailer(v, trailer, null, broadcastEvents: v.PhysicsObj != null);
            }
            for (var i = 0; i < v.SeatOccupants.Length; i++)
            {
                var occ = v.SeatOccupants[i] != 0 ? PlayerManager.GetOnlinePlayer(v.SeatOccupants[i]) : null;
                if (occ != null)
                    Unseat(v, occ, placeOnGround: true);
                else if (v.SeatOccupants[i] != 0)
                {
                    seated.TryRemove(v.SeatOccupants[i], out _);
                    v.SeatOccupants[i] = 0;
                }
            }
            if (v.PhysicsObj != null)
            {
                var also = PilotOf(v) ?? (v.SpawnedBy != 0 ? PlayerManager.GetOnlinePlayer(v.SpawnedBy) : null);
                BroadcastEvent(v, VehicleEventKind.Despawn, 0, 0f, alsoTo: also);
            }
            else if (v.ProfileSentTo.Count > 0)
            {
                try
                {
                    var pos = v.VehiclePosition();
                    var despawnMsg = new VehicleEventMsg
                    {
                        Vehicle = v.Guid.Full,
                        Kind = (uint)VehicleEventKind.Despawn,
                        Step = v.SimStep,
                        Subject = 0,
                        Cell = pos.Cell,
                        Position = pos.Pos,
                        Value = 0f,
                    };
                    foreach (var observerGuid in v.ProfileSentTo)
                    {
                        var obs = PlayerManager.GetOnlinePlayer(observerGuid);
                        if (obs?.Session != null && HasCap(obs.Session, VehicleWire.CapObserve))
                            SendTo(v, obs.Session, despawnMsg);
                    }
                }
                catch { }
                v.ProfileSentTo.Clear();
            }
            log.Info($"[VEHICLE] despawn {v.Name} 0x{v.Guid.Full:X8} ({why})");
            if (v.DeployedRadar != null && !v.DeployedRadar.IsDestroyed)
            {
                AirDefense.AirDefenseManager.UnregisterStation(v.DeployedRadar.Guid.Full);
                v.DeployedRadar.Destroy();
                v.DeployedRadar = null;
            }
            if (!v.IsDestroyed)
                v.Destroy();
        }

        /// <summary>@vehicle rearm: full guns, rails and bomb stations now (and the capable clients told).</summary>
        public static void RearmNow(Vehicle v)
        {
            v.Rearm();
            v.Costs.Rearms++;
            BroadcastEvent(v, VehicleEventKind.Rearmed, v.Pilot, 0f);
        }

        public static double HeadingOf(Quaternion q)
        {
            var fwd = Vector3.Transform(Vector3.UnitY, q);
            return FlightModel.WrapHeading(Math.Atan2(fwd.X, fwd.Y));
        }

        // ================================================================ costs (@vehicles)

        public static string CostReport()
        {
            var sb = new StringBuilder();
            var now = DateTime.UtcNow;
            sb.AppendLine(VehicleStreaming.Report() + $"; sight radius {SightRadius:0.#} m; " + VehicleBailout.Report() + "; " + VehicleOrdnance.Report());
            sb.AppendLine($"wide-sight visibility: {VisCalls} cell changes, worst gather+admit {VisMaxHandleMs:0.0} ms, worst CreateObjects {VisMaxEnqueueMs:0.0} ms, most new per call {VisMaxNew}, deferred {Physics.Common.ObjectMaint.WideSightDeferred}; worst single CreateObject {CoWorstMs:0.0} ms ({CoWorstDesc}), >=20 ms {CoOver20Ms}");
            sb.AppendLine(LandblockManager.LockReport());
            sb.AppendLine(WorldTickMonitor.Report() + $"; warm-up {(double.IsNaN(WarmupMs) ? "pending" : $"{WarmupMs:0} ms")}");
            sb.AppendLine($"vehicles: {vehicles.Count} active, enabled={Enabled}, cap={SpeedCap:0.#} m/s, wake={PropertyManager.GetBool("landblock_wake_on_entry", false).Item}; " +
                $"steps {TotalSteps}, landblock loads {TotalLandblockLoads}, tick {LastTickMicros:0} us (max {MaxTickMicros:0}), terrain cache {VehicleTerrain.CachedLandblocks} lb");
            foreach (var v in vehicles.Values)
            {
                var pilot = PilotOf(v);
                var c = v.Costs;
                var known = pilot?.PhysicsObj?.ObjMaint.GetKnownObjectsValues().Count ?? 0;
                var age = Math.Max(1.0, (now - v.SpawnedUtc).TotalSeconds);
                sb.AppendLine($"0x{v.Guid.Full:X8} {v.Profile.Key} {VehicleMode.Name(v.State.Mode)} at {v.Location.ToLOCString()} " +
                    $"speed {v.State.Speed:0.0} m/s ({v.State.Speed * 3.6:0} km/h) agl {v.State.Z - VehicleTerrain.Ground(v.State.X, v.State.Y):0.0} m");
                sb.AppendLine($"   pilot {(pilot != null ? pilot.Name : "-")} | steps {c.Steps} avg {(c.Steps > 0 ? c.StepMicrosTotal / c.Steps : 0):0.0} us max {c.StepMicrosMax:0} us" +
                    $" | lb loads {c.LandblockLoads} (60s: {c.LoadsLast60s(now)}) | input depth {v.Input.Depth} subst {v.Input.Substituted} late {v.Input.LateDropped} dup {v.Input.Duplicates} reanchor {v.Input.Reanchors} stalls {v.Stalls} catchups {v.CatchUps} debt {v.StepDebt}" +
                    $" | pilot knows {known} objs | {c.MessagesSent} msgs {c.BytesSent / age:0} B/s | quarrels {c.BoltsFired} hits {c.BoltsHit} left {v.Ammo} | bolts {c.MissilesFired} rails 0x{v.MissileMask:X2} | bombs {c.BombsDropped} hit {c.BombHits} killed {c.BombKills} stations 0x{v.BombMask:X2} | rearms {c.Rearms}");
                var ws = c.WarnSamples.OrderBy(x => x).ToList();
                sb.AppendLine($"   first sight (server, in flight): {c.FirstSights} objects, ahead {(c.FirstSights > 0 ? 100.0 * c.FirstSightsAhead / c.FirstSights : 0):0}%, " +
                    $">=1 s warning {(c.FirstSights > 0 ? 100.0 * c.FirstSightsOver1s / c.FirstSights : 0):0}%, median warning {(ws.Count > 0 ? ws[ws.Count / 2] : 0):0.00} s, mean distance {(c.FirstSights > 0 ? c.FirstSightDistTotal / c.FirstSights : 0):0} m");
                sb.AppendLine($"   tick max {c.TickMsMax:0.0} ms, stalls>50ms {c.Stalls50} | relocations {c.Relocations} avg {(c.Relocations > 0 ? c.RelocateMsTotal / c.Relocations : 0):0.0} ms max {c.RelocateMsMax:0.0} ms" +
                    $" | loads on arrival {c.LandblockLoads} (avg {(c.LandblockLoads > 0 ? c.LoadMsTotal / Math.Max(1, c.LandblockLoads) : 0):0.0} ms/lb, max call {c.LoadMsMax:0.0} ms)" +
                    $" | preloads {v.Stream.Preloads} (max {v.Stream.PreloadMsMax:0.0} ms; construct {v.Stream.ConstructMsTotal / Math.Max(1, v.Stream.Preloads):0.0} / init {v.Stream.InitMsTotal / Math.Max(1, v.Stream.Preloads):0.0} ms avg) lead {v.Stream.LeadSeconds:0.0} s back-pressure {v.BackPressure} ({v.Stream.BackPressureEvents} events) vCap {v.VCap:0.#}");
            }
            return sb.ToString();
        }
    }
}
