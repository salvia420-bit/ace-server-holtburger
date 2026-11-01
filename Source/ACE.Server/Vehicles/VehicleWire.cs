using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

using ACE.Common.Extensions;
using ACE.Server.Network;

namespace ACE.Server.Vehicles
{
    /// <summary>
    /// HBV1 — the holtburger vehicle messages (vehicles design 2026-11-01, DESIGN.md §5).
    ///
    /// The wire spec is holtburger's apps/holtburger-web/docs/vehicles-2026-11-01/protocol/vehicles.protocol.xml
    /// (Chorizite style; one definition shared with holtburger-protocol in Rust and a future Chorizite plugin).
    /// This file is its C# mirror; ACE.Server.Tests/Vehicles/VehicleWireTests.cs round-trips the shared byte fixtures
    /// (vehicle-wire-fixtures.json, generated from the XML) so the two sides cannot drift.
    ///
    /// Every payload starts with the 8-byte header: the tag "HBV1" (0x31564248), version (1), reserved (0).
    /// Readers reject a payload without the tag; a higher version is parsed for its v1 fields (versions only append).
    /// </summary>
    public static class VehicleWire
    {
        public const uint Tag = 0x31564248;
        public const ushort Version = 1;

        // capability bits (ClientCapabilities.Flags / CapabilitiesAck.Granted)
        public const uint CapObserve = 0x1;
        public const uint CapPilot = 0x2;
        public const uint CapDatPatch = 0x4;

        // C2S game actions
        public const uint OpClientCapabilities = 0x0900;
        public const uint OpBoard = 0x0902;
        public const uint OpExit = 0x0903;
        public const uint OpInput = 0x0905;

        // S2C game events
        public const uint OpCapabilitiesAck = 0x0900;
        public const uint OpProfile = 0x0901;
        public const uint OpSeat = 0x0904;
        public const uint OpState = 0x0906;
        public const uint OpFire = 0x0907;
        public const uint OpEvent = 0x0908;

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
                    OpProfile => VehicleProfileMsg.ReadBody(r),
                    OpSeat => new VehicleSeatMsg { Vehicle = r.ReadUInt32(), Seat = r.ReadUInt32(), Occupant = r.ReadUInt32(), State = r.ReadUInt32(), Reason = r.ReadUInt32() },
                    OpState => VehicleStateMsg.ReadBody(r),
                    OpFire => VehicleFireMsg.ReadBody(r),
                    OpEvent => new VehicleEventMsg
                    {
                        Vehicle = r.ReadUInt32(), Kind = r.ReadUInt32(), Step = r.ReadUInt32(), Subject = r.ReadUInt32(),
                        Cell = r.ReadUInt32(), Position = ReadVec3(r), Value = r.ReadSingle()
                    },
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
        public const byte ButtonFire = 0x02;
        public const byte ButtonLand = 0x04;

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
        public uint Kind;
        public float RoundsPerSecond;
        public float Spread;
        public float Range;
        public float Damage;
        public uint Magazine;
        public Vector3 Muzzle;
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
        }

        internal static VehicleProfileMsg ReadBody(BinaryReader r)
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

    public sealed class VehicleStateMsg : VehicleS2C
    {
        public const byte FlagPilotCopy = 0x01;
        public const byte FlagInputSubstituted = 0x02;
        public const byte FlagBackPressure = 0x04;

        public uint Vehicle, Step, AckInputSeq, Cell;
        public Vector3 Position;
        public float Heading, Pitch, Bank, Speed, VCap;
        public ushort Ammo;
        public byte Mode;
        public byte Flags;

        public override uint Opcode => VehicleWire.OpState;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(Vehicle); w.Write(Step); w.Write(AckInputSeq); w.Write(Cell);
            VehicleWire.WriteVec3(w, Position);
            w.Write(Heading); w.Write(Pitch); w.Write(Bank); w.Write(Speed); w.Write(VCap);
            w.Write(Ammo); w.Write(Mode); w.Write(Flags);
        }

        internal static VehicleStateMsg ReadBody(BinaryReader r) => new VehicleStateMsg
        {
            Vehicle = r.ReadUInt32(), Step = r.ReadUInt32(), AckInputSeq = r.ReadUInt32(), Cell = r.ReadUInt32(),
            Position = VehicleWire.ReadVec3(r), Heading = r.ReadSingle(), Pitch = r.ReadSingle(), Bank = r.ReadSingle(),
            Speed = r.ReadSingle(), VCap = r.ReadSingle(), Ammo = r.ReadUInt16(), Mode = r.ReadByte(), Flags = r.ReadByte(),
        };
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

        public override uint Opcode => VehicleWire.OpFire;

        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(Vehicle); w.Write(Step); w.Write(Mount); w.Write(Count); w.Write(Cell);
            VehicleWire.WriteVec3(w, Muzzle);
            w.Write(DirX); w.Write(DirY); w.Write(DirZ); w.Write(Reserved); w.Write(Seed);
        }

        internal static VehicleFireMsg ReadBody(BinaryReader r) => new VehicleFireMsg
        {
            Vehicle = r.ReadUInt32(), Step = r.ReadUInt32(), Mount = r.ReadUInt16(), Count = r.ReadUInt16(), Cell = r.ReadUInt32(),
            Muzzle = VehicleWire.ReadVec3(r), DirX = r.ReadInt16(), DirY = r.ReadInt16(), DirZ = r.ReadInt16(),
            Reserved = r.ReadUInt16(), Seed = r.ReadUInt32(),
        };
    }

    public enum VehicleEventKind : uint
    {
        Takeoff = 1, Landed = 2, Crashed = 3, Despawn = 4, Bail = 5, Chute = 6, Touchdown = 7, Hit = 8,
    }

    public sealed class VehicleEventMsg : VehicleS2C
    {
        public uint Vehicle, Kind, Step, Subject, Cell;
        public Vector3 Position;
        public float Value;
        public override uint Opcode => VehicleWire.OpEvent;
        protected override void WriteBody(BinaryWriter w)
        {
            w.Write(Vehicle); w.Write(Kind); w.Write(Step); w.Write(Subject); w.Write(Cell);
            VehicleWire.WriteVec3(w, Position);
            w.Write(Value);
        }
    }
}
