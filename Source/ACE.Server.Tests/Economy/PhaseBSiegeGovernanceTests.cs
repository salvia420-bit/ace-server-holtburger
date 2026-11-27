using System;
using System.Collections.Generic;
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
using ACE.Server.Command.Handlers;
using ACE.Server.Economy;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages;
using ACE.Server.Network.Sequence;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.AirDefense;
using ACE.Server.Vehicles.Deployables;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests.Economy
{
    [TestClass]
    public class PhaseBSiegeGovernanceTests
    {
        private uint _nextGuid = 0x73000001u;

        [TestInitialize]
        public void Init()
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            TownEconomyManager.EnabledOverride = true;
            TownEconomyManager.ResetForTesting();
            SiegeManager.ResetForTesting();
            DeployableManager.Clear();
            AirDefenseManager.ClearStations();
            RadarIff.ResetPolicies();
            VehicleColliderCache.BridgeSupportOverride = null;
            DeployableManager.EnterWorldOverrideForTesting = _ => true;
        }

        [TestCleanup]
        public void Cleanup()
        {
            VehicleColliderCache.BridgeSupportOverride = null;
            DeployableManager.Clear();
            AirDefenseManager.ClearStations();
            RadarIff.ResetPolicies();
            SiegeManager.ResetForTesting();
            TownEconomyManager.EnabledOverride = null;
            TownEconomyManager.ResetForTesting();
        }

        private uint AllocGuid() => _nextGuid++;

        private Player CreateTestPlayer(uint guid, uint cellId, double x, double y, double z, uint monarchId = 0, uint? patronId = null, string name = null)
        {
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
            typeof(WorldObject).GetField("<Guid>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new ObjectGuid(guid));

            var biota = new Biota
            {
                Id = guid,
                WeenieClassId = 1,
                WeenieType = WeenieType.Creature,
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesDID = new Dictionary<PropertyDataId, uint>(),
                PropertiesString = new Dictionary<PropertyString, string>
                {
                    [PropertyString.Name] = name ?? $"Player_{guid}"
                },
                PropertiesPosition = new Dictionary<PositionType, PropertiesPosition>(),
            };
            typeof(WorldObject).GetField("<Biota>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, biota);
            typeof(WorldObject).GetField("ephemeralPositions", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("positionCache", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("BiotaDatabaseLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(player, new ReaderWriterLockSlim());

            if (monarchId != 0)
                player.MonarchId = monarchId;
            if (patronId.HasValue)
                player.PatronId = patronId.Value;

            player.Location = new Position(cellId, (float)x, (float)y, (float)z, 0, 0, 0, 1);
            return player;
        }

        private Vendor CreateTestVendor(uint wcid, uint cellId, string name = "Test Vendor")
        {
            var guid = AllocGuid();
            var vendor = (Vendor)RuntimeHelpers.GetUninitializedObject(typeof(Vendor));
            var biota = new Biota
            {
                Id = guid,
                WeenieClassId = wcid,
                WeenieType = WeenieType.Vendor,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.MerchandiseItemTypes] = (int)(ItemType.MeleeWeapon | ItemType.PromissoryNote | ItemType.Armor | ItemType.Gem | ItemType.Food | ItemType.Misc),
                    [PropertyInt.MerchandiseMinValue] = 0,
                    [PropertyInt.MerchandiseMaxValue] = 1_000_000,
                },
                PropertiesFloat = new Dictionary<PropertyFloat, double>
                {
                    [PropertyFloat.BuyPrice] = 0.5,
                    [PropertyFloat.SellPrice] = 1.0,
                },
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesDID = new Dictionary<PropertyDataId, uint>(),
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = name },
                PropertiesPosition = new Dictionary<PositionType, PropertiesPosition>(),
            };

            typeof(WorldObject).GetField("<Guid>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(vendor, new ObjectGuid(guid));
            typeof(WorldObject).GetField("<Biota>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(vendor, biota);
            typeof(WorldObject).GetField("ephemeralPositions", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(vendor, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("positionCache", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(vendor, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("BiotaDatabaseLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(vendor, new ReaderWriterLockSlim());
            vendor.Location = new Position(cellId, 50f, 50f, 10f, 0, 0, 0, 1);

            typeof(Vendor).GetField("DefaultItemsForSale", BindingFlags.Instance | BindingFlags.Public)?.SetValue(vendor, new Dictionary<ObjectGuid, WorldObject>());
            typeof(Vendor).GetField("UniqueItemsForSale", BindingFlags.Instance | BindingFlags.Public)?.SetValue(vendor, new Dictionary<ObjectGuid, WorldObject>());
            return vendor;
        }

        private WorldObject CreateSimpleItem(uint wcid, string name, int value, ItemType itemType = ItemType.Misc, int maxStack = 100, int stack = 1)
        {
            var guid = AllocGuid();
            var wo = new GenericObject(new Biota
            {
                Id = guid,
                WeenieClassId = wcid,
                WeenieType = WeenieType.Generic,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.ItemType] = (int)itemType,
                    [PropertyInt.Value] = value * stack,
                    [PropertyInt.StackUnitValue] = value,
                    [PropertyInt.MaxStackSize] = maxStack,
                    [PropertyInt.StackSize] = stack,
                    [PropertyInt.EncumbranceVal] = 1,
                },
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = name },
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesDID = new Dictionary<PropertyDataId, uint>(),
                PropertiesPosition = new Dictionary<PositionType, PropertiesPosition>(),
            });
            return wo;
        }

        [TestMethod]
        public void F6_Entities_DeployableKind_PersistenceExclusion_And_ControlRing()
        {
            Assert.IsTrue(Enum.IsDefined(typeof(DeployableKind), 56u));
            Assert.IsTrue(Enum.IsDefined(typeof(DeployableKind), 57u));
            Assert.IsTrue(Enum.IsDefined(typeof(DeployableKind), 58u));
            Assert.AreEqual(DeployableKind.TownControlNode, (DeployableKind)56u);
            Assert.AreEqual(DeployableKind.TownDepotApron, (DeployableKind)57u);
            Assert.AreEqual(DeployableKind.ForwardSiegeBeacon, (DeployableKind)58u);

            Assert.IsTrue(SiegeManager.IsWithinControlRing(0.0f));
            Assert.IsTrue(SiegeManager.IsWithinControlRing(30.0f));
            Assert.IsFalse(SiegeManager.IsWithinControlRing(30.01f));
            Assert.IsFalse(SiegeManager.IsWithinControlRing(-0.1f));
            Assert.IsFalse(SiegeManager.IsWithinControlRing(float.NaN));

            var holtburg = TownRegistry.GetById(1u);
            var pos = Vehicle.ToPosition(holtburg.WorldX, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);

            var tcn = DeployableManager.SpawnDeployable(4000090, pos);
            var depot = DeployableManager.SpawnDeployable(4000091, pos);
            var beacon = DeployableManager.SpawnDeployable(4000092, pos);

            Assert.IsInstanceOfType(tcn, typeof(TownControlNodeDeployable));
            Assert.IsInstanceOfType(depot, typeof(TownDepotDeployable));
            Assert.IsInstanceOfType(beacon, typeof(ForwardSiegeBeaconDeployable));

            Assert.IsFalse(tcn.IsDynamicThatShouldPersistToShard(), "TownControlNode must stay excluded from ace_shard biota persistence");
            Assert.IsFalse(depot.IsDynamicThatShouldPersistToShard(), "TownDepot must stay excluded from ace_shard biota persistence");
            Assert.IsFalse(beacon.IsDynamicThatShouldPersistToShard(), "ForwardSiegeBeacon must stay excluded from ace_shard biota persistence");
        }

        [TestMethod]
        public void F6_Rehydration_DerethAndDericost_IdempotentAndReflectsOwnerFlip()
        {
            // Set Holtburg (Dereth, ID 1) and Vasmora (Dericost, ID 61) owners
            TownEconomyManager.SetTownOwner(1u, 100u, "CONTROLLED");
            TownEconomyManager.SetTownOwner(61u, 200u, "CONTROLLED");

            // 1. Direct EnsureTownEntitiesHydrated for Dereth & Dericost
            var derethHydrated = SiegeManager.EnsureTownEntitiesHydrated(1u);
            var dericostHydrated = SiegeManager.EnsureTownEntitiesHydrated(61u);

            Assert.IsNotNull(derethHydrated);
            Assert.AreNotEqual(0u, derethHydrated.NodeGuid);
            Assert.AreNotEqual(0u, derethHydrated.DepotGuid);

            Assert.IsNotNull(dericostHydrated);
            Assert.AreNotEqual(0u, dericostHydrated.NodeGuid);
            Assert.AreNotEqual(0u, dericostHydrated.DepotGuid);

            var derethNode = DeployableManager.GetDeployable(derethHydrated.NodeGuid) as TownControlNodeDeployable;
            var dericostNode = DeployableManager.GetDeployable(dericostHydrated.NodeGuid) as TownControlNodeDeployable;
            Assert.AreEqual(100u, derethNode.OwnerMonarchId);
            Assert.AreEqual(200u, dericostNode.OwnerMonarchId);

            // Idempotency check: calling again reuses same GUIDs and does not duplicate
            var derethHydrated2 = SiegeManager.EnsureTownEntitiesHydrated(1u);
            Assert.AreEqual(derethHydrated.NodeGuid, derethHydrated2.NodeGuid);
            Assert.AreEqual(derethHydrated.DepotGuid, derethHydrated2.DepotGuid);

            // 2. Verify Dericost Landblock.BringUp() enqueues OnLandblockLoaded even with early Continent == 1 return
            var vasmoraDef = TownRegistry.GetById(61u);
            var lb = (Landblock)RuntimeHelpers.GetUninitializedObject(typeof(Landblock));
            typeof(Landblock).GetField("<Id>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(lb, new LandblockId(vasmoraDef.AnchorLandblock));
            typeof(Landblock).GetField("actionQueue", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(lb, new ActionQueue());
            var physLb = RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Physics.Common.Landblock));
            typeof(ACE.Server.Physics.Common.Landblock).GetField("<ServerObjects>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(physLb, new List<ACE.Server.Physics.PhysicsObj>());
            typeof(Landblock).GetField("<PhysicsLandblock>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(lb, physLb);

            // Destroy existing hydrated Vasmora entities (simulating landblock unload) and flip town owner
            dericostNode.Destroy(false, true);
            DeployableManager.GetDeployable(dericostHydrated.DepotGuid)?.Destroy(false, true);
            TownEconomyManager.SetTownOwner(61u, 300u, "CONTROLLED");

            // Invoke private BringUp() -> enqueues SiegeManager.OnLandblockLoaded(this)
            var bringUp = typeof(Landblock).GetMethod("BringUp", BindingFlags.Instance | BindingFlags.NonPublic);
            bringUp.Invoke(lb, null);
            var aq = (ActionQueue)typeof(Landblock).GetField("actionQueue", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(lb);
            var queueProp = typeof(ActionQueue).GetProperty("Queue", BindingFlags.Instance | BindingFlags.NonPublic);
            var concurrentQueue = (System.Collections.Concurrent.ConcurrentQueue<IAction>)queueProp.GetValue(aq);
            Assert.AreEqual(1, concurrentQueue.Count, "Dericost Landblock.BringUp() must enqueue SiegeManager.OnLandblockLoaded before returning");

            // Simulate re-hydration on reload using EnsureTownEntitiesHydrated
            var rehydratedDericost = SiegeManager.EnsureTownEntitiesHydrated(61u);
            var newNode = DeployableManager.GetDeployable(rehydratedDericost.NodeGuid) as TownControlNodeDeployable;
            Assert.IsNotNull(newNode);
            Assert.AreEqual(300u, newNode.OwnerMonarchId, "Re-hydrated node must reflect updated owner_monarch_id after landblock reload");
        }

        [TestMethod]
        public void F7_Claim_BreachGate_EscrowFreeze_RespectsClearinghouseReserve()
        {
            // 1. UNCLAIMED_COLD -> Charter + 900s claim -> CONTROLLED
            var claimant = CreateTestPlayer(100u, 0xA9B40001u, 50, 50, 10, monarchId: 100u);
            Assert.IsFalse(SiegeManager.TryStartClaim(1u, claimant, hasCharter: false, out _));
            Assert.IsTrue(SiegeManager.TryStartClaim(1u, claimant, hasCharter: true, out _));
            Assert.IsFalse(SiegeManager.AdvanceClaim(1u, 100u, 899.0));
            Assert.AreEqual("UNCLAIMED_COLD", SiegeManager.GetSiegeState(1u).State);
            Assert.IsTrue(SiegeManager.AdvanceClaim(1u, 100u, 1.0));
            Assert.AreEqual("CONTROLLED", SiegeManager.GetSiegeState(1u).State);
            Assert.AreEqual(100u, SiegeManager.GetSiegeState(1u).OwnerMonarchId);

            // 2. Seed treasury with 120,000p including 20,000p ClearinghouseReservePyreals
            var state = TownEconomyManager.GetTownState(1u);
            lock (state.SyncRoot)
            {
                state.Control.TreasuryPyreals = 120_000L;
                state.Control.ClearinghouseReservePyreals = 20_000L;
            }
            // Seed a Trade Note buyer & seller scenario + bounty
            TownEconomyManager.SetProcurementBounty(1u, 5000, "hides", 1000L, 5);
            var vendor = CreateTestVendor(100, 0xA9B40001u);
            var npc = CreateSimpleItem(999, "Collector", 10);
            npc.Location = vendor.Location;
            var trophy = CreateSimpleItem(5000, "Trophy", 10);

            int alertsFired = 0;
            SiegeManager.SiegeAlertRaised += (_, _, _) => alertsFired++;

            // 3. Zero-notice 300s breach gate: at 299s no alert, no escrow freeze; at 300s -> CONTESTED_HOLD + freeze
            SiegeManager.BeginZeroNoticeBreachForTesting(1u, 200u, 120_000L);
            // Restore reserve after BeginZeroNoticeBreachForTesting
            lock (state.SyncRoot) { state.Control.ClearinghouseReservePyreals = 20_000L; }

            var hydrated1 = SiegeManager.EnsureTownEntitiesHydrated(1u);
            var node1 = DeployableManager.GetDeployable(hydrated1.NodeGuid) as TownControlNodeDeployable;
            Assert.IsNotNull(node1);
            var liveAttacker = CreateTestPlayer(200u, 0xA9B40001u, 50, 50, 10, monarchId: 200u);
            liveAttacker.Location = new Position(node1.Location);
            var onlineDict = (Dictionary<uint, Player>)typeof(PlayerManager).GetField("onlinePlayers", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            lock (onlineDict) { onlineDict[liveAttacker.Guid.Full] = liveAttacker; }
            try
            {
                SiegeManager.TickForTesting(299.0);
                var s299 = SiegeManager.GetSiegeState(1u);
                Assert.AreEqual("CONTROLLED", s299.State);
                Assert.AreEqual(0L, s299.EscrowPyreals);
                Assert.AreEqual(0, alertsFired, "Zero advance notice: no alert may fire before 300s breach gate");

                SiegeManager.TickForTesting(1.0);
            }
            finally
            {
                lock (onlineDict) { onlineDict.Remove(liveAttacker.Guid.Full); }
            }
            var s300 = SiegeManager.GetSiegeState(1u);
            Assert.AreEqual("CONTESTED_HOLD", s300.State);
            Assert.AreEqual(100_000L, s300.EscrowPyreals, "Only spendable treasury (120k - 20k reserve = 100k) freezes into escrow");
            Assert.AreEqual(20_000L, s300.TreasuryPyreals, "20k ClearinghouseReservePyreals must remain ring-fenced in TreasuryPyreals");
            Assert.AreEqual(20_000L, s300.ClearinghouseReservePyreals);
            Assert.AreEqual(0L, TownEconomyManager.GetSpendableTreasuryPyreals(1u));
            Assert.AreEqual(1, alertsFired);

            // Non-clearinghouse withdrawals, regular buybacks, and bounty payouts are blocked during CONTESTED_HOLD
            Assert.IsFalse(TownEconomyManager.TryWithdrawFromTownTill(1u, 100L, "rugpull", out _));
            var sword = CreateSimpleItem(1234, "Sword", 100, ItemType.MeleeWeapon, 1, 1);
            Assert.IsFalse(TownEconomyManager.TryExecuteVendorSellToTown(vendor, new Dictionary<uint, WorldObject> { [sword.Guid.Full] = sword }, 50, out _));
            Assert.IsFalse(TownEconomyManager.CanHandleTrophyTurnIn(npc, trophy, out _));

            // Cross-town / Trade Note clearinghouse redemption STILL succeeds using the ring-fenced 20k reserve!
            var note = CreateSimpleItem(2625, "Trade Note (10,000)", 10_000, ItemType.PromissoryNote, 250, 1);
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorSellToTown(vendor, new Dictionary<uint, WorldObject> { [note.Guid.Full] = note }, 10_000, out var noteErr), noteErr);
            Assert.AreEqual(10_000L, TownEconomyManager.GetTreasuryPyreals(1u));
            Assert.AreEqual(10_000L, TownEconomyManager.GetClearinghouseReservePyreals(1u));
        }

        [TestMethod]
        public void F7_OriginProvenance_PreservedAcrossContainerTrailerPalletJack_And_DistanceValidated()
        {
            // Holtburg (Town 1) anchor is at 0xA9B4 (lbX=169, lbY=180) -> ~ (32532, 34567).
            // Origin at Holtburg itself (0xA9B40000) is ~95m (< 1,500m) -> MUST FAIL.
            // Origin at 0xB2B40000 (lbX=178 = +9 LBs east = +1,728m) is >= 1,500m -> MUST PASS!
            uint nearOrigin = SiegeManager.PackOriginLandblockId(new LandblockId(0xA9B40001u));
            uint farOrigin = SiegeManager.PackOriginLandblockId(new LandblockId(0xB2B40001u));

            Assert.IsFalse(SiegeManager.HasValidSupplyProvenance(0u, 1u), "0 origin must be rejected");
            Assert.IsFalse(SiegeManager.HasValidSupplyProvenance(nearOrigin, 1u), "Local Holtburg origin (< 1,500m) must be rejected");
            Assert.IsTrue(SiegeManager.HasValidSupplyProvenance(farOrigin, 1u), ">= 1,500m origin must be accepted");

            // Spawn a unit at the far origin (0xB2B40001u), pack into an ISO container, mount on SemiTrailer,
            // unmount at Holtburg, unload with PalletJack, drop to ground, and deliver to ForwardSiegeBeacon!
            var farDefPos = new Position(0xB2B40001u, 96f, 96f, 10f, 0, 0, 0, 1);
            var supplyPallet = DeployableManager.SpawnDeployable(PowerGeneratorDeployable.PowerGeneratorWeenieClassId, farDefPos);
            Assert.AreEqual(farOrigin, supplyPallet.OriginLandblockId);

            var container = (IsoContainerDeployable)DeployableManager.SpawnDeployable(IsoContainerDeployable.Wcid20ft, farDefPos);
            container.SetDoorProgress(1.0f);
            Assert.IsTrue(container.TryPackDeployable(supplyPallet.Guid.Full));

            var trailer = (SemiTrailerDeployable)DeployableManager.SpawnDeployable(SemiTrailerDeployable.WcidChassis20, farDefPos);
            Assert.IsTrue(trailer.TryMountContainer(container, 0, out var mountErr), mountErr);

            // Move trailer to Holtburg (inside 1,500m of town!) and unmount
            var holtburg = TownRegistry.GetById(1u);
            trailer.SetWorldPose(holtburg.WorldX, holtburg.WorldY, holtburg.WorldZ, 0f);
            trailer.SyncMountedContainerPose(container);
            Assert.IsTrue(trailer.UnmountContainer(out var unmountErr, snapToGround: false), unmountErr);
            container.SetDoorProgress(1.0f);

            // Unload with PalletJack at Holtburg and drop to ground — origin must STILL be farOrigin!
            var player = CreateTestPlayer(200u, 0xA9B40001u, 50, 50, 10, monarchId: 200u);
            player.Location = Vehicle.ToPosition(container.Position.X, container.Position.Y, container.Position.Z, Quaternion.Identity);
            var jack = (PalletJackDeployable)DeployableManager.SpawnDeployable(PalletJackDeployable.WcidPalletJack, container.Location, player);
            jack.SetWorldPose(container.Position.X, container.Position.Y, container.Position.Z, container.HeadingRad);
            // Position jack near Bay 0
            var slot0 = ContainerLogistics.PinwheelSlots20[0];
            jack.SetWorldPose(container.Position.X + slot0.X, container.Position.Y + slot0.Y, container.Position.Z, container.HeadingRad);
            player.Location = jack.Location;
            Assert.IsTrue(jack.TryGrab(player, out var grabErr), grabErr);
            Assert.IsTrue(jack.TryPickContainerSlot(player, container.Guid.Full, 0, 0, out var pickErr), pickErr);
            Assert.AreEqual(farOrigin, jack.CarriedCargoState.OriginLandblockId, "PalletJack must preserve OriginLandblockId from container slot");

            VehicleColliderCache.BridgeSupportOverride = (_, _, _) => new BridgeSupport { Found = true, DeckZ = holtburg.WorldZ, Nz = 1.0 };
            jack.SetWorldPose(holtburg.WorldX + 5.0, holtburg.WorldY + 5.0, holtburg.WorldZ, 0.0);
            Assert.IsTrue(jack.TryDropToGround(player, out var dropped, out var dropErr), dropErr);
            var droppedGen = dropped as DeployableBase;
            Assert.IsNotNull(droppedGen);
            Assert.AreEqual(farOrigin, droppedGen.OriginLandblockId, "Dropped deployable must retain far OriginLandblockId, never overwritten by Holtburg drop location");

            // Deliver to ForwardSiegeBeacon for active siege on Holtburg
            SiegeManager.BeginContestedHoldForTesting(1u, 100u, 200u, 50_000L);
            SiegeManager.SetSupplyMeterForTesting(1u, 100.0);
            var beacon = (ForwardSiegeBeaconDeployable)DeployableManager.SpawnDeployable(ForwardSiegeBeaconDeployable.ForwardSiegeBeaconWeenieClassId, container.Location, player);
            beacon.TargetTownId = 1u;

            // Local unit spawned at Holtburg is rejected; far unit is accepted!
            var localPallet = DeployableManager.SpawnDeployable(SolarPanelsDeployable.SolarPanelsWeenieClassId,
                Vehicle.ToPosition(holtburg.WorldX, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity));
            Assert.IsFalse(beacon.TryAcceptCargoUnit(localPallet, player, 200.0, out _));
            Assert.IsTrue(beacon.TryAcceptCargoUnit(droppedGen, player, 200.0, out var delivMsg), delivMsg);
            Assert.AreEqual(3700.0, SiegeManager.GetSiegeState(1u).SupplyMeterSec, 0.1, "200 SP on 200 SP/hr CapitalPort adds 3,600s");
        }

        [TestMethod]
        public void F7_EightHourHold_Flip_Spoils_StockTransfer_And_50PercentDefenderEvacuation()
        {
            // Defender Monarch 100 owns Town 1 (Holtburg, CapitalPort 200 SP/hr) AND Town 2 (Sanamar, Defender's backup capital)
            TownEconomyManager.SetTownOwner(2u, 100u, "CONTROLLED");
            TownEconomyManager.SeedTownTill(2u, 10_000L);

            var state1 = TownEconomyManager.GetTownState(1u);
            TownEconomyManager.SeedVendorStock(1u, 555u, 2730u, 42);
            TownEconomyManager.SeedWarehouseStock(1u, "iron_ingot", 150);

            SiegeManager.BeginContestedHoldForTesting(1u, 100u, 200u, 120_001L);
            // Ring-fence 20,000p ClearinghouseReserve inside Town 1
            lock (state1.SyncRoot)
            {
                state1.Control.TreasuryPyreals = 20_000L;
                state1.Control.ClearinghouseReservePyreals = 20_000L;
                state1.Control.EscrowPyreals = 100_001L;
            }

            // Hold 8 hours across rolling deliveries (200 SP/hr for CapitalPort)
            for (int hr = 0; hr < 7; hr++)
            {
                Assert.IsTrue(SiegeManager.DeliverSiegeSupplyForTesting(1u, 0xB2B40001u, 1728.0, 200.0));
                SiegeManager.TickForTesting(3600.0);
            }
            Assert.IsTrue(SiegeManager.DeliverSiegeSupplyForTesting(1u, 0xB2B40001u, 1728.0, 200.0));
            SiegeManager.TickForTesting(3599.0);

            var preFlip = SiegeManager.GetSiegeState(1u);
            Assert.AreEqual(100u, preFlip.OwnerMonarchId);
            Assert.AreEqual("CONTESTED_HOLD", preFlip.State);

            SiegeManager.TickForTesting(1.0);
            var flipped = SiegeManager.GetSiegeState(1u);
            Assert.AreEqual("CONTROLLED", flipped.State);
            Assert.AreEqual(200u, flipped.OwnerMonarchId);
            Assert.AreEqual(0L, flipped.EscrowPyreals);
            Assert.AreEqual(50_000L, flipped.AttackerSpoilsPyreals, "Attacker receives floor(100,001 / 2) = 50,000p");
            Assert.AreEqual(50_001L, flipped.DefenderEvacuatedPyreals, "Defender evacuates remainder 50,001p");
            Assert.AreEqual(70_000L, flipped.TreasuryPyreals, "Captured town retains 20,000p reserve + 50,000p spoils");
            Assert.AreEqual(20_000L, flipped.ClearinghouseReservePyreals, "ClearinghouseReservePyreals untouched");
            Assert.AreEqual(60_001L, TownEconomyManager.GetTreasuryPyreals(2u), "Defender capital receives 50,001p evacuated spoils");

            // 100% vendor & warehouse stock captured intact
            Assert.AreEqual(42, TownEconomyManager.GetVendorStock(1u, 555u, 2730u));
            Assert.AreEqual(150, TownEconomyManager.GetWarehouseStockQty(1u, "iron_ingot"));
        }

        [TestMethod]
        public void F7_Starvation_Brownout_DefenderBreakApronSeizure_ThreeWayReset_And_Insolvency()
        {
            // 1. Starvation pauses HoldElapsedSec, browns out turrets, collapses at 1,800s with 3,600s cooldown
            SiegeManager.BeginContestedHoldForTesting(3u, 100u, 200u, 30_000L);
            SiegeManager.TickForTesting(600.0);
            Assert.AreEqual(600.0, SiegeManager.GetSiegeState(3u).HoldElapsedSec, 0.1);

            SiegeManager.SetSupplyMeterForTesting(3u, 0.0);
            Assert.IsTrue(SiegeManager.GetSiegeState(3u).TurretsBrownedOut);
            var turret = (MissileTurretDeployable)DeployableManager.SpawnDeployable(
                MissileTurretDeployable.MissileTurretWeenieClassId,
                Vehicle.ToPosition(TownRegistry.GetById(3u).WorldX, TownRegistry.GetById(3u).WorldY, 20.0, Quaternion.Identity));
            turret.AffiliatedTownId = 3u;
            Assert.IsTrue(SiegeManager.IsTurretBrownedOut(turret));

            SiegeManager.TickForTesting(1799.0);
            var s1799 = SiegeManager.GetSiegeState(3u);
            Assert.AreEqual("STARVING", s1799.State);
            Assert.AreEqual(600.0, s1799.HoldElapsedSec, 0.1, "HoldElapsedSec must pause while STARVING");

            SiegeManager.TickForTesting(1.0);
            var s1800 = SiegeManager.GetSiegeState(3u);
            Assert.AreEqual("CONTROLLED", s1800.State);
            Assert.AreEqual(30_000L, s1800.TreasuryPyreals, "Escrow must restore to Defender on starvation collapse");
            Assert.AreEqual(0L, s1800.EscrowPyreals);
            Assert.AreEqual(3600.0, s1800.AttackerCooldownRemainingSec, 0.1);

            // During cooldown (3,599s), same attacker cannot breach; after 3,600s they can
            SiegeManager.AdvanceRingHold(3u, 200u, 300.0);
            Assert.AreEqual("CONTROLLED", SiegeManager.GetSiegeState(3u).State, "Attacker on cooldown must be blocked from breaching");
            SiegeManager.TickForTesting(3600.0);
            SiegeManager.AdvanceRingHold(3u, 200u, 300.0);
            Assert.AreEqual("CONTESTED_HOLD", SiegeManager.GetSiegeState(3u).State, "After 3,600s cooldown expires, breach succeeds");

            // 2. Defender 300s TCN break restores escrow and seizes 50% of ApronSupplySp
            SiegeManager.DeliverSiegeSupplyForTesting(3u, 0xB2B40001u, 2000.0, 240.0);
            SiegeManager.AdvanceRingHold(3u, 100u, 299.0);
            Assert.AreEqual("CONTESTED_HOLD", SiegeManager.GetSiegeState(3u).State);
            SiegeManager.AdvanceRingHold(3u, 100u, 1.0);
            var broken = SiegeManager.GetSiegeState(3u);
            Assert.AreEqual("CONTROLLED", broken.State);
            Assert.AreEqual(30_000L, broken.TreasuryPyreals);
            Assert.AreEqual(120.0, broken.LastDefenderSeizedSupplySp, 0.1, "Defender must seize 50% of 240 SP = 120 SP");
            Assert.AreEqual(120, TownEconomyManager.GetWarehouseStockQty(3u, "siege_supply"));

            // 3. 3-way 300s TCN hold switches AttackerMonarchId and resets HoldElapsedSec to 0
            SiegeManager.BeginContestedHoldForTesting(4u, 100u, 200u, 40_000L);
            SiegeManager.TickForTesting(1200.0);
            Assert.AreEqual(1200.0, SiegeManager.GetSiegeState(4u).HoldElapsedSec, 0.1);
            SiegeManager.AdvanceRingHold(4u, 300u, 300.0);
            var threeWay = SiegeManager.GetSiegeState(4u);
            Assert.AreEqual(300u, threeWay.AttackerMonarchId);
            Assert.AreEqual(0.0, threeWay.HoldElapsedSec, 0.001);

            // 4. Insolvency 72h + 24h recovery & expiration
            TownEconomyManager.SetTownOwner(5u, 100u, "CONTROLLED");
            SiegeManager.AdvanceInsolvencyForTesting(5u, 259_200.0);
            Assert.AreEqual("INSOLVENT_RECEIVERSHIP", SiegeManager.GetSiegeState(5u).State);
            // Owner restocks warehouse -> recovers to CONTROLLED
            TownEconomyManager.RecordWarehouseDelivery(5u, "iron_ingot", 10);
            Assert.AreEqual("CONTROLLED", SiegeManager.GetSiegeState(5u).State);
            // Advance 72h + 24h without recovery -> UNCLAIMED_COLD
            SiegeManager.AdvanceInsolvencyForTesting(5u, 259_200.0 + 86_400.0);
            Assert.AreEqual("UNCLAIMED_COLD", SiegeManager.GetSiegeState(5u).State);
            Assert.AreEqual(0u, SiegeManager.GetSiegeState(5u).OwnerMonarchId);
        }

        [TestMethod]
        public void F8_MonarchGovernance_Commands_SwornExecution_PassXp_And_RadarIffSync()
        {
            TownEconomyManager.SetTownOwner(1u, 100u, "CONTROLLED");
            TownEconomyManager.SetTownOwner(2u, 100u, "CONTROLLED");
            TownEconomyManager.SeedTownTill(1u, 50_000L);
            var s1 = TownEconomyManager.GetTownState(1u);
            lock (s1.SyncRoot) { s1.Control.ClearinghouseReservePyreals = 10_000L; }

            var monarch = CreateTestPlayer(100u, 0xA9B40001u, 50, 50, 10, monarchId: 100u, name: "MonarchA");
            var vassal = CreateTestPlayer(101u, 0xA9B40001u, 52, 50, 10, monarchId: 100u, patronId: 100u, name: "VassalA");
            var outsider = CreateTestPlayer(200u, 0xA9B40001u, 55, 50, 10, monarchId: 200u, name: "MonarchB");

            // Monarch-only @town policy enforcement
            Assert.IsFalse(TownCommands.ExecuteTownCommand(vassal, new[] { "tariff", "Holtburg", "1.5", "0.5" }, out _));
            Assert.IsFalse(TownCommands.ExecuteTownCommand(outsider, new[] { "tariff", "Holtburg", "1.5", "0.5" }, out _));
            Assert.IsTrue(TownCommands.ExecuteTownCommand(monarch, new[] { "tariff", "Holtburg", "1.5", "0.5" }, out var tMsg), tMsg);
            Assert.AreEqual((1.5f, 0.5f), TownEconomyManager.GetTariffs(1u));

            Assert.IsFalse(TownCommands.ExecuteTownCommand(vassal, new[] { "tillcap", "Holtburg", "500" }, out _));
            Assert.IsTrue(TownCommands.ExecuteTownCommand(monarch, new[] { "tillcap", "Holtburg", "500" }, out _));
            Assert.AreEqual(500L, TownEconomyManager.GetTownTillCap(1u));
            var capVendor = CreateTestVendor(100, 0xA9B40001u);
            var bigSword = CreateSimpleItem(1235, "Expensive Sword", 1000, ItemType.MeleeWeapon, 1, 1);
            Assert.IsFalse(TownEconomyManager.TryExecuteVendorSellToTown(capVendor, new Dictionary<uint, WorldObject> { [bigSword.Guid.Full] = bigSword }, 600, out _));
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorSellToTown(capVendor, new Dictionary<uint, WorldObject> { [bigSword.Guid.Full] = bigSword }, 500, out _));

            // @town transfer respects ClearinghouseReservePyreals (39,500p spendable out of 49,500p)
            Assert.IsFalse(TownCommands.ExecuteTownCommand(vassal, new[] { "transfer", "Holtburg", "Sanamar", "5000" }, out _));
            Assert.IsFalse(TownCommands.ExecuteTownCommand(monarch, new[] { "transfer", "Holtburg", "Sanamar", "45000" }, out _), "Cannot transfer ring-fenced reserve");
            Assert.IsTrue(TownCommands.ExecuteTownCommand(monarch, new[] { "transfer", "Holtburg", "Sanamar", "15000" }, out _));
            Assert.AreEqual(34_500L, TownEconomyManager.GetTreasuryPyreals(1u));
            Assert.AreEqual(15_000L, TownEconomyManager.GetTreasuryPyreals(2u));

            Assert.IsFalse(TownCommands.ExecuteTownCommand(vassal, new[] { "bounty", "Holtburg", "5001", "250", "10", "hides" }, out _));
            Assert.IsTrue(TownCommands.ExecuteTownCommand(monarch, new[] { "bounty", "Holtburg", "5001", "250", "10", "hides" }, out _));
            Assert.IsNotNull(TownEconomyManager.GetProcurementBounty(1u, 5001));

            // Sworn vassal retains flat execution rights (TownDepot & Trophy Collector)
            Assert.IsTrue(TownCommands.CanExecuteTownLogistics(vassal, 1u));
            var depot = (TownDepotDeployable)DeployableManager.SpawnDeployable(
                TownDepotDeployable.TownDepotWeenieClassId,
                Vehicle.ToPosition(TownRegistry.GetById(1u).WorldX, TownRegistry.GetById(1u).WorldY, 94.0, Quaternion.Identity));
            depot.TownId = 1u;
            Assert.IsTrue(depot.TryAcceptWarehouseDelivery(vassal, "iron_ore", 25, out _));
            Assert.IsFalse(depot.TryAcceptWarehouseDelivery(outsider, "iron_ore", 25, out _));

            // Native AllegianceManager.PassXP remains intact (method signature present)
            var passXp = typeof(AllegianceManager).GetMethod("PassXP", BindingFlags.Public | BindingFlags.Static);
            Assert.IsNotNull(passXp, "Native AllegianceManager.PassXP must remain intact");

            // RadarIff sync across RadarStation, GroundRadarDeployable, and Turrets on town flip + @town diplomacy
            var holtburg = TownRegistry.GetById(1u);
            var rPos = Vehicle.ToPosition(holtburg.WorldX, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);

            var airRadar = new RadarStation(RadarStation.BuildWeenie(null, monarch), new ObjectGuid(AllocGuid()), null, monarch)
            {
                Location = rPos,
                AffiliatedTownId = 1u,
                OwnerMonarchId = 100u,
            };
            AirDefenseManager.RegisterStation(airRadar);

            var groundRadar = (GroundRadarDeployable)DeployableManager.SpawnDeployable(GroundRadarDeployable.GroundRadarWeenieClassId, rPos, monarch);
            groundRadar.AffiliatedTownId = 1u;
            groundRadar.OwnerMonarchId = 100u;

            var missileTurret = (MissileTurretDeployable)DeployableManager.SpawnDeployable(MissileTurretDeployable.MissileTurretWeenieClassId, rPos, monarch);
            missileTurret.AffiliatedTownId = 1u;
            missileTurret.OwnerMonarchId = 100u;

            // Aircraft piloted by Monarch A (100) vs Monarch B (200)
            var onlineDict = (Dictionary<uint, Player>)
                typeof(PlayerManager).GetField("onlinePlayers", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            lock (onlineDict)
            {
                onlineDict[monarch.Guid.Full] = monarch;
                onlineDict[outsider.Guid.Full] = outsider;
            }
            try
            {
                var craftA = new Vehicle(Vehicle.BuildWeenie(VehicleProfile.HellcatDemo()), new ObjectGuid(AllocGuid()), VehicleProfile.HellcatDemo());
                craftA.SeatOccupants[0] = monarch.Guid.Full;
                var craftB = new Vehicle(Vehicle.BuildWeenie(VehicleProfile.HellcatDemo()), new ObjectGuid(AllocGuid()), VehicleProfile.HellcatDemo());
                craftB.SeatOccupants[0] = outsider.Guid.Full;

                Assert.AreEqual(IffStanding.Friendly, RadarIff.ResolveStanding(craftA, airRadar));
                Assert.AreEqual(IffStanding.Hostile, RadarIff.ResolveStanding(craftB, airRadar));
                Assert.AreEqual(IffStanding.Friendly, groundRadar.ResolvePlayerStanding(monarch));
                Assert.AreEqual(IffStanding.Hostile, groundRadar.ResolvePlayerStanding(outsider));

                // Flip Town 1 to Monarch B (200)
                TownEconomyManager.SetTownOwner(1u, 200u, "CONTROLLED");
                SiegeManager.SyncTownRadarIff(1u, 200u, 100u);

                // Even though Monarch A (100) was the original DeployerPlayerGuid, ownership flip overrides it!
                Assert.AreEqual(IffStanding.Hostile, RadarIff.ResolveStanding(craftA, airRadar), "Original deployer Monarch A must become Hostile after town flips to B");
                Assert.AreEqual(IffStanding.Friendly, RadarIff.ResolveStanding(craftB, airRadar), "New owner Monarch B must become Friendly after town flip");
                Assert.AreEqual(IffStanding.Hostile, groundRadar.ResolvePlayerStanding(monarch));
                Assert.AreEqual(IffStanding.Friendly, groundRadar.ResolvePlayerStanding(outsider));

                // Monarch B uses @town diplomacy to set Monarch A friendly -> immediately syncs!
                Assert.IsFalse(TownCommands.ExecuteTownCommand(vassal, new[] { "diplomacy", "100", "friendly" }, out _));
                Assert.IsTrue(TownCommands.ExecuteTownCommand(outsider, new[] { "diplomacy", "100", "friendly" }, out _));
                Assert.AreEqual(IffStanding.Friendly, RadarIff.ResolveStanding(craftA, airRadar));
                Assert.AreEqual(IffStanding.Friendly, groundRadar.ResolvePlayerStanding(monarch));

                // Turret sensor filtering rejects foreign radar stations (air & ground)
                var foreignRadar = new RadarStation(RadarStation.BuildWeenie(null, monarch), new ObjectGuid(AllocGuid()), null, monarch)
                {
                    Location = rPos,
                    OwnerMonarchId = 100u,
                };
                AirDefenseManager.RegisterStation(foreignRadar);

                // Power the ground radars via a real FluxPod + SolarPanels MicroGrid so IsPowered == true
                var fluxPod = (FluxPodDeployable)DeployableManager.SpawnDeployable(FluxPodDeployable.FluxPodWeenieClassId, rPos, outsider);
                var solar = (SolarPanelsDeployable)DeployableManager.SpawnDeployable(SolarPanelsDeployable.SolarPanelsWeenieClassId, rPos, outsider);
                groundRadar.OnlineFlags |= DeployableOnlineFlags.Powered;
                groundRadar.Grid = fluxPod.Grid;

                var foreignGroundRadar = (GroundRadarDeployable)DeployableManager.SpawnDeployable(GroundRadarDeployable.GroundRadarWeenieClassId, rPos, monarch);
                foreignGroundRadar.OwnerMonarchId = 100u;
                foreignGroundRadar.OnlineFlags |= DeployableOnlineFlags.Powered;
                foreignGroundRadar.Grid = fluxPod.Grid;

                var laserTurret = (LaserTurretDeployable)DeployableManager.SpawnDeployable(LaserTurretDeployable.LaserTurretWeenieClassId, rPos, outsider);
                laserTurret.AffiliatedTownId = 1u;
                var mortarTurret = (MortarTurretDeployable)DeployableManager.SpawnDeployable(MortarTurretDeployable.MortarTurretWeenieClassId, rPos, outsider);
                mortarTurret.AffiliatedTownId = 1u;

                Assert.IsFalse(SiegeManager.CanTurretUseAirSensor(missileTurret, foreignRadar.Sensor));
                Assert.IsFalse(SiegeManager.CanTurretUseAirSensor(laserTurret, foreignRadar.Sensor));
                Assert.IsTrue(SiegeManager.CanTurretUseAirSensor(missileTurret, airRadar.Sensor));
                Assert.IsTrue(SiegeManager.CanTurretUseGroundRadar(laserTurret, groundRadar));
                Assert.IsFalse(SiegeManager.CanTurretUseGroundRadar(mortarTurret, foreignGroundRadar));
                Assert.IsTrue(SiegeManager.CanTurretUseGroundRadar(mortarTurret, groundRadar));
            }
            finally
            {
                lock (onlineDict)
                {
                    onlineDict.Remove(monarch.Guid.Full);
                    onlineDict.Remove(outsider.Guid.Full);
                }
            }
        }

        [TestMethod]
        public void R2_LiveHydratedControlRing_Exact300sBreach_NoGhostBreach_AndClaimHold()
        {
            var holtburg = TownRegistry.GetById(1u);
            var onlineDict = (Dictionary<uint, Player>)
                typeof(PlayerManager).GetField("onlinePlayers", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);

            var claimant = CreateTestPlayer(100u, holtburg.AnchorLandblock, 50, 50, 10, monarchId: 100u, name: "Claimant");
            var defender = CreateTestPlayer(101u, holtburg.AnchorLandblock, 50, 50, 10, monarchId: 100u, patronId: 100u, name: "Defender");
            var attacker = CreateTestPlayer(200u, holtburg.AnchorLandblock, 50, 50, 10, monarchId: 200u, name: "Attacker");
            var thirdParty = CreateTestPlayer(300u, holtburg.AnchorLandblock, 50, 50, 10, monarchId: 300u, name: "ThirdParty");

            var hydrated = SiegeManager.EnsureTownEntitiesHydrated(1u);
            var node = DeployableManager.GetDeployable(hydrated.NodeGuid) as TownControlNodeDeployable;
            Assert.IsNotNull(node);

            var inRingPos = new Position(node.Location);
            var outOfRingPos = Vehicle.ToPosition(holtburg.WorldX + 45.0, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);
            defender.Location = outOfRingPos;
            attacker.Location = outOfRingPos;
            thirdParty.Location = outOfRingPos;

            lock (onlineDict)
            {
                onlineDict[claimant.Guid.Full] = claimant;
                onlineDict[defender.Guid.Full] = defender;
                onlineDict[attacker.Guid.Full] = attacker;
                onlineDict[thirdParty.Guid.Full] = thirdParty;
            }

            try
            {
                // 1. @town claim enforces 30m proximity + Town Charter, and hydrated claim hold resets when claimant exits ring
                claimant.Location = outOfRingPos;
                Assert.IsFalse(TownCommands.ExecuteTownCommand(claimant, new[] { "claim", "Holtburg" }, out _), "Out-of-range @town claim must be rejected");

                claimant.Location = inRingPos;
                Assert.IsFalse(TownCommands.ExecuteTownCommand(claimant, new[] { "claim", "Holtburg" }, out _), "@town claim without Town Charter/Parchment must be rejected");

                var charter = CreateSimpleItem(TownEconomyManager.ParchmentWcid, "Town Charter", 10, ItemType.Misc, 10, 1);
                typeof(Container).GetField("<Inventory>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?.SetValue(claimant, new Dictionary<ObjectGuid, WorldObject> { [charter.Guid] = charter });
                Assert.IsTrue(TownCommands.ExecuteTownCommand(claimant, new[] { "claim", "Holtburg" }, out var claimMsg), claimMsg);

                SiegeManager.TickForTesting(300.0);
                Assert.AreEqual(300.0, SiegeManager.GetSiegeState(1u).ClaimElapsedSec, 0.001);

                // Claimant leaves ring -> ClaimElapsedSec resets to 0
                claimant.Location = outOfRingPos;
                SiegeManager.TickForTesting(100.0);
                Assert.AreEqual(0.0, SiegeManager.GetSiegeState(1u).ClaimElapsedSec, 0.001);

                // Claimant re-enters and completes 900s claim
                claimant.Location = inRingPos;
                SiegeManager.TickForTesting(900.0);
                Assert.AreEqual("CONTROLLED", SiegeManager.GetSiegeState(1u).State);
                Assert.AreEqual(100u, SiegeManager.GetSiegeState(1u).OwnerMonarchId);

                // 2. Live breach takes EXACTLY 300s (not 150s)
                claimant.Location = outOfRingPos;
                thirdParty.Location = outOfRingPos;
                attacker.Location = inRingPos;

                SiegeManager.TickForTesting(150.0);
                var at150 = SiegeManager.GetSiegeState(1u);
                Assert.AreEqual("CONTROLLED", at150.State, "Live hydrated TCN breach must NOT double-count to breach at 150s");
                Assert.AreEqual(150.0, at150.BreachElapsedSec, 0.001);

                // 3. Attacker leaves ring -> BreachElapsedSec resets immediately (no ghost breach)
                attacker.Location = outOfRingPos;
                SiegeManager.TickForTesting(200.0);
                var afterExit = SiegeManager.GetSiegeState(1u);
                Assert.AreEqual("CONTROLLED", afterExit.State, "Ghost breach must not occur after attacker exits ring");
                Assert.AreEqual(0u, afterExit.BreachMonarchId);
                Assert.AreEqual(0.0, afterExit.BreachElapsedSec, 0.001);

                // 4. Attacker holds ring for 299s then 1s -> breaches at exact 300s with HoldElapsedSec == 0
                attacker.Location = inRingPos;
                SiegeManager.TickForTesting(299.0);
                Assert.AreEqual("CONTROLLED", SiegeManager.GetSiegeState(1u).State);
                SiegeManager.TickForTesting(1.0);
                var breached = SiegeManager.GetSiegeState(1u);
                Assert.AreEqual("CONTESTED_HOLD", breached.State);
                Assert.AreEqual(0.0, breached.HoldElapsedSec, 0.001);

                // 5. DefenderHoldElapsedSec and ThreeWayHoldElapsedSec reset when players leave the ring
                attacker.Location = outOfRingPos;
                defender.Location = inRingPos;
                SiegeManager.TickForTesting(120.0);
                Assert.AreEqual(120.0, SiegeManager.GetSiegeState(1u).DefenderHoldElapsedSec, 0.001);
                defender.Location = outOfRingPos;
                SiegeManager.TickForTesting(1.0);
                Assert.AreEqual(0.0, SiegeManager.GetSiegeState(1u).DefenderHoldElapsedSec, 0.001);

                thirdParty.Location = inRingPos;
                SiegeManager.TickForTesting(120.0);
                Assert.AreEqual(120.0, SiegeManager.GetSiegeState(1u).ThreeWayHoldElapsedSec, 0.001);
                thirdParty.Location = outOfRingPos;
                SiegeManager.TickForTesting(1.0);
                Assert.AreEqual(0.0, SiegeManager.GetSiegeState(1u).ThreeWayHoldElapsedSec, 0.001);
            }
            finally
            {
                lock (onlineDict)
                {
                    onlineDict.Remove(claimant.Guid.Full);
                    onlineDict.Remove(attacker.Guid.Full);
                    onlineDict.Remove(defender.Guid.Full);
                    onlineDict.Remove(thirdParty.Guid.Full);
                }
            }
        }

        [TestMethod]
        public void R2_SpawnDeployableTurrets_FlipOnCapture_ClearContacts_AndSoloOwnerIff()
        {
            TownEconomyManager.SetTownOwner(1u, 100u, "CONTROLLED");
            TownEconomyManager.SetTownOwner(6u, 100u, "CONTROLLED");
            var holtburg = TownRegistry.GetById(1u);
            var rPos = Vehicle.ToPosition(holtburg.WorldX, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);

            var monarchA = CreateTestPlayer(100u, holtburg.AnchorLandblock, 50, 50, 10, monarchId: 100u, name: "MonarchA");
            var monarchB = CreateTestPlayer(200u, holtburg.AnchorLandblock, 50, 50, 10, monarchId: 200u, name: "MonarchB");
            var soloOwner = CreateTestPlayer(500u, holtburg.AnchorLandblock, 50, 50, 10, monarchId: 0u, name: "SoloOwner");

            var fluxPod = (FluxPodDeployable)DeployableManager.SpawnDeployable(FluxPodDeployable.FluxPodWeenieClassId, rPos, monarchA);
            var solar = (SolarPanelsDeployable)DeployableManager.SpawnDeployable(SolarPanelsDeployable.SolarPanelsWeenieClassId, rPos, monarchA);
            var groundRadar = (GroundRadarDeployable)DeployableManager.SpawnDeployable(GroundRadarDeployable.GroundRadarWeenieClassId, rPos, monarchA);
            groundRadar.OnlineFlags |= DeployableOnlineFlags.Powered;
            groundRadar.Grid = fluxPod.Grid;

            // Spawn turrets normally via DeployableManager.SpawnDeployable (AffiliatedTownId = 0, OwnerMonarchId = 0)
            var missile = (MissileTurretDeployable)DeployableManager.SpawnDeployable(MissileTurretDeployable.MissileTurretWeenieClassId, rPos, monarchA);
            var laser = (LaserTurretDeployable)DeployableManager.SpawnDeployable(LaserTurretDeployable.LaserTurretWeenieClassId, rPos, monarchA);
            var mortar = (MortarTurretDeployable)DeployableManager.SpawnDeployable(MortarTurretDeployable.MortarTurretWeenieClassId, rPos, monarchA);

            Assert.AreEqual(100u, missile.DeployerMonarchId);
            Assert.AreEqual(100u, laser.DeployerMonarchId);
            Assert.AreEqual(100u, mortar.DeployerMonarchId);
            Assert.AreEqual(0u, missile.AffiliatedTownId);

            var onlineDict = (Dictionary<uint, Player>)
                typeof(PlayerManager).GetField("onlinePlayers", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            lock (onlineDict)
            {
                onlineDict[monarchA.Guid.Full] = monarchA;
                onlineDict[monarchB.Guid.Full] = monarchB;
                onlineDict[soloOwner.Guid.Full] = soloOwner;
            }

            try
            {
                // Populate GroundRadar contacts prior to flip
                monarchB.Location = Vehicle.ToPosition(holtburg.WorldX + 20.0, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);
                groundRadar.Tick(0.6);
                Assert.IsTrue(groundRadar.ContactCount > 0, "Ground radar should detect contacts before town flip");

                // Flip Town 1 to Monarch B
                TownEconomyManager.SetTownOwner(1u, 200u, "CONTROLLED");
                SiegeManager.SyncTownRadarIff(1u, 200u, 100u);

                Assert.AreEqual(1u, missile.AffiliatedTownId);
                Assert.AreEqual(200u, SiegeManager.ResolveTurretEffectiveMonarchId(missile));
                Assert.AreEqual(200u, SiegeManager.ResolveTurretEffectiveMonarchId(laser));
                Assert.AreEqual(200u, SiegeManager.ResolveTurretEffectiveMonarchId(mortar));
                Assert.AreEqual(0, groundRadar.ContactCount, "GroundRadar contact cache must clear on town flip");

                // Unowned turret cannot consume Monarch-owned ground radar
                var unownedTurret = (MissileTurretDeployable)DeployableManager.SpawnDeployable(MissileTurretDeployable.MissileTurretWeenieClassId, rPos, null);
                Assert.IsFalse(SiegeManager.CanTurretUseGroundRadar(unownedTurret, groundRadar), "Unowned turret must not use Monarch-owned ground radar");

                // Foreign Monarch 100 air radar in Town 6 cannot cue flipped Town 1 turrets
                var cragstone = TownRegistry.GetById(6u);
                var foreignAir = new RadarStation(
                    RadarStation.BuildWeenie(null, monarchA),
                    new ObjectGuid(AllocGuid()),
                    null,
                    monarchA)
                {
                    Location = Vehicle.ToPosition(cragstone.WorldX, cragstone.WorldY, cragstone.WorldZ, Quaternion.Identity),
                    AffiliatedTownId = 6u,
                    OwnerMonarchId = 100u,
                };
                AirDefenseManager.RegisterStation(foreignAir);
                Assert.IsFalse(SiegeManager.CanTurretUseAirSensor(missile, foreignAir.Sensor));

                // Solo town owner (MonarchId == null, Allegiance == null, Guid == 500) resolves Friendly on own town radar & AirDefenseManager sweep
                TownEconomyManager.SetTownOwner(1u, 500u, "CONTROLLED");
                SiegeManager.SyncTownRadarIff(1u, 500u, 200u);
                Assert.AreEqual(IffStanding.Friendly, groundRadar.ResolvePlayerStanding(soloOwner));

                var soloPlane = new Vehicle(Vehicle.BuildWeenie(VehicleProfile.HellcatDemo()), new ObjectGuid(AllocGuid()), VehicleProfile.HellcatDemo());
                soloPlane.SeatOccupants[0] = soloOwner.Guid.Full;
                soloPlane.State.X = holtburg.WorldX;
                soloPlane.State.Y = holtburg.WorldY + 1000.0;
                soloPlane.State.Z = holtburg.WorldZ + 200.0;
                var soloStation = new RadarStation(RadarStation.BuildWeenie(null, soloOwner), new ObjectGuid(AllocGuid()), null, soloOwner)
                {
                    Location = rPos,
                    AffiliatedTownId = 1u,
                    OwnerMonarchId = 500u,
                };
                var tracks = AirDefenseManager.PerformSweep(soloStation, new[] { soloPlane }, (_, _) => (float)holtburg.WorldZ);
                Assert.AreEqual(1, tracks.Count);
                Assert.AreEqual(500u, tracks[0].PilotMonarchId);
                Assert.AreEqual(IffStanding.Friendly, tracks[0].Standing);
            }
            finally
            {
                lock (onlineDict)
                {
                    onlineDict.Remove(monarchA.Guid.Full);
                    onlineDict.Remove(monarchB.Guid.Full);
                    onlineDict.Remove(soloOwner.Guid.Full);
                }
            }
        }

        [TestMethod]
        public void R2_Concurrency_DoubleFlipGuard_RollbackEscrow_AndSiegedCapitalEvacuation()
        {
            // 1. Concurrent TickForTesting at 28,800s flips ONCE with intact LastAttackerSpoilsPyreals
            SiegeManager.BeginContestedHoldForTesting(1u, 100u, 200u, 100_000L);
            Assert.IsTrue(SiegeManager.DeliverSiegeSupplyForTesting(1u, 0xB2B40001u, 1728.0, 200.0));
            for (int i = 0; i < 7; i++)
            {
                SiegeManager.TickForTesting(3600.0);
                Assert.IsTrue(SiegeManager.DeliverSiegeSupplyForTesting(1u, 0xB2B40001u, 1728.0, 200.0));
            }
            SiegeManager.TickForTesting(3599.5);

            int flipAlerts = 0;
            SiegeManager.SiegeAlertRaised += (_, type, _) =>
            {
                if (type == "town_flipped")
                    Interlocked.Increment(ref flipAlerts);
            };

            using (var barrier = new Barrier(2))
            {
                var t1 = System.Threading.Tasks.Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    SiegeManager.TickForTesting(1.0);
                });
                var t2 = System.Threading.Tasks.Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    SiegeManager.TickForTesting(1.0);
                });
                System.Threading.Tasks.Task.WaitAll(t1, t2);
            }

            var flipped = SiegeManager.GetSiegeState(1u);
            Assert.AreEqual("CONTROLLED", flipped.State);
            Assert.AreEqual(200u, flipped.OwnerMonarchId);
            Assert.AreEqual(1, flipAlerts, "Concurrent ticks at 28,800s must emit exactly 1 town_flipped alert");
            Assert.AreEqual(50_000L, flipped.AttackerSpoilsPyreals, "Concurrent ticks must not overwrite AttackerSpoilsPyreals with 0");
            Assert.AreEqual(50_000L, flipped.DefenderEvacuatedPyreals);

            // 2. Flip guard when OwnerMonarchId == 0 in CONTESTED_HOLD does not get stuck
            SiegeManager.BeginContestedHoldForTesting(10u, 0u, 200u, 10_000L);
            for (int i = 0; i < 8; i++)
            {
                Assert.IsTrue(SiegeManager.DeliverSiegeSupplyForTesting(10u, 0xB2B40001u, 1728.0, 200.0));
                SiegeManager.TickForTesting(3600.0);
            }
            Assert.AreEqual("CONTROLLED", SiegeManager.GetSiegeState(10u).State);
            Assert.AreEqual(200u, SiegeManager.GetSiegeState(10u).OwnerMonarchId);

            // 3. TryTransferTreasury rollback during CONTESTED_HOLD routes refund into EscrowPyreals
            TownEconomyManager.SetTownOwner(4u, 999u, "CONTROLLED"); // wrong owner -> transfer always rolls back
            for (int iter = 0; iter < 300; iter++)
            {
                TownEconomyManager.SetTownOwner(3u, 100u, "CONTROLLED");
                TownEconomyManager.SeedTownTill(3u, 100_000L);
                var s3 = TownEconomyManager.GetTownState(3u);
                lock (s3.SyncRoot)
                {
                    s3.Control.AttackerMonarchId = 0;
                    s3.Control.EscrowPyreals = 0;
                    s3.Control.ClearinghouseReservePyreals = 10_000L;
                    s3.CooldownMonarchId = 0;
                    s3.CooldownRemainingSec = 0.0;
                }

                using var b = new Barrier(2);
                var transferTask = System.Threading.Tasks.Task.Run(() =>
                {
                    b.SignalAndWait();
                    TownEconomyManager.TryTransferTreasury(3u, 4u, 100u, 80_000L, out _);
                });
                var breachTask = System.Threading.Tasks.Task.Run(() =>
                {
                    b.SignalAndWait();
                    SiegeManager.AdvanceRingHold(3u, 200u, 300.0);
                });
                System.Threading.Tasks.Task.WaitAll(transferTask, breachTask);

                var snap3 = SiegeManager.GetSiegeState(3u);
                if (snap3.State is "CONTESTED_HOLD" or "STARVING")
                {
                    Assert.AreEqual(snap3.ClearinghouseReservePyreals, snap3.TreasuryPyreals,
                        $"Iter {iter}: Rollback during {snap3.State} leaked into unfrozen TreasuryPyreals!");
                }
            }

            // 4. Evacuated spoils into a sieged backup capital route into capital's EscrowPyreals
            SiegeManager.ResetForTesting();
            TownEconomyManager.ResetForTesting();
            SiegeManager.BeginContestedHoldForTesting(2u, 100u, 300u, 40_000L); // Backup capital Town 2 is ALSO under siege!
            SiegeManager.BeginContestedHoldForTesting(1u, 100u, 200u, 50_000L);

            for (int i = 0; i < 8; i++)
            {
                Assert.IsTrue(SiegeManager.DeliverSiegeSupplyForTesting(1u, 0xB2B40001u, 1728.0, 200.0));
                Assert.IsTrue(SiegeManager.DeliverSiegeSupplyForTesting(2u, 0xB2B40001u, 1728.0, 200.0));
                SiegeManager.TickForTesting(3600.0);
            }

            var t2State = SiegeManager.GetSiegeState(2u);
            Assert.AreEqual("CONTROLLED", t2State.State);
            Assert.AreEqual(300u, t2State.OwnerMonarchId);
            // 40k original escrow + 25k evacuated from Town 1 = 65k escrow -> 50% spoils = 32,500p
            Assert.AreEqual(32_500L, t2State.AttackerSpoilsPyreals, "Evacuated funds into sieged capital must be escrowed and split 50/50 on flip");
        }

        [TestMethod]
        public void R2_Beacon_Enforces20mRadius_AndPreventsCargoReplay()
        {
            var holtburg = TownRegistry.GetById(1u);
            var player = CreateTestPlayer(200u, holtburg.AnchorLandblock, 50, 50, 10, monarchId: 200u);
            var beaconPos = Vehicle.ToPosition(holtburg.WorldX, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);
            player.Location = new Position(beaconPos);

            SiegeManager.BeginContestedHoldForTesting(1u, 100u, 200u, 50_000L);
            SiegeManager.SetSupplyMeterForTesting(1u, 100.0);

            var beacon = (ForwardSiegeBeaconDeployable)DeployableManager.SpawnDeployable(
                ForwardSiegeBeaconDeployable.ForwardSiegeBeaconWeenieClassId, beaconPos, player);
            beacon.TargetTownId = 1u;

            uint farOrigin = SiegeManager.PackOriginLandblockId(new LandblockId(0xB2B40001u));

            // 1. Out-of-range cargo unit (> 20m) is rejected; within 20m is accepted once and consumed
            var farCargo = DeployableManager.SpawnDeployable(
                PowerGeneratorDeployable.PowerGeneratorWeenieClassId,
                Vehicle.ToPosition(holtburg.WorldX + 25.0, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity));
            farCargo.OriginLandblockId = farOrigin;
            Assert.IsFalse(beacon.TryAcceptCargoUnit(farCargo, player, 200.0, out _), "Cargo > 20m from beacon must be rejected");

            farCargo.Location = Vehicle.ToPosition(holtburg.WorldX + 10.0, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);
            Assert.IsTrue(beacon.TryAcceptCargoUnit(farCargo, player, 200.0, out _), "Cargo <= 20m from beacon must be accepted");
            Assert.IsTrue(farCargo.IsDestroyed, "Accepted cargo unit must be destroyed/consumed");
            Assert.AreEqual(0u, farCargo.OriginLandblockId);
            Assert.IsFalse(beacon.TryAcceptCargoUnit(farCargo, player, 200.0, out _), "Replaying same cargo unit must fail");

            // 2. Out-of-range actor/item (> 20m) is rejected; within 20m is accepted once and consumed
            var supplyItem = CreateSimpleItem(99001, "Siege Crate", 100, ItemType.Misc, 1, 1);
            supplyItem.SetProperty(PropertyInt.OriginLandblockId, (int)farOrigin);
            player.Location = Vehicle.ToPosition(holtburg.WorldX + 25.0, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);
            Assert.IsFalse(beacon.TryAcceptInventoryItem(supplyItem, player, 200.0, out _), "Actor > 20m from beacon must be rejected");

            player.Location = new Position(beaconPos);
            Assert.IsTrue(beacon.TryAcceptInventoryItem(supplyItem, player, 200.0, out _));
            Assert.IsTrue(supplyItem.IsDestroyed, "Accepted inventory item must be destroyed/consumed");
            Assert.IsFalse(beacon.TryAcceptInventoryItem(supplyItem, player, 200.0, out _), "Replaying same inventory item must fail");
        }

        [TestMethod]
        public void R2_Robustness_InsolvencyTillRecovery_ZeroZeroLandblocks_ApronDecay_AndNoteReserveMismatch()
        {
            // 1. DepositToTownTill, TryExecuteVendorPurchase, and RecordSlumlordPayment recover INSOLVENT_RECEIVERSHIP
            TownEconomyManager.SetTownOwner(5u, 100u, "CONTROLLED");
            SiegeManager.AdvanceInsolvencyForTesting(5u, 259_200.0);
            Assert.AreEqual("INSOLVENT_RECEIVERSHIP", SiegeManager.GetSiegeState(5u).State);
            TownEconomyManager.DepositToTownTill(5u, 1_000L, "till deposit");
            var recovered = SiegeManager.GetSiegeState(5u);
            Assert.AreEqual("CONTROLLED", recovered.State);
            Assert.AreEqual(0.0, recovered.InactivityElapsedSec, 0.001);
            Assert.AreEqual(0.0, recovered.InsolvencyGraceElapsedSec, 0.001);
            SiegeManager.TickForTesting(86_400.0);
            Assert.AreEqual("CONTROLLED", SiegeManager.GetSiegeState(5u).State, "Town must NOT revert to UNCLAIMED_COLD after DepositToTownTill recovery");

            // TryExecuteVendorPurchase recovery
            var t5State = TownEconomyManager.GetTownState(5u);
            lock (t5State.SyncRoot) { t5State.Control.TreasuryPyreals = 0; t5State.Control.ClearinghouseReservePyreals = 0; }
            SiegeManager.AdvanceInsolvencyForTesting(5u, 259_200.0);
            Assert.AreEqual("INSOLVENT_RECEIVERSHIP", SiegeManager.GetSiegeState(5u).State);
            var t5Vendor = CreateTestVendor(100, TownRegistry.GetById(5u).AnchorLandblock);
            var t5Item = CreateSimpleItem(4001, "Health Potion", 50, ItemType.Food, 100, 1);
            TownEconomyManager.SeedVendorStock(5u, t5Vendor.Guid.Full, 4001u, 5);
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorPurchase(t5Vendor, new List<WorldObject> { t5Item }, new List<WorldObject>(), 50u, out var pErr), pErr);
            Assert.AreEqual("CONTROLLED", SiegeManager.GetSiegeState(5u).State, "Vendor purchase inflow must recover INSOLVENT_RECEIVERSHIP");

            // RecordSlumlordPayment recovery
            lock (t5State.SyncRoot) { t5State.Control.TreasuryPyreals = 0; t5State.Control.ClearinghouseReservePyreals = 0; }
            SiegeManager.AdvanceInsolvencyForTesting(5u, 259_200.0);
            Assert.AreEqual("INSOLVENT_RECEIVERSHIP", SiegeManager.GetSiegeState(5u).State);
            var slumlord = (SlumLord)RuntimeHelpers.GetUninitializedObject(typeof(SlumLord));
            typeof(WorldObject).GetField("ephemeralPositions", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(slumlord, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("positionCache", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(slumlord, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("BiotaDatabaseLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(slumlord, new ReaderWriterLockSlim());
            typeof(WorldObject).GetField("<Biota>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(slumlord, new Biota { PropertiesPosition = new Dictionary<PositionType, PropertiesPosition>() });
            slumlord.Location = new Position(TownRegistry.GetById(5u).AnchorLandblock, 50f, 50f, 10f, 0, 0, 0, 1);
            Assert.AreEqual(500L, TownEconomyManager.RecordSlumlordPayment(slumlord, new[] { (TownEconomyManager.PyrealWcid, (ItemType?)ItemType.Money, 1L, 500) }, "maintenance"));
            Assert.AreEqual("CONTROLLED", SiegeManager.GetSiegeState(5u).State, "Slumlord payment inflow must recover INSOLVENT_RECEIVERSHIP");

            // 2. Dereth (0,0) and Dericost (0,0) PackOriginLandblockId pack/decode accurately
            uint dereth00 = SiegeManager.PackOriginLandblockId(new LandblockId(0x00000001u));
            uint dericost00 = SiegeManager.PackOriginLandblockId(new LandblockId(0x00008001u));
            Assert.AreNotEqual(0u, dereth00, "Dereth (0,0) must not pack as 0u");
            Assert.AreEqual(0x00008001u, dericost00);

            var holtburg = TownRegistry.GetById(1u);
            double expectedDerethDist = Math.Sqrt(Math.Pow(96.0 - holtburg.WorldX, 2) + Math.Pow(96.0 - holtburg.WorldY, 2));
            Assert.AreEqual(expectedDerethDist, SiegeManager.ComputeDistanceFromOriginToTownM(dereth00, 1u), 0.1);
            Assert.IsTrue(SiegeManager.HasValidSupplyProvenance(dereth00, 1u));

            var vasmora = TownRegistry.GetById(61u);
            double expectedDericostDist = Math.Sqrt(Math.Pow(96.0 - vasmora.WorldX, 2) + Math.Pow(Vehicle.DericostYOffset + 96.0 - vasmora.WorldY, 2));
            Assert.AreEqual(expectedDericostDist, SiegeManager.ComputeDistanceFromOriginToTownM(dericost00, 61u), 0.1);
            Assert.IsTrue(SiegeManager.HasValidSupplyProvenance(dericost00, 61u));

            // 3. ApronSupplySp decays proportionally as SupplyMeterSecExact drains
            SiegeManager.BeginContestedHoldForTesting(3u, 100u, 200u, 30_000L);
            SiegeManager.SetSupplyMeterForTesting(3u, 2700.0);
            Assert.IsTrue(SiegeManager.DeliverSiegeSupplyForTesting(3u, 0xB2B40001u, 2000.0, 200.0)); // +3600s -> capped at 5400s
            SiegeManager.TickForTesting(2700.0); // drains 50% of 5400s meter
            var halfDrained = SiegeManager.GetSiegeState(3u);
            Assert.AreEqual(100.0, halfDrained.ApronSupplySp, 0.5, "ApronSupplySp must burn proportionally with SupplyMeterSecExact");

            // 4. Trade Note redemption reserve mismatch never unlocks ring-fenced reserve as spendable
            TownEconomyManager.SetTownOwner(7u, 100u, "CONTROLLED");
            var s7 = TownEconomyManager.GetTownState(7u);
            lock (s7.SyncRoot)
            {
                s7.Control.TreasuryPyreals = 10_000L;
                s7.Control.ClearinghouseReservePyreals = 10_000L;
            }
            var vendor = CreateTestVendor(100, TownRegistry.GetById(7u).AnchorLandblock);
            var note10k = CreateSimpleItem(2625, "Trade Note (10,000)", 10_000, ItemType.PromissoryNote, 250, 1);
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorSellToTown(
                vendor,
                new Dictionary<uint, WorldObject> { [note10k.Guid.Full] = note10k },
                5_000,
                out var err), err);
            Assert.AreEqual(0L, TownEconomyManager.GetSpendableTreasuryPyreals(7u), "Discounted/mismatched Trade Note payout must never unlock reserve as spendable");
        }

        private static void InitializePlayerInventory(Player player)
        {
            typeof(Container).GetField("<Inventory>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new Dictionary<ObjectGuid, WorldObject>());
            typeof(Container).GetField("ephemeralPropertyInts", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new Dictionary<PropertyInt, int?>());
        }

        private Container CreateTestBackpack(uint wcid = 415, string name = "Backpack")
        {
            var weenie = new Weenie
            {
                WeenieClassId = wcid,
                ClassName = "backpack",
                WeenieType = WeenieType.Container,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.ItemType] = (int)ItemType.Container,
                    [PropertyInt.ItemsCapacity] = 24,
                    [PropertyInt.ContainersCapacity] = 0,
                    [PropertyInt.EncumbranceVal] = 15,
                    [PropertyInt.Value] = 10,
                },
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesDID = new Dictionary<PropertyDataId, uint>(),
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = name },
            };
            return new Container(weenie, new ObjectGuid(AllocGuid()));
        }

        [TestMethod]
        public void R3_TownClaim_OfflineWeenieClassNameGuard_And_BackpackCharter()
        {
            var holtburg = TownRegistry.GetById(1u);
            var claimant = CreateTestPlayer(100u, holtburg.AnchorLandblock, 50, 50, 10, monarchId: 100u, name: "ClaimantR3");
            InitializePlayerInventory(claimant);
            claimant.Location = Vehicle.ToPosition(holtburg.WorldX, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);

            var sword = CreateSimpleItem(1234, "Iron Sword", 100, ItemType.MeleeWeapon, 1, 1);
            var backpack = CreateTestBackpack(415, "Backpack");
            claimant.Inventory[sword.Guid] = sword;
            claimant.Inventory[backpack.Guid] = backpack;

            // Non-Parchment items in inventory must not throw NullReferenceException when DatabaseManager.World/Config is offline
            Assert.IsFalse(TownCommands.ExecuteTownCommand(claimant, new[] { "claim", "Holtburg" }, out var noCharterMsg),
                "Claim without a Town Charter must return false cleanly offline");
            StringAssert.Contains(noCharterMsg, "Town Charter");

            // Place a Town Charter (non-365 WCID) inside the Backpack and re-run @town claim Holtburg
            var charter = CreateSimpleItem(99010, "Town Charter", 10, ItemType.Misc, 1, 1);
            backpack.Inventory[charter.Guid] = charter;

            Assert.IsTrue(TownCommands.ExecuteTownCommand(claimant, new[] { "claim", "Holtburg" }, out var claimMsg), claimMsg);
            Assert.IsTrue(charter.IsDestroyed, "Town Charter inside Backpack must be destroyed on claim");
            Assert.IsFalse(backpack.Inventory.ContainsKey(charter.Guid), "Town Charter must be removed from Backpack inventory");
            Assert.AreEqual("UNCLAIMED_COLD", SiegeManager.GetSiegeState(1u).State);
            Assert.AreEqual(100u, SiegeManager.GetSiegeState(1u).ClaimMonarchId);
        }

        [TestMethod]
        public void R3_Beacon_ConcurrentCargoAndItemLocking_SidepackConsumption_AndContainerActorRadius()
        {
            var holtburg = TownRegistry.GetById(1u);
            var player = CreateTestPlayer(200u, holtburg.AnchorLandblock, 50, 50, 10, monarchId: 200u, name: "AttackerR3");
            InitializePlayerInventory(player);
            var beaconPos = Vehicle.ToPosition(holtburg.WorldX, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);
            player.Location = new Position(beaconPos);

            SiegeManager.BeginContestedHoldForTesting(1u, 100u, 200u, 50_000L);
            var beacon = (ForwardSiegeBeaconDeployable)DeployableManager.SpawnDeployable(
                ForwardSiegeBeaconDeployable.ForwardSiegeBeaconWeenieClassId, beaconPos, player);
            beacon.TargetTownId = 1u;

            uint farOrigin = SiegeManager.PackOriginLandblockId(new LandblockId(0xB2B40001u));

            // 1. Concurrent Barrier(2) stress test (60 iterations) on TryAcceptCargoUnit
            for (int iter = 0; iter < 60; iter++)
            {
                SiegeManager.SetSupplyMeterForTesting(1u, 100.0);
                var cargo = DeployableManager.SpawnDeployable(PowerGeneratorDeployable.PowerGeneratorWeenieClassId, beaconPos);
                cargo.OriginLandblockId = farOrigin;

                int okCount = 0;
                using var barrier = new Barrier(2);
                var t1 = System.Threading.Tasks.Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    if (beacon.TryAcceptCargoUnit(cargo, player, 100.0, out _))
                        Interlocked.Increment(ref okCount);
                });
                var t2 = System.Threading.Tasks.Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    if (beacon.TryAcceptCargoUnit(cargo, player, 100.0, out _))
                        Interlocked.Increment(ref okCount);
                });
                System.Threading.Tasks.Task.WaitAll(t1, t2);

                Assert.AreEqual(1, okCount, $"TryAcceptCargoUnit iter {iter}: expected exactly 1 success");
                Assert.IsTrue(cargo.IsDestroyed);
                Assert.AreEqual(0u, cargo.OriginLandblockId);
                Assert.AreEqual(1900.0, SiegeManager.GetSiegeState(1u).SupplyMeterSec, 0.1, $"Iter {iter}: must credit +100 SP (+1800s) only once");
            }

            // 2. Concurrent Barrier(2) stress test (60 iterations) on TryAcceptInventoryItem
            for (int iter = 0; iter < 60; iter++)
            {
                SiegeManager.SetSupplyMeterForTesting(1u, 100.0);
                var supplyItem = CreateSimpleItem(99002, "Siege Supply Pack", 100, ItemType.Misc, 1, 1);
                supplyItem.SetProperty(PropertyInt.OriginLandblockId, (int)farOrigin);
                player.Inventory[supplyItem.Guid] = supplyItem;

                int okCount = 0;
                using var barrier = new Barrier(2);
                var t1 = System.Threading.Tasks.Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    if (beacon.TryAcceptInventoryItem(supplyItem, player, 100.0, out _))
                        Interlocked.Increment(ref okCount);
                });
                var t2 = System.Threading.Tasks.Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    if (beacon.TryAcceptInventoryItem(supplyItem, player, 100.0, out _))
                        Interlocked.Increment(ref okCount);
                });
                System.Threading.Tasks.Task.WaitAll(t1, t2);

                Assert.AreEqual(1, okCount, $"TryAcceptInventoryItem iter {iter}: expected exactly 1 success");
                Assert.IsTrue(supplyItem.IsDestroyed);
                Assert.IsFalse(player.Inventory.ContainsKey(supplyItem.Guid));
                Assert.AreEqual(1900.0, SiegeManager.GetSiegeState(1u).SupplyMeterSec, 0.1, $"Iter {iter}: must credit +100 SP (+1800s) only once");
            }

            // 3. Sidepack-nested item consumption removes item cleanly from sidepack
            var sidepack = CreateTestBackpack(415, "Sidepack");
            player.Inventory[sidepack.Guid] = sidepack;
            var nestedItem = CreateSimpleItem(99003, "Sidepack Siege Crate", 100, ItemType.Misc, 1, 1);
            nestedItem.SetProperty(PropertyInt.OriginLandblockId, (int)farOrigin);
            sidepack.Inventory[nestedItem.Guid] = nestedItem;

            Assert.IsTrue(beacon.TryAcceptInventoryItem(nestedItem, player, 100.0, out var sideMsg), sideMsg);
            Assert.IsTrue(nestedItem.IsDestroyed);
            Assert.IsFalse(sidepack.Inventory.ContainsKey(nestedItem.Guid), "Sidepack-nested item must be removed from sidepack inventory");

            // 4. TryAcceptContainer enforces 20 m actor delivery radius even when container is at beacon
            var container = (IsoContainerDeployable)DeployableManager.SpawnDeployable(IsoContainerDeployable.Wcid20ft, beaconPos, player);
            container.OriginLandblockId = farOrigin;
            container.Slots[0].Occupied = true;
            container.Slots[0].OccupiedPalletSize = PalletSize.Full;
            container.Slots[0].OccupiedWcids[0] = PowerGeneratorDeployable.PowerGeneratorWeenieClassId;
            container.Slots[0].CargoStates[0] = new PalletCargoState { HasState = true, OriginLandblockId = farOrigin };

            player.Location = Vehicle.ToPosition(holtburg.WorldX + 200.0, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);
            Assert.IsFalse(beacon.TryAcceptContainer(container, player, 100.0, out int farAccepted, out _),
                "Actor 200m away must not remotely unload container at beacon");
            Assert.AreEqual(0, farAccepted);
            Assert.IsTrue(container.Slots[0].Occupied);

            player.Location = new Position(beaconPos);
            Assert.IsTrue(beacon.TryAcceptContainer(container, player, 100.0, out int nearAccepted, out var cMsg), cMsg);
            Assert.AreEqual(1, nearAccepted);
            Assert.IsFalse(container.Slots[0].Occupied);
        }
    }
}
