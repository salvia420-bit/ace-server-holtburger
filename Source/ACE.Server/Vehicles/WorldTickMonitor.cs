using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Text;
using System.Threading;

using log4net;

using ACE.Server.Managers;

namespace ACE.Server.Vehicles
{
    /// <summary>
    /// holtburger vehicles fork (M3 done-when: "no world-thread stall > 50 ms from vehicles"): while any vehicle or bail-out
    /// exists, every world-loop iteration (WorldManager.UpdateWorld) is timed by phase; iterations over 50 ms are logged
    /// with the breakdown, GC pauses and landblock-lock waits, and counted by cause:
    ///   vehicle = the vehicle phase + lock waits (only vehicle background loads hold the landblock lock off the world
    ///             thread in this fork) are at least half of it; gc = a GC pause is; other = everything else (ACE's own
    ///             landblock / network work — reported with its phase so it can be judged).
    /// No cost while no vehicle exists (one bool test per phase).
    /// </summary>
    public static class WorldTickMonitor
    {
        static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public enum Phase { Players, Inbound, Actions, Delay, Vehicles, LbPending, LbPhysics, LbMultiThreaded, LbSingleThreaded, LbUnload, Houses, Sessions, Count }

        public const double StallMs = 50.0;

        static readonly double[] ms = new double[(int)Phase.Count];
        static bool active;
        static long t0, last;
        static TimeSpan gc0;
        static int gen2_0;

        public static long Ticks, Stalls, StallsVehicle, StallsGc, StallsOther;
        public static double MaxMs;
        public static string MaxDesc = "";
        static int stallLogs;

        static bool gcConfigLogged;
        public static long PromotedBytesInGcStalls;

        public static void Begin()
        {
            active = VehicleManager.Count > 0 || VehicleBailout.Count > 0 || VehicleOrdnance.InFlight > 0;
            if (!active)
                return;
            if (!gcConfigLogged)
            {
                gcConfigLogged = true;
                try
                {
                    var sb = new StringBuilder();
                    foreach (var kv in GC.GetConfigurationVariables())
                        sb.Append(kv.Key).Append('=').Append(kv.Value).Append(", ");
                    log.Info($"[VEHICLE][GCCONFIG] server GC {System.Runtime.GCSettings.IsServerGC}, latency {System.Runtime.GCSettings.LatencyMode}: {sb}");
                }
                catch (Exception) { /* diagnostics only */ }
            }
            Array.Clear(ms, 0, ms.Length);
            gc0 = GC.GetTotalPauseDuration();
            gen2_0 = GC.CollectionCount(2);
            LandblockManager.TickLockWaitMs = 0;
            t0 = last = Stopwatch.GetTimestamp();
        }

        public static void Mark(Phase p)
        {
            if (!active)
                return;
            var now = Stopwatch.GetTimestamp();
            ms[(int)p] += (now - last) * 1000.0 / Stopwatch.Frequency;
            last = now;
            lastMarked = p;
        }

        // the phase the world thread is in now = the one after the last marked (phases are marked when they end)
        static Phase lastMarked = Phase.Sessions;
        public static string CurrentPhase => lastMarked switch
        {
            Phase.Sessions => "Players",
            Phase.Players => "Inbound",
            Phase.Inbound => "Actions",
            Phase.Actions => "Delay",
            Phase.Delay => "Vehicles",
            Phase.Vehicles => "LbPending",
            Phase.LbPending => "LbPhysics",
            Phase.LbPhysics => "LbMultiThreaded",
            Phase.LbMultiThreaded => "LbSingleThreaded",
            Phase.LbSingleThreaded => "LbUnload",
            Phase.LbUnload => "Houses",
            _ => "Sessions",
        };
        public static bool Active => active;

        // ---- M3 residual: where a heavy bring-up item spends its time --------------------------------------------------
        // One bring-up item of a landblock (a landblock instance with all its links, an encounter placement) on its
        // landblock-group thread: the GC pause inside it, the indoor cells it built (LScape.get_landcell builds an EnvCell
        // lazily and, through EnvCell.PostInit → build_visible_cells, every cell visible from it), its links' creation and
        // SetLinkProperties (WorldObject.ActivateLinks), and every AddWorldObject's physics init / placement / notify.
        // Thread-static, armed only while vehicles exist; a few timestamps per object.
        [ThreadStatic] static bool itemOn;
        [ThreadStatic] static int itAdds, itCells, itLinks, cellDepth;
        [ThreadStatic] static long itInit, itPlace, itNotify, itCellTicks, itLinkCreate, itLinkSet, itLinkWeenie, cellT0;
        [ThreadStatic] static TimeSpan itGc0;
        // SetLinkProperties split by the parent's type (which parent makes a House bring-up cost 100-350 ms)
        [ThreadStatic] static Dictionary<string, (int n, long ticks)> itLinkByParent;
        [ThreadStatic] public static long ItHouseOutdoorQueryTicks;
        [ThreadStatic] public static int ItHouseOutdoorQueries;

        public static void BeginItem()
        {
            itemOn = active;
            if (!itemOn)
                return;
            itAdds = itCells = itLinks = 0;
            itInit = itPlace = itNotify = itCellTicks = itLinkCreate = itLinkSet = itLinkWeenie = 0;
            (itLinkByParent ??= new Dictionary<string, (int, long)>()).Clear();
            ItHouseOutdoorQueryTicks = 0;
            ItHouseOutdoorQueries = 0;
            itGc0 = GC.GetTotalPauseDuration();
        }

        static double TicksMs(long t) => t * 1000.0 / Stopwatch.Frequency;

        public static long HeavyItems, HeavyItemsGc, HeavyItemsCells, HeavyItemsLinks, HeavyItemsAdds;
        public static double HeavyItemsMs, HeavyItemsGcMs, HeavyItemsCellsMs;

        /// <summary>Ends the item. For a heavy one (≥ 30 ms) returns its split and counts it by its largest part.</summary>
        public static string EndItem(double totalMs)
        {
            if (!itemOn)
                return null;
            itemOn = false;
            if (totalMs < 30.0)
                return null;
            var gcMs = (GC.GetTotalPauseDuration() - itGc0).TotalMilliseconds;
            var cellsMs = TicksMs(itCellTicks);
            var linksMs = TicksMs(itLinkWeenie + itLinkCreate + itLinkSet);
            var addsMs = TicksMs(itInit + itNotify) + Math.Max(0, TicksMs(itPlace) - cellsMs);
            lock (lbLock)
            {
                HeavyItems++;
                HeavyItemsMs += totalMs;
                HeavyItemsGcMs += gcMs;
                HeavyItemsCellsMs += cellsMs;
                if (gcMs >= cellsMs && gcMs >= linksMs && gcMs >= addsMs) HeavyItemsGc++;
                else if (cellsMs >= linksMs && cellsMs >= addsMs) HeavyItemsCells++;
                else if (linksMs >= addsMs) HeavyItemsLinks++;
                else HeavyItemsAdds++;
            }
            var byParent = itLinks > 0 && itLinkByParent != null && itLinkByParent.Count > 0
                ? " [by parent: " + string.Join(", ", itLinkByParent.OrderByDescending(kv => kv.Value.ticks).Take(4).Select(kv => $"{kv.Key} {kv.Value.n}x {TicksMs(kv.Value.ticks):0.0} ms")) +
                  $"; outdoor-house queries {ItHouseOutdoorQueries} in {TicksMs(ItHouseOutdoorQueryTicks):0.0} ms]"
                : "";
            return $"gc {gcMs:0.0}, indoor cells built {itCells} in {cellsMs:0.0}, links {itLinks} (weenie fetch {TicksMs(itLinkWeenie):0.0}, construct {TicksMs(itLinkCreate):0.0}, SetLinkProperties {TicksMs(itLinkSet):0.0}{byParent}), " +
                $"adds {itAdds} (physics init {TicksMs(itInit):0.0}, placement {TicksMs(itPlace):0.0} incl. the cells, notify {TicksMs(itNotify):0.0})";
        }

        /// <summary>WorldObject.ActivateLinks: one link's weenie looked up (t0 → tw), constructed (tw → t1) and given its link
        /// properties (t1 → t2).</summary>
        /// <summary>InboundMessageManager hook (diagnostic, only while a vehicle / faller / bomb is active): names an inbound
        /// message or game action that held the world thread over 30 ms — the "[other]: Inbound" stalls (bench gc-sea-e/f/g:
        /// 77-156 ms ~5 s after boarding, no GC).</summary>
        public static void NoteInbound(long t0, string what, ACE.Server.Network.Session session)
        {
            if (!active)
                return;
            var ms = TicksMs(Stopwatch.GetTimestamp() - t0);
            if (ms < 30.0)
                return;
            log.Warn($"[VEHICLE][INBOUND] {what} took {ms:0.0} ms on the world thread ({session?.Player?.Name ?? session?.Account ?? "?"}{(session?.Player != null && VehicleManager.VehicleOf(session.Player) != null ? ", seated" : "")})");
        }

        public static void NoteLink(long t0, long tw, long t1, long t2, string parentType = null)
        {
            if (!itemOn)
                return;
            itLinks++;
            itLinkWeenie += tw - t0;
            itLinkCreate += t1 - tw;
            itLinkSet += t2 - t1;
            if (parentType != null && itLinkByParent != null)
            {
                itLinkByParent.TryGetValue(parentType, out var e);
                itLinkByParent[parentType] = (e.n + 1, e.ticks + (t2 - t1));
            }
        }

        // indoor cells built while vehicles exist outside a bring-up item (world / landblock-group threads; the vehicle
        // loader's prewarm is counted by VehicleStreaming): count, ms, the worst outermost build
        public static long CellBuildsOther, CellBuildCallsOther;
        public static double CellBuildMsOther, CellBuildWorstMsOther;
        public static string CellBuildWorstOther = "";
        [ThreadStatic] static uint cellOuterId;

        /// <summary>LScape.get_landcell: an indoor cell is about to be built (builds nest through visible cells).</summary>
        public static void CellBuildBegin(uint blockCellId)
        {
            if (!active || LandblockManager.IsVehicleLoaderThread)
                return;
            if (itemOn)
                itCells++;
            else
                Interlocked.Increment(ref CellBuildsOther);
            if (cellDepth++ == 0)
            {
                cellT0 = Stopwatch.GetTimestamp();
                cellOuterId = blockCellId;
            }
        }

        public static void CellBuildEnd()
        {
            if (cellDepth == 0)
                return;
            if (--cellDepth != 0)
                return;
            var t = Stopwatch.GetTimestamp() - cellT0;
            if (itemOn)
            {
                itCellTicks += t;
                return;
            }
            var msBuilt = TicksMs(t);
            lock (lbLock)
            {
                CellBuildCallsOther++;
                CellBuildMsOther += msBuilt;
                if (msBuilt > CellBuildWorstMsOther)
                {
                    CellBuildWorstMsOther = msBuilt;
                    CellBuildWorstOther = $"{cellOuterId:X8} {msBuilt:0.0} ms during {CurrentPhase}{(Environment.CurrentManagedThreadId == LandblockManager.WorldThreadId ? "" : " (group thread)")}";
                }
            }
            if (msBuilt >= 20.0 && Interlocked.Increment(ref cellLogs) <= 40)
                log.Warn($"[VEHICLE][CELLS] indoor cells from {cellOuterId:X8} built in {msBuilt:0.0} ms outside a bring-up item, during {CurrentPhase}{(Environment.CurrentManagedThreadId == LandblockManager.WorldThreadId ? "" : " (group thread)")}");
        }
        static int cellLogs;

        // ---- landblock loads outside the vehicle loader while vehicles exist: who loaded it, and as what -------------
        static int loadLogs;
        public static long LoadsOrdinary, LoadsVehicleOnly;

        public static void NoteLoad(Entity.Landblock lb, string origin, double constructMs, double initMs)
        {
            if (!active)
                return;
            if (lb.VehicleOnly) Interlocked.Increment(ref LoadsVehicleOnly);
            else Interlocked.Increment(ref LoadsOrdinary);
            if (Interlocked.Increment(ref loadLogs) <= 150)
                log.Warn($"[VEHICLE][LOAD] landblock {lb.Id.Raw >> 16:X4} loaded by {origin} in {constructMs:0.0} + {initMs:0.0} ms ({(lb.VehicleOnly ? "vehicle-only" : "ORDINARY")})");
        }

        // ---- per-landblock single-threaded work (player ticks, heartbeats) over 20 ms while vehicles exist -----------
        static int stLogs;
        public static long SlowSingleThreaded;

        public static void NoteSingleThreaded(Entity.Landblock lb, long t0, long t1, long t2, WorldObjects.WorldObject worst, long worstTicks)
        {
            if (!active)
                return;
            var total = TicksMs(t2 - t0);
            if (total < 20.0)
                return;
            SlowSingleThreaded++;
            if (stLogs++ < 60)
                log.Warn($"[VEHICLE][LBSINGLE] landblock {lb.Id.Raw >> 16:X4} single-threaded work {total:0.0} ms ({(lb.VehicleOnly ? "vehicle-only, " : "")}{lb.WorldObjectCount} objects): " +
                    $"player ticks {TicksMs(t1 - t0):0.0}, heartbeats {TicksMs(t2 - t1):0.0}; worst heartbeat {(worst != null ? $"{worst.Name} 0x{worst.Guid.Full:X8} wcid {worst.WeenieClassId} {worst.WeenieType} {TicksMs(worstTicks):0.0} ms" : "-")}");
        }

        public static void End()
        {
            if (!active)
                return;
            active = false;
            Ticks++;
            var total = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            if (total < StallMs)
                return;

            var gcMs = (GC.GetTotalPauseDuration() - gc0).TotalMilliseconds;
            var gen2 = GC.CollectionCount(2) - gen2_0;
            var lockMs = LandblockManager.TickLockWaitMs;
            var vehicleMs = ms[(int)Phase.Vehicles] + lockMs;
            string cause;
            // a GC pause suspends whichever phase it lands in: test it first (a pause inside the vehicle phase is not a
            // vehicle cost — 18:53:52 tour C: 109.9 ms, 105.6 of them GC, was counted as "vehicle")
            if (gcMs >= total * 0.5) { cause = "gc"; StallsGc++; }
            else if (vehicleMs >= total * 0.5) { cause = "vehicle"; StallsVehicle++; }
            else { cause = "other"; StallsOther++; }
            Stalls++;

            var sb = new StringBuilder();
            for (var i = 0; i < (int)Phase.Count; i++)
                if (ms[i] >= 1.0)
                    sb.Append($" {(Phase)i} {ms[i]:0.0}");
            var desc = $"{total:0.0} ms [{cause}]:{sb} | lock waits {lockMs:0.0} ms, GC pause {gcMs:0.0} ms (gen2 +{gen2}), background loads running {VehicleStreaming.LoadsActive}";
            if (cause == "gc")
            {
                // what the last ephemeral GC promoted: the pause scales with the survivors, not the garbage (GC fixes:
                // vehicle_defer_dungeons / vehicle_shared_cellstructs remove the 20-30 MB bursts of a whole dungeon's cells)
                var gi = GC.GetGCMemoryInfo(GCKind.Ephemeral);
                PromotedBytesInGcStalls += gi.PromotedBytes;
                desc += $" | last ephemeral GC #{gi.Index} gen{gi.Generation} promoted {gi.PromotedBytes / 1048576.0:0.0} MB" +
                    $" (pause {(gi.PauseDurations.Length > 0 ? gi.PauseDurations[0].TotalMilliseconds : 0):0.0} ms, gen0 before {(gi.GenerationInfo.Length > 0 ? gi.GenerationInfo[0].SizeBeforeBytes / 1048576.0 : 0):0.0} MB," +
                    $" gen1 before {(gi.GenerationInfo.Length > 1 ? gi.GenerationInfo[1].SizeBeforeBytes / 1048576.0 : 0):0.0} MB, heap {gi.HeapSizeBytes / 1048576.0:0} MB, compacted {gi.Compacted})" +
                    $" | dungeons deferred {VehicleStreaming.DungeonsDeferred} resumed {VehicleStreaming.DungeonsResumed}, shared cell structs {Physics.Entity.CellStructCache.Count}";
            }
            if (total > MaxMs)
            {
                MaxMs = total;
                MaxDesc = desc;
            }
            if (stallLogs++ < 200)
                log.Warn($"[VEHICLE][WORLDSTALL] world tick {desc}");
        }

        // per-landblock multi-threaded tick cost while vehicles exist (group threads: guarded counters)
        static readonly object lbLock = new object();
        public static long LbSlowTicks, LbSlowTicksVehicleOnly, LbSlowFirstTicks;
        public static double LbWorstMs;
        public static string LbWorstDesc = "";
        static int lbLogs;

        public static void NoteLandblockTick(Entity.Landblock lb, long t0, long t1, long t2, long t3, long t4, long t5, long t6)
        {
            if (!active)
                return;
            double f(long a, long b) => (b - a) * 1000.0 / Stopwatch.Frequency;
            var total = f(t0, t6);
            if (total < 20.0)
                return;
            var desc = $"landblock {lb.Id.Raw >> 16:X4} tick {total:0.0} ms (tick #{lb.VehicleTicks}{(lb.VehicleOnly ? ", vehicle-only" : "")}, {lb.WorldObjectCount} objects): " +
                $"actions {f(t0, t1):0.0}, add/remove {f(t1, t2):0.0}, monsters {f(t2, t3):0.0}, generators {f(t3, t4):0.0}, regen {f(t4, t5):0.0}, heartbeat+save {f(t5, t6):0.0}";
            lock (lbLock)
            {
                LbSlowTicks++;
                if (lb.VehicleOnly) LbSlowTicksVehicleOnly++;
                if (lb.VehicleTicks <= 3) LbSlowFirstTicks++;
                if (total > LbWorstMs)
                {
                    LbWorstMs = total;
                    LbWorstDesc = desc;
                }
            }
            if (Interlocked.Increment(ref lbLogs) <= 400)
                log.Warn($"[VEHICLE][LBTICK] {desc}");
        }

        static int genLogs;
        public static long GenSlowCalls;

        public static void NoteGeneratorCall(Entity.Landblock lb, WorldObjects.WorldObject gen, string what, long t0)
        {
            if (!active)
                return;
            var ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            if (ms < 30.0)
                return;
            Interlocked.Increment(ref GenSlowCalls);
            if (Interlocked.Increment(ref genLogs) <= 60)
                log.Warn($"[VEHICLE][GEN] {what} of {gen.Name} 0x{gen.Guid.Full:X8} wcid {gen.WeenieClassId} in landblock {lb.Id.Raw >> 16:X4} (tick #{lb.VehicleTicks}{(lb.VehicleOnly ? ", vehicle-only" : "")}) took {ms:0.0} ms; spawned now {(gen.GeneratorProfiles != null ? gen.CurrentCreate : 0)} / max {gen.MaxGeneratedObjects}, {gen.GeneratorProfiles?.Count ?? 0} profiles");
        }

        // the spawn path split (generator spawns and landblock object additions), while vehicles exist
        [ThreadStatic] static double lastAddInitMs, lastAddPlaceMs, lastAddNotifyMs;
        static int spawnLogs;
        public static long SpawnsSlow;
        public static double SpawnFactoryMsTotal, SpawnPlaceMsTotal, SpawnInitPhysMsTotal, SpawnAddPhysMsTotal, SpawnNotifyMsTotal;

        public static void NoteAdd(WorldObjects.WorldObject wo, long t0, long t1, long t2, long t3, long t4)
        {
            if (!active)
                return;
            double f(long a, long b) => (b - a) * 1000.0 / Stopwatch.Frequency;
            lastAddInitMs = f(t0, t1);
            lastAddPlaceMs = f(t1, t2);
            lastAddNotifyMs = f(t3, t4);
            if (itemOn)
            {
                itAdds++;
                itInit += t1 - t0;
                itPlace += t2 - t1;
                itNotify += t4 - t3;
            }
        }

        // creation split of the most recent constructor on this thread (base WorldObject, then Creature)
        [ThreadStatic] static double ctorBiotaMs, ctorBaseEphemeralMs, ctorGeneratorMs;
        [ThreadStatic] static double crFaceMs, crStatsMs, crWieldListMs, crWieldedTreasureMs, crInventoryTreasureMs, crRestMs;
        [ThreadStatic] static double ctorAccBiota, ctorAccEphemeral, ctorAccGenerator, crAccFace, crAccStats, crAccWield, crAccWTreasure, crAccITreasure, crAccRest;

        public static void NoteBaseCtor(long t0, long t1, long t2, long t3)
        {
            if (!active)
                return;
            double f(long a, long b) => (b - a) * 1000.0 / Stopwatch.Frequency;
            ctorAccBiota += f(t0, t1);
            ctorAccEphemeral += f(t1, t2);
            ctorAccGenerator += f(t2, t3);
        }

        public static void NoteCreatureCtor(long t0, long t1, long t2, long t3, long t4, long t5, long t6)
        {
            if (!active)
                return;
            double f(long a, long b) => (b - a) * 1000.0 / Stopwatch.Frequency;
            crAccFace += f(t0, t1);
            crAccStats += f(t1, t2);
            crAccWield += f(t2, t3);
            crAccWTreasure += f(t3, t4);
            crAccITreasure += f(t4, t5);
            crAccRest += f(t5, t6);
        }

        /// <summary>Resets this thread's creation accumulators (GeneratorProfile.Spawn start).</summary>
        public static void BeginSpawn()
        {
            spFactoryMs = spAppearanceMs = 0;
            ctorAccBiota = ctorAccEphemeral = ctorAccGenerator = 0;
            crAccFace = crAccStats = crAccWield = crAccWTreasure = crAccITreasure = crAccRest = 0;
        }

        [ThreadStatic] static double spFactoryMs, spAppearanceMs;
        [ThreadStatic] static long datWait0, datReads0;

        public static void NoteSpawnFactory(long t0, long tf, long t1)
        {
            spFactoryMs = (tf - t0) * 1000.0 / Stopwatch.Frequency;
            spAppearanceMs = (t1 - tf) * 1000.0 / Stopwatch.Frequency;
        }

        static string CtorSplit() =>
            $"[factory {spFactoryMs:0.0} / appearance (CalculateObjDesc) {spAppearanceMs:0.0}; ctor: biota copy {ctorAccBiota:0.0}, ephemeral {ctorAccEphemeral:0.0} (creature: face {crAccFace:0.0}, stats {crAccStats:0.0}, wield list {crAccWield:0.0}, wielded treasure {crAccWTreasure:0.0}, inventory treasure {crAccITreasure:0.0}, rest {crAccRest:0.0}), generator init {ctorAccGenerator:0.0}]";

        public static void NoteSpawn(WorldObjects.WorldObject gen, System.Collections.Generic.List<WorldObjects.WorldObject> objects, long t0, long t1, long t2)
        {
            if (!active)
                return;
            double f(long a, long b) => (b - a) * 1000.0 / Stopwatch.Frequency;
            var total = f(t0, t2);
            if (total < 20.0)
                return;
            lock (lbLock)
            {
                SpawnsSlow++;
                SpawnFactoryMsTotal += f(t0, t1);
                SpawnPlaceMsTotal += f(t1, t2);
                SpawnInitPhysMsTotal += lastAddInitMs;
                SpawnAddPhysMsTotal += lastAddPlaceMs;
                SpawnNotifyMsTotal += lastAddNotifyMs;
            }
            if (Interlocked.Increment(ref spawnLogs) <= 60)
            {
                var o = objects != null && objects.Count > 0 ? objects[0] : null;
                log.Warn($"[VEHICLE][SPAWN] {gen.Name} wcid {gen.WeenieClassId} spawned {objects?.Count ?? 0} ({o?.Name} wcid {o?.WeenieClassId} {o?.WeenieType}) in {total:0.0} ms: create {f(t0, t1):0.0} {CtorSplit()}, place {f(t1, t2):0.0} (last add: physics init {lastAddInitMs:0.0}, placement {lastAddPlaceMs:0.0}, notify players {lastAddNotifyMs:0.0})");
            }
        }

        public static string Report() =>
            $"world ticks while vehicles exist: {Ticks}, over {StallMs:0} ms: {Stalls} (vehicle {StallsVehicle}, gc {StallsGc}, other {StallsOther}); worst {(MaxMs > 0 ? MaxDesc : "-")}; " +
            $"world write-lock deferrals {LandblockManager.WorldWriteLockDeferrals}; DAT stream lock (non-prefetch threads, process lifetime): {ACE.DatLoader.DatDatabase.ForegroundReads} reads, waited {ACE.DatLoader.DatDatabase.ForegroundWaitTicks * 1000.0 / Stopwatch.Frequency:0} ms total, max {ACE.DatLoader.DatDatabase.ForegroundWaitMaxTicks * 1000.0 / Stopwatch.Frequency:0.0} ms; landblock ticks >= 20 ms: {LbSlowTicks} (vehicle-only {LbSlowTicksVehicleOnly}, within 3 ticks of loading {LbSlowFirstTicks}), worst {(LbWorstMs > 0 ? LbWorstDesc : "-")}; generator calls >= 30 ms: {GenSlowCalls}; spawns >= 20 ms: {SpawnsSlow} (create {SpawnFactoryMsTotal:0} ms, place {SpawnPlaceMsTotal:0} ms of which physics init {SpawnInitPhysMsTotal:0}, placement {SpawnAddPhysMsTotal:0}, notify {SpawnNotifyMsTotal:0}); " +
            $"bring-up items >= 30 ms: {HeavyItems} ({HeavyItemsMs:0} ms; mostly gc {HeavyItemsGc} / indoor cells {HeavyItemsCells} / links {HeavyItemsLinks} / adds {HeavyItemsAdds}; gc {HeavyItemsGcMs:0} ms, cells {HeavyItemsCellsMs:0} ms); " +
            $"indoor cells built outside items: {CellBuildsOther} in {CellBuildCallsOther} builds ({CellBuildMsOther:0} ms, worst {(CellBuildWorstMsOther > 0 ? CellBuildWorstOther : "-")}); " +
            $"loads outside the vehicle loader: vehicle-only {LoadsVehicleOnly}, ordinary {LoadsOrdinary}; landblock single-threaded work >= 20 ms: {SlowSingleThreaded}; {LandblockManager.LoadReport()}";
    }
}
