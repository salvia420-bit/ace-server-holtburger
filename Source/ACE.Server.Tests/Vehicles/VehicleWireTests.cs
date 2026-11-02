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
    ///   unpack(hex) == fields,   unpack(hex) → pack == want,   build(fields) → pack == want,   bad tag → rejected,
    /// where want = repack_hex (a v1 payload, or a future version with trailing bytes: what this v2 writer emits) or hex.
    /// v1 fixtures list the v2 fields at their defaults (what a v2 reader yields).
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

        static JsonElement Fixture(string name) =>
            doc.RootElement.GetProperty("fixtures").EnumerateArray().First(f => f.GetProperty("name").GetString() == name);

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
                    foreach (var role in f.GetProperty("PartRoles").EnumerateArray())
                        p.PartRoles.Add(role.GetUInt32());
                    foreach (var x in f.GetProperty("WeaponExt").EnumerateArray())
                        p.WeaponExt.Add(new VehicleWeaponExt
                        {
                            MuzzleVelocity = F(x, "MuzzleVelocity"), Convergence = F(x, "Convergence"), MassKg = F(x, "MassKg"),
                            DragTerminal = F(x, "DragTerminal"), SpellId = U(x, "SpellId"),
                        });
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
                        MissileMask = (byte)U(f, "MissileMask"), BombMask = (byte)U(f, "BombMask"), Reserved2 = (ushort)U(f, "Reserved2"),
                    };
                case "Vehicle_Fire":
                    return new VehicleFireMsg
                    {
                        Vehicle = U(f, "Vehicle"), Step = U(f, "Step"), Mount = (ushort)U(f, "Mount"), Count = (ushort)U(f, "Count"), Cell = U(f, "Cell"),
                        Muzzle = V3(f, "Muzzle"), DirX = (short)f.GetProperty("DirX").GetInt32(), DirY = (short)f.GetProperty("DirY").GetInt32(),
                        DirZ = (short)f.GetProperty("DirZ").GetInt32(), Reserved = (ushort)U(f, "Reserved"), Seed = U(f, "Seed"),
                        MountCount = (ushort)U(f, "MountCount"), Reserved2 = (ushort)U(f, "Reserved2"), Speed = F(f, "Speed"),
                    };
                case "Vehicle_Event":
                    return new VehicleEventMsg
                    {
                        Vehicle = U(f, "Vehicle"), Kind = U(f, "Kind"), Step = U(f, "Step"), Subject = U(f, "Subject"), Cell = U(f, "Cell"),
                        Position = V3(f, "Position"), Value = F(f, "Value"), Aux = U(f, "Aux"), Velocity = V3(f, "Velocity"),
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

        /// <summary>The v2 fields of an unpacked message equal the fixture's (for a v1 payload: their defaults).</summary>
        static void AssertV2Fields(string name, VehicleMessage msg, JsonElement f)
        {
            switch (msg)
            {
                case VehicleProfileMsg p:
                {
                    var roles = f.GetProperty("PartRoles").EnumerateArray().Select(el => el.GetUInt32()).ToList();
                    Assert.AreEqual(U(f, "PartRoleCount"), (uint)p.PartRoles.Count, $"{name}: PartRoleCount");
                    CollectionAssert.AreEqual(roles, p.PartRoles, $"{name}: PartRoles");
                    var ext = f.GetProperty("WeaponExt").EnumerateArray().ToList();
                    Assert.AreEqual(U(f, "WeaponExtCount"), (uint)p.WeaponExt.Count, $"{name}: WeaponExtCount");
                    Assert.AreEqual(ext.Count, p.WeaponExt.Count, $"{name}: WeaponExt");
                    for (var i = 0; i < ext.Count; i++)
                    {
                        Assert.AreEqual(F(ext[i], "MuzzleVelocity"), p.WeaponExt[i].MuzzleVelocity, $"{name}: WeaponExt[{i}].MuzzleVelocity");
                        Assert.AreEqual(F(ext[i], "Convergence"), p.WeaponExt[i].Convergence, $"{name}: WeaponExt[{i}].Convergence");
                        Assert.AreEqual(F(ext[i], "MassKg"), p.WeaponExt[i].MassKg, $"{name}: WeaponExt[{i}].MassKg");
                        Assert.AreEqual(F(ext[i], "DragTerminal"), p.WeaponExt[i].DragTerminal, $"{name}: WeaponExt[{i}].DragTerminal");
                        Assert.AreEqual(U(ext[i], "SpellId"), p.WeaponExt[i].SpellId, $"{name}: WeaponExt[{i}].SpellId");
                    }
                    break;
                }
                case VehicleStateMsg s:
                    Assert.AreEqual((byte)U(f, "MissileMask"), s.MissileMask, $"{name}: MissileMask");
                    Assert.AreEqual((byte)U(f, "BombMask"), s.BombMask, $"{name}: BombMask");
                    Assert.AreEqual((ushort)U(f, "Reserved2"), s.Reserved2, $"{name}: Reserved2");
                    break;
                case VehicleFireMsg fi:
                    Assert.AreEqual((ushort)U(f, "MountCount"), fi.MountCount, $"{name}: MountCount");
                    Assert.AreEqual((ushort)U(f, "Reserved2"), fi.Reserved2, $"{name}: Reserved2");
                    Assert.AreEqual(F(f, "Speed"), fi.Speed, $"{name}: Speed");
                    break;
                case VehicleEventMsg e:
                    Assert.AreEqual(U(f, "Aux"), e.Aux, $"{name}: Aux");
                    Assert.AreEqual(V3(f, "Velocity"), e.Velocity, $"{name}: Velocity");
                    break;
            }
        }

        [TestMethod]
        public void Hbv1FixturesRoundTrip()
        {
            Assert.AreEqual(VehicleWire.Tag, doc.RootElement.GetProperty("tag").GetUInt32());
            Assert.AreEqual(VehicleWire.Version, (ushort)doc.RootElement.GetProperty("version").GetUInt32(), "fixtures are for this protocol version");
            int checkedCount = 0, legacy = 0, future = 0;
            foreach (var fx in doc.RootElement.GetProperty("fixtures").EnumerateArray())
            {
                var name = fx.GetProperty("name").GetString();
                var message = fx.GetProperty("message").GetString();
                var dir = fx.GetProperty("dir").GetString();
                var opcode = fx.GetProperty("opcode").GetUInt32();
                var version = (ushort)fx.GetProperty("version").GetUInt32();
                var hex = fx.GetProperty("hex").GetString();
                var bytes = Hex(hex);
                var reject = fx.GetProperty("expect").GetString() == "reject";
                var trailing = fx.TryGetProperty("trailing_hex", out _);
                // what this (v2) writer emits for the fixture's fields: the payload itself for a current-version fixture,
                // else the generator's repack (v1 -> v2 header + the v2 fields at their defaults; future -> trailing bytes dropped)
                var hasRepack = fx.TryGetProperty("repack_hex", out var repack);
                var want = hasRepack ? repack.GetString() : hex;

                var msg = Read(dir, opcode, bytes);
                if (reject)
                {
                    Assert.IsNull(msg, $"{name}: must be rejected");
                    continue;
                }
                Assert.AreEqual(version != VehicleWire.Version || trailing, hasRepack, $"{name}: repack_hex exactly for other-version payloads");
                Assert.IsNotNull(msg, $"{name}: unpack failed");
                Assert.AreEqual(opcode, msg.Opcode, name);
                var fields = fx.GetProperty("fields");
                AssertV2Fields(name, msg, fields);

                Assert.AreEqual(want, Hex(VehicleWire.Pack(msg)), $"{name}: unpack → pack");
                Assert.AreEqual(want, Hex(VehicleWire.Pack(Build(message, fields))), $"{name}: fields → pack");
                if (version < VehicleWire.Version)
                    legacy++;
                if (version > VehicleWire.Version)
                {
                    Assert.IsTrue(trailing, $"{name}: a future fixture carries trailing bytes");
                    future++;
                }
                checkedCount++;
            }
            Assert.IsTrue(checkedCount >= 18, $"only {checkedCount} fixtures checked");
            Assert.IsTrue(legacy >= 5, $"v1 Profile / State / Fire / Event / a C2S action still parse ({legacy})");
            Assert.IsTrue(future >= 1, "a future-version payload");
        }

        [TestMethod]
        public void Hbv1V1PayloadsDefaultTheV2Fields()
        {
            var p = (VehicleProfileMsg)Read("S2C", VehicleWire.OpProfile, Hex(Fixture("vehicle_profile_hellcat_v1").GetProperty("hex").GetString()));
            Assert.AreEqual(0, p.PartRoles.Count);
            Assert.AreEqual(0, p.WeaponExt.Count);
            Assert.AreEqual(2, p.Parts.Count);
            var s = (VehicleStateMsg)Read("S2C", VehicleWire.OpState, Hex(Fixture("vehicle_state_pilot_v1").GetProperty("hex").GetString()));
            Assert.AreEqual((byte)0, s.MissileMask);
            Assert.AreEqual((byte)0, s.BombMask);
            Assert.AreEqual((ushort)187, s.Ammo);
            var fi = (VehicleFireMsg)Read("S2C", VehicleWire.OpFire, Hex(Fixture("vehicle_fire_v1").GetProperty("hex").GetString()));
            Assert.AreEqual((ushort)1, fi.MountCount, "a v1 burst is one mount");
            Assert.AreEqual(0f, fi.Speed);
            var e = (VehicleEventMsg)Read("S2C", VehicleWire.OpEvent, Hex(Fixture("vehicle_event_crashed_v1").GetProperty("hex").GetString()));
            Assert.AreEqual((uint)VehicleEventKind.Crashed, e.Kind);
            Assert.AreEqual(0u, e.Aux);
            Assert.AreEqual(Vector3.Zero, e.Velocity);
            var b = (VehicleBoard)Read("C2S", VehicleWire.OpBoard, Hex(Fixture("vehicle_board_v1").GetProperty("hex").GetString()));
            Assert.AreEqual(2147486209u, b.Vehicle, "a v1 action from an old client");
            // a writer that never sets MountCount still means one mount
            Assert.AreEqual((ushort)1, new VehicleFireMsg().MountCount);
        }

        [TestMethod]
        public void Hbv1V2FieldsAndEnums()
        {
            var p = (VehicleProfileMsg)Read("S2C", VehicleWire.OpProfile, Hex(Fixture("vehicle_profile_hellcat").GetProperty("hex").GetString()));
            Assert.AreEqual(p.Parts.Count, p.PartRoles.Count);
            Assert.AreEqual(p.Weapons.Count, p.WeaponExt.Count);
            CollectionAssert.AreEqual(
                new[] { VehicleWeaponDef.KindRepeatingCrossbow, VehicleWeaponDef.KindMissile, VehicleWeaponDef.KindBomb },
                p.Weapons.Select(w => w.Kind).ToArray());
            Assert.AreEqual(VehiclePartRole.Propeller, p.PartRoles[1]);
            Assert.AreEqual(VehiclePartRole.Gear, p.PartRoles[2]);
            Assert.AreEqual(VehiclePartRole.OrdnanceFor(2), p.PartRoles[3]);
            Assert.AreEqual(VehiclePartRole.Ordnance, VehiclePartRole.RoleOf(p.PartRoles[3]));
            Assert.AreEqual(2, VehiclePartRole.WeaponIndexOf(p.PartRoles[3]));
            Assert.AreEqual(80u, p.WeaponExt[1].SpellId);
            var fi = (VehicleFireMsg)Read("S2C", VehicleWire.OpFire, Hex(Fixture("vehicle_fire").GetProperty("hex").GetString()));
            Assert.AreEqual((ushort)2, fi.MountCount);
            Assert.AreEqual(152.5f, fi.Speed);
            var e = (VehicleEventMsg)Read("S2C", VehicleWire.OpEvent, Hex(Fixture("vehicle_event_bomb_release").GetProperty("hex").GetString()));
            Assert.AreEqual((uint)VehicleEventKind.BombRelease, e.Kind);
            Assert.AreEqual(2u, e.Aux);
            Assert.AreEqual(new Vector3(12.5f, 66.25f, -1.5f), e.Velocity);
            var input = (VehicleInput)Read("C2S", VehicleWire.OpInput, Hex(Fixture("vehicle_input_3").GetProperty("hex").GetString()));
            Assert.AreEqual((byte)(VehicleInputFrame.ButtonMissile | VehicleInputFrame.ButtonBomb), input.Frames[1].Buttons);
        }

        [TestMethod]
        public void Hbv1TruncatedV2TailAndHostileV2CountsRejected()
        {
            // a v2 payload cut inside its v2 tail is truncated, not a v1 payload
            foreach (var (name, op) in new[] {
                ("vehicle_state_pilot", VehicleWire.OpState), ("vehicle_fire", VehicleWire.OpFire),
                ("vehicle_event_bomb_release", VehicleWire.OpEvent), ("vehicle_profile_hellcat", VehicleWire.OpProfile) })
            {
                var bytes = Hex(Fixture(name).GetProperty("hex").GetString());
                foreach (var cut in new[] { bytes.Length - 1, bytes.Length - 4 })
                    Assert.IsNull(Read("S2C", op, bytes.Take(cut).ToArray()), $"{name} cut {cut}");
            }
            // hostile PartRoleCount / WeaponExtCount cannot allocate past the payload
            var fx = Fixture("vehicle_profile_hellcat");
            var roles = (int)U(fx.GetProperty("fields"), "PartRoleCount");
            var exts = (int)U(fx.GetProperty("fields"), "WeaponExtCount");
            var profile = Hex(fx.GetProperty("hex").GetString());
            var extCountAt = profile.Length - (4 + VehicleWeaponExt.WireSize * exts);
            var roleCountAt = extCountAt - (4 + 4 * roles);
            foreach (var at in new[] { roleCountAt, extCountAt })
            {
                var evil = (byte[])profile.Clone();
                BitConverter.GetBytes(uint.MaxValue).CopyTo(evil, at);
                Assert.IsNull(Read("S2C", VehicleWire.OpProfile, evil), $"hostile count at {at}");
            }
        }

        [TestMethod]
        public void Hbv1TruncatedAndHostileInputRejected()
        {
            var fx = Fixture("vehicle_input_3");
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
