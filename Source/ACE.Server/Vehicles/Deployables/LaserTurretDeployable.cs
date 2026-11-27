using System;
using System.Linq;
using System.Numerics;
using ACE.Entity;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.Vehicles.AirDefense;
using ACE.Server.WorldObjects;

namespace ACE.Server.Vehicles.Deployables
{
    /// <summary>
    /// Heavy Laser Turret (WCID 4000017, Unified ISO 6780 Full Pallet).
    /// Cued by Air Radar and Ground Radar (850m line of sight).
    /// Fires instant hitscan burst of red laser light consuming 120 kJ grid energy per shot via Vehicle_DeployableFire (0x090C).
    /// </summary>
    public class LaserTurretDeployable : DeployableBase
    {
        public const uint LaserTurretWeenieClassId = 4_000_017;
        public const float StandbyPowerWatts = 2000.0f;
        public const float MaxRangeM = 850.0f;
        public const float EnergyCostJoules = 120000.0f; // 120 kJ

        public override float PowerWatts => (IsPacked || !IsActive || IsStowed) ? 0.0f : StandbyPowerWatts;

        private double _fireCooldownS = 0.0;

        public LaserTurretDeployable(Weenie weenie, ObjectGuid guid, Vehicle parentVehicle = null, Player deployer = null)
            : base(weenie, guid, parentVehicle, deployer)
        {
            Kind = DeployableKind.HeavyLaserTurret;
            Pallet = PalletSize.Full;
            OnlineFlags = DeployableOnlineFlags.Active;
        }

        public static Weenie BuildWeenie(Vehicle parentVehicle = null, Player deployer = null)
        {
            return BuildDeployableWeenie(
                LaserTurretWeenieClassId,
                "hbdeployable_laserturret",
                "High-Energy Laser Air/Ground Defense Turret",
                "850m line-of-sight hitscan laser turret. Dual-cued by Air/Ground radar; consumes 120 kJ grid energy."
            );
        }

        public bool TryFire(uint targetGuid, Vector3 targetPos)
        {
            if (Location == null || !IsPowered) return false;
            float range = Vector3.Distance(GlobalPosition, targetPos);
            if (range > MaxRangeM) return false;

            // Must have connected MicroGrid with at least 120 kJ stored energy
            if (Grid == null || !Grid.TryDischargeEnergy(EnergyCostJoules))
                return false;

            var muzzleLocal = Position + new Vector3(0f, 0f, 0.7f);
            var muzzleGlobal = GlobalPosition + new Vector3(0f, 0f, 0.7f);
            var dir = targetPos - muzzleGlobal;
            var normDir = dir.LengthSquared() > 0.001f ? Vector3.Normalize(dir) : Vector3.UnitY;

            YawRad = (float)Math.Atan2(normDir.X, normDir.Y);
            PitchRad = (float)Math.Asin(Math.Clamp(normDir.Z, -1.0f, 1.0f));

            var msg = new VehicleDeployableFireMsg
            {
                DeployableGuid = Guid.Full,
                WeaponKind = (uint)DeployableWeaponKind.Laser,
                Step = 0,
                TargetGuid = targetGuid,
                Cell = Location != null ? Location.Cell : 0,
                Muzzle = muzzleLocal,
                TargetPos = targetPos,
                Velocity = normDir * 299792458.0f, // Instant hitscan
                EnergyJoules = EnergyCostJoules,
                BurstCount = 1,
            };

            var deployer = DeployerPlayerGuid != 0 ? PlayerManager.GetOnlinePlayer(DeployerPlayerGuid) : null;
            VehicleManager.BroadcastNear(Location, 2000.0f, deployer, () => msg);
            BroadcastState();
            return true;
        }

        public override void Tick(double elapsedSeconds)
        {
            base.Tick(elapsedSeconds);
            if (!double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0.0) return;
            if (!IsPowered) return;
            if (Economy.SiegeManager.IsTurretBrownedOut(this)) return;

            if (_fireCooldownS > 0.0)
            {
                _fireCooldownS = Math.Max(0.0, _fireCooldownS - elapsedSeconds);
                return;
            }

            // Dual sensor cueing: Air radar first, then Ground radar (filtered by owner/town RadarIff policy)
            var airHostile = Economy.SiegeManager.FindNearestHostileForTurret(this, MaxRangeM);
            if (airHostile.HasValue)
            {
                if (TryFire(airHostile.Value.VehicleGuid, airHostile.Value.WorldPos))
                {
                    _fireCooldownS = 2.0; // 2s cycle
                    return;
                }
            }

            // Check Ground radar
            GroundRadarDeployable groundRadar = null;
            if (Grid != null)
            {
                groundRadar = Grid.Units.OfType<GroundRadarDeployable>().FirstOrDefault(r => r.IsPowered && Economy.SiegeManager.CanTurretUseGroundRadar(this, r));
            }
            if (groundRadar == null)
            {
                groundRadar = DeployableManager.FindNearbyGlobal<GroundRadarDeployable>(GlobalPosition, MaxRangeM, includeInactive: false, r => r.IsPowered && Economy.SiegeManager.CanTurretUseGroundRadar(this, r));
            }

            if (groundRadar != null && groundRadar.FindNearestGroundContact(out var targetGuid, out var targetPos, out _, MaxRangeM))
            {
                if (TryFire(targetGuid, targetPos))
                {
                    _fireCooldownS = 2.0;
                }
            }
        }
    }
}
