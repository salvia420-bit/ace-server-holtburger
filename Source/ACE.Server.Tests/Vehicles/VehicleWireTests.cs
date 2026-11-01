using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Vehicles;

namespace ACE.Server.Tests.Vehicles
{
    /// <summary>
    /// HBV1 wire parity: the byte fixtures generated from holtburger's vehicles.protocol.xml (gen_fixtures.py) must
    /// round-trip through ACE's VehicleWire exactly as they do through holtburger-protocol (Rust).
    ///   unpack(hex) → pack == hex,   build(fields) → pack == hex,   bad tag → rejected,   future version → v1 fields.
    /// The JSON here is a copy of the canonical file (holtburger docs/vehicles-2026-11-01/protocol/sync-ace-fixtures.sh).
    /// </summary>
    [TestClass]
    public class VehicleWireTests
    {
        static JsonDocument doc;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var path = Path.Combine(AppContext.BaseDirectory, "Vehicles", "vehicle-wire-fixtures.json");
            doc = JsonDocument.Parse(File.ReadAllText(path));
        }

        static byte[] Hex(string h) => Convert.FromHexString(h);
        static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        static uint U(JsonElement o, string k) => o.GetProperty(k).GetUInt32();
        static float F(JsonElement o, string k) => (float)o.GetProperty(k).GetDouble();
        static Vector3 V3(JsonElement o, string k)
        {
            var v = o.GetProperty(k);
            return new Vector3(F(v, "X"), F(v, "Y"), F(v, "Z"));
        }

        static VehicleMessage Build(string message, JsonElement f)
        {
            switch (message)
            {
                case "Vehicle_ClientCapabilities": return new VehicleClientCapabilities { Flags = U(f, "Flags") };
                case "Vehicle_Board": return new VehicleBoard { Vehicle = U(f, "Vehicle"), Seat = U(f, "Seat") };
                case "Vehicle_Exit": return new VehicleExit { Vehicle = U(f, "Vehicle"), Mode = U(f, "Mode") };
                case "Vehicle_Input":
                {
                    var m = new VehicleInput { Vehicle = U(f, "Vehicle") };
                    foreach (var fr in f.GetProperty("Frames").EnumerateArray())
                        m.Frames.Add(new VehicleInputFrame
                        {
                            Seq = U(fr, "Seq"), Throttle = (byte)U(fr, "Throttle"), Pitch = (sbyte)fr.GetProperty("Pitch").GetInt32(),
                            Roll = (sbyte)fr.GetProperty("Roll").GetInt32(), Yaw = (sbyte)fr.GetProperty("Yaw").GetInt32(),
                            Buttons = (byte)U(fr, "Buttons"), Reserved0 = (byte)U(fr, "Reserved0"), Reserved1 = (byte)U(fr, "Reserved1"), Reserved2 = (byte)U(fr, "Reserved2"),
                        });
                    return m;
                }
                case "Vehicle_CapabilitiesAck":
                    return new VehicleCapabilitiesAck { Granted = U(f, "Granted"), SimHz = (ushort)U(f, "SimHz"), Reserved = (ushort)U(f, "Reserved") };
                case "Vehicle_Profile":
                {
                    var p = new VehicleProfileMsg
                    {
                        Vehicle = U(f, "Vehicle"), ProfileKey = f.GetProperty("ProfileKey").GetString(), DisplayName = f.GetProperty("DisplayName").GetString(),
                        Locomotion = U(f, "Locomotion"), StandInSetup = U(f, "StandInSetup"), SimHz = (ushort)U(f, "SimHz"), Reserved = (ushort)U(f, "Reserved"),
                        VMin = F(f, "VMin"), VCruise = F(f, "VCruise"), VMax = F(f, "VMax"), SpeedCap = F(f, "SpeedCap"), Accel = F(f, "Accel"), Decel = F(f, "Decel"),
                        MaxBank = F(f, "MaxBank"), RollRate = F(f, "RollRate"), MaxPitch = F(f, "MaxPitch"), PitchRate = F(f, "PitchRate"), YawRate = F(f, "YawRate"),
                        ClimbMax = F(f, "ClimbMax"), SinkMax = F(f, "SinkMax"), FloorAgl = F(f, "FloorAgl"), CeilingAgl = F(f, "CeilingAgl"),
                        TakeoffClimb = F(f, "TakeoffClimb"), LandingSpeed = F(f, "LandingSpeed"), LeadSeconds = F(f, "LeadSeconds"), ObjectRadius = U(f, "ObjectRadius"),
                    };
                    foreach (var s in f.GetProperty("Seats").EnumerateArray())
                        p.Seats.Add(new VehicleSeatDef { Role = U(s, "Role"), Motion = U(s, "Motion"), Offset = V3(s, "Offset") });
                    foreach (var w in f.GetProperty("Weapons").EnumerateArray())
                        p.Weapons.Add(new VehicleWeaponDef
                        {
                            Kind = U(w, "Kind"), RoundsPerSecond = F(w, "RoundsPerSecond"), Spread = F(w, "Spread"), Range = F(w, "Range"),
                            Damage = F(w, "Damage"), Magazine = U(w, "Magazine"), Muzzle = V3(w, "Muzzle"),
                        });
                    foreach (var pt in f.GetProperty("Parts").EnumerateArray())
                    {
                        var r = pt.GetProperty("Rotation");
                        p.Parts.Add(new VehiclePartDef
                        {
                            Did = U(pt, "Did"), Offset = V3(pt, "Offset"),
                            Rotation = new Quaternion(F(r, "X"), F(r, "Y"), F(r, "Z"), F(r, "W")), Scale = F(pt, "Scale"),
                        });
                    }
                    return p;
                }
                case "Vehicle_Seat":
                    return new VehicleSeatMsg { Vehicle = U(f, "Vehicle"), Seat = U(f, "Seat"), Occupant = U(f, "Occupant"), State = U(f, "State"), Reason = U(f, "Reason") };
                case "Vehicle_State":
                    return new VehicleStateMsg
                    {
                        Vehicle = U(f, "Vehicle"), Step = U(f, "Step"), AckInputSeq = U(f, "AckInputSeq"), Cell = U(f, "Cell"), Position = V3(f, "Position"),
                        Heading = F(f, "Heading"), Pitch = F(f, "Pitch"), Bank = F(f, "Bank"), Speed = F(f, "Speed"), VCap = F(f, "VCap"),
                        Ammo = (ushort)U(f, "Ammo"), Mode = (byte)U(f, "Mode"), Flags = (byte)U(f, "Flags"),
                    };
                case "Vehicle_Fire":
                    return new VehicleFireMsg
                    {
                        Vehicle = U(f, "Vehicle"), Step = U(f, "Step"), Mount = (ushort)U(f, "Mount"), Count = (ushort)U(f, "Count"), Cell = U(f, "Cell"),
                        Muzzle = V3(f, "Muzzle"), DirX = (short)f.GetProperty("DirX").GetInt32(), DirY = (short)f.GetProperty("DirY").GetInt32(),
                        DirZ = (short)f.GetProperty("DirZ").GetInt32(), Reserved = (ushort)U(f, "Reserved"), Seed = U(f, "Seed"),
                    };
                case "Vehicle_Event":
                    return new VehicleEventMsg
                    {
                        Vehicle = U(f, "Vehicle"), Kind = U(f, "Kind"), Step = U(f, "Step"), Subject = U(f, "Subject"), Cell = U(f, "Cell"),
                        Position = V3(f, "Position"), Value = F(f, "Value"),
                    };
                default:
                    throw new InvalidOperationException(message);
            }
        }

        static VehicleMessage Read(string dir, uint opcode, byte[] bytes)
        {
            using var r = new BinaryReader(new MemoryStream(bytes));
            return dir == "C2S" ? VehicleWire.ReadC2S(opcode, r) : VehicleWire.ReadS2C(opcode, r);
        }

        [TestMethod]
        public void Hbv1FixturesRoundTrip()
        {
            Assert.AreEqual(VehicleWire.Tag, doc.RootElement.GetProperty("tag").GetUInt32());
            var checkedCount = 0;
            foreach (var fx in doc.RootElement.GetProperty("fixtures").EnumerateArray())
            {
                var name = fx.GetProperty("name").GetString();
                var message = fx.GetProperty("message").GetString();
                var dir = fx.GetProperty("dir").GetString();
                var opcode = fx.GetProperty("opcode").GetUInt32();
                var hex = fx.GetProperty("hex").GetString();
                var bytes = Hex(hex);
                var reject = fx.GetProperty("expect").GetString() == "reject";
                var future = fx.TryGetProperty("trailing_hex", out var trailing);

                var msg = Read(dir, opcode, bytes);
                if (reject)
                {
                    Assert.IsNull(msg, $"{name}: must be rejected");
                    continue;
                }
                Assert.IsNotNull(msg, $"{name}: unpack failed");
                Assert.AreEqual(opcode, msg.Opcode, name);

                var repacked = Hex(VehicleWire.Pack(msg));
                var built = Hex(VehicleWire.Pack(Build(message, fx.GetProperty("fields"))));
                if (future)
                {
                    // a v1 writer emits version 1 and no trailing bytes
                    var want = bytes.Take(bytes.Length - trailing.GetString().Length / 2).ToArray();
                    want[4] = 1; want[5] = 0;
                    Assert.AreEqual(Hex(want), repacked, $"{name}: v1 repack of a future payload");
                    Assert.AreEqual(Hex(want), built, $"{name}: v1 build");
                }
                else
                {
                    Assert.AreEqual(hex, repacked, $"{name}: unpack → pack");
                    Assert.AreEqual(hex, built, $"{name}: fields → pack");
                }
                checkedCount++;
            }
            Assert.IsTrue(checkedCount >= 12, $"only {checkedCount} fixtures checked");
        }

        [TestMethod]
        public void Hbv1TruncatedAndHostileInputRejected()
        {
            var fx = doc.RootElement.GetProperty("fixtures").EnumerateArray().First(f => f.GetProperty("name").GetString() == "vehicle_input_3");
            var bytes = Hex(fx.GetProperty("hex").GetString());
            foreach (var cut in new[] { bytes.Length - 1, 20, 9, 0 })
                Assert.IsNull(Read("C2S", VehicleWire.OpInput, bytes.Take(cut).ToArray()), $"cut {cut}");
            var evil = bytes.Take(16).ToArray();
            BitConverter.GetBytes(uint.MaxValue).CopyTo(evil, 12);
            Assert.IsNull(Read("C2S", VehicleWire.OpInput, evil), "hostile count");
        }

        [TestMethod]
        public void TerrainSplitAndTriangleMatchHoltburger()
        {
            // Golden values from holtburger-dat terrain_subdiv (cell_swto_ne_cut / triangle_height_in_cell): spot values
            // computed with the same 32-bit wrapping formula.
            Assert.AreEqual(Ref(0, 0), VehicleTerrain.CellSwToNeCut(0, 0));
            for (uint x = 1352; x < 1360; x++)
                for (uint y = 1440; y < 1448; y++)
                    Assert.AreEqual(Ref(x, y), VehicleTerrain.CellSwToNeCut(x, y), $"{x},{y}");
            Assert.AreEqual(10f, VehicleTerrain.TriangleHeightInCell(10, 20, 30, 40, 0, 0, true));
            Assert.AreEqual(40f, VehicleTerrain.TriangleHeightInCell(10, 20, 30, 40, 1, 1, true));
            Assert.AreEqual(20f, VehicleTerrain.TriangleHeightInCell(10, 20, 30, 40, 1, 0, false));
            Assert.AreEqual(30f, VehicleTerrain.TriangleHeightInCell(10, 20, 30, 40, 0, 1, false));
        }

        static bool Ref(uint gx, uint gy)
        {
            unchecked
            {
                ulong inner = (uint)(214614067u * gx + 1813693831u);
                uint v8 = (uint)(gy * (uint)inner) - 1109124029u * gx - 1369149221u;
                return v8 * 2.3283064e-10 >= 0.5;
            }
        }
    }
}
