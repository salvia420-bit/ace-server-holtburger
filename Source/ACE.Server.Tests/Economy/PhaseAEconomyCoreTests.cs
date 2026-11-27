using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database.Models.Shard;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Economy;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests.Economy
{
    [TestClass]
    public class PhaseAEconomyCoreTests
    {
        [TestInitialize]
        public void Init()
        {
            TownEconomyManager.EnabledOverride = null;
            TownEconomyManager.ResetForTesting();
        }

        [TestCleanup]
        public void Cleanup()
        {
            TownEconomyManager.EnabledOverride = null;
            PropertyManager.ModifyBool("physical_economy_enabled", false);
            TownEconomyManager.ResetForTesting();
        }

        [TestMethod]
        public void F1_PhysicalEconomyProperty_DefaultsFalseAndTogglesCleanly()
        {
            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties.TryGetValue("physical_economy_enabled", out var prop));
            Assert.IsFalse(prop.Item);

            PropertyManager.ModifyBool("physical_economy_enabled", false);
            Assert.IsFalse(TownEconomyManager.Enabled);

            Assert.IsTrue(PropertyManager.ModifyBool("physical_economy_enabled", true));
            Assert.IsTrue(TownEconomyManager.Enabled);

            TownEconomyManager.EnabledOverride = false;
            Assert.IsFalse(TownEconomyManager.Enabled);

            TownEconomyManager.EnabledOverride = true;
            Assert.IsTrue(TownEconomyManager.Enabled);
        }

        [TestMethod]
        public void F1_ColdStart_SeedsAll101TownsWithZeroTreasuryAndZeroStock()
        {
            TownEconomyManager.EnabledOverride = true;
            TownEconomyManager.ResetForTesting();

            Assert.AreEqual(101, TownEconomyManager.TownCount);

            foreach (var town in TownRegistry.AllTowns)
            {
                var state = TownEconomyManager.GetTownState(town.TownId);
                Assert.IsNotNull(state, $"Missing state for town {town.TownId} ({town.Name})");
                Assert.AreEqual("UNCLAIMED_COLD", state.Control.State);
                Assert.AreEqual(0L, state.Control.TreasuryPyreals);
                Assert.AreEqual(0L, state.Control.EscrowPyreals);
                Assert.AreEqual(0L, state.Control.ClearinghouseReservePyreals);
                Assert.AreEqual(1.0f, state.Control.TariffBuyMul);
                Assert.AreEqual(1.0f, state.Control.TariffSellMul);
                Assert.AreEqual(0, TownEconomyManager.GetVendorStock(town.TownId, 0x80001234u, 273u));
            }
        }

        [TestMethod]
        public void F2_TownRegistry_HasExact101UniqueTownsWithCorrectContinentsAndTiers()
        {
            var all = TownRegistry.AllTowns;
            Assert.AreEqual(101, all.Count);
            Assert.AreEqual(60, all.Count(t => t.ContinentId == 0 && t.Continent == "Dereth"));
            Assert.AreEqual(41, all.Count(t => t.ContinentId == 1 && t.Continent == "Dericost"));

            Assert.AreEqual(101, all.Select(t => t.TownId).Distinct().Count());
            Assert.AreEqual(101, all.Select(t => t.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.AreEqual(1u, all.Min(t => t.TownId));
            Assert.AreEqual(101u, all.Max(t => t.TownId));

            foreach (var dereth in all.Where(t => t.ContinentId == 0))
            {
                Assert.AreEqual(0u, dereth.AnchorLandblock & 0x8000u, $"{dereth.Name} should not have Dericost bit set");
                Assert.IsTrue(dereth.WorldY < 68928.0, $"{dereth.Name} WorldY out of Dereth range");
            }

            foreach (var dericost in all.Where(t => t.ContinentId == 1))
            {
                Assert.AreEqual(0x8000u, dericost.AnchorLandblock & 0x8000u, $"{dericost.Name} missing Dericost bit 0x8000");
                Assert.IsTrue(dericost.WorldY >= 68928.0, $"{dericost.Name} WorldY should be >= 68928.0");
            }

            var holtburg = TownRegistry.FindByName("Holtburg");
            Assert.IsNotNull(holtburg);
            Assert.AreEqual(TownTier.CapitalPort, holtburg.Tier);
            Assert.AreEqual(200, TownRegistry.GetSupplyDrainPerHour(holtburg.Tier));

            var rithwic = TownRegistry.FindByName("Rithwic");
            Assert.IsNotNull(rithwic);
            Assert.AreEqual(TownTier.RegionalHub, rithwic.Tier);
            Assert.AreEqual(100, TownRegistry.GetSupplyDrainPerHour(rithwic.Tier));

            var kryst = TownRegistry.FindByName("Kryst");
            Assert.IsNotNull(kryst);
            Assert.AreEqual(TownTier.Village, kryst.Tier);
            Assert.AreEqual(40, TownRegistry.GetSupplyDrainPerHour(kryst.Tier));

            Assert.IsNotNull(TownRegistry.FindByName("Candeth Keep"));
            Assert.IsNotNull(TownRegistry.FindByName("Wai Jhou"));
            Assert.IsNotNull(TownRegistry.FindByName("Merwart Village"));
            Assert.IsNotNull(TownRegistry.FindByName("Crater Lake Village"));
            Assert.IsNotNull(TownRegistry.FindByName("Tou-Tou"));
            Assert.IsNotNull(TownRegistry.FindByName("Vasmora"));
            Assert.IsNotNull(TownRegistry.FindByName("South-Haven"));
        }

        [TestMethod]
        public void F2_ResolveTown_ExemptsPureDungeonsButPreservesOverworldShopInteriorsAndApartments()
        {
            // Town building interior on overworld landblocks MUST resolve to town (not exempt!)
            var holtburgShop = TownRegistry.ResolveTown(0xA9B40101u, 10f, 10f);
            Assert.IsNotNull(holtburgShop);
            Assert.AreEqual("Holtburg", holtburgShop.Name);

            var yaraqShop = TownRegistry.ResolveTown(0x7D640102u, 20f, 20f);
            Assert.IsNotNull(yaraqShop);
            Assert.AreEqual("Yaraq", yaraqShop.Name);

            // Pure dungeon landblocks MUST return null (exempt)
            Assert.IsNull(TownRegistry.ResolveTown(0x00070143u, 0f, 0f)); // Town Network
            Assert.IsNull(TownRegistry.ResolveTown(0x88040100u, 0f, 0f)); // Marketplace
            Assert.IsNull(TownRegistry.ResolveTown(0x596B0100u, 0f, 0f)); // Gauntlet Ticket Dungeon
            Assert.IsNull(TownRegistry.ResolveTown(0x00B70100u, 0f, 0f)); // Celestial Hand Society
            Assert.IsNull(TownRegistry.ResolveTown(0x89F40100u, 0f, 0f)); // Indoor dungeon 0x89F4

            // Dericost outdoor cell resolves to Dericost town
            var vasmora = TownRegistry.ResolveTown(0x2CB28001u, 10f, 10f);
            Assert.IsNotNull(vasmora);
            Assert.AreEqual("Vasmora", vasmora.Name);

            // Dericost indoor cell (0x8000 bit set + indoor cell >= 0x100) MUST still resolve to Dericost (not Dereth!)
            Assert.IsFalse(TownRegistry.IsDungeonCell(0x2CB28100u));
            var vasmoraIndoor = TownRegistry.ResolveTown(0x2CB28100u, 10f, 10f);
            Assert.IsNotNull(vasmoraIndoor);
            Assert.AreEqual("Dericost", vasmoraIndoor.Continent);
            Assert.AreEqual("Vasmora", vasmoraIndoor.Name);

            // CurrentLandblock.IsDungeon == true MUST exempt non-SlumLord WorldObjects even outside static landblock ranges
            var dungeonLb = (ACE.Server.Entity.Landblock)RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Entity.Landblock));
            typeof(ACE.Server.Entity.Landblock).GetField("isDungeon", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(dungeonLb, (bool?)true);
            var dungeonVendor = (GenericObject)RuntimeHelpers.GetUninitializedObject(typeof(GenericObject));
            var dungeonBiota = new ACE.Entity.Models.Biota
            {
                Id = 0x71009999u,
                WeenieClassId = 666,
                WeenieType = WeenieType.Vendor,
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesDID = new Dictionary<PropertyDataId, uint>(),
                PropertiesString = new Dictionary<PropertyString, string>(),
                PropertiesPosition = new Dictionary<PositionType, PropertiesPosition>(),
            };
            typeof(WorldObject).GetField("<Guid>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(dungeonVendor, new ObjectGuid(0x71009999u));
            typeof(WorldObject).GetField("<Biota>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(dungeonVendor, dungeonBiota);
            typeof(WorldObject).GetField("ephemeralPositions", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(dungeonVendor, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("positionCache", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(dungeonVendor, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("BiotaDatabaseLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(dungeonVendor, new System.Threading.ReaderWriterLockSlim());
            typeof(WorldObject).GetProperty("CurrentLandblock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(dungeonVendor, dungeonLb);
            dungeonVendor.Location = new Position(0x65440100u, 10f, 10f, 10f, 0f, 0f, 0f, 1f);
            Assert.IsNull(TownRegistry.ResolveTown(dungeonVendor));

            // Minor hamlet between Cragstone and Holtburg falls back to nearest Dereth town via SOI
            var minorHamlet = TownRegistry.ResolveTown(0xA9B30001u, 50f, 50f);
            Assert.IsNotNull(minorHamlet);
            Assert.AreEqual("Dereth", minorHamlet.Continent);

            // Apartment blocks resolve for Slumlords (includeApartments: true) while exempt for non-Slumlords
            Assert.IsNull(TownRegistry.ResolveTown(0x53600100u, 0f, 0f, includeApartments: false));
            var sanctumTown = TownRegistry.ResolveTown(0x53600100u, 0f, 0f, includeApartments: true);
            Assert.IsNotNull(sanctumTown);
            Assert.AreEqual("Cragstone", sanctumTown.Name);

            var atriumTown = TownRegistry.ResolveTown(0x72000100u, 0f, 0f, includeApartments: true);
            Assert.IsNotNull(atriumTown);
            Assert.AreEqual("Glenden Wood", atriumTown.Name);
        }

        [TestMethod]
        public void F3_SqlMigrationAndEfCoreModel_MatchMariaDbUtf8mb4GeneralCiContract()
        {
            var sqlPath = Path.Combine(AppContext.BaseDirectory, "DatabaseSetupScripts", "Updates", "Shard", "2026-11-27-00-Physical-Economy-Phase-A.sql");
            if (!File.Exists(sqlPath))
            {
                // Also resolve from repo root when running via test output directory
                sqlPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Database", "Updates", "Shard", "2026-11-27-00-Physical-Economy-Phase-A.sql"));
            }

            Assert.IsTrue(File.Exists(sqlPath), $"Migration SQL not found at {sqlPath}");
            var sql = File.ReadAllText(sqlPath);
            StringAssert.Contains(sql, "CREATE TABLE IF NOT EXISTS `town_control`");
            StringAssert.Contains(sql, "CREATE TABLE IF NOT EXISTS `town_vendor_ledger`");
            StringAssert.Contains(sql, "CREATE TABLE IF NOT EXISTS `town_warehouse_stock`");
            StringAssert.Contains(sql, "COLLATE=utf8mb4_general_ci");
            Assert.IsFalse(sql.Contains("utf8mb4_0900_ai_ci", StringComparison.OrdinalIgnoreCase));

            var options = new DbContextOptionsBuilder<ShardDbContext>()
                .UseMySql("server=127.0.0.1;database=ace_shard;user=ace;password=ace", new MySqlServerVersion(new Version(10, 11, 14)))
                .Options;

            using var ctx = new ShardDbContext(options);
            var model = ctx.GetService<IDesignTimeModel>().Model;

            var tc = model.FindEntityType(typeof(TownControl));
            Assert.IsNotNull(tc);
            Assert.AreEqual("town_control", tc.GetTableName());
            Assert.AreEqual("utf8mb4_general_ci", tc.GetCollation());
            Assert.AreEqual(1, tc.FindPrimaryKey().Properties.Count);
            Assert.AreEqual("town_id", tc.FindPrimaryKey().Properties[0].GetColumnName());

            var tvl = model.FindEntityType(typeof(TownVendorLedger));
            Assert.IsNotNull(tvl);
            Assert.AreEqual("town_vendor_ledger", tvl.GetTableName());
            Assert.AreEqual("utf8mb4_general_ci", tvl.GetCollation());
            CollectionAssert.AreEqual(
                new[] { "town_id", "vendor_guid", "item_wcid" },
                tvl.FindPrimaryKey().Properties.Select(p => p.GetColumnName()).ToArray());
            Assert.AreEqual(DeleteBehavior.Cascade, tvl.GetForeignKeys().Single().DeleteBehavior);

            var tws = model.FindEntityType(typeof(TownWarehouseStock));
            Assert.IsNotNull(tws);
            Assert.AreEqual("town_warehouse_stock", tws.GetTableName());
            Assert.AreEqual("utf8mb4_general_ci", tws.GetCollation());
            CollectionAssert.AreEqual(
                new[] { "town_id", "commodity_id", "grade_bps", "powered_reefer" },
                tws.FindPrimaryKey().Properties.Select(p => p.GetColumnName()).ToArray());
            Assert.AreEqual(DeleteBehavior.Cascade, tws.GetForeignKeys().Single().DeleteBehavior);
        }
    }
}
