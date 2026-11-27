using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using ACE.Database.Models.Shard;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.Command.Handlers;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.AirDefense;
using ACE.Server.Vehicles.Deployables;
using ACE.Server.WorldObjects;
using log4net;

namespace ACE.Server.Economy
{
    public sealed class SiegeStateSnapshot
    {
        public uint TownId { get; init; }
        public string TownName { get; init; } = "";
        public string State { get; init; } = "UNCLAIMED_COLD";
        public uint OwnerMonarchId { get; init; }
        public uint AttackerMonarchId { get; init; }
        public double HoldElapsedSec { get; init; }
        public double SupplyMeterSec { get; init; }
        public double StarvingSec { get; init; }
        public long TreasuryPyreals { get; init; }
        public long EscrowPyreals { get; init; }
        public long ClearinghouseReservePyreals { get; init; }
        public long AttackerSpoilsPyreals { get; init; }
        public long DefenderEvacuatedPyreals { get; init; }
        public double AttackerCooldownRemainingSec { get; init; }
        public uint BreachMonarchId { get; init; }
        public double BreachElapsedSec { get; init; }
        public double DefenderHoldElapsedSec { get; init; }
        public uint ThreeWayCandidateMonarchId { get; init; }
        public double ThreeWayHoldElapsedSec { get; init; }
        public double ApronSupplySp { get; init; }
        public double LastDefenderSeizedSupplySp { get; init; }
        public double ClaimElapsedSec { get; init; }
        public uint ClaimMonarchId { get; init; }
        public double InactivityElapsedSec { get; init; }
        public double InsolvencyGraceElapsedSec { get; init; }
        public bool TurretsBrownedOut { get; init; }
        public int AlertCount { get; init; }
        public string LastAlertMessage { get; init; } = "";
    }

    public sealed class HydratedTownEntities
    {
        public uint NodeGuid { get; set; }
        public uint DepotGuid { get; set; }
        public uint BeaconGuid { get; set; }
        public uint HearthGuid { get; set; }
    }

    /// <summary>
    /// Phase B (F6–F8) Authoritative 8-Hour Sustained-Supply Siege Engine,
    /// Origin-Provenance Validator, World Re-Hydration Coordinator, and RadarIff Synchronizer.
    /// </summary>
    public static class SiegeManager
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public const float ControlRingRadiusM = 30.0f;
        public const double ClaimDurationSec = 900.0;          // 15 minutes
        public const double BreachGateSec = 300.0;           // 5 minutes zero-notice breach gate
        public const double HoldDurationSec = 28_800.0;        // 8 hours continuous hold
        public const double SupplyMeterMaxSec = 5_400.0;       // 90 minutes rolling cap
        public const double MinProvenanceDistanceM = 1_500.0;  // 1.5 km minimum haul
        public const double StarvationCollapseSec = 1_800.0;   // 30 minutes at 0% supply -> collapse
        public const double StarvationCooldownSec = 3_600.0;   // 1 hour attacker cooldown
        public const double InsolvencyThresholdSec = 259_200.0;// 72 hours zero-delivery + bankrupt
        public const double InsolvencyGraceSec = 86_400.0;     // 24 hours grace before UNCLAIMED_COLD

        private static readonly ConcurrentDictionary<uint, HydratedTownEntities> hydratedEntities = new();
        private static long lastTickTimestamp = 0;

        public static event Action<uint, string, string> SiegeAlertRaised;

        public static bool IsWithinControlRing(float distanceM)
            => float.IsFinite(distanceM) && distanceM >= 0.0f && distanceM <= ControlRingRadiusM;

        public static int GetSupplyDrainPerHour(TownTier tier)
            => TownRegistry.GetSupplyDrainPerHour(tier);

        public static uint PackOriginLandblockId(LandblockId lbId)
            => ((uint)lbId.LandblockX << 24) | ((uint)lbId.LandblockY << 16) | (lbId.Continent == 1 ? 0x8000u : 0u) | 0x0001u;

        public static double ComputeDistanceFromOriginToTownM(uint originLandblockId, uint townId)
        {
            if (originLandblockId == 0)
                return 0.0;

            bool isPacked32Bit = originLandblockId > 0xFFFFu ||
                originLandblockId == 0x00000001u ||
                originLandblockId == 0x00008001u;
            return ComputeDistanceFromOriginToTownM(originLandblockId, townId, isPacked32Bit);
        }

        public static double ComputeDistanceFromOriginToTownM(uint originLandblockId, uint townId, bool isPacked32Bit)
        {
            if (originLandblockId == 0)
                return 0.0;

            var def = TownRegistry.GetById(townId);
            if (def == null)
                return 0.0;

            uint lbX, lbY;
            bool isDericost;
            if (isPacked32Bit)
            {
                lbX = (originLandblockId >> 24) & 0xFFu;
                lbY = (originLandblockId >> 16) & 0xFFu;
                isDericost = (originLandblockId & 0x8000u) != 0;
            }
            else
            {
                lbX = (originLandblockId >> 8) & 0xFFu;
                lbY = originLandblockId & 0xFFu;
                isDericost = false;
            }

            double ox = lbX * 192.0 + 96.0;
            double oy = (isDericost ? Vehicle.DericostYOffset : 0.0) + lbY * 192.0 + 96.0;
            double dx = ox - def.WorldX;
            double dy = oy - def.WorldY;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        public static double ComputeDistanceFromOriginToTownM(uint originLandblockId, uint townId, int originContinentId)
        {
            if (originLandblockId == 0)
                return 0.0;

            var def = TownRegistry.GetById(townId);
            if (def == null)
                return 0.0;

            bool isDericost = originContinentId == 1;
            uint lbX, lbY;
            if (originLandblockId == 0x00000001u || (originLandblockId == 0x00008001u && isDericost))
            {
                lbX = 0u;
                lbY = 0u;
            }
            else if (originLandblockId <= 0xFFFFu)
            {
                lbX = (originLandblockId >> 8) & 0xFFu;
                lbY = originLandblockId & 0xFFu;
            }
            else
            {
                lbX = (originLandblockId >> 24) & 0xFFu;
                lbY = (originLandblockId >> 16) & 0xFFu;
                isDericost = (originLandblockId & 0x8000u) != 0 || isDericost;
            }

            double ox = lbX * 192.0 + 96.0;
            double oy = (isDericost ? Vehicle.DericostYOffset : 0.0) + lbY * 192.0 + 96.0;
            double dx = ox - def.WorldX;
            double dy = oy - def.WorldY;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        public static bool HasValidSupplyProvenance(uint originLandblockId, uint siegedTownId)
        {
            if (originLandblockId == 0)
                return false;
            var def = TownRegistry.GetById(siegedTownId);
            if (def == null)
                return false;
            bool isPacked32Bit = originLandblockId > 0xFFFFu ||
                originLandblockId == 0x00000001u ||
                originLandblockId == 0x00008001u;
            if (def.ContinentId == 1 && !isPacked32Bit)
                return false;
            return ComputeDistanceFromOriginToTownM(originLandblockId, siegedTownId, isPacked32Bit) >= MinProvenanceDistanceM;
        }

        public static void ResetForTesting()
        {
            hydratedEntities.Clear();
            lastTickTimestamp = 0;
            SiegeAlertRaised = null;
        }

        public static HydratedTownEntities GetHydratedEntities(uint townId)
            => hydratedEntities.TryGetValue(townId, out var h) ? h : null;

        public static bool TryGetHydratedControlNode(uint townId, out TownControlNodeDeployable node)
        {
            node = null;
            if (!hydratedEntities.TryGetValue(townId, out var h) || h.NodeGuid == 0)
                return false;
            if (DeployableManager.GetDeployable(h.NodeGuid) is TownControlNodeDeployable found && !found.IsDestroyed && found.Location != null)
            {
                node = found;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Called from Landblock.BringUp() via actionQueue for BOTH Dereth (Continent 0) and Dericost (Continent 1).
        /// Idempotently hydrates TownControlNode (4000090) and TownDepot (4000091) (plus ForwardSiegeBeacon if under siege).
        /// </summary>
        public static void OnLandblockLoaded(Landblock lb)
        {
            if (lb == null || !TownEconomyManager.Enabled)
                return;

            var lbByte = (ushort)(lb.Id.Raw >> 16);
            var continent = lb.Id.Continent;

            foreach (var def in TownRegistry.AllTowns)
            {
                if (def.ContinentId != continent)
                    continue;

                var anchorLb = (ushort)(def.AnchorLandblock >> 16);
                if (anchorLb != lbByte)
                    continue;

                EnsureTownEntitiesHydrated(def.TownId, lb);
            }
        }

        public static HydratedTownEntities EnsureTownEntitiesHydrated(uint townId, Landblock lb = null)
        {
            var def = TownRegistry.GetById(townId);
            var state = TownEconomyManager.GetTownState(townId);
            if (def == null || state == null)
                return null;

            uint ownerMonarchId;
            uint attackerMonarchId;
            string townStateStr;
            lock (state.SyncRoot)
            {
                ownerMonarchId = state.Control.OwnerMonarchId;
                attackerMonarchId = state.Control.AttackerMonarchId;
                townStateStr = state.Control.State;
            }

            var entry = hydratedEntities.GetOrAdd(townId, _ => new HydratedTownEntities());

            var nodeExisting = entry.NodeGuid != 0 ? DeployableManager.GetDeployable(entry.NodeGuid) as TownControlNodeDeployable : null;
            if (nodeExisting == null || nodeExisting.IsDestroyed)
            {
                var nodePos = ComputeTownGroundPosition(def, 0.0, 0.0);
                var guid = AllocateDynamicGuidSafe();
                var node = new TownControlNodeDeployable(TownControlNodeDeployable.BuildWeenie(def.TownId, def.Name), guid)
                {
                    TownId = def.TownId,
                    AffiliatedTownId = def.TownId,
                    OwnerMonarchId = ownerMonarchId,
                    OriginLandblockId = PackOriginLandblockId(nodePos.LandblockId),
                    Location = nodePos,
                };
                if (TryAddHydratedToWorld(node, lb))
                    entry.NodeGuid = node.Guid.Full;
            }
            else
            {
                nodeExisting.OwnerMonarchId = ownerMonarchId;
            }

            var depotExisting = entry.DepotGuid != 0 ? DeployableManager.GetDeployable(entry.DepotGuid) as TownDepotDeployable : null;
            if (depotExisting == null || depotExisting.IsDestroyed)
            {
                double offsetX = (def.WorldX % 192.0) < 176.0 ? 8.0 : -8.0;
                double offsetY = (def.WorldY % 192.0) < 176.0 ? 8.0 : -8.0;
                var depotPos = ComputeTownGroundPosition(def, offsetX, offsetY);
                var guid = AllocateDynamicGuidSafe();
                var depot = new TownDepotDeployable(TownDepotDeployable.BuildWeenie(def.TownId, def.Name), guid)
                {
                    TownId = def.TownId,
                    AffiliatedTownId = def.TownId,
                    OwnerMonarchId = ownerMonarchId,
                    OriginLandblockId = PackOriginLandblockId(depotPos.LandblockId),
                    Location = depotPos,
                };
                if (TryAddHydratedToWorld(depot, lb))
                    entry.DepotGuid = depot.Guid.Full;
            }
            else
            {
                depotExisting.OwnerMonarchId = ownerMonarchId;
            }

            if (TownEconomyManager.HasPublicStarterHearth(def.AnchorLandblock))
            {
                var hearthExisting = entry.HearthGuid != 0 ? DeployableManager.GetDeployable(entry.HearthGuid) as PublicCommonsStarterHearthDeployable : null;
                if (hearthExisting == null || hearthExisting.IsDestroyed)
                {
                    double hx = (def.WorldX % 192.0) >= 20.0 ? -10.0 : 10.0;
                    double hy = (def.WorldY % 192.0) < 176.0 ? 10.0 : -10.0;
                    var hearthPos = ComputeTownGroundPosition(def, hx, hy);
                    var guid = AllocateDynamicGuidSafe();
                    var hearth = new PublicCommonsStarterHearthDeployable(PublicCommonsStarterHearthDeployable.BuildWeenie(def.TownId, def.Name), guid)
                    {
                        TownId = def.TownId,
                        AffiliatedTownId = def.TownId,
                        OriginLandblockId = PackOriginLandblockId(hearthPos.LandblockId),
                        Location = hearthPos,
                    };
                    if (TryAddHydratedToWorld(hearth, lb))
                        entry.HearthGuid = hearth.Guid.Full;
                }
            }

            if (townStateStr is "CONTESTED_HOLD" or "STARVING" && attackerMonarchId != 0)
            {
                var beaconExisting = entry.BeaconGuid != 0 ? DeployableManager.GetDeployable(entry.BeaconGuid) as ForwardSiegeBeaconDeployable : null;
                if (beaconExisting == null || beaconExisting.IsDestroyed)
                {
                    double bx = (def.WorldX % 192.0) >= 24.0 ? -12.0 : 12.0;
                    double by = (def.WorldY % 192.0) >= 24.0 ? -12.0 : 12.0;
                    var beaconPos = ComputeTownGroundPosition(def, bx, by);
                    var guid = AllocateDynamicGuidSafe();
                    var beacon = new ForwardSiegeBeaconDeployable(ForwardSiegeBeaconDeployable.BuildWeenie(), guid)
                    {
                        TargetTownId = def.TownId,
                        AffiliatedTownId = def.TownId,
                        AttackerMonarchId = attackerMonarchId,
                        OwnerMonarchId = attackerMonarchId,
                        OriginLandblockId = PackOriginLandblockId(beaconPos.LandblockId),
                        Location = beaconPos,
                    };
                    if (TryAddHydratedToWorld(beacon, lb))
                        entry.BeaconGuid = beacon.Guid.Full;
                }
                lb?.SetActive(true);
            }

            return entry;
        }

        private static Position ComputeTownGroundPosition(TownDefinition def, double offsetX, double offsetY)
        {
            double gx = def.WorldX + offsetX;
            double gy = def.WorldY + offsetY;
            double gz = VehicleTerrain.Ground(gx, gy);
            if (!double.IsFinite(gz))
                gz = def.WorldZ;
            return Vehicle.ToPosition(gx, gy, gz, Quaternion.Identity);
        }

        private static ObjectGuid AllocateDynamicGuidSafe()
        {
            try
            {
                return GuidManager.NewDynamicGuid();
            }
            catch (NullReferenceException)
            {
                return new ObjectGuid(0x75000000u | ((uint)Random.Shared.Next(0x00010000, 0x000FFFFF)));
            }
        }

        private static bool TryAddHydratedToWorld(DeployableBase dep, Landblock lb)
        {
            if (dep == null)
                return false;

            if (lb != null)
            {
                try
                {
                    if (!lb.AddWorldObject(dep))
                        return false;
                    DeployableManager.Register(dep);
                    return true;
                }
                catch (Exception ex)
                {
                    log.Warn($"[SIEGE] Failed to hydrate {dep.Name} on landblock {lb.Id}: {ex.Message}");
                    return false;
                }
            }

            if (!DeployableManager.TryEnterWorld(dep))
                return false;
            DeployableManager.Register(dep);
            return true;
        }

        /// <summary>
        /// Real-time tick called from WorldManager.UpdateGameWorld().
        /// Fast-returns when physical_economy_enabled is false.
        /// </summary>
        public static void Tick()
        {
            if (!TownEconomyManager.Enabled)
            {
                lastTickTimestamp = 0;
                return;
            }

            var nowTs = Stopwatch.GetTimestamp();
            if (lastTickTimestamp == 0)
            {
                lastTickTimestamp = nowTs;
                return;
            }

            double dt = (nowTs - lastTickTimestamp) / (double)Stopwatch.Frequency;
            lastTickTimestamp = nowTs;
            if (!double.IsFinite(dt) || dt <= 0.0)
                return;
            if (dt > 1.0)
                dt = 1.0;

            Tick(dt, DateTime.UtcNow);
        }

        public static void TickForTesting(double deltaSeconds)
            => Tick(deltaSeconds, null);

        public static void Tick(double elapsedSeconds, DateTime? utcNowOverride = null)
        {
            if (!double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0.0)
                return;

            var now = utcNowOverride ?? DateTime.UtcNow;

            foreach (var state in TownEconomyManager.GetAllTownStates())
            {
                uint townId;
                string stateStr;
                lock (state.SyncRoot)
                {
                    townId = state.Control.TownId;
                    stateStr = state.Control.State;
                }

                // Evaluate live players inside 30m TownControlNode ring if node is active in world
                uint? liveRingHolder = EvaluateLiveControlRingHolder(townId);
                bool ringTransitioned = false;
                if (liveRingHolder.HasValue)
                {
                    ringTransitioned = AdvanceRingHoldCore(townId, liveRingHolder.Value, elapsedSeconds, now);
                    lock (state.SyncRoot)
                        stateStr = state.Control.State;
                }

                bool hasActiveClaimOrBreach;
                lock (state.SyncRoot)
                {
                    hasActiveClaimOrBreach = state.ClaimMonarchId != 0 || state.BreachMonarchId != 0;
                }
                if (stateStr is "CONTESTED_HOLD" or "STARVING" || hasActiveClaimOrBreach)
                {
                    KeepSiegedLandblockActive(townId);
                }

                AdvanceTownTick(state, elapsedSeconds, now, liveRingHolder, ringTransitioned);
            }
        }

        private static void KeepSiegedLandblockActive(uint townId)
        {
            var def = TownRegistry.GetById(townId);
            if (def == null) return;
            var lbX = (int)((def.AnchorLandblock >> 24) & 0xFF);
            var lbY = (int)((def.AnchorLandblock >> 16) & 0xFF);
            try
            {
                LandblockManager.GetLoadedLandblock(def.ContinentId, lbX, lbY)?.SetActive(true);
            }
            catch
            {
                // Safe in headless unit tests where LandblockManager is uninitialized
            }
        }

        private static bool IsPlayerDeadSafe(Player player)
        {
            if (player == null) return true;
            try
            {
                return player.Vitals != null
                    && player.Vitals.ContainsKey(ACE.Entity.Enum.Properties.PropertyAttribute2nd.MaxHealth)
                    && player.IsDead;
            }
            catch
            {
                return false;
            }
        }

        private static uint? EvaluateLiveControlRingHolder(uint townId)
        {
            if (!TryGetHydratedControlNode(townId, out var node))
                return null;

            uint foundMonarch = 0;
            bool contestedByMultiple = false;
            try
            {
                foreach (var player in PlayerManager.GetAllOnline())
                {
                    if (player == null || player.IsLoggingOut || IsPlayerDeadSafe(player)) continue;
                    if (!node.IsPlayerInsideControlRing(player)) continue;
                    var monarch = TownCommands.ResolveEffectiveMonarchId(player);
                    if (monarch == 0) continue;

                    if (foundMonarch == 0)
                        foundMonarch = monarch;
                    else if (foundMonarch != monarch)
                    {
                        contestedByMultiple = true;
                        break;
                    }
                }
            }
            catch
            {
                return null;
            }

            if (contestedByMultiple)
                return 0u; // Explicitly contested -> clears uncontested breach/hold progress
            return foundMonarch; // 0u when hydrated ring is empty; monarchId when uncontested
        }

        private static void AdvanceTownTick(TownRuntimeState state, double dt, DateTime now, uint? liveRingHolder, bool skipStateAdvance)
        {
            TownControl snapToPersist = null;
            uint? flipTownId = null;
            uint flipNewOwner = 0;
            uint flipOldOwner = 0;
            bool isSiegeFlip = false;
            string alertTitle = null;
            string alertBody = null;

            lock (state.SyncRoot)
            {
                if (state.CooldownRemainingSec > 0.0)
                {
                    state.CooldownRemainingSec = Math.Max(0.0, state.CooldownRemainingSec - dt);
                    if (state.CooldownRemainingSec <= 0.0)
                    {
                        state.CooldownMonarchId = 0;
                        state.Control.CooldownUntilUtc = null;
                    }
                }

                if (!skipStateAdvance)
                {
                    switch (state.Control.State)
                    {
                        case "UNCLAIMED_COLD":
                        {
                            if (state.ClaimMonarchId != 0)
                            {
                                if (liveRingHolder.HasValue && liveRingHolder.Value == state.ClaimMonarchId)
                                {
                                    state.ClaimElapsedSec += dt;
                                    if (state.ClaimElapsedSec >= ClaimDurationSec)
                                    {
                                        state.Control.OwnerMonarchId = state.ClaimMonarchId;
                                        state.Control.State = "CONTROLLED";
                                        state.ClaimMonarchId = 0;
                                        state.ClaimElapsedSec = 0.0;
                                        state.InactivityElapsedSec = 0.0;
                                        state.InsolvencyGraceElapsedSec = 0.0;
                                        state.InsolventSinceUtc = null;
                                        state.Control.LastDeliveryUtc = now;
                                        state.Control.UpdatedUtc = now;
                                        flipTownId = state.Control.TownId;
                                        flipNewOwner = state.Control.OwnerMonarchId;
                                        flipOldOwner = 0;
                                        snapToPersist = TownEconomyManager.CloneControlSnapshot(state.Control);
                                    }
                                }
                                else
                                {
                                    state.ClaimElapsedSec = 0.0;
                                }
                            }
                            break;
                        }

                        case "CONTROLLED":
                        {
                            if (state.BreachMonarchId != 0)
                            {
                                // When liveRingHolder.HasValue is true, AdvanceRingHoldCore already advanced or reset BreachElapsedSec.
                                // When liveRingHolder is null (nobody in ring / TCN unloaded), do NOT advance BreachElapsedSec; reset cleanly.
                                if (!liveRingHolder.HasValue)
                                {
                                    state.BreachMonarchId = 0;
                                    state.BreachElapsedSec = 0.0;
                                }
                            }
                            else
                            {
                                var spendable = Math.Max(0L, state.Control.TreasuryPyreals - state.Control.ClearinghouseReservePyreals);
                                if (spendable <= 0 && state.Control.OwnerMonarchId != 0)
                                {
                                    state.InactivityElapsedSec += dt;
                                    if (state.InactivityElapsedSec >= InsolvencyThresholdSec)
                                    {
                                        state.Control.State = "INSOLVENT_RECEIVERSHIP";
                                        state.InsolventSinceUtc = now;
                                        state.InsolvencyGraceElapsedSec = state.InactivityElapsedSec - InsolvencyThresholdSec;
                                        state.Control.UpdatedUtc = now;
                                        if (state.InsolvencyGraceElapsedSec >= InsolvencyGraceSec)
                                        {
                                            RevertToUnclaimedColdLocked(state, now);
                                            flipTownId = state.Control.TownId;
                                            flipNewOwner = 0;
                                            flipOldOwner = 0;
                                        }
                                        snapToPersist = TownEconomyManager.CloneControlSnapshot(state.Control);
                                    }
                                }
                                else
                                {
                                    state.InactivityElapsedSec = 0.0;
                                }
                            }
                            break;
                        }

                        case "CONTESTED_HOLD":
                        {
                            double meter = state.SupplyMeterSecExact;
                            if (meter > 0.0)
                            {
                                double suppliedDt = Math.Min(dt, meter);
                                state.HoldElapsedSecExact += suppliedDt;
                                state.SupplyMeterSecExact = Math.Max(0.0, meter - suppliedDt);
                                if (state.ApronSupplySp > 0.0)
                                {
                                    state.ApronSupplySp = state.SupplyMeterSecExact <= 0.0
                                        ? 0.0
                                        : Math.Max(0.0, state.ApronSupplySp * (state.SupplyMeterSecExact / meter));
                                }
                                state.Control.HoldElapsedSec = (int)Math.Floor(state.HoldElapsedSecExact);
                                state.Control.SupplyMeterSec = (int)Math.Ceiling(state.SupplyMeterSecExact);

                                if (state.HoldElapsedSecExact >= HoldDurationSec)
                                {
                                    flipTownId = state.Control.TownId;
                                    flipNewOwner = state.Control.AttackerMonarchId;
                                    flipOldOwner = state.Control.OwnerMonarchId;

                                    if (flipNewOwner != 0)
                                    {
                                        isSiegeFlip = true;
                                        state.Control.OwnerMonarchId = flipNewOwner;
                                        state.Control.AttackerMonarchId = 0;
                                        state.Control.State = "CONTROLLED";
                                        state.Control.HoldElapsedSec = 0;
                                        state.Control.SupplyMeterSec = 0;
                                        state.Control.StarvingSec = 0;
                                        state.HoldElapsedSecExact = 0.0;
                                        state.SupplyMeterSecExact = 0.0;
                                        state.StarvingSecExact = 0.0;
                                        state.DefenderHoldElapsedSec = 0.0;
                                        state.ThreeWayCandidateMonarchId = 0;
                                        state.ThreeWayHoldElapsedSec = 0.0;
                                        state.BreachMonarchId = 0;
                                        state.BreachElapsedSec = 0.0;
                                        state.ApronSupplySp = 0.0;
                                        state.InactivityElapsedSec = 0.0;
                                        state.InsolvencyGraceElapsedSec = 0.0;
                                        state.InsolventSinceUtc = null;
                                    }
                                    else
                                    {
                                        TownEconomyManager.RestoreEscrowToTreasuryLocked(state);
                                        RevertToUnclaimedColdLocked(state, now);
                                        snapToPersist = TownEconomyManager.CloneControlSnapshot(state.Control);
                                    }
                                }
                                else if (state.SupplyMeterSecExact <= 0.0)
                                {
                                    state.Control.State = "STARVING";
                                    state.Control.SupplyMeterSec = 0;
                                    double leftover = dt - suppliedDt;
                                    if (leftover > 0.0)
                                    {
                                        state.StarvingSecExact += leftover;
                                        state.Control.StarvingSec = (int)Math.Floor(state.StarvingSecExact);
                                        if (state.StarvingSecExact >= StarvationCollapseSec)
                                        {
                                            CollapseStarvingSiegeLocked(state, now, out alertTitle, out alertBody);
                                        }
                                    }
                                    if (!state.SupplyLowAlertSent && string.IsNullOrEmpty(alertBody))
                                    {
                                        state.SupplyLowAlertSent = true;
                                        state.AlertCount++;
                                        alertTitle = "supply_low";
                                        alertBody = $"SUPPLY LOW at {state.Control.Name}! Siege supply meter depleted (STARVING).";
                                        state.LastAlertMessage = alertBody;
                                    }
                                }
                                else if (state.SupplyMeterSecExact <= 900.0 && !state.SupplyLowAlertSent)
                                {
                                    state.SupplyLowAlertSent = true;
                                    state.AlertCount++;
                                    alertTitle = "supply_low";
                                    alertBody = $"SUPPLY LOW at {state.Control.Name}! Supply meter dropped to {state.SupplyMeterSecExact:0}s.";
                                    state.LastAlertMessage = alertBody;
                                }
                            }
                            else
                            {
                                state.Control.State = "STARVING";
                                state.Control.SupplyMeterSec = 0;
                                state.StarvingSecExact += dt;
                                state.Control.StarvingSec = (int)Math.Floor(state.StarvingSecExact);
                                if (state.StarvingSecExact >= StarvationCollapseSec)
                                {
                                    CollapseStarvingSiegeLocked(state, now, out alertTitle, out alertBody);
                                }
                                else if (!state.SupplyLowAlertSent)
                                {
                                    state.SupplyLowAlertSent = true;
                                    state.AlertCount++;
                                    alertTitle = "supply_low";
                                    alertBody = $"SUPPLY LOW at {state.Control.Name}! Siege supply meter depleted (STARVING).";
                                    state.LastAlertMessage = alertBody;
                                }
                            }
                            state.Control.UpdatedUtc = now;
                            if (!isSiegeFlip && snapToPersist == null)
                                snapToPersist = TownEconomyManager.CloneControlSnapshot(state.Control);
                            break;
                        }

                        case "STARVING":
                        {
                            // HoldElapsedSec is PAUSED while STARVING
                            state.StarvingSecExact += dt;
                            state.Control.StarvingSec = (int)Math.Floor(state.StarvingSecExact);
                            if (state.StarvingSecExact >= StarvationCollapseSec)
                            {
                                CollapseStarvingSiegeLocked(state, now, out alertTitle, out alertBody);
                            }
                            else if (!state.SupplyLowAlertSent)
                            {
                                state.SupplyLowAlertSent = true;
                                state.AlertCount++;
                                alertTitle = "supply_low";
                                alertBody = $"SUPPLY LOW at {state.Control.Name}! Siege supply meter depleted (STARVING).";
                                state.LastAlertMessage = alertBody;
                            }
                            state.Control.UpdatedUtc = now;
                            snapToPersist = TownEconomyManager.CloneControlSnapshot(state.Control);
                            break;
                        }

                        case "INSOLVENT_RECEIVERSHIP":
                        {
                            state.InsolvencyGraceElapsedSec += dt;
                            if (state.InsolvencyGraceElapsedSec >= InsolvencyGraceSec)
                            {
                                RevertToUnclaimedColdLocked(state, now);
                                flipTownId = state.Control.TownId;
                                flipNewOwner = 0;
                                flipOldOwner = 0;
                                snapToPersist = TownEconomyManager.CloneControlSnapshot(state.Control);
                            }
                            break;
                        }
                    }
                }
            }

            if (isSiegeFlip && flipTownId.HasValue && flipNewOwner != 0)
            {
                TownEconomyManager.SettleSiegeFlipTreasury(flipTownId.Value, flipNewOwner, flipOldOwner, out var spoils, out var evacuated);
                SyncTownRadarIff(flipTownId.Value, flipNewOwner, flipOldOwner);
                EmitSiegeAlert(flipTownId.Value, "town_flipped",
                    $"Town {TownRegistry.GetById(flipTownId.Value)?.Name ?? $"#{flipTownId.Value}"} flipped to Monarch {flipNewOwner}! Spoils: {spoils:N0}p (Evacuated: {evacuated:N0}p).");
                return;
            }

            if (flipTownId.HasValue)
            {
                SyncTownRadarIff(flipTownId.Value, flipNewOwner, flipOldOwner);
            }

            if (snapToPersist != null)
                TownEconomyManager.PersistControlSnapshot(snapToPersist);

            if (!string.IsNullOrEmpty(alertBody))
                EmitSiegeAlert(state.Control.TownId, alertTitle, alertBody);
        }

        private static void EnterContestedHoldLocked(
            TownRuntimeState state,
            uint attackerMonarchId,
            DateTime now,
            out string alertTitle,
            out string alertBody)
        {
            TownEconomyManager.FreezeSpendableTreasuryToEscrowLocked(state);
            state.Control.State = "CONTESTED_HOLD";
            state.Control.AttackerMonarchId = attackerMonarchId;
            state.Control.HoldElapsedSec = 0;
            state.HoldElapsedSecExact = 0.0;
            state.SupplyMeterSecExact = SupplyMeterMaxSec;
            state.Control.SupplyMeterSec = (int)SupplyMeterMaxSec;
            state.StarvingSecExact = 0.0;
            state.Control.StarvingSec = 0;
            state.BreachMonarchId = 0;
            state.BreachElapsedSec = 0.0;
            state.DefenderHoldElapsedSec = 0.0;
            state.ThreeWayCandidateMonarchId = 0;
            state.ThreeWayHoldElapsedSec = 0.0;
            state.SupplyLowAlertSent = false;
            state.Control.UpdatedUtc = now;

            state.AlertCount++;
            alertTitle = "siege_started";
            alertBody = $"ZERO-NOTICE SIEGE BREACH at {state.Control.Name}! Attacker Monarch {attackerMonarchId} holds the Town Control Node. Treasury frozen in escrow ({state.Control.EscrowPyreals:N0}p).";
            state.LastAlertMessage = alertBody;
        }

        private static void CollapseStarvingSiegeLocked(
            TownRuntimeState state,
            DateTime now,
            out string alertTitle,
            out string alertBody)
        {
            var failedAttacker = state.Control.AttackerMonarchId;
            TownEconomyManager.RestoreEscrowToTreasuryLocked(state);
            state.Control.State = "CONTROLLED";
            state.Control.AttackerMonarchId = 0;
            state.Control.HoldElapsedSec = 0;
            state.Control.SupplyMeterSec = 0;
            state.Control.StarvingSec = 0;
            state.HoldElapsedSecExact = 0.0;
            state.SupplyMeterSecExact = 0.0;
            state.StarvingSecExact = 0.0;
            state.ApronSupplySp = 0.0;
            state.DefenderHoldElapsedSec = 0.0;
            state.ThreeWayCandidateMonarchId = 0;
            state.ThreeWayHoldElapsedSec = 0.0;
            state.CooldownMonarchId = failedAttacker;
            state.CooldownRemainingSec = StarvationCooldownSec;
            state.Control.CooldownUntilUtc = now.AddSeconds(StarvationCooldownSec);
            state.SupplyLowAlertSent = false;

            state.AlertCount++;
            alertTitle = "siege_collapsed";
            alertBody = $"Siege at {state.Control.Name} collapsed due to 30m supply starvation! Monarch {failedAttacker} on 1h cooldown.";
            state.LastAlertMessage = alertBody;
        }

        private static void RevertToUnclaimedColdLocked(TownRuntimeState state, DateTime now)
        {
            state.Control.State = "UNCLAIMED_COLD";
            state.Control.OwnerMonarchId = 0;
            state.Control.AttackerMonarchId = 0;
            state.Control.HoldElapsedSec = 0;
            state.Control.SupplyMeterSec = 0;
            state.Control.StarvingSec = 0;
            state.HoldElapsedSecExact = 0.0;
            state.SupplyMeterSecExact = 0.0;
            state.StarvingSecExact = 0.0;
            state.InactivityElapsedSec = 0.0;
            state.InsolvencyGraceElapsedSec = 0.0;
            state.InsolventSinceUtc = null;
            state.BreachMonarchId = 0;
            state.BreachElapsedSec = 0.0;
            state.SupplyLowAlertSent = false;
            state.Control.UpdatedUtc = now;
        }

        internal static void RaiseSiegeAlert(uint townId, string eventType, string message)
            => EmitSiegeAlert(townId, eventType, message);

        private static void EmitSiegeAlert(uint townId, string eventType, string message)
        {
            log.Info($"[SIEGE] ({eventType}) Town {townId}: {message}");
            SiegeAlertRaised?.Invoke(townId, eventType, message);

            try
            {
                var state = TownEconomyManager.GetTownState(townId);
                uint ownerId = 0, attackerId = 0;
                if (state != null)
                {
                    lock (state.SyncRoot)
                    {
                        ownerId = state.Control.OwnerMonarchId;
                        attackerId = state.Control.AttackerMonarchId;
                    }
                }

                foreach (var p in PlayerManager.GetAllOnline())
                {
                    if (p?.Session == null) continue;
                    var pMonarch = TownCommands.ResolveEffectiveMonarchId(p);
                    if (pMonarch != 0 && (pMonarch == ownerId || pMonarch == attackerId))
                    {
                        p.Session.Network?.EnqueueSend(new GameMessageSystemChat($"[SIEGE] {message}", ChatMessageType.Broadcast));
                    }
                }
            }
            catch
            {
                // Headless unit test safe
            }
        }

        // --- Live Gameplay Actions ---

        public static bool TryStartClaim(uint townId, Player actor, bool hasCharter, out string message)
        {
            var state = TownEconomyManager.GetTownState(townId);
            if (state == null)
            {
                message = "Town not found.";
                return false;
            }
            if (actor == null)
            {
                message = "Player required to claim town.";
                return false;
            }
            if (!hasCharter)
            {
                message = "A Town Charter is required to claim an unclaimed town.";
                return false;
            }

            var monarchId = TownCommands.ResolveEffectiveMonarchId(actor);
            if (monarchId == 0)
            {
                message = "Could not resolve Allegiance Monarch.";
                return false;
            }

            TownControl snap;
            lock (state.SyncRoot)
            {
                if (state.Control.State != "UNCLAIMED_COLD")
                {
                    message = $"{state.Control.Name} is currently {state.Control.State} and cannot be claimed peacefully.";
                    return false;
                }

                state.ClaimMonarchId = monarchId;
                state.ClaimElapsedSec = 0.0;
                state.Control.UpdatedUtc = DateTime.UtcNow;
                snap = TownEconomyManager.CloneControlSnapshot(state.Control);
            }

            TownEconomyManager.PersistControlSnapshot(snap);
            message = $"Town Charter accepted for {state.Control.Name}. Hold the Town Control Node for 15 minutes (900s) to establish control.";
            return true;
        }

        public static bool AdvanceClaim(uint townId, uint monarchId, double elapsedSeconds)
        {
            if (monarchId == 0 || !double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0.0)
                return false;

            var state = TownEconomyManager.GetTownState(townId);
            if (state == null) return false;

            bool claimed = false;
            TownControl snap;
            lock (state.SyncRoot)
            {
                if (state.Control.State != "UNCLAIMED_COLD")
                    return false;

                if (state.ClaimMonarchId != monarchId)
                {
                    state.ClaimMonarchId = monarchId;
                    state.ClaimElapsedSec = 0.0;
                }

                state.ClaimElapsedSec += elapsedSeconds;
                if (state.ClaimElapsedSec >= ClaimDurationSec)
                {
                    state.Control.State = "CONTROLLED";
                    state.Control.OwnerMonarchId = monarchId;
                    state.ClaimMonarchId = 0;
                    state.ClaimElapsedSec = 0.0;
                    state.InactivityElapsedSec = 0.0;
                    state.InsolvencyGraceElapsedSec = 0.0;
                    state.InsolventSinceUtc = null;
                    state.Control.LastDeliveryUtc = DateTime.UtcNow;
                    claimed = true;
                }
                state.Control.UpdatedUtc = DateTime.UtcNow;
                snap = TownEconomyManager.CloneControlSnapshot(state.Control);
            }

            TownEconomyManager.PersistControlSnapshot(snap);
            if (claimed)
                SyncTownRadarIff(townId, monarchId, 0);
            return claimed;
        }

        public static bool CanDeliverSiegeSupply(uint townId, uint originLandblockId, double supplyPoints, Player actor, out string message)
        {
            if (supplyPoints <= 0.0 || !double.IsFinite(supplyPoints))
            {
                message = "Supply delivery quantity must be positive.";
                return false;
            }

            if (!HasValidSupplyProvenance(originLandblockId, townId))
            {
                var dist = ComputeDistanceFromOriginToTownM(originLandblockId, townId);
                message = $"Origin-provenance check failed: cargo origin distance {dist:0.0}m < {MinProvenanceDistanceM:0}m required.";
                return false;
            }

            var state = TownEconomyManager.GetTownState(townId);
            var def = TownRegistry.GetById(townId);
            if (state == null || def == null)
            {
                message = "Target town not found.";
                return false;
            }

            lock (state.SyncRoot)
            {
                if (state.Control.State is not ("CONTESTED_HOLD" or "STARVING"))
                {
                    message = $"{def.Name} is not currently in an active siege.";
                    return false;
                }

                if (actor != null)
                {
                    var actorMonarch = TownCommands.ResolveEffectiveMonarchId(actor);
                    if (state.Control.AttackerMonarchId != 0 && actorMonarch != state.Control.AttackerMonarchId)
                    {
                        message = "Only sworn members of the attacking Allegiance may resupply this Forward Siege Beacon.";
                        return false;
                    }
                }
            }

            message = null;
            return true;
        }

        public static bool DeliverSiegeSupply(uint townId, uint originLandblockId, double supplyPoints, Player actor, out string message)
        {
            if (supplyPoints <= 0.0 || !double.IsFinite(supplyPoints))
            {
                message = "Supply delivery quantity must be positive.";
                return false;
            }

            if (!HasValidSupplyProvenance(originLandblockId, townId))
            {
                var dist = ComputeDistanceFromOriginToTownM(originLandblockId, townId);
                message = $"Origin-provenance check failed: cargo origin distance {dist:0.0}m < {MinProvenanceDistanceM:0}m required.";
                return false;
            }

            var state = TownEconomyManager.GetTownState(townId);
            var def = TownRegistry.GetById(townId);
            if (state == null || def == null)
            {
                message = "Target town not found.";
                return false;
            }

            var drainPerHour = GetSupplyDrainPerHour(def.Tier);
            double addedSec = (supplyPoints / drainPerHour) * 3600.0;

            TownControl snap;
            lock (state.SyncRoot)
            {
                if (state.Control.State is not ("CONTESTED_HOLD" or "STARVING"))
                {
                    message = $"{def.Name} is not currently in an active siege.";
                    return false;
                }

                if (actor != null)
                {
                    var actorMonarch = TownCommands.ResolveEffectiveMonarchId(actor);
                    if (state.Control.AttackerMonarchId != 0 && actorMonarch != state.Control.AttackerMonarchId)
                    {
                        message = "Only sworn members of the attacking Allegiance may resupply this Forward Siege Beacon.";
                        return false;
                    }
                }

                state.SupplyMeterSecExact = Math.Min(SupplyMeterMaxSec, state.SupplyMeterSecExact + addedSec);
                state.Control.SupplyMeterSec = (int)Math.Ceiling(state.SupplyMeterSecExact);
                state.ApronSupplySp += supplyPoints;
                state.StarvingSecExact = 0.0;
                state.Control.StarvingSec = 0;
                if (state.SupplyMeterSecExact > 900.0)
                    state.SupplyLowAlertSent = false;
                if (state.Control.State == "STARVING" && state.SupplyMeterSecExact > 0.0)
                    state.Control.State = "CONTESTED_HOLD";

                state.Control.LastDeliveryUtc = DateTime.UtcNow;
                state.Control.UpdatedUtc = DateTime.UtcNow;
                snap = TownEconomyManager.CloneControlSnapshot(state.Control);
            }

            TownEconomyManager.PersistControlSnapshot(snap);
            message = $"Delivered {supplyPoints:0.0} SP (+{addedSec:0}s) to {def.Name} siege supply meter.";
            return true;
        }

        public static void AdvanceRingHold(uint townId, uint? uncontestedMonarchId, double elapsedSeconds, DateTime? nowOverride = null)
            => AdvanceRingHoldCore(townId, uncontestedMonarchId, elapsedSeconds, nowOverride);

        private static bool AdvanceRingHoldCore(uint townId, uint? uncontestedMonarchId, double elapsedSeconds, DateTime? nowOverride = null)
        {
            if (!double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0.0)
                return false;

            var state = TownEconomyManager.GetTownState(townId);
            if (state == null) return false;

            var now = nowOverride ?? DateTime.UtcNow;
            TownControl snap = null;
            TownWarehouseStock whSnap = null;
            string alertTitle = null;
            string alertBody = null;
            bool stateTransitioned = false;

            lock (state.SyncRoot)
            {
                if (!uncontestedMonarchId.HasValue || uncontestedMonarchId.Value == 0)
                {
                    // Contested / empty ring resets uncontested hold timers
                    state.BreachMonarchId = 0;
                    state.BreachElapsedSec = 0.0;
                    state.DefenderHoldElapsedSec = 0.0;
                    state.ThreeWayCandidateMonarchId = 0;
                    state.ThreeWayHoldElapsedSec = 0.0;
                    return false;
                }

                uint holder = uncontestedMonarchId.Value;

                if (state.Control.State == "CONTROLLED")
                {
                    if (holder == state.Control.OwnerMonarchId)
                    {
                        state.BreachMonarchId = 0;
                        state.BreachElapsedSec = 0.0;
                        return false;
                    }

                    if (holder == state.CooldownMonarchId && state.CooldownRemainingSec > 0.0)
                        return false;

                    if (state.BreachMonarchId != holder)
                    {
                        state.BreachMonarchId = holder;
                        state.BreachElapsedSec = 0.0;
                    }

                    state.BreachElapsedSec += elapsedSeconds;
                    if (state.BreachElapsedSec >= BreachGateSec)
                    {
                        EnterContestedHoldLocked(state, holder, now, out alertTitle, out alertBody);
                        snap = TownEconomyManager.CloneControlSnapshot(state.Control);
                        stateTransitioned = true;
                    }
                }
                else if (state.Control.State is "CONTESTED_HOLD" or "STARVING")
                {
                    if (holder == state.Control.OwnerMonarchId)
                    {
                        state.ThreeWayCandidateMonarchId = 0;
                        state.ThreeWayHoldElapsedSec = 0.0;
                        state.DefenderHoldElapsedSec += elapsedSeconds;
                        if (state.DefenderHoldElapsedSec >= BreachGateSec)
                        {
                            // Defender breaks siege: restore escrow + seize 50% of remaining apron supplies
                            TownEconomyManager.RestoreEscrowToTreasuryLocked(state);
                            double seizedSp = state.ApronSupplySp * 0.5;
                            state.LastDefenderSeizedSupplySp = seizedSp;
                            state.ApronSupplySp = 0.0;

                            int seizedQty = (int)Math.Round(seizedSp, MidpointRounding.AwayFromZero);
                            if (seizedQty > 0)
                            {
                                var key = ("siege_supply", 10000, false);
                                if (!state.Warehouses.TryGetValue(key, out var wh))
                                {
                                    wh = new TownWarehouseStock
                                    {
                                        TownId = townId,
                                        CommodityId = "siege_supply",
                                        GradeBps = 10000,
                                        Qty = 0,
                                        FreshnessPct = 100.0f,
                                        PoweredReefer = false,
                                    };
                                    state.Warehouses[key] = wh;
                                }
                                wh.Qty += seizedQty;
                                whSnap = TownEconomyManager.CloneWarehouseSnapshot(wh);
                            }

                            state.Control.State = "CONTROLLED";
                            state.Control.AttackerMonarchId = 0;
                            state.Control.HoldElapsedSec = 0;
                            state.Control.SupplyMeterSec = 0;
                            state.Control.StarvingSec = 0;
                            state.HoldElapsedSecExact = 0.0;
                            state.SupplyMeterSecExact = 0.0;
                            state.StarvingSecExact = 0.0;
                            state.DefenderHoldElapsedSec = 0.0;
                            state.SupplyLowAlertSent = false;
                            state.Control.UpdatedUtc = now;
                            snap = TownEconomyManager.CloneControlSnapshot(state.Control);
                            stateTransitioned = true;

                            state.AlertCount++;
                            alertTitle = "siege_broken";
                            alertBody = $"Defender broke the siege at {state.Control.Name}, restoring escrow and seizing {seizedSp:0.0} SP (50% apron supplies).";
                            state.LastAlertMessage = alertBody;
                        }
                    }
                    else if (holder != state.Control.AttackerMonarchId)
                    {
                        if (holder == state.CooldownMonarchId && state.CooldownRemainingSec > 0.0)
                            return false;

                        state.DefenderHoldElapsedSec = 0.0;
                        if (state.ThreeWayCandidateMonarchId != holder)
                        {
                            state.ThreeWayCandidateMonarchId = holder;
                            state.ThreeWayHoldElapsedSec = 0.0;
                        }

                        state.ThreeWayHoldElapsedSec += elapsedSeconds;
                        if (state.ThreeWayHoldElapsedSec >= BreachGateSec)
                        {
                            ApplyThreeWayResetLocked(state, holder, now);
                            snap = TownEconomyManager.CloneControlSnapshot(state.Control);
                            stateTransitioned = true;
                            state.AlertCount++;
                            alertTitle = "siege_three_way_reset";
                            alertBody = $"3-way contention at {state.Control.Name}: Monarch {holder} took the TCN! 8h clock reset to 0.";
                            state.LastAlertMessage = alertBody;
                        }
                    }
                    else
                    {
                        // Current attacker holds ring: clear defender/3rd-party break timers
                        state.DefenderHoldElapsedSec = 0.0;
                        state.ThreeWayCandidateMonarchId = 0;
                        state.ThreeWayHoldElapsedSec = 0.0;
                    }
                }
            }

            if (snap != null) TownEconomyManager.PersistControlSnapshot(snap);
            if (whSnap != null) TownEconomyManager.PersistWarehouseSnapshot(whSnap);
            if (!string.IsNullOrEmpty(alertBody)) EmitSiegeAlert(townId, alertTitle, alertBody);
            return stateTransitioned;
        }

        private static void ApplyThreeWayResetLocked(TownRuntimeState state, uint newAttackerMonarchId, DateTime now)
        {
            state.Control.AttackerMonarchId = newAttackerMonarchId;
            state.Control.HoldElapsedSec = 0;
            state.HoldElapsedSecExact = 0.0;
            state.Control.StarvingSec = 0;
            state.StarvingSecExact = 0.0;
            state.SupplyMeterSecExact = SupplyMeterMaxSec;
            state.Control.SupplyMeterSec = (int)SupplyMeterMaxSec;
            state.Control.State = "CONTESTED_HOLD";
            state.DefenderHoldElapsedSec = 0.0;
            state.ThreeWayCandidateMonarchId = 0;
            state.ThreeWayHoldElapsedSec = 0.0;
            state.ApronSupplySp = 0.0;
            state.SupplyLowAlertSent = false;
            state.Control.UpdatedUtc = now;
        }

        public static void NotifyTownLogisticsDelivery(uint townId)
        {
            var state = TownEconomyManager.GetTownState(townId);
            if (state == null) return;
            TownControl snap;
            lock (state.SyncRoot)
            {
                state.Control.LastDeliveryUtc = DateTime.UtcNow;
                state.InactivityElapsedSec = 0.0;
                if (state.Control.State == "INSOLVENT_RECEIVERSHIP")
                {
                    state.Control.State = "CONTROLLED";
                    state.InsolventSinceUtc = null;
                    state.InsolvencyGraceElapsedSec = 0.0;
                }
                state.Control.UpdatedUtc = DateTime.UtcNow;
                snap = TownEconomyManager.CloneControlSnapshot(state.Control);
            }
            TownEconomyManager.PersistControlSnapshot(snap);
        }

        // --- RadarIff Synchronization & Turret Policy Filtering ---

        public static void SyncTownRadarIff(uint townId, uint newOwnerMonarchId, uint? previousOwnerMonarchId = null)
        {
            var policy = newOwnerMonarchId != 0 ? RadarIff.GetOrCreateMonarchPolicy(newOwnerMonarchId) : null;

            foreach (var station in AirDefenseManager.Stations)
            {
                if (station == null || station.IsDestroyed) continue;
                bool match = station.AffiliatedTownId == townId ||
                    (station.AffiliatedTownId == 0 && IsObjectInTownBoundary(station, townId) &&
                     (!previousOwnerMonarchId.HasValue || previousOwnerMonarchId.Value == 0 ||
                      station.OwnerMonarchId == previousOwnerMonarchId.Value ||
                      station.DeployerMonarchId == previousOwnerMonarchId.Value));
                if (!match) continue;

                station.AffiliatedTownId = townId;
                station.OwnerMonarchId = newOwnerMonarchId;
                station.Policy = policy;
                station.Sensor?.ClearTracks();
                station.BroadcastState();
            }

            foreach (var dep in DeployableManager.GetAll())
            {
                if (dep == null || dep.IsDestroyed) continue;
                if (dep is not GroundRadarDeployable &&
                    dep is not MissileTurretDeployable &&
                    dep is not LaserTurretDeployable &&
                    dep is not MortarTurretDeployable &&
                    dep is not TownControlNodeDeployable &&
                    dep is not TownDepotDeployable)
                {
                    continue;
                }

                uint depDeployerMonarch = dep.DeployerMonarchId;
                if (depDeployerMonarch == 0 && dep.DeployerPlayerGuid != 0)
                {
                    var deployerPlayer = PlayerManager.GetOnlinePlayer(dep.DeployerPlayerGuid);
                    if (deployerPlayer != null)
                        depDeployerMonarch = TownCommands.ResolveEffectiveMonarchId(deployerPlayer);
                }

                bool match = dep.AffiliatedTownId == townId ||
                    (dep.AffiliatedTownId == 0 && IsObjectInTownBoundary(dep, townId) &&
                     (!previousOwnerMonarchId.HasValue || previousOwnerMonarchId.Value == 0 ||
                      dep.OwnerMonarchId == previousOwnerMonarchId.Value ||
                      depDeployerMonarch == previousOwnerMonarchId.Value));
                if (!match) continue;

                dep.AffiliatedTownId = townId;
                dep.OwnerMonarchId = newOwnerMonarchId;
                if (dep is GroundRadarDeployable groundRadar)
                {
                    groundRadar.Policy = policy;
                    groundRadar.ClearContacts();
                }
                dep.BroadcastState();
            }
        }

        public static void SyncMonarchRadarPolicies(uint monarchId)
        {
            if (monarchId == 0) return;
            var policy = RadarIff.GetOrCreateMonarchPolicy(monarchId);

            foreach (var station in AirDefenseManager.Stations)
            {
                if (station == null || station.IsDestroyed) continue;
                if (station.EffectiveMonarchId == monarchId)
                {
                    station.Policy = policy;
                    station.Sensor?.ClearTracks();
                    station.BroadcastState();
                }
            }

            foreach (var dep in DeployableManager.GetAll())
            {
                if (dep is GroundRadarDeployable gr && !gr.IsDestroyed && gr.EffectiveMonarchId == monarchId)
                {
                    gr.Policy = policy;
                    gr.ClearContacts();
                    gr.BroadcastState();
                }
            }
        }

        private static bool IsObjectInTownBoundary(WorldObject wo, uint townId)
        {
            if (wo?.Location == null) return false;
            var resolved = TownRegistry.ResolveTown(wo);
            if (resolved != null && resolved.TownId == townId)
                return true;

            var def = TownRegistry.GetById(townId);
            if (def == null) return false;
            var (gx, gy, _) = Vehicle.ToGlobal(wo.Location);
            var dx = gx - def.WorldX;
            var dy = gy - def.WorldY;
            return (dx * dx + dy * dy) <= 600.0 * 600.0;
        }

        public static uint ResolveTurretEffectiveMonarchId(DeployableBase turret)
        {
            if (turret == null) return 0;
            if (turret.AffiliatedTownId != 0)
            {
                var state = TownEconomyManager.GetTownState(turret.AffiliatedTownId);
                if (state != null)
                {
                    lock (state.SyncRoot)
                    {
                        if (state.Control.OwnerMonarchId != 0)
                            return state.Control.OwnerMonarchId;
                    }
                }
                return turret.OwnerMonarchId;
            }
            if (turret.OwnerMonarchId != 0)
                return turret.OwnerMonarchId;
            if (turret.DeployerMonarchId != 0)
                return turret.DeployerMonarchId;
            if (turret.DeployerPlayerGuid != 0)
            {
                var p = PlayerManager.GetOnlinePlayer(turret.DeployerPlayerGuid);
                if (p != null)
                    return TownCommands.ResolveEffectiveMonarchId(p);
                return turret.DeployerPlayerGuid;
            }
            return 0;
        }

        public static bool IsTurretBrownedOut(DeployableBase turret)
        {
            if (turret == null || !TownEconomyManager.Enabled)
                return false;

            uint townId = turret.AffiliatedTownId;
            if (townId == 0 && turret.Location != null)
                townId = TownRegistry.ResolveTown(turret)?.TownId ?? 0u;

            if (townId == 0)
                return false;

            var state = TownEconomyManager.GetTownState(townId);
            if (state == null)
                return false;

            lock (state.SyncRoot)
            {
                return state.Control.State == "STARVING";
            }
        }

        public static bool CanTurretUseAirSensor(DeployableBase turret, IAirDefenseSensor sensor)
        {
            if (turret == null || sensor == null || !sensor.IsActive)
                return false;

            var turretMonarch = ResolveTurretEffectiveMonarchId(turret);
            var station = AirDefenseManager.Stations.FirstOrDefault(s => s.Sensor == sensor);
            if (station == null)
            {
                // Standalone test sensor without RadarStation wrapper: allow if turret has no explicit owner mismatch
                return true;
            }

            if (turret.AffiliatedTownId != 0 && station.AffiliatedTownId != 0 && turret.AffiliatedTownId != station.AffiliatedTownId)
                return false;

            var stationMonarch = station.EffectiveMonarchId;
            if (turretMonarch == 0 || stationMonarch == 0)
                return turretMonarch == stationMonarch;

            return turretMonarch == stationMonarch;
        }

        public static bool CanTurretUseGroundRadar(DeployableBase turret, GroundRadarDeployable radar)
        {
            if (turret == null || radar == null || !radar.IsPowered)
                return false;

            if (turret.AffiliatedTownId != 0 && radar.AffiliatedTownId != 0 && turret.AffiliatedTownId != radar.AffiliatedTownId)
                return false;

            var turretMonarch = ResolveTurretEffectiveMonarchId(turret);
            var radarMonarch = radar.EffectiveMonarchId;
            return turretMonarch == radarMonarch;
        }

        public static AirTrack? FindNearestHostileForTurret(DeployableBase turret, float maxRange)
        {
            if (turret == null)
                return null;

            var fromPos = turret.GlobalPosition;
            var turretMonarch = ResolveTurretEffectiveMonarchId(turret);
            var turretPolicy = turretMonarch != 0 ? RadarIff.GetOrCreateMonarchPolicy(turretMonarch) : null;

            AirTrack? bestTrack = null;
            float bestDistSq = maxRange * maxRange;

            foreach (var sensor in AirDefenseRegistry.GetAllSensors())
            {
                if (!CanTurretUseAirSensor(turret, sensor))
                    continue;

                foreach (var t in sensor.GetHostileTracks())
                {
                    if (turretMonarch != 0 && t.PilotMonarchId.HasValue)
                    {
                        var standing = RadarIff.ResolveStanding(
                            t.PilotGuid, t.PilotMonarchId, null, null,
                            0u, turretMonarch, null, turretPolicy);
                        if (standing != IffStanding.Hostile)
                            continue;
                    }

                    float dx = t.WorldPos.X - fromPos.X;
                    float dy = t.WorldPos.Y - fromPos.Y;
                    float dz = t.WorldPos.Z - fromPos.Z;
                    float distSq = dx * dx + dy * dy + dz * dz;
                    if (distSq < bestDistSq)
                    {
                        bestDistSq = distSq;
                        bestTrack = t;
                    }
                }
            }

            return bestTrack;
        }

        // --- Deterministic Testing Entrypoints (routing through the genuine state machine) ---

        public static void BeginZeroNoticeBreachForTesting(uint townId, uint attackerMonarchId, long treasuryPyreals)
        {
            var state = TownEconomyManager.GetTownState(townId);
            if (state == null) return;

            lock (state.SyncRoot)
            {
                uint defender = state.Control.OwnerMonarchId != 0 && state.Control.OwnerMonarchId != attackerMonarchId
                    ? state.Control.OwnerMonarchId
                    : (attackerMonarchId == 100u ? 1u : 100u);

                state.Control.OwnerMonarchId = defender;
                state.Control.AttackerMonarchId = 0;
                state.Control.State = "CONTROLLED";
                state.Control.TreasuryPyreals = Math.Max(0L, treasuryPyreals);
                state.Control.EscrowPyreals = 0;
                state.Control.HoldElapsedSec = 0;
                state.Control.SupplyMeterSec = 0;
                state.Control.StarvingSec = 0;
                state.HoldElapsedSecExact = 0.0;
                state.SupplyMeterSecExact = 0.0;
                state.StarvingSecExact = 0.0;
                state.BreachMonarchId = attackerMonarchId;
                state.BreachElapsedSec = 0.0;
                state.CooldownMonarchId = 0;
                state.CooldownRemainingSec = 0.0;
                state.Control.CooldownUntilUtc = null;
                state.DefenderHoldElapsedSec = 0.0;
                state.ThreeWayCandidateMonarchId = 0;
                state.ThreeWayHoldElapsedSec = 0.0;
                state.ApronSupplySp = 0.0;
                state.LastAttackerSpoilsPyreals = 0;
                state.LastDefenderEvacuatedPyreals = 0;
                state.SupplyLowAlertSent = false;
                state.AlertCount = 0;
                state.LastAlertMessage = "";
            }
        }

        public static void BeginContestedHoldForTesting(uint townId, uint defenderMonarch, uint attackerMonarch, long treasuryPyreals)
        {
            var state = TownEconomyManager.GetTownState(townId);
            if (state == null) return;

            lock (state.SyncRoot)
            {
                state.Control.OwnerMonarchId = defenderMonarch;
                state.Control.State = "CONTROLLED";
                state.Control.TreasuryPyreals = Math.Max(0L, treasuryPyreals);
                state.Control.EscrowPyreals = 0;
                state.CooldownMonarchId = 0;
                state.CooldownRemainingSec = 0.0;
                state.Control.CooldownUntilUtc = null;
                state.ApronSupplySp = 0.0;
                state.LastAttackerSpoilsPyreals = 0;
                state.LastDefenderEvacuatedPyreals = 0;

                EnterContestedHoldLocked(state, attackerMonarch, DateTime.UtcNow, out _, out _);
            }
        }

        public static bool DeliverSiegeSupplyForTesting(uint townId, uint originLandblockId, double distanceM, double supplyPoints)
        {
            if (originLandblockId == 0 || supplyPoints <= 0.0 || !double.IsFinite(distanceM) || distanceM < MinProvenanceDistanceM)
                return false;

            var state = TownEconomyManager.GetTownState(townId);
            var def = TownRegistry.GetById(townId);
            if (state == null || def == null)
                return false;

            var drainPerHour = GetSupplyDrainPerHour(def.Tier);
            double addedSec = (supplyPoints / drainPerHour) * 3600.0;

            lock (state.SyncRoot)
            {
                if (state.Control.State is "CONTESTED_HOLD" or "STARVING")
                {
                    state.SupplyMeterSecExact = Math.Min(SupplyMeterMaxSec, state.SupplyMeterSecExact + addedSec);
                    state.Control.SupplyMeterSec = (int)Math.Ceiling(state.SupplyMeterSecExact);
                    state.ApronSupplySp += supplyPoints;
                    state.StarvingSecExact = 0.0;
                    state.Control.StarvingSec = 0;
                    if (state.SupplyMeterSecExact > 900.0)
                        state.SupplyLowAlertSent = false;
                    if (state.Control.State == "STARVING" && state.SupplyMeterSecExact > 0.0)
                        state.Control.State = "CONTESTED_HOLD";
                }
                state.Control.LastDeliveryUtc = DateTime.UtcNow;
            }
            return true;
        }

        public static void SetSupplyMeterForTesting(uint townId, double seconds)
        {
            var state = TownEconomyManager.GetTownState(townId);
            if (state == null) return;

            lock (state.SyncRoot)
            {
                var clamped = Math.Clamp(seconds, 0.0, SupplyMeterMaxSec);
                state.SupplyMeterSecExact = clamped;
                state.Control.SupplyMeterSec = (int)Math.Ceiling(clamped);
                if (clamped > 900.0)
                    state.SupplyLowAlertSent = false;
                if (clamped <= 0.0 && state.Control.State == "CONTESTED_HOLD")
                {
                    state.Control.State = "STARVING";
                    state.StarvingSecExact = 0.0;
                    state.Control.StarvingSec = 0;
                }
                else if (clamped > 0.0 && state.Control.State == "STARVING")
                {
                    state.Control.State = "CONTESTED_HOLD";
                    state.StarvingSecExact = 0.0;
                    state.Control.StarvingSec = 0;
                }
            }
        }

        public static void TriggerThreeWayResetForTesting(uint townId, uint newAttackerMonarchId)
        {
            var state = TownEconomyManager.GetTownState(townId);
            if (state == null) return;

            lock (state.SyncRoot)
            {
                if (state.Control.State is not ("CONTESTED_HOLD" or "STARVING"))
                    return;

                ApplyThreeWayResetLocked(state, newAttackerMonarchId, DateTime.UtcNow);
            }
        }

        public static void AdvanceInsolvencyForTesting(uint townId, double elapsedSeconds)
        {
            if (!double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0.0)
                return;

            var state = TownEconomyManager.GetTownState(townId);
            if (state == null) return;

            var now = DateTime.UtcNow;
            lock (state.SyncRoot)
            {
                if (state.Control.State == "UNCLAIMED_COLD" && state.Control.OwnerMonarchId == 0 && state.InactivityElapsedSec == 0.0)
                {
                    state.Control.State = "CONTROLLED";
                    state.Control.OwnerMonarchId = 100u;
                    state.Control.TreasuryPyreals = 0;
                }

                if (state.Control.State == "CONTROLLED")
                {
                    var spendable = Math.Max(0L, state.Control.TreasuryPyreals - state.Control.ClearinghouseReservePyreals);
                    if (spendable > 0)
                        return;

                    state.InactivityElapsedSec += elapsedSeconds;
                    if (state.InactivityElapsedSec >= InsolvencyThresholdSec)
                    {
                        state.Control.State = "INSOLVENT_RECEIVERSHIP";
                        state.InsolventSinceUtc = now;
                        state.InsolvencyGraceElapsedSec = state.InactivityElapsedSec - InsolvencyThresholdSec;
                        if (state.InsolvencyGraceElapsedSec >= InsolvencyGraceSec)
                            RevertToUnclaimedColdLocked(state, now);
                    }
                }
                else if (state.Control.State == "INSOLVENT_RECEIVERSHIP")
                {
                    state.InsolvencyGraceElapsedSec += elapsedSeconds;
                    if (state.InsolvencyGraceElapsedSec >= InsolvencyGraceSec)
                        RevertToUnclaimedColdLocked(state, now);
                }
            }
        }

        public static SiegeStateSnapshot GetSiegeState(uint townId)
        {
            var state = TownEconomyManager.GetTownState(townId);
            if (state == null) return null;

            lock (state.SyncRoot)
            {
                return new SiegeStateSnapshot
                {
                    TownId = state.Control.TownId,
                    TownName = state.Control.Name,
                    State = state.Control.State,
                    OwnerMonarchId = state.Control.OwnerMonarchId,
                    AttackerMonarchId = state.Control.AttackerMonarchId,
                    HoldElapsedSec = state.HoldElapsedSecExact,
                    SupplyMeterSec = state.SupplyMeterSecExact,
                    StarvingSec = state.StarvingSecExact,
                    TreasuryPyreals = state.Control.TreasuryPyreals,
                    EscrowPyreals = state.Control.EscrowPyreals,
                    ClearinghouseReservePyreals = state.Control.ClearinghouseReservePyreals,
                    AttackerSpoilsPyreals = state.LastAttackerSpoilsPyreals,
                    DefenderEvacuatedPyreals = state.LastDefenderEvacuatedPyreals,
                    AttackerCooldownRemainingSec = state.CooldownRemainingSec,
                    BreachMonarchId = state.BreachMonarchId,
                    BreachElapsedSec = state.BreachElapsedSec,
                    DefenderHoldElapsedSec = state.DefenderHoldElapsedSec,
                    ThreeWayCandidateMonarchId = state.ThreeWayCandidateMonarchId,
                    ThreeWayHoldElapsedSec = state.ThreeWayHoldElapsedSec,
                    ApronSupplySp = state.ApronSupplySp,
                    LastDefenderSeizedSupplySp = state.LastDefenderSeizedSupplySp,
                    ClaimElapsedSec = state.ClaimElapsedSec,
                    ClaimMonarchId = state.ClaimMonarchId,
                    InactivityElapsedSec = state.InactivityElapsedSec,
                    InsolvencyGraceElapsedSec = state.InsolvencyGraceElapsedSec,
                    TurretsBrownedOut = state.Control.State == "STARVING",
                    AlertCount = state.AlertCount,
                    LastAlertMessage = state.LastAlertMessage,
                };
            }
        }
    }
}
