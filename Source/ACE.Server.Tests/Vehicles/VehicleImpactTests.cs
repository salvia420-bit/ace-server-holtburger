using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.Sequence;
using ACE.Server.Physics;
using ACE.Server.Vehicles;
using ACE.Server.WorldObjects;
using ACE.Server.WorldObjects.Entity;
using ACE.Server.WorldObjects.Managers;

namespace ACE.Server.Tests.Vehicles
{
    [TestClass]
    public class VehicleImpactTests
    {
        [ClassInitialize]
        public static void SetUp(TestContext context)
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

            var datManagerType = Type.GetType("ACE.DatLoader.DatManager, ACE.DatLoader");
            var portalDatDb = Type.GetType("ACE.DatLoader.PortalDatDatabase, ACE.DatLoader");
            var satType = Type.GetType("ACE.DatLoader.FileTypes.SecondaryAttributeTable, ACE.DatLoader");
            var spellTableType = Type.GetType("ACE.DatLoader.FileTypes.SpellTable, ACE.DatLoader");
            if (datManagerType != null && portalDatDb != null && satType != null)
            {
                var portalDat = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(portalDatDb);
                var sat = Activator.CreateInstance(satType);
                portalDatDb.GetField("<SecondaryAttributeTable>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?.SetValue(portalDat, sat);

                if (spellTableType != null)
                {
                    var spellTable = Activator.CreateInstance(spellTableType);
                    portalDatDb.GetField("<SpellTable>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                        ?.SetValue(portalDat, spellTable);
                }

                datManagerType.GetField("<PortalDat>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)
                    ?.SetValue(null, portalDat);
            }
        }

        [TestCleanup]
        public void TearDown()
        {
            VehicleImpact.TestCandidates = null;
            VehicleManager.EnabledOverride = null;
        }

        private static Player CreateTestPlayer(uint guid, double x = 1000.0, double y = 2000.0, double z = 100.0)
        {
            var player = (Player)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Player));
            typeof(WorldObject).GetField("<Guid>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new ObjectGuid(guid));

            var biota = new Biota
            {
                Id = guid,
                PropertiesPosition = new Dictionary<PositionType, PropertiesPosition>(),
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>(),
                PropertiesEnchantmentRegistry = new List<PropertiesEnchantmentRegistry>()
            };
            biota.PropertiesAttribute2nd[PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd
            {
                InitLevel = 100,
                CurrentLevel = 100
            };

            typeof(WorldObject).GetField("<Biota>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, biota);
            typeof(WorldObject).GetField("ephemeralPositions", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("positionCache", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("BiotaDatabaseLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(player, new ReaderWriterLockSlim());

            typeof(WorldObject).GetField("<Sequences>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new SequenceManager());

            typeof(Creature).GetField("<DamageHistory>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                ?.SetValue(player, new DamageHistory(player));

            player.EmoteManager = new EmoteManager(player);
            player.EnchantmentManager = new EnchantmentManagerWithCaching(player);

            typeof(Creature).GetField("selectedTargets", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(player, new Dictionary<uint, WorldObjectInfo>());

            var vital = new CreatureVital(player, PropertyAttribute2nd.MaxHealth);
            vital.Current = 100;
            typeof(Creature).GetField("Vitals", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(player, new Dictionary<PropertyAttribute2nd, CreatureVital> { [PropertyAttribute2nd.MaxHealth] = vital });

            player.Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity);

            var po = new PhysicsObj();
            po.Position = new ACE.Server.Physics.Common.Position(player.Location);
            typeof(WorldObject).GetProperty("PhysicsObj", BindingFlags.Instance | BindingFlags.Public)
                ?.SetValue(player, po);

            return player;
        }

        private class TestMonster : Creature
        {
            public uint MaxHealthValue = 200;

            public TestMonster(Biota biota) : base(biota) { }

            public override int UpdateVital(CreatureVital vital, int newVal)
            {
                var before = vital.Current;
                vital.Current = (uint)Math.Clamp(newVal, 0, (int)MaxHealthValue);
                return (int)(vital.Current - before);
            }

            public override DeathMessage OnDeath(DamageHistoryInfo lastDamager, DamageType damageType, bool criticalHit = false)
            {
                // In unit tests, avoid GetDeathMessage which tries to access playerKiller.Session.Network
                return default;
            }
        }

        private static Creature CreateTestCreature(uint guid, double x, double y, double z, int maxHealth = 200)
        {
            var creature = (TestMonster)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(TestMonster));
            creature.MaxHealthValue = (uint)maxHealth;
            typeof(WorldObject).GetField("<Guid>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(creature, new ObjectGuid(guid));

            var biota = new Biota
            {
                Id = guid,
                PropertiesPosition = new Dictionary<PositionType, PropertiesPosition>(),
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>(),
                PropertiesEnchantmentRegistry = new List<PropertiesEnchantmentRegistry>()
            };
            biota.PropertiesAttribute2nd[PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd
            {
                InitLevel = (uint)maxHealth,
                CurrentLevel = (uint)maxHealth
            };

            typeof(WorldObject).GetField("<Biota>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(creature, biota);
            typeof(WorldObject).GetField("ephemeralPositions", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(creature, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("positionCache", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(creature, new Dictionary<PositionType, Position>());
            typeof(WorldObject).GetField("BiotaDatabaseLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(creature, new ReaderWriterLockSlim());

            typeof(WorldObject).GetField("<Sequences>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(creature, new SequenceManager());

            typeof(Creature).GetField("<DamageHistory>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                ?.SetValue(creature, new DamageHistory(creature));

            creature.EmoteManager = new EmoteManager(creature);
            creature.EnchantmentManager = new EnchantmentManagerWithCaching(creature);

            typeof(Creature).GetField("selectedTargets", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(creature, new Dictionary<uint, WorldObjectInfo>());

            var vital = new CreatureVital(creature, PropertyAttribute2nd.MaxHealth);
            vital.Current = (uint)maxHealth;
            typeof(Creature).GetField("Vitals", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(creature, new Dictionary<PropertyAttribute2nd, CreatureVital> { [PropertyAttribute2nd.MaxHealth] = vital });

            creature.Location = Vehicle.ToPosition(x, y, z, Quaternion.Identity);

            var po = new PhysicsObj();
            po.Position = new ACE.Server.Physics.Common.Position(creature.Location);
            typeof(WorldObject).GetProperty("PhysicsObj", BindingFlags.Instance | BindingFlags.Public)
                ?.SetValue(creature, po);

            return creature;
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

        [TestMethod]
        public void DamageFormula_ScalesAccuratelyAcrossSpeedSpectrum()
        {
            // Exact formula: 18.0 + 0.42 * v^2
            Assert.AreEqual(28.5f, VehicleImpact.CalculateDamage(5.0f), 0.001f);
            Assert.AreEqual(60.0f, VehicleImpact.CalculateDamage(10.0f), 0.001f);
            Assert.AreEqual(112.5f, VehicleImpact.CalculateDamage(15.0f), 0.001f);
            Assert.AreEqual(186.0f, VehicleImpact.CalculateDamage(20.0f), 0.001f);
            Assert.AreEqual(280.5f, VehicleImpact.CalculateDamage(25.0f), 0.001f);
            Assert.AreEqual(371.22f, VehicleImpact.CalculateDamage(29.0f), 0.001f);

            // Reverse speed yields identical kinetic damage
            Assert.AreEqual(60.0f, VehicleImpact.CalculateDamage(-10.0f), 0.001f);
            Assert.AreEqual(28.5f, VehicleImpact.CalculateDamage(-5.0f), 0.001f);

            // Zero speed baseline
            Assert.AreEqual(18.0f, VehicleImpact.CalculateDamage(0.0f), 0.001f);
        }

        [TestMethod]
        public void SpeedThresholdGate_Below5Mps_DealsZeroDamageAndNoKnockback()
        {
            var v = CreateTestJeep(0x70000001);
            var driver = CreateTestPlayer(0x50000001);
            v.SeatOccupants[0] = driver.Guid.Full;

            // Target right at front bumper
            var creature = CreateTestCreature(0x90000001, 1000.0, 2001.7, 100.0, maxHealth: 200);
            VehicleImpact.TestCandidates = new List<Creature> { creature };

            float[] testSpeeds = { 0.0f, 1.5f, 3.0f, 4.0f, 4.9f, -4.9f };
            foreach (var spd in testSpeeds)
            {
                v.State.Speed = spd;
                VehicleImpact.Step(v, driver);

                Assert.AreEqual(200u, creature.Health.Current, $"Speed {spd} must not deal damage");
                Assert.AreEqual(Vector3.Zero, creature.PhysicsObj.Velocity, $"Speed {spd} must not apply knockback");
                Assert.AreEqual(0, v.RamCooldowns.Count, "No cooldown recorded when under speed threshold");
            }
        }

        [TestMethod]
        public void SpeedThresholdGate_AtOrAbove5Mps_DealsDamageAndKnockback()
        {
            var v = CreateTestJeep(0x70000002);
            var driver = CreateTestPlayer(0x50000002);
            v.SeatOccupants[0] = driver.Guid.Full;
            v.State.Speed = 5.0f; // Exactly at threshold

            var creature = CreateTestCreature(0x90000002, 1000.0, 2001.7, 100.0, maxHealth: 200);
            VehicleImpact.TestCandidates = new List<Creature> { creature };

            VehicleImpact.Step(v, driver);

            // 18.0 + 0.42 * 25 = 28.5 damage, rounded to 28 via banker's rounding
            Assert.AreEqual(172u, creature.Health.Current, "5.0 m/s hit deals 28 bludgeon damage (banker's rounding of 28.5)");
            Assert.IsTrue(v.RamCooldowns.ContainsKey(creature.Guid.Full), "Cooldown recorded for hit target");
            Assert.AreNotEqual(Vector3.Zero, creature.PhysicsObj.Velocity, "Knockback applied to target");
        }

        [TestMethod]
        public void HitImmunityCooldown_PreventsDamageWithin075s()
        {
            var v = CreateTestJeep(0x70000003);
            var driver = CreateTestPlayer(0x50000003);
            v.SeatOccupants[0] = driver.Guid.Full;
            v.State.Speed = 10.0f; // 60 damage

            var creature = CreateTestCreature(0x90000003, 1000.0, 2001.7, 100.0, maxHealth: 200);
            VehicleImpact.TestCandidates = new List<Creature> { creature };

            // Step 1: Initial hit
            v.SimStep = 10;
            VehicleImpact.Step(v, driver);
            Assert.AreEqual(140u, creature.Health.Current, "Initial hit reduces health from 200 to 140");
            Assert.IsTrue(VehicleImpact.IsImmune(v, creature.Guid.Full));

            // Steps 2 to 22 (within 23 steps / 0.75s): Immune!
            for (uint step = 11; step <= 32; step++)
            {
                v.SimStep = step;
                VehicleImpact.Step(v, driver);
                Assert.AreEqual(140u, creature.Health.Current, $"Step {step} within cooldown must deal no damage");
            }

            // Step 24 (step 34 = 10 + 24 steps > 23 steps): Immunity expired!
            v.SimStep = 34;
            Assert.IsFalse(VehicleImpact.IsImmune(v, creature.Guid.Full), "Immunity must expire after 23 simulation steps");

            VehicleImpact.Step(v, driver);
            Assert.AreEqual(80u, creature.Health.Current, "Hit after cooldown expiration deals second 60 damage");
        }

        [TestMethod]
        public void KnockbackVector_CalculationAndApplication()
        {
            // Heading North (0 rad) -> forward = (0, 1, 0)
            var fwdNorth = new Vector3(0f, 1f, 0f);

            // Forward 5.0 m/s: 0.65 * 5 = 3.25 -> clamped to min 6.0
            var kb5 = VehicleImpact.CalculateKnockback(fwdNorth, 5.0f);
            Assert.AreEqual(0f, kb5.X, 0.001f);
            Assert.AreEqual(6.0f, kb5.Y, 0.001f);
            Assert.AreEqual(3.5f, kb5.Z, 0.001f);

            // Forward 10.0 m/s: 0.65 * 10 = 6.5
            var kb10 = VehicleImpact.CalculateKnockback(fwdNorth, 10.0f);
            Assert.AreEqual(0f, kb10.X, 0.001f);
            Assert.AreEqual(6.5f, kb10.Y, 0.001f);
            Assert.AreEqual(3.5f, kb10.Z, 0.001f);

            // Forward 20.0 m/s: 0.65 * 20 = 13.0
            var kb20 = VehicleImpact.CalculateKnockback(fwdNorth, 20.0f);
            Assert.AreEqual(0f, kb20.X, 0.001f);
            Assert.AreEqual(13.0f, kb20.Y, 0.001f);
            Assert.AreEqual(3.5f, kb20.Z, 0.001f);

            // Forward 29.0 m/s: 0.65 * 29 = 18.85 -> clamped to max 18.0
            var kb29 = VehicleImpact.CalculateKnockback(fwdNorth, 29.0f);
            Assert.AreEqual(0f, kb29.X, 0.001f);
            Assert.AreEqual(18.0f, kb29.Y, 0.001f);
            Assert.AreEqual(3.5f, kb29.Z, 0.001f);

            // Heading East (pi/2 rad) -> forward = (1, 0, 0)
            var fwdEast = new Vector3(1f, 0f, 0f);
            var kbEast = VehicleImpact.CalculateKnockback(fwdEast, 10.0f);
            Assert.AreEqual(6.5f, kbEast.X, 0.001f);
            Assert.AreEqual(0f, kbEast.Y, 0.001f);
            Assert.AreEqual(3.5f, kbEast.Z, 0.001f);

            // Reverse -10.0 m/s: travelDir is South -> (0, -6.5, 3.5)
            var kbRev = VehicleImpact.CalculateKnockback(fwdNorth, -10.0f);
            Assert.AreEqual(0f, kbRev.X, 0.001f);
            Assert.AreEqual(-6.5f, kbRev.Y, 0.001f);
            Assert.AreEqual(3.5f, kbRev.Z, 0.001f);

            // Verify application to creature physics object
            var v = CreateTestJeep(0x70000004);
            var driver = CreateTestPlayer(0x50000004);
            v.SeatOccupants[0] = driver.Guid.Full;
            v.State.Speed = 20.0f;

            var creature = CreateTestCreature(0x90000004, 1000.0, 2001.7, 100.0, maxHealth: 500);
            VehicleImpact.TestCandidates = new List<Creature> { creature };

            VehicleImpact.Step(v, driver);

            Assert.AreEqual(0f, creature.PhysicsObj.Velocity.X, 0.01f);
            Assert.AreEqual(13.0f, creature.PhysicsObj.Velocity.Y, 0.01f);
            Assert.AreEqual(3.5f, creature.PhysicsObj.Velocity.Z, 0.01f);
        }

        [TestMethod]
        public void DriverAttribution_AndFatalDamageResolution()
        {
            var v = CreateTestJeep(0x70000005);
            var driver = CreateTestPlayer(0x50000005);
            v.SeatOccupants[0] = driver.Guid.Full;
            v.State.Speed = 10.0f; // 60 damage

            // Creature with only 40 health (lethal hit)
            var creature = CreateTestCreature(0x90000005, 1000.0, 2001.7, 100.0, maxHealth: 40);
            VehicleImpact.TestCandidates = new List<Creature> { creature };

            driver.CreatureKills = 0;

            VehicleImpact.Step(v, driver);

            // Creature is dead
            Assert.AreEqual(0u, creature.Health.Current, "Creature health reduced to 0");
            Assert.IsTrue(creature.IsDead, "Creature IsDead flag is true");

            // Driver attribution
            Assert.AreEqual(driver.Guid.Full, creature.DamageHistory.LastDamager.Guid.Full, "Last damager attributed to driver");
            Assert.AreEqual(1, driver.CreatureKills, "Driver CreatureKills incremented natively on fatal ram");
        }

        [TestMethod]
        public void ReverseRamming_UsesRearBumperOffsetAndNegativeDirection()
        {
            var v = CreateTestJeep(0x70000006);
            var driver = CreateTestPlayer(0x50000006);
            v.SeatOccupants[0] = driver.Guid.Full;
            v.State.Speed = -10.0f; // Reverse gear, 60 damage

            // Rear bumper is at Y = 2000.0 - 1.7 = 1998.3
            var rearCreature = CreateTestCreature(0x90000006, 1000.0, 1998.3, 100.0, maxHealth: 200);
            // Front creature is at front bumper Y = 2000.0 + 1.7 = 2001.7
            var frontCreature = CreateTestCreature(0x90000007, 1000.0, 2001.7, 100.0, maxHealth: 200);

            VehicleImpact.TestCandidates = new List<Creature> { rearCreature, frontCreature };

            VehicleImpact.Step(v, driver);

            // Rear creature hit
            Assert.AreEqual(140u, rearCreature.Health.Current, "Rear creature hit in reverse gear");
            Assert.AreEqual(-6.5f, rearCreature.PhysicsObj.Velocity.Y, 0.01f, "Rear creature knocked southward");
            Assert.AreEqual(3.5f, rearCreature.PhysicsObj.Velocity.Z, 0.01f, "Rear creature lifted upward");

            // Front creature missed
            Assert.AreEqual(200u, frontCreature.Health.Current, "Front creature untouched while in reverse");
            Assert.AreEqual(Vector3.Zero, frontCreature.PhysicsObj.Velocity, "Front creature velocity untouched");
        }

        [TestMethod]
        public void BumperCapsuleGeometry_LateralAndVerticalFiltering()
        {
            var v = CreateTestJeep(0x70000008);
            var driver = CreateTestPlayer(0x50000008);
            v.SeatOccupants[0] = driver.Guid.Full;
            v.State.Speed = 10.0f;

            // Center of front bumper: (1000, 2001.7, 100)
            // Transverse segment extends from X = 999.16 to X = 1000.84 with radius 0.84m (total reach strictly 1.68m from centerline)
            var hitCenter = CreateTestCreature(0x90000010, 1000.0, 2001.7, 100.0, maxHealth: 200);
            var hitLeftEdge = CreateTestCreature(0x90000011, 999.16, 2001.7, 100.0, maxHealth: 200);
            var hitRightEdge = CreateTestCreature(0x90000012, 1000.84, 2001.7, 100.0, maxHealth: 200);
            // Lateral reach boundary checks: ±1.67m (inside 1.68m reach -> damage) vs ±1.69m (outside 1.68m reach -> no damage)
            var hitRightReach = CreateTestCreature(0x90000016, 1001.67, 2001.7, 100.0, maxHealth: 200); // offset +1.67m
            var missRightReach = CreateTestCreature(0x90000017, 1001.69, 2001.7, 100.0, maxHealth: 200); // offset +1.69m
            var hitLeftReach = CreateTestCreature(0x90000018, 998.33, 2001.7, 100.0, maxHealth: 200); // offset -1.67m
            var missLeftReach = CreateTestCreature(0x90000019, 998.31, 2001.7, 100.0, maxHealth: 200); // offset -1.69m
            var missLateral = CreateTestCreature(0x90000013, 1004.0, 2001.7, 100.0, maxHealth: 200); // 3.16m outside bumper edge
            var missVerticalHigh = CreateTestCreature(0x90000014, 1000.0, 2001.7, 120.0, maxHealth: 200); // 20m above
            var missVerticalLow = CreateTestCreature(0x90000015, 1000.0, 2001.7, 80.0, maxHealth: 200); // 20m below

            VehicleImpact.TestCandidates = new List<Creature>
            {
                hitCenter, hitLeftEdge, hitRightEdge,
                hitRightReach, missRightReach, hitLeftReach, missLeftReach,
                missLateral, missVerticalHigh, missVerticalLow
            };

            VehicleImpact.Step(v, driver);

            Assert.AreEqual(140u, hitCenter.Health.Current, "Center target hit");
            Assert.AreEqual(140u, hitLeftEdge.Health.Current, "Left edge target hit");
            Assert.AreEqual(140u, hitRightEdge.Health.Current, "Right edge target hit");
            Assert.AreEqual(140u, hitRightReach.Health.Current, "Right reach +1.67m target hit (inside 1.68m reach)");
            Assert.AreEqual(200u, missRightReach.Health.Current, "Right reach +1.69m target missed (outside 1.68m reach)");
            Assert.AreEqual(140u, hitLeftReach.Health.Current, "Left reach -1.67m target hit (inside 1.68m reach)");
            Assert.AreEqual(200u, missLeftReach.Health.Current, "Left reach -1.69m target missed (outside 1.68m reach)");
            Assert.AreEqual(200u, missLateral.Health.Current, "Wide lateral target missed");
            Assert.AreEqual(200u, missVerticalHigh.Health.Current, "High airborne target missed");
            Assert.AreEqual(200u, missVerticalLow.Health.Current, "Deep underground target missed");
        }

        [TestMethod]
        public void BumperCapsuleGeometry_LateralReachBoundary_Strict168mPrecision()
        {
            var v = CreateTestJeep(0x70000030);
            var driver = CreateTestPlayer(0x50000030);
            v.SeatOccupants[0] = driver.Guid.Full;
            v.State.Speed = 10.0f;

            // Vehicle at (1000, 2000, 100), front bumper at Y = 2001.7
            // Total reach from centerline = BumperHalfWidth (0.84m) + BumperRadius (0.84m) = 1.68m
            var hitRight = CreateTestCreature(0x90000030, 1001.67, 2001.7, 100.0, maxHealth: 200); // +1.67m offset
            var missRight = CreateTestCreature(0x90000031, 1001.69, 2001.7, 100.0, maxHealth: 200); // +1.69m offset
            var hitLeft = CreateTestCreature(0x90000032, 998.33, 2001.7, 100.0, maxHealth: 200);   // -1.67m offset
            var missLeft = CreateTestCreature(0x90000033, 998.31, 2001.7, 100.0, maxHealth: 200);   // -1.69m offset

            VehicleImpact.TestCandidates = new List<Creature> { hitRight, missRight, hitLeft, missLeft };

            VehicleImpact.Step(v, driver);

            Assert.AreEqual(140u, hitRight.Health.Current, "Creature at +1.67m takes damage (inside 1.68m reach)");
            Assert.AreEqual(200u, missRight.Health.Current, "Creature at +1.69m takes NO damage (outside 1.68m reach)");
            Assert.AreEqual(140u, hitLeft.Health.Current, "Creature at -1.67m takes damage (inside 1.68m reach)");
            Assert.AreEqual(200u, missLeft.Health.Current, "Creature at -1.69m takes NO damage (outside 1.68m reach)");
        }

        [TestMethod]
        public void DriverPresenceGate_UnpilotedVehicleDealsNoDamage()
        {
            var v = CreateTestJeep(0x70000009);
            v.SeatOccupants[0] = 0; // Empty driver seat
            v.State.Speed = 20.0f; // High speed

            var creature = CreateTestCreature(0x90000009, 1000.0, 2001.7, 100.0, maxHealth: 200);
            VehicleImpact.TestCandidates = new List<Creature> { creature };

            VehicleImpact.Step(v, null);

            Assert.AreEqual(200u, creature.Health.Current, "Unpiloted vehicle deals 0 damage");
            Assert.AreEqual(Vector3.Zero, creature.PhysicsObj.Velocity, "Unpiloted vehicle applies no knockback");
        }

        [TestMethod]
        public void TargetEligibility_ExcludesIneligibleCreatures()
        {
            var v = CreateTestJeep(0x7000000A);
            var driver = CreateTestPlayer(0x5000000A);
            v.SeatOccupants[0] = driver.Guid.Full;
            v.State.Speed = 15.0f;

            // 1. Dead creature
            var deadCreature = CreateTestCreature(0x90000020, 1000.0, 2001.7, 100.0, maxHealth: 200);
            deadCreature.Health.Current = 0;
            typeof(Creature).GetField("<IsDead>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                ?.SetValue(deadCreature, true);

            // 2. Indoor creature (dungeon cell)
            var indoorCreature = CreateTestCreature(0x90000021, 1000.0, 2001.7, 100.0, maxHealth: 200);
            indoorCreature.Location = new Position(0x00010100, new Vector3(1000f, 2001.7f, 100f), Quaternion.Identity);

            // 3. Teleporting creature
            var teleportingCreature = CreateTestCreature(0x90000022, 1000.0, 2001.7, 100.0, maxHealth: 200);
            teleportingCreature.Teleporting = true;

            // 4. Non-attackable peaceful creature
            var peaceCreature = CreateTestCreature(0x90000023, 1000.0, 2001.7, 100.0, maxHealth: 200);
            peaceCreature.Attackable = false;

            // 5. Seated player
            var seatedPlayer = CreateTestPlayer(0x50000024, 1000.0, 2001.7, 100.0);
            VehicleManager.SetSeatedForTesting(seatedPlayer, v, 1); // seated in shotgun seat

            // 6. Driver himself
            var driverTarget = driver;

            VehicleImpact.TestCandidates = new List<Creature>
            {
                deadCreature, indoorCreature, teleportingCreature, peaceCreature, seatedPlayer, driverTarget
            };

            VehicleImpact.Step(v, driver);

            Assert.IsFalse(VehicleImpact.IsEligibleTarget(deadCreature, driver), "Dead creature must not be eligible");
            Assert.IsFalse(VehicleImpact.IsEligibleTarget(indoorCreature, driver), "Indoor creature must not be eligible");
            Assert.IsFalse(VehicleImpact.IsEligibleTarget(teleportingCreature, driver), "Teleporting creature must not be eligible");
            Assert.IsFalse(VehicleImpact.IsEligibleTarget(peaceCreature, driver), "Peaceful creature must not be eligible");
            Assert.IsFalse(VehicleImpact.IsEligibleTarget(seatedPlayer, driver), "Seated player must not be eligible");
            Assert.IsFalse(VehicleImpact.IsEligibleTarget(driverTarget, driver), "Driver must not be eligible to ram self");
        }
    }
}
