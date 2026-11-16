using System;
using System.Collections.Generic;
using System.Numerics;
using ACE.Common;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Network.GameEvent.Events;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WorldObjects;

namespace ACE.Server.Vehicles
{
    public static class VehicleImpact
    {
        public const float SpeedThreshold = 5.0f;
        public const float CooldownSeconds = 0.75f;
        public const uint CooldownSteps = 23;
        public const float BumperOffset = 1.7f;
        public const float BumperHalfWidth = 0.84f;
        public const float BumperRadius = 0.84f;

        public static List<Creature> TestCandidates = null;

        private static readonly List<Creature> knownBuffer = new List<Creature>();
        private static readonly List<Creature> candidateBuffer = new List<Creature>();
        private static Vehicle candidatesFor;
        private static long candidatesTick = -1;

        public static float CalculateDamage(float speed)
        {
            var s = Math.Abs(speed);
            return 18.0f + 0.42f * s * s;
        }

        public static Vector3 CalculateKnockback(Vector3 forward, float speed)
        {
            var s = Math.Abs(speed);
            var travelDir = speed >= 0 ? forward : -forward;
            var clampedMag = Math.Clamp(0.65f * s, 6.0f, 18.0f);
            return travelDir * clampedMag + new Vector3(0f, 0f, 3.5f);
        }

        public static bool IsImmune(Vehicle v, uint creatureGuid)
        {
            if (v.RamCooldowns.TryGetValue(creatureGuid, out var cd))
            {
                if (v.SimStep < cd.DueStep && (DateTime.UtcNow - cd.HitUtc).TotalSeconds < CooldownSeconds)
                    return true;
            }
            return false;
        }

        public static void RecordHit(Vehicle v, uint creatureGuid)
        {
            v.RamCooldowns[creatureGuid] = new Vehicle.RamCooldown
            {
                HitUtc = DateTime.UtcNow,
                DueStep = v.SimStep + CooldownSteps
            };

            if (v.RamCooldowns.Count > 64)
                PruneCooldowns(v);
        }

        private static void PruneCooldowns(Vehicle v)
        {
            var now = DateTime.UtcNow;
            var toRemove = new List<uint>();
            foreach (var (guid, cd) in v.RamCooldowns)
            {
                if (v.SimStep >= cd.DueStep || (now - cd.HitUtc).TotalSeconds >= CooldownSeconds)
                    toRemove.Add(guid);
            }
            foreach (var guid in toRemove)
                v.RamCooldowns.Remove(guid);
        }

        public static bool IsEligibleTarget(Creature c, Player driver)
        {
            if (c == null || c.IsDestroyed || c.PhysicsObj == null || c.Location == null)
                return false;

            if (c.Vitals == null || !c.Vitals.ContainsKey(PropertyAttribute2nd.MaxHealth) || c.IsDead)
                return false;

            if (c.Location.Indoors)
                return false;

            if (c is Player victim)
            {
                if (!VehicleManager.GunPlayersThisTick || victim == driver || VehicleManager.IsSeated(victim) || VehicleBailout.IsFalling(victim))
                    return false;
            }
            else
            {
                if (!c.Attackable || c.IsNPC || c is Vendor)
                    return false;
            }

            if (c.Teleporting)
                return false;

            if (driver != null && !driver.CanDamage(c))
                return false;

            return true;
        }

        public static List<Creature> GetCandidates(Vehicle v, Player driver, float reach = 6.0f)
        {
            if (TestCandidates != null)
                return TestCandidates;

            if (candidatesFor == v && candidatesTick == VehicleManager.TickNumber)
                return candidateBuffer;

            candidatesFor = v;
            candidatesTick = VehicleManager.TickNumber;
            candidateBuffer.Clear();

            if (driver?.PhysicsObj?.ObjMaint != null)
            {
                driver.PhysicsObj.ObjMaint.CopyKnownCreaturesTo(knownBuffer);
            }

            if (knownBuffer.Count == 0)
            {
                var x = v.State.X;
                var y = v.State.Y;
                var continent = y >= Vehicle.DericostYOffset ? 1 : 0;
                var localY = continent == 1 ? y - Vehicle.DericostYOffset : y;
                var x0 = (int)Math.Floor((x - reach) / 192.0);
                var x1 = (int)Math.Floor((x + reach) / 192.0);
                var y0 = (int)Math.Floor((localY - reach) / 192.0);
                var y1 = (int)Math.Floor((localY + reach) / 192.0);

                for (var lx = x0; lx <= x1; lx++)
                {
                    for (var ly = y0; ly <= y1; ly++)
                    {
                        var lb = LandblockManager.GetLoadedLandblock(continent, lx, ly);
                        if (lb == null) continue;
                        foreach (var wo in lb.GetAllWorldObjectsForDiagnostics())
                        {
                            if (wo is Creature c)
                                knownBuffer.Add(c);
                        }
                    }
                }
            }

            foreach (var c in knownBuffer)
            {
                if (IsEligibleTarget(c, driver))
                    candidateBuffer.Add(c);
            }
            knownBuffer.Clear();
            return candidateBuffer;
        }

        public static void Step(Vehicle v, Player driver)
        {
            if (v == null || driver == null) return;
            var speed = (float)v.State.Speed;
            if (Math.Abs(speed) < SpeedThreshold) return;

            var heading = v.State.Heading;
            var sinH = (float)Math.Sin(heading);
            var cosH = (float)Math.Cos(heading);

            var fwd = new Vector3(sinH, cosH, 0f);
            var right = new Vector3(cosH, -sinH, 0f);

            var vPos = new Vector3((float)v.State.X, (float)v.State.Y, (float)v.State.Z);
            var forwardOffset = speed >= 0 ? BumperOffset : -BumperOffset;
            var bumperCenter = vPos + fwd * forwardOffset;

            var segA = bumperCenter - right * BumperHalfWidth;
            var segB = bumperCenter + right * BumperHalfWidth;
            var segAB = segB - segA;
            var segLenSq = Math.Max(0.001f, segAB.LengthSquared());

            var candidates = GetCandidates(v, driver, reach: 6.0f);
            foreach (var target in candidates)
            {
                if (!IsEligibleTarget(target, driver)) continue;

                if (IsImmune(v, target.Guid.Full))
                    continue;

                var (cx, cy, cz) = Vehicle.ToGlobal(target.Location);
                var cPos = new Vector3((float)cx, (float)cy, (float)cz);
                var hTarget = Math.Max(0.5f, target.PhysicsObj.GetHeight());

                // Vertical overlap
                if (cz > vPos.Z + 1.8f || (cz + hTarget) < vPos.Z - 0.5f)
                    continue;

                // Horizontal distance to segment AB
                var ap = new Vector2(cPos.X - segA.X, cPos.Y - segA.Y);
                var ab2 = new Vector2(segAB.X, segAB.Y);
                var t = Math.Clamp(Vector2.Dot(ap, ab2) / segLenSq, 0f, 1f);
                var closestPoint = new Vector2(segA.X, segA.Y) + ab2 * t;
                var distSq = Vector2.DistanceSquared(new Vector2(cPos.X, cPos.Y), closestPoint);

                // Capsule hull reach: total lateral reach from vehicle centerline is strictly
                // BumperHalfWidth (0.84m) + BumperRadius (0.84m) = 1.68m
                var hitDist = BumperRadius;
                if (distSq > hitDist * hitDist)
                    continue;

                // Collision confirmed
                RecordHit(v, target.Guid.Full);
                ApplyImpact(v, driver, target, speed, fwd, bumperCenter);
            }
        }

        private static void ApplyImpact(Vehicle v, Player driver, Creature target, float speed, Vector3 fwd, Vector3 bumperCenter)
        {
            var damage = CalculateDamage(speed);
            var kb = CalculateKnockback(fwd, speed);

            // Apply velocity knockback to physics object and broadcast
            target.PhysicsObj?.set_velocity(kb, true);
            if (target.Sequences != null)
                target.SendUpdatePosition();

            // Deal bludgeon damage attributed to driver
            uint dealt = 0;
            if (target is Player victim)
            {
                var taken = victim.TakeDamage(driver, DamageType.Bludgeon, damage, BodyPart.Chest, false);
                dealt = (uint)Math.Max(0, taken);
            }
            else
            {
                dealt = target.TakeDamage(driver, DamageType.Bludgeon, damage, false);
            }

            // Broadcast wire event 17 (RamHit)
            var impactPos = Vehicle.ToPosition(bumperCenter.X, bumperCenter.Y, bumperCenter.Z, Quaternion.Identity);
            VehicleManager.BroadcastEvent(
                v,
                VehicleEventKind.RamHit,
                target.Guid.Full,
                Math.Abs(speed),
                at: impactPos,
                alsoTo: driver,
                aux: (uint)Math.Round(damage),
                velocity: kb);

            if (target.IsAlive)
            {
                if (dealt > 0)
                {
                    driver.Session?.Network.EnqueueSend(new GameEventAttackerNotification(
                        driver.Session, target.Name, DamageType.Bludgeon,
                        (float)dealt / Math.Max(1u, target.Health.MaxValue), dealt, false, AttackConditions.None));
                    target.EnqueueBroadcast(new GameMessageSound(target.Guid, Sound.HitFlesh1, 0.5f));
                    target.EmoteManager?.OnDamage(driver);
                }
                driver.OnAttackMonster(target);
            }
        }
    }
}
