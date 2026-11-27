using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using ACE.Database;
using ACE.Database.Models.Shard;
using ACE.Entity;
using ACE.Server.Command.Handlers;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.AirDefense;
using ACE.Server.Vehicles.Deployables;
using ACE.Server.WorldObjects;
using log4net;

namespace ACE.Server.Economy
{
    public enum LogisticsLodState : byte
    {
        Macro = 0,
        Micro = 1,
    }

    public enum LogisticsConvoyStatus : byte
    {
        EnRoute = 0,
        Arrived = 1,
        OutOfFuel = 2,
        Interdicted = 3,
        Aborted = 4,
    }

    public enum LogisticsConvoyAction : byte
    {
        None = 0,
        Dispatch = 1,
        Abort = 2,
        Query = 3,
        Interdict = 4,
    }

    public sealed class LogisticsConvoyState
    {
        public ulong ConvoyId { get; set; }
        public uint OwnerMonarchId { get; set; }
        public string OwnerMonarchName { get; set; } = "";
        public uint VehicleGuid { get; set; }
        public string VehicleKind { get; set; } = "Semi379";
        public byte VehicleClass { get; set; } = (byte)ACE.Server.Vehicles.VehicleClass.HeavyTractor;
        public LogisticsLodState LodState { get; set; } = LogisticsLodState.Macro;
        public LogisticsConvoyStatus Status { get; set; } = LogisticsConvoyStatus.EnRoute;
        public uint OriginTownId { get; set; }
        public uint DestTownId { get; set; }
        public uint OriginPortId { get; set; }
        public uint DestPortId { get; set; }
        public uint OriginLandblockId { get; set; }
        public uint ContainerKind { get; set; }
        public string CommodityId { get; set; } = "";
        public int CommodityQty { get; set; }
        public double SplineSM { get; set; }
        public double FuelLiters { get; set; }
        public double WorldX { get; set; }
        public double WorldY { get; set; }
        public double WorldZ { get; set; }
        public double HeadingRad { get; set; }
        public LogisticsRoute Route { get; set; }
        public Vehicle ActiveVehicle { get; set; }
        public IsoContainerDeployable AttachedContainer { get; set; }
        public bool RadarDetected { get; set; }
        public uint DetectingMonarchId { get; set; }
        public uint DetectingSensorGuid { get; set; }
        public uint InterdictedByMonarchId { get; set; }
        public bool DeliverySettled { get; set; }
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
        internal readonly object SyncRoot = new object();

        public LogisticsConvoyStateMsg ToWireMsg()
        {
            var pos = Vehicle.ToPosition(WorldX, WorldY, WorldZ, Vehicle.YawOnly(HeadingRad));
            return new LogisticsConvoyStateMsg
            {
                ConvoyId = ConvoyId,
                OwnerMonarchId = OwnerMonarchId,
                VehicleGuid = VehicleGuid,
                VehicleClass = VehicleClass,
                LodState = (byte)LodState,
                Status = (byte)Status,
                Reserved = RadarDetected ? (byte)1 : (byte)0,
                OriginTownId = OriginTownId,
                DestTownId = DestTownId,
                OriginLandblock = OriginLandblockId,
                SplineSM = (float)Math.Max(0.0, SplineSM),
                FuelLiters = (float)Math.Max(0.0, FuelLiters),
                Cell = pos.Cell,
                Position = pos.Pos,
                Heading = (float)HeadingRad,
            };
        }

        public LogisticsConvoy ToDbRow() => new LogisticsConvoy
        {
            ConvoyId = ConvoyId,
            OwnerMonarchId = OwnerMonarchId,
            VehicleGuid = VehicleGuid,
            VehicleKind = VehicleKind ?? "Semi379",
            VehicleClass = VehicleClass,
            LodState = LodState.ToString(),
            OriginTownId = OriginTownId,
            DestTownId = DestTownId,
            OriginPortId = OriginPortId,
            DestPortId = DestPortId,
            OriginLandblockId = OriginLandblockId,
            ContainerKind = ContainerKind,
            CommodityId = CommodityId ?? "",
            CommodityQty = Math.Max(0, CommodityQty),
            SplineSM = double.IsFinite(SplineSM) ? Math.Max(0.0, SplineSM) : 0.0,
            FuelLiters = double.IsFinite(FuelLiters) ? Math.Max(0.0, FuelLiters) : 0.0,
            WorldX = double.IsFinite(WorldX) ? WorldX : 0.0,
            WorldY = double.IsFinite(WorldY) ? WorldY : 0.0,
            WorldZ = double.IsFinite(WorldZ) ? WorldZ : 0.0,
            HeadingRad = double.IsFinite(HeadingRad) ? HeadingRad : 0.0,
            Status = Status.ToString(),
            UpdatedUtc = UpdatedUtc,
        };

        public static LogisticsConvoyState FromDbRow(LogisticsConvoy row, LogisticsNavGraph nav = null)
        {
            if (row == null)
                return null;

            var status = Enum.TryParse<LogisticsConvoyStatus>(row.Status, true, out var st)
                ? st
                : LogisticsConvoyStatus.EnRoute;

            uint originLb = row.OriginLandblockId;
            LogisticsRoute route = null;
            if (nav != null)
            {
                var originTown = row.OriginTownId != 0 ? nav.GetTown(row.OriginTownId) : null;
                if (originLb != 0 && originLb <= 0xFFFFu)
                {
                    var p = nav.GetPortByLandblock(originLb);
                    if (p != null)
                        originLb = LogisticsNavGraph.NormalizePackedLandblockId(originLb, p.ContinentId);
                    else if (originTown != null)
                        originLb = LogisticsNavGraph.NormalizePackedLandblockId(originLb, originTown.ContinentId);
                }

                if ((row.OriginPortId != 0 && row.DestPortId != 0) || (row.OriginTownId != 0 && row.DestTownId != 0))
                {
                    LogisticsEngine.ResolveConvoyRoute(
                        nav,
                        row.OriginTownId,
                        row.DestTownId,
                        originLb,
                        row.OriginPortId,
                        row.DestPortId,
                        row.VehicleClass,
                        true,
                        out route);
                }
            }

            return new LogisticsConvoyState
            {
                ConvoyId = row.ConvoyId,
                OwnerMonarchId = row.OwnerMonarchId,
                OwnerMonarchName = LogisticsEngine.ResolveMonarchName(row.OwnerMonarchId),
                VehicleGuid = 0, // Re-materialize lazily when observer is <= 480 m
                VehicleKind = row.VehicleKind ?? "Semi379",
                VehicleClass = row.VehicleClass,
                LodState = LogisticsLodState.Macro,
                Status = status,
                OriginTownId = row.OriginTownId,
                DestTownId = row.DestTownId,
                OriginPortId = row.OriginPortId != 0 ? row.OriginPortId : (route?.OriginPortId ?? 0u),
                DestPortId = row.DestPortId != 0 ? row.DestPortId : (route?.DestPortId ?? 0u),
                OriginLandblockId = originLb,
                ContainerKind = row.ContainerKind,
                CommodityId = row.CommodityId ?? "",
                CommodityQty = Math.Max(0, row.CommodityQty),
                SplineSM = Math.Max(0.0, row.SplineSM),
                FuelLiters = Math.Max(0.0, row.FuelLiters),
                WorldX = row.WorldX,
                WorldY = row.WorldY,
                WorldZ = row.WorldZ,
                HeadingRad = row.HeadingRad,
                Route = route,
                UpdatedUtc = row.UpdatedUtc,
            };
        }
    }

    /// <summary>
    /// Phase D (F15) Dual-LOD LogisticsEngine:
    /// - 1 Hz Macro-LOD spline progression, real ULSD/HFO fuel consumption, out-of-fuel stall,
    ///   radar/patrol IFF sweep, OriginLandblockId >= 1,500 m provenance preservation, and delivery.
    /// - <= 480.0 m Micro-LOD seamless physical Vehicle materialization (Semi-379 & M/V Dereth Feeder),
    ///   active landblock retention (safely skipping Ocean Corridor 48960..68928), and clean dematerialization.
    /// </summary>
    public static class LogisticsEngine
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public const double MicroLodRadiusM = 480.0;
        public const double MacroLodStepSeconds = 1.0;

        // Fuel consumption rates & cruise speeds
        public const double TractorCruiseSpeedMps = 22.0;   // Semi-379 VCruise
        public const double TractorFuelBurnLitersPerM = 0.00040; // 0.40 L/km ULSD diesel
        public const double DefaultTractorFuelLiters = 300.0;

        public const double FeederShipCruiseSpeedMps = 6.2; // M/V Dereth Feeder maxSpeedMps
        public const double FeederShipFuelBurnLitersPerM = 0.0120; // 12.0 L/km Marine HFO
        public const double DefaultFeederShipFuelLiters = 25_000.0;

        public const double UlsdLitersPerUnit = 100.0;
        public const double MarineHfoLitersPerUnit = 5_000.0;

        public const double InterdictionRangeM = 150.0;
        public const ulong MaxSafeJsUInt53 = TownEconomyManager.MaxSafeJsUInt53;

        private static readonly ConcurrentDictionary<ulong, LogisticsConvoyState> _convoys = new();
        private static readonly List<Player> _testObservers = new();
        private static readonly object _observerLock = new();
        private static readonly object _tickLock = new();

        private static long _lastTickTimestamp = 0;
        private static double _macroAccumulator = 0.0;
        private static ulong _nextConvoyId = 1;
        private static volatile bool _initialized = false;

        public static event Action<ulong, uint, uint> ConvoyRadarDetected;
        public static event Action<ulong, uint, uint> ConvoyInterdicted;
        public static event Action<ulong, uint, string, int> ConvoyDelivered;

        public static bool ShouldMaterializeMicroLod(double distanceMeters)
            => double.IsFinite(distanceMeters) && distanceMeters >= 0.0 && distanceMeters <= MicroLodRadiusM;

        public static void Initialize()
        {
            LogisticsNavGraph nav = null;
            try
            {
                nav = LogisticsNavGraph.LoadDefault();
            }
            catch (Exception ex)
            {
                log.Warn($"[LOGISTICS] LogisticsNavGraph.LoadDefault failed during Initialize: {ex.Message}");
            }

            try
            {
                var shardDb = DatabaseManager.Shard?.BaseDatabase;
                if (shardDb != null)
                {
                    var rows = shardDb.LoadLogisticsConvoys();
                    ulong maxId = 0;
                    foreach (var row in rows)
                    {
                        if (row == null || row.ConvoyId == 0) continue;
                        if (row.ConvoyId <= MaxSafeJsUInt53 && row.ConvoyId > maxId) maxId = row.ConvoyId;

                        if (!Enum.TryParse<LogisticsConvoyStatus>(row.Status, true, out var parsedStatus))
                            parsedStatus = LogisticsConvoyStatus.EnRoute;

                        if (parsedStatus == LogisticsConvoyStatus.Arrived || parsedStatus == LogisticsConvoyStatus.Aborted)
                            continue;

                        var state = LogisticsConvoyState.FromDbRow(row, nav);
                        if (state == null)
                            continue;
                        _convoys[state.ConvoyId] = state;
                    }
                    if (maxId >= _nextConvoyId && maxId < MaxSafeJsUInt53)
                        _nextConvoyId = maxId + 1;
                }
            }
            catch (Exception ex)
            {
                log.Warn($"[LOGISTICS] Failed to load persisted logistics_convoy rows: {ex.Message}");
            }

            _initialized = true;
        }

        public static void ResetForTesting()
        {
            lock (_tickLock)
            {
                foreach (var convoy in _convoys.Values)
                {
                    if (convoy.ActiveVehicle != null)
                    {
                        try { VehicleManager.Despawn(convoy.ActiveVehicle, "logistics-reset"); } catch { }
                        convoy.ActiveVehicle = null;
                    }
                }
                _convoys.Clear();
                _macroAccumulator = 0.0;
                _lastTickTimestamp = 0;
                _nextConvoyId = 1;
                _initialized = true;
            }
            lock (_observerLock)
            {
                _testObservers.Clear();
            }
            ConvoyRadarDetected = null;
            ConvoyInterdicted = null;
            ConvoyDelivered = null;
        }

        private static ulong AllocateSafeConvoyIdLocked()
        {
            for (int attempts = 0; attempts < 10_000; attempts++)
            {
                if (_nextConvoyId == 0 || _nextConvoyId > MaxSafeJsUInt53)
                    _nextConvoyId = 1;
                ulong candidate = _nextConvoyId++;
                if (!_convoys.ContainsKey(candidate))
                    return candidate;
            }
            throw new InvalidOperationException("Exhausted safe 53-bit ConvoyId space.");
        }

        public static void RegisterObserverForTesting(Player player)
        {
            if (player == null) return;
            lock (_observerLock)
            {
                if (!_testObservers.Contains(player))
                    _testObservers.Add(player);
            }
        }

        public static void ClearObserversForTesting()
        {
            lock (_observerLock)
            {
                _testObservers.Clear();
            }
        }

        public static LogisticsConvoyState GetConvoy(ulong convoyId)
            => _convoys.TryGetValue(convoyId, out var c) ? c : null;

        public static IReadOnlyList<LogisticsConvoyState> GetAllConvoys()
            => _convoys.Values.OrderBy(c => c.ConvoyId).ToList();

        internal static string ResolveMonarchName(uint monarchId, Player actor = null)
        {
            if (actor != null)
            {
                var actorMonarchName = actor.Allegiance?.Monarch?.Player?.Name ?? actor.Allegiance?.AllegianceName;
                if (!string.IsNullOrWhiteSpace(actorMonarchName))
                    return actorMonarchName;
                if (monarchId != 0 && actor.Guid.Full == monarchId && !string.IsNullOrWhiteSpace(actor.Name))
                    return actor.Name;
            }
            if (monarchId != 0)
            {
                try
                {
                    var p = PlayerManager.GetOnlinePlayer(monarchId);
                    var n = p?.Allegiance?.Monarch?.Player?.Name ?? p?.Allegiance?.AllegianceName ?? p?.Name;
                    if (!string.IsNullOrWhiteSpace(n))
                        return n;
                }
                catch { }
            }
            return "";
        }

        public static LogisticsConvoyState DispatchConvoy(
            uint ownerMonarchId,
            uint originTownId,
            uint destTownId,
            byte vehicleClass,
            out string error,
            uint containerKind = 0,
            string commodityId = "",
            int commodityQty = 0,
            double? initialFuelLiters = null,
            bool allowFourWdLow = true,
            uint? explicitOriginLandblockId = null,
            IsoContainerDeployable attachedContainer = null,
            ulong? explicitConvoyId = null,
            string ownerMonarchName = "",
            uint? explicitOriginPortId = null,
            bool rejectDuplicateExplicitConvoyId = false,
            uint? explicitDestPortId = null)
        {
            error = null;
            if (!LogisticsNavGraph.IsSupportedVehicleClass(vehicleClass))
            {
                error = $"Unsupported vehicle class {vehicleClass}.";
                return null;
            }

            if (originTownId == 0 || destTownId == 0)
            {
                error = "Origin and destination towns are required.";
                return null;
            }

            bool isShip = vehicleClass == (byte)ACE.Server.Vehicles.VehicleClass.ContainerShipFeeder;
            bool hasExplicitPortTarget = isShip && explicitDestPortId.HasValue && explicitDestPortId.Value != 0;
            if (!hasExplicitPortTarget && originTownId == destTownId)
            {
                error = "Origin and destination towns must be different.";
                return null;
            }

            LogisticsNavGraph nav;
            try
            {
                nav = LogisticsNavGraph.LoadDefault();
            }
            catch (Exception ex)
            {
                error = $"Navigation graph unavailable: {ex.Message}";
                return null;
            }

            if (nav.HasInnerSeaLane())
            {
                error = "Navigation graph rejected due to excluded basin.";
                return null;
            }

            LogisticsRoute route = null;
            if (isShip && ((explicitOriginPortId.HasValue && explicitOriginPortId.Value != 0) ||
                           (explicitDestPortId.HasValue && explicitDestPortId.Value != 0)))
            {
                var originPortNav = explicitOriginPortId.HasValue && explicitOriginPortId.Value != 0
                    ? nav.GetPort(explicitOriginPortId.Value)
                    : nav.FindNearestPortToTown(originTownId);
                var destPortNav = explicitDestPortId.HasValue && explicitDestPortId.Value != 0
                    ? nav.GetPort(explicitDestPortId.Value)
                    : nav.FindNearestPortToTown(destTownId);
                if (originPortNav != null && destPortNav != null && originPortNav.PortId != destPortNav.PortId &&
                    nav.TryFindSeaRoute(originPortNav.PortId, destPortNav.PortId, out var explicitSeaRoute))
                {
                    route = new LogisticsRoute
                    {
                        OriginNodeId = explicitSeaRoute.OriginNodeId,
                        DestNodeId = explicitSeaRoute.DestNodeId,
                        OriginTownId = originTownId,
                        DestTownId = destTownId,
                        OriginPortId = explicitSeaRoute.OriginPortId,
                        DestPortId = explicitSeaRoute.DestPortId,
                        UsesSea = true,
                        Uses4wdLow = false,
                        TotalLengthM = explicitSeaRoute.TotalLengthM,
                        Waypoints = explicitSeaRoute.Waypoints,
                    };
                }
            }
            else
            {
                nav.TryFindRoute(originTownId, destTownId, vehicleClass, allowFourWdLow, out route);
            }

            if (route == null || route.TotalLengthM <= 0.0)
            {
                error = isShip
                    ? $"No valid Outer Ocean sea route between {originTownId} and {destTownId} for ContainerShipFeeder."
                    : $"No valid overland logistics route between town {originTownId} and town {destTownId} for vehicle class {vehicleClass}.";
                return null;
            }

            var originTown = nav.GetTown(originTownId);
            var originPort = isShip && route.OriginPortId != 0 ? nav.GetPort(route.OriginPortId) : null;
            uint originLb;
            if (explicitOriginLandblockId.HasValue && explicitOriginLandblockId.Value != 0)
            {
                byte cont = originTown?.ContinentId ?? ((explicitOriginLandblockId.Value & 0x8000u) != 0 ? (byte)1 : (byte)0);
                originLb = LogisticsNavGraph.NormalizePackedLandblockId(explicitOriginLandblockId.Value, cont);
            }
            else if (isShip && originPort != null && originPort.LandblockId != 0)
            {
                originLb = LogisticsNavGraph.NormalizePackedLandblockId(originPort.LandblockId, originPort.ContinentId);
            }
            else if (originTown != null && originTown.AnchorLandblockId != 0)
            {
                originLb = LogisticsNavGraph.NormalizePackedLandblockId(originTown.AnchorLandblockId, originTown.ContinentId);
            }
            else
            {
                originLb = 0u;
            }
            var startPose = LogisticsNavGraph.SamplePoseAtDistance(route, 0.0);
            if (originLb == 0)
                originLb = startPose.LandblockId;

            bool needsSeaFuel = isShip || (vehicleClass == 0 && route.UsesSea);
            double fuel = initialFuelLiters ?? (needsSeaFuel ? DefaultFeederShipFuelLiters : DefaultTractorFuelLiters);
            if (!double.IsFinite(fuel) || fuel < 0.0) fuel = 0.0;

            bool initialIsSea = isShip || (vehicleClass == 0 && LogisticsNavGraph.IsSeaSegmentAtDistance(route, 0.0));
            byte resolvedVehicleClass = vehicleClass != 0
                ? vehicleClass
                : (route.UsesSea ? (byte)0 : (byte)ACE.Server.Vehicles.VehicleClass.HeavyTractor);
            string resolvedMonarchName = !string.IsNullOrWhiteSpace(ownerMonarchName)
                ? ownerMonarchName
                : ResolveMonarchName(ownerMonarchId);

            LogisticsConvoyState convoy;
            Vehicle staleVehicleToDespawn = null;
            lock (_tickLock)
            {
                ulong convoyId;
                if (explicitConvoyId.HasValue && explicitConvoyId.Value != 0)
                {
                    if (explicitConvoyId.Value > MaxSafeJsUInt53)
                    {
                        error = $"ConvoyId {explicitConvoyId.Value} exceeds safe 53-bit integer bound ({MaxSafeJsUInt53}).";
                        return null;
                    }
                    convoyId = explicitConvoyId.Value;
                    if (_convoys.TryGetValue(convoyId, out var existing))
                    {
                        if (rejectDuplicateExplicitConvoyId)
                        {
                            error = $"Convoy ID {convoyId} already exists.";
                            return null;
                        }
                        uint existingOwner;
                        lock (existing.SyncRoot)
                        {
                            existingOwner = existing.OwnerMonarchId;
                        }
                        if (existingOwner != ownerMonarchId)
                        {
                            error = $"Convoy ID {convoyId} belongs to another Allegiance.";
                            return null;
                        }
                        lock (existing.SyncRoot)
                        {
                            staleVehicleToDespawn = existing.ActiveVehicle;
                            existing.ActiveVehicle = null;
                            existing.VehicleGuid = 0;
                            existing.LodState = LogisticsLodState.Macro;
                        }
                    }
                    if (convoyId >= _nextConvoyId && convoyId < MaxSafeJsUInt53)
                        _nextConvoyId = convoyId + 1;
                }
                else
                {
                    convoyId = AllocateSafeConvoyIdLocked();
                }

                convoy = new LogisticsConvoyState
                {
                    ConvoyId = convoyId,
                    OwnerMonarchId = ownerMonarchId,
                    OwnerMonarchName = resolvedMonarchName,
                    VehicleGuid = 0,
                    VehicleKind = initialIsSea ? "ContainerShipFeeder" : "Semi379",
                    VehicleClass = resolvedVehicleClass,
                    LodState = LogisticsLodState.Macro,
                    Status = fuel <= 0.0 ? LogisticsConvoyStatus.OutOfFuel : LogisticsConvoyStatus.EnRoute,
                    OriginTownId = originTownId,
                    DestTownId = destTownId,
                    OriginPortId = route.OriginPortId,
                    DestPortId = route.DestPortId,
                    OriginLandblockId = originLb,
                    ContainerKind = containerKind != 0 ? containerKind : (attachedContainer?.Wcid ?? 0u),
                    CommodityId = commodityId ?? "",
                    CommodityQty = Math.Max(0, commodityQty),
                    SplineSM = 0.0,
                    FuelLiters = fuel,
                    WorldX = startPose.X,
                    WorldY = startPose.Y,
                    WorldZ = initialIsSea ? 0.0 : startPose.Z,
                    HeadingRad = startPose.HeadingRad,
                    Route = route,
                    AttachedContainer = attachedContainer,
                    UpdatedUtc = DateTime.UtcNow,
                };

                if (attachedContainer != null)
                {
                    attachedContainer.OriginLandblockId = originLb;
                    if (initialIsSea && IsoContainerDeployable.IsReeferWcid(attachedContainer.Wcid))
                        attachedContainer.ExternalReeferPowerConnected = convoy.FuelLiters > 0.0;
                }

                _convoys[convoy.ConvoyId] = convoy;
            }

            if (staleVehicleToDespawn != null)
            {
                try { VehicleManager.Despawn(staleVehicleToDespawn, "convoy-replaced"); } catch { }
            }

            PersistConvoy(convoy);
            return convoy;
        }

        public static LogisticsConvoyState DispatchSeaConvoy(
            uint ownerMonarchId,
            uint originPortId,
            uint destPortId,
            out string error,
            uint containerKind = 0,
            string commodityId = "",
            int commodityQty = 0,
            double? initialFuelLiters = null,
            IsoContainerDeployable attachedContainer = null,
            uint destTownIdForDelivery = 0,
            ulong? explicitConvoyId = null,
            string ownerMonarchName = "")
        {
            error = null;
            if (originPortId == 0 || destPortId == 0 || originPortId == destPortId)
            {
                error = originPortId == destPortId
                    ? "Origin and destination ports must be different."
                    : "Origin and destination ports are required.";
                return null;
            }

            LogisticsNavGraph nav;
            try
            {
                nav = LogisticsNavGraph.LoadDefault();
            }
            catch (Exception ex)
            {
                error = $"Navigation graph unavailable: {ex.Message}";
                return null;
            }

            if (!nav.TryFindSeaRoute(originPortId, destPortId, out var seaRoute) || seaRoute.TotalLengthM <= 0.0)
            {
                error = $"No valid Outer Ocean sea route from port {originPortId} to port {destPortId} (Item 2 Inner Sea excluded).";
                return null;
            }

            var originPort = nav.GetPort(originPortId);
            var destPort = nav.GetPort(destPortId);
            var startPose = LogisticsNavGraph.SamplePoseAtDistance(seaRoute, 0.0);
            uint originLb = originPort != null
                ? LogisticsNavGraph.NormalizePackedLandblockId(originPort.LandblockId, originPort.ContinentId)
                : 0u;
            if (originLb == 0)
                originLb = startPose.LandblockId;

            double fuel = initialFuelLiters ?? DefaultFeederShipFuelLiters;
            if (!double.IsFinite(fuel) || fuel < 0.0) fuel = 0.0;

            uint resolvedDestTown = destTownIdForDelivery;
            if (resolvedDestTown == 0 && destPort != null)
            {
                var nearestTown = TownRegistry.AllTowns
                    .OrderBy(t => Math.Pow(t.WorldX - destPort.X, 2) + Math.Pow(t.WorldY - destPort.Y, 2))
                    .FirstOrDefault();
                resolvedDestTown = nearestTown?.TownId ?? 0u;
            }

            string resolvedMonarchName = !string.IsNullOrWhiteSpace(ownerMonarchName)
                ? ownerMonarchName
                : ResolveMonarchName(ownerMonarchId);

            LogisticsConvoyState convoy;
            Vehicle staleVehicleToDespawn = null;
            lock (_tickLock)
            {
                ulong convoyId;
                if (explicitConvoyId.HasValue && explicitConvoyId.Value != 0)
                {
                    if (explicitConvoyId.Value > MaxSafeJsUInt53)
                    {
                        error = $"ConvoyId {explicitConvoyId.Value} exceeds safe 53-bit integer bound ({MaxSafeJsUInt53}).";
                        return null;
                    }
                    convoyId = explicitConvoyId.Value;
                    if (_convoys.TryGetValue(convoyId, out var existing))
                    {
                        uint existingOwner;
                        lock (existing.SyncRoot)
                        {
                            existingOwner = existing.OwnerMonarchId;
                        }
                        if (existingOwner != ownerMonarchId)
                        {
                            error = $"Convoy ID {convoyId} belongs to another Allegiance.";
                            return null;
                        }
                        lock (existing.SyncRoot)
                        {
                            staleVehicleToDespawn = existing.ActiveVehicle;
                            existing.ActiveVehicle = null;
                            existing.VehicleGuid = 0;
                            existing.LodState = LogisticsLodState.Macro;
                        }
                    }
                    if (convoyId >= _nextConvoyId && convoyId < MaxSafeJsUInt53)
                        _nextConvoyId = convoyId + 1;
                }
                else
                {
                    convoyId = AllocateSafeConvoyIdLocked();
                }

                convoy = new LogisticsConvoyState
                {
                    ConvoyId = convoyId,
                    OwnerMonarchId = ownerMonarchId,
                    OwnerMonarchName = resolvedMonarchName,
                    VehicleGuid = 0,
                    VehicleKind = "ContainerShipFeeder",
                    VehicleClass = (byte)ACE.Server.Vehicles.VehicleClass.ContainerShipFeeder,
                    LodState = LogisticsLodState.Macro,
                    Status = fuel <= 0.0 ? LogisticsConvoyStatus.OutOfFuel : LogisticsConvoyStatus.EnRoute,
                    OriginTownId = originPortId,
                    DestTownId = resolvedDestTown,
                    OriginPortId = seaRoute.OriginPortId != 0 ? seaRoute.OriginPortId : originPortId,
                    DestPortId = seaRoute.DestPortId != 0 ? seaRoute.DestPortId : destPortId,
                    OriginLandblockId = originLb,
                    ContainerKind = containerKind != 0 ? containerKind : (attachedContainer?.Wcid ?? 0u),
                    CommodityId = commodityId ?? "",
                    CommodityQty = Math.Max(0, commodityQty),
                    SplineSM = 0.0,
                    FuelLiters = fuel,
                    WorldX = startPose.X,
                    WorldY = startPose.Y,
                    WorldZ = 0.0,
                    HeadingRad = startPose.HeadingRad,
                    Route = seaRoute,
                    AttachedContainer = attachedContainer,
                    UpdatedUtc = DateTime.UtcNow,
                };

                if (attachedContainer != null)
                {
                    attachedContainer.OriginLandblockId = originLb;
                    attachedContainer.ExternalReeferPowerConnected = convoy.FuelLiters > 0.0;
                }

                _convoys[convoy.ConvoyId] = convoy;
            }

            if (staleVehicleToDespawn != null)
            {
                try { VehicleManager.Despawn(staleVehicleToDespawn, "convoy-replaced"); } catch { }
            }

            PersistConvoy(convoy);
            return convoy;
        }

        public static void Tick()
        {
            if (!TownEconomyManager.Enabled && !VehicleManager.Enabled)
                return;

            long now = Stopwatch.GetTimestamp();
            if (_lastTickTimestamp == 0)
            {
                _lastTickTimestamp = now;
                return;
            }

            double dt = (now - _lastTickTimestamp) / (double)Stopwatch.Frequency;
            _lastTickTimestamp = now;
            if (!double.IsFinite(dt) || dt <= 0.0) return;
            if (dt > 5.0) dt = 5.0;

            Tick(dt);
        }

        public static void TickForTesting(double elapsedSeconds) => Tick(elapsedSeconds);

        public static void Tick(double elapsedSeconds)
        {
            if (!double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0.0)
                return;

            if (!_initialized)
                _initialized = true;

            if (_convoys.IsEmpty)
                return;

            lock (_tickLock)
            {
                _macroAccumulator += elapsedSeconds;
                while (_macroAccumulator >= MacroLodStepSeconds)
                {
                    _macroAccumulator -= MacroLodStepSeconds;
                    foreach (var convoy in _convoys.Values)
                    {
                        StepConvoyMacro(convoy, MacroLodStepSeconds, broadcastStates: true);
                    }
                }

                // Evaluate Micro-LOD materialization / dematerialization & keep active landblocks alive
                foreach (var convoy in _convoys.Values)
                {
                    UpdateConvoyMicroLod(convoy);
                }
            }
        }

        /// <summary>
        /// Deterministic 1 Hz Macro-LOD test entry point required by PhaseDELogisticsGatewayE2ETests (F15).
        /// Auto-seeds convoyId if not yet registered, steps Macro-LOD by elapsedSec, and returns updated SplineSM.
        /// </summary>
        public static double StepMacroConvoyForTesting(uint convoyId, double elapsedSec)
        {
            if (!double.IsFinite(elapsedSec) || elapsedSec <= 0.0)
            {
                if (_convoys.TryGetValue(convoyId, out var existing))
                {
                    lock (existing.SyncRoot)
                        return existing.SplineSM;
                }
                return 0.0;
            }

            lock (_tickLock)
            {
                if (!_convoys.TryGetValue(convoyId, out var convoy))
                {
                    convoy = DispatchConvoy(
                        ownerMonarchId: 1u,
                        originTownId: 1u,
                        destTownId: 5u,
                        vehicleClass: (byte)ACE.Server.Vehicles.VehicleClass.HeavyTractor,
                        error: out _,
                        commodityId: "supply_crate",
                        commodityQty: 10,
                        initialFuelLiters: DefaultTractorFuelLiters,
                        explicitConvoyId: convoyId);

                    if (convoy == null)
                        return 0.0;
                }

                StepConvoyMacro(convoy, elapsedSec, broadcastStates: false);
                lock (convoy.SyncRoot)
                    return convoy.SplineSM;
            }
        }

        internal static bool ResolveConvoyRoute(
            LogisticsNavGraph nav,
            uint originTownId,
            uint destTownId,
            uint originLandblockId,
            uint originPortId,
            uint destPortId,
            byte vehicleClass,
            bool allowFourWdLow,
            out LogisticsRoute route)
        {
            route = null;
            if (nav == null)
                return false;

            if (originPortId > 0 && destPortId > 0 && originPortId != destPortId &&
                (vehicleClass == (byte)ACE.Server.Vehicles.VehicleClass.ContainerShipFeeder ||
                 vehicleClass == 0 && (originTownId == 0 || destTownId == 0)))
            {
                if (nav.TryFindSeaRoute(originPortId, destPortId, out var seaRoute))
                {
                    route = new LogisticsRoute
                    {
                        OriginNodeId = seaRoute.OriginNodeId,
                        DestNodeId = seaRoute.DestNodeId,
                        OriginTownId = originTownId,
                        DestTownId = destTownId,
                        OriginPortId = seaRoute.OriginPortId,
                        DestPortId = seaRoute.DestPortId,
                        UsesSea = true,
                        Uses4wdLow = false,
                        TotalLengthM = seaRoute.TotalLengthM,
                        Waypoints = seaRoute.Waypoints,
                    };
                    return true;
                }
            }

            if (originTownId != 0 && destTownId != 0 && originTownId != destTownId &&
                nav.TryFindRoute(originTownId, destTownId, vehicleClass, allowFourWdLow, out route))
            {
                return true;
            }

            if (vehicleClass == (byte)ACE.Server.Vehicles.VehicleClass.ContainerShipFeeder)
            {
                var originPort = originPortId > 0 ? nav.GetPort(originPortId) : null;
                originPort ??= originLandblockId != 0 ? nav.GetPortByLandblock(originLandblockId) : null;
                originPort ??= originTownId != 0 ? nav.FindNearestPortToTown(originTownId) : null;
                originPort ??= nav.GetPort(originTownId);

                NavPort destPort = destPortId > 0 ? nav.GetPort(destPortId) : null;
                destPort ??= destTownId != 0 ? nav.FindNearestPortToTown(destTownId) : null;
                destPort ??= nav.GetPort(destTownId);

                if (originPort != null && destPort != null && originPort.PortId != destPort.PortId &&
                    nav.TryFindSeaRoute(originPort.PortId, destPort.PortId, out route))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsActiveSegmentSea(LogisticsConvoyState convoy)
        {
            if (convoy == null)
                return false;
            if (convoy.VehicleClass == (byte)ACE.Server.Vehicles.VehicleClass.ContainerShipFeeder)
                return true;
            if (convoy.VehicleClass == (byte)ACE.Server.Vehicles.VehicleClass.HeavyTractor ||
                convoy.VehicleClass == (byte)ACE.Server.Vehicles.VehicleClass.LightGround)
                return false;
            if (convoy.Route != null)
                return LogisticsNavGraph.IsSeaSegmentAtDistance(convoy.Route, convoy.SplineSM);
            return convoy.WorldY >= LandblockManager.OceanCorridorYMin &&
                   convoy.WorldY < LandblockManager.OceanCorridorYMax;
        }

        private static byte GetExpectedActiveVehicleClass(LogisticsConvoyState convoy)
            => IsActiveSegmentSea(convoy)
                ? (byte)ACE.Server.Vehicles.VehicleClass.ContainerShipFeeder
                : (byte)ACE.Server.Vehicles.VehicleClass.HeavyTractor;

        private static void StepConvoyMacro(LogisticsConvoyState convoy, double dt, bool broadcastStates)
        {
            if (convoy == null || dt <= 0.0) return;

            bool arrivedNow = false;
            bool becameOutOfFuel = false;
            bool newlyDetectedByRadar = false;
            uint detectMonarch = 0;
            uint detectSensor = 0;
            Vehicle staleModeVehicle = null;

            lock (convoy.SyncRoot)
            {
                if (convoy.Status == LogisticsConvoyStatus.Arrived ||
                    convoy.Status == LogisticsConvoyStatus.Aborted ||
                    convoy.Status == LogisticsConvoyStatus.Interdicted)
                {
                    return;
                }

                bool isExplicitShip = convoy.VehicleClass == (byte)ACE.Server.Vehicles.VehicleClass.ContainerShipFeeder;

                // Ensure route exists
                if (convoy.Route == null &&
                    ((convoy.OriginPortId != 0 && convoy.DestPortId != 0) ||
                     (convoy.OriginTownId != 0 && convoy.DestTownId != 0)))
                {
                    try
                    {
                        ResolveConvoyRoute(
                            LogisticsNavGraph.LoadDefault(),
                            convoy.OriginTownId,
                            convoy.DestTownId,
                            convoy.OriginLandblockId,
                            convoy.OriginPortId,
                            convoy.DestPortId,
                            convoy.VehicleClass,
                            true,
                            out var r);
                        convoy.Route = r;
                    }
                    catch { }
                }

                bool isSeaSegment = IsActiveSegmentSea(convoy);

                // Stall cleanly when fuel_liters <= 0 (never teleport!)
                if (convoy.FuelLiters <= 0.0)
                {
                    convoy.FuelLiters = 0.0;
                    if (convoy.Status != LogisticsConvoyStatus.OutOfFuel)
                    {
                        convoy.Status = LogisticsConvoyStatus.OutOfFuel;
                        becameOutOfFuel = true;
                    }
                    SyncAttachedContainerPowerAndDecayLocked(convoy, dt, isSeaSegment);
                    if (convoy.ActiveVehicle != null)
                    {
                        convoy.ActiveVehicle.FuelLiters = 0.0f;
                        convoy.ActiveVehicle.AutonomousMarineInput = default(MarineInput);
                        convoy.ActiveVehicle.AutonomousGroundInput = new GroundInput { Handbrake = true };
                        convoy.ActiveVehicle.SyncBay06ReeferPower();
                    }
                    convoy.UpdatedUtc = DateTime.UtcNow;
                }
                else if (convoy.Route != null)
                {
                    double remDt = dt;
                    int maxSubSteps = Math.Max(8, (convoy.Route.Waypoints?.Count ?? 0) + 4);
                    int subSteps = 0;
                    while (remDt > 1e-9 && convoy.FuelLiters > 0.0 && convoy.SplineSM < convoy.Route.TotalLengthM - 0.01 && subSteps++ < maxSubSteps)
                    {
                        bool segIsSea;
                        bool hasUpcomingBoundary = false;
                        double distToBoundary;
                        if (convoy.VehicleClass == 0 && convoy.Route.UsesSea)
                        {
                            distToBoundary = convoy.Route.GetDistanceToNextModeBoundary(convoy.SplineSM, out segIsSea, out hasUpcomingBoundary);
                        }
                        else
                        {
                            segIsSea = isExplicitShip;
                            distToBoundary = Math.Max(0.0, convoy.Route.TotalLengthM - convoy.SplineSM);
                        }

                        if (distToBoundary <= 1e-9)
                        {
                            if (hasUpcomingBoundary && convoy.SplineSM < convoy.Route.TotalLengthM - 0.01)
                            {
                                double nextS = Math.Min(convoy.Route.TotalLengthM, convoy.SplineSM + Math.Max(distToBoundary, 2e-9));
                                if (nextS > convoy.SplineSM)
                                {
                                    double prevSpeed = segIsSea ? FeederShipCruiseSpeedMps : TractorCruiseSpeedMps;
                                    double actualSnap = nextS - convoy.SplineSM;
                                    convoy.SplineSM = nextS;
                                    remDt = Math.Max(0.0, remDt - (actualSnap / prevSpeed));
                                    continue;
                                }
                            }
                            distToBoundary = Math.Max(0.0, convoy.Route.TotalLengthM - convoy.SplineSM);
                        }

                        double speedMps = segIsSea ? FeederShipCruiseSpeedMps : TractorCruiseSpeedMps;
                        double burnPerM = segIsSea ? FeederShipFuelBurnLitersPerM : TractorFuelBurnLitersPerM;

                        double desiredStepM = Math.Min(distToBoundary, speedMps * remDt);
                        double maxAffordableM = burnPerM > 0.0 ? convoy.FuelLiters / burnPerM : desiredStepM;
                        double actualStepM = Math.Min(desiredStepM, maxAffordableM);

                        if (actualStepM <= 1e-9)
                        {
                            if (maxAffordableM <= 1e-9)
                                convoy.FuelLiters = 0.0;
                            break;
                        }

                        convoy.SplineSM = Math.Max(0.0, convoy.SplineSM + actualStepM);
                        convoy.FuelLiters = Math.Max(0.0, convoy.FuelLiters - actualStepM * burnPerM);
                        remDt = Math.Max(0.0, remDt - (actualStepM / speedMps));
                    }

                    var pose = LogisticsNavGraph.SamplePoseAtDistance(convoy.Route, convoy.SplineSM);
                    isSeaSegment = IsActiveSegmentSea(convoy);
                    convoy.WorldX = pose.X;
                    convoy.WorldY = pose.Y;
                    convoy.WorldZ = isSeaSegment ? 0.0 : pose.Z;
                    convoy.HeadingRad = pose.HeadingRad;
                    if (convoy.VehicleClass == 0)
                        convoy.VehicleKind = isSeaSegment ? "ContainerShipFeeder" : "Semi379";

                    if (convoy.FuelLiters <= 1e-6 && convoy.SplineSM < convoy.Route.TotalLengthM - 0.01)
                    {
                        convoy.FuelLiters = 0.0;
                        convoy.Status = LogisticsConvoyStatus.OutOfFuel;
                        becameOutOfFuel = true;
                    }
                    else if (convoy.SplineSM >= convoy.Route.TotalLengthM - 0.01)
                    {
                        convoy.SplineSM = convoy.Route.TotalLengthM;
                        convoy.Status = LogisticsConvoyStatus.Arrived;
                        arrivedNow = !convoy.DeliverySettled;
                        convoy.DeliverySettled = true;
                    }

                    SyncAttachedContainerPowerAndDecayLocked(convoy, dt, isSeaSegment);

                    if (convoy.ActiveVehicle != null)
                    {
                        byte expectedClass = GetExpectedActiveVehicleClass(convoy);
                        if (convoy.ActiveVehicle.Profile.VehicleClass != expectedClass)
                        {
                            staleModeVehicle = convoy.ActiveVehicle;
                            convoy.ActiveVehicle = null;
                            convoy.VehicleGuid = 0;
                            convoy.LodState = LogisticsLodState.Macro;
                        }
                        else
                        {
                            convoy.ActiveVehicle.FuelLiters = (float)convoy.FuelLiters;
                            SyncActiveVehiclePoseLocked(convoy);
                            convoy.ActiveVehicle.SyncBay06ReeferPower();
                        }
                    }

                    convoy.UpdatedUtc = DateTime.UtcNow;
                }

                // 1 Hz Radar & Patrol intersection sweep
                if (convoy.Status == LogisticsConvoyStatus.EnRoute)
                {
                    if (CheckRadarIntersectionLocked(convoy, out var detMonarch, out var detSensor))
                    {
                        if (!convoy.RadarDetected || convoy.DetectingSensorGuid != detSensor)
                        {
                            convoy.RadarDetected = true;
                            convoy.DetectingMonarchId = detMonarch;
                            convoy.DetectingSensorGuid = detSensor;
                            newlyDetectedByRadar = true;
                            detectMonarch = detMonarch;
                            detectSensor = detSensor;
                        }
                    }
                    else
                    {
                        convoy.RadarDetected = false;
                        convoy.DetectingMonarchId = 0;
                        convoy.DetectingSensorGuid = 0;
                    }
                }
            }

            if (staleModeVehicle != null)
            {
                try { VehicleManager.Despawn(staleModeVehicle, "convoy-mode-switch"); } catch { }
            }

            if (newlyDetectedByRadar)
                ConvoyRadarDetected?.Invoke(convoy.ConvoyId, detectMonarch, detectSensor);

            if (arrivedNow)
                SettleConvoyDelivery(convoy);

            if (arrivedNow || becameOutOfFuel)
                PersistConvoy(convoy);

            if (broadcastStates)
                BroadcastConvoyState(convoy);
        }

        private static void SyncShipBay06ReeferPower(LogisticsConvoyState convoy, bool isShipOrSeaSegment)
        {
            var container = convoy?.AttachedContainer;
            if (container == null || container.IsDestroyed)
                return;

            if (IsoContainerDeployable.IsReeferWcid(container.Wcid))
            {
                container.ExternalReeferPowerConnected =
                    isShipOrSeaSegment &&
                    convoy.FuelLiters > 0.0 &&
                    convoy.Status != LogisticsConvoyStatus.OutOfFuel &&
                    convoy.Status != LogisticsConvoyStatus.Aborted;
            }
        }

        private static void SyncAttachedContainerPowerAndDecayLocked(LogisticsConvoyState convoy, double dt, bool isShip)
        {
            var container = convoy.AttachedContainer;
            if (container == null || container.IsDestroyed)
                return;

            SyncShipBay06ReeferPower(convoy, isShip);

            if (convoy.ActiveVehicle != null)
            {
                var pos = Vehicle.ToPosition(convoy.WorldX, convoy.WorldY, convoy.WorldZ + 2.0, Vehicle.YawOnly(convoy.HeadingRad));
                container.Location = pos;
            }

            container.Tick(dt);
        }

        private static void SyncActiveVehiclePoseLocked(LogisticsConvoyState convoy)
        {
            var v = convoy.ActiveVehicle;
            if (v == null || v.IsDestroyed) return;

            if (v.Profile.Locomotion == VehicleLocomotion.Marine)
            {
                v.MarineState.X = convoy.WorldX;
                v.MarineState.Y = convoy.WorldY;
                v.MarineState.Z = 0.0;
                v.MarineState.Heading = convoy.HeadingRad;
                v.MarineState.Speed = convoy.Status == LogisticsConvoyStatus.EnRoute ? FeederShipCruiseSpeedMps : 0.0;
                v.MarineState.SurgeU = v.MarineState.Speed;
                v.MarineState.Mode = convoy.Status == LogisticsConvoyStatus.EnRoute ? VehicleMode.Driving : VehicleMode.Parked;
                v.State = v.MarineState.ToFlightState();
                v.AutonomousMarineInput = convoy.Status == LogisticsConvoyStatus.EnRoute
                    ? new MarineInput { Throttle = 1.0 }
                    : default(MarineInput);
            }
            else
            {
                v.GroundState.X = convoy.WorldX;
                v.GroundState.Y = convoy.WorldY;
                v.GroundState.Z = convoy.WorldZ;
                v.GroundState.Heading = convoy.HeadingRad;
                v.GroundState.Speed = convoy.Status == LogisticsConvoyStatus.EnRoute ? TractorCruiseSpeedMps : 0.0;
                v.GroundState.Mode = convoy.Status == LogisticsConvoyStatus.EnRoute ? VehicleMode.Driving : VehicleMode.Parked;
                v.State = v.GroundState.ToFlightState();
                v.AutonomousGroundInput = convoy.Status == LogisticsConvoyStatus.EnRoute
                    ? new GroundInput { Throttle = 1.0 }
                    : new GroundInput { Handbrake = true };
            }

            v.Location = v.VehiclePosition();
        }

        private static bool CheckRadarIntersectionLocked(LogisticsConvoyState convoy, out uint detectingMonarchId, out uint sensorGuid)
        {
            detectingMonarchId = 0;
            sensorGuid = 0;

            // 1. Check ground tactical radars (600 m range)
            foreach (var dep in DeployableManager.GetAll())
            {
                if (dep is not GroundRadarDeployable radar || radar.IsDestroyed || radar.IsPacked || !radar.IsActive)
                    continue;
                if (!radar.IsPowered)
                    continue;

                var rPos = radar.GlobalPosition;
                double dx = convoy.WorldX - rPos.X;
                double dy = convoy.WorldY - rPos.Y;
                if (dx * dx + dy * dy > GroundRadarDeployable.MaxRangeM * GroundRadarDeployable.MaxRangeM)
                    continue;

                string convoyMonarchName = !string.IsNullOrWhiteSpace(convoy.OwnerMonarchName)
                    ? convoy.OwnerMonarchName
                    : null;

                var standing = RadarIff.ResolveStanding(
                    0u,
                    convoy.OwnerMonarchId != 0 ? convoy.OwnerMonarchId : (uint?)null,
                    convoyMonarchName,
                    0u,
                    radar.DeployerPlayerGuid,
                    radar.EffectiveMonarchId,
                    0u,
                    radar.EffectivePolicy);

                if (standing == IffStanding.Hostile)
                {
                    detectingMonarchId = radar.EffectiveMonarchId;
                    sensorGuid = radar.Guid.Full;
                    return true;
                }
            }

            // 2. Check strategic AirDefense radar stations (32 km range; detects overland & sea convoys within range/LOS)
            foreach (var station in AirDefenseManager.Stations)
            {
                if (station == null || station.IsDestroyed)
                    continue;

                var sPos = station.Position;
                double dx = convoy.WorldX - sPos.X;
                double dy = convoy.WorldY - sPos.Y;
                double maxR = RadarStation.MaxRangeM > 0f ? RadarStation.MaxRangeM : AirDefenseManager.MaxDetectionRangeM;
                if (dx * dx + dy * dy > maxR * maxR)
                    continue;

                string convoyMonarchName = !string.IsNullOrWhiteSpace(convoy.OwnerMonarchName)
                    ? convoy.OwnerMonarchName
                    : null;

                var standing = RadarIff.ResolveStanding(
                    0u,
                    convoy.OwnerMonarchId != 0 ? convoy.OwnerMonarchId : (uint?)null,
                    convoyMonarchName,
                    0u,
                    station.DeployerPlayerGuid,
                    station.EffectiveMonarchId,
                    0u,
                    station.EffectivePolicy);

                if (standing == IffStanding.Hostile)
                {
                    detectingMonarchId = station.EffectiveMonarchId;
                    sensorGuid = station.Guid.Full;
                    return true;
                }
            }

            return false;
        }

        private static void SettleConvoyDelivery(LogisticsConvoyState convoy)
        {
            if (convoy.DestTownId == 0)
                return;

            if (!string.IsNullOrWhiteSpace(convoy.CommodityId) && convoy.CommodityQty > 0)
            {
                float freshnessPct = 100.0f;
                bool poweredReefer = false;
                if (convoy.AttachedContainer != null)
                {
                    poweredReefer = convoy.AttachedContainer.IsPoweredReefer;
                    if (convoy.AttachedContainer.PerishableCargoItems.Count > 0)
                    {
                        double sum = 0.0;
                        foreach (var item in convoy.AttachedContainer.PerishableCargoItems)
                            sum += PerishableDecay.GetFreshnessPercent(item);
                        freshnessPct = (float)(sum / convoy.AttachedContainer.PerishableCargoItems.Count);
                    }
                }

                TownEconomyManager.RecordWarehouseDelivery(
                    convoy.DestTownId,
                    convoy.CommodityId,
                    convoy.CommodityQty,
                    10000,
                    freshnessPct,
                    poweredReefer);
            }

            SiegeManager.NotifyTownLogisticsDelivery(convoy.DestTownId);

            if (SiegeManager.HasValidSupplyProvenance(convoy.OriginLandblockId, convoy.DestTownId))
            {
                var destState = TownEconomyManager.GetTownState(convoy.DestTownId);
                if (destState != null)
                {
                    uint attackerMonarch;
                    string controlState;
                    lock (destState.SyncRoot)
                    {
                        attackerMonarch = destState.Control.AttackerMonarchId;
                        controlState = destState.Control.State;
                    }
                    if (controlState is "CONTESTED_HOLD" or "STARVING" &&
                        attackerMonarch != 0 &&
                        attackerMonarch == convoy.OwnerMonarchId &&
                        convoy.CommodityQty > 0)
                    {
                        SiegeManager.DeliverSiegeSupply(
                            convoy.DestTownId,
                            convoy.OriginLandblockId,
                            Math.Max(10.0, convoy.CommodityQty * 10.0),
                            actor: null,
                            out _);
                    }
                }
            }

            ConvoyDelivered?.Invoke(convoy.ConvoyId, convoy.DestTownId, convoy.CommodityId, convoy.CommodityQty);
        }

        private static void UpdateConvoyMicroLod(LogisticsConvoyState convoy)
        {
            if (convoy == null) return;

            bool canBeMicro;
            double minDistM;
            LogisticsLodState lodState;
            bool needsMaterialize;
            bool modeMismatch = false;
            double wx, wy;
            lock (convoy.SyncRoot)
            {
                canBeMicro = convoy.Status == LogisticsConvoyStatus.EnRoute ||
                             convoy.Status == LogisticsConvoyStatus.OutOfFuel;
                lodState = convoy.LodState;
                byte expectedClass = GetExpectedActiveVehicleClass(convoy);
                if (convoy.ActiveVehicle != null && !convoy.ActiveVehicle.IsDestroyed &&
                    convoy.ActiveVehicle.Profile.VehicleClass != expectedClass)
                {
                    modeMismatch = true;
                }
                needsMaterialize = lodState == LogisticsLodState.Macro ||
                                   convoy.ActiveVehicle == null ||
                                   convoy.ActiveVehicle.IsDestroyed ||
                                   modeMismatch;
                wx = convoy.WorldX;
                wy = convoy.WorldY;
                minDistM = ComputeNearestObserverDistanceM(wx, wy);
            }

            bool shouldBeMicro = canBeMicro && ShouldMaterializeMicroLod(minDistM);

            if (shouldBeMicro)
            {
                if (modeMismatch)
                {
                    DetachMismatchedVehicleForSwap(convoy);
                }
                if (needsMaterialize)
                {
                    MaterializeMicroLod(convoy);
                }
                else
                {
                    KeepConvoyLandblockActive(wx, wy);
                }
            }
            else if (lodState == LogisticsLodState.Micro)
            {
                DematerializeMicroLod(convoy);
            }
        }

        private static void DetachMismatchedVehicleForSwap(LogisticsConvoyState convoy)
        {
            Vehicle toDespawn;
            lock (convoy.SyncRoot)
            {
                byte expectedClass = GetExpectedActiveVehicleClass(convoy);
                if (convoy.ActiveVehicle == null || convoy.ActiveVehicle.IsDestroyed ||
                    convoy.ActiveVehicle.Profile.VehicleClass == expectedClass)
                {
                    return;
                }
                toDespawn = convoy.ActiveVehicle;
                convoy.ActiveVehicle = null;
                convoy.VehicleGuid = 0;
                convoy.LodState = LogisticsLodState.Macro;
            }
            if (toDespawn != null)
            {
                try { VehicleManager.Despawn(toDespawn, "convoy-mode-switch"); } catch { }
            }
        }

        private static void MaterializeMicroLod(LogisticsConvoyState convoy)
        {
            if (!VehicleManager.Enabled)
                return;

            byte expectedVehicleClass;
            double worldX, worldY, worldZ, headingRad;
            uint ownerMonarchId;
            string ownerMonarchName;
            lock (convoy.SyncRoot)
            {
                if (convoy.Status != LogisticsConvoyStatus.EnRoute && convoy.Status != LogisticsConvoyStatus.OutOfFuel)
                    return;
                if (convoy.LodState == LogisticsLodState.Micro && convoy.ActiveVehicle != null && !convoy.ActiveVehicle.IsDestroyed)
                    return;

                expectedVehicleClass = GetExpectedActiveVehicleClass(convoy);
                worldX = convoy.WorldX;
                worldY = convoy.WorldY;
                worldZ = expectedVehicleClass == (byte)ACE.Server.Vehicles.VehicleClass.ContainerShipFeeder ? 0.0 : convoy.WorldZ;
                headingRad = convoy.HeadingRad;
                ownerMonarchId = convoy.OwnerMonarchId;
                ownerMonarchName = convoy.OwnerMonarchName ?? "";
            }

            if (worldY >= LandblockManager.OceanCorridorYMin && worldY < LandblockManager.OceanCorridorYMax)
                expectedVehicleClass = (byte)ACE.Server.Vehicles.VehicleClass.ContainerShipFeeder;

            var profile = expectedVehicleClass == (byte)ACE.Server.Vehicles.VehicleClass.ContainerShipFeeder
                ? VehicleProfile.ContainerShipFeeder()
                : VehicleProfile.Semi379();

            var v = VehicleManager.SpawnAutonomous(
                profile,
                worldX,
                worldY,
                worldZ,
                headingRad,
                out var err,
                ownerMonarchId,
                ownerMonarchName);

            if (v == null)
            {
                log.Debug($"[LOGISTICS] Micro-LOD materialization skipped for convoy {convoy.ConvoyId}: {err}");
                return;
            }

            bool abortSpawn = false;
            double postX, postY;
            lock (convoy.SyncRoot)
            {
                byte currentExpected = GetExpectedActiveVehicleClass(convoy);
                if ((convoy.Status != LogisticsConvoyStatus.EnRoute && convoy.Status != LogisticsConvoyStatus.OutOfFuel) ||
                    (convoy.ActiveVehicle != null && !convoy.ActiveVehicle.IsDestroyed) ||
                    v.Profile.VehicleClass != currentExpected)
                {
                    abortSpawn = true;
                    postX = convoy.WorldX;
                    postY = convoy.WorldY;
                }
                else
                {
                    v.OwnerMonarchId = convoy.OwnerMonarchId;
                    v.OwnerMonarchName = convoy.OwnerMonarchName ?? "";
                    v.FuelLiters = (float)convoy.FuelLiters;
                    convoy.ActiveVehicle = v;
                    convoy.VehicleGuid = v.Guid.Full;
                    convoy.LodState = LogisticsLodState.Micro;
                    if (convoy.AttachedContainer != null &&
                        v.Profile.VehicleClass == (byte)ACE.Server.Vehicles.VehicleClass.ContainerShipFeeder &&
                        IsoContainerDeployable.IsReeferWcid(convoy.AttachedContainer.Wcid))
                    {
                        v.DockReeferInBay06(convoy.AttachedContainer);
                    }
                    SyncActiveVehiclePoseLocked(convoy);
                    postX = convoy.WorldX;
                    postY = convoy.WorldY;
                }
            }

            if (abortSpawn)
            {
                try { VehicleManager.Despawn(v, "micro-lod-aborted-race"); } catch { }
                return;
            }

            if ((postY >= LandblockManager.OceanCorridorYMin && postY < LandblockManager.OceanCorridorYMax) || v.PhysicsObj == null)
            {
                VehicleManager.SyncOceanCorridorObservers(v, MicroLodRadiusM);
            }
            else
            {
                KeepConvoyLandblockActive(postX, postY);
            }
            PersistConvoy(convoy);
        }

        private static void DematerializeMicroLod(LogisticsConvoyState convoy)
        {
            Vehicle toDespawn;
            lock (convoy.SyncRoot)
            {
                toDespawn = convoy.ActiveVehicle;
                if (toDespawn != null && !toDespawn.IsDestroyed)
                {
                    if (toDespawn.Profile.Locomotion == VehicleLocomotion.Marine)
                    {
                        convoy.WorldX = toDespawn.MarineState.X;
                        convoy.WorldY = toDespawn.MarineState.Y;
                        convoy.WorldZ = 0.0;
                        convoy.HeadingRad = toDespawn.MarineState.Heading;
                    }
                    else
                    {
                        convoy.WorldX = toDespawn.State.X;
                        convoy.WorldY = toDespawn.State.Y;
                        convoy.WorldZ = toDespawn.State.Z;
                        convoy.HeadingRad = toDespawn.State.Heading;
                    }
                }
                convoy.ActiveVehicle = null;
                convoy.VehicleGuid = 0;
                convoy.LodState = LogisticsLodState.Macro;
            }

            if (toDespawn != null)
            {
                try { VehicleManager.Despawn(toDespawn, "micro-lod-dematerialize"); } catch { }
            }

            PersistConvoy(convoy);
        }

        private static void KeepConvoyLandblockActive(double gx, double gy)
        {
            // Strictly skip Ocean Corridor [48960, 68928) so no invalid landblock load stalls the world thread
            if (gy >= LandblockManager.OceanCorridorYMin && gy < LandblockManager.OceanCorridorYMax)
                return;

            try
            {
                int continent = gy >= Vehicle.DericostYOffset ? 1 : 0;
                double localY = continent == 1 ? gy - Vehicle.DericostYOffset : gy;
                int lbX = Math.Clamp((int)Math.Floor(gx / 192.0), 0, 254);
                int lbY = Math.Clamp((int)Math.Floor(localY / 192.0), 0, 254);
                LandblockManager.GetLoadedLandblock(continent, lbX, lbY)?.SetActive(true);
            }
            catch
            {
                // Headless unit test without initialized LandblockManager
            }
        }

        private static double ComputeNearestObserverDistanceM(double worldX, double worldY)
        {
            double minDistSq = double.MaxValue;

            void ConsiderPoint(double ox, double oy)
            {
                double dx = worldX - ox;
                double dy = worldY - oy;
                double dSq = dx * dx + dy * dy;
                if (dSq < minDistSq)
                    minDistSq = dSq;
            }

            try
            {
                foreach (var p in PlayerManager.GetAllOnline())
                {
                    if (p == null || p.Location == null || p.Location.Indoors || p.IsLoggingOut)
                        continue;
                    var (px, py, _) = VehicleManager.GetObserverGlobalPosition(p);
                    ConsiderPoint(px, py);
                }
            }
            catch { }

            lock (_observerLock)
            {
                foreach (var p in _testObservers)
                {
                    if (p == null || p.Location == null || p.Location.Indoors)
                        continue;
                    var (px, py, _) = VehicleManager.GetObserverGlobalPosition(p);
                    ConsiderPoint(px, py);
                }
            }

            foreach (var dep in DeployableManager.GetAll())
            {
                if (dep == null || dep.IsDestroyed || dep.IsPacked || !dep.IsActive || dep.Location == null)
                    continue;
                if (dep is GroundRadarDeployable || dep is MissileTurretDeployable ||
                    dep is LaserTurretDeployable || dep is MortarTurretDeployable)
                {
                    var pos = dep.GlobalPosition;
                    ConsiderPoint(pos.X, pos.Y);
                }
            }

            foreach (var station in AirDefenseManager.Stations)
            {
                if (station == null || station.IsDestroyed || station.Location == null)
                    continue;
                var pos = station.Position;
                ConsiderPoint(pos.X, pos.Y);
            }

            return minDistSq < double.MaxValue ? Math.Sqrt(minDistSq) : double.PositiveInfinity;
        }

        public static bool TryInterdictConvoy(ulong convoyId, Player interdictor, bool captureCargo, out string error)
        {
            error = null;
            if (!_convoys.TryGetValue(convoyId, out var convoy))
            {
                error = $"Convoy {convoyId} not found.";
                return false;
            }
            if (interdictor == null || interdictor.Location == null)
            {
                error = "Interdictor player location required.";
                return false;
            }

            uint interdictorMonarch = TownCommands.ResolveEffectiveMonarchId(interdictor);
            var (px, py, _) = VehicleManager.GetObserverGlobalPosition(interdictor);

            uint capturedDestTown = 0;
            string seizedCommodity;
            int seizedQty;
            uint originLb;
            Vehicle toDespawn;

            lock (convoy.SyncRoot)
            {
                if (convoy.Status == LogisticsConvoyStatus.Arrived ||
                    convoy.Status == LogisticsConvoyStatus.Aborted ||
                    convoy.Status == LogisticsConvoyStatus.Interdicted)
                {
                    error = $"Convoy {convoyId} is already {convoy.Status}.";
                    return false;
                }

                double dx = convoy.WorldX - px;
                double dy = convoy.WorldY - py;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                if (dist > InterdictionRangeM)
                {
                    error = $"Move within {InterdictionRangeM:0} m of the convoy to interdict (currently {dist:0.0} m).";
                    return false;
                }

                if (interdictorMonarch != 0 && interdictorMonarch == convoy.OwnerMonarchId)
                {
                    error = "Cannot interdict your own Allegiance's convoy.";
                    return false;
                }

                convoy.Status = LogisticsConvoyStatus.Interdicted;
                convoy.InterdictedByMonarchId = interdictorMonarch;
                convoy.UpdatedUtc = DateTime.UtcNow;

                toDespawn = convoy.ActiveVehicle;
                if (toDespawn != null && !toDespawn.IsDestroyed)
                {
                    if (toDespawn.Profile.Locomotion == VehicleLocomotion.Marine)
                    {
                        convoy.WorldX = toDespawn.MarineState.X;
                        convoy.WorldY = toDespawn.MarineState.Y;
                        convoy.WorldZ = 0.0;
                        convoy.HeadingRad = toDespawn.MarineState.Heading;
                    }
                    else
                    {
                        convoy.WorldX = toDespawn.State.X;
                        convoy.WorldY = toDespawn.State.Y;
                        convoy.WorldZ = toDespawn.State.Z;
                        convoy.HeadingRad = toDespawn.State.Heading;
                    }
                }
                convoy.ActiveVehicle = null;
                convoy.VehicleGuid = 0;
                convoy.LodState = LogisticsLodState.Macro;

                seizedCommodity = convoy.CommodityId;
                seizedQty = convoy.CommodityQty;
                originLb = convoy.OriginLandblockId;

                if (captureCargo && !string.IsNullOrWhiteSpace(seizedCommodity) && seizedQty > 0)
                {
                    var resolved = VehicleManager.VehicleOf(interdictor) != null
                        ? TownRegistry.ResolveTownGlobal(px, py)
                        : (TownRegistry.ResolveTown(interdictor.Location) ?? TownRegistry.ResolveTownGlobal(px, py));
                    if (resolved != null)
                        capturedDestTown = resolved.TownId;
                    convoy.CommodityQty = 0;
                }
            }

            if (toDespawn != null)
            {
                try { VehicleManager.Despawn(toDespawn, "convoy-interdicted"); } catch { }
            }

            if (capturedDestTown != 0 && !string.IsNullOrWhiteSpace(seizedCommodity) && seizedQty > 0)
            {
                TownEconomyManager.RecordWarehouseDelivery(capturedDestTown, seizedCommodity, seizedQty);
            }

            PersistConvoy(convoy);
            ConvoyInterdicted?.Invoke(convoyId, interdictorMonarch, originLb);
            BroadcastConvoyState(convoy);
            return true;
        }

        public static LogisticsConvoyStateMsg HandleConvoyOrder(Player player, LogisticsConvoyOrder order, out string error)
        {
            error = null;
            if (player == null || order == null)
            {
                error = "Invalid convoy order.";
                return null;
            }

            uint monarchId = TownCommands.ResolveEffectiveMonarchId(player);
            bool isDev = player.Session != null && player.Session.AccessLevel >= ACE.Entity.Enum.AccessLevel.Developer;
            var action = (LogisticsConvoyAction)order.Action;

            switch (action)
            {
                case LogisticsConvoyAction.Dispatch:
                {
                    if (!LogisticsNavGraph.IsSupportedVehicleClass(order.VehicleClass))
                    {
                        error = $"Unsupported vehicle class {order.VehicleClass}.";
                        return null;
                    }

                    if (order.OriginTownId == 0 || order.DestTownId == 0)
                    {
                        error = "Origin and destination towns are required.";
                        return null;
                    }

                    bool isShip = order.VehicleClass == (byte)ACE.Server.Vehicles.VehicleClass.ContainerShipFeeder;
                    bool allow4wd = (order.Flags & 0x01) != 0;
                    bool destIsPortId = isShip && (order.Flags & 0x02) != 0;

                    if (!destIsPortId && order.OriginTownId == order.DestTownId)
                    {
                        error = "Origin and destination towns must be different.";
                        return null;
                    }

                    // Prevent cross-faction or duplicate ConvoyId hijack/overwrite via client 0x0915
                    if (order.ConvoyId > MaxSafeJsUInt53)
                    {
                        error = $"Convoy ID {order.ConvoyId} exceeds safe 53-bit integer bound ({MaxSafeJsUInt53}).";
                        return null;
                    }
                    if (order.ConvoyId != 0 && _convoys.ContainsKey(order.ConvoyId))
                    {
                        error = $"Convoy ID {order.ConvoyId} already exists.";
                        return null;
                    }

                    string commodity = MapCommodityId(order.CommodityId);
                    int commodityQty = order.CommodityId != 0 ? 10 : 0;

                    if (order.CommodityId != 0 && string.IsNullOrWhiteSpace(commodity))
                    {
                        error = $"Unknown commodity ID {order.CommodityId}.";
                        return null;
                    }

                    LogisticsNavGraph nav;
                    try
                    {
                        nav = LogisticsNavGraph.LoadDefault();
                    }
                    catch (Exception ex)
                    {
                        error = $"Navigation graph unavailable: {ex.Message}";
                        return null;
                    }

                    double? grantedFuelLiters = null;
                    string consumedFuelCommodity = null;
                    int consumedFuelUnits = 0;
                    bool consumedCommodity = false;
                    uint? matchedOriginPortId = null;
                    uint? explicitDestPortId = null;
                    uint dispatchDestTownId = order.DestTownId;

                    if (destIsPortId)
                    {
                        var explicitDestPort = nav.GetPort(order.DestTownId);
                        if (explicitDestPort == null)
                        {
                            error = $"Destination port {order.DestTownId} not found.";
                            return null;
                        }
                        explicitDestPortId = explicitDestPort.PortId;
                        dispatchDestTownId = nav.FindNearestTownToPort(explicitDestPort.PortId)?.TownId ?? order.OriginTownId;
                    }

                    if (!isDev)
                    {
                        var originState = TownEconomyManager.GetTownState(order.OriginTownId);
                        if (originState == null)
                        {
                            error = $"Origin town {order.OriginTownId} not found.";
                            return null;
                        }

                        uint originOwner;
                        lock (originState.SyncRoot)
                            originOwner = originState.Control.OwnerMonarchId;

                        if (originOwner == 0)
                        {
                            error = $"Origin town {originState.Control.Name} is unclaimed; claim the town before dispatching convoys.";
                            return null;
                        }

                        if (!TownCommands.CanExecuteTownLogistics(player, order.OriginTownId))
                        {
                            error = $"You are not sworn to the Allegiance controlling town {originState.Control.Name}.";
                            return null;
                        }

                        if (player.Location == null)
                        {
                            error = "Player location required.";
                            return null;
                        }

                        var mounted = VehicleManager.VehicleOf(player);
                        if (mounted == null && player.Location.Indoors)
                        {
                            error = $"Move outdoors within {(isShip ? 60 : 40)} m of {originState.Control.Name} depot to dispatch a convoy.";
                            return null;
                        }
                        var (px, py, _) = VehicleManager.GetObserverGlobalPosition(player);

                        var originTownNav = nav.GetTown(order.OriginTownId);
                        var originTownDef = TownRegistry.GetById(order.OriginTownId);
                        var originPortNav = isShip ? nav.FindNearestPortToTown(order.OriginTownId) : null;

                        double minOriginDist = double.MaxValue;
                        if (isShip)
                        {
                            if (originPortNav != null)
                            {
                                double dx = px - originPortNav.X;
                                double dy = py - originPortNav.Y;
                                double d = Math.Sqrt(dx * dx + dy * dy);
                                if (d < minOriginDist) minOriginDist = d;
                                if (d <= 60.0) matchedOriginPortId = originPortNav.PortId;
                            }

                            foreach (var port in nav.Ports)
                            {
                                var nearestTown = nav.FindNearestTownToPort(port.PortId);
                                if (nearestTown != null && nearestTown.TownId == order.OriginTownId)
                                {
                                    double dx = px - port.X;
                                    double dy = py - port.Y;
                                    double d = Math.Sqrt(dx * dx + dy * dy);
                                    if (d < minOriginDist) minOriginDist = d;
                                    if (d <= 60.0 && !matchedOriginPortId.HasValue)
                                        matchedOriginPortId = port.PortId;
                                }
                            }
                        }

                        double townX = originTownNav?.X ?? originTownDef?.WorldX ?? 0.0;
                        double townY = originTownNav?.Y ?? originTownDef?.WorldY ?? 0.0;
                        bool hasTownCoords = originTownNav != null || originTownDef != null;
                        bool isCoastalTown = isShip && originPortNav != null && hasTownCoords &&
                            Math.Sqrt(Math.Pow(townX - originPortNav.X, 2) + Math.Pow(townY - originPortNav.Y, 2)) <= 2000.0;

                        if (!isShip || isCoastalTown)
                        {
                            if (originTownNav != null)
                            {
                                double dx = px - originTownNav.X;
                                double dy = py - originTownNav.Y;
                                minOriginDist = Math.Min(minOriginDist, Math.Sqrt(dx * dx + dy * dy));
                            }
                            if (originTownDef != null)
                            {
                                double dx = px - originTownDef.WorldX;
                                double dy = py - originTownDef.WorldY;
                                minOriginDist = Math.Min(minOriginDist, Math.Sqrt(dx * dx + dy * dy));
                            }
                            var hydrated = SiegeManager.GetHydratedEntities(order.OriginTownId);
                            if (hydrated != null && hydrated.DepotGuid != 0 &&
                                DeployableManager.GetDeployable(hydrated.DepotGuid) is TownDepotDeployable depot &&
                                !depot.IsDestroyed && depot.Location != null)
                            {
                                var dp = depot.GlobalPosition;
                                double dx = px - dp.X;
                                double dy = py - dp.Y;
                                minOriginDist = Math.Min(minOriginDist, Math.Sqrt(dx * dx + dy * dy));
                            }
                        }

                        double maxOriginRange = isShip ? 60.0 : 40.0;
                        if (minOriginDist > maxOriginRange)
                        {
                            error = $"Move within {maxOriginRange:0} m of {originState.Control.Name} depot to dispatch a convoy (currently {minOriginDist:0.0} m).";
                            return null;
                        }

                        // Pre-validate route BEFORE consuming warehouse commodity or fuel
                        LogisticsRoute preRoute = null;
                        bool routeValid;
                        if (isShip && (matchedOriginPortId.HasValue || destIsPortId))
                        {
                            var resolvedOriginPort = matchedOriginPortId.HasValue
                                ? nav.GetPort(matchedOriginPortId.Value)
                                : nav.FindNearestPortToTown(order.OriginTownId);
                            var resolvedDestPort = destIsPortId
                                ? nav.GetPort(explicitDestPortId.Value)
                                : nav.FindNearestPortToTown(order.DestTownId);
                            routeValid = resolvedOriginPort != null && resolvedDestPort != null &&
                                         resolvedOriginPort.PortId != resolvedDestPort.PortId &&
                                         nav.TryFindSeaRoute(resolvedOriginPort.PortId, resolvedDestPort.PortId, out preRoute);
                        }
                        else
                        {
                            routeValid = nav.TryFindRoute(order.OriginTownId, order.DestTownId, order.VehicleClass, allow4wd, out preRoute);
                        }

                        if (!routeValid || preRoute == null || preRoute.TotalLengthM <= 0.0)
                        {
                            error = isShip
                                ? $"No valid Outer Ocean sea route between {order.OriginTownId} and {order.DestTownId} for ContainerShipFeeder."
                                : $"No valid overland logistics route between town {order.OriginTownId} and town {order.DestTownId} for vehicle class {order.VehicleClass}.";
                            return null;
                        }

                        // Closed-loop fuel deduction from origin town warehouse
                        bool needsSeaFuel = isShip || (order.VehicleClass == 0 && preRoute.UsesSea);
                        if (!needsSeaFuel)
                        {
                            int availDiesel = TownEconomyManager.GetWarehouseStockQty(order.OriginTownId, "ulsd_diesel");
                            int wantUnits = Math.Min(3, availDiesel);
                            if (wantUnits <= 0 || !TownEconomyManager.TryConsumeWarehouseStock(order.OriginTownId, "ulsd_diesel", wantUnits, out _))
                            {
                                error = $"Insufficient ulsd_diesel fuel in {originState.Control.Name} warehouse to dispatch convoy.";
                                return null;
                            }
                            consumedFuelCommodity = "ulsd_diesel";
                            consumedFuelUnits = wantUnits;
                            grantedFuelLiters = wantUnits * UlsdLitersPerUnit;
                        }
                        else
                        {
                            string[] marineFuels = { "hfo_bunker", "marine_hfo", "ulsd_diesel" };
                            foreach (var fc in marineFuels)
                            {
                                int avail = TownEconomyManager.GetWarehouseStockQty(order.OriginTownId, fc);
                                int wantUnits = Math.Min(5, avail);
                                if (wantUnits > 0 && TownEconomyManager.TryConsumeWarehouseStock(order.OriginTownId, fc, wantUnits, out _))
                                {
                                    consumedFuelCommodity = fc;
                                    consumedFuelUnits = wantUnits;
                                    double litersPerUnit = string.Equals(fc, "ulsd_diesel", StringComparison.OrdinalIgnoreCase)
                                        ? UlsdLitersPerUnit
                                        : MarineHfoLitersPerUnit;
                                    grantedFuelLiters = wantUnits * litersPerUnit;
                                    break;
                                }
                            }
                            if (consumedFuelUnits <= 0)
                            {
                                error = $"Insufficient marine fuel (hfo_bunker / ulsd_diesel) in {originState.Control.Name} warehouse to dispatch ship convoy.";
                                return null;
                            }
                        }

                        // Closed-loop commodity deduction from origin town warehouse
                        if (order.CommodityId != 0)
                        {
                            if (!TownEconomyManager.TryConsumeWarehouseStock(order.OriginTownId, commodity, commodityQty, out var stockErr))
                            {
                                if (consumedFuelUnits > 0 && !string.IsNullOrEmpty(consumedFuelCommodity))
                                    TownEconomyManager.RecordWarehouseDelivery(order.OriginTownId, consumedFuelCommodity, consumedFuelUnits);
                                error = stockErr;
                                return null;
                            }
                            consumedCommodity = true;
                        }
                    }

                    var convoy = DispatchConvoy(
                        ownerMonarchId: monarchId,
                        originTownId: order.OriginTownId,
                        destTownId: dispatchDestTownId,
                        vehicleClass: order.VehicleClass,
                        error: out error,
                        containerKind: order.ContainerKind,
                        commodityId: commodity,
                        commodityQty: commodityQty,
                        initialFuelLiters: grantedFuelLiters,
                        allowFourWdLow: allow4wd,
                        explicitConvoyId: order.ConvoyId != 0 ? order.ConvoyId : null,
                        ownerMonarchName: ResolveMonarchName(monarchId, player),
                        explicitOriginPortId: matchedOriginPortId,
                        rejectDuplicateExplicitConvoyId: order.ConvoyId != 0,
                        explicitDestPortId: explicitDestPortId);

                    if (convoy == null)
                    {
                        if (consumedCommodity)
                            TownEconomyManager.RecordWarehouseDelivery(order.OriginTownId, commodity, commodityQty);
                        if (consumedFuelUnits > 0 && !string.IsNullOrEmpty(consumedFuelCommodity))
                            TownEconomyManager.RecordWarehouseDelivery(order.OriginTownId, consumedFuelCommodity, consumedFuelUnits);
                        return null;
                    }

                    lock (convoy.SyncRoot)
                        return convoy.ToWireMsg();
                }

                case LogisticsConvoyAction.Abort:
                {
                    if (!_convoys.TryGetValue(order.ConvoyId, out var convoy))
                    {
                        error = $"Convoy {order.ConvoyId} not found.";
                        return null;
                    }
                    Vehicle toDespawn;
                    lock (convoy.SyncRoot)
                    {
                        if (!isDev && convoy.OwnerMonarchId != monarchId)
                        {
                            error = "Only the owning Allegiance may abort this convoy.";
                            return null;
                        }
                        convoy.Status = LogisticsConvoyStatus.Aborted;
                        convoy.UpdatedUtc = DateTime.UtcNow;
                        toDespawn = convoy.ActiveVehicle;
                        convoy.ActiveVehicle = null;
                        convoy.VehicleGuid = 0;
                        convoy.LodState = LogisticsLodState.Macro;
                    }
                    if (toDespawn != null)
                    {
                        try { VehicleManager.Despawn(toDespawn, "convoy-aborted"); } catch { }
                    }
                    PersistConvoy(convoy);
                    lock (convoy.SyncRoot)
                        return convoy.ToWireMsg();
                }

                case LogisticsConvoyAction.Query:
                {
                    if (!_convoys.TryGetValue(order.ConvoyId, out var convoy))
                    {
                        error = $"Convoy {order.ConvoyId} not found.";
                        return null;
                    }
                    lock (convoy.SyncRoot)
                        return convoy.ToWireMsg();
                }

                case LogisticsConvoyAction.Interdict:
                {
                    bool capture = (order.Flags & 0x02) != 0;
                    if (!TryInterdictConvoy(order.ConvoyId, player, capture, out error))
                        return null;
                    var interdicted = GetConvoy(order.ConvoyId);
                    if (interdicted == null) return null;
                    lock (interdicted.SyncRoot)
                        return interdicted.ToWireMsg();
                }

                default:
                    error = $"Unsupported LogisticsConvoyAction {order.Action}.";
                    return null;
            }
        }

        private static string MapCommodityId(uint commodityId) => commodityId switch
        {
            0 => "",
            1 => "iron_ore",
            2 => "pyreal_ore",
            3 => "light_sweet_crude",
            4 => "ulsd_diesel",
            5 => "bio_gland",
            6 => "lumber",
            7 => "paraffin_wax",
            8 => "supply_crate",
            9 => "pyreal_bar",
            10 => "steel_ingot",
            _ => $"commodity_{commodityId}",
        };

        private static void BroadcastConvoyState(LogisticsConvoyState convoy)
        {
            if (convoy == null) return;
            LogisticsConvoyStateMsg msg;
            uint ownerMonarchId;
            double wx, wy;
            lock (convoy.SyncRoot)
            {
                msg = convoy.ToWireMsg();
                ownerMonarchId = convoy.OwnerMonarchId;
                wx = convoy.WorldX;
                wy = convoy.WorldY;
            }
            try
            {
                foreach (var p in PlayerManager.GetAllOnline())
                {
                    if (p?.Session == null || !VehicleManager.HasCap(p.Session, VehicleWire.CapObserve))
                        continue;

                    bool isOwner = ownerMonarchId != 0 &&
                        TownCommands.ResolveEffectiveMonarchId(p) == ownerMonarchId;

                    bool near = false;
                    if (!isOwner && p.Location != null)
                    {
                        var (px, py, _) = VehicleManager.GetObserverGlobalPosition(p);
                        double dx = px - wx;
                        double dy = py - wy;
                        near = dx * dx + dy * dy <= MicroLodRadiusM * MicroLodRadiusM;
                    }

                    if (!isOwner && !near)
                        continue;

                    VehicleManager.SendTo(null, p.Session, msg);
                }
            }
            catch { }
        }

        private static void PersistConvoy(LogisticsConvoyState convoy)
        {
            if (convoy == null) return;
            try
            {
                LogisticsConvoy row;
                lock (convoy.SyncRoot)
                    row = convoy.ToDbRow();
                DatabaseManager.Shard?.EnqueueLogisticsConvoyUpsert(row);
            }
            catch (Exception ex)
            {
                log.Debug($"[LOGISTICS] Persistence enqueue skipped: {ex.Message}");
            }
        }
    }
}
