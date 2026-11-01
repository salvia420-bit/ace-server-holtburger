using System;
using System.Collections.Generic;
using System.Numerics;

namespace ACE.Server.Vehicles
{
    /// <summary>
    /// A vehicle TYPE as data (DESIGN.md §3.2). Only the locomotion class is code (FlightModel for Air).
    /// v1 keeps the profiles in code (one demo profile); they move to weenie properties with the economy layer.
    /// </summary>
    public sealed class VehicleProfile
    {
        public string Key = "";
        public string DisplayName = "";
        public uint Locomotion = 1; // Air

        /// <summary>The base-DAT Setup every client (retail included) is sent in CreateObject.</summary>
        public uint StandInSetup;
        public float StandInScale = 1.0f;

        // movement (SI units, radians)
        public float VMin, VCruise, VMax, Accel, Decel;
        public float MaxBank, RollRate, MaxPitch, PitchRate, YawRate;
        public float ClimbMax, SinkMax, FloorAgl, CeilingAgl, TakeoffClimb, LandingSpeed;

        // client streaming while seated
        public float LeadSeconds = 6f;
        public uint ObjectRadius = 4;

        // server streaming (M3)
        public float SightRadius = 112.5f;
        public float PreloadSeconds = 6f;
        public float MaxLandblockLoadsPerSec = 4f;

        public List<VehicleSeatDef> Seats = new List<VehicleSeatDef>();
        public List<VehicleWeaponDef> Weapons = new List<VehicleWeaponDef>();
        public List<VehiclePartDef> Parts = new List<VehiclePartDef>();

        public const uint MotionSitting = 0x41000013;

        static float Deg(double d) => (float)(d * Math.PI / 180.0);

        /// <summary>
        /// The Hellcat-type demo fighter (DESIGN.md §3.4). Speeds: 108 / 300 / 350 km/h; the server's
        /// vehicle_speed_cap property (69 m/s = 250 km/h until M3) caps them.
        /// </summary>
        public static VehicleProfile HellcatDemo()
        {
            var p = new VehicleProfile
            {
                Key = "hellcat-demo",
                DisplayName = "Hellcat",
                Locomotion = 1,
                // Retail stand-in: the Drudge Balloon (wcid 35580's Setup), the only flying-vehicle model in the base DATs.
                // Scaled so the balloon reads as "a craft in the sky" without swallowing the seated pilot (decision log).
                StandInSetup = 0x020016F1,
                StandInScale = 0.3f,
                // vMax 111 m/s (400 km/h, boost): the M3 bench speed; the server's vehicle_speed_cap still caps it
                // (69 m/s = 250 km/h until M3). Design §3.4 had 97 (350 km/h) — decisions log.
                VMin = 30f, VCruise = 83f, VMax = 111f,
                Accel = 8f, Decel = 12f,
                MaxBank = Deg(60), RollRate = Deg(90),
                MaxPitch = Deg(25), PitchRate = Deg(45),
                YawRate = Deg(10),
                ClimbMax = 20f, SinkMax = 25f,
                FloorAgl = 30f, CeilingAgl = 450f,
                TakeoffClimb = 8f, LandingSpeed = 25f,
                LeadSeconds = 6f, ObjectRadius = 4,
                SightRadius = 112.5f, PreloadSeconds = 6f, MaxLandblockLoadsPerSec = 4f,
            };
            // In the stand-in's basket (1070 tour 2026-11-01): Setup 0x020016F1 draws its balloon (envelope + basket, one
            // part) from z 19 m up, so at the 0.3 scale the basket floor is ~5.7 m above the vehicle origin. The old
            // (0, -0.5, 0.6) seated the pilot ~5 m BELOW the basket, for retail observers too.
            p.Seats.Add(new VehicleSeatDef { Role = 0, Motion = MotionSitting, Offset = new Vector3(0f, 0f, 5.75f) });
            p.Weapons.Add(new VehicleWeaponDef
            {
                Kind = 1, RoundsPerSecond = 8f, Spread = Deg(1.5), Range = 120f, Damage = 12f, Magazine = 200,
                // from the basket (with the seat, decision 39): the old (0, 4, 0.5) fired from under the balloon, ~6 m below the
                // cockpit eye
                Muzzle = new Vector3(0f, 0.8f, 6.0f),
            });
            // Looks as data (DESIGN §5.1 rule 2): a placeholder composite of retail parts. v1 = the stand-in itself;
            // the composite airframe replaces it in M5 without a protocol change.
            p.Parts.Add(new VehiclePartDef { Did = p.StandInSetup, Offset = Vector3.Zero, Rotation = Quaternion.Identity, Scale = p.StandInScale });
            return p;
        }

        public static VehicleProfile ByKey(string key)
        {
            switch ((key ?? "").ToLowerInvariant())
            {
                case "":
                case "hellcat":
                case "hellcat-demo":
                    return HellcatDemo();
                default:
                    return null;
            }
        }

        /// <summary>The profile as sent to capable clients. The client's predictor uses exactly these (f32) numbers.</summary>
        public VehicleProfileMsg ToMsg(uint vehicleGuid, float speedCap, ushort simHz)
        {
            return new VehicleProfileMsg
            {
                Vehicle = vehicleGuid,
                ProfileKey = Key,
                DisplayName = DisplayName,
                Locomotion = Locomotion,
                StandInSetup = StandInSetup,
                SimHz = simHz,
                VMin = VMin, VCruise = VCruise, VMax = VMax, SpeedCap = speedCap,
                Accel = Accel, Decel = Decel, MaxBank = MaxBank, RollRate = RollRate, MaxPitch = MaxPitch,
                PitchRate = PitchRate, YawRate = YawRate, ClimbMax = ClimbMax, SinkMax = SinkMax,
                FloorAgl = FloorAgl, CeilingAgl = CeilingAgl, TakeoffClimb = TakeoffClimb, LandingSpeed = LandingSpeed,
                LeadSeconds = LeadSeconds, ObjectRadius = ObjectRadius,
                Seats = new List<VehicleSeatDef>(Seats),
                Weapons = new List<VehicleWeaponDef>(Weapons),
                Parts = new List<VehiclePartDef>(Parts),
            };
        }
    }
}
