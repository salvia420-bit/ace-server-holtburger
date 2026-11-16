using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace ACE.Server.Vehicles.Deployables
{
    /// <summary>
    /// Wireless power distribution grid centered on a Flux Pod within an axis-aligned ±75m (150m cube) volume.
    /// Aggregates power generation and consumption, and charges/discharges battery capacitor banks.
    /// </summary>
    public class MicroGrid
    {
        public const float HalfVolumeM = 75.0f; // ±75m (150m cube)

        private readonly object _lock = new object();
        public Vector3 Center { get; set; }
        public FluxPodDeployable Pod { get; }

        private readonly List<DeployableBase> _units = new List<DeployableBase>();
        public IReadOnlyList<DeployableBase> Units
        {
            get
            {
                lock (_lock)
                {
                    return _units.ToList();
                }
            }
        }

        public MicroGrid(FluxPodDeployable pod)
        {
            Pod = pod;
            Center = pod != null ? pod.Position : Vector3.Zero;
        }

        public MicroGrid(Vector3 center)
        {
            Center = center;
        }

        public bool Contains(Vector3 point)
        {
            return Math.Abs(point.X - Center.X) <= HalfVolumeM &&
                   Math.Abs(point.Y - Center.Y) <= HalfVolumeM &&
                   Math.Abs(point.Z - Center.Z) <= HalfVolumeM;
        }

        public void Register(DeployableBase unit)
        {
            if (unit == null) return;
            lock (_lock)
            {
                if (!_units.Contains(unit))
                {
                    _units.Add(unit);
                    unit.Grid = this;
                }
            }
        }

        public void Unregister(DeployableBase unit)
        {
            if (unit == null) return;
            lock (_lock)
            {
                if (_units.Remove(unit))
                {
                    if (unit.Grid == this)
                        unit.Grid = null;
                }
            }
        }

        public float TotalGenerationWatts()
        {
            float total = 0f;
            lock (_lock)
            {
                foreach (var u in _units)
                {
                    if (u.IsPacked || !u.IsActive) continue;
                    if (u.Kind == DeployableKind.SolarPanels || u.Kind == DeployableKind.PowerGenerator)
                        total += u.PowerWatts;
                }
            }
            return total;
        }

        public float TotalConsumptionWatts()
        {
            float total = 0f;
            lock (_lock)
            {
                foreach (var u in _units)
                {
                    if (u.IsPacked || !u.IsActive) continue;
                    if (u.Kind == DeployableKind.GroundRadar) total += 500.0f;
                    else if (u.Kind == DeployableKind.MissileTurret) total += 1500.0f;
                    else if (u.Kind == DeployableKind.MortarTurret) total += 800.0f;
                    else if (u.Kind == DeployableKind.HeavyLaserTurret) total += 2000.0f; // standby
                }
            }
            return total;
        }

        public float NetPowerBalanceWatts() => TotalGenerationWatts() - TotalConsumptionWatts();

        public void Tick(float deltaSeconds)
        {
            if (Pod != null && Pod.Location != null)
                Center = Pod.Position;

            float netWatts = NetPowerBalanceWatts();
            float netJoules = netWatts * deltaSeconds;

            lock (_lock)
            {
                var batteries = _units.OfType<BatteryDeployable>().Where(b => !b.IsPacked && b.IsActive).ToList();
                if (batteries.Count == 0) return;

                if (netJoules > 0)
                {
                    // Distribute excess energy among batteries that have headroom
                    float remainingCharge = netJoules;
                    foreach (var b in batteries)
                    {
                        float space = b.EnergyCapacityJoules - b.CapacitorJoules;
                        if (space > 0)
                        {
                            float toAdd = Math.Min(space, remainingCharge);
                            b.Charge(toAdd);
                            remainingCharge -= toAdd;
                            if (remainingCharge <= 0) break;
                        }
                    }
                }
                else if (netJoules < 0)
                {
                    // Draw deficit from batteries that have stored energy
                    float remainingDeficit = Math.Abs(netJoules);
                    foreach (var b in batteries)
                    {
                        if (b.CapacitorJoules > 0)
                        {
                            float toDraw = Math.Min(b.CapacitorJoules, remainingDeficit);
                            b.CapacitorJoules -= toDraw;
                            remainingDeficit -= toDraw;
                            if (remainingDeficit <= 0) break;
                        }
                    }
                }
            }
        }

        public bool TryDischargeEnergy(float joules)
        {
            if (float.IsNaN(joules) || float.IsInfinity(joules) || joules < 0.0f) return false;
            if (joules == 0.0f) return true;

            lock (_lock)
            {
                var batteries = _units.OfType<BatteryDeployable>()
                    .Where(b => !b.IsPacked && b.IsActive && !float.IsNaN(b.CapacitorJoules) && !float.IsInfinity(b.CapacitorJoules) && b.CapacitorJoules > 0.0f)
                    .ToList();
                float totalAvailable = batteries.Sum(b => b.CapacitorJoules);
                if (float.IsNaN(totalAvailable) || float.IsInfinity(totalAvailable) || totalAvailable < joules)
                    return false;

                float remainingToDischarge = joules;
                foreach (var b in batteries)
                {
                    if (b.CapacitorJoules > 0)
                    {
                        float draw = Math.Min(b.CapacitorJoules, remainingToDischarge);
                        b.CapacitorJoules -= draw;
                        remainingToDischarge -= draw;
                        if (remainingToDischarge <= 0) break;
                    }
                }
                return true;
            }
        }
    }
}
