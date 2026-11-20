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
    public class PalletJackLogisticsTests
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

        [TestMethod]
        public void ContainerLogisticsPinwheelLifoHalfSubslotsPinchAndBounds()
        {
            // 1) 20ft full-pallet peel (10 -> 0)
            var c20 = new IsoContainerDeployable(IsoContainerDeployable.BuildWeenie(IsoContainerDeployable.Wcid20ft), new ObjectGuid(0x75007001u));
            c20.SetDoorProgress(1.0f);
            for (int i = 0; i < 10; i++)
                Assert.IsTrue(c20.TryLoadWcid(i, 4000010, PalletSize.Full, 0));

            var init20 = ContainerLogistics.ComputeReachableUnloadSlots(c20);
            CollectionAssert.AreEqual(new[] { 8, 9 }, init20.Reachable.Select(r => r.SlotIndex).OrderBy(x => x).ToArray());
            Assert.IsFalse(ContainerLogistics.IsSlotReachableForUnload(c20, 0).Reachable);

            Assert.IsTrue(c20.TryUnpackSlot(9, out uint _));
            var blk6 = ContainerLogistics.IsSlotReachableForUnload(c20, 6);
            Assert.IsFalse(blk6.Reachable);
            Assert.AreEqual(8, blk6.BlockedBySlotIndex);
            // Independent right lane: unloading slot 9 unlocks slot 7 even while slot 8 remains occupied
            Assert.IsTrue(ContainerLogistics.IsSlotReachableForUnload(c20, 7).Reachable);

            int peel20 = 0;
            while (c20.OccupiedFullBayCount > 0)
            {
                var res = ContainerLogistics.ComputeReachableUnloadSlots(c20);
                Assert.IsTrue(res.Reachable.Count > 0, $"20ft deadlock with {c20.OccupiedFullBayCount} left");
                var pick = res.Reachable[0];
                Assert.IsTrue(c20.TryUnpackSlot(pick.SlotIndex, out uint _, (sbyte)pick.SubSlot));
                peel20++;
            }
            Assert.AreEqual(9, peel20);

            // 2) 40ft full-pallet peel (20 -> 0)
            var c40 = new IsoContainerDeployable(IsoContainerDeployable.BuildWeenie(IsoContainerDeployable.Wcid40ftHC), new ObjectGuid(0x75007002u));
            c40.SetDoorProgress(1.0f);
            for (int i = 0; i < 20; i++)
                Assert.IsTrue(c40.TryLoadWcid(i, 4000011, PalletSize.Full, 0));

            var init40 = ContainerLogistics.ComputeReachableUnloadSlots(c40);
            CollectionAssert.AreEqual(new[] { 18, 19 }, init40.Reachable.Select(r => r.SlotIndex).OrderBy(x => x).ToArray());

            int peel40 = 0;
            while (c40.OccupiedFullBayCount > 0)
            {
                var res = ContainerLogistics.ComputeReachableUnloadSlots(c40);
                Assert.IsTrue(res.Reachable.Count > 0, $"40ft deadlock with {c40.OccupiedFullBayCount} left");
                var pick = res.Reachable[0];
                Assert.IsTrue(c40.TryUnpackSlot(pick.SlotIndex, out uint _, (sbyte)pick.SubSlot));
                peel40++;
            }
            Assert.AreEqual(20, peel40);

            // 3) Independent Left/Right LIFO lanes: filling entire Left lane keeps entire Right lane reachable
            var c20Lane = new IsoContainerDeployable(IsoContainerDeployable.BuildWeenie(IsoContainerDeployable.Wcid20ft), new ObjectGuid(0x75007003u));
            c20Lane.SetDoorProgress(1.0f);
            for (int slot = 0; slot < 10; slot += 2) // Left lane: 0, 2, 4, 6, 8
                Assert.IsTrue(c20Lane.TryLoadWcid(slot, 4000013, PalletSize.Full, 0));

            var loadRight = ContainerLogistics.ComputeReachableLoadSlots(c20Lane, PalletSize.Full);
            CollectionAssert.AreEquivalent(new[] { 1, 3, 5, 7, 9 }, loadRight.Reachable.Select(r => r.SlotIndex).ToArray());
            var unloadLeft = ContainerLogistics.ComputeReachableUnloadSlots(c20Lane);
            CollectionAssert.AreEqual(new[] { 8 }, unloadLeft.Reachable.Select(r => r.SlotIndex).ToArray());

            var c40Lane = new IsoContainerDeployable(IsoContainerDeployable.BuildWeenie(IsoContainerDeployable.Wcid40ft), new ObjectGuid(0x75007004u));
            c40Lane.SetDoorProgress(1.0f);
            for (int slot = 0; slot < 20; slot += 2) // Left lane: 0, 2, ..., 18
                Assert.IsTrue(c40Lane.TryLoadWcid(slot, 4000014, PalletSize.Full, 0));
            var loadRight40 = ContainerLogistics.ComputeReachableLoadSlots(c40Lane, PalletSize.Full);
            CollectionAssert.AreEquivalent(new[] { 1, 3, 5, 7, 9, 11, 13, 15, 17, 19 }, loadRight40.Reachable.Select(r => r.SlotIndex).ToArray());

            // 4) Client-parity 2-wide grid geometry invariants
            Assert.AreEqual(1.100, ContainerLogistics.PalletWidth, 1e-6);
            Assert.AreEqual(1.100, ContainerLogistics.PalletDepth, 1e-6);
            Assert.AreEqual(0.145, ContainerLogistics.PalletHeight, 1e-6);
            Assert.AreEqual(0, ContainerLogistics.HalfPalletWcids.Count);
            Assert.AreEqual(10, ContainerLogistics.PinwheelSlots20.Length);
            Assert.AreEqual(20, ContainerLogistics.PinwheelSlots40.Length);

            foreach (var s in ContainerLogistics.PinwheelSlots20)
            {
                Assert.AreEqual('Y', s.Orient);
                Assert.AreEqual(1.100, s.Dx, 1e-6);
                Assert.AreEqual(1.100, s.Dy, 1e-6);
                Assert.AreEqual(s.SlotIndex % 2 == 0 ? -0.575 : +0.575, s.X, 1e-6);
                Assert.IsTrue(Math.Abs(s.X) + s.Dx * 0.5 <= ContainerLogistics.Spec20ft.HalfW - 0.050);
                Assert.IsTrue(Math.Abs(s.Y) + s.Dy * 0.5 <= ContainerLogistics.Spec20ft.HalfL - 0.078);
            }
            for (int i = 0; i < ContainerLogistics.PinwheelSlots40.Length; i++)
            {
                var s = ContainerLogistics.PinwheelSlots40[i];
                int row = i / 2;
                Assert.AreEqual('Y', s.Orient);
                Assert.AreEqual(1.100, s.Dx, 1e-6);
                Assert.AreEqual(1.100, s.Dy, 1e-6);
                Assert.AreEqual(i % 2 == 0 ? -0.575 : +0.575, s.X, 1e-6);
                Assert.AreEqual((4.5 - row) * 1.180, s.Y, 1e-6);
                Assert.IsTrue(Math.Abs(s.X) + s.Dx * 0.5 <= ContainerLogistics.Spec40ft.HalfW - 0.050);
                Assert.IsTrue(Math.Abs(s.Y) + s.Dy * 0.5 <= ContainerLogistics.Spec40ft.HalfL - 0.155);
            }

            // 5) Deepest-first load (+Y -> -Y) and strict bounds/size checks
            var loadInit = ContainerLogistics.ComputeReachableLoadSlots(DeployableKind.IsoContainer20, Array.Empty<SlotBox>(), PalletSize.Full);
            Assert.AreEqual(10, loadInit.Reachable.Count);
            Assert.IsTrue(loadInit.Reachable[0].Y >= loadInit.Reachable[^1].Y);
            Assert.AreEqual(0, ContainerLogistics.ComputeReachableLoadSlots(DeployableKind.IsoContainer20, Array.Empty<SlotBox>(), PalletSize.Half).Reachable.Count);

            Assert.AreEqual("invalid_slot", ContainerLogistics.IsSlotReachableForLoad(c20, -1, 0, PalletSize.Full).Reason);
            Assert.AreEqual("invalid_slot", ContainerLogistics.IsSlotReachableForLoad(c20, 10, 0, PalletSize.Full).Reason);
            Assert.AreEqual("invalid_slot", ContainerLogistics.IsSlotReachableForLoad(c40, 20, 0, PalletSize.Full).Reason);
            Assert.AreEqual("invalid_subslot", ContainerLogistics.IsSlotReachableForLoad(c20, 0, 1, PalletSize.Full).Reason);
            Assert.AreEqual("invalid_subslot", ContainerLogistics.IsSlotReachableForLoad(c20, 0, 2, PalletSize.Half).Reason);
            Assert.AreEqual("invalid_pallet_size", ContainerLogistics.IsSlotReachableForLoad(c20, 0, 0, PalletSize.Half).Reason);
            Assert.AreEqual("invalid_pallet_size", ContainerLogistics.IsSlotReachableForLoad(c20, 0, 0, PalletSize.None).Reason);
            Assert.AreEqual("invalid_subslot", ContainerLogistics.IsSlotReachableForUnload(c20, 0, 1).Reason);
            Assert.AreEqual("invalid_subslot", ContainerLogistics.IsSlotReachableForUnload(c20, 0, 3).Reason);
        }

        [TestMethod]
        public void OperatorGrabReleaseSpeedClampAndLifecycleHooks()
        {
            double x = 3300.0, y = 4300.0, z = 40.0;
            VehicleColliderCache.BridgeSupportOverride = (_, _, _) => new BridgeSupport { Found = true, DeckZ = z, Nz = 1.0 };

            var player = CreateTestPlayer(0x50007101u, x + 4.0, y, z);
            var jack = new PalletJackDeployable(new Vector3((float)x, (float)y, (float)z), 0f, player);
            DeployableManager.Register(jack);

            // Too far (> 3.5 m)
            Assert.IsFalse(jack.TryGrab(player, out _));

            // Within 3.5 m
            player.Location = Vehicle.ToPosition(x + 2.0, y, z, Quaternion.Identity);
            Assert.IsTrue(jack.TryGrab(player, out var grabErr), grabErr);
            Assert.AreEqual(player.Guid.Full, jack.OperatorPlayerGuid);

            // Cannot grab a second jack while holding one
            var jack2 = new PalletJackDeployable(new Vector3((float)(x + 2.5), (float)y, (float)z), 0f, player);
            DeployableManager.Register(jack2);
            Assert.IsFalse(jack2.TryGrab(player, out _));

            // Anti-teleport speed cap (> 3.2 m/s)
            var t0 = DateTime.UtcNow;
            var posOk = Vehicle.ToPosition(x + 0.1, y, z, Quaternion.Identity);
            Assert.IsTrue(jack.ApplyPoseUpdate(player, posOk.Cell, posOk.Pos, 0f, 0.2f, out _, t0), "0.1m initial step should pass");

            var posFar = Vehicle.ToPosition(x + 25.0, y, z, Quaternion.Identity);
            Assert.IsFalse(jack.ApplyPoseUpdate(player, posFar.Cell, posFar.Pos, 0f, 0.2f, out var speedErr, t0.AddMilliseconds(100)),
                "25m jump in 0.1s must be rejected");
            StringAssert.Contains(speedErr, "3.2");

            // Lifecycle hooks: logout & teleport & death release operator cleanly
            VehicleManager.OnPlayerLogout(player);
            Assert.AreEqual(0u, jack.OperatorPlayerGuid);

            Assert.IsTrue(jack.TryGrab(player, out _));
            VehicleManager.OnPlayerTeleport(player);
            Assert.AreEqual(0u, jack.OperatorPlayerGuid);

            Assert.IsTrue(jack.TryGrab(player, out _));
            VehicleManager.OnPlayerDeath(player);
            VehicleManager.ProcessDeathsForTesting();
            Assert.AreEqual(0u, jack.OperatorPlayerGuid);
        }

        [TestMethod]
        public void DeployableStowInterlockMicroGridAndTurretElevation()
        {
            double x = 3400.0, y = 4400.0, z = 40.0;
            VehicleColliderCache.BridgeSupportOverride = (_, _, _) => new BridgeSupport { Found = true, DeckZ = z, Nz = 1.0 };

            var player = CreateTestPlayer(0x50007201u, x + 1.0, y, z);
            var flux = new FluxPodDeployable(FluxPodDeployable.BuildWeenie(), new ObjectGuid(0x75007201u), null, player)
            {
                Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity)
            };
            flux.Grid.Center = flux.Position;
            DeployableManager.RegisterGrid(flux.Grid);
            DeployableManager.Register(flux);

            var turret = new MissileTurretDeployable(MissileTurretDeployable.BuildWeenie(), new ObjectGuid(0x75007202u), null, player)
            {
                Location = Vehicle.ToPosition(x + 1.0, y, z, Quaternion.Identity),
                ElevationM = 0.85f,
                AmmoRemaining = 2,
            };
            flux.Grid.Register(turret);
            DeployableManager.Register(turret);

            var jack = new PalletJackDeployable(new Vector3((float)(x + 1.0), (float)y, (float)z), 0f, player);
            DeployableManager.Register(jack);
            Assert.IsTrue(jack.TryGrab(player, out _));

            // 1) Refuses pickup when unstowed/active
            Assert.IsFalse(jack.TryPickGroundDeployable(player, turret.Guid.Full, out var stowErr));
            StringAssert.Contains(stowErr, "Stow", StringComparison.OrdinalIgnoreCase);

            // 2) Stow via 0x0910 ToggleDeployableStow -> OnlineFlags |= 0x10, ElevationM = 0, unregistered from MicroGrid
            Assert.IsTrue(VehicleManager.HandlePalletJackAction(player, new VehiclePalletJackAction
            {
                Action = (byte)PalletJackActionKind.ToggleDeployableStow,
                TargetGuid = turret.Guid.Full,
            }, out var tErr), tErr);
            Assert.IsTrue(turret.IsStowed);
            Assert.IsFalse(turret.IsActive);
            Assert.AreEqual(0.0f, turret.ElevationM, 1e-6f);
            Assert.IsNull(turret.Grid);
            Assert.AreEqual(DeployableOnlineFlags.Stowed, turret.CreateStateMsg().OnlineFlags);

            // 3) Refuses pickup if forks raised
            Assert.IsTrue(jack.RaiseForks(player, out _));
            Assert.IsFalse(jack.TryPickGroundDeployable(player, turret.Guid.Full, out var forkErr));
            StringAssert.Contains(forkErr, "Lower forks", StringComparison.OrdinalIgnoreCase);

            // 4) Lower forks -> pick succeeds, preserves AmmoRemaining = 2, raises forks to 0.200m
            Assert.IsTrue(jack.LowerForks(player, out _));
            Assert.IsTrue(jack.TryPickGroundDeployable(player, turret.Guid.Full, out var pickErr), pickErr);
            Assert.AreEqual(MissileTurretDeployable.MissileTurretWeenieClassId, jack.CarriedWcid);
            Assert.AreEqual(PalletSize.Full, jack.CarriedPalletSize);
            Assert.AreEqual((ushort)2, jack.CarriedCargoState.AmmoRemaining);
            Assert.AreEqual(0.200f, jack.ForkHeightM, 1e-4f);
            Assert.IsTrue(turret.IsDestroyed);
        }

        [TestMethod]
        public void EndToEndContainerRoundTripPreservesCargoStateAndEnforcesRampAndLifo()
        {
            const int lbX = 16, lbY = 16;
            uint gridKey = ((uint)lbX << 24) | ((uint)lbY << 16);
            var gridsField = typeof(VehicleTerrain).GetField("grids", BindingFlags.Static | BindingFlags.NonPublic);
            var grids = (ConcurrentDictionary<uint, LandblockGrid>)gridsField?.GetValue(null);
            bool hadPrev = grids.TryGetValue(gridKey, out var prevGrid);

            double gx = lbX * 192.0 + 60.0;
            double gy = lbY * 192.0 + 60.0;
            var player = CreateTestPlayer(0x50007301u, gx, gy - 4.0, 40.0);
            var session = CreateSessionWithCapture(player);
            RegisterOnlinePlayer(player);

            try
            {
                var flat40 = new float[81];
                Array.Fill(flat40, 40.0f);
                grids[gridKey] = new LandblockGrid { Heights = flat40 };

                // Spawn trailer + mounted 20ft container + deployables with partial Ammo/Fuel/Energy
                var sl = new SemiTrailerDeployable(SemiTrailerDeployable.BuildWeenie(SemiTrailerDeployable.WcidSidelifter40), new ObjectGuid(0x75007301u));
                sl.SetWorldPose(gx - 3.85, gy, 40.0, 0.0);
                DeployableManager.Register(sl);

                var c20 = new IsoContainerDeployable(IsoContainerDeployable.BuildWeenie(IsoContainerDeployable.Wcid20ft), new ObjectGuid(0x75007302u));
                c20.SetWorldPose(gx, gy, 40.0, 0.0);
                DeployableManager.Register(c20);

                var jack = new PalletJackDeployable(new Vector3((float)gx, (float)(gy - 3.2), 40.0f), 0f, player);
                DeployableManager.Register(jack);
                Assert.IsTrue(jack.TryGrab(player, out _));

                // Mounted-on-trailer container blocks pallet jack entry & slot load
                Assert.IsTrue(sl.TryMountContainer(c20, 0, out _));
                c20.SetDoorProgress(1.0f);
                Assert.IsFalse(jack.TryLoadContainerSlot(player, c20.Guid.Full, 0, 0, out _));
                jack.SetWorldPose(c20.Position.X, c20.Position.Y, 40.0, 0.0);
                var onMountedPos = Vehicle.ToPosition(c20.Position.X, c20.Position.Y, c20.Position.Z + 0.162, Quaternion.Identity);
                Assert.IsFalse(jack.ApplyPoseUpdate(player, onMountedPos.Cell, onMountedPos.Pos, 0f, 0f, out var mountedErr), mountedErr);
                StringAssert.Contains(mountedErr, "Offload", StringComparison.OrdinalIgnoreCase);

                // Unmount to ground
                Assert.IsTrue(sl.UnmountContainer(out _, snapToGround: true));
                Assert.AreEqual(40.0, c20.Position.Z, 1e-3);
                double cx = c20.Position.X;
                double cy = c20.Position.Y;

                // Pick partial-state SAM (Ammo=2), Generator (Fuel=42.5s), Battery (Energy=250kJ) and load into container
                var sam = new MissileTurretDeployable(MissileTurretDeployable.BuildWeenie(), new ObjectGuid(0x75007310u))
                {
                    Location = Vehicle.ToPosition(cx, cy - 4.0, 40.0, Quaternion.Identity),
                    AmmoRemaining = 2,
                };
                sam.SetStowed(true);
                DeployableManager.Register(sam);

                var gen = new PowerGeneratorDeployable(PowerGeneratorDeployable.BuildWeenie(), new ObjectGuid(0x75007311u))
                {
                    Location = Vehicle.ToPosition(cx + 0.5, cy - 4.0, 40.0, Quaternion.Identity),
                    FuelSecondsRemaining = 42.5,
                };
                gen.SetStowed(true);
                DeployableManager.Register(gen);

                var bat = new BatteryDeployable(BatteryDeployable.BuildWeenie(), new ObjectGuid(0x75007312u))
                {
                    Location = Vehicle.ToPosition(cx - 0.5, cy - 4.0, 40.0, Quaternion.Identity),
                    CapacitorJoules = 250000.0f,
                };
                bat.SetStowed(true);
                DeployableManager.Register(bat);

                // Move jack to ground units, pick & load SAM into deepest slot 0, Gen into slot 9, Battery into slot 8 (blocks slot 0!)
                void MoveJack(double tx, double ty, double tz)
                {
                    var p = Vehicle.ToPosition(tx, ty, tz, Quaternion.Identity);
                    jack.SetWorldPose(tx, ty, tz, 0.0);
                    player.Location = Vehicle.ToPosition(tx, ty - 0.62, tz, Quaternion.Identity);
                    Assert.IsTrue(jack.ApplyPoseUpdate(player, p.Cell, p.Pos, 0f, 0f, out var mErr), mErr);
                }

                MoveJack(cx, cy - 4.0, 40.0);
                Assert.IsTrue(jack.TryPickGroundDeployable(player, sam.Guid.Full, out var e1), e1);
                MoveJack(cx - 0.575, cy + 2.320, 40.162);
                Assert.IsTrue(jack.TryLoadContainerSlot(player, c20.Guid.Full, 0, 0, out var l1), l1);

                MoveJack(cx + 0.5, cy - 4.0, 40.0);
                Assert.IsTrue(jack.TryPickGroundDeployable(player, gen.Guid.Full, out var e2), e2);
                MoveJack(cx + 0.575, cy - 2.320, 40.162);
                Assert.IsTrue(jack.TryLoadContainerSlot(player, c20.Guid.Full, 9, 0, out var l2), l2);

                MoveJack(cx - 0.5, cy - 4.0, 40.0);
                Assert.AreEqual(PalletSize.Full, bat.Pallet);
                Assert.IsTrue(jack.TryPickGroundDeployable(player, bat.Guid.Full, out var e3), e3);
                Assert.AreEqual(PalletSize.Full, jack.CarriedPalletSize);
                MoveJack(cx - 0.575, cy - 2.320, 40.162);
                Assert.IsFalse(jack.TryLoadContainerSlot(player, c20.Guid.Full, 8, 1, out var subLoadErr), "subSlot != 0 must be rejected");
                StringAssert.Contains(subLoadErr, "sub-slot", StringComparison.OrdinalIgnoreCase);
                Assert.IsTrue(jack.TryLoadContainerSlot(player, c20.Guid.Full, 8, 0, out var l3), l3);

                // Slot 0 is now LIFO-blocked by slot 8 in the left lane!
                MoveJack(cx - 0.575, cy + 2.320, 40.162);
                Assert.IsFalse(jack.TryPickContainerSlot(player, c20.Guid.Full, 0, 0, out var lifoErr));
                StringAssert.Contains(lifoErr, "LIFO");

                // Unload slot 9 (Gen), slot 8 (Bat), then slot 0 (SAM) and drop back onto ground -> state preserved!
                MoveJack(cx + 0.575, cy - 2.320, 40.162);
                Assert.IsTrue(jack.TryPickContainerSlot(player, c20.Guid.Full, 9, 0, out var u1), u1);
                MoveJack(cx, cy - 5.0, 40.0);
                Assert.IsTrue(jack.TryDropToGround(player, out var genOutObj, out var d1, activateOnDrop: true), d1);
                var genOut = genOutObj as PowerGeneratorDeployable;
                Assert.IsNotNull(genOut);
                Assert.AreEqual(42.5, genOut.FuelSecondsRemaining, 1e-4, "FuelSecondsRemaining must survive container round-trip");

                MoveJack(cx - 0.575, cy - 2.320, 40.162);
                Assert.IsFalse(jack.TryPickContainerSlot(player, c20.Guid.Full, 8, 1, out var subPickErr), "subSlot != 0 must be rejected");
                StringAssert.Contains(subPickErr, "sub-slot", StringComparison.OrdinalIgnoreCase);
                Assert.IsTrue(jack.TryPickContainerSlot(player, c20.Guid.Full, 8, 0, out var u2), u2);
                MoveJack(cx - 1.5, cy - 5.0, 40.0);
                Assert.IsTrue(jack.TryDropToGround(player, out var batOutObj, out var d2, activateOnDrop: true), d2);
                var batOut = batOutObj as BatteryDeployable;
                Assert.IsNotNull(batOut);
                Assert.AreEqual(250000.0f, batOut.CapacitorJoules, 1e-2f, "CapacitorJoules must survive container round-trip");

                MoveJack(cx - 0.575, cy + 2.320, 40.162);
                Assert.IsTrue(jack.TryPickContainerSlot(player, c20.Guid.Full, 0, 0, out var u3), u3);
                MoveJack(cx + 1.5, cy - 5.0, 40.0);
                Assert.IsTrue(jack.TryDropToGround(player, out var samOutObj, out var d3, activateOnDrop: true), d3);
                var samOut = samOutObj as MissileTurretDeployable;
                Assert.IsNotNull(samOut);
                Assert.AreEqual((ushort)2, samOut.AmmoRemaining, "AmmoRemaining must survive container round-trip");

                // RadarStation (4000002) stow & ground pick/drop symmetry
                var radar = new RadarStation(RadarStation.BuildWeenie(null, player), new ObjectGuid(0x75007399u), null, player)
                {
                    Location = Vehicle.ToPosition(cx - 1.5, cy - 5.0, 40.0, Quaternion.Identity)
                };
                AirDefenseManager.RegisterStation(radar);
                MoveJack(cx - 1.5, cy - 5.0, 40.0);
                Assert.IsFalse(jack.TryPickGroundDeployable(player, radar.Guid.Full, out _), "active radar station must be stowed before pickup");
                Assert.IsTrue(VehicleManager.HandlePalletJackAction(player, new VehiclePalletJackAction
                {
                    Action = (byte)PalletJackActionKind.ToggleDeployableStow,
                    TargetGuid = radar.Guid.Full,
                }, out _));
                Assert.IsTrue(jack.TryPickGroundDeployable(player, radar.Guid.Full, out var rErr), rErr);
                Assert.AreEqual(RadarStation.RadarWeenieClassId, jack.CarriedWcid);
                Assert.IsTrue(jack.TryDropToGround(player, out var rOut, out var rdErr), rdErr);
                Assert.IsInstanceOfType(rOut, typeof(RadarStation));

                // EnterWorld failure during TryDropToGround does NOT lose CarriedWcid
                MoveJack(cx - 1.5, cy - 5.0, 40.0);
                Assert.IsTrue(batOut.SetStowed(true));
                Assert.IsTrue(jack.TryPickGroundDeployable(player, batOut.Guid.Full, out _));
                DeployableManager.EnterWorldOverrideForTesting = _ => false;
                Assert.IsFalse(jack.TryDropToGround(player, out _, out _));
                Assert.AreEqual(BatteryDeployable.BatteryWeenieClassId, jack.CarriedWcid, "CarriedWcid must not be lost if EnterWorld fails");

                // 0x0910 wire action + @palletjack list
                DrainVehicleMessages(session);
                VehicleCommands.HandlePalletJack(session, "list");
                VehicleManager.HandlePalletJackAction(session, new VehiclePalletJackAction
                {
                    PalletJackGuid = jack.Guid.Full,
                    Action = (byte)PalletJackActionKind.Release,
                });
                var evs = DrainVehicleMessages(session).OfType<VehicleEventMsg>().ToList();
                Assert.IsTrue(evs.Any(e => e.Kind == (uint)VehicleEventKind.PalletJackEvent));
            }
            finally
            {
                UnregisterOnlinePlayer(player.Guid.Full);
                if (hadPrev) grids[gridKey] = prevGrid;
                else grids.TryRemove(gridKey, out _);
            }
        }

        [TestMethod]
        public void ToggleDeployableStowTargetZeroIgnoresNonPalletDeployables()
        {
            double gx = 16 * 192.0 + 70.0;
            double gy = 16 * 192.0 + 70.0;
            var player = CreateTestPlayer(0x50007401u, gx, gy, 40.0);
            RegisterOnlinePlayer(player);

            try
            {
                // Place a PalletJack (0.5m) and an IsoContainer (1.0m) closer to the player than the turret (2.5m).
                var nearbyJack = new PalletJackDeployable(new Vector3((float)gx, (float)(gy + 0.5), 40.0f), 0f, player);
                DeployableManager.Register(nearbyJack);

                var nearbyContainer = new IsoContainerDeployable(IsoContainerDeployable.BuildWeenie(IsoContainerDeployable.Wcid20ft), new ObjectGuid(0x75007402u));
                nearbyContainer.SetWorldPose(gx + 1.0, gy, 40.0, 0.0);
                DeployableManager.Register(nearbyContainer);

                var turret = new MissileTurretDeployable(MissileTurretDeployable.BuildWeenie(), new ObjectGuid(0x75007403u))
                {
                    Location = Vehicle.ToPosition(gx, gy + 2.5, 40.0, Quaternion.Identity),
                };
                DeployableManager.Register(turret);

                Assert.IsFalse(turret.IsStowed);
                Assert.IsTrue(VehicleManager.HandlePalletJackAction(player, new VehiclePalletJackAction
                {
                    Action = (byte)PalletJackActionKind.ToggleDeployableStow,
                    TargetGuid = 0,
                }, out var err), err);
                Assert.IsTrue(turret.IsStowed, "TargetGuid == 0 must skip PalletJack/IsoContainer and stow nearby turret");

                Assert.IsTrue(VehicleManager.HandlePalletJackAction(player, new VehiclePalletJackAction
                {
                    Action = (byte)PalletJackActionKind.ToggleDeployableStow,
                    TargetGuid = 0,
                }, out var err2), err2);
                Assert.IsFalse(turret.IsStowed, "Second TargetGuid == 0 toggle must unstow the stowed turret");
            }
            finally
            {
                UnregisterOnlinePlayer(player.Guid.Full);
            }
        }

        [TestMethod]
        public void MicroGridTickClearsConsumerPoweredFlagWhenGeneratorStowed()
        {
            double x = 3500.0, y = 4500.0, z = 40.0;
            var flux = new FluxPodDeployable(FluxPodDeployable.BuildWeenie(), new ObjectGuid(0x75007501u))
            {
                Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity),
            };
            var gen = new PowerGeneratorDeployable(PowerGeneratorDeployable.BuildWeenie(), new ObjectGuid(0x75007502u))
            {
                Location = Vehicle.ToPosition(x + 2.0, y, z, Quaternion.Identity),
                FuelSecondsRemaining = 120.0,
            };
            var turret = new MissileTurretDeployable(MissileTurretDeployable.BuildWeenie(), new ObjectGuid(0x75007503u))
            {
                Location = Vehicle.ToPosition(x + 4.0, y, z, Quaternion.Identity),
            };

            flux.Grid.Register(gen);
            flux.Grid.Register(turret);
            flux.Grid.Tick(0.1f);
            Assert.IsTrue((turret.OnlineFlags & DeployableOnlineFlags.Powered) != 0, "Turret powered while generator active");
            Assert.IsTrue((turret.OnlineFlags & DeployableOnlineFlags.InFluxRange) != 0, "Turret in flux range");

            Assert.IsTrue(gen.SetStowed(true));
            flux.Grid.Tick(0.1f);
            Assert.IsTrue((turret.OnlineFlags & DeployableOnlineFlags.Powered) == 0, "Turret unpowered after generator stowed");
        }

        [TestMethod]
        public void RotatedContainerSlot20AndProbeWalkableSupportMatchForwardAxis()
        {
            double cx = 3500.0, cy = 4500.0, cz = 40.0;
            double heading = Math.PI / 4.0; // 45 deg CW from North
            var box = new IsoContainerDeployable(IsoContainerDeployable.BuildWeenie(IsoContainerDeployable.Wcid40ft), new ObjectGuid(0x75007601u));
            box.SetWorldPose(cx, cy, cz, heading);
            box.SetDoorProgress(1.0f);
            DeployableManager.Register(box);

            // Slot 19 rear-right bay in container local coordinates: lx = +0.575, ly = -5.310
            Assert.IsTrue(ContainerLogistics.ResolveSpec(DeployableKind.IsoContainer40, out _, out var slotDefs));
            var slot19 = ContainerLogistics.GetSlotSubBox(in slotDefs[19], PalletSize.Full, 0);
            var (wxOff, wyOff, _) = TrailerKinematics.RotateByOrientation(heading, 0.0, 0.0, slot19.X, slot19.Y, 0.0);
            double jx = cx + wxOff;
            double jy = cy + wyOff;

            var sup = box.ProbeWalkableSupport((float)jx, (float)jy, (float)(cz + box.FloorZ));
            Assert.IsTrue(sup.Found, "ProbeWalkableSupport must hit interior floor at rotated 45 deg heading");
            Assert.AreEqual(cz + box.FloorZ, sup.DeckZ, 1e-3);

            var player = CreateTestPlayer(0x50007602u, jx, jy, cz + box.FloorZ);
            RegisterOnlinePlayer(player);
            try
            {
                var pj = new PalletJackDeployable(new Vector3((float)jx, (float)jy, (float)(cz + box.FloorZ)), (float)heading);
                DeployableManager.Register(pj);
                Assert.IsTrue(pj.TryGrab(player, out var gErr), gErr);
                pj.CarriedWcid = 4000014;
                pj.CarriedPalletSize = PalletSize.Full;
                Assert.IsTrue(pj.TryLoadContainerSlot(player, box.Guid.Full, 19, 0, out var lErr), lErr);
            }
            finally
            {
                UnregisterOnlinePlayer(player.Guid.Full);
            }
        }

        [TestMethod]
        public void PalletJackRapidBurstPoseSpeedCapAndRemoteRadarBypass()
        {
            double x = 3520.0, y = 4520.0, z = 40.0;
            VehicleColliderCache.BridgeSupportOverride = (_, _, _) => new BridgeSupport { Found = true, DeckZ = z, Nz = 1.0 };

            var player = CreateTestPlayer(0x50007701u, x, y, z);
            RegisterOnlinePlayer(player);
            try
            {
                var jack = new PalletJackDeployable(new Vector3((float)x, (float)y, (float)z), 0f, player);
                DeployableManager.Register(jack);
                Assert.IsTrue(jack.TryGrab(player, out _));

                // 1) Leaky-bucket cap: 100-packet 1ms burst of +0.44m each must cap total distance <= ~1.82m (not 44m)
                var t = DateTime.UtcNow;
                int accepted = 0;
                double curX = x;
                for (int i = 0; i < 100; i++)
                {
                    t = t.AddMilliseconds(1);
                    var nextPos = Vehicle.ToPosition(curX + 0.44, y, z, Quaternion.Identity);
                    if (jack.ApplyPoseUpdate(player, nextPos.Cell, nextPos.Pos, 0f, 0f, out _, t))
                    {
                        accepted++;
                        curX += 0.44;
                    }
                }
                Assert.IsTrue(accepted <= 4, $"1ms burst must be capped by leaky bucket (accepted={accepted})");
                Assert.IsTrue(jack.GlobalPosition.X - x <= 2.0, "Total burst displacement must stay within budget");

                // Wait 1s for bucket refill, then legitimate 15 Hz driving (2.2 m/s -> ~0.147 m per 66ms) must succeed continuously
                t = t.AddSeconds(1);
                for (int i = 0; i < 20; i++)
                {
                    t = t.AddMilliseconds(66);
                    var stepPos = Vehicle.ToPosition(jack.GlobalPosition.X + 0.145, y, z, Quaternion.Identity);
                    Assert.IsTrue(jack.ApplyPoseUpdate(player, stepPos.Cell, stepPos.Pos, 0f, 0f, out var driveErr, t), driveErr);
                }

                // 2) Remote RadarStation (707m away) must be rejected by both ToggleDeployableStow and TryPickGroundDeployable
                var farRadar = new RadarStation(RadarStation.BuildWeenie(null, player), new ObjectGuid(0x75007799u), null, player)
                {
                    Location = Vehicle.ToPosition(x + 500.0, y + 500.0, z, Quaternion.Identity),
                    IsActive = true,
                };
                AirDefenseManager.RegisterStation(farRadar);

                Assert.IsFalse(VehicleManager.HandlePalletJackAction(player, new VehiclePalletJackAction
                {
                    Action = (byte)PalletJackActionKind.ToggleDeployableStow,
                    TargetGuid = farRadar.Guid.Full,
                }, out var stowFarErr));
                StringAssert.Contains(stowFarErr, "4.5 m");

                farRadar.IsActive = false;
                Assert.IsFalse(jack.TryPickGroundDeployable(player, farRadar.Guid.Full, out var pickFarErr));
                StringAssert.Contains(pickFarErr, "1.6 m");
            }
            finally
            {
                UnregisterOnlinePlayer(player.Guid.Full);
            }
        }

        [TestMethod]
        public void DropToGroundRejectsInsideContainerAndSteepCliff()
        {
            const int lbX = 17, lbY = 23;
            uint gridKey = ((uint)lbX << 24) | ((uint)lbY << 16);
            var gridsField = typeof(VehicleTerrain).GetField("grids", BindingFlags.Static | BindingFlags.NonPublic);
            var grids = (ConcurrentDictionary<uint, LandblockGrid>)gridsField?.GetValue(null);
            bool hadPrev = grids.TryGetValue(gridKey, out var prevGrid);

            double cx = lbX * 192.0 + 60.0, cy = lbY * 192.0 + 60.0, cz = 40.0;
            var flat40 = new float[81];
            Array.Fill(flat40, 40.0f);
            grids[gridKey] = new LandblockGrid { Heights = flat40 };

            var player = CreateTestPlayer(0x50007801u, cx, cy - 4.0, cz);
            RegisterOnlinePlayer(player);
            try
            {
                var box = new IsoContainerDeployable(IsoContainerDeployable.BuildWeenie(IsoContainerDeployable.Wcid20ft), new ObjectGuid(0x75007801u));
                box.SetWorldPose(cx, cy, cz, 0.0);
                box.SetDoorProgress(1.0f);
                DeployableManager.Register(box);

                // Stand just outside ramp (ramp ends at -3.879); dropX/Y = +0.65m ahead lands ON the ramp!
                var jack = new PalletJackDeployable(new Vector3((float)cx, (float)(cy - 4.10), (float)cz), 0f, player);
                DeployableManager.Register(jack);
                Assert.IsTrue(jack.TryGrab(player, out _));
                jack.CarriedWcid = 4000010;
                jack.CarriedPalletSize = PalletSize.Full;

                Assert.IsFalse(jack.TryDropToGround(player, out _, out var rampDropErr));
                StringAssert.Contains(rampDropErr, "ground", StringComparison.OrdinalIgnoreCase);

                // Steep 51-deg cliff terrain (tan(51 deg) * 24m = 29.64m per 24m cell) must reject drop
                var cliff = new float[81];
                for (int ix = 0; ix < 9; ix++)
                    for (int iy = 0; iy < 9; iy++)
                        cliff[ix * 9 + iy] = 40.0f + ix * 30.0f;
                grids[gridKey] = new LandblockGrid { Heights = cliff };

                jack.SetWorldPose(cx + 20.0, cy + 20.0, VehicleTerrain.HeightAt((float)(cx + 20.0), (float)(cy + 20.0)), 0.0);
                Assert.IsFalse(jack.TryDropToGround(player, out _, out var cliffErr));
                StringAssert.Contains(cliffErr, "steep", StringComparison.OrdinalIgnoreCase);

                // Gentle 10-deg terrain (tan(10 deg) * 24m = 4.23m per 24m cell) must allow drop
                var gentle = new float[81];
                for (int ix = 0; ix < 9; ix++)
                    for (int iy = 0; iy < 9; iy++)
                        gentle[ix * 9 + iy] = 40.0f + ix * 4.2f;
                grids[gridKey] = new LandblockGrid { Heights = gentle };

                double dropSpotZ = VehicleTerrain.HeightAt((float)(cx + 20.0), (float)(cy + 20.0));
                jack.SetWorldPose(cx + 20.0, cy + 20.0, dropSpotZ, 0.0);
                Assert.IsTrue(jack.TryDropToGround(player, out var spawnedOk, out var okErr), okErr);
                Assert.IsNotNull(spawnedOk);
            }
            finally
            {
                UnregisterOnlinePlayer(player.Guid.Full);
                if (hadPrev) grids[gridKey] = prevGrid;
                else grids.TryRemove(gridKey, out _);
            }
        }

        [TestMethod]
        public void RotatedContainerRampNormalMatchesWorldAxis()
        {
            double cx = 3600.0, cy = 4600.0, cz = 40.0;
            // Heading = +pi/2 (+90 deg CW): local -Y (ramp extending backward) points toward world -X,
            // so upward/outward ramp normal must point in world -X (Nx < 0, Ny ~ 0)
            var box = new IsoContainerDeployable(IsoContainerDeployable.BuildWeenie(IsoContainerDeployable.Wcid20ft), new ObjectGuid(0x75007901u));
            box.SetWorldPose(cx, cy, cz, Math.PI * 0.5);
            box.SetDoorProgress(1.0f);

            float rampMidLocalY = -(box.ExternalDimensions.Y * 0.5f + 0.425f);
            float worldX = (float)(cx + rampMidLocalY * Math.Sin(Math.PI * 0.5));
            float worldY = (float)(cy + rampMidLocalY * Math.Cos(Math.PI * 0.5));
            var sup = box.ProbeWalkableSupport(worldX, worldY, (float)(cz + 0.08));
            Assert.IsTrue(sup.Found, "ProbeWalkableSupport must hit rotated ramp");
            Assert.IsTrue(sup.Nx < -0.15, $"Expected Nx < 0 on +90deg ramp extending -X, got {sup.Nx}");
            Assert.AreEqual(0.0, sup.Ny, 1e-4);
            Assert.IsTrue(sup.Nz > 0.9);
        }

        [TestMethod]
        public void PalletJackDestroyReleasesNonDeployerOperator()
        {
            double x = 3620.0, y = 4620.0, z = 40.0;
            var deployer = CreateTestPlayer(0x50007A01u, x + 30.0, y, z);
            var op = CreateTestPlayer(0x50007A02u, x + 1.0, y, z);
            var opSession = CreateSessionWithCapture(op);
            RegisterOnlinePlayer(deployer);
            RegisterOnlinePlayer(op);

            try
            {
                var jack = new PalletJackDeployable(new Vector3((float)x, (float)y, (float)z), 0f, deployer);
                DeployableManager.Register(jack);
                Assert.IsTrue(jack.TryGrab(op, out _));
                Assert.AreEqual(op.Guid.Full, jack.OperatorPlayerGuid);

                DrainVehicleMessages(opSession);
                jack.Destroy(true, false);

                Assert.AreEqual(0u, jack.OperatorPlayerGuid);
                var msgs = DrainVehicleMessages(opSession).OfType<VehiclePalletJackStateMsg>().ToList();
                Assert.IsTrue(msgs.Any(m => m.PalletJackGuid == jack.Guid.Full && m.OperatorGuid == 0),
                    "Non-deployer operator must receive PalletJackState(OperatorGuid=0) when jack is destroyed");
            }
            finally
            {
                UnregisterOnlinePlayer(deployer.Guid.Full);
                UnregisterOnlinePlayer(op.Guid.Full);
            }
        }

        [TestMethod]
        public void GrabReleaseBurstLoopRespectsPersistentLeakyBucket()
        {
            double x = 3650.0, y = 4650.0, z = 40.0;
            VehicleColliderCache.BridgeSupportOverride = (_, _, _) => new BridgeSupport { Found = true, DeckZ = z, Nz = 1.0 };

            var player = CreateTestPlayer(0x50007B01u, x, y, z);
            RegisterOnlinePlayer(player);
            try
            {
                var jack = new PalletJackDeployable(new Vector3((float)x, (float)y, (float)z), 0f, player);
                DeployableManager.Register(jack);

                var t = DateTime.UtcNow;
                int accepted = 0;
                double curX = x;
                for (int i = 0; i < 50; i++)
                {
                    Assert.IsTrue(jack.TryGrab(player, out var gErr), gErr);
                    t = t.AddMilliseconds(1);
                    var nextPos = Vehicle.ToPosition(curX + 1.49, y, z, Quaternion.Identity);
                    if (jack.ApplyPoseUpdate(player, nextPos.Cell, nextPos.Pos, 0f, 0f, out _, t))
                    {
                        accepted++;
                        curX += 1.49;
                        player.Location = Vehicle.ToPosition(curX - 0.62, y, z, Quaternion.Identity);
                    }
                    Assert.IsTrue(jack.Release(player, out var rErr), rErr);
                }

                Assert.AreEqual(1, accepted, $"Grab->Move(+1.49m)->Release loop must not bypass 3.2 m/s bucket (accepted={accepted})");
                Assert.IsTrue(jack.GlobalPosition.X - x <= 1.55, $"Jack displacement must stay <= 1.55m, got {jack.GlobalPosition.X - x:0.00}m");

                // After real wall-clock idle > 0.5s, re-grabbing refills bucket cleanly for normal operation
                Thread.Sleep(550);
                Assert.IsTrue(jack.TryGrab(player, out var gErr2), gErr2);
                var afterIdle = Vehicle.ToPosition(curX + 1.20, y, z, Quaternion.Identity);
                Assert.IsTrue(jack.ApplyPoseUpdate(player, afterIdle.Cell, afterIdle.Pos, 0f, 0f, out var idleErr), idleErr);
            }
            finally
            {
                UnregisterOnlinePlayer(player.Guid.Full);
            }
        }

        [TestMethod]
        public void CargoPackRejectsAfterRadarPickedByPalletJackOrPackedByContainer_NoDuplication()
        {
            double x = 3680.0, y = 4680.0, z = 40.0;
            var player = CreateTestPlayer(0x50007C01u, x, y - 1.6, z);
            RegisterOnlinePlayer(player);
            try
            {
                var p = VehicleProfile.JeepMb();
                p.CargoWcid = RadarStation.RadarWeenieClassId;
                p.Parts.Add(new VehiclePartDef { Offset = new Vector3(0.0f, -1.05f, 0.90f) });
                p.PartRoles.Add(VehiclePartRole.Cargo);
                var jeep = new Vehicle(Vehicle.BuildWeenie(p), new ObjectGuid(0x75007C01u), p)
                {
                    Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity),
                    CargoLoaded = true,
                };
                jeep.State.X = x;
                jeep.State.Y = y;
                jeep.State.Z = z;
                VehicleManager.RegisterForTesting(jeep);
                _registeredVehicles.Add(jeep.Guid.Full);
                VehicleManager.ClearSeatedForTesting(player);

                // 1) Deploy RadarStation from Jeep, then pick it up with a Pallet Jack
                Assert.IsTrue(VehicleManager.HandleCargo(player, new VehicleCargo { Vehicle = jeep.Guid.Full, Action = VehicleCargo.ActionDeploy }));
                Assert.IsFalse(jeep.CargoLoaded);
                var radar1 = jeep.DeployedRadar;
                Assert.IsNotNull(radar1);

                var (rx, ry, rz) = Vehicle.ToGlobal(radar1.Location);
                var jack = new PalletJackDeployable(new Vector3((float)rx, (float)ry, (float)rz), 0f, player);
                DeployableManager.Register(jack);
                radar1.IsActive = false;
                Assert.IsTrue(jack.TryGrab(player, out var gErr), gErr);
                Assert.IsTrue(jack.TryPickGroundDeployable(player, 0, out var pickErr), pickErr);
                Assert.AreEqual(RadarStation.RadarWeenieClassId, jack.CarriedWcid);
                Assert.IsTrue(radar1.IsDestroyed);
                Assert.IsNull(jeep.DeployedRadar, "Picking up RadarStation via pallet jack must clear parent vehicle DeployedRadar");

                Assert.IsFalse(VehicleManager.HandleCargo(player, new VehicleCargo { Vehicle = jeep.Guid.Full, Action = VehicleCargo.ActionPack }),
                    "ActionPack must reject after RadarStation was picked up by pallet jack (no duplication)");
                Assert.IsFalse(jeep.CargoLoaded);

                // 2) Reload Jeep cargo, deploy a second RadarStation, pack it into an ISO Container
                jeep.CargoLoaded = true;
                Assert.IsTrue(VehicleManager.HandleCargo(player, new VehicleCargo { Vehicle = jeep.Guid.Full, Action = VehicleCargo.ActionDeploy }));
                var radar2 = jeep.DeployedRadar;
                Assert.IsNotNull(radar2);

                var container = new IsoContainerDeployable(IsoContainerDeployable.BuildWeenie(IsoContainerDeployable.Wcid20ft), new ObjectGuid(0x75007C02u), null, player);
                container.SetWorldPose(rx + 2.0, ry, rz, 0.0);
                container.SetDoorProgress(1.0f);
                DeployableManager.Register(container);

                Assert.IsTrue(container.TryPackDeployable(radar2.Guid.Full), "ISO container must pack deployed RadarStation");
                Assert.IsTrue(radar2.IsDestroyed);
                Assert.IsNull(jeep.DeployedRadar, "Packing RadarStation into ISO container must clear parent vehicle DeployedRadar");
                Assert.AreEqual(RadarStation.RadarWeenieClassId, container.Slots[0].OccupiedWcids[0]);

                Assert.IsFalse(VehicleManager.HandleCargo(player, new VehicleCargo { Vehicle = jeep.Guid.Full, Action = VehicleCargo.ActionPack }),
                    "ActionPack must reject after RadarStation was packed into ISO container (no duplication)");
                Assert.IsFalse(jeep.CargoLoaded);
            }
            finally
            {
                UnregisterOnlinePlayer(player.Guid.Full);
            }
        }
    }
}
