using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.AirDefense;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests.Vehicles
{
    [TestClass]
    public class AirDefenseRadarTests
    {
        [ClassInitialize]
        public static void SetUp(TestContext context)
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        }

        [TestInitialize]
        public void TestInit()
        {
            AirDefenseManager.ClearStations();
            RadarIff.ResetPolicies();
        }

        [TestCleanup]
        public void TestClean()
        {
            AirDefenseManager.ClearStations();
            RadarIff.ResetPolicies();
        }

        #region Helpers

        private static Player CreateTestPlayer(uint guid, double x, double y, double z, uint monarchId = 0, string monarchName = null)
        {
            var player = (Player)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Player));
            typeof(WorldObject).GetField("<Guid>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new ObjectGuid(guid));
            var biota = new ACE.Entity.Models.Biota
            {
                Id = guid,
                PropertiesPosition = new Dictionary<PositionType, PropertiesPosition>()
            };
            typeof(WorldObject).GetField("<Biota>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, biota);
            typeof(WorldObject).GetField("ephemeralPositions", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("positionCache", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("BiotaDatabaseLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(player, new System.Threading.ReaderWriterLockSlim());

            if (monarchId != 0)
                player.MonarchId = monarchId;

            player.Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity);
            return player;
        }

        private static Vehicle CreateTestJeep(uint guid, double x = 1000.0, double y = 2000.0, double z = 100.0)
        {
            var p = VehicleProfile.JeepMb();
            var w = Vehicle.BuildWeenie(p);
            var v = new Vehicle(w, new ObjectGuid(guid), p);
            v.Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity);
            v.State.X = x;
            v.State.Y = y;
            v.State.Z = z;
            return v;
        }

        private static Vehicle CreateTestCargoVehicle(uint guid, double x = 1000.0, double y = 2000.0, double z = 100.0)
        {
            var p = VehicleProfile.JeepMb();
            p.CargoWcid = 4_000_002;
            p.Parts.Add(new VehiclePartDef { Offset = new Vector3(0.0f, -1.05f, 0.90f) });
            p.PartRoles.Add(VehiclePartRole.Cargo);
            var w = Vehicle.BuildWeenie(p);
            var v = new Vehicle(w, new ObjectGuid(guid), p);
            v.Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity);
            v.State.X = x;
            v.State.Y = y;
            v.State.Z = z;
            v.CargoLoaded = true;
            return v;
        }

        private static Vehicle CreateTestAircraft(uint guid, double x = 1000.0, double y = 2000.0, double z = 100.0)
        {
            var p = VehicleProfile.HellcatDemo();
            var w = Vehicle.BuildWeenie(p);
            var v = new Vehicle(w, new ObjectGuid(guid), p);
            v.Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity);
            v.State.X = x;
            v.State.Y = y;
            v.State.Z = z;
            return v;
        }

        #endregion

        #region Feature 33: Earth Sagitta & Terrain Line-of-Sight Tests

        [TestMethod]
        public void SagittaFormula_MidpointAt16kmMatchesTheory()
        {
            // At 16,000m of a 32,000m chord, sagitta drop is (16000 * 16000) / (2 * 6,371,000) = 20.091037m
            float drop = VehicleTerrain.ComputeEarthSagittaDrop(16000f, 32000f);
            Assert.AreEqual(20.091f, drop, 0.05f, "Midpoint sagitta drop at 16 km of 32 km must match 20.091 m");
        }

        [TestMethod]
        public void SagittaFormula_BoundaryAndZeroCases()
        {
            Assert.AreEqual(0.0f, VehicleTerrain.ComputeEarthSagittaDrop(0f, 32000f), "Sagitta at start s=0 must be 0");
            Assert.AreEqual(0.0f, VehicleTerrain.ComputeEarthSagittaDrop(32000f, 32000f), "Sagitta at end s=d must be 0");
            Assert.AreEqual(0.0f, VehicleTerrain.ComputeEarthSagittaDrop(-100f, 32000f), "Sagitta for negative s must be 0");
            Assert.AreEqual(0.0f, VehicleTerrain.ComputeEarthSagittaDrop(35000f, 32000f), "Sagitta for s > d must be 0");
            Assert.AreEqual(0.0f, VehicleTerrain.ComputeEarthSagittaDrop(100f, 0f), "Sagitta for d <= 0 must be 0");
            Assert.AreEqual(0.0f, VehicleTerrain.ComputeEarthSagittaDrop(100f, -500f), "Sagitta for negative d must be 0");

            // Symmetry check: s vs (d - s)
            float dropA = VehicleTerrain.ComputeEarthSagittaDrop(8000f, 32000f);
            float dropB = VehicleTerrain.ComputeEarthSagittaDrop(24000f, 32000f);
            Assert.AreEqual(dropA, dropB, 0.0001f, "Sagitta drop must be symmetric about chord midpoint");
        }

        [TestMethod]
        public void TerrainLOS_FlatTerrainClear()
        {
            // Radar at (0, 0, 0), mast = 3.1m. Target at (0, 10000, 100), beacon = 1.2m. Flat terrain at 0m.
            bool clear = VehicleTerrain.RadarLosClear(
                0, 0, 0,
                0, 10000, 100,
                mastHeight: 3.1f,
                targetBeaconHeight: 1.2f,
                stepM: 250f,
                terrainLookup: (x, y) => 0.0f);

            Assert.IsTrue(clear, "Sightline over flat terrain at 100m target elevation should be clear");
        }

        [TestMethod]
        public void TerrainLOS_MountainRidgeOcclusion()
        {
            // Radar at (0, 0, 10), mast = 3.1m -> ray starts at 13.1m.
            // Target at (0, 10000, 125), beacon = 1.2m -> ray ends at 126.2m.
            // Midpoint chord elevation without sagitta: ~69.65m.
            // Ridge at 5,000m (midpoint) rises to 250m.
            bool clear = VehicleTerrain.RadarLosClear(
                0, 0, 10,
                0, 10000, 125,
                mastHeight: 3.1f,
                targetBeaconHeight: 1.2f,
                stepM: 250f,
                terrainLookup: (x, y) => (y >= 4900 && y <= 5100) ? 250.0f : 0.0f);

            Assert.IsFalse(clear, "250m mountain ridge should occlude ~70m sightline");
        }

        [TestMethod]
        public void TerrainLOS_MountainRidgeClearing()
        {
            // Target climbs to 850m elevation. Ridge at 400m at 8,000m of 16,000m chord.
            bool clear = VehicleTerrain.RadarLosClear(
                0, 0, 10,
                0, 16000, 850,
                mastHeight: 3.1f,
                targetBeaconHeight: 1.2f,
                stepM: 250f,
                terrainLookup: (x, y) => (y >= 7800 && y <= 8200) ? 400.0f : 0.0f);

            Assert.IsTrue(clear, "Target at 850m altitude should clear 400m ridge");
        }

        [TestMethod]
        public void TerrainLOS_CurvatureMasksLowTargetOverFlatHorizon()
        {
            // Radar at 0m elevation (mast = 3.1m).
            // Low target at 32,000m at 15m elevation (beacon = 1.2m -> 16.2m).
            // At midpoint s = 16,000m: chordZ = 3.1 + 0.5 * (16.2 - 3.1) = 9.65m.
            // Sagitta drop = 20.091m.
            // rayZ = 9.65 - 20.091 = -10.441m.
            // Flat terrain is at 0.0m. Since terrain (0.0m) > rayZ (-10.44m), ray is occluded by Earth curvature horizon.
            bool clear = VehicleTerrain.RadarLosClear(
                0, 0, 0,
                0, 32000, 15,
                mastHeight: 3.1f,
                targetBeaconHeight: 1.2f,
                stepM: 250f,
                terrainLookup: (x, y) => 0.0f);

            Assert.IsFalse(clear, "Low target at 32km at 15m AGL should be masked by planetary curvature horizon drop");
        }

        [TestMethod]
        public void TerrainLOS_ZeroDistanceDirectlyOverhead()
        {
            // Zero horizontal distance: target directly overhead
            bool clear = VehicleTerrain.RadarLosClear(
                100, 200, 0,
                100, 200, 500,
                mastHeight: 3.1f,
                targetBeaconHeight: 1.2f,
                stepM: 250f,
                terrainLookup: (x, y) => 0.0f);

            Assert.IsTrue(clear, "Target directly overhead with zero horizontal distance should not throw or divide by zero");
        }

        #endregion

        #region Feature 32: Autonomous Air Target Detection Tests

        [TestMethod]
        public void Detection_LocomotionFilter_ExcludesGroundVehicles()
        {
            var radarPos = new Vector3(1000f, 2000f, 100f);
            var groundJeep = CreateTestJeep(0x70000001, 1000.0, 3000.0, 150.0);
            var airPlane = CreateTestAircraft(0x70000002, 1000.0, 3000.0, 150.0);

            // Ground vehicle rejected
            bool groundDetected = AirDefenseManager.IsTargetDetected(
                radarPos, groundJeep, out _, out _, out _, (x, y) => 100f);
            Assert.IsFalse(groundDetected, "Ground vehicle (Locomotion == 2) must be excluded from air radar detection");

            // Air vehicle accepted
            bool airDetected = AirDefenseManager.IsTargetDetected(
                radarPos, airPlane, out var rangeM, out var aglM, out var bearingRad, (x, y) => 100f);
            Assert.IsTrue(airDetected, "Airborne vehicle (Locomotion == 1) within range and ceiling must be detected");
            Assert.AreEqual(1000f, rangeM, 1.0f);
            Assert.AreEqual(50f, aglM, 1.0f);
        }

        [TestMethod]
        public void Detection_RangeGateBoundaries()
        {
            var radarPos = new Vector3(0f, 0f, 100f);

            // Inside 32,187m
            bool inside = AirDefenseManager.IsTargetDetectedPure(
                radarPos, new Vector3(0f, 32187.0f, 500f), altitudeAgl: 100f, locomotion: VehicleLocomotion.Air, (x, y) => 0f);
            Assert.IsTrue(inside, "Target exactly at 32,187.0 m should be detected");

            // Outside 32,187m
            bool outside = AirDefenseManager.IsTargetDetectedPure(
                radarPos, new Vector3(0f, 32187.5f, 500f), altitudeAgl: 100f, locomotion: VehicleLocomotion.Air, (x, y) => 0f);
            Assert.IsFalse(outside, "Target at 32,187.5 m should be excluded by range gate");
        }

        [TestMethod]
        public void Detection_AltitudeAglGateBoundaries()
        {
            var radarPos = new Vector3(0f, 0f, 100f);
            var targetPos = new Vector3(0f, 5000f, 100f);

            // Floor boundary: 8.0m detected, 7.9m excluded
            bool atFloor = AirDefenseManager.IsTargetDetectedPure(radarPos, targetPos, 8.0f, VehicleLocomotion.Air, (x, y) => 0f);
            Assert.IsTrue(atFloor, "Target at 8.0m AGL floor boundary should be detected");

            bool belowFloor = AirDefenseManager.IsTargetDetectedPure(radarPos, targetPos, 7.9f, VehicleLocomotion.Air, (x, y) => 0f);
            Assert.IsFalse(belowFloor, "Target at 7.9m AGL below floor boundary should be excluded");

            // Ceiling boundary: 1,550.0m detected, 1,550.5m excluded
            bool atCeiling = AirDefenseManager.IsTargetDetectedPure(radarPos, targetPos, 1550.0f, VehicleLocomotion.Air, (x, y) => 0f);
            Assert.IsTrue(atCeiling, "Target at 1,550.0m AGL ceiling boundary should be detected");

            bool aboveCeiling = AirDefenseManager.IsTargetDetectedPure(radarPos, targetPos, 1550.5f, VehicleLocomotion.Air, (x, y) => 0f);
            Assert.IsFalse(aboveCeiling, "Target at 1,550.5m AGL above ceiling boundary should be excluded");
        }

        [TestMethod]
        public void Detection_BearingCalculation_NormalizesToCircle()
        {
            var radarPos = new Vector3(0f, 0f, 100f);

            // North (+Y): dx=0, dy>0 -> bearing = 0 rad
            var planeNorth = CreateTestAircraft(0x70000003, 0.0, 1000.0, 200.0);
            AirDefenseManager.IsTargetDetected(radarPos, planeNorth, out _, out _, out var bearingNorth, (x, y) => 100f);
            Assert.AreEqual(0.0f, bearingNorth, 0.01f, "Due North bearing should be 0 radians");

            // East (+X): dx>0, dy=0 -> bearing = PI/2 rad (~1.5708)
            var planeEast = CreateTestAircraft(0x70000004, 1000.0, 0.0, 200.0);
            AirDefenseManager.IsTargetDetected(radarPos, planeEast, out _, out _, out var bearingEast, (x, y) => 100f);
            Assert.AreEqual(MathF.PI / 2.0f, bearingEast, 0.01f, "Due East bearing should be PI/2 radians");

            // South (-Y): dx=0, dy<0 -> bearing = PI rad (~3.1416)
            var planeSouth = CreateTestAircraft(0x70000005, 0.0, -1000.0, 200.0);
            AirDefenseManager.IsTargetDetected(radarPos, planeSouth, out _, out _, out var bearingSouth, (x, y) => 100f);
            Assert.AreEqual(MathF.PI, bearingSouth, 0.01f, "Due South bearing should be PI radians");

            // West (-X): dx<0, dy=0 -> bearing = 3*PI/2 rad (~4.7124)
            var planeWest = CreateTestAircraft(0x70000006, -1000.0, 0.0, 200.0);
            AirDefenseManager.IsTargetDetected(radarPos, planeWest, out _, out _, out var bearingWest, (x, y) => 100f);
            Assert.AreEqual(3.0f * MathF.PI / 2.0f, bearingWest, 0.01f, "Due West bearing should be 3*PI/2 radians");
        }

        #endregion

        #region Feature 34: Monarch & Guild IFF Resolution Tests

        [TestMethod]
        public void IFF_DeployerSelf_ReturnsFriendly()
        {
            uint deployerGuid = 0x10000001;
            var standing = RadarIff.ResolveStanding(
                targetPilotGuid: deployerGuid,
                targetMonarchId: 9999,
                targetMonarchName: "EnemyGuild",
                targetFellowshipId: 10,
                deployerGuid: deployerGuid,
                deployerMonarchId: 8888,
                deployerFellowshipId: 20);

            Assert.AreEqual(IffStanding.Friendly, standing, "Deployer piloting aircraft must always resolve as Friendly");
        }

        [TestMethod]
        public void IFF_SameMonarchId_ReturnsFriendly()
        {
            var standing = RadarIff.ResolveStanding(
                targetPilotGuid: 0x10000002,
                targetMonarchId: 5000,
                targetMonarchName: "RoyalGuard",
                targetFellowshipId: null,
                deployerGuid: 0x10000001,
                deployerMonarchId: 5000,
                deployerFellowshipId: null);

            Assert.AreEqual(IffStanding.Friendly, standing, "Same MonarchId must automatically resolve as Friendly");
        }

        [TestMethod]
        public void IFF_SameFellowship_ReturnsFriendly()
        {
            var standing = RadarIff.ResolveStanding(
                targetPilotGuid: 0x10000002,
                targetMonarchId: 6000,
                targetMonarchName: "ForeignGuild",
                targetFellowshipId: 12345,
                deployerGuid: 0x10000001,
                deployerMonarchId: 7000,
                deployerFellowshipId: 12345);

            Assert.AreEqual(IffStanding.Friendly, standing, "Same Fellowship must resolve as Friendly even with different monarchs");
        }

        [TestMethod]
        public void IFF_GuildPolicy_MonarchIdMapping()
        {
            var policy = new GuildRadarPolicy();
            policy.SetStanding(7777u, IffStanding.Neutral);
            policy.SetStanding(8888u, IffStanding.Friendly);

            var standingNeutral = RadarIff.ResolveStanding(
                targetPilotGuid: 0x10000002, targetMonarchId: 7777u, targetMonarchName: null, targetFellowshipId: null,
                deployerGuid: 0x10000001, deployerMonarchId: 1000u, deployerFellowshipId: null, policy: policy);
            Assert.AreEqual(IffStanding.Neutral, standingNeutral, "Monarch 7777 should resolve as Neutral via policy");

            var standingFriendly = RadarIff.ResolveStanding(
                targetPilotGuid: 0x10000003, targetMonarchId: 8888u, targetMonarchName: null, targetFellowshipId: null,
                deployerGuid: 0x10000001, deployerMonarchId: 1000u, deployerFellowshipId: null, policy: policy);
            Assert.AreEqual(IffStanding.Friendly, standingFriendly, "Monarch 8888 should resolve as Friendly via policy");
        }

        [TestMethod]
        public void IFF_GuildPolicy_MonarchNameMapping_CaseInsensitive()
        {
            var policy = new GuildRadarPolicy();
            policy.SetStanding("ShadowClan", IffStanding.Neutral);

            // Test lowercase
            var standingLower = RadarIff.ResolveStanding(
                targetPilotGuid: 0x10000002, targetMonarchId: 9999u, targetMonarchName: "shadowclan", targetFellowshipId: null,
                deployerGuid: 0x10000001, deployerMonarchId: 1000u, deployerFellowshipId: null, policy: policy);
            Assert.AreEqual(IffStanding.Neutral, standingLower, "Lowercase guild name should match case-insensitively");

            // Test uppercase
            var standingUpper = RadarIff.ResolveStanding(
                targetPilotGuid: 0x10000002, targetMonarchId: 9999u, targetMonarchName: "SHADOWCLAN", targetFellowshipId: null,
                deployerGuid: 0x10000001, deployerMonarchId: 1000u, deployerFellowshipId: null, policy: policy);
            Assert.AreEqual(IffStanding.Neutral, standingUpper, "Uppercase guild name should match case-insensitively");
        }

        [TestMethod]
        public void IFF_UnlistedMonarch_DefaultsToHostile()
        {
            var policy = new GuildRadarPolicy();
            policy.SetStanding(1234u, IffStanding.Friendly);

            var standing = RadarIff.ResolveStanding(
                targetPilotGuid: 0x10000002, targetMonarchId: 9999u, targetMonarchName: "UnknownEmpire", targetFellowshipId: null,
                deployerGuid: 0x10000001, deployerMonarchId: 1000u, deployerFellowshipId: null, policy: policy);

            Assert.AreEqual(IffStanding.Hostile, standing, "Unlisted foreign monarch must default to Hostile");
        }

        [TestMethod]
        public void IFF_UnpilotedVehicle_DefaultsToHostile()
        {
            var policy = new GuildRadarPolicy { DefaultStanding = IffStanding.Hostile };
            var standing = RadarIff.ResolveStanding(
                targetPilotGuid: 0, targetMonarchId: null, targetMonarchName: null, targetFellowshipId: null,
                deployerGuid: 0x10000001, deployerMonarchId: 1000u, deployerFellowshipId: null, policy: policy);

            Assert.AreEqual(IffStanding.Hostile, standing, "Unpiloted/derelict vehicle (pilotGuid == 0) must default to Hostile");
        }

        #endregion

        #region Feature 35: Turret Sensor Bus & S2C Contacts Tests

        [TestMethod]
        public void WirePacking_AirTrackToWire_Matches18ByteLayout()
        {
            var radarPos = new Vector3(1000f, 2000f, 100f);
            var track = new AirTrack
            {
                RadarGuid = 0x50000001,
                VehicleGuid = 0x70000010,
                PilotGuid = 0x10000002,
                Standing = IffStanding.Hostile,
                WorldPos = new Vector3(1500f, 2800f, 350f),
                WorldVel = new Vector3(20f, 0f, 0f), // East heading
                AltitudeAglM = 250f,
                RangeM = 943.398f,
                BearingRad = 0.558f,
                ConsecutiveHits = 5,
                LastSeenUtc = DateTime.UtcNow
            };

            var wire = track.ToWire(radarPos);

            Assert.AreEqual(0x70000010u, wire.VehicleGuid);
            Assert.AreEqual(500f, wire.DxM, 0.01f);
            Assert.AreEqual(800f, wire.DyM, 0.01f);
            Assert.AreEqual(250, (int)wire.AltAglM);
            Assert.AreEqual((byte)IffStanding.Hostile, wire.Standing);
            Assert.AreEqual(20, (int)wire.SpeedMpsU8);
            // East heading: atan2(20, 0) = PI/2 rad -> (PI/2 / 2*PI) * 255 = 64
            Assert.AreEqual(64, (int)wire.HeadingU8, 1);
            Assert.AreEqual(0, (int)wire.Flags);
        }

        [TestMethod]
        public void TurretSensorBus_Acquire_Update_ConsecutiveHits()
        {
            var sensor = new AirDefenseSensor(0x50000001, new Vector3(0f, 0f, 0f));
            var acquiredList = new List<AirTrack>();
            var updatedList = new List<AirTrack>();

            sensor.TrackAcquired += (s, t) => acquiredList.Add(t);
            sensor.TrackUpdated += (s, t) => updatedList.Add(t);

            var time0 = DateTime.UtcNow;
            var candidate = new AirTrackCandidate
            {
                VehicleGuid = 0x70000020,
                PilotGuid = 0x10000002,
                Standing = IffStanding.Hostile,
                WorldPos = new Vector3(100f, 200f, 50f),
                WorldVel = new Vector3(10f, 0f, 0f),
                AltitudeAglM = 50f,
                RangeM = 223.6f,
                BearingRad = 0.46f,
            };

            // 1st sweep: Acquired
            sensor.ProcessSweep(new[] { candidate }, time0);
            Assert.AreEqual(1, sensor.ActiveTrackCount);
            Assert.AreEqual(1, acquiredList.Count);
            Assert.AreEqual(0, updatedList.Count);
            Assert.IsTrue(sensor.TryGetTrack(0x70000020, out var t1));
            Assert.AreEqual(1, t1.ConsecutiveHits);

            // 2nd sweep: Updated
            var time1 = time0.AddSeconds(1.0);
            sensor.ProcessSweep(new[] { candidate }, time1);
            Assert.AreEqual(1, sensor.ActiveTrackCount);
            Assert.AreEqual(1, acquiredList.Count);
            Assert.AreEqual(1, updatedList.Count);
            Assert.IsTrue(sensor.TryGetTrack(0x70000020, out var t2));
            Assert.AreEqual(2, t2.ConsecutiveHits);
        }

        [TestMethod]
        public void TurretSensorBus_PrunesLostTracksAfterTimeout()
        {
            var sensor = new AirDefenseSensor(0x50000001, new Vector3(0f, 0f, 0f))
            {
                TrackTimeout = TimeSpan.FromSeconds(3.0)
            };
            var lostList = new List<uint>();
            sensor.TrackLost += (s, guid) => lostList.Add(guid);

            var time0 = DateTime.UtcNow;
            var candidate = new AirTrackCandidate
            {
                VehicleGuid = 0x70000030,
                Standing = IffStanding.Hostile,
                WorldPos = new Vector3(500f, 500f, 100f),
            };

            // Initial detection
            sensor.ProcessSweep(new[] { candidate }, time0);
            Assert.AreEqual(1, sensor.ActiveTrackCount);

            // Sweep after 1.5s (no detection, but within 3s timeout) -> NOT pruned
            sensor.ProcessSweep(Array.Empty<AirTrackCandidate>(), time0.AddSeconds(1.5));
            Assert.AreEqual(1, sensor.ActiveTrackCount, "Track should remain within 3.0s timeout");
            Assert.AreEqual(0, lostList.Count);

            // Sweep after 3.1s (exceeds 3.0s timeout) -> Pruned
            sensor.ProcessSweep(Array.Empty<AirTrackCandidate>(), time0.AddSeconds(3.1));
            Assert.AreEqual(0, sensor.ActiveTrackCount, "Track must be pruned after 3.0s timeout");
            Assert.AreEqual(1, lostList.Count);
            Assert.AreEqual(0x70000030u, lostList[0]);
        }

        [TestMethod]
        public void TurretSensorBus_HostileQueriesAndNearestHostile()
        {
            var sensor = new AirDefenseSensor(0x50000001, new Vector3(0f, 0f, 0f));
            var time0 = DateTime.UtcNow;

            var candidates = new[]
            {
                new AirTrackCandidate { VehicleGuid = 1, Standing = IffStanding.Friendly, WorldPos = new Vector3(100f, 0f, 0f) },
                new AirTrackCandidate { VehicleGuid = 2, Standing = IffStanding.Hostile, WorldPos = new Vector3(1000f, 0f, 0f) },
                new AirTrackCandidate { VehicleGuid = 3, Standing = IffStanding.Hostile, WorldPos = new Vector3(500f, 0f, 0f) },
                new AirTrackCandidate { VehicleGuid = 4, Standing = IffStanding.Neutral, WorldPos = new Vector3(200f, 0f, 0f) },
            };

            sensor.ProcessSweep(candidates, time0);

            var hostiles = sensor.GetHostileTracks();
            Assert.AreEqual(2, hostiles.Count, "GetHostileTracks must filter only Hostile contacts");

            var nearest = sensor.GetNearestHostile(new Vector3(0f, 0f, 0f));
            Assert.IsTrue(nearest.HasValue);
            Assert.AreEqual(3u, nearest.Value.VehicleGuid, "Vehicle 3 at 500m is nearer than Vehicle 2 at 1000m");
        }

        [TestMethod]
        public void TurretSensorBus_RegistryFindNearestHostile_CrossSensor()
        {
            AirDefenseRegistry.Clear();

            var sensorA = new AirDefenseSensor(0x50000001, new Vector3(0f, 0f, 0f));
            var sensorB = new AirDefenseSensor(0x50000002, new Vector3(10000f, 10000f, 0f));

            AirDefenseRegistry.RegisterSensor(sensorA);
            AirDefenseRegistry.RegisterSensor(sensorB);

            var time0 = DateTime.UtcNow;
            sensorA.ProcessSweep(new[]
            {
                new AirTrackCandidate { VehicleGuid = 10, Standing = IffStanding.Hostile, WorldPos = new Vector3(4000f, 0f, 0f) }
            }, time0);

            sensorB.ProcessSweep(new[]
            {
                new AirTrackCandidate { VehicleGuid = 20, Standing = IffStanding.Hostile, WorldPos = new Vector3(10200f, 10000f, 0f) }
            }, time0);

            // SAM turret at (10000, 10000, 0)
            var turretPos = new Vector3(10000f, 10000f, 0f);
            var bestHostile = AirDefenseRegistry.FindNearestHostile(turretPos);

            Assert.IsTrue(bestHostile.HasValue);
            Assert.AreEqual(20u, bestHostile.Value.VehicleGuid, "Cross-sensor query must return Vehicle 20 (200m away) over Vehicle 10 (11km away)");
        }

        #endregion

        #region Feature 31: Rear Radar Deploy & Pack Protocol Hook Tests

        [TestMethod]
        public void CargoDeploy_ValidOnFootNearTailgate_SpawnsStation()
        {
            VehicleManager.EnabledOverride = true;
            var jeep = CreateTestCargoVehicle(0x70000050, 1000.0, 2000.0, 100.0);
            VehicleManager.RegisterForTesting(jeep);

            try
            {
                // Tailgate is at Y = 2000 - 1.55 = 1998.45. Player standing 1.5m behind tailgate
                var player = CreateTestPlayer(0x10000001, 1000.0, 1996.95, 100.75, monarchId: 5555);
                VehicleManager.ClearSeatedForTesting(player);

                Assert.IsTrue(jeep.CargoLoaded);
                Assert.IsNull(jeep.DeployedRadar);

                var deployMsg = new VehicleCargo { Vehicle = jeep.Guid.Full, Action = VehicleCargo.ActionDeploy };
                bool ok = VehicleManager.HandleCargo(player, deployMsg);

                Assert.IsTrue(ok, "Deploy should succeed when player is on foot near tailgate and vehicle stopped");
                Assert.IsFalse(jeep.CargoLoaded, "CargoLoaded must become false upon deployment");
                Assert.IsNotNull(jeep.DeployedRadar, "DeployedRadar reference must be set on vehicle");
                Assert.AreEqual(jeep.Guid.Full, jeep.DeployedRadar.ParentVehicleGuid);
                Assert.AreEqual(player.Guid.Full, jeep.DeployedRadar.DeployerPlayerGuid);
                Assert.AreEqual(5555u, jeep.DeployedRadar.DeployerMonarchId);
                Assert.AreEqual(RadarStation.RadarWeenieClassId, jeep.DeployedRadar.WeenieClassId);
                Assert.AreEqual(RadarStation.MaxRangeM, jeep.DeployedRadar.Sensor.MaxRangeM, 0.001f);

                // Verify registered in AirDefenseManager
                Assert.AreEqual(1, AirDefenseManager.Stations.Count);
            }
            finally
            {
                VehicleManager.UnregisterForTesting(jeep.Guid.Full);
            }
        }

        [TestMethod]
        public void CargoDeploy_RefusesWhenPlayerSeated()
        {
            VehicleManager.EnabledOverride = true;
            var jeep = CreateTestCargoVehicle(0x70000051, 1000.0, 2000.0, 100.0);
            VehicleManager.RegisterForTesting(jeep);

            try
            {
                var player = CreateTestPlayer(0x10000002, 1000.0, 1997.0, 100.75);
                VehicleManager.SetSeatedForTesting(player, jeep, 0); // Driver seat

                var deployMsg = new VehicleCargo { Vehicle = jeep.Guid.Full, Action = VehicleCargo.ActionDeploy };
                bool ok = VehicleManager.HandleCargo(player, deployMsg);

                Assert.IsFalse(ok, "Deploy must fail if player is seated inside vehicle");
                Assert.IsTrue(jeep.CargoLoaded);
                Assert.IsNull(jeep.DeployedRadar);
            }
            finally
            {
                VehicleManager.UnregisterForTesting(jeep.Guid.Full);
            }
        }

        [TestMethod]
        public void CargoDeploy_RefusesWhenVehicleMoving()
        {
            VehicleManager.EnabledOverride = true;
            var jeep = CreateTestCargoVehicle(0x70000052, 1000.0, 2000.0, 100.0);
            VehicleManager.RegisterForTesting(jeep);

            try
            {
                var player = CreateTestPlayer(0x10000003, 1000.0, 1997.0, 100.75);
                VehicleManager.ClearSeatedForTesting(player);

                // Speed 0.26 m/s (> 0.25 m/s limit)
                jeep.State.Speed = 0.26;
                var deployMsg = new VehicleCargo { Vehicle = jeep.Guid.Full, Action = VehicleCargo.ActionDeploy };
                bool okMoving = VehicleManager.HandleCargo(player, deployMsg);
                Assert.IsFalse(okMoving, "Deploy must fail when vehicle speed > 0.25 m/s");

                // Speed 0.24 m/s (<= 0.25 m/s limit)
                jeep.State.Speed = 0.24;
                bool okStopped = VehicleManager.HandleCargo(player, deployMsg);
                Assert.IsTrue(okStopped, "Deploy must succeed when vehicle speed <= 0.25 m/s");
            }
            finally
            {
                VehicleManager.UnregisterForTesting(jeep.Guid.Full);
            }
        }

        [TestMethod]
        public void CargoDeploy_DistanceBoundaries()
        {
            VehicleManager.EnabledOverride = true;
            var jeep = CreateTestCargoVehicle(0x70000053, 1000.0, 2000.0, 100.0);
            VehicleManager.RegisterForTesting(jeep);

            try
            {
                // Tailgate Y is 1998.45.
                // 3.79m behind tailgate: Y = 1998.45 - 3.79 = 1994.66
                var player379 = CreateTestPlayer(0x10000004, 1000.0, 1994.66, 100.75);
                VehicleManager.ClearSeatedForTesting(player379);

                var deployMsg = new VehicleCargo { Vehicle = jeep.Guid.Full, Action = VehicleCargo.ActionDeploy };
                bool ok379 = VehicleManager.HandleCargo(player379, deployMsg);
                Assert.IsTrue(ok379, "Distance 3.79m <= 3.8m must be accepted");

                // Repack for next check
                var packMsg = new VehicleCargo { Vehicle = jeep.Guid.Full, Action = VehicleCargo.ActionPack };
                VehicleManager.HandleCargo(player379, packMsg);
                Assert.IsTrue(jeep.CargoLoaded);

                // 3.81m behind tailgate: Y = 1998.45 - 3.81 = 1994.64
                var player381 = CreateTestPlayer(0x10000005, 1000.0, 1994.64, 100.75);
                VehicleManager.ClearSeatedForTesting(player381);

                bool ok381 = VehicleManager.HandleCargo(player381, deployMsg);
                Assert.IsFalse(ok381, "Distance 3.81m > 3.8m must be rejected");
            }
            finally
            {
                VehicleManager.UnregisterForTesting(jeep.Guid.Full);
            }
        }

        [TestMethod]
        public void CargoPack_ValidOnFootNearStation_PacksStation()
        {
            VehicleManager.EnabledOverride = true;
            var jeep = CreateTestCargoVehicle(0x70000054, 1000.0, 2000.0, 100.0);
            VehicleManager.RegisterForTesting(jeep);

            try
            {
                var player = CreateTestPlayer(0x10000001, 1000.0, 1997.0, 100.75);
                VehicleManager.ClearSeatedForTesting(player);

                // 1. Deploy
                var deployMsg = new VehicleCargo { Vehicle = jeep.Guid.Full, Action = VehicleCargo.ActionDeploy };
                Assert.IsTrue(VehicleManager.HandleCargo(player, deployMsg));
                Assert.IsFalse(jeep.CargoLoaded);
                Assert.AreEqual(1, AirDefenseManager.Stations.Count);

                // 2. Pack
                var packMsg = new VehicleCargo { Vehicle = jeep.Guid.Full, Action = VehicleCargo.ActionPack };
                bool okPack = VehicleManager.HandleCargo(player, packMsg);

                Assert.IsTrue(okPack, "Pack should succeed when player is on foot near station");
                Assert.IsTrue(jeep.CargoLoaded, "CargoLoaded must become true upon packing");
                Assert.IsNull(jeep.DeployedRadar, "DeployedRadar must be cleared upon packing");
                Assert.AreEqual(0, AirDefenseManager.Stations.Count, "Station must be unregistered from AirDefenseManager");
            }
            finally
            {
                VehicleManager.UnregisterForTesting(jeep.Guid.Full);
            }
        }

        [TestMethod]
        public void Station_NonPersistence_ShardExcluded()
        {
            var jeep = CreateTestJeep(0x70000055, 1000.0, 2000.0, 100.0);
            var player = CreateTestPlayer(0x10000001, 1000.0, 1997.0, 100.75);
            var weenie = RadarStation.BuildWeenie(jeep, player);
            var station = new RadarStation(weenie, new ObjectGuid(0x70000099), jeep, player);

            Assert.IsFalse(station.IsDynamicThatShouldPersistToShard(),
                "RadarStation must return false for IsDynamicThatShouldPersistToShard to prevent shard DB persistence");
        }

        [TestMethod]
        public void VehicleDespawn_CleansUpTetheredStation()
        {
            VehicleManager.EnabledOverride = true;
            var jeep = CreateTestCargoVehicle(0x70000056, 1000.0, 2000.0, 100.0);
            VehicleManager.RegisterForTesting(jeep);

            var player = CreateTestPlayer(0x10000001, 1000.0, 1997.0, 100.75);
            VehicleManager.ClearSeatedForTesting(player);

            var deployMsg = new VehicleCargo { Vehicle = jeep.Guid.Full, Action = VehicleCargo.ActionDeploy };
            Assert.IsTrue(VehicleManager.HandleCargo(player, deployMsg));
            Assert.AreEqual(1, AirDefenseManager.Stations.Count);

            // Despawn vehicle
            VehicleManager.Despawn(jeep, "test despawn cleanup");

            Assert.IsNull(jeep.DeployedRadar, "Despawn must clean up tethered DeployedRadar");
            Assert.AreEqual(0, AirDefenseManager.Stations.Count, "Despawn must unregister station from AirDefenseManager");
        }

        #endregion

        #region Autonomous 1 Hz Sweep Integration Tests

        [TestMethod]
        public void AutonomousSweep_PerformsScanAndBroadcasts()
        {
            var jeep = CreateTestJeep(0x70000060, 0.0, 0.0, 100.0);
            var player = CreateTestPlayer(0x10000001, 0.0, -1.5, 100.75, monarchId: 1000);
            var weenie = RadarStation.BuildWeenie(jeep, player);
            var station = new RadarStation(weenie, new ObjectGuid(0x70000061), jeep, player);
            station.Location = Vehicle.ToPosition(0.0, -1.55, 100.0, Quaternion.Identity);

            // Create target aircraft at 5,000m distance
            var targetPlane = CreateTestAircraft(0x70000062, 0.0, 5000.0, 250.0);
            targetPlane.State.Heading = 0.0;

            var tracks = AirDefenseManager.PerformSweep(
                station,
                new[] { targetPlane },
                terrainLookup: (x, y) => 100.0f,
                nowUtc: DateTime.UtcNow);

            Assert.AreEqual(1, tracks.Count, "Sweep should detect target aircraft");
            Assert.AreEqual(0x70000062u, tracks[0].VehicleGuid);
            Assert.AreEqual(IffStanding.Hostile, tracks[0].Standing, "Unknown foreign aircraft should resolve as Hostile");
            Assert.AreEqual(5001.55f, tracks[0].RangeM, 5.0f);
            Assert.AreEqual(150.0f, tracks[0].AltitudeAglM, 1.0f);
        }

        [TestMethod]
        public void AirDefenseManager_Tick_AdvancesTimerAndSweeps()
        {
            var jeep = CreateTestJeep(0x70000070, 0.0, 0.0, 100.0);
            var player = CreateTestPlayer(0x10000001, 0.0, -1.5, 100.75);
            var weenie = RadarStation.BuildWeenie(jeep, player);
            var station = new RadarStation(weenie, new ObjectGuid(0x70000071), jeep, player);
            station.Location = Vehicle.ToPosition(0.0, -1.55, 100.0, Quaternion.Identity);

            AirDefenseManager.RegisterStation(station);

            // Tick 0.5s: timer advances, no scan yet
            AirDefenseManager.Tick(0.5);
            Assert.AreEqual(0.5, station.SweepTimer, 0.001);
            Assert.AreEqual(DateTime.MinValue, station.LastScanUtc);

            // Tick another 0.6s (total 1.1s >= 1.0s interval): scan triggered, timer wraps
            AirDefenseManager.Tick(0.6);
            Assert.IsTrue(station.LastScanUtc > DateTime.MinValue, "Sweep should be performed after interval elapsed");
            Assert.AreEqual(0.1, station.SweepTimer, 0.001);
        }

        [TestMethod]
        public void AirDefenseManager_Tick_InactiveStation_IsNotSwept()
        {
            var jeep = CreateTestJeep(0x70000080, 0.0, 0.0, 100.0);
            var player = CreateTestPlayer(0x10000002, 0.0, -1.5, 100.75);
            var weenie = RadarStation.BuildWeenie(jeep, player);
            var station = new RadarStation(weenie, new ObjectGuid(0x70000081), jeep, player);
            station.Location = Vehicle.ToPosition(0.0, -1.55, 100.0, Quaternion.Identity);

            station.IsActive = false;
            AirDefenseManager.RegisterStation(station);

            // Tick 1.5s: station is inactive, SweepTimer should NOT advance and scan should NOT occur
            AirDefenseManager.Tick(1.5);
            Assert.AreEqual(0.0, station.SweepTimer, 0.001, "Inactive station sweep timer must not advance");
            Assert.AreEqual(DateTime.MinValue, station.LastScanUtc, "Inactive station must not perform sweep");
        }

        [TestMethod]
        public void RadarStation_StowOrDeactivate_ClearsStaleTracksAndPreventsTurretCueing()
        {
            var jeep = CreateTestJeep(0x70000090, 1000.0, 2000.0, 100.0);
            var player = CreateTestPlayer(0x10000003, 1000.0, 1998.5, 100.75);
            var weenie = RadarStation.BuildWeenie(jeep, player);
            var station = new RadarStation(weenie, new ObjectGuid(0x70000091), jeep, player)
            {
                Location = Vehicle.ToPosition(1000.0, 1998.45, 100.0, Quaternion.Identity),
            };
            station.UpdateSensorPosition();
            AirDefenseManager.RegisterStation(station);

            var targetPlane = CreateTestAircraft(0x70000092, 1000.0, 2500.0, 250.0);
            var tracks = AirDefenseManager.PerformSweep(
                station,
                new[] { targetPlane },
                terrainLookup: (x, y) => 100.0f,
                nowUtc: DateTime.UtcNow);
            Assert.AreEqual(1, tracks.Count);
            Assert.IsNotNull(AirDefenseRegistry.FindNearestHostile(new Vector3(1000f, 2000f, 100f)));

            // Stowing / deactivating RadarStation must clear stale tracks immediately and prevent AirDefenseRegistry acquisition
            station.IsActive = false;
            Assert.AreEqual(0, station.Sensor.ActiveTrackCount, "Deactivating RadarStation must clear Sensor tracks");
            Assert.IsFalse(station.Sensor.IsActive, "Sensor.IsActive must mirror stowed RadarStation");
            Assert.IsNull(AirDefenseRegistry.FindNearestHostile(new Vector3(1000f, 2000f, 100f)), "Stowed RadarStation must not cue turrets");

            // Even after ticking past TrackTimeout, no stale track remains
            AirDefenseManager.Tick(5.0);
            Assert.IsNull(AirDefenseRegistry.FindNearestHostile(new Vector3(1000f, 2000f, 100f)));
        }

        #endregion
    }
}
