using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Economy;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.GameEvent.Events;
using ACE.Server.Network.GameMessages;
using ACE.Server.Network.Sequence;
using ACE.Server.Vehicles;
using ACE.Server.WorldObjects;
using ACE.Server.WorldObjects.Managers;

namespace ACE.Server.Tests.Economy
{
    [TestClass]
    public class PhaseAEconomyVendorTests
    {
        private uint _nextGuid = 0x71000001u;
        private static object _origPortalDat;
        private static bool _mockedPortalDat;

        [ClassInitialize]
        public static void SetUp(TestContext _)
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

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

                // Offline mock Weenie 321 for BuyItems_ValidateTransaction overflow test
                var hugeWeenie = new Weenie
                {
                    WeenieClassId = 321,
                    ClassName = "test_huge_weapon",
                    WeenieType = WeenieType.MeleeWeapon,
                    PropertiesInt = new Dictionary<PropertyInt, int>
                    {
                        [PropertyInt.ItemType] = (int)ItemType.MeleeWeapon,
                        [PropertyInt.Value] = int.MaxValue,
                        [PropertyInt.EncumbranceVal] = 1,
                    },
                    PropertiesString = new Dictionary<PropertyString, string>
                    {
                        [PropertyString.Name] = "Huge",
                    },
                    PropertiesFloat = new Dictionary<PropertyFloat, double>(),
                    PropertiesBool = new Dictionary<PropertyBool, bool>(),
                    PropertiesDID = new Dictionary<PropertyDataId, uint>(),
                };
                idCache.TryAdd(321u, hugeWeenie);
                nameCache.TryAdd("test_huge_weapon", 321u);
            }
        }

        [ClassCleanup]
        public static void TearDownClass()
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
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            TownEconomyManager.EnabledOverride = true;
            TownEconomyManager.ResetForTesting();
        }

        [TestCleanup]
        public void Cleanup()
        {
            TownEconomyManager.EnabledOverride = null;
            TownEconomyManager.ResetForTesting();
        }

        private uint AllocGuid() => _nextGuid++;

        private Vendor CreateTestVendor(uint wcid, uint cellId, string name = "Test Vendor", uint? altCurrency = null)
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
            if (altCurrency.HasValue)
                biota.PropertiesDID[PropertyDataId.AlternateCurrency] = altCurrency.Value;

            InitWorldObjectFields(vendor, guid, wcid, WeenieType.Vendor, biota, cellId);
            typeof(Vendor).GetField("DefaultItemsForSale", BindingFlags.Instance | BindingFlags.Public)?.SetValue(vendor, new Dictionary<ObjectGuid, WorldObject>());
            typeof(Vendor).GetField("UniqueItemsForSale", BindingFlags.Instance | BindingFlags.Public)?.SetValue(vendor, new Dictionary<ObjectGuid, WorldObject>());
            return vendor;
        }

        private SlumLord CreateTestSlumlord(uint cellId, string name = "Test Slumlord")
        {
            var guid = AllocGuid();
            var slumlord = (SlumLord)RuntimeHelpers.GetUninitializedObject(typeof(SlumLord));
            var biota = new Biota
            {
                Id = guid,
                WeenieClassId = 9550,
                WeenieType = WeenieType.SlumLord,
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesDID = new Dictionary<PropertyDataId, uint>(),
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = name },
                PropertiesPosition = new Dictionary<PositionType, PropertiesPosition>(),
            };
            InitWorldObjectFields(slumlord, guid, 9550, WeenieType.SlumLord, biota, cellId);
            return slumlord;
        }

        private WorldObject CreateTestItem(uint wcid, WeenieType weenieType, ItemType itemType, int value, int stackSize = 1, int? maxStack = null, string name = "TestItem", uint? spellDid = null, bool vendorService = false)
        {
            var guid = AllocGuid();
            var concreteType = maxStack.HasValue ? typeof(Stackable) : typeof(GenericObject);
            var wo = (WorldObject)RuntimeHelpers.GetUninitializedObject(concreteType);
            var biota = new Biota
            {
                Id = guid,
                WeenieClassId = wcid,
                WeenieType = weenieType,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.ItemType] = (int)itemType,
                    [PropertyInt.Value] = value * stackSize,
                },
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesDID = new Dictionary<PropertyDataId, uint>(),
                PropertiesString = new Dictionary<PropertyString, string>
                {
                    [PropertyString.Name] = name,
                    [PropertyString.PluralName] = name + "s",
                },
                PropertiesPosition = new Dictionary<PositionType, PropertiesPosition>(),
            };

            if (maxStack.HasValue)
            {
                biota.PropertiesInt[PropertyInt.MaxStackSize] = maxStack.Value;
                biota.PropertiesInt[PropertyInt.StackSize] = stackSize;
                biota.PropertiesInt[PropertyInt.StackUnitValue] = value;
            }
            if (spellDid.HasValue)
                biota.PropertiesDID[PropertyDataId.Spell] = spellDid.Value;
            if (vendorService)
                biota.PropertiesBool[PropertyBool.VendorService] = true;

            InitWorldObjectFields(wo, guid, wcid, weenieType, biota, 0xA9B40001u);
            return wo;
        }

        private Player CreateTestPlayer(uint cellId, int coinValue = 0)
        {
            var guid = AllocGuid();
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
            var biota = new Biota
            {
                Id = guid,
                WeenieClassId = 1,
                WeenieType = WeenieType.Creature,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.CoinValue] = coinValue,
                    [PropertyInt.EncumbranceVal] = 0,
                    [PropertyInt.MaxStructure] = 0,
                    [PropertyInt.ItemsCapacity] = 102,
                    [PropertyInt.ContainersCapacity] = 8,
                },
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesDID = new Dictionary<PropertyDataId, uint>(),
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = $"TestPlayer_{guid:X}" },
                PropertiesPosition = new Dictionary<PositionType, PropertiesPosition>(),
                PropertiesAttribute = new Dictionary<PropertyAttribute, PropertiesAttribute>
                {
                    [PropertyAttribute.Strength] = new PropertiesAttribute { InitLevel = 100, LevelFromCP = 0 },
                },
                PropertiesEnchantmentRegistry = new List<PropertiesEnchantmentRegistry>(),
                PropertiesCreateList = new List<PropertiesCreateList>(),
                PropertiesEmote = new List<PropertiesEmote>(),
            };
            InitWorldObjectFields(player, guid, 1, WeenieType.Creature, biota, cellId);
            typeof(Container).GetField("<Inventory>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(player, new Dictionary<ObjectGuid, WorldObject>());
            typeof(Container).GetField("InventoryLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(player, new ReaderWriterLockSlim());
            typeof(Container).GetField("inventoryLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(player, new ReaderWriterLockSlim());
            typeof(Creature).GetField("<EquippedObjects>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(player, new Dictionary<ObjectGuid, WorldObject>());
            var attrs = new Dictionary<PropertyAttribute, ACE.Server.WorldObjects.Entity.CreatureAttribute>
            {
                [PropertyAttribute.Strength] = new ACE.Server.WorldObjects.Entity.CreatureAttribute(player, PropertyAttribute.Strength)
            };
            typeof(Creature).GetField("Attributes", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(player, attrs);
            AttachSession(player);
            return player;
        }

        private static void InitWorldObjectFields(WorldObject wo, uint guid, uint wcid, WeenieType weenieType, Biota biota, uint cellId)
        {
            typeof(WorldObject).GetField("<Guid>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(wo, new ObjectGuid(guid));
            typeof(WorldObject).GetField("<WeenieClassId>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(wo, wcid);
            typeof(WorldObject).GetField("<Biota>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(wo, biota);
            typeof(WorldObject).GetField("ephemeralPositions", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(wo, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("positionCache", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(wo, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("BiotaDatabaseLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(wo, new ReaderWriterLockSlim());
            typeof(WorldObject).GetField("<Sequences>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(wo, new SequenceManager());
            wo.EnchantmentManager = new EnchantmentManagerWithCaching(wo);
            wo.Location = new Position(cellId, 20f, 20f, 10f, 0f, 0f, 0f, 1f);
        }

        private static Session AttachSession(Player player)
        {
            var session = (Session)RuntimeHelpers.GetUninitializedObject(typeof(Session));
            typeof(Session).GetField("<Player>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(session, player);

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
            typeof(NetworkSession).GetField("session", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(netSession, session);
            session.Network = netSession;
            typeof(Player).GetField("session", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(player, session);
            typeof(Player).GetField("<Session>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(player, session);
            return session;
        }

        private static int ReadApproachVendorNumItems(Session session, Vendor vendor)
        {
            var evt = new GameEventApproachVendor(session, vendor, 0);
            var bytes = evt.Data.ToArray();
            // GameEventApproachVendor binary format after GameEvent header (Guid 4, EventType 4):
            // Wait: use BinaryReader to locate vendor.Guid.Full then skip fixed fields:
            // vendor.Guid (4), MerchItemTypes (4), MinVal (4), MaxVal (4), DealMagic (4), BuyPrice (4), SellPrice (4), AltCurrency (4), AltCount (4), String16L, numItems (4)
            using var ms = new MemoryStream(bytes);
            using var br = new BinaryReader(ms);
            // GameEventMessage writes: MessageOpcode(4) + PlayerGuid(4) + Sequence(4) + EventType(4) = 16 bytes? Let's search for vendor.Guid.Full to be exact!
            var target = BitConverter.GetBytes(vendor.Guid.Full);
            int idx = -1;
            for (int i = 0; i <= bytes.Length - 4; i++)
            {
                if (bytes[i] == target[0] && bytes[i + 1] == target[1] && bytes[i + 2] == target[2] && bytes[i + 3] == target[3])
                {
                    idx = i;
                    break;
                }
            }
            Assert.IsTrue(idx >= 0, "Vendor Guid not found in GameEventApproachVendor payload");
            ms.Position = idx + 4 + 4 + 4 + 4 + 4 + 4 + 4 + 4 + 4; // skip vendorGuid + 8 uint/float fields
            ushort strLen = br.ReadUInt16();
            int paddedLen = ((2 + strLen + 3) / 4) * 4;
            ms.Position = idx + 36 + paddedLen;
            return br.ReadInt32();
        }

        private static (int NumItems, List<int> PackedQuantities) ReadApproachVendorPayload(Session session, Vendor vendor)
        {
            var evt = new GameEventApproachVendor(session, vendor, 0);
            var bytes = evt.Data.ToArray();
            var target = BitConverter.GetBytes(vendor.Guid.Full);
            int idx = -1;
            for (int i = 0; i <= bytes.Length - 4; i++)
            {
                if (bytes[i] == target[0] && bytes[i + 1] == target[1] && bytes[i + 2] == target[2] && bytes[i + 3] == target[3])
                {
                    idx = i;
                    break;
                }
            }
            Assert.IsTrue(idx >= 0);
            using var ms = new MemoryStream(bytes);
            using var br = new BinaryReader(ms);
            ms.Position = idx + 36;
            ushort strLen = br.ReadUInt16();
            int paddedLen = ((2 + strLen + 3) / 4) * 4;
            ms.Position = idx + 36 + paddedLen;
            int numItems = br.ReadInt32();
            var qtys = new List<int>();
            if (numItems > 0 && ms.Position + 4 <= ms.Length)
            {
                int packed = br.ReadInt32();
                int qty = packed & 0xFFFFFF;
                qtys.Add(qty);
            }
            return (numItems, qtys);
        }

        [TestMethod]
        public void Test01_ColdStartAndFiniteStockApproachVendorAndPurchaseDeduction()
        {
            var holtburg = TownRegistry.FindByName("Holtburg");
            var vendor = CreateTestVendor(666, 0xA9B40101u, "Holtburg Provisioner");
            var player = CreateTestPlayer(0xA9B40001u, coinValue: 10_000);
            var bread = CreateTestItem(258, WeenieType.Food, ItemType.Food, value: 10, stackSize: 1, maxStack: 100, name: "Apple");
            bread.VendorShopCreateListStackSize = -1;
            vendor.DefaultItemsForSale[bread.Guid] = bread;

            // Cold start: GameEventApproachVendor omits 0-stock items
            Assert.AreEqual(0, ReadApproachVendorNumItems(player.Session, vendor));

            // Purchase attempt fails when stock == 0
            Assert.IsFalse(TownEconomyManager.TryExecuteVendorPurchase(vendor, new List<WorldObject> { bread }, new List<WorldObject>(), 10, out var err));
            StringAssert.Contains(err, "out of stock");

            // Seed 5 apples into town_vendor_ledger
            TownEconomyManager.SeedVendorStock(holtburg.TownId, vendor.Guid.Full, bread.WeenieClassId, 5);
            var (numItems, qtys) = ReadApproachVendorPayload(player.Session, vendor);
            Assert.AreEqual(1, numItems);
            Assert.AreEqual(5, qtys[0]); // finite stock, never -1!

            // Buy 3 apples -> succeeds, 2 remaining, +30 pyreals in Holtburg treasury
            var bought3 = CreateTestItem(258, WeenieType.Food, ItemType.Food, value: 10, stackSize: 3, maxStack: 100, name: "Apple");
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorPurchase(vendor, new List<WorldObject> { bought3 }, new List<WorldObject>(), 30, out _));
            Assert.AreEqual(2, TownEconomyManager.GetVendorStock(holtburg.TownId, vendor.Guid.Full, bread.WeenieClassId));
            Assert.AreEqual(30L, TownEconomyManager.GetTreasuryPyreals(holtburg.TownId));

            // Attempt to buy remaining 2 + 1 (3) -> fails and leaves stock at 2
            Assert.IsFalse(TownEconomyManager.TryExecuteVendorPurchase(vendor, new List<WorldObject> { bought3 }, new List<WorldObject>(), 30, out _));
            Assert.AreEqual(2, TownEconomyManager.GetVendorStock(holtburg.TownId, vendor.Guid.Full, bread.WeenieClassId));
        }

        [TestMethod]
        public void Test02_SharedTownTillAndBuybackRefusalAtZero()
        {
            var shoushi = TownRegistry.FindByName("Shoushi");
            var vendor = CreateTestVendor(667, 0xDA550101u, "Shoushi Smith");
            var dagger = CreateTestItem(315, WeenieType.MeleeWeapon, ItemType.MeleeWeapon, value: 100, name: "Dagger");
            var sellDict = new Dictionary<uint, WorldObject> { [dagger.Guid.Full] = dagger };

            // Till is 0 -> MUST refuse buyback
            Assert.IsFalse(TownEconomyManager.TryExecuteVendorSellToTown(vendor, sellDict, 50, out var zeroErr));
            StringAssert.Contains(zeroErr, "cannot cover");
            Assert.AreEqual(0L, TownEconomyManager.GetTreasuryPyreals(shoushi.TownId));

            // Seed 49p -> still < 50p payout -> MUST refuse
            TownEconomyManager.SeedTownTill(shoushi.TownId, 49);
            Assert.IsFalse(TownEconomyManager.TryExecuteVendorSellToTown(vendor, sellDict, 50, out _));
            Assert.AreEqual(49L, TownEconomyManager.GetTreasuryPyreals(shoushi.TownId));

            // Seed 200p -> buyback succeeds, debits 50p -> 150p remaining
            TownEconomyManager.SeedTownTill(shoushi.TownId, 200);
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorSellToTown(vendor, sellDict, 50, out _));
            Assert.AreEqual(150L, TownEconomyManager.GetTreasuryPyreals(shoushi.TownId));

            // Selling stackable arrow shafts credits stock into town_vendor_ledger
            var arrows = CreateTestItem(300, WeenieType.Missile, ItemType.MissileWeapon, value: 2, stackSize: 25, maxStack: 250, name: "Arrow");
            var arrowDict = new Dictionary<uint, WorldObject> { [arrows.Guid.Full] = arrows };
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorSellToTown(vendor, arrowDict, 25, out _));
            Assert.AreEqual(125L, TownEconomyManager.GetTreasuryPyreals(shoushi.TownId));
            Assert.AreEqual(25, TownEconomyManager.GetVendorStock(shoushi.TownId, vendor.Guid.Full, arrows.WeenieClassId));
        }

        [TestMethod]
        public void Test03_MonarchTariffsPriceOverridesAndOverflowGuard()
        {
            var yaraq = TownRegistry.FindByName("Yaraq");
            var vendor = CreateTestVendor(668, 0x7D640101u, "Yaraq Merchant");
            var sword = CreateTestItem(320, WeenieType.MeleeWeapon, ItemType.MeleeWeapon, value: 1000, name: "Sword");
            vendor.DefaultItemsForSale[sword.Guid] = sword;
            TownEconomyManager.SeedVendorStock(yaraq.TownId, vendor.Guid.Full, sword.WeenieClassId, 10);

            TownEconomyManager.SetTownTariffs(yaraq.TownId, tariffBuyMul: 1.5f, tariffSellMul: 0.8f);
            Assert.AreEqual(1500u, vendor.GetEffectiveSellCost(sword));
            Assert.AreEqual(400, vendor.GetEffectiveBuyCost(sword, yaraq.TownId));

            // Explicit unit_price_override supersedes tariff multiplier
            TownEconomyManager.SetVendorPriceOverride(yaraq.TownId, vendor.Guid.Full, sword.WeenieClassId, 2222);
            Assert.AreEqual(2222u, vendor.GetEffectiveSellCost(sword));

            // Unknown item GUID is rejected in BuyItems_ValidateTransaction
            var player = CreateTestPlayer(0x7D640001u, coinValue: 100_000);
            Assert.IsFalse(vendor.BuyItems_ValidateTransaction(new List<ItemProfile> { new(1, 0xDEADBEEFu) }, player));

            // Overflow check (> uint.MaxValue) rejects transaction cleanly
            var hugeItem1 = CreateTestItem(321, WeenieType.MeleeWeapon, ItemType.MeleeWeapon, value: int.MaxValue, name: "Huge1");
            var hugeItem2 = CreateTestItem(321, WeenieType.MeleeWeapon, ItemType.MeleeWeapon, value: int.MaxValue, name: "Huge2");
            var hugeItem3 = CreateTestItem(321, WeenieType.MeleeWeapon, ItemType.MeleeWeapon, value: int.MaxValue, name: "Huge3");
            vendor.UniqueItemsForSale[hugeItem1.Guid] = hugeItem1;
            vendor.UniqueItemsForSale[hugeItem2.Guid] = hugeItem2;
            vendor.UniqueItemsForSale[hugeItem3.Guid] = hugeItem3;
            TownEconomyManager.SetVendorPriceOverride(yaraq.TownId, vendor.Guid.Full, 321, int.MaxValue);
            var overflowProfiles = new List<ItemProfile>
            {
                new(1, hugeItem1.Guid.Full),
                new(1, hugeItem2.Guid.Full),
                new(1, hugeItem3.Guid.Full),
            };
            Assert.IsFalse(vendor.BuyItems_ValidateTransaction(overflowProfiles, player));
        }

        [TestMethod]
        public void Test04_ConcurrentPurchasesAndBuybacksAreThreadSafe()
        {
            var cragstone = TownRegistry.FindByName("Cragstone");
            var vendor = CreateTestVendor(669, 0xBB9F0101u, "Cragstone Armorer");
            const uint itemWcid = 5001;
            TownEconomyManager.SeedVendorStock(cragstone.TownId, vendor.Guid.Full, itemWcid, 50);
            TownEconomyManager.SeedTownTill(cragstone.TownId, 10_000);

            int purchaseSuccess = 0;
            int withdrawSuccess = 0;

            var tasks = new List<Task>();
            for (int i = 0; i < 100; i++)
            {
                tasks.Add(Task.Run(() =>
                {
                    var item = CreateTestItem(itemWcid, WeenieType.MeleeWeapon, ItemType.MeleeWeapon, value: 100, name: "Axe");
                    if (TownEconomyManager.TryExecuteVendorPurchase(vendor, new List<WorldObject> { item }, new List<WorldObject>(), 100, out _))
                        Interlocked.Increment(ref purchaseSuccess);
                }));
                tasks.Add(Task.Run(() =>
                {
                    if (TownEconomyManager.TryWithdrawFromTownTill(cragstone.TownId, 500, "test", out _))
                        Interlocked.Increment(ref withdrawSuccess);
                }));
            }
            Task.WaitAll(tasks.ToArray());

            Assert.AreEqual(50, purchaseSuccess);
            Assert.AreEqual(0, TownEconomyManager.GetVendorStock(cragstone.TownId, vendor.Guid.Full, itemWcid));
            // Initial 10,000 + 50*100 = 15,000 total available; exact balance invariant holds
            Assert.AreEqual(10_000L + 50L * 100L - (withdrawSuccess * 500L), TownEconomyManager.GetTreasuryPyreals(cragstone.TownId));
        }

        [TestMethod]
        public void Test05_FestivalVendor70263CoinListingsAndSeasonalVendorsAreHardDisabled()
        {
            var holtburgVendor = CreateTestVendor(670, 0xA9B40101u, "Normal Vendor");
            var pyrealListing = CreateTestItem(273, WeenieType.Coin, ItemType.Money, value: 1, stackSize: 100, maxStack: 25000, name: "Pyreal");
            holtburgVendor.DefaultItemsForSale[pyrealListing.Guid] = pyrealListing;

            var player = CreateTestPlayer(0xA9B40001u, coinValue: 10_000);

            // ApproachVendor omits Pyreal (273) listings
            Assert.AreEqual(0, ReadApproachVendorNumItems(player.Session, holtburgVendor));

            // BuyItems_ValidateTransaction rejects Pyreal (273) listing
            Assert.IsFalse(holtburgVendor.BuyItems_ValidateTransaction(new List<ItemProfile> { new(1, pyrealListing.Guid.Full) }, player));

            // 70263 Festival Vendor, 5765 Snowman, 5767 Giant Snowman are hard-disabled
            foreach (var badWcid in new[] { 70263u, 5765u, 5767u, 26694u })
            {
                var badVendor = CreateTestVendor(badWcid, 0xA9B40101u, "Disabled");
                var apple = CreateTestItem(258, WeenieType.Food, ItemType.Food, value: 1, name: "Apple");
                badVendor.DefaultItemsForSale[apple.Guid] = apple;
                Assert.IsFalse(badVendor.BuyItems_ValidateTransaction(new List<ItemProfile> { new(1, apple.Guid.Full) }, player));
            }
        }

        [TestMethod]
        public void Test06_TradeNoteClearinghouseIsStrict1To1AndConservesAcrossTowns()
        {
            var holtburg = TownRegistry.FindByName("Holtburg");
            var sanamar = TownRegistry.FindByName("Sanamar");
            var holtBroker = CreateTestVendor(671, 0xA9B40101u, "Holtburg Broker");
            var sanBroker = CreateTestVendor(672, 0x33D90101u, "Sanamar Broker");

            var note10k = CreateTestItem(2625, WeenieType.Stackable, ItemType.PromissoryNote, value: 10_000, stackSize: 1, maxStack: 250, name: "Trade Note (10,000)");
            holtBroker.DefaultItemsForSale[note10k.Guid] = note10k;

            // Strict 1:1 rate (not 1.15!)
            Assert.AreEqual(10_000u, holtBroker.GetEffectiveSellCost(note10k));

            // Missing parchment / ink -> fails
            Assert.IsFalse(TownEconomyManager.TryExecuteVendorPurchase(holtBroker, new List<WorldObject> { note10k }, new List<WorldObject>(), 10_000, out var noPaper));
            StringAssert.Contains(noPaper, "parchment");

            // Seed Parchment (365) + Ink ("arcane_ink") in Holtburg
            TownEconomyManager.SeedVendorStock(holtburg.TownId, holtBroker.Guid.Full, TownEconomyManager.ParchmentWcid, 2);
            TownEconomyManager.SeedWarehouseStock(holtburg.TownId, "arcane_ink", 2);

            // Issue 1x 10,000p Trade Note -> consumes 1 Parchment + 1 Ink, deposits 10,000p to Holtburg treasury & clearinghouse reserve
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorPurchase(holtBroker, new List<WorldObject> { note10k }, new List<WorldObject>(), 10_000, out _));
            Assert.AreEqual(1, TownEconomyManager.GetVendorStock(holtburg.TownId, holtBroker.Guid.Full, TownEconomyManager.ParchmentWcid));
            Assert.AreEqual(1, TownEconomyManager.GetWarehouseStockQty(holtburg.TownId, "arcane_ink"));
            Assert.AreEqual(10_000L, TownEconomyManager.GetTreasuryPyreals(holtburg.TownId));
            Assert.AreEqual(10_000L, TownEconomyManager.GetClearinghouseReservePyreals(holtburg.TownId));

            // Redeem at Sanamar while Sanamar till is 0 -> suspended!
            var redeemDict = new Dictionary<uint, WorldObject> { [note10k.Guid.Full] = note10k };
            Assert.IsFalse(TownEconomyManager.TryExecuteVendorSellToTown(sanBroker, redeemDict, 10_000, out var suspendedErr));
            StringAssert.Contains(suspendedErr, "Clearinghouse suspended");

            // Seed Sanamar with 15,000p till, then redeem 10,000p note -> Sanamar pays 10k and clears 10k from Holtburg reserve!
            TownEconomyManager.SeedTownTill(sanamar.TownId, 15_000);
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorSellToTown(sanBroker, redeemDict, 10_000, out _));
            Assert.AreEqual(0L, TownEconomyManager.GetTreasuryPyreals(holtburg.TownId));
            Assert.AreEqual(0L, TownEconomyManager.GetClearinghouseReservePyreals(holtburg.TownId));
            Assert.AreEqual(15_000L, TownEconomyManager.GetTreasuryPyreals(sanamar.TownId));
        }

        [TestMethod]
        public void Test07_ScrivenerAndSpellServiceReagentDrawAndDryFailure()
        {
            var zaikhal = TownRegistry.FindByName("Zaikhal");
            var scrivener = CreateTestVendor(673, 0x80900101u, "Zaikhal Scrivener");
            var archmage = CreateTestVendor(674, 0x80900101u, "Zaikhal Archmage");

            var scroll = CreateTestItem(2900, WeenieType.Scroll, ItemType.Writable, value: 100, name: "Scroll of Flame Bolt", spellDid: 27);
            var service = CreateTestItem(9900, WeenieType.Generic, ItemType.Service, value: 250, name: "Service of Strength", spellDid: 1, vendorService: true);

            // Dry reagents -> both fail with "Out of reagents"
            Assert.IsFalse(TownEconomyManager.TryExecuteVendorPurchase(scrivener, new List<WorldObject> { scroll }, new List<WorldObject>(), 100, out var scrollErr));
            Assert.AreEqual("Out of reagents", scrollErr);
            Assert.IsFalse(TownEconomyManager.TryExecuteVendorPurchase(archmage, new List<WorldObject> { service }, new List<WorldObject>(), 250, out var svcErr));
            Assert.AreEqual("Out of reagents", svcErr);

            // Seed Parchment + Ink + Scarab for Scrivener, and Taper + Herb for Spell-Service
            TownEconomyManager.SeedVendorStock(zaikhal.TownId, scrivener.Guid.Full, TownEconomyManager.ParchmentWcid, 1);
            TownEconomyManager.SeedWarehouseStock(zaikhal.TownId, "arcane_ink", 1);
            TownEconomyManager.SeedWarehouseStock(zaikhal.TownId, "scarab", 2);
            TownEconomyManager.SeedWarehouseStock(zaikhal.TownId, "paraffin_taper", 1);
            TownEconomyManager.SeedWarehouseStock(zaikhal.TownId, "herb", 1);

            Assert.IsTrue(TownEconomyManager.TryExecuteVendorPurchase(scrivener, new List<WorldObject> { scroll }, new List<WorldObject>(), 100, out _));
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorPurchase(archmage, new List<WorldObject> { service }, new List<WorldObject>(), 250, out _));
            Assert.AreEqual(350L, TownEconomyManager.GetTreasuryPyreals(zaikhal.TownId));

            // Subsequent purchase fails again once reagents are exhausted
            Assert.IsFalse(TownEconomyManager.TryExecuteVendorPurchase(archmage, new List<WorldObject> { service }, new List<WorldObject>(), 250, out var dryAgain));
            Assert.AreEqual("Out of reagents", dryAgain);
        }

        [TestMethod]
        public void Test08_AltCurrencyPreservesSocietyTokensAndRoutes250kTradeNoteRevenue()
        {
            var holtburg = TownRegistry.FindByName("Holtburg");
            var sanamar = TownRegistry.FindByName("Sanamar");

            // Society Quartermaster in Celestial Hand indoor dungeon (0x00B7) -> townId == 0, zero pyreal change
            var societyVendor = CreateTestVendor(38574, 0x00B70100u, "Celestial Hand Quartermaster", altCurrency: 38234);
            var societyItem = CreateTestItem(38500, WeenieType.Generic, ItemType.Misc, value: 10, name: "Society Writ");
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorPurchase(societyVendor, new List<WorldObject> { societyItem }, new List<WorldObject>(), 10, out _));

            // Issue 2x 250k Trade Notes through Sanamar's Clearinghouse first (strict conservation)
            var sanBroker = CreateTestVendor(672, 0x33D90101u, "Sanamar Broker");
            TownEconomyManager.SeedVendorStock(sanamar.TownId, sanBroker.Guid.Full, TownEconomyManager.ParchmentWcid, 2);
            TownEconomyManager.SeedWarehouseStock(sanamar.TownId, "arcane_ink", 2);
            var note250kStack = CreateTestItem(TownEconomyManager.TradeNote250kWcid, WeenieType.Stackable, ItemType.PromissoryNote, value: 250_000, stackSize: 2, maxStack: 250, name: "Trade Note (250,000)");
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorPurchase(sanBroker, new List<WorldObject> { note250kStack }, new List<WorldObject>(), 500_000, out _));
            Assert.AreEqual(500_000L, TownEconomyManager.GetTreasuryPyreals(sanamar.TownId));
            Assert.AreEqual(500_000L, TownEconomyManager.GetClearinghouseReservePyreals(sanamar.TownId));

            // Holtburg 250k Trade Note vendor (Ianto 42428) -> settles 500,000p from Sanamar clearinghouse into Holtburg treasury!
            var ianto = CreateTestVendor(42428, 0xA9B40101u, "Ianto", altCurrency: TownEconomyManager.TradeNote250kWcid);
            var highItem = CreateTestItem(42400, WeenieType.Generic, ItemType.Misc, value: 2, name: "Aetheria Token");
            TownEconomyManager.SeedVendorStock(holtburg.TownId, ianto.Guid.Full, highItem.WeenieClassId, 5);

            Assert.IsTrue(TownEconomyManager.TryExecuteVendorPurchase(ianto, new List<WorldObject> { highItem }, new List<WorldObject>(), 2, out _));
            Assert.AreEqual(500_000L, TownEconomyManager.GetTreasuryPyreals(holtburg.TownId));
            Assert.AreEqual(0L, TownEconomyManager.GetTreasuryPyreals(sanamar.TownId));
            Assert.AreEqual(0L, TownEconomyManager.GetClearinghouseReservePyreals(sanamar.TownId));
        }

        [TestMethod]
        public void Test09_SlumlordRoutes100PercentOfPurchaseAndRentToControllingTownTreasury()
        {
            var holtburg = TownRegistry.FindByName("Holtburg");
            var cragstone = TownRegistry.FindByName("Cragstone");
            var sanamar = TownRegistry.FindByName("Sanamar");

            // Issue 4x 50k Trade Notes (200,000p) via Sanamar Clearinghouse first
            var sanBroker = CreateTestVendor(672, 0x33D90101u, "Sanamar Broker");
            TownEconomyManager.SeedVendorStock(sanamar.TownId, sanBroker.Guid.Full, TownEconomyManager.ParchmentWcid, 4);
            TownEconomyManager.SeedWarehouseStock(sanamar.TownId, "arcane_ink", 4);
            var notes50k = CreateTestItem(2626, WeenieType.Stackable, ItemType.PromissoryNote, value: 50_000, stackSize: 4, maxStack: 250, name: "Trade Note (50,000)");
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorPurchase(sanBroker, new List<WorldObject> { notes50k }, new List<WorldObject>(), 200_000, out _));

            // Overworld cottage Slumlord in Holtburg
            var holtSlumlord = CreateTestSlumlord(0xA9B40001u, "Holtburg Cottage Slumlord");
            var payments = new List<(uint, ItemType?, long, int)>
            {
                (273u, ItemType.Money, 1L, 100_000),              // 100,000 pyreal coins
                (2626u, ItemType.PromissoryNote, 50_000L, 4),    // 4x 50k Trade Notes = 200,000p
                (11710u, ItemType.Misc, 1L, 1),                  // 1x Writ of Refuge (non-pyreal)
            };
            var routed = TownEconomyManager.RecordSlumlordPayment(holtSlumlord, payments, "house_buy");
            Assert.AreEqual(300_000L, routed);
            Assert.AreEqual(300_000L, TownEconomyManager.GetTreasuryPyreals(holtburg.TownId));
            Assert.AreEqual(0L, TownEconomyManager.GetTreasuryPyreals(sanamar.TownId));
            Assert.AreEqual(0L, TownEconomyManager.GetClearinghouseReservePyreals(sanamar.TownId));

            // Apartment Slumlord inside Sanctum Residential Halls (0x5360) -> routes to Cragstone
            var aptSlumlord = CreateTestSlumlord(0x53600100u, "Sanctum Apartment Slumlord");
            var rentPayments = new List<(uint, ItemType?, long, int)>
            {
                (273u, ItemType.Money, 1L, 10_000),
            };
            TownEconomyManager.RecordSlumlordPayment(aptSlumlord, rentPayments, "house_rent");
            Assert.AreEqual(10_000L, TownEconomyManager.GetTreasuryPyreals(cragstone.TownId));
        }

        [TestMethod]
        public void Test10_TrophyCollectorBlocksInfiniteCoinMintingAndConvertsToProcurementDesk()
        {
            var holtburg = TownRegistry.FindByName("Holtburg");
            var collector = CreateTestItem(3917, WeenieType.Creature, ItemType.None, value: 0, name: "Collector");
            collector.Location = new Position(0xA9B40001u, 30f, 30f, 10f, 0f, 0f, 0f, 1f);

            var hide = CreateTestItem(4500, WeenieType.Generic, ItemType.Misc, value: 50, name: "Gromnie Hide");

            // Repeatable Quest == null Give emote with Pyreal (273) is detected
            var repeatableEmote = new PropertiesEmote
            {
                Category = EmoteCategory.Give,
                Quest = null,
                PropertiesEmoteAction = new List<PropertiesEmoteAction>
                {
                    new() { Type = (uint)EmoteType.Give, WeenieClassId = 273, StackSize = 500 }
                }
            };
            Assert.IsTrue(TownEconomyManager.IsRepeatableCoinEmote(repeatableEmote, out var rewardWcid, out var rewardAmt));
            Assert.AreEqual(273u, rewardWcid);
            Assert.AreEqual(500, rewardAmt);

            // Quest-locked emote is NOT intercepted
            var questEmote = new PropertiesEmote
            {
                Category = EmoteCategory.Give,
                Quest = "OneTimeQuestFlag",
                PropertiesEmoteAction = repeatableEmote.PropertiesEmoteAction
            };
            Assert.IsFalse(TownEconomyManager.IsRepeatableCoinEmote(questEmote, out _, out _));

            // With no Monarch bounty -> blocked (zero pyreals minted!)
            Assert.IsFalse(TownEconomyManager.TryHandleTrophyTurnIn(collector, hide, out _, out _));

            // Set Monarch bounty of 250p per Gromnie Hide (max 3), but Town Till is 0 -> refused
            TownEconomyManager.SetProcurementBounty(holtburg.TownId, hide.WeenieClassId, "raw_hide", 250, 3);
            Assert.IsFalse(TownEconomyManager.TryHandleTrophyTurnIn(collector, hide, out _, out _));

            // Seed Town Till with 1,000p -> turn-in pays 250p from till and stocks 1x raw_hide into town_warehouse_stock
            TownEconomyManager.SeedTownTill(holtburg.TownId, 1_000);
            Assert.IsTrue(TownEconomyManager.TryHandleTrophyTurnIn(collector, hide, out var paid, out _));
            Assert.AreEqual(250L, paid);
            Assert.AreEqual(750L, TownEconomyManager.GetTreasuryPyreals(holtburg.TownId));
            Assert.AreEqual(1, TownEconomyManager.GetWarehouseStockQty(holtburg.TownId, "raw_hide"));
            Assert.AreEqual(2, TownEconomyManager.GetProcurementBounty(holtburg.TownId, hide.WeenieClassId).RemainingQty);
        }

        [TestMethod]
        public void Test11_UniqueItemsDoNotRotWhenPhysicalEconomyEnabledAndVanillaRestoresWhenDisabled()
        {
            var holtburg = TownRegistry.FindByName("Holtburg");
            var vendor = CreateTestVendor(675, 0xA9B40101u, "Holtburg Trader");
            var player = CreateTestPlayer(0xA9B40001u, coinValue: 1_000);
            var uniqueSword = CreateTestItem(330, WeenieType.MeleeWeapon, ItemType.MeleeWeapon, value: 500, name: "Sold Loot Blade");
            uniqueSword.SoldTimestamp = 1; // ancient timestamp (would rot immediately in vanilla)
            vendor.UniqueItemsForSale[uniqueSword.Guid] = uniqueSword;

            // RotUniques is skipped when physical economy is enabled
            typeof(Vendor).GetMethod("RotUniques", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(vendor, null);
            Assert.AreEqual(1, vendor.UniqueItemsForSale.Count);

            // ApproachVendor sends unique item with finite qty 1 (not -1)
            var (numItems, qtys) = ReadApproachVendorPayload(player.Session, vendor);
            Assert.AreEqual(1, numItems);
            Assert.AreEqual(1, qtys[0]);

            // When physical_economy_enabled is false, vanilla PromissoryNote 1.15x rate and -1 unlimited supply restore
            TownEconomyManager.EnabledOverride = false;
            var note = CreateTestItem(2625, WeenieType.Stackable, ItemType.PromissoryNote, value: 10_000, stackSize: 1, maxStack: 250, name: "Trade Note (10,000)");
            note.VendorShopCreateListStackSize = -1;
            vendor.DefaultItemsForSale[note.Guid] = note;
            Assert.AreEqual(11_500u, vendor.GetEffectiveSellCost(note));
            Assert.AreEqual(2, ReadApproachVendorNumItems(player.Session, vendor));
        }

        [TestMethod]
        public void Test12_EmoteManagerBlocksRepeatableUnbackedCoinGiveWhenEnabled()
        {
            var npc = CreateTestItem(3917, WeenieType.Creature, ItemType.None, value: 0, name: "Collector");
            var player = CreateTestPlayer(0xA9B40001u, coinValue: 0);
            var emoteMgr = new EmoteManager(npc);
            typeof(WorldObject).GetField("<EmoteManager>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(npc, emoteMgr);

            var repeatableSet = new PropertiesEmote
            {
                Category = EmoteCategory.Give,
                Quest = null,
            };
            var giveAction = new PropertiesEmoteAction
            {
                Type = (uint)EmoteType.Give,
                WeenieClassId = 273,
                StackSize = 500,
            };

            // Executing repeatable Give coin emote under physical_economy_enabled == true does not throw or spawn coins
            var delay = emoteMgr.ExecuteEmote(repeatableSet, giveAction, player);
            Assert.AreEqual(0.0f, delay);
            Assert.AreEqual(0, player.CoinValue ?? 0);
        }

        [TestMethod]
        public void Test13_ConcurrentCrossTownTradeNoteRedemptions_DoNotDeadlockAndConservePyreals()
        {
            var holtburg = TownRegistry.FindByName("Holtburg");
            var sanamar = TownRegistry.FindByName("Sanamar");
            var holtBroker = CreateTestVendor(671, 0xA9B40101u, "Holtburg Broker");
            var sanBroker = CreateTestVendor(672, 0x33D90101u, "Sanamar Broker");

            const int rounds = 200;
            TownEconomyManager.SeedVendorStock(holtburg.TownId, holtBroker.Guid.Full, TownEconomyManager.ParchmentWcid, rounds);
            TownEconomyManager.SeedWarehouseStock(holtburg.TownId, "arcane_ink", rounds);
            TownEconomyManager.SeedVendorStock(sanamar.TownId, sanBroker.Guid.Full, TownEconomyManager.ParchmentWcid, rounds);
            TownEconomyManager.SeedWarehouseStock(sanamar.TownId, "arcane_ink", rounds);
            TownEconomyManager.SeedTownTill(holtburg.TownId, 500_000);
            TownEconomyManager.SeedTownTill(sanamar.TownId, 500_000);

            var note1k = CreateTestItem(2623, WeenieType.Stackable, ItemType.PromissoryNote, value: 1_000, stackSize: 1, maxStack: 250, name: "Trade Note (1,000)");
            for (int i = 0; i < rounds; i++)
            {
                Assert.IsTrue(TownEconomyManager.TryExecuteVendorPurchase(holtBroker, new List<WorldObject> { note1k }, new List<WorldObject>(), 1_000, out _));
                Assert.IsTrue(TownEconomyManager.TryExecuteVendorPurchase(sanBroker, new List<WorldObject> { note1k }, new List<WorldObject>(), 1_000, out _));
            }

            // Concurrent cross-town redemptions & 20630 purchases across Town 1 and Town 2 MUST NEVER ABBA-deadlock
            var t1 = Task.Run(() =>
            {
                var sellDict = new Dictionary<uint, WorldObject> { [note1k.Guid.Full] = note1k };
                for (int i = 0; i < rounds; i++)
                    Assert.IsTrue(TownEconomyManager.TryExecuteVendorSellToTown(sanBroker, sellDict, 1_000, out _));
            });

            var t2 = Task.Run(() =>
            {
                var sellDict = new Dictionary<uint, WorldObject> { [note1k.Guid.Full] = note1k };
                for (int i = 0; i < rounds; i++)
                    Assert.IsTrue(TownEconomyManager.TryExecuteVendorSellToTown(holtBroker, sellDict, 1_000, out _));
            });

            var completed = Task.WaitAll(new[] { t1, t2 }, TimeSpan.FromSeconds(5));
            Assert.IsTrue(completed, "Deadlock detected in concurrent cross-town Trade Note redemptions!");

            Assert.AreEqual(0L, TownEconomyManager.GetClearinghouseReservePyreals(holtburg.TownId));
            Assert.AreEqual(0L, TownEconomyManager.GetClearinghouseReservePyreals(sanamar.TownId));
            Assert.AreEqual(1_000_000L, TownEconomyManager.GetTreasuryPyreals(holtburg.TownId) + TownEconomyManager.GetTreasuryPyreals(sanamar.TownId));
        }

        [TestMethod]
        public void Test14_TradeNote1To1_IsImmuneToTariffsAndPriceOverrides()
        {
            var holtburg = TownRegistry.FindByName("Holtburg");
            var broker = CreateTestVendor(671, 0xA9B40101u, "Holtburg Broker");
            var note250k = CreateTestItem(TownEconomyManager.TradeNote250kWcid, WeenieType.Stackable, ItemType.PromissoryNote, value: 250_000, stackSize: 1, maxStack: 250, name: "Trade Note (250,000)");
            broker.DefaultItemsForSale[note250k.Guid] = note250k;

            // Monarch sets low buy tariff & zero sell tariff + explicit 1p override
            TownEconomyManager.SetTownTariffs(holtburg.TownId, tariffBuyMul: 0.5f, tariffSellMul: 0.0f);
            TownEconomyManager.SetVendorPriceOverride(holtburg.TownId, broker.Guid.Full, TownEconomyManager.TradeNote250kWcid, 1);

            Assert.AreEqual(250_000u, broker.GetEffectiveSellCost(note250k));
            Assert.AreEqual(250_000, broker.GetEffectiveBuyCost(note250k, holtburg.TownId));

            // Even with higher buy/sell tariffs, PromissoryNote remains strictly 1:1
            TownEconomyManager.SetTownTariffs(holtburg.TownId, tariffBuyMul: 2.5f, tariffSellMul: 1.0f);
            Assert.AreEqual(250_000u, broker.GetEffectiveSellCost(note250k));
            Assert.AreEqual(250_000, broker.GetEffectiveBuyCost(note250k, holtburg.TownId));
        }

        [TestMethod]
        public void Test15_ClearinghouseReserveRingFenced_PreservesUnpaidLiabilityAndZeroMintingOnEmptyReserve()
        {
            var holtburg = TownRegistry.FindByName("Holtburg");
            var sanamar = TownRegistry.FindByName("Sanamar");
            var hebianto = TownRegistry.FindByName("Hebian-To");
            var holtBroker = CreateTestVendor(671, 0xA9B40101u, "Holtburg Broker");
            var sanBroker = CreateTestVendor(672, 0x33D90101u, "Sanamar Broker");
            var ianto = CreateTestVendor(42428, 0xA9B40101u, "Ianto", altCurrency: TownEconomyManager.TradeNote250kWcid);
            var highItem = CreateTestItem(42400, WeenieType.Generic, ItemType.Misc, value: 1, name: "Aetheria Token");
            TownEconomyManager.SeedVendorStock(holtburg.TownId, ianto.Guid.Full, highItem.WeenieClassId, 5);

            // 1. Negative test: totalReserve == 0 MUST NOT mint pyreals on Ianto (20630) or Slumlord
            Assert.IsFalse(TownEconomyManager.TryExecuteVendorPurchase(ianto, new List<WorldObject> { highItem }, new List<WorldObject>(), 1, out var noReserveErr));
            StringAssert.Contains(noReserveErr, "Clearinghouse suspended");
            Assert.AreEqual(0L, TownEconomyManager.GetTreasuryPyreals(holtburg.TownId));
            Assert.AreEqual(5, TownEconomyManager.GetVendorStock(holtburg.TownId, ianto.Guid.Full, highItem.WeenieClassId));

            var holtSlumlord = CreateTestSlumlord(0xA9B40001u, "Holtburg Slumlord");
            var unbackedNotes = new List<(uint, ItemType?, long, int)>
            {
                (TownEconomyManager.TradeNote250kWcid, ItemType.PromissoryNote, 250_000L, 1),
            };
            Assert.AreEqual(0L, TownEconomyManager.RecordSlumlordPayment(holtSlumlord, unbackedNotes, "house_buy"));
            Assert.AreEqual(0L, TownEconomyManager.GetTreasuryPyreals(holtburg.TownId));

            // 2. Unrelated 100p reserve in Hebian-To MUST NOT be drained or accepted for a 250k Ianto purchase
            var hebBroker = CreateTestVendor(673, 0xE64E0101u, "Hebian-To Broker");
            TownEconomyManager.SeedVendorStock(hebianto.TownId, hebBroker.Guid.Full, TownEconomyManager.ParchmentWcid, 1);
            TownEconomyManager.SeedWarehouseStock(hebianto.TownId, "arcane_ink", 1);
            var note100 = CreateTestItem(2621, WeenieType.Stackable, ItemType.PromissoryNote, value: 100, stackSize: 1, maxStack: 250, name: "Trade Note (100)");
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorPurchase(hebBroker, new List<WorldObject> { note100 }, new List<WorldObject>(), 100, out _));
            Assert.IsFalse(TownEconomyManager.TryExecuteVendorPurchase(ianto, new List<WorldObject> { highItem }, new List<WorldObject>(), 1, out _));
            Assert.AreEqual(100L, TownEconomyManager.GetClearinghouseReservePyreals(hebianto.TownId));
            Assert.AreEqual(0L, TownEconomyManager.GetTreasuryPyreals(holtburg.TownId));

            // 3. ClearinghouseReservePyreals is ring-fenced against regular buybacks, withdrawals, and trophy bounties
            TownEconomyManager.SeedVendorStock(holtburg.TownId, holtBroker.Guid.Full, TownEconomyManager.ParchmentWcid, 1);
            TownEconomyManager.SeedWarehouseStock(holtburg.TownId, "arcane_ink", 1);
            var note10k = CreateTestItem(2625, WeenieType.Stackable, ItemType.PromissoryNote, value: 10_000, stackSize: 1, maxStack: 250, name: "Trade Note (10,000)");
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorPurchase(holtBroker, new List<WorldObject> { note10k }, new List<WorldObject>(), 10_000, out _));

            var sword = CreateTestItem(320, WeenieType.MeleeWeapon, ItemType.MeleeWeapon, value: 10_000, name: "Sword");
            var swordDict = new Dictionary<uint, WorldObject> { [sword.Guid.Full] = sword };
            Assert.IsFalse(TownEconomyManager.TryExecuteVendorSellToTown(holtBroker, swordDict, 5_000, out _));
            Assert.IsFalse(TownEconomyManager.TryWithdrawFromTownTill(holtburg.TownId, 1, "test", out _));

            var collector = CreateTestItem(3917, WeenieType.Creature, ItemType.None, value: 0, name: "Collector");
            collector.Location = new Position(0xA9B40001u, 30f, 30f, 10f, 0f, 0f, 0f, 1f);
            var hide = CreateTestItem(4500, WeenieType.Generic, ItemType.Misc, value: 50, name: "Gromnie Hide");
            TownEconomyManager.SetProcurementBounty(holtburg.TownId, hide.WeenieClassId, "raw_hide", 250, 1);
            Assert.IsFalse(TownEconomyManager.CanHandleTrophyTurnIn(collector, hide, out _));
            Assert.IsFalse(TownEconomyManager.TryHandleTrophyTurnIn(collector, hide, out _, out _));

            // 4. If an issuing town's Treasury < Reserve (e.g. partial insolvency), cross-town redemption only subtracts transferable
            TownEconomyManager.SeedTownTill(holtburg.TownId, 4_000); // reserve is 10,000, treasury only 4,000
            TownEconomyManager.SeedTownTill(sanamar.TownId, 15_000);
            var noteDict = new Dictionary<uint, WorldObject> { [note10k.Guid.Full] = note10k };
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorSellToTown(sanBroker, noteDict, 10_000, out _));
            Assert.AreEqual(0L, TownEconomyManager.GetTreasuryPyreals(holtburg.TownId));
            Assert.AreEqual(6_000L, TownEconomyManager.GetClearinghouseReservePyreals(holtburg.TownId)); // 6,000 unpaid liability preserved!
            Assert.AreEqual(0L, TownEconomyManager.GetClearinghouseReservePyreals(hebianto.TownId)); // 100p from Hebian-To also cleared
            Assert.AreEqual(9_100L, TownEconomyManager.GetTreasuryPyreals(sanamar.TownId)); // 15k - 10k + 4k + 100 = 9.1k (Δ == 0)
        }

        [TestMethod]
        public void Test16_TrophyCollector_StackedTurnInOnlyCreditsOneUnitAndChecksBeforeRemoval()
        {
            var holtburg = TownRegistry.FindByName("Holtburg");
            var collector = CreateTestItem(3917, WeenieType.Creature, ItemType.None, value: 0, name: "Collector");
            collector.Location = new Position(0xA9B40001u, 30f, 30f, 10f, 0f, 0f, 0f, 1f);

            var stackedHide = CreateTestItem(4500, WeenieType.Stackable, ItemType.Misc, value: 50, stackSize: 5, maxStack: 100, name: "Gromnie Hide");

            // Pre-check with no bounty does not mutate anything
            Assert.IsFalse(TownEconomyManager.CanHandleTrophyTurnIn(collector, stackedHide, out _));

            TownEconomyManager.SetProcurementBounty(holtburg.TownId, stackedHide.WeenieClassId, "raw_hide", 250, 5);
            TownEconomyManager.SeedTownTill(holtburg.TownId, 1_000);

            Assert.IsTrue(TownEconomyManager.CanHandleTrophyTurnIn(collector, stackedHide, out _));
            Assert.IsTrue(TownEconomyManager.TryHandleTrophyTurnIn(collector, stackedHide, out var paid, out _));
            Assert.AreEqual(250L, paid);
            Assert.AreEqual(750L, TownEconomyManager.GetTreasuryPyreals(holtburg.TownId));
            Assert.AreEqual(1, TownEconomyManager.GetWarehouseStockQty(holtburg.TownId, "raw_hide")); // 1, NOT 5!
            Assert.AreEqual(4, TownEconomyManager.GetProcurementBounty(holtburg.TownId, stackedHide.WeenieClassId).RemainingQty);
        }

        [TestMethod]
        public void Test17_TariffArbitrageClamp_AndZeroSellMulRefusesBuyback()
        {
            var yaraq = TownRegistry.FindByName("Yaraq");
            var vendor = CreateTestVendor(668, 0x7D640101u, "Yaraq Merchant");
            var sword = CreateTestItem(320, WeenieType.MeleeWeapon, ItemType.MeleeWeapon, value: 10_000, name: "Sword");

            // Attempt buy-low sell-high arbitrage tariffs (0.01 buy, 2.0 sell) -> clamped!
            TownEconomyManager.SetTownTariffs(yaraq.TownId, tariffBuyMul: 0.01f, tariffSellMul: 2.0f);
            var (buyMul, sellMul) = TownEconomyManager.GetTariffs(yaraq.TownId);
            Assert.IsTrue(buyMul >= 0.5f);
            Assert.IsTrue(sellMul <= buyMul);
            Assert.IsTrue(sellMul <= 1.0f);
            var sellToPlayerCost = vendor.GetEffectiveSellCost(sword);
            var buyFromPlayerCost = vendor.GetEffectiveBuyCost(sword, yaraq.TownId);
            Assert.IsTrue(sellToPlayerCost >= (uint)buyFromPlayerCost, $"Arbitrage leaked: sellToPlayer={sellToPlayerCost} < buyFromPlayer={buyFromPlayerCost}");

            // tariffSellMul == 0.0f MUST return 0 (not 1p floor) and refuse buyback
            TownEconomyManager.SeedTownTill(yaraq.TownId, 10_000);
            TownEconomyManager.SetTownTariffs(yaraq.TownId, tariffBuyMul: 1.0f, tariffSellMul: 0.0f);
            var zeroBuyCost = vendor.GetEffectiveBuyCost(sword, yaraq.TownId);
            Assert.AreEqual(0, zeroBuyCost);
            var sellDict = new Dictionary<uint, WorldObject> { [sword.Guid.Full] = sword };
            Assert.IsFalse(TownEconomyManager.TryExecuteVendorSellToTown(vendor, sellDict, zeroBuyCost, out var zeroErr));
            StringAssert.Contains(zeroErr, "zero");
            Assert.AreEqual(10_000L, TownEconomyManager.GetTreasuryPyreals(yaraq.TownId));
        }

        [TestMethod]
        public void Test18_NonDefaultStackableBuyback_SurfacesInApproachVendorAndIsPurchasable()
        {
            var shoushi = TownRegistry.FindByName("Shoushi");
            var vendor = CreateTestVendor(667, 0xDA550101u, "Shoushi Smith");
            var player = CreateTestPlayer(0xDA550001u, coinValue: 10_000);
            TownEconomyManager.SeedTownTill(shoushi.TownId, 1_000);

            // Vendor starts with empty DefaultItemsForSale (does NOT sell Arrow 300 by default)
            Assert.AreEqual(0, ReadApproachVendorNumItems(player.Session, vendor));

            var arrows = CreateTestItem(300, WeenieType.Missile, ItemType.MissileWeapon, value: 2, stackSize: 25, maxStack: 250, name: "Arrow");
            var arrowDict = new Dictionary<uint, WorldObject> { [arrows.Guid.Full] = arrows };
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorSellToTown(vendor, arrowDict, 25, out _));

            // Bought-back non-default stackable MUST appear in GameEventApproachVendor with exact qty 25
            var (numItems, qtys) = ReadApproachVendorPayload(player.Session, vendor);
            Assert.AreEqual(1, numItems);
            Assert.AreEqual(25, qtys[0]);

            // Player can purchase 10 of those 25 arrows, leaving 15 visible
            var buy10 = CreateTestItem(300, WeenieType.Missile, ItemType.MissileWeapon, value: 2, stackSize: 10, maxStack: 250, name: "Arrow");
            Assert.IsTrue(TownEconomyManager.TryExecuteVendorPurchase(vendor, new List<WorldObject> { buy10 }, new List<WorldObject>(), 20, out _));
            var (numAfter, qtysAfter) = ReadApproachVendorPayload(player.Session, vendor);
            Assert.AreEqual(1, numAfter);
            Assert.AreEqual(15, qtysAfter[0]);
        }

        [TestMethod]
        public void Test19_BuyItems_RejectsDuplicateUniqueObjectGuids()
        {
            var holtburg = TownRegistry.FindByName("Holtburg");
            var vendor = CreateTestVendor(675, 0xA9B40101u, "Holtburg Trader");
            var player = CreateTestPlayer(0xA9B40001u, coinValue: 10_000);
            var uniqueSword = CreateTestItem(330, WeenieType.MeleeWeapon, ItemType.MeleeWeapon, value: 100, name: "Unique Blade");
            vendor.UniqueItemsForSale[uniqueSword.Guid] = uniqueSword;

            // Duplicate unique GUID in single BuyItems_ValidateTransaction request MUST fail
            var dupProfiles = new List<ItemProfile>
            {
                new(1, uniqueSword.Guid.Full),
                new(1, uniqueSword.Guid.Full),
            };
            Assert.IsFalse(vendor.BuyItems_ValidateTransaction(dupProfiles, player));
            Assert.AreEqual(0L, TownEconomyManager.GetTreasuryPyreals(holtburg.TownId));
        }

        [TestMethod]
        public void Test20_SpellService_ApproachVendorMatchesTryExecutePurchaseWithFormulaComponents()
        {
            var zaikhal = TownRegistry.FindByName("Zaikhal");
            var archmage = CreateTestVendor(674, 0x80900101u, "Zaikhal Archmage");
            var player = CreateTestPlayer(0x80900001u, coinValue: 10_000);
            const uint testSpellId = 999991u;

            var service = CreateTestItem(9900, WeenieType.Generic, ItemType.Service, value: 250, name: "Service of Strength", spellDid: testSpellId, vendorService: true);
            service.VendorShopCreateListStackSize = -1;
            archmage.DefaultItemsForSale[service.Guid] = service;

            var portalDat = ACE.DatLoader.DatManager.PortalDat;
            var fileCacheField = typeof(ACE.DatLoader.DatDatabase).GetField("<FileCache>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
            var origCache = fileCacheField?.GetValue(portalDat);
            var tempCache = new ConcurrentDictionary<uint, ACE.DatLoader.FileTypes.FileType>();
            var mapper = new ACE.DatLoader.FileTypes.DualDidMapper();
            mapper.ClientEnumToID[1u] = 691u; // Lead Scarab
            mapper.ClientEnumToID[188u] = TownEconomyManager.PrismaticTaperWcid; // Prismatic Taper (20631)
            tempCache[0x27000002u] = mapper; // Spell.SpellComponentDIDs

            var spellBase = new ACE.DatLoader.Entity.SpellBase(10u, 60.0, 0f, 0f);
            typeof(ACE.DatLoader.Entity.SpellBase).GetProperty("Formula")?.SetValue(spellBase, new List<uint> { 1u, 188u });

            try
            {
                fileCacheField?.SetValue(portalDat, tempCache);
                portalDat.SpellTable.Spells[testSpellId] = spellBase;

                // Seed exact Formula.Components (691 + 20631) x 3 and ZERO Herb!
                TownEconomyManager.SeedVendorStock(zaikhal.TownId, archmage.Guid.Full, 691u, 3);
                TownEconomyManager.SeedVendorStock(zaikhal.TownId, archmage.Guid.Full, TownEconomyManager.PrismaticTaperWcid, 3);

                // GameEventApproachVendor MUST match TryExecuteVendorPurchase (3 available, NOT 0!)
                var (numItems, qtys) = ReadApproachVendorPayload(player.Session, archmage);
                Assert.AreEqual(1, numItems);
                Assert.AreEqual(3, qtys[0]);

                Assert.IsTrue(TownEconomyManager.TryExecuteVendorPurchase(archmage, new List<WorldObject> { service }, new List<WorldObject>(), 250, out _));
                var (numAfter, qtysAfter) = ReadApproachVendorPayload(player.Session, archmage);
                Assert.AreEqual(1, numAfter);
                Assert.AreEqual(2, qtysAfter[0]);
            }
            finally
            {
                portalDat.SpellTable.Spells.Remove(testSpellId);
                fileCacheField?.SetValue(portalDat, origCache);
            }
        }
    }
}
