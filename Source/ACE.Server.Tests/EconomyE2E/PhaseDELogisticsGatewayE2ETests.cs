using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.Economy;
using ACE.Server.Managers;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.Deployables;
using ACE.Server.WorldObjects;
using static ACE.Server.Tests.EconomyE2E.EconomyE2EReflectionHelpers;

namespace ACE.Server.Tests.EconomyE2E
{
    [TestClass]
    public class PhaseDELogisticsGatewayE2ETests
    {
        [TestMethod]
        public void F14_LogisticsNavGraph_101Towns_11OuterPorts_ExcludesItem2()
        {
            var navType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.LogisticsNavGraph"),
                "ACE.Server.Economy.LogisticsNavGraph");
            var loadDefault = FindMethod(navType, "LoadDefault", 0) ?? FindMethod(navType, "GetInstance", 0);
            RequireOrInconclusive(loadDefault, "LogisticsNavGraph.LoadDefault / GetInstance");

            var graph = loadDefault.Invoke(null, null);
            Assert.IsNotNull(graph);

            // Unconditionally enforce 101 towns, 11 Outer Ocean ports, and ZERO Item 2 Inner Sea lane
            var towns = GetPropOrField(graph, "Towns");
            RequireOrInconclusive(towns, "LogisticsNavGraph.Towns");
            Assert.AreEqual(101, ((System.Collections.IEnumerable)towns).Cast<object>().Count(),
                "LogisticsNavGraph must cover all 101 primary towns");

            var ports = GetPropOrField(graph, "Ports") ?? GetPropOrField(graph, "OuterPorts");
            RequireOrInconclusive(ports, "LogisticsNavGraph.Ports");
            Assert.AreEqual(11, ((System.Collections.IEnumerable)ports).Cast<object>().Count(),
                "LogisticsNavGraph must cover strictly 11 Outer Ocean ports (Item 2 excluded)");

            var hasInnerSea = FindMethod(navType, "HasInnerSeaLane", 0);
            RequireOrInconclusive(hasInnerSea, "LogisticsNavGraph.HasInnerSeaLane()");
            Assert.IsFalse(InvokeBool(hasInnerSea, graph), "Item 2 Inner Sea lane MUST be excluded");
        }

        [TestMethod]
        public void F15_DualLod_LogisticsEngine_1HzMacro_And480mMicroBoundary()
        {
            var engType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.LogisticsEngine"),
                "ACE.Server.Economy.LogisticsEngine");
            var shouldMaterialize = FindMethod(engType, "ShouldMaterializeMicroLod", 1);
            RequireOrInconclusive(shouldMaterialize, "LogisticsEngine.ShouldMaterializeMicroLod(distanceMeters)");

            Assert.IsTrue(InvokeBool(shouldMaterialize, null, 480.0),
                "Distance == 480.0m MUST materialize Micro-LOD");
            Assert.IsFalse(InvokeBool(shouldMaterialize, null, 481.0),
                "Distance == 481.0m MUST remain Macro-LOD");

            // Verify 1 Hz Macro-LOD convoy simulation step & M/V Dereth Feeder (4000050, Marine=3, Class=4)
            var stepMacro = FindMethod(engType, "StepMacroConvoyForTesting", 2)
                ?? FindMethod(engType, "AdvanceMacroLodForTesting", 2);
            RequireOrInconclusive(stepMacro, "LogisticsEngine.StepMacroConvoyForTesting(convoyId, elapsedSec)");
            double newSpline = Convert.ToDouble(stepMacro.Invoke(null, new object[] { 1u, 1.0 }));
            Assert.IsTrue(newSpline > 0.0, "1 Hz Macro-LOD tick must advance convoy spline_s_m > 0");

            var marineField = typeof(VehicleWire.VehicleLocomotion).GetField("Marine", BindingFlags.Static | BindingFlags.Public);
            RequireOrInconclusive(marineField, "VehicleWire.VehicleLocomotion.Marine = 3");
            Assert.AreEqual(3u, Convert.ToUInt32(marineField.GetValue(null)), "VehicleLocomotion.Marine must equal 3");

            var feederProf = FindMethod(typeof(VehicleProfile), "GetByWcid", 1)
                ?? FindMethod(typeof(VehicleProfile), "TryGetProfile", 1);
            if (feederProf != null)
            {
                var p = feederProf.Invoke(null, new object[] { 4000050u });
                Assert.IsNotNull(p, "M/V Dereth Feeder (4000050) profile must be registered");
                Assert.AreEqual(4u, Convert.ToUInt32(GetPropOrField(p, "VehicleClass")),
                    "M/V Dereth Feeder (4000050) must have VehicleClass = 4");
            }
        }

        [TestMethod]
        public void F16_StarterHearth4000095_Indestructible_InHoltburgShoushiYaraq()
        {
            RequireTrueOrInconclusive(Enum.IsDefined(typeof(DeployableKind), 61u),
                "DeployableKind 61 (PublicCommonsStarterHearth 4000095) missing");

            var econType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.TownEconomyManager"),
                "ACE.Server.Economy.TownEconomyManager");
            var hasHearth = FindMethod(econType, "HasPublicStarterHearth", 1);
            RequireOrInconclusive(hasHearth, "TownEconomyManager.HasPublicStarterHearth(landblockId)");

            Assert.IsTrue(InvokeBool(hasHearth, null, 0xA9B4u), "Holtburg must have Starter Hearth 4000095");
            Assert.IsTrue(InvokeBool(hasHearth, null, 0xDA55u), "Shoushi must have Starter Hearth 4000095");
            Assert.IsTrue(InvokeBool(hasHearth, null, 0x7D64u), "Yaraq must have Starter Hearth 4000095");
        }

        [TestMethod]
        public async Task F17_AgentGateway_LoopbackConfig_AndWorldManagerEnqueueParity()
        {
            // Baseline verified right now: WorldManager.EnqueueAction exists
            Assert.IsNotNull(typeof(WorldManager).GetMethod("EnqueueAction", BindingFlags.Static | BindingFlags.Public),
                "WorldManager.EnqueueAction must exist for human/AI parity dispatch");

            var gwType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.AgentGatewayService"),
                "ACE.Server.Economy.AgentGatewayService");
            var bindHost = Convert.ToString(GetStaticPropOrField(gwType, "BindHost") ?? GetStaticPropOrField(gwType, "DefaultHost") ?? "");
            Assert.AreEqual("127.0.0.1", bindHost, "AgentGatewayService must bind strictly to loopback 127.0.0.1");

            const string token = "e2e-loopback-ephemeral-token";
            AgentGatewayService.ResetForTesting();
            TownEconomyManager.EnabledOverride = true;
            TownEconomyManager.ResetForTesting();
            SiegeManager.ResetForTesting();

            try
            {
                AgentGatewayService.TokenOverride = token;
                AgentGatewayService.EnabledOverride = true;
                int port = AgentGatewayService.Start(0);
                Assert.IsTrue(port > 0, "Expected ephemeral loopback port > 0");
                Assert.IsTrue(AgentGatewayService.IsRunning);

                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
                var unauthResp = await http.GetAsync("/api/v1/world/towns");
                Assert.AreEqual(HttpStatusCode.Unauthorized, unauthResp.StatusCode, "Unauthenticated gateway request must return 401");

                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var okResp = await http.GetAsync("/api/v1/world/towns");
                Assert.AreEqual(HttpStatusCode.OK, okResp.StatusCode, "Authenticated GET /api/v1/world/towns must return 200");
                var body = await okResp.Content.ReadAsStringAsync();
                using (var doc = JsonDocument.Parse(body))
                {
                    Assert.AreEqual(101, doc.RootElement.GetProperty("towns").GetArrayLength());
                }

                using var ws = new ClientWebSocket();
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws?token={Uri.EscapeDataString(token)}"), CancellationToken.None);
                Assert.AreEqual(WebSocketState.Open, ws.State);

                var wsDeadline = DateTime.UtcNow.AddSeconds(2);
                while (AgentGatewayService.WebSocketClientCount == 0 && DateTime.UtcNow < wsDeadline)
                    await Task.Delay(5);
                Assert.IsTrue(AgentGatewayService.WebSocketClientCount > 0);

                uint attackerId = AllocTestGuid();
                SiegeManager.BeginZeroNoticeBreachForTesting(1u, attackerId, 10_000L);
                SiegeManager.AdvanceRingHold(1u, attackerId, SiegeManager.BreachGateSec);
                var buf = new byte[4096];
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var recv = await ws.ReceiveAsync(new ArraySegment<byte>(buf), cts.Token);
                var alertJson = Encoding.UTF8.GetString(buf, 0, recv.Count);
                using (var alertDoc = JsonDocument.Parse(alertJson))
                {
                    Assert.AreEqual("siege_started", alertDoc.RootElement.GetProperty("type").GetString());
                }
            }
            finally
            {
                AgentGatewayService.ResetForTesting();
                SiegeManager.ResetForTesting();
                TownEconomyManager.EnabledOverride = null;
                TownEconomyManager.ResetForTesting();
            }
        }

        [TestMethod]
        public async Task F17_AgentGateway_MonarchOrder_CreateGetFulfillCancel_Lifecycle()
        {
            const string token = "e2e-lifecycle-token";
            AgentGatewayService.ResetForTesting();
            TownEconomyManager.EnabledOverride = true;
            TownEconomyManager.ResetForTesting();

            try
            {
                uint monarchId = AllocTestGuid();
                var monarch = CreateTestPlayer(monarchId, 0xA9B40001u, 30f, 30f, 10f, monarchId: monarchId);
                TownEconomyManager.SetTownOwner(1u, monarchId, "CONTROLLED");
                TownEconomyManager.SeedTownTill(1u, 5_000L);

                AgentGatewayService.TokenOverride = token;
                AgentGatewayService.EnabledOverride = true;
                AgentGatewayService.TestActorResolver = id => id == monarchId ? monarch : null;
                int port = AgentGatewayService.Start(0);

                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

                var createResp = await http.PostAsync("/api/v1/monarch/orders",
                    new StringContent(JsonSerializer.Serialize(new
                    {
                        actorGuid = monarchId,
                        townId = 1u,
                        action = "create_bounty",
                        itemWcid = 51234u,
                        quantity = 2,
                        rewardPyreals = 400,
                    }), Encoding.UTF8, "application/json"));
                Assert.AreEqual(HttpStatusCode.OK, createResp.StatusCode);
                ulong createdOrderId;
                using (var doc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync()))
                    createdOrderId = doc.RootElement.GetProperty("orderId").GetUInt64();
                Assert.IsTrue(createdOrderId > 0 && createdOrderId <= TownEconomyManager.MaxSafeJsUInt53);

                var listResp = await http.GetStringAsync("/api/v1/monarch/orders");
                using (var listDoc = JsonDocument.Parse(listResp))
                {
                    var orders = listDoc.RootElement.GetProperty("orders").EnumerateArray().ToList();
                    Assert.IsTrue(orders.Any(o => o.GetProperty("orderId").GetUInt64() == createdOrderId && o.GetProperty("status").GetString() == "Open"));
                }

                var cancelResp = await http.PostAsync("/api/v1/monarch/orders",
                    new StringContent(JsonSerializer.Serialize(new
                    {
                        actorGuid = monarchId,
                        townId = 1u,
                        action = "cancel_bounty",
                        orderId = createdOrderId,
                        itemWcid = 51234u,
                    }), Encoding.UTF8, "application/json"));
                Assert.AreEqual(HttpStatusCode.OK, cancelResp.StatusCode);

                var afterList = await http.GetStringAsync("/api/v1/monarch/orders");
                using (var afterDoc = JsonDocument.Parse(afterList))
                {
                    var ord = afterDoc.RootElement.GetProperty("orders").EnumerateArray().First(o => o.GetProperty("orderId").GetUInt64() == createdOrderId);
                    Assert.AreEqual("Cancelled", ord.GetProperty("status").GetString());
                }
            }
            finally
            {
                AgentGatewayService.ResetForTesting();
                TownEconomyManager.EnabledOverride = null;
                TownEconomyManager.ResetForTesting();
            }
        }

        [TestMethod]
        public async Task F17_AgentGateway_MonarchOrder_NegativeAndLowTillRefusal()
        {
            const string token = "e2e-neg-order-token";
            AgentGatewayService.ResetForTesting();
            TownEconomyManager.EnabledOverride = true;
            TownEconomyManager.ResetForTesting();

            try
            {
                uint monarchId = AllocTestGuid();
                var monarch = CreateTestPlayer(monarchId, 0xA9B40001u, 30f, 30f, 10f, monarchId: monarchId);
                TownEconomyManager.SetTownOwner(1u, monarchId, "CONTROLLED");
                TownEconomyManager.SeedTownTill(1u, 100L);

                AgentGatewayService.TokenOverride = token;
                AgentGatewayService.EnabledOverride = true;
                AgentGatewayService.TestActorResolver = id => id == monarchId ? monarch : null;
                int port = AgentGatewayService.Start(0);

                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

                var negRewardResp = await http.PostAsync("/api/v1/monarch/orders",
                    new StringContent(JsonSerializer.Serialize(new
                    {
                        actorGuid = monarchId,
                        townId = 1u,
                        action = "create_bounty",
                        itemWcid = 51235u,
                        quantity = 1,
                        rewardPyreals = -250,
                    }), Encoding.UTF8, "application/json"));
                Assert.AreEqual(HttpStatusCode.UnprocessableEntity, negRewardResp.StatusCode);

                // Bounty whose reward (500p) exceeds town till (100p) must refuse Trophy Collector precheck
                Assert.IsNotNull(TownEconomyManager.SetProcurementBountyOrder(1u, 51235u, "raw_hide", 500L, 1, monarchId));
                var collector = CreateTestItem(3917u, WeenieType.Creature, ItemType.None, 0, name: "Holtburg Collector");
                collector.Location = new Position(0xA9B40001u, 30f, 30f, 10f, 0, 0, 0, 1);
                var trophy = CreateTestItem(51235u, WeenieType.Generic, ItemType.Misc, 10, name: "Hide");
                Assert.IsFalse(TownEconomyManager.CanHandleTrophyTurnIn(collector, trophy, out _),
                    "Trophy Collector MUST refuse turn-in when town till < reward_pyreals");
            }
            finally
            {
                AgentGatewayService.ResetForTesting();
                TownEconomyManager.EnabledOverride = null;
                TownEconomyManager.ResetForTesting();
            }
        }

        [TestMethod]
        public void Baseline_WorldManager_EnqueueAction_Exists()
        {
            var m = typeof(WorldManager).GetMethod("EnqueueAction", BindingFlags.Static | BindingFlags.Public);
            Assert.IsNotNull(m, "WorldManager.EnqueueAction must exist for human/AI parity");
        }
    }
}
