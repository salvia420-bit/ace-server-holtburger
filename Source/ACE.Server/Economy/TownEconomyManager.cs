using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using ACE.Common;
using ACE.Database;
using ACE.Database.Models.Shard;
using ACE.DatLoader;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Command.Handlers;
using ACE.Server.Managers;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.AirDefense;
using ACE.Server.WorldObjects;
using log4net;
using Spell = ACE.Server.Entity.Spell;

namespace ACE.Server.Economy
{
    public sealed class ProcurementBounty
    {
        public ulong OrderId { get; init; }
        public uint MonarchId { get; init; }
        public uint TownId { get; init; }
        public uint ItemWcid { get; init; }
        public string CommodityId { get; init; } = "";
        public long RewardPyreals { get; init; }
        public int TargetQty { get; init; }
        public int RemainingQty { get; set; }
        public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    }

    public sealed class TownRuntimeState
    {
        public readonly object SyncRoot = new();
        public TownControl Control { get; set; } = new();
        public Dictionary<(uint vendorGuid, uint itemWcid), TownVendorLedger> Ledgers { get; } = new();
        public Dictionary<(string commodityId, int gradeBps, bool poweredReefer), TownWarehouseStock> Warehouses { get; } = new();
        public Dictionary<uint, ProcurementBounty> Bounties { get; } = new();

        // Phase B (Siege Engine & Governance) runtime fields
        public uint BreachMonarchId { get; set; }
        public double BreachElapsedSec { get; set; }
        public uint CooldownMonarchId { get; set; }
        public double CooldownRemainingSec { get; set; }
        public DateTime? InsolventSinceUtc { get; set; }
        public double InactivityElapsedSec { get; set; }
        public double InsolvencyGraceElapsedSec { get; set; }
        public double HoldElapsedSecExact { get; set; }
        public double SupplyMeterSecExact { get; set; }
        public double StarvingSecExact { get; set; }
        public double ClaimElapsedSec { get; set; }
        public uint ClaimMonarchId { get; set; }
        public double DefenderHoldElapsedSec { get; set; }
        public uint ThreeWayCandidateMonarchId { get; set; }
        public double ThreeWayHoldElapsedSec { get; set; }
        public double ApronSupplySp { get; set; }
        public double LastDefenderSeizedSupplySp { get; set; }
        public long TownTillCapPyreals { get; set; }
        public long LastAttackerSpoilsPyreals { get; set; }
        public long LastDefenderEvacuatedPyreals { get; set; }
        public bool SupplyLowAlertSent { get; set; }
        public int AlertCount { get; set; }
        public string LastAlertMessage { get; set; } = "";
    }

    /// <summary>
    /// Authoritative Phase A server-side closed-loop economy manager.
    /// Synchronizes per-town state, vendor stock ledgers, shared Town Treasury tills,
    /// Trade Note 1:1 clearinghouse reserves, reagent pools, Slumlord rent routing,
    /// and Trophy Collector procurement desks.
    /// </summary>
    public static class TownEconomyManager
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public const uint PyrealWcid = 273;
        public const uint ParchmentWcid = 365;
        public const uint AquaIncantaWcid = 4748;
        public const uint TradeNote250kWcid = 20630;
        public const uint PrismaticTaperWcid = 20631;
        public const ulong MaxSafeJsUInt53 = 9_007_199_254_740_991UL;

        private static readonly HashSet<uint> DisabledVendorWcids = new() { 70263, 5765, 5767 };

        private static readonly Dictionary<uint, long> TradeNoteDenominations = new()
        {
            { 2621, 100L },
            { 2622, 500L },
            { 2623, 1_000L },
            { 2624, 5_000L },
            { 2625, 10_000L },
            { 7374, 15_000L },
            { 7375, 20_000L },
            { 7376, 25_000L },
            { 2626, 50_000L },
            { 7377, 75_000L },
            { 2627, 100_000L },
            { 20628, 150_000L },
            { 20629, 200_000L },
            { 20630, 250_000L },
        };

        private static readonly uint[] InkWcids = { 37353, 37354, 37355, 37356, 37357, 37358, 37359, 37360, 37361, AquaIncantaWcid };
        private static readonly uint[] TaperWcids = { PrismaticTaperWcid, 1643, 1644, 1645, 1646, 1647, 1648, 1649, 1650, 1651, 1652, 1653, 1654 };
        private static readonly uint[] ScarabWcids = { 686, 687, 688, 689, 690, 691, 8897, 7299, 37155, 37117 };
        private static readonly uint[] HerbWcids = { 625, 765, 766, 767, 768, 769, 770, 771, 772, 773, 774, 775, 776, 777, 778, 779, 780, 781 };

        private static readonly string[] InkCommodities = { "arcane_ink", "ink" };
        private static readonly string[] ParchmentCommodities = { "parchment" };
        private static readonly string[] TaperCommodities = { "paraffin_taper", "taper" };
        private static readonly string[] ScarabCommodities = { "scarab" };
        private static readonly string[] HerbCommodities = { "herb", "herbs" };

        public static bool? EnabledOverride;
        public static bool Enabled
        {
            get
            {
                if (EnabledOverride.HasValue)
                    return EnabledOverride.Value;
                try
                {
                    return PropertyManager.GetBool("physical_economy_enabled", false).Item;
                }
                catch
                {
                    return false;
                }
            }
        }

        private static readonly ConcurrentDictionary<uint, TownRuntimeState> towns = new();
        private static readonly ConcurrentDictionary<uint, long> evacuatedTreasuryByMonarch = new();
        private static readonly ConcurrentDictionary<ulong, MonarchOrder> monarchOrders = new();
        private static readonly HashSet<uint> StarterHearthLandblocks = new() { 0xA9B4u, 0xDA55u, 0x7D64u };
        private static long _nextOrderId = 0;
        private static readonly object initLock = new();
        // Total lock ordering: _crossTownClearinghouseLock MUST always be acquired BEFORE any TownRuntimeState.SyncRoot,
        // and at most ONE TownRuntimeState.SyncRoot may be held at any time (no nested SyncRoot locks).
        private static readonly object _crossTownClearinghouseLock = new();
        private static volatile bool initialized;

        /// <summary>
        /// Returns true strictly for Holtburg (0xA9B4), Shoushi (0xDA55), and Yaraq (0x7D64),
        /// normalizing both 16-bit and 32-bit packed landblock IDs.
        /// </summary>
        public static bool HasPublicStarterHearth(uint landblockId)
        {
            if (landblockId == 0)
                return false;
            uint lb16 = landblockId > 0xFFFFu ? ((landblockId >> 16) & 0xFFFFu) : landblockId;
            return StarterHearthLandblocks.Contains(lb16);
        }

        public static void Initialize()
        {
            lock (initLock)
            {
                SeedInMemoryLocked();

                var shardDb = DatabaseManager.Shard?.BaseDatabase;
                if (shardDb != null)
                {
                    try
                    {
                        var seedRows = towns.Values.Select(t => CloneControl(t.Control)).ToList();
                        var (controls, ledgers, warehouses) = shardDb.SeedAndLoadTownEconomy(seedRows);
                        var loadedOrders = shardDb.LoadMonarchOrders();
                        ApplyLoadedEconomyRowsLocked(controls, ledgers, warehouses, loadedOrders);

                        log.Info($"[ECONOMY] TownEconomyManager initialized with {towns.Count} towns and {monarchOrders.Count} monarch orders from ace_shard.");
                    }
                    catch (Exception ex)
                    {
                        log.Warn($"[ECONOMY] TownEconomyManager fell back to in-memory seeding: {ex.Message}");
                    }
                }

                initialized = true;
            }
            GeologyService.Initialize();
        }

        public static void ApplyLoadedEconomyRowsLocked(
            IEnumerable<TownControl> controls,
            IEnumerable<TownVendorLedger> ledgers,
            IEnumerable<TownWarehouseStock> warehouses,
            IEnumerable<MonarchOrder> loadedOrders)
        {
            if (controls != null)
            {
                foreach (var ctrl in controls)
                {
                    if (ctrl != null && towns.TryGetValue(ctrl.TownId, out var state))
                    {
                        lock (state.SyncRoot)
                            state.Control = CloneControl(ctrl);
                    }
                }
            }

            if (ledgers != null)
            {
                foreach (var ledger in ledgers)
                {
                    if (ledger != null && towns.TryGetValue(ledger.TownId, out var state))
                    {
                        lock (state.SyncRoot)
                        {
                            state.Ledgers[(ledger.VendorGuid, ledger.ItemWcid)] = CloneLedger(ledger);
                            state.TownTillCapPyreals = Math.Max(state.TownTillCapPyreals, ledger.TillCapPyreals);
                        }
                    }
                }
            }

            if (warehouses != null)
            {
                foreach (var wh in warehouses)
                {
                    if (wh != null && towns.TryGetValue(wh.TownId, out var state))
                    {
                        lock (state.SyncRoot)
                            state.Warehouses[(wh.CommodityId, wh.GradeBps, wh.PoweredReefer)] = CloneWarehouse(wh);
                    }
                }
            }

            if (loadedOrders != null)
            {
                ulong maxOrderId = 0;
                foreach (var ord in loadedOrders)
                {
                    if (ord == null || ord.OrderId == 0) continue;
                    if (ord.OrderId <= MaxSafeJsUInt53 && ord.OrderId > maxOrderId)
                        maxOrderId = ord.OrderId;
                    var cloned = CloneMonarchOrder(ord);
                    monarchOrders[cloned.OrderId] = cloned;

                    if (string.Equals(cloned.Status, "Open", StringComparison.OrdinalIgnoreCase) &&
                        cloned.RemainingQty > 0 &&
                        cloned.ItemWcid != 0 &&
                        towns.TryGetValue(cloned.TownId, out var state))
                    {
                        lock (state.SyncRoot)
                        {
                            state.Bounties[cloned.ItemWcid] = new ProcurementBounty
                            {
                                OrderId = cloned.OrderId,
                                MonarchId = cloned.MonarchId,
                                TownId = cloned.TownId,
                                ItemWcid = cloned.ItemWcid,
                                CommodityId = string.IsNullOrWhiteSpace(cloned.CommodityId) ? $"trophy_{cloned.ItemWcid}" : cloned.CommodityId,
                                RewardPyreals = Math.Max(0L, cloned.RewardPyreals),
                                TargetQty = Math.Max(0, cloned.TargetQty),
                                RemainingQty = Math.Max(0, cloned.RemainingQty),
                                CreatedUtc = cloned.CreatedUtc,
                            };
                        }
                    }
                }
                if (maxOrderId > (ulong)Interlocked.Read(ref _nextOrderId))
                    Interlocked.Exchange(ref _nextOrderId, (long)Math.Min((long)MaxSafeJsUInt53, (long)maxOrderId));
            }
        }

        public static void OnEconomyEnabledRuntime()
        {
            if (!initialized)
                Initialize();
        }

        public static void ResetForTesting()
        {
            lock (initLock)
            {
                towns.Clear();
                evacuatedTreasuryByMonarch.Clear();
                monarchOrders.Clear();
                Interlocked.Exchange(ref _nextOrderId, 0L);
                SeedInMemoryLocked();
                initialized = true;
            }
            GeologyService.ResetForTesting();
        }

        public static void EnsureInitialized()
        {
            if (initialized)
                return;

            lock (initLock)
            {
                if (!initialized)
                {
                    SeedInMemoryLocked();
                    initialized = true;
                }
            }
        }

        private static void SeedInMemoryLocked()
        {
            foreach (var def in TownRegistry.AllTowns)
            {
                var state = new TownRuntimeState
                {
                    Control = new TownControl
                    {
                        TownId = def.TownId,
                        Continent = def.Continent,
                        Name = def.Name,
                        AnchorLandblock = def.AnchorLandblock,
                        State = "UNCLAIMED_COLD",
                        OwnerMonarchId = 0,
                        AttackerMonarchId = 0,
                        HoldElapsedSec = 0,
                        SupplyMeterSec = 0,
                        StarvingSec = 0,
                        TreasuryPyreals = 0,
                        EscrowPyreals = 0,
                        ClearinghouseReservePyreals = 0,
                        TariffBuyMul = 1.0f,
                        TariffSellMul = 1.0f,
                        UpdatedUtc = DateTime.UtcNow,
                    }
                };
                towns[def.TownId] = state;
            }
        }

        public static int TownCount
        {
            get
            {
                EnsureInitialized();
                return towns.Count;
            }
        }

        public static uint ResolveTownId(WorldObject obj) => TownRegistry.ResolveTown(obj)?.TownId ?? 0u;

        public static bool IsDisabledVendorWcid(uint wcid)
            => DisabledVendorWcids.Contains(wcid) || (wcid >= 26694 && wcid <= 27086);

        public static bool IsTradeNoteWcid(uint wcid) => TradeNoteDenominations.ContainsKey(wcid);

        public static bool IsCoinOrTradeNoteWcid(uint wcid) => wcid == PyrealWcid || IsTradeNoteWcid(wcid);

        public static long GetTradeNoteDenomination(uint wcid)
            => TradeNoteDenominations.TryGetValue(wcid, out var val) ? val : 0L;

        public static TownRuntimeState GetTownState(uint townId)
        {
            EnsureInitialized();
            return towns.TryGetValue(townId, out var state) ? state : null;
        }

        internal static IEnumerable<TownRuntimeState> GetAllTownStates()
        {
            EnsureInitialized();
            return towns.Values;
        }

        internal static void PersistControlSnapshot(TownControl snap)
        {
            if (snap != null)
                PersistTownControl(snap);
        }

        internal static void PersistWarehouseSnapshot(TownWarehouseStock snap)
        {
            if (snap != null)
                PersistWarehouseStock(snap);
        }

        internal static TownControl CloneControlSnapshot(TownControl c) => CloneControl(c);
        internal static TownWarehouseStock CloneWarehouseSnapshot(TownWarehouseStock w) => CloneWarehouse(w);

        public static long GetTreasuryPyreals(uint townId)
        {
            var state = GetTownState(townId);
            if (state == null) return 0;
            lock (state.SyncRoot)
                return state.Control.TreasuryPyreals;
        }

        public static long GetClearinghouseReservePyreals(uint townId)
        {
            var state = GetTownState(townId);
            if (state == null) return 0;
            lock (state.SyncRoot)
                return state.Control.ClearinghouseReservePyreals;
        }

        public static long GetSpendableTreasuryPyreals(uint townId)
        {
            var state = GetTownState(townId);
            if (state == null) return 0;
            lock (state.SyncRoot)
            {
                if (state.Control.State is "CONTESTED_HOLD" or "STARVING")
                    return 0;
                return Math.Max(0L, state.Control.TreasuryPyreals - state.Control.ClearinghouseReservePyreals);
            }
        }

        public static long GetEvacuatedTreasuryPyreals(uint monarchId)
            => monarchId != 0 && evacuatedTreasuryByMonarch.TryGetValue(monarchId, out var val) ? val : 0L;

        public static long GetTownTillCap(uint townId)
        {
            var state = GetTownState(townId);
            if (state == null) return 0;
            lock (state.SyncRoot)
                return state.TownTillCapPyreals;
        }

        public static void SetTownTillCap(uint townId, long tillCapPyreals)
        {
            var state = GetTownState(townId);
            if (state == null) return;

            var clampedCap = Math.Max(0L, tillCapPyreals);
            var ledgerSnapshots = new List<TownVendorLedger>();
            lock (state.SyncRoot)
            {
                state.TownTillCapPyreals = clampedCap;
                if (state.Ledgers.Count == 0 && clampedCap > 0)
                {
                    GetOrCreateLedgerLocked(state, 0u, 0u);
                }
                foreach (var ledger in state.Ledgers.Values)
                {
                    ledger.TillCapPyreals = clampedCap;
                    ledgerSnapshots.Add(CloneLedger(ledger));
                }
            }
            foreach (var l in ledgerSnapshots)
                PersistVendorLedger(l);
        }

        public static bool TryTransferTreasury(uint fromTownId, uint toTownId, uint monarchId, long amount, out string error)
        {
            EnsureInitialized();
            if (amount <= 0)
            {
                error = "Transfer amount must be positive.";
                return false;
            }
            if (fromTownId == 0 || toTownId == 0 || fromTownId == toTownId)
            {
                error = "Source and destination towns must be distinct valid towns.";
                return false;
            }

            var fromState = GetTownState(fromTownId);
            var toState = GetTownState(toTownId);
            if (fromState == null || toState == null)
            {
                error = "Town not found.";
                return false;
            }

            TownControl fromSnap;
            TownControl toSnap;
            bool transferred = false;

            lock (_crossTownClearinghouseLock)
            {
                lock (fromState.SyncRoot)
                {
                    if (fromState.Control.OwnerMonarchId == 0 || fromState.Control.OwnerMonarchId != monarchId)
                    {
                        error = "Only the owning Monarch may transfer treasury funds out of the source town.";
                        return false;
                    }
                    if (fromState.Control.State is "CONTESTED_HOLD" or "STARVING")
                    {
                        error = "Source town treasury is frozen in siege escrow.";
                        return false;
                    }
                    var spendable = Math.Max(0L, fromState.Control.TreasuryPyreals - fromState.Control.ClearinghouseReservePyreals);
                    if (spendable < amount)
                    {
                        error = $"Insufficient spendable treasury in {fromState.Control.Name} ({spendable:N0}p available after {fromState.Control.ClearinghouseReservePyreals:N0}p Clearinghouse Reserve).";
                        return false;
                    }

                    fromState.Control.TreasuryPyreals -= amount;
                    fromState.Control.UpdatedUtc = DateTime.UtcNow;
                    fromSnap = CloneControl(fromState.Control);
                }

                bool destinationValid = false;
                string destError = null;
                toSnap = null;
                lock (toState.SyncRoot)
                {
                    if (toState.Control.OwnerMonarchId == 0 || toState.Control.OwnerMonarchId != monarchId)
                    {
                        destError = "Destination town is not owned by the same Monarch.";
                    }
                    else if (toState.Control.State is "CONTESTED_HOLD" or "STARVING")
                    {
                        destError = "Destination town treasury is frozen in siege escrow.";
                    }
                    else
                    {
                        var now = DateTime.UtcNow;
                        toState.Control.TreasuryPyreals += amount;
                        RecoverInsolvencyOnSpendableInflowLocked(toState, now);
                        toState.Control.UpdatedUtc = now;
                        toSnap = CloneControl(toState.Control);
                        destinationValid = true;
                    }
                }

                if (!destinationValid)
                {
                    lock (fromState.SyncRoot)
                    {
                        if (fromState.Control.State is "CONTESTED_HOLD" or "STARVING")
                            fromState.Control.EscrowPyreals += amount;
                        else
                            fromState.Control.TreasuryPyreals += amount;
                        fromState.Control.UpdatedUtc = DateTime.UtcNow;
                        fromSnap = CloneControl(fromState.Control);
                    }
                    error = destError;
                }
                else
                {
                    error = null;
                    transferred = true;
                }
            }

            PersistTownControl(fromSnap);
            if (!transferred)
                return false;

            if (toSnap != null) PersistTownControl(toSnap);
            return true;
        }

        internal static void FreezeSpendableTreasuryToEscrowLocked(TownRuntimeState state)
        {
            var spendable = Math.Max(0L, state.Control.TreasuryPyreals - state.Control.ClearinghouseReservePyreals);
            if (spendable > 0)
            {
                state.Control.TreasuryPyreals -= spendable;
                state.Control.EscrowPyreals += spendable;
            }
        }

        internal static void RestoreEscrowToTreasuryLocked(TownRuntimeState state)
        {
            if (state.Control.EscrowPyreals > 0)
            {
                state.Control.TreasuryPyreals += state.Control.EscrowPyreals;
                state.Control.EscrowPyreals = 0;
            }
        }

        internal static void SettleSiegeFlipTreasury(
            uint townId,
            uint newOwnerMonarchId,
            uint oldOwnerMonarchId,
            out long attackerSpoils,
            out long defenderEvacuated)
        {
            attackerSpoils = 0;
            defenderEvacuated = 0;
            var state = GetTownState(townId);
            if (state == null) return;

            TownControl capturedSnap;
            TownControl evacTownSnap = null;

            lock (_crossTownClearinghouseLock)
            {
                lock (state.SyncRoot)
                {
                    var escrow = Math.Max(0L, state.Control.EscrowPyreals);
                    attackerSpoils = escrow / 2L;
                    defenderEvacuated = escrow - attackerSpoils;

                    state.Control.EscrowPyreals = 0;
                    state.Control.TreasuryPyreals += attackerSpoils;
                    state.Control.OwnerMonarchId = newOwnerMonarchId;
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
                    state.LastAttackerSpoilsPyreals = attackerSpoils;
                    state.LastDefenderEvacuatedPyreals = defenderEvacuated;
                    state.Control.UpdatedUtc = DateTime.UtcNow;
                    capturedSnap = CloneControl(state.Control);
                }

                if (defenderEvacuated > 0 && oldOwnerMonarchId != 0)
                {
                    TownRuntimeState capitalTarget = null;
                    int bestVendorScore = -1;

                    foreach (var def in TownRegistry.AllTowns)
                    {
                        if (def.TownId == townId) continue;
                        if (!towns.TryGetValue(def.TownId, out var cand)) continue;
                        lock (cand.SyncRoot)
                        {
                            if (cand.Control.OwnerMonarchId == oldOwnerMonarchId && def.BaseVendorCount > bestVendorScore)
                            {
                                bestVendorScore = def.BaseVendorCount;
                                capitalTarget = cand;
                            }
                        }
                    }

                    if (capitalTarget != null)
                    {
                        lock (capitalTarget.SyncRoot)
                        {
                            if (capitalTarget.Control.State is "CONTESTED_HOLD" or "STARVING")
                                capitalTarget.Control.EscrowPyreals += defenderEvacuated;
                            else
                                capitalTarget.Control.TreasuryPyreals += defenderEvacuated;
                            capitalTarget.Control.UpdatedUtc = DateTime.UtcNow;
                            evacTownSnap = CloneControl(capitalTarget.Control);
                        }
                    }
                    else
                    {
                        var evacAmount = defenderEvacuated;
                        evacuatedTreasuryByMonarch.AddOrUpdate(oldOwnerMonarchId, evacAmount, (_, prev) => prev + evacAmount);
                    }
                }
            }

            PersistTownControl(capturedSnap);
            if (evacTownSnap != null)
                PersistTownControl(evacTownSnap);
        }

        public static void RecordWarehouseDelivery(uint townId, string commodityId, int qty, int gradeBps = 10000, float freshnessPct = 100.0f, bool poweredReefer = false)
        {
            if (string.IsNullOrWhiteSpace(commodityId) || qty <= 0) return;
            var state = GetTownState(townId);
            if (state == null) return;

            TownWarehouseStock whSnap;
            TownControl ctrlSnap;
            lock (state.SyncRoot)
            {
                var key = (commodityId, gradeBps, poweredReefer);
                if (!state.Warehouses.TryGetValue(key, out var wh))
                {
                    wh = new TownWarehouseStock
                    {
                        TownId = townId,
                        CommodityId = commodityId,
                        GradeBps = gradeBps,
                        Qty = 0,
                        FreshnessPct = freshnessPct,
                        PoweredReefer = poweredReefer,
                    };
                    state.Warehouses[key] = wh;
                }
                wh.Qty += qty;
                wh.FreshnessPct = freshnessPct;
                state.Control.LastDeliveryUtc = DateTime.UtcNow;
                state.InactivityElapsedSec = 0.0;
                if (state.Control.State == "INSOLVENT_RECEIVERSHIP")
                {
                    state.Control.State = "CONTROLLED";
                    state.InsolventSinceUtc = null;
                    state.InsolvencyGraceElapsedSec = 0.0;
                }
                state.Control.UpdatedUtc = DateTime.UtcNow;
                whSnap = CloneWarehouse(wh);
                ctrlSnap = CloneControl(state.Control);
            }
            PersistWarehouseStock(whSnap);
            PersistTownControl(ctrlSnap);
        }

        public static (float BuyMul, float SellMul) GetTariffs(uint townId)
        {
            var state = GetTownState(townId);
            if (state == null) return (1.0f, 1.0f);
            lock (state.SyncRoot)
                return (state.Control.TariffBuyMul, state.Control.TariffSellMul);
        }

        public static void SetTownOwner(uint townId, uint monarchId, string controlState = "CONTROLLED")
        {
            var state = GetTownState(townId);
            if (state == null) return;

            TownControl snap;
            lock (state.SyncRoot)
            {
                state.Control.OwnerMonarchId = monarchId;
                state.Control.State = controlState;
                state.Control.UpdatedUtc = DateTime.UtcNow;
                snap = CloneControl(state.Control);
            }
            PersistTownControl(snap);
        }

        public static void SetTownTariffs(uint townId, float tariffBuyMul, float tariffSellMul)
        {
            var state = GetTownState(townId);
            if (state == null) return;

            var clampedBuy = Math.Clamp(float.IsFinite(tariffBuyMul) ? tariffBuyMul : 1.0f, 0.5f, 5.0f);
            var clampedSell = Math.Clamp(float.IsFinite(tariffSellMul) ? tariffSellMul : 1.0f, 0.0f, Math.Min(1.0f, clampedBuy));

            TownControl snap;
            lock (state.SyncRoot)
            {
                state.Control.TariffBuyMul = clampedBuy;
                state.Control.TariffSellMul = clampedSell;
                state.Control.UpdatedUtc = DateTime.UtcNow;
                snap = CloneControl(state.Control);
            }
            PersistTownControl(snap);
        }

        public static void SetVendorPriceOverride(uint townId, uint vendorGuid, uint itemWcid, int? unitPriceOverride)
        {
            var state = GetTownState(townId);
            if (state == null) return;

            TownVendorLedger snap;
            lock (state.SyncRoot)
            {
                var ledger = GetOrCreateLedgerLocked(state, vendorGuid, itemWcid);
                ledger.UnitPriceOverride = unitPriceOverride;
                snap = CloneLedger(ledger);
            }
            PersistVendorLedger(snap);
        }

        public static int GetVendorStock(uint townId, uint vendorGuid, uint itemWcid)
        {
            var state = GetTownState(townId);
            if (state == null) return 0;

            lock (state.SyncRoot)
            {
                return state.Ledgers.TryGetValue((vendorGuid, itemWcid), out var ledger)
                    ? Math.Max(0, ledger.StockQty)
                    : 0;
            }
        }

        public static void SeedVendorStock(uint townId, uint vendorGuid, uint itemWcid, int qty, int? unitPriceOverride = null)
        {
            var state = GetTownState(townId);
            if (state == null) return;

            TownVendorLedger snap;
            lock (state.SyncRoot)
            {
                var ledger = GetOrCreateLedgerLocked(state, vendorGuid, itemWcid);
                ledger.StockQty = Math.Max(0, qty);
                if (unitPriceOverride.HasValue)
                    ledger.UnitPriceOverride = unitPriceOverride;
                snap = CloneLedger(ledger);
            }
            PersistVendorLedger(snap);
        }

        public static void DepositVendorStock(uint townId, uint vendorGuid, uint itemWcid, int addQty, int? unitPriceOverride = null)
        {
            if (addQty <= 0) return;
            var state = GetTownState(townId);
            if (state == null) return;

            TownVendorLedger snap;
            lock (state.SyncRoot)
            {
                var ledger = GetOrCreateLedgerLocked(state, vendorGuid, itemWcid);
                ledger.StockQty = Math.Max(0, ledger.StockQty) + addQty;
                if (unitPriceOverride.HasValue)
                    ledger.UnitPriceOverride = unitPriceOverride;
                snap = CloneLedger(ledger);
            }
            PersistVendorLedger(snap);
        }

        public static void SeedTownTill(uint townId, long amountPyreals)
        {
            var state = GetTownState(townId);
            if (state == null) return;

            TownControl snap;
            lock (state.SyncRoot)
            {
                state.Control.TreasuryPyreals = Math.Max(0L, amountPyreals);
                state.Control.UpdatedUtc = DateTime.UtcNow;
                snap = CloneControl(state.Control);
            }
            PersistTownControl(snap);
        }

        private static void RecoverInsolvencyOnSpendableInflowLocked(TownRuntimeState state, DateTime now)
        {
            state.Control.LastDeliveryUtc = now;
            state.InactivityElapsedSec = 0.0;
            if (state.Control.State == "INSOLVENT_RECEIVERSHIP")
            {
                var spendable = Math.Max(0L, state.Control.TreasuryPyreals - state.Control.ClearinghouseReservePyreals);
                if (spendable > 0)
                {
                    state.Control.State = "CONTROLLED";
                    state.InsolventSinceUtc = null;
                    state.InsolvencyGraceElapsedSec = 0.0;
                }
            }
        }

        public static void DepositToTownTill(uint townId, long amount, string reason = null)
        {
            if (amount <= 0) return;
            var state = GetTownState(townId);
            if (state == null) return;

            TownControl snap;
            lock (state.SyncRoot)
            {
                var now = DateTime.UtcNow;
                state.Control.TreasuryPyreals += amount;
                RecoverInsolvencyOnSpendableInflowLocked(state, now);
                state.Control.UpdatedUtc = now;
                snap = CloneControl(state.Control);
            }
            PersistTownControl(snap);
        }

        public static bool TryWithdrawFromTownTill(uint townId, long amount, string reason, out string error)
        {
            if (amount <= 0)
            {
                error = null;
                return true;
            }

            var state = GetTownState(townId);
            if (state == null)
            {
                error = "Town treasury not found.";
                return false;
            }

            TownControl snap;
            lock (state.SyncRoot)
            {
                if (state.Control.State is "CONTESTED_HOLD" or "STARVING")
                {
                    error = "Town treasury is frozen in siege escrow.";
                    return false;
                }
                var spendable = Math.Max(0L, state.Control.TreasuryPyreals - state.Control.ClearinghouseReservePyreals);
                if (spendable <= 0 || spendable < amount)
                {
                    error = "Town treasury till cannot cover this payout.";
                    return false;
                }

                state.Control.TreasuryPyreals -= amount;
                state.Control.UpdatedUtc = DateTime.UtcNow;
                snap = CloneControl(state.Control);
            }
            PersistTownControl(snap);
            error = null;
            return true;
        }

        public static void SeedWarehouseStock(uint townId, string commodityId, int qty, int gradeBps = 10000, float freshnessPct = 100.0f, bool poweredReefer = false)
        {
            if (string.IsNullOrWhiteSpace(commodityId)) return;
            var state = GetTownState(townId);
            if (state == null) return;

            TownWarehouseStock snap;
            lock (state.SyncRoot)
            {
                var key = (commodityId, gradeBps, poweredReefer);
                if (!state.Warehouses.TryGetValue(key, out var wh))
                {
                    wh = new TownWarehouseStock
                    {
                        TownId = townId,
                        CommodityId = commodityId,
                        GradeBps = gradeBps,
                        Qty = 0,
                        FreshnessPct = freshnessPct,
                        PoweredReefer = poweredReefer,
                    };
                    state.Warehouses[key] = wh;
                }
                wh.Qty = Math.Max(0, qty);
                wh.FreshnessPct = freshnessPct;
                snap = CloneWarehouse(wh);
            }
            PersistWarehouseStock(snap);
        }

        public readonly record struct ConsumedWarehouseSlice(int GradeBps, float FreshnessPct, bool PoweredReefer, int Qty);

        public static void RefundWarehouseStock(uint townId, string commodityId, int qty, int gradeBps = 10000, bool poweredReefer = false, float freshnessPct = 100.0f)
        {
            if (string.IsNullOrWhiteSpace(commodityId) || qty <= 0) return;
            var state = GetTownState(townId);
            if (state == null) return;

            TownWarehouseStock snap;
            lock (state.SyncRoot)
            {
                var key = (commodityId, gradeBps, poweredReefer);
                if (!state.Warehouses.TryGetValue(key, out var wh))
                {
                    wh = new TownWarehouseStock
                    {
                        TownId = townId,
                        CommodityId = commodityId,
                        GradeBps = gradeBps,
                        Qty = 0,
                        FreshnessPct = freshnessPct,
                        PoweredReefer = poweredReefer,
                    };
                    state.Warehouses[key] = wh;
                }
                else if (wh.Qty <= 0)
                {
                    wh.FreshnessPct = freshnessPct;
                }
                wh.Qty += qty;
                snap = CloneWarehouse(wh);
            }
            PersistWarehouseStock(snap);
        }

        public static int GetWarehouseStockQty(uint townId, string commodityId)
        {
            var state = GetTownState(townId);
            if (state == null) return 0;

            lock (state.SyncRoot)
            {
                return state.Warehouses.Values
                    .Where(w => string.Equals(w.CommodityId, commodityId, StringComparison.OrdinalIgnoreCase) && w.Qty > 0)
                    .Sum(w => w.Qty);
            }
        }

        public static bool TryConsumeWarehouseStock(uint townId, string commodityId, int qty, out string error)
            => TryConsumeWarehouseStock(townId, commodityId, qty, out _, out error);

        public static bool TryConsumeWarehouseStock(uint townId, string commodityId, int qty, out List<ConsumedWarehouseSlice> consumedSlices, out string error)
        {
            error = null;
            consumedSlices = null;
            if (string.IsNullOrWhiteSpace(commodityId) || qty <= 0)
            {
                error = "Invalid commodity or quantity.";
                return false;
            }

            var state = GetTownState(townId);
            if (state == null)
            {
                error = $"Town {townId} not found.";
                return false;
            }

            List<TownWarehouseStock> snapshots = null;
            lock (state.SyncRoot)
            {
                var matching = state.Warehouses.Values
                    .Where(w => string.Equals(w.CommodityId, commodityId, StringComparison.OrdinalIgnoreCase) && w.Qty > 0)
                    .OrderByDescending(w => w.FreshnessPct)
                    .ThenByDescending(w => w.GradeBps)
                    .ToList();

                int totalAvail = matching.Sum(w => w.Qty);
                if (totalAvail < qty)
                {
                    error = $"Insufficient {commodityId} in town warehouse ({totalAvail} < {qty}).";
                    return false;
                }

                int remaining = qty;
                snapshots = new List<TownWarehouseStock>();
                consumedSlices = new List<ConsumedWarehouseSlice>();
                foreach (var wh in matching)
                {
                    if (remaining <= 0) break;
                    int take = Math.Min(remaining, wh.Qty);
                    wh.Qty -= take;
                    remaining -= take;
                    consumedSlices.Add(new ConsumedWarehouseSlice(wh.GradeBps, wh.FreshnessPct, wh.PoweredReefer, take));
                    snapshots.Add(CloneWarehouse(wh));
                }
            }

            foreach (var snap in snapshots)
                PersistWarehouseStock(snap);

            return true;
        }

        public static byte MapControlStateByte(string controlState) => controlState switch
        {
            "UNCLAIMED_COLD" => 0,
            "CONTROLLED" => 1,
            "CONTESTED_HOLD" => 2,
            "STARVING" => 3,
            "INSOLVENT_RECEIVERSHIP" => 4,
            _ => 0,
        };

        public static EconomyTownStateMsg BuildTownStateMsg(uint townId)
        {
            var state = GetTownState(townId);
            if (state == null) return null;

            lock (state.SyncRoot)
            {
                byte flags = 0;
                if (state.Control.State is "CONTESTED_HOLD" or "STARVING") flags |= 0x01; // Escrowed
                if (state.Control.State == "STARVING") flags |= 0x02; // TurretsBrownedOut
                if (state.Control.State == "INSOLVENT_RECEIVERSHIP") flags |= 0x04;

                return new EconomyTownStateMsg
                {
                    TownId = state.Control.TownId,
                    ControlState = MapControlStateByte(state.Control.State),
                    OwnerMonarchId = state.Control.OwnerMonarchId,
                    AttackerMonarchId = state.Control.AttackerMonarchId,
                    Flags = flags,
                    Reserved = 0,
                    AnchorLandblock = state.Control.AnchorLandblock,
                    HoldElapsedSec = (uint)Math.Max(0, state.Control.HoldElapsedSec),
                    SupplyMeterSec = (uint)Math.Max(0, state.Control.SupplyMeterSec),
                    StarvingSec = (uint)Math.Max(0, state.Control.StarvingSec),
                    TreasuryPyreals = (ulong)Math.Max(0L, state.Control.TreasuryPyreals),
                    EscrowPyreals = (ulong)Math.Max(0L, state.Control.EscrowPyreals),
                    TariffBuyMul = state.Control.TariffBuyMul,
                    TariffSellMul = state.Control.TariffSellMul,
                };
            }
        }

        public static void SendTownState(Player player, uint townId)
        {
            if (player?.Session == null || !VehicleManager.HasCap(player.Session, VehicleWire.CapObserve))
                return;
            var msg = BuildTownStateMsg(townId);
            if (msg != null)
                VehicleManager.SendTo(null, player.Session, msg);
        }

        public static void BroadcastTownState(uint townId)
        {
            var def = TownRegistry.GetById(townId);
            var msg = BuildTownStateMsg(townId);
            if (def == null || msg == null) return;
            var pos = new ACE.Entity.Position(def.AnchorLandblock, 96f, 96f, (float)def.WorldZ, 0f, 0f, 0f, 1f);
            VehicleManager.BroadcastNear(pos, 600.0, null, () => msg);
        }

        public static IReadOnlyList<MonarchOrder> GetOrders(uint? townId = null)
        {
            EnsureInitialized();
            IEnumerable<MonarchOrder> query = monarchOrders.Values;
            if (townId.HasValue && townId.Value != 0)
                query = query.Where(o => o.TownId == townId.Value);
            return query.Select(CloneMonarchOrder).OrderBy(o => o.OrderId).ToList();
        }

        private static ulong AllocateOrderId(ulong explicitOrderId = 0)
        {
            if (explicitOrderId != 0)
            {
                if (explicitOrderId > MaxSafeJsUInt53)
                    throw new ArgumentOutOfRangeException(nameof(explicitOrderId), $"OrderId {explicitOrderId} exceeds safe 53-bit integer bound ({MaxSafeJsUInt53}).");

                long cur;
                long target = (long)explicitOrderId;
                do
                {
                    cur = Interlocked.Read(ref _nextOrderId);
                    if (target <= cur) break;
                }
                while (Interlocked.CompareExchange(ref _nextOrderId, target, cur) != cur);
                return explicitOrderId;
            }

            long next = Interlocked.Increment(ref _nextOrderId);
            if ((ulong)next > MaxSafeJsUInt53)
            {
                long wrapped = (long)(((ulong)next - 1UL) % MaxSafeJsUInt53) + 1L;
                return (ulong)wrapped;
            }
            return (ulong)next;
        }

        public static void SetProcurementBounty(uint townId, uint itemWcid, string commodityId, long rewardPyreals, int maxQty)
            => SetProcurementBountyOrder(townId, itemWcid, commodityId, rewardPyreals, maxQty, monarchId: 0, explicitOrderId: 0);

        public static MonarchOrder SetProcurementBountyOrder(
            uint townId,
            uint itemWcid,
            string commodityId,
            long rewardPyreals,
            int maxQty,
            uint monarchId = 0,
            ulong explicitOrderId = 0)
        {
            var state = GetTownState(townId);
            if (state == null || itemWcid == 0) return null;

            MonarchOrder orderSnap = null;
            var now = DateTime.UtcNow;

            lock (state.SyncRoot)
            {
                if (maxQty <= 0 || rewardPyreals <= 0)
                {
                    if (state.Bounties.TryGetValue(itemWcid, out var oldBounty) && oldBounty.OrderId != 0)
                    {
                        var cancelSnap = new MonarchOrder
                        {
                            OrderId = oldBounty.OrderId,
                            MonarchId = oldBounty.MonarchId != 0 ? oldBounty.MonarchId : state.Control.OwnerMonarchId,
                            TownId = townId,
                            OrderType = "ProcurementBounty",
                            ItemWcid = itemWcid,
                            CommodityId = oldBounty.CommodityId,
                            TargetQty = Math.Max(0, oldBounty.TargetQty),
                            RemainingQty = 0,
                            RewardPyreals = Math.Max(0L, oldBounty.RewardPyreals),
                            ClaimedByGuid = 0,
                            Status = "Cancelled",
                            CreatedUtc = oldBounty.CreatedUtc,
                            UpdatedUtc = now,
                        };
                        monarchOrders[cancelSnap.OrderId] = CloneMonarchOrder(cancelSnap);
                        orderSnap = cancelSnap;
                    }
                    state.Bounties.Remove(itemWcid);
                }
                else
                {
                    long clampedReward = Math.Max(0L, rewardPyreals);
                    string resolvedCommodity = string.IsNullOrWhiteSpace(commodityId) ? $"trophy_{itemWcid}" : commodityId;
                    uint effectiveMonarch = monarchId != 0 ? monarchId : state.Control.OwnerMonarchId;
                    ulong oid = explicitOrderId != 0
                        ? AllocateOrderId(explicitOrderId)
                        : (state.Bounties.TryGetValue(itemWcid, out var existing) && existing.OrderId != 0
                            ? existing.OrderId
                            : AllocateOrderId());

                    var bounty = new ProcurementBounty
                    {
                        OrderId = oid,
                        MonarchId = effectiveMonarch,
                        TownId = townId,
                        ItemWcid = itemWcid,
                        CommodityId = resolvedCommodity,
                        RewardPyreals = clampedReward,
                        TargetQty = maxQty,
                        RemainingQty = maxQty,
                        CreatedUtc = now,
                    };
                    state.Bounties[itemWcid] = bounty;

                    orderSnap = new MonarchOrder
                    {
                        OrderId = oid,
                        MonarchId = effectiveMonarch,
                        TownId = townId,
                        OrderType = "ProcurementBounty",
                        ItemWcid = itemWcid,
                        CommodityId = resolvedCommodity,
                        TargetQty = maxQty,
                        RemainingQty = maxQty,
                        RewardPyreals = clampedReward,
                        ClaimedByGuid = 0,
                        Status = "Open",
                        CreatedUtc = now,
                        UpdatedUtc = now,
                    };
                    monarchOrders[oid] = CloneMonarchOrder(orderSnap);
                }
            }

            if (orderSnap != null)
                PersistMonarchOrder(orderSnap);

            return orderSnap != null ? CloneMonarchOrder(orderSnap) : null;
        }

        public static bool CancelMonarchOrder(uint townId, ulong orderId, uint itemWcid, out MonarchOrder cancelled)
        {
            cancelled = null;
            var state = GetTownState(townId);
            if (state == null) return false;

            MonarchOrder targetOrder = null;
            if (orderId != 0 && monarchOrders.TryGetValue(orderId, out var found) && found.TownId == townId)
                targetOrder = found;

            MonarchOrder snap = null;
            var now = DateTime.UtcNow;
            lock (state.SyncRoot)
            {
                uint wcidToRemove = itemWcid != 0 ? itemWcid : (targetOrder?.ItemWcid ?? 0u);
                if (wcidToRemove != 0 && state.Bounties.TryGetValue(wcidToRemove, out var bounty))
                {
                    if (orderId == 0 || bounty.OrderId == orderId)
                    {
                        state.Bounties.Remove(wcidToRemove);
                        ulong oid = bounty.OrderId != 0 ? bounty.OrderId : orderId;
                        if (oid != 0)
                        {
                            snap = new MonarchOrder
                            {
                                OrderId = oid,
                                MonarchId = bounty.MonarchId != 0 ? bounty.MonarchId : state.Control.OwnerMonarchId,
                                TownId = townId,
                                OrderType = "ProcurementBounty",
                                ItemWcid = wcidToRemove,
                                CommodityId = bounty.CommodityId,
                                TargetQty = Math.Max(0, bounty.TargetQty),
                                RemainingQty = 0,
                                RewardPyreals = Math.Max(0L, bounty.RewardPyreals),
                                ClaimedByGuid = 0,
                                Status = "Cancelled",
                                CreatedUtc = bounty.CreatedUtc,
                                UpdatedUtc = now,
                            };
                        }
                    }
                }
                else if (targetOrder != null)
                {
                    snap = CloneMonarchOrder(targetOrder);
                    snap.RemainingQty = 0;
                    snap.Status = "Cancelled";
                    snap.UpdatedUtc = now;
                }

                if (snap != null)
                    monarchOrders[snap.OrderId] = CloneMonarchOrder(snap);
            }

            if (snap == null)
                return false;

            PersistMonarchOrder(snap);
            cancelled = CloneMonarchOrder(snap);
            return true;
        }

        public static ProcurementBounty GetProcurementBounty(uint townId, uint itemWcid)
        {
            var state = GetTownState(townId);
            if (state == null) return null;

            lock (state.SyncRoot)
            {
                return state.Bounties.TryGetValue(itemWcid, out var b) ? b : null;
            }
        }

        public static long GetEffectiveSellCost64(uint townId, uint vendorGuid, uint itemWcid, int? itemValue, int stackSize, ItemType? itemType, double? vendorSellPrice)
        {
            if (itemType == ItemType.PromissoryNote)
                return Math.Max(1L, (long)(itemValue ?? 0));

            var state = GetTownState(townId);
            float tariffBuyMul = 1.0f;
            int? unitOverride = null;

            if (state != null)
            {
                lock (state.SyncRoot)
                {
                    tariffBuyMul = state.Control.TariffBuyMul;
                    if (state.Ledgers.TryGetValue((vendorGuid, itemWcid), out var ledger))
                        unitOverride = ledger.UnitPriceOverride;
                }
            }

            if (unitOverride.HasValue && unitOverride.Value > 0)
            {
                var qty = Math.Max(1, stackSize);
                return Math.Max(1L, (long)unitOverride.Value * qty);
            }

            double sellRate = vendorSellPrice ?? 1.0;
            var effectiveRate = sellRate * tariffBuyMul;
            var raw = Math.Ceiling(effectiveRate * (itemValue ?? 0) - 0.1);
            return Math.Max(1L, (long)raw);
        }

        public static int GetEffectiveBuyCost(uint townId, uint vendorGuid, uint itemWcid, int? itemValue, ItemType? itemType, double? vendorBuyPrice)
        {
            if (itemType == ItemType.PromissoryNote)
                return Math.Max(1, itemValue ?? 0);

            var state = GetTownState(townId);
            float tariffSellMul = 1.0f;

            if (state != null)
            {
                lock (state.SyncRoot)
                    tariffSellMul = state.Control.TariffSellMul;
            }

            double buyRate = vendorBuyPrice ?? 1.0;
            if (tariffSellMul <= 0f || buyRate <= 0.0 || (itemValue ?? 0) <= 0)
                return 0;

            var effectiveRate = buyRate * tariffSellMul;
            var raw = Math.Floor(effectiveRate * itemValue.Value + 0.1);
            return raw <= 0.0 ? 0 : Math.Max(1, (int)Math.Min(int.MaxValue, raw));
        }

        /// <summary>
        /// Computes finite available quantity for GameEventApproachVendor serialization.
        /// Returns 0 for unstocked cold-start items (never -1).
        /// </summary>
        public static int GetAvailableVendorItemQuantity(uint townId, uint vendorGuid, WorldObject item)
        {
            if (item == null || townId == 0)
                return 0;

            if (item.WeenieType == WeenieType.Coin || item.WeenieClassId == PyrealWcid)
                return 0;

            var state = GetTownState(townId);
            if (state == null)
                return 0;

            lock (state.SyncRoot)
            {
                if (item.ItemType == ItemType.PromissoryNote)
                {
                    var parchment = CountTownSupplyLocked(state, vendorGuid, ParchmentWcid, ParchmentCommodities);
                    var ink = CountTownSupplyAnyLocked(state, vendorGuid, InkWcids, InkCommodities);
                    return Math.Min(parchment, ink);
                }

                if (item.GetProperty(PropertyBool.VendorService) == true)
                {
                    var spell = TryResolveSpellSafe(item.SpellDID ?? 0);
                    return CountServiceReagentsLocked(state, vendorGuid, spell);
                }

                var directStock = state.Ledgers.TryGetValue((vendorGuid, item.WeenieClassId), out var ledger)
                    ? Math.Max(0, ledger.StockQty)
                    : 0;

                if (item.WeenieType == WeenieType.Scroll)
                {
                    var spell = TryResolveSpellSafe(item.SpellDID ?? 0);
                    var craftable = CountScrollReagentsLocked(state, vendorGuid, spell);
                    return Math.Max(directStock, craftable);
                }

                return directStock;
            }
        }

        /// <summary>
        /// Syncs any positive persisted town_vendor_ledger entries for a vendor into its DefaultItemsForSale
        /// when the world weenie cache and shard DB are active.
        /// </summary>
        public static void SyncVendorDefaultListings(Vendor vendor)
        {
            if (vendor == null) return;
            EnsureInitialized();
            var townId = ResolveTownId(vendor);
            if (townId == 0) return;

            var state = GetTownState(townId);
            if (state == null) return;

            var wcids = new List<uint>();
            lock (state.SyncRoot)
            {
                foreach (var kvp in state.Ledgers)
                {
                    if (kvp.Key.vendorGuid == vendor.Guid.Full && kvp.Value.StockQty > 0)
                        wcids.Add(kvp.Key.itemWcid);
                }
            }

            foreach (var wcid in wcids)
                vendor.EnsureBoughtBackDefaultListing(wcid);
        }

        /// <summary>
        /// Atomically validates and commits a player purchase from a vendor without nested town locks.
        /// Handles finite stock deduction, 1:1 Trade Note Clearinghouse (Parchment + Ink + reserve),
        /// Scrivener/Spell-Service physical reagent draw, and Alt-Currency 250k revenue routing.
        /// </summary>
        public static bool TryExecuteVendorPurchase(
            Vendor vendor,
            List<WorldObject> defaultItems,
            List<WorldObject> uniqueItems,
            uint totalPrice,
            out string error)
        {
            EnsureInitialized();
            error = null;

            if (vendor == null)
            {
                error = "Vendor unavailable.";
                return false;
            }

            if (IsDisabledVendorWcid(vendor.WeenieClassId))
            {
                error = "This vendor is disabled in physical economy mode.";
                return false;
            }

            var seenUniqueGuids = new HashSet<uint>();
            foreach (var item in uniqueItems)
            {
                if (!seenUniqueGuids.Add(item.Guid.Full))
                {
                    error = "Duplicate unique item in purchase request.";
                    return false;
                }
            }

            foreach (var item in defaultItems.Concat(uniqueItems))
            {
                if (item.WeenieType == WeenieType.Coin || item.WeenieClassId == PyrealWcid)
                {
                    error = "Pyreal coin listings are disabled in physical economy mode.";
                    return false;
                }
            }

            var townId = ResolveTownId(vendor);
            if (townId == 0)
            {
                // Exempt indoor dungeon vendor: token & dungeon rules preserved untouched
                return true;
            }

            var state = GetTownState(townId);
            if (state == null)
            {
                error = "Town economy state unavailable.";
                return false;
            }

            var ledgerSnapshots = new List<TownVendorLedger>();
            var warehouseSnapshots = new List<TownWarehouseStock>();
            TownControl controlSnapshot = null;

            if (vendor.AlternateCurrency.HasValue && vendor.AlternateCurrency.Value == TradeNote250kWcid)
            {
                var pyrealEquiv = (long)totalPrice * 250_000L;

                lock (_crossTownClearinghouseLock)
                {
                    if (pyrealEquiv > 0)
                    {
                        var totalBacked = GetTotalBackedClearinghouseReserveLocked();
                        if (totalBacked < pyrealEquiv)
                        {
                            error = "Clearinghouse suspended: insufficient Trade Note (250,000) backing reserve.";
                            return false;
                        }
                    }

                    lock (state.SyncRoot)
                    {
                        if (!TryReserveAndApplyPurchaseItemsLocked(state, vendor, defaultItems, ledgerSnapshots, warehouseSnapshots, out error))
                            return false;
                    }

                    long settledFromOthers = 0;
                    if (pyrealEquiv > 0)
                        SettleFromClearinghouseReserveExcludingTownLocked(townId, pyrealEquiv, out settledFromOthers, out _);

                    lock (state.SyncRoot)
                    {
                        var now = DateTime.UtcNow;
                        state.Control.TreasuryPyreals += settledFromOthers;
                        if (settledFromOthers > 0)
                            RecoverInsolvencyOnSpendableInflowLocked(state, now);
                        else
                            state.Control.LastDeliveryUtc = now;
                        state.Control.UpdatedUtc = now;
                        controlSnapshot = CloneControl(state.Control);
                    }
                }
            }
            else
            {
                lock (state.SyncRoot)
                {
                    if (!TryReserveAndApplyPurchaseItemsLocked(state, vendor, defaultItems, ledgerSnapshots, warehouseSnapshots, out error))
                        return false;

                    // Phase 3: Revenue & clearinghouse accounting
                    if (vendor.AlternateCurrency == null)
                    {
                        long promissoryFaceValue = 0;
                        foreach (var item in defaultItems)
                        {
                            if (item.ItemType == ItemType.PromissoryNote)
                            {
                                var unitVal = item.StackUnitValue ?? GetTradeNoteDenomination(item.WeenieClassId);
                                promissoryFaceValue += unitVal * Math.Max(1, item.StackSize ?? 1);
                            }
                        }

                        var now = DateTime.UtcNow;
                        state.Control.TreasuryPyreals += totalPrice;
                        if (promissoryFaceValue > 0)
                            state.Control.ClearinghouseReservePyreals += promissoryFaceValue;
                        if (totalPrice > promissoryFaceValue)
                            RecoverInsolvencyOnSpendableInflowLocked(state, now);
                        else
                            state.Control.LastDeliveryUtc = now;
                        state.Control.UpdatedUtc = now;
                        controlSnapshot = CloneControl(state.Control);
                    }
                    // Else: non-pyreal dungeon/society tokens remain 100% untouched.
                }
            }

            if (controlSnapshot != null) PersistTownControl(controlSnapshot);
            foreach (var l in ledgerSnapshots) PersistVendorLedger(l);
            foreach (var w in warehouseSnapshots) PersistWarehouseStock(w);

            return true;
        }

        private static bool TryReserveAndApplyPurchaseItemsLocked(
            TownRuntimeState state,
            Vendor vendor,
            List<WorldObject> defaultItems,
            List<TownVendorLedger> ledgerSnapshots,
            List<TownWarehouseStock> warehouseSnapshots,
            out string error)
        {
            error = null;
            var ledgerDeltas = new Dictionary<(uint vendorGuid, uint wcid), int>();
            var warehouseDeltas = new Dictionary<(string commodityId, int gradeBps, bool poweredReefer), int>();

            foreach (var item in defaultItems)
            {
                var qty = Math.Max(1, item.StackSize ?? 1);

                if (item.ItemType == ItemType.PromissoryNote)
                {
                    if (!TryReserveSupplyLocked(state, vendor.Guid.Full, new[] { ParchmentWcid }, ParchmentCommodities, qty, ledgerDeltas, warehouseDeltas))
                    {
                        error = "Out of parchment for Trade Note issuance.";
                        return false;
                    }
                    if (!TryReserveSupplyLocked(state, vendor.Guid.Full, InkWcids, InkCommodities, qty, ledgerDeltas, warehouseDeltas))
                    {
                        error = "Out of ink for Trade Note issuance.";
                        return false;
                    }
                }
                else if (item.GetProperty(PropertyBool.VendorService) == true)
                {
                    var spell = TryResolveSpellSafe(item.SpellDID ?? 0);
                    if (!TryReserveSpellServiceReagentsLocked(state, vendor.Guid.Full, spell, qty, ledgerDeltas, warehouseDeltas))
                    {
                        error = "Out of reagents";
                        return false;
                    }
                }
                else if (item.WeenieType == WeenieType.Scroll)
                {
                    var availableDirect = GetProjectedLedgerQtyLocked(state, vendor.Guid.Full, item.WeenieClassId, ledgerDeltas);
                    if (availableDirect >= qty)
                    {
                        AddDelta(ledgerDeltas, (vendor.Guid.Full, item.WeenieClassId), -qty);
                    }
                    else
                    {
                        var spell = TryResolveSpellSafe(item.SpellDID ?? 0);
                        if (!TryReserveScrollReagentsLocked(state, vendor.Guid.Full, spell, qty, ledgerDeltas, warehouseDeltas))
                        {
                            error = "Out of reagents";
                            return false;
                        }
                    }
                }
                else
                {
                    var available = GetProjectedLedgerQtyLocked(state, vendor.Guid.Full, item.WeenieClassId, ledgerDeltas);
                    if (available < qty)
                    {
                        error = $"{vendor.Name} is out of stock for {item.Name}.";
                        return false;
                    }
                    AddDelta(ledgerDeltas, (vendor.Guid.Full, item.WeenieClassId), -qty);
                }
            }

            foreach (var kvp in ledgerDeltas)
            {
                var ledger = GetOrCreateLedgerLocked(state, kvp.Key.vendorGuid, kvp.Key.wcid);
                ledger.StockQty = Math.Max(0, ledger.StockQty + kvp.Value);
                ledgerSnapshots.Add(CloneLedger(ledger));
            }

            foreach (var kvp in warehouseDeltas)
            {
                if (state.Warehouses.TryGetValue(kvp.Key, out var wh))
                {
                    wh.Qty = Math.Max(0, wh.Qty + kvp.Value);
                    warehouseSnapshots.Add(CloneWarehouse(wh));
                }
            }

            return true;
        }

        /// <summary>
        /// Direct reagent check/draw helper for unit tests and Spell-Service/Scrivener calls.
        /// </summary>
        public static bool TryConsumeSpellReagents(uint townId, uint vendorGuid, Spell spell, bool isScroll, int count, out string error)
        {
            var state = GetTownState(townId);
            if (state == null)
            {
                error = "Town economy state unavailable.";
                return false;
            }

            var ledgerSnapshots = new List<TownVendorLedger>();
            var warehouseSnapshots = new List<TownWarehouseStock>();

            lock (state.SyncRoot)
            {
                var ledgerDeltas = new Dictionary<(uint vendorGuid, uint wcid), int>();
                var warehouseDeltas = new Dictionary<(string commodityId, int gradeBps, bool poweredReefer), int>();

                var ok = isScroll
                    ? TryReserveScrollReagentsLocked(state, vendorGuid, spell, count, ledgerDeltas, warehouseDeltas)
                    : TryReserveSpellServiceReagentsLocked(state, vendorGuid, spell, count, ledgerDeltas, warehouseDeltas);

                if (!ok)
                {
                    error = "Out of reagents";
                    return false;
                }

                foreach (var kvp in ledgerDeltas)
                {
                    var ledger = GetOrCreateLedgerLocked(state, kvp.Key.vendorGuid, kvp.Key.wcid);
                    ledger.StockQty = Math.Max(0, ledger.StockQty + kvp.Value);
                    ledgerSnapshots.Add(CloneLedger(ledger));
                }

                foreach (var kvp in warehouseDeltas)
                {
                    if (state.Warehouses.TryGetValue(kvp.Key, out var wh))
                    {
                        wh.Qty = Math.Max(0, wh.Qty + kvp.Value);
                        warehouseSnapshots.Add(CloneWarehouse(wh));
                    }
                }
            }

            foreach (var l in ledgerSnapshots) PersistVendorLedger(l);
            foreach (var w in warehouseSnapshots) PersistWarehouseStock(w);
            error = null;
            return true;
        }

        /// <summary>
        /// Atomically validates Town Till coverage (ring-fencing ClearinghouseReservePyreals) and executes vendor buyback.
        /// Refuses buybacks if Town Treasury Till is 0, payoutCoinAmount <= 0, or spendable till < regular payout.
        /// </summary>
        public static bool TryExecuteVendorSellToTown(
            Vendor vendor,
            Dictionary<uint, WorldObject> sellList,
            int payoutCoinAmount,
            out string error)
        {
            EnsureInitialized();
            error = null;

            if (vendor == null)
            {
                error = "Vendor unavailable.";
                return false;
            }

            if (IsDisabledVendorWcid(vendor.WeenieClassId))
            {
                error = "This vendor is disabled in physical economy mode.";
                return false;
            }

            var townId = ResolveTownId(vendor);
            if (townId == 0)
                return true; // exempt dungeon vendor

            if (payoutCoinAmount <= 0)
            {
                error = "Vendor buyback payout is zero under current town tariffs.";
                return false;
            }

            var state = GetTownState(townId);
            if (state == null)
            {
                error = "Town economy state unavailable.";
                return false;
            }

            long redeemedNoteFaceValue = 0;
            long rawNotePayout = 0;
            foreach (var item in sellList.Values)
            {
                if (item.ItemType == ItemType.PromissoryNote)
                {
                    var unitVal = item.StackUnitValue ?? GetTradeNoteDenomination(item.WeenieClassId);
                    var face = unitVal * Math.Max(1, item.StackSize ?? 1);
                    redeemedNoteFaceValue += face;
                    rawNotePayout += Math.Max(1, item.Value ?? (int)Math.Min(int.MaxValue, face));
                }
            }

            var hasNotes = redeemedNoteFaceValue > 0;
            var notePayout = hasNotes ? Math.Min(payoutCoinAmount, rawNotePayout) : 0L;
            var effectiveNoteFace = hasNotes ? Math.Min(notePayout, redeemedNoteFaceValue) : 0L;
            var regularPayout = Math.Max(0L, payoutCoinAmount - notePayout);

            TownControl controlSnapshot = null;
            var ledgerSnapshots = new List<TownVendorLedger>();
            var boughtBackStackables = new List<WorldObject>();

            if (!hasNotes)
            {
                lock (state.SyncRoot)
                {
                    if (state.Control.State is "CONTESTED_HOLD" or "STARVING")
                    {
                        error = "Town treasury is frozen in siege escrow.";
                        return false;
                    }
                    if (state.TownTillCapPyreals > 0 && payoutCoinAmount > state.TownTillCapPyreals)
                    {
                        error = $"Vendor buyback exceeds town till cap ({state.TownTillCapPyreals:N0}p).";
                        return false;
                    }
                    var spendable = Math.Max(0L, state.Control.TreasuryPyreals - state.Control.ClearinghouseReservePyreals);
                    if (spendable <= 0 || spendable < payoutCoinAmount)
                    {
                        error = "Town treasury till cannot cover this sale.";
                        return false;
                    }

                    state.Control.TreasuryPyreals -= payoutCoinAmount;
                    state.Control.UpdatedUtc = DateTime.UtcNow;

                    CreditSoldStackablesLocked(state, vendor, sellList, ledgerSnapshots, boughtBackStackables);
                    controlSnapshot = CloneControl(state.Control);
                }
            }
            else
            {
                lock (_crossTownClearinghouseLock)
                {
                    long crossTownNeeded = 0;
                    long minRequiredReimbursement = 0;

                    lock (state.SyncRoot)
                    {
                        if (regularPayout > 0 && state.Control.State is "CONTESTED_HOLD" or "STARVING")
                        {
                            error = "Town treasury is frozen in siege escrow.";
                            return false;
                        }
                        if (state.TownTillCapPyreals > 0 && regularPayout > state.TownTillCapPyreals)
                        {
                            error = $"Vendor buyback exceeds town till cap ({state.TownTillCapPyreals:N0}p).";
                            return false;
                        }
                        var spendable = Math.Max(0L, state.Control.TreasuryPyreals - state.Control.ClearinghouseReservePyreals);
                        if (state.Control.TreasuryPyreals <= 0 || state.Control.TreasuryPyreals < payoutCoinAmount || spendable < regularPayout)
                        {
                            error = "Clearinghouse suspended: town treasury depleted.";
                            return false;
                        }

                        var localReserve = Math.Min(effectiveNoteFace, Math.Min(state.Control.ClearinghouseReservePyreals, state.Control.TreasuryPyreals));
                        crossTownNeeded = effectiveNoteFace - localReserve;
                        var unreimbursedIfZero = Math.Max(0L, notePayout - localReserve);
                        minRequiredReimbursement = Math.Max(0L, unreimbursedIfZero - (spendable - regularPayout));
                    }

                    long availCrossTown = 0;
                    if (crossTownNeeded > 0 && minRequiredReimbursement > 0)
                    {
                        availCrossTown = GetAvailableCrossTownBackingLocked(townId);
                        if (availCrossTown < minRequiredReimbursement)
                        {
                            error = "Clearinghouse suspended: town treasury depleted.";
                            return false;
                        }
                    }

                    long actualCrossTownNeeded = 0;
                    lock (state.SyncRoot)
                    {
                        if (state.TownTillCapPyreals > 0 && regularPayout > state.TownTillCapPyreals)
                        {
                            error = $"Vendor buyback exceeds town till cap ({state.TownTillCapPyreals:N0}p).";
                            return false;
                        }
                        var spendable = Math.Max(0L, state.Control.TreasuryPyreals - state.Control.ClearinghouseReservePyreals);
                        if (state.Control.TreasuryPyreals <= 0 || state.Control.TreasuryPyreals < payoutCoinAmount || spendable < regularPayout)
                        {
                            error = "Clearinghouse suspended: town treasury depleted.";
                            return false;
                        }

                        var localReserve = Math.Min(effectiveNoteFace, Math.Min(state.Control.ClearinghouseReservePyreals, state.Control.TreasuryPyreals));
                        actualCrossTownNeeded = effectiveNoteFace - localReserve;
                        var unreimbursedIfZero = Math.Max(0L, notePayout - localReserve);
                        if (unreimbursedIfZero > (spendable - regularPayout) + availCrossTown)
                        {
                            error = "Clearinghouse suspended: town treasury depleted.";
                            return false;
                        }

                        state.Control.TreasuryPyreals -= payoutCoinAmount;
                        state.Control.ClearinghouseReservePyreals -= localReserve;
                        state.Control.UpdatedUtc = DateTime.UtcNow;

                        CreditSoldStackablesLocked(state, vendor, sellList, ledgerSnapshots, boughtBackStackables);
                        controlSnapshot = CloneControl(state.Control);
                    }

                    if (actualCrossTownNeeded > 0)
                    {
                        var reimbursed = SettleCrossTownRedemptionExcludingTownLocked(townId, actualCrossTownNeeded);
                        if (reimbursed > 0)
                        {
                            lock (state.SyncRoot)
                            {
                                state.Control.TreasuryPyreals += reimbursed;
                                state.Control.UpdatedUtc = DateTime.UtcNow;
                                controlSnapshot = CloneControl(state.Control);
                            }
                        }
                    }
                }
            }

            foreach (var sb in boughtBackStackables)
                vendor.EnsureBoughtBackDefaultListing(sb.WeenieClassId, sb);

            if (controlSnapshot != null) PersistTownControl(controlSnapshot);
            foreach (var l in ledgerSnapshots) PersistVendorLedger(l);
            return true;
        }

        private static void CreditSoldStackablesLocked(
            TownRuntimeState state,
            Vendor vendor,
            Dictionary<uint, WorldObject> sellList,
            List<TownVendorLedger> ledgerSnapshots,
            List<WorldObject> boughtBackStackables)
        {
            foreach (var item in sellList.Values)
            {
                if (item.ItemType == ItemType.PromissoryNote)
                    continue;

                if (item.GetProperty(PropertyBool.DestroyOnSell) == true || item.Attuned == AttunedStatus.Attuned)
                    continue;

                // Stackables / non-unique items credit into town_vendor_ledger stock
                if (item.MaxStackSize != null || item.MaxStructure != null)
                {
                    var ledger = GetOrCreateLedgerLocked(state, vendor.Guid.Full, item.WeenieClassId);
                    ledger.StockQty += Math.Max(1, item.StackSize ?? 1);
                    ledgerSnapshots.Add(CloneLedger(ledger));
                    boughtBackStackables.Add(item);
                }
            }
        }

        /// <summary>
        /// Routes 100% of Slumlord house purchase & maintenance pyreal/Trade-Note rent
        /// into the controlling Town Treasury without inventing unbacked pyreals.
        /// </summary>
        public static long RecordSlumlordPayment(SlumLord slumlord, IReadOnlyList<(uint WeenieClassId, ItemType? ItemType, long UnitValue, int ConsumeCount)> items, string paymentKind)
        {
            if (slumlord == null || items == null || items.Count == 0)
                return 0;

            EnsureInitialized();
            var townId = ResolveTownId(slumlord);
            if (townId == 0)
                return 0;

            long coinPyreals = 0;
            long notePyreals = 0;

            foreach (var entry in items)
            {
                if (entry.ConsumeCount <= 0) continue;

                if (entry.WeenieClassId == PyrealWcid)
                {
                    coinPyreals += entry.ConsumeCount;
                }
                else if (entry.ItemType == ItemType.PromissoryNote || IsTradeNoteWcid(entry.WeenieClassId))
                {
                    var unitVal = entry.UnitValue > 0 ? entry.UnitValue : GetTradeNoteDenomination(entry.WeenieClassId);
                    notePyreals += unitVal * entry.ConsumeCount;
                }
            }

            if (coinPyreals + notePyreals <= 0)
                return 0;

            var state = GetTownState(townId);
            if (state == null)
                return 0;

            TownControl snap;
            long creditedTotal;

            if (notePyreals > 0)
            {
                lock (_crossTownClearinghouseLock)
                {
                    SettleFromClearinghouseReserveExcludingTownLocked(townId, notePyreals, out var crossTownSettled, out var localReserveCleared);
                    creditedTotal = coinPyreals + crossTownSettled + localReserveCleared;

                    lock (state.SyncRoot)
                    {
                        var now = DateTime.UtcNow;
                        state.Control.TreasuryPyreals += coinPyreals + crossTownSettled;
                        if (creditedTotal > 0)
                            RecoverInsolvencyOnSpendableInflowLocked(state, now);
                        else
                            state.Control.LastDeliveryUtc = now;
                        state.Control.UpdatedUtc = now;
                        snap = CloneControl(state.Control);
                    }
                }
            }
            else
            {
                creditedTotal = coinPyreals;
                lock (state.SyncRoot)
                {
                    var now = DateTime.UtcNow;
                    state.Control.TreasuryPyreals += coinPyreals;
                    if (coinPyreals > 0)
                        RecoverInsolvencyOnSpendableInflowLocked(state, now);
                    else
                        state.Control.LastDeliveryUtc = now;
                    state.Control.UpdatedUtc = now;
                    snap = CloneControl(state.Control);
                }
            }

            PersistTownControl(snap);
            return creditedTotal;
        }

        public static List<(uint WeenieClassId, ItemType? ItemType, long UnitValue, int ConsumeCount)> SnapshotConsumeItems(
            Player player,
            IEnumerable<ACE.Server.Entity.WorldObjectInfo<int>> consumeItems)
        {
            var result = new List<(uint, ItemType?, long, int)>();
            if (player == null || consumeItems == null)
                return result;

            foreach (var ci in consumeItems)
            {
                var wo = ci.TryGetWorldObject() ?? player.FindObject(ci.Guid.Full, Player.SearchLocations.MyInventory);
                if (wo == null) continue;
                var unitVal = wo.StackUnitValue ?? (wo.IsTradeNote ? GetTradeNoteDenomination(wo.WeenieClassId) : 1L);
                result.Add((wo.WeenieClassId, wo.ItemType, unitVal, ci.Value));
            }
            return result;
        }

        /// <summary>
        /// Checks whether an EmoteCategory.Give set is a repeatable (Quest == null) coin/Trade Note emitter.
        /// </summary>
        public static bool IsRepeatableCoinEmote(PropertiesEmote emoteSet, out uint rewardWcid, out int rewardAmount)
        {
            rewardWcid = 0;
            rewardAmount = 0;

            if (emoteSet == null || !string.IsNullOrEmpty(emoteSet.Quest))
                return false;

            if (emoteSet.PropertiesEmoteAction == null)
                return false;

            foreach (var action in emoteSet.PropertiesEmoteAction)
            {
                if ((EmoteType)action.Type == EmoteType.Give && action.WeenieClassId.HasValue && IsCoinOrTradeNoteWcid(action.WeenieClassId.Value))
                {
                    rewardWcid = action.WeenieClassId.Value;
                    rewardAmount = Math.Max(1, action.StackSize ?? 1);
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Non-mutating pre-check for repeatable Trophy Collector turn-ins before removing 1 item from player inventory.
        /// </summary>
        public static bool CanHandleTrophyTurnIn(WorldObject npc, WorldObject itemToGive, out string feedback)
            => CanHandleTrophyTurnIn(npc, itemToGive, out feedback, out _);

        public static bool CanHandleTrophyTurnIn(WorldObject npc, WorldObject itemToGive, out string feedback, out long expectedPayout)
        {
            EnsureInitialized();
            expectedPayout = 0;

            if (npc == null || itemToGive == null)
            {
                feedback = "Invalid procurement turn-in.";
                return false;
            }

            var townId = ResolveTownId(npc);
            if (townId == 0)
            {
                feedback = $"{npc.Name} is outside any town's procurement desk and cannot mint pyreals.";
                return false;
            }

            var state = GetTownState(townId);
            if (state == null)
            {
                feedback = "Town procurement desk unavailable.";
                return false;
            }

            lock (state.SyncRoot)
            {
                if (state.Control.State is "CONTESTED_HOLD" or "STARVING")
                {
                    feedback = $"Town procurement desk in {state.Control.Name} is frozen while under siege.";
                    return false;
                }
                if (!state.Bounties.TryGetValue(itemToGive.WeenieClassId, out var bounty) || bounty.RemainingQty <= 0)
                {
                    feedback = $"{npc.Name} has no active Monarch procurement bounty for {itemToGive.Name}.";
                    return false;
                }

                var spendable = Math.Max(0L, state.Control.TreasuryPyreals - state.Control.ClearinghouseReservePyreals);
                if (spendable <= 0 || spendable < bounty.RewardPyreals)
                {
                    feedback = $"Town procurement desk in {state.Control.Name} lacks Treasury funds ({bounty.RewardPyreals:N0}p needed).";
                    return false;
                }

                expectedPayout = bounty.RewardPyreals;
                feedback = null;
                return true;
            }
        }

        public static bool RefundTrophyTurnIn(WorldObject npc, uint itemWcid, long payoutPyreals, int count = 1)
        {
            if (npc == null || itemWcid == 0 || payoutPyreals < 0 || count <= 0)
                return false;

            var townId = ResolveTownId(npc);
            if (townId == 0)
                return false;

            var state = GetTownState(townId);
            if (state == null)
                return false;

            TownControl ctrlSnap;
            TownWarehouseStock whSnap = null;
            MonarchOrder orderSnap = null;
            var now = DateTime.UtcNow;

            lock (state.SyncRoot)
            {
                state.Control.TreasuryPyreals += payoutPyreals;
                state.Control.UpdatedUtc = now;

                string commodityId = $"trophy_{itemWcid}";
                if (state.Bounties.TryGetValue(itemWcid, out var activeBounty))
                {
                    activeBounty.RemainingQty += count;
                    commodityId = activeBounty.CommodityId;
                    if (activeBounty.OrderId != 0 && monarchOrders.TryGetValue(activeBounty.OrderId, out var ord))
                    {
                        var updated = CloneMonarchOrder(ord);
                        updated.RemainingQty += count;
                        updated.Status = "Open";
                        updated.UpdatedUtc = now;
                        monarchOrders[updated.OrderId] = CloneMonarchOrder(updated);
                        orderSnap = updated;
                    }
                }
                else
                {
                    var matchingOrder = monarchOrders.Values
                        .Where(o => o.TownId == townId && o.ItemWcid == itemWcid &&
                                    string.Equals(o.OrderType, "ProcurementBounty", StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(o => o.UpdatedUtc)
                        .FirstOrDefault();
                    if (matchingOrder != null)
                    {
                        commodityId = string.IsNullOrWhiteSpace(matchingOrder.CommodityId) ? commodityId : matchingOrder.CommodityId;
                        var restoredOrder = CloneMonarchOrder(matchingOrder);
                        restoredOrder.RemainingQty += count;
                        restoredOrder.Status = "Open";
                        restoredOrder.UpdatedUtc = now;
                        monarchOrders[restoredOrder.OrderId] = CloneMonarchOrder(restoredOrder);
                        orderSnap = restoredOrder;

                        state.Bounties[itemWcid] = new ProcurementBounty
                        {
                            OrderId = restoredOrder.OrderId,
                            MonarchId = restoredOrder.MonarchId,
                            TownId = townId,
                            ItemWcid = itemWcid,
                            CommodityId = commodityId,
                            RewardPyreals = Math.Max(0L, restoredOrder.RewardPyreals),
                            TargetQty = Math.Max(restoredOrder.TargetQty, restoredOrder.RemainingQty),
                            RemainingQty = restoredOrder.RemainingQty,
                            CreatedUtc = restoredOrder.CreatedUtc,
                        };
                    }
                }

                var key = (commodityId, 10000, false);
                if (state.Warehouses.TryGetValue(key, out var wh))
                {
                    wh.Qty = Math.Max(0, wh.Qty - count);
                    whSnap = CloneWarehouse(wh);
                }

                ctrlSnap = CloneControl(state.Control);
            }

            PersistTownControl(ctrlSnap);
            if (whSnap != null) PersistWarehouseStock(whSnap);
            if (orderSnap != null) PersistMonarchOrder(orderSnap);
            return true;
        }

        public static bool IsProcurementDeskNpc(WorldObject target)
        {
            if (target is not Creature || target is Player || target is Vendor)
                return false;

            if (!string.IsNullOrWhiteSpace(target.Name) &&
                target.Name.Contains("Collector", StringComparison.OrdinalIgnoreCase))
                return true;

            if (DatabaseManager.World != null && ConfigManager.Config != null)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(target.WeenieClassName) &&
                        target.WeenieClassName.Contains("collector", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch { }
            }

            var giveEmotes = target.Biota?.PropertiesEmote;
            if (giveEmotes != null)
            {
                foreach (var em in giveEmotes)
                {
                    if (em != null && em.Category == EmoteCategory.Give && IsRepeatableCoinEmote(em, out _, out _))
                        return true;
                }
            }

            return false;
        }

        public static bool HasActiveProcurementBounty(WorldObject npc, uint itemWcid)
        {
            if (npc == null || itemWcid == 0)
                return false;

            EnsureInitialized();
            var townId = ResolveTownId(npc);
            if (townId == 0)
                return false;

            var state = GetTownState(townId);
            if (state == null)
                return false;

            lock (state.SyncRoot)
            {
                return state.Bounties.TryGetValue(itemWcid, out var bounty) && bounty.RemainingQty > 0;
            }
        }

        /// <summary>
        /// Converts repeatable Trophy Collectors into Monarch-funded Town Procurement Desks.
        /// Pays from spendable Town Treasury Till (preserving ClearinghouseReservePyreals) and deposits
        /// exactly the turned-in unit count (default 1, never full stack) into town_warehouse_stock.
        /// </summary>
        public static bool TryHandleTrophyTurnIn(
            WorldObject npc,
            WorldObject itemToGive,
            out long payoutPyreals,
            out string feedback,
            int turnedInCount = 1)
            => TryHandleTrophyTurnInForPlayer(npc, itemToGive, 0u, out payoutPyreals, out feedback, turnedInCount);

        public static bool TryHandleTrophyTurnInForPlayer(
            WorldObject npc,
            WorldObject itemToGive,
            uint claimedByGuid,
            out long payoutPyreals,
            out string feedback,
            int turnedInCount = 1)
        {
            EnsureInitialized();
            payoutPyreals = 0;

            if (npc == null || itemToGive == null)
            {
                feedback = "Invalid procurement turn-in.";
                return false;
            }

            var townId = ResolveTownId(npc);
            if (townId == 0)
            {
                feedback = $"{npc.Name} is outside any town's procurement desk and cannot mint pyreals.";
                return false;
            }

            var state = GetTownState(townId);
            if (state == null)
            {
                feedback = "Town procurement desk unavailable.";
                return false;
            }

            var acceptedQty = Math.Clamp(turnedInCount, 1, 1);
            TownControl ctrlSnap;
            TownWarehouseStock whSnap;
            MonarchOrder orderSnap = null;
            var now = DateTime.UtcNow;

            lock (state.SyncRoot)
            {
                if (state.Control.State is "CONTESTED_HOLD" or "STARVING")
                {
                    feedback = $"Town procurement desk in {state.Control.Name} is frozen while under siege.";
                    return false;
                }
                if (!state.Bounties.TryGetValue(itemToGive.WeenieClassId, out var bounty) || bounty.RemainingQty <= 0)
                {
                    feedback = $"{npc.Name} has no active Monarch procurement bounty for {itemToGive.Name}.";
                    return false;
                }

                var spendable = Math.Max(0L, state.Control.TreasuryPyreals - state.Control.ClearinghouseReservePyreals);
                if (spendable <= 0 || spendable < bounty.RewardPyreals)
                {
                    feedback = $"Town procurement desk in {state.Control.Name} lacks Treasury funds ({bounty.RewardPyreals:N0}p needed).";
                    return false;
                }

                state.Control.TreasuryPyreals -= bounty.RewardPyreals;
                state.Control.UpdatedUtc = now;
                bounty.RemainingQty = Math.Max(0, bounty.RemainingQty - 1);
                payoutPyreals = bounty.RewardPyreals;

                if (bounty.OrderId != 0)
                {
                    orderSnap = new MonarchOrder
                    {
                        OrderId = bounty.OrderId,
                        MonarchId = bounty.MonarchId != 0 ? bounty.MonarchId : state.Control.OwnerMonarchId,
                        TownId = townId,
                        OrderType = "ProcurementBounty",
                        ItemWcid = bounty.ItemWcid,
                        CommodityId = bounty.CommodityId,
                        TargetQty = Math.Max(bounty.TargetQty, bounty.RemainingQty + 1),
                        RemainingQty = bounty.RemainingQty,
                        RewardPyreals = Math.Max(0L, bounty.RewardPyreals),
                        ClaimedByGuid = claimedByGuid != 0 ? claimedByGuid : npc.Guid.Full,
                        Status = bounty.RemainingQty <= 0 ? "Fulfilled" : "Open",
                        CreatedUtc = bounty.CreatedUtc,
                        UpdatedUtc = now,
                    };
                    monarchOrders[orderSnap.OrderId] = CloneMonarchOrder(orderSnap);
                }

                if (bounty.RemainingQty <= 0)
                    state.Bounties.Remove(itemToGive.WeenieClassId);

                var key = (bounty.CommodityId, 10000, false);
                if (!state.Warehouses.TryGetValue(key, out var wh))
                {
                    wh = new TownWarehouseStock
                    {
                        TownId = townId,
                        CommodityId = bounty.CommodityId,
                        GradeBps = 10000,
                        Qty = 0,
                        FreshnessPct = 100.0f,
                        PoweredReefer = false,
                    };
                    state.Warehouses[key] = wh;
                }
                wh.Qty += acceptedQty;

                ctrlSnap = CloneControl(state.Control);
                whSnap = CloneWarehouse(wh);
                feedback = $"{npc.Name} accepts {itemToGive.Name} into {state.Control.Name}'s warehouse and pays {payoutPyreals:N0} pyreals from the Town Till.";
            }

            PersistTownControl(ctrlSnap);
            PersistWarehouseStock(whSnap);
            if (orderSnap != null)
                PersistMonarchOrder(orderSnap);
            return true;
        }

        public static byte MapOrderStatusByte(string status) => status?.Trim().ToLowerInvariant() switch
        {
            "open" => 0,
            "fulfilled" => 1,
            "cancelled" => 2,
            "expired" => 3,
            _ => 0,
        };

        public static EconomyMonarchOrderStateMsg BuildMonarchOrderStateMsg(MonarchOrder order, float valueF32 = 0f, ushort flags = 0)
        {
            if (order == null) return null;
            byte orderTypeByte = order.OrderType?.Trim().ToLowerInvariant() switch
            {
                "procurementbounty" => 1,
                "tariff" => 2,
                "tillcap" => 3,
                "diplomacy" => 4,
                _ => 1,
            };
            return new EconomyMonarchOrderStateMsg
            {
                OrderId = order.OrderId,
                MonarchId = order.MonarchId,
                TownId = order.TownId,
                OrderType = orderTypeByte,
                Status = MapOrderStatusByte(order.Status),
                Flags = flags,
                ClaimedByGuid = order.ClaimedByGuid,
                ItemWcid = order.ItemWcid,
                Quantity = (uint)Math.Max(0, order.RemainingQty),
                RewardPyreals = (ulong)Math.Max(0L, order.RewardPyreals),
                ValueF32 = valueF32,
            };
        }

        public static EconomyMonarchOrderStateMsg HandleMonarchOrderAction(Player player, EconomyMonarchOrder msg, out string error)
        {
            error = null;
            if (player == null || msg == null)
            {
                error = "Invalid monarch order request.";
                return null;
            }

            uint monarchId = TownCommands.ResolveEffectiveMonarchId(player);
            switch (msg.Action)
            {
                case 0: // Query
                {
                    if (msg.OrderId != 0 && monarchOrders.TryGetValue(msg.OrderId, out var exact))
                        return BuildMonarchOrderStateMsg(exact);
                    var first = GetOrders(msg.TownId != 0 ? msg.TownId : null).FirstOrDefault();
                    if (first != null)
                        return BuildMonarchOrderStateMsg(first);
                    return new EconomyMonarchOrderStateMsg
                    {
                        OrderId = 0,
                        MonarchId = monarchId,
                        TownId = msg.TownId,
                        OrderType = msg.OrderType,
                        Status = 0,
                    };
                }

                case 1: // CreateBounty
                {
                    if (!TownCommands.CanModifyTownPolicy(player, msg.TownId))
                    {
                        error = "Rejected: Only the owning Allegiance Monarch may post procurement bounties.";
                        return null;
                    }
                    if (msg.OrderId > MaxSafeJsUInt53)
                    {
                        error = $"OrderId exceeds safe 53-bit integer bound ({MaxSafeJsUInt53}).";
                        return null;
                    }
                    if (msg.ItemWcid == 0 || msg.Quantity == 0 || msg.RewardPyreals == 0)
                    {
                        error = "Bounty requires positive ItemWcid, Quantity, and RewardPyreals.";
                        return null;
                    }
                    long reward = (long)Math.Min((ulong)long.MaxValue, msg.RewardPyreals);
                    int qty = (int)Math.Min((uint)int.MaxValue, msg.Quantity);
                    var created = SetProcurementBountyOrder(msg.TownId, msg.ItemWcid, $"trophy_{msg.ItemWcid}", reward, qty, monarchId, msg.OrderId);
                    if (created == null)
                    {
                        error = $"Town {msg.TownId} not found.";
                        return null;
                    }
                    return BuildMonarchOrderStateMsg(created);
                }

                case 2: // CancelBounty
                {
                    if (!TownCommands.CanModifyTownPolicy(player, msg.TownId))
                    {
                        error = "Rejected: Only the owning Allegiance Monarch may cancel procurement bounties.";
                        return null;
                    }
                    if (!CancelMonarchOrder(msg.TownId, msg.OrderId, msg.ItemWcid, out var cancelled))
                    {
                        error = "Matching procurement bounty not found.";
                        return null;
                    }
                    return BuildMonarchOrderStateMsg(cancelled);
                }

                case 3: // SetTariff
                {
                    if (!TownCommands.CanModifyTownPolicy(player, msg.TownId))
                    {
                        error = "Rejected: Only the owning Allegiance Monarch may modify tariffs.";
                        return null;
                    }
                    var (curBuy, curSell) = GetTariffs(msg.TownId);
                    float nextBuy = (msg.Flags & 0x01) == 0 ? msg.ParamF32 : curBuy;
                    float nextSell = (msg.Flags & 0x01) != 0 ? msg.ParamF32 : curSell;
                    if (!float.IsFinite(nextBuy) || !float.IsFinite(nextSell))
                    {
                        error = "Tariff multiplier must be finite.";
                        return null;
                    }
                    SetTownTariffs(msg.TownId, nextBuy, nextSell);
                    var (actualBuy, actualSell) = GetTariffs(msg.TownId);
                    return new EconomyMonarchOrderStateMsg
                    {
                        OrderId = msg.OrderId,
                        MonarchId = monarchId,
                        TownId = msg.TownId,
                        OrderType = 2,
                        Status = 1,
                        Flags = msg.Flags,
                        ValueF32 = (msg.Flags & 0x01) != 0 ? actualSell : actualBuy,
                    };
                }

                case 4: // SetTillCap
                {
                    if (!TownCommands.CanModifyTownPolicy(player, msg.TownId))
                    {
                        error = "Rejected: Only the owning Allegiance Monarch may modify till caps.";
                        return null;
                    }
                    long cap = (long)Math.Min((ulong)long.MaxValue, msg.RewardPyreals);
                    SetTownTillCap(msg.TownId, cap);
                    return new EconomyMonarchOrderStateMsg
                    {
                        OrderId = msg.OrderId,
                        MonarchId = monarchId,
                        TownId = msg.TownId,
                        OrderType = 3,
                        Status = 1,
                        RewardPyreals = (ulong)GetTownTillCap(msg.TownId),
                    };
                }

                case 5: // SetDiplomacy
                {
                    if (!TownCommands.IsAllegianceMonarch(player))
                    {
                        error = "Rejected: Only an Allegiance Monarch may modify GuildRadarPolicy IFF diplomacy.";
                        return null;
                    }
                    if (msg.TargetGuid == 0)
                    {
                        error = "Target Monarch GUID required for diplomacy update.";
                        return null;
                    }
                    IffStanding standing = msg.Quantity switch
                    {
                        1 => IffStanding.Friendly,
                        2 => IffStanding.Neutral,
                        3 => IffStanding.Hostile,
                        _ => msg.OrderType switch
                        {
                            1 => IffStanding.Friendly,
                            2 => IffStanding.Neutral,
                            3 => IffStanding.Hostile,
                            _ => IffStanding.Neutral,
                        },
                    };
                    var policy = RadarIff.GetOrCreateMonarchPolicy(monarchId);
                    policy.SetStanding(msg.TargetGuid, standing);
                    SiegeManager.SyncMonarchRadarPolicies(monarchId);
                    return new EconomyMonarchOrderStateMsg
                    {
                        OrderId = msg.OrderId,
                        MonarchId = monarchId,
                        TownId = msg.TownId,
                        OrderType = 4,
                        Status = 1,
                        ClaimedByGuid = msg.TargetGuid,
                        Quantity = (uint)standing,
                    };
                }

                default:
                    error = $"Unsupported EconomyMonarchOrder action {msg.Action}.";
                    return null;
            }
        }

        // Caller MUST hold _crossTownClearinghouseLock and NO TownRuntimeState.SyncRoot.
        private static long GetTotalBackedClearinghouseReserveLocked()
        {
            long total = 0;
            foreach (var kvp in towns.OrderBy(k => k.Key))
            {
                lock (kvp.Value.SyncRoot)
                {
                    var backed = Math.Min(kvp.Value.Control.ClearinghouseReservePyreals, kvp.Value.Control.TreasuryPyreals);
                    if (backed > 0)
                        total += backed;
                }
            }
            return total;
        }

        // Caller MUST hold _crossTownClearinghouseLock and NO TownRuntimeState.SyncRoot.
        private static long GetAvailableCrossTownBackingLocked(uint excludingTownId)
        {
            long total = 0;
            foreach (var kvp in towns.OrderBy(k => k.Key))
            {
                if (kvp.Key == excludingTownId) continue;
                lock (kvp.Value.SyncRoot)
                {
                    var backed = Math.Min(kvp.Value.Control.ClearinghouseReservePyreals, kvp.Value.Control.TreasuryPyreals);
                    if (backed > 0)
                        total += backed;
                }
            }
            return total;
        }

        // Caller MUST hold _crossTownClearinghouseLock and NO TownRuntimeState.SyncRoot.
        // Never mints pyreals when totalReserve <= 0, and only decrements ClearinghouseReservePyreals by transferable.
        private static void SettleFromClearinghouseReserveExcludingTownLocked(
            uint receivingTownId,
            long needed,
            out long settledFromOthers,
            out long localCleared)
        {
            settledFromOthers = 0;
            localCleared = 0;
            if (needed <= 0) return;

            var remaining = needed;

            foreach (var kvp in towns.OrderBy(k => k.Key))
            {
                if (remaining <= 0) break;
                if (kvp.Key == receivingTownId) continue;

                var issuerState = kvp.Value;
                TownControl issuerSnap = null;
                lock (issuerState.SyncRoot)
                {
                    var availReserve = Math.Min(remaining, issuerState.Control.ClearinghouseReservePyreals);
                    if (availReserve > 0)
                    {
                        var transferable = Math.Min(availReserve, issuerState.Control.TreasuryPyreals);
                        if (transferable > 0)
                        {
                            issuerState.Control.ClearinghouseReservePyreals -= transferable;
                            issuerState.Control.TreasuryPyreals -= transferable;
                            issuerState.Control.UpdatedUtc = DateTime.UtcNow;
                            settledFromOthers += transferable;
                            remaining -= transferable;
                            issuerSnap = CloneControl(issuerState.Control);
                        }
                    }
                }
                if (issuerSnap != null) PersistTownControl(issuerSnap);
            }

            if (remaining > 0 && towns.TryGetValue(receivingTownId, out var selfState))
            {
                TownControl selfSnap = null;
                lock (selfState.SyncRoot)
                {
                    var localReserve = Math.Min(remaining, selfState.Control.ClearinghouseReservePyreals);
                    var backedLocal = Math.Min(localReserve, selfState.Control.TreasuryPyreals);
                    if (backedLocal > 0)
                    {
                        // Note was issued in this same town; its backing cash is already in selfState.TreasuryPyreals
                        selfState.Control.ClearinghouseReservePyreals -= backedLocal;
                        selfState.Control.UpdatedUtc = DateTime.UtcNow;
                        localCleared = backedLocal;
                        remaining -= backedLocal;
                        selfSnap = CloneControl(selfState.Control);
                    }
                }
                if (selfSnap != null) PersistTownControl(selfSnap);
            }
        }

        // Caller MUST hold _crossTownClearinghouseLock and NO TownRuntimeState.SyncRoot.
        // Only subtracts actual transferable pyreals from issuerState.ClearinghouseReservePyreals.
        private static long SettleCrossTownRedemptionExcludingTownLocked(uint redeemingTownId, long needed)
        {
            if (needed <= 0) return 0;
            long reimbursed = 0;
            var remaining = needed;

            foreach (var kvp in towns.OrderBy(k => k.Key))
            {
                if (remaining <= 0) break;
                if (kvp.Key == redeemingTownId) continue;

                var issuerState = kvp.Value;
                TownControl issuerSnap = null;
                lock (issuerState.SyncRoot)
                {
                    var availReserve = Math.Min(remaining, issuerState.Control.ClearinghouseReservePyreals);
                    if (availReserve > 0)
                    {
                        var transferable = Math.Min(availReserve, issuerState.Control.TreasuryPyreals);
                        if (transferable > 0)
                        {
                            issuerState.Control.ClearinghouseReservePyreals -= transferable;
                            issuerState.Control.TreasuryPyreals -= transferable;
                            issuerState.Control.UpdatedUtc = DateTime.UtcNow;
                            reimbursed += transferable;
                            remaining -= transferable;
                            issuerSnap = CloneControl(issuerState.Control);
                        }
                    }
                }
                if (issuerSnap != null) PersistTownControl(issuerSnap);
            }

            return reimbursed;
        }

        private static int CountTownSupplyLocked(TownRuntimeState state, uint vendorGuid, uint wcid, string[] commodities)
            => CountTownSupplyAnyLocked(state, vendorGuid, new[] { wcid }, commodities);

        private static int CountTownSupplyAnyLocked(TownRuntimeState state, uint vendorGuid, uint[] wcids, string[] commodities)
        {
            int total = 0;
            foreach (var wcid in wcids)
            {
                if (state.Ledgers.TryGetValue((vendorGuid, wcid), out var direct))
                    total += Math.Max(0, direct.StockQty);

                foreach (var kvp in state.Ledgers)
                {
                    if (kvp.Key.vendorGuid != vendorGuid && kvp.Key.itemWcid == wcid)
                        total += Math.Max(0, kvp.Value.StockQty);
                }
            }
            foreach (var wh in state.Warehouses.Values)
            {
                if (wh.Qty > 0 && commodities.Any(c => string.Equals(c, wh.CommodityId, StringComparison.OrdinalIgnoreCase)))
                    total += wh.Qty;
            }
            return total;
        }

        private static int CountScrollReagentsLocked(TownRuntimeState state, uint vendorGuid, Spell spell)
        {
            var parchment = CountTownSupplyLocked(state, vendorGuid, ParchmentWcid, ParchmentCommodities);
            var ink = CountTownSupplyAnyLocked(state, vendorGuid, InkWcids, InkCommodities);
            var scarab = CountTownSupplyAnyLocked(state, vendorGuid, ScarabWcids, ScarabCommodities);
            return Math.Min(parchment, Math.Min(ink, scarab));
        }

        private static int CountServiceReagentsLocked(TownRuntimeState state, uint vendorGuid, Spell spell)
        {
            var probeLedger = new Dictionary<(uint vendorGuid, uint wcid), int>();
            var probeWh = new Dictionary<(string commodityId, int gradeBps, bool poweredReefer), int>();
            if (!TryReserveSpellServiceReagentsLocked(state, vendorGuid, spell, 1, probeLedger, probeWh))
                return 0;

            long totalUnits = 0;
            foreach (var l in state.Ledgers.Values)
            {
                if (l.StockQty > 0) totalUnits += l.StockQty;
            }
            foreach (var w in state.Warehouses.Values)
            {
                if (w.Qty > 0) totalUnits += w.Qty;
            }

            int lo = 1;
            int hi = (int)Math.Clamp(totalUnits, 1L, 0xFFFFFFL);
            while (lo < hi)
            {
                int mid = lo + ((hi - lo + 1) / 2);
                probeLedger.Clear();
                probeWh.Clear();
                if (TryReserveSpellServiceReagentsLocked(state, vendorGuid, spell, mid, probeLedger, probeWh))
                    lo = mid;
                else
                    hi = mid - 1;
            }
            return lo;
        }

        private static bool TryReserveScrollReagentsLocked(
            TownRuntimeState state,
            uint vendorGuid,
            Spell spell,
            int qty,
            Dictionary<(uint vendorGuid, uint wcid), int> ledgerDeltas,
            Dictionary<(string commodityId, int gradeBps, bool poweredReefer), int> warehouseDeltas)
        {
            if (!TryReserveSupplyLocked(state, vendorGuid, new[] { ParchmentWcid }, ParchmentCommodities, qty, ledgerDeltas, warehouseDeltas))
                return false;
            if (!TryReserveSupplyLocked(state, vendorGuid, InkWcids, InkCommodities, qty, ledgerDeltas, warehouseDeltas))
                return false;

            var tierScarab = GetTierScarabWcids(spell);
            if (!TryReserveSupplyLocked(state, vendorGuid, tierScarab, ScarabCommodities, qty, ledgerDeltas, warehouseDeltas))
                return false;

            return true;
        }

        private static bool TryReserveSpellServiceReagentsLocked(
            TownRuntimeState state,
            uint vendorGuid,
            Spell spell,
            int qty,
            Dictionary<(uint vendorGuid, uint wcid), int> ledgerDeltas,
            Dictionary<(string commodityId, int gradeBps, bool poweredReefer), int> warehouseDeltas)
        {
            // When DatManager.PortalDat is loaded, try resolving exact Spell.Formula.Components
            // (do not gate on !spell.NotFound, since Spell.Formula only requires PortalDat _spellBase)
            if (DatManager.PortalDat != null && spell != null && spell.Formula?.Components != null && spell.Formula.Components.Count > 0)
            {
                var compWcids = new List<uint>();
                foreach (var compId in spell.Formula.Components)
                {
                    var wcid = TryGetComponentWcidSafe(compId);
                    if (wcid != 0)
                        compWcids.Add(wcid);
                }

                if (compWcids.Count > 0)
                {
                    bool allFound = true;
                    var tempLedger = new Dictionary<(uint, uint), int>(ledgerDeltas);
                    var tempWh = new Dictionary<(string, int, bool), int>(warehouseDeltas);
                    foreach (var wcid in compWcids)
                    {
                        var fallbackComms = CategorizeComponentCommodities(wcid);
                        if (!TryReserveSupplyLocked(state, vendorGuid, new[] { wcid }, fallbackComms, qty, tempLedger, tempWh))
                        {
                            allFound = false;
                            break;
                        }
                    }

                    if (allFound)
                    {
                        ledgerDeltas.Clear();
                        foreach (var kv in tempLedger) ledgerDeltas[kv.Key] = kv.Value;
                        warehouseDeltas.Clear();
                        foreach (var kv in tempWh) warehouseDeltas[kv.Key] = kv.Value;
                        return true;
                    }
                }
            }

            // Standard closed-loop service draw: Taper + Tier Scarab + Botanical Herb
            if (!TryReserveSupplyLocked(state, vendorGuid, TaperWcids, TaperCommodities, qty, ledgerDeltas, warehouseDeltas))
                return false;
            if (!TryReserveSupplyLocked(state, vendorGuid, GetTierScarabWcids(spell), ScarabCommodities, qty, ledgerDeltas, warehouseDeltas))
                return false;
            if (!TryReserveSupplyLocked(state, vendorGuid, HerbWcids, HerbCommodities, qty, ledgerDeltas, warehouseDeltas))
                return false;

            return true;
        }

        private static uint TryGetComponentWcidSafe(uint compId)
        {
            try
            {
                return Spell.GetComponentWCID(compId);
            }
            catch
            {
                return 0;
            }
        }

        private static Spell TryResolveSpellSafe(uint spellDid)
        {
            if (spellDid == 0 || DatManager.PortalDat?.SpellTable?.Spells == null)
                return null;

            try
            {
                return new Spell(spellDid, loadDB: DatabaseManager.World != null);
            }
            catch
            {
                try
                {
                    return new Spell(spellDid, loadDB: false);
                }
                catch
                {
                    return null;
                }
            }
        }

        private static uint[] GetTierScarabWcids(Spell spell)
        {
            uint level = 1;
            try
            {
                if (spell != null)
                {
                    if (!spell.NotFound)
                        level = Math.Max(1u, spell.Level);
                    else if (spell.Formula != null && spell.Formula.Level > 0)
                        level = Math.Max(1u, spell.Formula.Level);
                }
            }
            catch
            {
                level = 1;
            }

            uint preferred = level switch
            {
                1 => 686u,   // Copper
                2 => 688u,   // Silver
                3 => 687u,   // Gold
                4 => 690u,   // Pyreal
                5 => 8897u,  // Platinum
                _ => 7299u,  // Diamond
            };

            return new[] { preferred }.Concat(ScarabWcids.Where(w => w != preferred)).ToArray();
        }

        private static string[] CategorizeComponentCommodities(uint wcid)
        {
            if (TaperWcids.Contains(wcid)) return TaperCommodities;
            if (ScarabWcids.Contains(wcid)) return ScarabCommodities;
            if (HerbWcids.Contains(wcid)) return HerbCommodities;
            if (InkWcids.Contains(wcid)) return InkCommodities;
            if (wcid == ParchmentWcid) return ParchmentCommodities;
            return Array.Empty<string>();
        }

        private static bool TryReserveSupplyLocked(
            TownRuntimeState state,
            uint vendorGuid,
            uint[] candidateWcids,
            string[] candidateCommodities,
            int neededQty,
            Dictionary<(uint vendorGuid, uint wcid), int> ledgerDeltas,
            Dictionary<(string commodityId, int gradeBps, bool poweredReefer), int> warehouseDeltas)
        {
            int remaining = neededQty;

            // 1. Prefer vendor's own ledger first
            foreach (var wcid in candidateWcids)
            {
                if (remaining <= 0) break;
                var avail = GetProjectedLedgerQtyLocked(state, vendorGuid, wcid, ledgerDeltas);
                if (avail > 0)
                {
                    var take = Math.Min(remaining, avail);
                    AddDelta(ledgerDeltas, (vendorGuid, wcid), -take);
                    remaining -= take;
                }
            }

            // 2. Check town-wide vendor ledgers (e.g. local Archmage/Scribe reagent pool)
            if (remaining > 0)
            {
                foreach (var wcid in candidateWcids)
                {
                    if (remaining <= 0) break;
                    foreach (var kvp in state.Ledgers)
                    {
                        if (kvp.Key.vendorGuid == vendorGuid || kvp.Key.itemWcid != wcid) continue;
                        var avail = GetProjectedLedgerQtyLocked(state, kvp.Key.vendorGuid, wcid, ledgerDeltas);
                        if (avail > 0)
                        {
                            var take = Math.Min(remaining, avail);
                            AddDelta(ledgerDeltas, kvp.Key, -take);
                            remaining -= take;
                            if (remaining <= 0) break;
                        }
                    }
                }
            }

            // 3. Check town_warehouse_stock commodities
            if (remaining > 0 && candidateCommodities.Length > 0)
            {
                foreach (var kvp in state.Warehouses)
                {
                    if (!candidateCommodities.Any(c => string.Equals(c, kvp.Key.commodityId, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    var avail = GetProjectedWarehouseQtyLocked(state, kvp.Key, warehouseDeltas);
                    if (avail > 0)
                    {
                        var take = Math.Min(remaining, avail);
                        AddDelta(warehouseDeltas, kvp.Key, -take);
                        remaining -= take;
                        if (remaining <= 0) break;
                    }
                }
            }

            return remaining == 0;
        }

        private static int GetProjectedLedgerQtyLocked(
            TownRuntimeState state,
            uint vendorGuid,
            uint wcid,
            Dictionary<(uint vendorGuid, uint wcid), int> deltas)
        {
            var baseQty = state.Ledgers.TryGetValue((vendorGuid, wcid), out var l) ? l.StockQty : 0;
            var delta = deltas.TryGetValue((vendorGuid, wcid), out var d) ? d : 0;
            return Math.Max(0, baseQty + delta);
        }

        private static int GetProjectedWarehouseQtyLocked(
            TownRuntimeState state,
            (string commodityId, int gradeBps, bool poweredReefer) key,
            Dictionary<(string commodityId, int gradeBps, bool poweredReefer), int> deltas)
        {
            var baseQty = state.Warehouses.TryGetValue(key, out var w) ? w.Qty : 0;
            var delta = deltas.TryGetValue(key, out var d) ? d : 0;
            return Math.Max(0, baseQty + delta);
        }

        private static void AddDelta<TKey>(Dictionary<TKey, int> dict, TKey key, int delta)
        {
            dict[key] = (dict.TryGetValue(key, out var cur) ? cur : 0) + delta;
        }

        private static TownVendorLedger GetOrCreateLedgerLocked(TownRuntimeState state, uint vendorGuid, uint itemWcid)
        {
            if (!state.Ledgers.TryGetValue((vendorGuid, itemWcid), out var ledger))
            {
                ledger = new TownVendorLedger
                {
                    TownId = state.Control.TownId,
                    VendorGuid = vendorGuid,
                    ItemWcid = itemWcid,
                    StockQty = 0,
                    TillPyreals = 0,
                    TillCapPyreals = state.TownTillCapPyreals,
                    UnitPriceOverride = null,
                };
                state.Ledgers[(vendorGuid, itemWcid)] = ledger;
            }
            return ledger;
        }

        private static void PersistTownControl(TownControl snapshot)
        {
            try
            {
                DatabaseManager.Shard?.EnqueueTownControlUpsert(snapshot);
            }
            catch (Exception ex)
            {
                log.Warn($"[ECONOMY] Failed to enqueue TownControl upsert: {ex.Message}");
            }
        }

        private static void PersistVendorLedger(TownVendorLedger snapshot)
        {
            try
            {
                DatabaseManager.Shard?.EnqueueTownVendorLedgerUpsert(snapshot);
            }
            catch (Exception ex)
            {
                log.Warn($"[ECONOMY] Failed to enqueue TownVendorLedger upsert: {ex.Message}");
            }
        }

        private static void PersistWarehouseStock(TownWarehouseStock snapshot)
        {
            try
            {
                DatabaseManager.Shard?.EnqueueTownWarehouseStockUpsert(snapshot);
            }
            catch (Exception ex)
            {
                log.Warn($"[ECONOMY] Failed to enqueue TownWarehouseStock upsert: {ex.Message}");
            }
        }

        private static void PersistMonarchOrder(MonarchOrder snapshot)
        {
            try
            {
                DatabaseManager.Shard?.EnqueueMonarchOrderUpsert(snapshot);
            }
            catch (Exception ex)
            {
                log.Warn($"[ECONOMY] Failed to enqueue MonarchOrder upsert: {ex.Message}");
            }
        }

        private static MonarchOrder CloneMonarchOrder(MonarchOrder o) => new()
        {
            OrderId = o.OrderId,
            MonarchId = o.MonarchId,
            TownId = o.TownId,
            OrderType = o.OrderType ?? "ProcurementBounty",
            ItemWcid = o.ItemWcid,
            CommodityId = o.CommodityId ?? "",
            TargetQty = Math.Max(0, o.TargetQty),
            RemainingQty = Math.Max(0, o.RemainingQty),
            RewardPyreals = Math.Max(0L, o.RewardPyreals),
            ClaimedByGuid = o.ClaimedByGuid,
            Status = o.Status ?? "Open",
            CreatedUtc = o.CreatedUtc,
            UpdatedUtc = o.UpdatedUtc,
        };

        private static TownControl CloneControl(TownControl c) => new()
        {
            TownId = c.TownId,
            Continent = c.Continent,
            Name = c.Name,
            AnchorLandblock = c.AnchorLandblock,
            State = c.State,
            OwnerMonarchId = c.OwnerMonarchId,
            AttackerMonarchId = c.AttackerMonarchId,
            HoldElapsedSec = c.HoldElapsedSec,
            SupplyMeterSec = c.SupplyMeterSec,
            StarvingSec = c.StarvingSec,
            TreasuryPyreals = c.TreasuryPyreals,
            EscrowPyreals = c.EscrowPyreals,
            ClearinghouseReservePyreals = c.ClearinghouseReservePyreals,
            TariffBuyMul = c.TariffBuyMul,
            TariffSellMul = c.TariffSellMul,
            LastDeliveryUtc = c.LastDeliveryUtc,
            CooldownUntilUtc = c.CooldownUntilUtc,
            UpdatedUtc = c.UpdatedUtc,
        };

        private static TownVendorLedger CloneLedger(TownVendorLedger l) => new()
        {
            TownId = l.TownId,
            VendorGuid = l.VendorGuid,
            ItemWcid = l.ItemWcid,
            StockQty = l.StockQty,
            TillPyreals = l.TillPyreals,
            TillCapPyreals = l.TillCapPyreals,
            UnitPriceOverride = l.UnitPriceOverride,
        };

        private static TownWarehouseStock CloneWarehouse(TownWarehouseStock w) => new()
        {
            TownId = w.TownId,
            CommodityId = w.CommodityId,
            GradeBps = w.GradeBps,
            Qty = w.Qty,
            FreshnessPct = w.FreshnessPct,
            PoweredReefer = w.PoweredReefer,
        };
    }
}
