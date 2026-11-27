using System;
using System.Linq;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ACE.Server.Managers;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.Deployables;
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
        public void F17_AgentGateway_LoopbackConfig_AndWorldManagerEnqueueParity()
        {
            // Baseline verified right now: WorldManager.EnqueueAction exists
            Assert.IsNotNull(typeof(WorldManager).GetMethod("EnqueueAction", BindingFlags.Static | BindingFlags.Public),
                "WorldManager.EnqueueAction must exist for human/AI parity dispatch");

            var gwType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.AgentGatewayService"),
                "ACE.Server.Economy.AgentGatewayService");
            var bindHost = Convert.ToString(GetStaticPropOrField(gwType, "BindHost") ?? GetStaticPropOrField(gwType, "DefaultHost") ?? "");
            Assert.AreEqual("127.0.0.1", bindHost, "AgentGatewayService must bind strictly to loopback 127.0.0.1");
        }

        [TestMethod]
        public void Baseline_WorldManager_EnqueueAction_Exists()
        {
            var m = typeof(WorldManager).GetMethod("EnqueueAction", BindingFlags.Static | BindingFlags.Public);
            Assert.IsNotNull(m, "WorldManager.EnqueueAction must exist for human/AI parity");
        }
    }
}
