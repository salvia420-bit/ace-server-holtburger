using System;
using System.Numerics;
using ACE.Entity;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.Vehicles.AirDefense;
using ACE.Server.WorldObjects;

namespace ACE.Server.Vehicles.Deployables
{
    /// <summary>
    /// Autonomous Missile Turret (WCID 4000014, Full Pallet).
    /// Cued by Air Radar (RadarStation), rises suddenly on pneumatic cylinders (0.35s to 0.85m),
    /// unlocks agile 3-axis tracking, and fires 4 homing SAMs via Vehicle_DeployableFire (0x090C) with 12s reload.
    /// </summary>
    public class MissileTurretDeployable : DeployableBase
    {
        public const uint MissileTurretWeenieClassId = 4_000_014;
        public const float TargetElevationM = 0.85f;
        public const float RiseDurationS = 0.35f;
        public const float ReloadDurationS = 12.0f;
        public const ushort MaxAmmo = 4;
        public const float StandbyPowerWatts = 1500.0f;

        public override float PowerWatts => (IsPacked || !IsActive || IsStowed) ? 0.0f : StandbyPowerWatts;
        public override ushort AmmoRemaining { get; set; } = MaxAmmo;

        public float ReloadTimerS { get; set; } = 0.0f;
        public bool IsReloading => ReloadTimerS > 0.0f;

        public override PalletCargoState CaptureCargoState() => new PalletCargoState
        {
            HasState = true,
            AmmoRemaining = AmmoRemaining,
            FuelRemaining = FuelRemaining,
            EnergyStoredJoules = EnergyStoredJoules,
            ReloadTimerS = ReloadTimerS,
            OriginLandblockId = OriginLandblockId,
        };

        public override void RestoreCargoState(PalletCargoState state)
        {
            if (state.OriginLandblockId != 0)
                OriginLandblockId = state.OriginLandblockId;
            if (!state.HasState) return;
            AmmoRemaining = Math.Min(MaxAmmo, state.AmmoRemaining);
            ReloadTimerS = Math.Max(0.0f, state.ReloadTimerS);
        }

        public MissileTurretDeployable(Weenie weenie, ObjectGuid guid, Vehicle parentVehicle = null, Player deployer = null)
            : base(weenie, guid, parentVehicle, deployer)
        {
            Kind = DeployableKind.MissileTurret;
            Pallet = PalletSize.Full;
            OnlineFlags = DeployableOnlineFlags.Active;
        }

        public static Weenie BuildWeenie(Vehicle parentVehicle = null, Player deployer = null)
        {
            return BuildDeployableWeenie(
                MissileTurretWeenieClassId,
                "hbdeployable_missileturret",
                "Autonomous Air-Defense Missile Turret",
                "Pneumatic 4-tube SAM launcher. Cued by Air Radar with 3-axis agile tracking and 12s reload."
            );
        }

        public void CueTarget(Vector3 targetPos)
        {
            var dir = targetPos - GlobalPosition;
            if (dir.LengthSquared() > 0.001f)
            {
                dir = Vector3.Normalize(dir);
                YawRad = (float)Math.Atan2(dir.X, dir.Y);
                PitchRad = (float)Math.Asin(Math.Clamp(dir.Z, -1.0f, 1.0f));
            }
        }

        public void AdvanceRise(float dt)
        {
            if (!float.IsFinite(dt) || dt <= 0.0f) return;
            ElevationM = Math.Min(TargetElevationM, ElevationM + (TargetElevationM / RiseDurationS) * dt);
        }

        public bool FireSalvo(uint targetGuid, Vector3 targetPos)
        {
            if (Location == null || !IsPowered) return false;
            if (ElevationM < TargetElevationM || AmmoRemaining == 0 || IsReloading)
                return false;

            AmmoRemaining = 0;
            ReloadTimerS = ReloadDurationS;

            var muzzleLocal = Position + new Vector3(0f, 0f, ElevationM + 0.5f);
            var muzzleGlobal = GlobalPosition + new Vector3(0f, 0f, ElevationM + 0.5f);
            var dir = targetPos - muzzleGlobal;
            var vel = dir.LengthSquared() > 0.001f ? Vector3.Normalize(dir) * 250.0f : Vector3.UnitY * 250.0f;

            var msg = new VehicleDeployableFireMsg
            {
                DeployableGuid = Guid.Full,
                WeaponKind = (uint)DeployableWeaponKind.SAM,
                Step = 0,
                TargetGuid = targetGuid,
                Cell = Location != null ? Location.Cell : 0,
                Muzzle = muzzleLocal,
                TargetPos = targetPos,
                Velocity = vel,
                EnergyJoules = 0f,
                BurstCount = 4,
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

            if (ReloadTimerS > 0.0f)
            {
                ReloadTimerS = Math.Max(0.0f, ReloadTimerS - (float)elapsedSeconds);
                if (ReloadTimerS == 0.0f)
                {
                    AmmoRemaining = MaxAmmo;
                    BroadcastState();
                }
            }

            // Autonomous cueing via AirDefenseRegistry (filtered by owner/town RadarIff policy)
            var hostile = Economy.SiegeManager.FindNearestHostileForTurret(this, 32187.0f);
            if (hostile.HasValue)
            {
                AdvanceRise((float)elapsedSeconds);
                CueTarget(hostile.Value.WorldPos);

                if (ElevationM >= TargetElevationM && AmmoRemaining > 0 && !IsReloading)
                {
                    FireSalvo(hostile.Value.VehicleGuid, hostile.Value.WorldPos);
                }
            }
        }
    }
}
