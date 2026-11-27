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
            Center = pod != null ? pod.GlobalPosition : Vector3.Zero;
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
                    if (u.IsPacked || !u.IsActive || u.IsStowed) continue;
                    if (u.Kind == DeployableKind.SolarPanels ||
                        u.Kind == DeployableKind.PowerGenerator ||
                        u.Kind == DeployableKind.IndustrialGenset150kW)
                    {
                        total += u.PowerWatts;
                    }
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
                    if (u.IsPacked || !u.IsActive || u.IsStowed) continue;
                    if (!IsPowerConsumer(u.Kind)) continue;

                    if (u.Kind == DeployableKind.GroundRadar) total += 500.0f;
                    else if (u.Kind == DeployableKind.MissileTurret) total += 1500.0f;
                    else if (u.Kind == DeployableKind.MortarTurret) total += 800.0f;
                    else if (u.Kind == DeployableKind.HeavyLaserTurret) total += 2000.0f; // standby
                    else if (u is PumpjackTreeDeployable) total += Math.Max(0.0f, u.PowerWatts);
                    else
                    {
                        float spec = Economy.IndustryManager.GetPowerSpecWatts(u.Wcid);
                        total += u.PowerWatts > 0.0f ? u.PowerWatts : Math.Max(0.0f, spec);
                    }
                }
            }
            return total;
        }

        public float NetPowerBalanceWatts() => TotalGenerationWatts() - TotalConsumptionWatts();

        public bool IsPodActive => Pod == null || (!Pod.IsDestroyed && !Pod.IsPacked && Pod.IsActive && !Pod.IsStowed);

        public bool CanPowerUnit(DeployableBase unit, float tickWindowSeconds = 1.0f)
        {
            if (unit == null || unit.IsDestroyed || unit.IsPacked || unit.IsStowed)
                return false;
            if (!IsPodActive)
                return false;
            if (!float.IsFinite(tickWindowSeconds) || tickWindowSeconds <= 0.0f)
                tickWindowSeconds = 1.0f;

            float additionalLoad = 0.0f;
            if (!unit.IsActive && IsPowerConsumer(unit.Kind))
            {
                if (unit.Kind == DeployableKind.GroundRadar) additionalLoad = 500.0f;
                else if (unit.Kind == DeployableKind.MissileTurret) additionalLoad = 1500.0f;
                else if (unit.Kind == DeployableKind.MortarTurret) additionalLoad = 800.0f;
                else if (unit.Kind == DeployableKind.HeavyLaserTurret) additionalLoad = 2000.0f;
                else if (unit is PumpjackTreeDeployable pj) additionalLoad = pj.ArtificialLiftRequired ? 15_000.0f : 0.0f;
                else additionalLoad = Math.Max(0.0f, Economy.IndustryManager.GetPowerSpecWatts(unit.Wcid));
            }

            lock (_lock)
            {
                float projectedNetWatts = (TotalGenerationWatts() - TotalConsumptionWatts()) - additionalLoad;
                if (projectedNetWatts >= 0.0f)
                    return true;

                float requiredJoules = Math.Abs(projectedNetWatts) * tickWindowSeconds;
                float totalBatteryJoules = 0.0f;
                foreach (var u in _units)
                {
                    if (u is BatteryDeployable b && !b.IsPacked && b.IsActive && !b.IsStowed &&
                        float.IsFinite(b.CapacitorJoules) && b.CapacitorJoules > 0.0f)
                    {
                        totalBatteryJoules += b.CapacitorJoules;
                    }
                }
                return totalBatteryJoules >= requiredJoules;
            }
        }

        public static bool IsPowerConsumer(DeployableKind kind) => kind switch
        {
            DeployableKind.GroundRadar => true,
            DeployableKind.MissileTurret => true,
            DeployableKind.MortarTurret => true,
            DeployableKind.HeavyLaserTurret => true,
            DeployableKind.StsGantryCrane => true,
            DeployableKind.RmgYardCrane => true,
            DeployableKind.RtgYardCrane => true,
            DeployableKind.ReeferRackBay => true,
            DeployableKind.IsoReefer20 => true,
            DeployableKind.IsoReefer40HC => true,
            DeployableKind.GprScanner => true,
            DeployableKind.VibroseisSeismic => true,
            DeployableKind.DiamondCoreDrill => true,
            DeployableKind.MobileAssayLab => true,
            DeployableKind.BoreholeMiner => true,
            DeployableKind.JawCrusher => true,
            DeployableKind.Concentrator => true,
            DeployableKind.RotaryOilRig => true,
            DeployableKind.PumpjackTree => true,
            DeployableKind.ThreePhaseSeparator => true,
            DeployableKind.AduRefinery => true,
            DeployableKind.HdtVduDewaxer => true,
            DeployableKind.PyroSmelter => true,
            DeployableKind.ContactAcidWorks => true,
            DeployableKind.BioProcessorTannery => true,
            DeployableKind.TownMint => true,
            DeployableKind.TownWorkshop => true,
            _ => false,
        };

        public void Tick(float deltaSeconds)
        {
            if (deltaSeconds <= 0f || float.IsNaN(deltaSeconds) || float.IsInfinity(deltaSeconds))
                return;

            bool podActive = Pod == null || (!Pod.IsDestroyed && !Pod.IsPacked && Pod.IsActive && !Pod.IsStowed);
            if (podActive && Pod != null && Pod.Location != null)
                Center = Pod.GlobalPosition;

            float netWatts = NetPowerBalanceWatts();
            float netJoules = netWatts * deltaSeconds;
            bool hasPower = podActive && netWatts >= 0.0f;

            List<DeployableBase> changedUnits = null;
            lock (_lock)
            {
                var batteries = _units.OfType<BatteryDeployable>().Where(b => !b.IsPacked && b.IsActive && !b.IsStowed).ToList();
                if (podActive && batteries.Count > 0)
                {
                    if (netJoules > 0)
                    {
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
                        float remainingDeficit = Math.Abs(netJoules);
                        float totalAvailable = batteries.Sum(b => Math.Max(0f, b.CapacitorJoules));
                        if (totalAvailable >= remainingDeficit && remainingDeficit > 0f)
                        {
                            hasPower = true;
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

                foreach (var u in _units)
                {
                    if (u.IsPacked || !u.IsActive || u.IsStowed) continue;
                    byte nextFlags = u.OnlineFlags;
                    if (podActive)
                        nextFlags |= DeployableOnlineFlags.InFluxRange;
                    else
                        nextFlags = (byte)(nextFlags & ~DeployableOnlineFlags.InFluxRange);

                    if (IsPowerConsumer(u.Kind))
                    {
                        if (hasPower)
                            nextFlags |= DeployableOnlineFlags.Powered;
                        else
                            nextFlags = (byte)(nextFlags & ~DeployableOnlineFlags.Powered);
                    }

                    if (nextFlags != u.OnlineFlags)
                    {
                        u.OnlineFlags = nextFlags;
                        changedUnits ??= new List<DeployableBase>();
                        changedUnits.Add(u);
                    }
                }
            }

            if (changedUnits != null)
            {
                foreach (var u in changedUnits)
                    u.BroadcastState();
            }
        }

        public bool TryDischargeEnergy(float joules)
        {
            if (Pod != null && (Pod.IsDestroyed || Pod.IsPacked || !Pod.IsActive || Pod.IsStowed)) return false;
            if (float.IsNaN(joules) || float.IsInfinity(joules) || joules < 0.0f) return false;
            if (joules == 0.0f) return true;

            lock (_lock)
            {
                var batteries = _units.OfType<BatteryDeployable>()
                    .Where(b => !b.IsPacked && b.IsActive && !b.IsStowed && !float.IsNaN(b.CapacitorJoules) && !float.IsInfinity(b.CapacitorJoules) && b.CapacitorJoules > 0.0f)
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
