using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ACE.Entity;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Vehicles.Deployables
{
    /// <summary>
    /// Static registry and lifecycle coordinator for all modular deployables and power microgrids in ACE.Server.
    /// Ticked from VehicleManager.Tick and VehicleManager.TickInner.
    /// </summary>
    public static class DeployableManager
    {
        private static readonly ConcurrentDictionary<uint, DeployableBase> _deployables = new ConcurrentDictionary<uint, DeployableBase>();
        private static readonly List<MicroGrid> _grids = new List<MicroGrid>();
        private static readonly object _gridLock = new object();

        private static double _stateBroadcastTimer = 0.0;

        public static void Register(DeployableBase deployable)
        {
            if (deployable != null)
                _deployables[deployable.Guid.Full] = deployable;
        }

        public static void Unregister(uint guid)
        {
            _deployables.TryRemove(guid, out _);
        }

        public static void RegisterGrid(MicroGrid grid)
        {
            if (grid == null) return;
            lock (_gridLock)
            {
                if (!_grids.Contains(grid))
                    _grids.Add(grid);
            }
        }

        public static void UnregisterGrid(MicroGrid grid)
        {
            if (grid == null) return;
            lock (_gridLock)
            {
                _grids.Remove(grid);
            }
        }

        public static DeployableBase GetDeployable(uint guid)
        {
            _deployables.TryGetValue(guid, out var d);
            return d;
        }

        public static IEnumerable<DeployableBase> GetAll() => _deployables.Values;

        public static IReadOnlyList<MicroGrid> GetAllGrids()
        {
            lock (_gridLock)
            {
                return _grids.ToList();
            }
        }

        public static T FindNearby<T>(Vector3 pos, float maxRange) where T : DeployableBase
        {
            float maxDistSq = maxRange * maxRange;
            T best = null;
            float bestDistSq = maxDistSq;

            foreach (var d in _deployables.Values.OfType<T>())
            {
                if (d.IsPacked || !d.IsActive) continue;
                float distSq = Vector3.DistanceSquared(pos, d.GlobalPosition);
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    best = d;
                }
            }
            return best;
        }

        public static T FindNearbyGlobal<T>(Vector3 globalPos, float maxRange) where T : DeployableBase =>
            FindNearbyGlobal<T>(globalPos, maxRange, includeInactive: false);

        public static T FindNearbyGlobal<T>(Vector3 globalPos, float maxRange, bool includeInactive, Func<T, bool> predicate = null) where T : DeployableBase
        {
            float maxDistSq = maxRange * maxRange;
            T best = null;
            float bestDistSq = maxDistSq;

            foreach (var d in _deployables.Values.OfType<T>())
            {
                if (d.IsDestroyed || d.IsPacked) continue;
                if (!includeInactive && !d.IsActive) continue;
                if (predicate != null && !predicate(d)) continue;
                Vector3 dGlobal;
                if (d is SemiTrailerDeployable st)
                {
                    var (gx, gy, gz) = st.GetGlobalPose();
                    dGlobal = new Vector3((float)gx, (float)gy, (float)gz);
                }
                else if (d is IsoContainerDeployable ic)
                {
                    dGlobal = ic.Position;
                }
                else if (d is PalletJackDeployable pj)
                {
                    dGlobal = pj.GlobalPosition;
                }
                else if (d.Location != null)
                {
                    var (gx, gy, gz) = Vehicle.ToGlobal(d.Location);
                    dGlobal = new Vector3((float)gx, (float)gy, (float)gz);
                }
                else
                {
                    continue;
                }

                float distSq = Vector3.DistanceSquared(globalPos, dGlobal);
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    best = d;
                }
            }
            return best;
        }

        public static Func<WorldObject, bool> EnterWorldOverrideForTesting;

        public static bool TryEnterWorld(WorldObject wo)
        {
            if (wo == null) return false;
            if (EnterWorldOverrideForTesting != null)
                return EnterWorldOverrideForTesting(wo);
            return wo.EnterWorld();
        }

        public static void Clear()
        {
            _deployables.Clear();
            lock (_gridLock)
            {
                _grids.Clear();
            }
            _stateBroadcastTimer = 0.0;
            EnterWorldOverrideForTesting = null;
        }

        public static DeployableBase SpawnDeployable(uint wcid, Position location, Player deployer = null, Vehicle parentVehicle = null)
        {
            ObjectGuid guid;
            try
            {
                guid = GuidManager.NewDynamicGuid();
            }
            catch (NullReferenceException)
            {
                guid = new ObjectGuid(0x75000000u | ((uint)new Random().Next(0x00010000, 0x000FFFFF)));
            }

            DeployableBase deployable = null;
            switch (wcid)
            {
                case FluxPodDeployable.FluxPodWeenieClassId:
                    deployable = new FluxPodDeployable(FluxPodDeployable.BuildWeenie(parentVehicle, deployer), guid, parentVehicle, deployer);
                    break;
                case SolarPanelsDeployable.SolarPanelsWeenieClassId:
                    deployable = new SolarPanelsDeployable(SolarPanelsDeployable.BuildWeenie(parentVehicle, deployer), guid, parentVehicle, deployer);
                    break;
                case PowerGeneratorDeployable.PowerGeneratorWeenieClassId:
                    deployable = new PowerGeneratorDeployable(PowerGeneratorDeployable.BuildWeenie(parentVehicle, deployer), guid, parentVehicle, deployer);
                    break;
                case BatteryDeployable.BatteryWeenieClassId:
                    deployable = new BatteryDeployable(BatteryDeployable.BuildWeenie(parentVehicle, deployer), guid, parentVehicle, deployer);
                    break;
                case MissileTurretDeployable.MissileTurretWeenieClassId:
                    deployable = new MissileTurretDeployable(MissileTurretDeployable.BuildWeenie(parentVehicle, deployer), guid, parentVehicle, deployer);
                    break;
                case GroundRadarDeployable.GroundRadarWeenieClassId:
                    deployable = new GroundRadarDeployable(GroundRadarDeployable.BuildWeenie(parentVehicle, deployer), guid, parentVehicle, deployer);
                    break;
                case MortarTurretDeployable.MortarTurretWeenieClassId:
                    deployable = new MortarTurretDeployable(MortarTurretDeployable.BuildWeenie(parentVehicle, deployer), guid, parentVehicle, deployer);
                    break;
                case LaserTurretDeployable.LaserTurretWeenieClassId:
                    deployable = new LaserTurretDeployable(LaserTurretDeployable.BuildWeenie(parentVehicle, deployer), guid, parentVehicle, deployer);
                    break;
                case IsoContainerDeployable.Wcid20ft:
                case IsoContainerDeployable.Wcid40ft:
                case IsoContainerDeployable.Wcid40ftHC:
                    deployable = new IsoContainerDeployable(IsoContainerDeployable.BuildWeenie(wcid, parentVehicle, deployer), guid, parentVehicle, deployer);
                    break;
                case SemiTrailerDeployable.WcidChassis20:
                case SemiTrailerDeployable.WcidChassis40:
                case SemiTrailerDeployable.WcidSidelifter40:
                    deployable = new SemiTrailerDeployable(SemiTrailerDeployable.BuildWeenie(wcid, parentVehicle, deployer), guid, parentVehicle, deployer);
                    break;
                case PalletJackDeployable.WcidPalletJack:
                    deployable = new PalletJackDeployable(PalletJackDeployable.BuildWeenie(parentVehicle, deployer), guid, parentVehicle, deployer);
                    break;
                default:
                    return null;
            }

            deployable.Location = location;
            if (deployable is SemiTrailerDeployable trailer)
                trailer.SyncFromLocation();
            else if (deployable is PalletJackDeployable jack)
                jack.SyncFromLocation();
            if (!TryEnterWorld(deployable))
            {
                try { GuidManager.RecycleDynamicGuid(guid); } catch (NullReferenceException) { }
                return null;
            }
            Register(deployable);

            // Only bind powered/modular deployables to MicroGrids (never containers, trailers, or pallet jacks)
            if (deployable.Kind != DeployableKind.FluxPod &&
                deployable.Pallet != PalletSize.None)
            {
                lock (_gridLock)
                {
                    foreach (var g in _grids)
                    {
                        if (g.Contains(deployable.GlobalPosition))
                        {
                            g.Register(deployable);
                            break;
                        }
                    }
                }
            }

            deployable.BroadcastState();
            return deployable;
        }

        public static void Tick(double elapsedSeconds)
        {
            if (!double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0.0) return;

            // 1. Tick all MicroGrids
            List<MicroGrid> activeGrids;
            lock (_gridLock)
            {
                activeGrids = _grids.ToList();
            }

            foreach (var grid in activeGrids)
            {
                if (grid.Pod != null && grid.Pod.IsDestroyed)
                    continue;
                grid.Tick((float)elapsedSeconds);
            }

            // 2. Spatial grid association & ticking for all deployables
            _stateBroadcastTimer += elapsedSeconds;
            bool broadcastState = _stateBroadcastTimer >= 1.0; // 1 Hz state sync
            if (broadcastState) _stateBroadcastTimer = 0.0;

            foreach (var deployable in _deployables.Values)
            {
                if (deployable.IsDestroyed)
                {
                    Unregister(deployable.Guid.Full);
                    continue;
                }

                // Defensive unhitch check if a coupled tractor disappeared
                if (deployable is SemiTrailerDeployable st && st.CoupledTractorGuid != 0)
                {
                    var tractor = VehicleManager.Get(st.CoupledTractorGuid);
                    if (tractor == null || tractor.IsDestroyed || tractor.HitchedTrailerGuid != st.Guid.Full)
                    {
                        st.CoupledTractorGuid = 0;
                        st.LandingGearRetracted = false;
                        st.BrakeLights = false;
                    }
                }

                // Grid connection evaluation (only active, unstowed palletized units)
                if (deployable.Kind != DeployableKind.FluxPod &&
                    deployable.Pallet != PalletSize.None &&
                    !deployable.IsStowed)
                {
                    bool gridDetached = deployable.Grid == null ||
                        (deployable.Grid.Pod != null && deployable.Grid.Pod.IsDestroyed) ||
                        !activeGrids.Contains(deployable.Grid) ||
                        !deployable.Grid.Contains(deployable.GlobalPosition);
                    if (gridDetached)
                    {
                        if (deployable.Grid != null)
                        {
                            var staleGrid = deployable.Grid;
                            staleGrid.Unregister(deployable);
                            if (deployable.Grid == staleGrid)
                                deployable.Grid = null;
                        }

                        foreach (var g in activeGrids)
                        {
                            if (g.Pod != null && g.Pod.IsDestroyed)
                                continue;
                            if (g.Contains(deployable.GlobalPosition))
                            {
                                g.Register(deployable);
                                break;
                            }
                        }
                    }
                }

                deployable.Tick(elapsedSeconds);

                if (!deployable.IsPacked && deployable.IsActive && !deployable.IsStowed && deployable.Grid == null &&
                    (deployable.Kind == DeployableKind.GroundRadar ||
                     deployable.Kind == DeployableKind.MissileTurret ||
                     deployable.Kind == DeployableKind.MortarTurret ||
                     deployable.Kind == DeployableKind.HeavyLaserTurret))
                {
                    byte nextFlags = (byte)(deployable.OnlineFlags & ~(DeployableOnlineFlags.Powered | DeployableOnlineFlags.InFluxRange));
                    if (nextFlags != deployable.OnlineFlags)
                    {
                        deployable.OnlineFlags = nextFlags;
                        deployable.BroadcastState();
                    }
                }

                bool broadcastEligible = !deployable.IsPacked &&
                    (deployable.IsActive || deployable.IsStowed ||
                     (deployable is PalletJackDeployable pjBroadcast && pjBroadcast.StowedOnTrailerGuid != 0));
                if (broadcastState && broadcastEligible)
                {
                    deployable.BroadcastState();
                }
            }
        }
    }
}
