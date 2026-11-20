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
using ACE.Server.Vehicles.AirDefense;
using ACE.Server.Vehicles.Deployables;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests.Vehicles
{
    [TestClass]
    public class SidelifterTests
    {
        readonly List<uint> _registeredVehicles = new List<uint>();

        [ClassInitialize]
        public static void SetUp(TestContext _)
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var wdb = DatabaseManager.World;
            var nameCache = (ConcurrentDictionary<string, uint>)typeof(WorldDatabaseWithEntityCache)
                .GetField("weenieClassNameToClassIdCache", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(wdb);
            var idCache = (ConcurrentDictionary<uint, Weenie>)typeof(WorldDatabaseWithEntityCache)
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
            AirDefenseManager.ClearStations();
            DeployableManager.EnterWorldOverrideForTesting = _ => true;
            _registeredVehicles.Clear();
        }

        [TestCleanup]
        public void Cleanup()
        {
            foreach (var guid in _registeredVehicles)
                VehicleManager.UnregisterForTesting(guid);
            _registeredVehicles.Clear();
            DeployableManager.Clear();
            AirDefenseManager.ClearStations();
            VehicleManager.AuxLandblockChangedObserverForTesting = null;
            VehicleColliderCache.BridgeSupportOverride = null;
            VehicleManager.EnabledOverride = null;
        }

        static double Deg(double d) => d * Math.PI / 180.0;

        static Player CreateTestPlayer(uint guid, double x, double y, double z)
        {
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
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
            biota.PropertiesAttribute2nd[PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100, CurrentLevel = 100 };
            typeof(WorldObject).GetField("<Biota>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(player, biota);
            typeof(WorldObject).GetField("ephemeralPositions", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(player, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("positionCache", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(player, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("BiotaDatabaseLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(player, new ReaderWriterLockSlim());
            typeof(WorldObject).GetField("<Sequences>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(player, new ACE.Server.Network.Sequence.SequenceManager());
            var vitals = new Dictionary<PropertyAttribute2nd, ACE.Server.WorldObjects.Entity.CreatureVital>();
            vitals[PropertyAttribute2nd.MaxHealth] = new ACE.Server.WorldObjects.Entity.CreatureVital(player, PropertyAttribute2nd.MaxHealth) { Current = 100 };
            typeof(Creature).GetField("Vitals", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(player, vitals);
            player.Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity);
            return player;
        }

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

        Vehicle CreateTestSemi(uint guid, double x, double y, double z, double heading = 0.0)
        {
            var p = VehicleProfile.Semi379();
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

        static SemiTrailerDeployable RegisterSidelifter(uint guid, double x, double y, double z, double heading = 0.0)
        {
            var tr = new SemiTrailerDeployable(SemiTrailerDeployable.BuildWeenie(SemiTrailerDeployable.WcidSidelifter40), new ObjectGuid(guid));
            tr.SetWorldPose(x, y, z, heading, 0.0, 0.0);
            DeployableManager.Register(tr);
            return tr;
        }

        static IsoContainerDeployable RegisterContainer(uint guid, uint wcid, double x, double y, double z, double heading = 0.0)
        {
            var c = new IsoContainerDeployable(IsoContainerDeployable.BuildWeenie(wcid), new ObjectGuid(guid));
            c.SetWorldPose(x, y, z, heading, 0.0, 0.0);
            DeployableManager.Register(c);
            return c;
        }

        static void StepSidelifterSeconds(SemiTrailerDeployable tr, double seconds, double dt = 1.0 / 30.0)
        {
            int steps = (int)Math.Ceiling(seconds / dt);
            for (int i = 0; i < steps; i++)
                tr.TickSidelifter(dt);
        }

        [TestMethod]
        public void SidelifterKinematicsParityContinuityAndSlopeChecks()
        {
            Assert.AreEqual(3.85, SidelifterKinematics.SidelifterOutreachX, 1e-12);
            Assert.AreEqual(3.60, SidelifterKinematics.OutriggerReachX, 1e-12);
            Assert.AreEqual(0.45, SidelifterKinematics.HoistClearanceZ, 1e-12);
            Assert.AreEqual(0.25, SidelifterKinematics.SwingArcCrownZ, 1e-12);
            Assert.AreEqual(0.9945, SidelifterKinematics.MaxSlopeCos, 1e-12);
            Assert.AreEqual(1.32, SidelifterKinematics.ChassisDeckZ, 1e-12);
            Assert.AreEqual(2.9265, SidelifterKinematics.CraneSpanY20ft, 1e-12);
            Assert.AreEqual(5.9925, SidelifterKinematics.CraneSpanY40ft, 1e-12);

            Assert.AreEqual(0.0, SidelifterKinematics.GetPhaseDuration(SideliftPhase.Idle), 1e-12);
            Assert.AreEqual(2.2, SidelifterKinematics.GetPhaseDuration(SideliftPhase.OutriggersDeploying), 1e-12);
            Assert.AreEqual(3.0, SidelifterKinematics.GetPhaseDuration(SideliftPhase.Swinging), 1e-12);
            Assert.AreEqual(2.9265, SidelifterKinematics.ComputeCraneSpanY(DeployableKind.IsoContainer20), 1e-12);
            Assert.AreEqual(5.9925, SidelifterKinematics.ComputeCraneSpanY(DeployableKind.IsoContainer40), 1e-12);
            Assert.AreEqual(5.9925, SidelifterKinematics.ComputeCraneSpanY(DeployableKind.IsoContainer40HC), 1e-12);

            Assert.AreEqual(0.0, SidelifterKinematics.Clamp01(double.NaN));
            Assert.AreEqual(0.0, SidelifterKinematics.Clamp01(double.NegativeInfinity));
            Assert.AreEqual(1.0, SidelifterKinematics.Clamp01(double.PositiveInfinity));

            // C0 continuity across phases 0..10
            foreach (bool isLoad in new[] { false, true })
            {
                foreach (int side in new[] { 1, -1 })
                {
                    foreach (double gnd in new[] { -0.5, 0.0, 1.5 })
                    {
                        for (int ph = 0; ph < 10; ph++)
                        {
                            var a = SidelifterKinematics.EvaluateContainerLocalPose((SideliftPhase)ph, 1.0, side, isLoad, 1.32, gnd, 0.25);
                            var b = SidelifterKinematics.EvaluateContainerLocalPose((SideliftPhase)(ph + 1), 0.0, side, isLoad, 1.32, gnd, 0.25);
                            Assert.AreEqual(a.X, b.X, 1e-12, $"X ph {ph}->{ph + 1}");
                            Assert.AreEqual(a.Y, b.Y, 1e-12, $"Y ph {ph}->{ph + 1}");
                            Assert.AreEqual(a.Z, b.Z, 1e-12, $"Z ph {ph}->{ph + 1}");
                            Assert.AreEqual(a.CraneBoomAngle, b.CraneBoomAngle, 1e-12);
                            Assert.AreEqual(a.CraneJibAngle, b.CraneJibAngle, 1e-12);
                            Assert.AreEqual(a.ChainLen, b.ChainLen, 1e-12);
                            Assert.AreEqual(0.0, a.Roll, 1e-12);
                        }

                        var mid = SidelifterKinematics.EvaluateContainerLocalPose(SideliftPhase.Swinging, 0.5, side, isLoad, 1.32, gnd, 0.0);
                        double expectedPeak = Math.Max(1.32, gnd) + SidelifterKinematics.HoistClearanceZ + SidelifterKinematics.SwingArcCrownZ;
                        Assert.AreEqual(side * 3.85 * 0.5, mid.X, 1e-12);
                        Assert.AreEqual(expectedPeak, mid.Z, 1e-12);
                    }
                }
            }

            // Slope check boundaries: 5.9 deg passes, 6.0 deg passes, 6.1 deg fails, single corner drop fails
            double dz59 = Math.Tan(Deg(5.9)) * 2.44;
            Assert.IsTrue(SidelifterKinematics.CheckOutriggerSlope(10, 10 + dz59, 10, 10 + dz59).Ok);
            double dz60 = Math.Tan(Deg(6.0)) * 2.44;
            Assert.IsTrue(SidelifterKinematics.CheckOutriggerSlope(10, 10 + dz60, 10, 10 + dz60).Ok);
            double dz61 = Math.Tan(Deg(6.1)) * 2.44;
            Assert.IsFalse(SidelifterKinematics.CheckOutriggerSlope(10, 10 + dz61, 10, 10 + dz61).Ok);
            Assert.IsFalse(SidelifterKinematics.CheckOutriggerSlope(10, 10, 10, 10 - 0.35, 2.44, 11.985).Ok);
            Assert.IsFalse(SidelifterKinematics.CheckOutriggerSlope(new[] { new Vector3(0, 0, -1) }).Ok);
            Assert.IsFalse(SidelifterKinematics.CheckOutriggerSlope(new[] { new Vector3(0, 0, 0) }).Ok);
        }

        [TestMethod]
        public void Iso3874SafetyInterlocksAndTractorDriveLock()
        {
            const int lbX = 14, lbY = 14;
            uint gridKey = ((uint)lbX << 24) | ((uint)lbY << 16);
            var gridsField = typeof(VehicleTerrain).GetField("grids", BindingFlags.Static | BindingFlags.NonPublic);
            var grids = (ConcurrentDictionary<uint, LandblockGrid>)gridsField?.GetValue(null);
            bool hadPrev = grids.TryGetValue(gridKey, out var prevGrid);

            double gx = lbX * 192.0 + 60.0;
            double gy = lbY * 192.0 + 60.0;
            var observer = CreateTestPlayer(0x50006001u, gx + 2.0, gy, 40.0);
            var session = CreateSessionWithCapture(observer);
            RegisterOnlinePlayer(observer);

            try
            {
                var flat40 = new float[81];
                Array.Fill(flat40, 40.0f);
                grids[gridKey] = new LandblockGrid { Heights = flat40 };

                var tractor = CreateTestSemi(0x75006001u, gx, gy, 40.0);
                var fw = TrailerKinematics.ComputeFifthWheelPose(tractor.GroundState, tractor.Profile.FifthWheelOffsetY, tractor.Profile.FifthWheelOffsetZ);
                var sl = RegisterSidelifter(0x75006002u, fw.x, fw.y - TrailerKinematics.Chassis40.KpY, 40.0);
                var box = RegisterContainer(0x75006003u, IsoContainerDeployable.Wcid40ftHC, fw.x, fw.y - TrailerKinematics.Chassis40.KpY, 41.32);

                Assert.AreEqual(DeployableKind.TrailerSidelifter40, sl.Kind);
                Assert.IsTrue(sl.IsSidelifter);
                Assert.IsTrue(sl.TryMountContainer(box, 0, out _));
                Assert.IsTrue(VehicleManager.TryHitchTrailer(tractor, sl, observer, out _));

                // 1) Refuses offload if outriggers not planted
                Assert.IsFalse(sl.TryStartSideliftOffload(1, autoCycle: false, out var errNoOutriggers, observer));
                StringAssert.Contains(errNoOutriggers, "outrigger", StringComparison.OrdinalIgnoreCase);

                // 2) Refuses while tractor moving (> 0.25 m/s)
                tractor.GroundState.Mode = VehicleMode.Driving;
                tractor.GroundState.Speed = 1.5;
                tractor.State = tractor.GroundState.ToFlightState();
                Assert.IsFalse(sl.TryDeployOutriggers(1, out var errMoving, observer));
                StringAssert.Contains(errMoving, "Park", StringComparison.OrdinalIgnoreCase);

                tractor.GroundState.Mode = VehicleMode.Parked;
                tractor.GroundState.Speed = 0.0;
                tractor.State = tractor.GroundState.ToFlightState();

                // 3) Deploy outriggers cleanly
                Assert.IsTrue(sl.TryDeployOutriggers(1, out _, observer));
                StepSidelifterSeconds(sl, 2.5);
                Assert.AreEqual(SideliftPhase.OutriggersPlanted, sl.SideliftPhase);
                Assert.AreEqual(1.0f, sl.OutriggerProgress, 1e-4f);

                // 4) Tractor drive lock: throttle clamped & handbrake forced while SideliftPhase != Idle
                VehicleManager.SetSeatedForTesting(observer, tractor, 0);
                tractor.Input.Add(new VehicleInput
                {
                    Vehicle = tractor.Guid.Full,
                    Frames = { new VehicleInputFrame { Seq = 1, Throttle = 255, Buttons = 0 } }
                }, DateTime.UtcNow);
                VehicleManager.StepVehicleForTesting(tractor, observer);
                Assert.AreEqual(0.0, tractor.GroundState.Speed, 1e-6, "tractor must not accelerate while outriggers are deployed");
                Assert.IsTrue((tractor.GroundState.GroundFlags & 0x02) != 0 || tractor.IsParked);
                VehicleManager.ClearSeatedForTesting(observer);

                // 5) Refuses manual offload while twistlocks locked
                Assert.IsTrue(sl.TwistlockLocked);
                Assert.IsFalse(sl.TryStartSideliftOffload(1, autoCycle: false, out var errTwistlock, observer));
                StringAssert.Contains(errTwistlock, "twistlock", StringComparison.OrdinalIgnoreCase);

                // 6) Refuses offload if container doors open (via HandleTrailerAction -> SideliftRefused event)
                sl.TwistlockLocked = false;
                box.SetDoorProgress(0.5f);
                DrainVehicleMessages(session);
                VehicleManager.HandleTrailerAction(session, new VehicleTrailerAction
                {
                    TrailerGuid = sl.Guid.Full,
                    VehicleGuid = tractor.Guid.Full,
                    Action = (byte)TrailerActionKind.SideliftOffload,
                    Flags = 0,
                });
                var refusedEvs = DrainVehicleMessages(session).OfType<VehicleEventMsg>().ToList();
                Assert.IsTrue(refusedEvs.Any(e => e.Kind == (uint)VehicleEventKind.SideliftRefused));

                box.SetDoorProgress(0.0f);

                // 7) Steep terrain (> 6 deg) refuses offload
                var steep = new float[81];
                for (int ix = 0; ix < 9; ix++)
                    for (int iy = 0; iy < 9; iy++)
                        steep[ix * 9 + iy] = 40.0f + ix * 3.5f; // ~8.3 deg slope across 24m cells
                grids[gridKey] = new LandblockGrid { Heights = steep };
                Assert.IsFalse(sl.TryStartSideliftOffload(1, autoCycle: false, out var errSlope, observer));
                StringAssert.Contains(errSlope, "slope", StringComparison.OrdinalIgnoreCase);

                // Restore flat terrain and start offload
                grids[gridKey] = new LandblockGrid { Heights = flat40 };
                Assert.IsTrue(sl.TryStartSideliftOffload(1, autoCycle: false, out _, observer));

                // Step to Swinging phase -> container doors must be locked during active swing!
                StepSidelifterSeconds(sl, 4.5);
                Assert.IsTrue(sl.SideliftPhase >= SideliftPhase.Hoisting && sl.SideliftPhase <= SideliftPhase.Lowering);
                Assert.IsFalse(box.CanOperateDoors(out var doorLockReason));
                StringAssert.Contains(doorLockReason, "sidelifter", StringComparison.OrdinalIgnoreCase);

                // Mid-air cancel is refused
                Assert.IsFalse(sl.CancelSidelift(out var cancelErr));
                StringAssert.Contains(cancelErr, "mid-air", StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                VehicleManager.ClearSeatedForTesting(observer);
                UnregisterOnlinePlayer(observer.Guid.Full);
                if (hadPrev) grids[gridKey] = prevGrid;
                else grids.TryRemove(gridKey, out _);
            }
        }

        [TestMethod]
        public void FullSideliftAutoOffloadAndReload20Ft40HcLeftRightAndBridgeDrop()
        {
            const int lbX = 15, lbY = 15;
            uint gridKey = ((uint)lbX << 24) | ((uint)lbY << 16);
            uint leftGridKey = ((uint)(lbX - 1) << 24) | ((uint)lbY << 16);
            var gridsField = typeof(VehicleTerrain).GetField("grids", BindingFlags.Static | BindingFlags.NonPublic);
            var grids = (ConcurrentDictionary<uint, LandblockGrid>)gridsField?.GetValue(null);
            bool hadPrev = grids.TryGetValue(gridKey, out var prevGrid);
            bool hadLeftPrev = grids.TryGetValue(leftGridKey, out var prevLeftGrid);

            double gx = lbX * 192.0 + 2.0; // near landblock boundary so left offload (-3.85m) crosses into lb 14!
            double gy = lbY * 192.0 + 60.0;
            var observer = CreateTestPlayer(0x50006101u, gx + 1.0, gy, 40.0);
            var session = CreateSessionWithCapture(observer);
            RegisterOnlinePlayer(observer);

            try
            {
                var flat40 = new float[81];
                Array.Fill(flat40, 40.0f);
                grids[gridKey] = new LandblockGrid { Heights = flat40 };
                grids[leftGridKey] = new LandblockGrid { Heights = flat40 };
                // Also mock bridge deck at 52.0m over -5.0m terrain for bridge-aware drop test
                VehicleColliderCache.BridgeSupportOverride = (px, py, refZ) =>
                    px > gx + 50.0 ? new BridgeSupport { Found = true, DeckZ = 52.0, Nz = 1.0 } : default;

                // 1) 40HC AutoOffload left (-1) crossing landblock edge + AutoLoad back onto trailer
                var tractor = CreateTestSemi(0x75006101u, gx, gy, 40.0, heading: 0.0);
                var fw = TrailerKinematics.ComputeFifthWheelPose(tractor.GroundState, tractor.Profile.FifthWheelOffsetY, tractor.Profile.FifthWheelOffsetZ);
                var sl = RegisterSidelifter(0x75006102u, fw.x, fw.y - TrailerKinematics.Chassis40.KpY, 40.0, heading: 0.0);
                var c40 = RegisterContainer(0x75006103u, IsoContainerDeployable.Wcid40ftHC, fw.x, fw.y - TrailerKinematics.Chassis40.KpY, 41.32, heading: 0.0);

                Assert.IsTrue(sl.TryMountContainer(c40, 0, out _));
                Assert.IsTrue(VehicleManager.TryHitchTrailer(tractor, sl, observer, out _));
                Assert.AreEqual(TrailerKinematics.TowMassLoaded, tractor.GroundState.TowMassMul, 1e-6);

                var lbTransitions = new List<uint>();
                VehicleManager.AuxLandblockChangedObserverForTesting = (wo, _, toLb) =>
                {
                    if (wo == c40) lbTransitions.Add(toLb.LandblockX);
                };

                DrainVehicleMessages(session);
                Assert.IsTrue(sl.TryStartSideliftOffload(-1, autoCycle: true, out var offErr, observer), offErr);
                Assert.AreEqual(5.9925f, sl.CraneSpanY, 1e-4f);

                // Step through full ~15.7s auto cycle
                double minIntermediateX = double.MaxValue;
                double maxIntermediateZ = double.MinValue;
                for (int i = 0; i < 600; i++)
                {
                    sl.TickSidelifter(1.0 / 30.0);
                    minIntermediateX = Math.Min(minIntermediateX, c40.Position.X);
                    maxIntermediateZ = Math.Max(maxIntermediateZ, c40.Position.Z);
                    if (sl.SideliftPhase == SideliftPhase.Idle) break;
                }

                Assert.AreEqual(SideliftPhase.Idle, sl.SideliftPhase);
                Assert.AreEqual(0u, sl.MountedContainerGuid);
                Assert.AreEqual(0u, c40.MountedOnTrailerGuid);
                Assert.IsFalse(sl.TwistlockLocked);
                Assert.AreEqual(TrailerKinematics.TowMassEmptyChassis, tractor.GroundState.TowMassMul, 1e-6);
                Assert.AreEqual(fw.x - 3.85, c40.Position.X, 0.05);
                Assert.AreEqual(40.0, c40.Position.Z, 0.05, "offload touchdown must snap to groundZ 40.0m");
                Assert.IsTrue(maxIntermediateZ > 41.9, "swing arc must hoist clear above deck");
                Assert.IsTrue(lbTransitions.Count > 0, "crossing 192m landblock boundary must trigger MoveAuxWorldObject");

                var evs = DrainVehicleMessages(session).OfType<VehicleEventMsg>().ToList();
                Assert.IsTrue(evs.Any(e => e.Kind == (uint)VehicleEventKind.SideliftStarted));
                Assert.IsTrue(evs.Any(e => e.Kind == (uint)VehicleEventKind.SideliftComplete));

                // Reload back onto trailer via AutoLoad
                Assert.IsTrue(sl.TryStartSideliftLoad(c40.Guid.Full, -1, autoCycle: true, out var loadErr, observer), loadErr);
                StepSidelifterSeconds(sl, 18.0);
                Assert.AreEqual(SideliftPhase.Idle, sl.SideliftPhase);
                Assert.AreEqual(c40.Guid.Full, sl.MountedContainerGuid);
                Assert.AreEqual(sl.Guid.Full, c40.MountedOnTrailerGuid);
                Assert.IsTrue(sl.TwistlockLocked);
                Assert.AreEqual(TrailerKinematics.TowMassLoaded, tractor.GroundState.TowMassMul, 1e-6);
                Assert.AreEqual(41.32, c40.Position.Z, 0.05);

                // 2) 20ft container on bridge deck (52.0m) -> CraneSpanY = 2.9265 & bridge-aware touchdown Z = 52.0m
                var slBridge = RegisterSidelifter(0x75006110u, gx + 70.0, gy, 52.0, heading: 0.0);
                var c20 = RegisterContainer(0x75006111u, IsoContainerDeployable.Wcid20ft, gx + 70.0, gy, 53.32, heading: 0.0);
                Assert.IsTrue(slBridge.TryMountContainer(c20, 1, out _));
                Assert.AreEqual(2.9265f, slBridge.CraneSpanY, 1e-4f, "TryMountContainer must immediately set 20ft CraneSpanY");
                Assert.IsTrue(slBridge.TryStartSideliftOffload(1, autoCycle: true, out var bErr, observer), bErr);
                Assert.AreEqual(2.9265f, slBridge.CraneSpanY, 1e-4f);
                StepSidelifterSeconds(slBridge, 18.0);
                Assert.AreEqual(SideliftPhase.Idle, slBridge.SideliftPhase);
                Assert.AreEqual(52.0, c20.Position.Z, 0.05, "offload on bridge must snap to 52.0m DeckZ");
                Assert.AreEqual(gx + 70.0 + 3.85, c20.Position.X, 0.05);
            }
            finally
            {
                VehicleManager.AuxLandblockChangedObserverForTesting = null;
                UnregisterOnlinePlayer(observer.Guid.Full);
                if (hadPrev) grids[gridKey] = prevGrid;
                else grids.TryRemove(gridKey, out _);
                if (hadLeftPrev) grids[leftGridKey] = prevLeftGrid;
                else grids.TryRemove(leftGridKey, out _);
            }
        }

        [TestMethod]
        public void UnderFramePalletJackRackPresetAndDestroyCleanup()
        {
            const int lbX = 16, lbY = 21;
            uint gridKey = ((uint)lbX << 24) | ((uint)lbY << 16);
            var gridsField = typeof(VehicleTerrain).GetField("grids", BindingFlags.Static | BindingFlags.NonPublic);
            var grids = (ConcurrentDictionary<uint, LandblockGrid>)gridsField?.GetValue(null);
            bool hadPrev = grids.TryGetValue(gridKey, out var prevGrid);

            double x = lbX * 192.0 + 60.0, y = lbY * 192.0 + 60.0, z = 40.0;
            var flat40 = new float[81];
            Array.Fill(flat40, 40.0f);
            grids[gridKey] = new LandblockGrid { Heights = flat40 };
            VehicleColliderCache.BridgeSupportOverride = (_, _, _) => new BridgeSupport { Found = true, DeckZ = z, Nz = 1.0 };

            try
            {

            var player = CreateTestPlayer(0x50006201u, x + 2.0, y, z);
            var sl = RegisterSidelifter(0x75006201u, x, y, z);
            var jack = new PalletJackDeployable(new Vector3((float)(x + 2.0), (float)y, (float)z), 0f, player);
            DeployableManager.Register(jack);

            // Cannot stow while jack is operated or carrying cargo
            Assert.IsTrue(jack.TryGrab(player, out _));
            Assert.IsFalse(sl.TryStowPalletJack(jack, out _));
            Assert.IsTrue(jack.Release(player, out _));

            jack.CarriedWcid = 4000010;
            Assert.IsFalse(sl.TryStowPalletJack(jack, out _));
            jack.CarriedWcid = 0;

            // Stow cleanly onto rack
            Assert.IsTrue(sl.TryStowPalletJack(jack, out var stowErr), stowErr);
            Assert.AreEqual(jack.Guid.Full, sl.StowedPalletJackGuid);
            Assert.AreEqual(sl.Guid.Full, jack.StowedOnTrailerGuid);
            Assert.IsFalse(jack.IsActive);
            var msg = sl.CreateTrailerStateMsg();
            Assert.IsTrue((msg.SideliftFlags & SideliftFlags.HasStowedPalletJack) != 0);
            Assert.AreEqual(jack.Guid.Full, msg.StowedPalletJackGuid);

            // Deploy back to curbside ground
            Assert.IsTrue(sl.TryDeployPalletJack(player, out var deployed, out var depErr, side: 1), depErr);
            Assert.AreSame(jack, deployed);
            Assert.AreEqual(0u, sl.StowedPalletJackGuid);
            Assert.AreEqual(0u, jack.StowedOnTrailerGuid);
            Assert.IsTrue(jack.IsActive);

            // @trailer preset sidelifter40 spawns semi + sidelifter + FOB container + stowed pallet jack
            var session = CreateSessionWithCapture(player);
            VehicleCommands.HandleTrailer(session, "preset", "sidelifter40");
            var spawnedTrailer = DeployableManager.GetAll().OfType<SemiTrailerDeployable>()
                .FirstOrDefault(t => t != sl && t.IsSidelifter);
            Assert.IsNotNull(spawnedTrailer);
            Assert.AreNotEqual(0u, spawnedTrailer.CoupledTractorGuid);
            Assert.AreNotEqual(0u, spawnedTrailer.MountedContainerGuid);
            Assert.AreNotEqual(0u, spawnedTrailer.StowedPalletJackGuid);
            _registeredVehicles.Add(spawnedTrailer.CoupledTractorGuid);

            var spawnedContainer = DeployableManager.GetDeployable(spawnedTrailer.MountedContainerGuid) as IsoContainerDeployable;
            Assert.IsNotNull(spawnedContainer);
            Assert.AreEqual(7, spawnedContainer.OccupiedFullBayCount, "sidelifter40 preset must preload 9 FOB units across 7 bays");

            // Destroy trailer drops stowed jack safely to ground
            uint jackGuid = spawnedTrailer.StowedPalletJackGuid;
            spawnedTrailer.Destroy(true, false);
            var remainingJack = DeployableManager.GetDeployable(jackGuid) as PalletJackDeployable;
            Assert.IsNotNull(remainingJack);
            Assert.AreEqual(0u, remainingJack.StowedOnTrailerGuid);
            Assert.IsTrue(remainingJack.IsActive);
            }
            finally
            {
                if (hadPrev) grids[gridKey] = prevGrid;
                else grids.TryRemove(gridKey, out _);
            }
        }

        [TestMethod]
        public void TryMountContainerRejectsDuringActiveSidelift()
        {
            const int lbX = 16, lbY = 22;
            uint gridKey = ((uint)lbX << 24) | ((uint)lbY << 16);
            var gridsField = typeof(VehicleTerrain).GetField("grids", BindingFlags.Static | BindingFlags.NonPublic);
            var grids = (ConcurrentDictionary<uint, LandblockGrid>)gridsField?.GetValue(null);
            bool hadPrev = grids.TryGetValue(gridKey, out var prevGrid);

            double x = lbX * 192.0 + 60.0, y = lbY * 192.0 + 60.0, z = 40.0;
            var flat40 = new float[81];
            Array.Fill(flat40, 40.0f);
            grids[gridKey] = new LandblockGrid { Heights = flat40 };

            try
            {
                var sl = RegisterSidelifter(0x75006301u, x, y, z);
                var c20Ground = RegisterContainer(0x75006302u, IsoContainerDeployable.Wcid20ft, x + 3.85, y, z);
                var c20Other = RegisterContainer(0x75006303u, IsoContainerDeployable.Wcid20ft, x - 3.85, y, z);

                Assert.IsTrue(sl.TryStartSideliftLoad(c20Ground.Guid.Full, 1, autoCycle: true, out var loadErr), loadErr);
                Assert.AreNotEqual(SideliftPhase.Idle, sl.SideliftPhase);
                Assert.AreEqual(c20Ground.Guid.Full, sl.TransferContainerGuid);

                Assert.IsFalse(sl.TryMountContainer(c20Other, 0, out var mountErr));
                StringAssert.Contains(mountErr, "active", StringComparison.OrdinalIgnoreCase);

                sl.Destroy(true, false);
            }
            finally
            {
                if (hadPrev) grids[gridKey] = prevGrid;
                else grids.TryRemove(gridKey, out _);
            }
        }

        [TestMethod]
        public void DualSidelifterLoadRaceAndMidAirJackRejection()
        {
            const int lbX = 16, lbY = 23;
            uint gridKey = ((uint)lbX << 24) | ((uint)lbY << 16);
            var gridsField = typeof(VehicleTerrain).GetField("grids", BindingFlags.Static | BindingFlags.NonPublic);
            var grids = (ConcurrentDictionary<uint, LandblockGrid>)gridsField?.GetValue(null);
            bool hadPrev = grids.TryGetValue(gridKey, out var prevGrid);

            double x = lbX * 192.0 + 60.0, y = lbY * 192.0 + 60.0, z = 40.0;
            var flat40 = new float[81];
            Array.Fill(flat40, 40.0f);
            grids[gridKey] = new LandblockGrid { Heights = flat40 };

            var player = CreateTestPlayer(0x50006401u, x, y, z);
            RegisterOnlinePlayer(player);
            try
            {
                // 1) Dual-sidelifter race: slA starts AutoLoad on ground container c; slB must NOT load or mount c
                var slA = RegisterSidelifter(0x75006401u, x - 3.85, y, z);
                var slB = RegisterSidelifter(0x75006402u, x + 3.85, y, z);
                var c = RegisterContainer(0x75006403u, IsoContainerDeployable.Wcid40ft, x, y, z);

                Assert.IsTrue(slA.TryStartSideliftLoad(c.Guid.Full, 1, autoCycle: true, out var errA), errA);
                Assert.IsFalse(slB.TryStartSideliftLoad(c.Guid.Full, -1, autoCycle: true, out var errB));
                StringAssert.Contains(errB, "claimed", StringComparison.OrdinalIgnoreCase);

                Assert.IsFalse(slB.TryMountContainer(c, 0, out var mountRaceErr));
                StringAssert.Contains(mountRaceErr, "claimed", StringComparison.OrdinalIgnoreCase);

                // 2) Pallet jack must be rejected on container while it is in active sidelift transfer (including Hoisting)
                StepSidelifterSeconds(slA, 4.5);
                Assert.IsTrue(slA.SideliftPhase >= SideliftPhase.Hoisting && slA.SideliftPhase <= SideliftPhase.Lowering);

                var jack = new PalletJackDeployable(new Vector3((float)c.Position.X, (float)c.Position.Y, (float)c.Position.Z), 0f, player);
                DeployableManager.Register(jack);
                Assert.IsTrue(jack.TryGrab(player, out _));

                var onTransferPos = Vehicle.ToPosition(c.Position.X, c.Position.Y, c.Position.Z + c.RoofZ, Quaternion.Identity);
                Assert.IsFalse(jack.ApplyPoseUpdate(player, onTransferPos.Cell, onTransferPos.Pos, 0f, 0f, out var jackPoseErr));
                StringAssert.Contains(jackPoseErr, "Offload", StringComparison.OrdinalIgnoreCase);

                c.SetDoorProgress(1.0f);
                jack.SetWorldPose(c.Position.X, c.Position.Y, c.Position.Z + 0.162, 0.0);
                Assert.IsFalse(jack.TryPickContainerSlot(player, c.Guid.Full, 0, 0, out _));
                jack.CarriedWcid = 4000010;
                jack.CarriedPalletSize = PalletSize.Full;
                Assert.IsFalse(jack.TryLoadContainerSlot(player, c.Guid.Full, 0, 0, out _));

                // 3) TickSidelifter must refuse advancing if MountedOnTrailerGuid was externally claimed during OutriggersDeploying
                c.SetDoorProgress(0.0f);
                var slC = RegisterSidelifter(0x75006404u, x - 3.85, y + 30.0, z);
                var slD = RegisterSidelifter(0x75006405u, x + 3.85, y + 30.0, z);
                var c2 = RegisterContainer(0x75006406u, IsoContainerDeployable.Wcid20ft, x, y + 30.0, z);
                Assert.IsTrue(slC.TryStartSideliftLoad(c2.Guid.Full, 1, autoCycle: true, out _));
                c2.MountedOnTrailerGuid = slD.Guid.Full; // simulate external mount claim
                StepSidelifterSeconds(slC, 2.5);
                Assert.AreEqual(SideliftPhase.OutriggersPlanted, slC.SideliftPhase);
                Assert.AreEqual(0u, slC.TransferContainerGuid);

                slA.Destroy(true, false);
                slB.Destroy(true, false);
                slC.Destroy(true, false);
                slD.Destroy(true, false);
            }
            finally
            {
                UnregisterOnlinePlayer(player.Guid.Full);
                if (hadPrev) grids[gridKey] = prevGrid;
                else grids.TryRemove(gridKey, out _);
            }
        }

        [TestMethod]
        public void OutriggerSideMismatchAndSidelift40ftOverlapRejectionAndMiscGuards()
        {
            const int lbX = 16, lbY = 24;
            uint gridKey = ((uint)lbX << 24) | ((uint)lbY << 16);
            var gridsField = typeof(VehicleTerrain).GetField("grids", BindingFlags.Static | BindingFlags.NonPublic);
            var grids = (ConcurrentDictionary<uint, LandblockGrid>)gridsField?.GetValue(null);
            bool hadPrev = grids.TryGetValue(gridKey, out var prevGrid);

            double x = lbX * 192.0 + 60.0, y = lbY * 192.0 + 60.0, z = 40.0;
            var flat40 = new float[81];
            Array.Fill(flat40, 40.0f);
            grids[gridKey] = new LandblockGrid { Heights = flat40 };

            var player = CreateTestPlayer(0x50006501u, x, y, z);
            var session = CreateSessionWithCapture(player);
            RegisterOnlinePlayer(player);
            try
            {
                var tractor = CreateTestSemi(0x75006501u, x, y, z);
                var fw = TrailerKinematics.ComputeFifthWheelPose(tractor.GroundState, tractor.Profile.FifthWheelOffsetY, tractor.Profile.FifthWheelOffsetZ);
                var sl = RegisterSidelifter(0x75006502u, fw.x, fw.y - TrailerKinematics.Chassis40.KpY, z);
                var c40 = RegisterContainer(0x75006503u, IsoContainerDeployable.Wcid40ft, fw.x, fw.y - TrailerKinematics.Chassis40.KpY, z + 1.32);

                // Moving-rig guard: TryHitchTrailer rejects moving tractor (>0.25 m/s)
                tractor.GroundState.Mode = VehicleMode.Driving;
                tractor.GroundState.Speed = 15.0;
                tractor.State = tractor.GroundState.ToFlightState();
                Assert.IsFalse(VehicleManager.TryHitchTrailer(tractor, sl, player, out var hitchMovingErr));
                StringAssert.Contains(hitchMovingErr, "Stop", StringComparison.OrdinalIgnoreCase);

                tractor.GroundState.Mode = VehicleMode.Parked;
                tractor.GroundState.Speed = 0.0;
                tractor.State = tractor.GroundState.ToFlightState();
                Assert.IsTrue(VehicleManager.TryHitchTrailer(tractor, sl, player, out _));
                Assert.IsTrue(sl.TryMountContainer(c40, 0, out _));

                // Moving-rig guard: TryStowPalletJack / TryDeployPalletJack reject moving tractor
                var jack = new PalletJackDeployable(new Vector3((float)fw.x, (float)(fw.y - TrailerKinematics.Chassis40.KpY), (float)z), 0f, player);
                DeployableManager.Register(jack);
                tractor.GroundState.Mode = VehicleMode.Driving;
                tractor.GroundState.Speed = 12.0;
                tractor.State = tractor.GroundState.ToFlightState();
                Assert.IsFalse(sl.TryStowPalletJack(jack, out _));

                tractor.GroundState.Mode = VehicleMode.Parked;
                tractor.GroundState.Speed = 0.0;
                tractor.State = tractor.GroundState.ToFlightState();
                Assert.IsTrue(sl.TryStowPalletJack(jack, out _));

                tractor.GroundState.Mode = VehicleMode.Driving;
                tractor.GroundState.Speed = 12.0;
                tractor.State = tractor.GroundState.ToFlightState();
                Assert.IsFalse(sl.TryDeployPalletJack(player, out _, out _));

                tractor.GroundState.Mode = VehicleMode.Parked;
                tractor.GroundState.Speed = 0.0;
                tractor.State = tractor.GroundState.ToFlightState();

                // Outrigger side mismatch: deploy on +1, then refuse manual offload on -1 (and refuse unhitch command)
                Assert.IsTrue(sl.TryDeployOutriggers(1, out _, player));
                StepSidelifterSeconds(sl, 2.5);
                Assert.AreEqual(SideliftPhase.OutriggersPlanted, sl.SideliftPhase);
                sl.TwistlockLocked = false;

                Assert.IsFalse(sl.TryStartSideliftOffload(-1, autoCycle: false, out var sideErr, player));
                StringAssert.Contains(sideErr, "Retract outriggers", StringComparison.OrdinalIgnoreCase);

                // @trailer unhitch blocked while SideliftPhase != Idle
                VehicleCommands.HandleTrailer(session, "unhitch");
                Assert.AreEqual(sl.Guid.Full, tractor.HitchedTrailerGuid, "unhitch command must refuse while outriggers are deployed");

                // 40-ft container overlap check: existing 40ft container at dropX, dropY + 4.0m must block offload (even though center dist is 4.0 > 2.8)
                var (tx, ty, _) = sl.GetGlobalPose();
                var blocker40 = RegisterContainer(0x75006504u, IsoContainerDeployable.Wcid40ft, tx + SidelifterKinematics.SidelifterOutreachX, ty + 4.0, z);
                Assert.IsFalse(sl.TryStartSideliftOffload(1, autoCycle: false, out var overlapErr, player));
                StringAssert.Contains(overlapErr, "obstructs", StringComparison.OrdinalIgnoreCase);
                blocker40.Destroy(true, false);

                // Retract cleanly and verify SolarPanelsDeployable.IsStowed + HandleContainerAction return booleans
                Assert.IsTrue(sl.TryRetractOutriggers(out _));
                StepSidelifterSeconds(sl, 2.5);
                Assert.AreEqual(SideliftPhase.Idle, sl.SideliftPhase);

                var solar = new SolarPanelsDeployable(SolarPanelsDeployable.BuildWeenie(), new ObjectGuid(0x75006505u), null, player)
                {
                    Location = Vehicle.ToPosition(x + 10.0, y, z, Quaternion.Identity),
                    IsActive = true,
                };
                solar.SetStowed(true, player);
                solar.Tick(0.1);
                Assert.AreEqual(0f, solar.PowerWatts, "Stowed SolarPanels must generate 0 W");

                var groundBox = RegisterContainer(0x75006506u, IsoContainerDeployable.Wcid20ft, x, y + 20.0, z);
                groundBox.SetDoorProgress(1.0f);
                player.Location = Vehicle.ToPosition(x, y + 20.0, z, Quaternion.Identity);
                Assert.IsFalse(VehicleManager.HandleContainerAction(player, new VehicleContainerAction
                {
                    Container = groundBox.Guid.Full,
                    Action = 3, // Load invalid WCID
                    SlotIndex = 0,
                    CargoWcid = 9999999,
                }));
                Assert.IsFalse(VehicleManager.HandleContainerAction(player, new VehicleContainerAction
                {
                    Container = groundBox.Guid.Full,
                    Action = 5, // Unpack empty slot
                    SlotIndex = 0,
                }));
            }
            finally
            {
                UnregisterOnlinePlayer(player.Guid.Full);
                if (hadPrev) grids[gridKey] = prevGrid;
                else grids.TryRemove(gridKey, out _);
            }
        }

        [TestMethod]
        public void LScapeAndBuildingObjPreserveDericostBit15AndOccupiedLandblockDoesNotUnload()
        {
            // 1) BuildingObj.LandblockID preserves continent bit 15
            var bDereth = (ACE.Server.Physics.Common.BuildingObj)RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Physics.Common.BuildingObj));
            bDereth.CurCell = new ACE.Server.Physics.Common.SortCell { ID = 0xA9B30105u };
            Assert.AreEqual(0xA9B37FFFu, bDereth.LandblockID, "Dereth building must map to 0x7FFF landblock mask");

            var bDericost = (ACE.Server.Physics.Common.BuildingObj)RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Physics.Common.BuildingObj));
            bDericost.CurCell = new ACE.Server.Physics.Common.SortCell { ID = 0xA9B38105u };
            Assert.AreEqual(0xA9B3FFFFu, bDericost.LandblockID, "Dericost building must preserve bit 15 (0xFFFF)");

            // 2) LScape.get_landblock distinguishes Dereth (bit 15 = 0) and Dericost (bit 15 = 1)
            var prevEng = ACE.Server.Physics.PhysicsEngine.Instance;
            var derethLb = (ACE.Server.Physics.Common.Landblock)RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Physics.Common.Landblock));
            var dericostLb = (ACE.Server.Physics.Common.Landblock)RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Physics.Common.Landblock));
            uint derethKey = 0x10207FFFu;
            uint dericostKey = 0x1020FFFFu;
            bool hadD0 = ACE.Server.Physics.Common.LScape.Landblocks.TryGetValue(derethKey, out var prevD0);
            bool hadD1 = ACE.Server.Physics.Common.LScape.Landblocks.TryGetValue(dericostKey, out var prevD1);

            try
            {
                var eng = (ACE.Server.Physics.PhysicsEngine)RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Physics.PhysicsEngine));
                eng.Server = false;
                ACE.Server.Physics.PhysicsEngine.Instance = eng;
                ACE.Server.Physics.Common.LScape.Landblocks[derethKey] = derethLb;
                ACE.Server.Physics.Common.LScape.Landblocks[dericostKey] = dericostLb;

                Assert.AreSame(derethLb, ACE.Server.Physics.Common.LScape.get_landblock(0x10200005u));
                Assert.AreSame(dericostLb, ACE.Server.Physics.Common.LScape.get_landblock(0x10208005u));
            }
            finally
            {
                ACE.Server.Physics.PhysicsEngine.Instance = prevEng;
                if (hadD0) ACE.Server.Physics.Common.LScape.Landblocks[derethKey] = prevD0;
                else ACE.Server.Physics.Common.LScape.Landblocks.TryRemove(derethKey, out _);
                if (hadD1) ACE.Server.Physics.Common.LScape.Landblocks[dericostKey] = prevD1;
                else ACE.Server.Physics.Common.LScape.Landblocks.TryRemove(dericostKey, out _);
            }

            // 3) Entity.Landblock.HasPlayers detects both active players and pendingAdditions players
            var lb = (ACE.Server.Entity.Landblock)RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Entity.Landblock));
            var playersList = new List<Player>();
            var pendingDict = new Dictionary<ObjectGuid, WorldObject>();
            typeof(ACE.Server.Entity.Landblock).GetField("players", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(lb, playersList);
            typeof(ACE.Server.Entity.Landblock).GetField("pendingAdditions", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(lb, pendingDict);

            Assert.IsFalse(lb.HasPlayers);
            var p = CreateTestPlayer(0x50006601u, 100.0, 100.0, 40.0);
            pendingDict[p.Guid] = p;
            Assert.IsTrue(lb.HasPlayers, "Landblock with pending Player addition must report HasPlayers = true");
            pendingDict.Clear();
            playersList.Add(p);
            Assert.IsTrue(lb.HasPlayers, "Landblock with active Player must report HasPlayers = true");
        }

        [TestMethod]
        public void UnmountContainerRejectedDuringSideliftHoisting()
        {
            const int lbX = 16, lbY = 25;
            uint gridKey = ((uint)lbX << 24) | ((uint)lbY << 16);
            var gridsField = typeof(VehicleTerrain).GetField("grids", BindingFlags.Static | BindingFlags.NonPublic);
            var grids = (ConcurrentDictionary<uint, LandblockGrid>)gridsField?.GetValue(null);
            bool hadPrev = grids.TryGetValue(gridKey, out var prevGrid);

            double x = lbX * 192.0 + 60.0, y = lbY * 192.0 + 60.0, z = 40.0;
            var flat40 = new float[81];
            Array.Fill(flat40, 40.0f);
            grids[gridKey] = new LandblockGrid { Heights = flat40 };

            var player = CreateTestPlayer(0x50006701u, x, y, z);
            RegisterOnlinePlayer(player);
            try
            {
                var sl = RegisterSidelifter(0x75006701u, x, y, z);
                var c40 = RegisterContainer(0x75006702u, IsoContainerDeployable.Wcid40ft, x, y, z + 1.32);
                Assert.IsTrue(sl.TryMountContainer(c40, 0, out _));

                Assert.IsTrue(sl.TryStartSideliftOffload(1, autoCycle: true, out var offErr, player), offErr);
                StepSidelifterSeconds(sl, 4.5);
                Assert.AreEqual(SideliftPhase.Hoisting, sl.SideliftPhase);

                Assert.IsFalse(sl.UnmountContainer(out var unmountErr, snapToGround: true));
                StringAssert.Contains(unmountErr, "active", StringComparison.OrdinalIgnoreCase);

                Assert.IsFalse(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
                {
                    TrailerGuid = sl.Guid.Full,
                    Action = (byte)TrailerActionKind.UnmountContainer,
                }, out var actErr));
                StringAssert.Contains(actErr, "active", StringComparison.OrdinalIgnoreCase);

                Assert.AreEqual(c40.Guid.Full, sl.MountedContainerGuid);
                Assert.AreEqual(sl.Guid.Full, c40.MountedOnTrailerGuid);

                sl.Destroy(true, false);
            }
            finally
            {
                UnregisterOnlinePlayer(player.Guid.Full);
                if (hadPrev) grids[gridKey] = prevGrid;
                else grids.TryRemove(gridKey, out _);
            }
        }

        [TestMethod]
        public void UnhitchTrailerActionRejectedWhileMovingAndDuringOutriggersDeploying()
        {
            const int lbX = 16, lbY = 26;
            uint gridKey = ((uint)lbX << 24) | ((uint)lbY << 16);
            var gridsField = typeof(VehicleTerrain).GetField("grids", BindingFlags.Static | BindingFlags.NonPublic);
            var grids = (ConcurrentDictionary<uint, LandblockGrid>)gridsField?.GetValue(null);
            bool hadPrev = grids.TryGetValue(gridKey, out var prevGrid);

            double x = lbX * 192.0 + 60.0, y = lbY * 192.0 + 60.0, z = 40.0;
            var flat40 = new float[81];
            Array.Fill(flat40, 40.0f);
            grids[gridKey] = new LandblockGrid { Heights = flat40 };

            var player = CreateTestPlayer(0x50006801u, x, y, z);
            RegisterOnlinePlayer(player);
            try
            {
                var tractor = CreateTestSemi(0x75006801u, x, y, z);
                var fw = TrailerKinematics.ComputeFifthWheelPose(tractor.GroundState, tractor.Profile.FifthWheelOffsetY, tractor.Profile.FifthWheelOffsetZ);
                var sl = RegisterSidelifter(0x75006802u, fw.x, fw.y - TrailerKinematics.Chassis40.KpY, z);
                var c40 = RegisterContainer(0x75006803u, IsoContainerDeployable.Wcid40ft, fw.x, fw.y - TrailerKinematics.Chassis40.KpY, z + 1.32);

                Assert.IsTrue(VehicleManager.TryHitchTrailer(tractor, sl, player, out _));
                Assert.IsTrue(sl.TryMountContainer(c40, 0, out _));

                // [N3] Moving at 15 m/s must reject TrailerActionKind.Unhitch
                tractor.GroundState.Mode = VehicleMode.Driving;
                tractor.GroundState.Speed = 15.0;
                tractor.State = tractor.GroundState.ToFlightState();
                Assert.IsFalse(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
                {
                    VehicleGuid = tractor.Guid.Full,
                    TrailerGuid = sl.Guid.Full,
                    Action = (byte)TrailerActionKind.Unhitch,
                }, out var moveErr));
                StringAssert.Contains(moveErr, "Stop", StringComparison.OrdinalIgnoreCase);
                Assert.AreEqual(sl.Guid.Full, tractor.HitchedTrailerGuid);

                // Restore parked state
                tractor.GroundState.Mode = VehicleMode.Parked;
                tractor.GroundState.Speed = 0.0;
                tractor.State = tractor.GroundState.ToFlightState();

                // [N3b] OutriggersDeploying must reject TrailerActionKind.Unhitch
                Assert.IsTrue(sl.TryStartSideliftOffload(1, autoCycle: true, out var offErr, player), offErr);
                Assert.AreEqual(SideliftPhase.OutriggersDeploying, sl.SideliftPhase);
                Assert.IsFalse(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
                {
                    VehicleGuid = tractor.Guid.Full,
                    TrailerGuid = sl.Guid.Full,
                    Action = (byte)TrailerActionKind.Unhitch,
                }, out var phaseErr));
                StringAssert.Contains(phaseErr, "sidelifter", StringComparison.OrdinalIgnoreCase);
                Assert.AreEqual(sl.Guid.Full, tractor.HitchedTrailerGuid);

                // Cancel and retract to Idle -> Unhitch succeeds
                Assert.IsTrue(sl.CancelSidelift(out var cancelErr), cancelErr);
                StepSidelifterSeconds(sl, 2.5);
                Assert.AreEqual(SideliftPhase.Idle, sl.SideliftPhase);

                Assert.IsTrue(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
                {
                    VehicleGuid = tractor.Guid.Full,
                    TrailerGuid = sl.Guid.Full,
                    Action = (byte)TrailerActionKind.Unhitch,
                }, out var okErr), okErr);
                Assert.AreEqual(0u, tractor.HitchedTrailerGuid);
            }
            finally
            {
                UnregisterOnlinePlayer(player.Guid.Full);
                if (hadPrev) grids[gridKey] = prevGrid;
                else grids.TryRemove(gridKey, out _);
            }
        }

        [TestMethod]
        public void Sidelifter_OnTransferContainerDestroyedDuringAutoCycle_RetractsToIdle()
        {
            const int lbX = 16, lbY = 26;
            uint gridKey = ((uint)lbX << 24) | ((uint)lbY << 16);
            var gridsField = typeof(VehicleTerrain).GetField("grids", BindingFlags.Static | BindingFlags.NonPublic);
            var grids = (ConcurrentDictionary<uint, LandblockGrid>)gridsField?.GetValue(null);
            bool hadPrev = grids.TryGetValue(gridKey, out var prevGrid);

            double x = lbX * 192.0 + 60.0, y = lbY * 192.0 + 60.0, z = 40.0;
            var flat40 = new float[81];
            Array.Fill(flat40, 40.0f);
            grids[gridKey] = new LandblockGrid { Heights = flat40 };

            var player = CreateTestPlayer(0x50006901u, x, y, z);
            RegisterOnlinePlayer(player);
            try
            {
                var tractor = CreateTestSemi(0x75006901u, x, y, z);
                var fw = TrailerKinematics.ComputeFifthWheelPose(tractor.GroundState, tractor.Profile.FifthWheelOffsetY, tractor.Profile.FifthWheelOffsetZ);
                var sl = RegisterSidelifter(0x75006902u, fw.x, fw.y - TrailerKinematics.Chassis40.KpY, z);
                Assert.IsTrue(VehicleManager.TryHitchTrailer(tractor, sl, player, out _));

                var (sx, sy, sz) = sl.GetGlobalPose();
                var c40 = RegisterContainer(0x75006903u, IsoContainerDeployable.Wcid40ft, sx + 3.85, sy, sz);
                Assert.IsTrue(sl.TryStartSideliftLoad(c40.Guid.Full, 1, autoCycle: true, out var startErr, player), startErr);
                Assert.AreEqual(SideliftPhase.OutriggersDeploying, sl.SideliftPhase);
                Assert.IsTrue(sl.AutoCycleActive);

                // Advance through OutriggersDeploying + CranesPositioning + CranesLatched + Hoisting into Swinging
                StepSidelifterSeconds(sl, 7.5);
                Assert.AreEqual(SideliftPhase.Swinging, sl.SideliftPhase);
                Assert.IsTrue(sl.AutoCycleActive);

                // Destroy container mid-lift -> must stow cranes AND retract outriggers cleanly to Idle
                c40.Destroy(true, false);
                Assert.AreEqual(SideliftPhase.CranesStowing, sl.SideliftPhase);

                StepSidelifterSeconds(sl, 15.0);
                Assert.AreEqual(SideliftPhase.Idle, sl.SideliftPhase, "AutoCycle sidelifter must retract outriggers to Idle after container destruction");
                Assert.IsFalse(sl.AutoCycleActive);
                Assert.AreEqual(0.0f, sl.OutriggerProgress, 1e-4f);
            }
            finally
            {
                UnregisterOnlinePlayer(player.Guid.Full);
                if (hadPrev) grids[gridKey] = prevGrid;
                else grids.TryRemove(gridKey, out _);
            }
        }
    }
}
