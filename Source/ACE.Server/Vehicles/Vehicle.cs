using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WorldObjects;

using Position = ACE.Entity.Position;

namespace ACE.Server.Vehicles
{
    /// <summary>
    /// Pilot input queue (DESIGN.md §4.3): the server consumes one input per step, in sequence order, never waiting.
    /// A missing input is substituted with the last one and its sequence number is consumed (a late copy is then
    /// dropped), so the ack always means "the state after step N of the pilot's inputs".
    /// </summary>
    public sealed class PilotInputQueue
    {
        readonly SortedDictionary<uint, VehicleInputFrame> pending = new SortedDictionary<uint, VehicleInputFrame>();

        public bool Started;
        public uint LastConsumedSeq;
        public VehicleInputFrame Last;
        public DateTime LastReceivedUtc = DateTime.MinValue;

        // counters
        public long Received, Duplicates, LateDropped, Substituted, Reanchors, Overflow;

        /// <summary>Frames buffered and not yet consumed.</summary>
        public int Depth => pending.Count;

        public uint NewestSeq;

        /// <summary>Jitter buffer: wait for this many frames before the first consume.</summary>
        public const int StartDepth = 2;
        /// <summary>Above this depth the manager runs a catch-up step.</summary>
        public const int HighWater = 4;
        /// <summary>
        /// Above this depth the oldest frames are dropped (bounded latency). Dropping SKIPS sequence numbers the server
        /// never stepped (the pilot then sees an N-step correction), so it is only a guard against a client that sends
        /// faster than real time; a burst after a client stall is absorbed and repaid as step debt instead.
        /// </summary>
        public const int MaxDepth = 150;
        /// <summary>A frame this far behind the consumed sequence means the client stalled: re-anchor on it.</summary>
        public const uint ReanchorGap = 45;

        public void Add(VehicleInput msg, DateTime nowUtc)
        {
            LastReceivedUtc = nowUtc;
            foreach (var f in msg.Frames)
            {
                Received++;
                if (f.Seq > NewestSeq) NewestSeq = f.Seq;
                if (Started && f.Seq <= LastConsumedSeq)
                {
                    if (LastConsumedSeq - f.Seq > ReanchorGap && f.Seq == msg.Frames[0].Seq)
                    {
                        // the client fell far behind the server (its tab stalled): re-anchor on its newest frame
                        pending.Clear();
                        LastConsumedSeq = f.Seq - 1;
                        pending[f.Seq] = f;
                        Reanchors++;
                    }
                    else if (LastConsumedSeq - f.Seq <= 2)
                        Duplicates++; // redundant copy
                    else
                        LateDropped++;
                    continue;
                }
                if (pending.ContainsKey(f.Seq))
                {
                    Duplicates++;
                    continue;
                }
                pending[f.Seq] = f;
            }
            while (pending.Count > MaxDepth)
            {
                using var e = pending.Keys.GetEnumerator();
                e.MoveNext();
                var oldest = e.Current;
                pending.Remove(oldest);
                Overflow++;
                if (Started && oldest > LastConsumedSeq) LastConsumedSeq = oldest;
            }
        }

        /// <summary>A frame this many sequence numbers past the expected one means the expected one is lost (3× redundancy).</summary>
        public const uint LostGap = 3;

        /// <summary>
        /// True when the next step can run on the pilot's own input: the expected frame is buffered, or it is lost
        /// (newer frames are buffered past the redundancy window, so Next substitutes it), or the jitter buffer filled.
        /// False = wait (the manager stalls this step and repays it when the frame arrives).
        /// </summary>
        public bool HasNext()
        {
            if (!Started)
                return pending.Count >= StartDepth;
            var expected = LastConsumedSeq + 1;
            if (pending.ContainsKey(expected))
                return true;
            return pending.Count > 0 && NewestSeq >= expected + LostGap;
        }

        /// <summary>No frame at all for this long: the pilot's client is gone or frozen.</summary>
        public bool Starving(DateTime nowUtc, double seconds) => (nowUtc - LastReceivedUtc).TotalSeconds > seconds;

        /// <summary>The input for the next step. Substituted = the pilot's frame for this sequence had not arrived.</summary>
        public VehicleInputFrame Next(out bool substituted)
        {
            if (!Started)
            {
                if (pending.Count < StartDepth)
                {
                    substituted = true;
                    return Last; // idle (zero) input until the jitter buffer fills
                }
                using var e = pending.Keys.GetEnumerator();
                e.MoveNext();
                LastConsumedSeq = e.Current - 1;
                Started = true;
            }
            var expected = LastConsumedSeq + 1;
            if (pending.TryGetValue(expected, out var frame))
            {
                pending.Remove(expected);
                LastConsumedSeq = expected;
                Last = frame;
                substituted = false;
                return frame;
            }
            // missing: drop anything older (cannot happen, kept for safety) and substitute
            LastConsumedSeq = expected;
            Substituted++;
            substituted = true;
            var sub = Last;
            sub.Seq = expected;
            Last = sub;
            return sub;
        }

        public void Reset()
        {
            pending.Clear();
            Started = false;
            LastConsumedSeq = 0;
            NewestSeq = 0;
            Last = default;
        }
    }

    /// <summary>Per-vehicle cost counters (DESIGN.md §4.10).</summary>
    public sealed class VehicleCosts
    {
        public long Steps;
        public double StepMicrosTotal;
        public double StepMicrosMax;
        public long LandblockLoads;
        public long BytesSent;
        public long MessagesSent;
        public long BoltsFired, BoltsHit;
        public long MissilesFired, BombsDropped, BombHits, BombKills, Rearms;
        public long Corrections; // substituted steps seen by the pilot
        public double TickMsMax, LastRelocateMs, RelocateMsTotal, RelocateMsMax, LoadMsTotal, LastLoadMs, LoadMsMax;
        public long Stalls50, Relocations;
        public long FirstSights, FirstSightsAhead, FirstSightsOver1s;
        public double PhaseVehicleMs, PhasePilotMs, PhasePilotRelocMonstersMs, PhaseSendMs, PhaseStreamMs;
        public double FirstSightDistTotal;
        public readonly List<double> WarnSamples = new List<double>();
        public readonly Queue<DateTime> RecentLoads = new Queue<DateTime>();

        public int LoadsLast60s(DateTime now)
        {
            while (RecentLoads.Count > 0 && (now - RecentLoads.Peek()).TotalSeconds > 60)
                RecentLoads.Dequeue();
            return RecentLoads.Count;
        }
    }

    /// <summary>
    /// A vehicle in the world (DESIGN.md §4.1): a standard world object (CreateObject / UpdatePosition with the
    /// profile's retail stand-in Setup, so every client sees it) whose motion is owned by VehicleManager.
    /// Not persisted (IsDynamicThatShouldPersistToShard returns false for vehicles).
    /// </summary>
    public class Vehicle : WorldObject
    {
        /// <summary>Custom weenie class id for vehicles (outside the retail content range; never in the world DB).</summary>
        public const uint VehicleWeenieClassId = 4_000_001;
        public const uint ContainerShipFeederWeenieClassId = 4_000_050;

        public VehicleProfile Profile { get; private set; }
        public FlightParams Params { get; private set; }
        public GroundParams GroundParams { get; private set; }
        public MarineParams MarineParams { get; private set; }
        public FlightState State;
        public GroundState GroundState;
        public MarineState MarineState;
        public bool IsAutonomousLogistics { get; set; }
        public uint OwnerMonarchId { get; set; }
        public string OwnerMonarchName { get; set; } = "";
        public MarineInput? AutonomousMarineInput { get; set; }
        public GroundInput? AutonomousGroundInput { get; set; }
        public float FuelLiters { get; set; } = 300.0f;
        public readonly List<uint> Bay06ReeferContainerGuids = new List<uint>();

        public bool HasBay06ReeferPower =>
            Profile?.VehicleClass == (byte)VehicleClass.ContainerShipFeeder &&
            !IsDestroyed &&
            FuelLiters > 0.0f;

        public bool DockReeferInBay06(Deployables.IsoContainerDeployable container)
        {
            if (Profile?.VehicleClass != (byte)VehicleClass.ContainerShipFeeder || IsDestroyed)
                return false;
            if (container == null || container.IsDestroyed || !Deployables.IsoContainerDeployable.IsReeferWcid(container.Wcid))
                return false;

            if (!Bay06ReeferContainerGuids.Contains(container.Guid.Full))
                Bay06ReeferContainerGuids.Add(container.Guid.Full);
            container.ExternalReeferPowerConnected = HasBay06ReeferPower;
            return true;
        }

        public bool UndockReeferFromBay06(Deployables.IsoContainerDeployable container)
        {
            if (container == null)
                return false;
            bool removed = Bay06ReeferContainerGuids.Remove(container.Guid.Full);
            container.ExternalReeferPowerConnected = false;
            return removed;
        }

        public void SyncBay06ReeferPower()
        {
            bool powered = HasBay06ReeferPower;
            for (int i = Bay06ReeferContainerGuids.Count - 1; i >= 0; i--)
            {
                var guid = Bay06ReeferContainerGuids[i];
                var container = Deployables.DeployableManager.GetDeployable(guid) as Deployables.IsoContainerDeployable;
                if (container == null || container.IsDestroyed || container.IsPacked)
                {
                    Bay06ReeferContainerGuids.RemoveAt(i);
                    continue;
                }
                container.ExternalReeferPowerConnected = powered;
            }
        }
        public uint SimStep;
        public double StepAccumulator;
        /// <summary>Steps owed to real time: stalls while the pilot's input had not arrived, repaid when it does.</summary>
        public int StepDebt;
        public long Stalls, CatchUps;
        public uint[] SeatOccupants;
        public byte CargoMask { get; set; } = 0;
        public PalletSize PalletSize0 { get; set; } = PalletSize.None;
        public PalletSize PalletSize1 { get; set; } = PalletSize.None;
        public uint CargoSlot0Wcid { get; set; } = 0;
        public uint CargoSlot1Wcid { get; set; } = 0;

        // HBV1 v6: articulated trailer coupling
        public uint HitchedTrailerGuid { get; set; }
        public float TrailerHeading { get; set; }
        public float TrailerPitch { get; set; }
        public byte TrailerFlags { get; set; }
        public TrailerKinematicState TrailerState;

        public static readonly Vector3 FullPalletOffset = new Vector3(0.00f, -1.15f, 0.72f);
        private readonly object _cargoLock = new object();
        public static readonly Vector3 Slot0HalfOffset = new Vector3(-0.3048f, -1.15f, 0.72f);
        public static readonly Vector3 Slot1HalfOffset = new Vector3(+0.3048f, -1.15f, 0.72f);

        public bool LoadFullPallet(uint wcid)
        {
            if (wcid == 0) return false;
            lock (_cargoLock)
            {
                if (CargoMask != 0) return false;
                CargoMask = 0x07;
                PalletSize0 = PalletSize.Full;
                PalletSize1 = PalletSize.Full;
                CargoSlot0Wcid = wcid;
                CargoSlot1Wcid = wcid;
                _legacyCargoLoaded = true;
                return true;
            }
        }

        public bool LoadHalfPallet(int slot, uint wcid)
        {
            if (wcid == 0) return false;
            lock (_cargoLock)
            {
                if (slot == 0)
                {
                    if ((CargoMask & 0x01) != 0 || (CargoMask & 0x04) != 0) return false;
                    CargoMask |= 0x01;
                    PalletSize0 = PalletSize.Half;
                    CargoSlot0Wcid = wcid;
                    _legacyCargoLoaded = true;
                    return true;
                }
                else if (slot == 1)
                {
                    if ((CargoMask & 0x02) != 0 || (CargoMask & 0x04) != 0) return false;
                    CargoMask |= 0x02;
                    PalletSize1 = PalletSize.Half;
                    CargoSlot1Wcid = wcid;
                    _legacyCargoLoaded = true;
                    return true;
                }
                return false;
            }
        }

        public bool UnloadSlot(int slot, out uint wcid)
        {
            wcid = 0;
            if (slot < 0 || slot > 1) return false;

            lock (_cargoLock)
            {
                if ((CargoMask & 0x04) != 0)
                {
                    wcid = CargoSlot0Wcid;
                    CargoMask = 0;
                    PalletSize0 = PalletSize.None;
                    PalletSize1 = PalletSize.None;
                    CargoSlot0Wcid = 0;
                    CargoSlot1Wcid = 0;
                    _legacyCargoLoaded = false;
                    return true;
                }
                if (slot == 0 && (CargoMask & 0x01) != 0)
                {
                    wcid = CargoSlot0Wcid;
                    CargoMask &= 0xFE;
                    PalletSize0 = PalletSize.None;
                    CargoSlot0Wcid = 0;
                    if (CargoMask == 0) _legacyCargoLoaded = false;
                    return true;
                }
                if (slot == 1 && (CargoMask & 0x02) != 0)
                {
                    wcid = CargoSlot1Wcid;
                    CargoMask &= 0xFD;
                    PalletSize1 = PalletSize.None;
                    CargoSlot1Wcid = 0;
                    if (CargoMask == 0) _legacyCargoLoaded = false;
                    return true;
                }
                return false;
            }
        }

        private bool _legacyCargoLoaded = false;
        public bool CargoLoaded
        {
            get
            {
                lock (_cargoLock)
                {
                    return (CargoMask != 0) || (CargoSlot0Wcid != 0) || _legacyCargoLoaded;
                }
            }
            set
            {
                lock (_cargoLock)
                {
                    _legacyCargoLoaded = value;
                    if (!value)
                    {
                        CargoMask = 0;
                        PalletSize0 = PalletSize.None;
                        PalletSize1 = PalletSize.None;
                        CargoSlot0Wcid = 0;
                        CargoSlot1Wcid = 0;
                    }
                    else if (CargoMask == 0)
                    {
                        CargoMask = 0x07;
                        PalletSize0 = PalletSize.Full;
                        PalletSize1 = PalletSize.Full;
                        CargoSlot0Wcid = Profile?.CargoWcid != 0 ? Profile.CargoWcid : 4000002;
                        CargoSlot1Wcid = Profile?.CargoWcid != 0 ? Profile.CargoWcid : 4000002;
                    }
                }
            }
        }
        public AirDefense.RadarStation DeployedRadar { get; set; }
        public readonly PilotInputQueue Input = new PilotInputQueue();
        public bool LastStepSubstituted;
        // armament (VehicleWeapons / VehicleOrdnance): the profile's weapons by kind, in profile order
        public readonly int[] GunIdx, RailIdx, BombIdx;
        /// <summary>Firing order: rail ordinals inboard first, alternating left / right; bomb ordinals heaviest first.</summary>
        public readonly int[] RailOrder, BombOrder;
        /// <summary>Quarrels left in EACH gun (all guns fire together).</summary>
        public int GunRounds;
        /// <summary>Bit i = the i-th rail (RailIdx[i]) / bomb station (BombIdx[i]) is loaded.</summary>
        public byte MissileMask, BombMask;
        public int MissileCooldownSteps;
        public byte PrevButtons;
        public double FireAccumulator;
        public uint FireSeed = 0x9E3779B9;
        public readonly List<VehicleWeapons.PendingHit> PendingHits = new List<VehicleWeapons.PendingHit>();

        public struct RamCooldown
        {
            public DateTime HitUtc;
            public uint DueStep;
        }

        /// <summary>Per-creature hit-immunity cooldown (0.75s / 23 steps).</summary>
        public readonly Dictionary<uint, RamCooldown> RamCooldowns = new Dictionary<uint, RamCooldown>();
        /// <summary>Parked since (the rearm timer); MinValue while not parked.</summary>
        public DateTime ParkedSinceUtc = DateTime.MinValue;
        /// <summary>The pilot seat has been empty since (the idle-parked despawn).</summary>
        public DateTime EmptySinceUtc = DateTime.UtcNow;
        /// <summary>A parked, empty vehicle already placed in the world (TickVehicle skips re-placing it every tick).</summary>
        public bool PlacedIdle;

        /// <summary>Quarrels left across every gun (the state's Ammo).</summary>
        public int Ammo => GunRounds * GunIdx.Length;

        public bool FullyArmed =>
            GunRounds >= (GunIdx.Length > 0 ? (int)Profile.Weapons[GunIdx[0]].Magazine : 0)
            && MissileMask == FullMask(RailIdx.Length) && BombMask == FullMask(BombIdx.Length);

        static byte FullMask(int n) => (byte)((1 << Math.Min(8, n)) - 1);

        /// <summary>vehicle_infinite_ammo: refill magazines/rails/stations without touching the fire rate or cooldown.</summary>
        public void TopUp()
        {
            if (GunIdx.Length > 0)
                GunRounds = (int)Profile.Weapons[GunIdx[0]].Magazine;
            MissileMask = FullMask(RailIdx.Length);
            BombMask = FullMask(BombIdx.Length);
        }

        /// <summary>Guns, rails and bomb stations full (the landing rearm, @vehicle rearm).</summary>
        public void Rearm()
        {
            GunRounds = GunIdx.Length > 0 ? (int)Profile.Weapons[GunIdx[0]].Magazine : 0;
            MissileMask = FullMask(RailIdx.Length);
            BombMask = FullMask(BombIdx.Length);
            FireAccumulator = 0;
            MissileCooldownSteps = 0;
        }
        public float VCap;
        public bool BackPressure;
        /// <summary>The speed cap back-pressure imposes (float.MaxValue = none).</summary>
        public float BackPressureCap = float.MaxValue;
        public readonly VehicleStreamState Stream = new VehicleStreamState();
        public DateTime KeepAliveUtc = DateTime.MinValue;
        public DateTime RetailChatCheckUtc = DateTime.MinValue;
        /// <summary>An exit requested during Landing (completed when the vehicle parks).</summary>
        public uint ExitPending;
        public Player PendingUnseat;
        public DateTime SpawnedUtc = DateTime.UtcNow;
        public DateTime ModeSinceUtc = DateTime.UtcNow;
        public uint SpawnedBy;
        public readonly VehicleCosts Costs = new VehicleCosts();
        /// <summary>Fractional send accumulators (pilot 20 Hz, observers 10 Hz, standard UpdatePosition 10 Hz).</summary>
        public double PilotStateAcc, ObserverStateAcc, UpdatePosAcc;
        /// <summary>Sessions that were sent this vehicle's profile (guid → true).</summary>
        public readonly HashSet<uint> ProfileSentTo = new HashSet<uint>();

        public Vehicle(Weenie weenie, ObjectGuid guid, VehicleProfile profile) : base(weenie, guid)
        {
            Profile = profile;
            Params = FlightParams.FromProfile(profile);
            GroundParams = GroundParams.FromProfile(profile);
            MarineParams = MarineParams.FromProfile(profile);
            FuelLiters = profile.VehicleClass == (byte)VehicleClass.ContainerShipFeeder ? 25_000.0f : 300.0f;
            SeatOccupants = new uint[Math.Max(1, profile.Seats.Count)];
            GunIdx = profile.WeaponsOfKind(VehicleProfile.KindCrossbow).ToArray();
            RailIdx = profile.WeaponsOfKind(VehicleProfile.KindMissile).Take(8).ToArray();
            BombIdx = profile.WeaponsOfKind(VehicleProfile.KindBomb).Take(8).ToArray();
            // rails inboard first (|x|), left before right; bombs heaviest first, then left before right
            RailOrder = Enumerable.Range(0, RailIdx.Length)
                .OrderBy(i => Math.Round(Math.Abs(profile.Weapons[RailIdx[i]].Muzzle.X), 2)).ThenBy(i => profile.Weapons[RailIdx[i]].Muzzle.X).ToArray();
            BombOrder = Enumerable.Range(0, BombIdx.Length)
                .OrderByDescending(i => profile.ExtOf(BombIdx[i]).MassKg).ThenBy(i => profile.Weapons[BombIdx[i]].Muzzle.X).ToArray();
            Rearm();
            CargoLoaded = profile.CargoWcid != 0;
            State.Mode = VehicleMode.Parked;
            GroundState.Mode = VehicleMode.Parked;
            MarineState.Mode = VehicleMode.Parked;
        }

        /// <summary>Builds the in-memory weenie for a vehicle of this profile (Generic, stuck, ethereal, no gravity).</summary>
        public static Weenie BuildWeenie(VehicleProfile p)
        {
            var w = new Weenie
            {
                WeenieClassId = p.VehicleClass == (byte)VehicleClass.ContainerShipFeeder
                    ? ContainerShipFeederWeenieClassId
                    : VehicleWeenieClassId,
                ClassName = "hbvehicle_" + p.Key.Replace('-', '_'),
                WeenieType = WeenieType.Generic,
                PropertiesBool = new Dictionary<PropertyBool, bool>
                {
                    [PropertyBool.Stuck] = true,
                    [PropertyBool.Attackable] = false,
                    [PropertyBool.Ethereal] = true,
                    [PropertyBool.IgnoreCollisions] = true,
                    [PropertyBool.ReportCollisions] = false,
                    [PropertyBool.GravityStatus] = false,
                },
                PropertiesDID = new Dictionary<PropertyDataId, uint>
                {
                    [PropertyDataId.Setup] = p.StandInSetup,
                    [PropertyDataId.Icon] = 0x06003711, // the Drudge Balloon's icon (the radar / selection icon of every vehicle)
                },
                PropertiesFloat = new Dictionary<PropertyFloat, double>
                {
                    [PropertyFloat.DefaultScale] = p.StandInScale,
                    [PropertyFloat.UseRadius] = 6.0,
                    // never rot: ACE decays dynamic world objects without a TimeToRot after a few minutes
                    [PropertyFloat.TimeToRot] = -1.0,
                },
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.ItemType] = (int)ItemType.Misc,
                    [PropertyInt.ItemUseable] = (int)Usable.Remote,
                    [PropertyInt.ShowableOnRadar] = (int)ACE.Entity.Enum.RadarBehavior.ShowAlways,
                    [PropertyInt.RadarBlipColor] = (int)ACE.Entity.Enum.RadarColor.Yellow,
                    [PropertyInt.Value] = 0,
                    [PropertyInt.EncumbranceVal] = 0,
                    // the rails' war spells are resisted by the launcher's spellcraft (SpellProjectile IsWeaponSpell)
                    [PropertyInt.ItemSpellcraft] = p.RailSpellcraft,
                },
                PropertiesString = new Dictionary<PropertyString, string>
                {
                    [PropertyString.Name] = p.DisplayName,
                    [PropertyString.Use] = "A holtburger-web vehicle. Board it from a capable client.",
                },
            };
            return w;
        }

        public uint Pilot => SeatOccupants.Length > 0 ? SeatOccupants[0] : 0;

        public bool IsEmpty
        {
            get
            {
                if (SeatOccupants == null) return true;
                for (var i = 0; i < SeatOccupants.Length; i++)
                    if (SeatOccupants[i] != 0) return false;
                return true;
            }
        }

        public bool IsParked => State.Mode == VehicleMode.Parked;

        // ------------------------------------------------------------ geometry

        public static Quaternion Orientation(double heading, double pitch, double bank)
        {
            var qYaw = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float)-heading);
            var qPitch = Quaternion.CreateFromAxisAngle(Vector3.UnitX, (float)pitch);
            var qRoll = Quaternion.CreateFromAxisAngle(Vector3.UnitY, (float)bank);
            return Quaternion.Normalize(qYaw * qPitch * qRoll);
        }

        public static Quaternion YawOnly(double heading) => Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float)-heading);

        public const double DericostYOffset = 68928.0;

        /// <summary>Global AC metres → a landblock-local outdoor Position (cell = the outdoor land cell).</summary>
        public static Position ToPosition(double gx, double gy, double gz, Quaternion rot)
        {
            var continent = gy >= DericostYOffset ? 1u : 0u;
            var localGy = continent == 1u ? gy - DericostYOffset : gy;
            var lbX = (int)Math.Floor(gx / 192.0);
            var lbY = (int)Math.Floor(localGy / 192.0);
            // 0..254: ACE's landblock table is [255, 255] (landblock 0xFF does not exist) — a Position in 0xFF made
            // GetLandblock / IsLoaded throw IndexOutOfRange on the world thread (a seat tilted past the east edge, a muzzle)
            lbX = Math.Clamp(lbX, 0, 254);
            lbY = Math.Clamp(lbY, 0, 254);
            var lx = (float)(gx - lbX * 192.0);
            var ly = (float)(localGy - lbY * 192.0);
            lx = Math.Clamp(lx, 0.0f, 191.999f);
            ly = Math.Clamp(ly, 0.0f, 191.999f);
            var cellX = (uint)(lx / 24.0f);
            var cellY = (uint)(ly / 24.0f);
            var cell = (uint)(lbX << 24) | (uint)(lbY << 16) | (continent << 15) | (uint)(cellX * 8 + cellY + 1);
            return new Position(cell, lx, ly, (float)gz, rot.X, rot.Y, rot.Z, rot.W);
        }

        public static (double x, double y, double z) ToGlobal(Position p)
        {
            var continent = Physics.Common.LandDefs.IsDericostCell(p.Cell) ? 1u : 0u;
            var x = ((p.Cell >> 24) & 0xFF) * 192.0 + p.PositionX;
            var y = (continent == 1u ? DericostYOffset : 0.0) + ((p.Cell >> 16) & 0xFF) * 192.0 + p.PositionY;
            return (x, y, p.PositionZ);
        }

        public static (double x, double y, double z) ToGlobal(Position p, uint continent)
        {
            var isDericost = continent == 1u;
            var x = ((p.Cell >> 24) & 0xFFu) * 192.0 + p.PositionX;
            var y = (isDericost ? DericostYOffset : 0.0) + ((p.Cell >> 16) & 0xFF) * 192.0 + p.PositionY;
            return (x, y, p.PositionZ);
        }

        public Quaternion CurrentOrientation => Orientation(State.Heading, State.Pitch, State.Bank);

        /// <summary>A point in the vehicle frame (x right, y forward, z up) in world coordinates.</summary>
        public (double x, double y, double z) LocalToWorld(Vector3 local)
        {
            var v = Vector3.Transform(local, CurrentOrientation);
            return (State.X + v.X, State.Y + v.Y, State.Z + v.Z);
        }

        public Position SeatPosition(int seat)
        {
            var off = seat < Profile.Seats.Count ? Profile.Seats[seat].Offset : Vector3.Zero;
            var (x, y, z) = LocalToWorld(off);
            return ToPosition(x, y, z, YawOnly(State.Heading));
        }

        public int FirstOpenSeat(Position playerPos = null)
        {
            if (SeatOccupants == null || SeatOccupants.Length == 0) return -1;
            if (SeatOccupants[0] == 0) return 0;

            int bestSeat = -1;
            float bestDistSq = float.MaxValue;
            for (var i = 1; i < SeatOccupants.Length; i++)
            {
                if (SeatOccupants[i] == 0)
                {
                    if (playerPos == null)
                        return i;

                    var seatPos = SeatPosition(i);
                    var distSq = playerPos.SquaredDistanceTo(seatPos);
                    if (distSq < bestDistSq)
                    {
                        bestDistSq = distSq;
                        bestSeat = i;
                    }
                }
            }
            return bestSeat;
        }

        public Position VehiclePosition() => ToPosition(State.X, State.Y, State.Z, CurrentOrientation);

        public Position TailgatePosition()
        {
            var off = new Vector3(0.0f, -1.55f, 0.75f);
            if (Profile != null)
            {
                for (var i = 0; i < Profile.PartRoles.Count && i < Profile.Parts.Count; i++)
                {
                    if (Profile.PartRoles[i] == VehiclePartRole.Tailgate)
                    {
                        off = Profile.Parts[i].Offset;
                        break;
                    }
                }
            }
            var (x, y, z) = LocalToWorld(off);
            return ToPosition(x, y, z, YawOnly(State.Heading));
        }

        public Vector3 WorldVelocity()
        {
            if (Profile.Locomotion == VehicleLocomotion.Ground)
            {
                var (gvx, gvy, gvz) = GroundModel.Velocity(GroundState);
                return new Vector3((float)gvx, (float)gvy, (float)gvz);
            }
            if (Profile.Locomotion == VehicleLocomotion.Marine)
            {
                var (mvx, mvy, mvz) = MarineModel.Velocity(MarineState);
                return new Vector3((float)mvx, (float)mvy, (float)mvz);
            }
            var (vx, vy, vz) = FlightModel.Velocity(State, Params);
            return new Vector3((float)vx, (float)vy, (float)vz);
        }

        public VehicleStateMsg BuildStateMsg(bool pilotCopy)
        {
            var pos = VehiclePosition();
            byte flags = 0;
            if (pilotCopy) flags |= VehicleStateMsg.FlagPilotCopy;
            if (pilotCopy && LastStepSubstituted) flags |= VehicleStateMsg.FlagInputSubstituted;
            if (BackPressure) flags |= VehicleStateMsg.FlagBackPressure;
            var msg = new VehicleStateMsg
            {
                Vehicle = Guid.Full,
                Step = SimStep,
                AckInputSeq = pilotCopy ? Input.LastConsumedSeq : 0,
                Cell = pos.Cell,
                Position = pos.Pos,
                Heading = (float)State.Heading,
                Pitch = (float)State.Pitch,
                Bank = (float)State.Bank,
                Speed = (float)State.Speed,
                VCap = VCap,
                Ammo = (ushort)Math.Clamp(Ammo, 0, ushort.MaxValue),
                Mode = (byte)State.Mode,
                Flags = flags,
                MissileMask = MissileMask,
                BombMask = BombMask,
            };
            if (Profile.Locomotion == VehicleLocomotion.Ground)
            {
                msg.SteerAngle = (float)GroundState.SteerAngle;
                msg.GroundFlags = GroundState.GroundFlags;
                msg.SurfaceFamily = GroundState.SurfaceFamily;
                msg.WheelSpinQ16 = GroundState.WheelSpinQ16;
            }
            else if (Profile.Locomotion == VehicleLocomotion.Marine)
            {
                msg.SteerAngle = (float)MarineState.RudderRad;
                byte mFlags = 0;
                if (MarineState.Moored) mFlags |= 0x01;
                if (MarineState.Grounded) mFlags |= 0x02;
                if (MarineState.FenderContact) mFlags |= 0x04;
                msg.GroundFlags = mFlags;
                msg.SurfaceFamily = 7;
            }
            if (!CargoLoaded || Profile?.CargoWcid == 0)
            {
                msg.CargoMask = 0;
                msg.PalletSize0 = 0;
                msg.PalletSize1 = 0;
                msg.CargoSlot0Wcid = 0;
                msg.CargoSlot1Wcid = 0;
            }
            else
            {
                msg.CargoMask = CargoMask;
                msg.PalletSize0 = (byte)PalletSize0;
                msg.PalletSize1 = (byte)PalletSize1;
                msg.CargoSlot0Wcid = CargoSlot0Wcid;
                msg.CargoSlot1Wcid = CargoSlot1Wcid;
            }
            // v6: articulated trailer telemetry
            msg.HitchedTrailerGuid = HitchedTrailerGuid;
            msg.TrailerHeading = TrailerHeading;
            msg.TrailerPitch = TrailerPitch;
            msg.TrailerFlags = TrailerFlags;
            msg.Reserved4 = 0;
            msg.Reserved5 = 0;
            return msg;
        }

        public override void ActOnUse(WorldObject activator)
        {
            // Retail clients (and holtburger-web without ?vehicles) Use the stand-in: explain, never board.
            if (activator is Player player)
                VehicleManager.HandleRetailUse(player, this);
        }

        public override void Destroy(bool raiseNotifyOfDestructionEvent = true, bool fromLandblockUnload = false)
        {
            if (HitchedTrailerGuid != 0)
            {
                var trailer = Deployables.DeployableManager.GetDeployable(HitchedTrailerGuid) as Deployables.SemiTrailerDeployable;
                if (trailer != null && !trailer.IsDestroyed && trailer.CoupledTractorGuid == Guid.Full)
                    VehicleManager.UnhitchTrailer(this, trailer, null, broadcastEvents: !fromLandblockUnload && PhysicsObj != null);
                else
                    HitchedTrailerGuid = 0;
            }
            if (DeployedRadar != null && !DeployedRadar.IsDestroyed)
            {
                AirDefense.AirDefenseManager.UnregisterStation(DeployedRadar.Guid.Full);
                DeployedRadar.Destroy(raiseNotifyOfDestructionEvent, fromLandblockUnload);
                DeployedRadar = null;
            }
            if (Bay06ReeferContainerGuids.Count > 0)
            {
                foreach (var guid in Bay06ReeferContainerGuids)
                {
                    if (Deployables.DeployableManager.GetDeployable(guid) is Deployables.IsoContainerDeployable c && !c.IsDestroyed)
                        c.ExternalReeferPowerConnected = false;
                }
                Bay06ReeferContainerGuids.Clear();
            }
            base.Destroy(raiseNotifyOfDestructionEvent, fromLandblockUnload);
        }
    }
}
