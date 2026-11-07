using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using log4net;

using ACE.DatLoader;
using ACE.DatLoader.FileTypes;
using ACE.Entity;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Vehicles
{
    /// <summary>
    /// Streaming ahead of fast vehicles (DESIGN.md §4.5, milestone M3).
    ///
    /// * Preload: each tick, the landblocks of a corridor along the velocity (0..PreloadSeconds ahead, the 3×3 around
    ///   each point — a landblock crossing relocates with loadAdjacents, so the whole band must exist) that are not
    ///   loaded are loaded EARLY and ONE AT A TIME: at most one landblock per world tick across all vehicles, at most
    ///   the profile's MaxLandblockLoadsPerSec per vehicle and a global per-second cap. Their DAT records (CellLandblock,
    ///   LandblockInfo, EnvCells) are read off-thread first (the DAT cache is concurrent), so the world-thread load
    ///   finds them warm. v2 (vehicle_preload_offthread): ACE's own GetLandblock on a background task, started once the
    ///   warm-up is done; LandblockManager keeps the world thread from waiting on it (read-lock fast path that never
    ///   hands out an initializing landblock; group additions / unloads retried next tick while a load holds the lock).
    /// * Back-pressure: when the first unloaded corridor landblock is less than 2 s ahead, the vehicle's speed cap is
    ///   lowered (the pilot sees "engine strain"); it is released once the lead is back above 3 s. The world never
    ///   stalls to keep one vehicle fast.
    /// * Retention: landblocks a vehicle caused to load are marked vehicle-only and unload after 60 s instead of
    ///   ACE's 5 min, until a player on foot enters one.
    /// Behind server properties: vehicle_preload, vehicle_short_retention (default off).
    /// </summary>
    public static class VehicleStreaming
    {
        static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public static bool PreloadEnabled => PropertyManager.GetBool("vehicle_preload", false).Item;
        public static bool ShortRetention => PropertyManager.GetBool("vehicle_short_retention", false).Item;

        /// <summary>
        /// vehicle_landblock_budget: a landblock only vehicles have been in brings its objects in within a shared per-world-tick
        /// budget (Landblock.AddCreatedWorldObjects), and its loot generators wait for a player on foot (Landblock tick).
        /// </summary>
        public static bool LandblockBudget => PropertyManager.GetBool("vehicle_landblock_budget", false).Item;

        /// <summary>vehicle_defer_dungeons / vehicle_shared_cellstructs, read once per world tick (RefreshFlags) — they are
        /// consulted per landblock load and per indoor cell, on loader threads.</summary>
        public static volatile bool DeferDungeons, SharedCellStructs;
        public static long DungeonsDeferred, DungeonsResumed, DungeonPrefetchesSkipped;

        public static void RefreshFlags()
        {
            DeferDungeons = PropertyManager.GetBool("vehicle_defer_dungeons", false).Item;
            SharedCellStructs = PropertyManager.GetBool("vehicle_shared_cellstructs", false).Item;
        }

        /// <summary>ACE's Landblock.IsDungeon on the DAT records (all heights 0, indoor cells, no buildings; not the NW island).</summary>
        public static bool IsDungeonRecord(ushort key, CellLandblock cl, LandblockInfo info)
        {
            if ((key >> 8) < 0x08 && (key & 0xFF) > 0xF8) return false;
            if (cl?.Height == null) return false;
            foreach (var h in cl.Height) if (h != 0) return false;
            return info != null && info.NumCells > 0 && (info.Buildings == null || info.Buildings.Count == 0);
        }
        public const double BringUpBudgetMs = 8.0;
        static long bringUpTicksUsed;
        public static long BringUpChunks, LootGeneratorsDeferred, LootGeneratorsRestored;

        /// <summary>World thread, start of each world tick.</summary>
        public static void ResetBringUpBudget() => Interlocked.Exchange(ref bringUpTicksUsed, 0);
        public static bool BringUpBudgetLeft() => Interlocked.Read(ref bringUpTicksUsed) < (long)(BringUpBudgetMs * Stopwatch.Frequency / 1000.0);
        public static void ChargeBringUp(long ticks) => Interlocked.Add(ref bringUpTicksUsed, ticks);

        // a generator power-up's slice of the per-tick budget (WorldObject.GeneratorRegeneration → Generator_Generate).
        // Only the generator whose regeneration opened the slice can yield: every other Generator_Generate (a container's
        // StartGenerator, use, emotes, a nested power-up of something it spawned) runs ACE's loop unchanged.
        [ThreadStatic] static WorldObject sliceOwner;
        [ThreadStatic] static long sliceStart, sliceTicks;
        [ThreadStatic] static bool sliceYielded;
        public static long PowerUpYields;

        public static void BeginPowerUpSlice(WorldObject generator)
        {
            sliceYielded = false;
            sliceOwner = null;
            var lb = generator.CurrentLandblock;
            if (lb == null || !lb.VehicleOnly || !LandblockBudget)
                return;
            sliceTicks = Math.Max(0, (long)(BringUpBudgetMs * Stopwatch.Frequency / 1000.0) - Interlocked.Read(ref bringUpTicksUsed));
            sliceStart = Stopwatch.GetTimestamp();
            sliceOwner = generator;
        }

        public static bool PowerUpSliceSpent(WorldObject generator)
        {
            if (sliceOwner == null || !ReferenceEquals(sliceOwner, generator) || Stopwatch.GetTimestamp() - sliceStart < sliceTicks)
                return false;
            sliceYielded = true;
            Interlocked.Increment(ref PowerUpYields);
            return true;
        }

        public static bool EndPowerUpSlice()
        {
            var yielded = sliceYielded;
            sliceYielded = false;
            sliceOwner = null;
            return yielded;
        }

        public static long CellsPrewarmed, CellPrewarmLandblocks;
        public static double CellPrewarmMsTotal, CellPrewarmMsMax;

        /// <summary>Build every indoor cell (EnvCell + its static objects) of a landblock a vehicle background load just loaded.</summary>
        public static void PrewarmCells(Landblock lb)
        {
            var info = lb.LandblockInfo;
            if (lb.IsDungeon || info == null || info.NumCells == 0)
                return;
            var sw = Stopwatch.StartNew();
            var baseId = lb.Id.Raw & 0xFFFF0000;
            for (uint i = 0; i < info.NumCells; i++)
                ACE.Server.Physics.Common.LScape.get_landcell(baseId | (0x100 + i));
            lb.CellsPrewarmed = true;
            var ms = sw.Elapsed.TotalMilliseconds;
            lock (statsLock)
            {
                CellPrewarmLandblocks++;
                CellsPrewarmed += info.NumCells;
                CellPrewarmMsTotal += ms;
                if (ms > CellPrewarmMsMax) CellPrewarmMsMax = ms;
            }
        }

        /// <summary>
        /// A vehicle-only landblock loaded outside the corridor loader (the pilot's relocation, a neighbour touched from
        /// another landblock's tick) warms its spawn caches on a background task; its generators wait for it.
        /// </summary>
        public static void WarmSpawnsAsync(Landblock lb)
        {
            lb.SpawnWarmupPending = true;
            Interlocked.Increment(ref LateWarmups);
            Task.Run(async () =>
            {
                try
                {
                    await WarmSpawns((ushort)(lb.Id.Raw >> 16)).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    log.Debug($"[VEHICLE] spawn warm-up {lb.Id.Raw >> 16:X4} failed: {e.Message}");
                }
                finally
                {
                    lb.SpawnWarmupPending = false;
                }
            });
        }
        public static long LateWarmups;

        public static void NoteHeavyAdd(WorldObject wo, long ticks, string what)
        {
            var ms = ticks * 1000.0 / Stopwatch.Frequency;
            var split = WorldTickMonitor.EndItem(ms); // closes the item scope (Landblock bring-up), null below 30 ms
            if (ms < 30.0)
                return;
            var lb = wo.CurrentLandblock;
            if (Interlocked.Increment(ref heavyAddLogs) <= 120)
                log.Warn($"[VEHICLE][HEAVYADD] {what} {wo.Name} 0x{wo.Guid.Full:X8} wcid {wo.WeenieClassId} {wo.WeenieType}{(wo.LinkedInstances.Count > 0 ? $" ({wo.LinkedInstances.Count} links)" : "")} took {ms:0.0} ms in landblock {lb?.Id.Raw >> 16:X4}" +
                    $" (loaded by {lb?.LoadOrigin ?? "?"}, indoor cells {(lb?.CellsPrewarmed == true ? "prewarmed" : "lazy")}): {split ?? "-"}");
        }
        static int heavyAddLogs;

        public static long LootProfilesDeferred;

        /// <summary>A loot profile (treasure / container / shop) of a generator in a vehicle-only landblock: hold its queue.</summary>
        public static bool DeferLootProfile(GeneratorProfile profile)
        {
            var lb = profile.Generator?.CurrentLandblock;
            if (lb == null || !lb.VehicleOnly || !LandblockBudget)
                return false;
            if ((profile.RegenLocationType & (ACE.Entity.Enum.RegenLocationType.Contain | ACE.Entity.Enum.RegenLocationType.Shop | ACE.Entity.Enum.RegenLocationType.Treasure)) == 0)
                return false;
            if (lb.DeferLootProfile(profile))
                Interlocked.Increment(ref LootProfilesDeferred);
            return true;
        }

        /// <summary>A generator whose every profile puts loot somewhere (into a container, a shop, or treasure rolls).</summary>
        public static bool IsLootGenerator(WorldObject g)
        {
            var profiles = g.GeneratorProfiles;
            if (profiles == null || profiles.Count == 0)
                return false;
            var any = false;
            foreach (var p in profiles)
            {
                if (p.IsPlaceholder)
                    continue;
                if ((p.RegenLocationType & (ACE.Entity.Enum.RegenLocationType.Contain | ACE.Entity.Enum.RegenLocationType.Shop | ACE.Entity.Enum.RegenLocationType.Treasure)) == 0)
                    return false;
                any = true;
            }
            return any;
        }
        /// <summary>v2: build corridor landblocks (constructor + physics PostInit) off the world thread, publish on it.</summary>
        public static bool OffThread => PropertyManager.GetBool("vehicle_preload_offthread", false).Item;
        const int MaxBuildsInFlight = 2;
        static readonly ConcurrentDictionary<uint, Task> builds = new ConcurrentDictionary<uint, Task>();
        public static long OffThreadBuilds, Published, Discarded, BuildFailures;
        public static double PublishMsMax, PublishMsTotal, BuildMsMax, BuildMsTotal;

        public const double CorridorStepSeconds = 0.5;
        public const int GlobalLoadsPerSecond = 6;
        public const double BackPressureLeadSeconds = 2.0;
        public const double BackPressureReleaseSeconds = 3.0;
        public static readonly TimeSpan VehicleOnlyUnloadInterval = TimeSpan.FromSeconds(60);

        static int loadsThisTick;
        static readonly Queue<DateTime> globalLoads = new Queue<DateTime>();
        static readonly ConcurrentDictionary<uint, Task> prefetch = new ConcurrentDictionary<uint, Task>();

        // global counters
        public static long Preloads, PrefetchesStarted, PrefetchesWarm;
        public static double PreloadMsMax, PreloadMsTotal;

        public static void BeginTick()
        {
            loadsThisTick = 0;
            LandblockManager.FastLookup = PreloadEnabled && OffThread;
        }

        static uint Key(int continent, int lbx, int lby) => ((uint)lbx << 24) | ((uint)lby << 16) | ((uint)(continent & 1) << 15);

        static LandblockId IdOf(uint key) => new LandblockId(key);

        /// <summary>Off-thread DAT warm-up for a landblock the corridor will need.</summary>
        static void Prefetch(uint key)
        {
            if (prefetch.ContainsKey(key))
                return;
            PrefetchesStarted++;
            // the DAT warm-up (fast) gates the background load; the spawn-cache warm-up (DB, one at a time) follows it and
            // gates only the landblock's generators (Landblock.SpawnWarmupPending), never the load itself
            var dat = Task.Run(() =>
            {
                DatDatabase.BackgroundReaderThread = true;
                try
                {
                    var continent = (int)((key >> 15) & 1);
                    var id = key & 0xFFFF0000;
                    if (continent == 0)
                    {
                        var cl = DatManager.CellDat.ReadFromDat<CellLandblock>(id | 0xFFFF);
                        var info = DatManager.CellDat.ReadFromDat<LandblockInfo>(id | 0xFFFE);
                        // vehicle_defer_dungeons: a dungeon under the flight path is never brought up for the aircraft
                        if (DeferDungeons && IsDungeonRecord((ushort)(id >> 16), cl, info))
                        {
                            Interlocked.Increment(ref DungeonPrefetchesSkipped);
                            return true;
                        }
                        if (info != null)
                            for (uint i = 0; i < info.NumCells; i++)
                                DatManager.CellDat.ReadFromDat<EnvCell>(id | (0x100 + i));
                    }
                }
                catch (Exception e)
                {
                    log.Debug($"[VEHICLE] prefetch {key:X8} failed: {e.Message}");
                }
                finally
                {
                    DatDatabase.BackgroundReaderThread = false;
                }
                return false;
            });
            prefetch[key] = dat;
            spawnWarmups[key] = dat.ContinueWith(async t =>
            {
                try
                {
                    if (t.Status == TaskStatus.RanToCompletion && t.Result)
                        return; // a deferred dungeon: no spawn warm-up (ACE's own cold path if a player ever arrives)
                    var id = key & 0xFFFF0000;
                    await WarmSpawns((ushort)(id >> 16)).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    log.Debug($"[VEHICLE] spawn warm-up {key:X8} failed: {e.Message}");
                }
            }, TaskScheduler.Default).Unwrap();
            if (prefetch.Count > 4096)
            {
                prefetch.Clear();
                spawnWarmups.Clear();
            }
        }

        static readonly ConcurrentDictionary<uint, Task> spawnWarmups = new ConcurrentDictionary<uint, Task>();

        /// <summary>
        /// At construction of a landblock a vehicle background load is loading: its generators wait for its spawn-cache
        /// warm-up if that is still running (or start one if the corridor never prefetched it).
        /// </summary>
        public static void MarkSpawnWarmup(Landblock lb)
        {
            if (!LandblockBudget)
                return;
            var key = lb.Id.Raw & 0xFFFF8000;
            if (!spawnWarmups.TryGetValue(key, out var warm))
            {
                WarmSpawnsAsync(lb);
                return;
            }
            if (warm.IsCompleted)
                return;
            lb.SpawnWarmupPending = true;
            warm.ContinueWith(_ => lb.SpawnWarmupPending = false, TaskScheduler.Default);
        }

        public static long WeeniesWarmed, WarmupLandblocks;
        public static double WarmupMsTotal, WarmupMsMax;

        /// <summary>
        /// World-DB and DAT caches for everything the landblock will create and spawn: its instances' and region encounters' weenies, their
        /// generator profiles and create lists (recursively, each weenie once per process), wielded / death treasure tables,
        /// and each weenie's Setup and MotionTable. Without it the landblock's first generator spawns fetch cold weenies on the
        /// world tick — 40-90 ms per spawn under load (benches m3-h..k: ~110 world ticks over 50 ms per 400 km/h flight,
        /// all in the landblock tick, 95 % of the spawn time in WorldObjectFactory). Same caches ACE fills from
        /// CreateWorldObjects' own background task; the DB layer opens a context per query.
        /// </summary>
        static async Task WarmSpawns(ushort key)
        {
            // one warm-up at a time (its DB work — ACE + mysqld — otherwise competes with everything else for the cores);
            // waiting holds no thread
            await warmupGate.WaitAsync().ConfigureAwait(false);
            var flag = DatDatabase.BackgroundReaderThread;
            DatDatabase.BackgroundReaderThread = true;
            try
            {
                WarmSpawnsGated(key);
            }
            finally
            {
                DatDatabase.BackgroundReaderThread = flag;
                warmupGate.Release();
            }
        }

        static readonly SemaphoreSlim warmupGate = new SemaphoreSlim(1, 1);

        static void WarmSpawnsGated(ushort key)
        {
            var sw = Stopwatch.StartNew();
            var seen = new HashSet<uint>(); // this walk's cycle guard; warmedWeenies = subtrees finished by any walk
            var before = warmedWeenies.Count;
            var instances = ACE.Database.DatabaseManager.World.GetCachedInstancesByLandblock(key);
            if (instances != null)
                foreach (var inst in instances)
                {
                    WarmWeenie(inst.WeenieClassId, seen, 0);
                    // a house dungeon (villa / mansion basement): HousePortal.SetLinkProperties reads the outdoor house's
                    // portal from that landblock's instances — otherwise a cold world-DB query on the landblock tick
                    // (33 ms, bench gc-sea-e). HouseCell.RootGuids is a static table (read-only after init).
                    if (HouseCell.RootGuids.TryGetValue(inst.Guid, out var rootGuid) && (ushort)((rootGuid >> 12) & 0xFFFF) != key)
                        ACE.Database.DatabaseManager.World.GetCachedInstancesByLandblock((ushort)((rootGuid >> 12) & 0xFFFF));
                }
            // region encounters (Landblock.SpawnEncounters): most outdoor monster generators come from these, not from
            // the landblock's instances (m3-n: the cold spawns were "Newbie / Low A Aluvian" encounter generators)
            var encounters = ACE.Database.DatabaseManager.World.GetCachedEncountersByLandblock(key);
            if (encounters != null)
                foreach (var enc in encounters)
                    WarmWeenie(enc.WeenieClassId, seen, 0);
            var ms = sw.Elapsed.TotalMilliseconds;
            lock (statsLock)
            {
                WarmupLandblocks++;
                WeeniesWarmed += warmedWeenies.Count - before;
                WarmupMsTotal += ms;
                if (ms > WarmupMsMax) WarmupMsMax = ms;
            }
        }

        /// <summary>Weenies whose whole spawn tree is cached (marked when its walk FINISHES, so a concurrent walk never
        /// skips a subtree still being fetched; process lifetime).</summary>
        static readonly ConcurrentDictionary<uint, byte> warmedWeenies = new ConcurrentDictionary<uint, byte>();

        static void WarmWeenie(uint wcid, HashSet<uint> seen, int depth)
        {
            if (wcid == 0 || depth > 4 || warmedWeenies.ContainsKey(wcid) || !seen.Add(wcid))
                return;
            WarmWeenieTree(wcid, seen, depth);
            warmedWeenies.TryAdd(wcid, 0);
        }

        static void WarmWeenieTree(uint wcid, HashSet<uint> seen, int depth)
        {
            var w = ACE.Database.DatabaseManager.World.GetCachedWeenie(wcid);
            if (w == null)
                return;
            if (w.PropertiesGenerator != null)
                foreach (var g in w.PropertiesGenerator)
                {
                    if (g.WhereCreate.HasFlag(ACE.Entity.Enum.RegenLocationType.Treasure))
                        ACE.Database.DatabaseManager.World.GetCachedDeathTreasure(g.WeenieClassId);
                    else
                        WarmWeenie(g.WeenieClassId, seen, depth + 1);
                }
            if (w.PropertiesCreateList != null)
                foreach (var c in w.PropertiesCreateList)
                    WarmWeenie(c.WeenieClassId, seen, depth + 1);
            var dids = w.PropertiesDID;
            if (dids == null)
                return;
            if (dids.TryGetValue(ACE.Entity.Enum.Properties.PropertyDataId.WieldedTreasureType, out var wielded))
            {
                var list = ACE.Database.DatabaseManager.World.GetCachedWieldedTreasure(wielded);
                if (list != null)
                    foreach (var t in list)
                        WarmWeenie(t.WeenieClassId, seen, depth + 1);
            }
            if (dids.TryGetValue(ACE.Entity.Enum.Properties.PropertyDataId.DeathTreasureType, out var death))
                ACE.Database.DatabaseManager.World.GetCachedDeathTreasure(death);
            if (dids.TryGetValue(ACE.Entity.Enum.Properties.PropertyDataId.Setup, out var setupId))
                WarmPhysicsParts(DatManager.PortalDat.ReadFromDat<SetupModel>(setupId));
            if (dids.TryGetValue(ACE.Entity.Enum.Properties.PropertyDataId.MotionTable, out var motionTable))
                DatManager.PortalDat.ReadFromDat<MotionTable>(motionTable);
            if (dids.TryGetValue(ACE.Entity.Enum.Properties.PropertyDataId.ClothingBase, out var clothingBase))
            {
                var ct = DatManager.PortalDat.ReadFromDat<ClothingTable>(clothingBase);
                if (ct?.ClothingSubPalEffects != null)
                    foreach (var spe in ct.ClothingSubPalEffects.Values)
                        if (spe?.CloSubPalettes != null)
                            foreach (var csp in spe.CloSubPalettes)
                                if (csp.PaletteSet != 0)
                                    DatManager.PortalDat.ReadFromDat<PaletteSet>(csp.PaletteSet);
            }
        }

        /// <summary>
        /// The physics GfxObjs (polygons + BSP trees) of a Setup's parts, built off the world thread into ACE's permanent
        /// GfxObjCache (a ConcurrentDictionary; the polygon / vertex / BSP sub-caches are disabled, so construction shares
        /// no state). Without it the first InitPhysicsObj of a model builds them on the landblock tick: m3-y on the
        /// 1070-session server: Royal Guard 106 ms, Necromancer 73 ms, a door 96 ms, a Festival Stone 45 ms.
        /// </summary>
        internal static void WarmPhysicsParts(SetupModel setup)
        {
            if (setup?.Parts == null)
                return;
            foreach (var part in setup.Parts)
            {
                if (part == 0 || !warmedGfxObjs.TryAdd(part, 0))
                    continue;
                var t0 = Stopwatch.GetTimestamp();
                try
                {
                    ACE.Server.Physics.Entity.GfxObjCache.Get(part);
                }
                catch (Exception e)
                {
                    log.Debug($"[VEHICLE] physics warm-up of GfxObj {part:X8} failed: {e.Message}");
                }
                Interlocked.Increment(ref GfxObjsWarmed);
                Interlocked.Add(ref gfxWarmTicks, Stopwatch.GetTimestamp() - t0);
            }
        }
        static readonly ConcurrentDictionary<uint, byte> warmedGfxObjs = new ConcurrentDictionary<uint, byte>();
        public static long GfxObjsWarmed;
        static long gfxWarmTicks;
        public static double GfxObjWarmMs => gfxWarmTicks * 1000.0 / Stopwatch.Frequency;

        /// <summary>Per piloted vehicle, after its steps this tick.</summary>
        public static void Tick(Vehicle v, Player pilot)
        {
            if (pilot == null || !PreloadEnabled)
            {
                v.Stream.LeadSeconds = double.NaN;
                ReleaseBackPressure(v);
                return;
            }
            var mode = v.State.Mode;
            if (mode != VehicleMode.Flight && mode != VehicleMode.Takeoff && mode != VehicleMode.Landing)
            {
                v.Stream.LeadSeconds = double.NaN;
                ReleaseBackPressure(v);
                return;
            }
            var vel = v.WorldVelocity();
            var horiz = Math.Sqrt(vel.X * vel.X + vel.Y * vel.Y);

            // the corridor, nearest first
            var targets = v.Stream.Targets;
            targets.Clear();
            var seen = v.Stream.Seen;
            seen.Clear();
            var high = VehicleManager.InHighBand(v);
            var ring = high ? 0 : 1;
            var horizon = Math.Max(1.0, v.Profile.PreloadSeconds);
            for (var t = 0.0; t <= horizon + 1e-9; t += CorridorStepSeconds)
            {
                var px = v.State.X + vel.X * t;
                var py = v.State.Y + vel.Y * t;
                if (py >= LandblockManager.OceanCorridorYMin && py < LandblockManager.OceanCorridorYMax)
                    continue;
                var continent = py >= Vehicle.DericostYOffset ? 1 : 0;
                var localPy = continent == 1 ? py - Vehicle.DericostYOffset : py;
                var lbx = (int)Math.Floor(px / 192.0);
                var lby = (int)Math.Floor(localPy / 192.0);
                for (var dx = -ring; dx <= ring; dx++)
                    for (var dy = -ring; dy <= ring; dy++)
                    {
                        int x = lbx + dx, y = lby + dy;
                        if (x < 0 || y < 0 || x > 254 || y > 254) continue;
                        var k = Key(continent, x, y);
                        if (seen.Add(k))
                            targets.Add((k, t));
                    }
                if (horiz < 1.0) break; // hovering / vertical: the 3×3 is enough
            }

            // lead: time to the first corridor landblock that is not loaded yet
            var lead = double.PositiveInfinity;
            uint next = 0;
            var haveNext = false;
            foreach (var (k, t) in targets)
            {
                if (LandblockManager.IsLoaded(IdOf(k)))
                    continue;
                Prefetch(k);
                if (t < lead) lead = t;
                if (!haveNext) { next = k; haveNext = true; }
            }
            v.Stream.LeadSeconds = lead;

            if (OffThread)
            {
                // v2: load the nearest missing corridor landblocks on background tasks (≤ 2 in flight)
                CollectFinished(v);
                foreach (var (k, t) in targets)
                {
                    if (builds.Count >= MaxBuildsInFlight) break;
                    if (builds.ContainsKey(k) || LandblockManager.IsLoaded(IdOf(k))) continue;
                    var key = k;
                    // start the load once its DAT warm-up has finished: the constructor runs under ACE's landblock WRITE
                    // lock (every world-thread lookup waits for it), so it must find its records cached
                    builds[key] = prefetch.TryGetValue(key, out var warmup) && !warmup.IsCompleted
                        ? warmup.ContinueWith(_ => Load(key), TaskScheduler.Default)
                        : Task.Run(() => Load(key));
                    OffThreadBuilds++;
                }
            }
            // budgeted synchronous load of the nearest missing landblock (v1; under v2 only when the corridor is short:
            // the vehicle is about to arrive and no build can finish in time)
            else if (haveNext && loadsThisTick == 0 && v.Stream.TryTakeToken(v.Profile.MaxLandblockLoadsPerSec) && GlobalTokenAvailable())
            {
                var warm = prefetch.TryGetValue(next, out var task) && task.IsCompleted;
                // prefer to wait (up to ~0.5 s of lead margin) for the off-thread warm-up when there is time
                if (warm || lead <= horizon * 0.5)
                {
                    var sw = Stopwatch.StartNew();
                    var lb = LandblockManager.GetLandblock(IdOf(next), false);
                    var ms = sw.Elapsed.TotalMilliseconds;
                    lb.VehicleOnly = true;
                    loadsThisTick++;
                    globalLoads.Enqueue(DateTime.UtcNow);
                    Preloads++;
                    if (warm) PrefetchesWarm++;
                    PreloadMsTotal += ms;
                    if (ms > PreloadMsMax) PreloadMsMax = ms;
                    v.Stream.Preloads++;
                    v.Stream.PreloadMsTotal += ms;
                    if (ms > v.Stream.PreloadMsMax) v.Stream.PreloadMsMax = ms;
                    v.Stream.ConstructMsTotal += LandblockManager.LastLoadConstructMs;
                    v.Stream.InitMsTotal += LandblockManager.LastLoadInitMs;
                    if (ms > 50)
                        log.Warn($"[VEHICLE][PRELOAD] landblock {next:X8} took {ms:0.0} ms (warm={warm}; construct {LandblockManager.LastLoadConstructMs:0.0} ms, init {LandblockManager.LastLoadInitMs:0.0} ms)");
                }
                else
                    v.Stream.TokenRefund();
            }

            // back-pressure
            var cap = (float)VehicleManager.SpeedCap;
            if (lead < BackPressureLeadSeconds)
            {
                // lower the cap toward 85 % of the current speed each tick (never below vMin): "engine strain"
                var lowered = (float)Math.Max(v.Params.VMin, Math.Min(v.State.Speed * 0.85, v.BackPressureCap));
                if (!v.BackPressure)
                {
                    VehicleManager.BackPressureEvents++;
                    v.Stream.BackPressureEvents++;
                }
                v.BackPressure = true;
                v.BackPressureCap = lowered;
            }
            else if (v.BackPressure && lead >= BackPressureReleaseSeconds)
                ReleaseBackPressure(v);
            v.VCap = v.BackPressure ? Math.Min(cap, v.BackPressureCap) : cap;
        }

        /// <summary>
        /// v2: ACE's own lock-protected GetLandblock (constructor + physics PostInit + the usual off-thread object
        /// creation), run on a background task — the same path ACE's parallel landblock groups take when physics
        /// reaches an unloaded landblock. The world thread never pays for a corridor landblock.
        /// </summary>
        static void Load(uint key)
        {
            var sw = Stopwatch.StartNew();
            LandblockManager.IsVehicleLoaderThread = true;
            DatDatabase.BackgroundReaderThread = true;
            Interlocked.Increment(ref LoadsActive);
            try
            {
                LandblockManager.GetLandblock(IdOf(key), false);
                var ms = sw.Elapsed.TotalMilliseconds;
                lock (statsLock)
                {
                    BuildMsTotal += ms;
                    if (ms > BuildMsMax) BuildMsMax = ms;
                }
            }
            catch (Exception e)
            {
                BuildFailures++;
                log.Warn($"[VEHICLE][LOAD] landblock {key:X8} off-thread load failed: {e.Message}");
            }
            finally
            {
                Interlocked.Decrement(ref LoadsActive);
                LandblockManager.IsVehicleLoaderThread = false;
                DatDatabase.BackgroundReaderThread = false;
            }
        }

        /// <summary>Background loads running right now (the world-tick monitor attributes stalls with this).</summary>
        public static int LoadsActive;

        static readonly object statsLock = new object();

        /// <summary>World thread: account the finished background loads (flag them vehicle-only for the 60 s retention).</summary>
        static void CollectFinished(Vehicle v)
        {
            foreach (var kv in builds)
            {
                if (!kv.Value.IsCompleted)
                    continue;
                builds.TryRemove(kv.Key, out _);
                var cont = (int)((kv.Key >> 15) & 1);
                var lbx = (int)(kv.Key >> 24);
                var lby = (int)((kv.Key >> 16) & 0xFF);
                var lb = LandblockManager.GetLoadedLandblock(cont, lbx, lby);
                if (lb == null)
                    continue;
                lb.VehicleOnly = true;
                Published++;
                v.Stream.Preloads++;
            }
        }

        static void ReleaseBackPressure(Vehicle v)
        {
            v.BackPressure = false;
            v.BackPressureCap = float.MaxValue;
        }

        static bool GlobalTokenAvailable()
        {
            var now = DateTime.UtcNow;
            while (globalLoads.Count > 0 && (now - globalLoads.Peek()).TotalSeconds > 1.0)
                globalLoads.Dequeue();
            return globalLoads.Count < GlobalLoadsPerSecond;
        }

        public static string Report() =>
            $"streaming: preload={PreloadEnabled} offthread={OffThread} retention60s={ShortRetention}; sync preloads {Preloads} (avg {(Preloads > 0 ? PreloadMsTotal / Preloads : 0):0.0} ms, max {PreloadMsMax:0.0} ms), " +
            $"off-thread loads {OffThreadBuilds} (avg {(OffThreadBuilds > 0 ? BuildMsTotal / OffThreadBuilds : 0):0.0} ms, max {BuildMsMax:0.0} ms, on a background task) collected {Published} failed {BuildFailures}, " +
            $"landblock budget={LandblockBudget}: {BringUpChunks} object chunks deferred to later ticks, {PowerUpYields} generator power-ups continued next tick, loot generators deferred {LootGeneratorsDeferred} (restored {LootGeneratorsRestored}), loot profiles held {LootProfilesDeferred}; " +
            $"late spawn warm-ups (vehicle-only landblocks loaded outside the corridor) {LateWarmups}; indoor cells built off-thread {CellsPrewarmed} in {CellPrewarmLandblocks} landblocks (avg {(CellPrewarmLandblocks > 0 ? CellPrewarmMsTotal / CellPrewarmLandblocks : 0):0.0} ms, max {CellPrewarmMsMax:0.0} ms); " +
            $"prefetches {PrefetchesStarted} (warm at load {PrefetchesWarm}; spawn caches: {WarmupLandblocks} landblocks, {WeeniesWarmed} weenies, avg {(WarmupLandblocks > 0 ? WarmupMsTotal / WarmupLandblocks : 0):0.0} ms, max {WarmupMsMax:0.0} ms, off-thread; physics GfxObjs {GfxObjsWarmed} in {GfxObjWarmMs:0} ms), back-pressure events {VehicleManager.BackPressureEvents}; " +
            $"GC fixes: defer dungeons={DeferDungeons} (deferred {DungeonsDeferred}, resumed {DungeonsResumed}, cell prefetches skipped {DungeonPrefetchesSkipped}), " +
            $"shared cell structs={SharedCellStructs} ({Physics.Entity.CellStructCache.Count} shapes, hits {Physics.Entity.CellStructCache.Hits}, built {Physics.Entity.CellStructCache.Misses}), " +
            $"GC: {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} collections (gen0/1/2), total pause {GC.GetTotalPauseDuration().TotalMilliseconds:0} ms, heap {GC.GetTotalMemory(false) / 1048576} MB";
    }

    /// <summary>Per-vehicle streaming state.</summary>
    public sealed class VehicleStreamState
    {
        public readonly List<(uint key, double t)> Targets = new List<(uint, double)>();
        public readonly HashSet<uint> Seen = new HashSet<uint>();
        public double LeadSeconds = double.NaN;
        public long Preloads, BackPressureEvents;
        public double PreloadMsTotal, PreloadMsMax, ConstructMsTotal, InitMsTotal;
        double tokens = 2;
        DateTime lastRefill = DateTime.UtcNow;

        public bool TryTakeToken(double perSecond)
        {
            var now = DateTime.UtcNow;
            tokens = Math.Min(2, tokens + (now - lastRefill).TotalSeconds * Math.Max(0.5, perSecond));
            lastRefill = now;
            if (tokens < 1) return false;
            tokens -= 1;
            return true;
        }

        public void TokenRefund() => tokens = Math.Min(2, tokens + 1);
    }
}
