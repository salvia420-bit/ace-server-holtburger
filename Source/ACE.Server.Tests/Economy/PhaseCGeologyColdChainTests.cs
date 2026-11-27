using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database.Models.Shard;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Economy;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.GameAction.Actions;
using ACE.Server.Network.Managers;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.Deployables;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests.Economy
{
    [TestClass]
    public class PhaseCGeologyColdChainTests
    {
        private uint _nextGuid = 0x74000001u;

        [TestInitialize]
        public void Init()
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            TownEconomyManager.EnabledOverride = true;
            TownEconomyManager.ResetForTesting();
            SiegeManager.ResetForTesting();
            GeologyService.ResetForTesting();
            IndustryManager.ResetForTesting();
            DeployableManager.Clear();
            DeployableManager.EnterWorldOverrideForTesting = _ => true;
            VehicleManager.EnabledOverride = true;
        }

        [TestCleanup]
        public void Cleanup()
        {
            DeployableManager.Clear();
            IndustryManager.ResetForTesting();
            GeologyService.ResetForTesting();
            SiegeManager.ResetForTesting();
            TownEconomyManager.EnabledOverride = null;
            TownEconomyManager.ResetForTesting();
            VehicleManager.EnabledOverride = null;
        }

        private uint AllocGuid() => _nextGuid++;

        private Player CreateTestPlayer(uint guid, uint cellId, double x, double y, double z, uint monarchId = 0)
        {
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
            typeof(WorldObject).GetField("<Guid>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new ObjectGuid(guid));

            var biota = new ACE.Entity.Models.Biota
            {
                Id = guid,
                WeenieClassId = 1,
                WeenieType = WeenieType.Creature,
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesDID = new Dictionary<PropertyDataId, uint>(),
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = $"Player_{guid}" },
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

            player.Location = new Position(cellId, (float)x, (float)y, (float)z, 0, 0, 0, 1);
            return player;
        }

        private static void InitializePlayerInventory(Player player)
        {
            typeof(Container).GetField("<Inventory>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new Dictionary<ObjectGuid, WorldObject>());
            typeof(Container).GetField("InventoryLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(player, new ReaderWriterLockSlim());
        }

        private WorldObject CreateTestGenericItem(uint wcid, string name, WeenieType wtype = WeenieType.Generic, int stackSize = 1)
        {
            var guid = AllocGuid();
            var weenie = new Weenie
            {
                WeenieClassId = wcid,
                ClassName = $"test_item_{wcid}",
                WeenieType = wtype,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.StackSize] = stackSize,
                    [PropertyInt.MaxStackSize] = 100,
                },
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesDID = new Dictionary<PropertyDataId, uint>(),
                PropertiesString = new Dictionary<PropertyString, string>
                {
                    [PropertyString.Name] = name,
                },
            };

            return wtype switch
            {
                WeenieType.Food => new Food(weenie, new ObjectGuid(guid)),
                WeenieType.SpellComponent => new SpellComponent(weenie, new ObjectGuid(guid)),
                _ => new GenericObject(weenie, new ObjectGuid(guid)),
            };
        }

        private Container CreateTestContainer(uint guid, Position loc)
        {
            var weenie = new Weenie
            {
                WeenieClassId = 136,
                ClassName = "test_pack",
                WeenieType = WeenieType.Container,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.ItemsCapacity] = 50,
                },
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesDID = new Dictionary<PropertyDataId, uint>(),
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = "Test Pack" },
            };
            var container = new Container(weenie, new ObjectGuid(guid))
            {
                Location = loc,
            };
            typeof(WorldObject).GetField("CachedHeartbeatInterval", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(container, 5.0);
            return container;
        }

        [TestMethod]
        public void F10_SqlMigration_And14SubsurfaceBasins_SatisfyInvariants()
        {
            var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            var sqlPath = Path.Combine(repoRoot, "Database", "Updates", "Shard", "2026-11-27-01-Geology-Industry-Phase-C.sql");
            Assert.IsTrue(File.Exists(sqlPath), $"Missing SQL migration: {sqlPath}");

            var sql = File.ReadAllText(sqlPath);
            Assert.IsFalse(sql.Contains("utf8mb4_0900_ai_ci", StringComparison.OrdinalIgnoreCase),
                "MariaDB migration must never contain utf8mb4_0900_ai_ci");
            StringAssert.Contains(sql, "COLLATE=utf8mb4_general_ci");
            StringAssert.Contains(sql, "subsurface_deposit");
            StringAssert.Contains(sql, "industry_facility");

            Assert.AreEqual(14, GeologyService.Basins.Count);
            Assert.AreEqual(8, GeologyService.Basins.Count(b => b.ContinentId == 0), "Expected 8 Dereth basins");
            Assert.AreEqual(6, GeologyService.Basins.Count(b => b.ContinentId == 1), "Expected 6 Dericost basins");

            foreach (var b in GeologyService.Basins)
            {
                Assert.IsTrue(b.TerrainCodes != null && b.TerrainCodes.Length > 0, $"Basin {b.BasinId} missing TerrainCodes");
            }

            var deps = GeologyService.GetAllDeposits();
            Assert.IsTrue(deps.Count >= 14);
            Assert.AreEqual(14, deps.Select(d => d.BasinId).Distinct().Count());
            Assert.IsTrue(deps.All(d => d.DepositId > 0 && d.DepositId <= GeologyService.MaxSafeDepositId));
            Assert.IsTrue(deps.All(d => d.GradeBps is >= 0 and <= 10000));
            Assert.IsTrue(deps.All(d => d.RemainingTonnes >= 0f));
            Assert.IsTrue(deps.Any(d => d.ApiGravity > 35f && d.SulfurBps < 50), "Missing Light Sweet crude seed");
            Assert.IsTrue(deps.Any(d => d.ApiGravity < 25f && d.SulfurBps > 150), "Missing Heavy Sour crude seed");

            var derethBasin = GeologyService.GetBasinForTerrain(0x8E600001u, 10);
            Assert.AreEqual("amun_gharundim", derethBasin.BasinId);

            var dericostBasin = GeologyService.GetBasinForTerrain(0x8BCD8001u, 15);
            Assert.AreEqual("dericost_gelid_plateau", dericostBasin.BasinId);
        }

        [TestMethod]
        public void F10_DepositDepletion_RefusesUncoredAndDepletedExtraction()
        {
            // Uncored commercial extraction must fail until diamond-cored
            Assert.IsFalse(GeologyService.TryExtractTonnes(10201, 10.0, out _, out var uncoredErr));
            StringAssert.Contains(uncoredErr, "cored");

            // Nonexistent deposit returns false
            Assert.IsFalse(GeologyService.TryExtractFromDepositForTesting(0UL, 1.0));

            // Core deposit and drain down to 0
            Assert.IsTrue(GeologyService.TryDrillCore(10201, out var core, out _));
            Assert.IsTrue(core.CoredFlag);

            var dep = GeologyService.GetDeposit(10201);
            Assert.IsTrue(GeologyService.TryExtractTonnes(10201, dep.RemainingTonnes + 500.0, out double extracted, out _));
            Assert.AreEqual(dep.RemainingTonnes, extracted, 1.0);
            Assert.AreEqual(0f, GeologyService.GetDeposit(10201).RemainingTonnes);

            // Subsequent extraction at remaining_tonnes == 0 must refuse
            Assert.IsFalse(GeologyService.TryExtractTonnes(10201, 1.0, out _, out var emptyErr));
            StringAssert.Contains(emptyErr, "depleted");
            Assert.IsFalse(GeologyService.TryExtractFromDepositForTesting(10201, 1.0));
        }

        [TestMethod]
        public void F11_FourStageProspecting_GprWetMarshAttenuation_VsVibroseisAndCoreAssay()
        {
            // Stage 1 Mag-Grav
            var recon = GeologyService.RunMagGravRecon(0x8E600001u, 10);
            Assert.IsTrue(recon.AnomalyDetected);

            // Stage 2 GPR attenuates in wet marsh (Sho 0xE74Eu and Dericost Marsh 0x4B3F8001u)
            var shoGpr = GeologyService.RunGprScan(0xE74Eu, 8);
            Assert.IsTrue(shoGpr.IsAttenuated);
            Assert.IsFalse(shoGpr.AnomalyDetected);

            var dericostMarshGpr = GeologyService.RunGprScan(0x4B3F8001u, 4);
            Assert.IsTrue(dericostMarshGpr.IsAttenuated);

            // Stage 2 GPR succeeds on dry shallow deposit (North Direlands coal/limestone 28m, terrain 13)
            var dryShallowGpr = GeologyService.RunGprScan(0x49B70001u, 13);
            Assert.IsFalse(dryShallowGpr.IsAttenuated);
            Assert.IsTrue(dryShallowGpr.AnomalyDetected);
            Assert.AreEqual(10302UL, dryShallowGpr.DepositId);

            // Stage 3 Vibroseis succeeds in wet marshes without setting cored_flag
            var shoSeismic = GeologyService.RunVibroseisScan(0xE74Eu, 8);
            Assert.IsTrue(shoSeismic.Succeeded);
            Assert.IsTrue(shoSeismic.AnomalyDetected);
            Assert.IsFalse(shoSeismic.CoredFlag);

            // Stage 4 Core + Assay fails before coring, succeeds after coring
            Assert.IsFalse(GeologyService.RunMobileAssay(10101, out _, out _));
            Assert.IsTrue(GeologyService.TryDrillCore(10101, out var core, out _));
            Assert.IsTrue(core.CoredFlag);
            Assert.IsTrue(GeologyService.RunMobileAssay(10101, out var assay, out _));
            Assert.AreEqual(CrudeAssayClass.LightSweet, assay.CrudeClass);
            Assert.IsTrue(assay.ApiGravity > 35f && assay.SulfurBps < 50);
        }

        [TestMethod]
        public void F11_AssayDrivenRefining_LightSweetVsHeavySour_AndHdtVdu()
        {
            var light = IndustryManager.RunAduDistillation(1000.0, 39.5f, 30);
            var heavy = IndustryManager.RunAduDistillation(1000.0, 20.5f, 240);

            Assert.AreEqual(CrudeAssayClass.LightSweet, light.CrudeClass);
            Assert.AreEqual(CrudeAssayClass.HeavySour, heavy.CrudeClass);

            // Light Sweet produces 36% Naphtha/Avgas and 15% Residue; Heavy Sour produces 14% Naphtha/Avgas and 55% Residue
            Assert.AreEqual(360.0, light.NaphthaAvgasUnits, 0.5);
            Assert.AreEqual(150.0, light.AtmResidueUnits, 0.5);
            Assert.AreEqual(140.0, heavy.NaphthaAvgasUnits, 0.5);
            Assert.AreEqual(550.0, heavy.AtmResidueUnits, 0.5);
            Assert.IsTrue(light.UlsdDieselUnits > heavy.UlsdDieselUnits);

            var heavyCracked = IndustryManager.RunHdtVduCrack(heavy.AtmResidueUnits, 20.5f, 240);
            var lightCracked = IndustryManager.RunHdtVduCrack(light.AtmResidueUnits, 39.5f, 30);
            Assert.IsTrue(heavyCracked.ElementalSulfurUnits > lightCracked.ElementalSulfurUnits);
            Assert.IsTrue(lightCracked.ParaffinSlackWaxUnits > 0);
            Assert.IsTrue(heavyCracked.BitumenUnits > 0);
        }

        [TestMethod]
        public void F11_MicroGrid_150kWGenset_18MJBess_AndBrownoutEnforcement()
        {
            Assert.AreEqual(-150_000f, IndustryManager.GetPowerSpecWatts(4000086u), 0.1f);
            Assert.AreEqual(18_000_000.0, IndustryManager.GetBatteryCapacityJoules(4000087u), 0.1);

            var anchor = new Position(0xA9B40001u, 96f, 96f, 10f, 0, 0, 0, 1);
            var pod = DeployableManager.SpawnDeployable(4000010, anchor) as FluxPodDeployable;
            var genset = DeployableManager.SpawnDeployable(4000086, anchor) as IndustrialGensetDeployable;
            var bess = DeployableManager.SpawnDeployable(4000087, anchor) as IndustrialBessDeployable;
            var adu = DeployableManager.SpawnDeployable(4000081, anchor) as IndustrySkidDeployable;
            var smelter = DeployableManager.SpawnDeployable(4000083, anchor) as IndustrySkidDeployable;
            var crusher = DeployableManager.SpawnDeployable(4000076, anchor) as IndustrySkidDeployable;

            Assert.IsNotNull(pod);
            Assert.IsNotNull(genset);
            Assert.IsNotNull(bess);
            Assert.IsNotNull(adu);
            Assert.IsNotNull(smelter);
            Assert.IsNotNull(crusher);

            // ADU (60 kW) + Smelter (75 kW) + Crusher (45 kW) = 180 kW load vs 150 kW genset (-30 kW deficit)
            // First charge BESS with surplus when crusher is stowed/inactive
            crusher.IsActive = false;
            DeployableManager.Tick(10.0); // +15 kW * 10s = +150 kJ charged
            Assert.IsTrue(adu.IsPowered);
            Assert.IsTrue(smelter.IsPowered);
            Assert.IsTrue(bess.CapacitorJoules > 0f);
            Assert.IsTrue(bess.CapacitorJoules <= 18_000_000f);

            // Activate crusher -> 180 kW load > 150 kW gen, drains BESS until exhausted -> brownout!
            crusher.IsActive = true;
            for (int i = 0; i < 10; i++)
                DeployableManager.Tick(2.0); // 30 kW deficit * 20s = 600 kJ > 150 kJ stored -> exhausted

            Assert.IsTrue(bess.CapacitorJoules < 60_000f, "BESS must be below tick deficit at brownout");
            Assert.IsFalse(adu.IsPowered, "ADU must brown out when load exceeds 150 kW genset and BESS cannot cover deficit");
            Assert.IsFalse(IndustryManager.TryRunMiningExtraction(crusher, 10201, 10.0, out _, out var brownErr));
            StringAssert.Contains(brownErr, "browned out");
        }

        [TestMethod]
        public void F11_TownMint_AndTownWorkshop_EndToEndCivicProduction()
        {
            uint monarchId = 0x50000001u;
            uint townId = 1u; // Holtburg
            TownEconomyManager.SetTownOwner(townId, monarchId, "CONTROLLED");

            var holtPos = new Position(0xA9B40001u, 96f, 96f, 94f, 0, 0, 0, 1);
            var actor = CreateTestPlayer(monarchId, 0xA9B40001u, 96f, 96f, 94f, monarchId: monarchId);
            var outsider = CreateTestPlayer(0x50000099u, 0xA9B40001u, 96f, 96f, 94f, monarchId: 0x50000099u);

            var pod = DeployableManager.SpawnDeployable(4000010, holtPos, actor);
            var genset = DeployableManager.SpawnDeployable(4000086, holtPos, actor);
            var mint = DeployableManager.SpawnDeployable(4000093, holtPos, actor) as TownMintDeployable;
            var workshop = DeployableManager.SpawnDeployable(4000094, holtPos, actor) as TownWorkshopDeployable;

            Assert.IsNotNull(pod);
            Assert.IsNotNull(genset);
            Assert.IsNotNull(mint);
            Assert.IsNotNull(workshop);

            DeployableManager.Tick(1.0);
            Assert.IsTrue(mint.IsPowered);
            Assert.IsTrue(workshop.IsPowered);

            // Seed warehouse pyreal_bar and intermediates
            TownEconomyManager.RecordWarehouseDelivery(townId, "pyreal_bar", 3);
            TownEconomyManager.RecordWarehouseDelivery(townId, "paraffin_wax", 4);

            // Non-sworn outsider rejected
            Assert.IsFalse(IndustryManager.TryMintBullion(mint, outsider, townId, IndustryManager.PyrealBarWcid, 1, true, out _, out var authErr));
            StringAssert.Contains(authErr, "sworn");

            // Sworn member mints 2 bars -> +20,000p to Town Till
            Assert.IsTrue(IndustryManager.TryMintBullion(mint, null, townId, IndustryManager.PyrealBarWcid, 2, true, out long minted, out _));
            Assert.AreEqual(20_000L, minted);
            Assert.AreEqual(20_000L, TownEconomyManager.GetSpendableTreasuryPyreals(townId));
            Assert.AreEqual(1, TownEconomyManager.GetWarehouseStockQty(townId, "pyreal_bar"));

            // Workshop consumes paraffin_wax -> stocks vendor ledger with Prismatic Tapers
            uint vendorGuid = 0x70001234u;
            Assert.IsTrue(IndustryManager.TryCraftWorkshopBatch(workshop, null, townId, vendorGuid, recipeId: 1, batches: 2, out int crafted, out _));
            Assert.AreEqual(20, crafted);
            Assert.AreEqual(0, TownEconomyManager.GetWarehouseStockQty(townId, "paraffin_wax"));
            Assert.AreEqual(20, TownEconomyManager.GetVendorStock(townId, vendorGuid, TownEconomyManager.PrismaticTaperWcid));

            // Insufficient warehouse stock rejected cleanly
            Assert.IsFalse(IndustryManager.TryCraftWorkshopBatch(workshop, null, townId, vendorGuid, recipeId: 1, batches: 1, out _, out var stockErr));
            StringAssert.Contains(stockErr, "lacks paraffin_wax");
        }

        [TestMethod]
        public void F11_PumpjackFreeFlowVsArtificialLift_AndBioProcessorSpoilageCheck()
        {
            var pos = new Position(0x8E600001u, 96f, 96f, 10f, 0, 0, 0, 1);
            var pumpjack = DeployableManager.SpawnDeployable(4000079, pos) as PumpjackTreeDeployable;
            var bioProc = DeployableManager.SpawnDeployable(4000085, pos) as IndustrySkidDeployable;
            Assert.IsNotNull(pumpjack);
            Assert.IsNotNull(bioProc);

            // High pressure oil deposit (450,000t >= 300,000t) flows at 0 kW without MicroGrid
            Assert.IsTrue(GeologyService.TryDrillCore(10101, out _, out _));
            Assert.IsTrue(IndustryManager.TryRunOilExtraction(pumpjack, 10101, 100.0, out double bbls, out double gas, out _));
            Assert.IsTrue(bbls > 90.0 && gas > 10.0);
            Assert.AreEqual(0f, pumpjack.PowerWatts);

            // Depleted reservoir (< 300,000t) switches to 15 kW artificial lift -> refuses without power
            GeologyService.SetDepositForTesting(new SubsurfaceDeposit
            {
                DepositId = 10199,
                BasinId = "amun_gharundim",
                LandblockId = 0x8E600001u,
                DepthM = 500f,
                ResourceType = "light_sweet_crude_oil",
                GradeBps = 8000,
                ApiGravity = 39.0f,
                SulfurBps = 35,
                RemainingTonnes = 50_000f,
                CoredFlag = true,
            });
            Assert.IsFalse(IndustryManager.TryRunOilExtraction(pumpjack, 10199, 100.0, out _, out _, out var liftErr));
            StringAssert.Contains(liftErr, "15 kW");
            Assert.IsTrue(pumpjack.ArtificialLiftRequired);

            // Power up MicroGrid -> artificial lift succeeds & BioProcessor processes fresh hide, rejects spoiled
            var pod = DeployableManager.SpawnDeployable(4000010, pos);
            var genset = DeployableManager.SpawnDeployable(4000086, pos);
            DeployableManager.Tick(1.0);
            Assert.IsTrue(pumpjack.IsPowered);
            Assert.AreEqual(15_000f, pumpjack.PowerWatts);
            Assert.IsTrue(IndustryManager.TryRunOilExtraction(pumpjack, 10199, 100.0, out _, out _, out _));

            var freshHide = CreateTestGenericItem(4232, "Armoredillo Hide");
            Assert.IsTrue(IndustryManager.TryProcessBioPerishable(bioProc, freshHide, 1u, out var comm, out var outQty, out _));
            Assert.AreEqual("cured_leather", comm);
            Assert.IsTrue(outQty >= 1);

            var spoiledGland = CreateTestGenericItem(10864, "Olthoi Ichor");
            spoiledGland.SetProperty(PropertyFloat.FreshnessRemainingSec, 0.0);
            Assert.IsFalse(IndustryManager.TryProcessBioPerishable(bioProc, spoiledGland, 1u, out _, out _, out var spoilErr));
            StringAssert.Contains(spoilErr, "spoiled");
        }

        [TestMethod]
        public void F11_HBV1_V8_Handlers_AndBiotaExclusion_4000060To4000095()
        {
            // 0x0911 TownState snapshot
            TownEconomyManager.SetTownOwner(1u, 0x50000001u, "CONTROLLED");
            TownEconomyManager.DepositToTownTill(1u, 12345L);
            var townMsg = TownEconomyManager.BuildTownStateMsg(1u);
            Assert.IsNotNull(townMsg);
            Assert.AreEqual(1u, townMsg.TownId);
            Assert.AreEqual(1, townMsg.ControlState);
            Assert.AreEqual(12345UL, townMsg.TreasuryPyreals);

            // 0x0913 Prospecting handler (GPR in wet marsh vs Vibroseis with deployed, powered tools)
            var marshPos = new Position(0xE74E0001u, 96f, 96f, 10f, 0, 0, 0, 1);
            var player = CreateTestPlayer(0x50000001u, 0xE74E0001u, 96f, 96f, 10f, monarchId: 0x50000001u);
            DeployableManager.SpawnDeployable(4000010, marshPos, player);
            DeployableManager.SpawnDeployable(4000086, marshPos, player);
            var gprTool = DeployableManager.SpawnDeployable(4000070, marshPos, player);
            var seisTool = DeployableManager.SpawnDeployable(4000071, marshPos, player);
            DeployableManager.Tick(1.0);

            var gprMsg = GeologyService.HandleProspectingRequest(player, new IndustryProspecting
            {
                ToolGuid = gprTool.Guid.Full,
                ToolKind = (uint)DeployableKind.GprScanner,
                Mode = 1,
                Cell = 0xE74E0001u,
            }, out var gprErr);
            Assert.IsNotNull(gprMsg, gprErr);
            Assert.AreNotEqual(0, gprMsg.Flags & 0x01, "0x0913 GPR in 0xE74E must flag attenuation");

            var seisMsg = GeologyService.HandleProspectingRequest(player, new IndustryProspecting
            {
                ToolGuid = seisTool.Guid.Full,
                ToolKind = (uint)DeployableKind.VibroseisSeismic,
                Mode = 1,
                Cell = 0xE74E0001u,
            }, out var seisErr);
            Assert.IsNotNull(seisMsg, seisErr);
            Assert.AreNotEqual(0, seisMsg.Flags & 0x02, "0x0913 Vibroseis must detect anomaly");

            // 0x0914 FacilityAction handler (TownMint)
            var pos = new Position(0xA9B40001u, 96f, 96f, 94f, 0, 0, 0, 1);
            var holtPlayer = CreateTestPlayer(0x50000001u, 0xA9B40001u, 96f, 96f, 94f, monarchId: 0x50000001u);
            DeployableManager.SpawnDeployable(4000010, pos, holtPlayer);
            DeployableManager.SpawnDeployable(4000086, pos, holtPlayer);
            var mint = DeployableManager.SpawnDeployable(4000093, pos, holtPlayer);
            DeployableManager.Tick(1.0);
            TownEconomyManager.RecordWarehouseDelivery(1u, "pyreal_bar", 1);

            var facState = IndustryManager.HandleFacilityAction(holtPlayer, new IndustryFacilityAction
            {
                FacilityGuid = mint.Guid.Full,
                Action = 1,
                RecipeId = IndustryManager.PyrealBarWcid,
                Param = 1,
            }, out var facErr);
            Assert.IsNotNull(facState, facErr);
            Assert.AreEqual(mint.Guid.Full, facState.FacilityGuid);
            Assert.AreEqual(22345L, TownEconomyManager.GetSpendableTreasuryPyreals(1u));

            // Biota exclusion across all 4000060..4000095 (both DeployableBase and GenericObject)
            foreach (uint wcid in new uint[] { 4000060, 4000061, 4000062, 4000067, 4000070, 4000074, 4000075, 4000086, 4000087, 4000093, 4000094 })
            {
                var dep = DeployableManager.SpawnDeployable(wcid, pos, holtPlayer);
                Assert.IsNotNull(dep, $"Failed to spawn WCID {wcid}");
                Assert.IsTrue(dep.IsExcludedFromBiotaPersistence);
                Assert.IsFalse(dep.IsStaticThatShouldPersistToShard());
                Assert.IsFalse(dep.IsDynamicThatShouldPersistToShard());
            }

            var customGeneric = CreateTestGenericItem(4000095, "Public Commons Starter Hearth");
            Assert.IsTrue(customGeneric.IsExcludedFromBiotaPersistence);
            Assert.IsFalse(customGeneric.IsDynamicThatShouldPersistToShard());
            customGeneric.ChangesDetected = true;
            customGeneric.SaveBiotaToDatabase(enqueueSave: true); // Must no-op safely without touching DB
            Assert.IsFalse(customGeneric.ChangesDetected);
        }

        [TestMethod]
        public void F12_SpecializedIsoContainers_4000060To4000067_TrailerMountAndCraneSpans()
        {
            var pos = new Position(0xA9B40001u, 96f, 96f, 10f, 0, 0, 0, 1);
            var chassis20 = DeployableManager.SpawnDeployable(SemiTrailerDeployable.WcidChassis20, pos) as SemiTrailerDeployable;
            var chassis40 = DeployableManager.SpawnDeployable(SemiTrailerDeployable.WcidChassis40, pos) as SemiTrailerDeployable;
            Assert.IsNotNull(chassis20);
            Assert.IsNotNull(chassis40);

            for (uint wcid = 4000060u; wcid <= 4000067u; wcid++)
            {
                var c = DeployableManager.SpawnDeployable(wcid, pos) as IsoContainerDeployable;
                Assert.IsNotNull(c, $"Failed to spawn specialized ISO container {wcid}");

                bool is20 = IsoContainerDeployable.Is20ftContainerWcid(wcid);
                bool is40 = IsoContainerDeployable.Is40ftContainerWcid(wcid);
                Assert.IsTrue(is20 ^ is40);

                Assert.AreEqual(is20, chassis20.CanFitContainer(c));
                Assert.IsTrue(chassis40.CanFitContainer(c));

                double expectedSpan = is20 ? SidelifterKinematics.CraneSpanY20ft : SidelifterKinematics.CraneSpanY40ft;
                Assert.AreEqual(expectedSpan, SidelifterKinematics.ComputeCraneSpanY(c.Kind), 0.001);
            }

            var r20 = DeployableManager.SpawnDeployable(4000060u, pos) as IsoContainerDeployable;
            var r40 = DeployableManager.SpawnDeployable(4000061u, pos) as IsoContainerDeployable;
            Assert.AreEqual(8, r20.MaxFullSlots);
            Assert.AreEqual(18, r40.MaxFullSlots);
            Assert.IsTrue(r20.ConnectsToMicroGrid);
            Assert.IsTrue(r40.ConnectsToMicroGrid);
        }

        [TestMethod]
        public void F12_ColdChain_AcceleratedClock_FreshnessFreezeInPoweredReefer_VsAmbientDecay()
        {
            Assert.IsTrue(PerishableDecay.RegisteredBioGlandWcids.Count >= 81, "Expected 81+ bio-gland/ichor/venom WCIDs");

            var pos = new Position(0xA9B40001u, 96f, 96f, 10f, 0, 0, 0, 1);
            var pod = DeployableManager.SpawnDeployable(4000010, pos);
            var genset = DeployableManager.SpawnDeployable(4000086, pos);
            var reefer22R1 = DeployableManager.SpawnDeployable(4000060, pos) as IsoContainerDeployable;
            var reeferExternal = DeployableManager.SpawnDeployable(4000061, new Position(0xEAF90001u, 96f, 96f, 0f, 0, 0, 0, 1)) as IsoContainerDeployable;

            DeployableManager.Tick(1.0);
            Assert.IsTrue(reefer22R1.IsPoweredReefer, "22R1 inside MicroGrid must be powered");

            // External Reefer Rack / M/V Dereth Feeder Bay 06 power flag
            Assert.IsFalse(reeferExternal.IsPoweredReefer);
            reeferExternal.ExternalReeferPowerConnected = true;
            Assert.IsTrue(reeferExternal.IsPoweredReefer);

            var glandInReefer = CreateTestGenericItem(10864, "Olthoi Ichor");
            var herbInExternalReefer = CreateTestGenericItem(625, "Ginseng");
            var meatInPack = CreateTestGenericItem(265, "Meat", WeenieType.Food);

            double glandLifetime = glandInReefer.GetProperty(PropertyFloat.FreshnessLifetimeSec) ?? 0.0;
            double meatLifetime = meatInPack.GetProperty(PropertyFloat.FreshnessLifetimeSec) ?? 0.0;
            Assert.IsTrue(glandLifetime is >= 7200.0 and <= 21600.0);
            Assert.IsTrue(meatLifetime is >= 7200.0 and <= 21600.0);

            Assert.IsTrue(reefer22R1.TryStorePerishableItem(glandInReefer, out _));
            Assert.IsTrue(reeferExternal.TryStorePerishableItem(herbInExternalReefer, out _));

            var pack = CreateTestContainer(AllocGuid(), new Position(0x80900001u, 96f, 96f, 10f, 0, 0, 0, 1));
            pack.Inventory[meatInPack.Guid] = meatInPack;

            // Advance 10 hours (36,000 s) in accelerated steps:
            // Powered Reefers freeze at 100%; ambient pack item spoils & deletes!
            for (int i = 0; i < 20; i++)
            {
                reefer22R1.Tick(1800.0);
                reeferExternal.Tick(1800.0);
            }

            Assert.AreEqual(100.0, PerishableDecay.GetFreshnessPercent(glandInReefer), 0.001);
            Assert.AreEqual(100.0, PerishableDecay.GetFreshnessPercent(herbInExternalReefer), 0.001);

            // Simulate ambient Inventory_Tick decay over full lifetime
            int ticksNeeded = (int)Math.Ceiling(meatLifetime / 5.0) + 1;
            for (int i = 0; i < ticksNeeded && pack.Inventory.ContainsKey(meatInPack.Guid); i++)
            {
                pack.Inventory_Tick(pack);
            }
            Assert.IsFalse(pack.Inventory.ContainsKey(meatInPack.Guid), "Ambient perishable item must spoil and be removed after 2-6 h window");

            // Unplug external reefer power -> decay resumes at 1.0x!
            reeferExternal.ExternalReeferPowerConnected = false;
            Assert.IsFalse(reeferExternal.IsPoweredReefer);
            reeferExternal.Tick(3600.0);
            Assert.IsTrue(PerishableDecay.GetFreshnessPercent(herbInExternalReefer) < 100.0);
        }

        [TestMethod]
        public void F11_TryMintBullion_RealPlayerEmptyAndPartialInventory_RefusesUnbackedMint()
        {
            uint monarchId = 0x50000001u;
            uint townId = 1u;
            TownEconomyManager.SetTownOwner(townId, monarchId, "CONTROLLED");

            var holtPos = new Position(0xA9B40001u, 96f, 96f, 94f, 0, 0, 0, 1);
            var actor = CreateTestPlayer(monarchId, 0xA9B40001u, 96f, 96f, 94f, monarchId: monarchId);
            InitializePlayerInventory(actor);

            DeployableManager.SpawnDeployable(4000010, holtPos, actor);
            DeployableManager.SpawnDeployable(4000086, holtPos, actor);
            var mint = DeployableManager.SpawnDeployable(4000093, holtPos, actor) as TownMintDeployable;
            DeployableManager.Tick(1.0);
            Assert.IsNotNull(mint);
            Assert.IsTrue(mint.IsPowered);

            // 1. Player has 0 bullion in initialized Inventory & 0 in warehouse -> MUST fail and mint 0 pyreals
            Assert.IsFalse(IndustryManager.TryMintBullion(mint, actor, townId, IndustryManager.PyrealBarWcid, 1, true, out long mintedZero, out var errZero));
            Assert.AreEqual(0L, mintedZero);
            Assert.AreEqual(0L, TownEconomyManager.GetSpendableTreasuryPyreals(townId));
            StringAssert.Contains(errZero, "Missing");

            // 2. Player has 1 bar in Inventory, requests 2 -> MUST fail without consuming the 1 bar or minting
            var oneBar = CreateTestGenericItem(IndustryManager.PyrealBarWcid, "Pyreal Bar", stackSize: 1);
            actor.Inventory[oneBar.Guid] = oneBar;
            Assert.IsFalse(IndustryManager.TryMintBullion(mint, actor, townId, IndustryManager.PyrealBarWcid, 2, true, out long mintedPartial, out _));
            Assert.AreEqual(0L, mintedPartial);
            Assert.AreEqual(0L, TownEconomyManager.GetSpendableTreasuryPyreals(townId));
            Assert.AreEqual(1, actor.GetNumInventoryItemsOfWCID(IndustryManager.PyrealBarWcid));

            // 3. Overflow quantity cleanly rejected
            Assert.IsFalse(IndustryManager.TryMintBullion(mint, actor, townId, IndustryManager.PyrealBarWcid, -5, true, out _, out _));
            var workshop = DeployableManager.SpawnDeployable(4000094, holtPos, actor) as TownWorkshopDeployable;
            DeployableManager.Tick(1.0);
            Assert.IsFalse(IndustryManager.TryCraftWorkshopBatch(workshop, actor, townId, 0x70001234u, 1u, int.MaxValue, out _, out var ovfErr));
            StringAssert.Contains(ovfErr, "overflow");
        }

        [TestMethod]
        public void F11_Prospecting_0x0913_RejectsSpoofs_AndRoutesSpecCompliantPairs()
        {
            var desertPos = new Position(0x8E600001u, 96f, 96f, 10f, 0, 0, 0, 1);
            var player = CreateTestPlayer(0x50000001u, 0x8E600001u, 96f, 96f, 10f, monarchId: 0x50000001u);

            // 1. ToolGuid == 0 with Mode = 2 (Drill) or Mode = 3 (Assay) or Mode = 1 (Scan) MUST be rejected
            Assert.IsNull(GeologyService.HandleProspectingRequest(player, new IndustryProspecting
            {
                ToolGuid = 0,
                ToolKind = (uint)DeployableKind.DiamondCoreDrill,
                Mode = 2,
                Cell = 0x8E600001u,
            }, out _));
            Assert.IsNull(GeologyService.HandleProspectingRequest(player, new IndustryProspecting
            {
                ToolGuid = 0,
                ToolKind = (uint)DeployableKind.DiamondCoreDrill,
                Mode = 3,
                Cell = 0x8E600001u,
            }, out _));
            Assert.IsFalse(GeologyService.GetDeposit(10101).CoredFlag, "ToolGuid=0 must never core a deposit");

            // ToolGuid == 0 ONLY allowed for Mode == 0 Mag-Grav Recon (without ToolKind override)
            var recon = GeologyService.HandleProspectingRequest(player, new IndustryProspecting
            {
                ToolGuid = 0,
                ToolKind = 0,
                Mode = 0,
                Cell = 0x8E600001u,
            }, out var reconErr);
            Assert.IsNotNull(recon, reconErr);

            // Spawn and power all 4 prospecting tools
            DeployableManager.SpawnDeployable(4000010, desertPos, player);
            DeployableManager.SpawnDeployable(4000086, desertPos, player);
            var gpr = DeployableManager.SpawnDeployable(4000070, desertPos, player);
            var seis = DeployableManager.SpawnDeployable(4000071, desertPos, player);
            var drill = DeployableManager.SpawnDeployable(4000072, desertPos, player);
            var assayLab = DeployableManager.SpawnDeployable(4000073, desertPos, player);
            DeployableManager.Tick(1.0);

            // 2. Remote landblock spoof (Dericost cell while player is in Dereth) MUST be rejected
            Assert.IsNull(GeologyService.HandleProspectingRequest(player, new IndustryProspecting
            {
                ToolGuid = drill.Guid.Full,
                ToolKind = (uint)DeployableKind.DiamondCoreDrill,
                Mode = 2,
                Cell = 0xB33F8001u,
            }, out var cellErr));
            StringAssert.Contains(cellErr, "range");
            Assert.IsFalse(GeologyService.GetDeposit(10901).CoredFlag);

            // 3. ToolKind mismatch against deployed tool.Kind (GPR trying to run CoreDrill) MUST be rejected
            Assert.IsNull(GeologyService.HandleProspectingRequest(player, new IndustryProspecting
            {
                ToolGuid = gpr.Guid.Full,
                ToolKind = (uint)DeployableKind.DiamondCoreDrill,
                Mode = 2,
                Cell = 0x8E600001u,
            }, out var mismatchErr));
            StringAssert.Contains(mismatchErr, "mismatch");
            Assert.IsFalse(GeologyService.GetDeposit(10101).CoredFlag);

            // Invalid Mode for GPR (Mode = 2 instead of 1) rejected
            Assert.IsNull(GeologyService.HandleProspectingRequest(player, new IndustryProspecting
            {
                ToolGuid = gpr.Guid.Full,
                ToolKind = (uint)DeployableKind.GprScanner,
                Mode = 2,
                Cell = 0x8E600001u,
            }, out _));

            // 4. Spec-compliant (ToolKind, Mode) pairs succeed: (38,1), (39,1), (40,2), (41,3)
            var res38 = GeologyService.HandleProspectingRequest(player, new IndustryProspecting
            {
                ToolGuid = gpr.Guid.Full,
                ToolKind = 38,
                Mode = 1,
                Cell = 0x8E600001u,
            }, out var e38);
            Assert.IsNotNull(res38, e38);
            Assert.AreEqual(38u, res38.ToolKind);

            var res39 = GeologyService.HandleProspectingRequest(player, new IndustryProspecting
            {
                ToolGuid = seis.Guid.Full,
                ToolKind = 39,
                Mode = 1,
                Cell = 0x8E600001u,
            }, out var e39);
            Assert.IsNotNull(res39, e39);
            Assert.AreEqual(39u, res39.ToolKind);
            Assert.AreEqual(0, res39.Flags & 0x04, "Vibroseis scan must not set cored flag");

            var res40 = GeologyService.HandleProspectingRequest(player, new IndustryProspecting
            {
                ToolGuid = drill.Guid.Full,
                ToolKind = 40,
                Mode = 2,
                Cell = 0x8E600001u,
            }, out var e40);
            Assert.IsNotNull(res40, e40);
            Assert.AreEqual(40u, res40.ToolKind);
            Assert.AreNotEqual(0, res40.Flags & 0x04, "DiamondCoreDrill Mode=2 must set cored flag");
            Assert.IsTrue(GeologyService.GetDeposit(10101).CoredFlag);

            var res41 = GeologyService.HandleProspectingRequest(player, new IndustryProspecting
            {
                ToolGuid = assayLab.Guid.Full,
                ToolKind = 41,
                Mode = 3,
                Cell = 0x8E600001u,
            }, out var e41);
            Assert.IsNotNull(res41, e41);
            Assert.AreEqual(41u, res41.ToolKind);
            Assert.IsTrue(res41.ApiGravity > 35f && res41.GradeBps > 0);
        }

        [TestMethod]
        public void F11_Extraction_ResourceTypeCompatibility_And_0x0914_ActionSemantics()
        {
            var pos = new Position(0xA9B40001u, 96f, 96f, 94f, 0, 0, 0, 1);
            var player = CreateTestPlayer(0x50000001u, 0xA9B40001u, 96f, 96f, 94f, monarchId: 0x50000001u);
            TownEconomyManager.SetTownOwner(1u, 0x50000001u, "CONTROLLED");

            DeployableManager.SpawnDeployable(4000010, pos, player);
            var genset = DeployableManager.SpawnDeployable(4000086, pos, player) as IndustrialGensetDeployable;
            var miner = DeployableManager.SpawnDeployable(4000075, pos, player) as IndustrySkidDeployable;
            var pumpjack = DeployableManager.SpawnDeployable(4000079, pos, player) as PumpjackTreeDeployable;
            var mint = DeployableManager.SpawnDeployable(4000093, pos, player) as TownMintDeployable;
            DeployableManager.Tick(1.0);

            Assert.IsTrue(GeologyService.TryDrillCore(10201, out _, out _)); // pyreal_ore
            Assert.IsTrue(GeologyService.TryDrillCore(10101, out _, out _)); // light_sweet_crude_oil

            // Oil extraction on hard-rock pyreal_ore (10201) MUST return false
            Assert.IsFalse(IndustryManager.TryRunOilExtraction(pumpjack, 10201, 50.0, out _, out _, out var oilErr));
            StringAssert.Contains(oilErr, "not a petroleum");

            // Hard-rock mining on crude oil (10101) MUST return false
            Assert.IsFalse(IndustryManager.TryRunMiningExtraction(miner, 10101, 50.0, out _, out var mineErr));
            StringAssert.Contains(mineErr, "petroleum");

            // 0x0914 Action == 2 (Stop) on TownMint must stop facility and NEVER mint
            TownEconomyManager.RecordWarehouseDelivery(1u, "pyreal_bar", 1);
            var mintStop = IndustryManager.HandleFacilityAction(player, new IndustryFacilityAction
            {
                FacilityGuid = mint.Guid.Full,
                Action = 2, // Stop
                RecipeId = IndustryManager.PyrealBarWcid,
                Param = 1,
            }, out var stopErr);
            Assert.IsNotNull(mintStop, stopErr);
            Assert.AreEqual((byte)0, mintStop.Status);
            Assert.IsFalse(mint.IsActive);
            Assert.AreEqual(0L, TownEconomyManager.GetSpendableTreasuryPyreals(1u));
            Assert.AreEqual(1, TownEconomyManager.GetWarehouseStockQty(1u, "pyreal_bar"));

            // 0x0914 Action == 4 (LoadInput) refuels IndustrialGenset only with physical warehouse/inventory fuel
            double fuelBefore = genset.FuelSecondsRemaining;
            TownEconomyManager.RecordWarehouseDelivery(1u, "ulsd_diesel", 5);
            var refuelState = IndustryManager.HandleFacilityAction(player, new IndustryFacilityAction
            {
                FacilityGuid = genset.Guid.Full,
                Action = 4, // LoadInput
                Param = 2,
            }, out var refuelErr);
            Assert.IsNotNull(refuelState, refuelErr);
            Assert.AreEqual(fuelBefore + 2.0 * IndustrialGensetDeployable.SecondsPerFuelUnit, genset.FuelSecondsRemaining, 0.1);
            Assert.AreEqual(3, TownEconomyManager.GetWarehouseStockQty(1u, "ulsd_diesel"));

            // 0x0914 Action == 2 (Stop) on IndustrySkid deactivates even without power
            miner.IsActive = true;
            miner.OnlineFlags = 0;
            var skidStop = IndustryManager.HandleFacilityAction(player, new IndustryFacilityAction
            {
                FacilityGuid = miner.Guid.Full,
                Action = 2,
            }, out _);
            Assert.IsNotNull(skidStop);
            Assert.IsFalse(miner.IsActive);
        }

        [TestMethod]
        public void F11_0x0914_GensetRefuel_RequiresAuthAndPhysicalFuel_RejectsFreeMaxFuel()
        {
            uint ownerMonarch = 0x50000001u;
            uint enemyMonarch = 0x99990001u;
            uint townId = 1u;
            TownEconomyManager.SetTownOwner(townId, ownerMonarch, "CONTROLLED");

            var holtPos = new Position(0xA9B40001u, 96f, 96f, 94f, 0, 0, 0, 1);
            var owner = CreateTestPlayer(ownerMonarch, 0xA9B40001u, 96f, 96f, 94f, monarchId: ownerMonarch);
            var enemy = CreateTestPlayer(enemyMonarch, 0xA9B40001u, 96f, 96f, 94f, monarchId: enemyMonarch);
            InitializePlayerInventory(owner);
            InitializePlayerInventory(enemy);

            var genset = DeployableManager.SpawnDeployable(4000086, holtPos, owner) as IndustrialGensetDeployable;
            Assert.IsNotNull(genset);
            double initialFuel = genset.FuelSecondsRemaining;

            // 1. Unsworn enemy sending Action=4, Param=uint.MaxValue with 0 fuel MUST return null and leave fuel unchanged
            Assert.IsNull(IndustryManager.HandleFacilityAction(enemy, new IndustryFacilityAction
            {
                FacilityGuid = genset.Guid.Full,
                Action = 4,
                Param = uint.MaxValue,
            }, out _));
            Assert.AreEqual(initialFuel, genset.FuelSecondsRemaining, 0.001);

            // 2. Owner sending Action=4, Param=uint.MaxValue with 0 fuel MUST return null and leave fuel unchanged
            Assert.IsNull(IndustryManager.HandleFacilityAction(owner, new IndustryFacilityAction
            {
                FacilityGuid = genset.Guid.Full,
                Action = 4,
                Param = uint.MaxValue,
            }, out _));
            Assert.AreEqual(initialFuel, genset.FuelSecondsRemaining, 0.001);

            // 3. Owner sending Action=4, Param=1 with 0 warehouse stock and 0 inventory scarabs MUST return null
            Assert.IsNull(IndustryManager.HandleFacilityAction(owner, new IndustryFacilityAction
            {
                FacilityGuid = genset.Guid.Full,
                Action = 4,
                Param = 1,
            }, out _));
            Assert.AreEqual(initialFuel, genset.FuelSecondsRemaining, 0.001);

            // 4. Owner with warehouse ulsd_diesel consumes real stock and caps at MaxFuelSeconds
            TownEconomyManager.RecordWarehouseDelivery(townId, "ulsd_diesel", 20);
            var state1 = IndustryManager.HandleFacilityAction(owner, new IndustryFacilityAction
            {
                FacilityGuid = genset.Guid.Full,
                Action = 4,
                Param = 2,
            }, out var err1);
            Assert.IsNotNull(state1, err1);
            Assert.AreEqual(initialFuel + 3600.0, genset.FuelSecondsRemaining, 0.1);
            Assert.AreEqual(18, TownEconomyManager.GetWarehouseStockQty(townId, "ulsd_diesel"));

            // Refuel up to cap (MaxFuelSeconds = 28,800s; 7,200 -> 28,800 needs 12 units of 1,800s fuel, leaving 6 from 18)
            var stateCap = IndustryManager.HandleFacilityAction(owner, new IndustryFacilityAction
            {
                FacilityGuid = genset.Guid.Full,
                Action = 4,
                Param = 15,
            }, out var errCap);
            Assert.IsNotNull(stateCap, errCap);
            Assert.AreEqual(IndustrialGensetDeployable.MaxFuelSeconds, genset.FuelSecondsRemaining, 0.1);
            Assert.AreEqual(6, TownEconomyManager.GetWarehouseStockQty(townId, "ulsd_diesel"));

            // 5. Wilderness genset (tid == 0) refuels via Platinum Scarab (8897) from inventory
            var wildPos = new Position(0x00010001u, 96f, 96f, 10f, 0, 0, 0, 1);
            var wildOwner = CreateTestPlayer(ownerMonarch, 0x00010001u, 96f, 96f, 10f, monarchId: ownerMonarch);
            InitializePlayerInventory(wildOwner);
            var scarab = CreateTestGenericItem(PowerGeneratorDeployable.ScarabWcid, "Platinum Scarab", stackSize: 3);
            wildOwner.Inventory[scarab.Guid] = scarab;
            var wildGenset = DeployableManager.SpawnDeployable(4000086, wildPos, wildOwner) as IndustrialGensetDeployable;
            Assert.IsNotNull(wildGenset);
            double wildBefore = wildGenset.FuelSecondsRemaining;

            var wildState = IndustryManager.HandleFacilityAction(wildOwner, new IndustryFacilityAction
            {
                FacilityGuid = wildGenset.Guid.Full,
                Action = 4,
                Param = 2,
            }, out var wildErr);
            Assert.IsNotNull(wildState, wildErr);
            Assert.AreEqual(wildBefore + 2.0 * PowerGeneratorDeployable.BurnRateSecondsPerScarab, wildGenset.FuelSecondsRemaining, 0.1);
            Assert.AreEqual(1, wildOwner.GetNumInventoryItemsOfWCID(PowerGeneratorDeployable.ScarabWcid));
        }

        [TestMethod]
        public void F11_0x0914_Authorization_RejectsUnswornEnemy_AcrossAllActionsAndFacilities()
        {
            uint ownerMonarch = 0x50000001u;
            uint enemyMonarch = 0x99990001u;
            uint townId = 1u;
            TownEconomyManager.SetTownOwner(townId, ownerMonarch, "CONTROLLED");

            var holtPos = new Position(0xA9B40001u, 96f, 96f, 94f, 0, 0, 0, 1);
            var owner = CreateTestPlayer(ownerMonarch, 0xA9B40001u, 96f, 96f, 94f, monarchId: ownerMonarch);
            var enemy = CreateTestPlayer(enemyMonarch, 0xA9B40001u, 96f, 96f, 94f, monarchId: enemyMonarch);

            DeployableManager.SpawnDeployable(4000010, holtPos, owner);
            var genset = DeployableManager.SpawnDeployable(4000086, holtPos, owner) as IndustrialGensetDeployable;
            var mint = DeployableManager.SpawnDeployable(4000093, holtPos, owner) as TownMintDeployable;
            var workshop = DeployableManager.SpawnDeployable(4000094, holtPos, owner) as TownWorkshopDeployable;
            var skid = DeployableManager.SpawnDeployable(4000075, holtPos, owner) as IndustrySkidDeployable;
            DeployableManager.Tick(1.0);

            Assert.IsTrue(mint.IsActive && workshop.IsActive && genset.IsActive && skid.IsActive);

            // Action=2 (Stop) by unsworn enemy MUST fail and keep IsActive == true on all 4 facility types
            foreach (var facility in new DeployableBase[] { mint, workshop, genset, skid })
            {
                for (byte action = 1; action <= 5; action++)
                {
                    Assert.IsNull(IndustryManager.HandleFacilityAction(enemy, new IndustryFacilityAction
                    {
                        FacilityGuid = facility.Guid.Full,
                        Action = action,
                        RecipeId = 1,
                        Param = 1,
                    }, out _), $"Enemy must be rejected for Action={action} on {facility.Kind}");
                }
                Assert.IsTrue(facility.IsActive, $"{facility.Kind} must remain active after enemy rejection");
            }

            // Wilderness facility (tid == 0) also rejects rival enemy
            var wildPos = new Position(0x00010001u, 96f, 96f, 10f, 0, 0, 0, 1);
            var wildOwner = CreateTestPlayer(ownerMonarch, 0x00010001u, 96f, 96f, 10f, monarchId: ownerMonarch);
            var wildEnemy = CreateTestPlayer(enemyMonarch, 0x00010001u, 96f, 96f, 10f, monarchId: enemyMonarch);
            var wildSkid = DeployableManager.SpawnDeployable(4000075, wildPos, wildOwner) as IndustrySkidDeployable;
            Assert.IsNotNull(wildSkid);
            Assert.IsNull(IndustryManager.HandleFacilityAction(wildEnemy, new IndustryFacilityAction
            {
                FacilityGuid = wildSkid.Guid.Full,
                Action = 2,
            }, out _));
            Assert.IsTrue(wildSkid.IsActive);
        }

        [TestMethod]
        public void F11_0x0914_StateMutationOrdering_LeavesUnpoweredFacilitiesInactive()
        {
            uint ownerMonarch = 0x50000001u;
            uint townId = 1u;
            TownEconomyManager.SetTownOwner(townId, ownerMonarch, "CONTROLLED");
            TownEconomyManager.RecordWarehouseDelivery(townId, "pyreal_bar", 2);
            TownEconomyManager.RecordWarehouseDelivery(townId, "paraffin_wax", 2);

            var holtPos = new Position(0xA9B40001u, 96f, 96f, 94f, 0, 0, 0, 1);
            var owner = CreateTestPlayer(ownerMonarch, 0xA9B40001u, 96f, 96f, 94f, monarchId: ownerMonarch);

            // Spawn FluxPod with 0 power generation + facilities set IsActive=false, OnlineFlags=0
            DeployableManager.SpawnDeployable(4000010, holtPos, owner);
            var skid = DeployableManager.SpawnDeployable(4000075, holtPos, owner) as IndustrySkidDeployable;
            var mint = DeployableManager.SpawnDeployable(4000093, holtPos, owner) as TownMintDeployable;
            var workshop = DeployableManager.SpawnDeployable(4000094, holtPos, owner) as TownWorkshopDeployable;
            Assert.IsNotNull(skid);
            Assert.IsNotNull(mint);
            Assert.IsNotNull(workshop);

            skid.IsActive = false;
            skid.OnlineFlags = 0;
            mint.IsActive = false;
            mint.OnlineFlags = 0;
            workshop.IsActive = false;
            workshop.OnlineFlags = 0;

            Assert.IsNull(IndustryManager.HandleFacilityAction(owner, new IndustryFacilityAction
            {
                FacilityGuid = skid.Guid.Full,
                Action = 1,
            }, out _));
            Assert.IsFalse(skid.IsActive);
            Assert.AreEqual(0, skid.OnlineFlags);

            Assert.IsNull(IndustryManager.HandleFacilityAction(owner, new IndustryFacilityAction
            {
                FacilityGuid = mint.Guid.Full,
                Action = 1,
                RecipeId = IndustryManager.PyrealBarWcid,
                Param = 1,
            }, out _));
            Assert.IsFalse(mint.IsActive);
            Assert.AreEqual(0, mint.OnlineFlags);

            Assert.IsNull(IndustryManager.HandleFacilityAction(owner, new IndustryFacilityAction
            {
                FacilityGuid = workshop.Guid.Full,
                Action = 1,
                RecipeId = 1,
                Param = 0x70001234u,
            }, out _));
            Assert.IsFalse(workshop.IsActive);
            Assert.AreEqual(0, workshop.OnlineFlags);
        }

        [TestMethod]
        public void F12_ConsumerInitialization_Unpowered_And_45R1ReeferOrientedBounds()
        {
            var pos = new Position(0xA9B40001u, 96f, 96f, 10f, 0, 0, 0, 1);
            // Spawn FluxPod + consumer with 0 generation -> consumer MUST start IsPowered == false
            DeployableManager.SpawnDeployable(4000010, pos);
            var adu = DeployableManager.SpawnDeployable(4000081, pos) as IndustrySkidDeployable;
            var reefer45 = DeployableManager.SpawnDeployable(4000061, pos) as IsoContainerDeployable;
            Assert.IsNotNull(adu);
            Assert.IsNotNull(reefer45);
            Assert.IsFalse(adu.IsPowered, "Consumer deployable with 0 generation must start IsPowered=false");
            Assert.AreEqual(0, adu.OnlineFlags & DeployableOnlineFlags.Powered);
            Assert.IsFalse(reefer45.IsPoweredReefer, "45R1 Reefer with 0 generation must start unpowered");

            // Power the 45R1 Reefer and test oriented container bounds (12.192 m long, 2.438 m wide)
            reefer45.ExternalReeferPowerConnected = true;
            Assert.IsTrue(reefer45.IsPoweredReefer);

            var (gx, gy, gz) = Vehicle.ToGlobal(pos);
            // Rear-end inside 45R1 (-5.5 m along Y)
            var insideRearPack = CreateTestContainer(AllocGuid(), Vehicle.ToPosition(gx, gy - 5.5, gz + 0.5, Quaternion.Identity));
            // Lateral outside 45R1 (+3.0 m along X)
            var outsideSidePack = CreateTestContainer(AllocGuid(), Vehicle.ToPosition(gx + 3.0, gy, gz + 0.5, Quaternion.Identity));

            Assert.IsTrue(PerishableDecay.IsInsidePoweredReefer(insideRearPack, null),
                "45R1 Reefer rear-end (-5.5 m inside 12.192 m container) must freeze perishable decay");
            Assert.IsFalse(PerishableDecay.IsInsidePoweredReefer(outsideSidePack, null),
                "Outside lateral (+3.0 m) of 45R1 Reefer must NOT freeze perishable decay");
        }

        [TestMethod]
        public void F11_0x0914_StopTickStart_PoweredVsUnpoweredAndOverloadedGrids()
        {
            uint monarchId = 0x50000001u;
            uint vassalGuid = 0x50000002u;
            uint vendorGuid = 0x70001234u;
            uint townId = 1u;
            TownEconomyManager.SetTownOwner(townId, monarchId, "CONTROLLED");

            var holtPos = new Position(0xA9B40001u, 96f, 96f, 94f, 0, 0, 0, 1);
            var vassal = CreateTestPlayer(vassalGuid, 0xA9B40001u, 96f, 96f, 94f, monarchId: monarchId);

            // A: 150 kW surplus MicroGrid
            DeployableManager.SpawnDeployable(4000010, holtPos, vassal);
            var genset = DeployableManager.SpawnDeployable(4000086, holtPos, vassal) as IndustrialGensetDeployable;
            var mint = DeployableManager.SpawnDeployable(4000093, holtPos, vassal) as TownMintDeployable;
            var workshop = DeployableManager.SpawnDeployable(4000094, holtPos, vassal) as TownWorkshopDeployable;
            var reefer22 = DeployableManager.SpawnDeployable(4000060, holtPos, vassal) as IsoContainerDeployable;
            var reefer45 = DeployableManager.SpawnDeployable(4000061, holtPos, vassal) as IsoContainerDeployable;
            var drill = DeployableManager.SpawnDeployable(4000072, holtPos, vassal) as ProspectingDeployable;
            var skid = DeployableManager.SpawnDeployable(4000075, holtPos, vassal) as IndustrySkidDeployable;
            Assert.IsNotNull(genset);
            Assert.IsNotNull(mint);
            Assert.IsNotNull(workshop);
            Assert.IsNotNull(reefer22);
            Assert.IsNotNull(reefer45);
            Assert.IsNotNull(drill);
            Assert.IsNotNull(skid);

            DeployableManager.Tick(1.0);
            Assert.IsTrue(mint.IsPowered && workshop.IsPowered && reefer22.IsPowered && reefer45.IsPowered && drill.IsPowered && skid.IsPowered);

            // Stop all consumers and tick
            foreach (var unit in new DeployableBase[] { mint, workshop, reefer22, reefer45, drill, skid })
            {
                var stopped = IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction
                {
                    FacilityGuid = unit.Guid.Full,
                    Action = 2,
                }, out var stopErr);
                Assert.IsNotNull(stopped, stopErr);
            }
            DeployableManager.Tick(1.0);

            foreach (var unit in new DeployableBase[] { mint, workshop, reefer22, reefer45, drill, skid })
            {
                Assert.IsFalse(unit.IsActive, $"{unit.Kind} should be inactive after Stop");
                Assert.IsFalse(unit.IsPowered, $"{unit.Kind} should be unpowered after Stop");
                Assert.AreEqual(0, unit.OnlineFlags & (DeployableOnlineFlags.Active | DeployableOnlineFlags.Powered));
            }
            Assert.IsFalse(reefer22.IsPoweredReefer);
            Assert.IsFalse(reefer45.IsPoweredReefer);

            // A1: TownMint Action=1 restart
            TownEconomyManager.RecordWarehouseDelivery(townId, "pyreal_bar", 2);
            var mintStart = IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction
            {
                FacilityGuid = mint.Guid.Full,
                Action = 1,
                RecipeId = IndustryManager.PyrealBarWcid,
                Param = 1,
            }, out var mintErr);
            Assert.IsNotNull(mintStart, mintErr);
            Assert.AreEqual((byte)2, mintStart.Status);
            Assert.IsTrue(mint.IsActive && mint.IsPowered);
            Assert.AreNotEqual(0, mint.OnlineFlags & DeployableOnlineFlags.Powered);
            Assert.AreEqual(10_000L, TownEconomyManager.GetSpendableTreasuryPyreals(townId));
            Assert.AreEqual(1, TownEconomyManager.GetWarehouseStockQty(townId, "pyreal_bar"));

            // A2: TownWorkshop Action=1 and Action=5 restart
            TownEconomyManager.RecordWarehouseDelivery(townId, "paraffin_wax", 4);
            var wsStart = IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction
            {
                FacilityGuid = workshop.Guid.Full,
                Action = 1,
                RecipeId = 1,
                Param = vendorGuid,
            }, out var wsErr1);
            Assert.IsNotNull(wsStart, wsErr1);
            Assert.AreEqual((byte)2, wsStart.Status);
            Assert.IsTrue(workshop.IsActive && workshop.IsPowered);
            Assert.AreEqual(10, TownEconomyManager.GetVendorStock(townId, vendorGuid, TownEconomyManager.PrismaticTaperWcid));
            Assert.AreEqual(2, TownEconomyManager.GetWarehouseStockQty(townId, "paraffin_wax"));

            Assert.IsNotNull(IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction { FacilityGuid = workshop.Guid.Full, Action = 2 }, out _));
            DeployableManager.Tick(1.0);
            Assert.IsFalse(workshop.IsActive || workshop.IsPowered);

            var wsCollect = IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction
            {
                FacilityGuid = workshop.Guid.Full,
                Action = 5,
                RecipeId = 1,
                Param = vendorGuid,
            }, out var wsErr5);
            Assert.IsNotNull(wsCollect, wsErr5);
            Assert.AreEqual((byte)2, wsCollect.Status);
            Assert.IsTrue(workshop.IsActive && workshop.IsPowered);
            Assert.AreEqual(20, TownEconomyManager.GetVendorStock(townId, vendorGuid, TownEconomyManager.PrismaticTaperWcid));
            Assert.AreEqual(0, TownEconomyManager.GetWarehouseStockQty(townId, "paraffin_wax"));

            // A3 & A4: 22R1 & 45R1 Reefers restart
            var r22Start = IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction { FacilityGuid = reefer22.Guid.Full, Action = 1 }, out var r22Err);
            Assert.IsNotNull(r22Start, r22Err);
            Assert.AreEqual((byte)1, r22Start.Status);
            Assert.IsTrue(reefer22.IsActive && reefer22.IsPowered && reefer22.IsPoweredReefer);

            var r45Start = IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction { FacilityGuid = reefer45.Guid.Full, Action = 1 }, out var r45Err);
            Assert.IsNotNull(r45Start, r45Err);
            Assert.AreEqual((byte)1, r45Start.Status);
            Assert.IsTrue(reefer45.IsActive && reefer45.IsPowered && reefer45.IsPoweredReefer);

            // A5: DiamondCoreDrill & IndustrySkid restart (plus 0x0913 Mode=2 probe post-restart on deposit landblock)
            var drillStart = IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction { FacilityGuid = drill.Guid.Full, Action = 1 }, out var drillErr);
            Assert.IsNotNull(drillStart, drillErr);
            Assert.AreEqual((byte)1, drillStart.Status);
            Assert.IsTrue(drill.IsActive && drill.IsPowered);

            var skidStart = IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction { FacilityGuid = skid.Guid.Full, Action = 1 }, out var skidErr);
            Assert.IsNotNull(skidStart, skidErr);
            Assert.AreEqual((byte)1, skidStart.Status);
            Assert.IsTrue(skid.IsActive && skid.IsPowered);

            // Verify 0x0913 Mode=2 core drill immediately operational after Stop->Tick->Start on deposit landblock
            var depositPos = new Position(0x8E600001u, 96f, 96f, 10f, 0, 0, 0, 1);
            var depositPlayer = CreateTestPlayer(monarchId, 0x8E600001u, 96f, 96f, 10f, monarchId: monarchId);
            DeployableManager.SpawnDeployable(4000010, depositPos, depositPlayer);
            DeployableManager.SpawnDeployable(4000086, depositPos, depositPlayer);
            var depositDrill = DeployableManager.SpawnDeployable(4000072, depositPos, depositPlayer) as ProspectingDeployable;
            Assert.IsNotNull(depositDrill);
            DeployableManager.Tick(1.0);
            Assert.IsNotNull(IndustryManager.HandleFacilityAction(depositPlayer, new IndustryFacilityAction { FacilityGuid = depositDrill.Guid.Full, Action = 2 }, out _));
            DeployableManager.Tick(1.0);
            Assert.IsNotNull(IndustryManager.HandleFacilityAction(depositPlayer, new IndustryFacilityAction { FacilityGuid = depositDrill.Guid.Full, Action = 1 }, out var dRestartErr), dRestartErr);
            var survey = GeologyService.HandleProspectingRequest(depositPlayer, new IndustryProspecting
            {
                ToolGuid = depositDrill.Guid.Full,
                ToolKind = (uint)DeployableKind.DiamondCoreDrill,
                Mode = 2,
                Cell = 0x8E600001u,
            }, out var surveyErr);
            Assert.IsNotNull(survey, surveyErr);
            Assert.IsTrue(GeologyService.GetDeposit(10101).CoredFlag);

            // A6: BESS-buffered MicroGrid restart (0 W active generation + charged IndustrialBess18MJ)
            DeployableManager.Clear();
            DeployableManager.EnterWorldOverrideForTesting = _ => true;
            TownEconomyManager.ResetForTesting();
            TownEconomyManager.SetTownOwner(townId, monarchId, "CONTROLLED");
            TownEconomyManager.RecordWarehouseDelivery(townId, "pyreal_bar", 2);

            DeployableManager.SpawnDeployable(4000010, holtPos, vassal);
            var bess = DeployableManager.SpawnDeployable(4000087, holtPos, vassal) as IndustrialBessDeployable;
            var bessMint = DeployableManager.SpawnDeployable(4000093, holtPos, vassal) as TownMintDeployable;
            var bessSkid = DeployableManager.SpawnDeployable(4000075, holtPos, vassal) as IndustrySkidDeployable;
            var bessReefer = DeployableManager.SpawnDeployable(4000060, holtPos, vassal) as IsoContainerDeployable;
            Assert.IsNotNull(bess);
            Assert.IsNotNull(bessMint);
            Assert.IsNotNull(bessSkid);
            Assert.IsNotNull(bessReefer);

            bessMint.IsActive = false; bessMint.OnlineFlags = 0;
            bessSkid.IsActive = false; bessSkid.OnlineFlags = 0;
            bessReefer.IsActive = false; bessReefer.OnlineFlags = 0;
            bess.CapacitorJoules = 1_000_000f; // Enough for 1 s window (30k + 28k + 5k = 63k J)

            Assert.IsNotNull(IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction
            {
                FacilityGuid = bessMint.Guid.Full,
                Action = 1,
                RecipeId = IndustryManager.PyrealBarWcid,
                Param = 1,
            }, out var bmErr), bmErr);
            Assert.IsTrue(bessMint.IsActive && bessMint.IsPowered);

            Assert.IsNotNull(IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction
            {
                FacilityGuid = bessSkid.Guid.Full,
                Action = 1,
            }, out var bsErr), bsErr);
            Assert.IsTrue(bessSkid.IsActive && bessSkid.IsPowered);

            Assert.IsNotNull(IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction
            {
                FacilityGuid = bessReefer.Guid.Full,
                Action = 1,
            }, out var brErr), brErr);
            Assert.IsTrue(bessReefer.IsActive && bessReefer.IsPowered && bessReefer.IsPoweredReefer);

            // Insufficient BESS buffer (< 1 s deficit) must reject and keep IsActive == false, OnlineFlags == 0
            bessMint.IsActive = false; bessMint.OnlineFlags = 0;
            bessSkid.IsActive = false; bessSkid.OnlineFlags = 0;
            bess.CapacitorJoules = 10_000f;
            Assert.IsNull(IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction
            {
                FacilityGuid = bessMint.Guid.Full,
                Action = 1,
                RecipeId = IndustryManager.PyrealBarWcid,
                Param = 1,
            }, out _));
            Assert.IsFalse(bessMint.IsActive);
            Assert.AreEqual(0, bessMint.OnlineFlags);
            Assert.IsNull(IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction
            {
                FacilityGuid = bessSkid.Guid.Full,
                Action = 1,
            }, out _));
            Assert.IsFalse(bessSkid.IsActive);
            Assert.AreEqual(0, bessSkid.OnlineFlags);

            // A7: Externally-powered 22R1 Reefer (Grid == null, ExternalReeferPowerConnected == true) Stop -> Start
            var rackPos = new Position(0xEAF90001u, 96f, 96f, 10f, 0, 0, 0, 1);
            var rackPlayer = CreateTestPlayer(monarchId, 0xEAF90001u, 96f, 96f, 10f, monarchId: monarchId);
            var extReefer = DeployableManager.SpawnDeployable(4000060, rackPos, rackPlayer) as IsoContainerDeployable;
            Assert.IsNotNull(extReefer);
            Assert.IsNull(extReefer.Grid);
            extReefer.ExternalReeferPowerConnected = true;
            Assert.IsTrue(extReefer.IsPoweredReefer);

            Assert.IsNotNull(IndustryManager.HandleFacilityAction(rackPlayer, new IndustryFacilityAction { FacilityGuid = extReefer.Guid.Full, Action = 2 }, out _));
            Assert.IsFalse(extReefer.IsActive || extReefer.IsPoweredReefer);

            var extRestart = IndustryManager.HandleFacilityAction(rackPlayer, new IndustryFacilityAction { FacilityGuid = extReefer.Guid.Full, Action = 1 }, out var extErr);
            Assert.IsNotNull(extRestart, extErr);
            Assert.AreEqual((byte)1, extRestart.Status);
            Assert.IsTrue(extReefer.IsActive && extReefer.IsPoweredReefer);
            Assert.AreEqual(0, extReefer.OnlineFlags & DeployableOnlineFlags.Powered);

            // B1-B5: Unpowered 0 W grid (FluxPod only)
            DeployableManager.Clear();
            DeployableManager.EnterWorldOverrideForTesting = _ => true;
            TownEconomyManager.ResetForTesting();
            TownEconomyManager.SetTownOwner(townId, monarchId, "CONTROLLED");
            TownEconomyManager.RecordWarehouseDelivery(townId, "pyreal_bar", 2);
            TownEconomyManager.RecordWarehouseDelivery(townId, "paraffin_wax", 4);

            DeployableManager.SpawnDeployable(4000010, holtPos, vassal);
            var uMint = DeployableManager.SpawnDeployable(4000093, holtPos, vassal) as TownMintDeployable;
            var uWs = DeployableManager.SpawnDeployable(4000094, holtPos, vassal) as TownWorkshopDeployable;
            var uR22 = DeployableManager.SpawnDeployable(4000060, holtPos, vassal) as IsoContainerDeployable;
            var uR45 = DeployableManager.SpawnDeployable(4000061, holtPos, vassal) as IsoContainerDeployable;
            var uDrill = DeployableManager.SpawnDeployable(4000072, holtPos, vassal) as ProspectingDeployable;
            DeployableManager.Tick(1.0);

            foreach (var unit in new DeployableBase[] { uMint, uWs, uR22, uR45, uDrill })
                Assert.IsNotNull(IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction { FacilityGuid = unit.Guid.Full, Action = 2 }, out _));
            DeployableManager.Tick(1.0);

            Assert.IsNull(IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction
            {
                FacilityGuid = uMint.Guid.Full,
                Action = 1,
                RecipeId = IndustryManager.PyrealBarWcid,
                Param = 1,
            }, out var uMintErr));
            Assert.IsNotNull(uMintErr);

            Assert.IsNull(IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction
            {
                FacilityGuid = uWs.Guid.Full,
                Action = 1,
                RecipeId = 1,
                Param = vendorGuid,
            }, out var uWsErr));
            Assert.IsNotNull(uWsErr);

            Assert.IsNull(IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction { FacilityGuid = uR22.Guid.Full, Action = 1 }, out var uR22Err));
            Assert.IsNotNull(uR22Err);
            Assert.IsNull(IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction { FacilityGuid = uR45.Guid.Full, Action = 1 }, out var uR45Err));
            Assert.IsNotNull(uR45Err);
            Assert.IsNull(IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction { FacilityGuid = uDrill.Guid.Full, Action = 1 }, out var uDrillErr));
            Assert.IsNotNull(uDrillErr);

            foreach (var unit in new DeployableBase[] { uMint, uWs, uR22, uR45, uDrill })
            {
                Assert.IsFalse(unit.IsActive);
                Assert.AreEqual(0, unit.OnlineFlags & (DeployableOnlineFlags.Active | DeployableOnlineFlags.Powered));
                Assert.IsFalse(unit.IsPowered);
            }
            Assert.IsFalse(uR22.IsPoweredReefer);
            Assert.IsFalse(uR45.IsPoweredReefer);
            Assert.AreEqual(0L, TownEconomyManager.GetSpendableTreasuryPyreals(townId));
            Assert.AreEqual(2, TownEconomyManager.GetWarehouseStockQty(townId, "pyreal_bar"));
            Assert.AreEqual(4, TownEconomyManager.GetWarehouseStockQty(townId, "paraffin_wax"));
            Assert.AreEqual(0, TownEconomyManager.GetVendorStock(townId, vendorGuid, TownEconomyManager.PrismaticTaperWcid));

            // C1: Overloaded 15 kW-surplus grid (150 kW genset - 75 kW PyroSmelter - 60 kW AduRefinery = 15 kW)
            DeployableManager.Clear();
            DeployableManager.EnterWorldOverrideForTesting = _ => true;
            TownEconomyManager.ResetForTesting();
            TownEconomyManager.SetTownOwner(townId, monarchId, "CONTROLLED");
            TownEconomyManager.RecordWarehouseDelivery(townId, "pyreal_bar", 2);

            DeployableManager.SpawnDeployable(4000010, holtPos, vassal);
            DeployableManager.SpawnDeployable(4000086, holtPos, vassal); // +150 kW
            DeployableManager.SpawnDeployable(4000083, holtPos, vassal); // -75 kW
            DeployableManager.SpawnDeployable(4000081, holtPos, vassal); // -60 kW
            var ovMint = DeployableManager.SpawnDeployable(4000093, holtPos, vassal) as TownMintDeployable;
            var ovReefer = DeployableManager.SpawnDeployable(4000060, holtPos, vassal) as IsoContainerDeployable;
            ovMint.IsActive = false; ovMint.OnlineFlags = 0;
            ovReefer.IsActive = false; ovReefer.OnlineFlags = 0;
            DeployableManager.Tick(1.0);

            // 15 kW < 30 kW -> TownMint must fail
            Assert.IsNull(IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction
            {
                FacilityGuid = ovMint.Guid.Full,
                Action = 1,
                RecipeId = IndustryManager.PyrealBarWcid,
                Param = 1,
            }, out _));
            Assert.IsFalse(ovMint.IsActive);
            Assert.AreEqual(0, ovMint.OnlineFlags);

            // 15 kW >= 5 kW -> 22R1 Reefer must succeed
            var ovR22 = IndustryManager.HandleFacilityAction(vassal, new IndustryFacilityAction { FacilityGuid = ovReefer.Guid.Full, Action = 1 }, out var ovR22Err);
            Assert.IsNotNull(ovR22, ovR22Err);
            Assert.IsTrue(ovReefer.IsActive && ovReefer.IsPowered && ovReefer.IsPoweredReefer);
        }

        [TestMethod]
        public void F11_0x0914_WildernessAndTownOwnership_AllegianceTransitionsAndDefectorRejection()
        {
            uint monarchA = 0x50000001u;
            uint monarchB = 0x99990001u;

            // W1: Wilderness (tid == 0, dungeon cell 0x00010100u) Guild Defector across 4 facility classes
            var wildPos = new Position(0x00010100u, 96f, 96f, 10f, 0, 0, 0, 1);
            Assert.IsNull(TownRegistry.ResolveTown(wildPos), "0x00010100u must resolve to wilderness (tid == 0)");

            var p1 = CreateTestPlayer(0x50000011u, 0x00010100u, 96f, 96f, 10f, monarchId: monarchA);
            var p2 = CreateTestPlayer(0x50000012u, 0x00010100u, 96f, 96f, 10f, monarchId: monarchA);

            DeployableManager.SpawnDeployable(4000010, wildPos, p1);
            var wGenset = DeployableManager.SpawnDeployable(4000086, wildPos, p1) as IndustrialGensetDeployable;
            var wSkid = DeployableManager.SpawnDeployable(4000075, wildPos, p1) as IndustrySkidDeployable;
            var wReefer = DeployableManager.SpawnDeployable(4000060, wildPos, p1) as IsoContainerDeployable;
            var wDrill = DeployableManager.SpawnDeployable(4000072, wildPos, p1) as ProspectingDeployable;
            DeployableManager.Tick(1.0);

            // Before defection: P1 and P2 succeed
            foreach (var f in new DeployableBase[] { wSkid, wGenset, wReefer, wDrill })
            {
                Assert.IsNotNull(IndustryManager.HandleFacilityAction(p1, new IndustryFacilityAction { FacilityGuid = f.Guid.Full, Action = 2 }, out _));
                Assert.IsNotNull(IndustryManager.HandleFacilityAction(p2, new IndustryFacilityAction { FacilityGuid = f.Guid.Full, Action = 1 }, out _));
                Assert.IsTrue(f.IsActive);
            }

            // P1 defects to Rival Guild B
            p1.MonarchId = monarchB;
            foreach (var f in new DeployableBase[] { wSkid, wGenset, wReefer, wDrill })
            {
                for (byte act = 1; act <= 5; act++)
                {
                    Assert.IsNull(IndustryManager.HandleFacilityAction(p1, new IndustryFacilityAction
                    {
                        FacilityGuid = f.Guid.Full,
                        Action = act,
                        Param = 1,
                    }, out _), $"Defector P1 must be rejected for Action={act} on {f.Kind}");
                }
                Assert.IsTrue(f.IsActive);
            }

            // P1 breaks allegiance (solo) -> still rejected
            p1.MonarchId = null;
            foreach (var f in new DeployableBase[] { wSkid, wGenset, wReefer, wDrill })
            {
                Assert.IsNull(IndustryManager.HandleFacilityAction(p1, new IndustryFacilityAction { FacilityGuid = f.Guid.Full, Action = 2 }, out _));
                Assert.IsTrue(f.IsActive);
            }

            // Guild A peer P2 still allowed
            Assert.IsNotNull(IndustryManager.HandleFacilityAction(p2, new IndustryFacilityAction { FacilityGuid = wSkid.Guid.Full, Action = 2 }, out _));
            Assert.IsNotNull(IndustryManager.HandleFacilityAction(p2, new IndustryFacilityAction { FacilityGuid = wSkid.Guid.Full, Action = 1 }, out _));

            // W2: Solo player deploys in wilderness, then swears into Guild A
            var pSolo = CreateTestPlayer(0x50000021u, 0x00010100u, 96f, 96f, 10f, monarchId: 0);
            var soloSkid = DeployableManager.SpawnDeployable(4000075, wildPos, pSolo) as IndustrySkidDeployable;
            var soloReefer = DeployableManager.SpawnDeployable(4000060, wildPos, pSolo) as IsoContainerDeployable;
            Assert.IsNotNull(soloSkid);
            Assert.IsNotNull(soloReefer);
            Assert.AreEqual(pSolo.Guid.Full, soloSkid.DeployerMonarchId);
            Assert.AreEqual(pSolo.Guid.Full, soloSkid.OwnerMonarchId);
            Assert.AreEqual(0u, soloReefer.OwnerMonarchId);
            Assert.AreEqual(pSolo.Guid.Full, soloReefer.DeployerMonarchId);

            pSolo.MonarchId = monarchA;
            Assert.AreEqual(pSolo.Guid.Full, soloSkid.OwnerMonarchId);
            Assert.IsNotNull(IndustryManager.HandleFacilityAction(pSolo, new IndustryFacilityAction { FacilityGuid = soloSkid.Guid.Full, Action = 2 }, out _));
            Assert.IsNotNull(IndustryManager.HandleFacilityAction(pSolo, new IndustryFacilityAction { FacilityGuid = soloSkid.Guid.Full, Action = 1 }, out _));
            Assert.IsNotNull(IndustryManager.HandleFacilityAction(pSolo, new IndustryFacilityAction { FacilityGuid = soloReefer.Guid.Full, Action = 2 }, out _));
            Assert.IsNotNull(IndustryManager.HandleFacilityAction(pSolo, new IndustryFacilityAction { FacilityGuid = soloReefer.Guid.Full, Action = 1 }, out _));

            // Guild A peer P2 cannot operate P_solo's personal deployables
            Assert.IsNull(IndustryManager.HandleFacilityAction(p2, new IndustryFacilityAction { FacilityGuid = soloSkid.Guid.Full, Action = 2 }, out _));
            Assert.IsTrue(soloSkid.IsActive);
            Assert.IsNull(IndustryManager.HandleFacilityAction(p2, new IndustryFacilityAction { FacilityGuid = soloReefer.Guid.Full, Action = 2 }, out _));
            Assert.IsTrue(soloReefer.IsActive);

            // U1: Unclaimed Town 2 (Sanamar 0x33D90001u, OwnerMonarchId == 0)
            var sanamarPos = new Position(0x33D90001u, 96f, 96f, 10f, 0, 0, 0, 1);
            var p1Sanamar = CreateTestPlayer(0x50000011u, 0x33D90001u, 96f, 96f, 10f, monarchId: monarchA);
            DeployableManager.SpawnDeployable(4000010, sanamarPos, p1Sanamar);
            var uGenset = DeployableManager.SpawnDeployable(4000086, sanamarPos, p1Sanamar) as IndustrialGensetDeployable;
            var uSkid = DeployableManager.SpawnDeployable(4000075, sanamarPos, p1Sanamar) as IndustrySkidDeployable;
            var uMint = DeployableManager.SpawnDeployable(4000093, sanamarPos, p1Sanamar) as TownMintDeployable;
            var uWs = DeployableManager.SpawnDeployable(4000094, sanamarPos, p1Sanamar) as TownWorkshopDeployable;
            DeployableManager.Tick(1.0);

            Assert.IsNull(IndustryManager.HandleFacilityAction(p1Sanamar, new IndustryFacilityAction { FacilityGuid = uMint.Guid.Full, Action = 2 }, out _));
            Assert.IsNull(IndustryManager.HandleFacilityAction(p1Sanamar, new IndustryFacilityAction { FacilityGuid = uWs.Guid.Full, Action = 2 }, out _));
            Assert.IsNotNull(IndustryManager.HandleFacilityAction(p1Sanamar, new IndustryFacilityAction { FacilityGuid = uSkid.Guid.Full, Action = 2 }, out _));
            Assert.IsNotNull(IndustryManager.HandleFacilityAction(p1Sanamar, new IndustryFacilityAction { FacilityGuid = uSkid.Guid.Full, Action = 1 }, out _));

            p1Sanamar.MonarchId = monarchB;
            Assert.IsNull(IndustryManager.HandleFacilityAction(p1Sanamar, new IndustryFacilityAction { FacilityGuid = uSkid.Guid.Full, Action = 2 }, out _));
            Assert.IsTrue(uSkid.IsActive);
            Assert.IsNull(IndustryManager.HandleFacilityAction(p1Sanamar, new IndustryFacilityAction { FacilityGuid = uGenset.Guid.Full, Action = 2 }, out _));
            Assert.IsTrue(uGenset.IsActive);

            // T1: Claimed Town 1 (0xA9B40001u) Vassal & Flip + Genset 28,799 s Headroom Cap
            uint townId = 1u;
            TownEconomyManager.SetTownOwner(townId, monarchA, "CONTROLLED");
            var holtPos = new Position(0xA9B40001u, 96f, 96f, 94f, 0, 0, 0, 1);
            var ownerA = CreateTestPlayer(monarchA, 0xA9B40001u, 96f, 96f, 94f, monarchId: monarchA);
            var vassalA = CreateTestPlayer(0x50000002u, 0xA9B40001u, 96f, 96f, 94f, monarchId: monarchA);
            var enemyB = CreateTestPlayer(monarchB, 0xA9B40001u, 96f, 96f, 94f, monarchId: monarchB);

            DeployableManager.SpawnDeployable(4000010, holtPos, ownerA);
            var tGenset = DeployableManager.SpawnDeployable(4000086, holtPos, ownerA) as IndustrialGensetDeployable;
            var tMint = DeployableManager.SpawnDeployable(4000093, holtPos, ownerA) as TownMintDeployable;
            var tSkid = DeployableManager.SpawnDeployable(4000075, holtPos, ownerA) as IndustrySkidDeployable;
            DeployableManager.Tick(1.0);

            Assert.IsNotNull(IndustryManager.HandleFacilityAction(vassalA, new IndustryFacilityAction { FacilityGuid = tMint.Guid.Full, Action = 2 }, out _));
            Assert.IsNull(IndustryManager.HandleFacilityAction(enemyB, new IndustryFacilityAction { FacilityGuid = tSkid.Guid.Full, Action = 2 }, out _));
            Assert.IsTrue(tSkid.IsActive);

            // Flip town to Monarch B -> Vassal A rejected, Enemy B allowed even on facilities deployed by Monarch A
            TownEconomyManager.SetTownOwner(townId, monarchB, "CONTROLLED");
            Assert.IsNull(IndustryManager.HandleFacilityAction(vassalA, new IndustryFacilityAction { FacilityGuid = tSkid.Guid.Full, Action = 2 }, out _));
            Assert.IsTrue(tSkid.IsActive);
            Assert.IsNotNull(IndustryManager.HandleFacilityAction(enemyB, new IndustryFacilityAction { FacilityGuid = tSkid.Guid.Full, Action = 2 }, out _));
            Assert.IsFalse(tSkid.IsActive);

            // Genset 28,799 s headroom cap: Param=100 consumes ONLY 1 unit (not 100)
            TownEconomyManager.RecordWarehouseDelivery(townId, "ulsd_diesel", 120);
            tGenset.FuelSecondsRemaining = IndustrialGensetDeployable.MaxFuelSeconds - 1.0;
            var capMsg = IndustryManager.HandleFacilityAction(enemyB, new IndustryFacilityAction
            {
                FacilityGuid = tGenset.Guid.Full,
                Action = 4,
                Param = 100,
            }, out var capErr);
            Assert.IsNotNull(capMsg, capErr);
            Assert.AreEqual(IndustrialGensetDeployable.MaxFuelSeconds, tGenset.FuelSecondsRemaining, 0.001);
            Assert.AreEqual(119, TownEconomyManager.GetWarehouseStockQty(townId, "ulsd_diesel"));
        }
    }
}
