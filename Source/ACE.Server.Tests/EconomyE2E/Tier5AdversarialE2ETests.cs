using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ACE.Database;
using ACE.Database.Models.Shard;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Economy;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.GameAction.Actions;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.Deployables;
using ACE.Server.WorldObjects;
using static ACE.Server.Tests.EconomyE2E.EconomyE2EReflectionHelpers;

namespace ACE.Server.Tests.EconomyE2E
{
    [TestClass]
    public class Tier5AdversarialE2ETests
    {
        private static object _origPortalDat;
        private static bool _mockedPortalDat;

        [ClassInitialize]
        public static void ClassInit(TestContext _)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var datManagerType = typeof(ACE.DatLoader.DatManager);
            var portalDatField = datManagerType.GetField("<PortalDat>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic);
            if (portalDatField != null && ACE.DatLoader.DatManager.PortalDat == null)
            {
                _origPortalDat = null;
                var portalDatDb = typeof(ACE.DatLoader.PortalDatDatabase);
                var portalDat = RuntimeHelpers.GetUninitializedObject(portalDatDb);
                var spellTable = Activator.CreateInstance(typeof(ACE.DatLoader.FileTypes.SpellTable));
                portalDatDb.GetField("<SpellTable>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(portalDat, spellTable);
                portalDatField.SetValue(null, portalDat);
                _mockedPortalDat = true;
            }
            RuntimeHelpers.RunClassConstructor(typeof(ACE.Server.Entity.SpellSet).TypeHandle);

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

        [ClassCleanup]
        public static void ClassCleanup()
        {
            if (_mockedPortalDat)
            {
                var portalDatField = typeof(ACE.DatLoader.DatManager).GetField("<PortalDat>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic);
                portalDatField?.SetValue(null, _origPortalDat);
                _mockedPortalDat = false;
            }
        }
        [TestInitialize]
        public void Init()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            if (ACE.Common.ConfigManager.Config == null)
                ACE.Common.ConfigManager.Initialize(new ACE.Common.MasterConfiguration());
            TownEconomyManager.EnabledOverride = true;
            TownEconomyManager.ResetForTesting();
            SiegeManager.ResetForTesting();
            GeologyService.ResetForTesting();
            IndustryManager.ResetForTesting();
            LogisticsNavGraph.ClearCacheForTesting();
            LogisticsEngine.ResetForTesting();
            DeployableManager.Clear();
            DeployableManager.EnterWorldOverrideForTesting = _ => true;
            VehicleManager.EnabledOverride = true;
            AgentGatewayService.ResetForTesting();
        }

        [TestCleanup]
        public void Cleanup()
        {
            AgentGatewayService.ResetForTesting();
            LogisticsEngine.ResetForTesting();
            LogisticsNavGraph.ClearCacheForTesting();
            DeployableManager.Clear();
            DeployableManager.EnterWorldOverrideForTesting = null;
            IndustryManager.ResetForTesting();
            GeologyService.ResetForTesting();
            SiegeManager.ResetForTesting();
            TownEconomyManager.EnabledOverride = null;
            TownEconomyManager.ResetForTesting();
            VehicleManager.EnabledOverride = null;
        }

        private static Player CreateInventoryPlayer(uint guid, uint cellId, float x, float y, float z, uint monarchId, bool isMonarch = true, int itemsCapacity = 24)
        {
            var player = CreateTestPlayer(guid, cellId, x, y, z, monarchId: 0u);
            typeof(Container).GetField("<Inventory>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new Dictionary<ObjectGuid, WorldObject>());
            typeof(Container).GetField("InventoryLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(player, new ReaderWriterLockSlim());
            player.Biota.PropertiesInt[PropertyInt.ItemsCapacity] = itemsCapacity;
            player.Biota.PropertiesInt[PropertyInt.ContainersCapacity] = 7;
            player.Biota.PropertiesAttribute[PropertyAttribute.Strength] = new PropertiesAttribute { InitLevel = 100 };
            typeof(Creature).GetField("<EquippedObjects>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new Dictionary<ObjectGuid, WorldObject>());
            var attrs = new Dictionary<PropertyAttribute, ACE.Server.WorldObjects.Entity.CreatureAttribute>
            {
                [PropertyAttribute.Strength] = new ACE.Server.WorldObjects.Entity.CreatureAttribute(player, PropertyAttribute.Strength),
            };
            typeof(Creature).GetField("Attributes", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(player, attrs);

            if (monarchId != 0 && monarchId != guid)
            {
                player.PatronId = monarchId;
                player.MonarchId = monarchId;
            }
            else if (isMonarch && monarchId != 0)
            {
                player.MonarchId = monarchId;
            }
            return player;
        }

        private static Session AttachMockSession(Player player, uint capabilities = VehicleWire.CapObserve)
        {
            var session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
            typeof(Session).GetField("<Player>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(session, player);
            session.VehicleCapabilities = capabilities;
            typeof(Player).GetField("<Session>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, session);
            return session;
        }

        private static Session AttachNetworkedMockSession(Player player, uint capabilities = VehicleWire.CapObserve)
        {
            var session = AttachMockSession(player, capabilities);
            var netSession = (NetworkSession)RuntimeHelpers.GetUninitializedObject(typeof(NetworkSession));
            var lockField = typeof(NetworkSession).GetField("currentBundleLocks", BindingFlags.Instance | BindingFlags.NonPublic);
            var bundleField = typeof(NetworkSession).GetField("currentBundles", BindingFlags.Instance | BindingFlags.NonPublic);
            var bundleType = typeof(NetworkSession).Assembly.GetType("ACE.Server.Network.NetworkBundle");
            var locks = new object[(int)ACE.Server.Network.GameMessageGroup.QueueMax];
            var bundles = Array.CreateInstance(bundleType, (int)ACE.Server.Network.GameMessageGroup.QueueMax);
            for (int i = 0; i < bundles.Length; i++)
            {
                locks[i] = new object();
                bundles.SetValue(Activator.CreateInstance(bundleType), i);
            }
            lockField?.SetValue(netSession, locks);
            bundleField?.SetValue(netSession, bundles);
            typeof(NetworkSession).GetField("session", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(netSession, session);
            session.Network = netSession;
            typeof(Player).GetField("session", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(player, session);
            return session;
        }

        private static ClientMessage WrapVehicleC2S(VehicleC2S msg)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write(msg.Opcode); // 4-byte opcode consumed by ClientMessage ctor
            msg.Write(bw);
            bw.Flush();
            return new ClientMessage(ms.ToArray());
        }

        [TestMethod]
        public void Tier5_CRIT01_DepositSupply_WireRefusesZeroCargo_AndAcceptsConsumedPhysicalCargo()
        {
            var holtburg = TownRegistry.GetById(1u);
            uint attackerId = AllocTestGuid();
            var attacker = CreateInventoryPlayer(attackerId, holtburg.AnchorLandblock, 50f, 50f, 10f, monarchId: attackerId, isMonarch: true);
            var beaconPos = Vehicle.ToPosition(holtburg.WorldX, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);
            attacker.Location = new Position(beaconPos);
            var session = AttachMockSession(attacker, VehicleWire.CapObserve);

            SiegeManager.BeginContestedHoldForTesting(1u, 100u, attackerId, 50_000L);
            SiegeManager.SetSupplyMeterForTesting(1u, 0.0);

            var beacon = (ForwardSiegeBeaconDeployable)DeployableManager.SpawnDeployable(
                ForwardSiegeBeaconDeployable.ForwardSiegeBeaconWeenieClassId, beaconPos, attacker);
            beacon.TargetTownId = 1u;

            // 1. Adversarial wire packet: SupplyPoints=99999, OriginLandblock=0x7D64 (Yaraq > 1500m), ZERO physical cargo
            var spoofMsg = WrapVehicleC2S(new EconomySiegeAction
            {
                TownId = 1u,
                BeaconGuid = beacon.Guid.Full,
                Action = 2, // DepositSupply
                SupplyPoints = 99_999,
                OriginLandblock = 0x7D640001u,
            });
            GameActionVehicle.HandleEconomySiegeAction(spoofMsg, session);
            Assert.AreEqual(0.0, SiegeManager.GetSiegeState(1u).SupplyMeterSec, 0.001,
                "[CRIT-01] DepositSupply without physical cargo MUST fail closed with 0 supply added");

            // 2. Local physical cargo (< 1,500m) MUST also be rejected and NOT consumed
            uint localOrigin = SiegeManager.PackOriginLandblockId(new LandblockId(holtburg.AnchorLandblock));
            var localCrate = CreateTestItem(99101u, WeenieType.Generic, ItemType.Misc, 10, name: "Local Crate");
            localCrate.SetProperty(PropertyInt.OriginLandblockId, (int)localOrigin);
            Assert.IsTrue(attacker.TryAddToInventory(localCrate, out _, burdenCheck: false));

            var localAttempt = WrapVehicleC2S(new EconomySiegeAction
            {
                TownId = 1u,
                BeaconGuid = beacon.Guid.Full,
                Action = 2,
                SupplyPoints = 99_999,
                OriginLandblock = 0x7D640001u, // Spoofed distant origin must be ignored!
            });
            GameActionVehicle.HandleEconomySiegeAction(localAttempt, session);
            Assert.AreEqual(0.0, SiegeManager.GetSiegeState(1u).SupplyMeterSec, 0.001,
                "[CRIT-01] Client msg.OriginLandblock MUST NOT override local item OriginLandblockId");
            Assert.AreEqual(1, attacker.GetNumInventoryItemsOfWCID(99101u), "Rejected local item must remain in inventory");

            // 3. Valid >= 1,500m physical cargo in inventory IS consumed and uses authoritative server SP (25 SP, not 99,999 SP)
            attacker.TryRemoveFromInventory(localCrate.Guid, out _);
            uint farOrigin = SiegeManager.PackOriginLandblockId(new LandblockId(0xB2B40001u)); // +1,728m east of Holtburg
            var farCrate = CreateTestItem(99102u, WeenieType.Generic, ItemType.Misc, 10, name: "Far Siege Crate");
            farCrate.SetProperty(PropertyInt.OriginLandblockId, (int)farOrigin);
            Assert.IsTrue(attacker.TryAddToInventory(farCrate, out _, burdenCheck: false));

            var validAttempt = WrapVehicleC2S(new EconomySiegeAction
            {
                TownId = 1u,
                BeaconGuid = beacon.Guid.Full,
                Action = 2,
                SupplyPoints = 99_999, // Must be ignored in favor of server-authoritative unit SP (25 SP)
                OriginLandblock = 0u,
            });
            GameActionVehicle.HandleEconomySiegeAction(validAttempt, session);

            // 25 SP / 200 SP/hr (CapitalPort) * 3600 = 450s (NOT 5,400s capped from 99,999 SP)
            Assert.AreEqual(450.0, SiegeManager.GetSiegeState(1u).SupplyMeterSec, 0.1,
                "[CRIT-01] Valid inventory crate must credit server-authoritative 25 SP (450s), ignoring msg.SupplyPoints=99999");
            Assert.IsTrue(farCrate.IsDestroyed, "Consumed supply crate must be destroyed");
            Assert.AreEqual(0, attacker.GetNumInventoryItemsOfWCID(99102u));
        }

        [TestMethod]
        public void Tier5_CRIT02_EmptyRing_DoesNotAdvanceClaimOrBreach()
        {
            // 1. Unclaimed claim with NO hydrated node / NO player in 30m ring must NOT advance ClaimElapsedSec
            uint claimantId = AllocTestGuid();
            var claimant = CreateInventoryPlayer(claimantId, 0xA9B40001u, 50f, 50f, 10f, monarchId: claimantId);
            Assert.IsTrue(SiegeManager.TryStartClaim(1u, claimant, hasCharter: true, out _));

            SiegeManager.TickForTesting(SiegeManager.ClaimDurationSec + 120.0);
            var claimSnap = SiegeManager.GetSiegeState(1u);
            Assert.AreEqual("UNCLAIMED_COLD", claimSnap.State, "[CRIT-02] Claim must NOT complete when liveRingHolder == null");
            Assert.AreEqual(0.0, claimSnap.ClaimElapsedSec, 0.001, "[CRIT-02] Unheld claim timer must reset to 0");

            // Even when TCN IS hydrated, if 30m ring is empty (nobody inside), ClaimElapsedSec must NOT advance
            var hydrated = SiegeManager.EnsureTownEntitiesHydrated(1u);
            Assert.IsNotNull(hydrated);
            SiegeManager.TickForTesting(SiegeManager.ClaimDurationSec + 120.0);
            claimSnap = SiegeManager.GetSiegeState(1u);
            Assert.AreEqual("UNCLAIMED_COLD", claimSnap.State, "[CRIT-02] Claim must NOT complete with empty hydrated 30m ring");

            // 2. Controlled breach with empty / unhydrated ring must NOT advance BreachElapsedSec or enter CONTESTED_HOLD
            SiegeManager.BeginZeroNoticeBreachForTesting(10u, 200u, 100_000L);
            SiegeManager.TickForTesting(SiegeManager.BreachGateSec + 60.0);
            var breachSnap = SiegeManager.GetSiegeState(10u);
            Assert.AreEqual("CONTROLLED", breachSnap.State, "[CRIT-02] Breach must NOT enter CONTESTED_HOLD when liveRingHolder == null");
            Assert.AreEqual(0.0, breachSnap.BreachElapsedSec, 0.001, "[CRIT-02] Unheld breach timer must reset to 0");
        }

        [TestMethod]
        public void Tier5_HIGH01_WorldPlacedPerishable_InsidePoweredReefer_ZeroDecayAcrossHeartbeat()
        {
            var holtburg = TownRegistry.GetById(1u);
            var reeferPos = Vehicle.ToPosition(holtburg.WorldX, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);
            var reefer = (IsoContainerDeployable)DeployableManager.SpawnDeployable(IsoContainerDeployable.WcidReefer20, reeferPos);
            Assert.IsNotNull(reefer);
            reefer.ExternalReeferPowerConnected = true;
            Assert.IsTrue(reefer.IsPoweredReefer);

            // World-placed perishable inside powered Reefer bounding box
            var insideItem = CreateTestItem(10864u, WeenieType.Generic, ItemType.Misc, 10, name: "Olthoi Venom Gland");
            insideItem.Location = new Position(reeferPos);
            insideItem.HeartbeatInterval = 60.0f;
            insideItem.ReinitializeHeartbeats();

            // Identical world-placed perishable 25m outside the Reefer
            var outsidePos = Vehicle.ToPosition(holtburg.WorldX + 25.0, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);
            var outsideItem = CreateTestItem(10864u, WeenieType.Generic, ItemType.Misc, 10, name: "Olthoi Venom Gland");
            outsideItem.Location = outsidePos;
            outsideItem.HeartbeatInterval = 60.0f;
            outsideItem.ReinitializeHeartbeats();

            PerishableDecay.EnsureInitialized(insideItem);
            PerishableDecay.EnsureInitialized(outsideItem);
            Assert.AreEqual(100.0, PerishableDecay.GetFreshnessPercent(insideItem), 0.001);
            Assert.AreEqual(100.0, PerishableDecay.GetFreshnessPercent(outsideItem), 0.001);

            for (int i = 0; i < 10; i++)
            {
                insideItem.Heartbeat(1000.0 + i * 60.0);
                outsideItem.Heartbeat(1000.0 + i * 60.0);
            }

            Assert.AreEqual(100.0, PerishableDecay.GetFreshnessPercent(insideItem), 0.001,
                "[HIGH-01] World-placed perishable inside powered IsoReefer20 must stay 100% fresh across Heartbeat ticks");
            Assert.IsTrue(PerishableDecay.GetFreshnessPercent(outsideItem) < 100.0,
                "Control world-placed perishable outside Reefer must decay across Heartbeat ticks");
        }

        [TestMethod]
        public void Tier5_HIGH02_TownTillCap_PersistsAcrossRestart_AndEnforcedInMixedNoteSale()
        {
            uint townId = 1u;
            TownEconomyManager.SetTownTillCap(townId, 500L);
            Assert.AreEqual(500L, TownEconomyManager.GetTownTillCap(townId));

            var stateBefore = TownEconomyManager.GetTownState(townId);
            List<TownVendorLedger> savedLedgers;
            lock (stateBefore.SyncRoot)
            {
                Assert.IsTrue(stateBefore.Ledgers.Count >= 1, "SetTownTillCap must create/update a persistable ledger entry");
                Assert.IsTrue(stateBefore.Ledgers.Values.All(l => l.TillCapPyreals == 500L));
                savedLedgers = stateBefore.Ledgers.Values.Select(l => new TownVendorLedger
                {
                    TownId = l.TownId,
                    VendorGuid = l.VendorGuid,
                    ItemWcid = l.ItemWcid,
                    StockQty = l.StockQty,
                    TillPyreals = l.TillPyreals,
                    TillCapPyreals = l.TillCapPyreals,
                    UnitPriceOverride = l.UnitPriceOverride,
                }).ToList();
            }

            // Simulate server restart: ResetForTesting + ApplyLoadedEconomyRowsLocked
            TownEconomyManager.ResetForTesting();
            Assert.AreEqual(0L, TownEconomyManager.GetTownTillCap(townId));
            TownEconomyManager.ApplyLoadedEconomyRowsLocked(null, savedLedgers, null, null);
            Assert.AreEqual(500L, TownEconomyManager.GetTownTillCap(townId),
                "[HIGH-02] TownTillCapPyreals must restore across Initialize()/restart from loaded TownVendorLedger rows");

            // Mixed Trade-Note + regular item sale must enforce TownTillCapPyreals on regularPayout
            var holtburg = TownRegistry.GetById(townId);
            TownEconomyManager.SetTownOwner(townId, 100u, "CONTROLLED");
            TownEconomyManager.SeedTownTill(townId, 5_000L);
            var st = TownEconomyManager.GetTownState(townId);
            lock (st.SyncRoot) { st.Control.ClearinghouseReservePyreals = 1_000L; }

            var vendor = CreateTestVendor(100u, holtburg.AnchorLandblock, "Mixed Sale Smith");
            var note100 = CreateTestItem(2621u, WeenieType.Generic, ItemType.PromissoryNote, 100, stackSize: 1, maxStack: 100, name: "Trade Note (100)");
            var regular600 = CreateTestItem(315u, WeenieType.MeleeWeapon, ItemType.MeleeWeapon, 600, name: "Expensive Dagger");

            var mixedTooHigh = new Dictionary<uint, WorldObject>
            {
                [note100.Guid.Full] = note100,
                [regular600.Guid.Full] = regular600,
            };
            Assert.IsFalse(TownEconomyManager.TryExecuteVendorSellToTown(vendor, mixedTooHigh, 700, out var capErr),
                "[HIGH-02] Mixed Trade-Note (100p) + regular (600p) sale exceeding 500p till cap MUST be refused");
            StringAssert.Contains(capErr, "cap");

            var regular500 = CreateTestItem(316u, WeenieType.MeleeWeapon, ItemType.MeleeWeapon, 500, name: "Capped Dagger");
            var mixedWithinCap = new Dictionary<uint, WorldObject>
            {
                [note100.Guid.Full] = note100,
                [regular500.Guid.Full] = regular500,
            };
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorSellToTown(vendor, mixedWithinCap, 600, out var okErr), okErr);
        }

        [TestMethod]
        public async Task Tier5_HIGH03_FullInventory_TrophyTurnInAndMintBullion_NeverBurnPyrealsOrBullion()
        {
            uint monarchId = AllocTestGuid();
            uint actorId = AllocTestGuid();
            var holtburg = TownRegistry.GetById(1u);

            // Player with ItemsCapacity = 1 carrying 1 stacked trophy (size=2 -> consuming 1 frees 0 slots!)
            var actor = CreateInventoryPlayer(actorId, holtburg.AnchorLandblock, (float)holtburg.WorldX, (float)holtburg.WorldY, (float)holtburg.WorldZ, monarchId: monarchId, isMonarch: false, itemsCapacity: 1);
            TownEconomyManager.SetTownOwner(1u, monarchId, "CONTROLLED");
            TownEconomyManager.SeedTownTill(1u, 10_000L);
            TownEconomyManager.SeedWarehouseStock(1u, "pyreal_bar", 5);

            const uint trophyWcid = 51236u;
            var stackedTrophy = CreateTestItem(trophyWcid, WeenieType.Stackable, ItemType.Misc, 10, stackSize: 2, maxStack: 50, name: "Stacked Trophy", cellId: holtburg.AnchorLandblock);
            Assert.IsTrue(actor.TryAddToInventory(stackedTrophy, out _, burdenCheck: false));
            Assert.AreEqual(0, actor.GetFreeInventorySlots(), "Inventory must have 0 free slots");

            // 1. TryMintBullion from warehouse to full inventory MUST fail without consuming warehouse bullion
            var mintPos = Vehicle.ToPosition(holtburg.WorldX, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);
            var fluxPod = (FluxPodDeployable)DeployableManager.SpawnDeployable(FluxPodDeployable.FluxPodWeenieClassId, mintPos, actor);
            var genset = (IndustrialGensetDeployable)DeployableManager.SpawnDeployable(IndustrialGensetDeployable.WcidIndustrialGenset150kW, mintPos, actor);
            genset.AddFuelSeconds(600.0);
            genset.IsActive = true;
            var mint = (TownMintDeployable)DeployableManager.SpawnDeployable(TownMintDeployable.TownMintWeenieClassId, mintPos, actor);
            mint.AffiliatedTownId = 1u;
            mint.OnlineFlags |= DeployableOnlineFlags.Powered;
            mint.Grid = fluxPod.Grid;

            Assert.IsFalse(IndustryManager.TryMintBullion(mint, actor, 1u, IndustryManager.PyrealBarWcid, 1, depositToTreasury: false, out long minted, out var mintErr),
                "[HIGH-03] TryMintBullion with full inventory must fail cleanly");
            Assert.AreEqual(0L, minted);
            Assert.AreEqual(5, TownEconomyManager.GetWarehouseStockQty(1u, "pyreal_bar"),
                "[HIGH-03] Failed TryMintBullion must NOT burn warehouse bullion");

            // 2. Trophy Collector turn-in via AgentGatewayService with full inventory MUST fail without burning Treasury or bounty
            uint collectorGuid = AllocTestGuid();
            var collectorCreature = (Creature)RuntimeHelpers.GetUninitializedObject(typeof(Creature));
            var collectorBiota = new ACE.Entity.Models.Biota
            {
                Id = collectorGuid,
                WeenieClassId = 3917u,
                WeenieType = WeenieType.Creature,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.ItemsCapacity] = 102,
                    [PropertyInt.ContainersCapacity] = 7,
                },
                PropertiesInt64 = new Dictionary<PropertyInt64, long>(),
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
                PropertiesBool = new Dictionary<PropertyBool, bool> { [PropertyBool.AllowGive] = true },
                PropertiesDID = new Dictionary<PropertyDataId, uint>(),
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = "Holtburg Collector" },
                PropertiesPosition = new Dictionary<PositionType, PropertiesPosition>(),
                PropertiesEmote = new List<PropertiesEmote>(),
            };
            InitWorldObjectFields(collectorCreature, collectorGuid, 3917u, collectorBiota, holtburg.AnchorLandblock, (float)holtburg.WorldX, (float)holtburg.WorldY, (float)holtburg.WorldZ);
            collectorCreature.Location = new Position(mintPos);

            var lb = (ACE.Server.Entity.Landblock)RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Entity.Landblock));
            typeof(ACE.Server.Entity.Landblock).GetField("isDungeon", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(lb, (bool?)false);
            typeof(ACE.Server.Entity.Landblock).GetField("worldObjects", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(lb, new Dictionary<ObjectGuid, WorldObject> { [collectorCreature.Guid] = collectorCreature, [actor.Guid] = actor });
            typeof(ACE.Server.Entity.Landblock).GetField("pendingAdditions", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(lb, new Dictionary<ObjectGuid, WorldObject>());
            typeof(ACE.Server.Entity.Landblock).GetField("pendingRemovals", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(lb, new List<ObjectGuid>());
            typeof(ACE.Server.Entity.Landblock).GetField("Adjacents", BindingFlags.Instance | BindingFlags.Public)?.SetValue(lb, new List<ACE.Server.Entity.Landblock>());
            typeof(WorldObject).GetProperty("CurrentLandblock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(actor, lb);
            typeof(WorldObject).GetProperty("CurrentLandblock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(collectorCreature, lb);

            var order = TownEconomyManager.SetProcurementBountyOrder(1u, trophyWcid, "raw_hide", 500L, 3, monarchId);
            Assert.IsNotNull(order);

            const string token = "t5-high03-token";
            AgentGatewayService.TokenOverride = token;
            AgentGatewayService.EnabledOverride = true;
            AgentGatewayService.TestActorResolver = id => id == actorId ? actor : null;
            int port = AgentGatewayService.Start(0);

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var resp = await http.PostAsync("/api/v1/monarch/orders",
                new StringContent(JsonSerializer.Serialize(new
                {
                    actorGuid = actorId,
                    townId = 1u,
                    action = "fulfill_order",
                    itemWcid = trophyWcid,
                    npcGuid = collectorCreature.Guid.Full,
                }), Encoding.UTF8, "application/json"));

            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, resp.StatusCode,
                "[HIGH-03] Full-inventory fulfill_order must fail cleanly with 422");
            Assert.AreEqual(10_000L, TownEconomyManager.GetTreasuryPyreals(1u),
                "[HIGH-03] Failed full-inventory trophy turn-in must NOT burn Town Treasury Pyreals");
            Assert.AreEqual(2, actor.GetNumInventoryItemsOfWCID(trophyWcid),
                "[HIGH-03] Failed full-inventory trophy turn-in must preserve player trophy stack");
            Assert.AreEqual(3, TownEconomyManager.GetProcurementBounty(1u, trophyWcid).RemainingQty,
                "[HIGH-03] Failed full-inventory trophy turn-in must preserve bounty RemainingQty");
        }

        [TestMethod]
        public void Tier5_HIGH04_WithdrawEscrow_WireAction4_WithdrawsControlled_RefusesSieged_AndProtectsFullInventory()
        {
            uint monarchId = AllocTestGuid();
            var holtburg = TownRegistry.GetById(1u);
            var monarch = CreateInventoryPlayer(monarchId, holtburg.AnchorLandblock, 50f, 50f, 10f, monarchId: monarchId, isMonarch: true, itemsCapacity: 10);
            var session = AttachMockSession(monarch, VehicleWire.CapObserve);

            TownEconomyManager.SetTownOwner(1u, monarchId, "CONTROLLED");
            TownEconomyManager.SeedTownTill(1u, 1_200L);
            var st = TownEconomyManager.GetTownState(1u);
            lock (st.SyncRoot) { st.Control.ClearinghouseReservePyreals = 200L; }

            // 1. Valid withdrawal of 500p in CONTROLLED state (preserving 200p reserve)
            GameActionVehicle.HandleEconomySiegeAction(WrapVehicleC2S(new EconomySiegeAction
            {
                TownId = 1u,
                Action = 4, // WithdrawEscrow
                SupplyPoints = 500,
            }), session);

            Assert.AreEqual(700L, TownEconomyManager.GetTreasuryPyreals(1u),
                "[HIGH-04] WithdrawEscrow Action=4 must deduct 500p from TreasuryPyreals");
            Assert.AreEqual(500, monarch.GetNumInventoryItemsOfWCID(TownEconomyManager.PyrealWcid),
                "[HIGH-04] WithdrawEscrow Action=4 must deliver 500 physical Pyreals to Monarch");

            // 2. Full inventory refuses Action=4 without losing TreasuryPyreals
            monarch.Biota.PropertiesInt[PropertyInt.ItemsCapacity] = monarch.Inventory.Values.Count(wo => !wo.UseBackpackSlot);
            GameActionVehicle.HandleEconomySiegeAction(WrapVehicleC2S(new EconomySiegeAction
            {
                TownId = 1u,
                Action = 4,
                SupplyPoints = 100,
            }), session);
            Assert.AreEqual(700L, TownEconomyManager.GetTreasuryPyreals(1u),
                "[HIGH-04] Full-inventory WithdrawEscrow must NOT burn TreasuryPyreals");

            // 3. Refusal during CONTESTED_HOLD / STARVING
            monarch.Biota.PropertiesInt[PropertyInt.ItemsCapacity] = 10;
            SiegeManager.BeginContestedHoldForTesting(1u, monarchId, AllocTestGuid(), 700L);
            GameActionVehicle.HandleEconomySiegeAction(WrapVehicleC2S(new EconomySiegeAction
            {
                TownId = 1u,
                Action = 4,
                SupplyPoints = 100,
            }), session);
            Assert.AreEqual(500, monarch.GetNumInventoryItemsOfWCID(TownEconomyManager.PyrealWcid),
                "[HIGH-04] WithdrawEscrow during CONTESTED_HOLD must be refused");
        }

        [TestMethod]
        public void Tier5_MED09_CrossContinent16BitOriginDistance_AndProvenanceGuard()
        {
            // Town 61 (Vasmora) is on Dericost (ContinentId == 1); 0xA9B4 is Holtburg (Dereth, ContinentId == 0)
            double dist = SiegeManager.ComputeDistanceFromOriginToTownM(0xA9B4u, 61u, isPacked32Bit: false);
            Assert.IsTrue(dist > 60_000.0,
                $"[MED-09] 16-bit Dereth origin 0xA9B4 to Dericost Vasmora must be cross-continent (> 60km), got {dist:0.0}m");

            // Un-tagged 16-bit Dericost ID 0x2CB2 must NOT pass provenance for Dericost Town 61
            Assert.IsFalse(SiegeManager.HasValidSupplyProvenance(0x2CB2u, 61u),
                "[MED-09] Ambiguous 16-bit ID must be rejected for Dericost town provenance");

            // Properly packed 32-bit local Dericost ID (0x2CB28001) is < 1,500m and rejected; far Dericost packed ID is accepted
            uint localVasmora = SiegeManager.PackOriginLandblockId(new LandblockId(0x2CB28001u));
            Assert.IsFalse(SiegeManager.HasValidSupplyProvenance(localVasmora, 61u));
            uint farDericost = SiegeManager.PackOriginLandblockId(new LandblockId(0x40B28001u));
            Assert.IsTrue(SiegeManager.HasValidSupplyProvenance(farDericost, 61u));
        }

        [TestMethod]
        public void Tier5_MED10_GeologyService_RejectsNonFinitePosition()
        {
            uint playerId = AllocTestGuid();
            var player = CreateInventoryPlayer(playerId, 0xA9B40001u, 50f, 50f, 10f, monarchId: playerId);

            foreach (var badVec in new[]
            {
                new Vector3(float.NaN, 50f, 10f),
                new Vector3(50f, float.PositiveInfinity, 10f),
                new Vector3(50f, 50f, float.NegativeInfinity),
            })
            {
                var res = GeologyService.HandleProspectingRequest(player, new IndustryProspecting
                {
                    ToolGuid = 0,
                    ToolKind = (uint)DeployableKind.VibroseisSeismic,
                    Mode = 0,
                    Cell = 0xA9B40001u,
                    Position = badVec,
                }, out var err);

                Assert.IsNull(res, "[MED-10] Non-finite Position must be rejected");
                Assert.IsFalse(string.IsNullOrWhiteSpace(err));
            }
        }

        [TestMethod]
        public void Tier5_MED11_HandleLogisticsConvoyOrder_RequiresCapObserve()
        {
            uint monarchId = AllocTestGuid();
            var monarch = CreateInventoryPlayer(monarchId, 0xA9B40001u, 50f, 50f, 10f, monarchId: monarchId);
            var session = AttachMockSession(monarch, capabilities: 0u); // Missing CapObserve!

            TownEconomyManager.SetTownOwner(1u, monarchId, "CONTROLLED");
            TownEconomyManager.SetTownOwner(6u, monarchId, "CONTROLLED");
            TownEconomyManager.SeedWarehouseStock(1u, "ulsd_diesel", 10);

            var orderMsg = WrapVehicleC2S(new LogisticsConvoyOrder
            {
                Action = 1, // Dispatch
                OriginTownId = 1u,
                DestTownId = 6u,
                VehicleClass = (byte)VehicleClass.HeavyTractor,
                Flags = 0,
            });

            GameActionVehicle.HandleLogisticsConvoyOrder(orderMsg, session);
            Assert.AreEqual(0, LogisticsEngine.GetAllConvoys().Count,
                "[MED-11] HandleLogisticsConvoyOrder without CapObserve must drop request without creating convoy");
        }

        [TestMethod]
        public void Tier5_MED12_NonMonarchSwornVassalWithCapObserve_RefusedForPolicyOrders()
        {
            uint monarchId = AllocTestGuid();
            uint vassalId = AllocTestGuid();
            var vassal = CreateInventoryPlayer(vassalId, 0xA9B40001u, 50f, 50f, 10f, monarchId: monarchId, isMonarch: false);
            AttachMockSession(vassal, VehicleWire.CapObserve);
            TownEconomyManager.SetTownOwner(1u, monarchId, "CONTROLLED");

            // CreateBounty (Action=1)
            var r1 = TownEconomyManager.HandleMonarchOrderAction(vassal, new EconomyMonarchOrder
            {
                TownId = 1u, Action = 1, ItemWcid = 51234u, Quantity = 5, RewardPyreals = 100,
            }, out var err1);
            Assert.IsNull(r1, "[MED-12] Non-monarch sworn vassal with CapObserve must be refused for CreateBounty");
            StringAssert.Contains(err1, "Monarch");

            // SetTariff (Action=3)
            var r3 = TownEconomyManager.HandleMonarchOrderAction(vassal, new EconomyMonarchOrder
            {
                TownId = 1u, Action = 3, ParamF32 = 1.5f,
            }, out var err3);
            Assert.IsNull(r3, "[MED-12] Non-monarch sworn vassal with CapObserve must be refused for SetTariff");
            StringAssert.Contains(err3, "Monarch");

            // SetTillCap (Action=4)
            var r4 = TownEconomyManager.HandleMonarchOrderAction(vassal, new EconomyMonarchOrder
            {
                TownId = 1u, Action = 4, RewardPyreals = 500,
            }, out var err4);
            Assert.IsNull(r4, "[MED-12] Non-monarch sworn vassal with CapObserve must be refused for SetTillCap");
            StringAssert.Contains(err4, "Monarch");
        }

        [TestMethod]
        public void Tier5_LOW01_ConvoyAndOrderId_SafeJs53BitBounds()
        {
            uint monarchId = AllocTestGuid();
            var monarch = CreateInventoryPlayer(monarchId, 0xA9B40001u, 50f, 50f, 10f, monarchId: monarchId);
            TownEconomyManager.SetTownOwner(1u, monarchId, "CONTROLLED");
            TownEconomyManager.SetTownOwner(6u, monarchId, "CONTROLLED");
            TownEconomyManager.SeedWarehouseStock(1u, "ulsd_diesel", 10);

            var ord = TownEconomyManager.SetProcurementBountyOrder(1u, 51234u, "raw_hide", 100L, 1, monarchId);
            Assert.IsNotNull(ord);
            Assert.IsTrue(ord.OrderId <= TownEconomyManager.MaxSafeJsUInt53,
                $"[LOW-01] Generated OrderId {ord.OrderId} must stay <= 2^53 - 1");

            ulong over53 = TownEconomyManager.MaxSafeJsUInt53 + 1UL;
            var badOrdReply = TownEconomyManager.HandleMonarchOrderAction(monarch, new EconomyMonarchOrder
            {
                TownId = 1u, Action = 1, OrderId = over53, ItemWcid = 51235u, Quantity = 1, RewardPyreals = 100,
            }, out var ordErr);
            Assert.IsNull(badOrdReply, "[LOW-01] OrderId > 2^53 - 1 must be rejected");
            Assert.IsFalse(string.IsNullOrWhiteSpace(ordErr));

            var convoy = LogisticsEngine.DispatchConvoy(monarchId, 1u, 6u, (byte)VehicleClass.HeavyTractor, out var cErr, initialFuelLiters: 200.0);
            Assert.IsNotNull(convoy, cErr);
            Assert.IsTrue(convoy.ConvoyId <= LogisticsEngine.MaxSafeJsUInt53,
                $"[LOW-01] Generated ConvoyId {convoy.ConvoyId} must stay <= 2^53 - 1");

            var badConvoy = LogisticsEngine.DispatchConvoy(monarchId, 1u, 6u, (byte)VehicleClass.HeavyTractor, out var badCErr, initialFuelLiters: 200.0, explicitConvoyId: over53);
            Assert.IsNull(badConvoy, "[LOW-01] Explicit ConvoyId > 2^53 - 1 must be rejected");
            Assert.IsFalse(string.IsNullOrWhiteSpace(badCErr));
        }

        [TestMethod]
        public void Tier5_R2HIGH01_TryMintBullion_OverburdenedOnlinePlayer_PreservesFullWarehouseStock()
        {
            uint monarchId = AllocTestGuid();
            var holtburg = TownRegistry.GetById(1u);
            var actor = CreateInventoryPlayer(monarchId, holtburg.AnchorLandblock, (float)holtburg.WorldX, (float)holtburg.WorldY, (float)holtburg.WorldZ, monarchId: monarchId, isMonarch: true, itemsCapacity: 10);
            AttachNetworkedMockSession(actor, VehicleWire.CapObserve);

            // Give actor 10 free inventory slots, but set EncumbranceVal > GetEncumbranceCapacity() * 3
            actor.Biota.PropertiesAttribute[PropertyAttribute.Strength] = new PropertiesAttribute { InitLevel = 10 };
            int maxCarry = actor.GetEncumbranceCapacity() * 3;
            actor.EncumbranceVal = maxCarry + 50_000;
            Assert.IsTrue(actor.GetFreeInventorySlots() >= 10, "Actor must have 10 free slots");
            Assert.IsFalse(actor.HasEnoughBurdenToAddToInventory(0), "Actor must fail burden check");

            TownEconomyManager.SetTownOwner(1u, monarchId, "CONTROLLED");
            TownEconomyManager.SeedWarehouseStock(1u, "pyreal_bar", 100);

            var mintPos = Vehicle.ToPosition(holtburg.WorldX, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);
            var fluxPod = (FluxPodDeployable)DeployableManager.SpawnDeployable(FluxPodDeployable.FluxPodWeenieClassId, mintPos, actor);
            var genset = (IndustrialGensetDeployable)DeployableManager.SpawnDeployable(IndustrialGensetDeployable.WcidIndustrialGenset150kW, mintPos, actor);
            genset.AddFuelSeconds(600.0);
            genset.IsActive = true;
            var mint = (TownMintDeployable)DeployableManager.SpawnDeployable(TownMintDeployable.TownMintWeenieClassId, mintPos, actor);
            mint.AffiliatedTownId = 1u;
            mint.OnlineFlags |= DeployableOnlineFlags.Powered;
            mint.Grid = fluxPod.Grid;

            bool ok = IndustryManager.TryMintBullion(mint, actor, 1u, IndustryManager.PyrealBarWcid, 1, depositToTreasury: false, out long minted, out string err);
            Assert.IsFalse(ok, "[R2-HIGH-01] Overburdened online player TryMintBullion MUST fail");
            Assert.AreEqual(0L, minted);
            Assert.IsFalse(string.IsNullOrWhiteSpace(err));
            Assert.AreEqual(100, TownEconomyManager.GetWarehouseStockQty(1u, "pyreal_bar"),
                "[R2-HIGH-01] Failed TryMintBullion MUST NOT wipe out remaining 99 warehouse pyreal_bar units");

            // Also verify RefundWarehouseStock restores additively without clearing InactivityElapsedSec or overwriting existing stock
            var state = TownEconomyManager.GetTownState(1u);
            lock (state.SyncRoot) { state.InactivityElapsedSec = 1234.5; }
            Assert.IsTrue(TownEconomyManager.TryConsumeWarehouseStock(1u, "pyreal_bar", 3, out var slices, out var consErr), consErr);
            Assert.AreEqual(97, TownEconomyManager.GetWarehouseStockQty(1u, "pyreal_bar"));
            foreach (var s in slices)
                TownEconomyManager.RefundWarehouseStock(1u, "pyreal_bar", s.Qty, s.GradeBps, s.PoweredReefer, s.FreshnessPct);
            Assert.AreEqual(100, TownEconomyManager.GetWarehouseStockQty(1u, "pyreal_bar"),
                "[R2-HIGH-01] RefundWarehouseStock must additively restore consumed slices");
            lock (state.SyncRoot)
            {
                Assert.AreEqual(1234.5, state.InactivityElapsedSec, 0.001,
                    "[R2-HIGH-01] RefundWarehouseStock must not clear InactivityElapsedSec");
            }
        }

        [TestMethod]
        public void Tier5_R2HIGH02_DepositSupply_RefusesClosedEnemyContainer_AndEnemyDeployedTurret()
        {
            var holtburg = TownRegistry.GetById(1u);
            uint attackerId = AllocTestGuid();
            uint enemyId = AllocTestGuid();
            var beaconPos = Vehicle.ToPosition(holtburg.WorldX, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);

            var attacker = CreateInventoryPlayer(attackerId, holtburg.AnchorLandblock, (float)holtburg.WorldX, (float)holtburg.WorldY, (float)holtburg.WorldZ, monarchId: attackerId, isMonarch: true);
            attacker.Location = new Position(beaconPos);
            var attackerSession = AttachMockSession(attacker, VehicleWire.CapObserve);

            var enemy = CreateInventoryPlayer(enemyId, holtburg.AnchorLandblock, (float)holtburg.WorldX + 5f, (float)holtburg.WorldY, (float)holtburg.WorldZ, monarchId: enemyId, isMonarch: true);
            enemy.Location = Vehicle.ToPosition(holtburg.WorldX + 5.0, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);

            SiegeManager.BeginContestedHoldForTesting(1u, enemyId, attackerId, 50_000L);
            SiegeManager.SetSupplyMeterForTesting(1u, 0.0);

            var beacon = (ForwardSiegeBeaconDeployable)DeployableManager.SpawnDeployable(
                ForwardSiegeBeaconDeployable.ForwardSiegeBeaconWeenieClassId, beaconPos, attacker);
            beacon.TargetTownId = 1u;

            uint farOrigin = SiegeManager.PackOriginLandblockId(new LandblockId(0xB2B40001u));

            // Spawn enemy-owned closed ISO container within 10m of beacon
            var enemyPos = Vehicle.ToPosition(holtburg.WorldX + 8.0, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);
            var enemyContainer = (IsoContainerDeployable)DeployableManager.SpawnDeployable(IsoContainerDeployable.Wcid20ft, enemyPos, enemy);
            enemyContainer.OwnerMonarchId = enemyId;
            enemyContainer.OriginLandblockId = farOrigin;
            enemyContainer.Slots[0].Occupied = true;
            enemyContainer.Slots[0].OccupiedPalletSize = PalletSize.Full;
            enemyContainer.Slots[0].OccupiedWcids[0] = ProspectingDeployable.WcidCoreSampleCrate;
            enemyContainer.Slots[0].CargoStates[0] = new PalletCargoState { HasState = true, OriginLandblockId = farOrigin };
            Assert.AreEqual(ContainerDoorState.Closed, enemyContainer.DoorState);

            // Spawn enemy-owned LaserTurretDeployable within 10m of beacon
            var enemyTurret = (LaserTurretDeployable)DeployableManager.SpawnDeployable(LaserTurretDeployable.LaserTurretWeenieClassId, enemyPos, enemy);
            enemyTurret.OwnerMonarchId = enemyId;
            enemyTurret.OriginLandblockId = farOrigin;

            ClientMessage MakeDepositMsg() => WrapVehicleC2S(new EconomySiegeAction
            {
                TownId = 1u,
                BeaconGuid = beacon.Guid.Full,
                Action = 2, // DepositSupply
            });
            GameActionVehicle.HandleEconomySiegeAction(MakeDepositMsg(), attackerSession);

            Assert.AreEqual(0.0, SiegeManager.GetSiegeState(1u).SupplyMeterSec, 0.001,
                "[R2-HIGH-02] Attacker DepositSupply MUST NOT consume enemy closed container or enemy turret");
            Assert.AreEqual(1, enemyContainer.OccupiedFullBayCount,
                "[R2-HIGH-02] Enemy container bay MUST remain occupied");
            Assert.IsFalse(enemyContainer.IsDestroyed, "[R2-HIGH-02] Enemy container must not be destroyed");
            Assert.IsFalse(enemyTurret.IsDestroyed, "[R2-HIGH-02] Enemy LaserTurretDeployable must NOT be destroyed");

            // Even if enemy container doors are forced open, enemy ownership must still block attacker siphon
            enemyContainer.SetDoorProgress(1.0f);
            GameActionVehicle.HandleEconomySiegeAction(MakeDepositMsg(), attackerSession);
            Assert.AreEqual(0.0, SiegeManager.GetSiegeState(1u).SupplyMeterSec, 0.001,
                "[R2-HIGH-02] Open enemy-owned container must STILL be refused");
            Assert.AreEqual(1, enemyContainer.OccupiedFullBayCount);

            // Even attacker's own LaserTurretDeployable must NOT be consumed as siege supply
            var ownTurret = (LaserTurretDeployable)DeployableManager.SpawnDeployable(LaserTurretDeployable.LaserTurretWeenieClassId, enemyPos, attacker);
            ownTurret.OwnerMonarchId = attackerId;
            ownTurret.OriginLandblockId = farOrigin;
            GameActionVehicle.HandleEconomySiegeAction(MakeDepositMsg(), attackerSession);
            Assert.AreEqual(0.0, SiegeManager.GetSiegeState(1u).SupplyMeterSec, 0.001,
                "[R2-HIGH-02] Deployed turrets must never be vaporized by DepositSupply");
            Assert.IsFalse(ownTurret.IsDestroyed);

            // Attacker-owned closed container must require doors open first
            var ownContainer = (IsoContainerDeployable)DeployableManager.SpawnDeployable(IsoContainerDeployable.Wcid20ft, enemyPos, attacker);
            ownContainer.OwnerMonarchId = attackerId;
            ownContainer.OriginLandblockId = farOrigin;
            ownContainer.Slots[0].Occupied = true;
            ownContainer.Slots[0].OccupiedPalletSize = PalletSize.Full;
            ownContainer.Slots[0].OccupiedWcids[0] = ProspectingDeployable.WcidCoreSampleCrate;
            ownContainer.Slots[0].CargoStates[0] = new PalletCargoState { HasState = true, OriginLandblockId = farOrigin };
            GameActionVehicle.HandleEconomySiegeAction(MakeDepositMsg(), attackerSession);
            Assert.AreEqual(0.0, SiegeManager.GetSiegeState(1u).SupplyMeterSec, 0.001,
                "[R2-HIGH-02] Closed owned container must require DoorProgress >= 0.8f on 0x0912 DepositSupply");

            // Opening attacker's own container allows DepositSupply to consume its pallet
            ownContainer.SetDoorProgress(1.0f);
            GameActionVehicle.HandleEconomySiegeAction(MakeDepositMsg(), attackerSession);
            Assert.AreEqual(1800.0, SiegeManager.GetSiegeState(1u).SupplyMeterSec, 0.1,
                "[R2-HIGH-02] Open owned container must succeed (+100 SP = +1800s on CapitalPort)");
            Assert.AreEqual(0, ownContainer.OccupiedFullBayCount);

            // Attacker-owned CoreSampleCrate (4000074) >= 1,500m IS accepted by DepositSupply
            var ownCoreCrate = (ProspectingDeployable)DeployableManager.SpawnDeployable(ProspectingDeployable.WcidCoreSampleCrate, enemyPos, attacker);
            ownCoreCrate.OwnerMonarchId = attackerId;
            ownCoreCrate.OriginLandblockId = farOrigin;
            GameActionVehicle.HandleEconomySiegeAction(MakeDepositMsg(), attackerSession);
            Assert.AreEqual(3600.0, SiegeManager.GetSiegeState(1u).SupplyMeterSec, 0.1,
                "[R2-HIGH-02] Owned CoreSampleCrate (4000074) must succeed (+100 SP = +1800s, total 3600s)");
            Assert.IsTrue(ownCoreCrate.IsDestroyed);
        }

        [TestMethod]
        public void Tier5_R2MED01_TryAcceptInventoryItem_ConsumeFailure_DoesNotCreditSupply_AndValidConsumeIncrements()
        {
            var holtburg = TownRegistry.GetById(1u);
            uint attackerId = AllocTestGuid();
            var beaconPos = Vehicle.ToPosition(holtburg.WorldX, holtburg.WorldY, holtburg.WorldZ, Quaternion.Identity);

            var attacker = CreateInventoryPlayer(attackerId, holtburg.AnchorLandblock, (float)holtburg.WorldX, (float)holtburg.WorldY, (float)holtburg.WorldZ, monarchId: attackerId, isMonarch: true);
            attacker.Location = new Position(beaconPos);
            AttachNetworkedMockSession(attacker, VehicleWire.CapObserve);

            SiegeManager.BeginContestedHoldForTesting(1u, 100u, attackerId, 50_000L);
            SiegeManager.SetSupplyMeterForTesting(1u, 0.0);

            var beacon = (ForwardSiegeBeaconDeployable)DeployableManager.SpawnDeployable(
                ForwardSiegeBeaconDeployable.ForwardSiegeBeaconWeenieClassId, beaconPos, attacker);
            beacon.TargetTownId = 1u;

            uint farOrigin = SiegeManager.PackOriginLandblockId(new LandblockId(0xB2B40001u));

            // 1. Item whose stack consumption fails (StackSize=3 > MaxStackSize=1 causes AdjustStack(-1) to return false)
            var badStack = CreateTestItem(99201u, WeenieType.Stackable, ItemType.Misc, 10, stackSize: 3, maxStack: 1, name: "Corrupt Supply Stack");
            badStack.SetProperty(PropertyInt.OriginLandblockId, (int)farOrigin);
            Assert.IsTrue(attacker.TryAddToInventory(badStack, out _, burdenCheck: false));

            bool badOk = beacon.TryAcceptInventoryItem(badStack, attacker, 100.0, out var badMsg);
            Assert.IsFalse(badOk, "[R2-MED-01] TryAcceptInventoryItem MUST fail when inventory consumption returns false");
            Assert.IsFalse(string.IsNullOrWhiteSpace(badMsg));
            Assert.AreEqual(0.0, SiegeManager.GetSiegeState(1u).SupplyMeterSec, 0.001,
                "[R2-MED-01] Failed consumption MUST NOT credit SupplyMeterSec");
            Assert.AreEqual(3, badStack.StackSize);
            Assert.AreEqual(farOrigin, (uint)(badStack.GetProperty(PropertyInt.OriginLandblockId) ?? 0));

            // 2. Valid networked stacked item (StackSize=2, MaxStackSize=10) consumes 1 per call and preserves OriginLandblockId until depleted
            var validStack = CreateTestItem(99202u, WeenieType.Stackable, ItemType.Misc, 10, stackSize: 2, maxStack: 10, name: "Valid Supply Stack");
            validStack.SetProperty(PropertyInt.OriginLandblockId, (int)farOrigin);
            Assert.IsTrue(attacker.TryAddToInventory(validStack, out _, burdenCheck: false));

            Assert.IsTrue(beacon.TryAcceptInventoryItem(validStack, attacker, 50.0, out var okMsg1), okMsg1);
            Assert.AreEqual(1, validStack.StackSize ?? 0, "[R2-MED-01] First delivery must decrement StackSize from 2 to 1");
            Assert.AreEqual(farOrigin, (uint)(validStack.GetProperty(PropertyInt.OriginLandblockId) ?? 0),
                "[R2-MED-01] Remaining stack unit must retain OriginLandblockId");
            Assert.AreEqual(900.0, SiegeManager.GetSiegeState(1u).SupplyMeterSec, 0.1,
                "[R2-MED-01] Valid consumption must credit 50 SP (900s on CapitalPort)");

            Assert.IsTrue(beacon.TryAcceptInventoryItem(validStack, attacker, 50.0, out var okMsg2), okMsg2);
            Assert.IsTrue(validStack.IsDestroyed, "[R2-MED-01] Final unit must be destroyed");
            Assert.AreEqual(1800.0, SiegeManager.GetSiegeState(1u).SupplyMeterSec, 0.1,
                "[R2-MED-01] Second valid consumption must credit another 50 SP (total 1800s)");
        }
    }
}
