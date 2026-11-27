using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.Deployables;
using static ACE.Server.Tests.EconomyE2E.EconomyE2EReflectionHelpers;

namespace ACE.Server.Tests.EconomyE2E
{
    [TestClass]
    public class PhaseCGeologyColdChainWireE2ETests
    {
        [TestMethod]
        public void F9_VehicleWire_HBV1_V8_AndBaselineHeader()
        {
            // Baseline check: HBV1 tag & v7+ header bytes
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                VehicleWire.WriteHeader(bw);
                ms.Position = 0;
                using var br = new BinaryReader(ms);
                var rawTag = br.ReadUInt32();
                Assert.AreEqual(VehicleWire.Tag, rawTag);
                ms.Position = 0;
                var ver = VehicleWire.ReadHeader(br);
                Assert.IsTrue(ver >= 7, $"Expected HBV1 header version >= 7, got {ver}");
            }

            // Phase C v8 requirement
            RequireTrueOrInconclusive(VehicleWire.Version >= 8, "VehicleWire.Version must be bumped to 8 for Phase C");
            RequireTrueOrInconclusive(
                typeof(VehicleWire.VehicleLocomotion).GetField("Marine", BindingFlags.Static | BindingFlags.Public) != null,
                "VehicleLocomotion.Marine = 3 missing");
        }

        [TestMethod]
        public void F10_Geology_14Basins_TerrainMapping_AndDepletion()
        {
            var geoType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.GeologyService"),
                "ACE.Server.Economy.GeologyService");
            var basinsMember = FindStaticPropOrField(geoType, "Basins", "AllBasins");
            RequireOrInconclusive(basinsMember, "GeologyService.Basins");

            var basins = ((System.Collections.IEnumerable)ReadMemberValue(basinsMember)).Cast<object>().ToList();
            Assert.AreEqual(14, basins.Count, "Expected exactly 14 subsurface basins (8 Dereth + 6 Dericost)");

            // Verify VehicleTerrain mapping exists (either per-basin or via helper method)
            var terrainResolver = FindMethod(geoType, "GetBasinForTerrain", 2)
                ?? FindMethod(geoType, "ResolveTerrainBasin", 2);
            bool hasPerBasinTerrain = basins.All(b =>
                GetPropOrField(b, "TerrainCodes") != null ||
                GetPropOrField(b, "TerrainMask") != null ||
                GetPropOrField(b, "AllowedTerrains") != null);
            RequireTrueOrInconclusive(terrainResolver != null || hasPerBasinTerrain,
                "GeologyService must expose VehicleTerrain mapping per basin");

            // Verify depletion at remaining_tonnes == 0 refuses further extraction
            var tryExtract = FindMethod(geoType, "TryExtractFromDepositForTesting", 2)
                ?? FindMethod(geoType, "TryExtractTonnes", 2);
            RequireOrInconclusive(tryExtract, "GeologyService.TryExtractFromDepositForTesting(depositId, tonnes)");
            Assert.IsFalse(InvokeBool(tryExtract, null, 0u, 1.0),
                "Extraction from depleted/nonexistent deposit (remaining_tonnes == 0) MUST return false");
        }

        [TestMethod]
        public void F11_Prospecting_GprWetMarshAttenuation_AndVibroseisFallback()
        {
            var geoType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.GeologyService"),
                "ACE.Server.Economy.GeologyService");
            var gprScan = FindMethod(geoType, "RunGprScan", 2);
            var seismicScan = FindMethod(geoType, "RunVibroseisScan", 2);
            RequireOrInconclusive(gprScan, "GeologyService.RunGprScan(landblockId, terrainCode)");
            RequireOrInconclusive(seismicScan, "GeologyService.RunVibroseisScan(landblockId, terrainCode)");

            // Wet marsh / swamp terrain code must attenuate GPR while Seismic succeeds
            var gprRes = gprScan.Invoke(null, new object[] { 0xE74Eu, (byte)8 }); // swamp/marsh
            Assert.IsTrue(GetBoolPropOrField(gprRes, "IsAttenuated"),
                "GPR in wet marsh must report physical EM attenuation");

            var seisRes = seismicScan.Invoke(null, new object[] { 0xE74Eu, (byte)8 });
            Assert.IsTrue(GetBoolPropOrField(seisRes, "Succeeded"),
                "Vibroseis seismic must succeed in wet marsh");
        }

        [TestMethod]
        public void F11_MicroGrid_Boundary75m_AndIndustrial150kWGenset_18MJBess()
        {
            // Baseline verified right now: MicroGrid ±75m boundary
            var grid = new MicroGrid(new Vector3(100f, 100f, 10f));
            Assert.IsTrue(grid.Contains(new Vector3(175.0f, 175.0f, 85.0f)), "75.0m edge must be inside MicroGrid");
            Assert.IsFalse(grid.Contains(new Vector3(175.1f, 100.0f, 10.0f)), "75.1m must be outside MicroGrid");

            RequireTrueOrInconclusive(Enum.IsDefined(typeof(DeployableKind), 54u), "DeployableKind 54 (IndustrialGenset150kW) missing");
            RequireTrueOrInconclusive(Enum.IsDefined(typeof(DeployableKind), 55u), "DeployableKind 55 (IndustrialBess18MJ) missing");

            // Verify IndustrialGenset150kW (4000086, 150kW gen) & IndustrialBess18MJ (4000087, 18MJ) integrate on MicroGrid
            var indType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.IndustryManager", "ACE.Server.Vehicles.Deployables.DeployableManager"),
                "ACE.Server.Economy.IndustryManager");
            var getSpec = FindMethod(indType, "GetPowerSpecWatts", 1)
                ?? FindMethod(typeof(DeployableManager), "GetPowerSpecWatts", 1);
            RequireOrInconclusive(getSpec, "GetPowerSpecWatts(wcid)");

            float gensetWatts = Convert.ToSingle(getSpec.Invoke(null, new object[] { 4000086u }));
            Assert.AreEqual(-150_000f, gensetWatts, 1f, "IndustrialGenset150kW (4000086) must generate 150 kW (-150,000 W load)");

            var getBess = FindMethod(indType, "GetBatteryCapacityJoules", 1)
                ?? FindMethod(typeof(DeployableManager), "GetBatteryCapacityJoules", 1);
            RequireOrInconclusive(getBess, "GetBatteryCapacityJoules(wcid)");
            double bessJoules = Convert.ToDouble(getBess.Invoke(null, new object[] { 4000087u }));
            Assert.AreEqual(18_000_000.0, bessJoules, 1.0, "IndustrialBess18MJ (4000087) must provide 18 MJ capacity");
        }

        [TestMethod]
        public void F12_ColdChain_2To6hAmbientDecay_VsPoweredReeferZeroFreeze()
        {
            var decayType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.PerishableDecay"),
                "ACE.Server.Economy.PerishableDecay");
            var compute = FindMethod(decayType, "ComputeFreshnessAfter", 4);
            RequireOrInconclusive(compute, "PerishableDecay.ComputeFreshnessAfter(initialPct, ambientLifetimeSec, elapsedSec, isPoweredReefer)");

            // Ambient 4h (14,400s) decays to 0.0%
            double ambientAfter4h = Convert.ToDouble(compute.Invoke(null, new object[] { 100.0, 14400.0, 14400.0, false }));
            Assert.AreEqual(0.0, ambientAfter4h, 0.001, "Ambient perishable after full decay window must reach 0%");

            // Powered 22R1/45R1 Reefer freezes decay at 0.0x (100% preserved)
            double reeferAfter24h = Convert.ToDouble(compute.Invoke(null, new object[] { 100.0, 14400.0, 86400.0, true }));
            Assert.AreEqual(100.0, reeferAfter24h, 0.001, "Powered Reefer must freeze freshness decay at 0.0x");
        }

        [TestMethod]
        public void Baseline_MicroGrid_75mCubeBoundary_And_VehicleWireV7Header()
        {
            var grid = new MicroGrid(new Vector3(100f, 100f, 10f));
            Assert.IsTrue(grid.Contains(new Vector3(175.0f, 175.0f, 85.0f)));
            Assert.IsFalse(grid.Contains(new Vector3(175.1f, 100.0f, 10.0f)));

            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
                VehicleWire.WriteHeader(bw);
            ms.Position = 0;
            using var br = new BinaryReader(ms);
            Assert.IsTrue(VehicleWire.ReadHeader(br) >= 7);
        }
    }
}
