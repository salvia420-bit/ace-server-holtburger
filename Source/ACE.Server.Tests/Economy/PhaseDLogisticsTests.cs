using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Economy;
using ACE.Server.Managers;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.AirDefense;
using ACE.Server.Vehicles.Deployables;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests.Economy
{
    [TestClass]
    public class PhaseDLogisticsTests
    {
        private uint _nextGuid = 0x76000001u;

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
            AirDefenseManager.ClearStations();
            RadarIff.ResetPolicies();
            VehicleManager.EnabledOverride = true;
            LogisticsNavGraph.ClearCacheForTesting();
            LogisticsEngine.ResetForTesting();
        }

        [TestCleanup]
        public void Cleanup()
        {
            LogisticsEngine.ResetForTesting();
            DeployableManager.Clear();
            AirDefenseManager.ClearStations();
            RadarIff.ResetPolicies();
            IndustryManager.ResetForTesting();
            GeologyService.ResetForTesting();
            SiegeManager.ResetForTesting();
            TownEconomyManager.EnabledOverride = null;
            TownEconomyManager.ResetForTesting();
            VehicleManager.EnabledOverride = null;
            LogisticsNavGraph.ClearCacheForTesting();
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
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = $"TestPlayer_{guid:X}" },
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

        private WorldObject CreatePerishableBioGland(uint wcid = 10864u, string name = "Olthoi Venom Sac")
        {
            var guid = AllocGuid();
            var weenie = new Weenie
            {
                WeenieClassId = wcid,
                ClassName = $"test_gland_{wcid}",
                WeenieType = WeenieType.Generic,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.StackSize] = 1,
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
            var item = new GenericObject(weenie, new ObjectGuid(guid));
            PerishableDecay.EnsureInitialized(item);
            return item;
        }

        [TestMethod]
        public void F14_NavGraph_101Towns_11OuterPorts_Item2Exclusion_AndMultimodalRouting()
        {
            var nav = LogisticsNavGraph.LoadDefault();
            Assert.IsNotNull(nav);
            Assert.AreEqual(101, nav.Towns.Count);
            Assert.AreEqual(60, nav.Towns.Count(t => t.ContinentId == 0));
            Assert.AreEqual(41, nav.Towns.Count(t => t.ContinentId == 1));
            Assert.AreEqual(11, nav.Ports.Count);
            Assert.IsFalse(nav.HasInnerSeaLane());

            foreach (var port in nav.Ports)
                Assert.AreEqual(20, port.TerrainCode & 0x1F, $"Port {port.Name} must have deep-water terrain mask 20");

            // Strict Item 2 exclusions
            Assert.IsNull(nav.GetPortByLandblock(0x7A63u));
            Assert.IsNull(nav.GetPortByLandblock(0x4866u));
            Assert.IsFalse(nav.TryFindSeaRouteByLandblock(0x7A63u, 0x4866u, out _));
            Assert.IsFalse(nav.TryFindSeaRoute(1u, 2u, out _, requiredBasin: "inner_sea"));
            Assert.IsFalse(nav.TryFindRoute(1u, 5u, out _, requiredBasin: "inner_sea"));

            // Reject synthetic Inner Sea JSON injection
            string syntheticBad = "{\"schema\":\"hb-logistics-nav-graph-v1\",\"version\":1,\"basins\":{\"outer_ocean\":{},\"inner_sea\":{}},\"towns\":[],\"ports\":[]}";
            bool threwBadBasin = false;
            try { LogisticsNavGraph.LoadFromJson(syntheticBad); }
            catch (InvalidOperationException) { threwBadBasin = true; }
            Assert.IsTrue(threwBadBasin, "LoadFromJson must reject synthetic inner_sea basin");

            // Overland road routing: Holtburg (1) -> Shoushi (5) succeeds; Holtburg (1) -> Vasmora (61) fails overland
            Assert.IsTrue(nav.TryFindOverlandRoute(1u, 5u, allowFourWdLow: false, out var landRoute));
            Assert.IsFalse(landRoute.UsesSea);
            Assert.IsTrue(landRoute.TotalLengthM > 40_000.0);

            Assert.IsFalse(nav.TryFindOverlandRoute(1u, 61u, allowFourWdLow: true, out _));

            // Multimodal routing across Outer Ocean: Holtburg (1) -> Vasmora (61)
            Assert.IsTrue(nav.TryFindRoute(1u, 61u, out var multiRoute, allowSea: true, allowFourWdLow: true));
            Assert.IsTrue(multiRoute.UsesSea);
            Assert.IsTrue(multiRoute.TotalLengthM > 90_000.0);

            // Pure Outer Ocean sea lane: NE Marine Terminal (1) -> Dericost Landing (2)
            Assert.IsTrue(nav.TryFindSeaRoute(1u, 2u, out var seaRoute));
            Assert.IsTrue(seaRoute.UsesSea);
            Assert.IsTrue(seaRoute.TotalLengthM > 35_000.0);

            // Sample pose halfway through sea lane lands inside Ocean Corridor [48960, 68928)
            var midPose = LogisticsNavGraph.SamplePoseAtDistance(seaRoute, seaRoute.TotalLengthM * 0.5);
            Assert.IsTrue(midPose.Y >= LandblockManager.OceanCorridorYMin && midPose.Y < LandblockManager.OceanCorridorYMax);

            // 4WD-Low spur requirement for Timaru (41)
            Assert.IsFalse(nav.TryFindRoute(41u, 1u, out _, allowSea: true, allowFourWdLow: false));
            Assert.IsTrue(nav.TryFindRoute(41u, 1u, out var timaruRoute, allowSea: true, allowFourWdLow: true));
            Assert.IsTrue(timaruRoute.Uses4wdLow);
        }

        [TestMethod]
        public void F15_MacroLod_1HzAccumulator_FuelBurn_AndOutOfFuelStall()
        {
            var convoy = LogisticsEngine.DispatchConvoy(
                ownerMonarchId: 0x50000001u,
                originTownId: 1u,
                destTownId: 5u,
                vehicleClass: (byte)VehicleClass.HeavyTractor,
                error: out var err,
                commodityId: "iron_ore",
                commodityQty: 25,
                initialFuelLiters: 0.015); // Enough for 37.5 m at 0.0004 L/m (< 2 sec at 22 m/s)
            Assert.IsNotNull(convoy, err);
            Assert.AreEqual(LogisticsConvoyStatus.EnRoute, convoy.Status);

            // 0.5 s does not trigger 1 Hz Macro step yet
            LogisticsEngine.TickForTesting(0.5);
            Assert.AreEqual(0.0, convoy.SplineSM, 1e-6);

            // Another 0.5 s triggers 1 Hz step: advances 22 m and burns 0.0088 L
            LogisticsEngine.TickForTesting(0.5);
            Assert.AreEqual(22.0, convoy.SplineSM, 0.01);
            Assert.IsTrue(convoy.FuelLiters > 0.0 && convoy.FuelLiters < 0.015);
            Assert.AreEqual(LogisticsConvoyStatus.EnRoute, convoy.Status);

            // Next 1.0 s burns remaining 0.0062 L -> advances 15.5 m (total 37.5 m) and stalls OutOfFuel
            LogisticsEngine.TickForTesting(1.0);
            Assert.AreEqual(37.5, convoy.SplineSM, 0.05);
            Assert.AreEqual(0.0, convoy.FuelLiters, 1e-9);
            Assert.AreEqual(LogisticsConvoyStatus.OutOfFuel, convoy.Status);

            // Additional ticks must keep convoy stalled (no teleportation, no negative fuel/spline)
            double stalledSpline = convoy.SplineSM;
            LogisticsEngine.TickForTesting(10.0);
            Assert.AreEqual(stalledSpline, convoy.SplineSM, 1e-6);
            Assert.AreEqual(0.0, convoy.FuelLiters, 1e-9);

            // Verify DB snapshot clamps negative/NaN values
            convoy.SplineSM = -5.0;
            convoy.FuelLiters = double.NaN;
            var dbRow = convoy.ToDbRow();
            Assert.IsTrue(dbRow.SplineSM >= 0.0);
            Assert.IsTrue(dbRow.FuelLiters >= 0.0);
        }

        [TestMethod]
        public void F15_MicroLod_480mMaterialization_Dematerialization_AndOceanCorridorSafety()
        {
            var convoy = LogisticsEngine.DispatchSeaConvoy(
                ownerMonarchId: 0x50000001u,
                originPortId: 1u,
                destPortId: 2u,
                error: out var err,
                commodityId: "pyreal_ore",
                commodityQty: 12);
            Assert.IsNotNull(convoy, err);

            // 1. Advance just outside NE Marine Terminal (coastal Dereth water, Y < 48960) to verify exact 480m/481m boundary
            double sCoastal = LogisticsEngine.StepMacroConvoyForTesting((uint)convoy.ConvoyId, 100.0);
            Assert.IsTrue(sCoastal > 500.0);
            Assert.IsTrue(convoy.WorldY < LandblockManager.OceanCorridorYMin);
            Assert.AreEqual(LogisticsLodState.Macro, convoy.LodState);
            Assert.AreEqual(0u, convoy.VehicleGuid);

            // Observer at 481 m stays Macro-LOD
            var observerPosFar = Vehicle.ToPosition(convoy.WorldX + 481.0, convoy.WorldY, 0.0, Quaternion.Identity);
            var observer = CreateTestPlayer(0x50000099u, observerPosFar.Cell, observerPosFar.Pos.X, observerPosFar.Pos.Y, observerPosFar.Pos.Z, monarchId: 0x50000001u);
            LogisticsEngine.RegisterObserverForTesting(observer);

            LogisticsEngine.TickForTesting(0.25);
            Assert.AreEqual(LogisticsLodState.Macro, convoy.LodState);
            Assert.AreEqual(0u, convoy.VehicleGuid);

            // Move observer to <= 480.0 m (479.9 m avoids float32 Position rounding above 480.0 m) -> materializes M/V Dereth Feeder (4000050)
            observer.Location = Vehicle.ToPosition(convoy.WorldX + 479.9, convoy.WorldY, 0.0, Quaternion.Identity);
            LogisticsEngine.TickForTesting(0.25);

            Assert.AreEqual(LogisticsLodState.Micro, convoy.LodState);
            Assert.AreNotEqual(0u, convoy.VehicleGuid);
            var ship = VehicleManager.Get(convoy.VehicleGuid);
            Assert.IsNotNull(ship);
            Assert.AreEqual(4_000_050u, ship.WeenieClassId);
            Assert.AreEqual(VehicleLocomotion.Marine, ship.Profile.Locomotion);
            Assert.AreEqual((byte)VehicleClass.ContainerShipFeeder, ship.Profile.VehicleClass);
            Assert.IsTrue(ship.IsExcludedFromBiotaPersistence);

            // Move observer out to 481.0 m -> cleanly dematerializes back to Macro-LOD
            uint oldVehicleGuid = convoy.VehicleGuid;
            observer.Location = Vehicle.ToPosition(convoy.WorldX + 481.0, convoy.WorldY, 0.0, Quaternion.Identity);
            LogisticsEngine.TickForTesting(0.25);

            Assert.AreEqual(LogisticsLodState.Macro, convoy.LodState);
            Assert.AreEqual(0u, convoy.VehicleGuid);
            Assert.IsNull(VehicleManager.Get(oldVehicleGuid));

            // 2. Advance into Ocean Corridor [48960, 68928) -> verify airborne/seated observer triggers safe Micro-LOD without landblock stalls
            double sMidOcean = LogisticsEngine.StepMacroConvoyForTesting((uint)convoy.ConvoyId, 2800.0);
            Assert.IsTrue(sMidOcean > 17_000.0);
            Assert.IsTrue(convoy.WorldY >= LandblockManager.OceanCorridorYMin && convoy.WorldY < LandblockManager.OceanCorridorYMax);

            var scoutPlane = VehicleManager.SpawnAutonomous(VehicleProfile.HellcatDemo(), convoy.WorldX + 200.0, convoy.WorldY, 150.0, 0.0, out var planeErr);
            Assert.IsNotNull(scoutPlane, planeErr);
            VehicleManager.SetSeatedForTesting(observer, scoutPlane, 0);

            LogisticsEngine.TickForTesting(0.5);
            Assert.AreEqual(LogisticsLodState.Micro, convoy.LodState);
            var midOceanShip = VehicleManager.Get(convoy.VehicleGuid);
            Assert.IsNotNull(midOceanShip);
            VehicleManager.StepVehicleForTesting(midOceanShip, null);
            VehicleManager.ClearSeatedForTesting(observer);
        }

        [TestMethod]
        public void F15_RadarIntersection_Interdiction_AndProvenanceDelivery()
        {
            uint friendlyMonarch = 0x50000001u;
            uint enemyMonarch = 0x60000001u;

            TownEconomyManager.SetTownOwner(1u, friendlyMonarch, "CONTROLLED");
            TownEconomyManager.SetTownOwner(5u, friendlyMonarch, "CONTROLLED");

            // 1. Place enemy GroundRadar (4000015) powered by FluxPod + Genset near Holtburg route start
            var convoy = LogisticsEngine.DispatchConvoy(
                ownerMonarchId: friendlyMonarch,
                originTownId: 1u,
                destTownId: 5u,
                vehicleClass: (byte)VehicleClass.HeavyTractor,
                error: out var err,
                commodityId: "steel_ingot",
                commodityQty: 40);
            Assert.IsNotNull(convoy, err);

            // Advance 1 step to get convoy position on road
            LogisticsEngine.TickForTesting(1.0);
            var radarPos = Vehicle.ToPosition(convoy.WorldX + 50.0, convoy.WorldY, convoy.WorldZ, Quaternion.Identity);
            var enemyPlayer = CreateTestPlayer(enemyMonarch, radarPos.Cell, radarPos.Pos.X, radarPos.Pos.Y, radarPos.Pos.Z, monarchId: enemyMonarch);

            DeployableManager.SpawnDeployable(4000010, radarPos, enemyPlayer);
            DeployableManager.SpawnDeployable(4000086, radarPos, enemyPlayer);
            var radar = DeployableManager.SpawnDeployable(4000015, radarPos, enemyPlayer) as GroundRadarDeployable;
            Assert.IsNotNull(radar);
            DeployableManager.Tick(1.0);
            Assert.IsTrue(radar.IsPowered);

            bool detectedEventFired = false;
            LogisticsEngine.ConvoyRadarDetected += (cid, m, s) =>
            {
                if (cid == convoy.ConvoyId && m == enemyMonarch)
                    detectedEventFired = true;
            };

            LogisticsEngine.TickForTesting(1.0);
            Assert.IsTrue(convoy.RadarDetected);
            Assert.IsTrue(detectedEventFired);
            Assert.AreEqual(enemyMonarch, convoy.DetectingMonarchId);

            // Out-of-range interdiction fails; within 150 m succeeds and captures cargo
            enemyPlayer.Location = Vehicle.ToPosition(convoy.WorldX + 300.0, convoy.WorldY, convoy.WorldZ, Quaternion.Identity);
            Assert.IsFalse(LogisticsEngine.TryInterdictConvoy(convoy.ConvoyId, enemyPlayer, true, out _));

            // Place enemy inside Shoushi (town 5) or near convoy to capture
            TownEconomyManager.SetTownOwner(12u, enemyMonarch, "CONTROLLED");
            enemyPlayer.Location = Vehicle.ToPosition(convoy.WorldX + 30.0, convoy.WorldY, convoy.WorldZ, Quaternion.Identity);
            Assert.IsTrue(LogisticsEngine.TryInterdictConvoy(convoy.ConvoyId, enemyPlayer, captureCargo: true, out var intErr), intErr);
            Assert.AreEqual(LogisticsConvoyStatus.Interdicted, convoy.Status);

            // 2. Second convoy completes full route -> deposits warehouse stock + verifies >= 1,500 m provenance
            var convoy2 = LogisticsEngine.DispatchConvoy(
                ownerMonarchId: friendlyMonarch,
                originTownId: 1u,
                destTownId: 5u,
                vehicleClass: (byte)VehicleClass.HeavyTractor,
                error: out var err2,
                commodityId: "steel_ingot",
                commodityQty: 50,
                initialFuelLiters: 500.0);
            Assert.IsNotNull(convoy2, err2);
            Assert.IsTrue(SiegeManager.HasValidSupplyProvenance(convoy2.OriginLandblockId, 5u));

            int beforeQty = TownEconomyManager.GetWarehouseStockQty(5u, "steel_ingot");
            // Step until arrival (~46.8 km / 22 m/s = ~2130 s)
            LogisticsEngine.StepMacroConvoyForTesting((uint)convoy2.ConvoyId, 2500.0);
            Assert.AreEqual(LogisticsConvoyStatus.Arrived, convoy2.Status);
            Assert.AreEqual(beforeQty + 50, TownEconomyManager.GetWarehouseStockQty(5u, "steel_ingot"));
        }

        [TestMethod]
        public void F15_0x0915_ConvoyOrderAndState_RoundTrip()
        {
            uint monarchId = 0x50000001u;
            TownEconomyManager.SetTownOwner(1u, monarchId, "CONTROLLED");
            TownEconomyManager.SeedWarehouseStock(1u, "iron_ore", 25);
            TownEconomyManager.SeedWarehouseStock(1u, "ulsd_diesel", 5);

            var holtPos = Vehicle.ToPosition(32532.0, 34567.1, 94.0, Quaternion.Identity);
            var player = CreateTestPlayer(monarchId, holtPos.Cell, holtPos.Pos.X, holtPos.Pos.Y, holtPos.Pos.Z, monarchId: monarchId);

            // 1. Dispatch via C2S 0x0915 (requires ownership, <= 40m presence, real commodity & fuel stock)
            var order = new LogisticsConvoyOrder
            {
                ConvoyId = 777u,
                Action = (byte)LogisticsConvoyAction.Dispatch,
                VehicleClass = (byte)VehicleClass.HeavyTractor,
                Flags = 0x01,
                OriginTownId = 1u,
                DestTownId = 5u,
                ContainerKind = 4000020u,
                CommodityId = 1u, // iron_ore
            };

            var packedC2S = VehicleWire.Pack(order);
            var parsedC2S = VehicleWire.ReadC2S(VehicleWire.OpLogisticsConvoyOrder, new System.IO.BinaryReader(new System.IO.MemoryStream(packedC2S))) as LogisticsConvoyOrder;
            Assert.IsNotNull(parsedC2S);

            var stateMsg = LogisticsEngine.HandleConvoyOrder(player, parsedC2S, out var err);
            Assert.IsNotNull(stateMsg, err);
            Assert.AreEqual(777UL, stateMsg.ConvoyId);
            Assert.AreEqual((byte)LogisticsLodState.Macro, stateMsg.LodState);
            Assert.AreEqual((byte)LogisticsConvoyStatus.EnRoute, stateMsg.Status);
            Assert.AreEqual(300.0f, stateMsg.FuelLiters, 0.01f);
            Assert.AreEqual(15, TownEconomyManager.GetWarehouseStockQty(1u, "iron_ore"), "0x0915 must deduct 10 units of commodity from origin warehouse");
            Assert.AreEqual(2, TownEconomyManager.GetWarehouseStockQty(1u, "ulsd_diesel"), "0x0915 must deduct ulsd_diesel fuel from origin warehouse");

            var packedS2C = VehicleWire.Pack(stateMsg);
            var parsedS2C = VehicleWire.ReadS2C(VehicleWire.OpLogisticsConvoyState, packedS2C) as LogisticsConvoyStateMsg;
            Assert.IsNotNull(parsedS2C);
            Assert.AreEqual(777UL, parsedS2C.ConvoyId);
            Assert.AreEqual(1u, parsedS2C.OriginTownId);
            Assert.AreEqual(5u, parsedS2C.DestTownId);

            // 2. Query & Abort via C2S 0x0915
            var queryMsg = LogisticsEngine.HandleConvoyOrder(player, new LogisticsConvoyOrder { ConvoyId = 777u, Action = (byte)LogisticsConvoyAction.Query }, out var queryErr);
            Assert.IsNotNull(queryMsg, queryErr);
            Assert.AreEqual(777UL, queryMsg.ConvoyId);

            var abortOrder = new LogisticsConvoyOrder { ConvoyId = 777u, Action = (byte)LogisticsConvoyAction.Abort };
            var abortState = LogisticsEngine.HandleConvoyOrder(player, abortOrder, out var abortErr);
            Assert.IsNotNull(abortState, abortErr);
            Assert.AreEqual((byte)LogisticsConvoyStatus.Aborted, abortState.Status);
        }

        [TestMethod]
        public void F15_MarinePhysics_Ship4000050_AndBay06PoweredReeferFreezeAndThaw()
        {
            var profile = VehicleProfile.GetByWcid(4_000_050u);
            Assert.IsNotNull(profile);
            Assert.AreEqual(VehicleLocomotion.Marine, profile.Locomotion);
            Assert.AreEqual((byte)VehicleClass.ContainerShipFeeder, profile.VehicleClass);
            Assert.AreEqual(6.2f, profile.VMax, 0.01f);
            Assert.AreEqual(-3.2f, profile.ReverseMax, 0.01f);
            Assert.AreEqual(0.24f, profile.YawRate, 0.001f);

            var ship = VehicleManager.SpawnAutonomous(profile, 44960.0, 48500.0, 0.0, 0.0, out var err, 0x50000001u);
            Assert.IsNotNull(ship, err);
            Assert.AreEqual(4_000_050u, ship.WeenieClassId);
            Assert.IsTrue(ship.IsExcludedFromBiotaPersistence);

            // Step hydrodynamic MarineModel in open water (code 20)
            var input = new MarineInput { Throttle = 1.0, TargetRudderRad = 0.25 };
            for (int i = 0; i < 60; i++)
                MarineModel.Step(ref ship.MarineState, in input, ship.MarineParams, (_, _) => 20, MarineModel.Dt, swellEnabled: true);

            Assert.IsTrue(ship.MarineState.Speed > 0.5);
            Assert.IsTrue(ship.MarineState.Y > 48500.0);
            Assert.IsFalse(ship.MarineState.Grounded);
            Assert.IsTrue(Math.Abs(ship.MarineState.Z) <= 0.35); // Buoyancy wave envelope

            // Grounding guard when hitting dry land (code 1)
            double preGroundY = ship.MarineState.Y;
            MarineModel.Step(ref ship.MarineState, in input, ship.MarineParams, (_, _) => 1, MarineModel.Dt, swellEnabled: false);
            Assert.IsTrue(ship.MarineState.Grounded);
            Assert.AreEqual(preGroundY, ship.MarineState.Y, 0.01);

            // Dock 22R1 Reefer into Bay 06 -> ExternalReeferPowerConnected freezes perishable at 0.0x
            var reeferPos = Vehicle.ToPosition(ship.MarineState.X, ship.MarineState.Y, 3.95, Quaternion.Identity);
            var reefer = DeployableManager.SpawnDeployable(4000060u, reeferPos) as IsoContainerDeployable;
            Assert.IsNotNull(reefer);
            var bioGland = CreatePerishableBioGland();
            Assert.IsTrue(reefer.TryStorePerishableItem(bioGland, out _));

            Assert.IsTrue(ship.DockReeferInBay06(reefer));
            Assert.IsTrue(reefer.ExternalReeferPowerConnected);
            Assert.IsTrue(reefer.IsPoweredReefer);

            double initialFresh = PerishableDecay.GetFreshnessPercent(bioGland);
            reefer.Tick(3_600.0);
            Assert.AreEqual(initialFresh, PerishableDecay.GetFreshnessPercent(bioGland), 0.001, "Powered Bay 06 Reefer must freeze decay at 0.0x");

            // Exhaust ship generator fuel -> Bay 06 loses power -> Reefer thaws and decays
            ship.FuelLiters = 0.0f;
            ship.SyncBay06ReeferPower();
            Assert.IsFalse(reefer.ExternalReeferPowerConnected);
            Assert.IsFalse(reefer.IsPoweredReefer);

            reefer.Tick(3_600.0);
            Assert.IsTrue(PerishableDecay.GetFreshnessPercent(bioGland) < initialFresh - 10.0, "Unpowered Reefer must resume perishable decay");
        }

        [TestMethod]
        public void F15_MarineTerminalDeployables_4000051To4000057_AndReeferRackBay4000055Freeze()
        {
            var portPos = Vehicle.ToPosition(44960.0, 47860.0, 2.0, Quaternion.Identity);
            var expectedKinds = new (uint Wcid, DeployableKind Kind)[]
            {
                (4_000_051u, DeployableKind.StsGantryCrane),
                (4_000_052u, DeployableKind.RmgYardCrane),
                (4_000_053u, DeployableKind.RtgYardCrane),
                (4_000_054u, DeployableKind.TerminalTractorShuttle),
                (4_000_055u, DeployableKind.ReeferRackBay),
                (4_000_056u, DeployableKind.QuayBollard),
                (4_000_057u, DeployableKind.MarineFender),
            };

            DeployableManager.SpawnDeployable(4000010, portPos);
            DeployableManager.SpawnDeployable(4000086, portPos); // 150 kW genset #1
            DeployableManager.SpawnDeployable(4000086, portPos); // 150 kW genset #2 (300 kW > 263 kW port terminal load)

            MarineTerminalDeployable rack = null;
            foreach (var (wcid, kind) in expectedKinds)
            {
                var dep = DeployableManager.SpawnDeployable(wcid, portPos) as MarineTerminalDeployable;
                Assert.IsNotNull(dep, $"Failed to spawn MarineTerminalDeployable {wcid}");
                Assert.AreEqual(kind, dep.Kind);
                Assert.IsTrue(dep.IsExcludedFromBiotaPersistence);
                if (wcid == 4_000_055u) rack = dep;
            }
            Assert.IsNotNull(rack);

            // Place 45R1 Reefer outside FluxPod +-75m wireless range so it relies strictly on ReeferRackBay shore power
            var reeferPos = Vehicle.ToPosition(44960.0 + 80.0, 47860.0, 2.0, Quaternion.Identity);
            var reefer45 = DeployableManager.SpawnDeployable(4000061u, reeferPos) as IsoContainerDeployable;
            Assert.IsNotNull(reefer45);
            Assert.IsFalse(reefer45.IsPowered, "45R1 outside wireless FluxPod cube must not be wirelessly powered");
            var bioGland = CreatePerishableBioGland();
            Assert.IsTrue(reefer45.TryStorePerishableItem(bioGland, out _));

            // Before MicroGrid tick: rack not yet powered
            Assert.IsTrue(rack.DockReefer(reefer45));
            DeployableManager.Tick(1.0);
            Assert.IsTrue(rack.IsPowered, "ReeferRackBay (4000055) should be powered by MicroGrid");
            Assert.IsTrue(reefer45.ExternalReeferPowerConnected);
            Assert.IsTrue(reefer45.IsPoweredReefer);

            double initialFresh = PerishableDecay.GetFreshnessPercent(bioGland);
            reefer45.Tick(3_600.0);
            Assert.AreEqual(initialFresh, PerishableDecay.GetFreshnessPercent(bioGland), 0.001);

            // Power down ReeferRackBay -> docked Reefer thaws
            rack.IsActive = false;
            DeployableManager.Tick(1.0);
            Assert.IsFalse(reefer45.ExternalReeferPowerConnected);
            reefer45.Tick(3_600.0);
            Assert.IsTrue(PerishableDecay.GetFreshnessPercent(bioGland) < initialFresh - 10.0);
        }

        [TestMethod]
        public void F15_0x0915_ClosedLoopValidation_RejectsUnbackedRemoteAndHijack()
        {
            uint monarchA = 0x50000001u;
            uint monarchB = 0x60000001u;
            var holtPos = Vehicle.ToPosition(32532.0, 34567.1, 94.0, Quaternion.Identity);
            var farPos = Vehicle.ToPosition(32532.0 + 120.0, 34567.1, 94.0, Quaternion.Identity);

            var playerA = CreateTestPlayer(monarchA, holtPos.Cell, holtPos.Pos.X, holtPos.Pos.Y, holtPos.Pos.Z, monarchId: monarchA);
            var playerB = CreateTestPlayer(monarchB, holtPos.Cell, holtPos.Pos.X, holtPos.Pos.Y, holtPos.Pos.Z, monarchId: monarchB);
            var remoteA = CreateTestPlayer(0x50000002u, farPos.Cell, farPos.Pos.X, farPos.Pos.Y, farPos.Pos.Z, monarchId: monarchA);

            var baseOrder = new LogisticsConvoyOrder
            {
                ConvoyId = 888u,
                Action = (byte)LogisticsConvoyAction.Dispatch,
                VehicleClass = (byte)VehicleClass.HeavyTractor,
                Flags = 0x01,
                OriginTownId = 1u,
                DestTownId = 5u,
                CommodityId = 9u, // pyreal_bar
            };

            // 1. Unclaimed town (OwnerMonarchId == 0) must be rejected
            Assert.IsNull(LogisticsEngine.HandleConvoyOrder(playerA, baseOrder, out var errUnclaimed));
            Assert.IsFalse(string.IsNullOrEmpty(errUnclaimed));

            // Claim town for Monarch A, seed diesel + pyreal_bar
            TownEconomyManager.SetTownOwner(1u, monarchA, "CONTROLLED");
            TownEconomyManager.SeedWarehouseStock(1u, "ulsd_diesel", 5);
            TownEconomyManager.SeedWarehouseStock(1u, "pyreal_bar", 20);

            // 2. Rival Monarch B at Holtburg must be rejected without draining warehouse
            Assert.IsNull(LogisticsEngine.HandleConvoyOrder(playerB, baseOrder, out var errRival));
            Assert.AreEqual(5, TownEconomyManager.GetWarehouseStockQty(1u, "ulsd_diesel"));
            Assert.AreEqual(20, TownEconomyManager.GetWarehouseStockQty(1u, "pyreal_bar"));

            // 3. Remote Monarch A (> 40m away) must be rejected without draining warehouse
            Assert.IsNull(LogisticsEngine.HandleConvoyOrder(remoteA, baseOrder, out var errRemote));
            Assert.AreEqual(5, TownEconomyManager.GetWarehouseStockQty(1u, "ulsd_diesel"));
            Assert.AreEqual(20, TownEconomyManager.GetWarehouseStockQty(1u, "pyreal_bar"));

            // 4. Missing commodity stock must reject cleanly AND refund/preserve fuel
            var missingSteelOrder = new LogisticsConvoyOrder
            {
                ConvoyId = 889u,
                Action = (byte)LogisticsConvoyAction.Dispatch,
                VehicleClass = (byte)VehicleClass.HeavyTractor,
                Flags = 0x01,
                OriginTownId = 1u,
                DestTownId = 5u,
                CommodityId = 10u, // steel_ingot (0 in stock)
            };
            Assert.IsNull(LogisticsEngine.HandleConvoyOrder(playerA, missingSteelOrder, out _));
            Assert.AreEqual(5, TownEconomyManager.GetWarehouseStockQty(1u, "ulsd_diesel"), "Rejected commodity dispatch must not leak fuel");

            // 5. Missing fuel must reject cleanly without consuming commodity
            TownEconomyManager.SeedWarehouseStock(1u, "ulsd_diesel", 0);
            Assert.IsNull(LogisticsEngine.HandleConvoyOrder(playerA, baseOrder, out _));
            Assert.AreEqual(20, TownEconomyManager.GetWarehouseStockQty(1u, "pyreal_bar"));

            // 6. Valid dispatch succeeds and cross-monarch ConvoyId hijack & Abort are rejected
            TownEconomyManager.SeedWarehouseStock(1u, "ulsd_diesel", 5);
            var okMsg = LogisticsEngine.HandleConvoyOrder(playerA, baseOrder, out var okErr);
            Assert.IsNotNull(okMsg, okErr);
            Assert.AreEqual(888UL, okMsg.ConvoyId);

            TownEconomyManager.SetTownOwner(5u, monarchB, "CONTROLLED");
            var shoushiDef = TownRegistry.GetById(5u);
            var shoushiPos = Vehicle.ToPosition(shoushiDef.WorldX, shoushiDef.WorldY, shoushiDef.WorldZ, Quaternion.Identity);
            var playerBShoushi = CreateTestPlayer(monarchB, shoushiPos.Cell, shoushiPos.Pos.X, shoushiPos.Pos.Y, shoushiPos.Pos.Z, monarchId: monarchB);
            TownEconomyManager.SeedWarehouseStock(5u, "ulsd_diesel", 5);
            TownEconomyManager.SeedWarehouseStock(5u, "iron_ore", 20);

            var hijackOrder = new LogisticsConvoyOrder
            {
                ConvoyId = 888u,
                Action = (byte)LogisticsConvoyAction.Dispatch,
                VehicleClass = (byte)VehicleClass.HeavyTractor,
                Flags = 0x01,
                OriginTownId = 5u,
                DestTownId = 1u,
                CommodityId = 1u,
            };
            Assert.IsNull(LogisticsEngine.HandleConvoyOrder(playerBShoushi, hijackOrder, out var hijackErr));
            Assert.IsTrue(hijackErr.Contains("exists", StringComparison.OrdinalIgnoreCase));
            Assert.AreEqual(monarchA, LogisticsEngine.GetConvoy(888u).OwnerMonarchId);
            Assert.AreEqual(5, TownEconomyManager.GetWarehouseStockQty(5u, "ulsd_diesel"), "Hijack attempt must not consume rival warehouse fuel");

            Assert.IsNull(LogisticsEngine.HandleConvoyOrder(playerB, new LogisticsConvoyOrder { ConvoyId = 888u, Action = (byte)LogisticsConvoyAction.Abort }, out _));
            Assert.AreEqual(LogisticsConvoyStatus.EnRoute, LogisticsEngine.GetConvoy(888u).Status);

            // 7. Internal same-owner explicitConvoyId replacement must despawn old ActiveVehicle cleanly
            var obsPos = Vehicle.ToPosition(LogisticsEngine.GetConvoy(888u).WorldX, LogisticsEngine.GetConvoy(888u).WorldY, 0.0, Quaternion.Identity);
            var obs = CreateTestPlayer(0x50000098u, obsPos.Cell, obsPos.Pos.X, obsPos.Pos.Y, obsPos.Pos.Z, monarchId: monarchA);
            LogisticsEngine.RegisterObserverForTesting(obs);
            LogisticsEngine.TickForTesting(0.25);
            uint oldGuid = LogisticsEngine.GetConvoy(888u).VehicleGuid;
            Assert.AreNotEqual(0u, oldGuid);

            var replaced = LogisticsEngine.DispatchConvoy(monarchA, 1u, 5u, (byte)VehicleClass.HeavyTractor, out var repErr, explicitConvoyId: 888u);
            Assert.IsNotNull(replaced, repErr);
            Assert.IsNull(VehicleManager.Get(oldGuid), "Replacing an explicitConvoyId must despawn prior ActiveVehicle");
        }

        [TestMethod]
        public void F15_VehicleClass_RouteConsistency_AndReloadPersistence()
        {
            var nav = LogisticsNavGraph.LoadDefault();

            // HeavyTractor cannot cross Outer Ocean sea lanes
            Assert.IsFalse(nav.TryFindRoute(1u, 61u, (byte)VehicleClass.HeavyTractor, true, out _));
            Assert.IsNull(LogisticsEngine.DispatchConvoy(0x50000001u, 1u, 61u, (byte)VehicleClass.HeavyTractor, out var truckSeaErr));
            Assert.IsFalse(string.IsNullOrEmpty(truckSeaErr));

            // ContainerShipFeeder rejects inland routes sharing the same nearest port (Holtburg 1 -> Cragstone 6 both map to Port 3),
            // and valid coastal routes use strictly sea waypoints (never road/spur edges)
            Assert.IsFalse(nav.TryFindRoute(1u, 6u, (byte)VehicleClass.ContainerShipFeeder, true, out _));
            Assert.IsNull(LogisticsEngine.DispatchConvoy(0x50000001u, 1u, 6u, (byte)VehicleClass.ContainerShipFeeder, out var shipLandErr));
            Assert.IsFalse(string.IsNullOrEmpty(shipLandErr));

            Assert.IsTrue(nav.TryFindRoute(2u, 99u, (byte)VehicleClass.ContainerShipFeeder, true, out var shipRoute));
            Assert.AreEqual(7u, shipRoute.OriginPortId);
            Assert.AreEqual(2u, shipRoute.DestPortId);
            Assert.IsTrue(shipRoute.UsesSea);
            Assert.IsFalse(shipRoute.Waypoints.Any(w =>
                string.Equals(w.Mode, "road", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(w.Mode, "spur", StringComparison.OrdinalIgnoreCase)));

            // HeavyTractor overland route (1 -> 5) reloads cleanly if Route is null
            var truck = LogisticsEngine.DispatchConvoy(0x50000001u, 1u, 5u, (byte)VehicleClass.HeavyTractor, out var truckErr, explicitConvoyId: 910u);
            Assert.IsNotNull(truck, truckErr);
            truck.Route = null;
            double truckStep = LogisticsEngine.StepMacroConvoyForTesting(910u, 1.0);
            Assert.IsTrue(truckStep > 0.0);
            Assert.IsNotNull(truck.Route);

            // ContainerShipFeeder sea convoy reloads cleanly if Route is null
            var ship = LogisticsEngine.DispatchSeaConvoy(0x50000001u, 1u, 2u, out var shipErr, explicitConvoyId: 911u);
            Assert.IsNotNull(ship, shipErr);
            Assert.AreEqual(0xEAF90001u, ship.OriginLandblockId, "Sea convoy OriginLandblockId must be normalized to 32-bit packed format");
            ship.Route = null;
            double shipStep = LogisticsEngine.StepMacroConvoyForTesting(911u, 1.0);
            Assert.IsTrue(shipStep > 0.0);
            Assert.IsNotNull(ship.Route);
            Assert.IsTrue(ship.Route.UsesSea);
        }

        [TestMethod]
        public void F15_RadarIff_AutonomousConvoy_OwnAlliedNeutral_MacroAndMicro()
        {
            uint ownMonarch = 0x50000001u;
            uint allyMonarch = 0x50000002u;
            uint neutralMonarch = 0x50000003u;
            uint hostileMonarch = 0x60000001u;

            var convoy = LogisticsEngine.DispatchConvoy(ownMonarch, 1u, 5u, (byte)VehicleClass.HeavyTractor, out var err, commodityId: "steel_ingot", commodityQty: 10);
            Assert.IsNotNull(convoy, err);
            LogisticsEngine.TickForTesting(1.0);

            var sensorPos = Vehicle.ToPosition(convoy.WorldX + 40.0, convoy.WorldY, convoy.WorldZ, Quaternion.Identity);

            // Test own, allied (Friendly policy), and neutral (Neutral policy) GroundRadar + RadarStation
            var allyPlayer = CreateTestPlayer(allyMonarch, sensorPos.Cell, sensorPos.Pos.X, sensorPos.Pos.Y, sensorPos.Pos.Z, monarchId: allyMonarch);
            var allyPolicy = RadarIff.GetOrCreateMonarchPolicy(allyMonarch);
            allyPolicy.SetStanding(ownMonarch, IffStanding.Friendly);

            var neutralPlayer = CreateTestPlayer(neutralMonarch, sensorPos.Cell, sensorPos.Pos.X, sensorPos.Pos.Y, sensorPos.Pos.Z, monarchId: neutralMonarch);
            var neutralPolicy = RadarIff.GetOrCreateMonarchPolicy(neutralMonarch);
            neutralPolicy.SetStanding(ownMonarch, IffStanding.Neutral);

            DeployableManager.SpawnDeployable(4000010, sensorPos, allyPlayer);
            DeployableManager.SpawnDeployable(4000086, sensorPos, allyPlayer);
            var ownRadar = DeployableManager.SpawnDeployable(4000015, sensorPos, CreateTestPlayer(ownMonarch, sensorPos.Cell, sensorPos.Pos.X, sensorPos.Pos.Y, sensorPos.Pos.Z, monarchId: ownMonarch)) as GroundRadarDeployable;
            var allyRadar = DeployableManager.SpawnDeployable(4000015, sensorPos, allyPlayer) as GroundRadarDeployable;
            var neutralRadar = DeployableManager.SpawnDeployable(4000015, sensorPos, neutralPlayer) as GroundRadarDeployable;
            DeployableManager.Tick(1.0);
            Assert.IsTrue(ownRadar.IsPowered && allyRadar.IsPowered && neutralRadar.IsPowered);

            // Trigger Micro-LOD materialization too
            var obs = CreateTestPlayer(0x50000099u, sensorPos.Cell, sensorPos.Pos.X, sensorPos.Pos.Y, sensorPos.Pos.Z, monarchId: ownMonarch);
            LogisticsEngine.RegisterObserverForTesting(obs);
            LogisticsEngine.TickForTesting(1.0);

            Assert.IsFalse(convoy.RadarDetected, "Own, Friendly, and Neutral radars must NOT flag convoy as Hostile in Macro-LOD");
            Assert.AreEqual(LogisticsLodState.Micro, convoy.LodState);
            var microVeh = VehicleManager.Get(convoy.VehicleGuid);
            Assert.IsNotNull(microVeh);
            Assert.AreEqual(ownMonarch, microVeh.OwnerMonarchId);

            Assert.AreEqual(IffStanding.Friendly, ownRadar.ResolveVehicleStanding(microVeh));
            Assert.AreEqual(IffStanding.Friendly, allyRadar.ResolveVehicleStanding(microVeh));
            Assert.AreEqual(IffStanding.Neutral, neutralRadar.ResolveVehicleStanding(microVeh));

            var stationOwn = new RadarStation(RadarStation.BuildWeenie(microVeh, obs), new ObjectGuid(AllocGuid()), microVeh, obs);
            Assert.AreEqual(IffStanding.Friendly, RadarIff.ResolveStanding(microVeh, stationOwn));

            // Completely unowned derelict vehicle (Pilot == 0, OwnerMonarchId == 0) still defaults to Hostile
            var derelict = VehicleManager.SpawnAutonomous(VehicleProfile.Semi379(), convoy.WorldX + 10.0, convoy.WorldY, convoy.WorldZ, 0.0, out _, ownerMonarchId: 0u);
            Assert.AreEqual(IffStanding.Hostile, RadarIff.ResolveStanding(derelict, stationOwn));

            // Hostile radar still detects
            var hostilePlayer = CreateTestPlayer(hostileMonarch, sensorPos.Cell, sensorPos.Pos.X, sensorPos.Pos.Y, sensorPos.Pos.Z, monarchId: hostileMonarch);
            var hostileRadar = DeployableManager.SpawnDeployable(4000015, sensorPos, hostilePlayer) as GroundRadarDeployable;
            DeployableManager.Tick(1.0);
            Assert.AreEqual(IffStanding.Hostile, hostileRadar.ResolveVehicleStanding(microVeh));
            LogisticsEngine.TickForTesting(1.0);
            Assert.IsTrue(convoy.RadarDetected);
            Assert.AreEqual(hostileMonarch, convoy.DetectingMonarchId);
        }

        [TestMethod]
        public void F15_ConcurrentTickAndInterdict_NoZombieMicroLodVehicle()
        {
            uint ownMonarch = 0x50000001u;
            uint enemyMonarch = 0x60000001u;

            for (int trial = 0; trial < 100; trial++)
            {
                LogisticsEngine.ResetForTesting();
                var convoy = LogisticsEngine.DispatchConvoy(ownMonarch, 1u, 5u, (byte)VehicleClass.HeavyTractor, out var err, commodityId: "supply_crate", commodityQty: 5);
                Assert.IsNotNull(convoy, err);

                var nearPos = Vehicle.ToPosition(convoy.WorldX + 10.0, convoy.WorldY, convoy.WorldZ, Quaternion.Identity);
                var obs = CreateTestPlayer(0x50000099u, nearPos.Cell, nearPos.Pos.X, nearPos.Pos.Y, nearPos.Pos.Z, monarchId: ownMonarch);
                var interdictor = CreateTestPlayer(enemyMonarch, nearPos.Cell, nearPos.Pos.X, nearPos.Pos.Y, nearPos.Pos.Z, monarchId: enemyMonarch);
                LogisticsEngine.RegisterObserverForTesting(obs);

                using var startGate = new ManualResetEventSlim(false);
                var tTick = System.Threading.Tasks.Task.Run(() =>
                {
                    startGate.Wait();
                    for (int i = 0; i < 5; i++)
                        LogisticsEngine.TickForTesting(0.25);
                });
                var tInterdict = System.Threading.Tasks.Task.Run(() =>
                {
                    startGate.Wait();
                    LogisticsEngine.TryInterdictConvoy(convoy.ConvoyId, interdictor, false, out _);
                });
                startGate.Set();
                System.Threading.Tasks.Task.WaitAll(tTick, tInterdict);

                Assert.AreEqual(LogisticsConvoyStatus.Interdicted, convoy.Status);
                Assert.AreEqual(LogisticsLodState.Macro, convoy.LodState, $"Trial {trial}: Interdicted convoy must never remain in Micro LOD");
                Assert.AreEqual(0u, convoy.VehicleGuid, $"Trial {trial}: Interdicted convoy must never retain VehicleGuid");
                Assert.IsNull(convoy.ActiveVehicle, $"Trial {trial}: Interdicted convoy must never retain ActiveVehicle");
            }
        }

        [TestMethod]
        public void F15_ReeferRackBay_4000055_DeterministicSameTickPowerSync()
        {
            for (int order = 0; order < 2; order++)
            {
                DeployableManager.Clear();
                DeployableManager.EnterWorldOverrideForTesting = _ => true;
                var portPos = Vehicle.ToPosition(44960.0, 47860.0, 2.0, Quaternion.Identity);
                var reeferPos = Vehicle.ToPosition(44960.0 + 80.0, 47860.0, 2.0, Quaternion.Identity);

                var pod = DeployableManager.SpawnDeployable(4000010, portPos) as FluxPodDeployable;
                var genset = DeployableManager.SpawnDeployable(4000086, portPos) as IndustrialGensetDeployable;

                MarineTerminalDeployable rack;
                IsoContainerDeployable reefer;
                if (order == 0)
                {
                    rack = DeployableManager.SpawnDeployable(4_000_055u, portPos) as MarineTerminalDeployable;
                    reefer = DeployableManager.SpawnDeployable(4_000_060u, reeferPos) as IsoContainerDeployable;
                }
                else
                {
                    reefer = DeployableManager.SpawnDeployable(4_000_060u, reeferPos) as IsoContainerDeployable;
                    rack = DeployableManager.SpawnDeployable(4_000_055u, portPos) as MarineTerminalDeployable;
                }

                // Force reverse GUID registration order on pass 1 to test ConcurrentDictionary order independence
                if (order == 1)
                {
                    DeployableManager.Unregister(rack.Guid.Full);
                    DeployableManager.Unregister(reefer.Guid.Full);
                    DeployableManager.Register(reefer);
                    DeployableManager.Register(rack);
                }

                var gland = CreatePerishableBioGland();
                Assert.IsTrue(reefer.TryStorePerishableItem(gland, out _));
                Assert.IsTrue(rack.DockReefer(reefer));

                // Same-tick power restore freeze
                DeployableManager.Tick(1800.0);
                Assert.IsTrue(rack.IsPowered);
                Assert.IsTrue(reefer.ExternalReeferPowerConnected);
                double freshAfterPowerOn = PerishableDecay.GetFreshnessPercent(gland);
                Assert.AreEqual(100.0, freshAfterPowerOn, 0.001, $"Pass {order}: Reefer must freeze on the exact tick shore power activates");

                // Same-tick power loss via pod.Destroy() -> must thaw immediately on this very tick!
                pod.Destroy(false, true);
                DeployableManager.Tick(1800.0);
                Assert.IsFalse(reefer.ExternalReeferPowerConnected);
                double freshAfterPodDestroy = PerishableDecay.GetFreshnessPercent(gland);
                Assert.IsTrue(freshAfterPodDestroy < 95.0, $"Pass {order}: Reefer must thaw on the exact tick FluxPod is destroyed (got {freshAfterPodDestroy:0.00}%)");
            }
        }

        [TestMethod]
        public void F15_MarineModel_Stability_CargoWcid0_OriginLbPacking_AndOceanCorridorNoCoastalAddObject()
        {
            // 1. ContainerShipFeeder CargoWcid == 0
            var shipProfile = VehicleProfile.ContainerShipFeeder();
            Assert.AreEqual(0u, shipProfile.CargoWcid);

            // 2. MarineModel pre-existing NaN state & extreme-dt stability
            var s = new MarineState
            {
                X = 44960.0,
                Y = 48500.0,
                Throttle = double.NaN,
                TargetRudderRad = double.NaN,
            };
            var nanInput = new MarineInput { Throttle = double.NaN, TargetRudderRad = double.NaN };
            MarineModel.Step(ref s, in nanInput, new MarineParams(), (_, _) => 20, MarineModel.Dt, swellEnabled: true);
            Assert.IsTrue(double.IsFinite(s.X) && double.IsFinite(s.Y) && double.IsFinite(s.Throttle) && double.IsFinite(s.Speed));

            for (int i = 0; i < 20; i++)
                MarineModel.Step(ref s, new MarineInput { Throttle = 1.0 }, new MarineParams(), (_, _) => 20, 5.0, swellEnabled: true);
            Assert.IsTrue(double.IsFinite(s.Z) && Math.Abs(s.Z) <= 5.0);
            Assert.IsTrue(double.IsFinite(s.HeaveVel) && Math.Abs(s.HeaveVel) <= 10.0);

            // 3. 32-bit vs 16-bit OriginLandblockId disambiguation
            double dist16 = SiegeManager.ComputeDistanceFromOriginToTownM(0x8001u, 1u, isPacked32Bit: false);
            double expectedDereth8001 = Math.Sqrt(Math.Pow(0x80 * 192.0 + 96.0 - 32532.0, 2) + Math.Pow(1 * 192.0 + 96.0 - 34567.1, 2));
            Assert.AreEqual(expectedDereth8001, dist16, 0.1);

            // 4. Ocean Corridor SpawnAutonomous without EnterWorldOverrideForTesting does NOT call LandblockManager.AddObject
            DeployableManager.EnterWorldOverrideForTesting = null;
            var oceanShip = VehicleManager.SpawnAutonomous(shipProfile, 35000.0, 58000.0, 0.0, 0.0, out var oceanErr, 0x50000001u);
            Assert.IsNotNull(oceanShip, oceanErr);
            Assert.IsNull(oceanShip.CurrentLandblock, "Ocean Corridor ship must not attach to clamped coastal landblock lbY=254");
            Assert.AreEqual(oceanShip, VehicleManager.Get(oceanShip.Guid.Full));
        }

        [TestMethod]
        public void F15_0x0915_ContainerShipFeeder_PortProximity_HfoBunker_AndNoPortIdCollision()
        {
            var nav = LogisticsNavGraph.LoadDefault();
            uint monarchA = 0x50000001u;
            uint monarchB = 0x60000001u;

            // Claim Town 47 (Merwart Village, nearest town to Port 1 NE Marine Terminal) and Town 2 (Sanamar)
            TownEconomyManager.SetTownOwner(47u, monarchA, "CONTROLLED");
            TownEconomyManager.SeedWarehouseStock(47u, "hfo_bunker", 5);
            TownEconomyManager.SeedWarehouseStock(47u, "iron_ore", 25);

            TownEconomyManager.SetTownOwner(2u, monarchB, "CONTROLLED");
            TownEconomyManager.SeedWarehouseStock(2u, "hfo_bunker", 5);
            TownEconomyManager.SeedWarehouseStock(2u, "iron_ore", 25);

            // 1. PortId vs TownId collision guard: standing at Port 2 (Dericost Landing) must NEVER pass proximity for Town 2 (Sanamar)
            var port2 = nav.GetPort(2u);
            var port2Pos = Vehicle.ToPosition(port2.X, port2.Y, port2.Z, Quaternion.Identity);
            var playerAtPort2ForTown2 = CreateTestPlayer(monarchB, port2Pos.Cell, port2Pos.Pos.X, port2Pos.Pos.Y, port2Pos.Pos.Z, monarchId: monarchB);
            var collisionOrder = new LogisticsConvoyOrder
            {
                ConvoyId = 2001u,
                Action = (byte)LogisticsConvoyAction.Dispatch,
                VehicleClass = (byte)VehicleClass.ContainerShipFeeder,
                OriginTownId = 2u,
                DestTownId = 99u,
                CommodityId = 1u,
            };
            Assert.IsNull(LogisticsEngine.HandleConvoyOrder(playerAtPort2ForTown2, collisionOrder, out var colErr));
            Assert.IsTrue(colErr.Contains("Move within", StringComparison.OrdinalIgnoreCase), $"Expected proximity rejection, got: {colErr}");
            Assert.AreEqual(5, TownEconomyManager.GetWarehouseStockQty(2u, "hfo_bunker"));
            Assert.AreEqual(25, TownEconomyManager.GetWarehouseStockQty(2u, "iron_ore"));

            // 2. Standing on quay at NE Marine Terminal (Port 1) dispatching for Merwart Village (Town 47) -> Nesortania (Town 99) succeeds
            var port1 = nav.GetPort(1u);
            var port1Pos = Vehicle.ToPosition(port1.X, port1.Y, port1.Z, Quaternion.Identity);
            var playerAtPort1 = CreateTestPlayer(monarchA, port1Pos.Cell, port1Pos.Pos.X, port1Pos.Pos.Y, port1Pos.Pos.Z, monarchId: monarchA);
            var shipOrder = new LogisticsConvoyOrder
            {
                ConvoyId = 2002u,
                Action = (byte)LogisticsConvoyAction.Dispatch,
                VehicleClass = (byte)VehicleClass.ContainerShipFeeder,
                OriginTownId = 47u,
                DestTownId = 99u,
                ContainerKind = 4000060u,
                CommodityId = 1u,
            };
            var shipMsg = LogisticsEngine.HandleConvoyOrder(playerAtPort1, shipOrder, out var shipErr);
            Assert.IsNotNull(shipMsg, shipErr);
            Assert.AreEqual((byte)VehicleClass.ContainerShipFeeder, shipMsg.VehicleClass);
            Assert.AreEqual(0xEAF90001u, shipMsg.OriginLandblock);
            Assert.AreEqual(25_000.0f, shipMsg.FuelLiters, 0.1f);
            Assert.AreEqual(0, TownEconomyManager.GetWarehouseStockQty(47u, "hfo_bunker"));
            Assert.AreEqual(15, TownEconomyManager.GetWarehouseStockQty(47u, "iron_ore"));

            var convoy = LogisticsEngine.GetConvoy(2002u);
            Assert.IsNotNull(convoy);
            Assert.AreEqual(1u, convoy.OriginPortId);
            Assert.AreEqual(2u, convoy.DestPortId);

            // 3. Standing at Port Sanamar (Port 7) dispatching for Sanamar (Town 2) -> Nesortania (Town 99) also succeeds
            var port7 = nav.GetPort(7u);
            var port7Pos = Vehicle.ToPosition(port7.X, port7.Y, port7.Z, Quaternion.Identity);
            var playerAtPort7 = CreateTestPlayer(monarchB, port7Pos.Cell, port7Pos.Pos.X, port7Pos.Pos.Y, port7Pos.Pos.Z, monarchId: monarchB);
            var sanamarOrder = new LogisticsConvoyOrder
            {
                ConvoyId = 2003u,
                Action = (byte)LogisticsConvoyAction.Dispatch,
                VehicleClass = (byte)VehicleClass.ContainerShipFeeder,
                OriginTownId = 2u,
                DestTownId = 99u,
                CommodityId = 1u,
            };
            var sanamarMsg = LogisticsEngine.HandleConvoyOrder(playerAtPort7, sanamarOrder, out var sanamarErr);
            Assert.IsNotNull(sanamarMsg, sanamarErr);
            Assert.AreEqual(7u, LogisticsEngine.GetConvoy(2003u).OriginPortId);
            Assert.AreEqual(2u, LogisticsEngine.GetConvoy(2003u).DestPortId);
        }

        [TestMethod]
        public void F15_Multimodal_VehicleClass0_DynamicModeSwitch_NeverSpawnsSemiOnWater()
        {
            uint monarchId = 0x50000001u;
            TownEconomyManager.SetTownOwner(1u, monarchId, "CONTROLLED");
            TownEconomyManager.SeedWarehouseStock(1u, "hfo_bunker", 5);
            TownEconomyManager.SeedWarehouseStock(1u, "steel_ingot", 20);

            var holtPos = Vehicle.ToPosition(32532.0, 34567.1, 94.0, Quaternion.Identity);
            var player = CreateTestPlayer(monarchId, holtPos.Cell, holtPos.Pos.X, holtPos.Pos.Y, holtPos.Pos.Z, monarchId: monarchId);

            var reeferPos = Vehicle.ToPosition(32532.0, 34567.1, 94.0, Quaternion.Identity);
            var reefer = DeployableManager.SpawnDeployable(4000060u, reeferPos) as IsoContainerDeployable;
            Assert.IsNotNull(reefer);

            // Dispatch VehicleClass = 0 multimodal Holtburg (1) -> Vasmora (61) via 0x0915
            var order = new LogisticsConvoyOrder
            {
                ConvoyId = 2100u,
                Action = (byte)LogisticsConvoyAction.Dispatch,
                VehicleClass = 0,
                Flags = 0x01,
                OriginTownId = 1u,
                DestTownId = 61u,
                CommodityId = 10u,
            };
            var msg = LogisticsEngine.HandleConvoyOrder(player, order, out var err);
            Assert.IsNotNull(msg, err);

            var convoy = LogisticsEngine.GetConvoy(2100u);
            Assert.IsNotNull(convoy);
            Assert.AreEqual((byte)0, convoy.VehicleClass);
            Assert.IsTrue(convoy.Route.UsesSea);
            convoy.AttachedContainer = reefer;

            // 1. On land leg (t = 1 s): materializes Semi379 (4000001, Locomotion = Ground)
            var obsPos = Vehicle.ToPosition(convoy.WorldX, convoy.WorldY, convoy.WorldZ, Quaternion.Identity);
            var observer = CreateTestPlayer(0x50000099u, obsPos.Cell, obsPos.Pos.X, obsPos.Pos.Y, obsPos.Pos.Z, monarchId: monarchId);
            LogisticsEngine.RegisterObserverForTesting(observer);

            LogisticsEngine.TickForTesting(1.0);
            Assert.AreEqual(LogisticsLodState.Micro, convoy.LodState);
            var landVeh = VehicleManager.Get(convoy.VehicleGuid);
            Assert.IsNotNull(landVeh);
            Assert.AreEqual(Vehicle.VehicleWeenieClassId, landVeh.WeenieClassId);
            Assert.AreEqual(VehicleLocomotion.Ground, landVeh.Profile.Locomotion);
            Assert.IsFalse(reefer.ExternalReeferPowerConnected);
            uint landVehGuid = landVeh.Guid.Full;

            // 2. Advance onto sea leg inside Ocean Corridor [48960, 68928)
            // Land leg is ~25,054 m @ 22 m/s (~1139 s), then sea leg starts at s = 25054 m @ 6.2 m/s;
            // After 1800 s total, convoy is inside Ocean Corridor on the sea leg.
            LogisticsEngine.StepMacroConvoyForTesting(2100u, 1800.0);
            Assert.IsTrue(convoy.WorldY >= LandblockManager.OceanCorridorYMin && convoy.WorldY < LandblockManager.OceanCorridorYMax,
                $"Expected convoy inside Ocean Corridor, got Y={convoy.WorldY:0.0}");
            Assert.IsTrue(LogisticsNavGraph.IsSeaSegmentAtDistance(convoy.Route, convoy.SplineSM));

            // Move observer into Ocean Corridor via Hellcat near the convoy -> MUST swap/materialize ContainerShipFeeder (4000050, Marine) and NEVER Semi379
            var scout = VehicleManager.SpawnAutonomous(VehicleProfile.HellcatDemo(), convoy.WorldX + 100.0, convoy.WorldY, 120.0, 0.0, out var scoutErr);
            Assert.IsNotNull(scout, scoutErr);
            VehicleManager.SetSeatedForTesting(observer, scout, 0);

            LogisticsEngine.TickForTesting(1.0);
            Assert.IsNull(VehicleManager.Get(landVehGuid), "Old Semi379 must be despawned before/on sea transition");
            Assert.AreEqual(LogisticsLodState.Micro, convoy.LodState);
            var seaVeh = VehicleManager.Get(convoy.VehicleGuid);
            Assert.IsNotNull(seaVeh);
            Assert.AreEqual(Vehicle.ContainerShipFeederWeenieClassId, seaVeh.WeenieClassId, "Multimodal sea leg MUST materialize ContainerShipFeeder (4000050)");
            Assert.AreEqual(VehicleLocomotion.Marine, seaVeh.Profile.Locomotion);
            Assert.IsTrue(reefer.ExternalReeferPowerConnected, "Multimodal sea leg must power Bay 06 Reefer");

            // 3. Advance onto Dericost land leg (sea leg ends around s = 51133 m -> ~4206 s on sea, so +4000 s reaches Dericost land)
            LogisticsEngine.StepMacroConvoyForTesting(2100u, 4500.0);
            Assert.IsFalse(LogisticsNavGraph.IsSeaSegmentAtDistance(convoy.Route, convoy.SplineSM));
            Assert.IsTrue(convoy.WorldY >= LandblockManager.OceanCorridorYMax);

            VehicleManager.ClearSeatedForTesting(observer);
            observer.Location = Vehicle.ToPosition(convoy.WorldX + 50.0, convoy.WorldY, convoy.WorldZ, Quaternion.Identity);
            LogisticsEngine.TickForTesting(1.0);
            Assert.AreEqual(LogisticsLodState.Micro, convoy.LodState);
            var dericostLandVeh = VehicleManager.Get(convoy.VehicleGuid);
            Assert.IsNotNull(dericostLandVeh);
            Assert.AreEqual(Vehicle.VehicleWeenieClassId, dericostLandVeh.WeenieClassId, "Dericost land leg must switch back to Semi379");
            Assert.AreEqual(VehicleLocomotion.Ground, dericostLandVeh.Profile.Locomotion);
            Assert.IsFalse(reefer.ExternalReeferPowerConnected);
        }

        [TestMethod]
        public void F15_All110SeaPortPairs_ReloadFidelity_WithToDbRowAndFromDbRow()
        {
            var nav = LogisticsNavGraph.LoadDefault();
            int checkedPairs = 0;

            for (uint p1 = 1; p1 <= 11; p1++)
            {
                for (uint p2 = 1; p2 <= 11; p2++)
                {
                    if (p1 == p2) continue;

                    LogisticsEngine.ResetForTesting();
                    var convoy = LogisticsEngine.DispatchSeaConvoy(0x50000001u, p1, p2, out var err, explicitConvoyId: p1 * 100u + p2);
                    Assert.IsNotNull(convoy, $"DispatchSeaConvoy({p1}->{p2}) failed: {err}");
                    double origLen = convoy.Route.TotalLengthM;
                    Assert.AreEqual(p1, convoy.OriginPortId);
                    Assert.AreEqual(p2, convoy.DestPortId);

                    // Reload via ToDbRow -> FromDbRow
                    var dbRow = convoy.ToDbRow();
                    var reloaded = LogisticsConvoyState.FromDbRow(dbRow, nav);
                    Assert.IsNotNull(reloaded);
                    Assert.IsNotNull(reloaded.Route);
                    Assert.AreEqual(p1, reloaded.OriginPortId);
                    Assert.AreEqual(p2, reloaded.DestPortId);
                    Assert.AreEqual(origLen, reloaded.Route.TotalLengthM, 0.01, $"Port pair {p1}->{p2} FromDbRow TotalLengthM mismatch");

                    // Reload via Route = null + StepMacroConvoyForTesting
                    convoy.Route = null;
                    double stepped = LogisticsEngine.StepMacroConvoyForTesting((uint)convoy.ConvoyId, 1.0);
                    Assert.IsTrue(stepped > 0.0);
                    Assert.IsNotNull(convoy.Route);
                    Assert.AreEqual(origLen, convoy.Route.TotalLengthM, 0.01, $"Port pair {p1}->{p2} StepMacro Route=null TotalLengthM mismatch");

                    checkedPairs++;
                }
            }

            Assert.AreEqual(110, checkedPairs);
        }

        [TestMethod]
        public void F15_OceanCorridor_SeatedInterdictor_AndPolicyByMonarchName()
        {
            uint ownMonarch = 0x50000001u;
            uint allyMonarch = 0x50000002u;
            uint enemyMonarch = 0x60000001u;

            // 1. PolicyByMonarchName parity in Macro-LOD and Micro-LOD
            var allyPlayer = CreateTestPlayer(allyMonarch, 0xA9B40001u, 100.0, 100.0, 10.0, monarchId: allyMonarch);
            var allyPolicy = RadarIff.GetOrCreateMonarchPolicy(allyMonarch);
            allyPolicy.SetStanding("MonarchAlpha", IffStanding.Friendly);

            var convoy = LogisticsEngine.DispatchConvoy(
                ownMonarch,
                1u,
                5u,
                (byte)VehicleClass.HeavyTractor,
                out var err,
                commodityId: "steel_ingot",
                commodityQty: 10,
                ownerMonarchName: "MonarchAlpha");
            Assert.IsNotNull(convoy, err);
            LogisticsEngine.TickForTesting(1.0);

            var radarPos = Vehicle.ToPosition(convoy.WorldX + 40.0, convoy.WorldY, convoy.WorldZ, Quaternion.Identity);
            DeployableManager.SpawnDeployable(4000010, radarPos, allyPlayer);
            DeployableManager.SpawnDeployable(4000086, radarPos, allyPlayer);
            var allyRadar = DeployableManager.SpawnDeployable(4000015, radarPos, allyPlayer) as GroundRadarDeployable;
            DeployableManager.Tick(1.0);
            Assert.IsTrue(allyRadar.IsPowered);

            var ownObs = CreateTestPlayer(ownMonarch, radarPos.Cell, radarPos.Pos.X, radarPos.Pos.Y, radarPos.Pos.Z, monarchId: ownMonarch);
            LogisticsEngine.RegisterObserverForTesting(ownObs);
            LogisticsEngine.TickForTesting(1.0);

            Assert.IsFalse(convoy.RadarDetected, "PolicyByMonarchName Friendly must not flag Macro-LOD convoy as Hostile");
            var microVeh = VehicleManager.Get(convoy.VehicleGuid);
            Assert.IsNotNull(microVeh);
            Assert.AreEqual("MonarchAlpha", microVeh.OwnerMonarchName);
            Assert.AreEqual(IffStanding.Friendly, allyRadar.ResolveVehicleStanding(microVeh));

            var allyStation = new RadarStation(RadarStation.BuildWeenie(microVeh, allyPlayer), new ObjectGuid(AllocGuid()), microVeh, allyPlayer);
            Assert.AreEqual(IffStanding.Friendly, RadarIff.ResolveStanding(microVeh, allyStation));

            // 2. Seated player inside Ocean Corridor [48960, 68928) successfully interdicts Ocean Corridor ship via 0x0915 Interdict
            var shipConvoy = LogisticsEngine.DispatchSeaConvoy(ownMonarch, 1u, 2u, out var sErr, explicitConvoyId: 2200u);
            Assert.IsNotNull(shipConvoy, sErr);
            LogisticsEngine.StepMacroConvoyForTesting(2200u, 2800.0);
            Assert.IsTrue(shipConvoy.WorldY >= LandblockManager.OceanCorridorYMin && shipConvoy.WorldY < LandblockManager.OceanCorridorYMax);

            // Clamped player.Location is at lbY=254 (~48960), while seated plane is within 50 m of ship at WorldY (~59000)
            var enemyPilot = CreateTestPlayer(enemyMonarch, 0x00FE0001u, 50.0, 50.0, 50.0, monarchId: enemyMonarch);
            var interceptor = VehicleManager.SpawnAutonomous(VehicleProfile.HellcatDemo(), shipConvoy.WorldX + 50.0, shipConvoy.WorldY, 50.0, 0.0, out var pErr, ownerMonarchId: enemyMonarch);
            Assert.IsNotNull(interceptor, pErr);
            VehicleManager.SetSeatedForTesting(enemyPilot, interceptor, 0);

            var interdictMsg = LogisticsEngine.HandleConvoyOrder(
                enemyPilot,
                new LogisticsConvoyOrder { ConvoyId = 2200u, Action = (byte)LogisticsConvoyAction.Interdict },
                out var intErr);
            Assert.IsNotNull(interdictMsg, $"Seated Ocean Corridor interdiction should succeed, got error: {intErr}");
            Assert.AreEqual((byte)LogisticsConvoyStatus.Interdicted, interdictMsg.Status);
            VehicleManager.ClearSeatedForTesting(enemyPilot);
        }

        [TestMethod]
        public void F15_SelfRoute_AndInvalidVehicleClass_RejectedWithoutWarehouseDrain()
        {
            var nav = LogisticsNavGraph.LoadDefault();
            uint monarchId = 0x50000001u;
            TownEconomyManager.SetTownOwner(1u, monarchId, "CONTROLLED");
            TownEconomyManager.SeedWarehouseStock(1u, "ulsd_diesel", 5);
            TownEconomyManager.SeedWarehouseStock(1u, "hfo_bunker", 5);
            TownEconomyManager.SeedWarehouseStock(1u, "iron_ore", 20);

            var holtPos = Vehicle.ToPosition(32532.0, 34567.1, 94.0, Quaternion.Identity);
            var player = CreateTestPlayer(monarchId, holtPos.Cell, holtPos.Pos.X, holtPos.Pos.Y, holtPos.Pos.Z, monarchId: monarchId);

            // 1. Self-route (OriginTownId == DestTownId) rejected across NavGraph, DispatchConvoy, DispatchSeaConvoy, and 0x0915
            Assert.IsFalse(nav.TryFindRoute(1u, 1u, (byte)VehicleClass.HeavyTractor, true, out _));
            Assert.IsFalse(nav.TryFindRoute(1u, 1u, 0, true, out _));
            Assert.IsFalse(nav.TryFindSeaRoute(1u, 1u, out _));
            Assert.IsNull(LogisticsEngine.DispatchConvoy(monarchId, 1u, 1u, (byte)VehicleClass.HeavyTractor, out _));
            Assert.IsNull(LogisticsEngine.DispatchSeaConvoy(monarchId, 1u, 1u, out _));

            var selfOrder = new LogisticsConvoyOrder
            {
                ConvoyId = 2301u,
                Action = (byte)LogisticsConvoyAction.Dispatch,
                VehicleClass = (byte)VehicleClass.HeavyTractor,
                OriginTownId = 1u,
                DestTownId = 1u,
                CommodityId = 1u,
            };
            Assert.IsNull(LogisticsEngine.HandleConvoyOrder(player, selfOrder, out _));

            // 2. Invalid VehicleClass (1 = Air, 255) rejected without draining warehouse
            Assert.IsFalse(LogisticsNavGraph.IsSupportedVehicleClass(1));
            Assert.IsFalse(LogisticsNavGraph.IsSupportedVehicleClass(255));
            Assert.IsFalse(nav.TryFindRoute(1u, 61u, 1, true, out _));
            Assert.IsFalse(nav.TryFindRoute(1u, 5u, 255, true, out _));
            Assert.IsNull(LogisticsEngine.DispatchConvoy(monarchId, 1u, 61u, 1, out _));
            Assert.IsNull(LogisticsEngine.DispatchConvoy(monarchId, 1u, 5u, 255, out _));

            foreach (byte badClass in new byte[] { 1, 255 })
            {
                var badOrder = new LogisticsConvoyOrder
                {
                    ConvoyId = (uint)(2310 + badClass),
                    Action = (byte)LogisticsConvoyAction.Dispatch,
                    VehicleClass = badClass,
                    OriginTownId = 1u,
                    DestTownId = 61u,
                    CommodityId = 1u,
                };
                Assert.IsNull(LogisticsEngine.HandleConvoyOrder(player, badOrder, out _));
            }

            Assert.AreEqual(5, TownEconomyManager.GetWarehouseStockQty(1u, "ulsd_diesel"));
            Assert.AreEqual(5, TownEconomyManager.GetWarehouseStockQty(1u, "hfo_bunker"));
            Assert.AreEqual(20, TownEconomyManager.GetWarehouseStockQty(1u, "iron_ore"));
        }

        [TestMethod]
        public void F15_StepConvoyMacro_SubNanometerModeBoundary_TransitionsSpeedAndFuel()
        {
            var nav = LogisticsNavGraph.LoadDefault();
            Assert.IsTrue(nav.TryFindRoute(1u, 61u, 0, true, out var route));
            Assert.IsTrue(route.UsesSea);

            double seaStartS = route.Waypoints.First(w => string.Equals(w.Mode, "sea", StringComparison.OrdinalIgnoreCase)).CumulativeDistanceM;
            // Waypoint immediately preceding the first "sea" waypoint holds the exact boundary distance
            int firstSeaIdx = -1;
            int lastSeaIdx = -1;
            for (int i = 0; i < route.Waypoints.Count; i++)
            {
                if (string.Equals(route.Waypoints[i].Mode, "sea", StringComparison.OrdinalIgnoreCase))
                {
                    if (firstSeaIdx < 0) firstSeaIdx = i;
                    lastSeaIdx = i;
                }
            }
            Assert.IsTrue(firstSeaIdx > 0 && lastSeaIdx > firstSeaIdx && lastSeaIdx < route.Waypoints.Count - 1);
            seaStartS = route.Waypoints[firstSeaIdx - 1].CumulativeDistanceM;
            double seaEndS = route.Waypoints[lastSeaIdx].CumulativeDistanceM;

            // 1. Place convoy at seaStartS - 5e-10 with dt = 1.0 -> must transition onto sea leg (<= 6.25 m, not 22.0 m)
            var c1 = LogisticsEngine.DispatchConvoy(0x50000001u, 1u, 61u, 0, out var e1, initialFuelLiters: 5000.0, explicitConvoyId: 2401u);
            Assert.IsNotNull(c1, e1);
            c1.SplineSM = seaStartS - 5e-10;
            double start1 = c1.SplineSM;
            double fuelBefore1 = c1.FuelLiters;
            LogisticsEngine.StepMacroConvoyForTesting(2401u, 1.0);
            double adv1 = c1.SplineSM - start1;
            double burn1 = fuelBefore1 - c1.FuelLiters;
            Assert.IsTrue(adv1 >= 6.19 && adv1 <= 6.25, $"Expected sea-speed step (~6.2 m) at seaStartS-5e-10, got {adv1:0.000000} m");
            Assert.IsTrue(LogisticsNavGraph.IsSeaSegmentAtDistance(c1.Route, c1.SplineSM));
            Assert.AreEqual(6.2 * LogisticsEngine.FeederShipFuelBurnLitersPerM, burn1, 0.002);

            // 2. Compare seaStartS - 5e-10 with dt = 3600.0 against clean seaStartS + 1e-6 (must burn real sea fuel, not 22 m/s whole way)
            var c2 = LogisticsEngine.DispatchConvoy(0x50000001u, 1u, 61u, 0, out var e2, initialFuelLiters: 5000.0, explicitConvoyId: 2402u);
            Assert.IsNotNull(c2, e2);
            c2.SplineSM = seaStartS - 5e-10;
            LogisticsEngine.StepMacroConvoyForTesting(2402u, 3600.0);
            double burn2 = 5000.0 - c2.FuelLiters;

            var cRef = LogisticsEngine.DispatchConvoy(0x50000001u, 1u, 61u, 0, out var eRef, initialFuelLiters: 5000.0, explicitConvoyId: 2403u);
            Assert.IsNotNull(cRef, eRef);
            cRef.SplineSM = seaStartS + 1e-6;
            LogisticsEngine.StepMacroConvoyForTesting(2403u, 3600.0);
            double burnRef = 5000.0 - cRef.FuelLiters;

            Assert.AreEqual(cRef.SplineSM, c2.SplineSM, 1.0);
            Assert.AreEqual(burnRef, burn2, 0.05);
            Assert.IsTrue(burn2 > 250.0, $"Expected real sea fuel burn (>250 L), got {burn2:0.00} L");

            // 3. Place convoy at seaEndS - 5e-10 with dt = 1.0 -> must transition onto Dericost land leg (22.0 m/s, 0.0004 L/m)
            var c3 = LogisticsEngine.DispatchConvoy(0x50000001u, 1u, 61u, 0, out var e3, initialFuelLiters: 5000.0, explicitConvoyId: 2404u);
            Assert.IsNotNull(c3, e3);
            c3.SplineSM = seaEndS - 5e-10;
            double start3 = c3.SplineSM;
            double fuelBefore3 = c3.FuelLiters;
            LogisticsEngine.StepMacroConvoyForTesting(2404u, 1.0);
            double adv3 = c3.SplineSM - start3;
            double burn3 = fuelBefore3 - c3.FuelLiters;
            Assert.AreEqual(22.0, adv3, 0.05, $"Expected land-speed step (~22.0 m) at seaEndS-5e-10, got {adv3:0.000000} m");
            Assert.IsFalse(LogisticsNavGraph.IsSeaSegmentAtDistance(c3.Route, c3.SplineSM));
            Assert.AreEqual(22.0 * LogisticsEngine.TractorFuelBurnLitersPerM, burn3, 0.001);
        }

        [TestMethod]
        public void F15_UlsdDiesel_100LPerUnit_AndSameContinentVehicleClass0_PrefersOverland()
        {
            var nav = LogisticsNavGraph.LoadDefault();

            // 1. Same-continent VehicleClass == 0 (Holtburg 1 -> Shoushi 5) prefers overland road (UsesSea == false)
            Assert.IsTrue(nav.TryFindRoute(1u, 5u, 0, true, out var sameContRoute));
            Assert.IsFalse(sameContRoute.UsesSea, "Same-continent VehicleClass=0 must prefer overland road over coastal sea detour");

            // Cross-continent VehicleClass == 0 (Holtburg 1 -> Vasmora 61) still uses multimodal land+sea
            Assert.IsTrue(nav.TryFindRoute(1u, 61u, 0, true, out var crossContRoute));
            Assert.IsTrue(crossContRoute.UsesSea);

            uint monarchId = 0x50000001u;
            TownEconomyManager.SetTownOwner(1u, monarchId, "CONTROLLED");
            var holtPos = Vehicle.ToPosition(32532.0, 34567.1, 94.0, Quaternion.Identity);
            var player = CreateTestPlayer(monarchId, holtPos.Cell, holtPos.Pos.X, holtPos.Pos.Y, holtPos.Pos.Z, monarchId: monarchId);

            // 2. Dispatch 1 -> 5 with VehicleClass = 0 uses overland Semi379 + 3x ulsd_diesel @ 100 L/unit = 300 L
            TownEconomyManager.SeedWarehouseStock(1u, "ulsd_diesel", 5);
            TownEconomyManager.SeedWarehouseStock(1u, "iron_ore", 30);
            var landMsg = LogisticsEngine.HandleConvoyOrder(player, new LogisticsConvoyOrder
            {
                ConvoyId = 2501u,
                Action = (byte)LogisticsConvoyAction.Dispatch,
                VehicleClass = 0,
                Flags = 0x01,
                OriginTownId = 1u,
                DestTownId = 5u,
                CommodityId = 1u,
            }, out var landErr);
            Assert.IsNotNull(landMsg, landErr);
            Assert.IsFalse(LogisticsEngine.GetConvoy(2501u).Route.UsesSea);
            Assert.AreEqual(300.0f, landMsg.FuelLiters, 0.01f);
            Assert.AreEqual(2, TownEconomyManager.GetWarehouseStockQty(1u, "ulsd_diesel"));

            // 3. Dispatch 1 -> 61 with ONLY ulsd_diesel (no hfo_bunker) grants 100 L/unit (never 5,000 L/unit)
            TownEconomyManager.SeedWarehouseStock(1u, "ulsd_diesel", 5);
            TownEconomyManager.SeedWarehouseStock(1u, "hfo_bunker", 0);
            var dieselSeaMsg = LogisticsEngine.HandleConvoyOrder(player, new LogisticsConvoyOrder
            {
                ConvoyId = 2502u,
                Action = (byte)LogisticsConvoyAction.Dispatch,
                VehicleClass = 0,
                Flags = 0x01,
                OriginTownId = 1u,
                DestTownId = 61u,
                CommodityId = 1u,
            }, out var dieselSeaErr);
            Assert.IsNotNull(dieselSeaMsg, dieselSeaErr);
            Assert.IsTrue(LogisticsEngine.GetConvoy(2502u).Route.UsesSea);
            Assert.AreEqual(500.0f, dieselSeaMsg.FuelLiters, 0.01f, "ulsd_diesel must grant strictly 100 L/unit even on multimodal sea routes");
            Assert.AreEqual(0, TownEconomyManager.GetWarehouseStockQty(1u, "ulsd_diesel"));

            // 4. With hfo_bunker + ulsd_diesel both stocked, multimodal sea prefers hfo_bunker @ 5,000 L/unit and leaves ulsd_diesel untouched
            TownEconomyManager.SeedWarehouseStock(1u, "hfo_bunker", 5);
            TownEconomyManager.SeedWarehouseStock(1u, "ulsd_diesel", 5);
            var hfoSeaMsg = LogisticsEngine.HandleConvoyOrder(player, new LogisticsConvoyOrder
            {
                ConvoyId = 2503u,
                Action = (byte)LogisticsConvoyAction.Dispatch,
                VehicleClass = 0,
                Flags = 0x01,
                OriginTownId = 1u,
                DestTownId = 61u,
                CommodityId = 1u,
            }, out var hfoSeaErr);
            Assert.IsNotNull(hfoSeaMsg, hfoSeaErr);
            Assert.AreEqual(25_000.0f, hfoSeaMsg.FuelLiters, 0.01f);
            Assert.AreEqual(0, TownEconomyManager.GetWarehouseStockQty(1u, "hfo_bunker"));
            Assert.AreEqual(5, TownEconomyManager.GetWarehouseStockQty(1u, "ulsd_diesel"));
        }

        [TestMethod]
        public void F15_0x0915_ContainerShipFeeder_ExplicitPortTarget_Flag0x02_Port1AndPort11()
        {
            var nav = LogisticsNavGraph.LoadDefault();
            uint monarchId = 0x50000001u;

            // Setup Sanamar (Town 2 -> Port 7), Holtburg (Town 1 -> Port 3), Merwart Village (Town 47 -> Port 10)
            foreach (uint tid in new[] { 1u, 2u, 47u })
            {
                TownEconomyManager.SetTownOwner(tid, monarchId, "CONTROLLED");
                TownEconomyManager.SeedWarehouseStock(tid, "hfo_bunker", 10);
                TownEconomyManager.SeedWarehouseStock(tid, "iron_ore", 30);
            }

            var port7 = nav.GetPort(7u);
            var playerAtPort7 = CreateTestPlayer(monarchId, Vehicle.ToPosition(port7.X, port7.Y, port7.Z, Quaternion.Identity).Cell,
                Vehicle.ToPosition(port7.X, port7.Y, port7.Z, Quaternion.Identity).Pos.X,
                Vehicle.ToPosition(port7.X, port7.Y, port7.Z, Quaternion.Identity).Pos.Y,
                Vehicle.ToPosition(port7.X, port7.Y, port7.Z, Quaternion.Identity).Pos.Z, monarchId: monarchId);

            // 1. Port 7 (Sanamar) -> explicit Port 1 (NE Marine Terminal) via Flags = 0x02
            var toPort1Msg = LogisticsEngine.HandleConvoyOrder(playerAtPort7, new LogisticsConvoyOrder
            {
                ConvoyId = 2601u,
                Action = (byte)LogisticsConvoyAction.Dispatch,
                VehicleClass = (byte)VehicleClass.ContainerShipFeeder,
                Flags = 0x02,
                OriginTownId = 2u,
                DestTownId = 1u,
                CommodityId = 1u,
            }, out var err1);
            Assert.IsNotNull(toPort1Msg, err1);
            var convoy1 = LogisticsEngine.GetConvoy(2601u);
            Assert.IsNotNull(convoy1);
            Assert.AreEqual(7u, convoy1.OriginPortId);
            Assert.AreEqual(1u, convoy1.DestPortId);
            Assert.AreEqual(47u, convoy1.DestTownId);

            // 2. Port 7 (Sanamar) -> explicit Port 11 (Port Singularity Caul) via Flags = 0x02, and reload parity
            var toPort11Msg = LogisticsEngine.HandleConvoyOrder(playerAtPort7, new LogisticsConvoyOrder
            {
                ConvoyId = 2602u,
                Action = (byte)LogisticsConvoyAction.Dispatch,
                VehicleClass = (byte)VehicleClass.ContainerShipFeeder,
                Flags = 0x02,
                OriginTownId = 2u,
                DestTownId = 11u,
                CommodityId = 1u,
            }, out var err11);
            Assert.IsNotNull(toPort11Msg, err11);
            var convoy11 = LogisticsEngine.GetConvoy(2602u);
            Assert.IsNotNull(convoy11);
            Assert.AreEqual(7u, convoy11.OriginPortId);
            Assert.AreEqual(11u, convoy11.DestPortId);
            Assert.AreEqual(24u, convoy11.DestTownId);

            var reloaded = LogisticsConvoyState.FromDbRow(convoy11.ToDbRow(), nav);
            Assert.IsNotNull(reloaded);
            Assert.IsNotNull(reloaded.Route);
            Assert.AreEqual(7u, reloaded.OriginPortId);
            Assert.AreEqual(11u, reloaded.DestPortId);
            Assert.AreEqual(convoy11.Route.TotalLengthM, reloaded.Route.TotalLengthM, 0.01);

            // 3. Town 1 (Holtburg, Port 3) -> explicit Port 1 (OriginTownId == DestTownId == 1 numerically) must succeed!
            var port3 = nav.GetPort(3u);
            var p3Pos = Vehicle.ToPosition(port3.X, port3.Y, port3.Z, Quaternion.Identity);
            var playerAtPort3 = CreateTestPlayer(monarchId, p3Pos.Cell, p3Pos.Pos.X, p3Pos.Pos.Y, p3Pos.Pos.Z, monarchId: monarchId);
            var town1ToPort1Msg = LogisticsEngine.HandleConvoyOrder(playerAtPort3, new LogisticsConvoyOrder
            {
                ConvoyId = 2603u,
                Action = (byte)LogisticsConvoyAction.Dispatch,
                VehicleClass = (byte)VehicleClass.ContainerShipFeeder,
                Flags = 0x02,
                OriginTownId = 1u,
                DestTownId = 1u,
                CommodityId = 1u,
            }, out var errT1P1);
            Assert.IsNotNull(town1ToPort1Msg, errT1P1);
            Assert.AreEqual(3u, LogisticsEngine.GetConvoy(2603u).OriginPortId);
            Assert.AreEqual(1u, LogisticsEngine.GetConvoy(2603u).DestPortId);

            // 4. Town 47 (player at Port 10) -> explicit Port 1 (whose nearest town is 47) must succeed!
            var port10 = nav.GetPort(10u);
            var p10Pos = Vehicle.ToPosition(port10.X, port10.Y, port10.Z, Quaternion.Identity);
            var playerAtPort10 = CreateTestPlayer(monarchId, p10Pos.Cell, p10Pos.Pos.X, p10Pos.Pos.Y, p10Pos.Pos.Z, monarchId: monarchId);
            var town47ToPort1Msg = LogisticsEngine.HandleConvoyOrder(playerAtPort10, new LogisticsConvoyOrder
            {
                ConvoyId = 2604u,
                Action = (byte)LogisticsConvoyAction.Dispatch,
                VehicleClass = (byte)VehicleClass.ContainerShipFeeder,
                Flags = 0x02,
                OriginTownId = 47u,
                DestTownId = 1u,
                CommodityId = 1u,
            }, out var errT47P1);
            Assert.IsNotNull(town47ToPort1Msg, errT47P1);
            Assert.AreEqual(10u, LogisticsEngine.GetConvoy(2604u).OriginPortId);
            Assert.AreEqual(1u, LogisticsEngine.GetConvoy(2604u).DestPortId);

            // 5. Same-port (Port 1 -> Port 1) and invalid PortId (99) must reject cleanly without warehouse drain
            var port1 = nav.GetPort(1u);
            var p1Pos = Vehicle.ToPosition(port1.X, port1.Y, port1.Z, Quaternion.Identity);
            var playerAtPort1 = CreateTestPlayer(monarchId, p1Pos.Cell, p1Pos.Pos.X, p1Pos.Pos.Y, p1Pos.Pos.Z, monarchId: monarchId);
            int hfoBefore = TownEconomyManager.GetWarehouseStockQty(47u, "hfo_bunker");
            int oreBefore = TownEconomyManager.GetWarehouseStockQty(47u, "iron_ore");

            Assert.IsNull(LogisticsEngine.HandleConvoyOrder(playerAtPort1, new LogisticsConvoyOrder
            {
                ConvoyId = 2605u,
                Action = (byte)LogisticsConvoyAction.Dispatch,
                VehicleClass = (byte)VehicleClass.ContainerShipFeeder,
                Flags = 0x02,
                OriginTownId = 47u,
                DestTownId = 1u,
                CommodityId = 1u,
            }, out _));

            Assert.IsNull(LogisticsEngine.HandleConvoyOrder(playerAtPort1, new LogisticsConvoyOrder
            {
                ConvoyId = 2606u,
                Action = (byte)LogisticsConvoyAction.Dispatch,
                VehicleClass = (byte)VehicleClass.ContainerShipFeeder,
                Flags = 0x02,
                OriginTownId = 47u,
                DestTownId = 99u,
                CommodityId = 1u,
            }, out _));

            Assert.AreEqual(hfoBefore, TownEconomyManager.GetWarehouseStockQty(47u, "hfo_bunker"));
            Assert.AreEqual(oreBefore, TownEconomyManager.GetWarehouseStockQty(47u, "iron_ore"));
        }
    }
}
