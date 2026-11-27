using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

using log4net;

using ACE.Common.Performance;
using ACE.Database;
using ACE.Database.Models.World;
using ACE.DatLoader;
using ACE.DatLoader.FileTypes;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.Actions;
using ACE.Server.Factories;
using ACE.Server.Managers;
using ACE.Server.Physics.Common;
using ACE.Server.Network.GameMessages;
using ACE.Server.WorldObjects;

using Position = ACE.Entity.Position;

namespace ACE.Server.Entity
{
    /// <summary>
    /// the gist of a landblock is that, generally, everything on it publishes
    /// to and subscribes to everything else in the landblock.  x/y in an outdoor
    /// landblock goes from 0 to 192.  "indoor" (dungeon) landblocks have no
    /// functional limit as players can't freely roam in/out of them
    /// </summary>
    public class Landblock : IActor
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public static float AdjacencyLoadRange { get; } = 96f;
        public static float OutdoorChatRange { get; } = 75f;
        public static float IndoorChatRange { get; } = 25f;
        public static float MaxXY { get; } = 192f;
        public static float MaxObjectRange { get; } = 192f;
        public static float MaxObjectGhostRange { get; } = 250f;


        public LandblockId Id { get; }

        /// <summary>
        /// Flag indicates if this landblock is permanently loaded (for example, towns on high-traffic servers)
        /// </summary>
        public bool Permaload = false;

        /// <summary>
        /// Flag indicates if this landblock has no keep alive objects
        /// </summary>
        public bool HasNoKeepAliveObjects = true;

        /// <summary>
        /// holtburger vehicles fork: loaded only because a vehicle passed (preload or its relocation). With the
        /// vehicle_short_retention property on, such a landblock unloads after 60 s instead of 5 min, until a player on
        /// foot is in it.
        /// </summary>
        public bool VehicleOnly;

        /// <summary>
        /// holtburger vehicles fork: published in LandblockManager's table but its Init (physics PostInit) still runs on
        /// the loading thread. LandblockManager's read-lock fast path never hands out such a landblock (it takes the
        /// vanilla slow path, which waits for the load like any concurrent loader would).
        /// </summary>
        public volatile bool Initializing;

        /// <summary>holtburger vehicles fork: spawn-cache warm-up still running for this vehicle-only landblock (its
        /// generators wait; VehicleStreaming.WarmSpawnsAsync).</summary>
        public volatile bool SpawnWarmupPending;

        /// <summary>holtburger vehicles fork (diagnostics): who loaded this landblock while vehicles existed, and whether
        /// its indoor cells were built off-thread before it was published (VehicleStreaming.PrewarmCells).</summary>
        public string LoadOrigin;
        public bool CellsPrewarmed;

        /// <summary>
        /// This must be true before a player enters a landblock.
        /// This prevents a player from possibly pasing through a door that hasn't spawned in yet, and other scenarios.
        /// </summary>
        public bool CreateWorldObjectsCompleted { get; private set; }

        private DateTime lastActiveTime;

        /// <summary>
        /// Dormant landblocks suppress Monster AI ticking and physics processing
        /// </summary>
        public bool IsDormant;

        private readonly Dictionary<ObjectGuid, WorldObject> worldObjects = new Dictionary<ObjectGuid, WorldObject>();
        private readonly Dictionary<ObjectGuid, WorldObject> pendingAdditions = new Dictionary<ObjectGuid, WorldObject>();
        private readonly List<ObjectGuid> pendingRemovals = new List<ObjectGuid>();

        // Cache used for Tick efficiency
        private readonly List<Player> players = new List<Player>();
        private readonly LinkedList<Creature> sortedCreaturesByNextTick = new LinkedList<Creature>();
        private readonly LinkedList<WorldObject> sortedWorldObjectsByNextHeartbeat = new LinkedList<WorldObject>();
        private readonly LinkedList<WorldObject> sortedGeneratorsByNextGeneratorUpdate = new LinkedList<WorldObject>();
        private readonly LinkedList<WorldObject> sortedGeneratorsByNextRegeneration = new LinkedList<WorldObject>();

        /// <summary>
        /// This is used to detect and manage cross-landblock group (which is potentially cross-thread) operations.
        /// </summary>
        public LandblockGroup CurrentLandblockGroup { get; internal set; }

        public List<Landblock> Adjacents = new List<Landblock>();

        private readonly ActionQueue actionQueue = new ActionQueue();

        /// <summary>
        /// Landblocks heartbeat every 5 seconds
        /// </summary>
        private static readonly TimeSpan heartbeatInterval = TimeSpan.FromSeconds(5);

        private DateTime lastHeartBeat = DateTime.MinValue;

        /// <summary>
        /// Landblock items will be saved to the database every 5 minutes
        /// </summary>
        private static readonly TimeSpan databaseSaveInterval = TimeSpan.FromMinutes(5);

        private DateTime lastDatabaseSave = DateTime.MinValue;

        /// <summary>
        /// Landblocks which have been inactive for this many seconds will be dormant
        /// </summary>
        private static readonly TimeSpan dormantInterval = TimeSpan.FromMinutes(1);

        /// <summary>
        /// Landblocks which have been inactive for this many seconds will be unloaded
        /// </summary>
        public static readonly TimeSpan UnloadInterval = TimeSpan.FromMinutes(5);


        /// <summary>
        /// The clientlib backing store landblock
        /// Eventually these classes could be merged, but for now they are separate...
        /// </summary>
        public Physics.Common.Landblock PhysicsLandblock { get; }

        public CellLandblock CellLandblock { get; }
        public LandblockInfo LandblockInfo { get; }

        /// <summary>
        /// The landblock static meshes for
        /// collision detection and physics simulation
        /// </summary>
        public LandblockMesh LandblockMesh { get; private set; }
        public List<ModelMesh> LandObjects { get; private set; }
        public List<ModelMesh> Buildings { get; private set; }
        public List<ModelMesh> WeenieMeshes { get; private set; }
        public List<ModelMesh> Scenery { get; private set; }


        public readonly RateMonitor Monitor5m = new RateMonitor();
        private readonly TimeSpan last5mClearInteval = TimeSpan.FromMinutes(5);
        private DateTime last5mClear;
        public readonly RateMonitor Monitor1h = new RateMonitor();
        private readonly TimeSpan last1hClearInteval = TimeSpan.FromHours(1);
        private DateTime last1hClear;
        private bool monitorsRequireEventStart = true;

        // Used for cumulative ServerPerformanceMonitor event recording
        private readonly Stopwatch stopwatch = new Stopwatch();


        private EnvironChangeType fogColor;

        public EnvironChangeType FogColor
        {
            get
            {
                if (LandblockManager.GlobalFogColor.HasValue)
                    return LandblockManager.GlobalFogColor.Value;

                return fogColor;
            }
            set => fogColor = value;
        }


        public Landblock(LandblockId id)
        {
            //log.DebugFormat("Landblock({0:X8})", (id.Raw | 0xFFFF));

            Id = id;

            var isDericost = id.Continent == 1;
            if (isDericost && Vehicles.VehicleTerrain.TryGetDericostCellLandblock(id.LandblockX, id.LandblockY, out var deriCl))
            {
                CellLandblock = deriCl;
                LandblockInfo = null;
                lastActiveTime = DateTime.UtcNow;
                PhysicsLandblock = new Physics.Common.Landblock(deriCl, isDericost: true);
            }
            else
            {
                CellLandblock = DatManager.CellDat.ReadFromDat<CellLandblock>(Id.Raw | 0xFFFF);
                LandblockInfo = isDericost ? null : DatManager.CellDat.ReadFromDat<LandblockInfo>((uint)Id.Landblock << 16 | 0xFFFE);

                lastActiveTime = DateTime.UtcNow;

                var cellLandblock = DBObj.GetCellLandblock(Id.Raw | 0xFFFF);
                PhysicsLandblock = new Physics.Common.Landblock(cellLandblock, isDericost);
            }
        }

        public void Init(bool reload = false)
        {
            if (!reload)
                PhysicsLandblock.PostInit();

            Task.Run(() =>
            {
                // holtburger vehicles fork (vehicle_defer_dungeons): a dungeon only an aircraft passed over brings up nothing
                if (!reload && TryDeferDungeonBringUp())
                    return;

                BringUp();
            });

            //LoadMeshes(objects);
        }

        private void BringUp()
        {
            if (Id.Continent == 1)
            {
                CreateWorldObjectsCompleted = true;
                PhysicsLandblock.SortObjects();
                actionQueue.EnqueueAction(new ActionEventDelegate(() => Economy.SiegeManager.OnLandblockLoaded(this)));
                return;
            }

            CreateWorldObjects();

            SpawnDynamicShardObjects();

            SpawnEncounters();

            actionQueue.EnqueueAction(new ActionEventDelegate(() => Economy.SiegeManager.OnLandblockLoaded(this)));
        }

        /// <summary>holtburger vehicles fork: 0 = normal, 1 = deferred (nothing created), 2 = resumed.</summary>
        private int dungeonDeferState;

        public bool DungeonDeferred => Volatile.Read(ref dungeonDeferState) == 1;

        /// <summary>
        /// holtburger vehicles fork (vehicle_defer_dungeons): a VehicleOnly dungeon landblock (the deep sea under a flight path:
        /// all heights 0, cells, no buildings) creates no objects — vanilla builds every cell of the dungeon for the first
        /// object placed in it (AdjustCell.BuildEnv), 20-30 MB of polygons / BSP trees that survive into gen1 / gen2 in one
        /// burst, and spawns its monsters for nobody. Apartments (houses in dungeon landblocks) are never held: HouseManager
        /// waits on CreateWorldObjectsCompleted. A player on foot arriving resumes the normal bring-up (ResumeDeferredDungeon);
        /// a teleporter waits in portal space until CreateWorldObjectsCompleted, as for any slow load.
        /// </summary>
        private bool TryDeferDungeonBringUp()
        {
            if (!VehicleOnly || !Vehicles.VehicleStreaming.DeferDungeons || !IsDungeon)
                return false;
            foreach (var i in DatabaseManager.World.GetCachedInstancesByLandblock(Id.Landblock))
                if (DatabaseManager.World.GetCachedWeenie(i.WeenieClassId)?.WeenieType == WeenieType.House)
                    return false;
            if (Interlocked.CompareExchange(ref dungeonDeferState, 1, 0) != 0)
                return false;
            Interlocked.Increment(ref Vehicles.VehicleStreaming.DungeonsDeferred);
            return true;
        }

        /// <summary>holtburger vehicles fork: a player on foot (not seated, not in a server-owned fall) resumes a deferred dungeon.</summary>
        private void ResumeDeferredDungeon()
        {
            if (Volatile.Read(ref dungeonDeferState) != 1)
                return;
            if (Vehicles.VehicleStreaming.DeferDungeons && !players.Exists(p => !Vehicles.VehicleManager.IsSeated(p) && !Vehicles.VehicleBailout.IsFalling(p)))
                return;
            if (Interlocked.CompareExchange(ref dungeonDeferState, 2, 1) != 1)
                return;
            VehicleOnly = false; // ordinary from here: ACE's own single bring-up pass, 5-min retention
            Interlocked.Increment(ref Vehicles.VehicleStreaming.DungeonsResumed);
            Task.Run(BringUp);
        }

        /// <summary>
        /// Monster Locations, Generators<para />
        /// This will be called from a separate task from our constructor. Use thread safety when interacting with this landblock.
        /// </summary>
        private void CreateWorldObjects()
        {
            var objects = DatabaseManager.World.GetCachedInstancesByLandblock(Id.Landblock);
            var shardObjects = DatabaseManager.Shard.BaseDatabase.GetStaticObjectsByLandblock(Id.Landblock);
            var factoryObjects = WorldObjectFactory.CreateNewWorldObjects(objects, shardObjects);
            // holtburger vehicles fork (vehicle_landblock_budget): the factory above skips link children (a house's hooks,
            // slumlord, storage; a generator's linked spawns) — ActivateLinks fetches their weenies later on the landblock
            // tick, cold (1070 tour m3-y: a cottage's 53 links 62 ms, a mansion's 27 links 82 ms). Fetch them here, on
            // this background task, before the adds are queued.
            if (Vehicles.VehicleStreaming.LandblockBudget)
                foreach (var inst in objects)
                    if (inst.IsLinkChild)
                        DatabaseManager.World.GetCachedWeenie(inst.WeenieClassId);

            actionQueue.EnqueueAction(new ActionEventDelegate(() => AddCreatedWorldObjects(factoryObjects, objects, shardObjects, new List<House>(), 0)));
        }

        /// <summary>
        /// The body of CreateWorldObjects' action. holtburger vehicles fork (vehicle_landblock_budget): a landblock only
        /// vehicles have been in adds its objects within a shared per-world-tick budget and continues next tick (benches:
        /// a 434-object landblock cost one 220 ms tick); everyone else gets ACE's single pass.
        /// </summary>
        private void AddCreatedWorldObjects(List<WorldObject> factoryObjects, List<ACE.Database.Models.World.LandblockInstance> objects, List<ACE.Database.Models.Shard.Biota> shardObjects, List<House> houses, int start)
        {
            var budgeted = VehicleOnly && Vehicles.VehicleStreaming.LandblockBudget;
            {
                for (var i = start; i < factoryObjects.Count; i++)
                {
                    if (budgeted && i > start && !Vehicles.VehicleStreaming.BringUpBudgetLeft())
                    {
                        var next = i;
                        actionQueue.EnqueueAction(new ActionEventDelegate(() => AddCreatedWorldObjects(factoryObjects, objects, shardObjects, houses, next)));
                        Interlocked.Increment(ref Vehicles.VehicleStreaming.BringUpChunks);
                        return;
                    }
                    var tb = budgeted ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                    if (budgeted)
                        Vehicles.WorldTickMonitor.BeginItem();
                    var fo = factoryObjects[i];
                    WorldObject parent = null;
                    if (fo.WeenieType == WeenieType.House)
                    {
                        var house = fo as House;
                        Houses.Add(house);

                        if (fo.HouseType == HouseType.Mansion)
                        {
                            houses.Add(house);
                            house.LinkedHouses.Add(houses[0]);

                            if (houses.Count > 1)
                            {
                                houses[0].LinkedHouses.Add(house);
                                parent = houses[0];
                            }
                        }
                    }

                    AddWorldObject(fo);
                    if (budgeted && fo.WeenieType == WeenieType.House)
                        (deferredHouseLinks ??= new List<(WorldObject, List<ACE.Database.Models.World.LandblockInstance>, List<ACE.Database.Models.Shard.Biota>, WorldObject)>()).Add((fo, objects, shardObjects, parent));
                    else
                        fo.ActivateLinks(objects, shardObjects, parent);

                    if (fo.PhysicsObj != null)
                        fo.PhysicsObj.Order = 0;

                    if (budgeted)
                    {
                        var spent = System.Diagnostics.Stopwatch.GetTimestamp() - tb;
                        Vehicles.VehicleStreaming.ChargeBringUp(spent);
                        Vehicles.VehicleStreaming.NoteHeavyAdd(fo, spent, "instance");
                    }
                }

                CreateWorldObjectsCompleted = true;

                PhysicsLandblock.SortObjects();
            }
        }

        /// <summary>
        /// Corpses<para />
        /// This will be called from a separate task from our constructor. Use thread safety when interacting with this landblock.
        /// </summary>
        private void SpawnDynamicShardObjects()
        {
            var dynamics = DatabaseManager.Shard.BaseDatabase.GetDynamicObjectsByLandblock(Id.Landblock);
            var factoryShardObjects = WorldObjectFactory.CreateWorldObjects(dynamics);

            actionQueue.EnqueueAction(new ActionEventDelegate(() =>
            {
                foreach (var fso in factoryShardObjects)
                    AddWorldObject(fso);
            }));
        }

        /// <summary>
        /// Spawns the semi-randomized monsters scattered around the outdoors<para />
        /// This will be called from a separate task from our constructor. Use thread safety when interacting with this landblock.
        /// </summary>
        private void SpawnEncounters()
        {
            // get the encounter spawns for this landblock
            var encounters = DatabaseManager.World.GetCachedEncountersByLandblock(Id.Landblock);

            foreach (var encounter in encounters)
            {
                var wo = WorldObjectFactory.CreateNewWorldObject(encounter.WeenieClassId);

                if (wo == null) continue;

                // holtburger vehicles fork (vehicle_landblock_budget): placed within the shared per-tick budget in a
                // landblock only vehicles have been in (continues next tick)
                ActionEventDelegate place = null;
                place = new ActionEventDelegate(() =>
                {
                    var budgeted = VehicleOnly && Vehicles.VehicleStreaming.LandblockBudget;
                    if (budgeted && !Vehicles.VehicleStreaming.BringUpBudgetLeft())
                    {
                        actionQueue.EnqueueAction(place);
                        Interlocked.Increment(ref Vehicles.VehicleStreaming.BringUpChunks);
                        return;
                    }
                    var tb = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (budgeted)
                        Vehicles.WorldTickMonitor.BeginItem();
                    PlaceEncounter(wo, encounter);
                    if (budgeted)
                    {
                        var spent = System.Diagnostics.Stopwatch.GetTimestamp() - tb;
                        Vehicles.VehicleStreaming.ChargeBringUp(spent);
                        Vehicles.VehicleStreaming.NoteHeavyAdd(wo, spent, "encounter");
                    }
                });
                actionQueue.EnqueueAction(place);
            }
        }

        private void PlaceEncounter(WorldObject wo, ACE.Database.Models.World.Encounter encounter)
        {
                {
                    var xPos = Math.Clamp(encounter.CellX * 24.0f, 0.5f, 191.5f);
                    var yPos = Math.Clamp(encounter.CellY * 24.0f, 0.5f, 191.5f);

                    var pos = new Physics.Common.Position();
                    pos.ObjCellID = (uint)(Id.Landblock << 16) | 1;
                    pos.Frame = new Physics.Animation.AFrame(new Vector3(xPos, yPos, 0), Quaternion.Identity);
                    pos.adjust_to_outside();

                    pos.Frame.Origin.Z = PhysicsLandblock.GetZ(pos.Frame.Origin);

                    wo.Location = new Position(pos.ObjCellID, pos.Frame.Origin, pos.Frame.Orientation);

                    var sortCell = LScape.get_landcell(pos.ObjCellID) as SortCell;
                    if (sortCell != null && sortCell.has_building())
                    {
                        wo.Destroy();
                        return;
                    }

                    if (PropertyManager.GetBool("override_encounter_spawn_rates").Item)
                    {
                        wo.RegenerationInterval = PropertyManager.GetDouble("encounter_regen_interval").Item;

                        wo.ReinitializeHeartbeats();

                        if (wo.Biota.PropertiesGenerator != null)
                        {
                            // While this may be ugly, it's done for performance reasons.
                            // Common weenie properties are not cloned into the bota on creation. Instead, the biota references simply point to the weenie collections.
                            // The problem here is that we want to update one of those common collection properties. If the biota is referencing the weenie collection,
                            // then we'll end up updating the global weenie (from the cache), instead of just this specific biota.
                            if (wo.Biota.PropertiesGenerator == wo.Weenie.PropertiesGenerator)
                            {
                                wo.Biota.PropertiesGenerator = new List<PropertiesGenerator>(wo.Weenie.PropertiesGenerator.Count);

                                foreach (var record in wo.Weenie.PropertiesGenerator)
                                    wo.Biota.PropertiesGenerator.Add(record.Clone());
                            }

                            foreach (var profile in wo.Biota.PropertiesGenerator)
                                profile.Delay = (float)PropertyManager.GetDouble("encounter_delay").Item;
                        }
                    }

                    if (!AddWorldObject(wo))
                        wo.Destroy();
                }
        }

        /// <summary>
        /// Loads the meshes for the landblock<para />
        /// This isn't used by ACE, but we still retain it for the following reason:<para />
        /// its useful, concise, high level overview code for everything needed to load landblocks, all their objects, scenery, polygons
        /// without getting into all of the low level methods that acclient uses to do it
        /// </summary>
        private void LoadMeshes(List<LandblockInstance> objects)
        {
            LandblockMesh = new LandblockMesh(Id);
            LoadLandObjects();
            LoadBuildings();
            LoadWeenies(objects);
            LoadScenery();
        }

        /// <summary>
        /// Loads the meshes for the static landblock objects,
        /// also known as obstacles
        /// </summary>
        private void LoadLandObjects()
        {
            LandObjects = new List<ModelMesh>();

            foreach (var obj in LandblockInfo.Objects)
                LandObjects.Add(new ModelMesh(obj.Id, obj.Frame));
        }

        /// <summary>
        /// Loads the meshes for the buildings on the landblock
        /// </summary>
        private void LoadBuildings()
        {
            Buildings = new List<ModelMesh>();

            foreach (var obj in LandblockInfo.Buildings)
                Buildings.Add(new ModelMesh(obj.ModelId, obj.Frame));
        }

        /// <summary>
        /// Loads the meshes for the weenies on the landblock
        /// </summary>
        private void LoadWeenies(List<LandblockInstance> objects)
        {
            WeenieMeshes = new List<ModelMesh>();

            foreach (var obj in objects)
            {
                var weenie = DatabaseManager.World.GetCachedWeenie(obj.WeenieClassId);
                WeenieMeshes.Add(
                    new ModelMesh(weenie.GetProperty(PropertyDataId.Setup) ?? 0,
                    new DatLoader.Entity.Frame(new Position(obj.ObjCellId, obj.OriginX, obj.OriginY, obj.OriginZ, obj.AnglesX, obj.AnglesY, obj.AnglesZ, obj.AnglesW))));
            }
        }

        /// <summary>
        /// Loads the meshes for the scenery on the landblock
        /// </summary>
        private void LoadScenery()
        {
            Scenery = Entity.Scenery.Load(this);
        }

        /// <summary>
        /// This should be called before TickLandblockGroupThreadSafeWork() and before Tick()
        /// </summary>
        public void TickPhysics(double portalYearTicks, ConcurrentBag<WorldObject> movedObjects)
        {
            if (IsDormant)
                return;

            Monitor5m.Restart();
            Monitor1h.Restart();
            monitorsRequireEventStart = false;

            ProcessPendingWorldObjectAdditionsAndRemovals();

            try
            {
                foreach (WorldObject wo in worldObjects.Values)
                {
                    // holtburger vehicles fork: a landblock an object's physics step loads here (a cell across the border)
                    // is vehicle-caused when this one is vehicle-only — unless the mover is a player on foot (decision 35)
                    TickingVehicleOnly = VehicleOnly && !(wo is Player);
                    TickingObject = wo;

                    // set to TRUE if object changes landblock
                    var landblockUpdate = wo.UpdateObjectPhysics();

                    if (landblockUpdate)
                        movedObjects.Add(wo);
                }
            }
            finally
            {
                TickingVehicleOnly = false;
                TickingObject = null;
            }

            Monitor5m.Pause();
            Monitor1h.Pause();
        }

        /// <summary>
        /// This will tick anything that can be multi-threaded safely using LandblockGroups as thread boundaries
        /// This should be called after TickPhysics() and before Tick()
        /// </summary>
        public void TickMultiThreadedWork(double currentUnixTime)
        {
            if (monitorsRequireEventStart)
            {
                Monitor5m.Restart();
                Monitor1h.Restart();
            }
            else
            {
                Monitor5m.Resume();
                Monitor1h.Resume();
            }

            var vtT0 = System.Diagnostics.Stopwatch.GetTimestamp(); // holtburger vehicles fork: per-landblock tick phases
            TickingVehicleOnly = VehicleOnly; // loads this tick causes are vehicle-caused too (LandblockManager)
            stopwatch.Restart();
            // This will consist of the following work:
            // - this.CreateWorldObjects
            // - this.SpawnDynamicShardObjects
            // - this.SpawnEncounters
            // - Adding items back onto the landblock from failed player movements: Player_Inventory.cs DoHandleActionPutItemInContainer()
            // - Executing trade between two players: Player_Trade.cs FinalizeTrade()
            actionQueue.RunActions();
            ServerPerformanceMonitor.AddToCumulativeEvent(ServerPerformanceMonitor.CumulativeEventHistoryType.Landblock_Tick_RunActions, stopwatch.Elapsed.TotalSeconds);
            var vtT1 = System.Diagnostics.Stopwatch.GetTimestamp();

            ProcessPendingWorldObjectAdditionsAndRemovals();
            ResumeDeferredDungeon(); // holtburger vehicles fork (vehicle_defer_dungeons)
            var vtT2 = System.Diagnostics.Stopwatch.GetTimestamp();

            // When a WorldObject Ticks, it can end up adding additional WorldObjects to this landblock
            if (!IsDormant)
            {
                stopwatch.Restart();
                while (sortedCreaturesByNextTick.Count > 0) // Monster_Tick()
                {
                    var first = sortedCreaturesByNextTick.First.Value;

                    // If they wanted to run before or at now
                    if (first.NextMonsterTickTime <= currentUnixTime)
                    {
                        sortedCreaturesByNextTick.RemoveFirst();
                        first.Monster_Tick(currentUnixTime);
                        sortedCreaturesByNextTick.AddLast(first); // All creatures tick at a fixed interval
                    }
                    else
                    {
                        break;
                    }
                }
                ServerPerformanceMonitor.AddToCumulativeEvent(ServerPerformanceMonitor.CumulativeEventHistoryType.Landblock_Tick_Monster_Tick, stopwatch.Elapsed.TotalSeconds);
            }
            var vtT3 = System.Diagnostics.Stopwatch.GetTimestamp();

            stopwatch.Restart();
            // holtburger vehicles fork (vehicle_landblock_budget): generator work in a landblock only vehicles have been
            // in runs within the shared per-tick budget (the rest stays due and runs next tick)
            var genBudgeted = VehicleOnly && Vehicles.VehicleStreaming.LandblockBudget;
            while (sortedGeneratorsByNextGeneratorUpdate.Count > 0)
            {
                var first = sortedGeneratorsByNextGeneratorUpdate.First.Value;

                // If they wanted to run before or at now
                if (first.NextGeneratorUpdateTime <= currentUnixTime)
                {
                    if (genBudgeted && (SpawnWarmupPending || !Vehicles.VehicleStreaming.BringUpBudgetLeft()))
                        break;
                    sortedGeneratorsByNextGeneratorUpdate.RemoveFirst();
                    if (DeferLootGenerator(first))
                    {
                        (deferredGeneratorUpdates ??= new HashSet<WorldObject>()).Add(first);
                        continue;
                    }
                    var vgT = System.Diagnostics.Stopwatch.GetTimestamp(); // holtburger vehicles fork: slow generator calls
                    first.GeneratorUpdate(currentUnixTime);
                    Vehicles.WorldTickMonitor.NoteGeneratorCall(this, first, "update", vgT);
                    if (genBudgeted)
                        Vehicles.VehicleStreaming.ChargeBringUp(System.Diagnostics.Stopwatch.GetTimestamp() - vgT);
                    //InsertWorldObjectIntoSortedGeneratorUpdateList(first);
                    sortedGeneratorsByNextGeneratorUpdate.AddLast(first);
                }
                else
                {
                    break;
                }
            }
            ServerPerformanceMonitor.AddToCumulativeEvent(ServerPerformanceMonitor.CumulativeEventHistoryType.Landblock_Tick_GeneratorUpdate, stopwatch.Elapsed.TotalSeconds);
            var vtT4 = System.Diagnostics.Stopwatch.GetTimestamp();

            stopwatch.Restart();
            while (sortedGeneratorsByNextRegeneration.Count > 0) // GeneratorRegeneration()
            {
                var first = sortedGeneratorsByNextRegeneration.First.Value;

                //Console.WriteLine($"{first.Name}.Landblock_Tick_GeneratorRegeneration({currentUnixTime})");

                // If they wanted to run before or at now
                if (first.NextGeneratorRegenerationTime <= currentUnixTime)
                {
                    if (genBudgeted && (SpawnWarmupPending || !Vehicles.VehicleStreaming.BringUpBudgetLeft()))
                        break;
                    sortedGeneratorsByNextRegeneration.RemoveFirst();
                    if (DeferLootGenerator(first))
                    {
                        (deferredGeneratorRegenerations ??= new HashSet<WorldObject>()).Add(first);
                        continue;
                    }
                    var vgT = System.Diagnostics.Stopwatch.GetTimestamp(); // holtburger vehicles fork: slow generator calls
                    first.GeneratorRegeneration(currentUnixTime);
                    Vehicles.WorldTickMonitor.NoteGeneratorCall(this, first, "regeneration", vgT);
                    if (genBudgeted)
                        Vehicles.VehicleStreaming.ChargeBringUp(System.Diagnostics.Stopwatch.GetTimestamp() - vgT);
                    InsertWorldObjectIntoSortedGeneratorRegenerationList(first); // Generators can have regnerations at different intervals
                }
                else
                {
                    break;
                }
            }
            ServerPerformanceMonitor.AddToCumulativeEvent(ServerPerformanceMonitor.CumulativeEventHistoryType.Landblock_Tick_GeneratorRegeneration, stopwatch.Elapsed.TotalSeconds);
            var vtT5 = System.Diagnostics.Stopwatch.GetTimestamp();

            // Heartbeat
            stopwatch.Restart();
            if (lastHeartBeat + heartbeatInterval <= DateTime.UtcNow)
            {
                var thisHeartBeat = DateTime.UtcNow;

                ProcessPendingWorldObjectAdditionsAndRemovals();

                // Decay world objects
                if (lastHeartBeat != DateTime.MinValue)
                {
                    foreach (var wo in worldObjects.Values)
                    {
                        if (wo.IsDecayable())
                            wo.Decay(thisHeartBeat - lastHeartBeat);
                    }
                }

                // holtburger vehicles fork: a player on foot here makes the landblock an ordinary one again
                if (VehicleOnly && players.Count > 0 && players.Exists(p => !Vehicles.VehicleManager.IsSeated(p)))
                    VehicleOnly = false;
                if (!VehicleOnly || !Vehicles.VehicleStreaming.LandblockBudget)
                    RestoreDeferredGenerators();

                if (HasPlayers)
                {
                    lastActiveTime = thisHeartBeat;
                    IsDormant = false;
                }
                else if (!Permaload && HasNoKeepAliveObjects)
                {
                    if (lastActiveTime + dormantInterval < thisHeartBeat)
                    {
                        if (!IsDormant)
                        {
                            var spellProjectiles = worldObjects.Values.Where(i => i is SpellProjectile).ToList();
                            foreach (var spellProjectile in spellProjectiles)
                            {
                                spellProjectile.PhysicsObj.set_active(false);
                                spellProjectile.Destroy();
                            }
                        }

                        IsDormant = true;
                    }
                    var unloadAfter = VehicleOnly && Vehicles.VehicleStreaming.ShortRetention ? Vehicles.VehicleStreaming.VehicleOnlyUnloadInterval : UnloadInterval;
                    if (lastActiveTime + unloadAfter < thisHeartBeat)
                        LandblockManager.AddToDestructionQueue(this);
                }

                //log.Info($"Landblock {Id.ToString()}.Tick({currentUnixTime}).Landblock_Tick_Heartbeat: thisHeartBeat: {thisHeartBeat.ToString()} | lastHeartBeat: {lastHeartBeat.ToString()} | worldObjects.Count: {worldObjects.Count()}");
                lastHeartBeat = thisHeartBeat;
            }
            ServerPerformanceMonitor.AddToCumulativeEvent(ServerPerformanceMonitor.CumulativeEventHistoryType.Landblock_Tick_Heartbeat, stopwatch.Elapsed.TotalSeconds);

            // Database Save
            stopwatch.Restart();
            if (lastDatabaseSave + databaseSaveInterval <= DateTime.UtcNow)
            {
                ProcessPendingWorldObjectAdditionsAndRemovals();

                SaveDB();
                lastDatabaseSave = DateTime.UtcNow;
            }
            ServerPerformanceMonitor.AddToCumulativeEvent(ServerPerformanceMonitor.CumulativeEventHistoryType.Landblock_Tick_Database_Save, stopwatch.Elapsed.TotalSeconds);

            VehicleTicks++;
            TickingVehicleOnly = false;
            Vehicles.WorldTickMonitor.NoteLandblockTick(this, vtT0, vtT1, vtT2, vtT3, vtT4, vtT5, System.Diagnostics.Stopwatch.GetTimestamp());

            Monitor5m.Pause();
            Monitor1h.Pause();
        }

        // holtburger vehicles fork (vehicle_landblock_budget): loot generators / loot profiles / house links waiting for a player on foot
        private HashSet<WorldObject> deferredGeneratorUpdates, deferredGeneratorRegenerations;
        private HashSet<GeneratorProfile> deferredLootProfiles;
        private List<(WorldObject house, List<ACE.Database.Models.World.LandblockInstance> objects, List<ACE.Database.Models.Shard.Biota> shardObjects, WorldObject parent)> deferredHouseLinks;

        /// <summary>Returns true the first time this profile is held.</summary>
        public bool DeferLootProfile(GeneratorProfile profile) => (deferredLootProfiles ??= new HashSet<GeneratorProfile>()).Add(profile);

        private bool DeferLootGenerator(WorldObject generator)
        {
            if (!VehicleOnly || !Vehicles.VehicleStreaming.LandblockBudget || !Vehicles.VehicleStreaming.IsLootGenerator(generator))
                return false;
            Interlocked.Increment(ref Vehicles.VehicleStreaming.LootGeneratorsDeferred);
            return true;
        }

        private void RestoreDeferredGenerators()
        {
            if (deferredHouseLinks != null && deferredHouseLinks.Count > 0)
            {
                var houses = deferredHouseLinks.ToList();
                deferredHouseLinks.Clear();
                foreach (var h in houses)
                    if (h.house != null && !h.house.IsDestroyed && worldObjects.ContainsKey(h.house.Guid))
                        h.house.ActivateLinks(h.objects, h.shardObjects, h.parent);
                PhysicsLandblock.SortObjects();
            }
            if (deferredGeneratorUpdates != null && deferredGeneratorUpdates.Count > 0)
            {
                foreach (var g in deferredGeneratorUpdates)
                    if (!g.IsDestroyed && worldObjects.ContainsKey(g.Guid))
                    {
                        InsertWorldObjectIntoSortedGeneratorUpdateList(g);
                        Interlocked.Increment(ref Vehicles.VehicleStreaming.LootGeneratorsRestored);
                    }
                deferredGeneratorUpdates.Clear();
            }
            if (deferredGeneratorRegenerations != null && deferredGeneratorRegenerations.Count > 0)
            {
                foreach (var g in deferredGeneratorRegenerations)
                    if (!g.IsDestroyed && worldObjects.ContainsKey(g.Guid))
                        InsertWorldObjectIntoSortedGeneratorRegenerationList(g);
                deferredGeneratorRegenerations.Clear();
            }
            if (deferredLootProfiles != null && deferredLootProfiles.Count > 0)
            {
                var held = deferredLootProfiles.ToList();
                deferredLootProfiles.Clear();
                foreach (var p in held)
                    if (p.Generator != null && !p.Generator.IsDestroyed && worldObjects.ContainsKey(p.Generator.Guid))
                        p.Spawn_HeartBeat();
            }
        }

        /// <summary>holtburger vehicles fork: this thread is ticking a vehicle-only landblock (a landblock it loads now
        /// — an edge object touching an unloaded neighbour — is vehicle-caused as well).</summary>
        [ThreadStatic] public static bool TickingVehicleOnly;

        /// <summary>holtburger vehicles fork (diagnostics): the object whose physics step / heartbeat / relocation this
        /// thread is running (names the cause of a landblock load in the [LOAD] log).</summary>
        [ThreadStatic] public static WorldObject TickingObject;

        /// <summary>holtburger vehicles fork: multi-threaded ticks since this landblock loaded (the world-tick monitor).</summary>
        public int VehicleTicks;
        public int WorldObjectCount => worldObjects.Count;

        /// <summary>
        /// This will tick everything that should be done single threaded on the main ACE World thread
        /// This should be called after TickPhysics() and after Tick()
        /// </summary>
        public void TickSingleThreadedWork(double currentUnixTime)
        {
            if (monitorsRequireEventStart)
            {
                Monitor5m.Restart();
                Monitor1h.Restart();
            }
            else
            {
                Monitor5m.Resume();
                Monitor1h.Resume();
            }

            ProcessPendingWorldObjectAdditionsAndRemovals();

            var vsT0 = System.Diagnostics.Stopwatch.GetTimestamp(); // holtburger vehicles fork: single-threaded split (diagnostic)
            stopwatch.Restart();
            foreach (var player in players)
                player.Player_Tick(currentUnixTime);
            ServerPerformanceMonitor.AddToCumulativeEvent(ServerPerformanceMonitor.CumulativeEventHistoryType.Landblock_Tick_Player_Tick, stopwatch.Elapsed.TotalSeconds);
            var vsT1 = System.Diagnostics.Stopwatch.GetTimestamp();
            WorldObject vsWorst = null;
            long vsWorstTicks = 0;
            var vsTiming = Vehicles.WorldTickMonitor.Active;

            stopwatch.Restart();
            try
            {
                while (sortedWorldObjectsByNextHeartbeat.Count > 0) // Heartbeat()
                {
                    var first = sortedWorldObjectsByNextHeartbeat.First.Value;

                    // If they wanted to run before or at now
                    if (first.NextHeartbeatTime <= currentUnixTime)
                    {
                        sortedWorldObjectsByNextHeartbeat.RemoveFirst();
                        // holtburger vehicles fork: what a heartbeat here loads (a generator spawning across the border) is
                        // vehicle-caused in a vehicle-only landblock, unless it is a player on foot's (decision 35)
                        TickingVehicleOnly = VehicleOnly && !(first is Player);
                        TickingObject = first;
                        var vsH0 = vsTiming ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                        first.Heartbeat(currentUnixTime);
                        if (vsTiming)
                        {
                            var spent = System.Diagnostics.Stopwatch.GetTimestamp() - vsH0;
                            if (spent > vsWorstTicks) { vsWorstTicks = spent; vsWorst = first; }
                        }
                        InsertWorldObjectIntoSortedHeartbeatList(first); // WorldObjects can have heartbeats at different intervals
                    }
                    else
                    {
                        break;
                    }
                }
            }
            finally
            {
                TickingVehicleOnly = false;
                TickingObject = null;
            }
            ServerPerformanceMonitor.AddToCumulativeEvent(ServerPerformanceMonitor.CumulativeEventHistoryType.Landblock_Tick_WorldObject_Heartbeat, stopwatch.Elapsed.TotalSeconds);
            if (vsTiming)
                Vehicles.WorldTickMonitor.NoteSingleThreaded(this, vsT0, vsT1, System.Diagnostics.Stopwatch.GetTimestamp(), vsWorst, vsWorstTicks);

            Monitor5m.RegisterEventEnd();
            Monitor1h.RegisterEventEnd();
            monitorsRequireEventStart = true;

            if (DateTime.UtcNow - last5mClear >= last5mClearInteval)
            {
                Monitor5m.ClearEventHistory();
                last5mClear = DateTime.UtcNow;
            }

            if (DateTime.UtcNow - last1hClear >= last1hClearInteval)
            {
                Monitor1h.ClearEventHistory();
                last1hClear = DateTime.UtcNow;
            }
        }

        private void ProcessPendingWorldObjectAdditionsAndRemovals()
        {
            if (pendingAdditions.Count > 0)
            {
                foreach (var kvp in pendingAdditions)
                {
                    worldObjects[kvp.Key] = kvp.Value;

                    if (kvp.Value is Player player)
                        players.Add(player);
                    else if (kvp.Value is Creature creature)
                        sortedCreaturesByNextTick.AddLast(creature);

                    InsertWorldObjectIntoSortedHeartbeatList(kvp.Value);
                    InsertWorldObjectIntoSortedGeneratorUpdateList(kvp.Value);
                    InsertWorldObjectIntoSortedGeneratorRegenerationList(kvp.Value);

                    if (kvp.Value.WeenieClassId == 80007) // Landblock KeepAlive weenie (ACE custom)
                        HasNoKeepAliveObjects = false;
                }

                pendingAdditions.Clear();
            }

            if (pendingRemovals.Count > 0)
            {
                foreach (var objectGuid in pendingRemovals)
                {
                    if (worldObjects.Remove(objectGuid, out var wo))
                    {
                        if (wo is Player player)
                            players.Remove(player);
                        else if (wo is Creature creature)
                            sortedCreaturesByNextTick.Remove(creature);

                        sortedWorldObjectsByNextHeartbeat.Remove(wo);
                        sortedGeneratorsByNextGeneratorUpdate.Remove(wo);
                        sortedGeneratorsByNextRegeneration.Remove(wo);

                        if (wo.WeenieClassId == 80007) // Landblock KeepAlive weenie (ACE custom)
                        {
                            var keepAliveObject = worldObjects.Values.FirstOrDefault(w => w.WeenieClassId == 80007);

                            if (keepAliveObject == null)
                                HasNoKeepAliveObjects = true;
                        }
                    }
                }

                pendingRemovals.Clear();
            }
        }

        private void InsertWorldObjectIntoSortedHeartbeatList(WorldObject worldObject)
        {
            // If you want to add checks to exclude certain object types from heartbeating, you would do it here
            if (worldObject.NextHeartbeatTime == double.MaxValue)
                return;

            if (sortedWorldObjectsByNextHeartbeat.Count == 0)
            {
                sortedWorldObjectsByNextHeartbeat.AddFirst(worldObject);
                return;
            }

            if (sortedWorldObjectsByNextHeartbeat.Last.Value.NextHeartbeatTime <= worldObject.NextHeartbeatTime)
            {
                sortedWorldObjectsByNextHeartbeat.AddLast(worldObject);
                return;
            }

            var currentNode = sortedWorldObjectsByNextHeartbeat.First;

            while (currentNode != null)
            {
                if (worldObject.NextHeartbeatTime <= currentNode.Value.NextHeartbeatTime)
                {
                    sortedWorldObjectsByNextHeartbeat.AddBefore(currentNode, worldObject);
                    return;
                }

                currentNode = currentNode.Next;
            }

            sortedWorldObjectsByNextHeartbeat.AddLast(worldObject); // This line really shouldn't be hit
        }

        private void InsertWorldObjectIntoSortedGeneratorUpdateList(WorldObject worldObject)
        {
            // If you want to add checks to exclude certain object types from heartbeating, you would do it here
            if (worldObject.NextGeneratorUpdateTime == double.MaxValue)
                return;

            if (sortedGeneratorsByNextGeneratorUpdate.Count == 0)
            {
                sortedGeneratorsByNextGeneratorUpdate.AddFirst(worldObject);
                return;
            }

            if (sortedGeneratorsByNextGeneratorUpdate.Last.Value.NextGeneratorUpdateTime <= worldObject.NextGeneratorUpdateTime)
            {
                sortedGeneratorsByNextGeneratorUpdate.AddLast(worldObject);
                return;
            }

            var currentNode = sortedGeneratorsByNextGeneratorUpdate.First;

            while (currentNode != null)
            {
                if (worldObject.NextGeneratorUpdateTime <= currentNode.Value.NextGeneratorUpdateTime)
                {
                    sortedGeneratorsByNextGeneratorUpdate.AddBefore(currentNode, worldObject);
                    return;
                }

                currentNode = currentNode.Next;
            }

            sortedGeneratorsByNextGeneratorUpdate.AddLast(worldObject); // This line really shouldn't be hit
        }

        private void InsertWorldObjectIntoSortedGeneratorRegenerationList(WorldObject worldObject)
        {
            // If you want to add checks to exclude certain object types from heartbeating, you would do it here
            if (worldObject.NextGeneratorRegenerationTime == double.MaxValue)
                return;

            if (sortedGeneratorsByNextRegeneration.Count == 0)
            {
                sortedGeneratorsByNextRegeneration.AddFirst(worldObject);
                return;
            }

            if (sortedGeneratorsByNextRegeneration.Last.Value.NextGeneratorRegenerationTime <= worldObject.NextGeneratorRegenerationTime)
            {
                sortedGeneratorsByNextRegeneration.AddLast(worldObject);
                return;
            }

            var currentNode = sortedGeneratorsByNextRegeneration.First;

            while (currentNode != null)
            {
                if (worldObject.NextGeneratorRegenerationTime <= currentNode.Value.NextGeneratorRegenerationTime)
                {
                    sortedGeneratorsByNextRegeneration.AddBefore(currentNode, worldObject);
                    return;
                }

                currentNode = currentNode.Next;
            }

            sortedGeneratorsByNextRegeneration.AddLast(worldObject); // This line really shouldn't be hit
        }

        public void ResortWorldObjectIntoSortedGeneratorRegenerationList(WorldObject worldObject)
        {
            if (sortedGeneratorsByNextRegeneration.Contains(worldObject))
            {
                sortedGeneratorsByNextRegeneration.Remove(worldObject);
                InsertWorldObjectIntoSortedGeneratorRegenerationList(worldObject);
            }
        }

        public void EnqueueAction(IAction action)
        {
            actionQueue.EnqueueAction(action);
        }

        /// <summary>
        /// This will fail if the wo doesn't have a valid location.
        /// </summary>
        public bool AddWorldObject(WorldObject wo)
        {
            if (wo.Location == null)
            {
                log.DebugFormat("Landblock 0x{0} failed to add 0x{1:X8} {2}. Invalid Location", Id, wo.Biota.Id, wo.Name);
                return false;
            }

            return AddWorldObjectInternal(wo);
        }

        public void AddWorldObjectForPhysics(WorldObject wo)
        {
            AddWorldObjectInternal(wo);
        }

        private bool AddWorldObjectInternal(WorldObject wo)
        {
            if (LandblockManager.CurrentlyTickingLandblockGroupsMultiThreaded)
            {
                if (CurrentLandblockGroup != null && CurrentLandblockGroup != LandblockManager.CurrentMultiThreadedTickingLandblockGroup.Value)
                {
                    // Prevent possible multi-threaded crash
                    // The following scenario can happen rarely in ACE, all in the same call stack with no ActionQueue usage:
                    // Moster successfully lands an attack on a player that procs a cloak spell
                    // The code goes through and does the LaunchSpellProjectiles() which adds the spell projectiles to (presumably) the players landblock
                    // For some unknown reason, the LandblockGroup/Thread where the monster exists seems to be a different LandblockGroup/Thread where the spells are added to.
                    // Maybe there's a player death race condition? Maybe it's a teleport race condition? I dunno.
                    // Because this happens so rarely, and, it only seems to affect cloak projectiles, and, cloak projectiles are pretty benign, we simply don't add the object, and only log it as a warning.
                    if (wo.WeenieType == WeenieType.ProjectileSpell)
                    {
                        log.Warn($"Landblock 0x{Id} entered AddWorldObjectInternal in a cross-thread operation for a ProjectileSpell. This is normally not an issue unless it's happening more than once an hour.");
                        return false;
                    }

                    log.Error($"Landblock 0x{Id} entered AddWorldObjectInternal in a cross-thread operation.");
                    log.Error($"Landblock 0x{Id} CurrentLandblockGroup: {CurrentLandblockGroup}");
                    log.Error($"LandblockManager.CurrentMultiThreadedTickingLandblockGroup.Value: {LandblockManager.CurrentMultiThreadedTickingLandblockGroup.Value}");

                    log.Error($"wo: 0x{wo.Guid}:{wo.Name} [{wo.WeenieClassId} - {wo.WeenieType}], previous landblock 0x{wo.CurrentLandblock?.Id}");

                    if (wo.WeenieType == WeenieType.ProjectileSpell)
                    {
                        if (wo.ProjectileSource != null)
                            log.Error($"wo.ProjectileSource: 0x{wo.ProjectileSource?.Guid}:{wo.ProjectileSource?.Name}, position: {wo.ProjectileSource?.Location}");

                        if (wo.ProjectileTarget != null)
                            log.Error($"wo.ProjectileTarget: 0x{wo.ProjectileTarget?.Guid}:{wo.ProjectileTarget?.Name}, position: {wo.ProjectileTarget?.Location}");
                    }

                    log.Error(System.Environment.StackTrace);

                    log.Error("PLEASE REPORT THIS TO THE ACE DEV TEAM !!!");

                    // This may still crash...
                }
            }

            wo.CurrentLandblock = this;

            var vaT0 = System.Diagnostics.Stopwatch.GetTimestamp(); // holtburger vehicles fork: add cost split
            if (wo.PhysicsObj == null)
                wo.InitPhysicsObj();
            else
                wo.PhysicsObj.set_object_guid(wo.Guid);  // re-add to ServerObjectManager
            var vaT1 = System.Diagnostics.Stopwatch.GetTimestamp();
            var vaT2 = vaT1;

            if (wo.PhysicsObj.CurCell == null)
            {
                var success = wo.AddPhysicsObj();
                vaT2 = System.Diagnostics.Stopwatch.GetTimestamp();
                if (!success)
                {
                    wo.CurrentLandblock = null;

                    if (wo.Generator != null)
                    {
                        if (log.IsDebugEnabled)
                            log.Debug($"AddWorldObjectInternal: couldn't spawn 0x{wo.Guid}:{wo.Name} [{wo.WeenieClassId} - {wo.WeenieType}] at {wo.Location.ToLOCString()} from generator {wo.Generator.WeenieClassId} - 0x{wo.Generator.Guid}:{wo.Generator.Name}");
                        wo.NotifyOfEvent(RegenerationType.PickUp); // Notify generator the generated object is effectively destroyed, use Pickup to catch both cases.
                    }
                    else if (wo.IsGenerator) // Some generators will fail random spawns if they're circumference spans over water or cliff edges
                    {
                        if (log.IsDebugEnabled)
                            log.Debug($"AddWorldObjectInternal: couldn't spawn generator 0x{wo.Guid}:{wo.Name} [{wo.WeenieClassId} - {wo.WeenieType}] at {wo.Location.ToLOCString()}");
                    }
                    else if (wo.ProjectileTarget == null && !(wo is SpellProjectile))
                        log.Warn($"AddWorldObjectInternal: couldn't spawn 0x{wo.Guid}:{wo.Name} [{wo.WeenieClassId} - {wo.WeenieType}] at {wo.Location.ToLOCString()}");

                    return false;
                }
            }

            if (!worldObjects.ContainsKey(wo.Guid))
                pendingAdditions[wo.Guid] = wo;
            else
                pendingRemovals.Remove(wo.Guid);

            // broadcast to nearby players
            var vaT3 = System.Diagnostics.Stopwatch.GetTimestamp();
            wo.NotifyPlayers();
            Vehicles.WorldTickMonitor.NoteAdd(wo, vaT0, vaT1, vaT2, vaT3, System.Diagnostics.Stopwatch.GetTimestamp());

            if (wo is Player player)
            {
                player.SetFogColor(FogColor);
                SetActive();
            }

            if (wo is Corpse && wo.Level.HasValue)
            {
                var corpseLimit = PropertyManager.GetLong("corpse_spam_limit").Item;
                var corpseList = worldObjects.Values.Union(pendingAdditions.Values).Where(w => w is Corpse && w.Level.HasValue && w.VictimId == wo.VictimId).OrderBy(w => w.CreationTimestamp);

                if (corpseList.Count() > corpseLimit)
                {
                    var corpse = GetObject(corpseList.First(w => w.TimeToRot > Corpse.EmptyDecayTime).Guid);

                    if (corpse != null)
                    {
                        log.Warn($"[CORPSE] Landblock.AddWorldObjectInternal(): {wo.Name} (0x{wo.Guid}) exceeds the per player limit of {corpseLimit} corpses for 0x{Id.Landblock:X4}. Adjusting TimeToRot for oldest {corpse.Name} (0x{corpse.Guid}), CreationTimestamp: {corpse.CreationTimestamp} ({Common.Time.GetDateTimeFromTimestamp(corpse.CreationTimestamp ?? 0).ToLocalTime():yyyy-MM-dd HH:mm:ss}), to Corpse.EmptyDecayTime({Corpse.EmptyDecayTime}).");
                        corpse.TimeToRot = Corpse.EmptyDecayTime;
                    }
                }
            }

            return true;
        }

        public void RemoveWorldObject(ObjectGuid objectId, bool adjacencyMove = false, bool fromPickup = false, bool showError = true)
        {
            RemoveWorldObjectInternal(objectId, adjacencyMove, fromPickup, showError);
        }

        /// <summary>
        /// Should only be called by physics/relocation engines -- not from player
        /// </summary>
        /// <param name="objectId">The object ID to be removed from the current landblock</param>
        /// <param name="adjacencyMove">Flag indicates if object is moving to an adjacent landblock</param>
        public void RemoveWorldObjectForPhysics(ObjectGuid objectId, bool adjacencyMove = false)
        {
            RemoveWorldObjectInternal(objectId, adjacencyMove);
        }

        private void RemoveWorldObjectInternal(ObjectGuid objectId, bool adjacencyMove = false, bool fromPickup = false, bool showError = true)
        {
            if (LandblockManager.CurrentlyTickingLandblockGroupsMultiThreaded)
            {
                if (CurrentLandblockGroup != null && CurrentLandblockGroup != LandblockManager.CurrentMultiThreadedTickingLandblockGroup.Value)
                {
                    log.Error($"Landblock 0x{Id} entered RemoveWorldObjectInternal in a cross-thread operation.");
                    log.Error($"Landblock 0x{Id} CurrentLandblockGroup: {CurrentLandblockGroup}");
                    log.Error($"LandblockManager.CurrentMultiThreadedTickingLandblockGroup.Value: {LandblockManager.CurrentMultiThreadedTickingLandblockGroup.Value}");

                    log.Error($"objectId: 0x{objectId}");

                    log.Error(System.Environment.StackTrace);

                    log.Error("PLEASE REPORT THIS TO THE ACE DEV TEAM !!!");

                    // This may still crash...
                }
            }

            if (worldObjects.TryGetValue(objectId, out var wo))
                pendingRemovals.Add(objectId);
            else if (!pendingAdditions.Remove(objectId, out wo))
            {
                if (showError)
                    log.Warn($"RemoveWorldObjectInternal: Couldn't find {objectId.Full:X8}");
                return;
            }

            wo.CurrentLandblock = null;

            // Weenies can come with a default of 0 (Instant Rot) or -1 (Never Rot). If they still have that value, we want to retain it.
            // We also want to make sure fromPickup is true so that we're not clearing out TimeToRot on server shutdown (unloads all landblocks and removed all objects).
            if (fromPickup && wo.TimeToRot.HasValue && wo.TimeToRot != 0 && wo.TimeToRot != -1)
                wo.TimeToRot = null;

            if (!adjacencyMove)
            {
                // really remove it - send message to client to remove object
                wo.EnqueueActionBroadcast(p => p.RemoveTrackedObject(wo, fromPickup));

                wo.PhysicsObj.DestroyObject();
            }
        }

        public void EmitSignal(WorldObject emitter, string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;

            foreach (var wo in worldObjects.Values.Where(w => w.HearLocalSignals).ToList())
            {
                if (emitter == wo) continue;

                if (emitter.IsWithinUseRadiusOf(wo, wo.HearLocalSignalsRadius))
                {
                    //Console.WriteLine($"{wo.Name}.EmoteManager.OnLocalSignal({emitter.Name}, {message})");
                    wo.EmoteManager.OnLocalSignal(emitter, message);
                }
            }
        }

        /// <summary>
        /// Check to see if we are close enough to interact.   Adds a fudge factor of 1.5f
        /// </summary>
        public bool WithinUseRadius(Player player, ObjectGuid targetGuid, out bool validTargetGuid, float? useRadius = null)
        {
            var target = GetObject(targetGuid);

            validTargetGuid = target != null;

            if (target != null)
                return player.IsWithinUseRadiusOf(target, useRadius);

            return false;
        }

        /// <summary>
        /// Returns landblock objects with physics initialized
        /// </summary>
        public ICollection<WorldObject> GetWorldObjectsForPhysicsHandling()
        {
            // If a missile is destroyed when it runs it's UpdateObjectPhysics(), it will remove itself from the landblock, thus, modifying the worldObjects collection.

            ProcessPendingWorldObjectAdditionsAndRemovals();

            return worldObjects.Values;
        }

        public List<WorldObject> GetAllWorldObjectsForDiagnostics()
        {
            // We do not ProcessPending here, and we return ToList() to avoid cross-thread issues.
            // This can happen if we "loadalllandblocks" and do a "serverstatus".
            return worldObjects.Values.ToList();
        }

        public WorldObject GetObject(uint objectId)
        {
            return GetObject(new ObjectGuid(objectId));
        }

        /// <summary>
        /// This will return null if the object was not found in the current or adjacent landblocks.
        /// </summary>
        public WorldObject GetObject(ObjectGuid guid, bool searchAdjacents = true)
        {
            if (pendingRemovals.Contains(guid))
                return null;

            if (worldObjects.TryGetValue(guid, out var worldObject) || pendingAdditions.TryGetValue(guid, out worldObject))
                return worldObject;

            if (searchAdjacents)
            {
                foreach (Landblock lb in Adjacents)
                {
                    if (lb != null)
                    {
                        var wo = lb.GetObject(guid, false);

                        if (wo != null)
                            return wo;
                    }
                }
            }

            return null;
        }

        public WorldObject GetWieldedObject(uint objectGuid, bool searchAdjacents = true)
        {
            return GetWieldedObject(new ObjectGuid(objectGuid), searchAdjacents); // todo fix
        }

        /// <summary>
        /// Searches this landblock (and possibly adjacents) for an ObjectGuid wielded by a creature
        /// </summary>
        public WorldObject GetWieldedObject(ObjectGuid guid, bool searchAdjacents = true)
        {
            // search creature wielded items in current landblock
            var creatures = worldObjects.Values.OfType<Creature>();
            foreach (var creature in creatures)
            {
                var wieldedItem = creature.GetEquippedItem(guid);
                if (wieldedItem != null)
                {
                    if ((wieldedItem.CurrentWieldedLocation & EquipMask.Selectable) != 0)
                        return wieldedItem;

                    return null;
                }
            }

            // try searching adjacent landblocks if not found
            if (searchAdjacents)
            {
                foreach (var adjacent in Adjacents)
                {
                    if (adjacent == null) continue;

                    var wieldedItem = adjacent.GetWieldedObject(guid, false);
                    if (wieldedItem != null)
                        return wieldedItem;
                }
            }
            return null;
        }

        public bool HasPlayers => players.Count > 0 || pendingAdditions.Values.Any(w => w is Player);

        /// <summary>
        /// Sets a landblock to active state, with the current time as the LastActiveTime
        /// </summary>
        /// <param name="isAdjacent">Public calls to this function should always set isAdjacent to false</param>
        public void SetActive(bool isAdjacent = false)
        {
            lastActiveTime = DateTime.UtcNow;
            IsDormant = false;

            if (isAdjacent || PhysicsLandblock == null || PhysicsLandblock.IsDungeon) return;

            // for outdoor landblocks, recursively call 1 iteration to set adjacents to active
            foreach (var landblock in Adjacents)
            {
                if (landblock != null)
                    landblock.SetActive(true);
            }
        }

        /// <summary>
        /// Handles the cleanup process for a landblock
        /// This method is called by LandblockManager
        /// </summary>
        public void Unload()
        {
            var landblockID = Id.Raw | 0xFFFF;

            //log.DebugFormat("Landblock.Unload({0:X8})", landblockID);

            ProcessPendingWorldObjectAdditionsAndRemovals();

            SaveDB();

            // remove all objects
            foreach (var wo in worldObjects.ToList())
            {
                if (!wo.Value.BiotaOriginatedFromOrHasBeenSavedToDatabase())
                    wo.Value.Destroy(false, true);
                else
                    RemoveWorldObjectInternal(wo.Key);
            }

            ProcessPendingWorldObjectAdditionsAndRemovals();

            actionQueue.Clear();

            // remove physics landblock
            LScape.unload_landblock(landblockID);

            PhysicsLandblock.release_shadow_objs();
        }

        public void DestroyAllNonPlayerObjects()
        {
            ProcessPendingWorldObjectAdditionsAndRemovals();

            SaveDB();

            // remove all objects
            foreach (var wo in worldObjects.Where(i => !(i.Value is Player)).ToList())
            {
                if (!wo.Value.BiotaOriginatedFromOrHasBeenSavedToDatabase())
                    wo.Value.Destroy(false);
                else
                    RemoveWorldObjectInternal(wo.Key);
            }

            ProcessPendingWorldObjectAdditionsAndRemovals();

            actionQueue.Clear();
        }

        private void SaveDB()
        {
            var biotas = new Collection<(Biota biota, ReaderWriterLockSlim rwLock)>();

            foreach (var wo in worldObjects.Values)
            {
                if (wo.IsStaticThatShouldPersistToShard() || wo.IsDynamicThatShouldPersistToShard())
                    AddWorldObjectToBiotasSaveCollection(wo, biotas);
            }

            DatabaseManager.Shard.SaveBiotasInParallel(biotas, null);
        }

        private void AddWorldObjectToBiotasSaveCollection(WorldObject wo, Collection<(Biota biota, ReaderWriterLockSlim rwLock)> biotas)
        {
            if (wo.IsExcludedFromBiotaPersistence)
                return;

            if (wo.ChangesDetected)
            {
                wo.SaveBiotaToDatabase(false);
                biotas.Add((wo.Biota, wo.BiotaDatabaseLock));
            }

            if (wo is Container container)
            {
                foreach (var item in container.Inventory.Values)
                    AddWorldObjectToBiotasSaveCollection(item, biotas);
            }
        }

        /// <summary>
        /// This is only used for very specific instances, such as broadcasting player deaths to the destination lifestone block
        /// This is a rarely used method to broadcast network messages to all of the players within a landblock,
        /// and possibly the adjacent landblocks.
        /// </summary>
        public void EnqueueBroadcast(ICollection<Player> excludeList, bool adjacents, Position pos = null, float? maxRangeSq = null, params GameMessage[] msgs)
        {
            var players = worldObjects.Values.OfType<Player>();

            // for landblock death broadcasts:
            // exclude players that have already been broadcast to within range of the death
            if (excludeList != null)
                players = players.Except(excludeList);

            // broadcast messages to player in this landblock
            foreach (var player in players)
            {
                if (pos != null && maxRangeSq != null)
                {
                    var distSq = player.Location.SquaredDistanceTo(pos);
                    if (distSq > maxRangeSq)
                        continue;
                }
                player.Session.Network.EnqueueSend(msgs);
            }

            // if applicable, iterate into adjacent landblocks
            if (adjacents)
            {
                foreach (var adjacent in this.Adjacents.Where(adj => adj != null))
                    adjacent.EnqueueBroadcast(excludeList, false, pos, maxRangeSq, msgs);
            }
        }

        private bool? isDungeon;

        /// <summary>
        /// Returns TRUE if this landblock is a dungeon,
        /// with no traversable overworld
        /// </summary>
        public bool IsDungeon
        {
            get
            {
                // return cached value
                if (isDungeon != null)
                    return isDungeon.Value;

                // hack for NW island
                // did a worldwide analysis for adding watercells into the formula,
                // but they are inconsistently defined for some of the edges of map unfortunately
                if (Id.LandblockX < 0x08 && Id.LandblockY > 0xF8)
                {
                    isDungeon = false;
                    return isDungeon.Value;
                }

                // a dungeon landblock is determined by:
                // - all heights being 0
                // - having at least 1 EnvCell (0x100+)
                // - contains no buildings
                foreach (var height in CellLandblock.Height)
                {
                    if (height != 0)
                    {
                        isDungeon = false;
                        return isDungeon.Value;
                    }
                }
                isDungeon = LandblockInfo != null && LandblockInfo.NumCells > 0 && LandblockInfo.Buildings != null && LandblockInfo.Buildings.Count == 0;
                return isDungeon.Value;
            }
        }

        private bool? hasDungeon;

        /// <summary>
        /// Returns TRUE if this landblock contains a dungeon
        //
        /// If a landblock contains both a dungeon + traversable overworld,
        /// this field will return TRUE, whereas IsDungeon will return FALSE
        /// 
        /// This property should only be used in very specific scenarios,
        /// such as determining if a landblock contains a mansion basement
        /// </summary>
        public bool HasDungeon
        {
            get
            {
                // return cached value
                if (hasDungeon != null)
                    return hasDungeon.Value;

                hasDungeon = LandblockInfo != null && LandblockInfo.NumCells > 0 && LandblockInfo.Buildings != null && LandblockInfo.Buildings.Count == 0;
                return hasDungeon.Value;
            }
        }


        public List<House> Houses = new List<House>();

        public void SetFogColor(EnvironChangeType environChangeType)
        {
            if (environChangeType.IsFog())
            {
                FogColor = environChangeType;

                foreach (var lb in Adjacents)
                    lb.FogColor = environChangeType;

                foreach(var player in players)
                {
                    player.SetFogColor(FogColor);
                }
            }
        }

        public void SendEnvironSound(EnvironChangeType environChangeType)
        {
            if (environChangeType.IsSound())
            {
                SendEnvironChange(environChangeType);

                foreach (var lb in Adjacents)
                    lb.SendEnvironChange(environChangeType);
            }
        }

        public void SendEnvironChange(EnvironChangeType environChangeType)
        {
            foreach (var player in players)
            {
                player.SendEnvironChange(environChangeType);
            }
        }

        public void SendCurrentEnviron()
        {
            foreach (var player in players)
            {
                if (FogColor.IsFog())
                {
                    player.SetFogColor(FogColor);
                }
                else
                {
                    player.SendEnvironChange(FogColor);
                }
            }
        }

        public void DoEnvironChange(EnvironChangeType environChangeType)
        {
            if (environChangeType.IsFog())
                SetFogColor(environChangeType);
            else
                SendEnvironSound(environChangeType);
        }
    }
}
