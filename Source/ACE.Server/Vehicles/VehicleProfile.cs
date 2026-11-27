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

        // ground dynamics (SI units, radians)
        public float Wheelbase;
        public float TrackWidth;
        public float WheelRadius;
        public float MaxSteerRad;
        public float ReverseMax;
        public float ClimbLimitCos;
        public float FordDepthMax;
        public uint CargoWcid;

        // HBV1 v6: heavy tractor fifth-wheel & visual class
        public float FifthWheelOffsetY;
        public float FifthWheelOffsetZ;
        public byte LiveryId;
        public byte VehicleClass;
        public ushort Reserved4;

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
            p.Seats.Add(new VehicleSeatDef { Role = 0, Motion = MotionSitting, Offset = new Vector3(0f, -0.4f, 2.34f) });

            // Guns 0-5: three repeating crossbows in each wing (outboard → inboard on the left, inboard → outboard on the right),
            // 5 quarrels/s each (30/s together), 400 quarrels each, harmonized on a point 110 m ahead.
            var gunExt = new VehicleWeaponExt { MuzzleVelocity = 120f, Convergence = 110f };
            foreach (var (gx, gy, gz) in new[] { (-3.85f, 1.95f, 2.3575f), (-3.2f, 1.95f, 2.2719f), (-2.55f, 1.95f, 2.1863f), (2.55f, 1.95f, 2.1863f), (3.2f, 1.95f, 2.2719f), (3.85f, 1.95f, 2.3575f) })
                Weapon(p, KindCrossbow, 5f, 1.2, 140f, 9f, 400, new Vector3(gx, gy, gz), gunExt);
            // Rails 6-11: six wands under the outer wings, each launching one Lightning Bolt (Incantation, spell 4451); held, the
            // next rail fires every 0.3 s.
            var railExt = new VehicleWeaponExt { MuzzleVelocity = 60f, SpellId = 4451 };
            foreach (var (rx, ry, rz) in new[] { (-5.75f, 1.7455f, 2.3076f), (-5.1f, 1.7455f, 2.222f), (-4.45f, 1.7455f, 2.1365f), (4.45f, 1.7455f, 2.1365f), (5.1f, 1.7455f, 2.222f), (5.75f, 1.7455f, 2.3076f) })
                Weapon(p, KindMissile, 1f / 0.3f, 0, 600f, 0f, 1, new Vector3(rx, ry, rz), railExt);
            // Stations 12-14: the 2,000 lb bomb on the centreline (AN-M66 class: 907 kg, terminal ~300 m/s), two 1,000 lb bombs
            // under the wings (AN-M65 class: 454 kg, ~270 m/s). Damage = blast damage at the centre, Range = blast radius.
            Weapon(p, KindBomb, 0f, 0, 45f, 1200f, 1, new Vector3(0f, 0.35f, 1.3f), new VehicleWeaponExt { MassKg = 907f, DragTerminal = 300f });
            Weapon(p, KindBomb, 0f, 0, 32f, 700f, 1, new Vector3(-1.68f, 0.42f, 1.54f), new VehicleWeaponExt { MassKg = 454f, DragTerminal = 270f });
            Weapon(p, KindBomb, 0f, 0, 32f, 700f, 1, new Vector3(1.68f, 0.42f, 1.54f), new VehicleWeaponExt { MassKg = 454f, DragTerminal = 270f });

            // The airframe: retail parts in the vehicle frame (x right, y forward, z up; origin = the ground under the main wheels,
            // level). Generated by docs/vehicles-2026-11-01/airframe/hellcat.py (previews: airframe/*.png). The Gear parts are
            // authored for the taildragger's parked stance: capable clients tip the parked aircraft 11° tail-down about the
            // main wheels' contact line (the most forward Gear part), so the tail wheel touches the ground.
            Part(p, 0x02001888, 0f, -7.1f, 2.9f, 0.707107f, -0.707107f, 0f, 0f, 0.62f, VehiclePartRole.Static); // tailcone tip
            Part(p, 0x02001888, 0f, -6.6f, 2.87f, 0.707107f, -0.707107f, 0f, 0f, 0.8f, VehiclePartRole.Static); // tailcone aft
            Part(p, 0x02001888, 0f, -6f, 2.83f, 0.707107f, -0.707107f, 0f, 0f, 0.98f, VehiclePartRole.Static); // tailcone mid
            Part(p, 0x02001888, 0f, -5.25f, 2.79f, 0.707107f, -0.707107f, 0f, 0f, 1.16f, VehiclePartRole.Static); // rear fuselage aft
            Part(p, 0x02001888, 0f, -4.4f, 2.75f, 0.707107f, -0.707107f, 0f, 0f, 1.34f, VehiclePartRole.Static); // rear fuselage mid
            Part(p, 0x02001888, 0f, -3.45f, 2.72f, 0.707107f, -0.707107f, 0f, 0f, 1.5f, VehiclePartRole.Static); // rear fuselage fwd
            Part(p, 0x02001888, 0f, -2.4f, 2.7f, 0.707107f, -0.707107f, 0f, 0f, 1.62f, VehiclePartRole.Static); // mid fuselage aft
            Part(p, 0x02001888, 0f, -1.35f, 2.68f, 0.707107f, -0.707107f, 0f, 0f, 1.7f, VehiclePartRole.Static); // cockpit under-fuselage
            Part(p, 0x02001888, 0f, -0.2f, 2.68f, 0.707107f, -0.707107f, 0f, 0f, 1.76f, VehiclePartRole.Static); // cockpit forward fuselage
            Part(p, 0x02001888, 0f, 0.85f, 2.7f, 0.707107f, -0.707107f, 0f, 0f, 1.84f, VehiclePartRole.Static); // firewall fuselage
            Part(p, 0x02001888, 0f, -5.4f, 2.56f, 0.707107f, -0.707107f, 0f, 0f, 0.72f, VehiclePartRole.Static); // ventral tail strake barrel
            Part(p, 0x02001888, 0f, -4.5f, 2.44f, 0.707107f, -0.707107f, 0f, 0f, 0.92f, VehiclePartRole.Static); // ventral rear belly
            Part(p, 0x02001888, 0f, -3.5f, 2.32f, 0.707107f, -0.707107f, 0f, 0f, 1.12f, VehiclePartRole.Static); // ventral mid-aft belly
            Part(p, 0x02001888, 0f, -2.4f, 2.22f, 0.707107f, -0.707107f, 0f, 0f, 1.28f, VehiclePartRole.Static); // ventral mid belly
            Part(p, 0x02001888, 0f, -1.25f, 2.16f, 0.707107f, -0.707107f, 0f, 0f, 1.38f, VehiclePartRole.Static); // ventral cockpit belly
            Part(p, 0x02001888, 0f, -0.1f, 2.14f, 0.707107f, -0.707107f, 0f, 0f, 1.44f, VehiclePartRole.Static); // ventral wing-root belly
            Part(p, 0x02001888, 0f, 0.95f, 2.18f, 0.707107f, -0.707107f, 0f, 0f, 1.48f, VehiclePartRole.Static); // ventral forward belly
            Part(p, 0x02001888, 0f, -6.1f, 3.02f, 0.707107f, -0.707107f, 0f, 0f, 0.58f, VehiclePartRole.Static); // dorsal spine tail
            Part(p, 0x02001888, 0f, -5.35f, 3.1f, 0.707107f, -0.707107f, 0f, 0f, 0.76f, VehiclePartRole.Static); // dorsal spine aft
            Part(p, 0x02001888, 0f, -4.45f, 3.18f, 0.707107f, -0.707107f, 0f, 0f, 0.94f, VehiclePartRole.Static); // dorsal spine mid-aft
            Part(p, 0x02001888, 0f, -3.45f, 3.26f, 0.707107f, -0.707107f, 0f, 0f, 1.12f, VehiclePartRole.Static); // dorsal spine mid
            Part(p, 0x02001888, 0f, -2.35f, 3.34f, 0.707107f, -0.707107f, 0f, 0f, 1.28f, VehiclePartRole.Static); // dorsal spine fwd
            Part(p, 0x02001888, 0f, -1.45f, 3.38f, 0.707107f, -0.707107f, 0f, 0f, 1.36f, VehiclePartRole.Static); // dorsal turtledeck
            Part(p, 0x02000161, 0f, -5.3f, 3.16f, 0.998392f, 0.056693f, 0f, 0f, 1.22f, VehiclePartRole.Static); // dorsal turtledeck fairing
            Part(p, 0x02001975, 0f, -5.35f, 3.19f, 0.998392f, 0.056693f, 0f, 0f, 1.0736f, VehiclePartRole.Static); // dorsal armor spine plate
            Part(p, 0x02000161, 0f, -4.25f, 3.28f, 0.99824f, 0.059306f, 0f, 0f, 1.38f, VehiclePartRole.Static); // dorsal turtledeck fairing
            Part(p, 0x02001975, 0f, -4.3f, 3.31f, 0.99824f, 0.059306f, 0f, 0f, 1.2144f, VehiclePartRole.Static); // dorsal armor spine plate
            Part(p, 0x02000161, 0f, -3.1f, 3.41f, 0.998135f, 0.061049f, 0f, 0f, 1.54f, VehiclePartRole.Static); // dorsal turtledeck fairing
            Part(p, 0x02001975, 0f, -3.15f, 3.44f, 0.998135f, 0.061049f, 0f, 0f, 1.3552f, VehiclePartRole.Static); // dorsal armor spine plate
            Part(p, 0x02000161, 0f, -1.9f, 3.54f, 0.998392f, 0.056693f, 0f, 0f, 1.68f, VehiclePartRole.Static); // dorsal turtledeck fairing
            Part(p, 0x02001975, 0f, -1.95f, 3.57f, 0.998392f, 0.056693f, 0f, 0f, 1.4784f, VehiclePartRole.Static); // dorsal armor spine plate
            Part(p, 0x02000161, 0f, 1.25f, 3.34f, 0.999534f, -0.030539f, 0f, 0f, 1.72f, VehiclePartRole.Static); // dorsal turtledeck fairing
            Part(p, 0x02001975, 0f, 1.2f, 3.37f, 0.999534f, -0.030539f, 0f, 0f, 1.5136f, VehiclePartRole.Static); // dorsal armor spine plate
            Part(p, 0x02001523, -0.36f, -5.2f, 2.84f, 0.706292f, 0.033926f, -0.706292f, 0.033926f, 1.18f, VehiclePartRole.Static); // fuselage cheek armor
            Part(p, 0x02001523, -0.48f, -4f, 2.84f, 0.706562f, 0.027761f, -0.706562f, 0.027761f, 1.38f, VehiclePartRole.Static); // fuselage cheek armor
            Part(p, 0x02001523, -0.58f, -2.7f, 2.84f, 0.706864f, 0.01851f, -0.706864f, 0.01851f, 1.54f, VehiclePartRole.Static); // fuselage cheek armor
            Part(p, 0x02001523, -0.66f, -1.4f, 2.82f, 0.70708f, 0.006171f, -0.70708f, 0.006171f, 1.66f, VehiclePartRole.Static); // fuselage cheek armor
            Part(p, 0x02001523, -0.7f, -0.1f, 2.78f, 0.707107f, 0f, -0.707107f, 0f, 1.72f, VehiclePartRole.Static); // fuselage cheek armor
            Part(p, 0x02001523, -0.72f, 1.15f, 2.76f, 0.707046f, -0.009256f, -0.707046f, -0.009256f, 1.72f, VehiclePartRole.Static); // fuselage cheek armor
            Part(p, 0x02001523, 0.36f, -5.2f, 2.84f, 0.706292f, 0.033926f, 0.706292f, -0.033926f, 1.18f, VehiclePartRole.Static); // fuselage cheek armor
            Part(p, 0x02001523, 0.48f, -4f, 2.84f, 0.706562f, 0.027761f, 0.706562f, -0.027761f, 1.38f, VehiclePartRole.Static); // fuselage cheek armor
            Part(p, 0x02001523, 0.58f, -2.7f, 2.84f, 0.706864f, 0.01851f, 0.706864f, -0.01851f, 1.54f, VehiclePartRole.Static); // fuselage cheek armor
            Part(p, 0x02001523, 0.66f, -1.4f, 2.82f, 0.70708f, 0.006171f, 0.70708f, -0.006171f, 1.66f, VehiclePartRole.Static); // fuselage cheek armor
            Part(p, 0x02001523, 0.7f, -0.1f, 2.78f, 0.707107f, 0f, 0.707107f, 0f, 1.72f, VehiclePartRole.Static); // fuselage cheek armor
            Part(p, 0x02001523, 0.72f, 1.15f, 2.76f, 0.707046f, -0.009256f, 0.707046f, 0.009256f, 1.72f, VehiclePartRole.Static); // fuselage cheek armor
            Part(p, 0x020018C8, 0f, -5.85f, 2.9f, 0.707107f, -0.707107f, 0f, 0f, 1.05f, VehiclePartRole.Static); // fuselage gearknight frame ring
            Part(p, 0x020018C8, 0f, -3.6f, 2.86f, 0.707107f, -0.707107f, 0f, 0f, 1.48f, VehiclePartRole.Static); // fuselage gearknight frame ring
            Part(p, 0x020018C8, 0f, -1.25f, 2.8f, 0.707107f, -0.707107f, 0f, 0f, 1.76f, VehiclePartRole.Static); // fuselage gearknight frame ring
            Part(p, 0x020018C8, 0f, 0.85f, 2.76f, 0.707107f, -0.707107f, 0f, 0f, 1.88f, VehiclePartRole.Static); // fuselage gearknight frame ring
            Part(p, 0x0200188D, 0f, 2f, 2.7f, 0.707107f, -0.707107f, 0f, 0f, 2.22f, VehiclePartRole.Static); // main engine cowling
            Part(p, 0x0200188D, 0f, 2.38f, 2.7f, 0.707107f, -0.707107f, 0f, 0f, 2.12f, VehiclePartRole.Static); // forward engine cowling
            Part(p, 0x0200188D, 0f, 2.22f, 2.1f, 0.707107f, -0.707107f, 0f, 0f, 1.42f, VehiclePartRole.Static); // chin oil-cooler intake
            Part(p, 0x02001523, 0f, 2.85f, 1.66f, 0.994522f, -0.104528f, 0f, 0f, 1.35f, VehiclePartRole.Static); // chin scoop armor lip
            Part(p, 0x020018C8, 0f, 3.3f, 2.1f, 0.707107f, -0.707107f, 0f, 0f, 1.15f, VehiclePartRole.Static); // oil-cooler intake grille
            Part(p, 0x02001975, 0f, 3.05f, 3.58f, 0.99863f, -0.052336f, 0f, 0f, 1.48f, VehiclePartRole.Static); // cowl armor petal 0
            Part(p, 0x02001975, 0.5173f, 3.05f, 3.4119f, 0.949753f, -0.049774f, 0.308593f, 0.016173f, 1.48f, VehiclePartRole.Static); // cowl armor petal 1
            Part(p, 0x02001975, 0.8369f, 3.05f, 2.9719f, 0.807908f, -0.042341f, 0.58698f, 0.030762f, 1.48f, VehiclePartRole.Static); // cowl armor petal 2
            Part(p, 0x02001975, 0.8369f, 3.05f, 2.4281f, 0.58698f, -0.030762f, 0.807908f, 0.042341f, 1.48f, VehiclePartRole.Static); // cowl armor petal 3
            Part(p, 0x02001975, 0.5173f, 3.05f, 1.9881f, 0.308593f, -0.016173f, 0.949753f, 0.049774f, 1.48f, VehiclePartRole.Static); // cowl armor petal 4
            Part(p, 0x02001975, 0f, 3.05f, 1.82f, 0f, 0f, 0.99863f, 0.052336f, 1.48f, VehiclePartRole.Static); // cowl armor petal 5
            Part(p, 0x02001975, -0.5173f, 3.05f, 1.9881f, -0.308593f, 0.016173f, 0.949753f, 0.049774f, 1.48f, VehiclePartRole.Static); // cowl armor petal 6
            Part(p, 0x02001975, -0.8369f, 3.05f, 2.4281f, -0.58698f, 0.030762f, 0.807908f, 0.042341f, 1.48f, VehiclePartRole.Static); // cowl armor petal 7
            Part(p, 0x02001975, -0.8369f, 3.05f, 2.9719f, -0.807908f, 0.042341f, 0.58698f, 0.030762f, 1.48f, VehiclePartRole.Static); // cowl armor petal 8
            Part(p, 0x02001975, -0.5173f, 3.05f, 3.4119f, -0.949753f, 0.049774f, 0.308593f, 0.016173f, 1.48f, VehiclePartRole.Static); // cowl armor petal 9
            Part(p, 0x020018C8, 0f, 3.6f, 2.68f, 0.707107f, -0.707107f, 0f, 0f, 1.85f, VehiclePartRole.Static); // R-2800 crankcase reduction gear
            Part(p, 0x020018C8, 0f, 3.72f, 2.68f, 0.707107f, -0.707107f, 0f, 0f, 1.32f, VehiclePartRole.Static); // R-2800 front cam ring
            Part(p, 0x0200188D, 0f, 3.38f, 2.92f, 1f, 0f, 0f, 0f, 0.78f, VehiclePartRole.Static); // radial cylinder 0
            Part(p, 0x0200188D, 0.1543f, 3.38f, 2.8639f, 0.939693f, 0f, 0.34202f, 0f, 0.78f, VehiclePartRole.Static); // radial cylinder 1
            Part(p, 0x0200188D, 0.2364f, 3.38f, 2.7217f, 0.766044f, 0f, 0.642788f, 0f, 0.78f, VehiclePartRole.Static); // radial cylinder 2
            Part(p, 0x0200188D, 0.2078f, 3.38f, 2.56f, 0.5f, 0f, 0.866025f, 0f, 0.78f, VehiclePartRole.Static); // radial cylinder 3
            Part(p, 0x0200188D, 0.0821f, 3.38f, 2.4545f, 0.173648f, 0f, 0.984808f, 0f, 0.78f, VehiclePartRole.Static); // radial cylinder 4
            Part(p, 0x0200188D, -0.0821f, 3.38f, 2.4545f, -0.173648f, 0f, 0.984808f, 0f, 0.78f, VehiclePartRole.Static); // radial cylinder 5
            Part(p, 0x0200188D, -0.2078f, 3.38f, 2.56f, -0.5f, 0f, 0.866025f, 0f, 0.78f, VehiclePartRole.Static); // radial cylinder 6
            Part(p, 0x0200188D, -0.2364f, 3.38f, 2.7217f, -0.766044f, 0f, 0.642788f, 0f, 0.78f, VehiclePartRole.Static); // radial cylinder 7
            Part(p, 0x0200188D, -0.1543f, 3.38f, 2.8639f, -0.939693f, 0f, 0.34202f, 0f, 0.78f, VehiclePartRole.Static); // radial cylinder 8
            Part(p, 0x020000A8, -0.78f, 1.85f, 2.5f, 0.701057f, -0.701057f, -0.092296f, 0.092296f, 0.95f, VehiclePartRole.Static); // supercharger manifold
            Part(p, 0x0200013D, -0.72f, 1.55f, 2.6f, 0.974425f, 0.085251f, -0.018121f, 0.207121f, 0.52f, VehiclePartRole.Static); // exhaust stack 0
            Part(p, 0x0200013D, -0.72f, 1.85f, 2.5f, 0.974425f, 0.085251f, -0.018121f, 0.207121f, 0.52f, VehiclePartRole.Static); // exhaust stack 1
            Part(p, 0x0200013D, -0.72f, 2.15f, 2.4f, 0.974425f, 0.085251f, -0.018121f, 0.207121f, 0.52f, VehiclePartRole.Static); // exhaust stack 2
            Part(p, 0x020000A8, 0.78f, 1.85f, 2.5f, 0.701057f, -0.701057f, 0.092296f, -0.092296f, 0.95f, VehiclePartRole.Static); // supercharger manifold
            Part(p, 0x0200013D, 0.72f, 1.55f, 2.6f, 0.974425f, 0.085251f, 0.018121f, -0.207121f, 0.52f, VehiclePartRole.Static); // exhaust stack 0
            Part(p, 0x0200013D, 0.72f, 1.85f, 2.5f, 0.974425f, 0.085251f, 0.018121f, -0.207121f, 0.52f, VehiclePartRole.Static); // exhaust stack 1
            Part(p, 0x0200013D, 0.72f, 2.15f, 2.4f, 0.974425f, 0.085251f, 0.018121f, -0.207121f, 0.52f, VehiclePartRole.Static); // exhaust stack 2
            Part(p, 0x02000162, 0f, 3.84f, 2.68f, 0.707107f, -0.707107f, 0f, 0f, 1.32f, VehiclePartRole.Propeller); // spinner base dome
            Part(p, 0x020018C8, 0f, 3.84f, 2.68f, 0.707107f, -0.707107f, 0f, 0f, 1.38f, VehiclePartRole.Propeller); // spinner pitch-gear collar
            Part(p, 0x0200188D, 0f, 3.76f, 2.68f, 0.707107f, -0.707107f, 0f, 0f, 0.82f, VehiclePartRole.Propeller); // spinner core cone
            Part(p, 0x02000162, 0f, 4.2f, 2.68f, 0.707107f, -0.707107f, 0f, 0f, 0.88f, VehiclePartRole.Propeller); // spinner forward cone
            Part(p, 0x02000162, 0f, 4.36f, 2.68f, 0.707107f, -0.707107f, 0f, 0f, 0.52f, VehiclePartRole.Propeller); // spinner tip cap
            Part(p, 0x02001916, 0f, 3.84f, 2.68f, 0.694115f, 0.694115f, 0.134922f, 0.134922f, 1.42f, VehiclePartRole.Propeller); // prop main blade 0
            Part(p, 0x0200130B, 0f, 3.84f, 2.68f, 0.688984f, 0.688984f, 0.159064f, 0.159064f, 1.48f, VehiclePartRole.Propeller); // prop blade cuff 0
            Part(p, 0x02001916, 0f, 3.84f, 2.68f, 0.395409f, 0.586218f, 0.586218f, -0.395409f, 1.42f, VehiclePartRole.Propeller); // prop main blade 1
            Part(p, 0x0200130B, 0f, 3.84f, 2.68f, 0.37471f, 0.599661f, 0.599661f, -0.37471f, 1.48f, VehiclePartRole.Propeller); // prop blade cuff 1
            Part(p, 0x02001916, 0f, 3.84f, 2.68f, -0.134922f, 0.134922f, 0.694115f, -0.694115f, 1.42f, VehiclePartRole.Propeller); // prop main blade 2
            Part(p, 0x0200130B, 0f, 3.84f, 2.68f, -0.159064f, 0.159064f, 0.688984f, -0.688984f, 1.48f, VehiclePartRole.Propeller); // prop blade cuff 2
            Part(p, 0x02001916, 0f, 3.84f, 2.68f, -0.586218f, -0.395409f, 0.395409f, -0.586218f, 1.42f, VehiclePartRole.Propeller); // prop main blade 3
            Part(p, 0x0200130B, 0f, 3.84f, 2.68f, -0.599661f, -0.37471f, 0.37471f, -0.599661f, 1.48f, VehiclePartRole.Propeller); // prop blade cuff 3
            Part(p, 0x0200043C, 0f, -0.35f, 2.08f, 1f, 0f, 0f, 0f, 1.02f, VehiclePartRole.Static); // cockpit armored tub
            Part(p, 0x02001523, 0f, -1.1f, 3.5f, 0.75471f, -0.656059f, 0f, 0f, 1.22f, VehiclePartRole.Static); // cockpit armor bulkhead
            Part(p, 0x020018C8, 0f, -1.03f, 3.76f, 0.707107f, -0.707107f, 0f, 0f, 0.92f, VehiclePartRole.Static); // cockpit headrest ring
            Part(p, 0x02001858, -0.64f, -0.33f, 3.24f, 0.707107f, 0f, -0.707107f, 0f, 1.45f, VehiclePartRole.Static); // cockpit side coaming
            Part(p, 0x02001523, -0.56f, -1f, 3.44f, 0.706138f, -0.037007f, -0.706138f, 0.037007f, 1.15f, VehiclePartRole.Static); // cockpit rear quarter armor
            Part(p, 0x02001858, 0.64f, -0.33f, 3.24f, 0.707107f, 0f, 0.707107f, 0f, 1.45f, VehiclePartRole.Static); // cockpit side coaming
            Part(p, 0x02001523, 0.56f, -1f, 3.44f, 0.706138f, -0.037007f, 0.706138f, -0.037007f, 1.15f, VehiclePartRole.Static); // cockpit rear quarter armor
            Part(p, 0x02001975, 0f, 0.5f, 3.4f, 0.992546f, 0.121869f, 0f, 0f, 1.32f, VehiclePartRole.Static); // forward anti-glare coaming
            Part(p, 0x020018C8, 0f, 0.23f, 3.56f, 0.707107f, -0.707107f, 0f, 0f, 0.36f, VehiclePartRole.Static); // reflector gunsight ring
            Part(p, 0x020018C8, 0f, 0.27f, 3.14f, 0.707107f, -0.707107f, 0f, 0f, 0.68f, VehiclePartRole.Static); // instrument console
            Part(p, 0x020004B5, 0f, -0.1f, 2.63f, 1f, 0f, 0f, 0f, 0.85f, VehiclePartRole.Static); // control stick
            Part(p, 0x0200013D, -0.34f, 0.07f, 4.04f, 0.928466f, -0.356405f, 0.097586f, 0.03746f, 0.54f, VehiclePartRole.Canopy); // windscreen pillar
            Part(p, 0x0200013D, -0.3f, 0f, 4.12f, 0.995134f, 0.069587f, 0.069587f, -0.004866f, 0.78f, VehiclePartRole.Canopy); // canopy upper rail
            Part(p, 0x0200013D, -0.52f, -0.03f, 3.64f, 0.999048f, 0.043619f, 0f, 0f, 0.78f, VehiclePartRole.Canopy); // canopy waist rail
            Part(p, 0x0200013D, 0.34f, 0.07f, 4.04f, 0.928466f, -0.356405f, -0.097586f, -0.03746f, 0.54f, VehiclePartRole.Canopy); // windscreen pillar
            Part(p, 0x0200013D, 0.3f, 0f, 4.12f, 0.995134f, 0.069587f, -0.069587f, 0.004866f, 0.78f, VehiclePartRole.Canopy); // canopy upper rail
            Part(p, 0x0200013D, 0.52f, -0.03f, 3.64f, 0.999048f, 0.043619f, 0f, 0f, 0.78f, VehiclePartRole.Canopy); // canopy waist rail
            Part(p, 0x0200013D, 0f, 0f, 4.2f, 0.996917f, 0.078459f, 0f, 0f, 0.8f, VehiclePartRole.Canopy); // canopy dorsal rail
            Part(p, 0x02001858, 0f, 0.27f, 3.72f, 0.951057f, -0.309017f, 0f, 0f, 0.92f, VehiclePartRole.Canopy); // windscreen armored brow
            Part(p, 0x02001523, 1.15f, 0.8f, 2.26f, 0.994181f, 0.026034f, -0.104493f, -0.002736f, 1.65f, VehiclePartRole.Static); // wing root upper fillet
            Part(p, 0x02001523, 1.15f, 0f, 2.22f, 0.996043f, -0.017386f, -0.087142f, 0.001521f, 1.55f, VehiclePartRole.Static); // wing root trailing fillet
            Part(p, 0x02000161, 2.0286f, 0.89f, 2.15f, 0.706999f, 0.012341f, 0.012341f, -0.706999f, 2.15f, VehiclePartRole.Static); // inner wing fwd upper
            Part(p, 0x02000161, 1.9931f, 0.85f, 2.04f, 0.707046f, -0.009256f, -0.009256f, -0.707046f, 2.1f, VehiclePartRole.Static); // inner wing fwd lower
            Part(p, 0x02000161, 2.0286f, 0.17f, 2.14f, 0.706999f, -0.012341f, -0.012341f, -0.706999f, 2.15f, VehiclePartRole.Static); // inner wing aft upper
            Part(p, 0x02000161, 1.9931f, 0.15f, 2.04f, 0.70708f, 0.006171f, 0.006171f, -0.70708f, 2.1f, VehiclePartRole.Static); // inner wing aft lower
            Part(p, 0x02001975, 2.0364f, 0.53f, 2.19f, 0.707107f, 0f, 0f, -0.707107f, 1.95f, VehiclePartRole.Static); // inner wing armor walk
            Part(p, 0x020018C8, 2.35f, 0.53f, 2.08f, 0.707107f, 0f, 0.707107f, 0f, 0.92f, VehiclePartRole.Static); // wing fold knuckle rib
            Part(p, 0x02000161, 4.063f, 0.83f, 2.22f, 0.706138f, 0.055479f, -0.037007f, -0.704927f, 2.55f, VehiclePartRole.Static); // mid wing fwd upper
            Part(p, 0x02000161, 4.0275f, 0.8f, 2.13f, 0.704927f, 0.037007f, -0.055479f, -0.706138f, 2.5f, VehiclePartRole.Static); // mid wing fwd lower
            Part(p, 0x02000161, 4.063f, 0.17f, 2.21f, 0.704678f, 0.033926f, -0.058554f, -0.706292f, 2.55f, VehiclePartRole.Static); // mid wing aft upper
            Part(p, 0x02000161, 4.0275f, 0.15f, 2.13f, 0.70597f, 0.052403f, -0.040088f, -0.705162f, 2.5f, VehiclePartRole.Static); // mid wing aft lower
            Part(p, 0x02001975, 4.0209f, 0.51f, 2.26f, 0.705593f, 0.046247f, -0.046247f, -0.705593f, 2.35f, VehiclePartRole.Static); // mid wing dorsal armor
            Part(p, 0x02000161, 6.0995f, 0.73f, 2.4865f, 0.706138f, 0.055479f, -0.037007f, -0.704927f, 2.32f, VehiclePartRole.Static); // outer wing fwd upper
            Part(p, 0x02000161, 6.0711f, 0.7f, 2.4165f, 0.705162f, 0.040088f, -0.052403f, -0.70597f, 2.28f, VehiclePartRole.Static); // outer wing fwd lower
            Part(p, 0x02000161, 6.0995f, 0.21f, 2.4765f, 0.704678f, 0.033926f, -0.058554f, -0.706292f, 2.32f, VehiclePartRole.Static); // outer wing aft upper
            Part(p, 0x02001858, 6.1142f, 0.47f, 2.5265f, 0.705593f, 0.046247f, -0.046247f, -0.705593f, 2.2f, VehiclePartRole.Static); // outer wing trim skin
            Part(p, 0x0200013D, 3.8f, 0.77f, 2.2909f, 0.705593f, 0.046247f, -0.046247f, -0.705593f, 2.1f, VehiclePartRole.Static); // main front wing spar
            Part(p, 0x0200013D, 3.8f, 0.23f, 2.2909f, 0.705593f, 0.046247f, -0.046247f, -0.705593f, 2.1f, VehiclePartRole.Static); // main rear wing spar
            Part(p, 0x02001975, 2.202f, -0.17f, 2.06f, 0.705384f, -0.049325f, -0.049325f, -0.705384f, 1.55f, VehiclePartRole.Static); // inboard slotted flap
            Part(p, 0x02001975, 3.8942f, -0.13f, 2.1919f, 0.702205f, 0.009256f, -0.083111f, -0.707046f, 1.75f, VehiclePartRole.Static); // mid slotted flap
            Part(p, 0x02001858, 5.9654f, -0.03f, 2.4884f, 0.70414f, 0.027761f, -0.064701f, -0.706562f, 1.85f, VehiclePartRole.Static); // aileron
            Part(p, 0x02000164, 6.8662f, 0.49f, 2.7979f, 0.705593f, -0.046247f, -0.046247f, 0.705593f, 1.78f, VehiclePartRole.Static); // wing tip main
            Part(p, 0x02001858, 6.7558f, 0.51f, 2.8379f, 0.705593f, -0.046247f, -0.046247f, 0.705593f, 1.45f, VehiclePartRole.Static); // wing tip trim
            Part(p, 0x0200054D, 6.8854f, 1.1f, 2.7779f, 1f, 0f, 0f, 0f, 0.68f, VehiclePartRole.Static); // wingtip pitot tube
            Part(p, 0x02001523, -1.15f, 0.8f, 2.26f, 0.994181f, 0.026034f, 0.104493f, 0.002736f, 1.65f, VehiclePartRole.Static); // wing root upper fillet
            Part(p, 0x02001523, -1.15f, 0f, 2.22f, 0.996043f, -0.017386f, 0.087142f, -0.001521f, 1.55f, VehiclePartRole.Static); // wing root trailing fillet
            Part(p, 0x02000161, -2.0286f, 0.89f, 2.15f, 0.706999f, 0.012341f, -0.012341f, 0.706999f, 2.15f, VehiclePartRole.Static); // inner wing fwd upper
            Part(p, 0x02000161, -1.9931f, 0.85f, 2.04f, 0.707046f, -0.009256f, 0.009256f, 0.707046f, 2.1f, VehiclePartRole.Static); // inner wing fwd lower
            Part(p, 0x02000161, -2.0286f, 0.17f, 2.14f, 0.706999f, -0.012341f, 0.012341f, 0.706999f, 2.15f, VehiclePartRole.Static); // inner wing aft upper
            Part(p, 0x02000161, -1.9931f, 0.15f, 2.04f, 0.70708f, 0.006171f, -0.006171f, 0.70708f, 2.1f, VehiclePartRole.Static); // inner wing aft lower
            Part(p, 0x02001975, -2.0364f, 0.53f, 2.19f, 0.707107f, 0f, 0f, 0.707107f, 1.95f, VehiclePartRole.Static); // inner wing armor walk
            Part(p, 0x020018C8, -2.35f, 0.53f, 2.08f, 0.707107f, 0f, -0.707107f, 0f, 0.92f, VehiclePartRole.Static); // wing fold knuckle rib
            Part(p, 0x02000161, -4.063f, 0.83f, 2.22f, 0.706138f, 0.055479f, 0.037007f, 0.704927f, 2.55f, VehiclePartRole.Static); // mid wing fwd upper
            Part(p, 0x02000161, -4.0275f, 0.8f, 2.13f, 0.704927f, 0.037007f, 0.055479f, 0.706138f, 2.5f, VehiclePartRole.Static); // mid wing fwd lower
            Part(p, 0x02000161, -4.063f, 0.17f, 2.21f, 0.704678f, 0.033926f, 0.058554f, 0.706292f, 2.55f, VehiclePartRole.Static); // mid wing aft upper
            Part(p, 0x02000161, -4.0275f, 0.15f, 2.13f, 0.70597f, 0.052403f, 0.040088f, 0.705162f, 2.5f, VehiclePartRole.Static); // mid wing aft lower
            Part(p, 0x02001975, -4.0209f, 0.51f, 2.26f, 0.705593f, 0.046247f, 0.046247f, 0.705593f, 2.35f, VehiclePartRole.Static); // mid wing dorsal armor
            Part(p, 0x02000161, -6.0995f, 0.73f, 2.4865f, 0.706138f, 0.055479f, 0.037007f, 0.704927f, 2.32f, VehiclePartRole.Static); // outer wing fwd upper
            Part(p, 0x02000161, -6.0711f, 0.7f, 2.4165f, 0.705162f, 0.040088f, 0.052403f, 0.70597f, 2.28f, VehiclePartRole.Static); // outer wing fwd lower
            Part(p, 0x02000161, -6.0995f, 0.21f, 2.4765f, 0.704678f, 0.033926f, 0.058554f, 0.706292f, 2.32f, VehiclePartRole.Static); // outer wing aft upper
            Part(p, 0x02001858, -6.1142f, 0.47f, 2.5265f, 0.705593f, 0.046247f, 0.046247f, 0.705593f, 2.2f, VehiclePartRole.Static); // outer wing trim skin
            Part(p, 0x0200013D, -3.8f, 0.77f, 2.2909f, 0.705593f, 0.046247f, 0.046247f, 0.705593f, 2.1f, VehiclePartRole.Static); // main front wing spar
            Part(p, 0x0200013D, -3.8f, 0.23f, 2.2909f, 0.705593f, 0.046247f, 0.046247f, 0.705593f, 2.1f, VehiclePartRole.Static); // main rear wing spar
            Part(p, 0x02001975, -2.202f, -0.17f, 2.06f, 0.705384f, -0.049325f, 0.049325f, 0.705384f, 1.55f, VehiclePartRole.Static); // inboard slotted flap
            Part(p, 0x02001975, -3.8942f, -0.13f, 2.1919f, 0.702205f, 0.009256f, 0.083111f, 0.707046f, 1.75f, VehiclePartRole.Static); // mid slotted flap
            Part(p, 0x02001858, -5.9654f, -0.03f, 2.4884f, 0.70414f, 0.027761f, 0.064701f, 0.706562f, 1.85f, VehiclePartRole.Static); // aileron
            Part(p, 0x02000164, -6.8662f, 0.49f, 2.7979f, 0.705593f, -0.046247f, 0.046247f, -0.705593f, 1.78f, VehiclePartRole.Static); // wing tip main
            Part(p, 0x02001858, -6.7558f, 0.51f, 2.8379f, 0.705593f, -0.046247f, 0.046247f, -0.705593f, 1.45f, VehiclePartRole.Static); // wing tip trim
            Part(p, 0x0200054D, -6.8854f, 1.1f, 2.7779f, 1f, 0f, 0f, 0f, 0.68f, VehiclePartRole.Static); // wingtip pitot tube
            Part(p, 0x02001975, 1.282f, -6.13f, 2.94f, 0.707107f, 0f, 0f, -0.707107f, 1.55f, VehiclePartRole.Static); // tailplane inboard
            Part(p, 0x02000164, 1.6219f, -6.25f, 2.92f, 0.707107f, 0f, 0f, 0.707107f, 1.95f, VehiclePartRole.Static); // tailplane tip
            Part(p, 0x02001858, 1.44f, -6.43f, 2.95f, 0.707107f, 0f, 0f, 0.707107f, 1.45f, VehiclePartRole.Static); // elevator trim
            Part(p, 0x0200013D, 0.85f, -6.2f, 2.66f, 0.698401f, 0.110616f, -0.110616f, -0.698401f, 0.72f, VehiclePartRole.Static); // tailplane brace strut
            Part(p, 0x02001975, -1.282f, -6.13f, 2.94f, 0.707107f, 0f, 0f, 0.707107f, 1.55f, VehiclePartRole.Static); // tailplane inboard
            Part(p, 0x02000164, -1.6219f, -6.25f, 2.92f, 0.707107f, 0f, 0f, -0.707107f, 1.95f, VehiclePartRole.Static); // tailplane tip
            Part(p, 0x02001858, -1.44f, -6.43f, 2.95f, 0.707107f, 0f, 0f, -0.707107f, 1.45f, VehiclePartRole.Static); // elevator trim
            Part(p, 0x0200013D, -0.85f, -6.2f, 2.66f, 0.698401f, 0.110616f, 0.110616f, 0.698401f, 0.72f, VehiclePartRole.Static); // tailplane brace strut
            Part(p, 0x02000164, 0f, -6.57f, 3.26f, -0.073913f, 0.703233f, -0.073913f, 0.703233f, 2.15f, VehiclePartRole.Static); // dorsal fin strake
            Part(p, 0x02000164, 0f, -6.3f, 3.1f, -0.435338f, 0.557208f, -0.435338f, 0.557208f, 2.55f, VehiclePartRole.Static); // vertical fin main
            Part(p, 0x02001975, 0f, -6.67f, 3.2f, -0.463904f, 0.53366f, -0.463904f, 0.53366f, 2.15f, VehiclePartRole.Static); // rudder surface
            Part(p, 0x02001858, 0f, -6.77f, 3.56f, -0.473147f, 0.525483f, -0.473147f, 0.525483f, 1.55f, VehiclePartRole.Static); // rudder trim tab
            Part(p, 0x02000164, 0f, -6.1f, 2.63f, 0.379928f, 0.596368f, 0.379928f, 0.596368f, 1.15f, VehiclePartRole.Static); // ventral tail bumper
            Part(p, 0x0200054D, 0f, -6.6f, 2.46f, 0.981627f, 0.190809f, 0f, 0f, 0.72f, VehiclePartRole.Static); // carrier arrestor hook
            Part(p, 0x0200054D, 0f, -2.05f, 3.73f, 0.788011f, 0.615661f, 0f, 0f, 0.78f, VehiclePartRole.Static); // forward dorsal radio mast
            Part(p, 0x0200054D, 0f, -6.4f, 4.13f, 0.788011f, 0.615661f, 0f, 0f, 0.52f, VehiclePartRole.Static); // fin tip antenna
            Part(p, 0x02001958, -3.85f, 1.21f, 2.3375f, 0f, 0f, 0f, 1f, 1.05f, VehiclePartRole.Static); // gun 0 gearknight housing
            Part(p, 0x02000874, -3.85f, 1.43f, 2.3575f, 0.707107f, 0f, 0f, -0.707107f, 0.78f, VehiclePartRole.Static); // gun 0 barrel
            Part(p, 0x02001958, -3.2f, 1.21f, 2.2519f, 0f, 0f, 0f, 1f, 1.05f, VehiclePartRole.Static); // gun 1 gearknight housing
            Part(p, 0x02000874, -3.2f, 1.43f, 2.2719f, 0.707107f, 0f, 0f, -0.707107f, 0.78f, VehiclePartRole.Static); // gun 1 barrel
            Part(p, 0x02001958, -2.55f, 1.21f, 2.1663f, 0f, 0f, 0f, 1f, 1.05f, VehiclePartRole.Static); // gun 2 gearknight housing
            Part(p, 0x02000874, -2.55f, 1.43f, 2.1863f, 0.707107f, 0f, 0f, -0.707107f, 0.78f, VehiclePartRole.Static); // gun 2 barrel
            Part(p, 0x02001958, 2.55f, 1.21f, 2.1663f, 0f, 0f, 0f, 1f, 1.05f, VehiclePartRole.Static); // gun 3 gearknight housing
            Part(p, 0x02000874, 2.55f, 1.43f, 2.1863f, 0.707107f, 0f, 0f, -0.707107f, 0.78f, VehiclePartRole.Static); // gun 3 barrel
            Part(p, 0x02001958, 3.2f, 1.21f, 2.2519f, 0f, 0f, 0f, 1f, 1.05f, VehiclePartRole.Static); // gun 4 gearknight housing
            Part(p, 0x02000874, 3.2f, 1.43f, 2.2719f, 0.707107f, 0f, 0f, -0.707107f, 0.78f, VehiclePartRole.Static); // gun 4 barrel
            Part(p, 0x02001958, 3.85f, 1.21f, 2.3375f, 0f, 0f, 0f, 1f, 1.05f, VehiclePartRole.Static); // gun 5 gearknight housing
            Part(p, 0x02000874, 3.85f, 1.43f, 2.3575f, 0.707107f, 0f, 0f, -0.707107f, 0.78f, VehiclePartRole.Static); // gun 5 barrel
            Part(p, 0x02000164, -5.75f, 0.35f, 2.4476f, -0.5f, -0.5f, -0.5f, -0.5f, 0.58f, VehiclePartRole.Static); // rail 6 pylon
            Part(p, 0x0200017C, -5.75f, 0.4f, 2.3076f, 1f, 0f, 0f, 0f, 2.05f, Ordnance(6)); // lightning rail 6 (wand)
            Part(p, 0x0200054D, -5.75f, 0.55f, 2.3176f, 1f, 0f, 0f, 0f, 0.58f, Ordnance(6)); // lightning rail 6 body
            Part(p, 0x02000164, -5.1f, 0.35f, 2.362f, -0.5f, -0.5f, -0.5f, -0.5f, 0.58f, VehiclePartRole.Static); // rail 7 pylon
            Part(p, 0x0200017C, -5.1f, 0.4f, 2.222f, 1f, 0f, 0f, 0f, 2.05f, Ordnance(7)); // lightning rail 7 (wand)
            Part(p, 0x0200054D, -5.1f, 0.55f, 2.232f, 1f, 0f, 0f, 0f, 0.58f, Ordnance(7)); // lightning rail 7 body
            Part(p, 0x02000164, -4.45f, 0.35f, 2.2765f, -0.5f, -0.5f, -0.5f, -0.5f, 0.58f, VehiclePartRole.Static); // rail 8 pylon
            Part(p, 0x0200017C, -4.45f, 0.4f, 2.1365f, 1f, 0f, 0f, 0f, 2.05f, Ordnance(8)); // lightning rail 8 (wand)
            Part(p, 0x0200054D, -4.45f, 0.55f, 2.1465f, 1f, 0f, 0f, 0f, 0.58f, Ordnance(8)); // lightning rail 8 body
            Part(p, 0x02000164, 4.45f, 0.35f, 2.2765f, -0.5f, -0.5f, -0.5f, -0.5f, 0.58f, VehiclePartRole.Static); // rail 9 pylon
            Part(p, 0x0200017C, 4.45f, 0.4f, 2.1365f, 1f, 0f, 0f, 0f, 2.05f, Ordnance(9)); // lightning rail 9 (wand)
            Part(p, 0x0200054D, 4.45f, 0.55f, 2.1465f, 1f, 0f, 0f, 0f, 0.58f, Ordnance(9)); // lightning rail 9 body
            Part(p, 0x02000164, 5.1f, 0.35f, 2.362f, -0.5f, -0.5f, -0.5f, -0.5f, 0.58f, VehiclePartRole.Static); // rail 10 pylon
            Part(p, 0x0200017C, 5.1f, 0.4f, 2.222f, 1f, 0f, 0f, 0f, 2.05f, Ordnance(10)); // lightning rail 10 (wand)
            Part(p, 0x0200054D, 5.1f, 0.55f, 2.232f, 1f, 0f, 0f, 0f, 0.58f, Ordnance(10)); // lightning rail 10 body
            Part(p, 0x02000164, 5.75f, 0.35f, 2.4476f, -0.5f, -0.5f, -0.5f, -0.5f, 0.58f, VehiclePartRole.Static); // rail 11 pylon
            Part(p, 0x0200017C, 5.75f, 0.4f, 2.3076f, 1f, 0f, 0f, 0f, 2.05f, Ordnance(11)); // lightning rail 11 (wand)
            Part(p, 0x0200054D, 5.75f, 0.55f, 2.3176f, 1f, 0f, 0f, 0f, 0.58f, Ordnance(11)); // lightning rail 11 body
            Part(p, 0x0200013D, -0.26f, 0.35f, 1.86f, 0.694115f, 0.694115f, -0.134922f, 0.134922f, 0.42f, VehiclePartRole.Static); // centreline bomb sway brace
            Part(p, 0x0200013D, 0.26f, 0.35f, 1.86f, 0.694115f, 0.694115f, 0.134922f, -0.134922f, 0.42f, VehiclePartRole.Static); // centreline bomb sway brace
            Part(p, 0x0200188D, 0f, -0.1288f, 1.3f, 0.707107f, -0.707107f, 0f, 0f, 1.26f, Ordnance(12)); // 2000 lb bomb (centreline) body
            Part(p, 0x020014F6, 0f, -0.5068f, 1.3f, 0.707107f, -0.707107f, 0f, 0f, 1.0332f, Ordnance(12)); // 2000 lb bomb (centreline) aft cone
            Part(p, 0x02000162, 0f, 0.8792f, 1.3f, 0.707107f, -0.707107f, 0f, 0f, 1.1088f, Ordnance(12)); // 2000 lb bomb (centreline) nose dome
            Part(p, 0x020018C8, 0f, 0.8036f, 1.3f, 0.707107f, -0.707107f, 0f, 0f, 1.071f, Ordnance(12)); // 2000 lb bomb (centreline) fuse ring
            Part(p, 0x020018C8, 0f, -0.1792f, 1.3f, 0.707107f, -0.707107f, 0f, 0f, 1.1592f, Ordnance(12)); // 2000 lb bomb (centreline) tail ring
            Part(p, 0x02000164, 0f, -0.2548f, 1.3f, 0.270598f, 0.270598f, -0.653281f, 0.653281f, 0.6048f, Ordnance(12)); // 2000 lb bomb (centreline) fin
            Part(p, 0x02000164, 0f, -0.2548f, 1.3f, 0.653281f, 0.653281f, -0.270598f, 0.270598f, 0.6048f, Ordnance(12)); // 2000 lb bomb (centreline) fin
            Part(p, 0x02000164, 0f, -0.2548f, 1.3f, 0.653281f, 0.653281f, 0.270598f, -0.270598f, 0.6048f, Ordnance(12)); // 2000 lb bomb (centreline) fin
            Part(p, 0x02000164, 0f, -0.2548f, 1.3f, 0.270598f, 0.270598f, 0.653281f, -0.653281f, 0.6048f, Ordnance(12)); // 2000 lb bomb (centreline) fin
            Part(p, 0x02000164, -1.68f, 0.32f, 1.94f, -0.5f, -0.5f, -0.5f, -0.5f, 0.82f, VehiclePartRole.Static); // wing bomb 13 pylon
            Part(p, 0x0200188D, -1.68f, 0.0476f, 1.54f, 0.707107f, -0.707107f, 0f, 0f, 0.98f, Ordnance(13)); // 1000 lb bomb (wing) body
            Part(p, 0x020014F6, -1.68f, -0.2464f, 1.54f, 0.707107f, -0.707107f, 0f, 0f, 0.8036f, Ordnance(13)); // 1000 lb bomb (wing) aft cone
            Part(p, 0x02000162, -1.68f, 0.8316f, 1.54f, 0.707107f, -0.707107f, 0f, 0f, 0.8624f, Ordnance(13)); // 1000 lb bomb (wing) nose dome
            Part(p, 0x020018C8, -1.68f, 0.7728f, 1.54f, 0.707107f, -0.707107f, 0f, 0f, 0.833f, Ordnance(13)); // 1000 lb bomb (wing) fuse ring
            Part(p, 0x020018C8, -1.68f, 0.0084f, 1.54f, 0.707107f, -0.707107f, 0f, 0f, 0.9016f, Ordnance(13)); // 1000 lb bomb (wing) tail ring
            Part(p, 0x02000164, -1.68f, -0.0504f, 1.54f, 0.270598f, 0.270598f, -0.653281f, 0.653281f, 0.4704f, Ordnance(13)); // 1000 lb bomb (wing) fin
            Part(p, 0x02000164, -1.68f, -0.0504f, 1.54f, 0.653281f, 0.653281f, -0.270598f, 0.270598f, 0.4704f, Ordnance(13)); // 1000 lb bomb (wing) fin
            Part(p, 0x02000164, -1.68f, -0.0504f, 1.54f, 0.653281f, 0.653281f, 0.270598f, -0.270598f, 0.4704f, Ordnance(13)); // 1000 lb bomb (wing) fin
            Part(p, 0x02000164, -1.68f, -0.0504f, 1.54f, 0.270598f, 0.270598f, 0.653281f, -0.653281f, 0.4704f, Ordnance(13)); // 1000 lb bomb (wing) fin
            Part(p, 0x02000164, 1.68f, 0.32f, 1.94f, -0.5f, -0.5f, -0.5f, -0.5f, 0.82f, VehiclePartRole.Static); // wing bomb 14 pylon
            Part(p, 0x0200188D, 1.68f, 0.0476f, 1.54f, 0.707107f, -0.707107f, 0f, 0f, 0.98f, Ordnance(14)); // 1000 lb bomb (wing) body
            Part(p, 0x020014F6, 1.68f, -0.2464f, 1.54f, 0.707107f, -0.707107f, 0f, 0f, 0.8036f, Ordnance(14)); // 1000 lb bomb (wing) aft cone
            Part(p, 0x02000162, 1.68f, 0.8316f, 1.54f, 0.707107f, -0.707107f, 0f, 0f, 0.8624f, Ordnance(14)); // 1000 lb bomb (wing) nose dome
            Part(p, 0x020018C8, 1.68f, 0.7728f, 1.54f, 0.707107f, -0.707107f, 0f, 0f, 0.833f, Ordnance(14)); // 1000 lb bomb (wing) fuse ring
            Part(p, 0x020018C8, 1.68f, 0.0084f, 1.54f, 0.707107f, -0.707107f, 0f, 0f, 0.9016f, Ordnance(14)); // 1000 lb bomb (wing) tail ring
            Part(p, 0x02000164, 1.68f, -0.0504f, 1.54f, 0.270598f, 0.270598f, -0.653281f, 0.653281f, 0.4704f, Ordnance(14)); // 1000 lb bomb (wing) fin
            Part(p, 0x02000164, 1.68f, -0.0504f, 1.54f, 0.653281f, 0.653281f, -0.270598f, 0.270598f, 0.4704f, Ordnance(14)); // 1000 lb bomb (wing) fin
            Part(p, 0x02000164, 1.68f, -0.0504f, 1.54f, 0.653281f, 0.653281f, 0.270598f, -0.270598f, 0.4704f, Ordnance(14)); // 1000 lb bomb (wing) fin
            Part(p, 0x02000164, 1.68f, -0.0504f, 1.54f, 0.270598f, 0.270598f, 0.653281f, -0.653281f, 0.4704f, Ordnance(14)); // 1000 lb bomb (wing) fin
            Part(p, 0x02000162, -2.05f, 1.2f, 0.47f, 0.707107f, 0f, -0.707107f, 0f, 1.42f, VehiclePartRole.Gear); // main wheel outer
            Part(p, 0x02000162, -1.95f, 1.2f, 0.47f, 0.707107f, 0f, 0.707107f, 0f, 1.42f, VehiclePartRole.Gear); // main wheel inner
            Part(p, 0x020018C8, -2.09f, 1.2f, 0.47f, 0.707107f, 0f, -0.707107f, 0f, 0.96f, VehiclePartRole.Gear); // main wheel gearknight hub
            Part(p, 0x0200013D, -1.96f, 1.2f, 1.69f, 0.706676f, 0.706676f, -0.024678f, 0.024678f, 1.02f, VehiclePartRole.Gear); // main oleo strut
            Part(p, 0x0200013D, -1.72f, 0.82f, 1.52f, 0.818831f, 0.552308f, 0.12969f, -0.087477f, 0.82f, VehiclePartRole.Gear); // main gear diagonal brace
            Part(p, 0x02000164, -2.18f, 1.16f, 1.39f, 0.5f, 0.5f, -0.5f, -0.5f, 1.38f, VehiclePartRole.Gear); // main gear door
            Part(p, 0x02000162, 2.05f, 1.2f, 0.47f, 0.707107f, 0f, 0.707107f, 0f, 1.42f, VehiclePartRole.Gear); // main wheel outer
            Part(p, 0x02000162, 1.95f, 1.2f, 0.47f, 0.707107f, 0f, -0.707107f, 0f, 1.42f, VehiclePartRole.Gear); // main wheel inner
            Part(p, 0x020018C8, 2.09f, 1.2f, 0.47f, 0.707107f, 0f, 0.707107f, 0f, 0.96f, VehiclePartRole.Gear); // main wheel gearknight hub
            Part(p, 0x0200013D, 1.96f, 1.2f, 1.69f, 0.706676f, 0.706676f, 0.024678f, -0.024678f, 1.02f, VehiclePartRole.Gear); // main oleo strut
            Part(p, 0x0200013D, 1.72f, 0.82f, 1.52f, 0.818831f, 0.552308f, -0.12969f, 0.087477f, 0.82f, VehiclePartRole.Gear); // main gear diagonal brace
            Part(p, 0x02000164, 2.18f, 1.16f, 1.39f, 0.5f, 0.5f, 0.5f, 0.5f, 1.38f, VehiclePartRole.Gear); // main gear door
            Part(p, 0x02000162, 0.06f, -5.9f, 1.6377f, 0.707107f, 0f, 0.707107f, 0f, 0.72f, VehiclePartRole.Gear); // tail wheel
            Part(p, 0x020018C8, 0.09f, -5.9f, 1.6377f, 0.707107f, 0f, 0.707107f, 0f, 0.48f, VehiclePartRole.Gear); // tail wheel hub
            Part(p, 0x0200013D, 0f, -5.9f, 2.3377f, 0.707107f, 0.707107f, 0f, 0f, 0.56f, VehiclePartRole.Gear); // tail gear strut
            return p;
        }

        public static VehicleProfile JeepMb()
        {
            var p = new VehicleProfile
            {
                Key = "jeep-mb",
                DisplayName = "Willys MB",
                Locomotion = 2, // Ground
                StandInSetup = 0x0200043C,
                StandInScale = 1.0f,
                VMin = 0f,
                VCruise = 20.0f,
                VMax = 29.0f,
                Accel = 11.2f,
                Decel = 14.0f,
                YawRate = 5.2f,
                Wheelbase = 2.04f,
                TrackWidth = 1.48f,
                WheelRadius = 0.38f,
                MaxSteerRad = Deg(40.0), // ~0.69813 rad
                ReverseMax = -10.0f,
                ClimbLimitCos = 0.71934f, // 44 deg
                FordDepthMax = 0.8f,
                CargoWcid = 0,
                LeadSeconds = 6f,
                ObjectRadius = 4,
                SightRadius = 112.5f,
                PreloadSeconds = 6f,
                MaxLandblockLoadsPerSec = 4f,
            };

            // 4 Seats
            p.Seats.Add(new VehicleSeatDef { Role = 0, Motion = MotionSitting, Offset = new Vector3(-0.38f, -0.18f, +0.62f) }); // Seat 0 Driver (Front Left)
            p.Seats.Add(new VehicleSeatDef { Role = 1, Motion = MotionSitting, Offset = new Vector3(+0.38f, -0.18f, +0.62f) }); // Seat 1 Shotgun (Front Right)
            p.Seats.Add(new VehicleSeatDef { Role = 1, Motion = MotionSitting, Offset = new Vector3(-0.36f, -0.96f, +0.68f) }); // Seat 2 Rear Bench Left
            p.Seats.Add(new VehicleSeatDef { Role = 1, Motion = MotionSitting, Offset = new Vector3(+0.36f, -0.96f, +0.68f) }); // Seat 3 Rear Bench Right

            // Composite retail parts & roles
            // Wheels: WheelFL=5, WheelFR=6, WheelRL=7, WheelRR=8
            Part(p, 0x02000162, -0.74f, 1.02f, 0.38f, 0.707107f, 0f, 0.707107f, 0f, 1.15f, VehiclePartRole.WheelFL);
            Part(p, 0x02000162, 0.74f, 1.02f, 0.38f, 0.707107f, 0f, -0.707107f, 0f, 1.15f, VehiclePartRole.WheelFR);
            Part(p, 0x02000162, -0.74f, -1.02f, 0.38f, 0.707107f, 0f, 0.707107f, 0f, 1.15f, VehiclePartRole.WheelRL);
            Part(p, 0x02000162, 0.74f, -1.02f, 0.38f, 0.707107f, 0f, -0.707107f, 0f, 1.15f, VehiclePartRole.WheelRR);
            // Controls & Accessories: SteeringWheel=9, Tailgate=10, Windscreen=12
            Part(p, 0x020018C8, -0.38f, 0.15f, 0.95f, 0.92388f, 0.38268f, 0f, 0f, 0.65f, VehiclePartRole.SteeringWheel);
            Part(p, 0x02001523, 0.0f, -1.55f, 0.75f, 0.707107f, 0f, 0f, 0.707107f, 1.45f, VehiclePartRole.Tailgate);
            Part(p, 0x0200013D, 0.0f, 0.40f, 1.10f, 0.9659f, 0.2588f, 0f, 0f, 1.40f, VehiclePartRole.Windscreen);
            // Body Tub, Chassis & Front Grille (Static=0)
            Part(p, 0x0200043C, 0.0f, -0.20f, 0.65f, 1f, 0f, 0f, 0f, 1.35f, VehiclePartRole.Static);
            Part(p, 0x02001975, 0.0f, 0.85f, 0.70f, 0.707107f, 0f, 0f, 0.707107f, 1.25f, VehiclePartRole.Static);

            return p;
        }

        public static VehicleProfile Semi379(byte liveryId = 0)
        {
            var clampedLivery = liveryId < 6 ? liveryId : (byte)0;
            var p = new VehicleProfile
            {
                Key = "semi-379",
                DisplayName = "Ironhorse 379",
                Locomotion = 2, // Ground
                StandInSetup = 0x0200026B,
                StandInScale = 1.0f,
                VMin = 0f,
                VCruise = 22.0f,
                VMax = 27.0f,
                Accel = 4.8f,
                Decel = 9.5f,
                YawRate = 4.0f,
                Wheelbase = 4.66f,
                TrackWidth = 2.12f,
                WheelRadius = 0.505f,
                MaxSteerRad = Deg(38.0),
                ReverseMax = -7.0f,
                ClimbLimitCos = 0.788f,
                FordDepthMax = 1.05f,
                CargoWcid = 0,
                FifthWheelOffsetY = -2.01f,
                FifthWheelOffsetZ = 0.96f,
                LiveryId = clampedLivery,
                VehicleClass = 3,
                Reserved4 = 0,
                LeadSeconds = 6f,
                ObjectRadius = 4,
                SightRadius = 112.5f,
                PreloadSeconds = 6f,
                MaxLandblockLoadsPerSec = 4f,
            };

            // 2 Cab Seats (Day-Cab)
            p.Seats.Add(new VehicleSeatDef { Role = 0, Motion = MotionSitting, Offset = new Vector3(-0.52f, +0.28f, +1.72f) }); // Seat 0 Driver (Left)
            p.Seats.Add(new VehicleSeatDef { Role = 1, Motion = MotionSitting, Offset = new Vector3(+0.52f, +0.28f, +1.72f) }); // Seat 1 Passenger (Right)

            return p;
        }

        public static VehicleProfile ContainerShipFeeder(byte liveryId = 0)
        {
            var clampedLivery = liveryId < 6 ? liveryId : (byte)0;
            var p = new VehicleProfile
            {
                Key = "mv-dereth-feeder",
                DisplayName = "M/V Dereth Feeder",
                Locomotion = VehicleLocomotion.Marine, // 3
                StandInSetup = 0x0200043C,
                StandInScale = 2.0f,
                VMin = 0f,
                VCruise = 6.2f,
                VMax = 6.2f,
                Accel = 0.55f,
                Decel = 0.85f,
                MaxBank = Deg(12.5),
                RollRate = Deg(12.0),
                MaxPitch = Deg(10.0),
                PitchRate = Deg(10.0),
                YawRate = 0.24f,
                MaxSteerRad = Deg(35.0),
                ReverseMax = -3.2f,
                FordDepthMax = 100.0f,
                CargoWcid = 0,
                LiveryId = clampedLivery,
                VehicleClass = (byte)ACE.Server.Vehicles.VehicleClass.ContainerShipFeeder, // 4
                Reserved4 = 0,
                LeadSeconds = 6f,
                ObjectRadius = 39,
                SightRadius = 112.5f,
                PreloadSeconds = 6f,
                MaxLandblockLoadsPerSec = 4f,
            };

            // Bridge helm + starboard/port bridge wing seats matching port_specs.js cameraAnchors
            p.Seats.Add(new VehicleSeatDef { Role = 0, Motion = MotionSitting, Offset = new Vector3(0.0f, -24.2f, 15.6f) });
            p.Seats.Add(new VehicleSeatDef { Role = 1, Motion = MotionSitting, Offset = new Vector3(7.0f, -25.0f, 15.2f) });
            p.Seats.Add(new VehicleSeatDef { Role = 1, Motion = MotionSitting, Offset = new Vector3(-7.0f, -25.0f, 15.2f) });

            return p;
        }

        public static VehicleProfile GetByWcid(uint wcid, byte liveryId = 0) => wcid switch
        {
            4_000_050u => ContainerShipFeeder(liveryId),
            4_000_001u => HellcatDemo(),
            _ => null,
        };

        public static VehicleProfile TryGetProfile(uint wcid) => GetByWcid(wcid);

        public static VehicleProfile ByKey(string key) => ByKey(key, 0);

        public static VehicleProfile ByKey(string key, byte liveryId)
        {
            switch ((key ?? "").ToLowerInvariant())
            {
                case "":
                case "hellcat":
                case "hellcat-demo":
                    return HellcatDemo();
                case "jeep":
                case "jeep-mb":
                case "willys":
                case "willys-mb":
                    return JeepMb();
                case "semi":
                case "semi-379":
                case "truck":
                case "tractor":
                case "379":
                    return Semi379(liveryId);
                case "ship":
                case "feeder":
                case "container-ship":
                case "container-ship-feeder":
                case "mv-dereth-feeder":
                case "dereth-feeder":
                case "4000050":
                    return ContainerShipFeeder(liveryId);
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
                Wheelbase = Wheelbase,
                TrackWidth = TrackWidth,
                WheelRadius = WheelRadius,
                MaxSteerRad = MaxSteerRad,
                ReverseMax = ReverseMax,
                ClimbLimitCos = ClimbLimitCos,
                FordDepthMax = FordDepthMax,
                CargoWcid = CargoWcid,
                FifthWheelOffsetY = FifthWheelOffsetY,
                FifthWheelOffsetZ = FifthWheelOffsetZ,
                LiveryId = LiveryId,
                VehicleClass = VehicleClass,
                Reserved4 = Reserved4,
            };
        }
    }
}
