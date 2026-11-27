using System;
using ACE.Entity;
using ACE.Entity.Models;
using ACE.Server.WorldObjects;

namespace ACE.Server.Vehicles.Deployables
{
    /// <summary>
    /// Battery Capacitor Unit (WCID 4000013, Unified ISO 6780 Full Pallet).
    /// 600 kJ capacitor bank buffer with 5-bar state-of-charge display.
    /// Stores excess microgrid power and buffers night/cloud deficits and weapon firing spikes.
    /// </summary>
    public class BatteryDeployable : DeployableBase
    {
        public const uint BatteryWeenieClassId = 4_000_013;
        public const float MaxCapacityJoules = 600000.0f; // 600 kJ

        public virtual float CapacityJoules => MaxCapacityJoules;
        public float CapacitorJoules { get; set; }
        public override float EnergyStoredJoules => CapacitorJoules;
        public override float EnergyCapacityJoules => CapacityJoules;

        public override PalletCargoState CaptureCargoState() => new PalletCargoState
        {
            HasState = true,
            AmmoRemaining = AmmoRemaining,
            FuelRemaining = FuelRemaining,
            EnergyStoredJoules = CapacitorJoules,
            ReloadTimerS = 0f,
            OriginLandblockId = OriginLandblockId,
        };

        public override void RestoreCargoState(PalletCargoState state)
        {
            if (state.OriginLandblockId != 0)
                OriginLandblockId = state.OriginLandblockId;
            if (!state.HasState) return;
            CapacitorJoules = Math.Clamp(state.EnergyStoredJoules, 0.0f, CapacityJoules);
        }

        public int StateOfChargeBars
        {
            get
            {
                float cap = CapacityJoules;
                if (CapacitorJoules <= 0.0f || cap <= 0.0f) return 0;
                if (CapacitorJoules >= cap) return 5;
                return (int)Math.Floor(CapacitorJoules / (cap / 5.0f));
            }
        }

        public BatteryDeployable(Weenie weenie, ObjectGuid guid, Vehicle parentVehicle = null, Player deployer = null)
            : base(weenie, guid, parentVehicle, deployer)
        {
            Kind = DeployableKind.BatteryUnit;
            Pallet = PalletSize.Full;
        }

        public static Weenie BuildWeenie(Vehicle parentVehicle = null, Player deployer = null)
        {
            return BuildDeployableWeenie(
                BatteryWeenieClassId,
                "hbdeployable_battery",
                "Battery Capacitor Bank",
                "600 kJ capacitor bank with 5-bar state of charge. Buffers solar/generator microgrid power."
            );
        }

        public void Charge(float joules)
        {
            if (!float.IsFinite(joules) || joules <= 0.0f) return;
            CapacitorJoules = Math.Clamp(CapacitorJoules + joules, 0.0f, CapacityJoules);
        }

        public bool TryDischarge(float joules)
        {
            if (!float.IsFinite(joules) || joules < 0.0f) return false;
            if (CapacitorJoules >= joules)
            {
                CapacitorJoules -= joules;
                return true;
            }
            return false;
        }
    }
}
