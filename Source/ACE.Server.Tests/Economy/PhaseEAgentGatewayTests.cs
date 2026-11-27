using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database.Models.Shard;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Command.Handlers;
using ACE.Server.Economy;
using ACE.Server.Managers;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.AirDefense;
using ACE.Server.Vehicles.Deployables;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests.Economy
{
    [TestClass]
    public class PhaseEAgentGatewayTests
    {
        private uint _nextGuid = 0x77000001u;

        [TestInitialize]
        public void Init()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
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
            AgentGatewayService.ResetForTesting();
        }

        [TestCleanup]
        public void Cleanup()
        {
            AgentGatewayService.ResetForTesting();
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

        private Player CreateTestPlayer(uint guid, uint cellId, double x, double y, double z, uint monarchId = 0, bool isMonarch = true)
        {
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
            typeof(WorldObject).GetField("<Guid>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new ObjectGuid(guid));

            var biota = new ACE.Entity.Models.Biota
            {
                Id = guid,
                WeenieClassId = 1,
                WeenieType = WeenieType.Creature,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.ItemsCapacity] = 102,
                    [PropertyInt.ContainersCapacity] = 7,
                },
                PropertiesInt64 = new Dictionary<PropertyInt64, long>(),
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
            typeof(Container).GetField("<Inventory>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new Dictionary<ObjectGuid, WorldObject>());
            typeof(Container).GetField("InventoryLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(player, new ReaderWriterLockSlim());
            biota.PropertiesAttribute = new Dictionary<PropertyAttribute, PropertiesAttribute>
            {
                [PropertyAttribute.Strength] = new PropertiesAttribute { InitLevel = 100 },
            };

            if (monarchId != 0 && monarchId != guid)
            {
                player.PatronId = monarchId;
                player.MonarchId = monarchId;
            }
            else if (isMonarch)
            {
                player.MonarchId = guid;
            }

            player.Location = new Position(cellId, (float)x, (float)y, (float)z, 0, 0, 0, 1);
            return player;
        }

        private WorldObject CreateTestItem(uint wcid, WeenieType wType, ItemType iType, string name, int stackSize = 1, int? maxStack = null, uint cellId = 0xA9B40001u)
        {
            uint guid = AllocGuid();
            var concreteType = maxStack.HasValue ? typeof(Stackable) : typeof(GenericObject);
            var wo = (WorldObject)RuntimeHelpers.GetUninitializedObject(concreteType);
            var biota = new ACE.Entity.Models.Biota
            {
                Id = guid,
                WeenieClassId = wcid,
                WeenieType = wType,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.ItemType] = (int)iType,
                    [PropertyInt.Value] = 10,
                },
                PropertiesInt64 = new Dictionary<PropertyInt64, long>(),
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesDID = new Dictionary<PropertyDataId, uint>(),
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = name },
                PropertiesPosition = new Dictionary<PositionType, PropertiesPosition>(),
            };
            if (maxStack.HasValue)
            {
                biota.PropertiesInt[PropertyInt.MaxStackSize] = maxStack.Value;
                biota.PropertiesInt[PropertyInt.StackSize] = stackSize;
                biota.PropertiesInt[PropertyInt.StackUnitValue] = 10;
            }
            typeof(WorldObject).GetField("<Guid>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(wo, new ObjectGuid(guid));
            typeof(WorldObject).GetField("<WeenieClassId>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(wo, wcid);
            typeof(WorldObject).GetField("<Biota>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(wo, biota);
            typeof(WorldObject).GetField("ephemeralPositions", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(wo, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("positionCache", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(wo, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("BiotaDatabaseLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(wo, new ReaderWriterLockSlim());
            wo.Location = new Position(cellId, 20f, 20f, 10f, 0, 0, 0, 1);
            return wo;
        }

        private Creature CreateTestCollector(uint cellId, string name = "Trophy Collector")
        {
            uint guid = AllocGuid();
            var npc = (Creature)RuntimeHelpers.GetUninitializedObject(typeof(Creature));
            var biota = new ACE.Entity.Models.Biota
            {
                Id = guid,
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
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = name },
                PropertiesPosition = new Dictionary<PositionType, PropertiesPosition>(),
                PropertiesEmote = new List<PropertiesEmote>(),
            };
            typeof(WorldObject).GetField("<Guid>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(npc, new ObjectGuid(guid));
            typeof(WorldObject).GetField("<WeenieClassId>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(npc, 3917u);
            typeof(WorldObject).GetField("<Biota>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(npc, biota);
            typeof(WorldObject).GetField("ephemeralPositions", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(npc, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("positionCache", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(npc, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("BiotaDatabaseLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(npc, new ReaderWriterLockSlim());
            npc.Location = new Position(cellId, 30f, 30f, 10f, 0, 0, 0, 1);
            return npc;
        }

        [TestMethod]
        public void F16_StarterHearth4000095_Placement_Indestructible_AndColdStartRecipes()
        {
            // Strictly Holtburg (0xA9B4), Shoushi (0xDA55), Yaraq (0x7D64)
            Assert.IsTrue(TownEconomyManager.HasPublicStarterHearth(0xA9B4u));
            Assert.IsTrue(TownEconomyManager.HasPublicStarterHearth(0xA9B40001u));
            Assert.IsTrue(TownEconomyManager.HasPublicStarterHearth(0xDA55u));
            Assert.IsTrue(TownEconomyManager.HasPublicStarterHearth(0xDA550001u));
            Assert.IsTrue(TownEconomyManager.HasPublicStarterHearth(0x7D64u));
            Assert.IsTrue(TownEconomyManager.HasPublicStarterHearth(0x7D640001u));
            Assert.IsFalse(TownEconomyManager.HasPublicStarterHearth(0x33D90001u)); // Sanamar
            Assert.IsFalse(TownEconomyManager.HasPublicStarterHearth(0x80900001u)); // Zaikhal
            Assert.IsFalse(TownEconomyManager.HasPublicStarterHearth(0u));

            // Hydrate Holtburg (1), Shoushi (5), Yaraq (7), and Sanamar (2) even while UNCLAIMED_COLD
            var hHolt = SiegeManager.EnsureTownEntitiesHydrated(1u);
            var hShou = SiegeManager.EnsureTownEntitiesHydrated(5u);
            var hYarq = SiegeManager.EnsureTownEntitiesHydrated(7u);
            var hSana = SiegeManager.EnsureTownEntitiesHydrated(2u);

            Assert.AreNotEqual(0u, hHolt.HearthGuid);
            Assert.AreNotEqual(0u, hShou.HearthGuid);
            Assert.AreNotEqual(0u, hYarq.HearthGuid);
            Assert.AreEqual(0u, hSana.HearthGuid);

            var hearth = DeployableManager.GetDeployable(hHolt.HearthGuid) as PublicCommonsStarterHearthDeployable;
            Assert.IsNotNull(hearth);
            Assert.AreEqual(4_000_095u, hearth.Wcid);
            Assert.AreEqual(DeployableKind.PublicCommonsStarterHearth, hearth.Kind);
            Assert.AreEqual(0f, hearth.PowerWatts);
            Assert.IsFalse(hearth.ConnectsToMicroGrid);
            Assert.IsTrue(hearth.IsExcludedFromBiotaPersistence);
            Assert.IsFalse(DeployableManager.CanPackOrDestroy(hearth));
            Assert.IsFalse(hearth.SetStowed(true));

            // Indestructible on non-unload Destroy()
            hearth.Destroy(raiseNotifyOfDestructionEvent: true, fromLandblockUnload: false);
            Assert.IsFalse(hearth.IsDestroyed);
            Assert.IsNotNull(DeployableManager.GetDeployable(hearth.Guid.Full));

            // WorkshopRecipes[2] uses genuine Crude Healing Kit 628
            Assert.AreEqual(628u, IndustryManager.WorkshopRecipes[2].OutputItemWcid);

            // Rung-0 cold-start recipes in UNCLAIMED_COLD Holtburg at 0 kW, 0 fuel
            var pioneer = CreateTestPlayer(AllocGuid(), hearth.Location.Cell, hearth.Location.Pos.X, hearth.Location.Pos.Y, hearth.Location.Pos.Z);
            pioneer.TryAddToInventory(CreateTestItem(10864u, WeenieType.Generic, ItemType.Misc, "Olthoi Venom Sac", stackSize: 2, maxStack: 100), out _, burdenCheck: false);
            pioneer.TryAddToInventory(CreateTestItem(IndustryManager.PyrealMoteWcid, WeenieType.Stackable, ItemType.Misc, "Pyreal Mote", stackSize: 1, maxStack: 100), out _, burdenCheck: false);
            pioneer.TryAddToInventory(CreateTestItem(IndustryManager.HematiteWcid, WeenieType.Generic, ItemType.Misc, "Hematite", stackSize: 2, maxStack: 100), out _, burdenCheck: false);
            pioneer.TryAddToInventory(CreateTestItem(625u, WeenieType.SpellComponent, ItemType.SpellComponents, "Vervain", stackSize: 2, maxStack: 100), out _, burdenCheck: false);
            pioneer.TryAddToInventory(CreateTestItem(4232u, WeenieType.Generic, ItemType.Misc, "Gromnie Hide", stackSize: 1, maxStack: 100), out _, burdenCheck: false);

            Assert.IsTrue(IndustryManager.TryCraftStarterHearth(hearth, pioneer, "hearth_tapers", out _));
            Assert.AreEqual(5, pioneer.GetNumInventoryItemsOfWCID(TownEconomyManager.PrismaticTaperWcid));

            Assert.IsTrue(IndustryManager.TryCraftStarterHearth(hearth, pioneer, "hearth_smelt_pyreal", out _));
            Assert.AreEqual(100, pioneer.GetNumInventoryItemsOfWCID(TownEconomyManager.PyrealWcid));

            Assert.IsTrue(IndustryManager.TryCraftStarterHearth(hearth, pioneer, "hearth_smelt_iron", out _));
            Assert.AreEqual(2, pioneer.GetNumInventoryItemsOfWCID(IndustryManager.IronScarabWcid));

            Assert.IsTrue(IndustryManager.TryCraftStarterHearth(hearth, pioneer, "hearth_healing_kit", out _));
            Assert.AreEqual(2, pioneer.GetNumInventoryItemsOfWCID(IndustryManager.CrudeHealingKitWcid));
        }

        [TestMethod]
        public void F16_MonarchOrder_TrophyCollectorSync_Clamping_AndWire0916()
        {
            uint monarchId = AllocGuid();
            var monarch = CreateTestPlayer(monarchId, 0xA9B40001u, 30f, 30f, 10f, monarchId: monarchId, isMonarch: true);
            TownEconomyManager.SetTownOwner(1u, monarchId, "CONTROLLED");
            TownEconomyManager.SeedTownTill(1u, 2_000L);

            var collector = CreateTestCollector(0xA9B40001u, "Holtburg Collector");
            uint customTrophyWcid = 51234u;

            // Negative reward clamps to 0 and clears rather than persisting negative reward
            var rejectedOrder = TownEconomyManager.SetProcurementBountyOrder(1u, customTrophyWcid, "raw_hide", -500L, 2, monarchId);
            Assert.IsNull(rejectedOrder);

            // Create valid MonarchOrder bounty
            var order = TownEconomyManager.SetProcurementBountyOrder(1u, customTrophyWcid, "raw_hide", 250L, 2, monarchId);
            Assert.IsNotNull(order);
            Assert.AreEqual("Open", order.Status);
            Assert.AreEqual(250L, order.RewardPyreals);
            Assert.AreEqual(2, order.RemainingQty);

            // Live Trophy Collector accepts dynamic bounty WCID even without static Give emote
            Assert.IsTrue(TownEconomyManager.IsProcurementDeskNpc(collector));
            Assert.IsTrue(TownEconomyManager.HasActiveProcurementBounty(collector, customTrophyWcid));

            uint vassalId = AllocGuid();
            var item1 = CreateTestItem(customTrophyWcid, WeenieType.Generic, ItemType.Misc, "Bounty Hide");
            Assert.IsTrue(TownEconomyManager.TryHandleTrophyTurnInForPlayer(collector, item1, vassalId, out var payout1, out _, 1));
            Assert.AreEqual(250L, payout1);

            var mid = TownEconomyManager.GetOrders(1u).First(o => o.OrderId == order.OrderId);
            Assert.AreEqual(1, mid.RemainingQty);
            Assert.AreEqual("Open", mid.Status);
            Assert.AreEqual(vassalId, mid.ClaimedByGuid);

            var item2 = CreateTestItem(customTrophyWcid, WeenieType.Generic, ItemType.Misc, "Bounty Hide");
            Assert.IsTrue(TownEconomyManager.TryHandleTrophyTurnInForPlayer(collector, item2, vassalId, out var payout2, out _, 1));
            Assert.AreEqual(250L, payout2);

            var done = TownEconomyManager.GetOrders(1u).First(o => o.OrderId == order.OrderId);
            Assert.AreEqual(0, done.RemainingQty);
            Assert.AreEqual("Fulfilled", done.Status);
            Assert.IsFalse(TownEconomyManager.HasActiveProcurementBounty(collector, customTrophyWcid));

            // Wire 0x0916 shared handler
            var wireReply = TownEconomyManager.HandleMonarchOrderAction(monarch, new EconomyMonarchOrder
            {
                TownId = 1u,
                Action = 1, // CreateBounty
                ItemWcid = 59999u,
                Quantity = 3,
                RewardPyreals = 100,
            }, out var err);
            Assert.IsNotNull(wireReply, err);
            Assert.AreEqual(59999u, wireReply.ItemWcid);
            Assert.AreEqual(3u, wireReply.Quantity);

            // Non-monarch rejected on 0x0916
            var vassal = CreateTestPlayer(vassalId, 0xA9B40001u, 30f, 30f, 10f, monarchId: monarchId, isMonarch: false);
            var denied = TownEconomyManager.HandleMonarchOrderAction(vassal, new EconomyMonarchOrder
            {
                TownId = 1u,
                Action = 3,
                ParamF32 = 2.0f,
            }, out var deniedErr);
            Assert.IsNull(denied);
            StringAssert.Contains(deniedErr, "Monarch");
        }

        [TestMethod]
        public async Task F17_AgentGateway_ConstantTimeAuth_Routes_ValidationParity_AndWsAlerts()
        {
            const string token = "test-gateway-secret-token";
            Assert.IsTrue(AgentGatewayService.ConstantTimeEquals(token, token));
            Assert.IsFalse(AgentGatewayService.ConstantTimeEquals("", token));
            Assert.IsFalse(AgentGatewayService.ConstantTimeEquals(token, ""));
            Assert.IsFalse(AgentGatewayService.ConstantTimeEquals("wrong-token", token));

            uint monarchId = AllocGuid();
            uint vassalId = AllocGuid();
            var monarch = CreateTestPlayer(monarchId, 0xA9B40001u, 30f, 30f, 10f, monarchId: monarchId, isMonarch: true);
            var vassal = CreateTestPlayer(vassalId, 0xA9B40001u, 30f, 30f, 10f, monarchId: monarchId, isMonarch: false);
            TownEconomyManager.SetTownOwner(1u, monarchId, "CONTROLLED");
            TownEconomyManager.SeedTownTill(1u, 50_000L);

            AgentGatewayService.TokenOverride = token;
            AgentGatewayService.EnabledOverride = true;
            AgentGatewayService.TestActorResolver = id => id == monarchId ? monarch : (id == vassalId ? vassal : null);
            int port = AgentGatewayService.Start(0);

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            // Fail-closed 401 on missing / invalid Bearer token
            var noAuthResp = await http.GetAsync("/api/v1/world/towns");
            Assert.AreEqual(HttpStatusCode.Unauthorized, noAuthResp.StatusCode);

            using (var badReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/world/towns"))
            {
                badReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "bad-token");
                var badResp = await http.SendAsync(badReq);
                Assert.AreEqual(HttpStatusCode.Unauthorized, badResp.StatusCode);
            }

            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            // All 7 GET endpoints
            var townsJson = await http.GetStringAsync("/api/v1/world/towns");
            using (var doc = JsonDocument.Parse(townsJson))
                Assert.AreEqual(101, doc.RootElement.GetProperty("towns").GetArrayLength());

            Assert.AreEqual(HttpStatusCode.OK, (await http.GetAsync("/api/v1/town/1/ledger")).StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await http.GetAsync("/api/v1/town/1/siege")).StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, (await http.GetAsync("/api/v1/town/99999/ledger")).StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, (await http.GetAsync("/api/v1/town/99999/siege")).StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await http.GetAsync("/api/v1/geology/surveys")).StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await http.GetAsync("/api/v1/logistics/convoys")).StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await http.GetAsync("/api/v1/monarch/orders")).StatusCode);

            var routesResp = await http.GetAsync("/api/v1/logistics/routes");
            Assert.AreEqual(HttpStatusCode.OK, routesResp.StatusCode);
            var routesBody = await routesResp.Content.ReadAsStringAsync();
            Assert.IsFalse(routesBody.Contains("inner_sea", StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(routesBody.Contains("port yaraq", StringComparison.OrdinalIgnoreCase));

            // Physical validation parity: non-Monarch rejected with 403
            var nonMonarchResp = await http.PostAsync("/api/v1/monarch/orders",
                new StringContent(JsonSerializer.Serialize(new
                {
                    actorMonarchId = vassalId,
                    townId = 1u,
                    action = "set_tariff",
                    buyMul = 1.5,
                    isMonarch = false,
                }), Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.Forbidden, nonMonarchResp.StatusCode);

            // Valid Monarch order succeeds and updates tariff
            var monarchResp = await http.PostAsync("/api/v1/monarch/orders",
                new StringContent(JsonSerializer.Serialize(new
                {
                    actorGuid = monarchId,
                    townId = 1u,
                    action = "set_tariff",
                    buyMul = 1.25,
                    sellMul = 0.8,
                }), Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.OK, monarchResp.StatusCode);
            Assert.AreEqual(1.25f, TownEconomyManager.GetTariffs(1u).BuyMul, 0.01f);

            // Convoy < 1500m / 0 fuel rejected
            var badConvoyResp = await http.PostAsync("/api/v1/logistics/convoys",
                new StringContent(JsonSerializer.Serialize(new
                {
                    townId = 1u,
                    originLandblockId = 0xA9B4u,
                    distanceM = 1499,
                    fuelLiters = 0,
                    action = "deliver_siege_supply",
                }), Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, badConvoyResp.StatusCode);

            // WebSocket unauthenticated rejection
            using (var unauthWs = new ClientWebSocket())
            {
                bool failed = false;
                try
                {
                    await unauthWs.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws?token=invalid"), CancellationToken.None);
                }
                catch (WebSocketException)
                {
                    failed = true;
                }
                Assert.IsTrue(failed, "Unauthenticated /ws must reject before upgrade.");
            }

            // Authenticated WebSocket receives real-time alerts: siege_started, supply_low, convoy_interdicted, town_flipped
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws?token={Uri.EscapeDataString(token)}"), CancellationToken.None);
            Assert.AreEqual(WebSocketState.Open, ws.State);

            var wsDeadline = DateTime.UtcNow.AddSeconds(2);
            while (AgentGatewayService.WebSocketClientCount == 0 && DateTime.UtcNow < wsDeadline)
                await Task.Delay(5);
            Assert.IsTrue(AgentGatewayService.WebSocketClientCount > 0, "Gateway did not register connected WebSocket client in time.");

            var receivedTypes = new List<string>();
            async Task<string> ReadNextAlertTypeAsync()
            {
                var buf = new byte[4096];
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var res = await ws.ReceiveAsync(new ArraySegment<byte>(buf), cts.Token);
                var json = Encoding.UTF8.GetString(buf, 0, res.Count);
                using var d = JsonDocument.Parse(json);
                return d.RootElement.GetProperty("type").GetString();
            }

            // 1) siege_started via SiegeManager breach
            uint attackerId = AllocGuid();
            SiegeManager.BeginZeroNoticeBreachForTesting(1u, attackerId, 10_000L);
            SiegeManager.AdvanceRingHold(1u, attackerId, SiegeManager.BreachGateSec);
            receivedTypes.Add(await ReadNextAlertTypeAsync());

            // 2) supply_low via SiegeManager meter drop <= 900s
            SiegeManager.SetSupplyMeterForTesting(1u, 910.0);
            SiegeManager.TickForTesting(20.0);
            receivedTypes.Add(await ReadNextAlertTypeAsync());

            // 3) town_flipped via SiegeManager 8h completion (keep meter > 900s each step so supply_low doesn't re-fire)
            for (int step = 0; step < 7; step++)
            {
                SiegeManager.SetSupplyMeterForTesting(1u, 5_400.0);
                SiegeManager.TickForTesting(4_000.0);
            }
            SiegeManager.SetSupplyMeterForTesting(1u, 5_400.0);
            SiegeManager.TickForTesting(800.0);
            receivedTypes.Add(await ReadNextAlertTypeAsync());

            // 4) convoy_interdicted via LogisticsEngine (Holtburg 1 -> Cragstone 6 overland)
            TownEconomyManager.SetTownOwner(1u, monarchId, "CONTROLLED");
            var convoy = LogisticsEngine.DispatchConvoy(monarchId, 1u, 6u, (byte)VehicleClass.HeavyTractor, out var cErr, initialFuelLiters: 500.0);
            Assert.IsNotNull(convoy, cErr);
            var interdictor = CreateTestPlayer(AllocGuid(), 0xA9B40001u, 96f, 96f, 94f, monarchId: attackerId);
            interdictor.Location = Vehicle.ToPosition(convoy.WorldX, convoy.WorldY, convoy.WorldZ, Quaternion.Identity);
            Assert.IsTrue(LogisticsEngine.TryInterdictConvoy(convoy.ConvoyId, interdictor, false, out var iErr), iErr);
            receivedTypes.Add(await ReadNextAlertTypeAsync());

            CollectionAssert.AreEquivalent(
                new[] { "siege_started", "supply_low", "town_flipped", "convoy_interdicted" },
                receivedTypes);
        }

        private static ACE.Server.Entity.Landblock CreateTestLandblock(params WorldObject[] objects)
        {
            var lb = (ACE.Server.Entity.Landblock)RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Entity.Landblock));
            var worldObjs = new Dictionary<ObjectGuid, WorldObject>();
            foreach (var wo in objects)
            {
                if (wo == null) continue;
                worldObjs[wo.Guid] = wo;
                typeof(WorldObject).GetProperty("CurrentLandblock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?.SetValue(wo, lb);
            }
            typeof(ACE.Server.Entity.Landblock).GetField("isDungeon", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(lb, (bool?)false);
            typeof(ACE.Server.Entity.Landblock).GetField("worldObjects", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(lb, worldObjs);
            typeof(ACE.Server.Entity.Landblock).GetField("pendingAdditions", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(lb, new Dictionary<ObjectGuid, WorldObject>());
            typeof(ACE.Server.Entity.Landblock).GetField("pendingRemovals", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(lb, new List<ObjectGuid>());
            typeof(ACE.Server.Entity.Landblock).GetField("Adjacents", BindingFlags.Instance | BindingFlags.Public)?.SetValue(lb, new List<ACE.Server.Entity.Landblock>());
            return lb;
        }

        [TestMethod]
        public async Task F17_FulfillOrder_ConsumesItem_GrantsPyreals_AndEnforcesCollectorAndProximity()
        {
            const string token = "test-gateway-fulfill-token";
            uint monarchId = AllocGuid();
            uint vassalId = AllocGuid();
            var vassal = CreateTestPlayer(vassalId, 0xA9B40001u, 32f, 32f, 10f, monarchId: monarchId, isMonarch: false);
            var collector = CreateTestCollector(0xA9B40001u, "Holtburg Collector");
            collector.Location = new Position(0xA9B40001u, 30f, 30f, 10f, 0, 0, 0, 1);

            var nonCollector = CreateTestCollector(0xA9B40001u, "Town Guard");
            nonCollector.Location = new Position(0xA9B40001u, 31f, 31f, 10f, 0, 0, 0, 1);

            CreateTestLandblock(vassal, collector, nonCollector);

            TownEconomyManager.SetTownOwner(1u, monarchId, "CONTROLLED");
            TownEconomyManager.SeedTownTill(1u, 10_000L);
            const uint trophyWcid = 51234u;
            var order = TownEconomyManager.SetProcurementBountyOrder(1u, trophyWcid, "raw_hide", 500L, 3, monarchId);
            Assert.IsNotNull(order);

            // Give vassal 1x non-stacked trophy
            vassal.TryAddToInventory(CreateTestItem(trophyWcid, WeenieType.Generic, ItemType.Misc, "Bounty Hide"), out _, burdenCheck: false);
            Assert.AreEqual(1, vassal.GetNumInventoryItemsOfWCID(trophyWcid));

            AgentGatewayService.TokenOverride = token;
            AgentGatewayService.EnabledOverride = true;
            AgentGatewayService.TestActorResolver = id => id == vassalId ? vassal : null;
            int port = AgentGatewayService.Start(0);

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            // 1) Non-Collector NPC rejected (422), item not consumed
            var nonCollectorResp = await http.PostAsync("/api/v1/monarch/orders",
                new StringContent(JsonSerializer.Serialize(new
                {
                    actorGuid = vassalId,
                    townId = 1u,
                    action = "fulfill_order",
                    itemWcid = trophyWcid,
                    npcGuid = nonCollector.Guid.Full,
                }), Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, nonCollectorResp.StatusCode);
            Assert.AreEqual(1, vassal.GetNumInventoryItemsOfWCID(trophyWcid));

            // 2) Out-of-range (> 15 m) rejected (422), item not consumed
            vassal.Location = new Position(0xA9B40001u, 60f, 60f, 10f, 0, 0, 0, 1);
            var farResp = await http.PostAsync("/api/v1/monarch/orders",
                new StringContent(JsonSerializer.Serialize(new
                {
                    actorGuid = vassalId,
                    townId = 1u,
                    action = "fulfill_order",
                    itemWcid = trophyWcid,
                    npcGuid = collector.Guid.Full,
                }), Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, farResp.StatusCode);
            Assert.AreEqual(1, vassal.GetNumInventoryItemsOfWCID(trophyWcid));

            // 3) In-range fulfills order, consumes 1 item, grants 500 Pyreal (273) coins
            vassal.Location = new Position(0xA9B40001u, 32f, 32f, 10f, 0, 0, 0, 1);
            var okResp = await http.PostAsync("/api/v1/monarch/orders",
                new StringContent(JsonSerializer.Serialize(new
                {
                    actorGuid = vassalId,
                    townId = 1u,
                    action = "fulfill_order",
                    itemWcid = trophyWcid,
                    npcGuid = collector.Guid.Full,
                }), Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.OK, okResp.StatusCode);
            Assert.AreEqual(0, vassal.GetNumInventoryItemsOfWCID(trophyWcid));
            Assert.AreEqual(500, vassal.GetNumInventoryItemsOfWCID(TownEconomyManager.PyrealWcid));
            Assert.AreEqual(9_500L, TownEconomyManager.GetTownState(1u).Control.TreasuryPyreals);

            // 4) Second call with 0 remaining items rejected (422), till unchanged
            var emptyResp = await http.PostAsync("/api/v1/monarch/orders",
                new StringContent(JsonSerializer.Serialize(new
                {
                    actorGuid = vassalId,
                    townId = 1u,
                    action = "fulfill_order",
                    itemWcid = trophyWcid,
                    npcGuid = collector.Guid.Full,
                }), Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, emptyResp.StatusCode);
            Assert.AreEqual(9_500L, TownEconomyManager.GetTownState(1u).Control.TreasuryPyreals);

            // 5) Stacked item (stack=2) decrements by 1 per call and adds another 500 Pyreals
            vassal.TryAddToInventory(CreateTestItem(trophyWcid, WeenieType.Stackable, ItemType.Misc, "Bounty Hide", stackSize: 2, maxStack: 50), out _, burdenCheck: false);
            Assert.AreEqual(2, vassal.GetNumInventoryItemsOfWCID(trophyWcid));
            var stackResp1 = await http.PostAsync("/api/v1/monarch/orders",
                new StringContent(JsonSerializer.Serialize(new
                {
                    actorGuid = vassalId,
                    townId = 1u,
                    action = "fulfill_order",
                    itemWcid = trophyWcid,
                    npcGuid = collector.Guid.Full,
                }), Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.OK, stackResp1.StatusCode);
            Assert.AreEqual(1, vassal.GetNumInventoryItemsOfWCID(trophyWcid));
            Assert.AreEqual(1_000, vassal.GetNumInventoryItemsOfWCID(TownEconomyManager.PyrealWcid));
            Assert.AreEqual(9_000L, TownEconomyManager.GetTownState(1u).Control.TreasuryPyreals);
        }

        [TestMethod]
        public async Task F17_ResolveActor_OfflineMonarch_NeverResolvesToOnlineVassal()
        {
            const string token = "test-gateway-actor-token";
            uint offlineMonarchId = AllocGuid();
            uint onlineVassalId = AllocGuid();
            var onlineVassal = CreateTestPlayer(onlineVassalId, 0xA9B40001u, 30f, 30f, 10f, monarchId: offlineMonarchId, isMonarch: false);

            var onlinePlayersField = typeof(PlayerManager).GetField("onlinePlayers", BindingFlags.Static | BindingFlags.NonPublic);
            var onlinePlayersDict = (Dictionary<uint, Player>)onlinePlayersField?.GetValue(null);
            Assert.IsNotNull(onlinePlayersDict);

            lock (onlinePlayersDict)
                onlinePlayersDict[onlineVassalId] = onlineVassal;

            try
            {
                AgentGatewayService.TokenOverride = token;
                AgentGatewayService.EnabledOverride = true;
                AgentGatewayService.TestActorResolver = null;
                int port = AgentGatewayService.Start(0);

                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

                // Offline Monarch GUID must return 403 Forbidden rather than aliasing to online vassal
                var offlineResp = await http.PostAsync("/api/v1/geology/surveys",
                    new StringContent(JsonSerializer.Serialize(new
                    {
                        actorGuid = offlineMonarchId,
                        toolGuid = 0u,
                        toolKind = 38u,
                    }), Encoding.UTF8, "application/json"));
                Assert.AreEqual(HttpStatusCode.Forbidden, offlineResp.StatusCode);

                // Online vassal's own GUID still resolves (fails downstream tool check 422, not 403 actor check)
                var vassalResp = await http.PostAsync("/api/v1/geology/surveys",
                    new StringContent(JsonSerializer.Serialize(new
                    {
                        actorGuid = onlineVassalId,
                        toolGuid = 0u,
                        toolKind = 38u,
                    }), Encoding.UTF8, "application/json"));
                Assert.AreEqual(HttpStatusCode.UnprocessableEntity, vassalResp.StatusCode);
            }
            finally
            {
                lock (onlinePlayersDict)
                    onlinePlayersDict.Remove(onlineVassalId);
            }
        }

        [TestMethod]
        public async Task F17_GatewayInputValidation_SiegeFuel_TillCap_SetPrice_RejectsInvalidInputs()
        {
            const string token = "test-gateway-validation-token";
            uint monarchId = AllocGuid();
            var monarch = CreateTestPlayer(monarchId, 0xA9B40001u, 30f, 30f, 10f, monarchId: monarchId, isMonarch: true);
            TownEconomyManager.SetTownOwner(1u, monarchId, "CONTROLLED");
            TownEconomyManager.SetTownTillCap(1u, 5_000L);
            TownEconomyManager.SetVendorPriceOverride(1u, 0x1234u, 273u, 999);

            AgentGatewayService.TokenOverride = token;
            AgentGatewayService.EnabledOverride = true;
            AgentGatewayService.TestActorResolver = id => id == monarchId ? monarch : null;
            int port = AgentGatewayService.Start(0);

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            // 1) /town/:id/siege deliver_supply with omitted fuelLiters or fuelLiters <= 0 returns 422
            var omittedFuelResp = await http.PostAsync("/api/v1/town/1/siege",
                new StringContent(JsonSerializer.Serialize(new
                {
                    actorGuid = monarchId,
                    action = "deliver_supply",
                    originLandblockId = 0xDA550001u,
                    supplyPoints = 10.0,
                }), Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, omittedFuelResp.StatusCode);

            var zeroFuelResp = await http.PostAsync("/api/v1/town/1/siege",
                new StringContent(JsonSerializer.Serialize(new
                {
                    actorGuid = monarchId,
                    action = "deliver_supply",
                    originLandblockId = 0xDA550001u,
                    supplyPoints = 10.0,
                    fuelLiters = 0.0,
                }), Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, zeroFuelResp.StatusCode);

            // 1b) Non-numeric or null supplyPoints explicitly provided on siege or logistics returns 422 (no fallback to 10.0)
            foreach (var badSupplyJson in new[] { "\"NaN\"", "\"abc\"", "null" })
            {
                var badSiegeSp = await http.PostAsync("/api/v1/town/1/siege",
                    new StringContent("{\"actorGuid\":" + monarchId + ",\"action\":\"deliver_supply\",\"originLandblockId\":3663003649,\"fuelLiters\":5.0,\"supplyPoints\":" + badSupplyJson + "}", Encoding.UTF8, "application/json"));
                Assert.AreEqual(HttpStatusCode.UnprocessableEntity, badSiegeSp.StatusCode);

                var badConvoySp = await http.PostAsync("/api/v1/logistics/convoys",
                    new StringContent("{\"actorGuid\":" + monarchId + ",\"townId\":1,\"action\":\"deliver_siege_supply\",\"originLandblockId\":3663003649,\"fuelLiters\":5.0,\"supplyPoints\":" + badSupplyJson + "}", Encoding.UTF8, "application/json"));
                Assert.AreEqual(HttpStatusCode.UnprocessableEntity, badConvoySp.StatusCode);
            }

            // 2) set_till_cap with negative or missing tillCapPyreals returns 422 without altering existing 5000 cap
            var negCapResp = await http.PostAsync("/api/v1/monarch/orders",
                new StringContent(JsonSerializer.Serialize(new
                {
                    actorGuid = monarchId,
                    townId = 1u,
                    action = "set_till_cap",
                    tillCapPyreals = -500,
                }), Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, negCapResp.StatusCode);
            Assert.AreEqual(5_000L, TownEconomyManager.GetTownTillCap(1u));

            var missingCapResp = await http.PostAsync("/api/v1/monarch/orders",
                new StringContent(JsonSerializer.Serialize(new
                {
                    actorGuid = monarchId,
                    townId = 1u,
                    action = "set_till_cap",
                }), Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, missingCapResp.StatusCode);
            Assert.AreEqual(5_000L, TownEconomyManager.GetTownTillCap(1u));

            // 3) set_price with negative unitPrice returns 422 without clearing existing 999 override
            var negPriceResp = await http.PostAsync("/api/v1/monarch/orders",
                new StringContent(JsonSerializer.Serialize(new
                {
                    actorGuid = monarchId,
                    townId = 1u,
                    action = "set_price",
                    vendorGuid = 0x1234u,
                    itemWcid = 273u,
                    unitPrice = -100,
                }), Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, negPriceResp.StatusCode);
            var townState = TownEconomyManager.GetTownState(1u);
            Assert.AreEqual(999, townState.Ledgers[(0x1234u, 273u)].UnitPriceOverride);

            // Explicit unitPrice: null clears override (200 OK)
            var nullClearResp = await http.PostAsync("/api/v1/monarch/orders",
                new StringContent("{\"actorGuid\":" + monarchId + ",\"townId\":1,\"action\":\"set_price\",\"vendorGuid\":4660,\"itemWcid\":273,\"unitPrice\":null}", Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.OK, nullClearResp.StatusCode);
            Assert.IsNull(townState.Ledgers[(0x1234u, 273u)].UnitPriceOverride);

            // Re-set to 777 then clear with clear: true (200 OK)
            var setResp2 = await http.PostAsync("/api/v1/monarch/orders",
                new StringContent(JsonSerializer.Serialize(new
                {
                    actorGuid = monarchId,
                    townId = 1u,
                    action = "set_price",
                    vendorGuid = 0x1234u,
                    itemWcid = 273u,
                    unitPrice = 777,
                }), Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.OK, setResp2.StatusCode);
            Assert.AreEqual(777, townState.Ledgers[(0x1234u, 273u)].UnitPriceOverride);

            var flagClearResp = await http.PostAsync("/api/v1/monarch/orders",
                new StringContent(JsonSerializer.Serialize(new
                {
                    actorGuid = monarchId,
                    townId = 1u,
                    action = "set_price",
                    vendorGuid = 0x1234u,
                    itemWcid = 273u,
                    clear = true,
                }), Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.OK, flagClearResp.StatusCode);
            Assert.IsNull(townState.Ledgers[(0x1234u, 273u)].UnitPriceOverride);
        }

        [TestMethod]
        public void F16_StarterHearth_NullActorLocation_RejectsRangeBypass()
        {
            var hHolt = SiegeManager.EnsureTownEntitiesHydrated(1u);
            var hearth = DeployableManager.GetDeployable(hHolt.HearthGuid) as PublicCommonsStarterHearthDeployable;
            Assert.IsNotNull(hearth);
            Assert.IsNotNull(hearth.Location);

            var nullLocActor = CreateTestPlayer(AllocGuid(), 0xA9B40001u, 30f, 30f, 10f);
            nullLocActor.Location = null;
            nullLocActor.TryAddToInventory(CreateTestItem(IndustryManager.PyrealMoteWcid, WeenieType.Stackable, ItemType.Misc, "Pyreal Mote", stackSize: 1, maxStack: 100), out _, burdenCheck: false);

            Assert.IsFalse(IndustryManager.TryCraftStarterHearth(hearth, nullLocActor, "hearth_smelt_pyreal", out var msg));
            StringAssert.Contains(msg, "15 m");
            Assert.AreEqual(1, nullLocActor.GetNumInventoryItemsOfWCID(IndustryManager.PyrealMoteWcid));
            Assert.AreEqual(0, nullLocActor.GetNumInventoryItemsOfWCID(TownEconomyManager.PyrealWcid));
        }

        [TestMethod]
        public async Task F17_HeadlessDispatchLock_SerializesConcurrentFulfillOrder_WhenWorldInactive()
        {
            const string token = "test-gateway-concurrent-token";
            uint monarchId = AllocGuid();
            uint vassalId = AllocGuid();
            var vassal = CreateTestPlayer(vassalId, 0xA9B40001u, 32f, 32f, 10f, monarchId: monarchId, isMonarch: false);
            var collector = CreateTestCollector(0xA9B40001u, "Holtburg Collector");
            collector.Location = new Position(0xA9B40001u, 30f, 30f, 10f, 0, 0, 0, 1);
            CreateTestLandblock(vassal, collector);

            TownEconomyManager.SetTownOwner(1u, monarchId, "CONTROLLED");
            TownEconomyManager.SeedTownTill(1u, 10_000L);
            const uint trophyWcid = 51235u;
            TownEconomyManager.SetProcurementBountyOrder(1u, trophyWcid, "raw_hide", 500L, 10, monarchId);
            vassal.TryAddToInventory(CreateTestItem(trophyWcid, WeenieType.Stackable, ItemType.Misc, "Bounty Hide", stackSize: 2, maxStack: 50), out _, burdenCheck: false);

            AgentGatewayService.TokenOverride = token;
            AgentGatewayService.EnabledOverride = true;
            AgentGatewayService.TestActorResolver = id => id == vassalId ? vassal : null;
            int port = AgentGatewayService.Start(0);

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var payload = JsonSerializer.Serialize(new
            {
                actorGuid = vassalId,
                townId = 1u,
                action = "fulfill_order",
                itemWcid = trophyWcid,
                npcGuid = collector.Guid.Full,
            });

            var tasks = Enumerable.Range(0, 8)
                .Select(_ => http.PostAsync("/api/v1/monarch/orders", new StringContent(payload, Encoding.UTF8, "application/json")))
                .ToArray();
            var responses = await Task.WhenAll(tasks);

            int okCount = responses.Count(r => r.StatusCode == HttpStatusCode.OK);
            int rejectCount = responses.Count(r => r.StatusCode == HttpStatusCode.UnprocessableEntity);
            Assert.AreEqual(2, okCount);
            Assert.AreEqual(6, rejectCount);
            Assert.AreEqual(0, vassal.GetNumInventoryItemsOfWCID(trophyWcid));
            Assert.AreEqual(1_000, vassal.GetNumInventoryItemsOfWCID(TownEconomyManager.PyrealWcid));
            Assert.AreEqual(9_000L, TownEconomyManager.GetTownState(1u).Control.TreasuryPyreals);
        }
    }
}
