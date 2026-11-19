using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.GameEvent.Events;
using ACE.Server.Network.GameMessages;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.Deployables;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests.Vehicles
{
    [TestClass]
    public class SemiTrailerTests
    {
        readonly List<uint> _registeredVehicles = new List<uint>();

        [ClassInitialize]
        public static void SetUp(TestContext _)
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var wdb = DatabaseManager.World;
            var nameCache = (ConcurrentDictionary<string, uint>)typeof(WorldDatabaseWithEntityCache)
                .GetField("weenieClassNameToClassIdCache", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(wdb);
            var idCache = (ConcurrentDictionary<uint, ACE.Entity.Models.Weenie>)typeof(WorldDatabaseWithEntityCache)
                .GetField("weenieCache", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(wdb);
            if (nameCache != null && idCache != null)
            {
                idCache.TryAdd(0u, null);
                nameCache.TryAdd("portalmarketplace", 0u);
                for (int i = 1; i <= 5; i++)
                {
                    nameCache.TryAdd($"portalpkarenanew{i}", 0u);
                    nameCache.TryAdd($"portalpklarenanew{i}", 0u);
                }
            }
        }

        [TestInitialize]
        public void Init()
        {
            VehicleManager.EnabledOverride = true;
            VehicleManager.AuxLandblockChangedObserverForTesting = null;
            VehicleColliderCache.BridgeSupportOverride = null;
            DeployableManager.Clear();
            _registeredVehicles.Clear();
        }

        [TestCleanup]
        public void Cleanup()
        {
            foreach (var guid in _registeredVehicles)
                VehicleManager.UnregisterForTesting(guid);
            _registeredVehicles.Clear();
            DeployableManager.Clear();
            VehicleManager.AuxLandblockChangedObserverForTesting = null;
            VehicleColliderCache.BridgeSupportOverride = null;
            VehicleManager.EnabledOverride = null;
        }

        static double Deg(double d) => d * Math.PI / 180.0;

        static Player CreateTestPlayer(uint guid, double x, double y, double z)
        {
            var player = (Player)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Player));
            typeof(WorldObject).GetField("<Guid>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new ObjectGuid(guid));
            var biota = new Biota
            {
                Id = guid,
                PropertiesPosition = new Dictionary<PositionType, PropertiesPosition>(),
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = $"Player{guid:X}" },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>()
            };
            biota.PropertiesAttribute2nd[PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd
            {
                InitLevel = 100,
                CurrentLevel = 100
            };
            typeof(WorldObject).GetField("<Biota>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, biota);
            typeof(WorldObject).GetField("ephemeralPositions", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("positionCache", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("BiotaDatabaseLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(player, new System.Threading.ReaderWriterLockSlim());
            typeof(WorldObject).GetField("<Sequences>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new ACE.Server.Network.Sequence.SequenceManager());
            var vitals = new Dictionary<PropertyAttribute2nd, ACE.Server.WorldObjects.Entity.CreatureVital>();
            vitals[PropertyAttribute2nd.MaxHealth] = new ACE.Server.WorldObjects.Entity.CreatureVital(player, PropertyAttribute2nd.MaxHealth) { Current = 100 };
            typeof(Creature).GetField("Vitals", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(player, vitals);
            player.Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity);
            return player;
        }

        Vehicle CreateTestSemi(uint guid, double x, double y, double z, double heading = 0.0, byte liveryId = 0)
        {
            var p = VehicleProfile.Semi379(liveryId);
            var w = Vehicle.BuildWeenie(p);
            var v = new Vehicle(w, new ObjectGuid(guid), p);
            v.Location = Vehicle.ToPosition(x, y, z, Vehicle.YawOnly(heading));
            v.GroundState = new GroundState
            {
                X = x, Y = y, Z = z, Heading = GroundModel.WrapHeading(heading),
                Mode = VehicleMode.Parked, GroundFlags = 1, SurfaceFamily = 0,
            };
            v.State = v.GroundState.ToFlightState();
            VehicleManager.RegisterForTesting(v);
            _registeredVehicles.Add(guid);
            return v;
        }

        static SemiTrailerDeployable RegisterTestTrailer(uint guid, uint wcid, double x, double y, double z, double heading = 0.0)
        {
            var tr = new SemiTrailerDeployable(SemiTrailerDeployable.BuildWeenie(wcid), new ObjectGuid(guid));
            tr.SetWorldPose(x, y, z, heading, 0.0, 0.0);
            DeployableManager.Register(tr);
            return tr;
        }

        static IsoContainerDeployable RegisterTestContainer(uint guid, uint wcid, double x, double y, double z, double heading = 0.0)
        {
            var c = new IsoContainerDeployable(IsoContainerDeployable.BuildWeenie(wcid), new ObjectGuid(guid));
            c.SetWorldPose(x, y, z, heading, 0.0, 0.0);
            DeployableManager.Register(c);
            return c;
        }

        [TestMethod]
        public void Semi379ProfileAliasesDimensionsAndToMsg()
        {
            foreach (var key in new[] { "semi", "semi-379", "truck", "tractor", "379", "SEMI-379" })
            {
                var p = VehicleProfile.ByKey(key);
                Assert.IsNotNull(p, $"ByKey('{key}') must resolve");
                Assert.AreEqual("semi-379", p.Key);
                Assert.AreEqual("Ironhorse 379", p.DisplayName);
                Assert.AreEqual(VehicleLocomotion.Ground, p.Locomotion);
                Assert.AreEqual(0x0200026Bu, p.StandInSetup);
                Assert.AreEqual(22.0f, p.VCruise, 1e-4f);
                Assert.AreEqual(27.0f, p.VMax, 1e-4f);
                Assert.AreEqual(4.8f, p.Accel, 1e-4f);
                Assert.AreEqual(9.5f, p.Decel, 1e-4f);
                Assert.AreEqual(4.0f, p.YawRate, 1e-4f);
                Assert.AreEqual(4.66f, p.Wheelbase, 1e-4f);
                Assert.AreEqual(2.12f, p.TrackWidth, 1e-4f);
                Assert.AreEqual(0.505f, p.WheelRadius, 1e-4f);
                Assert.AreEqual((float)Deg(38.0), p.MaxSteerRad, 1e-5f);
                Assert.AreEqual(-7.0f, p.ReverseMax, 1e-4f);
                Assert.AreEqual(0.788f, p.ClimbLimitCos, 1e-4f);
                Assert.AreEqual(1.05f, p.FordDepthMax, 1e-4f);
                Assert.AreEqual(-2.01f, p.FifthWheelOffsetY, 1e-4f);
                Assert.AreEqual(0.96f, p.FifthWheelOffsetZ, 1e-4f);
                Assert.AreEqual((byte)3, p.VehicleClass);
                Assert.AreEqual(2, p.Seats.Count);
                Assert.AreEqual(new Vector3(-0.52f, 0.28f, 1.72f), p.Seats[0].Offset);
                Assert.AreEqual(new Vector3(0.52f, 0.28f, 1.72f), p.Seats[1].Offset);
            }

            // Livery clamping (0..5 valid, out of range clamps to 0)
            Assert.AreEqual((byte)3, VehicleProfile.ByKey("semi", 3).LiveryId);
            Assert.AreEqual((byte)0, VehicleProfile.ByKey("semi", 99).LiveryId);

            var msg = VehicleProfile.Semi379(4).ToMsg(0x80000100u, 27.0f, 30);
            Assert.AreEqual(-2.01f, msg.FifthWheelOffsetY, 1e-5f);
            Assert.AreEqual(0.96f, msg.FifthWheelOffsetZ, 1e-5f);
            Assert.AreEqual((byte)4, msg.LiveryId);
            Assert.AreEqual((byte)3, msg.VehicleClass);
            Assert.AreEqual((ushort)0, msg.Reserved4);
        }

        [TestMethod]
        public void GroundModelScalingAndTowMassMulParity()
        {
            var semiParams = GroundParams.FromProfile(VehicleProfile.Semi379());
            Assert.AreEqual(27.0, semiParams.VMaxRoad, 1e-6);
            Assert.AreEqual(-7.0, semiParams.VReverseMax, 1e-6);
            Assert.AreEqual(4.8, semiParams.LaunchAccel, 1e-6);
            Assert.AreEqual(4.0, semiParams.SteerSlewRateLow, 1e-6);

            GroundOracle roadOracle = (x, y, z) => new TerrainSample { Z = 0, Nz = 1, Surface = GroundModel.Surfaces[0] };
            GroundOracle dirtOracle = (x, y, z) => new TerrainSample { Z = 0, Nz = 1, Surface = GroundModel.Surfaces[1] };

            var stRoad = new GroundState();
            for (int i = 0; i < 900; i++)
                GroundModel.Step(ref stRoad, new GroundInput { Throttle = 1.0 }, semiParams, roadOracle, GroundModel.Dt);
            Assert.AreEqual(27.0, stRoad.Speed, 1e-3, "semi road vMax");

            var stDirt = new GroundState();
            for (int i = 0; i < 900; i++)
                GroundModel.Step(ref stDirt, new GroundInput { Throttle = 1.0 }, semiParams, dirtOracle, GroundModel.Dt);
            Assert.AreEqual(24.4 * (27.0 / 29.0), stDirt.Speed, 1e-3, "semi dirt scaled vMax");

            // Reverse speed unscaled by TowMassMul
            var stRev = new GroundState { TowMassMul = TrailerKinematics.TowMassLoaded };
            for (int i = 0; i < 600; i++)
                GroundModel.Step(ref stRev, new GroundInput { Throttle = -1.0 }, semiParams, roadOracle, GroundModel.Dt);
            Assert.AreEqual(-7.0, stRev.Speed, 1e-3, "reverse top speed unscaled");

            // TowMassMul 1.0 / 0.72 / 0.58 launch accel and terminal speed + precedence (State -> Input -> Params -> 1.0)
            foreach (var (mul, source) in new[] { (1.0, "state"), (0.72, "state"), (0.58, "state"), (0.72, "input"), (0.58, "params") })
            {
                var p = source == "params"
                    ? new GroundParams
                    {
                        Wheelbase = semiParams.Wheelbase, TrackWidth = semiParams.TrackWidth, WheelRadius = semiParams.WheelRadius,
                        MaxSteerRad = semiParams.MaxSteerRad, MinSteerRad = semiParams.MinSteerRad,
                        SteerSlewRateLow = semiParams.SteerSlewRateLow, SteerSlewRateHigh = semiParams.SteerSlewRateHigh,
                        SteerSpeedLow = semiParams.SteerSpeedLow, SteerSpeedHigh = semiParams.SteerSpeedHigh,
                        TurnRadiusMin = semiParams.TurnRadiusMin, VMaxRoad = semiParams.VMaxRoad, VReverseMax = semiParams.VReverseMax,
                        LaunchAccel = semiParams.LaunchAccel, NormalBrake = semiParams.NormalBrake, HandbrakeDecel = semiParams.HandbrakeDecel,
                        LowRangeTorqueMul = semiParams.LowRangeTorqueMul, LowRangeSpeedCap = semiParams.LowRangeSpeedCap,
                        ClimbLimitCos = semiParams.ClimbLimitCos, FloorZ = semiParams.FloorZ, FordDepthMax = semiParams.FordDepthMax,
                        CoastLinear = semiParams.CoastLinear, CoastQuad = semiParams.CoastQuad,
                        TreeGlanceThreshold = semiParams.TreeGlanceThreshold, TreeGlanceScrub = semiParams.TreeGlanceScrub, TreeYawNudge = semiParams.TreeYawNudge,
                        TowMassMul = mul
                    }
                    : semiParams;

                var st = new GroundState();
                if (source == "state") st.TowMassMul = mul;
                var inp = source == "input" ? new GroundInput { Throttle = 1.0, TowMassMul = mul } : new GroundInput { Throttle = 1.0 };

                GroundModel.Step(ref st, in inp, p, roadOracle, GroundModel.Dt);
                var a0 = st.Speed / GroundModel.Dt;
                Assert.AreEqual(4.8 * mul, a0, 0.05, $"launch accel for mul={mul} ({source})");

                for (int i = 0; i < 1200; i++)
                    GroundModel.Step(ref st, in inp, p, roadOracle, GroundModel.Dt);
                Assert.AreEqual(27.0 * mul, st.Speed, 1e-2, $"terminal speed for mul={mul} ({source})");
            }
        }

        [TestMethod]
        public void TrailerKinematicsForwardReverseJackknifeAndSlopedKingpin()
        {
            Assert.AreEqual(2.80, TrailerKinematics.Chassis20.KpY, 1e-9);
            Assert.AreEqual(-1.895, TrailerKinematics.Chassis20.BogieY, 1e-9);
            Assert.AreEqual(4.695, TrailerKinematics.Chassis20.Wheelbase, 1e-9);
            Assert.AreEqual(5.35, TrailerKinematics.Chassis40.KpY, 1e-9);
            Assert.AreEqual(-4.445, TrailerKinematics.Chassis40.BogieY, 1e-9);
            Assert.AreEqual(9.795, TrailerKinematics.Chassis40.Wheelbase, 1e-9);
            Assert.AreEqual(TrailerKinematics.MaxJackknifeRad, Deg(72.0), 1e-12);

            var semiParams = GroundParams.FromProfile(VehicleProfile.Semi379());
            GroundOracle flat40 = (x, y, z) => new TerrainSample { Z = 40.0, Nz = 1, Surface = GroundModel.Surfaces[0] };

            // 1. Forward alignment convergence (20ft and 40ft from +-35 deg)
            foreach (var kind in new[] { "20ft", "40ft" })
            {
                var spec = TrailerKinematics.ResolveSpec(kind);
                foreach (var initDeg in new[] { 35.0, -35.0 })
                {
                    var tractor = new GroundState { X = 1000, Y = 1000, Z = 40, Speed = 12.0, Mode = VehicleMode.Driving };
                    var tr = new TrailerKinematicState { Heading = Deg(initDeg) };
                    double prevErr = Math.Abs(TrailerKinematics.WrapPi(tractor.Heading - tr.Heading));

                    for (int step = 0; step < 120; step++)
                    {
                        GroundModel.Step(ref tractor, new GroundInput { Throttle = 0.7 }, semiParams, flat40, TrailerKinematics.Dt);
                        TrailerKinematics.StepCoupled(in tractor, ref tr, -2.01, 0.96, semiParams.Wheelbase, tractor.LastMuLat, in spec, (x, y, z) => 40.0, TrailerKinematics.Dt);
                        var err = Math.Abs(TrailerKinematics.WrapPi(tractor.Heading - tr.Heading));
                        Assert.IsTrue(err <= prevErr + 1e-9, $"{kind} step {step} monotonic convergence");
                        prevErr = err;
                    }
                    double limit = kind == "20ft" ? 0.02 : 0.12;
                    Assert.IsTrue(prevErr < limit, $"{kind} final alignment error {prevErr} >= {limit}");
                }
            }

            // 2. Reverse steering articulation from straight
            var trRight = new TrailerKinematicState { Heading = 0 };
            var tractorR = new GroundState { Speed = -4.0, SteerAngle = 0.5 };
            TrailerKinematics.StepCoupled(in tractorR, ref trRight, -2.01, 0.96, 4.66, 1.0, in TrailerKinematics.Chassis20, (x, y, z) => 0.0, TrailerKinematics.Dt);
            Assert.IsTrue(trRight.Heading > 0 && trRight.Heading < Math.PI, "right steer reverse yields positive heading");

            var trLeft = new TrailerKinematicState { Heading = 0 };
            var tractorL = new GroundState { Speed = -4.0, SteerAngle = -0.5 };
            TrailerKinematics.StepCoupled(in tractorL, ref trLeft, -2.01, 0.96, 4.66, 1.0, in TrailerKinematics.Chassis20, (x, y, z) => 0.0, TrailerKinematics.Dt);
            Assert.IsTrue(trLeft.Heading > Math.PI, "left steer reverse wraps below 2pi");

            // 3. +-72 deg jackknife clamp under sustained reverse hard steer
            foreach (var steerDir in new[] { 1.0, -1.0 })
            {
                var tractor = new GroundState { Speed = -4.0, SteerAngle = steerDir * semiParams.MaxSteerRad, Mode = VehicleMode.Driving };
                var tr = new TrailerKinematicState { Heading = 0 };
                for (int i = 0; i < 200; i++)
                {
                    GroundModel.Step(ref tractor, new GroundInput { Throttle = -1.0, Steer = steerDir }, semiParams, (x, y, z) => new TerrainSample { Z = 0, Nz = 1, Surface = GroundModel.Surfaces[0] }, TrailerKinematics.Dt);
                    TrailerKinematics.StepCoupled(in tractor, ref tr, -2.01, 0.96, semiParams.Wheelbase, tractor.LastMuLat, in TrailerKinematics.Chassis20, (x, y, z) => 0.0, TrailerKinematics.Dt);
                    Assert.IsTrue(Math.Abs(TrailerKinematics.WrapPi(tractor.Heading - tr.Heading)) <= TrailerKinematics.MaxJackknifeRad + 1e-12);
                }
                Assert.AreEqual(TrailerKinematics.MaxJackknifeRad, Math.Abs(TrailerKinematics.WrapPi(tractor.Heading - tr.Heading)), 1e-6);
            }

            // 4. Steep slope 3D kingpin coincidence (< 1e-12 m on 15 and +-35 deg grades) + bank
            foreach (var spec in new[] { TrailerKinematics.Chassis20, TrailerKinematics.Chassis40 })
            {
                foreach (var slopeDeg in new[] { 15.0, 35.0, -35.0 })
                {
                    var slope = Deg(slopeDeg);
                    var tractor = new GroundState { Z = 40.0, Pitch = slope };
                    var tr = new TrailerKinematicState { Heading = 0.2 };
                    TrailerKinematics.StepCoupled(in tractor, ref tr, -2.01, 0.96, 4.66, 1.0, in spec, (x, y, z) => 40.0 + y * Math.Tan(slope), TrailerKinematics.Dt);
                    var (kx, ky, kz) = TrailerKinematics.RotateByOrientation(tr.Heading, tr.Pitch, tr.Bank, 0.0, spec.KpY, spec.KingpinZ);
                    var err3D = Math.Sqrt(Math.Pow((tr.X + kx) - tr.HitchX, 2) + Math.Pow((tr.Y + ky) - tr.HitchY, 2) + Math.Pow((tr.Z + kz) - tr.HitchZ, 2));
                    Assert.IsTrue(err3D < 1e-12, $"{spec.Kind} slope {slopeDeg} deg 3D kingpin error {err3D}");

                    // 3D rotated bogie Z matches zTr + bgOffZ
                    var (_, _, bgZ) = TrailerKinematics.RotateByOrientation(tr.Heading, tr.Pitch, tr.Bank, 0.0, spec.BogieY, 0.0);
                    Assert.AreEqual(tr.Z + bgZ, tr.BogieZ, 1e-12, $"{spec.Kind} slope {slopeDeg} deg BogieZ");
                }
            }

            // Negative / NaN dt guard & pre-wrap clamping when |rawRel| > pi
            var trNegDt = new TrailerKinematicState { Heading = 0.2 };
            TrailerKinematics.StepCoupled(new GroundState { Speed = 10.0 }, ref trNegDt, -2.01, 0.96, 4.66, 1.0, in TrailerKinematics.Chassis20, (x, y, z) => 0.0, double.NaN);
            Assert.AreEqual(0.2, trNegDt.Heading, 1e-12, "NaN dt acts as dt=0");

            var trNegDt2 = new TrailerKinematicState { Heading = 0.2 };
            TrailerKinematics.StepCoupled(new GroundState { Speed = 10.0 }, ref trNegDt2, -2.01, 0.96, 4.66, 1.0, in TrailerKinematics.Chassis20, (x, y, z) => 0.0, -0.5);
            Assert.AreEqual(0.2, trNegDt2.Heading, 1e-12, "negative dt acts as dt=0");

            var trWrapClamp = new TrailerKinematicState { Heading = Deg(190.0) };
            TrailerKinematics.StepCoupled(new GroundState { Heading = 0.0, Speed = 0.0 }, ref trWrapClamp, -2.01, 0.96, 4.66, 1.0, in TrailerKinematics.Chassis20, (x, y, z) => 0.0, TrailerKinematics.Dt);
            Assert.AreEqual(TrailerKinematics.MaxJackknifeRad, Math.Abs(trWrapClamp.ArticulationRad), 1e-12);
            Assert.IsTrue(trWrapClamp.ArticulationRad > 0.0, "wrapPi(0 - 190deg)=+170deg clamps to +72deg without sign flip");

            var trBank = new TrailerKinematicState { Heading = 0 };
            TrailerKinematics.StepCoupled(new GroundState { Z = 40.0 }, ref trBank, -2.01, 0.96, 4.66, 1.0, in TrailerKinematics.Chassis20, (x, y, z) => 40.0 - 0.15 * x, TrailerKinematics.Dt);
            Assert.AreEqual(Math.Atan(0.15), trBank.Bank, 1e-9);

            // 5. Mounted container slot offsets
            var front = TrailerKinematics.ComputeMountedContainerPose(100, 200, 40, 0, 0, 0, in TrailerKinematics.Chassis40, 6.058, slot: 1);
            Assert.AreEqual(2.9295, front.LocalY, 1e-9);
            Assert.AreEqual(1.32, front.LocalZ, 1e-9);
            var rear = TrailerKinematics.ComputeMountedContainerPose(100, 200, 40, 0, 0, 0, in TrailerKinematics.Chassis40, 6.058, slot: 0);
            Assert.AreEqual(-2.9295, rear.LocalY, 1e-9);
            var center = TrailerKinematics.ComputeMountedContainerPose(100, 200, 40, 0, 0, 0, in TrailerKinematics.Chassis40, 6.058, slot: 0, explicitCenter: true);
            Assert.AreEqual(0.0, center.LocalY, 1e-9);
        }

        [TestMethod]
        public void SemiTrailerDeployableMountingAndLandblockLocalWire()
        {
            // Far landblock in Dericost to verify landblock-local Location.Pos on 0x090F wire
            double gx = 10000.5, gy = Vehicle.DericostYOffset + 12345.25, gz = 40.0;
            var trailer20 = RegisterTestTrailer(0x75001001u, SemiTrailerDeployable.WcidChassis20, gx, gy, gz, 0.5);
            var trailer40 = RegisterTestTrailer(0x75001002u, SemiTrailerDeployable.WcidChassis40, gx + 10.0, gy, gz, 0.5);

            Assert.AreEqual(SemiTrailerDeployable.StandInSetup, trailer20.Weenie.PropertiesDID[PropertyDataId.Setup]);
            Assert.AreEqual(DeployableKind.TrailerChassis20, trailer20.Kind);
            Assert.AreEqual(DeployableKind.TrailerChassis40, trailer40.Kind);

            var msg = trailer20.CreateTrailerStateMsg();
            Assert.AreEqual(trailer20.Location.Cell, msg.Cell);
            Assert.AreEqual(trailer20.Location.Pos, msg.Position, "0x090F wire Position MUST be landblock-local Location.Pos");
            Assert.IsTrue(msg.Position.X >= 0f && msg.Position.X < 192f);
            Assert.IsTrue(msg.Position.Y >= 0f && msg.Position.Y < 192f);

            var c20 = RegisterTestContainer(0x75002001u, IsoContainerDeployable.Wcid20ft, gx, gy, gz);
            var c40hc = RegisterTestContainer(0x75002002u, IsoContainerDeployable.Wcid40ftHC, gx + 10.0, gy, gz);

            // 20ft chassis rejects 40HC container
            Assert.IsFalse(trailer20.TryMountContainer(c40hc, 0, out var err20));
            Assert.IsNotNull(err20);
            Assert.AreEqual(0u, c40hc.MountedOnTrailerGuid);

            // 20ft chassis accepts 20ft container, sets MountedOnTrailerGuid and deck height
            Assert.IsTrue(trailer20.TryMountContainer(c20, 0, out _));
            Assert.AreEqual(trailer20.Guid.Full, c20.MountedOnTrailerGuid);
            Assert.AreEqual(gz + 1.32, c20.Position.Z, 1e-4);

            // 40ft chassis accepts 40HC container
            Assert.IsTrue(trailer40.TryMountContainer(c40hc, 0, out _));
            Assert.AreEqual(trailer40.Guid.Full, c40hc.MountedOnTrailerGuid);
            Assert.AreEqual(gz + 1.32, c40hc.Position.Z, 1e-4);

            // Unmount clears link and lowers container
            Assert.IsTrue(trailer20.UnmountContainer(out _, snapToGround: true, groundZLookup: (_, _) => gz));
            Assert.AreEqual(0u, trailer20.MountedContainerGuid);
            Assert.AreEqual(0u, c20.MountedOnTrailerGuid);
            Assert.AreEqual(gz, c20.Position.Z, 1e-4);
        }

        [TestMethod]
        public void HandleTrailerActionValidationCoupledStepAndDespawnUnhitch()
        {
            double x = 2000.0, y = 3000.0, z = 40.0;
            var player = CreateTestPlayer(0x50000001u, x, y, z);
            var tractor = CreateTestSemi(0x75000101u, x, y, z, heading: 0.0);

            // Jeep cannot hitch
            var jeepProfile = VehicleProfile.JeepMb();
            var jeep = new Vehicle(Vehicle.BuildWeenie(jeepProfile), new ObjectGuid(0x75000102u), jeepProfile);
            jeep.Location = Vehicle.ToPosition(x + 5.0, y, z, Quaternion.Identity);
            jeep.GroundState = new GroundState { X = x + 5.0, Y = y, Z = z };
            VehicleManager.RegisterForTesting(jeep);
            _registeredVehicles.Add(jeep.Guid.Full);

            var fw = TrailerKinematics.ComputeFifthWheelPose(tractor.GroundState, tractor.Profile.FifthWheelOffsetY, tractor.Profile.FifthWheelOffsetZ);
            var trTooFar = RegisterTestTrailer(0x75003001u, SemiTrailerDeployable.WcidChassis40, fw.x, fw.y - TrailerKinematics.Chassis40.KpY + 4.0, z, 0.0);
            Assert.IsFalse(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
            {
                TrailerGuid = trTooFar.Guid.Full,
                VehicleGuid = tractor.Guid.Full,
                Action = (byte)TrailerActionKind.Hitch
            }, out var errFar));
            StringAssert.Contains(errFar, "3.50");

            // > 60 deg angle rejected
            var hBad = Deg(75.0);
            var trBadAngle = RegisterTestTrailer(0x75003002u, SemiTrailerDeployable.WcidChassis20,
                fw.x - Math.Sin(hBad) * TrailerKinematics.Chassis20.KpY,
                fw.y - Math.Cos(hBad) * TrailerKinematics.Chassis20.KpY,
                z, hBad);
            Assert.IsFalse(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
            {
                TrailerGuid = trBadAngle.Guid.Full,
                VehicleGuid = tractor.Guid.Full,
                Action = (byte)TrailerActionKind.Hitch
            }, out var errAngle));
            StringAssert.Contains(errAngle, "60 deg");

            // Jeep rejected
            Assert.IsFalse(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
            {
                TrailerGuid = trBadAngle.Guid.Full,
                VehicleGuid = jeep.Guid.Full,
                Action = (byte)TrailerActionKind.Hitch
            }));

            // Valid aligned trailer hitches cleanly
            var tr = RegisterTestTrailer(0x75003003u, SemiTrailerDeployable.WcidChassis40,
                fw.x, fw.y - TrailerKinematics.Chassis40.KpY, z, 0.0);
            var container = RegisterTestContainer(0x75003004u, IsoContainerDeployable.Wcid40ftHC,
                fw.x, fw.y - TrailerKinematics.Chassis40.KpY, z);

            Assert.IsTrue(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
            {
                TrailerGuid = tr.Guid.Full,
                VehicleGuid = tractor.Guid.Full,
                ContainerGuid = container.Guid.Full,
                Action = (byte)TrailerActionKind.MountContainer,
                Slot = 0
            }, out var mountErr), mountErr);

            Assert.IsTrue(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
            {
                TrailerGuid = tr.Guid.Full,
                VehicleGuid = tractor.Guid.Full,
                Action = (byte)TrailerActionKind.Hitch
            }, out var hitchErr), hitchErr);

            Assert.AreEqual(tr.Guid.Full, tractor.HitchedTrailerGuid);
            Assert.AreEqual(tractor.Guid.Full, tr.CoupledTractorGuid);
            Assert.IsTrue(tr.LandingGearRetracted);
            Assert.AreEqual(TrailerKinematics.TowMassLoaded, tractor.GroundState.TowMassMul, 1e-6);

            // Set seated pilot and step vehicle with mocked flat terrain at z = 40
            VehicleColliderCache.BridgeSupportOverride = (wx, wy, wz) => new BridgeSupport { Found = true, DeckZ = 40.0, Nz = 1.0 };
            VehicleManager.SetSeatedForTesting(player, tractor, 0);
            tractor.Input.Add(new VehicleInput { Vehicle = tractor.Guid.Full, Frames = { new VehicleInputFrame { Seq = 1, Throttle = 255 }, new VehicleInputFrame { Seq = 2, Throttle = 255 } } }, DateTime.UtcNow);
            tractor.GroundState.Speed = 10.0;
            tractor.State.Speed = 10.0;
            tractor.State.Mode = VehicleMode.Driving;
            tractor.GroundState.Mode = VehicleMode.Driving;

            VehicleManager.StepVehicleForTesting(tractor, player);

            // Container door open blocked while moving on coupled trailer
            container.OpenDoors();
            Assert.AreEqual(ACE.Server.Vehicles.Deployables.ContainerDoorState.Closed, container.DoorState, "OpenDoors must be blocked while moving");
            container.ToggleDoors();
            Assert.AreEqual(ACE.Server.Vehicles.Deployables.ContainerDoorState.Closed, container.DoorState, "ToggleDoors open must be blocked while moving");
            Assert.IsFalse(VehicleManager.HandleContainerAction(player, new VehicleContainerAction { Container = container.Guid.Full, Action = 1 }));

            // StateMsg carries v6 trailer fields
            var stateMsg = tractor.BuildStateMsg(true);
            Assert.AreEqual(tr.Guid.Full, stateMsg.HitchedTrailerGuid);
            Assert.AreNotEqual((byte)0, stateMsg.TrailerFlags & TrailerFlags.Coupled);
            Assert.AreNotEqual((byte)0, stateMsg.TrailerFlags & TrailerFlags.GearRetracted);
            Assert.AreNotEqual((byte)0, stateMsg.TrailerFlags & TrailerFlags.TwistlocksLocked);

            // Verify SampleTrailerTerrainZ bridge override & NaN fallback
            Assert.AreEqual(40.0, VehicleManager.SampleTrailerTerrainZ(x, y, 40.0), 1e-6);
            VehicleColliderCache.BridgeSupportOverride = null;
            Assert.IsTrue(double.IsNaN(VehicleManager.SampleTrailerTerrainZ(x, y, 40.0)));

            // Verify live VehicleColliderCache bridge support on mounted container when parked
            tractor.GroundState.Speed = 0.0;
            tractor.State.Speed = 0.0;
            tractor.State.Mode = VehicleMode.Parked;
            tractor.GroundState.Mode = VehicleMode.Parked;
            Assert.IsTrue(container.CanOperateDoors(out _));
            container.OpenDoors();
            Assert.AreEqual(ACE.Server.Vehicles.Deployables.ContainerDoorState.Opening, container.DoorState);

            var roofQuery = VehicleColliderCache.GetBridgeSupport(container.Position.X, container.Position.Y, container.Position.Z + container.RoofZ);
            Assert.IsTrue(roofQuery.Found, "VehicleColliderCache must probe synced mounted container roof");
            Assert.AreEqual(container.Position.Z + container.RoofZ, roofQuery.DeckZ, 1e-3);

            // Despawn tractor safely auto-unhitches trailer
            VehicleManager.ClearSeatedForTesting(player);
            VehicleManager.Despawn(tractor, "test cleanup");
            Assert.AreEqual(0u, tr.CoupledTractorGuid);
            Assert.IsFalse(tr.LandingGearRetracted, "landing gear must re-extend on tractor despawn");
            Assert.IsFalse(tr.BrakeLights);
        }

        [TestMethod]
        public void MoveAuxWorldObjectDetectsCrossLandblockRelocationAfterSetWorldPose()
        {
            // 1. Pre-move Location overwritten by SetWorldPose across 192 m boundary (CurrentLandblock == null)
            var tractor = CreateTestSemi(0x75000201u, 190.0, 190.0, 40.0, heading: 0.0);
            var trailer = RegisterTestTrailer(0x75004001u, SemiTrailerDeployable.WcidChassis40, 190.0, 190.0, 40.0, heading: 0.0);
            var container = RegisterTestContainer(0x75004002u, IsoContainerDeployable.Wcid40ftHC, 190.0, 190.0, 40.0, heading: 0.0);
            Assert.IsTrue(trailer.TryMountContainer(container, 0, out _));

            var transitions = new List<(uint guid, ushort prevLb, ushort nextLb)>();
            VehicleManager.AuxLandblockChangedObserverForTesting = (wo, prevId, nextId) =>
                transitions.Add((wo.Guid.Full, prevId.Landblock, nextId.Landblock));

            // Simulate SetWorldPose crossing x = 192 m (0x0000 -> 0x0100) BEFORE MoveAuxWorldObject runs
            trailer.SetWorldPose(195.0, 190.0, 40.0, 0.0);
            trailer.SyncMountedContainerPose(container);

            Assert.AreEqual(0x0100u, trailer.Location.Landblock);
            Assert.AreEqual(0x0100u, container.Location.Landblock);

            VehicleManager.MoveAuxWorldObject(trailer, trailer.Location, tractor);
            VehicleManager.MoveAuxWorldObject(container, container.Location, tractor);

            Assert.AreEqual(2, transitions.Count, "both trailer and container must trigger relocation after SetWorldPose");
            Assert.AreEqual((trailer.Guid.Full, (ushort)0x0000, (ushort)0x0100), transitions[0]);
            Assert.AreEqual((container.Guid.Full, (ushort)0x0000, (ushort)0x0100), transitions[1]);

            // Calling MoveAuxWorldObject again on the same landblock must NOT fire a duplicate relocation
            transitions.Clear();
            trailer.SetWorldPose(196.0, 190.0, 40.0, 0.0);
            trailer.SyncMountedContainerPose(container);
            VehicleManager.MoveAuxWorldObject(trailer, trailer.Location, tractor);
            VehicleManager.MoveAuxWorldObject(container, container.Location, tractor);
            Assert.AreEqual(0, transitions.Count, "same-landblock step must not trigger relocation");

            // 2. When CurrentLandblock is populated on origin landblock 0x0000 even if Location already jumped to 0x0200
            var fakeLb = (ACE.Server.Entity.Landblock)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Entity.Landblock));
            typeof(ACE.Server.Entity.Landblock).GetField("<Id>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(fakeLb, new LandblockId(0, 0));
            var currLbProp = typeof(WorldObject).GetProperty(nameof(WorldObject.CurrentLandblock), BindingFlags.Instance | BindingFlags.Public);
            currLbProp?.SetValue(trailer, fakeLb);
            trailer.SetWorldPose(390.0, 190.0, 40.0, 0.0); // lbX = 2 -> 0x0200
            VehicleManager.MoveAuxWorldObject(trailer, trailer.Location, tractor);
            Assert.AreEqual(1, transitions.Count);
            Assert.AreEqual((trailer.Guid.Full, (ushort)0x0000, (ushort)0x0200), transitions[0]);
            currLbProp?.SetValue(trailer, null);
        }

        [TestMethod]
        public void HandleTrailerActionRejectsRemoteUncoupledProximityBypass()
        {
            // Player seated in tractor at (500, 500) far from uncoupled trailer & container at (5000, 5000)
            var player = CreateTestPlayer(0x50000002u, 500.0, 500.0, 40.0);
            var tractor = CreateTestSemi(0x75000202u, 500.0, 500.0, 40.0);
            VehicleManager.SetSeatedForTesting(player, tractor, 0);

            var trailer = RegisterTestTrailer(0x75004010u, SemiTrailerDeployable.WcidChassis40, 5000.0, 5000.0, 40.0);
            var container = RegisterTestContainer(0x75004011u, IsoContainerDeployable.Wcid40ftHC, 5000.0, 5000.0, 40.0);

            Assert.IsFalse(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
            {
                TrailerGuid = trailer.Guid.Full,
                VehicleGuid = tractor.Guid.Full,
                Action = (byte)TrailerActionKind.ToggleTwistlock
            }, out var errTwist));
            StringAssert.Contains(errTwist, "Too far");
            Assert.IsFalse(trailer.TwistlockLocked);

            Assert.IsFalse(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
            {
                TrailerGuid = trailer.Guid.Full,
                VehicleGuid = tractor.Guid.Full,
                ContainerGuid = container.Guid.Full,
                Action = (byte)TrailerActionKind.MountContainer
            }, out var errMount));
            StringAssert.Contains(errMount, "Too far");
            Assert.AreEqual(0u, trailer.MountedContainerGuid);

            // Even if a container is already mounted on that remote uncoupled trailer, remote unmount must be rejected
            Assert.IsTrue(trailer.TryMountContainer(container, 0, out _));
            Assert.IsFalse(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
            {
                TrailerGuid = trailer.Guid.Full,
                VehicleGuid = tractor.Guid.Full,
                Action = (byte)TrailerActionKind.UnmountContainer
            }, out var errUnmount));
            StringAssert.Contains(errUnmount, "Too far");
            Assert.AreEqual(container.Guid.Full, trailer.MountedContainerGuid);

            // Moving player within 15 m of the uncoupled trailer allows UnmountContainer / ToggleTwistlock / MountContainer
            VehicleManager.ClearSeatedForTesting(player);
            player.Location = Vehicle.ToPosition(5005.0, 5000.0, 40.0, Quaternion.Identity);
            Assert.IsTrue(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
            {
                TrailerGuid = trailer.Guid.Full,
                Action = (byte)TrailerActionKind.UnmountContainer
            }, out var errOkUnmount), errOkUnmount);
            Assert.AreEqual(0u, trailer.MountedContainerGuid);

            Assert.IsTrue(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
            {
                TrailerGuid = trailer.Guid.Full,
                ContainerGuid = container.Guid.Full,
                Action = (byte)TrailerActionKind.MountContainer
            }, out var errOkMount), errOkMount);
            Assert.AreEqual(container.Guid.Full, trailer.MountedContainerGuid);

            Assert.IsTrue(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
            {
                TrailerGuid = trailer.Guid.Full,
                Action = (byte)TrailerActionKind.ToggleTwistlock
            }, out var errOkTwist), errOkTwist);
            Assert.IsFalse(trailer.TwistlockLocked);
        }

        [TestMethod]
        public void VehicleColliderCacheSupportsDericostIsoContainers()
        {
            double dx = 2500.0, dy = 70000.0, dz = 40.0; // Dericost continent (gy >= 68928)
            var container = RegisterTestContainer(0x75004020u, IsoContainerDeployable.Wcid40ftHC, dx, dy, dz);

            // 1. Standalone ISO container on Dericost
            var standaloneSupp = VehicleColliderCache.GetBridgeSupport((float)dx, (float)dy, (float)(dz + container.RoofZ));
            Assert.IsTrue(standaloneSupp.Found, "GetBridgeSupport must find standalone ISO container on Dericost (gy=70000)");
            Assert.AreEqual(dz + container.RoofZ, standaloneSupp.DeckZ, 1e-3);

            // 2. Mounted & parked on a trailer on Dericost
            var trailer = RegisterTestTrailer(0x75004021u, SemiTrailerDeployable.WcidChassis40, dx + 20.0, dy, dz);
            var mountedContainer = RegisterTestContainer(0x75004022u, IsoContainerDeployable.Wcid40ftHC, dx + 20.0, dy, dz);
            Assert.IsTrue(trailer.TryMountContainer(mountedContainer, 0, out _));

            var expectedDeckZ = mountedContainer.Position.Z + mountedContainer.RoofZ;
            var mountedSupp = VehicleColliderCache.GetBridgeSupport(mountedContainer.Position.X, mountedContainer.Position.Y, expectedDeckZ);
            Assert.IsTrue(mountedSupp.Found, "GetBridgeSupport must find mounted ISO container on Dericost");
            Assert.AreEqual(expectedDeckZ, mountedSupp.DeckZ, 1e-3);
            Assert.AreEqual(expectedDeckZ, VehicleManager.SampleTrailerTerrainZ(mountedContainer.Position.X, mountedContainer.Position.Y, expectedDeckZ), 1e-3);
        }

        [TestMethod]
        public void PolymorphicWorldObjectDestroyCleansUpTrailerContainerAndTractorLinks()
        {
            // Case A: WorldObject.Destroy(false, true) on SemiTrailerDeployable clears both container and tractor links
            double x = 2500.0, y = 3000.0, z = 40.0;
            var tractorA = CreateTestSemi(0x75000301u, x, y, z, heading: 0.0);
            var fwA = TrailerKinematics.ComputeFifthWheelPose(tractorA.GroundState, tractorA.Profile.FifthWheelOffsetY, tractorA.Profile.FifthWheelOffsetZ);
            var trA = RegisterTestTrailer(0x75004030u, SemiTrailerDeployable.WcidChassis40, fwA.x, fwA.y - TrailerKinematics.Chassis40.KpY, z);
            var cA = RegisterTestContainer(0x75004031u, IsoContainerDeployable.Wcid40ftHC, fwA.x, fwA.y - TrailerKinematics.Chassis40.KpY, z);
            Assert.IsTrue(trA.TryMountContainer(cA, 0, out _));
            Assert.IsTrue(VehicleManager.TryHitchTrailer(tractorA, trA, null, out _));

            WorldObject trAsWo = trA;
            trAsWo.Destroy(false, true);
            Assert.IsTrue(trA.IsDestroyed);
            Assert.AreEqual(0u, cA.MountedOnTrailerGuid, "WorldObject.Destroy on trailer must clear container.MountedOnTrailerGuid");
            Assert.AreEqual(0u, tractorA.HitchedTrailerGuid, "WorldObject.Destroy on trailer must clear tractor.HitchedTrailerGuid");
            Assert.AreEqual(TrailerKinematics.TowMassBobtail, tractorA.GroundState.TowMassMul, 1e-6);

            // Case B: WorldObject.Destroy(false, true) on IsoContainerDeployable clears trailer.MountedContainerGuid
            var trB = RegisterTestTrailer(0x75004032u, SemiTrailerDeployable.WcidChassis40, x + 30.0, y, z);
            var cB = RegisterTestContainer(0x75004033u, IsoContainerDeployable.Wcid40ftHC, x + 30.0, y, z);
            Assert.IsTrue(trB.TryMountContainer(cB, 0, out _));

            WorldObject cAsWo = cB;
            cAsWo.Destroy(false, true);
            Assert.IsTrue(cB.IsDestroyed);
            Assert.AreEqual(0u, trB.MountedContainerGuid, "WorldObject.Destroy on container must clear trailer.MountedContainerGuid");
            Assert.IsFalse(trB.TwistlockLocked);

            // Case C: WorldObject.Destroy(false, true) on Vehicle clears trailer.CoupledTractorGuid & gear
            var tractorC = CreateTestSemi(0x75000302u, x + 60.0, y, z, heading: 0.0);
            var fwC = TrailerKinematics.ComputeFifthWheelPose(tractorC.GroundState, tractorC.Profile.FifthWheelOffsetY, tractorC.Profile.FifthWheelOffsetZ);
            var trC = RegisterTestTrailer(0x75004034u, SemiTrailerDeployable.WcidChassis40, fwC.x, fwC.y - TrailerKinematics.Chassis40.KpY, z);
            Assert.IsTrue(VehicleManager.TryHitchTrailer(tractorC, trC, null, out _));

            WorldObject vAsWo = tractorC;
            vAsWo.Destroy(false, true);
            Assert.IsTrue(tractorC.IsDestroyed);
            Assert.AreEqual(0u, tractorC.HitchedTrailerGuid);
            Assert.AreEqual(0u, trC.CoupledTractorGuid, "WorldObject.Destroy on tractor must clear trailer.CoupledTractorGuid");
            Assert.IsFalse(trC.LandingGearRetracted);
        }

        // -------------------------------------------------------------------
        // Tier 5 Hardening Regression Tests
        // -------------------------------------------------------------------

        static Session CreateSessionWithCapture(Player player)
        {
            var session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
            typeof(Session).GetField("<Player>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(session, player);
            session.VehicleCapabilities = VehicleWire.CapObserve | VehicleWire.CapPilot;

            var netSession = (NetworkSession)RuntimeHelpers.GetUninitializedObject(typeof(NetworkSession));
            var lockField = typeof(NetworkSession).GetField("currentBundleLocks", BindingFlags.Instance | BindingFlags.NonPublic);
            var bundleField = typeof(NetworkSession).GetField("currentBundles", BindingFlags.Instance | BindingFlags.NonPublic);
            var bundleType = typeof(NetworkSession).Assembly.GetType("ACE.Server.Network.NetworkBundle");
            var locks = new object[(int)GameMessageGroup.QueueMax];
            var bundles = Array.CreateInstance(bundleType, (int)GameMessageGroup.QueueMax);
            for (int i = 0; i < bundles.Length; i++)
            {
                locks[i] = new object();
                bundles.SetValue(Activator.CreateInstance(bundleType), i);
            }
            lockField?.SetValue(netSession, locks);
            bundleField?.SetValue(netSession, bundles);
            typeof(NetworkSession).GetField("session", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(netSession, session);
            session.Network = netSession;

            typeof(Player).GetField("<Session>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, session);
            typeof(Player).GetField("<Character>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new ACE.Database.Models.Shard.Character { IsPlussed = true });
            typeof(Creature).GetProperty("CombatMode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(player, CombatMode.NonCombat);

            return session;
        }

        static List<VehicleS2C> DrainVehicleMessages(Session session)
        {
            var netSession = session.Network;
            var bundleField = typeof(NetworkSession).GetField("currentBundles", BindingFlags.Instance | BindingFlags.NonPublic);
            var bundleType = typeof(NetworkSession).Assembly.GetType("ACE.Server.Network.NetworkBundle");
            var bundles = (Array)bundleField?.GetValue(netSession);
            var qField = bundleType?.GetField("messages", BindingFlags.Instance | BindingFlags.NonPublic);
            var uiBundle = bundles?.GetValue((int)GameMessageGroup.UIQueue);
            var uiQueue = (Queue<GameMessage>)qField?.GetValue(uiBundle);
            var outList = new List<VehicleS2C>();
            while (uiQueue != null && uiQueue.Count > 0)
            {
                var gm = uiQueue.Dequeue();
                if (gm is GameEventVehicle gev)
                {
                    var bytes = gev.Data.ToArray();
                    if (bytes.Length > 16)
                    {
                        using var ms = new MemoryStream(bytes, 16, bytes.Length - 16);
                        using var br = new BinaryReader(ms);
                        var s2c = VehicleWire.ReadS2C((uint)gev.EventType, br);
                        if (s2c != null) outList.Add(s2c);
                    }
                }
            }
            return outList;
        }

        static void RegisterOnlinePlayer(Player player)
        {
            var lockField = typeof(PlayerManager).GetField("playersLock", BindingFlags.Static | BindingFlags.NonPublic);
            var dictField = typeof(PlayerManager).GetField("onlinePlayers", BindingFlags.Static | BindingFlags.NonPublic);
            var rwLock = (ReaderWriterLockSlim)lockField?.GetValue(null);
            var dict = (Dictionary<uint, Player>)dictField?.GetValue(null);
            rwLock.EnterWriteLock();
            try { dict[player.Guid.Full] = player; }
            finally { rwLock.ExitWriteLock(); }
        }

        static void UnregisterOnlinePlayer(uint guid)
        {
            var lockField = typeof(PlayerManager).GetField("playersLock", BindingFlags.Static | BindingFlags.NonPublic);
            var dictField = typeof(PlayerManager).GetField("onlinePlayers", BindingFlags.Static | BindingFlags.NonPublic);
            var rwLock = (ReaderWriterLockSlim)lockField?.GetValue(null);
            var dict = (Dictionary<uint, Player>)dictField?.GetValue(null);
            rwLock.EnterWriteLock();
            try { dict.Remove(guid); }
            finally { rwLock.ExitWriteLock(); }
        }

        [TestMethod]
        public void BridgeAwareUnmountAndDestroyPreservesDeckZ()
        {
            const int lbX = 12, lbY = 12;
            uint gridKey = ((uint)lbX << 24) | ((uint)lbY << 16);
            var gridsField = typeof(VehicleTerrain).GetField("grids", BindingFlags.Static | BindingFlags.NonPublic);
            var grids = (ConcurrentDictionary<uint, LandblockGrid>)gridsField?.GetValue(null);
            Assert.IsNotNull(grids);
            bool hadPrev = grids.TryGetValue(gridKey, out var prevGrid);

            try
            {
                var flatMinus5 = new float[81];
                Array.Fill(flatMinus5, -5.0f);
                grids[gridKey] = new LandblockGrid { Heights = flatMinus5 };
                VehicleColliderCache.BridgeSupportOverride = (_, _, _) => new BridgeSupport { Found = true, DeckZ = 55.0, Nz = 1.0 };

                double gx = lbX * 192.0 + 50.0;
                double gy = lbY * 192.0 + 50.0;
                Assert.AreEqual(-5.0, VehicleTerrain.Ground(gx, gy), 1e-3, "underlying terrain grid is -5.0m");

                // 1) UnmountContainer on 55.0m bridge over -5.0m terrain keeps container at 55.0m
                var tr1 = RegisterTestTrailer(0x75005001u, SemiTrailerDeployable.WcidChassis40, gx, gy, 55.0);
                var c1 = RegisterTestContainer(0x75005002u, IsoContainerDeployable.Wcid40ftHC, gx, gy, 55.0);
                Assert.IsTrue(tr1.TryMountContainer(c1, 0, out _));
                Assert.AreEqual(56.32, c1.Position.Z, 1e-3);
                Assert.IsTrue(tr1.UnmountContainer(out _, snapToGround: true));
                Assert.AreEqual(55.0, c1.Position.Z, 1e-3, "UnmountContainer must snap to bridge DeckZ 55.0m, not terrain -5.0m");

                // 2) SemiTrailerDeployable.Destroy on 55.0m bridge over -5.0m terrain keeps container at 55.0m
                var tr2 = RegisterTestTrailer(0x75005003u, SemiTrailerDeployable.WcidChassis40, gx + 20.0, gy, 55.0);
                var c2 = RegisterTestContainer(0x75005004u, IsoContainerDeployable.Wcid40ftHC, gx + 20.0, gy, 55.0);
                Assert.IsTrue(tr2.TryMountContainer(c2, 0, out _));
                tr2.Destroy(true, false);
                Assert.AreEqual(55.0, c2.Position.Z, 1e-3, "SemiTrailerDeployable.Destroy must snap container to bridge DeckZ 55.0m, not terrain -5.0m");
            }
            finally
            {
                if (hadPrev) grids[gridKey] = prevGrid;
                else grids.TryRemove(gridKey, out _);
            }
        }

        [TestMethod]
        public void HandleBoardDistanceBoundaryClass3VsNonClass3()
        {
            double x = 3000.0, y = 4000.0, z = 40.0;
            var semi = CreateTestSemi(0x75005101u, x, y, z);

            var jeepProfile = VehicleProfile.JeepMb();
            var jeep = new Vehicle(Vehicle.BuildWeenie(jeepProfile), new ObjectGuid(0x75005102u), jeepProfile);
            jeep.Location = Vehicle.ToPosition(x + 100.0, y, z, Quaternion.Identity);
            jeep.GroundState = new GroundState { X = x + 100.0, Y = y, Z = z, Mode = VehicleMode.Parked };
            jeep.State = jeep.GroundState.ToFlightState();
            VehicleManager.RegisterForTesting(jeep);
            _registeredVehicles.Add(jeep.Guid.Full);

            var hellcatProfile = VehicleProfile.HellcatDemo();
            var hellcat = new Vehicle(Vehicle.BuildWeenie(hellcatProfile), new ObjectGuid(0x75005103u), hellcatProfile);
            hellcat.Location = Vehicle.ToPosition(x + 200.0, y, z, Quaternion.Identity);
            hellcat.State = new FlightState { X = x + 200.0, Y = y, Z = z, Mode = VehicleMode.Parked };
            VehicleManager.RegisterForTesting(hellcat);
            _registeredVehicles.Add(hellcat.Guid.Full);

            var pSemi = CreateTestPlayer(0x50005101u, x + 16.5, y, z);
            var pJeep = CreateTestPlayer(0x50005102u, x + 100.0 + 8.5, y, z);
            var pHellcat = CreateTestPlayer(0x50005103u, x + 200.0 + 8.5, y, z);
            var sSemi = CreateSessionWithCapture(pSemi);
            var sJeep = CreateSessionWithCapture(pJeep);
            var sHellcat = CreateSessionWithCapture(pHellcat);

            try
            {
                // Semi (VehicleClass == 3): refused at 16.5 m, admitted at 15.5 m
                VehicleManager.HandleBoard(sSemi, new VehicleBoard { Vehicle = semi.Guid.Full, Seat = 0 });
                Assert.AreEqual(0u, semi.SeatOccupants[0], "semi-379 must refuse boarding at 16.5m");
                var semiRefusals = DrainVehicleMessages(sSemi).OfType<VehicleSeatMsg>().ToList();
                Assert.IsTrue(semiRefusals.Any(m => m.State == VehicleSeatMsg.StateRefused && m.Reason == (uint)VehicleRefusal.TooFar));

                pSemi.Location = Vehicle.ToPosition(x + 15.5, y, z, Quaternion.Identity);
                VehicleManager.HandleBoard(sSemi, new VehicleBoard { Vehicle = semi.Guid.Full, Seat = 0 });
                Assert.AreEqual(pSemi.Guid.Full, semi.SeatOccupants[0], "semi-379 must admit boarding at 15.5m");

                // Jeep (VehicleClass == 0): refused at 8.5 m, admitted at 7.9 m
                VehicleManager.HandleBoard(sJeep, new VehicleBoard { Vehicle = jeep.Guid.Full, Seat = 0 });
                Assert.AreEqual(0u, jeep.SeatOccupants[0], "jeep-mb must refuse boarding at 8.5m");
                var jeepRefusals = DrainVehicleMessages(sJeep).OfType<VehicleSeatMsg>().ToList();
                Assert.IsTrue(jeepRefusals.Any(m => m.State == VehicleSeatMsg.StateRefused && m.Reason == (uint)VehicleRefusal.TooFar));

                pJeep.Location = Vehicle.ToPosition(x + 100.0 + 7.9, y, z, Quaternion.Identity);
                VehicleManager.HandleBoard(sJeep, new VehicleBoard { Vehicle = jeep.Guid.Full, Seat = 0 });
                Assert.AreEqual(pJeep.Guid.Full, jeep.SeatOccupants[0], "jeep-mb must admit boarding at 7.9m");

                // Hellcat (VehicleClass == 0): refused at 8.5 m, admitted at 7.9 m
                VehicleManager.HandleBoard(sHellcat, new VehicleBoard { Vehicle = hellcat.Guid.Full, Seat = 0 });
                Assert.AreEqual(0u, hellcat.SeatOccupants[0], "hellcat-demo must refuse boarding at 8.5m");
                var hcRefusals = DrainVehicleMessages(sHellcat).OfType<VehicleSeatMsg>().ToList();
                Assert.IsTrue(hcRefusals.Any(m => m.State == VehicleSeatMsg.StateRefused && m.Reason == (uint)VehicleRefusal.TooFar));

                pHellcat.Location = Vehicle.ToPosition(x + 200.0 + 7.9, y, z, Quaternion.Identity);
                VehicleManager.HandleBoard(sHellcat, new VehicleBoard { Vehicle = hellcat.Guid.Full, Seat = 0 });
                Assert.AreEqual(pHellcat.Guid.Full, hellcat.SeatOccupants[0], "hellcat-demo must admit boarding at 7.9m");
            }
            finally
            {
                VehicleManager.ClearSeatedForTesting(pSemi);
                VehicleManager.ClearSeatedForTesting(pJeep);
                VehicleManager.ClearSeatedForTesting(pHellcat);
            }
        }

        [TestMethod]
        public void DeployableDestroyDespawnEmissionIdempotencyAndTractorSync()
        {
            double x = 3200.0, y = 4200.0, z = 40.0;
            var observer = CreateTestPlayer(0x50005201u, x + 5.0, y, z);
            var obsSession = CreateSessionWithCapture(observer);
            RegisterOnlinePlayer(observer);

            var physObjProp = typeof(WorldObject).GetProperty(nameof(WorldObject.PhysicsObj), BindingFlags.Instance | BindingFlags.Public);

            try
            {
                // 1) SemiTrailerDeployable.Destroy with PhysicsObj != null && !fromLandblockUnload:
                //    emits exactly 1 Despawn, double-Destroy emits 0 additional, resets tractor PilotStateAcc/ObserverStateAcc
                var tractor = CreateTestSemi(0x75005201u, x, y, z, heading: 0.0);
                var fw = TrailerKinematics.ComputeFifthWheelPose(tractor.GroundState, tractor.Profile.FifthWheelOffsetY, tractor.Profile.FifthWheelOffsetZ);
                var tr1 = RegisterTestTrailer(0x75005210u, SemiTrailerDeployable.WcidChassis40, fw.x, fw.y - TrailerKinematics.Chassis40.KpY, z);
                Assert.IsTrue(VehicleManager.TryHitchTrailer(tractor, tr1, null, out _));
                physObjProp?.SetValue(tr1, (ACE.Server.Physics.PhysicsObj)RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Physics.PhysicsObj)));
                tractor.PilotStateAcc = 0.0;
                tractor.ObserverStateAcc = 0.0;
                DrainVehicleMessages(obsSession);

                tr1.Destroy(true, false);
                var evs1 = DrainVehicleMessages(obsSession).OfType<VehicleEventMsg>().Where(e => e.Kind == (uint)VehicleEventKind.Despawn && e.Vehicle == tr1.Guid.Full).ToList();
                Assert.AreEqual(1, evs1.Count, "SemiTrailerDeployable.Destroy(true, false) with PhysicsObj must emit 1 Despawn");
                Assert.AreEqual(1.0, tractor.PilotStateAcc, 1e-6);
                Assert.AreEqual(1.0, tractor.ObserverStateAcc, 1e-6);
                Assert.AreEqual(0u, tractor.HitchedTrailerGuid);

                // Double-Destroy emits 0 additional Despawn events
                tr1.Destroy(true, false);
                var evs1Dup = DrainVehicleMessages(obsSession).OfType<VehicleEventMsg>().Where(e => e.Kind == (uint)VehicleEventKind.Despawn).ToList();
                Assert.AreEqual(0, evs1Dup.Count, "double Destroy must emit 0 duplicate Despawn events");

                // 2) SemiTrailerDeployable.Destroy with fromLandblockUnload == true emits 0 Despawn
                var trUnload = RegisterTestTrailer(0x75005211u, SemiTrailerDeployable.WcidChassis40, x + 20.0, y, z);
                physObjProp?.SetValue(trUnload, (ACE.Server.Physics.PhysicsObj)RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Physics.PhysicsObj)));
                DrainVehicleMessages(obsSession);
                trUnload.Destroy(false, true);
                var evsUnload = DrainVehicleMessages(obsSession).OfType<VehicleEventMsg>().Where(e => e.Kind == (uint)VehicleEventKind.Despawn).ToList();
                Assert.AreEqual(0, evsUnload.Count, "fromLandblockUnload == true must emit 0 Despawn events");

                // 3) SemiTrailerDeployable.Destroy with PhysicsObj == null emits 0 Despawn
                var trNoPhys = RegisterTestTrailer(0x75005212u, SemiTrailerDeployable.WcidChassis40, x + 40.0, y, z);
                DrainVehicleMessages(obsSession);
                trNoPhys.Destroy(true, false);
                var evsNoPhys = DrainVehicleMessages(obsSession).OfType<VehicleEventMsg>().Where(e => e.Kind == (uint)VehicleEventKind.Despawn).ToList();
                Assert.AreEqual(0, evsNoPhys.Count, "PhysicsObj == null must emit 0 Despawn events");

                // 4) IsoContainerDeployable.Destroy while mounted on a coupled trailer:
                //    emits 1 Despawn, double-Destroy emits 0 additional, and refreshes tractor TowMassMul / TrailerFlags / StateAcc
                var tractor2 = CreateTestSemi(0x75005202u, x + 60.0, y, z, heading: 0.0);
                var fw2 = TrailerKinematics.ComputeFifthWheelPose(tractor2.GroundState, tractor2.Profile.FifthWheelOffsetY, tractor2.Profile.FifthWheelOffsetZ);
                var tr2 = RegisterTestTrailer(0x75005213u, SemiTrailerDeployable.WcidChassis40, fw2.x, fw2.y - TrailerKinematics.Chassis40.KpY, z);
                var c2 = RegisterTestContainer(0x75005214u, IsoContainerDeployable.Wcid40ftHC, fw2.x, fw2.y - TrailerKinematics.Chassis40.KpY, z);
                Assert.IsTrue(tr2.TryMountContainer(c2, 0, out _));
                tr2.TwistlockLocked = true;
                Assert.IsTrue(VehicleManager.TryHitchTrailer(tractor2, tr2, null, out _));
                physObjProp?.SetValue(c2, (ACE.Server.Physics.PhysicsObj)RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Physics.PhysicsObj)));
                Assert.AreEqual(TrailerKinematics.TowMassLoaded, tractor2.GroundState.TowMassMul, 1e-6);
                tractor2.PilotStateAcc = 0.0;
                tractor2.ObserverStateAcc = 0.0;
                DrainVehicleMessages(obsSession);

                c2.Destroy(true, false);
                var cEvs = DrainVehicleMessages(obsSession).OfType<VehicleEventMsg>().Where(e => e.Kind == (uint)VehicleEventKind.Despawn && e.Vehicle == c2.Guid.Full).ToList();
                Assert.AreEqual(1, cEvs.Count, "IsoContainerDeployable.Destroy(true, false) with PhysicsObj must emit 1 Despawn");
                Assert.AreEqual(0u, tr2.MountedContainerGuid);
                Assert.IsFalse(tr2.TwistlockLocked);
                Assert.AreEqual(TrailerKinematics.TowMassEmptyChassis, tractor2.GroundState.TowMassMul, 1e-6, "tractor TowMassMul must refresh to EmptyChassis immediately");
                Assert.AreEqual(tr2.ComputeTrailerFlags(), tractor2.TrailerFlags, "tractor TrailerFlags must refresh immediately");
                Assert.AreEqual(1.0, tractor2.PilotStateAcc, 1e-6);
                Assert.AreEqual(1.0, tractor2.ObserverStateAcc, 1e-6);

                c2.Destroy(true, false);
                var cEvsDup = DrainVehicleMessages(obsSession).OfType<VehicleEventMsg>().Where(e => e.Kind == (uint)VehicleEventKind.Despawn).ToList();
                Assert.AreEqual(0, cEvsDup.Count, "double IsoContainerDeployable.Destroy must emit 0 duplicate Despawn events");
            }
            finally
            {
                UnregisterOnlinePlayer(observer.Guid.Full);
            }
        }

        [TestMethod]
        public void TrailerSpawnAlignmentAcrossHeadingsAndHitchedExclusion()
        {
            double x = 3500.0, y = 4500.0, z = 40.0;
            VehicleColliderCache.BridgeSupportOverride = (_, _, _) => new BridgeSupport { Found = true, DeckZ = z, Nz = 1.0 };

            // 1) Kingpin alignment across headings 0..330 deg
            var tractor = CreateTestSemi(0x75005301u, x, y, z, heading: 0.0);
            var player = CreateTestPlayer(0x50005301u, x + 3.0, y + 3.0, z);
            uint trGuidSeq = 0x75005310u;

            for (int deg = 0; deg < 360; deg += 30)
            {
                var h = Deg(deg);
                tractor.Location = Vehicle.ToPosition(x, y, z, Vehicle.YawOnly(h));
                tractor.GroundState = new GroundState { X = x, Y = y, Z = z, Heading = GroundModel.WrapHeading(h), Mode = VehicleMode.Parked };
                tractor.State = tractor.GroundState.ToFlightState();

                var spawnPos = VehicleCommands.ComputeTrailerSpawnPosition(player, SemiTrailerDeployable.WcidChassis40);
                var (sx, sy, sz) = Vehicle.ToGlobal(spawnPos);
                var trHeading = VehicleManager.HeadingOf(spawnPos.Rotation);

                var tr = RegisterTestTrailer(trGuidSeq++, SemiTrailerDeployable.WcidChassis40, sx, sy, sz, trHeading);
                Assert.IsTrue(VehicleManager.TryHitchTrailer(tractor, tr, null, out var hitchErr),
                    $"@trailer spawn pose at heading {deg} deg must hitch cleanly: {hitchErr}");
                VehicleManager.UnhitchTrailer(tractor, tr, null, broadcastEvents: false);
            }

            // 2) Hitched tractor exclusion: hitched near-tractor is ignored in favor of unhitched tractor (or player fallback)
            var tractorA = tractor;
            tractorA.Location = Vehicle.ToPosition(x, y, z, Vehicle.YawOnly(0.0));
            tractorA.GroundState = new GroundState { X = x, Y = y, Z = z, Heading = 0.0, Mode = VehicleMode.Parked };
            tractorA.State = tractorA.GroundState.ToFlightState();
            tractorA.HitchedTrailerGuid = 0x75009999u; // already hitched!

            var tractorB = CreateTestSemi(0x75005302u, x + 10.0, y, z, heading: Deg(90.0));
            player.Location = Vehicle.ToPosition(x + 2.0, y, z, Vehicle.YawOnly(0.0)); // closer to hitched tractorA (2 m) than unhitched tractorB (8 m)

            var posPickB = VehicleCommands.ComputeTrailerSpawnPosition(player, SemiTrailerDeployable.WcidChassis40);
            Assert.AreEqual(Deg(90.0), VehicleManager.HeadingOf(posPickB.Rotation), 1e-3,
                "hitched tractorA must be excluded so unhitched tractorB (90 deg) is selected");

            // If both are hitched, falls back to player heading (0 deg) and +6m forward
            tractorB.HitchedTrailerGuid = 0x75009998u;
            var posFallback = VehicleCommands.ComputeTrailerSpawnPosition(player, SemiTrailerDeployable.WcidChassis40);
            var (fx, fy, fz) = Vehicle.ToGlobal(posFallback);
            Assert.AreEqual(0.0, VehicleManager.HeadingOf(posFallback.Rotation), 1e-3);
            Assert.AreEqual(x + 2.0, fx, 1e-3);
            Assert.AreEqual(y + 6.0, fy, 1e-3);
            Assert.AreEqual(z, fz, 1e-3);
        }

        [TestMethod]
        public void OpenDoorContainerUnmountAndDestroySnapToFlatTerrainNotOwnFloor()
        {
            const int lbX = 13, lbY = 13;
            uint gridKey = ((uint)lbX << 24) | ((uint)lbY << 16);
            var gridsField = typeof(VehicleTerrain).GetField("grids", BindingFlags.Static | BindingFlags.NonPublic);
            var grids = (ConcurrentDictionary<uint, LandblockGrid>)gridsField?.GetValue(null);
            Assert.IsNotNull(grids);
            bool hadPrev = grids.TryGetValue(gridKey, out var prevGrid);

            try
            {
                var flat40 = new float[81];
                Array.Fill(flat40, 40.0f);
                grids[gridKey] = new LandblockGrid { Heights = flat40 };
                VehicleColliderCache.BridgeSupportOverride = null;

                double gx = lbX * 192.0 + 50.0;
                double gy = lbY * 192.0 + 50.0;
                Assert.AreEqual(40.0, VehicleTerrain.Ground(gx, gy), 1e-3);

                // 1) UnmountContainer with open doors (DoorProgress = 1.0f) must snap to 40.0 m, not 41.482 m
                var tr1 = RegisterTestTrailer(0x75005401u, SemiTrailerDeployable.WcidChassis40, gx, gy, 40.0);
                var c1 = RegisterTestContainer(0x75005402u, IsoContainerDeployable.Wcid40ftHC, gx, gy, 40.0);
                Assert.IsTrue(tr1.TryMountContainer(c1, 0, out _));
                c1.SetDoorProgress(1.0f);
                Assert.AreEqual(1.0f, c1.DoorProgress, 1e-6);
                Assert.AreEqual(41.32, c1.Position.Z, 1e-3);

                Assert.IsTrue(tr1.UnmountContainer(out _, snapToGround: true));
                Assert.AreEqual(40.0, c1.Position.Z, 1e-3,
                    "UnmountContainer with open doors must snap to flat terrain 40.0 m, not self-match own floor at 41.482 m");

                // 2) SemiTrailerDeployable.Destroy with open doors must snap to 40.0 m, not 41.482 m
                var tr2 = RegisterTestTrailer(0x75005403u, SemiTrailerDeployable.WcidChassis40, gx + 20.0, gy, 40.0);
                var c2 = RegisterTestContainer(0x75005404u, IsoContainerDeployable.Wcid40ftHC, gx + 20.0, gy, 40.0);
                Assert.IsTrue(tr2.TryMountContainer(c2, 0, out _));
                c2.SetDoorProgress(1.0f);
                Assert.AreEqual(41.32, c2.Position.Z, 1e-3);

                tr2.Destroy(true, false);
                Assert.AreEqual(40.0, c2.Position.Z, 1e-3,
                    "SemiTrailerDeployable.Destroy with open doors must snap to flat terrain 40.0 m, not self-match own floor at 41.482 m");
            }
            finally
            {
                if (hadPrev) grids[gridKey] = prevGrid;
                else grids.TryRemove(gridKey, out _);
            }
        }
    }
}
