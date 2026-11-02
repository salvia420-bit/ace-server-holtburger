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
        /// <summary>Per weapon (same order as Weapons): launch speed, convergence, bomb mass / drag, missile spell (HBV1 v2).</summary>
        public List<VehicleWeaponExt> WeaponExt = new List<VehicleWeaponExt>();
        public List<VehiclePartDef> Parts = new List<VehiclePartDef>();
        /// <summary>Per part (same order as Parts): VehiclePartRole (HBV1 v2).</summary>
        public List<uint> PartRoles = new List<uint>();

        public const uint MotionSitting = 0x41000013;

        // weapon kinds (VehicleWeaponKind in the wire spec)
        public const uint KindCrossbow = 1;
        public const uint KindMissile = 2;
        public const uint KindBomb = 3;

        /// <summary>Seconds parked before the guns, rails and bomb stations are full again.</summary>
        public float RearmSeconds = 6f;
        /// <summary>The spellcraft of the missile rails (ACE resists a launcher's projectiles by the item's ItemSpellcraft).</summary>
        public int RailSpellcraft = 400;
        static float Deg(double d) => (float)(d * Math.PI / 180.0);

        /// <summary>Indices of the weapons of one kind, in profile order.</summary>
        public List<int> WeaponsOfKind(uint kind)
        {
            var list = new List<int>();
            for (var i = 0; i < Weapons.Count; i++)
                if (Weapons[i].Kind == kind) list.Add(i);
            return list;
        }

        public VehicleWeaponExt ExtOf(int weapon) => weapon >= 0 && weapon < WeaponExt.Count ? WeaponExt[weapon] : default;

        static uint Ordnance(int weapon) => VehiclePartRole.Ordnance | ((uint)weapon << 16);

        static void Part(VehicleProfile p, uint did, float x, float y, float z, float qw, float qx, float qy, float qz, float scale, uint role)
        {
            p.Parts.Add(new VehiclePartDef { Did = did, Offset = new Vector3(x, y, z), Rotation = Quaternion.Normalize(new Quaternion(qx, qy, qz, qw)), Scale = scale });
            p.PartRoles.Add(role);
        }

        static void Weapon(VehicleProfile p, uint kind, float rps, double spreadDeg, float range, float damage, uint magazine, Vector3 muzzle, VehicleWeaponExt ext)
        {
            p.Weapons.Add(new VehicleWeaponDef { Kind = kind, RoundsPerSecond = rps, Spread = Deg(spreadDeg), Range = range, Damage = damage, Magazine = magazine, Muzzle = muzzle });
            p.WeaponExt.Add(ext);
        }

        /// <summary>
        /// The F6F Hellcat-type fighter-bomber, built from retail Asheron's Call items (DESIGN.md §3.4 + decisions 62-): a fuselage of
        /// barrels behind a steel-keg cowling, an open steel bucket for the cockpit, tower-shield wings with kite-shield tips and tail,
        /// a three-bladed propeller of Spadones behind a round-shield spinner, round-shield wheels on staff struts. Armament as the
        /// F6F-5: six wing guns (here repeating crossbows firing quarrels, 400 rounds each), six rocket rails (here wands launching
        /// Lightning Bolt spells) and one 2,000 lb bomb on the centreline plus two 1,000 lb bombs under the wings (here steel kegs).
        /// Speeds: 108 / 300 / 400 km/h; the server's vehicle_speed_cap property caps them.
        /// </summary>
        public static VehicleProfile HellcatDemo()
        {
            var p = new VehicleProfile
            {
                Key = "hellcat-demo",
                DisplayName = "Hellcat",
                Locomotion = 1,
                // Retail stand-in: the airframe's own cockpit tub, the Bucket (wcid 36715's Setup) at 2x — 3 m wide, its rim 2.8 m
                // up, so the seated pilot (seat z 2.18) rides IN it for every retail client (with the Drudge Balloon at 0.3 the
                // pilot sat 3.5 m below its basket once the seat moved into the Hellcat's tub). Capable clients draw the
                // composite airframe (Parts) and hide the stand-in.
                StandInSetup = 0x0200043C,
                StandInScale = 2.0f,
                // vMax 111 m/s (400 km/h, boost): the M3 bench speed; the server's vehicle_speed_cap still caps it.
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
            // In the cockpit tub (the open bucket) behind the cowling; the pilot's head and shoulders clear its rim.
            p.Seats.Add(new VehicleSeatDef { Role = 0, Motion = MotionSitting, Offset = new Vector3(0f, -0.92f, 2.18f) });

            // Guns 0-5: three repeating crossbows in each wing (outboard → inboard on the left, inboard → outboard on the right),
            // 5 quarrels/s each (30/s together), 400 quarrels each, harmonized on a point 110 m ahead.
            var gunExt = new VehicleWeaponExt { MuzzleVelocity = 120f, Convergence = 110f };
            foreach (var gx in new[] { -3.1f, -2.55f, -2.0f, 2.0f, 2.55f, 3.1f })
                Weapon(p, KindCrossbow, 5f, 1.2, 140f, 9f, 400, new Vector3(gx, 1.82f, 1.72f), gunExt);
            // Rails 6-11: six wands under the outer wings, each launching one Lightning Bolt (Incantation, spell 4451); held, the
            // next rail fires every 0.3 s.
            var railExt = new VehicleWeaponExt { MuzzleVelocity = 60f, SpellId = 4451 };
            foreach (var (rx, rz) in new[] { (-4.55f, 1.534f), (-4.05f, 1.497f), (-3.55f, 1.46f), (3.55f, 1.46f), (4.05f, 1.497f), (4.55f, 1.534f) })
                Weapon(p, KindMissile, 1f / 0.3f, 0, 600f, 0f, 1, new Vector3(rx, 1.54f, rz), railExt);
            // Stations 12-14: the 2,000 lb bomb on the centreline (AN-M66 class: 907 kg, terminal ~300 m/s), two 1,000 lb bombs
            // under the wings (AN-M65 class: 454 kg, ~270 m/s). Damage = blast damage at the centre, Range = blast radius.
            Weapon(p, KindBomb, 0f, 0, 45f, 1200f, 1, new Vector3(0f, 0.35f, 1.1f), new VehicleWeaponExt { MassKg = 907f, DragTerminal = 300f });
            Weapon(p, KindBomb, 0f, 0, 32f, 700f, 1, new Vector3(-1.55f, 0.4f, 1.2f), new VehicleWeaponExt { MassKg = 454f, DragTerminal = 270f });
            Weapon(p, KindBomb, 0f, 0, 32f, 700f, 1, new Vector3(1.55f, 0.4f, 1.2f), new VehicleWeaponExt { MassKg = 454f, DragTerminal = 270f });

            // The airframe: retail parts in the vehicle frame (x right, y forward, z up; origin = the ground under the main wheels,
            // level). Generated by docs/vehicles-2026-11-01/airframe/hellcat.py (previews: airframe/*.png). The Gear parts are
            // authored for the taildragger's parked stance: capable clients tip the parked aircraft 11° tail-down about the
            // main wheels' contact line (the most forward Gear part), so the tail wheel touches the ground.
            Part(p, 0x02001888, 0f, -6.15f, 2.48f, 0.707107f, -0.707107f, 0f, 0f, 0.5f, VehiclePartRole.Static); // tail cone
            Part(p, 0x02001888, 0f, -5.6405f, 2.42f, 0.707107f, -0.707107f, 0f, 0f, 0.68f, VehiclePartRole.Static); // tail cone
            Part(p, 0x02001888, 0f, -4.9476f, 2.37f, 0.707107f, -0.707107f, 0f, 0f, 0.9f, VehiclePartRole.Static); // rear fuselage
            Part(p, 0x02001888, 0f, -4.0305f, 2.33f, 0.707107f, -0.707107f, 0f, 0f, 1.12f, VehiclePartRole.Static); // rear fuselage
            Part(p, 0x02001888, 0f, -2.8892f, 2.3f, 0.707107f, -0.707107f, 0f, 0f, 1.32f, VehiclePartRole.Static); // fuselage
            Part(p, 0x0200043C, 0f, -0.8441f, 1.68f, 1f, 0f, 0f, 0f, 0.86f, VehiclePartRole.Static); // cockpit tub
            Part(p, 0x02001888, 0f, -0.2441f, 2.3f, 0.707107f, -0.707107f, 0f, 0f, 1.42f, VehiclePartRole.Static); // forward fuselage
            Part(p, 0x0200188D, 0f, 1.1829f, 2.3f, 0.707107f, -0.707107f, 0f, 0f, 1.78f, VehiclePartRole.Static); // cowling (steel keg)
            Part(p, 0x02000162, 0f, 2.6269f, 2.3f, 0.707107f, -0.707107f, 0f, 0f, 0.95f, VehiclePartRole.Propeller); // spinner
            Part(p, 0x0200130B, 0f, 2.7069f, 2.3f, 0.696364f, 0.696364f, 0.122788f, 0.122788f, 1.38f, VehiclePartRole.Propeller); // prop blade 0
            Part(p, 0x0200130B, 0f, 2.7069f, 2.3f, 0.241845f, 0.454519f, 0.664463f, -0.541675f, 1.38f, VehiclePartRole.Propeller); // prop blade 1
            Part(p, 0x0200130B, 0f, 2.7069f, 2.3f, -0.454519f, -0.241845f, 0.541675f, -0.664463f, 1.38f, VehiclePartRole.Propeller); // prop blade 2
            Part(p, 0x02000161, 2.263f, 0.55f, 1.68f, 0.707107f, 0f, 0f, -0.707107f, 2.55f, VehiclePartRole.Static); // wing inner panel
            Part(p, 0x02000161, 4.3018f, 0.55f, 1.73f, 0.705788f, 0.043168f, -0.043168f, -0.705788f, 2.25f, VehiclePartRole.Static); // wing outer panel
            Part(p, 0x02000164, 5.0467f, 0.6f, 1.94f, 0.705788f, -0.043168f, -0.043168f, 0.705788f, 1.55f, VehiclePartRole.Static); // wing tip
            Part(p, 0x02000161, -2.263f, 0.55f, 1.68f, 0.707107f, 0f, 0f, 0.707107f, 2.55f, VehiclePartRole.Static); // wing inner panel
            Part(p, 0x02000161, -4.3018f, 0.55f, 1.73f, 0.705788f, 0.043168f, 0.043168f, 0.705788f, 2.25f, VehiclePartRole.Static); // wing outer panel
            Part(p, 0x02000164, -5.0467f, 0.6f, 1.94f, 0.705788f, -0.043168f, 0.043168f, -0.705788f, 1.55f, VehiclePartRole.Static); // wing tip
            Part(p, 0x02000164, 0.5551f, -5.35f, 2.42f, 0.707107f, 0f, 0f, 0.707107f, 1.55f, VehiclePartRole.Static); // tailplane
            Part(p, 0x02000164, -0.5551f, -5.35f, 2.42f, 0.707107f, 0f, 0f, -0.707107f, 1.55f, VehiclePartRole.Static); // tailplane
            Part(p, 0x02000164, 0f, -5.4f, 2.6f, -0.435338f, 0.557208f, -0.435338f, 0.557208f, 2.1f, VehiclePartRole.Static); // fin
            Part(p, 0x0200054D, 0f, -1.8941f, 2.92f, 0.777146f, 0.62932f, 0f, 0f, 0.62f, VehiclePartRole.Static); // radio mast
            Part(p, 0x02000874, -3.1f, 1.4f, 1.72f, 0.707107f, 0f, 0f, -0.707107f, 0.62f, VehiclePartRole.Static); // gun 0 (crossbow)
            Part(p, 0x02000874, -2.55f, 1.4f, 1.72f, 0.707107f, 0f, 0f, -0.707107f, 0.62f, VehiclePartRole.Static); // gun 1 (crossbow)
            Part(p, 0x02000874, -2f, 1.4f, 1.72f, 0.707107f, 0f, 0f, -0.707107f, 0.62f, VehiclePartRole.Static); // gun 2 (crossbow)
            Part(p, 0x02000874, 2f, 1.4f, 1.72f, 0.707107f, 0f, 0f, -0.707107f, 0.62f, VehiclePartRole.Static); // gun 3 (crossbow)
            Part(p, 0x02000874, 2.55f, 1.4f, 1.72f, 0.707107f, 0f, 0f, -0.707107f, 0.62f, VehiclePartRole.Static); // gun 4 (crossbow)
            Part(p, 0x02000874, 3.1f, 1.4f, 1.72f, 0.707107f, 0f, 0f, -0.707107f, 0.62f, VehiclePartRole.Static); // gun 5 (crossbow)
            Part(p, 0x0200017C, -4.55f, 0.35f, 1.5337f, 1f, 0f, 0f, 0f, 1.75f, Ordnance(6)); // lightning rail 6 (wand)
            Part(p, 0x0200017C, -4.05f, 0.35f, 1.4968f, 1f, 0f, 0f, 0f, 1.75f, Ordnance(7)); // lightning rail 7 (wand)
            Part(p, 0x0200017C, -3.55f, 0.35f, 1.46f, 1f, 0f, 0f, 0f, 1.75f, Ordnance(8)); // lightning rail 8 (wand)
            Part(p, 0x0200017C, 3.55f, 0.35f, 1.46f, 1f, 0f, 0f, 0f, 1.75f, Ordnance(9)); // lightning rail 9 (wand)
            Part(p, 0x0200017C, 4.05f, 0.35f, 1.4968f, 1f, 0f, 0f, 0f, 1.75f, Ordnance(10)); // lightning rail 10 (wand)
            Part(p, 0x0200017C, 4.55f, 0.35f, 1.5337f, 1f, 0f, 0f, 0f, 1.75f, Ordnance(11)); // lightning rail 11 (wand)
            Part(p, 0x0200188D, 0f, -0.11f, 1.1f, 0.707107f, -0.707107f, 0f, 0f, 1.15f, Ordnance(12)); // 2000 lb bomb (centreline)
            Part(p, 0x02000164, 0f, -0.13f, 1.1f, 0.270598f, 0.270598f, -0.653281f, 0.653281f, 0.483f, Ordnance(12)); // 2000 lb bomb (centreline) fin
            Part(p, 0x02000164, 0f, -0.13f, 1.1f, 0.653281f, 0.653281f, -0.270598f, 0.270598f, 0.483f, Ordnance(12)); // 2000 lb bomb (centreline) fin
            Part(p, 0x02000164, 0f, -0.13f, 1.1f, 0.653281f, 0.653281f, 0.270598f, -0.270598f, 0.483f, Ordnance(12)); // 2000 lb bomb (centreline) fin
            Part(p, 0x02000164, 0f, -0.13f, 1.1f, 0.270598f, 0.270598f, 0.653281f, -0.653281f, 0.483f, Ordnance(12)); // 2000 lb bomb (centreline) fin
            Part(p, 0x0200188D, -1.55f, 0.032f, 1.2f, 0.707107f, -0.707107f, 0f, 0f, 0.92f, Ordnance(13)); // 1000 lb bomb (wing)
            Part(p, 0x02000164, -1.55f, 0.012f, 1.2f, 0.270598f, 0.270598f, -0.653281f, 0.653281f, 0.3864f, Ordnance(13)); // 1000 lb bomb (wing) fin
            Part(p, 0x02000164, -1.55f, 0.012f, 1.2f, 0.653281f, 0.653281f, -0.270598f, 0.270598f, 0.3864f, Ordnance(13)); // 1000 lb bomb (wing) fin
            Part(p, 0x02000164, -1.55f, 0.012f, 1.2f, 0.653281f, 0.653281f, 0.270598f, -0.270598f, 0.3864f, Ordnance(13)); // 1000 lb bomb (wing) fin
            Part(p, 0x02000164, -1.55f, 0.012f, 1.2f, 0.270598f, 0.270598f, 0.653281f, -0.653281f, 0.3864f, Ordnance(13)); // 1000 lb bomb (wing) fin
            Part(p, 0x0200188D, 1.55f, 0.032f, 1.2f, 0.707107f, -0.707107f, 0f, 0f, 0.92f, Ordnance(14)); // 1000 lb bomb (wing)
            Part(p, 0x02000164, 1.55f, 0.012f, 1.2f, 0.270598f, 0.270598f, -0.653281f, 0.653281f, 0.3864f, Ordnance(14)); // 1000 lb bomb (wing) fin
            Part(p, 0x02000164, 1.55f, 0.012f, 1.2f, 0.653281f, 0.653281f, -0.270598f, 0.270598f, 0.3864f, Ordnance(14)); // 1000 lb bomb (wing) fin
            Part(p, 0x02000164, 1.55f, 0.012f, 1.2f, 0.653281f, 0.653281f, 0.270598f, -0.270598f, 0.3864f, Ordnance(14)); // 1000 lb bomb (wing) fin
            Part(p, 0x02000164, 1.55f, 0.012f, 1.2f, 0.270598f, 0.270598f, 0.653281f, -0.653281f, 0.3864f, Ordnance(14)); // 1000 lb bomb (wing) fin
            Part(p, 0x02000162, -1.75f, 1.05f, 0.41f, 0.707107f, 0f, -0.707107f, 0f, 1.24f, VehiclePartRole.Gear); // main wheel
            Part(p, 0x0200013D, -1.7f, 1.05f, 1.47f, 0.706138f, 0.706138f, -0.037007f, 0.037007f, 0.8f, VehiclePartRole.Gear); // main strut
            Part(p, 0x02000162, 1.75f, 1.05f, 0.41f, 0.707107f, 0f, 0.707107f, 0f, 1.24f, VehiclePartRole.Gear); // main wheel
            Part(p, 0x0200013D, 1.7f, 1.05f, 1.47f, 0.706138f, 0.706138f, 0.037007f, -0.037007f, 0.8f, VehiclePartRole.Gear); // main strut
            Part(p, 0x02000162, 0.1f, -5f, 1.396f, 0.707107f, 0f, 0.707107f, 0f, 0.62f, VehiclePartRole.Gear); // tail wheel
            Part(p, 0x0200013D, 0f, -5f, 1.946f, 0.707107f, 0.707107f, 0f, 0f, 0.42f, VehiclePartRole.Gear); // tail strut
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
                PartRoles = new List<uint>(PartRoles),
                WeaponExt = new List<VehicleWeaponExt>(WeaponExt),
            };
        }
    }
}
