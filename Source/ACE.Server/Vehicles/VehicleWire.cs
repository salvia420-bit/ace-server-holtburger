using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

using ACE.Common.Extensions;
using ACE.Server.Network;

namespace ACE.Server.Vehicles
{
    public static class VehicleLocomotion
    {
        public const uint Air = 1;
        public const uint Ground = 2;
        public const uint Marine = 3;
    }

    public enum VehicleClass : byte
    {
        Legacy = 0,
        Air = 1,
        LightGround = 2,
        HeavyTractor = 3,
        ContainerShipFeeder = 4,
    }

    /// <summary>
    /// HBV1 — the holtburger vehicle messages (vehicles design 2026-11-01, DESIGN.md §5).
    ///
    /// The wire spec is holtburger's apps/holtburger-web/docs/vehicles-2026-11-01/protocol/vehicles.protocol.xml
    /// (Chorizite style; one definition shared with holtburger-protocol in Rust and a future Chorizite plugin).
    /// This file is its C# mirror; ACE.Server.Tests/Vehicles/VehicleWireTests.cs round-trips the shared byte fixtures
    /// (vehicle-wire-fixtures.json, generated from the XML) so the two sides cannot drift.
    ///
    /// Every payload starts with the 8-byte header: the tag "HBV1" (0x31564248), version (2), reserved (0).
    /// Readers reject a payload without the tag. Versions only append fields: a v1 payload parses with the v2 fields at
    /// their defaults (0 / empty; VehicleFireMsg.MountCount = 1); a payload newer than v2 is parsed for its v2 fields and
    /// its trailing bytes are skipped. v2 appends VehicleProfileMsg.PartRoles / WeaponExt, VehicleStateMsg.MissileMask /
    /// BombMask / Reserved2, VehicleFireMsg.MountCount / Reserved2 / Speed and VehicleEventMsg.Aux / Velocity; C2S
    /// messages are unchanged apart from the header version.
    /// </summary>
    public static class VehicleWire
    {
        public const uint Tag = 0x31564248;
        /// <summary>The version every writer here emits, and the newest one read in full.</summary>
        public const ushort Version = 8;
        /// <summary>The first version carrying the v2 fields.</summary>
        public const ushort V2 = 2;
        /// <summary>The first version carrying the v3 fields.</summary>
        public const ushort V3 = 3;
        /// <summary>The first version carrying the v4 fields.</summary>
        public const ushort V4 = 4;
        /// <summary>The first version carrying the v5 fields.</summary>
        public const ushort V5 = 5;
        /// <summary>The first version carrying the v6 fields.</summary>
        public const ushort V6 = 6;
        /// <summary>The first version carrying the v7 fields.</summary>
        public const ushort V7 = 7;
        /// <summary>The first version carrying the v8 fields.</summary>
        public const ushort V8 = 8;

        // capability bits (ClientCapabilities.Flags / CapabilitiesAck.Granted)
        public const uint CapObserve = 0x1;
        public const uint CapPilot = 0x2;
        public const uint CapDatPatch = 0x4;

        // C2S game actions
        public const uint OpClientCapabilities = 0x0900;
        public const uint OpBoard = 0x0902;
        public const uint OpExit = 0x0903;
        public const uint OpInput = 0x0905;
        public const uint OpCargo = 0x0909;
        public const uint OpContainerAction = 0x090E;
        public const uint OpTrailerAction = 0x090F;
        public const uint OpPalletJackAction = 0x0910;
        public const uint OpEconomySiegeAction = 0x0912;
        public const uint OpIndustryProspecting = 0x0913;
        public const uint OpIndustryFacilityAction = 0x0914;
        public const uint OpLogisticsConvoyOrder = 0x0915;
        public const uint OpEconomyMonarchOrder = 0x0916;

        // S2C game events
        public const uint OpCapabilitiesAck = 0x0900;
        public const uint OpProfile = 0x0901;
        public const uint OpSeat = 0x0904;
        public const uint OpState = 0x0906;
        public const uint OpFire = 0x0907;
        public const uint OpEvent = 0x0908;
        public const uint OpRadarContacts = 0x090A;
        public const uint OpDeployableState = 0x090B;
        public const uint OpDeployableFire = 0x090C;
        public const uint OpGroundContacts = 0x090D;
        public const uint OpContainerState = 0x090E;
        public const uint OpTrailerState = 0x090F;
        public const uint OpPalletJackState = 0x0910;
        public const uint OpEconomyTownState = 0x0911;
        public const uint OpEconomySiegeEvent = 0x0912;
        public const uint OpIndustrySurveyResult = 0x0913;
        public const uint OpIndustryFacilityState = 0x0914;
        public const uint OpLogisticsConvoyState = 0x0915;
        public const uint OpEconomyMonarchOrderState = 0x0916;

        public static class VehicleLocomotion
        {
            public const uint Air = 1;
            public const uint Ground = 2;
            public const uint Marine = 3;
        }

        public static void WriteHeader(BinaryWriter w)
        {
            w.Write(Tag);
            w.Write(Version);
            w.Write((ushort)0);
        }

        /// <summary>Reads and validates the header. Returns the version, or 0 if this is not an HBV1 payload.</summary>
        public static ushort ReadHeader(BinaryReader r)
        {
            var tag = r.ReadUInt32();
            var version = r.ReadUInt16();
            r.ReadUInt16(); // reserved
            if (tag != Tag || version == 0)
                return 0;
            return version;
        }

        internal static void WriteVec3(BinaryWriter w, Vector3 v)
        {
            w.Write(v.X);
            w.Write(v.Y);
            w.Write(v.Z);
        }

        internal static Vector3 ReadVec3(BinaryReader r) => new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

        /// <summary>A bounded list count: each element needs at least minElem bytes.</summary>
        internal static int ReadCount(BinaryReader r, int minElem)
        {
            var n = r.ReadUInt32();
            var left = r.BaseStream.Length - r.BaseStream.Position;
            if ((long)n * minElem > left)
                throw new EndOfStreamException("HBV1 list count exceeds payload");
            return (int)n;
        }

        /// <summary>Reads a C2S payload (positioned at the header). Returns null on a bad tag or a truncated payload.</summary>
        public static VehicleC2S ReadC2S(uint opcode, BinaryReader r)
        {
            var start = r.BaseStream.Position;
            try
            {
                var version = ReadHeader(r);
                if (version == 0)
                    return null;
                VehicleC2S msg = opcode switch
                {
                    OpClientCapabilities => new VehicleClientCapabilities { Flags = r.ReadUInt32() },
                    OpBoard => new VehicleBoard { Vehicle = r.ReadUInt32(), Seat = r.ReadUInt32() },
                    OpExit => new VehicleExit { Vehicle = r.ReadUInt32(), Mode = r.ReadUInt32() },
                    OpInput => ReadInput(r),
                    OpCargo => VehicleCargo.ReadBody(r, version),
                    OpContainerAction => VehicleContainerAction.ReadBody(r, version),
                    OpTrailerAction => VehicleTrailerAction.ReadBody(r, version),
                    OpPalletJackAction => VehiclePalletJackAction.ReadBody(r, version),
                    OpEconomySiegeAction => EconomySiegeAction.ReadBody(r, version),
                    OpIndustryProspecting => IndustryProspecting.ReadBody(r, version),
                    OpIndustryFacilityAction => IndustryFacilityAction.ReadBody(r, version),
                    OpLogisticsConvoyOrder => LogisticsConvoyOrder.ReadBody(r, version),
                    OpEconomyMonarchOrder => EconomyMonarchOrder.ReadBody(r, version),
                    _ => null,
                };
                if (msg != null && version > Version)
                    r.BaseStream.Position = r.BaseStream.Length;
                return msg;
            }
            catch (EndOfStreamException)
            {
                r.BaseStream.Position = start;
                return null;
            }
        }

        private static VehicleInput ReadInput(BinaryReader r)
        {
            var msg = new VehicleInput { Vehicle = r.ReadUInt32() };
            var n = ReadCount(r, VehicleInputFrame.WireSize);
            for (var i = 0; i < n; i++)
                msg.Frames.Add(VehicleInputFrame.Read(r));
            return msg;
        }

        public static VehicleS2C ReadS2C(uint opcode, byte[] payload) =>
            ReadS2C(opcode, new BinaryReader(new MemoryStream(payload)));

        /// <summary>Reads an S2C payload (tests and tools; ACE never receives these).</summary>
        public static VehicleS2C ReadS2C(uint opcode, BinaryReader r)
        {
            var start = r.BaseStream.Position;
            try
            {
                var version = ReadHeader(r);
                if (version == 0)
                    return null;
                VehicleS2C msg = opcode switch
                {
                    OpCapabilitiesAck => new VehicleCapabilitiesAck { Granted = r.ReadUInt32(), SimHz = r.ReadUInt16(), Reserved = r.ReadUInt16() },
                    OpProfile => VehicleProfileMsg.ReadBody(r, version),
                    OpSeat => new VehicleSeatMsg { Vehicle = r.ReadUInt32(), Seat = r.ReadUInt32(), Occupant = r.ReadUInt32(), State = r.ReadUInt32(), Reason = r.ReadUInt32() },
                    OpState => VehicleStateMsg.ReadBody(r, version),
                    OpFire => VehicleFireMsg.ReadBody(r, version),
                    OpEvent => VehicleEventMsg.ReadBody(r, version),
                    OpRadarContacts => VehicleRadarContactsMsg.ReadBody(r, version),
                    OpDeployableState => VehicleDeployableStateMsg.ReadBody(r, version),
                    OpDeployableFire => VehicleDeployableFireMsg.ReadBody(r, version),
                    OpGroundContacts => VehicleGroundContactsMsg.ReadBody(r, version),
                    OpContainerState => VehicleContainerStateMsg.ReadBody(r, version),
                    OpTrailerState => VehicleTrailerStateMsg.ReadBody(r, version),
                    OpPalletJackState => VehiclePalletJackStateMsg.ReadBody(r, version),
                    OpEconomyTownState => EconomyTownStateMsg.ReadBody(r, version),
                    OpEconomySiegeEvent => EconomySiegeEventMsg.ReadBody(r, version),
                    OpIndustrySurveyResult => IndustrySurveyResultMsg.ReadBody(r, version),
                    OpIndustryFacilityState => IndustryFacilityStateMsg.ReadBody(r, version),
                    OpLogisticsConvoyState => LogisticsConvoyStateMsg.ReadBody(r, version),
                    OpEconomyMonarchOrderState => EconomyMonarchOrderStateMsg.ReadBody(r, version),
                    _ => null,
                };
                if (msg != null && version > Version)
                    r.BaseStream.Position = r.BaseStream.Length;
                return msg;
            }
            catch (EndOfStreamException)
            {
                r.BaseStream.Position = start;
                return null;
            }
        }

        public static byte[] Pack(VehicleMessage msg)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            msg.Write(w);
            w.Flush();
            return ms.ToArray();
        }
    }

    public abstract class VehicleMessage
    {
        public abstract uint Opcode { get; }

        /// <summary>Header + fields (no opcode).</summary>
        public void Write(BinaryWriter w)
        {
            VehicleWire.WriteHeader(w);
            WriteBody(w);
        }

        protected abstract void WriteBody(BinaryWriter w);
    }

    public abstract class VehicleC2S : VehicleMessage { }

    public abstract class VehicleS2C : VehicleMessage { }

    // ------------------------------------------------------------------ C2S

    public sealed class VehicleClientCapabilities : VehicleC2S
    {
        public uint Flags;
        public override uint Opcode => VehicleWire.OpClientCapabilities;
        protected override void WriteBody(BinaryWriter w) => w.Write(Flags);
    }

    public sealed class VehicleBoard : VehicleC2S
    {
        public uint Vehicle;
        public uint Seat;
        public override uint Opcode => VehicleWire.OpBoard;
        protected override void WriteBody(BinaryWriter w) { w.Write(Vehicle); w.Write(Seat); }
    }

    public sealed class VehicleExit : VehicleC2S
    {
        public const uint ModeExit = 0;
        public const uint ModeBail = 1;
        /// <summary>While falling after a bail-out: open the parachute now (otherwise it opens at 150 m above the ground).</summary>
        public const uint ModeChute = 2;
        public uint Vehicle;
        public uint Mode;
        public override uint Opcode => VehicleWire.OpExit;
        protected override void WriteBody(BinaryWriter w) { w.Write(Vehicle); w.Write(Mode); }
    }

    public struct VehicleInputFrame
    {
        public const int WireSize = 12;
        public const byte ButtonBoost = 0x01;
        /// <summary>Alias for ButtonBoost on ground vehicles (4WD low-range).</summary>
        public const byte ButtonLowRange = 0x01;
        public const byte ButtonFire = 0x02;
        public const byte ButtonLand = 0x04;
        /// <summary>v2: fire a lightning-bolt rail; held: the next rail every 0.3 s.</summary>
        public const byte ButtonMissile = 0x08;
        /// <summary>v2: rising edge: release the next bomb.</summary>
        public const byte ButtonBomb = 0x10;
        /// <summary>v3: mechanical handbrake.</summary>
        public const byte ButtonHandbrake = 0x20;
        /// <summary>v3: horn.</summary>
        public const byte ButtonHorn = 0x40;
        /// <summary>v3: headlights toggle.</summary>
        public const byte ButtonHeadlights = 0x80;

        public uint Seq;
        public byte Throttle;
        public sbyte Pitch;
        public sbyte Roll;
        public sbyte Yaw;
        public byte Buttons;
        public byte Reserved0, Reserved1, Reserved2;

        public static VehicleInputFrame Read(BinaryReader r) => new VehicleInputFrame
        {
            Seq = r.ReadUInt32(), Throttle = r.ReadByte(), Pitch = r.ReadSByte(), Roll = r.ReadSByte(), Yaw = r.ReadSByte(),
            Buttons = r.ReadByte(), Reserved0 = r.ReadByte(), Reserved1 = r.ReadByte(), Reserved2 = r.ReadByte(),
        };

        public void Write(BinaryWriter w)
        {
            w.Write(Seq); w.Write(Throttle); w.Write(Pitch); w.Write(Roll); w.Write(Yaw);
            w.Write(Buttons); w.Write(Reserved0); w.Write(Reserved1); w.Write(Reserved2);
        }

        /// <summary>Stick scaling shared with the JS predictor: i8 / 127, -128 clamps to -1.</summary>
        public static double Stick(sbyte v) => Math.Max(-1.0, v / 127.0);
        public double ThrottleUnit => Throttle / 255.0;
    }

    public sealed class VehicleInput : VehicleC2S
    {
        public uint Vehicle;
        /// <summary>Newest first, then up to two older frames.</summary>
        public List<VehicleInputFrame> Frames = new List<VehicleInputFrame>();
        public override uint Opcode => VehicleWire.OpInput;
        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(Vehicle);
            w.Write((uint)Frames.Count);
            foreach (var f in Frames)
                f.Write(w);
        }
    }

    public sealed class VehicleCargo : VehicleC2S
    {
        public const byte ActionDeploy = 1;
        public const byte ActionPack = 2;

        public uint Vehicle;
        public byte Action;
        public uint Target;
        public byte Slot;
        public byte Reserved0;
        public ushort Reserved1;
        public uint CargoWcid;

        public override uint Opcode => VehicleWire.OpCargo;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(Vehicle);
            w.Write(Action);
            w.Write(Target);
            w.Write(Slot);
            w.Write(Reserved0);
            w.Write(Reserved1);
            w.Write(CargoWcid);
        }

        internal static VehicleCargo ReadBody(BinaryReader r, ushort version = VehicleWire.Version)
        {
            var c = new VehicleCargo
            {
                Vehicle = r.ReadUInt32(),
                Action = r.ReadByte(),
                Target = r.ReadUInt32(),
            };
            if (version >= VehicleWire.V4)
            {
                c.Slot = r.ReadByte();
                c.Reserved0 = r.ReadByte();
                c.Reserved1 = r.ReadUInt16();
                c.CargoWcid = r.ReadUInt32();
            }
            return c;
        }
    }

    // ------------------------------------------------------------------ S2C

    public sealed class VehicleCapabilitiesAck : VehicleS2C
    {
        public uint Granted;
        public ushort SimHz;
        public ushort Reserved;
        public override uint Opcode => VehicleWire.OpCapabilitiesAck;
        protected override void WriteBody(BinaryWriter w) { w.Write(Granted); w.Write(SimHz); w.Write(Reserved); }
    }

    public struct VehicleSeatDef
    {
        public uint Role;
        public uint Motion;
        public Vector3 Offset;
    }

    public struct VehicleWeaponDef
    {
        // Kind (VehicleWeaponKind)
        public const uint KindRepeatingCrossbow = 1;
        /// <summary>v2: a war-magic projectile spell launched from a rail; VehicleWeaponExt.SpellId.</summary>
        public const uint KindMissile = 2;
        /// <summary>v2: free-fall bomb; Damage = blast damage at the centre, Range = blast radius, Magazine = 1.</summary>
        public const uint KindBomb = 3;

        public uint Kind;
        public float RoundsPerSecond;
        public float Spread;
        public float Range;
        public float Damage;
        public uint Magazine;
        public Vector3 Muzzle;
    }

    /// <summary>v2: per-weapon extras, parallel to VehicleProfileMsg.Weapons (20 bytes on the wire).</summary>
    public struct VehicleWeaponExt
    {
        public const int WireSize = 20;

        /// <summary>m/s relative to the vehicle: the quarrel / bolt launch speed.</summary>
        public float MuzzleVelocity;
        /// <summary>m: guns aim at the boresight point this far ahead; 0 = parallel.</summary>
        public float Convergence;
        /// <summary>Bombs.</summary>
        public float MassKg;
        /// <summary>m/s: a bomb's terminal velocity.</summary>
        public float DragTerminal;
        /// <summary>Missiles: the war spell launched.</summary>
        public uint SpellId;

        public static VehicleWeaponExt Read(BinaryReader r) => new VehicleWeaponExt
        {
            MuzzleVelocity = r.ReadSingle(), Convergence = r.ReadSingle(), MassKg = r.ReadSingle(), DragTerminal = r.ReadSingle(),
            SpellId = r.ReadUInt32(),
        };

        public void Write(BinaryWriter w)
        {
            w.Write(MuzzleVelocity); w.Write(Convergence); w.Write(MassKg); w.Write(DragTerminal); w.Write(SpellId);
        }
    }

    /// <summary>
    /// v2: VehicleProfileMsg.PartRoles values. The role is in the low 16 bits; Ordnance carries its weapon index in bits
    /// 16-23 (role = Ordnance | (weaponIndex &lt;&lt; 16)).
    /// </summary>
    public static class VehiclePartRole
    {
        public const uint Static = 0;
        /// <summary>Spins about the vehicle's forward (y) axis through the part's Offset.</summary>
        public const uint Propeller = 1;
        /// <summary>Drawn only while Parked / Takeoff / Landing.</summary>
        public const uint Gear = 2;
        /// <summary>Hidden in the cockpit view.</summary>
        public const uint Canopy = 3;
        /// <summary>Drawn while its weapon is loaded; the weapon index is in bits 16-23.</summary>
        public const uint Ordnance = 4;
        // v3 ground part roles
        public const uint WheelFL = 5;
        public const uint WheelFR = 6;
        public const uint WheelRL = 7;
        public const uint WheelRR = 8;
        public const uint WheelFrontLeft = 5;
        public const uint WheelFrontRight = 6;
        public const uint WheelRearLeft = 7;
        public const uint WheelRearRight = 8;
        public const uint SteeringWheel = 9;
        public const uint Tailgate = 10;
        public const uint Cargo = 11;
        public const uint Windscreen = 12;

        /// <summary>The Ordnance role for weapon weaponIndex.</summary>
        public static uint OrdnanceFor(int weaponIndex) => Ordnance | ((uint)(weaponIndex & 0xFF) << 16);
        /// <summary>The role without its weapon index.</summary>
        public static uint RoleOf(uint partRole) => partRole & 0xFFFF;
        /// <summary>The weapon index of an Ordnance role.</summary>
        public static int WeaponIndexOf(uint partRole) => (int)((partRole >> 16) & 0xFF);
    }

    public enum IffStanding : byte
    {
        Unknown = 0,
        Friendly = 1,
        Neutral = 2,
        Hostile = 3,
    }

    public struct VehiclePartDef
    {
        public uint Did;
        public Vector3 Offset;
        /// <summary>W, X, Y, Z on the wire (System.Numerics.Quaternion stores X, Y, Z, W).</summary>
        public Quaternion Rotation;
        public float Scale;
    }

    public sealed class VehicleProfileMsg : VehicleS2C
    {
        public uint Vehicle;
        public string ProfileKey = "";
        public string DisplayName = "";
        public uint Locomotion;
        public uint StandInSetup;
        public ushort SimHz;
        public ushort Reserved;
        public float VMin, VCruise, VMax, SpeedCap, Accel, Decel, MaxBank, RollRate, MaxPitch, PitchRate, YawRate,
            ClimbMax, SinkMax, FloorAgl, CeilingAgl, TakeoffClimb, LandingSpeed, LeadSeconds;
        public uint ObjectRadius;
        public List<VehicleSeatDef> Seats = new List<VehicleSeatDef>();
        public List<VehicleWeaponDef> Weapons = new List<VehicleWeaponDef>();
        public List<VehiclePartDef> Parts = new List<VehiclePartDef>();
        /// <summary>v2: a VehiclePartRole per part, in Parts order (empty, or Parts.Count).</summary>
        public List<uint> PartRoles = new List<uint>();
        /// <summary>v2: one per weapon, in Weapons order (empty, or Weapons.Count).</summary>
        public List<VehicleWeaponExt> WeaponExt = new List<VehicleWeaponExt>();
        // v3: ground dynamics (SI units, radians)
        public float Wheelbase;
        public float TrackWidth;
        public float WheelRadius;
        public float MaxSteerRad;
        public float ReverseMax;
        public float ClimbLimitCos;
        public float FordDepthMax;
        public uint CargoWcid;
        // v6: heavy tractor fifth-wheel & livery
        public float FifthWheelOffsetY;
        public float FifthWheelOffsetZ;
        public byte LiveryId;
        public byte VehicleClass;
        public ushort Reserved4;

        public override uint Opcode => VehicleWire.OpProfile;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(Vehicle);
            w.WriteString16L(ProfileKey);
            w.WriteString16L(DisplayName);
            w.Write(Locomotion);
            w.Write(StandInSetup);
            w.Write(SimHz);
            w.Write(Reserved);
            foreach (var f in new[] { VMin, VCruise, VMax, SpeedCap, Accel, Decel, MaxBank, RollRate, MaxPitch, PitchRate, YawRate,
                ClimbMax, SinkMax, FloorAgl, CeilingAgl, TakeoffClimb, LandingSpeed, LeadSeconds })
                w.Write(f);
            w.Write(ObjectRadius);
            w.Write((uint)Seats.Count);
            foreach (var s in Seats)
            {
                w.Write(s.Role);
                w.Write(s.Motion);
                VehicleWire.WriteVec3(w, s.Offset);
            }
            w.Write((uint)Weapons.Count);
            foreach (var m in Weapons)
            {
                w.Write(m.Kind); w.Write(m.RoundsPerSecond); w.Write(m.Spread); w.Write(m.Range); w.Write(m.Damage);
                w.Write(m.Magazine);
                VehicleWire.WriteVec3(w, m.Muzzle);
            }
            w.Write((uint)Parts.Count);
            foreach (var p in Parts)
            {
                w.Write(p.Did);
                VehicleWire.WriteVec3(w, p.Offset);
                w.Write(p.Rotation.W); w.Write(p.Rotation.X); w.Write(p.Rotation.Y); w.Write(p.Rotation.Z);
                w.Write(p.Scale);
            }
            // v2
            w.Write((uint)PartRoles.Count);
            foreach (var role in PartRoles)
                w.Write(role);
            w.Write((uint)WeaponExt.Count);
            foreach (var x in WeaponExt)
                x.Write(w);
            // v3
            w.Write(Wheelbase);
            w.Write(TrackWidth);
            w.Write(WheelRadius);
            w.Write(MaxSteerRad);
            w.Write(ReverseMax);
            w.Write(ClimbLimitCos);
            w.Write(FordDepthMax);
            w.Write(CargoWcid);
            // v6
            w.Write(FifthWheelOffsetY);
            w.Write(FifthWheelOffsetZ);
            w.Write(LiveryId);
            w.Write(VehicleClass);
            w.Write(Reserved4);
        }

        internal static VehicleProfileMsg ReadBody(BinaryReader r, ushort version = VehicleWire.Version)
        {
            var p = new VehicleProfileMsg
            {
                Vehicle = r.ReadUInt32(),
                ProfileKey = r.ReadString16L(),
                DisplayName = r.ReadString16L(),
                Locomotion = r.ReadUInt32(),
                StandInSetup = r.ReadUInt32(),
                SimHz = r.ReadUInt16(),
                Reserved = r.ReadUInt16(),
            };
            p.VMin = r.ReadSingle(); p.VCruise = r.ReadSingle(); p.VMax = r.ReadSingle(); p.SpeedCap = r.ReadSingle();
            p.Accel = r.ReadSingle(); p.Decel = r.ReadSingle(); p.MaxBank = r.ReadSingle(); p.RollRate = r.ReadSingle();
            p.MaxPitch = r.ReadSingle(); p.PitchRate = r.ReadSingle(); p.YawRate = r.ReadSingle(); p.ClimbMax = r.ReadSingle();
            p.SinkMax = r.ReadSingle(); p.FloorAgl = r.ReadSingle(); p.CeilingAgl = r.ReadSingle(); p.TakeoffClimb = r.ReadSingle();
            p.LandingSpeed = r.ReadSingle(); p.LeadSeconds = r.ReadSingle();
            p.ObjectRadius = r.ReadUInt32();
            var n = VehicleWire.ReadCount(r, 20);
            for (var i = 0; i < n; i++)
                p.Seats.Add(new VehicleSeatDef { Role = r.ReadUInt32(), Motion = r.ReadUInt32(), Offset = VehicleWire.ReadVec3(r) });
            n = VehicleWire.ReadCount(r, 36);
            for (var i = 0; i < n; i++)
                p.Weapons.Add(new VehicleWeaponDef
                {
                    Kind = r.ReadUInt32(), RoundsPerSecond = r.ReadSingle(), Spread = r.ReadSingle(), Range = r.ReadSingle(),
                    Damage = r.ReadSingle(), Magazine = r.ReadUInt32(), Muzzle = VehicleWire.ReadVec3(r),
                });
            n = VehicleWire.ReadCount(r, 36);
            for (var i = 0; i < n; i++)
            {
                var did = r.ReadUInt32();
                var off = VehicleWire.ReadVec3(r);
                var qw = r.ReadSingle(); var qx = r.ReadSingle(); var qy = r.ReadSingle(); var qz = r.ReadSingle();
                p.Parts.Add(new VehiclePartDef { Did = did, Offset = off, Rotation = new Quaternion(qx, qy, qz, qw), Scale = r.ReadSingle() });
            }
            if (version >= VehicleWire.V2)
            {
                n = VehicleWire.ReadCount(r, 4);
                for (var i = 0; i < n; i++)
                    p.PartRoles.Add(r.ReadUInt32());
                n = VehicleWire.ReadCount(r, VehicleWeaponExt.WireSize);
                for (var i = 0; i < n; i++)
                    p.WeaponExt.Add(VehicleWeaponExt.Read(r));
            }
            if (version >= VehicleWire.V3)
            {
                p.Wheelbase = r.ReadSingle();
                p.TrackWidth = r.ReadSingle();
                p.WheelRadius = r.ReadSingle();
                p.MaxSteerRad = r.ReadSingle();
                p.ReverseMax = r.ReadSingle();
                p.ClimbLimitCos = r.ReadSingle();
                p.FordDepthMax = r.ReadSingle();
                p.CargoWcid = r.ReadUInt32();
            }
            if (version >= VehicleWire.V6)
            {
                p.FifthWheelOffsetY = r.ReadSingle();
                p.FifthWheelOffsetZ = r.ReadSingle();
                p.LiveryId = r.ReadByte();
                p.VehicleClass = r.ReadByte();
                p.Reserved4 = r.ReadUInt16();
            }
            return p;
        }
    }

    public sealed class VehicleSeatMsg : VehicleS2C
    {
        public const uint StateEmpty = 0;
        public const uint StateOccupied = 1;
        public const uint StateRefused = 2;

        public uint Vehicle, Seat, Occupant, State, Reason;
        public override uint Opcode => VehicleWire.OpSeat;
        protected override void WriteBody(BinaryWriter w) { w.Write(Vehicle); w.Write(Seat); w.Write(Occupant); w.Write(State); w.Write(Reason); }
    }

    public enum VehicleRefusal : uint
    {
        None = 0, TooFar = 1, SeatTaken = 2, NotParked = 3, Indoors = 4, InCombatMode = 5, NoCapability = 6, Busy = 7, Disabled = 8,
    }

    public enum SideliftRefusalReason : uint
    {
        Generic = 0,              // SIDELIFT_REFUSAL_REASONS[0]: "ISO 3874: Sidelift refused"
        DoorsOpen = 1,            // "ISO 3874: Close container doors before sidelift"
        TwistlocksLocked = 2,     // "ISO 3874: Unlock container twistlocks before sidelift"
        SlopeExceeded = 3,        // "ISO 3874: Terrain cross-slope exceeds 6° limit for outriggers"
        TractorNotParked = 4,     // "ISO 3874: Park tractor completely (speed 0) before operating sidelifter"
        OutriggersNotPlanted = 5, // "ISO 3874: Deploy stabilizing outriggers before lifting"
        ZoneObstructed = 6,       // "ISO 3874: Container or ground landing zone obstructed"
        SequenceInProgress = 7,   // "ISO 3874: Sidelift sequence already in progress"
    }

    public enum PalletJackEventReason : uint
    {
        Completed = 0,            // PALLET_JACK_EVENT_REASONS[0]: "ISO 3691-5: Pallet jack action completed"
        Grabbed = 1,              // "ISO 3691-5: Pallet jack grabbed"
        Released = 2,             // "ISO 3691-5: Pallet jack released"
        StowDeployableFirst = 3,  // "ISO 3691-5: Stow/unpower deployable before pallet pickup"
        LifoBlocked = 4,          // "ISO 6780 LIFO: Bay slot blocked by forward pallets"
        ContainerDoorsClosed = 5, // "ISO 3691-5: Container doors must be open before pallet access"
        OutOfRangeOrForks = 6,    // "ISO 3691-5: Move within range and align forks with pallet"
        OperatedByOther = 7,      // "ISO 3691-5: Pallet jack already operated by another player"
    }

    public sealed class VehicleStateMsg : VehicleS2C
    {
        public const byte FlagPilotCopy = 0x01;
        public const byte FlagInputSubstituted = 0x02;
        public const byte FlagBackPressure = 0x04;

        public uint Vehicle, Step, AckInputSeq, Cell;
        public Vector3 Position;
        public float Heading, Pitch, Bank, Speed, VCap;
        /// <summary>Rounds left across all gun mounts.</summary>
        public ushort Ammo;
        public byte Mode;
        public byte Flags;
        /// <summary>v2: bit i = the i-th Missile weapon in profile order is loaded.</summary>
        public byte MissileMask;
        /// <summary>v2: bit i = the i-th Bomb weapon is loaded.</summary>
        public byte BombMask;
        /// <summary>v2.</summary>
        public ushort Reserved2;
        // v3: ground telemetry
        public float SteerAngle;
        public byte GroundFlags;
        public byte SurfaceFamily;
        public short WheelSpinQ16;
        // v4: multi-pallet cargo telemetry
        public byte CargoMask;
        public byte PalletSize0;
        public byte PalletSize1;
        public byte Reserved3;
        public uint CargoSlot0Wcid;
        public uint CargoSlot1Wcid;
        // v6: articulated trailer telemetry
        public uint HitchedTrailerGuid;
        public float TrailerHeading;
        public float TrailerPitch;
        public byte TrailerFlags;
        public byte Reserved4;
        public ushort Reserved5;

        public override uint Opcode => VehicleWire.OpState;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(Vehicle); w.Write(Step); w.Write(AckInputSeq); w.Write(Cell);
            VehicleWire.WriteVec3(w, Position);
            w.Write(Heading); w.Write(Pitch); w.Write(Bank); w.Write(Speed); w.Write(VCap);
            w.Write(Ammo); w.Write(Mode); w.Write(Flags);
            // v2
            w.Write(MissileMask); w.Write(BombMask); w.Write(Reserved2);
            // v3
            w.Write(SteerAngle);
            w.Write(GroundFlags);
            w.Write(SurfaceFamily);
            w.Write(WheelSpinQ16);
            // v4
            w.Write(CargoMask);
            w.Write(PalletSize0);
            w.Write(PalletSize1);
            w.Write(Reserved3);
            w.Write(CargoSlot0Wcid);
            w.Write(CargoSlot1Wcid);
            // v6
            w.Write(HitchedTrailerGuid);
            w.Write(TrailerHeading);
            w.Write(TrailerPitch);
            w.Write(TrailerFlags);
            w.Write(Reserved4);
            w.Write(Reserved5);
        }

        internal static VehicleStateMsg ReadBody(BinaryReader r, ushort version = VehicleWire.Version)
        {
            var s = new VehicleStateMsg
            {
                Vehicle = r.ReadUInt32(), Step = r.ReadUInt32(), AckInputSeq = r.ReadUInt32(), Cell = r.ReadUInt32(),
                Position = VehicleWire.ReadVec3(r), Heading = r.ReadSingle(), Pitch = r.ReadSingle(), Bank = r.ReadSingle(),
                Speed = r.ReadSingle(), VCap = r.ReadSingle(), Ammo = r.ReadUInt16(), Mode = r.ReadByte(), Flags = r.ReadByte(),
            };
            if (version >= VehicleWire.V2)
            {
                s.MissileMask = r.ReadByte();
                s.BombMask = r.ReadByte();
                s.Reserved2 = r.ReadUInt16();
            }
            if (version >= VehicleWire.V3)
            {
                s.SteerAngle = r.ReadSingle();
                s.GroundFlags = r.ReadByte();
                s.SurfaceFamily = r.ReadByte();
                s.WheelSpinQ16 = r.ReadInt16();
            }
            if (version >= VehicleWire.V4)
            {
                s.CargoMask = r.ReadByte();
                s.PalletSize0 = r.ReadByte();
                s.PalletSize1 = r.ReadByte();
                s.Reserved3 = r.ReadByte();
                s.CargoSlot0Wcid = r.ReadUInt32();
                s.CargoSlot1Wcid = r.ReadUInt32();
            }
            if (version >= VehicleWire.V6)
            {
                s.HitchedTrailerGuid = r.ReadUInt32();
                s.TrailerHeading = r.ReadSingle();
                s.TrailerPitch = r.ReadSingle();
                s.TrailerFlags = r.ReadByte();
                s.Reserved4 = r.ReadByte();
                s.Reserved5 = r.ReadUInt16();
            }
            return s;
        }
    }

    public sealed class VehicleFireMsg : VehicleS2C
    {
        public uint Vehicle, Step;
        public ushort Mount, Count;
        public uint Cell;
        public Vector3 Muzzle;
        public short DirX, DirY, DirZ;
        public ushort Reserved;
        public uint Seed;
        /// <summary>v2: Mount, Mount+1, ... Mount+MountCount-1 each fired Count rounds this step (1 for a v1 payload).</summary>
        public ushort MountCount = 1;
        /// <summary>v2.</summary>
        public ushort Reserved2;
        /// <summary>v2: m/s, the rounds' speed over the ground (for drawing).</summary>
        public float Speed;

        public override uint Opcode => VehicleWire.OpFire;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(Vehicle); w.Write(Step); w.Write(Mount); w.Write(Count); w.Write(Cell);
            VehicleWire.WriteVec3(w, Muzzle);
            w.Write(DirX); w.Write(DirY); w.Write(DirZ); w.Write(Reserved); w.Write(Seed);
            // v2
            w.Write(MountCount); w.Write(Reserved2); w.Write(Speed);
        }

        internal static VehicleFireMsg ReadBody(BinaryReader r, ushort version = VehicleWire.Version)
        {
            var f = new VehicleFireMsg
            {
                Vehicle = r.ReadUInt32(), Step = r.ReadUInt32(), Mount = r.ReadUInt16(), Count = r.ReadUInt16(), Cell = r.ReadUInt32(),
                Muzzle = VehicleWire.ReadVec3(r), DirX = r.ReadInt16(), DirY = r.ReadInt16(), DirZ = r.ReadInt16(),
                Reserved = r.ReadUInt16(), Seed = r.ReadUInt32(),
            };
            if (version >= VehicleWire.V2)
            {
                f.MountCount = r.ReadUInt16();
                f.Reserved2 = r.ReadUInt16();
                f.Speed = r.ReadSingle();
            }
            return f;
        }
    }

    public enum VehicleEventKind : uint
    {
        Takeoff = 1, Landed = 2, Crashed = 3, Despawn = 4, Bail = 5, Chute = 6, Touchdown = 7, Hit = 8,
        /// <summary>v2: Subject = the pilot; Cell/Position = release point; Value = mass in lb; Aux = the station's weapon index; Velocity = the bomb's initial velocity.</summary>
        BombRelease = 9,
        /// <summary>v2: Subject = the pilot; Cell/Position = the impact point; Value = mass in lb; Aux = the station's weapon index.</summary>
        Explosion = 10,
        /// <summary>v2: Subject = the pilot; the vehicle's guns, rails and bomb stations are full again.</summary>
        Rearmed = 11,
        Horn = 12,
        Headlights = 13,
        Scrape = 14,
        CargoDeployed = 15,
        CargoPacked = 16,
        RamHit = 17,
        RadarAlert = 18,
        TrailerHitched = 19,
        TrailerUnhitched = 20,
        TwistlockToggled = 21,
        SideliftStarted = 22,
        SideliftComplete = 23,
        SideliftRefused = 24,
        PalletJackEvent = 25,
    }

    public sealed class VehicleEventMsg : VehicleS2C
    {
        public uint Vehicle, Kind, Step, Subject, Cell;
        public Vector3 Position;
        public float Value;
        /// <summary>v2: per Kind (BombRelease / Explosion: the station's weapon index).</summary>
        public uint Aux;
        /// <summary>v2: per Kind (BombRelease: the bomb's initial velocity, m/s).</summary>
        public Vector3 Velocity;
        public override uint Opcode => VehicleWire.OpEvent;
        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(Vehicle); w.Write(Kind); w.Write(Step); w.Write(Subject); w.Write(Cell);
            VehicleWire.WriteVec3(w, Position);
            w.Write(Value);
            // v2
            w.Write(Aux);
            VehicleWire.WriteVec3(w, Velocity);
        }

        internal static VehicleEventMsg ReadBody(BinaryReader r, ushort version = VehicleWire.Version)
        {
            var e = new VehicleEventMsg
            {
                Vehicle = r.ReadUInt32(), Kind = r.ReadUInt32(), Step = r.ReadUInt32(), Subject = r.ReadUInt32(),
                Cell = r.ReadUInt32(), Position = VehicleWire.ReadVec3(r), Value = r.ReadSingle(),
            };
            if (version >= VehicleWire.V2)
            {
                e.Aux = r.ReadUInt32();
                e.Velocity = VehicleWire.ReadVec3(r);
            }
            return e;
        }
    }

    public struct RadarContactWire
    {
        public const int WireSize = 18;

        public uint VehicleGuid;
        public float DxM;
        public float DyM;
        public ushort AltAglM;
        public byte HeadingU8;
        public byte Standing;
        public byte SpeedMpsU8;
        public byte Flags;

        public static RadarContactWire Read(BinaryReader r) => new RadarContactWire
        {
            VehicleGuid = r.ReadUInt32(),
            DxM = r.ReadSingle(),
            DyM = r.ReadSingle(),
            AltAglM = r.ReadUInt16(),
            HeadingU8 = r.ReadByte(),
            Standing = r.ReadByte(),
            SpeedMpsU8 = r.ReadByte(),
            Flags = r.ReadByte(),
        };

        public void Write(BinaryWriter w)
        {
            w.Write(VehicleGuid);
            w.Write(DxM);
            w.Write(DyM);
            w.Write(AltAglM);
            w.Write(HeadingU8);
            w.Write(Standing);
            w.Write(SpeedMpsU8);
            w.Write(Flags);
        }
    }

    public sealed class VehicleRadarContactsMsg : VehicleS2C
    {
        public uint RadarGuid;
        public uint ParentVehicle;
        public float RadarX;
        public float RadarY;
        public float RadarZ;
        public float RangeM = 32187.0f;
        public float CeilingM = 1550.0f;
        public List<RadarContactWire> Contacts = new List<RadarContactWire>();

        public override uint Opcode => VehicleWire.OpRadarContacts;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(RadarGuid);
            w.Write(ParentVehicle);
            w.Write(RadarX);
            w.Write(RadarY);
            w.Write(RadarZ);
            w.Write(RangeM);
            w.Write(CeilingM);
            w.Write((uint)Contacts.Count);
            foreach (var c in Contacts)
                c.Write(w);
        }

        internal static VehicleRadarContactsMsg ReadBody(BinaryReader r, ushort version = VehicleWire.Version)
        {
            var m = new VehicleRadarContactsMsg
            {
                RadarGuid = r.ReadUInt32(),
                ParentVehicle = r.ReadUInt32(),
                RadarX = r.ReadSingle(),
                RadarY = r.ReadSingle(),
                RadarZ = r.ReadSingle(),
                RangeM = r.ReadSingle(),
                CeilingM = r.ReadSingle(),
            };
            var n = VehicleWire.ReadCount(r, RadarContactWire.WireSize);
            for (var i = 0; i < n; i++)
                m.Contacts.Add(RadarContactWire.Read(r));
            return m;
        }
    }

    public enum DeployableKind : uint
    {
        None = 0,
        RadarStation = 1,
        FluxPod = 2,
        SolarPanels = 3,
        PowerGenerator = 4,
        BatteryUnit = 5,
        MissileTurret = 6,
        GroundRadar = 7,
        MortarTurret = 8,
        HeavyLaserTurret = 9,
        IsoContainer20 = 10,
        IsoContainer40 = 11,
        IsoContainer40HC = 12,
        TrailerChassis20 = 13,
        TrailerChassis40 = 14,
        TrailerSidelifter40 = 15,
        PalletJack = 16,
        // 17..22 reserved (Automated Warehouse, immutable)
        StsGantryCrane = 23,
        RmgYardCrane = 24,
        RtgYardCrane = 25,
        TerminalTractorShuttle = 26,
        ReeferRackBay = 27,
        QuayBollard = 28,
        MarineFender = 29,
        IsoReefer20 = 30,
        IsoReefer40HC = 31,
        IsoTank20 = 32,
        IsoGasTank20 = 33,
        IsoDryBulk20 = 34,
        IsoOpenTop20 = 35,
        IsoFlatRack20 = 36,
        IsoFlatRack40 = 37,
        GprScanner = 38,
        VibroseisSeismic = 39,
        DiamondCoreDrill = 40,
        MobileAssayLab = 41,
        CoreSampleCrate = 42,
        BoreholeMiner = 43,
        JawCrusher = 44,
        Concentrator = 45,
        RotaryOilRig = 46,
        PumpjackTree = 47,
        ThreePhaseSeparator = 48,
        AduRefinery = 49,
        HdtVduDewaxer = 50,
        PyroSmelter = 51,
        ContactAcidWorks = 52,
        BioProcessorTannery = 53,
        IndustrialGenset150kW = 54,
        IndustrialBess18MJ = 55,
        TownControlNode = 56,
        TownDepotApron = 57,
        ForwardSiegeBeacon = 58,
        TownMint = 59,
        TownWorkshop = 60,
        PublicCommonsStarterHearth = 61,
    }

    public enum TrailerActionKind : byte
    {
        None = 0,
        Hitch = 1,
        Unhitch = 2,
        ToggleTwistlock = 3,
        MountContainer = 4,
        UnmountContainer = 5,
        DeployOutriggers = 6,
        RetractOutriggers = 7,
        SideliftOffload = 8,
        SideliftLoad = 9,
        StowPalletJack = 10,
        DeployPalletJack = 11,
        CancelSidelift = 12,
        AutoOffload = 13,
        AutoLoad = 14,
    }

    public enum SideliftPhase : byte
    {
        Idle = 0,
        OutriggersDeploying = 1,
        OutriggersPlanted = 2,
        CranesPositioning = 3,
        CranesLatched = 4,
        Hoisting = 5,
        Swinging = 6,
        Lowering = 7,
        Releasing = 8,
        CranesStowing = 9,
        OutriggersRetracting = 10,
    }

    public static class SideliftFlags
    {
        public const byte IsSidelifter = 0x01;
        public const byte OutriggersPlanted = 0x02;
        public const byte CranesActive = 0x04;
        public const byte HasStowedPalletJack = 0x08;
        public const byte IsLoadDirection = 0x10;
    }

    public enum PalletJackActionKind : byte
    {
        Grab = 1,
        Release = 2,
        UpdatePose = 3,
        RaiseForks = 4,
        LowerForks = 5,
        PickGroundDeployable = 6,
        DropToGround = 7,
        PickContainerSlot = 8,
        LoadContainerSlot = 9,
        ToggleDeployableStow = 10,
    }

    public static class PalletJackFlags
    {
        public const byte Carrying = 0x01;
        public const byte OnContainerRampOrFloor = 0x02;
        public const byte Stowed = 0x04;
    }

    public static class DeployableOnlineFlags
    {
        public const byte Powered = 0x01;
        public const byte InFluxRange = 0x02;
        public const byte Active = 0x04;
        public const byte Elevated = 0x08;
        public const byte Stowed = 0x10;
    }

    public static class TrailerFlags
    {
        public const byte Coupled = 0x01;
        public const byte TwistlocksLocked = 0x02;
        public const byte GearRetracted = 0x04;
        public const byte BrakeLights = 0x08;
    }

    public enum PalletSize : byte
    {
        None = 0,
        /// <summary>Deprecated on HBV1 v7: all deployables now use unified ISO 6780 Full pallets; retained for wire enum stability.</summary>
        Half = 1,
        Full = 2,
    }

    public enum DeployableWeaponKind : uint
    {
        None = 0,
        SAM = 1,
        Mortar = 2,
        Laser = 3,
    }

    public enum GroundContactKind : byte
    {
        Unknown = 0,
        Player = 1,
        Vehicle = 2,
        Monster = 3,
    }

    public struct GroundContactWire
    {
        public const int WireSize = 24;

        public uint TargetGuid;
        public float DxM;
        public float DyM;
        public float DzM;
        public byte Kind;
        public byte Standing;
        public byte HeadingU8;
        public byte SpeedMpsU8;
        public byte Flags;
        public byte Reserved0;
        public byte Reserved1;
        public byte Reserved2;

        public static GroundContactWire Read(BinaryReader r) => new GroundContactWire
        {
            TargetGuid = r.ReadUInt32(),
            DxM = r.ReadSingle(),
            DyM = r.ReadSingle(),
            DzM = r.ReadSingle(),
            Kind = r.ReadByte(),
            Standing = r.ReadByte(),
            HeadingU8 = r.ReadByte(),
            SpeedMpsU8 = r.ReadByte(),
            Flags = r.ReadByte(),
            Reserved0 = r.ReadByte(),
            Reserved1 = r.ReadByte(),
            Reserved2 = r.ReadByte(),
        };

        public void Write(BinaryWriter w)
        {
            w.Write(TargetGuid);
            w.Write(DxM);
            w.Write(DyM);
            w.Write(DzM);
            w.Write(Kind);
            w.Write(Standing);
            w.Write(HeadingU8);
            w.Write(SpeedMpsU8);
            w.Write(Flags);
            w.Write(Reserved0);
            w.Write(Reserved1);
            w.Write(Reserved2);
        }
    }

    public sealed class VehicleDeployableStateMsg : VehicleS2C
    {
        public uint DeployableGuid;
        public uint DeployableKind;
        public byte PalletSize;
        public byte OnlineFlags;
        public ushort AmmoRemaining;
        public uint OwnerGuid;
        public uint ParentVehicle;
        public uint Cell;
        public Vector3 Position;
        public float Heading;
        public float PowerWatts;
        public float EnergyStoredJoules;
        public float EnergyCapacityJoules;
        public float FuelRemaining;
        public float PitchRad;
        public float YawRad;
        public float RollRad;
        public float ElevationM;

        public override uint Opcode => VehicleWire.OpDeployableState;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(DeployableGuid);
            w.Write(DeployableKind);
            w.Write(PalletSize);
            w.Write(OnlineFlags);
            w.Write(AmmoRemaining);
            w.Write(OwnerGuid);
            w.Write(ParentVehicle);
            w.Write(Cell);
            VehicleWire.WriteVec3(w, Position);
            w.Write(Heading);
            w.Write(PowerWatts);
            w.Write(EnergyStoredJoules);
            w.Write(EnergyCapacityJoules);
            w.Write(FuelRemaining);
            w.Write(PitchRad);
            w.Write(YawRad);
            w.Write(RollRad);
            w.Write(ElevationM);
        }

        internal static VehicleDeployableStateMsg ReadBody(BinaryReader r, ushort version = VehicleWire.Version) => new VehicleDeployableStateMsg
        {
            DeployableGuid = r.ReadUInt32(),
            DeployableKind = r.ReadUInt32(),
            PalletSize = r.ReadByte(),
            OnlineFlags = r.ReadByte(),
            AmmoRemaining = r.ReadUInt16(),
            OwnerGuid = r.ReadUInt32(),
            ParentVehicle = r.ReadUInt32(),
            Cell = r.ReadUInt32(),
            Position = VehicleWire.ReadVec3(r),
            Heading = r.ReadSingle(),
            PowerWatts = r.ReadSingle(),
            EnergyStoredJoules = r.ReadSingle(),
            EnergyCapacityJoules = r.ReadSingle(),
            FuelRemaining = r.ReadSingle(),
            PitchRad = r.ReadSingle(),
            YawRad = r.ReadSingle(),
            RollRad = r.ReadSingle(),
            ElevationM = r.ReadSingle(),
        };
    }

    public sealed class VehicleDeployableFireMsg : VehicleS2C
    {
        public uint DeployableGuid;
        public uint WeaponKind;
        public uint Step;
        public uint TargetGuid;
        public uint Cell;
        public Vector3 Muzzle;
        public Vector3 TargetPos;
        public Vector3 Velocity;
        public float EnergyJoules;
        public ushort BurstCount;
        public ushort Reserved;

        public override uint Opcode => VehicleWire.OpDeployableFire;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(DeployableGuid);
            w.Write(WeaponKind);
            w.Write(Step);
            w.Write(TargetGuid);
            w.Write(Cell);
            VehicleWire.WriteVec3(w, Muzzle);
            VehicleWire.WriteVec3(w, TargetPos);
            VehicleWire.WriteVec3(w, Velocity);
            w.Write(EnergyJoules);
            w.Write(BurstCount);
            w.Write(Reserved);
        }

        internal static VehicleDeployableFireMsg ReadBody(BinaryReader r, ushort version = VehicleWire.Version) => new VehicleDeployableFireMsg
        {
            DeployableGuid = r.ReadUInt32(),
            WeaponKind = r.ReadUInt32(),
            Step = r.ReadUInt32(),
            TargetGuid = r.ReadUInt32(),
            Cell = r.ReadUInt32(),
            Muzzle = VehicleWire.ReadVec3(r),
            TargetPos = VehicleWire.ReadVec3(r),
            Velocity = VehicleWire.ReadVec3(r),
            EnergyJoules = r.ReadSingle(),
            BurstCount = r.ReadUInt16(),
            Reserved = r.ReadUInt16(),
        };
    }

    public sealed class VehicleGroundContactsMsg : VehicleS2C
    {
        public uint RadarGuid;
        public uint ParentVehicle;
        public float RadarX;
        public float RadarY;
        public float RadarZ;
        public float RangeM = 600.0f;
        public float SweepAngleRad;
        public List<GroundContactWire> Contacts = new List<GroundContactWire>();

        public override uint Opcode => VehicleWire.OpGroundContacts;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(RadarGuid);
            w.Write(ParentVehicle);
            w.Write(RadarX);
            w.Write(RadarY);
            w.Write(RadarZ);
            w.Write(RangeM);
            w.Write(SweepAngleRad);
            w.Write((uint)Contacts.Count);
            foreach (var c in Contacts)
                c.Write(w);
        }

        internal static VehicleGroundContactsMsg ReadBody(BinaryReader r, ushort version = VehicleWire.Version)
        {
            var m = new VehicleGroundContactsMsg
            {
                RadarGuid = r.ReadUInt32(),
                ParentVehicle = r.ReadUInt32(),
                RadarX = r.ReadSingle(),
                RadarY = r.ReadSingle(),
                RadarZ = r.ReadSingle(),
                RangeM = r.ReadSingle(),
                SweepAngleRad = r.ReadSingle(),
            };
            var n = VehicleWire.ReadCount(r, GroundContactWire.WireSize);
            for (var i = 0; i < n; i++)
                m.Contacts.Add(GroundContactWire.Read(r));
            return m;
        }
    }

    public struct ContainerSlotWire
    {
        public const int WireSize = 8;

        public byte SlotIndex;
        public byte PalletSize;
        public byte SubSlot;
        public byte Reserved;
        public uint CargoWcid;

        public static ContainerSlotWire Read(BinaryReader r) => new ContainerSlotWire
        {
            SlotIndex = r.ReadByte(),
            PalletSize = r.ReadByte(),
            SubSlot = r.ReadByte(),
            Reserved = r.ReadByte(),
            CargoWcid = r.ReadUInt32(),
        };

        public void Write(BinaryWriter w)
        {
            w.Write(SlotIndex);
            w.Write(PalletSize);
            w.Write(SubSlot);
            w.Write(Reserved);
            w.Write(CargoWcid);
        }
    }

    public sealed class VehicleContainerAction : VehicleC2S
    {
        public uint Container;
        public byte Action;
        public byte SlotIndex;
        public byte SubSlot;
        public byte Reserved;
        public uint CargoWcid;

        public override uint Opcode => VehicleWire.OpContainerAction;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(Container);
            w.Write(Action);
            w.Write(SlotIndex);
            w.Write(SubSlot);
            w.Write(Reserved);
            w.Write(CargoWcid);
        }

        internal static VehicleContainerAction ReadBody(BinaryReader r, ushort version = VehicleWire.Version) => new VehicleContainerAction
        {
            Container = r.ReadUInt32(),
            Action = r.ReadByte(),
            SlotIndex = r.ReadByte(),
            SubSlot = r.ReadByte(),
            Reserved = r.ReadByte(),
            CargoWcid = r.ReadUInt32(),
        };
    }

    public sealed class VehicleContainerStateMsg : VehicleS2C
    {
        public uint ContainerGuid;
        public uint ContainerKind;
        public byte DoorState;
        public byte LiveryId;
        public byte MaxFullSlots;
        public byte Flags;
        public uint OwnerGuid;
        public uint Cell;
        public Vector3 Position;
        public float Heading;
        public float DoorProgress;
        public uint SerialNumber;
        public List<ContainerSlotWire> Slots = new List<ContainerSlotWire>();

        public override uint Opcode => VehicleWire.OpContainerState;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(ContainerGuid);
            w.Write(ContainerKind);
            w.Write(DoorState);
            w.Write(LiveryId);
            w.Write(MaxFullSlots);
            w.Write(Flags);
            w.Write(OwnerGuid);
            w.Write(Cell);
            VehicleWire.WriteVec3(w, Position);
            w.Write(Heading);
            w.Write(DoorProgress);
            w.Write(SerialNumber);
            w.Write((uint)Slots.Count);
            foreach (var slot in Slots)
                slot.Write(w);
        }

        internal static VehicleContainerStateMsg ReadBody(BinaryReader r, ushort version = VehicleWire.Version)
        {
            var m = new VehicleContainerStateMsg
            {
                ContainerGuid = r.ReadUInt32(),
                ContainerKind = r.ReadUInt32(),
                DoorState = r.ReadByte(),
                LiveryId = r.ReadByte(),
                MaxFullSlots = r.ReadByte(),
                Flags = r.ReadByte(),
                OwnerGuid = r.ReadUInt32(),
                Cell = r.ReadUInt32(),
                Position = VehicleWire.ReadVec3(r),
                Heading = r.ReadSingle(),
                DoorProgress = r.ReadSingle(),
                SerialNumber = r.ReadUInt32(),
            };
            var n = VehicleWire.ReadCount(r, ContainerSlotWire.WireSize);
            for (var i = 0; i < n; i++)
                m.Slots.Add(ContainerSlotWire.Read(r));
            return m;
        }
    }

    public sealed class VehicleTrailerAction : VehicleC2S
    {
        public uint TrailerGuid;
        public uint VehicleGuid;
        public uint ContainerGuid;
        public byte Action;
        public byte Slot;
        public ushort Flags;

        public override uint Opcode => VehicleWire.OpTrailerAction;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(TrailerGuid);
            w.Write(VehicleGuid);
            w.Write(ContainerGuid);
            w.Write(Action);
            w.Write(Slot);
            w.Write(Flags);
        }

        internal static VehicleTrailerAction ReadBody(BinaryReader r, ushort version = VehicleWire.Version) => new VehicleTrailerAction
        {
            TrailerGuid = r.ReadUInt32(),
            VehicleGuid = r.ReadUInt32(),
            ContainerGuid = r.ReadUInt32(),
            Action = r.ReadByte(),
            Slot = r.ReadByte(),
            Flags = r.ReadUInt16(),
        };
    }

    public sealed class VehicleTrailerStateMsg : VehicleS2C
    {
        public uint TrailerGuid;
        public uint Kind;
        public uint Cell;
        public Vector3 Position;
        public float Heading;
        public float Pitch;
        public float Bank;
        public uint CoupledTractorGuid;
        public uint MountedContainerGuid;
        public byte ContainerSlot;
        public byte TrailerFlags;
        public ushort Reserved;
        public uint OwnerGuid;
        // v7: sidelifter telemetry
        public byte SideliftPhase;
        public sbyte SideliftSide = 1;
        public byte SideliftFlags;
        public byte Reserved7;
        public float SideliftProgress;
        public float OutriggerProgress;
        public float CraneSpanY = 5.9925f;
        public uint StowedPalletJackGuid;
        public uint TransferContainerGuid;

        public override uint Opcode => VehicleWire.OpTrailerState;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(TrailerGuid);
            w.Write(Kind);
            w.Write(Cell);
            VehicleWire.WriteVec3(w, Position);
            w.Write(Heading);
            w.Write(Pitch);
            w.Write(Bank);
            w.Write(CoupledTractorGuid);
            w.Write(MountedContainerGuid);
            w.Write(ContainerSlot);
            w.Write(TrailerFlags);
            w.Write(Reserved);
            w.Write(OwnerGuid);
            // v7
            w.Write(SideliftPhase);
            w.Write(SideliftSide);
            w.Write(SideliftFlags);
            w.Write(Reserved7);
            w.Write(SideliftProgress);
            w.Write(OutriggerProgress);
            w.Write(CraneSpanY);
            w.Write(StowedPalletJackGuid);
            w.Write(TransferContainerGuid);
        }

        internal static VehicleTrailerStateMsg ReadBody(BinaryReader r, ushort version = VehicleWire.Version)
        {
            var m = new VehicleTrailerStateMsg
            {
                TrailerGuid = r.ReadUInt32(),
                Kind = r.ReadUInt32(),
                Cell = r.ReadUInt32(),
                Position = VehicleWire.ReadVec3(r),
                Heading = r.ReadSingle(),
                Pitch = r.ReadSingle(),
                Bank = r.ReadSingle(),
                CoupledTractorGuid = r.ReadUInt32(),
                MountedContainerGuid = r.ReadUInt32(),
                ContainerSlot = r.ReadByte(),
                TrailerFlags = r.ReadByte(),
                Reserved = r.ReadUInt16(),
                OwnerGuid = r.ReadUInt32(),
                SideliftSide = 1,
                CraneSpanY = 5.9925f,
            };
            if (version >= VehicleWire.V7)
            {
                m.SideliftPhase = r.ReadByte();
                m.SideliftSide = r.ReadSByte();
                m.SideliftFlags = r.ReadByte();
                m.Reserved7 = r.ReadByte();
                m.SideliftProgress = r.ReadSingle();
                m.OutriggerProgress = r.ReadSingle();
                m.CraneSpanY = r.ReadSingle();
                m.StowedPalletJackGuid = r.ReadUInt32();
                m.TransferContainerGuid = r.ReadUInt32();
            }
            return m;
        }
    }

    public sealed class VehiclePalletJackAction : VehicleC2S
    {
        public uint PalletJackGuid;
        public byte Action;
        public byte SlotIndex;
        public byte SubSlot;
        public byte Flags;
        public uint TargetGuid;
        public uint Cell;
        public Vector3 Position;
        public float Heading;
        public float TillerAngle;

        public override uint Opcode => VehicleWire.OpPalletJackAction;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(PalletJackGuid);
            w.Write(Action);
            w.Write(SlotIndex);
            w.Write(SubSlot);
            w.Write(Flags);
            w.Write(TargetGuid);
            w.Write(Cell);
            VehicleWire.WriteVec3(w, Position);
            w.Write(Heading);
            w.Write(TillerAngle);
        }

        internal static VehiclePalletJackAction ReadBody(BinaryReader r, ushort version = VehicleWire.Version) => new VehiclePalletJackAction
        {
            PalletJackGuid = r.ReadUInt32(),
            Action = r.ReadByte(),
            SlotIndex = r.ReadByte(),
            SubSlot = r.ReadByte(),
            Flags = r.ReadByte(),
            TargetGuid = r.ReadUInt32(),
            Cell = r.ReadUInt32(),
            Position = VehicleWire.ReadVec3(r),
            Heading = r.ReadSingle(),
            TillerAngle = r.ReadSingle(),
        };
    }

    public sealed class VehiclePalletJackStateMsg : VehicleS2C
    {
        public uint PalletJackGuid;
        public uint OperatorGuid;
        public uint StowedOnTrailerGuid;
        public uint Cell;
        public Vector3 Position;
        public float Heading;
        public float TillerAngle;
        public float ForkHeightM;
        public byte ForkState;
        public byte CarriedPalletSize;
        public byte Flags;
        public byte Reserved;
        public uint CarriedWcid;
        public uint OwnerGuid;

        public override uint Opcode => VehicleWire.OpPalletJackState;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(PalletJackGuid);
            w.Write(OperatorGuid);
            w.Write(StowedOnTrailerGuid);
            w.Write(Cell);
            VehicleWire.WriteVec3(w, Position);
            w.Write(Heading);
            w.Write(TillerAngle);
            w.Write(ForkHeightM);
            w.Write(ForkState);
            w.Write(CarriedPalletSize);
            w.Write(Flags);
            w.Write(Reserved);
            w.Write(CarriedWcid);
            w.Write(OwnerGuid);
        }

        internal static VehiclePalletJackStateMsg ReadBody(BinaryReader r, ushort version = VehicleWire.Version) => new VehiclePalletJackStateMsg
        {
            PalletJackGuid = r.ReadUInt32(),
            OperatorGuid = r.ReadUInt32(),
            StowedOnTrailerGuid = r.ReadUInt32(),
            Cell = r.ReadUInt32(),
            Position = VehicleWire.ReadVec3(r),
            Heading = r.ReadSingle(),
            TillerAngle = r.ReadSingle(),
            ForkHeightM = r.ReadSingle(),
            ForkState = r.ReadByte(),
            CarriedPalletSize = r.ReadByte(),
            Flags = r.ReadByte(),
            Reserved = r.ReadByte(),
            CarriedWcid = r.ReadUInt32(),
            OwnerGuid = r.ReadUInt32(),
        };
    }

    // ------------------------------------------------------------------ v8 C2S

    public sealed class EconomySiegeAction : VehicleC2S
    {
        public uint TownId;
        public uint BeaconGuid;
        public byte Action;
        public byte Flags;
        public ushort Reserved;
        public uint SupplyPoints;
        public uint OriginLandblock;

        public override uint Opcode => VehicleWire.OpEconomySiegeAction;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(TownId);
            w.Write(BeaconGuid);
            w.Write(Action);
            w.Write(Flags);
            w.Write(Reserved);
            w.Write(SupplyPoints);
            w.Write(OriginLandblock);
        }

        internal static EconomySiegeAction ReadBody(BinaryReader r, ushort version = VehicleWire.Version) => new EconomySiegeAction
        {
            TownId = r.ReadUInt32(),
            BeaconGuid = r.ReadUInt32(),
            Action = r.ReadByte(),
            Flags = r.ReadByte(),
            Reserved = r.ReadUInt16(),
            SupplyPoints = r.ReadUInt32(),
            OriginLandblock = r.ReadUInt32(),
        };
    }

    public sealed class IndustryProspecting : VehicleC2S
    {
        public uint ToolGuid;
        public uint ToolKind;
        public byte Mode;
        public byte Reserved0;
        public ushort Reserved1;
        public uint Cell;
        public Vector3 Position;

        public override uint Opcode => VehicleWire.OpIndustryProspecting;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(ToolGuid);
            w.Write(ToolKind);
            w.Write(Mode);
            w.Write(Reserved0);
            w.Write(Reserved1);
            w.Write(Cell);
            VehicleWire.WriteVec3(w, Position);
        }

        internal static IndustryProspecting ReadBody(BinaryReader r, ushort version = VehicleWire.Version) => new IndustryProspecting
        {
            ToolGuid = r.ReadUInt32(),
            ToolKind = r.ReadUInt32(),
            Mode = r.ReadByte(),
            Reserved0 = r.ReadByte(),
            Reserved1 = r.ReadUInt16(),
            Cell = r.ReadUInt32(),
            Position = VehicleWire.ReadVec3(r),
        };
    }

    public sealed class IndustryFacilityAction : VehicleC2S
    {
        public uint FacilityGuid;
        public byte Action;
        public byte Reserved0;
        public ushort Reserved1;
        public uint RecipeId;
        public uint Param;

        public override uint Opcode => VehicleWire.OpIndustryFacilityAction;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(FacilityGuid);
            w.Write(Action);
            w.Write(Reserved0);
            w.Write(Reserved1);
            w.Write(RecipeId);
            w.Write(Param);
        }

        internal static IndustryFacilityAction ReadBody(BinaryReader r, ushort version = VehicleWire.Version) => new IndustryFacilityAction
        {
            FacilityGuid = r.ReadUInt32(),
            Action = r.ReadByte(),
            Reserved0 = r.ReadByte(),
            Reserved1 = r.ReadUInt16(),
            RecipeId = r.ReadUInt32(),
            Param = r.ReadUInt32(),
        };
    }

    public sealed class LogisticsConvoyOrder : VehicleC2S
    {
        public ulong ConvoyId;
        public byte Action;
        public byte VehicleClass;
        public ushort Flags;
        public uint OriginTownId;
        public uint DestTownId;
        public uint ContainerKind;
        public uint CommodityId;

        public override uint Opcode => VehicleWire.OpLogisticsConvoyOrder;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(ConvoyId);
            w.Write(Action);
            w.Write(VehicleClass);
            w.Write(Flags);
            w.Write(OriginTownId);
            w.Write(DestTownId);
            w.Write(ContainerKind);
            w.Write(CommodityId);
        }

        internal static LogisticsConvoyOrder ReadBody(BinaryReader r, ushort version = VehicleWire.Version) => new LogisticsConvoyOrder
        {
            ConvoyId = r.ReadUInt64(),
            Action = r.ReadByte(),
            VehicleClass = r.ReadByte(),
            Flags = r.ReadUInt16(),
            OriginTownId = r.ReadUInt32(),
            DestTownId = r.ReadUInt32(),
            ContainerKind = r.ReadUInt32(),
            CommodityId = r.ReadUInt32(),
        };
    }

    public sealed class EconomyMonarchOrder : VehicleC2S
    {
        public ulong OrderId;
        public uint TownId;
        public byte Action;
        public byte OrderType;
        public ushort Flags;
        public uint TargetGuid;
        public uint ItemWcid;
        public uint Quantity;
        public ulong RewardPyreals;
        public float ParamF32;

        public override uint Opcode => VehicleWire.OpEconomyMonarchOrder;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(OrderId);
            w.Write(TownId);
            w.Write(Action);
            w.Write(OrderType);
            w.Write(Flags);
            w.Write(TargetGuid);
            w.Write(ItemWcid);
            w.Write(Quantity);
            w.Write(RewardPyreals);
            w.Write(ParamF32);
        }

        internal static EconomyMonarchOrder ReadBody(BinaryReader r, ushort version = VehicleWire.Version) => new EconomyMonarchOrder
        {
            OrderId = r.ReadUInt64(),
            TownId = r.ReadUInt32(),
            Action = r.ReadByte(),
            OrderType = r.ReadByte(),
            Flags = r.ReadUInt16(),
            TargetGuid = r.ReadUInt32(),
            ItemWcid = r.ReadUInt32(),
            Quantity = r.ReadUInt32(),
            RewardPyreals = r.ReadUInt64(),
            ParamF32 = r.ReadSingle(),
        };
    }

    // ------------------------------------------------------------------ v8 S2C

    public sealed class EconomyTownStateMsg : VehicleS2C
    {
        public uint TownId;
        public byte ControlState;
        public uint OwnerMonarchId;
        public uint AttackerMonarchId;
        public byte Flags;
        public ushort Reserved;
        public uint AnchorLandblock;
        public uint HoldElapsedSec;
        public uint SupplyMeterSec;
        public uint StarvingSec;
        public ulong TreasuryPyreals;
        public ulong EscrowPyreals;
        public float TariffBuyMul;
        public float TariffSellMul;

        public override uint Opcode => VehicleWire.OpEconomyTownState;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(TownId);
            w.Write(ControlState);
            w.Write(OwnerMonarchId);
            w.Write(AttackerMonarchId);
            w.Write(Flags);
            w.Write(Reserved);
            w.Write(AnchorLandblock);
            w.Write(HoldElapsedSec);
            w.Write(SupplyMeterSec);
            w.Write(StarvingSec);
            w.Write(TreasuryPyreals);
            w.Write(EscrowPyreals);
            w.Write(TariffBuyMul);
            w.Write(TariffSellMul);
        }

        internal static EconomyTownStateMsg ReadBody(BinaryReader r, ushort version = VehicleWire.Version) => new EconomyTownStateMsg
        {
            TownId = r.ReadUInt32(),
            ControlState = r.ReadByte(),
            OwnerMonarchId = r.ReadUInt32(),
            AttackerMonarchId = r.ReadUInt32(),
            Flags = r.ReadByte(),
            Reserved = r.ReadUInt16(),
            AnchorLandblock = r.ReadUInt32(),
            HoldElapsedSec = r.ReadUInt32(),
            SupplyMeterSec = r.ReadUInt32(),
            StarvingSec = r.ReadUInt32(),
            TreasuryPyreals = r.ReadUInt64(),
            EscrowPyreals = r.ReadUInt64(),
            TariffBuyMul = r.ReadSingle(),
            TariffSellMul = r.ReadSingle(),
        };
    }

    public sealed class EconomySiegeEventMsg : VehicleS2C
    {
        public uint TownId;
        public byte Kind;
        public byte ControlState;
        public ushort Reserved;
        public uint OwnerMonarchId;
        public uint AttackerMonarchId;
        public uint HoldElapsedSec;
        public uint SupplyMeterSec;
        public uint StarvingSec;
        public ulong TreasurySpoils;

        public override uint Opcode => VehicleWire.OpEconomySiegeEvent;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(TownId);
            w.Write(Kind);
            w.Write(ControlState);
            w.Write(Reserved);
            w.Write(OwnerMonarchId);
            w.Write(AttackerMonarchId);
            w.Write(HoldElapsedSec);
            w.Write(SupplyMeterSec);
            w.Write(StarvingSec);
            w.Write(TreasurySpoils);
        }

        internal static EconomySiegeEventMsg ReadBody(BinaryReader r, ushort version = VehicleWire.Version) => new EconomySiegeEventMsg
        {
            TownId = r.ReadUInt32(),
            Kind = r.ReadByte(),
            ControlState = r.ReadByte(),
            Reserved = r.ReadUInt16(),
            OwnerMonarchId = r.ReadUInt32(),
            AttackerMonarchId = r.ReadUInt32(),
            HoldElapsedSec = r.ReadUInt32(),
            SupplyMeterSec = r.ReadUInt32(),
            StarvingSec = r.ReadUInt32(),
            TreasurySpoils = r.ReadUInt64(),
        };
    }

    public sealed class IndustrySurveyResultMsg : VehicleS2C
    {
        public ulong DepositId;
        public uint LandblockId;
        public uint ToolKind;
        public byte Flags;
        public byte TerrainCode;
        public byte ResourceKind;
        public byte Reserved;
        public float DepthM;
        public uint GradeBps;
        public float ApiGravity;
        public uint SulfurBps;
        public float RemainingTonnes;

        public override uint Opcode => VehicleWire.OpIndustrySurveyResult;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(DepositId);
            w.Write(LandblockId);
            w.Write(ToolKind);
            w.Write(Flags);
            w.Write(TerrainCode);
            w.Write(ResourceKind);
            w.Write(Reserved);
            w.Write(DepthM);
            w.Write(GradeBps);
            w.Write(ApiGravity);
            w.Write(SulfurBps);
            w.Write(RemainingTonnes);
        }

        internal static IndustrySurveyResultMsg ReadBody(BinaryReader r, ushort version = VehicleWire.Version) => new IndustrySurveyResultMsg
        {
            DepositId = r.ReadUInt64(),
            LandblockId = r.ReadUInt32(),
            ToolKind = r.ReadUInt32(),
            Flags = r.ReadByte(),
            TerrainCode = r.ReadByte(),
            ResourceKind = r.ReadByte(),
            Reserved = r.ReadByte(),
            DepthM = r.ReadSingle(),
            GradeBps = r.ReadUInt32(),
            ApiGravity = r.ReadSingle(),
            SulfurBps = r.ReadUInt32(),
            RemainingTonnes = r.ReadSingle(),
        };
    }

    public sealed class IndustryFacilityStateMsg : VehicleS2C
    {
        public uint FacilityGuid;
        public uint Kind;
        public uint TownId;
        public ulong DepositId;
        public uint OwnerMonarchId;
        public byte Status;
        public byte OnlineFlags;
        public ushort Reserved;
        public float PowerWatts;
        public float BufferJoules;
        public float ProgressPct;
        public uint RecipeId;

        public override uint Opcode => VehicleWire.OpIndustryFacilityState;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(FacilityGuid);
            w.Write(Kind);
            w.Write(TownId);
            w.Write(DepositId);
            w.Write(OwnerMonarchId);
            w.Write(Status);
            w.Write(OnlineFlags);
            w.Write(Reserved);
            w.Write(PowerWatts);
            w.Write(BufferJoules);
            w.Write(ProgressPct);
            w.Write(RecipeId);
        }

        internal static IndustryFacilityStateMsg ReadBody(BinaryReader r, ushort version = VehicleWire.Version) => new IndustryFacilityStateMsg
        {
            FacilityGuid = r.ReadUInt32(),
            Kind = r.ReadUInt32(),
            TownId = r.ReadUInt32(),
            DepositId = r.ReadUInt64(),
            OwnerMonarchId = r.ReadUInt32(),
            Status = r.ReadByte(),
            OnlineFlags = r.ReadByte(),
            Reserved = r.ReadUInt16(),
            PowerWatts = r.ReadSingle(),
            BufferJoules = r.ReadSingle(),
            ProgressPct = r.ReadSingle(),
            RecipeId = r.ReadUInt32(),
        };
    }

    public sealed class LogisticsConvoyStateMsg : VehicleS2C
    {
        public ulong ConvoyId;
        public uint OwnerMonarchId;
        public uint VehicleGuid;
        public byte VehicleClass;
        public byte LodState;
        public byte Status;
        public byte Reserved;
        public uint OriginTownId;
        public uint DestTownId;
        public uint OriginLandblock;
        public float SplineSM;
        public float FuelLiters;
        public uint Cell;
        public Vector3 Position;
        public float Heading;

        public override uint Opcode => VehicleWire.OpLogisticsConvoyState;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(ConvoyId);
            w.Write(OwnerMonarchId);
            w.Write(VehicleGuid);
            w.Write(VehicleClass);
            w.Write(LodState);
            w.Write(Status);
            w.Write(Reserved);
            w.Write(OriginTownId);
            w.Write(DestTownId);
            w.Write(OriginLandblock);
            w.Write(SplineSM);
            w.Write(FuelLiters);
            w.Write(Cell);
            VehicleWire.WriteVec3(w, Position);
            w.Write(Heading);
        }

        internal static LogisticsConvoyStateMsg ReadBody(BinaryReader r, ushort version = VehicleWire.Version) => new LogisticsConvoyStateMsg
        {
            ConvoyId = r.ReadUInt64(),
            OwnerMonarchId = r.ReadUInt32(),
            VehicleGuid = r.ReadUInt32(),
            VehicleClass = r.ReadByte(),
            LodState = r.ReadByte(),
            Status = r.ReadByte(),
            Reserved = r.ReadByte(),
            OriginTownId = r.ReadUInt32(),
            DestTownId = r.ReadUInt32(),
            OriginLandblock = r.ReadUInt32(),
            SplineSM = r.ReadSingle(),
            FuelLiters = r.ReadSingle(),
            Cell = r.ReadUInt32(),
            Position = VehicleWire.ReadVec3(r),
            Heading = r.ReadSingle(),
        };
    }

    public sealed class EconomyMonarchOrderStateMsg : VehicleS2C
    {
        public ulong OrderId;
        public uint MonarchId;
        public uint TownId;
        public byte OrderType;
        public byte Status;
        public ushort Flags;
        public uint ClaimedByGuid;
        public uint ItemWcid;
        public uint Quantity;
        public ulong RewardPyreals;
        public float ValueF32;

        public override uint Opcode => VehicleWire.OpEconomyMonarchOrderState;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(OrderId);
            w.Write(MonarchId);
            w.Write(TownId);
            w.Write(OrderType);
            w.Write(Status);
            w.Write(Flags);
            w.Write(ClaimedByGuid);
            w.Write(ItemWcid);
            w.Write(Quantity);
            w.Write(RewardPyreals);
            w.Write(ValueF32);
        }

        internal static EconomyMonarchOrderStateMsg ReadBody(BinaryReader r, ushort version = VehicleWire.Version) => new EconomyMonarchOrderStateMsg
        {
            OrderId = r.ReadUInt64(),
            MonarchId = r.ReadUInt32(),
            TownId = r.ReadUInt32(),
            OrderType = r.ReadByte(),
            Status = r.ReadByte(),
            Flags = r.ReadUInt16(),
            ClaimedByGuid = r.ReadUInt32(),
            ItemWcid = r.ReadUInt32(),
            Quantity = r.ReadUInt32(),
            RewardPyreals = r.ReadUInt64(),
            ValueF32 = r.ReadSingle(),
        };
    }
}
