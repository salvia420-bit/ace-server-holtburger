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
    public class M1QcRegressionTests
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
            PropertyManager.ModifyBool("vehicle_fall_motion", false);
            PropertyManager.ModifyBool("vehicle_preload", false);
            PropertyManager.ModifyBool("vehicle_preload_offthread", false);
            PropertyManager.ModifyBool("vehicle_defer_dungeons", false);
            PropertyManager.ModifyBool("vehicle_shared_cellstructs", false);
            PropertyManager.ModifyBool("vehicle_landblock_budget", false);
            PropertyManager.ModifyBool("vehicle_short_retention", false);
            PropertyManager.ModifyBool("vehicle_gun_players", false);
            PropertyManager.ModifyBool("vehicle_retail_chat", false);
            PropertyManager.ModifyDouble("vehicle_high_band_agl", 0.0);
            PropertyManager.ModifyDouble("vehicle_derelict_high_agl", 0.0);
            PropertyManager.ModifyDouble("vehicle_observer_sight_radius", 0.0);
            PropertyManager.ModifyDouble("vehicle_sight_radius", 112.5);
            PropertyManager.ModifyDouble("vehicle_speed_cap", 69.0);
            PropertyManager.ModifyDouble("vehicle_ceiling_agl", 0.0);
            PropertyManager.ModifyDouble("vehicle_climb_max", 0.0);
        }

        [TestInitialize]
        public void Init()
        {
            VehicleManager.EnabledOverride = true;
            VehicleManager.AuxLandblockChangedObserverForTesting = null;
            VehicleColliderCache.BridgeSupportOverride = null;
            DeployableManager.Clear();
            AirDefenseManager.ClearStations();
            RadarIff.ResetPolicies();
            DeployableManager.EnterWorldOverrideForTesting = _ => true;
            _registeredVehicles.Clear();
        }

        [TestCleanup]
        public void Cleanup()
        {
            foreach (var guid in _registeredVehicles)
            {
                var v = VehicleManager.Get(guid);
                if (v != null)
                {
                    for (int i = 0; i < v.SeatOccupants.Length; i++)
                    {
                        if (v.SeatOccupants[i] != 0)
                        {
                            var p = PlayerManager.GetOnlinePlayer(v.SeatOccupants[i]);
                            if (p != null) VehicleManager.ClearSeatedForTesting(p);
                            v.SeatOccupants[i] = 0;
                        }
                    }
                }
                VehicleManager.UnregisterForTesting(guid);
            }
            _registeredVehicles.Clear();
            DeployableManager.Clear();
            AirDefenseManager.ClearStations();
            RadarIff.ResetPolicies();
            VehicleManager.AuxLandblockChangedObserverForTesting = null;
            VehicleColliderCache.BridgeSupportOverride = null;
            VehicleManager.EnabledOverride = null;
        }

        static Player CreateTestPlayer(uint guid, double x, double y, double z, uint monarchId = 0)
        {
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
            typeof(WorldObject).GetField("<Guid>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new ObjectGuid(guid));
            var biota = new Biota
            {
                Id = guid,
                PropertiesPosition = new Dictionary<PositionType, PropertiesPosition>(),
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = $"QcPlayer{guid:X}" },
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
            if (monarchId != 0)
                player.MonarchId = monarchId;
            player.Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity);
            return player;
        }

        static Session CreateSessionWithCapture(Player player, uint caps = VehicleWire.CapObserve | VehicleWire.CapPilot, AccessLevel accessLevel = AccessLevel.Player)
        {
            var session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
            typeof(Session).GetField("<Player>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(session, player);
            typeof(Session).GetProperty("AccessLevel", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(session, accessLevel);
            session.VehicleCapabilities = caps;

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
            var p = VehicleProfile.Semi379(0);
            var w = Vehicle.BuildWeenie(p);
            var v = new Vehicle(w, new ObjectGuid(guid), p);
            v.GroundState = new GroundState { X = x, Y = y, Z = z, Heading = heading, Mode = VehicleMode.Parked, GroundFlags = 1 };
            v.State = v.GroundState.ToFlightState();
            v.Location = v.VehiclePosition();
            v.EmptySinceUtc = DateTime.UtcNow;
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

        // =====================================================================
        // R1: Dericost Continent Support (0x8000+ / +68928m)
        // =====================================================================

        [TestMethod]
        public void R1_Dericost_PalletJack_ApplyPoseUpdate_AllowsValidStepsAndEnforcesSpeedLimit()
        {
            double gx = 10000.0;
            double gy = Vehicle.DericostYOffset + 1000.0; // 69928.0
            double gz = 40.0;
            VehicleColliderCache.BridgeSupportOverride = (_, _, _) => new BridgeSupport { Found = true, DeckZ = gz, Nz = 1.0 };

            var player = CreateTestPlayer(0x50010001u, gx, gy - 0.62, gz);
            var jack = new PalletJackDeployable(new Vector3((float)gx, (float)gy, (float)gz), 0f, player);
            DeployableManager.Register(jack);

            Assert.IsTrue(jack.TryGrab(player, out var gErr), gErr);
            var t0 = DateTime.UtcNow;

            var stepPos = Vehicle.ToPosition(gx, gy + 0.15, gz, Quaternion.Identity);
            Assert.AreNotEqual(0u, stepPos.Cell & 0x8000u, "Dericost cell must set bit 15 (0x8000)");
            Assert.IsTrue(jack.ApplyPoseUpdate(player, stepPos.Cell, stepPos.Pos, 0f, 0f, out var stepErr, t0.AddMilliseconds(100)), stepErr);
            Assert.IsTrue(jack.GlobalPosition.Y >= 69928.0f, $"Dericost Y must not be clamped to Dereth (got {jack.GlobalPosition.Y})");
            Assert.AreEqual(gy + 0.15, jack.GlobalPosition.Y, 0.05);

            var jumpPos = Vehicle.ToPosition(gx, gy + 10.15, gz, Quaternion.Identity);
            Assert.IsFalse(jack.ApplyPoseUpdate(player, jumpPos.Cell, jumpPos.Pos, 0f, 0f, out var jumpErr, t0.AddMilliseconds(200)));
            StringAssert.Contains(jumpErr, "3.2");
        }

        [TestMethod]
        public void R1_Dericost_ProbeExitPosition_SanitizeLoginLocation_And_Bailout_PreserveContinent()
        {
            double gx = 10000.0;
            double gy = Vehicle.DericostYOffset + 2000.0; // 70928.0
            double gz = 40.0;
            VehicleColliderCache.BridgeSupportOverride = (_, _, _) => new BridgeSupport { Found = true, DeckZ = gz, Nz = 1.0 };

            var v = CreateTestSemi(0x75010002u, gx, gy, gz);
            var exitPos = VehicleManager.ProbeExitPosition(v, 0);
            var (_, exitY, _) = Vehicle.ToGlobal(exitPos);
            Assert.AreEqual((byte)1, exitPos.LandblockId.Continent, "ProbeExitPosition must preserve Continent=1 on Dericost");
            Assert.AreEqual(gy, exitY, 5.0, "ProbeExitPosition Y must stay near Dericost coordinate");

            // Airborne login sanitization on Dericost (use VehicleTerrain grid injected with 0x8000 bit)
            var gridsField = typeof(VehicleTerrain).GetField("grids", BindingFlags.Static | BindingFlags.NonPublic);
            var grids = (ConcurrentDictionary<uint, LandblockGrid>)gridsField?.GetValue(null);
            Assert.IsNotNull(grids);
            var lbX = (int)Math.Floor(gx / 192.0);
            var lbY = (int)Math.Floor((gy - Vehicle.DericostYOffset) / 192.0);
            uint dericostGridKey = ((uint)lbX << 24) | ((uint)lbY << 16) | 0x8000u;
            bool hadPrev = grids.TryGetValue(dericostGridKey, out var prevGrid);
            try
            {
                var flat40 = new float[81];
                Array.Fill(flat40, 40.0f);
                grids[dericostGridKey] = new LandblockGrid { Heights = flat40 };

                Assert.AreEqual(40.0f, VehicleTerrain.HeightAt((float)gx, (float)gy), 1e-3f, "VehicleTerrain.HeightAt must resolve Dericost grid");
                Assert.IsTrue(float.IsNaN(VehicleTerrain.HeightAt((float)gx, 55000.0f)), "Ocean corridor [49152, 68928) must remain NaN");

                var player = CreateTestPlayer(0x50010003u, gx, gy, 500.0);
                VehicleManager.MarkAirborne(player, true);
                VehicleManager.SanitizeLoginLocation(player);
                var (_, loginY, loginZ) = Vehicle.ToGlobal(player.Location);
                Assert.AreEqual((byte)1, player.Location.LandblockId.Continent, "SanitizeLoginLocation must preserve Dericost continent");
                Assert.IsTrue(loginY >= Vehicle.DericostYOffset, $"Sanitized Y must remain on Dericost (got {loginY})");
                Assert.AreEqual(40.05, loginZ, 0.1);

                // VehicleBailout.Bail + StepFall
                var plane = VehicleProfile.HellcatDemo();
                var pv = new Vehicle(Vehicle.BuildWeenie(plane), new ObjectGuid(0x75010004u), plane);
                pv.State = new FlightState { X = gx, Y = gy, Z = 500.0, Heading = 0.0, Speed = 30.0, Mode = VehicleMode.Flight };
                pv.Location = pv.VehiclePosition();
                VehicleManager.RegisterForTesting(pv);
                _registeredVehicles.Add(pv.Guid.Full);
                RegisterOnlinePlayer(player);
                try
                {
                    VehicleManager.SetSeatedForTesting(player, pv, 0);
                    VehicleBailout.Bail(pv, player);
                    Assert.IsTrue(VehicleBailout.IsFalling(player));
                    double bx = gx, by = gy, bz = 500.0, vx = 0.0, vy = 10.0, vz = 0.0;
                    VehicleBailout.StepFall(ref bx, ref by, ref bz, ref vx, ref vy, ref vz, 0.0, false, 0.1);
                    Assert.IsTrue(by >= Vehicle.DericostYOffset, $"StepFall must preserve Dericost Y (got {by})");
                }
                finally
                {
                    VehicleBailout.Cancel(player);
                    UnregisterOnlinePlayer(player.Guid.Full);
                }
            }
            finally
            {
                if (hadPrev) grids[dericostGridKey] = prevGrid;
                else grids.TryRemove(dericostGridKey, out _);
            }
        }

        // =====================================================================
        // R2 (BUG-1): SendEventTo Aux & Reason Codes
        // =====================================================================

        [TestMethod]
        public void R2_SideliftRefusedPopulatesExactAuxReasonCodes()
        {
            const int lbX = 18, lbY = 22;
            uint gridKey = ((uint)lbX << 24) | ((uint)lbY << 16);
            var gridsField = typeof(VehicleTerrain).GetField("grids", BindingFlags.Static | BindingFlags.NonPublic);
            var grids = (ConcurrentDictionary<uint, LandblockGrid>)gridsField?.GetValue(null);
            bool hadPrev = grids.TryGetValue(gridKey, out var prevGrid);

            double x = lbX * 192.0 + 60.0, y = lbY * 192.0 + 60.0, z = 40.0;
            var flat40 = new float[81];
            Array.Fill(flat40, 40.0f);
            grids[gridKey] = new LandblockGrid { Heights = flat40 };

            var player = CreateTestPlayer(0x50010101u, x, y, z);
            var session = CreateSessionWithCapture(player);
            RegisterOnlinePlayer(player);

            try
            {
                var tractor = CreateTestSemi(0x75010101u, x, y, z);
                var fw = TrailerKinematics.ComputeFifthWheelPose(tractor.GroundState, tractor.Profile.FifthWheelOffsetY, tractor.Profile.FifthWheelOffsetZ);
                var sl = RegisterSidelifter(0x75010102u, fw.x, fw.y - TrailerKinematics.Chassis40.KpY, z);
                var box = RegisterContainer(0x75010103u, IsoContainerDeployable.Wcid40ftHC, fw.x, fw.y - TrailerKinematics.Chassis40.KpY, z + 1.32);

                Assert.IsTrue(VehicleManager.TryHitchTrailer(tractor, sl, player, out _));
                Assert.IsTrue(sl.TryMountContainer(box, 0, out _));

                uint ExpectRefusalAux(VehicleTrailerAction act)
                {
                    DrainVehicleMessages(session);
                    VehicleManager.HandleTrailerAction(session, act);
                    var ev = DrainVehicleMessages(session).OfType<VehicleEventMsg>().LastOrDefault(e => e.Kind == (uint)VehicleEventKind.SideliftRefused);
                    Assert.IsNotNull(ev, $"Expected SideliftRefused for action {act.Action}");
                    return ev.Aux;
                }

                // 0: Generic (missing trailer — player out of 15 m FindNearbyGlobal fallback range)
                player.Location = Vehicle.ToPosition(x + 50.0, y, z, Quaternion.Identity);
                Assert.AreEqual((uint)SideliftRefusalReason.Generic, ExpectRefusalAux(new VehicleTrailerAction
                {
                    TrailerGuid = 0x7FFFFFFFu,
                    Action = (byte)TrailerActionKind.DeployOutriggers,
                }));
                player.Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity);

                // 5: OutriggersNotPlanted
                Assert.AreEqual((uint)SideliftRefusalReason.OutriggersNotPlanted, ExpectRefusalAux(new VehicleTrailerAction
                {
                    TrailerGuid = sl.Guid.Full,
                    Action = (byte)TrailerActionKind.SideliftOffload,
                }));

                // 4: TractorNotParked
                tractor.GroundState.Mode = VehicleMode.Driving;
                tractor.GroundState.Speed = 5.0;
                tractor.State = tractor.GroundState.ToFlightState();
                Assert.AreEqual((uint)SideliftRefusalReason.TractorNotParked, ExpectRefusalAux(new VehicleTrailerAction
                {
                    TrailerGuid = sl.Guid.Full,
                    Action = (byte)TrailerActionKind.DeployOutriggers,
                }));
                tractor.GroundState.Mode = VehicleMode.Parked;
                tractor.GroundState.Speed = 0.0;
                tractor.State = tractor.GroundState.ToFlightState();

                // 3: SlopeExceeded
                var steep = new float[81];
                for (int ix = 0; ix < 9; ix++)
                    for (int iy = 0; iy < 9; iy++)
                        steep[ix * 9 + iy] = 40.0f + ix * 3.5f;
                grids[gridKey] = new LandblockGrid { Heights = steep };
                Assert.AreEqual((uint)SideliftRefusalReason.SlopeExceeded, ExpectRefusalAux(new VehicleTrailerAction
                {
                    TrailerGuid = sl.Guid.Full,
                    Action = (byte)TrailerActionKind.DeployOutriggers,
                }));
                grids[gridKey] = new LandblockGrid { Heights = flat40 };

                // Deploy outriggers cleanly
                Assert.IsTrue(sl.TryDeployOutriggers(1, out _, player));
                sl.TickSidelifter(2.5);
                Assert.AreEqual(SideliftPhase.OutriggersPlanted, sl.SideliftPhase);

                // 2: TwistlocksLocked
                Assert.AreEqual((uint)SideliftRefusalReason.TwistlocksLocked, ExpectRefusalAux(new VehicleTrailerAction
                {
                    TrailerGuid = sl.Guid.Full,
                    Action = (byte)TrailerActionKind.SideliftOffload,
                    Flags = 0,
                }));

                // 1: DoorsOpen
                sl.TwistlockLocked = false;
                box.SetDoorProgress(0.5f);
                Assert.AreEqual((uint)SideliftRefusalReason.DoorsOpen, ExpectRefusalAux(new VehicleTrailerAction
                {
                    TrailerGuid = sl.Guid.Full,
                    Action = (byte)TrailerActionKind.SideliftOffload,
                    Flags = 0,
                }));
                box.SetDoorProgress(0.0f);

                // 6: ZoneObstructed
                var dropX = sl.GetGlobalPose().x + SidelifterKinematics.SidelifterOutreachX;
                var dropY = sl.GetGlobalPose().y;
                var blocker = RegisterContainer(0x75010104u, IsoContainerDeployable.Wcid40ft, dropX, dropY, z);
                Assert.AreEqual((uint)SideliftRefusalReason.ZoneObstructed, ExpectRefusalAux(new VehicleTrailerAction
                {
                    TrailerGuid = sl.Guid.Full,
                    Action = (byte)TrailerActionKind.SideliftOffload,
                    Flags = 0,
                }));
                blocker.Destroy(false, false);

                // 7: SequenceInProgress (switching side while outriggers planted + StepVehicle drive-lock)
                Assert.AreEqual((uint)SideliftRefusalReason.SequenceInProgress, ExpectRefusalAux(new VehicleTrailerAction
                {
                    TrailerGuid = sl.Guid.Full,
                    Action = (byte)TrailerActionKind.DeployOutriggers,
                    Flags = 0x01,
                }));

                VehicleManager.SetSeatedForTesting(player, tractor, 0);
                DrainVehicleMessages(session);
                tractor.Input.Add(new VehicleInput
                {
                    Vehicle = tractor.Guid.Full,
                    Frames =
                    {
                        new VehicleInputFrame { Seq = 1, Throttle = 255, Buttons = 0 },
                        new VehicleInputFrame { Seq = 2, Throttle = 255, Buttons = 0 },
                    }
                }, DateTime.UtcNow);
                VehicleManager.StepVehicleForTesting(tractor, player);
                var driveLockEv = DrainVehicleMessages(session).OfType<VehicleEventMsg>().LastOrDefault(e => e.Kind == (uint)VehicleEventKind.SideliftRefused);
                Assert.IsNotNull(driveLockEv);
                Assert.AreEqual((uint)SideliftRefusalReason.SequenceInProgress, driveLockEv.Aux);
                VehicleManager.ClearSeatedForTesting(player);
            }
            finally
            {
                UnregisterOnlinePlayer(player.Guid.Full);
                if (hadPrev) grids[gridKey] = prevGrid;
                else grids.TryRemove(gridKey, out _);
            }
        }

        [TestMethod]
        public void R2_PalletJackEventPopulatesExactAuxForSuccessAndFailures()
        {
            double cx = 3600.0, cy = 4600.0, cz = 40.0;
            VehicleColliderCache.BridgeSupportOverride = (_, _, _) => new BridgeSupport { Found = true, DeckZ = cz, Nz = 1.0 };

            var p1 = CreateTestPlayer(0x50010201u, cx, cy - 10.0, cz);
            var s1 = CreateSessionWithCapture(p1);
            var p2 = CreateTestPlayer(0x50010202u, cx, cy - 10.0, cz);
            var s2 = CreateSessionWithCapture(p2);
            RegisterOnlinePlayer(p1);
            RegisterOnlinePlayer(p2);

            try
            {
                var jack = new PalletJackDeployable(new Vector3((float)cx, (float)(cy - 10.0), (float)cz), 0f, p1);
                DeployableManager.Register(jack);

                VehicleEventMsg RunPj(Session sess, VehiclePalletJackAction act)
                {
                    DrainVehicleMessages(sess);
                    VehicleManager.HandlePalletJackAction(sess, act);
                    var ev = DrainVehicleMessages(sess).OfType<VehicleEventMsg>().LastOrDefault();
                    Assert.IsNotNull(ev, $"Expected event for PalletJack action {act.Action}");
                    Assert.AreEqual((uint)VehicleEventKind.PalletJackEvent, ev.Kind, "Failures and successes must emit PalletJackEvent (25)");
                    return ev;
                }

                // Grab -> Aux 1
                Assert.AreEqual((uint)PalletJackEventReason.Grabbed, RunPj(s1, new VehiclePalletJackAction
                {
                    PalletJackGuid = jack.Guid.Full,
                    Action = (byte)PalletJackActionKind.Grab,
                }).Aux);

                // Another player tries Grab -> Aux 7 (OperatedByOther)
                Assert.AreEqual((uint)PalletJackEventReason.OperatedByOther, RunPj(s2, new VehiclePalletJackAction
                {
                    PalletJackGuid = jack.Guid.Full,
                    Action = (byte)PalletJackActionKind.Grab,
                }).Aux);

                // RaiseForks -> Aux 0 (Completed)
                Assert.AreEqual((uint)PalletJackEventReason.Completed, RunPj(s1, new VehiclePalletJackAction
                {
                    PalletJackGuid = jack.Guid.Full,
                    Action = (byte)PalletJackActionKind.RaiseForks,
                }).Aux);

                // PickGroundDeployable with raised forks -> Aux 6 (OutOfRangeOrForks)
                var turret = new MissileTurretDeployable(MissileTurretDeployable.BuildWeenie(), new ObjectGuid(0x75010203u), null, p1)
                {
                    Location = Vehicle.ToPosition(cx, cy - 10.0, cz, Quaternion.Identity),
                };
                DeployableManager.Register(turret);
                Assert.AreEqual((uint)PalletJackEventReason.OutOfRangeOrForks, RunPj(s1, new VehiclePalletJackAction
                {
                    PalletJackGuid = jack.Guid.Full,
                    TargetGuid = turret.Guid.Full,
                    Action = (byte)PalletJackActionKind.PickGroundDeployable,
                }).Aux);

                // Lower forks then try pickup unstowed deployable -> Aux 3 (StowDeployableFirst)
                Assert.AreEqual((uint)PalletJackEventReason.Completed, RunPj(s1, new VehiclePalletJackAction
                {
                    PalletJackGuid = jack.Guid.Full,
                    Action = (byte)PalletJackActionKind.LowerForks,
                }).Aux);
                Assert.AreEqual((uint)PalletJackEventReason.StowDeployableFirst, RunPj(s1, new VehiclePalletJackAction
                {
                    PalletJackGuid = jack.Guid.Full,
                    TargetGuid = turret.Guid.Full,
                    Action = (byte)PalletJackActionKind.PickGroundDeployable,
                }).Aux);

                // Container doors closed -> Aux 5 (ContainerDoorsClosed)
                var box = RegisterContainer(0x75010204u, IsoContainerDeployable.Wcid20ft, cx, cy, cz);
                box.TryLoadWcid(0, PowerGeneratorDeployable.PowerGeneratorWeenieClassId, ignoreDoorState: true);
                box.TryLoadWcid(2, PowerGeneratorDeployable.PowerGeneratorWeenieClassId, ignoreDoorState: true);
                jack.SetWorldPose(cx + box.Slots[2].X, cy + box.Slots[2].Y, cz + box.FloorZ, 0.0);
                p1.Location = Vehicle.ToPosition(cx + box.Slots[2].X, cy + box.Slots[2].Y - 0.62, cz + box.FloorZ, Quaternion.Identity);

                Assert.AreEqual((uint)PalletJackEventReason.ContainerDoorsClosed, RunPj(s1, new VehiclePalletJackAction
                {
                    PalletJackGuid = jack.Guid.Full,
                    TargetGuid = box.Guid.Full,
                    SlotIndex = 2,
                    Action = (byte)PalletJackActionKind.PickContainerSlot,
                }).Aux);

                // Open doors, pick deep slot 0 blocked by slot 2 in left lane -> Aux 4 (LifoBlocked)
                box.SetDoorProgress(1.0f);
                jack.SetWorldPose(cx + box.Slots[0].X, cy + box.Slots[0].Y, cz + box.FloorZ, 0.0);
                Assert.AreEqual((uint)PalletJackEventReason.LifoBlocked, RunPj(s1, new VehiclePalletJackAction
                {
                    PalletJackGuid = jack.Guid.Full,
                    TargetGuid = box.Guid.Full,
                    SlotIndex = 0,
                    Action = (byte)PalletJackActionKind.PickContainerSlot,
                }).Aux);

                // Release -> Aux 2
                Assert.AreEqual((uint)PalletJackEventReason.Released, RunPj(s1, new VehiclePalletJackAction
                {
                    PalletJackGuid = jack.Guid.Full,
                    Action = (byte)PalletJackActionKind.Release,
                }).Aux);
            }
            finally
            {
                UnregisterOnlinePlayer(p1.Guid.Full);
                UnregisterOnlinePlayer(p2.Guid.Full);
            }
        }

        // =====================================================================
        // R3 (BUG-2): IsoContainerDeployable.ComputeUnpackSpawnLocation Heading
        // =====================================================================

        [TestMethod]
        public void R3_IsoContainer_TryUnpackSlot_SpawnsBehindRearRampAcrossAllHeadings()
        {
            double cx = 3500.0, cy = 4500.0, cz = 40.0;
            float[] headings = { 0f, (float)(Math.PI / 2.0), (float)Math.PI, (float)(3.0 * Math.PI / 2.0) };
            uint[] wcids = { IsoContainerDeployable.Wcid20ft, IsoContainerDeployable.Wcid40ft };

            foreach (var wcid in wcids)
            {
                foreach (var h in headings)
                {
                    var box = RegisterContainer(0x75010300u + wcid, wcid, cx, cy, cz, h);
                    box.SetDoorProgress(1.0f);
                    Assert.IsTrue(box.TryLoadWcid(0, FluxPodDeployable.FluxPodWeenieClassId));

                    Assert.IsTrue(box.TryUnpackSlot(0, out WorldObject spawned), $"TryUnpackSlot failed for wcid={wcid} h={h}");
                    Assert.IsNotNull(spawned);
                    var (sx, sy, _) = Vehicle.ToGlobal(spawned.Location);
                    double localDist = box.ExternalDimensions.Y * 0.5 + IsoContainerDeployable.RampLength + 1.5;
                    double expectedX = cx - localDist * Math.Sin(h);
                    double expectedY = cy - localDist * Math.Cos(h);
                    Assert.AreEqual(expectedX, sx, 0.05, $"Spawn X mismatch for wcid={wcid} h={h}");
                    Assert.AreEqual(expectedY, sy, 0.05, $"Spawn Y mismatch for wcid={wcid} h={h}");
                    Assert.AreEqual(GroundModel.WrapHeading(h), VehicleManager.HeadingOf(spawned.Location.Rotation), 1e-2);
                    spawned.Destroy(false, false);
                    box.Destroy(false, false);
                }
            }
        }

        // =====================================================================
        // R4 (BUG-4): DeployableBase.SetStowed(false) GlobalPosition
        // =====================================================================

        [TestMethod]
        public void R4_SetStowed_False_UsesGlobalPosition_DerethAndDericost()
        {
            var coords = new[]
            {
                ("Dereth", 3132.0, 3132.0, 40.0),
                ("Dericost", 3132.0, Vehicle.DericostYOffset + 3132.0, 40.0),
            };

            foreach (var (label, x, y, z) in coords)
            {
                DeployableManager.Clear();
                var flux = new FluxPodDeployable(FluxPodDeployable.BuildWeenie(), new ObjectGuid(0x75010401u))
                {
                    Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity),
                };
                flux.Grid.Center = flux.GlobalPosition;
                DeployableManager.RegisterGrid(flux.Grid);
                DeployableManager.Register(flux);

                var gen = new PowerGeneratorDeployable(PowerGeneratorDeployable.BuildWeenie(), new ObjectGuid(0x75010403u))
                {
                    Location = Vehicle.ToPosition(x + 2.0, y, z, Quaternion.Identity),
                    FuelSecondsRemaining = 120.0,
                };
                flux.Grid.Register(gen);
                DeployableManager.Register(gen);

                var turret = new MissileTurretDeployable(MissileTurretDeployable.BuildWeenie(), new ObjectGuid(0x75010402u))
                {
                    Location = Vehicle.ToPosition(x + 5.0, y, z, Quaternion.Identity),
                };
                flux.Grid.Register(turret);
                DeployableManager.Register(turret);
                flux.Grid.Tick(0.1f);
                Assert.IsTrue((turret.OnlineFlags & DeployableOnlineFlags.Powered) != 0);

                // Stowing FluxPod immediately unregisters turret AND clears Powered | InFluxRange
                Assert.IsTrue(flux.SetStowed(true));
                Assert.IsNull(turret.Grid);
                Assert.AreEqual(0, DeployableManager.GetAllGrids().Count);
                Assert.AreEqual(0, turret.OnlineFlags & (DeployableOnlineFlags.Powered | DeployableOnlineFlags.InFluxRange),
                    $"{label}: stowing FluxPod must immediately clear consumer Powered/InFluxRange");

                // Unstowing FluxPod without calling DeployableManager.Tick sets Grid.Center = GlobalPosition
                Assert.IsTrue(flux.SetStowed(false));
                Assert.AreEqual(1, DeployableManager.GetAllGrids().Count);
                Assert.AreEqual(flux.GlobalPosition.X, flux.Grid.Center.X, 1e-3f, $"{label}: Grid.Center.X");
                Assert.AreEqual(flux.GlobalPosition.Y, flux.Grid.Center.Y, 1e-3f, $"{label}: Grid.Center.Y");

                // Stowing then unstowing turret binds directly to flux.Grid without DeployableManager.Tick
                Assert.IsTrue(turret.SetStowed(true));
                Assert.IsTrue(turret.SetStowed(false));
                Assert.AreSame(flux.Grid, turret.Grid, $"{label}: turret.SetStowed(false) must bind to FluxPod MicroGrid via GlobalPosition");
            }

            // Cross-continent negative test: same local Position (10,10,40) on Dereth vs Dericost must NOT bind
            DeployableManager.Clear();
            var fluxDereth = new FluxPodDeployable(FluxPodDeployable.BuildWeenie(), new ObjectGuid(0x75010410u))
            {
                Location = Vehicle.ToPosition(10.0, 10.0, 40.0, Quaternion.Identity),
            };
            fluxDereth.Grid.Center = fluxDereth.GlobalPosition;
            DeployableManager.RegisterGrid(fluxDereth.Grid);

            var turretDericost = new MissileTurretDeployable(MissileTurretDeployable.BuildWeenie(), new ObjectGuid(0x75010411u))
            {
                Location = Vehicle.ToPosition(10.0, Vehicle.DericostYOffset + 10.0, 40.0, Quaternion.Identity),
            };
            Assert.IsTrue(turretDericost.SetStowed(true));
            Assert.IsTrue(turretDericost.SetStowed(false));
            Assert.IsNull(turretDericost.Grid, "Dericost turret must not bind to Dereth FluxPod sharing local (10,10)");
        }

        // =====================================================================
        // R5 (BUG-5): RadarStation (4000002) Stow Broadcast
        // =====================================================================

        [TestMethod]
        public void R5_RadarStationToggleStowAndTickBroadcastDeployableStateMsg()
        {
            double x = 3500.0, y = 4500.0, z = 40.0;
            var actor = CreateTestPlayer(0x50010501u, x, y + 1.0, z);
            var actorSession = CreateSessionWithCapture(actor);
            var lateObserver = CreateTestPlayer(0x50010502u, x + 50.0, y, z);
            var lateSession = CreateSessionWithCapture(lateObserver);
            RegisterOnlinePlayer(actor);
            RegisterOnlinePlayer(lateObserver);

            try
            {
                var station = new RadarStation(RadarStation.BuildWeenie(null, actor), new ObjectGuid(0x75010501u), null, actor)
                {
                    Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity),
                    IsActive = true,
                };
                AirDefenseManager.RegisterStation(station);

                DrainVehicleMessages(actorSession);
                Assert.IsTrue(VehicleManager.HandlePalletJackAction(actor, new VehiclePalletJackAction
                {
                    Action = (byte)PalletJackActionKind.ToggleDeployableStow,
                    TargetGuid = station.Guid.Full,
                }, out var stowErr), stowErr);

                var stowedMsgs = DrainVehicleMessages(actorSession).OfType<VehicleDeployableStateMsg>().ToList();
                Assert.AreEqual(1, stowedMsgs.Count);
                Assert.AreEqual((uint)DeployableKind.RadarStation, stowedMsgs[0].DeployableKind);
                Assert.AreEqual(DeployableOnlineFlags.Stowed, stowedMsgs[0].OnlineFlags);
                Assert.AreEqual(station.Location.Pos.X, stowedMsgs[0].Position.X, 1e-3f, "RadarStation wire Position must be landblock-local");
                Assert.AreEqual(station.Location.Pos.Y, stowedMsgs[0].Position.Y, 1e-3f);

                // Late observer receives stowed state on 1 Hz AirDefenseManager.Tick even though !station.IsActive
                DrainVehicleMessages(lateSession);
                AirDefenseManager.Tick(1.1);
                var lateMsgs = DrainVehicleMessages(lateSession).OfType<VehicleDeployableStateMsg>().ToList();
                Assert.IsTrue(lateMsgs.Any(m => m.DeployableGuid == station.Guid.Full && m.OnlineFlags == DeployableOnlineFlags.Stowed),
                    "AirDefenseManager.Tick must broadcast stowed RadarStation state to late observers");

                // Unstow
                DrainVehicleMessages(actorSession);
                Assert.IsTrue(VehicleManager.HandlePalletJackAction(actor, new VehiclePalletJackAction
                {
                    Action = (byte)PalletJackActionKind.ToggleDeployableStow,
                    TargetGuid = station.Guid.Full,
                }, out var unstowErr), unstowErr);
                var activeMsgs = DrainVehicleMessages(actorSession).OfType<VehicleDeployableStateMsg>().ToList();
                Assert.IsTrue(activeMsgs.Any(m => m.OnlineFlags == (DeployableOnlineFlags.Powered | DeployableOnlineFlags.Active)));

                // TryDropToGround for RadarStation (activateOnDrop: false) broadcasts stowed initial state
                VehicleColliderCache.BridgeSupportOverride = (_, _, _) => new BridgeSupport { Found = true, DeckZ = z, Nz = 1.0 };
                var jack = new PalletJackDeployable(new Vector3((float)(x + 0.5), (float)y, (float)z), 0f, actor);
                DeployableManager.Register(jack);
                Assert.IsTrue(jack.TryGrab(actor, out _));
                Assert.IsTrue(VehicleManager.HandlePalletJackAction(actor, new VehiclePalletJackAction
                {
                    Action = (byte)PalletJackActionKind.ToggleDeployableStow,
                    TargetGuid = station.Guid.Full,
                }));
                Assert.IsTrue(jack.TryPickGroundDeployable(actor, station.Guid.Full, out _));
                DrainVehicleMessages(lateSession);
                Assert.IsTrue(jack.TryDropToGround(actor, out var droppedObj, out var dropErr, activateOnDrop: false), dropErr);
                var droppedRadar = droppedObj as RadarStation;
                Assert.IsNotNull(droppedRadar);
                var dropMsgs = DrainVehicleMessages(lateSession).OfType<VehicleDeployableStateMsg>()
                    .Where(m => m.DeployableGuid == droppedRadar.Guid.Full).ToList();
                Assert.IsTrue(dropMsgs.Any(m => m.OnlineFlags == DeployableOnlineFlags.Stowed));
            }
            finally
            {
                UnregisterOnlinePlayer(actor.Guid.Full);
                UnregisterOnlinePlayer(lateObserver.Guid.Full);
            }
        }

        // =====================================================================
        // R6: Security / Action Validation Gaps
        // =====================================================================

        [TestMethod]
        public void R6_ActionHandlersEnforceCapPilotAliveTeleportSeatedAndDeveloperLoad()
        {
            double x = 3500.0, y = 4500.0, z = 40.0;
            var player = CreateTestPlayer(0x50010601u, x, y, z);
            var noCapSession = CreateSessionWithCapture(player, caps: VehicleWire.CapObserve, accessLevel: AccessLevel.Developer);
            RegisterOnlinePlayer(player);

            try
            {
                var tractor = CreateTestSemi(0x75010601u, x, y, z);
                var fw = TrailerKinematics.ComputeFifthWheelPose(tractor.GroundState, tractor.Profile.FifthWheelOffsetY, tractor.Profile.FifthWheelOffsetZ);
                var trailer = RegisterSidelifter(0x75010602u, fw.x, fw.y - TrailerKinematics.Chassis40.KpY, z);
                var box = RegisterContainer(0x75010603u, IsoContainerDeployable.Wcid20ft, x + 2.0, y, z);
                var jack = new PalletJackDeployable(new Vector3((float)(x + 1.0), (float)y, (float)z), 0f, player);
                DeployableManager.Register(jack);

                // 1) Missing CapPilot -> Session entrypoints refuse silently without mutating state
                VehicleManager.HandleContainerAction(noCapSession, new VehicleContainerAction { Container = box.Guid.Full, Action = 1 });
                Assert.AreEqual(ACE.Server.Vehicles.Deployables.ContainerDoorState.Closed, box.DoorState);
                Assert.IsFalse(VehicleManager.HandleContainerAction(player, new VehicleContainerAction { Container = box.Guid.Full, Action = 1 }));
                box.SetDoorProgress(1.0f);

                VehicleManager.HandleTrailerAction(noCapSession, new VehicleTrailerAction { TrailerGuid = trailer.Guid.Full, VehicleGuid = tractor.Guid.Full, Action = (byte)TrailerActionKind.Hitch });
                Assert.AreEqual(0u, tractor.HitchedTrailerGuid);

                VehicleManager.HandlePalletJackAction(noCapSession, new VehiclePalletJackAction { PalletJackGuid = jack.Guid.Full, Action = (byte)PalletJackActionKind.Grab });
                Assert.AreEqual(0u, jack.OperatorPlayerGuid);

                var jeepCargo = new Vehicle(Vehicle.BuildWeenie(VehicleProfile.JeepMb()), new ObjectGuid(0x75010604u), VehicleProfile.JeepMb());
                jeepCargo.Profile.CargoWcid = 4_000_002;
                jeepCargo.CargoLoaded = true;
                jeepCargo.State = new FlightState { X = x, Y = y, Z = z, Mode = VehicleMode.Parked };
                jeepCargo.Location = jeepCargo.VehiclePosition();
                VehicleManager.RegisterForTesting(jeepCargo);
                _registeredVehicles.Add(jeepCargo.Guid.Full);
                VehicleManager.HandleCargo(noCapSession, new VehicleCargo { Vehicle = jeepCargo.Guid.Full, Action = VehicleCargo.ActionDeploy });
                Assert.IsTrue(jeepCargo.CargoLoaded);

                // 2) Grant CapPilot, test Action=3 Load gated on AccessLevel.Developer
                var playerSession = CreateSessionWithCapture(player, caps: VehicleWire.CapObserve | VehicleWire.CapPilot, accessLevel: AccessLevel.Player);
                Assert.IsFalse(VehicleManager.HandleContainerAction(player, new VehicleContainerAction
                {
                    Container = box.Guid.Full,
                    Action = 3,
                    SlotIndex = 0,
                    CargoWcid = BatteryDeployable.BatteryWeenieClassId,
                }), "Normal player must not be allowed to conjure cargo via Action=3 Load");
                Assert.AreEqual(0, box.OccupiedFullBayCount);

                CreateSessionWithCapture(player, caps: VehicleWire.CapObserve | VehicleWire.CapPilot, accessLevel: AccessLevel.Developer);
                Assert.IsTrue(VehicleManager.HandleContainerAction(player, new VehicleContainerAction
                {
                    Container = box.Guid.Full,
                    Action = 3,
                    SlotIndex = 0,
                    CargoWcid = BatteryDeployable.BatteryWeenieClassId,
                }), "Developer session must still succeed on Action=3 Load");
                Assert.AreEqual(1, box.OccupiedFullBayCount);

                // 3) Teleporting and IsDead rejected across all handlers
                player.Teleporting = true;
                Assert.IsFalse(VehicleManager.HandleContainerAction(player, new VehicleContainerAction { Container = box.Guid.Full, Action = 1 }));
                Assert.IsFalse(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction { TrailerGuid = trailer.Guid.Full, VehicleGuid = tractor.Guid.Full, Action = (byte)TrailerActionKind.Hitch }));
                Assert.IsFalse(VehicleManager.HandlePalletJackAction(player, new VehiclePalletJackAction { PalletJackGuid = jack.Guid.Full, Action = (byte)PalletJackActionKind.Grab }));
                Assert.IsFalse(VehicleManager.HandleCargo(player, new VehicleCargo { Vehicle = jeepCargo.Guid.Full, Action = VehicleCargo.ActionDeploy }));
                player.Teleporting = false;

                player.Vitals[PropertyAttribute2nd.MaxHealth].Current = 0; // IsDead
                Assert.IsTrue(player.IsDead);
                Assert.IsFalse(VehicleManager.HandleContainerAction(player, new VehicleContainerAction { Container = box.Guid.Full, Action = 1 }));
                Assert.IsFalse(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction { TrailerGuid = trailer.Guid.Full, VehicleGuid = tractor.Guid.Full, Action = (byte)TrailerActionKind.Hitch }));
                Assert.IsFalse(VehicleManager.HandlePalletJackAction(player, new VehiclePalletJackAction { PalletJackGuid = jack.Guid.Full, Action = (byte)PalletJackActionKind.Grab }));
                Assert.IsFalse(VehicleManager.HandleCargo(player, new VehicleCargo { Vehicle = jeepCargo.Guid.Full, Action = VehicleCargo.ActionDeploy }));
                player.Vitals[PropertyAttribute2nd.MaxHealth].Current = 100;

                // 4) Seated driver: Hitch/Unhitch on own tractor allowed (cab KeyG); all on-foot actions refused
                VehicleManager.SetSeatedForTesting(player, tractor, 0);
                Assert.IsTrue(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
                {
                    TrailerGuid = trailer.Guid.Full,
                    VehicleGuid = tractor.Guid.Full,
                    Action = (byte)TrailerActionKind.Hitch,
                }, out var hitchErr), hitchErr);
                Assert.IsFalse(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
                {
                    TrailerGuid = trailer.Guid.Full,
                    VehicleGuid = tractor.Guid.Full,
                    Action = (byte)TrailerActionKind.ToggleTwistlock,
                }));
                Assert.IsFalse(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
                {
                    TrailerGuid = trailer.Guid.Full,
                    Action = (byte)TrailerActionKind.DeployOutriggers,
                }));
                Assert.IsFalse(VehicleManager.HandleContainerAction(player, new VehicleContainerAction { Container = box.Guid.Full, Action = 1 }));
                Assert.IsFalse(VehicleManager.HandlePalletJackAction(player, new VehiclePalletJackAction { PalletJackGuid = jack.Guid.Full, Action = (byte)PalletJackActionKind.Grab }));
                Assert.IsFalse(VehicleManager.HandlePalletJackAction(player, new VehiclePalletJackAction { TargetGuid = box.Guid.Full, Action = (byte)PalletJackActionKind.ToggleDeployableStow }));
                Assert.IsTrue(VehicleManager.HandleTrailerAction(player, new VehicleTrailerAction
                {
                    TrailerGuid = trailer.Guid.Full,
                    VehicleGuid = tractor.Guid.Full,
                    Action = (byte)TrailerActionKind.Unhitch,
                }, out var unhitchErr), unhitchErr);
            }
            finally
            {
                VehicleManager.ClearSeatedForTesting(player);
                UnregisterOnlinePlayer(player.Guid.Full);
            }
        }

        // =====================================================================
        // R7: MicroGrid Power & GroundRadar IFF Audit
        // =====================================================================

        [TestMethod]
        public void R7_TurretsAndGroundRadar_RequirePoweredMicroGrid()
        {
            double x = 3200.0, y = 4200.0, z = 40.0;
            var owner = CreateTestPlayer(0x50010701u, x, y, z, monarchId: 100u);
            var enemy = CreateTestPlayer(0x50010702u, x + 50.0, y, z, monarchId: 300u);
            RegisterOnlinePlayer(owner);
            RegisterOnlinePlayer(enemy);

            var airTarget = new Vehicle(Vehicle.BuildWeenie(VehicleProfile.HellcatDemo()), new ObjectGuid(0x75010710u), VehicleProfile.HellcatDemo());
            airTarget.State = new FlightState { X = x + 300.0, Y = y, Z = z + 150.0, Mode = VehicleMode.Flight };
            airTarget.Location = airTarget.VehiclePosition();
            VehicleManager.RegisterForTesting(airTarget);
            _registeredVehicles.Add(airTarget.Guid.Full);

            try
            {
                var sam = new MissileTurretDeployable(MissileTurretDeployable.BuildWeenie(), new ObjectGuid(0x75010701u), null, owner)
                {
                    Location = Vehicle.ToPosition(x + 2.0, y, z, Quaternion.Identity),
                };
                var mortar = new MortarTurretDeployable(MortarTurretDeployable.BuildWeenie(), new ObjectGuid(0x75010702u), null, owner)
                {
                    Location = Vehicle.ToPosition(x + 4.0, y, z, Quaternion.Identity),
                };
                var radar = new GroundRadarDeployable(GroundRadarDeployable.BuildWeenie(), new ObjectGuid(0x75010703u), null, owner)
                {
                    Location = Vehicle.ToPosition(x + 6.0, y, z, Quaternion.Identity),
                };
                var laser = new LaserTurretDeployable(LaserTurretDeployable.BuildWeenie(), new ObjectGuid(0x75010704u), null, owner)
                {
                    Location = Vehicle.ToPosition(x + 8.0, y, z, Quaternion.Identity),
                };

                // Consumer defaults must NOT have Powered set
                Assert.AreEqual(0, sam.OnlineFlags & DeployableOnlineFlags.Powered);
                Assert.AreEqual(0, mortar.OnlineFlags & DeployableOnlineFlags.Powered);
                Assert.AreEqual(0, radar.OnlineFlags & DeployableOnlineFlags.Powered);
                Assert.AreEqual(0, laser.OnlineFlags & DeployableOnlineFlags.Powered);
                Assert.IsFalse(sam.IsPowered);
                Assert.IsFalse(mortar.FireMortar(enemy.Guid.Full, new Vector3((float)(x + 50.0), (float)y, (float)z), Vector3.Zero));

                DeployableManager.Register(sam);
                DeployableManager.Register(mortar);
                DeployableManager.Register(radar);
                DeployableManager.Register(laser);

                // Standalone (no FluxPod) -> no sweep, no fire
                DeployableManager.Tick(1.0);
                Assert.AreEqual(0.0f, radar.SweepAngleDeg);
                Assert.AreEqual(MissileTurretDeployable.MaxAmmo, sam.AmmoRemaining);
                Assert.AreEqual(0.0f, sam.ElevationM);

                // Add FluxPod WITHOUT generator (deficit) -> still unpowered
                var flux = new FluxPodDeployable(FluxPodDeployable.BuildWeenie(), new ObjectGuid(0x75010705u), null, owner)
                {
                    Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity),
                };
                flux.Grid.Center = flux.GlobalPosition;
                DeployableManager.RegisterGrid(flux.Grid);
                DeployableManager.Register(flux);

                DeployableManager.Tick(1.0);
                Assert.IsFalse(radar.IsPowered);
                Assert.IsFalse(sam.IsPowered);
                Assert.AreEqual(0.0f, radar.SweepAngleDeg);
                Assert.AreEqual(MissileTurretDeployable.MaxAmmo, sam.AmmoRemaining);

                // Add PowerGenerator (45 kW) -> powered, radar sweeps, SAM elevates & fires
                var gen = new PowerGeneratorDeployable(PowerGeneratorDeployable.BuildWeenie(), new ObjectGuid(0x75010706u), null, owner)
                {
                    Location = Vehicle.ToPosition(x + 1.0, y, z, Quaternion.Identity),
                    FuelSecondsRemaining = 120.0,
                };
                flux.Grid.Register(gen);
                DeployableManager.Register(gen);
                var airSensor = new AirDefenseSensor(0x75010799u, flux.GlobalPosition, 32187f, 1550f);
                AirDefenseRegistry.RegisterSensor(airSensor);
                var tracks = new[] { new AirTrackCandidate
                {
                    VehicleGuid = airTarget.Guid.Full,
                    Standing = IffStanding.Hostile,
                    WorldPos = new Vector3((float)(x + 300.0), (float)y, (float)(z + 150.0)),
                    RangeM = 300f,
                }};
                airSensor.ProcessSweep(tracks, DateTime.UtcNow);

                DeployableManager.Tick(0.6);
                Assert.IsTrue(radar.IsPowered);
                Assert.IsTrue(sam.IsPowered);
                Assert.IsTrue(radar.SweepAngleDeg > 0.0f);
                Assert.IsTrue(radar.FindNearestGroundContact(out var gTarget, out _, out _));
                Assert.AreEqual(enemy.Guid.Full, gTarget);
                Assert.AreEqual((ushort)0, sam.AmmoRemaining, "Powered SAM should elevate and fire salvo");

                // Stow generator -> unpowered, radar clears contacts & stops sweeping
                Assert.IsTrue(gen.SetStowed(true));
                DeployableManager.Tick(0.6);
                float sweepAfterStow = radar.SweepAngleDeg;
                Assert.IsFalse(radar.IsPowered);
                Assert.IsFalse(radar.FindNearestGroundContact(out _, out _, out _));
                DeployableManager.Tick(0.6);
                Assert.AreEqual(sweepAfterStow, radar.SweepAngleDeg);
            }
            finally
            {
                UnregisterOnlinePlayer(owner.Guid.Full);
                UnregisterOnlinePlayer(enemy.Guid.Full);
            }
        }

        [TestMethod]
        public void R7_GroundRadar_IffStanding_And_HostileOnlyTurretCueing()
        {
            double x = 3300.0, y = 4300.0, z = 40.0;
            var deployer = CreateTestPlayer(0x50010801u, x, y, z, monarchId: 100u);
            var ally = CreateTestPlayer(0x50010802u, x + 20.0, y, z, monarchId: 100u);
            var neutral = CreateTestPlayer(0x50010803u, x + 30.0, y, z, monarchId: 200u);
            var hostile = CreateTestPlayer(0x50010804u, x + 120.0, y, z, monarchId: 300u);
            RegisterOnlinePlayer(deployer);
            RegisterOnlinePlayer(ally);
            RegisterOnlinePlayer(neutral);
            RegisterOnlinePlayer(hostile);

            var ownParkedTruck = CreateTestSemi(0x75010810u, x + 15.0, y, z);
            ownParkedTruck.SpawnedBy = deployer.Guid.Full;

            var enemyTruck = CreateTestSemi(0x75010811u, x + 150.0, y, z);

            try
            {
                var flux = new FluxPodDeployable(FluxPodDeployable.BuildWeenie(), new ObjectGuid(0x75010801u), null, deployer)
                {
                    Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity),
                };
                flux.Grid.Center = flux.GlobalPosition;
                DeployableManager.RegisterGrid(flux.Grid);
                DeployableManager.Register(flux);

                var gen = new PowerGeneratorDeployable(PowerGeneratorDeployable.BuildWeenie(), new ObjectGuid(0x75010802u), null, deployer)
                {
                    Location = Vehicle.ToPosition(x + 1.0, y, z, Quaternion.Identity),
                    FuelSecondsRemaining = 120.0,
                };
                flux.Grid.Register(gen);
                DeployableManager.Register(gen);

                var radar = new GroundRadarDeployable(GroundRadarDeployable.BuildWeenie(), new ObjectGuid(0x75010803u), null, deployer)
                {
                    Location = Vehicle.ToPosition(x + 2.0, y, z, Quaternion.Identity),
                };
                radar.Policy = new GuildRadarPolicy();
                radar.Policy.SetStanding(200u, IffStanding.Neutral);
                flux.Grid.Register(radar);
                DeployableManager.Register(radar);

                var deployerSession = CreateSessionWithCapture(deployer);
                DrainVehicleMessages(deployerSession);
                DeployableManager.Tick(0.6);

                var msg = DrainVehicleMessages(deployerSession).OfType<VehicleGroundContactsMsg>().LastOrDefault();
                Assert.IsNotNull(msg);

                var cAlly = msg.Contacts.FirstOrDefault(c => c.TargetGuid == ally.Guid.Full);
                var cNeutral = msg.Contacts.FirstOrDefault(c => c.TargetGuid == neutral.Guid.Full);
                var cHostile = msg.Contacts.FirstOrDefault(c => c.TargetGuid == hostile.Guid.Full);
                var cOwnTruck = msg.Contacts.FirstOrDefault(c => c.TargetGuid == ownParkedTruck.Guid.Full);
                var cEnemyTruck = msg.Contacts.FirstOrDefault(c => c.TargetGuid == enemyTruck.Guid.Full);

                Assert.AreEqual((byte)IffStanding.Friendly, cAlly.Standing);
                Assert.AreEqual((byte)IffStanding.Neutral, cNeutral.Standing);
                Assert.AreEqual((byte)IffStanding.Hostile, cHostile.Standing);
                Assert.AreEqual((byte)IffStanding.Friendly, cOwnTruck.Standing, "Deployer's own parked truck must resolve Friendly");
                Assert.AreEqual((byte)IffStanding.Hostile, cEnemyTruck.Standing);

                // Even though ally (18m) and neutral (28m) and ownTruck (13m) are closer, FindNearestGroundContact picks hostile (118m)
                Assert.IsTrue(radar.FindNearestGroundContact(out var nearestGuid, out _, out _));
                Assert.AreEqual(hostile.Guid.Full, nearestGuid);

                // Remove hostile targets -> FindNearestGroundContact returns false (never shoots Friendly/Neutral)
                UnregisterOnlinePlayer(hostile.Guid.Full);
                VehicleManager.UnregisterForTesting(enemyTruck.Guid.Full);
                DeployableManager.Tick(0.6);
                Assert.IsFalse(radar.FindNearestGroundContact(out _, out _, out _));
            }
            finally
            {
                UnregisterOnlinePlayer(deployer.Guid.Full);
                UnregisterOnlinePlayer(ally.Guid.Full);
                UnregisterOnlinePlayer(neutral.Guid.Full);
                UnregisterOnlinePlayer(hostile.Guid.Full);
            }
        }

        // =====================================================================
        // R8: Lifecycle, Despawn & Late-Observer Sync
        // =====================================================================

        [TestMethod]
        public void R8_VehicleManager_IdleParkedDespawn_DoesNotDespawnWithPassengerInSeat1()
        {
            double x = 3400.0, y = 4400.0, z = 40.0;
            var v = CreateTestSemi(0x75010901u, x, y, z);
            typeof(WorldObject).GetProperty(nameof(WorldObject.PhysicsObj), BindingFlags.Instance | BindingFlags.Public)
                ?.SetValue(v, new ACE.Server.Physics.PhysicsObj());
            v.PlacedIdle = true;
            v.EmptySinceUtc = DateTime.UtcNow.AddMinutes(-15);

            var passenger = CreateTestPlayer(0x50010901u, x, y, z);
            RegisterOnlinePlayer(passenger);
            try
            {
                VehicleManager.SetSeatedForTesting(passenger, v, 1);
                Assert.IsFalse(v.IsEmpty);

                VehicleManager.Tick();
                Assert.IsNotNull(VehicleManager.Get(v.Guid.Full), "Parked vehicle with passenger in Seat 1 must NOT despawn");
                Assert.IsTrue(VehicleManager.IsSeated(passenger));

                VehicleManager.Unseat(v, passenger, placeOnGround: false);
                Assert.IsTrue(v.IsEmpty);
                Assert.IsTrue((DateTime.UtcNow - v.EmptySinceUtc).TotalSeconds < 5.0, "Unseating last passenger must refresh EmptySinceUtc");

                VehicleManager.Tick();
                Assert.IsNotNull(VehicleManager.Get(v.Guid.Full), "Vehicle must not despawn immediately after last passenger exits");

                v.EmptySinceUtc = DateTime.UtcNow.AddMinutes(-11);
                VehicleManager.Tick();
                Assert.IsNull(VehicleManager.Get(v.Guid.Full), "Truly empty parked vehicle must despawn after 10 minutes");
            }
            finally
            {
                VehicleManager.ClearSeatedForTesting(passenger);
                UnregisterOnlinePlayer(passenger.Guid.Full);
            }
        }

        [TestMethod]
        public void R8_VehicleManager_TryHitchTrailer_RejectsNonIdleSidelifter()
        {
            const int lbX = 19, lbY = 22;
            uint gridKey = ((uint)lbX << 24) | ((uint)lbY << 16);
            var gridsField = typeof(VehicleTerrain).GetField("grids", BindingFlags.Static | BindingFlags.NonPublic);
            var grids = (ConcurrentDictionary<uint, LandblockGrid>)gridsField?.GetValue(null);
            bool hadPrev = grids.TryGetValue(gridKey, out var prevGrid);

            double x = lbX * 192.0 + 60.0, y = lbY * 192.0 + 60.0, z = 40.0;
            var flat40 = new float[81];
            Array.Fill(flat40, 40.0f);
            grids[gridKey] = new LandblockGrid { Heights = flat40 };

            var player = CreateTestPlayer(0x50010911u, x, y, z);
            try
            {
                var tractor = CreateTestSemi(0x75010911u, x, y, z);
                var fw = TrailerKinematics.ComputeFifthWheelPose(tractor.GroundState, tractor.Profile.FifthWheelOffsetY, tractor.Profile.FifthWheelOffsetZ);
                var sl = RegisterSidelifter(0x75010912u, fw.x, fw.y - TrailerKinematics.Chassis40.KpY, z);

                Assert.IsTrue(sl.TryDeployOutriggers(1, out _, player));
                Assert.AreNotEqual(SideliftPhase.Idle, sl.SideliftPhase);
                Assert.IsFalse(VehicleManager.TryHitchTrailer(tractor, sl, player, out var err));
                StringAssert.Contains(err, "sidelifter", StringComparison.OrdinalIgnoreCase);

                sl.TickSidelifter(2.5);
                Assert.IsTrue(sl.TryRetractOutriggers(out _));
                sl.TickSidelifter(2.5);
                Assert.AreEqual(SideliftPhase.Idle, sl.SideliftPhase);

                Assert.IsTrue(VehicleManager.TryHitchTrailer(tractor, sl, player, out var okErr), okErr);
            }
            finally
            {
                if (hadPrev) grids[gridKey] = prevGrid;
                else grids.TryRemove(gridKey, out _);
            }
        }

        [TestMethod]
        public void R8_SemiTrailer_Destroy_FromLandblockUnload_DropsStraddlingContainerToTerrain()
        {
            double boundaryX = 16 * 192.0; // exact landblock boundary (15 <-> 16)
            double y = 15 * 192.0 + 60.0;
            VehicleColliderCache.BridgeSupportOverride = (_, _, _) => new BridgeSupport { Found = true, DeckZ = 40.0, Nz = 1.0 };

            var player = CreateTestPlayer(0x50010921u, boundaryX, y, 40.0);
            var session = CreateSessionWithCapture(player);
            RegisterOnlinePlayer(player);

            try
            {
                var tr = RegisterSidelifter(0x75010921u, boundaryX - 1.5, y, 40.0); // landblock 15
                var c = RegisterContainer(0x75010922u, IsoContainerDeployable.Wcid40ft, boundaryX + 1.5, y, 41.32); // landblock 16
                tr.MountedContainerGuid = c.Guid.Full;
                c.MountedOnTrailerGuid = tr.Guid.Full;

                Assert.AreNotEqual(tr.Location.LandblockId, c.Location.LandblockId, "Container must straddle into adjacent landblock");

                DrainVehicleMessages(session);
                tr.Destroy(false, fromLandblockUnload: true);

                Assert.AreEqual(0u, c.MountedOnTrailerGuid);
                Assert.AreEqual(40.0, c.Position.Z, 0.05, "Straddling container must drop to terrain when trailer unloads");

                var despawns = DrainVehicleMessages(session).OfType<VehicleEventMsg>()
                    .Where(e => e.Kind == (uint)VehicleEventKind.Despawn).ToList();
                Assert.AreEqual(0, despawns.Count, "fromLandblockUnload must still emit 0 Despawn events");
            }
            finally
            {
                UnregisterOnlinePlayer(player.Guid.Full);
            }
        }

        [TestMethod]
        public void R8_IsoContainer_TryPackDeployable_RejectsDestroyedOrAlreadyPacked()
        {
            double x = 3400.0, y = 4400.0, z = 40.0;
            var container = RegisterContainer(0x75010931u, IsoContainerDeployable.Wcid20ft, x, y, z);
            container.SetDoorProgress(1.0f);

            var batDestroyed = new BatteryDeployable(BatteryDeployable.BuildWeenie(), new ObjectGuid(0x75010932u))
            {
                Location = Vehicle.ToPosition(x + 1.0, y, z, Quaternion.Identity),
            };
            DeployableManager.Register(batDestroyed);
            batDestroyed.Destroy(false, false);
            Assert.IsFalse(container.TryPackDeployable(batDestroyed.Guid.Full));

            var batPacked = new BatteryDeployable(BatteryDeployable.BuildWeenie(), new ObjectGuid(0x75010933u))
            {
                Location = Vehicle.ToPosition(x + 1.0, y, z, Quaternion.Identity),
                IsPacked = true,
            };
            DeployableManager.Register(batPacked);
            Assert.IsFalse(container.TryPackDeployable(batPacked.Guid.Full));

            container.IsPacked = true;
            var batOk = new BatteryDeployable(BatteryDeployable.BuildWeenie(), new ObjectGuid(0x75010934u))
            {
                Location = Vehicle.ToPosition(x + 1.0, y, z, Quaternion.Identity),
            };
            DeployableManager.Register(batOk);
            Assert.IsFalse(container.TryPackDeployable(batOk.Guid.Full));
        }

        [TestMethod]
        public void R8_StowedPalletJack_MovesWithTrailer_And_SyncsToLateObserver()
        {
            double x = 3500.0, y = 4500.0, z = 40.0;
            VehicleColliderCache.BridgeSupportOverride = (_, _, _) => new BridgeSupport { Found = true, DeckZ = z, Nz = 1.0 };

            var actor = CreateTestPlayer(0x50010941u, x, y, z);
            RegisterOnlinePlayer(actor);

            var tractor = CreateTestSemi(0x75010941u, x, y, z);
            var fw = TrailerKinematics.ComputeFifthWheelPose(tractor.GroundState, tractor.Profile.FifthWheelOffsetY, tractor.Profile.FifthWheelOffsetZ);
            var sl = RegisterSidelifter(0x75010942u, fw.x, fw.y - TrailerKinematics.Chassis40.KpY, z);
            var jack = new PalletJackDeployable(new Vector3((float)fw.x, (float)(fw.y - TrailerKinematics.Chassis40.KpY - 1.5), (float)z), 0f, actor);
            DeployableManager.Register(jack);

            try
            {
                Assert.IsTrue(VehicleManager.TryHitchTrailer(tractor, sl, actor, out _));
                Assert.IsTrue(sl.TryStowPalletJack(jack, out var stowErr), stowErr);
                Assert.IsFalse(jack.IsActive);
                Assert.AreEqual(sl.Guid.Full, jack.StowedOnTrailerGuid);

                var initialJackY = jack.GlobalPosition.Y;

                // Simulate driving forward 200 m
                tractor.GroundState.X = x;
                tractor.GroundState.Y = y + 200.0;
                tractor.GroundState.Z = z;
                tractor.GroundState.Speed = 10.0;
                tractor.GroundState.Mode = VehicleMode.Driving;
                tractor.State = tractor.GroundState.ToFlightState();
                VehicleManager.StepVehicleForTesting(tractor, null);

                Assert.IsTrue(jack.GlobalPosition.Y > initialJackY + 150.0f, "Stowed pallet jack pose must move with trailer");

                // Late observer spawns near destination (within 600m) after stowing
                var lateObserver = CreateTestPlayer(0x50010942u, jack.GlobalPosition.X + 20.0, jack.GlobalPosition.Y, z);
                var lateSession = CreateSessionWithCapture(lateObserver);
                RegisterOnlinePlayer(lateObserver);
                try
                {
                    DrainVehicleMessages(lateSession);
                    DeployableManager.Tick(1.1);
                    var tickMsgs = DrainVehicleMessages(lateSession).OfType<VehiclePalletJackStateMsg>()
                        .Where(m => m.PalletJackGuid == jack.Guid.Full).ToList();
                    Assert.IsTrue(tickMsgs.Any(m => m.StowedOnTrailerGuid == sl.Guid.Full && (m.Flags & PalletJackFlags.Stowed) != 0),
                        "DeployableManager.Tick must broadcast stowed pallet jack state for late observers");

                    // Also verify VehicleManager.OnTracked directly delivers stowed pallet jack state
                    DrainVehicleMessages(lateSession);
                    VehicleManager.OnTracked(lateObserver, jack);
                    var trackedMsgs = DrainVehicleMessages(lateSession).OfType<VehiclePalletJackStateMsg>()
                        .Where(m => m.PalletJackGuid == jack.Guid.Full).ToList();
                    Assert.IsTrue(trackedMsgs.Any(m => m.StowedOnTrailerGuid == sl.Guid.Full && (m.Flags & PalletJackFlags.Stowed) != 0));
                }
                finally
                {
                    UnregisterOnlinePlayer(lateObserver.Guid.Full);
                }
            }
            finally
            {
                UnregisterOnlinePlayer(actor.Guid.Full);
            }
        }

        [TestMethod]
        public void M1_Iter2_FluxPod_TryPackAndDestroy_UnpowersConsumersAndAllowsRebind()
        {
            double x = 3500.0, y = 4500.0, z = 40.0;
            var owner = CreateTestPlayer(0x50010951u, x, y, z, monarchId: 100u);
            var session = CreateSessionWithCapture(owner);
            RegisterOnlinePlayer(owner);

            try
            {
                var container = RegisterContainer(0x75010950u, IsoContainerDeployable.Wcid40ft, x + 20.0, y, z);
                container.SetDoorProgress(1.0f);

                var flux1 = new FluxPodDeployable(FluxPodDeployable.BuildWeenie(), new ObjectGuid(0x75010951u), null, owner)
                {
                    Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity),
                };
                flux1.Grid.Center = flux1.GlobalPosition;
                DeployableManager.RegisterGrid(flux1.Grid);
                DeployableManager.Register(flux1);

                var gen1 = new PowerGeneratorDeployable(PowerGeneratorDeployable.BuildWeenie(), new ObjectGuid(0x75010952u), null, owner)
                {
                    Location = Vehicle.ToPosition(x + 1.0, y, z, Quaternion.Identity),
                    FuelSecondsRemaining = 120.0,
                };
                var bat1 = new BatteryDeployable(BatteryDeployable.BuildWeenie(), new ObjectGuid(0x75010958u), null, owner)
                {
                    Location = Vehicle.ToPosition(x + 1.5, y, z, Quaternion.Identity),
                    CapacitorJoules = 300000.0f,
                };
                flux1.Grid.Register(gen1);
                flux1.Grid.Register(bat1);
                DeployableManager.Register(gen1);
                DeployableManager.Register(bat1);

                var sam = new MissileTurretDeployable(MissileTurretDeployable.BuildWeenie(), new ObjectGuid(0x75010953u), null, owner)
                {
                    Location = Vehicle.ToPosition(x + 2.0, y, z, Quaternion.Identity),
                    ElevationM = MissileTurretDeployable.TargetElevationM,
                };
                var mortar = new MortarTurretDeployable(MortarTurretDeployable.BuildWeenie(), new ObjectGuid(0x75010954u), null, owner)
                {
                    Location = Vehicle.ToPosition(x + 3.0, y, z, Quaternion.Identity),
                };
                var laser = new LaserTurretDeployable(LaserTurretDeployable.BuildWeenie(), new ObjectGuid(0x75010955u), null, owner)
                {
                    Location = Vehicle.ToPosition(x + 4.0, y, z, Quaternion.Identity),
                };
                var radar = new GroundRadarDeployable(GroundRadarDeployable.BuildWeenie(), new ObjectGuid(0x75010956u), null, owner)
                {
                    Location = Vehicle.ToPosition(x + 5.0, y, z, Quaternion.Identity),
                };
                DeployableManager.Register(sam);
                DeployableManager.Register(mortar);
                DeployableManager.Register(laser);
                DeployableManager.Register(radar);

                DeployableManager.Tick(0.5);
                DeployableManager.Tick(0.5);
                Assert.IsTrue(sam.IsPowered && mortar.IsPowered && laser.IsPowered && radar.IsPowered,
                    "All consumers must be powered before FluxPod pack/destroy");

                // Move container within 10 m of flux1 to pack it directly while active & unstowed
                container.SetWorldPose(x + 1.0, y, z, 0.0, 0.0, 0.0);
                DrainVehicleMessages(session);
                Assert.IsTrue(container.TryPackDeployable(flux1.Guid.Full));
                Assert.IsTrue(flux1.IsDestroyed);

                // Immediately unpowered and detached before next DeployableManager.Tick
                Assert.IsFalse(sam.IsPowered);
                Assert.IsFalse(mortar.IsPowered);
                Assert.IsFalse(laser.IsPowered);
                Assert.IsFalse(radar.IsPowered);
                Assert.IsNull(sam.Grid);
                Assert.IsNull(mortar.Grid);
                Assert.IsNull(laser.Grid);
                Assert.IsNull(radar.Grid);
                Assert.AreEqual(0, sam.OnlineFlags & (DeployableOnlineFlags.Powered | DeployableOnlineFlags.InFluxRange));
                Assert.AreEqual(0, mortar.OnlineFlags & (DeployableOnlineFlags.Powered | DeployableOnlineFlags.InFluxRange));
                Assert.AreEqual(0, laser.OnlineFlags & (DeployableOnlineFlags.Powered | DeployableOnlineFlags.InFluxRange));
                Assert.AreEqual(0, radar.OnlineFlags & (DeployableOnlineFlags.Powered | DeployableOnlineFlags.InFluxRange));

                var unpoweredMsgs = DrainVehicleMessages(session).OfType<VehicleDeployableStateMsg>().ToList();
                Assert.IsTrue(unpoweredMsgs.Any(m => m.DeployableGuid == sam.Guid.Full && (m.OnlineFlags & DeployableOnlineFlags.Powered) == 0));

                DeployableManager.Tick(1.0);
                Assert.IsFalse(mortar.FireMortar(0x50019999u, new Vector3((float)(x + 50.0), (float)y, (float)z), Vector3.Zero));
                Assert.IsFalse(sam.FireSalvo(0x75019999u, new Vector3((float)(x + 200.0), (float)y, (float)(z + 100.0))));
                Assert.IsFalse(laser.TryFire(0x75019999u, new Vector3((float)(x + 200.0), (float)y, (float)(z + 100.0))));

                // Replacement FluxPod allows orphaned consumers to rebind and power back up
                var flux2 = new FluxPodDeployable(FluxPodDeployable.BuildWeenie(), new ObjectGuid(0x75010957u), null, owner)
                {
                    Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity),
                };
                flux2.Grid.Center = flux2.GlobalPosition;
                DeployableManager.RegisterGrid(flux2.Grid);
                DeployableManager.Register(flux2);

                DeployableManager.Tick(0.5);
                DeployableManager.Tick(0.5);
                Assert.AreSame(flux2.Grid, sam.Grid);
                Assert.IsTrue(sam.IsPowered && mortar.IsPowered && laser.IsPowered && radar.IsPowered,
                    "Orphaned consumers must rebind to replacement FluxPod");

                // Direct FluxPod.Destroy() (without TryPackDeployable) also clears consumer power
                flux2.Destroy(false, false);
                Assert.IsTrue(flux2.IsDestroyed);
                Assert.IsFalse(sam.IsPowered);
                Assert.IsNull(sam.Grid);
                Assert.AreEqual(0, sam.OnlineFlags & (DeployableOnlineFlags.Powered | DeployableOnlineFlags.InFluxRange));
            }
            finally
            {
                UnregisterOnlinePlayer(owner.Guid.Full);
            }
        }

        [TestMethod]
        public void M1_Iter2_IsoContainer_TryUnpackSlot_4000002_UsesTryEnterWorld_And_PreservesSlotOnFailure()
        {
            double x = 3500.0, y = 4500.0, z = 40.0;
            var owner = CreateTestPlayer(0x50010961u, x, y, z);
            var session = CreateSessionWithCapture(owner);
            RegisterOnlinePlayer(owner);

            var prevOverride = DeployableManager.EnterWorldOverrideForTesting;
            try
            {
                var box = RegisterContainer(0x75010960u, IsoContainerDeployable.Wcid40ftHC, x, y, z);
                box.SetDoorProgress(1.0f);
                Assert.IsTrue(box.TryLoadWcid(0, RadarStation.RadarWeenieClassId));
                Assert.AreEqual(1, box.OccupiedFullBayCount);

                // Failure path: TryEnterWorld returns false -> slot preserved, nothing registered or broadcast
                DeployableManager.EnterWorldOverrideForTesting = _ => false;
                DrainVehicleMessages(session);
                Assert.IsFalse(box.TryUnpackSlot(0, out WorldObject failedSpawn));
                Assert.IsNull(failedSpawn);
                Assert.AreEqual(0, AirDefenseManager.Stations.Count);
                Assert.AreEqual(0, DrainVehicleMessages(session).OfType<VehicleDeployableStateMsg>().Count());
                Assert.AreEqual(1, box.OccupiedFullBayCount, "Failed TryEnterWorld must not consume container slot");
                Assert.IsTrue(box.Slots[0].Occupied);
                Assert.AreEqual(RadarStation.RadarWeenieClassId, box.Slots[0].OccupiedWcids[0]);

                // Success path: TryEnterWorld returns true -> station registered and local state broadcast
                DeployableManager.EnterWorldOverrideForTesting = _ => true;
                DrainVehicleMessages(session);
                Assert.IsTrue(box.TryUnpackSlot(0, out WorldObject okSpawn));
                var station = okSpawn as RadarStation;
                Assert.IsNotNull(station);
                Assert.AreEqual(0, box.OccupiedFullBayCount);
                Assert.AreEqual(1, AirDefenseManager.Stations.Count);

                var msgs = DrainVehicleMessages(session).OfType<VehicleDeployableStateMsg>()
                    .Where(m => m.DeployableGuid == station.Guid.Full).ToList();
                Assert.AreEqual(1, msgs.Count);
                Assert.AreEqual((uint)DeployableKind.RadarStation, msgs[0].DeployableKind);
                Assert.AreEqual((byte)(DeployableOnlineFlags.Powered | DeployableOnlineFlags.Active), msgs[0].OnlineFlags);
                Assert.IsTrue(msgs[0].Position.X >= 0f && msgs[0].Position.X < 192f);
                Assert.IsTrue(msgs[0].Position.Y >= 0f && msgs[0].Position.Y < 192f);
            }
            finally
            {
                DeployableManager.EnterWorldOverrideForTesting = prevOverride;
                UnregisterOnlinePlayer(owner.Guid.Full);
            }
        }

        [TestMethod]
        public void M1_Iter2_SemiTrailer_Destroy_FromLandblockUnload_PreservesStraddlingPalletJackXY()
        {
            double boundaryX = 16 * 192.0; // landblock 15 <-> 16
            double y = 15 * 192.0 + 60.0;
            VehicleColliderCache.BridgeSupportOverride = (_, _, _) => new BridgeSupport { Found = true, DeckZ = 40.0, Nz = 1.0 };

            var player = CreateTestPlayer(0x50010971u, boundaryX, y, 40.0);
            var session = CreateSessionWithCapture(player);
            RegisterOnlinePlayer(player);

            try
            {
                var tr = RegisterSidelifter(0x75010971u, boundaryX - 1.5, y, 40.0); // landblock 15
                var jack = new PalletJackDeployable(new Vector3((float)(boundaryX + 1.5), (float)y, 41.32f), 0f, player)
                {
                    StowedOnTrailerGuid = tr.Guid.Full,
                    IsActive = false,
                };
                DeployableManager.Register(jack);
                tr.StowedPalletJackGuid = jack.Guid.Full;

                Assert.AreNotEqual(tr.Location.LandblockId, jack.Location.LandblockId, "Stowed jack must straddle into adjacent landblock");
                var expectedLandblock = jack.Location.LandblockId;

                DrainVehicleMessages(session);
                tr.Destroy(false, fromLandblockUnload: true);

                Assert.AreEqual(0u, jack.StowedOnTrailerGuid);
                Assert.IsTrue(jack.IsActive);
                Assert.AreEqual(expectedLandblock, jack.Location.LandblockId, "Straddling jack must stay on active adjacent landblock");
                Assert.AreEqual(boundaryX + 1.5, jack.GlobalPosition.X, 0.05, "Straddling jack X must not relocate to unloading trailer");
                Assert.AreEqual(40.0, jack.GlobalPosition.Z, 0.05, "Straddling jack Z must drop to terrain");
            }
            finally
            {
                UnregisterOnlinePlayer(player.Guid.Full);
            }
        }

        [TestMethod]
        public void M1_Iter2_TrailerHitchAndUnhitch_RejectsSeatedNonPilotPassenger()
        {
            double x = 3500.0, y = 4500.0, z = 40.0;
            var driver = CreateTestPlayer(0x50010981u, x, y, z);
            var passenger = CreateTestPlayer(0x50010982u, x, y, z);
            CreateSessionWithCapture(driver, caps: VehicleWire.CapObserve | VehicleWire.CapPilot);
            CreateSessionWithCapture(passenger, caps: VehicleWire.CapObserve | VehicleWire.CapPilot);
            RegisterOnlinePlayer(driver);
            RegisterOnlinePlayer(passenger);

            try
            {
                var tractor = CreateTestSemi(0x75010981u, x, y, z);
                var fw = TrailerKinematics.ComputeFifthWheelPose(tractor.GroundState, tractor.Profile.FifthWheelOffsetY, tractor.Profile.FifthWheelOffsetZ);
                var trailer = RegisterSidelifter(0x75010982u, fw.x, fw.y - TrailerKinematics.Chassis40.KpY, z);

                // Seat-1 passenger cannot Hitch while seated
                VehicleManager.SetSeatedForTesting(passenger, tractor, 1);
                Assert.IsFalse(VehicleManager.HandleTrailerAction(passenger, new VehicleTrailerAction
                {
                    TrailerGuid = trailer.Guid.Full,
                    VehicleGuid = tractor.Guid.Full,
                    Action = (byte)TrailerActionKind.Hitch,
                }, out var passengerHitchErr));
                StringAssert.Contains(passengerHitchErr, "driver");
                Assert.AreEqual(0u, tractor.HitchedTrailerGuid);

                // Seat-0 driver CAN Hitch while seated
                VehicleManager.SetSeatedForTesting(driver, tractor, 0);
                Assert.IsTrue(VehicleManager.HandleTrailerAction(driver, new VehicleTrailerAction
                {
                    TrailerGuid = trailer.Guid.Full,
                    VehicleGuid = tractor.Guid.Full,
                    Action = (byte)TrailerActionKind.Hitch,
                }, out var driverHitchErr), driverHitchErr);
                Assert.AreEqual(trailer.Guid.Full, tractor.HitchedTrailerGuid);

                // Seat-1 passenger cannot Unhitch while seated
                Assert.IsFalse(VehicleManager.HandleTrailerAction(passenger, new VehicleTrailerAction
                {
                    TrailerGuid = trailer.Guid.Full,
                    VehicleGuid = tractor.Guid.Full,
                    Action = (byte)TrailerActionKind.Unhitch,
                }, out var passengerUnhitchErr));
                StringAssert.Contains(passengerUnhitchErr, "driver");
                Assert.AreEqual(trailer.Guid.Full, tractor.HitchedTrailerGuid);

                // Seat-0 driver CAN Unhitch while seated
                Assert.IsTrue(VehicleManager.HandleTrailerAction(driver, new VehicleTrailerAction
                {
                    TrailerGuid = trailer.Guid.Full,
                    VehicleGuid = tractor.Guid.Full,
                    Action = (byte)TrailerActionKind.Unhitch,
                }, out var driverUnhitchErr), driverUnhitchErr);
                Assert.AreEqual(0u, tractor.HitchedTrailerGuid);
            }
            finally
            {
                VehicleManager.ClearSeatedForTesting(driver);
                VehicleManager.ClearSeatedForTesting(passenger);
                UnregisterOnlinePlayer(driver.Guid.Full);
                UnregisterOnlinePlayer(passenger.Guid.Full);
            }
        }
    }
}
