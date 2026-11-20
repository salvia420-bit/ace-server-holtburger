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
            typeof(Creature).GetProperty("CombatMode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(player, CombatMode.NonCombat);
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
            v.State.Heading = 0f;
            v.State.Speed = 0f;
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
                Assert.AreEqual(0u, p.CargoWcid, "CargoWcid must be 0 for decoupled Jeep MB");
                Assert.AreEqual(0.71934f, p.ClimbLimitCos, 0.001f);
                Assert.AreEqual(0.8f, p.FordDepthMax, 0.001f);

                // Seat offsets calibrated to sculpted cushions
                Assert.AreEqual(new Vector3(-0.38f, -0.18f, +0.62f), p.Seats[0].Offset);
                Assert.AreEqual(new Vector3(+0.38f, -0.18f, +0.62f), p.Seats[1].Offset);
                Assert.AreEqual(new Vector3(-0.36f, -0.96f, +0.68f), p.Seats[2].Offset);
                Assert.AreEqual(new Vector3(+0.36f, -0.96f, +0.68f), p.Seats[3].Offset);

                // Part roles (Cargo part removed, exactly 9 composite parts)
                Assert.AreEqual(9, p.PartRoles.Count, "Jeep MB must have exactly 9 composite part roles");
                Assert.AreEqual(VehiclePartRole.WheelFL, p.PartRoles[0]);
                Assert.AreEqual(VehiclePartRole.WheelFR, p.PartRoles[1]);
                Assert.AreEqual(VehiclePartRole.WheelRL, p.PartRoles[2]);
                Assert.AreEqual(VehiclePartRole.WheelRR, p.PartRoles[3]);
                Assert.AreEqual(VehiclePartRole.SteeringWheel, p.PartRoles[4]);
                Assert.AreEqual(VehiclePartRole.Tailgate, p.PartRoles[5]);
                Assert.AreEqual(VehiclePartRole.Windscreen, p.PartRoles[6]);
                Assert.AreEqual(VehiclePartRole.Static, p.PartRoles[7]);
                Assert.AreEqual(VehiclePartRole.Static, p.PartRoles[8]);
                Assert.IsFalse(p.PartRoles.Contains(VehiclePartRole.Cargo), "Cargo part role must not exist");
            }
        }

        [TestMethod]
        public void VehicleMultiSeatInstantiationAndState()
        {
            var p = VehicleProfile.JeepMb();
            var w = Vehicle.BuildWeenie(p);
            var v = new Vehicle(w, new ObjectGuid(0x70000001), p);

            Assert.AreEqual(4, v.SeatOccupants.Length, "SeatOccupants array length matches seat count");
            Assert.IsFalse(v.CargoLoaded, "CargoLoaded is false by default for jeep-mb");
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
            Assert.AreEqual(0u, msg.CargoWcid);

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
            var v = CreateTestCargoVehicle(0x70000010, 1000.0, 2000.0, 100.0);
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
                session.VehicleCapabilities = VehicleWire.CapObserve | VehicleWire.CapPilot;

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
            var v = CreateTestCargoVehicle(0x70000011, 1000.0, 2000.0, 100.0);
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
            var v = CreateTestCargoVehicle(0x70000012, 1000.0, 2000.0, 100.0);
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
            var v = CreateTestCargoVehicle(0x70000013, 1000.0, 2000.0, 100.0);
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
            var v = CreateTestCargoVehicle(0x70000014, 1000.0, 2000.0, 100.0);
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

        [TestMethod]
        public void HandleCargo_JeepMbRejectsCargoDeployAndPack()
        {
            VehicleManager.EnabledOverride = true;
            var v = CreateTestJeep(0x70000017, 1000.0, 2000.0, 100.0);
            VehicleManager.RegisterForTesting(v);

            try
            {
                var player = CreateTestPlayer(0x10000009, 1000.0, 1996.95, 100.75);
                VehicleManager.ClearSeatedForTesting(player);

                // Jeep MB has CargoWcid == 0, HandleCargo must strictly reject deploy and pack
                var deployMsg = new VehicleCargo { Vehicle = v.Guid.Full, Action = 1, Target = 0 };
                var deployOk = VehicleManager.HandleCargo(player, deployMsg);
                Assert.IsFalse(deployOk, "HandleCargo Deploy must return false for jeep-mb (CargoWcid == 0)");

                var packMsg = new VehicleCargo { Vehicle = v.Guid.Full, Action = 2, Target = 0 };
                var packOk = VehicleManager.HandleCargo(player, packMsg);
                Assert.IsFalse(packOk, "HandleCargo Pack must return false for jeep-mb (CargoWcid == 0)");
                Assert.IsFalse(v.CargoLoaded, "Jeep MB CargoLoaded must remain false");
            }
            finally
            {
                VehicleManager.UnregisterForTesting(v.Guid.Full);
            }
        }

        [TestMethod]
        public void FirstOpenSeat_ScansAndPrioritizesDriverSeat()
        {
            var v = CreateTestJeep(0x70000018, 1000.0, 2000.0, 100.0);
            var playerDriverSide = CreateTestPlayer(0x10000010, 999.0, 2000.0, 100.0);
            var playerShotgunSide = CreateTestPlayer(0x10000011, 1001.0, 2000.0, 100.0);
            var playerRearLeft = CreateTestPlayer(0x10000012, 999.0, 1999.0, 100.0);
            var playerRearRight = CreateTestPlayer(0x10000013, 1001.0, 1999.0, 100.0);

            // 1. When empty, Seat 0 is always prioritized
            Assert.AreEqual(0, v.FirstOpenSeat(playerShotgunSide.Location), "Empty vehicle prioritizes Seat 0 (driver)");
            Assert.AreEqual(0, v.FirstOpenSeat(null), "Null player location prioritizes Seat 0");

            // 2. Seat 0 occupied -> scans nearest unoccupied seat
            v.SeatOccupants[0] = 0x10000010;

            Assert.AreEqual(1, v.FirstOpenSeat(playerShotgunSide.Location), "Player on shotgun side chooses Seat 1");
            Assert.AreEqual(2, v.FirstOpenSeat(playerRearLeft.Location), "Player at rear left chooses Seat 2");
            Assert.AreEqual(3, v.FirstOpenSeat(playerRearRight.Location), "Player at rear right chooses Seat 3");

            // 3. Seats 0 and 1 occupied -> selects nearest open rear seat
            v.SeatOccupants[1] = 0x10000011;
            Assert.AreEqual(2, v.FirstOpenSeat(playerRearLeft.Location));
            Assert.AreEqual(3, v.FirstOpenSeat(playerRearRight.Location));

            // 4. Seats 0, 1, 2 occupied -> selects seat 3
            v.SeatOccupants[2] = 0x10000012;
            Assert.AreEqual(3, v.FirstOpenSeat(playerDriverSide.Location));

            // 5. All seats occupied -> returns -1
            v.SeatOccupants[3] = 0x10000013;
            Assert.AreEqual(-1, v.FirstOpenSeat(playerDriverSide.Location), "All seats occupied returns -1");
        }

        [TestMethod]
        public void VehicleBoardCommand_SeatsPlayerInTargetSeatOrFallback()
        {
            VehicleManager.EnabledOverride = true;
            var v = CreateTestJeep(0x70000019, 1000.0, 2000.0, 100.0);
            VehicleManager.RegisterForTesting(v);

            try
            {
                var player1 = CreateTestPlayer(0x10000021, 1000.0, 2000.0, 100.0);
                var player2 = CreateTestPlayer(0x10000022, 1000.0, 2000.0, 100.0);

                var session1 = (Session)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Session));
                session1.SetPlayer(player1);
                session1.VehicleCapabilities = VehicleWire.CapObserve | VehicleWire.CapPilot;

                var session2 = (Session)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Session));
                session2.SetPlayer(player2);
                session2.VehicleCapabilities = VehicleWire.CapObserve | VehicleWire.CapPilot;

                // Board passenger seat directly (Seat 1)
                VehicleCommands.HandleVehicle(session1, "board", "1");
                Assert.AreEqual(player1.Guid.Full, v.SeatOccupants[1], "Player 1 boards Seat 1");

                // Board with fallback (Seat 0 is empty -> boards Seat 0)
                VehicleCommands.HandleVehicle(session2, "board");
                Assert.AreEqual(player2.Guid.Full, v.SeatOccupants[0], "Player 2 boards Seat 0 (first open seat)");
            }
            finally
            {
                VehicleManager.UnregisterForTesting(v.Guid.Full);
            }
        }

        [TestMethod]
        public void DriverExit_AutoBrakes_KeepsPassengersSeated()
        {
            VehicleManager.EnabledOverride = true;
            var v = CreateTestJeep(0x7000001A, 1000.0, 2000.0, 100.0);
            VehicleManager.RegisterForTesting(v);

            try
            {
                var pilot = CreateTestPlayer(0x10000031, 1000.0, 2000.0, 100.0);
                var passenger = CreateTestPlayer(0x10000032, 1000.0, 2000.0, 100.0);

                VehicleManager.SetSeatedForTesting(pilot, v, 0);
                VehicleManager.SetSeatedForTesting(passenger, v, 1);

                v.State.Mode = VehicleMode.Driving;
                v.State.Speed = 15.0f;
                v.GroundState.Speed = 15.0;
                v.GroundState.Mode = VehicleMode.Driving;

                Assert.AreEqual(pilot.Guid.Full, v.SeatOccupants[0]);
                Assert.AreEqual(passenger.Guid.Full, v.SeatOccupants[1]);

                // Pilot exits moving vehicle
                VehicleManager.Unseat(v, pilot, placeOnGround: false);

                // Driver vacated, but passenger remains seated
                Assert.AreEqual(0u, v.SeatOccupants[0], "Driver seat must be vacated");
                Assert.AreEqual(passenger.Guid.Full, v.SeatOccupants[1], "Passenger must stay seated in Seat 1");
                Assert.IsTrue(VehicleManager.IsSeated(passenger), "Passenger is still seated in VehicleManager");

                // Step vehicle once with pilot == null: auto-handbrake decelerates
                VehicleManager.StepVehicleForTesting(v, null);
                Assert.IsTrue(v.GroundState.Speed < 15.0, "Vehicle should decelerate under auto-handbrake");
                Assert.AreEqual(passenger.Guid.Full, v.SeatOccupants[1], "Passenger remains seated during auto-braking");
            }
            finally
            {
                VehicleManager.UnregisterForTesting(v.Guid.Full);
            }
        }
    }
}
