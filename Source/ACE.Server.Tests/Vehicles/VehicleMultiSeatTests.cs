using System;
using System.Numerics;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Network;
using ACE.Server.Vehicles;
using ACE.Server.WorldObjects;
using ACE.Server.WorldObjects.Entity;

namespace ACE.Server.Tests.Vehicles
{
    [TestClass]
    public class VehicleMultiSeatTests
    {
        [ClassInitialize]
        public static void SetUp(TestContext context)
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        }

        private static Player CreateTestPlayer(uint guid, double x, double y, double z)
        {
            var player = (Player)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Player));
            typeof(WorldObject).GetField("<Guid>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new ObjectGuid(guid));
            var biota = new ACE.Entity.Models.Biota
            {
                Id = guid,
                PropertiesPosition = new System.Collections.Generic.Dictionary<PositionType, PropertiesPosition>(),
                PropertiesAttribute2nd = new System.Collections.Generic.Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>()
            };
            biota.PropertiesAttribute2nd[PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd
            {
                InitLevel = 100,
                CurrentLevel = 100
            };
            typeof(WorldObject).GetField("<Biota>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, biota);
            typeof(WorldObject).GetField("ephemeralPositions", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new System.Collections.Generic.Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("positionCache", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new System.Collections.Generic.Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("BiotaDatabaseLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(player, new System.Threading.ReaderWriterLockSlim());
            typeof(WorldObject).GetField("<Sequences>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new ACE.Server.Network.Sequence.SequenceManager());
            var vitals = new System.Collections.Generic.Dictionary<PropertyAttribute2nd, CreatureVital>();
            var hp = new CreatureVital(player, PropertyAttribute2nd.MaxHealth) { Current = 100 };
            vitals[PropertyAttribute2nd.MaxHealth] = hp;
            typeof(Creature).GetField("Vitals", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(player, vitals);
            player.Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity);
            return player;
        }

        private static Vehicle CreateTestJeep(uint guid, double x = 1000.0, double y = 2000.0, double z = 100.0)
        {
            var p = VehicleProfile.JeepMb();
            var w = Vehicle.BuildWeenie(p);
            var v = new Vehicle(w, new ObjectGuid(guid), p);
            v.State.X = x;
            v.State.Y = y;
            v.State.Z = z;
            v.State.Heading = 0f;
            v.State.Speed = 0f;
            v.CargoLoaded = true;
            return v;
        }

        [TestCleanup]
        public void TearDown()
        {
            VehicleManager.EnabledOverride = null;
        }

        [TestMethod]
        public void JeepMbProfileResolutionAndProperties()
        {
            foreach (var key in new[] { "jeep-mb", "jeep", "willys", "willys-mb", "JEEP-MB", "Jeep" })
            {
                var p = VehicleProfile.ByKey(key);
                Assert.IsNotNull(p, $"ByKey('{key}') must resolve");
                Assert.AreEqual("jeep-mb", p.Key);
                Assert.AreEqual("Willys MB", p.DisplayName);
                Assert.AreEqual(VehicleLocomotion.Ground, p.Locomotion);
                Assert.AreEqual(4, p.Seats.Count, "Jeep MB must have exactly 4 seats");
                Assert.AreEqual(0u, p.Seats[0].Role, "Seat 0 is Driver");
                Assert.AreEqual(1u, p.Seats[1].Role, "Seat 1 is Shotgun");
                Assert.AreEqual(1u, p.Seats[2].Role, "Seat 2 is Rear Bench Left");
                Assert.AreEqual(1u, p.Seats[3].Role, "Seat 3 is Rear Bench Right");

                // Ground dynamics parameters
                Assert.AreEqual(2.04f, p.Wheelbase, 0.001f);
                Assert.AreEqual(1.48f, p.TrackWidth, 0.001f);
                Assert.AreEqual(0.38f, p.WheelRadius, 0.001f);
                Assert.AreEqual(4_000_002u, p.CargoWcid);
                Assert.AreEqual(0.71934f, p.ClimbLimitCos, 0.001f);
                Assert.AreEqual(0.8f, p.FordDepthMax, 0.001f);

                // Part roles
                Assert.AreEqual(VehiclePartRole.WheelFL, p.PartRoles[0]);
                Assert.AreEqual(VehiclePartRole.WheelFR, p.PartRoles[1]);
                Assert.AreEqual(VehiclePartRole.WheelRL, p.PartRoles[2]);
                Assert.AreEqual(VehiclePartRole.WheelRR, p.PartRoles[3]);
                Assert.AreEqual(VehiclePartRole.SteeringWheel, p.PartRoles[4]);
                Assert.AreEqual(VehiclePartRole.Tailgate, p.PartRoles[5]);
                Assert.AreEqual(VehiclePartRole.Cargo, p.PartRoles[6]);
                Assert.AreEqual(VehiclePartRole.Windscreen, p.PartRoles[7]);
            }
        }

        [TestMethod]
        public void VehicleMultiSeatInstantiationAndState()
        {
            var p = VehicleProfile.JeepMb();
            var w = Vehicle.BuildWeenie(p);
            var v = new Vehicle(w, new ObjectGuid(0x70000001), p);

            Assert.AreEqual(4, v.SeatOccupants.Length, "SeatOccupants array length matches seat count");
            Assert.IsTrue(v.CargoLoaded, "CargoLoaded is true by default for ground cargo vehicle");
            Assert.AreEqual(VehicleMode.Parked, v.State.Mode);

            // Verify SeatPosition translates relative offsets
            v.State.X = 1000.0;
            v.State.Y = 2000.0;
            v.State.Z = 100.0;
            v.State.Heading = 0f; // facing North (+Y)

            for (var i = 0; i < 4; i++)
            {
                var pos = v.SeatPosition(i);
                Assert.IsNotNull(pos);
                var off = p.Seats[i].Offset;
                var (gx, gy, _) = Vehicle.ToGlobal(pos);
                // At heading 0: world X offset = local X, world Y offset = local Y
                Assert.AreEqual(v.State.X + off.X, gx, 0.01, $"Seat {i} X position");
                Assert.AreEqual(v.State.Y + off.Y, gy, 0.01, $"Seat {i} Y position");
            }
        }

        [TestMethod]
        public void ToMsgGroundDynamicsRoundTrip()
        {
            var p = VehicleProfile.JeepMb();
            var msg = p.ToMsg(0x70000001, 29.0f, 30);

            Assert.AreEqual(0x70000001u, msg.Vehicle);
            Assert.AreEqual("jeep-mb", msg.ProfileKey);
            Assert.AreEqual(VehicleLocomotion.Ground, msg.Locomotion);
            Assert.AreEqual(2.04f, msg.Wheelbase, 0.001f);
            Assert.AreEqual(1.48f, msg.TrackWidth, 0.001f);
            Assert.AreEqual(0.38f, msg.WheelRadius, 0.001f);
            Assert.AreEqual(4_000_002u, msg.CargoWcid);

            // Round trip through wire pack and unpack
            var bytes = VehicleWire.Pack(msg);
            var unpacked = (VehicleProfileMsg)VehicleWire.ReadS2C(VehicleWire.OpProfile, bytes);

            Assert.IsNotNull(unpacked);
            Assert.AreEqual(msg.Locomotion, unpacked.Locomotion);
            Assert.AreEqual(msg.Wheelbase, unpacked.Wheelbase, 0.001f);
            Assert.AreEqual(msg.TrackWidth, unpacked.TrackWidth, 0.001f);
            Assert.AreEqual(msg.WheelRadius, unpacked.WheelRadius, 0.001f);
            Assert.AreEqual(msg.CargoWcid, unpacked.CargoWcid);
            Assert.AreEqual(4, unpacked.Seats.Count);
        }

        [TestMethod]
        public void HandleCargo_ValidDeployAndPackToggles()
        {
            VehicleManager.EnabledOverride = true;
            var v = CreateTestJeep(0x70000010, 1000.0, 2000.0, 100.0);
            VehicleManager.RegisterForTesting(v);

            try
            {
                // Tailgate is at Y = 2000 - 1.55 = 1998.45. Player standing 1.5m behind tailgate
                var player = CreateTestPlayer(0x10000001, 1000.0, 1996.95, 100.75);
                VehicleManager.ClearSeatedForTesting(player);

                Assert.IsTrue(v.CargoLoaded, "Initial cargo is loaded");
                Assert.IsFalse(VehicleManager.IsSeated(player), "Player is on foot outside vehicle");

                // 1. Valid Deploy
                var deployMsg = new VehicleCargo { Vehicle = v.Guid.Full, Action = 1, Target = 0 };
                var deployOk = VehicleManager.HandleCargo(player, deployMsg);
                Assert.IsTrue(deployOk, "Deploy should succeed when player is on foot near tailgate and vehicle stopped");
                Assert.IsFalse(v.CargoLoaded, "Cargo is now deployed (unloaded)");

                // 2. Valid Pack
                var packMsg = new VehicleCargo { Vehicle = v.Guid.Full, Action = 2, Target = 0 };
                var packOk = VehicleManager.HandleCargo(player, packMsg);
                Assert.IsTrue(packOk, "Pack should succeed when player is on foot near tailgate and vehicle stopped");
                Assert.IsTrue(v.CargoLoaded, "Cargo is now packed (loaded)");

                // 3. Test Session overload
                var session = (Session)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Session));
                session.SetPlayer(player);

                VehicleManager.HandleCargo(session, deployMsg);
                Assert.IsFalse(v.CargoLoaded, "Session overload should deploy cargo");

                VehicleManager.HandleCargo(session, packMsg);
                Assert.IsTrue(v.CargoLoaded, "Session overload should pack cargo");
            }
            finally
            {
                VehicleManager.UnregisterForTesting(v.Guid.Full);
            }
        }

        [TestMethod]
        public void HandleCargo_RefusesWhenPlayerSeated()
        {
            VehicleManager.EnabledOverride = true;
            var v = CreateTestJeep(0x70000011, 1000.0, 2000.0, 100.0);
            VehicleManager.RegisterForTesting(v);

            try
            {
                var player = CreateTestPlayer(0x10000002, 1000.0, 1997.0, 100.75);
                var deployMsg = new VehicleCargo { Vehicle = v.Guid.Full, Action = 1 };

                // Seat player in driver seat 0
                VehicleManager.SetSeatedForTesting(player, v, 0);
                Assert.IsTrue(VehicleManager.IsSeated(player), "Player is seated in driver seat");

                var ok0 = VehicleManager.HandleCargo(player, deployMsg);
                Assert.IsFalse(ok0, "HandleCargo must refuse when requesting player is seated in driver seat");
                Assert.IsTrue(v.CargoLoaded, "CargoLoaded must remain unchanged");

                // Move player to passenger seat 1
                VehicleManager.SetSeatedForTesting(player, v, 1);
                Assert.IsTrue(VehicleManager.IsSeated(player), "Player is seated in passenger seat");

                var ok1 = VehicleManager.HandleCargo(player, deployMsg);
                Assert.IsFalse(ok1, "HandleCargo must refuse when requesting player is seated in passenger seat");
                Assert.IsTrue(v.CargoLoaded, "CargoLoaded must remain unchanged");

                // Unseat player: on foot
                VehicleManager.ClearSeatedForTesting(player);
                Assert.IsFalse(VehicleManager.IsSeated(player), "Player is now on foot");

                var okUnseated = VehicleManager.HandleCargo(player, deployMsg);
                Assert.IsTrue(okUnseated, "HandleCargo must succeed once player is on foot");
                Assert.IsFalse(v.CargoLoaded, "CargoLoaded should now be false");
            }
            finally
            {
                VehicleManager.UnregisterForTesting(v.Guid.Full);
            }
        }

        [TestMethod]
        public void HandleCargo_RefusesWhenVehicleMoving()
        {
            VehicleManager.EnabledOverride = true;
            var v = CreateTestJeep(0x70000012, 1000.0, 2000.0, 100.0);
            VehicleManager.RegisterForTesting(v);

            try
            {
                var player = CreateTestPlayer(0x10000003, 1000.0, 1997.0, 100.75);
                VehicleManager.ClearSeatedForTesting(player);
                var deployMsg = new VehicleCargo { Vehicle = v.Guid.Full, Action = 1 };

                // Speeds exceeding 0.25 m/s threshold must be refused
                float[] movingSpeeds = { 0.26f, 0.5f, 2.0f, 15.0f, -0.26f, -1.0f };
                foreach (var speed in movingSpeeds)
                {
                    v.State.Speed = speed;
                    v.CargoLoaded = true;

                    var ok = VehicleManager.HandleCargo(player, deployMsg);
                    Assert.IsFalse(ok, $"HandleCargo must refuse when vehicle speed is {speed} m/s (|speed| > 0.25)");
                    Assert.IsTrue(v.CargoLoaded, "CargoLoaded must remain unchanged");
                }

                // Speeds within stationary threshold (|speed| <= 0.25 m/s) must be accepted
                float[] stationarySpeeds = { 0.0f, 0.10f, 0.25f, -0.10f, -0.25f };
                foreach (var speed in stationarySpeeds)
                {
                    v.State.Speed = speed;
                    v.CargoLoaded = true;

                    var ok = VehicleManager.HandleCargo(player, deployMsg);
                    Assert.IsTrue(ok, $"HandleCargo should accept near-stop speed {speed} m/s (|speed| <= 0.25)");
                    Assert.IsFalse(v.CargoLoaded, "Cargo should be deployed");
                }
            }
            finally
            {
                VehicleManager.UnregisterForTesting(v.Guid.Full);
            }
        }

        [TestMethod]
        public void HandleCargo_RefusesWhenPlayerTooFarFromTailgate()
        {
            VehicleManager.EnabledOverride = true;
            var v = CreateTestJeep(0x70000013, 1000.0, 2000.0, 100.0);
            VehicleManager.RegisterForTesting(v);

            try
            {
                // Tailgate is at (1000.0, 1998.45, 100.75)
                var tailgatePos = v.TailgatePosition();
                Assert.IsNotNull(tailgatePos);

                var deployMsg = new VehicleCargo { Vehicle = v.Guid.Full, Action = 1 };
                var packMsg = new VehicleCargo { Vehicle = v.Guid.Full, Action = 2 };

                // 1. Player at distance ~3.5 m (within 3.8m limit)
                var playerNear = CreateTestPlayer(0x10000004, 1000.0, 1998.45 - 3.5, 100.75);
                VehicleManager.ClearSeatedForTesting(playerNear);
                Assert.IsTrue(playerNear.Location.DistanceTo(tailgatePos) <= 3.8f);

                v.CargoLoaded = true;
                var okNear = VehicleManager.HandleCargo(playerNear, deployMsg);
                Assert.IsTrue(okNear, "Deploy must succeed when player is within 3.8m of tailgate");
                Assert.IsFalse(v.CargoLoaded);

                var okPackNear = VehicleManager.HandleCargo(playerNear, packMsg);
                Assert.IsTrue(okPackNear, "Pack must succeed when player is within 3.8m of tailgate");
                Assert.IsTrue(v.CargoLoaded);

                // 2. Player at distance 4.0 m (exceeding 3.8m limit)
                var playerFar = CreateTestPlayer(0x10000005, 1000.0, 1998.45 - 4.0, 100.75);
                VehicleManager.ClearSeatedForTesting(playerFar);
                Assert.IsTrue(playerFar.Location.DistanceTo(tailgatePos) > 3.8f);

                var okFar = VehicleManager.HandleCargo(playerFar, deployMsg);
                Assert.IsFalse(okFar, "Deploy must be refused when player is > 3.8m from tailgate");
                Assert.IsTrue(v.CargoLoaded);

                // 3. Player at front of vehicle (Y = 2004.0, > 5m from tailgate)
                var playerFront = CreateTestPlayer(0x10000006, 1000.0, 2004.0, 100.75);
                VehicleManager.ClearSeatedForTesting(playerFront);
                Assert.IsTrue(playerFront.Location.DistanceTo(tailgatePos) > 3.8f);

                var okFront = VehicleManager.HandleCargo(playerFront, deployMsg);
                Assert.IsFalse(okFront, "Deploy must be refused when player is at front of vehicle");
                Assert.IsTrue(v.CargoLoaded);
            }
            finally
            {
                VehicleManager.UnregisterForTesting(v.Guid.Full);
            }
        }

        [TestMethod]
        public void HandleCargo_RefusesInvalidActionOrDuplicateToggle()
        {
            VehicleManager.EnabledOverride = true;
            var v = CreateTestJeep(0x70000014, 1000.0, 2000.0, 100.0);
            VehicleManager.RegisterForTesting(v);

            try
            {
                var player = CreateTestPlayer(0x10000007, 1000.0, 1997.0, 100.75);
                VehicleManager.ClearSeatedForTesting(player);

                // When CargoLoaded is true, packing again should fail
                v.CargoLoaded = true;
                var duplicatePack = VehicleManager.HandleCargo(player, new VehicleCargo { Vehicle = v.Guid.Full, Action = 2 });
                Assert.IsFalse(duplicatePack, "Cannot pack when cargo is already loaded");
                Assert.IsTrue(v.CargoLoaded);

                // Invalid action (e.g. 0 or 3) should fail
                var invalidAction = VehicleManager.HandleCargo(player, new VehicleCargo { Vehicle = v.Guid.Full, Action = 99 });
                Assert.IsFalse(invalidAction, "Invalid cargo action must fail");
                Assert.IsTrue(v.CargoLoaded);

                // Deploy cargo
                var deployOk = VehicleManager.HandleCargo(player, new VehicleCargo { Vehicle = v.Guid.Full, Action = 1 });
                Assert.IsTrue(deployOk);
                Assert.IsFalse(v.CargoLoaded);

                // When CargoLoaded is false, deploying again should fail
                var duplicateDeploy = VehicleManager.HandleCargo(player, new VehicleCargo { Vehicle = v.Guid.Full, Action = 1 });
                Assert.IsFalse(duplicateDeploy, "Cannot deploy when cargo is already unloaded");
                Assert.IsFalse(v.CargoLoaded);
            }
            finally
            {
                VehicleManager.UnregisterForTesting(v.Guid.Full);
            }
        }

        [TestMethod]
        public void ProbeExitPosition_OnBridgeDeck_PlacesPlayerOnDeckNotSeabed()
        {
            VehicleManager.EnabledOverride = true;
            var v = CreateTestJeep(0x70000015, 1000.0, 2000.0, 25.0);
            VehicleManager.RegisterForTesting(v);

            try
            {
                VehicleColliderCache.BridgeSupportOverride = (x, y, z) => new BridgeSupport
                {
                    Found = true,
                    DeckZ = 25.0,
                    Nx = 0,
                    Ny = 0,
                    Nz = 1.0
                };

                var pos = VehicleManager.ProbeExitPosition(v, 0);
                Assert.AreEqual(25.05f, pos.Pos.Z, 0.05f, "Exiting player must land on elevated bridge deck at 25.05m");
            }
            finally
            {
                VehicleColliderCache.BridgeSupportOverride = null;
                VehicleManager.UnregisterForTesting(v.Guid.Full);
            }
        }

        [TestMethod]
        public void Unseat_WithNullNetworkSession_DoesNotThrowNullReferenceException()
        {
            VehicleManager.EnabledOverride = true;
            var v = CreateTestJeep(0x70000016, 1000.0, 2000.0, 100.0);
            VehicleManager.RegisterForTesting(v);

            try
            {
                var player = CreateTestPlayer(0x10000008, 1000.0, 2000.0, 100.0);
                // Note: player.Session is null on CreateTestPlayer
                VehicleManager.SetSeatedForTesting(player, v, 0);
                Assert.IsTrue(VehicleManager.IsSeated(player));

                // Should not throw NullReferenceException even with player.Session == null
                VehicleManager.Unseat(v, player, placeOnGround: false);
                Assert.IsFalse(VehicleManager.IsSeated(player), "Player must be safely unseated");
                Assert.AreEqual(0u, v.SeatOccupants[0], "Seat 0 must be vacated");
            }
            finally
            {
                VehicleManager.UnregisterForTesting(v.Guid.Full);
            }
        }
    }
}
