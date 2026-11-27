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
            if (!File.Exists(path))
                path = Path.Combine(AppContext.BaseDirectory, "vehicle-wire-fixtures.json");
            if (!File.Exists(path))
                path = "/home/wbterminal/ace-server/Source/ACE.Server.Tests/Vehicles/vehicle-wire-fixtures.json";
            if (!File.Exists(path))
                path = "/home/wbterminal/WorldBuilder-ACME-Edition/external/holtburger/apps/holtburger-web/docs/vehicles-2026-11-01/protocol/vehicle-wire-fixtures.json";

            doc = JsonDocument.Parse(File.ReadAllText(path));
        }

        static byte[] Hex(string h) => Convert.FromHexString(h);
        static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        static JsonElement Fixture(string name) =>
            doc.RootElement.GetProperty("fixtures").EnumerateArray().First(f => f.GetProperty("name").GetString() == name);

        static uint U(JsonElement o, string k) => o.GetProperty(k).GetUInt32();
        static ulong UL(JsonElement o, string k) => o.GetProperty(k).GetUInt64();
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
                        Wheelbase = f.TryGetProperty("Wheelbase", out var wb) ? (float)wb.GetDouble() : 0f,
                        TrackWidth = f.TryGetProperty("TrackWidth", out var tw) ? (float)tw.GetDouble() : 0f,
                        WheelRadius = f.TryGetProperty("WheelRadius", out var wr) ? (float)wr.GetDouble() : 0f,
                        MaxSteerRad = f.TryGetProperty("MaxSteerRad", out var ms) ? (float)ms.GetDouble() : 0f,
                        ReverseMax = f.TryGetProperty("ReverseMax", out var rm) ? (float)rm.GetDouble() : 0f,
                        ClimbLimitCos = f.TryGetProperty("ClimbLimitCos", out var cl) ? (float)cl.GetDouble() : 0f,
                        FordDepthMax = f.TryGetProperty("FordDepthMax", out var fd) ? (float)fd.GetDouble() : 0f,
                        CargoWcid = f.TryGetProperty("CargoWcid", out var cw) ? cw.GetUInt32() : 0u,
                        FifthWheelOffsetY = f.TryGetProperty("FifthWheelOffsetY", out var fwy) ? (float)fwy.GetDouble() : 0f,
                        FifthWheelOffsetZ = f.TryGetProperty("FifthWheelOffsetZ", out var fwz) ? (float)fwz.GetDouble() : 0f,
                        LiveryId = f.TryGetProperty("LiveryId", out var liv) ? (byte)liv.GetUInt32() : (byte)0,
                        VehicleClass = f.TryGetProperty("VehicleClass", out var vc) ? (byte)vc.GetUInt32() : (byte)0,
                        Reserved4 = f.TryGetProperty("Reserved4", out var pRes4) ? (ushort)pRes4.GetUInt32() : (ushort)0,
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
                        SteerAngle = f.TryGetProperty("SteerAngle", out var sa) ? (float)sa.GetDouble() : 0f,
                        GroundFlags = f.TryGetProperty("GroundFlags", out var gf) ? (byte)gf.GetUInt32() : (byte)0,
                        SurfaceFamily = f.TryGetProperty("SurfaceFamily", out var sf) ? (byte)sf.GetUInt32() : (byte)0,
                        WheelSpinQ16 = f.TryGetProperty("WheelSpinQ16", out var ws) ? (short)ws.GetInt32() : (short)0,
                        CargoMask = f.TryGetProperty("CargoMask", out var cm) ? (byte)cm.GetUInt32() : (byte)0,
                        PalletSize0 = f.TryGetProperty("PalletSize0", out var ps0) ? (byte)ps0.GetUInt32() : (byte)0,
                        PalletSize1 = f.TryGetProperty("PalletSize1", out var ps1) ? (byte)ps1.GetUInt32() : (byte)0,
                        Reserved3 = f.TryGetProperty("Reserved3", out var r3) ? (byte)r3.GetUInt32() : (byte)0,
                        CargoSlot0Wcid = f.TryGetProperty("CargoSlot0Wcid", out var cs0) ? cs0.GetUInt32() : 0u,
                        CargoSlot1Wcid = f.TryGetProperty("CargoSlot1Wcid", out var cs1) ? cs1.GetUInt32() : 0u,
                        HitchedTrailerGuid = f.TryGetProperty("HitchedTrailerGuid", out var htg) ? htg.GetUInt32() : 0u,
                        TrailerHeading = f.TryGetProperty("TrailerHeading", out var th) ? (float)th.GetDouble() : 0f,
                        TrailerPitch = f.TryGetProperty("TrailerPitch", out var tp) ? (float)tp.GetDouble() : 0f,
                        TrailerFlags = f.TryGetProperty("TrailerFlags", out var tf) ? (byte)tf.GetUInt32() : (byte)0,
                        Reserved4 = f.TryGetProperty("Reserved4", out var sRes4) ? (byte)sRes4.GetUInt32() : (byte)0,
                        Reserved5 = f.TryGetProperty("Reserved5", out var sRes5) ? (ushort)sRes5.GetUInt32() : (ushort)0,
                    };
                case "Vehicle_Cargo":
                {
                    return new VehicleCargo
                    {
                        Vehicle = U(f, "Vehicle"),
                        Action = (byte)U(f, "Action"),
                        Target = U(f, "Target"),
                        Slot = f.TryGetProperty("Slot", out var sl) ? (byte)sl.GetUInt32() : (byte)0,
                        Reserved0 = f.TryGetProperty("Reserved0", out var r0) ? (byte)r0.GetUInt32() : (byte)0,
                        Reserved1 = f.TryGetProperty("Reserved1", out var r1) ? (ushort)r1.GetUInt32() : (ushort)0,
                        CargoWcid = f.TryGetProperty("CargoWcid", out var ccw) ? ccw.GetUInt32() : 0u,
                    };
                }
                case "Vehicle_RadarContacts":
                {
                    var rc = new VehicleRadarContactsMsg
                    {
                        RadarGuid = U(f, "RadarGuid"),
                        ParentVehicle = U(f, "ParentVehicle"),
                        RadarX = F(f, "RadarX"),
                        RadarY = F(f, "RadarY"),
                        RadarZ = F(f, "RadarZ"),
                        RangeM = F(f, "RangeM"),
                        CeilingM = F(f, "CeilingM"),
                    };
                    foreach (var c in f.GetProperty("Contacts").EnumerateArray())
                    {
                        rc.Contacts.Add(new RadarContactWire
                        {
                            VehicleGuid = U(c, "VehicleGuid"),
                            DxM = F(c, "DxM"),
                            DyM = F(c, "DyM"),
                            AltAglM = (ushort)U(c, "AltAglM"),
                            HeadingU8 = (byte)U(c, "HeadingU8"),
                            Standing = (byte)U(c, "Standing"),
                            SpeedMpsU8 = (byte)U(c, "SpeedMpsU8"),
                            Flags = (byte)U(c, "Flags"),
                        });
                    }
                    return rc;
                }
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
                case "Vehicle_DeployableState":
                    return new VehicleDeployableStateMsg
                    {
                        DeployableGuid = U(f, "DeployableGuid"),
                        DeployableKind = U(f, "DeployableKind"),
                        PalletSize = (byte)U(f, "PalletSize"),
                        OnlineFlags = (byte)U(f, "OnlineFlags"),
                        AmmoRemaining = (ushort)U(f, "AmmoRemaining"),
                        OwnerGuid = U(f, "OwnerGuid"),
                        ParentVehicle = U(f, "ParentVehicle"),
                        Cell = U(f, "Cell"),
                        Position = V3(f, "Position"),
                        Heading = F(f, "Heading"),
                        PowerWatts = F(f, "PowerWatts"),
                        EnergyStoredJoules = F(f, "EnergyStoredJoules"),
                        EnergyCapacityJoules = F(f, "EnergyCapacityJoules"),
                        FuelRemaining = F(f, "FuelRemaining"),
                        PitchRad = F(f, "PitchRad"),
                        YawRad = F(f, "YawRad"),
                        RollRad = F(f, "RollRad"),
                        ElevationM = F(f, "ElevationM"),
                    };
                case "Vehicle_DeployableFire":
                    return new VehicleDeployableFireMsg
                    {
                        DeployableGuid = U(f, "DeployableGuid"),
                        WeaponKind = U(f, "WeaponKind"),
                        Step = U(f, "Step"),
                        TargetGuid = U(f, "TargetGuid"),
                        Cell = U(f, "Cell"),
                        Muzzle = V3(f, "Muzzle"),
                        TargetPos = V3(f, "TargetPos"),
                        Velocity = V3(f, "Velocity"),
                        EnergyJoules = F(f, "EnergyJoules"),
                        BurstCount = (ushort)U(f, "BurstCount"),
                        Reserved = (ushort)U(f, "Reserved"),
                    };
                case "Vehicle_GroundContacts":
                {
                    var gc = new VehicleGroundContactsMsg
                    {
                        RadarGuid = U(f, "RadarGuid"),
                        ParentVehicle = U(f, "ParentVehicle"),
                        RadarX = F(f, "RadarX"),
                        RadarY = F(f, "RadarY"),
                        RadarZ = F(f, "RadarZ"),
                        RangeM = F(f, "RangeM"),
                        SweepAngleRad = F(f, "SweepAngleRad"),
                    };
                    foreach (var c in f.GetProperty("Contacts").EnumerateArray())
                    {
                        gc.Contacts.Add(new GroundContactWire
                        {
                            TargetGuid = U(c, "TargetGuid"),
                            DxM = F(c, "DxM"),
                            DyM = F(c, "DyM"),
                            DzM = F(c, "DzM"),
                            Kind = (byte)U(c, "Kind"),
                            Standing = (byte)U(c, "Standing"),
                            HeadingU8 = (byte)U(c, "HeadingU8"),
                            SpeedMpsU8 = (byte)U(c, "SpeedMpsU8"),
                            Flags = (byte)U(c, "Flags"),
                            Reserved0 = (byte)U(c, "Reserved0"),
                            Reserved1 = (byte)U(c, "Reserved1"),
                            Reserved2 = (byte)U(c, "Reserved2"),
                        });
                    }
                    return gc;
                }
                case "Vehicle_ContainerAction":
                    return new VehicleContainerAction
                    {
                        Container = U(f, "Container"),
                        Action = (byte)U(f, "Action"),
                        SlotIndex = (byte)U(f, "SlotIndex"),
                        SubSlot = (byte)U(f, "SubSlot"),
                        Reserved = (byte)U(f, "Reserved"),
                        CargoWcid = U(f, "CargoWcid"),
                    };
                case "Vehicle_ContainerState":
                {
                    var cs = new VehicleContainerStateMsg
                    {
                        ContainerGuid = U(f, "ContainerGuid"),
                        ContainerKind = U(f, "ContainerKind"),
                        DoorState = (byte)U(f, "DoorState"),
                        LiveryId = (byte)U(f, "LiveryId"),
                        MaxFullSlots = (byte)U(f, "MaxFullSlots"),
                        Flags = (byte)U(f, "Flags"),
                        OwnerGuid = U(f, "OwnerGuid"),
                        Cell = U(f, "Cell"),
                        Position = V3(f, "Position"),
                        Heading = F(f, "Heading"),
                        DoorProgress = F(f, "DoorProgress"),
                        SerialNumber = U(f, "SerialNumber"),
                    };
                    if (f.TryGetProperty("Slots", out var slots))
                    {
                        foreach (var s in slots.EnumerateArray())
                        {
                            cs.Slots.Add(new ContainerSlotWire
                            {
                                SlotIndex = (byte)U(s, "SlotIndex"),
                                PalletSize = (byte)U(s, "PalletSize"),
                                SubSlot = (byte)U(s, "SubSlot"),
                                Reserved = (byte)U(s, "Reserved"),
                                CargoWcid = U(s, "CargoWcid"),
                            });
                        }
                    }
                    return cs;
                }
                case "Vehicle_TrailerAction":
                    return new VehicleTrailerAction
                    {
                        TrailerGuid = U(f, "TrailerGuid"),
                        VehicleGuid = U(f, "VehicleGuid"),
                        ContainerGuid = U(f, "ContainerGuid"),
                        Action = (byte)U(f, "Action"),
                        Slot = (byte)U(f, "Slot"),
                        Flags = (ushort)U(f, "Flags"),
                    };
                case "Vehicle_TrailerState":
                    return new VehicleTrailerStateMsg
                    {
                        TrailerGuid = U(f, "TrailerGuid"),
                        Kind = U(f, "Kind"),
                        Cell = U(f, "Cell"),
                        Position = V3(f, "Position"),
                        Heading = F(f, "Heading"),
                        Pitch = F(f, "Pitch"),
                        Bank = F(f, "Bank"),
                        CoupledTractorGuid = U(f, "CoupledTractorGuid"),
                        MountedContainerGuid = U(f, "MountedContainerGuid"),
                        ContainerSlot = (byte)U(f, "ContainerSlot"),
                        TrailerFlags = (byte)U(f, "TrailerFlags"),
                        Reserved = (ushort)U(f, "Reserved"),
                        OwnerGuid = U(f, "OwnerGuid"),
                        SideliftPhase = f.TryGetProperty("SideliftPhase", out var slp) ? (byte)slp.GetUInt32() : (byte)0,
                        SideliftSide = f.TryGetProperty("SideliftSide", out var sls) ? (sbyte)sls.GetInt32() : (sbyte)1,
                        SideliftFlags = f.TryGetProperty("SideliftFlags", out var slf) ? (byte)slf.GetUInt32() : (byte)0,
                        Reserved7 = f.TryGetProperty("Reserved7", out var r7) ? (byte)r7.GetUInt32() : (byte)0,
                        SideliftProgress = f.TryGetProperty("SideliftProgress", out var slpr) ? (float)slpr.GetDouble() : 0f,
                        OutriggerProgress = f.TryGetProperty("OutriggerProgress", out var outpr) ? (float)outpr.GetDouble() : 0f,
                        CraneSpanY = f.TryGetProperty("CraneSpanY", out var csy) ? (float)csy.GetDouble() : 5.9925f,
                        StowedPalletJackGuid = f.TryGetProperty("StowedPalletJackGuid", out var spjg) ? spjg.GetUInt32() : 0u,
                        TransferContainerGuid = f.TryGetProperty("TransferContainerGuid", out var tcg) ? tcg.GetUInt32() : 0u,
                    };
                case "Vehicle_PalletJackAction":
                    return new VehiclePalletJackAction
                    {
                        PalletJackGuid = U(f, "PalletJackGuid"),
                        Action = (byte)U(f, "Action"),
                        SlotIndex = (byte)U(f, "SlotIndex"),
                        SubSlot = (byte)U(f, "SubSlot"),
                        Flags = (byte)U(f, "Flags"),
                        TargetGuid = U(f, "TargetGuid"),
                        Cell = U(f, "Cell"),
                        Position = V3(f, "Position"),
                        Heading = F(f, "Heading"),
                        TillerAngle = F(f, "TillerAngle"),
                    };
                case "Vehicle_PalletJackState":
                    return new VehiclePalletJackStateMsg
                    {
                        PalletJackGuid = U(f, "PalletJackGuid"),
                        OperatorGuid = U(f, "OperatorGuid"),
                        StowedOnTrailerGuid = U(f, "StowedOnTrailerGuid"),
                        Cell = U(f, "Cell"),
                        Position = V3(f, "Position"),
                        Heading = F(f, "Heading"),
                        TillerAngle = F(f, "TillerAngle"),
                        ForkHeightM = F(f, "ForkHeightM"),
                        ForkState = (byte)U(f, "ForkState"),
                        CarriedPalletSize = (byte)U(f, "CarriedPalletSize"),
                        Flags = (byte)U(f, "Flags"),
                        Reserved = (byte)U(f, "Reserved"),
                        CarriedWcid = U(f, "CarriedWcid"),
                        OwnerGuid = U(f, "OwnerGuid"),
                    };
                case "Economy_TownState":
                    return new EconomyTownStateMsg
                    {
                        TownId = U(f, "TownId"),
                        ControlState = (byte)U(f, "ControlState"),
                        OwnerMonarchId = U(f, "OwnerMonarchId"),
                        AttackerMonarchId = U(f, "AttackerMonarchId"),
                        Flags = (byte)U(f, "Flags"),
                        Reserved = (ushort)U(f, "Reserved"),
                        AnchorLandblock = U(f, "AnchorLandblock"),
                        HoldElapsedSec = U(f, "HoldElapsedSec"),
                        SupplyMeterSec = U(f, "SupplyMeterSec"),
                        StarvingSec = U(f, "StarvingSec"),
                        TreasuryPyreals = UL(f, "TreasuryPyreals"),
                        EscrowPyreals = UL(f, "EscrowPyreals"),
                        TariffBuyMul = F(f, "TariffBuyMul"),
                        TariffSellMul = F(f, "TariffSellMul"),
                    };
                case "Economy_SiegeAction":
                    return new EconomySiegeAction
                    {
                        TownId = U(f, "TownId"),
                        BeaconGuid = U(f, "BeaconGuid"),
                        Action = (byte)U(f, "Action"),
                        Flags = (byte)U(f, "Flags"),
                        Reserved = (ushort)U(f, "Reserved"),
                        SupplyPoints = U(f, "SupplyPoints"),
                        OriginLandblock = U(f, "OriginLandblock"),
                    };
                case "Economy_SiegeEvent":
                    return new EconomySiegeEventMsg
                    {
                        TownId = U(f, "TownId"),
                        Kind = (byte)U(f, "Kind"),
                        ControlState = (byte)U(f, "ControlState"),
                        Reserved = (ushort)U(f, "Reserved"),
                        OwnerMonarchId = U(f, "OwnerMonarchId"),
                        AttackerMonarchId = U(f, "AttackerMonarchId"),
                        HoldElapsedSec = U(f, "HoldElapsedSec"),
                        SupplyMeterSec = U(f, "SupplyMeterSec"),
                        StarvingSec = U(f, "StarvingSec"),
                        TreasurySpoils = UL(f, "TreasurySpoils"),
                    };
                case "Industry_Prospecting":
                    return new IndustryProspecting
                    {
                        ToolGuid = U(f, "ToolGuid"),
                        ToolKind = U(f, "ToolKind"),
                        Mode = (byte)U(f, "Mode"),
                        Reserved0 = (byte)U(f, "Reserved0"),
                        Reserved1 = (ushort)U(f, "Reserved1"),
                        Cell = U(f, "Cell"),
                        Position = V3(f, "Position"),
                    };
                case "Industry_SurveyResult":
                    return new IndustrySurveyResultMsg
                    {
                        DepositId = UL(f, "DepositId"),
                        LandblockId = U(f, "LandblockId"),
                        ToolKind = U(f, "ToolKind"),
                        Flags = (byte)U(f, "Flags"),
                        TerrainCode = (byte)U(f, "TerrainCode"),
                        ResourceKind = (byte)U(f, "ResourceKind"),
                        Reserved = (byte)U(f, "Reserved"),
                        DepthM = F(f, "DepthM"),
                        GradeBps = U(f, "GradeBps"),
                        ApiGravity = F(f, "ApiGravity"),
                        SulfurBps = U(f, "SulfurBps"),
                        RemainingTonnes = F(f, "RemainingTonnes"),
                    };
                case "Industry_FacilityAction":
                    return new IndustryFacilityAction
                    {
                        FacilityGuid = U(f, "FacilityGuid"),
                        Action = (byte)U(f, "Action"),
                        Reserved0 = (byte)U(f, "Reserved0"),
                        Reserved1 = (ushort)U(f, "Reserved1"),
                        RecipeId = U(f, "RecipeId"),
                        Param = U(f, "Param"),
                    };
                case "Industry_FacilityState":
                    return new IndustryFacilityStateMsg
                    {
                        FacilityGuid = U(f, "FacilityGuid"),
                        Kind = U(f, "Kind"),
                        TownId = U(f, "TownId"),
                        DepositId = UL(f, "DepositId"),
                        OwnerMonarchId = U(f, "OwnerMonarchId"),
                        Status = (byte)U(f, "Status"),
                        OnlineFlags = (byte)U(f, "OnlineFlags"),
                        Reserved = (ushort)U(f, "Reserved"),
                        PowerWatts = F(f, "PowerWatts"),
                        BufferJoules = F(f, "BufferJoules"),
                        ProgressPct = F(f, "ProgressPct"),
                        RecipeId = U(f, "RecipeId"),
                    };
                case "Logistics_ConvoyOrder":
                    return new LogisticsConvoyOrder
                    {
                        ConvoyId = UL(f, "ConvoyId"),
                        Action = (byte)U(f, "Action"),
                        VehicleClass = (byte)U(f, "VehicleClass"),
                        Flags = (ushort)U(f, "Flags"),
                        OriginTownId = U(f, "OriginTownId"),
                        DestTownId = U(f, "DestTownId"),
                        ContainerKind = U(f, "ContainerKind"),
                        CommodityId = U(f, "CommodityId"),
                    };
                case "Logistics_ConvoyState":
                    return new LogisticsConvoyStateMsg
                    {
                        ConvoyId = UL(f, "ConvoyId"),
                        OwnerMonarchId = U(f, "OwnerMonarchId"),
                        VehicleGuid = U(f, "VehicleGuid"),
                        VehicleClass = (byte)U(f, "VehicleClass"),
                        LodState = (byte)U(f, "LodState"),
                        Status = (byte)U(f, "Status"),
                        Reserved = (byte)U(f, "Reserved"),
                        OriginTownId = U(f, "OriginTownId"),
                        DestTownId = U(f, "DestTownId"),
                        OriginLandblock = U(f, "OriginLandblock"),
                        SplineSM = F(f, "SplineSM"),
                        FuelLiters = F(f, "FuelLiters"),
                        Cell = U(f, "Cell"),
                        Position = V3(f, "Position"),
                        Heading = F(f, "Heading"),
                    };
                case "Economy_MonarchOrder":
                    return new EconomyMonarchOrder
                    {
                        OrderId = UL(f, "OrderId"),
                        TownId = U(f, "TownId"),
                        Action = (byte)U(f, "Action"),
                        OrderType = (byte)U(f, "OrderType"),
                        Flags = (ushort)U(f, "Flags"),
                        TargetGuid = U(f, "TargetGuid"),
                        ItemWcid = U(f, "ItemWcid"),
                        Quantity = U(f, "Quantity"),
                        RewardPyreals = UL(f, "RewardPyreals"),
                        ParamF32 = F(f, "ParamF32"),
                    };
                case "Economy_MonarchOrderState":
                    return new EconomyMonarchOrderStateMsg
                    {
                        OrderId = UL(f, "OrderId"),
                        MonarchId = U(f, "MonarchId"),
                        TownId = U(f, "TownId"),
                        OrderType = (byte)U(f, "OrderType"),
                        Status = (byte)U(f, "Status"),
                        Flags = (ushort)U(f, "Flags"),
                        ClaimedByGuid = U(f, "ClaimedByGuid"),
                        ItemWcid = U(f, "ItemWcid"),
                        Quantity = U(f, "Quantity"),
                        RewardPyreals = UL(f, "RewardPyreals"),
                        ValueF32 = F(f, "ValueF32"),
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

        /// <summary>The version-specific fields of an unpacked message equal the fixture's (for an older payload: their defaults).</summary>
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
                    if (f.TryGetProperty("Wheelbase", out var wb))
                    {
                        Assert.AreEqual((float)wb.GetDouble(), p.Wheelbase, 0.001f, $"{name}: Wheelbase");
                        Assert.AreEqual(F(f, "TrackWidth"), p.TrackWidth, 0.001f, $"{name}: TrackWidth");
                        Assert.AreEqual(F(f, "WheelRadius"), p.WheelRadius, 0.001f, $"{name}: WheelRadius");
                        Assert.AreEqual(F(f, "MaxSteerRad"), p.MaxSteerRad, 0.001f, $"{name}: MaxSteerRad");
                        Assert.AreEqual(F(f, "ReverseMax"), p.ReverseMax, 0.001f, $"{name}: ReverseMax");
                        Assert.AreEqual(F(f, "ClimbLimitCos"), p.ClimbLimitCos, 0.001f, $"{name}: ClimbLimitCos");
                        Assert.AreEqual(F(f, "FordDepthMax"), p.FordDepthMax, 0.001f, $"{name}: FordDepthMax");
                        Assert.AreEqual(U(f, "CargoWcid"), p.CargoWcid, $"{name}: CargoWcid");
                    }
                    if (f.TryGetProperty("FifthWheelOffsetY", out var fwy))
                    {
                        Assert.AreEqual((float)fwy.GetDouble(), p.FifthWheelOffsetY, 0.001f, $"{name}: FifthWheelOffsetY");
                        Assert.AreEqual(F(f, "FifthWheelOffsetZ"), p.FifthWheelOffsetZ, 0.001f, $"{name}: FifthWheelOffsetZ");
                        Assert.AreEqual((byte)U(f, "LiveryId"), p.LiveryId, $"{name}: LiveryId");
                        Assert.AreEqual((byte)U(f, "VehicleClass"), p.VehicleClass, $"{name}: VehicleClass");
                        Assert.AreEqual((ushort)U(f, "Reserved4"), p.Reserved4, $"{name}: Reserved4");
                    }
                    break;
                }
                case VehicleStateMsg s:
                    Assert.AreEqual((byte)U(f, "MissileMask"), s.MissileMask, $"{name}: MissileMask");
                    Assert.AreEqual((byte)U(f, "BombMask"), s.BombMask, $"{name}: BombMask");
                    Assert.AreEqual((ushort)U(f, "Reserved2"), s.Reserved2, $"{name}: Reserved2");
                    if (f.TryGetProperty("SteerAngle", out var sa))
                    {
                        Assert.AreEqual((float)sa.GetDouble(), s.SteerAngle, 0.001f, $"{name}: SteerAngle");
                        Assert.AreEqual((byte)U(f, "GroundFlags"), s.GroundFlags, $"{name}: GroundFlags");
                        Assert.AreEqual((byte)U(f, "SurfaceFamily"), s.SurfaceFamily, $"{name}: SurfaceFamily");
                        Assert.AreEqual((short)f.GetProperty("WheelSpinQ16").GetInt32(), s.WheelSpinQ16, $"{name}: WheelSpinQ16");
                    }
                    if (f.TryGetProperty("CargoMask", out var cm))
                    {
                        Assert.AreEqual((byte)cm.GetUInt32(), s.CargoMask, $"{name}: CargoMask");
                        Assert.AreEqual((byte)U(f, "PalletSize0"), s.PalletSize0, $"{name}: PalletSize0");
                        Assert.AreEqual((byte)U(f, "PalletSize1"), s.PalletSize1, $"{name}: PalletSize1");
                        Assert.AreEqual((byte)U(f, "Reserved3"), s.Reserved3, $"{name}: Reserved3");
                        Assert.AreEqual(U(f, "CargoSlot0Wcid"), s.CargoSlot0Wcid, $"{name}: CargoSlot0Wcid");
                        Assert.AreEqual(U(f, "CargoSlot1Wcid"), s.CargoSlot1Wcid, $"{name}: CargoSlot1Wcid");
                    }
                    if (f.TryGetProperty("HitchedTrailerGuid", out var htg))
                    {
                        Assert.AreEqual(htg.GetUInt32(), s.HitchedTrailerGuid, $"{name}: HitchedTrailerGuid");
                        Assert.AreEqual(F(f, "TrailerHeading"), s.TrailerHeading, 0.001f, $"{name}: TrailerHeading");
                        Assert.AreEqual(F(f, "TrailerPitch"), s.TrailerPitch, 0.001f, $"{name}: TrailerPitch");
                        Assert.AreEqual((byte)U(f, "TrailerFlags"), s.TrailerFlags, $"{name}: TrailerFlags");
                        Assert.AreEqual((byte)U(f, "Reserved4"), s.Reserved4, $"{name}: Reserved4");
                        Assert.AreEqual((ushort)U(f, "Reserved5"), s.Reserved5, $"{name}: Reserved5");
                    }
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
                case VehicleCargo c:
                    Assert.AreEqual(U(f, "Vehicle"), c.Vehicle, $"{name}: Vehicle");
                    Assert.AreEqual((byte)U(f, "Action"), c.Action, $"{name}: Action");
                    Assert.AreEqual(U(f, "Target"), c.Target, $"{name}: Target");
                    if (f.TryGetProperty("Slot", out var sl))
                    {
                        Assert.AreEqual((byte)sl.GetUInt32(), c.Slot, $"{name}: Slot");
                        Assert.AreEqual((byte)U(f, "Reserved0"), c.Reserved0, $"{name}: Reserved0");
                        Assert.AreEqual((ushort)U(f, "Reserved1"), c.Reserved1, $"{name}: Reserved1");
                        Assert.AreEqual(U(f, "CargoWcid"), c.CargoWcid, $"{name}: CargoWcid");
                    }
                    break;
                case VehicleRadarContactsMsg rc:
                    Assert.AreEqual(U(f, "RadarGuid"), rc.RadarGuid, $"{name}: RadarGuid");
                    Assert.AreEqual(U(f, "ParentVehicle"), rc.ParentVehicle, $"{name}: ParentVehicle");
                    Assert.AreEqual(F(f, "RadarX"), rc.RadarX, 0.001f, $"{name}: RadarX");
                    Assert.AreEqual(F(f, "RadarY"), rc.RadarY, 0.001f, $"{name}: RadarY");
                    Assert.AreEqual(F(f, "RadarZ"), rc.RadarZ, 0.001f, $"{name}: RadarZ");
                    Assert.AreEqual(F(f, "RangeM"), rc.RangeM, 0.001f, $"{name}: RangeM");
                    Assert.AreEqual(F(f, "CeilingM"), rc.CeilingM, 0.001f, $"{name}: CeilingM");
                    var contacts = f.GetProperty("Contacts").EnumerateArray().ToList();
                    Assert.AreEqual(contacts.Count, rc.Contacts.Count, $"{name}: Contacts.Count");
                    for (var i = 0; i < contacts.Count; i++)
                    {
                        Assert.AreEqual(U(contacts[i], "VehicleGuid"), rc.Contacts[i].VehicleGuid, $"{name}: Contacts[{i}].VehicleGuid");
                        Assert.AreEqual(F(contacts[i], "DxM"), rc.Contacts[i].DxM, 0.001f, $"{name}: Contacts[{i}].DxM");
                        Assert.AreEqual(F(contacts[i], "DyM"), rc.Contacts[i].DyM, 0.001f, $"{name}: Contacts[{i}].DyM");
                        Assert.AreEqual((ushort)U(contacts[i], "AltAglM"), rc.Contacts[i].AltAglM, $"{name}: Contacts[{i}].AltAglM");
                        Assert.AreEqual((byte)U(contacts[i], "HeadingU8"), rc.Contacts[i].HeadingU8, $"{name}: Contacts[{i}].HeadingU8");
                        Assert.AreEqual((byte)U(contacts[i], "Standing"), rc.Contacts[i].Standing, $"{name}: Contacts[{i}].Standing");
                        Assert.AreEqual((byte)U(contacts[i], "SpeedMpsU8"), rc.Contacts[i].SpeedMpsU8, $"{name}: Contacts[{i}].SpeedMpsU8");
                        Assert.AreEqual((byte)U(contacts[i], "Flags"), rc.Contacts[i].Flags, $"{name}: Contacts[{i}].Flags");
                    }
                    break;
                case VehicleDeployableStateMsg ds:
                    Assert.AreEqual(U(f, "DeployableGuid"), ds.DeployableGuid, $"{name}: DeployableGuid");
                    Assert.AreEqual(U(f, "DeployableKind"), ds.DeployableKind, $"{name}: DeployableKind");
                    Assert.AreEqual((byte)U(f, "PalletSize"), ds.PalletSize, $"{name}: PalletSize");
                    Assert.AreEqual((byte)U(f, "OnlineFlags"), ds.OnlineFlags, $"{name}: OnlineFlags");
                    Assert.AreEqual((ushort)U(f, "AmmoRemaining"), ds.AmmoRemaining, $"{name}: AmmoRemaining");
                    Assert.AreEqual(U(f, "OwnerGuid"), ds.OwnerGuid, $"{name}: OwnerGuid");
                    Assert.AreEqual(U(f, "ParentVehicle"), ds.ParentVehicle, $"{name}: ParentVehicle");
                    Assert.AreEqual(U(f, "Cell"), ds.Cell, $"{name}: Cell");
                    Assert.AreEqual(V3(f, "Position"), ds.Position, $"{name}: Position");
                    Assert.AreEqual(F(f, "Heading"), ds.Heading, 0.001f, $"{name}: Heading");
                    Assert.AreEqual(F(f, "PowerWatts"), ds.PowerWatts, 0.001f, $"{name}: PowerWatts");
                    Assert.AreEqual(F(f, "EnergyStoredJoules"), ds.EnergyStoredJoules, 0.001f, $"{name}: EnergyStoredJoules");
                    Assert.AreEqual(F(f, "EnergyCapacityJoules"), ds.EnergyCapacityJoules, 0.001f, $"{name}: EnergyCapacityJoules");
                    Assert.AreEqual(F(f, "FuelRemaining"), ds.FuelRemaining, 0.001f, $"{name}: FuelRemaining");
                    Assert.AreEqual(F(f, "PitchRad"), ds.PitchRad, 0.001f, $"{name}: PitchRad");
                    Assert.AreEqual(F(f, "YawRad"), ds.YawRad, 0.001f, $"{name}: YawRad");
                    Assert.AreEqual(F(f, "RollRad"), ds.RollRad, 0.001f, $"{name}: RollRad");
                    Assert.AreEqual(F(f, "ElevationM"), ds.ElevationM, 0.001f, $"{name}: ElevationM");
                    break;
                case VehicleDeployableFireMsg df:
                    Assert.AreEqual(U(f, "DeployableGuid"), df.DeployableGuid, $"{name}: DeployableGuid");
                    Assert.AreEqual(U(f, "WeaponKind"), df.WeaponKind, $"{name}: WeaponKind");
                    Assert.AreEqual(U(f, "Step"), df.Step, $"{name}: Step");
                    Assert.AreEqual(U(f, "TargetGuid"), df.TargetGuid, $"{name}: TargetGuid");
                    Assert.AreEqual(U(f, "Cell"), df.Cell, $"{name}: Cell");
                    Assert.AreEqual(V3(f, "Muzzle"), df.Muzzle, $"{name}: Muzzle");
                    Assert.AreEqual(V3(f, "TargetPos"), df.TargetPos, $"{name}: TargetPos");
                    Assert.AreEqual(V3(f, "Velocity"), df.Velocity, $"{name}: Velocity");
                    Assert.AreEqual(F(f, "EnergyJoules"), df.EnergyJoules, 0.001f, $"{name}: EnergyJoules");
                    Assert.AreEqual((ushort)U(f, "BurstCount"), df.BurstCount, $"{name}: BurstCount");
                    Assert.AreEqual((ushort)U(f, "Reserved"), df.Reserved, $"{name}: Reserved");
                    break;
                case VehicleGroundContactsMsg gcm:
                    Assert.AreEqual(U(f, "RadarGuid"), gcm.RadarGuid, $"{name}: RadarGuid");
                    Assert.AreEqual(U(f, "ParentVehicle"), gcm.ParentVehicle, $"{name}: ParentVehicle");
                    Assert.AreEqual(F(f, "RadarX"), gcm.RadarX, 0.001f, $"{name}: RadarX");
                    Assert.AreEqual(F(f, "RadarY"), gcm.RadarY, 0.001f, $"{name}: RadarY");
                    Assert.AreEqual(F(f, "RadarZ"), gcm.RadarZ, 0.001f, $"{name}: RadarZ");
                    Assert.AreEqual(F(f, "RangeM"), gcm.RangeM, 0.001f, $"{name}: RangeM");
                    Assert.AreEqual(F(f, "SweepAngleRad"), gcm.SweepAngleRad, 0.001f, $"{name}: SweepAngleRad");
                    var gcontacts = f.GetProperty("Contacts").EnumerateArray().ToList();
                    Assert.AreEqual(gcontacts.Count, gcm.Contacts.Count, $"{name}: Contacts.Count");
                    for (var i = 0; i < gcontacts.Count; i++)
                    {
                        Assert.AreEqual(U(gcontacts[i], "TargetGuid"), gcm.Contacts[i].TargetGuid, $"{name}: Contacts[{i}].TargetGuid");
                        Assert.AreEqual(F(gcontacts[i], "DxM"), gcm.Contacts[i].DxM, 0.001f, $"{name}: Contacts[{i}].DxM");
                        Assert.AreEqual(F(gcontacts[i], "DyM"), gcm.Contacts[i].DyM, 0.001f, $"{name}: Contacts[{i}].DyM");
                        Assert.AreEqual(F(gcontacts[i], "DzM"), gcm.Contacts[i].DzM, 0.001f, $"{name}: Contacts[{i}].DzM");
                        Assert.AreEqual((byte)U(gcontacts[i], "Kind"), gcm.Contacts[i].Kind, $"{name}: Contacts[{i}].Kind");
                        Assert.AreEqual((byte)U(gcontacts[i], "Standing"), gcm.Contacts[i].Standing, $"{name}: Contacts[{i}].Standing");
                        Assert.AreEqual((byte)U(gcontacts[i], "HeadingU8"), gcm.Contacts[i].HeadingU8, $"{name}: Contacts[{i}].HeadingU8");
                        Assert.AreEqual((byte)U(gcontacts[i], "SpeedMpsU8"), gcm.Contacts[i].SpeedMpsU8, $"{name}: Contacts[{i}].SpeedMpsU8");
                        Assert.AreEqual((byte)U(gcontacts[i], "Flags"), gcm.Contacts[i].Flags, $"{name}: Contacts[{i}].Flags");
                        Assert.AreEqual((byte)U(gcontacts[i], "Reserved0"), gcm.Contacts[i].Reserved0, $"{name}: Contacts[{i}].Reserved0");
                        Assert.AreEqual((byte)U(gcontacts[i], "Reserved1"), gcm.Contacts[i].Reserved1, $"{name}: Contacts[{i}].Reserved1");
                        Assert.AreEqual((byte)U(gcontacts[i], "Reserved2"), gcm.Contacts[i].Reserved2, $"{name}: Contacts[{i}].Reserved2");
                    }
                    break;
                case VehicleContainerAction ca:
                    Assert.AreEqual(U(f, "Container"), ca.Container, $"{name}: Container");
                    Assert.AreEqual((byte)U(f, "Action"), ca.Action, $"{name}: Action");
                    Assert.AreEqual((byte)U(f, "SlotIndex"), ca.SlotIndex, $"{name}: SlotIndex");
                    Assert.AreEqual((byte)U(f, "SubSlot"), ca.SubSlot, $"{name}: SubSlot");
                    Assert.AreEqual((byte)U(f, "Reserved"), ca.Reserved, $"{name}: Reserved");
                    Assert.AreEqual(U(f, "CargoWcid"), ca.CargoWcid, $"{name}: CargoWcid");
                    break;
                case VehicleContainerStateMsg cs:
                    Assert.AreEqual(U(f, "ContainerGuid"), cs.ContainerGuid, $"{name}: ContainerGuid");
                    Assert.AreEqual(U(f, "ContainerKind"), cs.ContainerKind, $"{name}: ContainerKind");
                    Assert.AreEqual((byte)U(f, "DoorState"), cs.DoorState, $"{name}: DoorState");
                    Assert.AreEqual((byte)U(f, "LiveryId"), cs.LiveryId, $"{name}: LiveryId");
                    Assert.AreEqual((byte)U(f, "MaxFullSlots"), cs.MaxFullSlots, $"{name}: MaxFullSlots");
                    Assert.AreEqual((byte)U(f, "Flags"), cs.Flags, $"{name}: Flags");
                    Assert.AreEqual(U(f, "OwnerGuid"), cs.OwnerGuid, $"{name}: OwnerGuid");
                    Assert.AreEqual(U(f, "Cell"), cs.Cell, $"{name}: Cell");
                    Assert.AreEqual(V3(f, "Position"), cs.Position, $"{name}: Position");
                    Assert.AreEqual(F(f, "Heading"), cs.Heading, 0.001f, $"{name}: Heading");
                    Assert.AreEqual(F(f, "DoorProgress"), cs.DoorProgress, 0.001f, $"{name}: DoorProgress");
                    Assert.AreEqual(U(f, "SerialNumber"), cs.SerialNumber, $"{name}: SerialNumber");
                    if (f.TryGetProperty("Slots", out var cSlots))
                    {
                        var slotArr = cSlots.EnumerateArray().ToList();
                        Assert.AreEqual(slotArr.Count, cs.Slots.Count, $"{name}: Slots.Count");
                        for (int i = 0; i < slotArr.Count; i++)
                        {
                            Assert.AreEqual((byte)U(slotArr[i], "SlotIndex"), cs.Slots[i].SlotIndex, $"{name}: Slots[{i}].SlotIndex");
                            Assert.AreEqual((byte)U(slotArr[i], "PalletSize"), cs.Slots[i].PalletSize, $"{name}: Slots[{i}].PalletSize");
                            Assert.AreEqual((byte)U(slotArr[i], "SubSlot"), cs.Slots[i].SubSlot, $"{name}: Slots[{i}].SubSlot");
                            Assert.AreEqual((byte)U(slotArr[i], "Reserved"), cs.Slots[i].Reserved, $"{name}: Slots[{i}].Reserved");
                            Assert.AreEqual(U(slotArr[i], "CargoWcid"), cs.Slots[i].CargoWcid, $"{name}: Slots[{i}].CargoWcid");
                        }
                    }
                    break;
                case VehicleTrailerAction ta:
                    Assert.AreEqual(U(f, "TrailerGuid"), ta.TrailerGuid, $"{name}: TrailerGuid");
                    Assert.AreEqual(U(f, "VehicleGuid"), ta.VehicleGuid, $"{name}: VehicleGuid");
                    Assert.AreEqual(U(f, "ContainerGuid"), ta.ContainerGuid, $"{name}: ContainerGuid");
                    Assert.AreEqual((byte)U(f, "Action"), ta.Action, $"{name}: Action");
                    Assert.AreEqual((byte)U(f, "Slot"), ta.Slot, $"{name}: Slot");
                    Assert.AreEqual((ushort)U(f, "Flags"), ta.Flags, $"{name}: Flags");
                    break;
                case VehicleTrailerStateMsg ts:
                    Assert.AreEqual(U(f, "TrailerGuid"), ts.TrailerGuid, $"{name}: TrailerGuid");
                    Assert.AreEqual(U(f, "Kind"), ts.Kind, $"{name}: Kind");
                    Assert.AreEqual(U(f, "Cell"), ts.Cell, $"{name}: Cell");
                    Assert.AreEqual(V3(f, "Position"), ts.Position, $"{name}: Position");
                    Assert.AreEqual(F(f, "Heading"), ts.Heading, 0.001f, $"{name}: Heading");
                    Assert.AreEqual(F(f, "Pitch"), ts.Pitch, 0.001f, $"{name}: Pitch");
                    Assert.AreEqual(F(f, "Bank"), ts.Bank, 0.001f, $"{name}: Bank");
                    Assert.AreEqual(U(f, "CoupledTractorGuid"), ts.CoupledTractorGuid, $"{name}: CoupledTractorGuid");
                    Assert.AreEqual(U(f, "MountedContainerGuid"), ts.MountedContainerGuid, $"{name}: MountedContainerGuid");
                    Assert.AreEqual((byte)U(f, "ContainerSlot"), ts.ContainerSlot, $"{name}: ContainerSlot");
                    Assert.AreEqual((byte)U(f, "TrailerFlags"), ts.TrailerFlags, $"{name}: TrailerFlags");
                    Assert.AreEqual((ushort)U(f, "Reserved"), ts.Reserved, $"{name}: Reserved");
                    Assert.AreEqual(U(f, "OwnerGuid"), ts.OwnerGuid, $"{name}: OwnerGuid");
                    if (f.TryGetProperty("SideliftPhase", out var slp))
                    {
                        Assert.AreEqual((byte)slp.GetUInt32(), ts.SideliftPhase, $"{name}: SideliftPhase");
                        Assert.AreEqual((sbyte)f.GetProperty("SideliftSide").GetInt32(), ts.SideliftSide, $"{name}: SideliftSide");
                        Assert.AreEqual((byte)U(f, "SideliftFlags"), ts.SideliftFlags, $"{name}: SideliftFlags");
                        Assert.AreEqual((byte)U(f, "Reserved7"), ts.Reserved7, $"{name}: Reserved7");
                        Assert.AreEqual(F(f, "SideliftProgress"), ts.SideliftProgress, 0.001f, $"{name}: SideliftProgress");
                        Assert.AreEqual(F(f, "OutriggerProgress"), ts.OutriggerProgress, 0.001f, $"{name}: OutriggerProgress");
                        Assert.AreEqual(F(f, "CraneSpanY"), ts.CraneSpanY, 0.001f, $"{name}: CraneSpanY");
                        Assert.AreEqual(U(f, "StowedPalletJackGuid"), ts.StowedPalletJackGuid, $"{name}: StowedPalletJackGuid");
                        Assert.AreEqual(U(f, "TransferContainerGuid"), ts.TransferContainerGuid, $"{name}: TransferContainerGuid");
                    }
                    break;
                case VehiclePalletJackAction pja:
                    Assert.AreEqual(U(f, "PalletJackGuid"), pja.PalletJackGuid, $"{name}: PalletJackGuid");
                    Assert.AreEqual((byte)U(f, "Action"), pja.Action, $"{name}: Action");
                    Assert.AreEqual((byte)U(f, "SlotIndex"), pja.SlotIndex, $"{name}: SlotIndex");
                    Assert.AreEqual((byte)U(f, "SubSlot"), pja.SubSlot, $"{name}: SubSlot");
                    Assert.AreEqual((byte)U(f, "Flags"), pja.Flags, $"{name}: Flags");
                    Assert.AreEqual(U(f, "TargetGuid"), pja.TargetGuid, $"{name}: TargetGuid");
                    Assert.AreEqual(U(f, "Cell"), pja.Cell, $"{name}: Cell");
                    Assert.AreEqual(V3(f, "Position"), pja.Position, $"{name}: Position");
                    Assert.AreEqual(F(f, "Heading"), pja.Heading, 0.001f, $"{name}: Heading");
                    Assert.AreEqual(F(f, "TillerAngle"), pja.TillerAngle, 0.001f, $"{name}: TillerAngle");
                    break;
                case VehiclePalletJackStateMsg pjs:
                    Assert.AreEqual(U(f, "PalletJackGuid"), pjs.PalletJackGuid, $"{name}: PalletJackGuid");
                    Assert.AreEqual(U(f, "OperatorGuid"), pjs.OperatorGuid, $"{name}: OperatorGuid");
                    Assert.AreEqual(U(f, "StowedOnTrailerGuid"), pjs.StowedOnTrailerGuid, $"{name}: StowedOnTrailerGuid");
                    Assert.AreEqual(U(f, "Cell"), pjs.Cell, $"{name}: Cell");
                    Assert.AreEqual(V3(f, "Position"), pjs.Position, $"{name}: Position");
                    Assert.AreEqual(F(f, "Heading"), pjs.Heading, 0.001f, $"{name}: Heading");
                    Assert.AreEqual(F(f, "TillerAngle"), pjs.TillerAngle, 0.001f, $"{name}: TillerAngle");
                    Assert.AreEqual(F(f, "ForkHeightM"), pjs.ForkHeightM, 0.001f, $"{name}: ForkHeightM");
                    Assert.AreEqual((byte)U(f, "ForkState"), pjs.ForkState, $"{name}: ForkState");
                    Assert.AreEqual((byte)U(f, "CarriedPalletSize"), pjs.CarriedPalletSize, $"{name}: CarriedPalletSize");
                    Assert.AreEqual((byte)U(f, "Flags"), pjs.Flags, $"{name}: Flags");
                    Assert.AreEqual((byte)U(f, "Reserved"), pjs.Reserved, $"{name}: Reserved");
                    Assert.AreEqual(U(f, "CarriedWcid"), pjs.CarriedWcid, $"{name}: CarriedWcid");
                    Assert.AreEqual(U(f, "OwnerGuid"), pjs.OwnerGuid, $"{name}: OwnerGuid");
                    break;
                case EconomyTownStateMsg ts:
                    Assert.AreEqual(U(f, "TownId"), ts.TownId, $"{name}: TownId");
                    Assert.AreEqual((byte)U(f, "ControlState"), ts.ControlState, $"{name}: ControlState");
                    Assert.AreEqual(U(f, "OwnerMonarchId"), ts.OwnerMonarchId, $"{name}: OwnerMonarchId");
                    Assert.AreEqual(U(f, "AttackerMonarchId"), ts.AttackerMonarchId, $"{name}: AttackerMonarchId");
                    Assert.AreEqual((byte)U(f, "Flags"), ts.Flags, $"{name}: Flags");
                    Assert.AreEqual((ushort)U(f, "Reserved"), ts.Reserved, $"{name}: Reserved");
                    Assert.AreEqual(U(f, "AnchorLandblock"), ts.AnchorLandblock, $"{name}: AnchorLandblock");
                    Assert.AreEqual(U(f, "HoldElapsedSec"), ts.HoldElapsedSec, $"{name}: HoldElapsedSec");
                    Assert.AreEqual(U(f, "SupplyMeterSec"), ts.SupplyMeterSec, $"{name}: SupplyMeterSec");
                    Assert.AreEqual(U(f, "StarvingSec"), ts.StarvingSec, $"{name}: StarvingSec");
                    Assert.AreEqual(UL(f, "TreasuryPyreals"), ts.TreasuryPyreals, $"{name}: TreasuryPyreals");
                    Assert.AreEqual(UL(f, "EscrowPyreals"), ts.EscrowPyreals, $"{name}: EscrowPyreals");
                    Assert.AreEqual(F(f, "TariffBuyMul"), ts.TariffBuyMul, 0.001f, $"{name}: TariffBuyMul");
                    Assert.AreEqual(F(f, "TariffSellMul"), ts.TariffSellMul, 0.001f, $"{name}: TariffSellMul");
                    break;
                case EconomySiegeAction esa:
                    Assert.AreEqual(U(f, "TownId"), esa.TownId, $"{name}: TownId");
                    Assert.AreEqual(U(f, "BeaconGuid"), esa.BeaconGuid, $"{name}: BeaconGuid");
                    Assert.AreEqual((byte)U(f, "Action"), esa.Action, $"{name}: Action");
                    Assert.AreEqual((byte)U(f, "Flags"), esa.Flags, $"{name}: Flags");
                    Assert.AreEqual((ushort)U(f, "Reserved"), esa.Reserved, $"{name}: Reserved");
                    Assert.AreEqual(U(f, "SupplyPoints"), esa.SupplyPoints, $"{name}: SupplyPoints");
                    Assert.AreEqual(U(f, "OriginLandblock"), esa.OriginLandblock, $"{name}: OriginLandblock");
                    break;
                case EconomySiegeEventMsg se:
                    Assert.AreEqual(U(f, "TownId"), se.TownId, $"{name}: TownId");
                    Assert.AreEqual((byte)U(f, "Kind"), se.Kind, $"{name}: Kind");
                    Assert.AreEqual((byte)U(f, "ControlState"), se.ControlState, $"{name}: ControlState");
                    Assert.AreEqual((ushort)U(f, "Reserved"), se.Reserved, $"{name}: Reserved");
                    Assert.AreEqual(U(f, "OwnerMonarchId"), se.OwnerMonarchId, $"{name}: OwnerMonarchId");
                    Assert.AreEqual(U(f, "AttackerMonarchId"), se.AttackerMonarchId, $"{name}: AttackerMonarchId");
                    Assert.AreEqual(U(f, "HoldElapsedSec"), se.HoldElapsedSec, $"{name}: HoldElapsedSec");
                    Assert.AreEqual(U(f, "SupplyMeterSec"), se.SupplyMeterSec, $"{name}: SupplyMeterSec");
                    Assert.AreEqual(U(f, "StarvingSec"), se.StarvingSec, $"{name}: StarvingSec");
                    Assert.AreEqual(UL(f, "TreasurySpoils"), se.TreasurySpoils, $"{name}: TreasurySpoils");
                    break;
                case IndustryProspecting ip:
                    Assert.AreEqual(U(f, "ToolGuid"), ip.ToolGuid, $"{name}: ToolGuid");
                    Assert.AreEqual(U(f, "ToolKind"), ip.ToolKind, $"{name}: ToolKind");
                    Assert.AreEqual((byte)U(f, "Mode"), ip.Mode, $"{name}: Mode");
                    Assert.AreEqual((byte)U(f, "Reserved0"), ip.Reserved0, $"{name}: Reserved0");
                    Assert.AreEqual((ushort)U(f, "Reserved1"), ip.Reserved1, $"{name}: Reserved1");
                    Assert.AreEqual(U(f, "Cell"), ip.Cell, $"{name}: Cell");
                    Assert.AreEqual(V3(f, "Position"), ip.Position, $"{name}: Position");
                    break;
                case IndustrySurveyResultMsg sr:
                    Assert.AreEqual(UL(f, "DepositId"), sr.DepositId, $"{name}: DepositId");
                    Assert.AreEqual(U(f, "LandblockId"), sr.LandblockId, $"{name}: LandblockId");
                    Assert.AreEqual(U(f, "ToolKind"), sr.ToolKind, $"{name}: ToolKind");
                    Assert.AreEqual((byte)U(f, "Flags"), sr.Flags, $"{name}: Flags");
                    Assert.AreEqual((byte)U(f, "TerrainCode"), sr.TerrainCode, $"{name}: TerrainCode");
                    Assert.AreEqual((byte)U(f, "ResourceKind"), sr.ResourceKind, $"{name}: ResourceKind");
                    Assert.AreEqual((byte)U(f, "Reserved"), sr.Reserved, $"{name}: Reserved");
                    Assert.AreEqual(F(f, "DepthM"), sr.DepthM, 0.001f, $"{name}: DepthM");
                    Assert.AreEqual(U(f, "GradeBps"), sr.GradeBps, $"{name}: GradeBps");
                    Assert.AreEqual(F(f, "ApiGravity"), sr.ApiGravity, 0.001f, $"{name}: ApiGravity");
                    Assert.AreEqual(U(f, "SulfurBps"), sr.SulfurBps, $"{name}: SulfurBps");
                    Assert.AreEqual(F(f, "RemainingTonnes"), sr.RemainingTonnes, 0.001f, $"{name}: RemainingTonnes");
                    break;
                case IndustryFacilityAction fa:
                    Assert.AreEqual(U(f, "FacilityGuid"), fa.FacilityGuid, $"{name}: FacilityGuid");
                    Assert.AreEqual((byte)U(f, "Action"), fa.Action, $"{name}: Action");
                    Assert.AreEqual((byte)U(f, "Reserved0"), fa.Reserved0, $"{name}: Reserved0");
                    Assert.AreEqual((ushort)U(f, "Reserved1"), fa.Reserved1, $"{name}: Reserved1");
                    Assert.AreEqual(U(f, "RecipeId"), fa.RecipeId, $"{name}: RecipeId");
                    Assert.AreEqual(U(f, "Param"), fa.Param, $"{name}: Param");
                    break;
                case IndustryFacilityStateMsg fs:
                    Assert.AreEqual(U(f, "FacilityGuid"), fs.FacilityGuid, $"{name}: FacilityGuid");
                    Assert.AreEqual(U(f, "Kind"), fs.Kind, $"{name}: Kind");
                    Assert.AreEqual(U(f, "TownId"), fs.TownId, $"{name}: TownId");
                    Assert.AreEqual(UL(f, "DepositId"), fs.DepositId, $"{name}: DepositId");
                    Assert.AreEqual(U(f, "OwnerMonarchId"), fs.OwnerMonarchId, $"{name}: OwnerMonarchId");
                    Assert.AreEqual((byte)U(f, "Status"), fs.Status, $"{name}: Status");
                    Assert.AreEqual((byte)U(f, "OnlineFlags"), fs.OnlineFlags, $"{name}: OnlineFlags");
                    Assert.AreEqual((ushort)U(f, "Reserved"), fs.Reserved, $"{name}: Reserved");
                    Assert.AreEqual(F(f, "PowerWatts"), fs.PowerWatts, 0.001f, $"{name}: PowerWatts");
                    Assert.AreEqual(F(f, "BufferJoules"), fs.BufferJoules, 0.001f, $"{name}: BufferJoules");
                    Assert.AreEqual(F(f, "ProgressPct"), fs.ProgressPct, 0.001f, $"{name}: ProgressPct");
                    Assert.AreEqual(U(f, "RecipeId"), fs.RecipeId, $"{name}: RecipeId");
                    break;
                case LogisticsConvoyOrder co:
                    Assert.AreEqual(UL(f, "ConvoyId"), co.ConvoyId, $"{name}: ConvoyId");
                    Assert.AreEqual((byte)U(f, "Action"), co.Action, $"{name}: Action");
                    Assert.AreEqual((byte)U(f, "VehicleClass"), co.VehicleClass, $"{name}: VehicleClass");
                    Assert.AreEqual((ushort)U(f, "Flags"), co.Flags, $"{name}: Flags");
                    Assert.AreEqual(U(f, "OriginTownId"), co.OriginTownId, $"{name}: OriginTownId");
                    Assert.AreEqual(U(f, "DestTownId"), co.DestTownId, $"{name}: DestTownId");
                    Assert.AreEqual(U(f, "ContainerKind"), co.ContainerKind, $"{name}: ContainerKind");
                    Assert.AreEqual(U(f, "CommodityId"), co.CommodityId, $"{name}: CommodityId");
                    break;
                case LogisticsConvoyStateMsg cs:
                    Assert.AreEqual(UL(f, "ConvoyId"), cs.ConvoyId, $"{name}: ConvoyId");
                    Assert.AreEqual(U(f, "OwnerMonarchId"), cs.OwnerMonarchId, $"{name}: OwnerMonarchId");
                    Assert.AreEqual(U(f, "VehicleGuid"), cs.VehicleGuid, $"{name}: VehicleGuid");
                    Assert.AreEqual((byte)U(f, "VehicleClass"), cs.VehicleClass, $"{name}: VehicleClass");
                    Assert.AreEqual((byte)U(f, "LodState"), cs.LodState, $"{name}: LodState");
                    Assert.AreEqual((byte)U(f, "Status"), cs.Status, $"{name}: Status");
                    Assert.AreEqual((byte)U(f, "Reserved"), cs.Reserved, $"{name}: Reserved");
                    Assert.AreEqual(U(f, "OriginTownId"), cs.OriginTownId, $"{name}: OriginTownId");
                    Assert.AreEqual(U(f, "DestTownId"), cs.DestTownId, $"{name}: DestTownId");
                    Assert.AreEqual(U(f, "OriginLandblock"), cs.OriginLandblock, $"{name}: OriginLandblock");
                    Assert.AreEqual(F(f, "SplineSM"), cs.SplineSM, 0.001f, $"{name}: SplineSM");
                    Assert.AreEqual(F(f, "FuelLiters"), cs.FuelLiters, 0.001f, $"{name}: FuelLiters");
                    Assert.AreEqual(U(f, "Cell"), cs.Cell, $"{name}: Cell");
                    Assert.AreEqual(V3(f, "Position"), cs.Position, $"{name}: Position");
                    Assert.AreEqual(F(f, "Heading"), cs.Heading, 0.001f, $"{name}: Heading");
                    break;
                case EconomyMonarchOrder mo:
                    Assert.AreEqual(UL(f, "OrderId"), mo.OrderId, $"{name}: OrderId");
                    Assert.AreEqual(U(f, "TownId"), mo.TownId, $"{name}: TownId");
                    Assert.AreEqual((byte)U(f, "Action"), mo.Action, $"{name}: Action");
                    Assert.AreEqual((byte)U(f, "OrderType"), mo.OrderType, $"{name}: OrderType");
                    Assert.AreEqual((ushort)U(f, "Flags"), mo.Flags, $"{name}: Flags");
                    Assert.AreEqual(U(f, "TargetGuid"), mo.TargetGuid, $"{name}: TargetGuid");
                    Assert.AreEqual(U(f, "ItemWcid"), mo.ItemWcid, $"{name}: ItemWcid");
                    Assert.AreEqual(U(f, "Quantity"), mo.Quantity, $"{name}: Quantity");
                    Assert.AreEqual(UL(f, "RewardPyreals"), mo.RewardPyreals, $"{name}: RewardPyreals");
                    Assert.AreEqual(F(f, "ParamF32"), mo.ParamF32, 0.001f, $"{name}: ParamF32");
                    break;
                case EconomyMonarchOrderStateMsg mos:
                    Assert.AreEqual(UL(f, "OrderId"), mos.OrderId, $"{name}: OrderId");
                    Assert.AreEqual(U(f, "MonarchId"), mos.MonarchId, $"{name}: MonarchId");
                    Assert.AreEqual(U(f, "TownId"), mos.TownId, $"{name}: TownId");
                    Assert.AreEqual((byte)U(f, "OrderType"), mos.OrderType, $"{name}: OrderType");
                    Assert.AreEqual((byte)U(f, "Status"), mos.Status, $"{name}: Status");
                    Assert.AreEqual((ushort)U(f, "Flags"), mos.Flags, $"{name}: Flags");
                    Assert.AreEqual(U(f, "ClaimedByGuid"), mos.ClaimedByGuid, $"{name}: ClaimedByGuid");
                    Assert.AreEqual(U(f, "ItemWcid"), mos.ItemWcid, $"{name}: ItemWcid");
                    Assert.AreEqual(U(f, "Quantity"), mos.Quantity, $"{name}: Quantity");
                    Assert.AreEqual(UL(f, "RewardPyreals"), mos.RewardPyreals, $"{name}: RewardPyreals");
                    Assert.AreEqual(F(f, "ValueF32"), mos.ValueF32, 0.001f, $"{name}: ValueF32");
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
            Assert.IsTrue(checkedCount >= 30, $"only {checkedCount} fixtures checked");
            Assert.IsTrue(legacy >= 7, $"v1-v3 Profile / State / Fire / Event / a C2S action still parse ({legacy})");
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
            var extCountAt = profile.Length - 32 - 12 - (4 + VehicleWeaponExt.WireSize * exts);
            var roleCountAt = extCountAt - (4 + 4 * roles);
            foreach (var at in new[] { roleCountAt, extCountAt })
            {
                var evil = (byte[])profile.Clone();
                BitConverter.GetBytes(uint.MaxValue).CopyTo(evil, at);
                Assert.IsNull(Read("S2C", VehicleWire.OpProfile, evil), $"hostile count at {at}");
            }
        }

        [TestMethod]
        public void Hbv1V1AndV2PayloadsDefaultTheV3Fields()
        {
            var p1 = (VehicleProfileMsg)Read("S2C", VehicleWire.OpProfile, Hex(Fixture("vehicle_profile_hellcat_v1").GetProperty("hex").GetString()));
            Assert.AreEqual(0f, p1.Wheelbase);
            Assert.AreEqual(0u, p1.CargoWcid);

            var p2 = (VehicleProfileMsg)Read("S2C", VehicleWire.OpProfile, Hex(Fixture("vehicle_profile_hellcat_v2").GetProperty("hex").GetString()));
            Assert.AreEqual(0f, p2.Wheelbase);
            Assert.AreEqual(0u, p2.CargoWcid);

            var s1 = (VehicleStateMsg)Read("S2C", VehicleWire.OpState, Hex(Fixture("vehicle_state_pilot_v1").GetProperty("hex").GetString()));
            Assert.AreEqual(0f, s1.SteerAngle);
            Assert.AreEqual((byte)0, s1.GroundFlags);

            var s2 = (VehicleStateMsg)Read("S2C", VehicleWire.OpState, Hex(Fixture("vehicle_state_pilot_v2").GetProperty("hex").GetString()));
            Assert.AreEqual(0f, s2.SteerAngle);
            Assert.AreEqual((byte)0, s2.GroundFlags);
        }

        [TestMethod]
        public void Hbv1V3FieldsAndEnums()
        {
            var p = (VehicleProfileMsg)Read("S2C", VehicleWire.OpProfile, Hex(Fixture("vehicle_profile_jeep").GetProperty("hex").GetString()));
            Assert.AreEqual(VehicleLocomotion.Ground, p.Locomotion);
            Assert.AreEqual(2.04f, p.Wheelbase, 0.001f);
            Assert.AreEqual(1.48f, p.TrackWidth, 0.001f);
            Assert.AreEqual(0.38f, p.WheelRadius, 0.001f);
            Assert.AreEqual(4_000_002u, p.CargoWcid);
            Assert.AreEqual(VehiclePartRole.WheelFL, p.PartRoles[0]);
            Assert.AreEqual(VehiclePartRole.WheelFR, p.PartRoles[1]);
            Assert.AreEqual(VehiclePartRole.WheelRL, p.PartRoles[2]);
            Assert.AreEqual(VehiclePartRole.WheelRR, p.PartRoles[3]);

            var s = (VehicleStateMsg)Read("S2C", VehicleWire.OpState, Hex(Fixture("vehicle_state_driving").GetProperty("hex").GetString()));
            Assert.AreEqual((byte)VehicleMode.Driving, s.Mode);
            Assert.AreEqual(0.15f, s.SteerAngle, 0.001f);
            Assert.AreEqual(0x05, s.GroundFlags);
            Assert.AreEqual((byte)2, s.SurfaceFamily);

            var rc = (VehicleRadarContactsMsg)Read("S2C", VehicleWire.OpRadarContacts, Hex(Fixture("vehicle_radar_contacts").GetProperty("hex").GetString()));
            Assert.AreEqual(1342177300u, rc.RadarGuid);
            Assert.AreEqual(2147486210u, rc.ParentVehicle);
            Assert.AreEqual(2, rc.Contacts.Count);
            Assert.AreEqual(2147486209u, rc.Contacts[0].VehicleGuid);
            Assert.AreEqual((byte)IffStanding.Friendly, rc.Contacts[0].Standing);
            Assert.AreEqual(2147486215u, rc.Contacts[1].VehicleGuid);
            Assert.AreEqual((byte)IffStanding.Hostile, rc.Contacts[1].Standing);

            var cargo = (VehicleCargo)Read("C2S", VehicleWire.OpCargo, Hex(Fixture("vehicle_cargo_deploy").GetProperty("hex").GetString()));
            Assert.AreEqual(2147486210u, cargo.Vehicle);
            Assert.AreEqual((byte)1, cargo.Action);
            Assert.AreEqual(0u, cargo.Target);
        }

        [TestMethod]
        public void Hbv1TruncatedV3TailAndHostileV3CountsRejected()
        {
            foreach (var (name, op) in new[] {
                ("vehicle_state_driving", VehicleWire.OpState),
                ("vehicle_profile_jeep", VehicleWire.OpProfile),
                ("vehicle_radar_contacts", VehicleWire.OpRadarContacts) })
            {
                var bytes = Hex(Fixture(name).GetProperty("hex").GetString());
                foreach (var cut in new[] { bytes.Length - 1, bytes.Length - 4 })
                    Assert.IsNull(Read("S2C", op, bytes.Take(cut).ToArray()), $"{name} cut {cut}");
            }

            var fx = Fixture("vehicle_radar_contacts");
            var radar = Hex(fx.GetProperty("hex").GetString());
            var contactCountAt = 8 + 4 + 4 + 4 + 4 + 4 + 4 + 4; // Header(8) + RadarGuid(4) + ParentVehicle(4) + RadarX(4) + RadarY(4) + RadarZ(4) + RangeM(4) + CeilingM(4) = 36
            var evil = (byte[])radar.Clone();
            BitConverter.GetBytes(uint.MaxValue).CopyTo(evil, contactCountAt);
            Assert.IsNull(Read("S2C", VehicleWire.OpRadarContacts, evil), "hostile contact count");
        }

        [TestMethod]
        public void Hbv1V4FieldsAndEnums()
        {
            var ds = (VehicleDeployableStateMsg)Read("S2C", VehicleWire.OpDeployableState, Hex(Fixture("vehicle_deployable_state").GetProperty("hex").GetString()));
            Assert.AreEqual(1342177300u, ds.DeployableGuid);
            Assert.AreEqual((uint)DeployableKind.FluxPod, ds.DeployableKind);
            Assert.AreEqual((byte)PalletSize.Full, ds.PalletSize);
            Assert.AreEqual((byte)7, ds.OnlineFlags);
            Assert.AreEqual((ushort)0, ds.AmmoRemaining);
            Assert.AreEqual(1342177281u, ds.OwnerGuid);
            Assert.AreEqual(0u, ds.ParentVehicle);
            Assert.AreEqual(2847146009u, ds.Cell);
            Assert.AreEqual(100.0f, ds.Position.X, 0.001f);
            Assert.AreEqual(50.0f, ds.Position.Y, 0.001f);
            Assert.AreEqual(12.0f, ds.Position.Z, 0.001f);
            Assert.AreEqual(1.570796f, ds.Heading, 0.001f);
            Assert.AreEqual(45000.0f, ds.PowerWatts, 0.001f);
            Assert.AreEqual(300000.0f, ds.EnergyStoredJoules, 0.001f);
            Assert.AreEqual(600000.0f, ds.EnergyCapacityJoules, 0.001f);
            Assert.AreEqual(120.0f, ds.FuelRemaining, 0.001f);
            Assert.AreEqual(0.0f, ds.PitchRad, 0.001f);
            Assert.AreEqual(0.0f, ds.YawRad, 0.001f);
            Assert.AreEqual(0.0f, ds.RollRad, 0.001f);
            Assert.AreEqual(0.0f, ds.ElevationM, 0.001f);

            var df = (VehicleDeployableFireMsg)Read("S2C", VehicleWire.OpDeployableFire, Hex(Fixture("vehicle_deployable_fire").GetProperty("hex").GetString()));
            Assert.AreEqual(1342177301u, df.DeployableGuid);
            Assert.AreEqual((uint)DeployableWeaponKind.Laser, df.WeaponKind);
            Assert.AreEqual(123456u, df.Step);
            Assert.AreEqual(2147486209u, df.TargetGuid);
            Assert.AreEqual(2847146009u, df.Cell);
            Assert.AreEqual(100.5f, df.Muzzle.X, 0.001f);
            Assert.AreEqual(50.25f, df.Muzzle.Y, 0.001f);
            Assert.AreEqual(13.5f, df.Muzzle.Z, 0.001f);
            Assert.AreEqual(250.0f, df.TargetPos.X, 0.001f);
            Assert.AreEqual(120.0f, df.TargetPos.Y, 0.001f);
            Assert.AreEqual(45.0f, df.TargetPos.Z, 0.001f);
            Assert.AreEqual(0.0f, df.Velocity.X, 0.001f);
            Assert.AreEqual(0.0f, df.Velocity.Y, 0.001f);
            Assert.AreEqual(0.0f, df.Velocity.Z, 0.001f);
            Assert.AreEqual(120000.0f, df.EnergyJoules, 0.001f);
            Assert.AreEqual((ushort)1, df.BurstCount);
            Assert.AreEqual((ushort)0, df.Reserved);

            var gc = (VehicleGroundContactsMsg)Read("S2C", VehicleWire.OpGroundContacts, Hex(Fixture("vehicle_ground_contacts").GetProperty("hex").GetString()));
            Assert.AreEqual(1342177302u, gc.RadarGuid);
            Assert.AreEqual(2147486210u, gc.ParentVehicle);
            Assert.AreEqual(100.0f, gc.RadarX, 0.001f);
            Assert.AreEqual(50.0f, gc.RadarY, 0.001f);
            Assert.AreEqual(12.0f, gc.RadarZ, 0.001f);
            Assert.AreEqual(600.0f, gc.RangeM, 0.001f);
            Assert.AreEqual(3.14159f, gc.SweepAngleRad, 0.001f);
            Assert.AreEqual(2, gc.Contacts.Count);

            Assert.AreEqual(1342177281u, gc.Contacts[0].TargetGuid);
            Assert.AreEqual(150.5f, gc.Contacts[0].DxM, 0.001f);
            Assert.AreEqual(-75.25f, gc.Contacts[0].DyM, 0.001f);
            Assert.AreEqual(2.0f, gc.Contacts[0].DzM, 0.001f);
            Assert.AreEqual((byte)GroundContactKind.Player, gc.Contacts[0].Kind);
            Assert.AreEqual((byte)IffStanding.Friendly, gc.Contacts[0].Standing);
            Assert.AreEqual((byte)64, gc.Contacts[0].HeadingU8);
            Assert.AreEqual((byte)5, gc.Contacts[0].SpeedMpsU8);
            Assert.AreEqual((byte)1, gc.Contacts[0].Flags);
            Assert.AreEqual((byte)0, gc.Contacts[0].Reserved0);
            Assert.AreEqual((byte)0, gc.Contacts[0].Reserved1);
            Assert.AreEqual((byte)0, gc.Contacts[0].Reserved2);

            Assert.AreEqual(2147486209u, gc.Contacts[1].TargetGuid);
            Assert.AreEqual(-300.0f, gc.Contacts[1].DxM, 0.001f);
            Assert.AreEqual(420.75f, gc.Contacts[1].DyM, 0.001f);
            Assert.AreEqual(0.0f, gc.Contacts[1].DzM, 0.001f);
            Assert.AreEqual((byte)GroundContactKind.Vehicle, gc.Contacts[1].Kind);
            Assert.AreEqual((byte)IffStanding.Hostile, gc.Contacts[1].Standing);
            Assert.AreEqual((byte)128, gc.Contacts[1].HeadingU8);
            Assert.AreEqual((byte)20, gc.Contacts[1].SpeedMpsU8);
            Assert.AreEqual((byte)0, gc.Contacts[1].Flags);
            Assert.AreEqual((byte)0, gc.Contacts[1].Reserved0);
            Assert.AreEqual((byte)0, gc.Contacts[1].Reserved1);
            Assert.AreEqual((byte)0, gc.Contacts[1].Reserved2);

            // Test v4 State fields
            var s = (VehicleStateMsg)Read("S2C", VehicleWire.OpState, Hex(Fixture("vehicle_state_pilot").GetProperty("hex").GetString()));
            Assert.AreEqual((byte)0, s.CargoMask);
            Assert.AreEqual((byte)PalletSize.None, s.PalletSize0);
            Assert.AreEqual((byte)PalletSize.None, s.PalletSize1);
            Assert.AreEqual((byte)0, s.Reserved3);
            Assert.AreEqual(0u, s.CargoSlot0Wcid);
            Assert.AreEqual(0u, s.CargoSlot1Wcid);

            var sd = (VehicleStateMsg)Read("S2C", VehicleWire.OpState, Hex(Fixture("vehicle_state_driving").GetProperty("hex").GetString()));
            Assert.AreEqual((byte)4, sd.CargoMask);
            Assert.AreEqual((byte)PalletSize.Full, sd.PalletSize0);
            Assert.AreEqual((byte)PalletSize.None, sd.PalletSize1);
            Assert.AreEqual(4000010u, sd.CargoSlot0Wcid);
            Assert.AreEqual(0u, sd.CargoSlot1Wcid);

            // Test v4 Cargo fields
            var c = (VehicleCargo)Read("C2S", VehicleWire.OpCargo, Hex(Fixture("vehicle_cargo_deploy").GetProperty("hex").GetString()));
            Assert.AreEqual((byte)0, c.Slot);
            Assert.AreEqual((byte)0, c.Reserved0);
            Assert.AreEqual((ushort)0, c.Reserved1);
            Assert.AreEqual(4000002u, c.CargoWcid);

            var c1 = (VehicleCargo)Read("C2S", VehicleWire.OpCargo, Hex(Fixture("vehicle_cargo_deploy_slot1").GetProperty("hex").GetString()));
            Assert.AreEqual((byte)1, c1.Slot);
            Assert.AreEqual((byte)0, c1.Reserved0);
            Assert.AreEqual((ushort)0, c1.Reserved1);
            Assert.AreEqual(4000015u, c1.CargoWcid);

            // Test legacy v3 defaults
            var s3 = (VehicleStateMsg)Read("S2C", VehicleWire.OpState, Hex(Fixture("vehicle_state_pilot_v3").GetProperty("hex").GetString()));
            Assert.AreEqual((byte)0, s3.CargoMask);
            Assert.AreEqual((byte)PalletSize.None, s3.PalletSize0);
            Assert.AreEqual((byte)PalletSize.None, s3.PalletSize1);
            Assert.AreEqual(0u, s3.CargoSlot0Wcid);
            Assert.AreEqual(0u, s3.CargoSlot1Wcid);

            var c3 = (VehicleCargo)Read("C2S", VehicleWire.OpCargo, Hex(Fixture("vehicle_cargo_deploy_v3").GetProperty("hex").GetString()));
            Assert.AreEqual((byte)0, c3.Slot);
            Assert.AreEqual(0u, c3.CargoWcid);
        }

        [TestMethod]
        public void Hbv1TruncatedV4TailAndHostileV4CountsRejected()
        {
            foreach (var (name, op) in new[] {
                ("vehicle_deployable_state", VehicleWire.OpDeployableState),
                ("vehicle_deployable_fire", VehicleWire.OpDeployableFire),
                ("vehicle_ground_contacts", VehicleWire.OpGroundContacts),
                ("vehicle_state_pilot", VehicleWire.OpState),
                ("vehicle_cargo_deploy", VehicleWire.OpCargo) })
            {
                var bytes = Hex(Fixture(name).GetProperty("hex").GetString());
                foreach (var cut in new[] { bytes.Length - 1, bytes.Length - 4 })
                {
                    var dir = (op == VehicleWire.OpCargo) ? "C2S" : "S2C";
                    Assert.IsNull(Read(dir, op, bytes.Take(cut).ToArray()), $"{name} cut {cut}");
                }
            }

            var fx = Fixture("vehicle_ground_contacts");
            var gcBytes = Hex(fx.GetProperty("hex").GetString());
            var contactCountAt = 8 + 4 + 4 + 4 + 4 + 4 + 4 + 4; // Header(8) + RadarGuid(4) + ParentVehicle(4) + RadarX(4) + RadarY(4) + RadarZ(4) + RangeM(4) + SweepAngleRad(4) = 36
            var evil = (byte[])gcBytes.Clone();
            BitConverter.GetBytes(uint.MaxValue).CopyTo(evil, contactCountAt);
            Assert.IsNull(Read("S2C", VehicleWire.OpGroundContacts, evil), "hostile ground contact count");
        }

        [TestMethod]
        public void Hbv1V5FieldsAndEnums()
        {
            Assert.IsTrue(VehicleWire.Version >= VehicleWire.V5);
            Assert.AreEqual((ushort)5, VehicleWire.V5);

            Assert.AreEqual(10u, (uint)DeployableKind.IsoContainer20);
            Assert.AreEqual(11u, (uint)DeployableKind.IsoContainer40);
            Assert.AreEqual(12u, (uint)DeployableKind.IsoContainer40HC);

            var actionFx = Fixture("vehicle_container_action");
            var actionHex = actionFx.GetProperty("hex").GetString();
            var action = (VehicleContainerAction)Read("C2S", VehicleWire.OpContainerAction, Hex(actionHex));
            Assert.IsNotNull(action);
            Assert.AreEqual(1342177400u, action.Container);
            Assert.AreEqual((byte)3, action.Action);
            Assert.AreEqual((byte)2, action.SlotIndex);
            Assert.AreEqual((byte)1, action.SubSlot);
            Assert.AreEqual((byte)0, action.Reserved);
            Assert.AreEqual(4000010u, action.CargoWcid);

            var stateFx = Fixture("vehicle_container_state");
            var stateHex = stateFx.GetProperty("hex").GetString();
            var state = (VehicleContainerStateMsg)Read("S2C", VehicleWire.OpContainerState, Hex(stateHex));
            Assert.IsNotNull(state);
            Assert.AreEqual(1342177400u, state.ContainerGuid);
            Assert.AreEqual(10u, state.ContainerKind);
            Assert.AreEqual((byte)2, state.DoorState);
            Assert.AreEqual((byte)1, state.LiveryId);
            Assert.AreEqual((byte)10, state.MaxFullSlots);
            Assert.AreEqual((byte)1, state.Flags);
            Assert.AreEqual(1342177281u, state.OwnerGuid);
            Assert.AreEqual(2847146009u, state.Cell);
            Assert.AreEqual(new Vector3(105.0f, 55.0f, 12.0f), state.Position);
            Assert.AreEqual(1.570796f, state.Heading, 0.001f);
            Assert.AreEqual(1.0f, state.DoorProgress, 0.001f);
            Assert.AreEqual(123456u, state.SerialNumber);
            Assert.AreEqual(1, state.Slots.Count);
            Assert.AreEqual((byte)0, state.Slots[0].SlotIndex);
            Assert.AreEqual((byte)2, state.Slots[0].PalletSize);
            Assert.AreEqual((byte)0, state.Slots[0].SubSlot);
            Assert.AreEqual((byte)0, state.Slots[0].Reserved);
            Assert.AreEqual(4000010u, state.Slots[0].CargoWcid);
        }

        [TestMethod]
        public void Hbv1TruncatedV5TailAndHostileV5CountsRejected()
        {
            foreach (var (name, op) in new[] {
                ("vehicle_container_action", VehicleWire.OpContainerAction),
                ("vehicle_container_state", VehicleWire.OpContainerState) })
            {
                var bytes = Hex(Fixture(name).GetProperty("hex").GetString());
                foreach (var cut in new[] { bytes.Length - 1, bytes.Length - 4, 12, 8, 4 })
                {
                    var dir = name == "vehicle_container_action" ? "C2S" : "S2C";
                    Assert.IsNull(Read(dir, op, bytes.Take(cut).ToArray()), $"{name} cut {cut}");
                }
            }

            var fx = Fixture("vehicle_container_state");
            var csBytes = Hex(fx.GetProperty("hex").GetString());
            var slotCountAt = 8 + 4 + 4 + 1 + 1 + 1 + 1 + 4 + 4 + 12 + 4 + 4 + 4;
            var evil = (byte[])csBytes.Clone();
            BitConverter.GetBytes(uint.MaxValue).CopyTo(evil, slotCountAt);
            Assert.IsNull(Read("S2C", VehicleWire.OpContainerState, evil), "hostile container slot count");
        }

        [TestMethod]
        public void Hbv1V6FieldsAndEnums()
        {
            Assert.IsTrue(VehicleWire.Version >= VehicleWire.V6, nameof(VehicleWire.Version));
            foreach (var (expected, actual, label) in new (uint, uint, string)[]
            {
                (6u, VehicleWire.V6, nameof(VehicleWire.V6)),
                (0x090Fu, VehicleWire.OpTrailerAction, nameof(VehicleWire.OpTrailerAction)),
                (0x090Fu, VehicleWire.OpTrailerState, nameof(VehicleWire.OpTrailerState)),
                (13u, (uint)DeployableKind.TrailerChassis20, nameof(DeployableKind.TrailerChassis20)),
                (14u, (uint)DeployableKind.TrailerChassis40, nameof(DeployableKind.TrailerChassis40)),
                (19u, (uint)VehicleEventKind.TrailerHitched, nameof(VehicleEventKind.TrailerHitched)),
                (20u, (uint)VehicleEventKind.TrailerUnhitched, nameof(VehicleEventKind.TrailerUnhitched)),
                (21u, (uint)VehicleEventKind.TwistlockToggled, nameof(VehicleEventKind.TwistlockToggled)),
                (1u, (byte)TrailerActionKind.Hitch, nameof(TrailerActionKind.Hitch)),
                (2u, (byte)TrailerActionKind.Unhitch, nameof(TrailerActionKind.Unhitch)),
                (3u, (byte)TrailerActionKind.ToggleTwistlock, nameof(TrailerActionKind.ToggleTwistlock)),
                (4u, (byte)TrailerActionKind.MountContainer, nameof(TrailerActionKind.MountContainer)),
                (5u, (byte)TrailerActionKind.UnmountContainer, nameof(TrailerActionKind.UnmountContainer)),
                (0x01u, TrailerFlags.Coupled, nameof(TrailerFlags.Coupled)),
                (0x02u, TrailerFlags.TwistlocksLocked, nameof(TrailerFlags.TwistlocksLocked)),
                (0x04u, TrailerFlags.GearRetracted, nameof(TrailerFlags.GearRetracted)),
                (0x08u, TrailerFlags.BrakeLights, nameof(TrailerFlags.BrakeLights)),
            })
                Assert.AreEqual(expected, actual, label);

            var semi = (VehicleProfileMsg)Read("S2C", VehicleWire.OpProfile, Hex(Fixture("vehicle_profile_semi").GetProperty("hex").GetString()));
            Assert.IsNotNull(semi);
            Assert.AreEqual("semi-379", semi.ProfileKey);
            Assert.AreEqual("Ironhorse 379", semi.DisplayName);
            Assert.AreEqual(VehicleLocomotion.Ground, semi.Locomotion);
            Assert.AreEqual(0x0200026Bu, semi.StandInSetup);
            Assert.AreEqual(-2.01f, semi.FifthWheelOffsetY, 0.001f);
            Assert.AreEqual(0.96f, semi.FifthWheelOffsetZ, 0.001f);
            Assert.AreEqual((byte)1, semi.LiveryId);
            Assert.AreEqual((byte)3, semi.VehicleClass);
            Assert.AreEqual((ushort)0, semi.Reserved4);

            var coupledBytes = Hex(Fixture("vehicle_state_coupled").GetProperty("hex").GetString());
            Assert.AreEqual(100, coupledBytes.Length);
            var coupled = (VehicleStateMsg)Read("S2C", VehicleWire.OpState, coupledBytes);
            Assert.IsNotNull(coupled);
            Assert.AreEqual(1342177500u, coupled.HitchedTrailerGuid);
            Assert.AreEqual(1.62f, coupled.TrailerHeading, 0.001f);
            Assert.AreEqual(0.015f, coupled.TrailerPitch, 0.001f);
            Assert.AreEqual((byte)7, coupled.TrailerFlags);

            var taBytes = Hex(Fixture("vehicle_trailer_action").GetProperty("hex").GetString());
            Assert.AreEqual(24, taBytes.Length);
            var ta = (VehicleTrailerAction)Read("C2S", VehicleWire.OpTrailerAction, taBytes);
            Assert.IsNotNull(ta);
            Assert.AreEqual(1342177500u, ta.TrailerGuid);
            Assert.AreEqual(2147486211u, ta.VehicleGuid);
            Assert.AreEqual(1342177400u, ta.ContainerGuid);
            Assert.AreEqual((byte)TrailerActionKind.MountContainer, ta.Action);
            Assert.AreEqual((byte)1, ta.Slot);
            Assert.AreEqual((ushort)0, ta.Flags);

            var tsBytes = Hex(Fixture("vehicle_trailer_state").GetProperty("hex").GetString());
            Assert.AreEqual(84, tsBytes.Length);
            var ts = (VehicleTrailerStateMsg)Read("S2C", VehicleWire.OpTrailerState, tsBytes);
            Assert.IsNotNull(ts);
            Assert.AreEqual(1342177500u, ts.TrailerGuid);
            Assert.AreEqual((uint)DeployableKind.TrailerChassis40, ts.Kind);
            Assert.AreEqual(new Vector3(84.5f, 112.25f, 12.0f), ts.Position);
            Assert.AreEqual(2147486211u, ts.CoupledTractorGuid);
            Assert.AreEqual(1342177400u, ts.MountedContainerGuid);
            Assert.AreEqual((byte)1, ts.ContainerSlot);
            Assert.AreEqual((byte)7, ts.TrailerFlags);
            Assert.AreEqual(1342177281u, ts.OwnerGuid);
        }

        [TestMethod]
        public void Hbv1V5PayloadsDefaultTheV6Fields()
        {
            var jeepFx = Fixture("vehicle_profile_jeep_v5");
            var p5 = (VehicleProfileMsg)Read("S2C", VehicleWire.OpProfile, Hex(jeepFx.GetProperty("hex").GetString()));
            Assert.IsNotNull(p5);
            Assert.AreEqual(0f, p5.FifthWheelOffsetY);
            Assert.AreEqual(0f, p5.FifthWheelOffsetZ);
            Assert.AreEqual((byte)0, p5.LiveryId);
            Assert.AreEqual((byte)0, p5.VehicleClass);
            Assert.AreEqual((ushort)0, p5.Reserved4);
            Assert.AreEqual(jeepFx.GetProperty("repack_hex").GetString(), Hex(VehicleWire.Pack(p5)));

            var stateFx = Fixture("vehicle_state_driving_v5");
            var s5Bytes = Hex(stateFx.GetProperty("hex").GetString());
            Assert.AreEqual(84, s5Bytes.Length);
            var s5 = (VehicleStateMsg)Read("S2C", VehicleWire.OpState, s5Bytes);
            Assert.IsNotNull(s5);
            Assert.AreEqual(0u, s5.HitchedTrailerGuid);
            Assert.AreEqual(0f, s5.TrailerHeading);
            Assert.AreEqual(0f, s5.TrailerPitch);
            Assert.AreEqual((byte)0, s5.TrailerFlags);
            Assert.AreEqual((byte)0, s5.Reserved4);
            Assert.AreEqual((ushort)0, s5.Reserved5);
            Assert.AreEqual(stateFx.GetProperty("repack_hex").GetString(), Hex(VehicleWire.Pack(s5)));
        }

        [TestMethod]
        public void Hbv1V7FieldsAndEnums()
        {
            Assert.IsTrue(VehicleWire.Version >= VehicleWire.V7, nameof(VehicleWire.Version));
            foreach (var (expected, actual, label) in new (uint, uint, string)[]
            {
                (7u, VehicleWire.V7, nameof(VehicleWire.V7)),
                (0x0910u, VehicleWire.OpPalletJackAction, nameof(VehicleWire.OpPalletJackAction)),
                (0x0910u, VehicleWire.OpPalletJackState, nameof(VehicleWire.OpPalletJackState)),
                (15u, (uint)DeployableKind.TrailerSidelifter40, nameof(DeployableKind.TrailerSidelifter40)),
                (16u, (uint)DeployableKind.PalletJack, nameof(DeployableKind.PalletJack)),
                (22u, (uint)VehicleEventKind.SideliftStarted, nameof(VehicleEventKind.SideliftStarted)),
                (23u, (uint)VehicleEventKind.SideliftComplete, nameof(VehicleEventKind.SideliftComplete)),
                (24u, (uint)VehicleEventKind.SideliftRefused, nameof(VehicleEventKind.SideliftRefused)),
                (25u, (uint)VehicleEventKind.PalletJackEvent, nameof(VehicleEventKind.PalletJackEvent)),
                (6u, (byte)TrailerActionKind.DeployOutriggers, nameof(TrailerActionKind.DeployOutriggers)),
                (7u, (byte)TrailerActionKind.RetractOutriggers, nameof(TrailerActionKind.RetractOutriggers)),
                (8u, (byte)TrailerActionKind.SideliftOffload, nameof(TrailerActionKind.SideliftOffload)),
                (9u, (byte)TrailerActionKind.SideliftLoad, nameof(TrailerActionKind.SideliftLoad)),
                (10u, (byte)TrailerActionKind.StowPalletJack, nameof(TrailerActionKind.StowPalletJack)),
                (11u, (byte)TrailerActionKind.DeployPalletJack, nameof(TrailerActionKind.DeployPalletJack)),
                (12u, (byte)TrailerActionKind.CancelSidelift, nameof(TrailerActionKind.CancelSidelift)),
                (13u, (byte)TrailerActionKind.AutoOffload, nameof(TrailerActionKind.AutoOffload)),
                (14u, (byte)TrailerActionKind.AutoLoad, nameof(TrailerActionKind.AutoLoad)),
                (0u, (byte)SideliftPhase.Idle, nameof(SideliftPhase.Idle)),
                (6u, (byte)SideliftPhase.Swinging, nameof(SideliftPhase.Swinging)),
                (10u, (byte)SideliftPhase.OutriggersRetracting, nameof(SideliftPhase.OutriggersRetracting)),
                (1u, (byte)PalletJackActionKind.Grab, nameof(PalletJackActionKind.Grab)),
                (10u, (byte)PalletJackActionKind.ToggleDeployableStow, nameof(PalletJackActionKind.ToggleDeployableStow)),
                (0x01u, SideliftFlags.IsSidelifter, nameof(SideliftFlags.IsSidelifter)),
                (0x02u, SideliftFlags.OutriggersPlanted, nameof(SideliftFlags.OutriggersPlanted)),
                (0x04u, SideliftFlags.CranesActive, nameof(SideliftFlags.CranesActive)),
                (0x08u, SideliftFlags.HasStowedPalletJack, nameof(SideliftFlags.HasStowedPalletJack)),
                (0x10u, SideliftFlags.IsLoadDirection, nameof(SideliftFlags.IsLoadDirection)),
                (0x01u, PalletJackFlags.Carrying, nameof(PalletJackFlags.Carrying)),
                (0x02u, PalletJackFlags.OnContainerRampOrFloor, nameof(PalletJackFlags.OnContainerRampOrFloor)),
                (0x04u, PalletJackFlags.Stowed, nameof(PalletJackFlags.Stowed)),
                (0x10u, DeployableOnlineFlags.Stowed, nameof(DeployableOnlineFlags.Stowed)),
            })
                Assert.AreEqual(expected, actual, label);

            var slBytes = Hex(Fixture("vehicle_trailer_state_sidelifter").GetProperty("hex").GetString());
            Assert.AreEqual(84, slBytes.Length);
            var sl = (VehicleTrailerStateMsg)Read("S2C", VehicleWire.OpTrailerState, slBytes);
            Assert.IsNotNull(sl);
            Assert.AreEqual((uint)DeployableKind.TrailerSidelifter40, sl.Kind);
            Assert.AreEqual((byte)SideliftPhase.Swinging, sl.SideliftPhase);
            Assert.AreEqual((sbyte)-1, sl.SideliftSide);
            Assert.AreEqual((byte)15, sl.SideliftFlags);
            Assert.AreEqual(0.5f, sl.SideliftProgress, 1e-4f);
            Assert.AreEqual(1.0f, sl.OutriggerProgress, 1e-4f);
            Assert.AreEqual(2.9265f, sl.CraneSpanY, 1e-4f);
            Assert.AreEqual(1342177600u, sl.StowedPalletJackGuid);
            Assert.AreEqual(1342177400u, sl.TransferContainerGuid);

            var pjaBytes = Hex(Fixture("vehicle_pallet_jack_action").GetProperty("hex").GetString());
            Assert.AreEqual(44, pjaBytes.Length);
            var pja = (VehiclePalletJackAction)Read("C2S", VehicleWire.OpPalletJackAction, pjaBytes);
            Assert.IsNotNull(pja);
            Assert.AreEqual(1342177600u, pja.PalletJackGuid);
            Assert.AreEqual((byte)PalletJackActionKind.UpdatePose, pja.Action);
            Assert.AreEqual((byte)18, pja.SlotIndex);
            Assert.AreEqual((byte)1, pja.SubSlot);
            Assert.AreEqual((byte)1, pja.Flags);
            Assert.AreEqual(1342177400u, pja.TargetGuid);

            var pjsBytes = Hex(Fixture("vehicle_pallet_jack_state").GetProperty("hex").GetString());
            Assert.AreEqual(60, pjsBytes.Length);
            var pjs = (VehiclePalletJackStateMsg)Read("S2C", VehicleWire.OpPalletJackState, pjsBytes);
            Assert.IsNotNull(pjs);
            Assert.AreEqual(1342177600u, pjs.PalletJackGuid);
            Assert.AreEqual(1342177281u, pjs.OperatorGuid);
            Assert.AreEqual(0u, pjs.StowedOnTrailerGuid);
            Assert.AreEqual(0.200f, pjs.ForkHeightM, 1e-4f);
            Assert.AreEqual((byte)2, pjs.ForkState);
            Assert.AreEqual((byte)PalletSize.Full, pjs.CarriedPalletSize);
            Assert.AreEqual((byte)(PalletJackFlags.Carrying | PalletJackFlags.OnContainerRampOrFloor), pjs.Flags);
            Assert.AreEqual(4000010u, pjs.CarriedWcid);
        }

        [TestMethod]
        public void Hbv1V6PayloadsDefaultTheV7Fields()
        {
            var fx = Fixture("vehicle_trailer_state_v6");
            var v6Bytes = Hex(fx.GetProperty("hex").GetString());
            Assert.AreEqual(60, v6Bytes.Length);
            var ts = (VehicleTrailerStateMsg)Read("S2C", VehicleWire.OpTrailerState, v6Bytes);
            Assert.IsNotNull(ts);
            Assert.AreEqual((byte)0, ts.SideliftPhase);
            Assert.AreEqual((sbyte)1, ts.SideliftSide);
            Assert.AreEqual((byte)0, ts.SideliftFlags);
            Assert.AreEqual((byte)0, ts.Reserved7);
            Assert.AreEqual(0f, ts.SideliftProgress);
            Assert.AreEqual(0f, ts.OutriggerProgress);
            Assert.AreEqual(5.9925f, ts.CraneSpanY, 1e-4f);
            Assert.AreEqual(0u, ts.StowedPalletJackGuid);
            Assert.AreEqual(0u, ts.TransferContainerGuid);
            Assert.AreEqual(fx.GetProperty("repack_hex").GetString(), Hex(VehicleWire.Pack(ts)));
        }

        [TestMethod]
        public void Hbv1V8FutureVersionExtraBytes()
        {
            var fx = Fixture("future_version_extra_bytes");
            Assert.AreEqual(9u, fx.GetProperty("version").GetUInt32());
            var bytes = Hex(fx.GetProperty("hex").GetString());
            var s = (VehicleStateMsg)Read("S2C", VehicleWire.OpState, bytes);
            Assert.IsNotNull(s);
            Assert.AreEqual(fx.GetProperty("repack_hex").GetString(), Hex(VehicleWire.Pack(s)));

            // Synthetic v9 VehicleTrailerAction with 4 trailing bytes
            var taBytes = Hex(Fixture("vehicle_trailer_action").GetProperty("hex").GetString());
            var taV9 = taBytes.Concat(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }).ToArray();
            BitConverter.GetBytes((ushort)9).CopyTo(taV9, 4);
            var ta = (VehicleTrailerAction)Read("C2S", VehicleWire.OpTrailerAction, taV9);
            Assert.IsNotNull(ta);
            Assert.AreEqual(1342177500u, ta.TrailerGuid);
            Assert.AreEqual(taBytes.Length, VehicleWire.Pack(ta).Length);

            // Synthetic v9 VehicleTrailerStateMsg with 4 trailing bytes
            var tsBytes = Hex(Fixture("vehicle_trailer_state_sidelifter").GetProperty("hex").GetString());
            var tsV9 = tsBytes.Concat(new byte[] { 0xCA, 0xFE, 0xBA, 0xBE }).ToArray();
            BitConverter.GetBytes((ushort)9).CopyTo(tsV9, 4);
            var ts = (VehicleTrailerStateMsg)Read("S2C", VehicleWire.OpTrailerState, tsV9);
            Assert.IsNotNull(ts);
            Assert.AreEqual(1342177501u, ts.TrailerGuid);
            Assert.AreEqual(tsBytes.Length, VehicleWire.Pack(ts).Length);

            // Synthetic v9 VehiclePalletJackAction & VehiclePalletJackStateMsg with 4 trailing bytes
            var pjaBytes = Hex(Fixture("vehicle_pallet_jack_action").GetProperty("hex").GetString());
            var pjaV9 = pjaBytes.Concat(new byte[] { 0x11, 0x22, 0x33, 0x44 }).ToArray();
            BitConverter.GetBytes((ushort)9).CopyTo(pjaV9, 4);
            var pja = (VehiclePalletJackAction)Read("C2S", VehicleWire.OpPalletJackAction, pjaV9);
            Assert.IsNotNull(pja);
            Assert.AreEqual(1342177600u, pja.PalletJackGuid);
            Assert.AreEqual(pjaBytes.Length, VehicleWire.Pack(pja).Length);

            var pjsBytes = Hex(Fixture("vehicle_pallet_jack_state").GetProperty("hex").GetString());
            var pjsV9 = pjsBytes.Concat(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD }).ToArray();
            BitConverter.GetBytes((ushort)9).CopyTo(pjsV9, 4);
            var pjs = (VehiclePalletJackStateMsg)Read("S2C", VehicleWire.OpPalletJackState, pjsV9);
            Assert.IsNotNull(pjs);
            Assert.AreEqual(1342177600u, pjs.PalletJackGuid);
            Assert.AreEqual(pjsBytes.Length, VehicleWire.Pack(pjs).Length);
        }

        [TestMethod]
        public void Hbv1TruncatedV7AndPalletJackRejected()
        {
            foreach (var (name, dir, op) in new[] {
                ("vehicle_trailer_state_sidelifter", "S2C", VehicleWire.OpTrailerState),
                ("vehicle_pallet_jack_action", "C2S", VehicleWire.OpPalletJackAction),
                ("vehicle_pallet_jack_state", "S2C", VehicleWire.OpPalletJackState) })
            {
                var bytes = Hex(Fixture(name).GetProperty("hex").GetString());
                foreach (var cut in new[] { bytes.Length - 1, bytes.Length - 4, 12, 8, 4 })
                    Assert.IsNull(Read(dir, op, bytes.Take(cut).ToArray()), $"{name} cut {cut}");

                var badTag = (byte[])bytes.Clone();
                badTag[0] = 0x00;
                Assert.IsNull(Read(dir, op, badTag), $"{name} bad tag");

                var verZero = (byte[])bytes.Clone();
                verZero[4] = 0x00;
                verZero[5] = 0x00;
                Assert.IsNull(Read(dir, op, verZero), $"{name} ver 0");
            }
        }

        [TestMethod]
        public void Hbv1TruncatedV6AndTrailerRejected()
        {
            foreach (var (name, dir, op) in new[] {
                ("vehicle_profile_semi", "S2C", VehicleWire.OpProfile),
                ("vehicle_state_coupled", "S2C", VehicleWire.OpState),
                ("vehicle_trailer_action", "C2S", VehicleWire.OpTrailerAction),
                ("vehicle_trailer_state", "S2C", VehicleWire.OpTrailerState) })
            {
                var bytes = Hex(Fixture(name).GetProperty("hex").GetString());
                foreach (var cut in new[] { bytes.Length - 1, bytes.Length - 4, 12, 8, 4 })
                    Assert.IsNull(Read(dir, op, bytes.Take(cut).ToArray()), $"{name} cut {cut}");
            }

            // Bad tag and version 0 rejected for 0x090F
            var good = Hex(Fixture("vehicle_trailer_state").GetProperty("hex").GetString());
            var badTag = (byte[])good.Clone();
            badTag[0] = 0x00;
            Assert.IsNull(Read("S2C", VehicleWire.OpTrailerState, badTag));

            var verZero = (byte[])good.Clone();
            verZero[4] = 0x00;
            verZero[5] = 0x00;
            Assert.IsNull(Read("S2C", VehicleWire.OpTrailerState, verZero));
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

        [TestMethod]
        public void Hbv1V8FieldsAndEnums()
        {
            foreach (var (expected, actual, label) in new (uint, uint, string)[]
            {
                (8u, VehicleWire.Version, nameof(VehicleWire.Version)),
                (8u, VehicleWire.V8, nameof(VehicleWire.V8)),
                (3u, VehicleLocomotion.Marine, nameof(VehicleLocomotion.Marine)),
                (3u, VehicleWire.VehicleLocomotion.Marine, nameof(VehicleWire.VehicleLocomotion.Marine)),
                (0u, (byte)VehicleClass.Legacy, nameof(VehicleClass.Legacy)),
                (4u, (byte)VehicleClass.ContainerShipFeeder, nameof(VehicleClass.ContainerShipFeeder)),
                (23u, (uint)DeployableKind.StsGantryCrane, nameof(DeployableKind.StsGantryCrane)),
                (29u, (uint)DeployableKind.MarineFender, nameof(DeployableKind.MarineFender)),
                (30u, (uint)DeployableKind.IsoReefer20, nameof(DeployableKind.IsoReefer20)),
                (37u, (uint)DeployableKind.IsoFlatRack40, nameof(DeployableKind.IsoFlatRack40)),
                (38u, (uint)DeployableKind.GprScanner, nameof(DeployableKind.GprScanner)),
                (43u, (uint)DeployableKind.BoreholeMiner, nameof(DeployableKind.BoreholeMiner)),
                (54u, (uint)DeployableKind.IndustrialGenset150kW, nameof(DeployableKind.IndustrialGenset150kW)),
                (55u, (uint)DeployableKind.IndustrialBess18MJ, nameof(DeployableKind.IndustrialBess18MJ)),
                (59u, (uint)DeployableKind.TownMint, nameof(DeployableKind.TownMint)),
                (60u, (uint)DeployableKind.TownWorkshop, nameof(DeployableKind.TownWorkshop)),
                (61u, (uint)DeployableKind.PublicCommonsStarterHearth, nameof(DeployableKind.PublicCommonsStarterHearth)),
            })
                Assert.AreEqual(expected, actual, label);

            var townBytes = Hex(Fixture("economy_town_state").GetProperty("hex").GetString());
            Assert.AreEqual(64, townBytes.Length);
            var ts = (EconomyTownStateMsg)Read("S2C", VehicleWire.OpEconomyTownState, townBytes);
            Assert.IsNotNull(ts);
            Assert.AreEqual(5_000_000_123UL, ts.TreasuryPyreals);
            Assert.AreEqual(4_294_967_300UL, ts.EscrowPyreals);

            var moBytes = Hex(Fixture("economy_monarch_order_state").GetProperty("hex").GetString());
            Assert.AreEqual(52, moBytes.Length);
            var mo = (EconomyMonarchOrderStateMsg)Read("S2C", VehicleWire.OpEconomyMonarchOrderState, moBytes);
            Assert.IsNotNull(mo);
            Assert.AreEqual(8_800_000_001UL, mo.OrderId);
            Assert.AreEqual(6_000_000_000UL, mo.RewardPyreals);
        }

        [TestMethod]
        public void Hbv1TruncatedV8Rejected()
        {
            foreach (var (name, dir, op) in new[] {
                ("economy_town_state", "S2C", VehicleWire.OpEconomyTownState),
                ("economy_siege_action", "C2S", VehicleWire.OpEconomySiegeAction),
                ("economy_siege_event", "S2C", VehicleWire.OpEconomySiegeEvent),
                ("industry_prospecting", "C2S", VehicleWire.OpIndustryProspecting),
                ("industry_survey_result", "S2C", VehicleWire.OpIndustrySurveyResult),
                ("industry_facility_action", "C2S", VehicleWire.OpIndustryFacilityAction),
                ("industry_facility_state", "S2C", VehicleWire.OpIndustryFacilityState),
                ("logistics_convoy_order", "C2S", VehicleWire.OpLogisticsConvoyOrder),
                ("logistics_convoy_state", "S2C", VehicleWire.OpLogisticsConvoyState),
                ("economy_monarch_order", "C2S", VehicleWire.OpEconomyMonarchOrder),
                ("economy_monarch_order_state", "S2C", VehicleWire.OpEconomyMonarchOrderState) })
            {
                var bytes = Hex(Fixture(name).GetProperty("hex").GetString());
                foreach (var cut in new[] { bytes.Length - 1, bytes.Length - 4, 8, 4, 0 })
                    Assert.IsNull(Read(dir, op, bytes.Take(cut).ToArray()), $"{name} cut {cut}");

                var badTag = (byte[])bytes.Clone();
                badTag[0] = 0x00;
                Assert.IsNull(Read(dir, op, badTag), $"{name} bad tag");

                var verZero = (byte[])bytes.Clone();
                verZero[4] = 0x00;
                verZero[5] = 0x00;
                Assert.IsNull(Read(dir, op, verZero), $"{name} ver 0");
            }
        }
    }
}
