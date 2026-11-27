using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ACE.Database;
using ACE.Database.Models.Shard;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.Managers;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.Deployables;
using ACE.Server.WorldObjects;
using log4net;

namespace ACE.Server.Economy
{
    public enum DepositResourceKind : byte
    {
        Unknown = 0,
        LightSweetCrude = 1,
        HeavySourCrude = 2,
        IntermediateCrude = 3,
        PyrealOre = 4,
        IronCopperSulfide = 5,
        CokingCoalLimestone = 6,
        PreciousMetals = 7,
        SulfurSilicaGas = 8,
        KaolinPeatBrine = 9,
        RareEarthOre = 10,
    }

    public enum CrudeAssayClass : byte
    {
        None = 0,
        LightSweet = 1,
        Intermediate = 2,
        HeavySour = 3,
    }

    public sealed class SubsurfaceBasin
    {
        public string BasinId { get; init; } = "";
        public string Name { get; init; } = "";
        public byte ContinentId { get; init; }
        public uint AnchorLandblock { get; init; }
        public double WorldX { get; init; }
        public double WorldY { get; init; }
        public byte[] TerrainCodes { get; init; } = Array.Empty<byte>();
        public bool IsWetMarsh { get; init; }
    }

    public sealed class MagGravReconResult
    {
        public bool AnomalyDetected { get; init; }
        public string BasinId { get; init; } = "";
        public uint LandblockId { get; init; }
        public float GravityAnomalyMGal { get; init; }
        public float MagneticSusceptibilitySi { get; init; }
        public string Message { get; init; } = "";
    }

    public sealed class GprScanResult
    {
        public bool IsAttenuated { get; init; }
        public bool AnomalyDetected { get; init; }
        public ulong DepositId { get; init; }
        public string BasinId { get; init; } = "";
        public float DepthM { get; init; }
        public string ResourceType { get; init; } = "";
        public byte ResourceKind { get; init; }
        public string Message { get; init; } = "";
    }

    public sealed class VibroseisScanResult
    {
        public bool Succeeded { get; init; }
        public bool AnomalyDetected { get; init; }
        public ulong DepositId { get; init; }
        public string BasinId { get; init; } = "";
        public float DepthM { get; init; }
        public string ResourceType { get; init; } = "";
        public byte ResourceKind { get; init; }
        public bool CoredFlag { get; init; }
        public string Message { get; init; } = "";
    }

    public sealed class CoreSampleData
    {
        public ulong DepositId { get; init; }
        public string BasinId { get; init; } = "";
        public uint LandblockId { get; init; }
        public float DepthM { get; init; }
        public string ResourceType { get; init; } = "";
        public byte ResourceKind { get; init; }
        public bool CoredFlag { get; init; }
    }

    public sealed class AssayReport
    {
        public ulong DepositId { get; init; }
        public string BasinId { get; init; } = "";
        public string ResourceType { get; init; } = "";
        public byte ResourceKind { get; init; }
        public int GradeBps { get; init; }
        public float ApiGravity { get; init; }
        public int SulfurBps { get; init; }
        public float RemainingTonnes { get; init; }
        public CrudeAssayClass CrudeClass { get; init; }
    }

    /// <summary>
    /// Phase C (F10/F11) Subsurface Geology Registry & 4-Stage Geophysical Prospecting Pipeline.
    /// Seeds all 14 Dereth (8) + Dericost (6) subsurface basins mapped to VehicleTerrain codes.
    /// </summary>
    public static class GeologyService
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public const ulong MaxSafeDepositId = 9_007_199_254_740_991UL; // 2^53 - 1
        public const float ShallowGprMaxDepthM = 35.0f;
        public const float MagGravGridCellM = 192.0f;

        private static readonly object initLock = new();
        private static readonly ConcurrentDictionary<ulong, SubsurfaceDeposit> deposits = new();
        private static readonly ConcurrentDictionary<ulong, object> depositLocks = new();
        private static volatile bool initialized;

        private static SubsurfaceBasin Basin(
            string basinId,
            string name,
            byte continentId,
            uint anchorLandblock,
            byte[] terrainCodes,
            bool isWetMarsh = false)
        {
            var (wx, wy) = UnpackGlobalCenter(anchorLandblock, continentId);
            return new SubsurfaceBasin
            {
                BasinId = basinId,
                Name = name,
                ContinentId = continentId,
                AnchorLandblock = anchorLandblock,
                WorldX = wx,
                WorldY = wy,
                TerrainCodes = terrainCodes,
                IsWetMarsh = isWetMarsh,
            };
        }

        public static readonly IReadOnlyList<SubsurfaceBasin> Basins = new SubsurfaceBasin[]
        {
            // 8 Dereth Basins (Continent 0)
            Basin("amun_gharundim",            "A'mun & Gharu'ndim Basin",                  0, 0x8E600001u, new byte[] { 10, 11, 12, 7, 0 }, false),
            Basin("obsidian_direlands",        "Obsidian Plains & SW Direlands",            0, 0x32300001u, new byte[] { 6, 31, 0, 14, 25 }, false),
            Basin("north_direlands_esper",     "N Direlands & Esper Belt",                  0, 0x3A9A0001u, new byte[] { 13, 14, 0, 8, 1 }, false),
            Basin("aluvian_heartland",         "Aluvian Heartland & Osteth",                0, 0xA9B40001u, new byte[] { 1, 3, 9, 21, 7 }, false),
            Basin("sho_alluvial_marshes",      "Sho Alluvial & Southern Marshes",           0, 0xE74E0001u, new byte[] { 4, 5, 23, 17, 28 }, true),
            Basin("frozen_north_halaetan",     "Frozen North & Halaetan",                   0, 0x49F00001u, new byte[] { 15, 2, 27, 14, 0 }, false),
            Basin("offshore_vesayen_shelves",  "Offshore Continental Shelves & Vesayen",    0, 0xE8220001u, new byte[] { 18, 19, 20, 10, 13 }, false),
            Basin("olthoi_marae_lassel",       "Olthoi Badlands & Marae Lassel",            0, 0x21B00001u, new byte[] { 30, 21, 3, 28, 29 }, false),

            // 6 Dericost Basins (Continent 1)
            Basin("dericost_high_desert",      "High Desert Plateau",                       1, 0xB33F8001u, new byte[] { 10, 12, 11, 13, 7 }, false),
            Basin("dericost_tresimaen",        "Valley of Tresimaen",                       1, 0x937B8001u, new byte[] { 25, 26, 6, 8 }, false),
            Basin("dericost_gelid_plateau",    "Gelid Plateau",                             1, 0x8BCD8001u, new byte[] { 15, 2, 0, 14, 27 }, false),
            Basin("dericost_ashatiri_lowlands","Ashatiri Lowlands",                         1, 0x676B8001u, new byte[] { 1, 7, 0, 13, 8, 9, 14, 5 }, false),
            Basin("dericost_marshes",          "Dericost Marshes",                          1, 0x4B3F8001u, new byte[] { 4, 23, 13, 24, 29 }, true),
            Basin("dericost_nesortania_coast", "Nesortania Maritime Coast",                 1, 0x680B8001u, new byte[] { 3, 1, 10, 12, 13, 7, 0, 8 }, false),
        };

        public static IReadOnlyList<SubsurfaceBasin> AllBasins => Basins;

        private static SubsurfaceDeposit[] CreateDefaultSeedDeposits() => new SubsurfaceDeposit[]
        {
            new() { DepositId = 10101, BasinId = "amun_gharundim",             LandblockId = 0x8E600001u, DepthM =  420.0f, ResourceType = "light_sweet_crude_oil",     GradeBps = 8200, ApiGravity = 39.5f, SulfurBps =   30, RemainingTonnes = 450000.0f, CoredFlag = false },
            new() { DepositId = 10102, BasinId = "amun_gharundim",             LandblockId = 0x8F580001u, DepthM =   18.0f, ResourceType = "sulfur_silica_gas",         GradeBps = 7800, ApiGravity =  0.0f, SulfurBps = 9200, RemainingTonnes = 180000.0f, CoredFlag = false },
            new() { DepositId = 10201, BasinId = "obsidian_direlands",         LandblockId = 0x32300001u, DepthM =  180.0f, ResourceType = "pyreal_ore",                GradeBps = 8500, ApiGravity =  0.0f, SulfurBps =  120, RemainingTonnes = 120000.0f, CoredFlag = false },
            new() { DepositId = 10202, BasinId = "obsidian_direlands",         LandblockId = 0x2B120001u, DepthM = 1650.0f, ResourceType = "heavy_sour_crude_oil",      GradeBps = 7600, ApiGravity = 21.0f, SulfurBps =  220, RemainingTonnes = 380000.0f, CoredFlag = false },
            new() { DepositId = 10301, BasinId = "north_direlands_esper",      LandblockId = 0x3A9A0001u, DepthM =   95.0f, ResourceType = "iron_copper_sulfide",       GradeBps = 7400, ApiGravity =  0.0f, SulfurBps =  350, RemainingTonnes = 520000.0f, CoredFlag = false },
            new() { DepositId = 10302, BasinId = "north_direlands_esper",      LandblockId = 0x49B70001u, DepthM =   28.0f, ResourceType = "coking_coal_limestone",     GradeBps = 8100, ApiGravity =  0.0f, SulfurBps =   60, RemainingTonnes = 640000.0f, CoredFlag = false },
            new() { DepositId = 10401, BasinId = "aluvian_heartland",          LandblockId = 0xA9B40001u, DepthM =   16.0f, ResourceType = "bog_iron_coal",             GradeBps = 6800, ApiGravity =  0.0f, SulfurBps =   45, RemainingTonnes = 310000.0f, CoredFlag = false },
            new() { DepositId = 10501, BasinId = "sho_alluvial_marshes",       LandblockId = 0xE74E0001u, DepthM =  140.0f, ResourceType = "kaolin_sulfur_brine",       GradeBps = 7200, ApiGravity =  0.0f, SulfurBps =  410, RemainingTonnes = 290000.0f, CoredFlag = false },
            new() { DepositId = 10601, BasinId = "frozen_north_halaetan",      LandblockId = 0x49F00001u, DepthM =  240.0f, ResourceType = "cryo_silver_platinum",      GradeBps = 8400, ApiGravity =  0.0f, SulfurBps =   40, RemainingTonnes =  95000.0f, CoredFlag = false },
            new() { DepositId = 10602, BasinId = "frozen_north_halaetan",      LandblockId = 0x64D50001u, DepthM =  980.0f, ResourceType = "permafrost_crude_oil",      GradeBps = 7100, ApiGravity = 31.0f, SulfurBps =   80, RemainingTonnes = 260000.0f, CoredFlag = false },
            new() { DepositId = 10701, BasinId = "offshore_vesayen_shelves",   LandblockId = 0xE8220001u, DepthM = 1200.0f, ResourceType = "subsea_crude_oil",          GradeBps = 7900, ApiGravity = 36.2f, SulfurBps =   42, RemainingTonnes = 510000.0f, CoredFlag = false },
            new() { DepositId = 10801, BasinId = "olthoi_marae_lassel",        LandblockId = 0x21B00001u, DepthM =  110.0f, ResourceType = "rare_earth_ore",            GradeBps = 7000, ApiGravity =  0.0f, SulfurBps =   90, RemainingTonnes = 145000.0f, CoredFlag = false },
            new() { DepositId = 10901, BasinId = "dericost_high_desert",       LandblockId = 0xB33F8001u, DepthM = 1450.0f, ResourceType = "heavy_sour_crude_oil",      GradeBps = 8800, ApiGravity = 20.5f, SulfurBps =  240, RemainingTonnes = 920000.0f, CoredFlag = false },
            new() { DepositId = 10902, BasinId = "dericost_high_desert",       LandblockId = 0xB53E8001u, DepthM =  780.0f, ResourceType = "light_sweet_crude_oil",     GradeBps = 8400, ApiGravity = 38.0f, SulfurBps =   35, RemainingTonnes = 480000.0f, CoredFlag = false },
            new() { DepositId = 11001, BasinId = "dericost_tresimaen",         LandblockId = 0x937B8001u, DepthM =  320.0f, ResourceType = "volcanic_pyreal_sulfur",    GradeBps = 8900, ApiGravity =  0.0f, SulfurBps = 1800, RemainingTonnes = 210000.0f, CoredFlag = false },
            new() { DepositId = 11101, BasinId = "dericost_gelid_plateau",     LandblockId = 0x8BCD8001u, DepthM =  290.0f, ResourceType = "platinum_ley_crystal",      GradeBps = 9200, ApiGravity =  0.0f, SulfurBps =   20, RemainingTonnes = 130000.0f, CoredFlag = false },
            new() { DepositId = 11201, BasinId = "dericost_ashatiri_lowlands", LandblockId = 0x676B8001u, DepthM =   45.0f, ResourceType = "industrial_iron_flux_coal", GradeBps = 8600, ApiGravity =  0.0f, SulfurBps =   55, RemainingTonnes = 850000.0f, CoredFlag = false },
            new() { DepositId = 11301, BasinId = "dericost_marshes",           LandblockId = 0x4B3F8001u, DepthM =  190.0f, ResourceType = "alchemical_peat_brine",     GradeBps = 7500, ApiGravity =  0.0f, SulfurBps =  520, RemainingTonnes = 240000.0f, CoredFlag = false },
            new() { DepositId = 11401, BasinId = "dericost_nesortania_coast",  LandblockId = 0x680B8001u, DepthM =   22.0f, ResourceType = "coastal_silica_limestone",  GradeBps = 8000, ApiGravity =  0.0f, SulfurBps =   25, RemainingTonnes = 410000.0f, CoredFlag = false },
        };

        private static void EnsureInitialized()
        {
            if (!initialized)
                Initialize();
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
                        var seedRows = deposits.Values.Select(CloneDeposit).ToList();
                        var (loadedDeposits, loadedFacilities) = shardDb.SeedAndLoadGeology(seedRows);
                        foreach (var dep in loadedDeposits)
                        {
                            if (dep.DepositId <= MaxSafeDepositId)
                                deposits[dep.DepositId] = CloneDeposit(dep);
                        }
                        IndustryManager.LoadPersistedFacilities(loadedFacilities);
                        log.Info($"[GEOLOGY] Initialized {Basins.Count} subsurface basins and {deposits.Count} deposits from ace_shard.");
                    }
                    catch (Exception ex)
                    {
                        log.Warn($"[GEOLOGY] Falling back to in-memory geology seeding: {ex.Message}");
                    }
                }

                initialized = true;
            }
        }

        public static void ResetForTesting()
        {
            lock (initLock)
            {
                deposits.Clear();
                depositLocks.Clear();
                SeedInMemoryLocked();
                initialized = true;
            }
        }

        private static void SeedInMemoryLocked()
        {
            foreach (var row in CreateDefaultSeedDeposits())
            {
                if (!deposits.ContainsKey(row.DepositId))
                    deposits[row.DepositId] = CloneDeposit(row);
            }
        }

        private static (double wx, double wy) UnpackGlobalCenter(uint landblockId, byte? explicitContinent = null)
        {
            uint lbX;
            uint lbY;
            bool isDericost;

            if (landblockId <= 0xFFFFu && landblockId != 0x0001u && landblockId != 0x8001u)
            {
                lbX = (landblockId >> 8) & 0xFFu;
                lbY = landblockId & 0xFFu;
                isDericost = explicitContinent == 1;
            }
            else
            {
                lbX = (landblockId >> 24) & 0xFFu;
                lbY = (landblockId >> 16) & 0xFFu;
                isDericost = explicitContinent.HasValue
                    ? explicitContinent.Value == 1
                    : (landblockId & 0x8000u) != 0;
            }

            double wx = lbX * 192.0 + 96.0;
            double wy = (isDericost ? Vehicle.DericostYOffset : 0.0) + lbY * 192.0 + 96.0;
            return (wx, wy);
        }

        public static SubsurfaceBasin GetBasinById(string basinId)
        {
            if (string.IsNullOrWhiteSpace(basinId)) return null;
            for (int i = 0; i < Basins.Count; i++)
            {
                if (string.Equals(Basins[i].BasinId, basinId, StringComparison.OrdinalIgnoreCase))
                    return Basins[i];
            }
            return null;
        }

        public static SubsurfaceBasin GetBasinForLandblock(uint landblockId)
        {
            byte continent = (landblockId > 0xFFFFu && (landblockId & 0x8000u) != 0) ? (byte)1 : (byte)0;
            var (wx, wy) = UnpackGlobalCenter(landblockId, continent);

            SubsurfaceBasin best = null;
            double bestDistSq = double.MaxValue;
            for (int i = 0; i < Basins.Count; i++)
            {
                var b = Basins[i];
                if (b.ContinentId != continent) continue;
                double dx = wx - b.WorldX;
                double dy = wy - b.WorldY;
                double dSq = dx * dx + dy * dy;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    best = b;
                }
            }
            return best ?? Basins[0];
        }

        public static SubsurfaceBasin GetBasinForTerrain(uint landblockId, byte terrainCode)
        {
            byte continent = (landblockId > 0xFFFFu && (landblockId & 0x8000u) != 0) ? (byte)1 : (byte)0;
            var (wx, wy) = UnpackGlobalCenter(landblockId, continent);

            SubsurfaceBasin bestMatchingTerrain = null;
            double bestMatchDistSq = double.MaxValue;
            SubsurfaceBasin nearest = null;
            double nearestDistSq = double.MaxValue;

            for (int i = 0; i < Basins.Count; i++)
            {
                var b = Basins[i];
                if (b.ContinentId != continent) continue;

                double dx = wx - b.WorldX;
                double dy = wy - b.WorldY;
                double dSq = dx * dx + dy * dy;

                if (dSq < nearestDistSq)
                {
                    nearestDistSq = dSq;
                    nearest = b;
                }

                if (b.TerrainCodes != null && Array.IndexOf(b.TerrainCodes, terrainCode) >= 0 && dSq < bestMatchDistSq)
                {
                    bestMatchDistSq = dSq;
                    bestMatchingTerrain = b;
                }
            }

            if (nearest != null && nearestDistSq <= (192.0 * 12.0) * (192.0 * 12.0))
                return nearest;

            return bestMatchingTerrain ?? nearest ?? Basins[0];
        }

        public static bool IsWetMarshTerrainCode(byte terrainCode)
        {
            if (terrainCode is 4 or 5 or 16 or 17 or 18 or 19 or 20 or 22 or 23)
                return true;
            if (terrainCode < VehicleTerrain.TerrainTypeToSurfaceFamily.Length)
            {
                var fam = VehicleTerrain.TerrainTypeToSurfaceFamily[terrainCode];
                return fam == 6 || fam == 7; // Swamp or ShallowFord
            }
            return false;
        }

        public static bool IsWetMarshAttenuated(uint landblockId, byte terrainCode)
        {
            if (IsWetMarshTerrainCode(terrainCode))
                return true;

            var basin = GetBasinForLandblock(landblockId);
            return basin != null && basin.IsWetMarsh;
        }

        public static IReadOnlyList<SubsurfaceDeposit> GetAllDeposits()
        {
            EnsureInitialized();
            return deposits.Values.Select(CloneDeposit).OrderBy(d => d.DepositId).ToList();
        }

        public static SubsurfaceDeposit GetDeposit(ulong depositId)
        {
            EnsureInitialized();
            if (deposits.TryGetValue(depositId, out var dep))
            {
                var gate = depositLocks.GetOrAdd(depositId, _ => new object());
                lock (gate)
                    return CloneDeposit(dep);
            }
            return null;
        }

        public static SubsurfaceDeposit FindNearestDeposit(uint landblockId, bool shallowOnly = false)
        {
            EnsureInitialized();
            var basin = GetBasinForLandblock(landblockId);
            var candidates = deposits.Values
                .Where(d => string.Equals(d.BasinId, basin.BasinId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (shallowOnly)
                candidates = candidates.Where(d => d.DepthM <= ShallowGprMaxDepthM).ToList();

            if (candidates.Count == 0 && !shallowOnly)
                candidates = deposits.Values.ToList();

            if (candidates.Count == 0)
                return null;

            var (wx, wy) = UnpackGlobalCenter(landblockId, basin.ContinentId);
            return candidates
                .OrderBy(d =>
                {
                    var (dx, dy) = UnpackGlobalCenter(d.LandblockId, basin.ContinentId);
                    return (wx - dx) * (wx - dx) + (wy - dy) * (wy - dy);
                })
                .FirstOrDefault();
        }

        public static byte ClassifyResourceKind(string resourceType, float apiGravity, int sulfurBps)
        {
            if (string.IsNullOrWhiteSpace(resourceType))
                return (byte)DepositResourceKind.Unknown;

            var rt = resourceType.Trim().ToLowerInvariant();
            if (rt.Contains("oil") || rt.Contains("crude"))
            {
                if (apiGravity > 35.0f && sulfurBps < 50)
                    return (byte)DepositResourceKind.LightSweetCrude;
                if (apiGravity < 25.0f && sulfurBps > 150)
                    return (byte)DepositResourceKind.HeavySourCrude;
                return (byte)DepositResourceKind.IntermediateCrude;
            }
            if (rt.Contains("pyreal")) return (byte)DepositResourceKind.PyrealOre;
            if (rt.Contains("iron") || rt.Contains("copper") || rt.Contains("sulfide")) return (byte)DepositResourceKind.IronCopperSulfide;
            if (rt.Contains("coal") || rt.Contains("limestone") || rt.Contains("silica")) return (byte)DepositResourceKind.CokingCoalLimestone;
            if (rt.Contains("silver") || rt.Contains("platinum") || rt.Contains("crystal")) return (byte)DepositResourceKind.PreciousMetals;
            if (rt.Contains("gas") || rt.Contains("sulfur")) return (byte)DepositResourceKind.SulfurSilicaGas;
            if (rt.Contains("kaolin") || rt.Contains("peat") || rt.Contains("brine")) return (byte)DepositResourceKind.KaolinPeatBrine;
            if (rt.Contains("rare_earth")) return (byte)DepositResourceKind.RareEarthOre;
            return (byte)DepositResourceKind.Unknown;
        }

        public static CrudeAssayClass ClassifyCrude(string resourceType, float apiGravity, int sulfurBps)
        {
            if (string.IsNullOrWhiteSpace(resourceType))
                return CrudeAssayClass.None;
            var rt = resourceType.ToLowerInvariant();
            if (!rt.Contains("oil") && !rt.Contains("crude"))
                return CrudeAssayClass.None;
            if (apiGravity > 35.0f && sulfurBps < 50)
                return CrudeAssayClass.LightSweet;
            if (apiGravity < 25.0f && sulfurBps > 150)
                return CrudeAssayClass.HeavySour;
            return CrudeAssayClass.Intermediate;
        }

        /// <summary>Stage 1: Regional Mag-Grav Recon on 192 m landblock grid.</summary>
        public static MagGravReconResult RunMagGravRecon(uint landblockId, byte terrainCode)
        {
            EnsureInitialized();
            var basin = GetBasinForTerrain(landblockId, terrainCode);
            var dep = FindNearestDeposit(landblockId);
            if (dep == null)
            {
                return new MagGravReconResult
                {
                    AnomalyDetected = false,
                    BasinId = basin.BasinId,
                    LandblockId = landblockId,
                    Message = $"No regional subsurface anomaly detected in {basin.Name}.",
                };
            }

            bool isOil = dep.ResourceType.Contains("oil", StringComparison.OrdinalIgnoreCase) ||
                         dep.ResourceType.Contains("crude", StringComparison.OrdinalIgnoreCase);
            bool isMagnetic = dep.ResourceType.Contains("pyreal", StringComparison.OrdinalIgnoreCase) ||
                              dep.ResourceType.Contains("iron", StringComparison.OrdinalIgnoreCase);

            float mGal = isOil ? -6.4f : +8.2f;
            float sus = isMagnetic ? 0.085f : 0.004f;

            return new MagGravReconResult
            {
                AnomalyDetected = true,
                BasinId = basin.BasinId,
                LandblockId = landblockId,
                GravityAnomalyMGal = mGal,
                MagneticSusceptibilitySi = sus,
                Message = $"[Mag-Grav 192m] {basin.Name}: {mGal:+0.0;-0.0} mGal, {sus:0.000} SI anomaly ({dep.ResourceType} signature).",
            };
        }

        /// <summary>Stage 2: Shallow GPR (1-35 m). Physically attenuates in wet clay/saline marshes.</summary>
        public static GprScanResult RunGprScan(uint landblockId, byte terrainCode)
        {
            EnsureInitialized();
            var basin = GetBasinForTerrain(landblockId, terrainCode);
            bool attenuated = IsWetMarshAttenuated(landblockId, terrainCode);
            if (attenuated)
            {
                return new GprScanResult
                {
                    IsAttenuated = true,
                    AnomalyDetected = false,
                    DepositId = 0,
                    BasinId = basin.BasinId,
                    DepthM = 0f,
                    ResourceType = "",
                    ResourceKind = 0,
                    Message = $"[GPR] EM signal attenuated by conductive wet marsh/water in {basin.Name} (terrain {terrainCode}). Deploy Vibroseis Seismic (4000071).",
                };
            }

            var shallow = FindNearestDeposit(landblockId, shallowOnly: true);
            if (shallow == null || shallow.RemainingTonnes <= 0f)
            {
                return new GprScanResult
                {
                    IsAttenuated = false,
                    AnomalyDetected = false,
                    DepositId = 0,
                    BasinId = basin.BasinId,
                    DepthM = 0f,
                    ResourceType = "",
                    ResourceKind = 0,
                    Message = $"[GPR] No shallow (<= 35m) anomaly in {basin.Name}. Deeper traps require Vibroseis Seismic (4000071).",
                };
            }

            return new GprScanResult
            {
                IsAttenuated = false,
                AnomalyDetected = true,
                DepositId = shallow.DepositId,
                BasinId = shallow.BasinId,
                DepthM = shallow.DepthM,
                ResourceType = shallow.ResourceType,
                ResourceKind = ClassifyResourceKind(shallow.ResourceType, shallow.ApiGravity, shallow.SulfurBps),
                Message = $"[GPR] Shallow anomaly #{shallow.DepositId} at {shallow.DepthM:0.0}m ({shallow.ResourceType}) in {basin.Name}. Core drilling required to prove reserves.",
            };
        }

        /// <summary>Stage 3: Active Vibroseis Seismic (100-2,500 m). Penetrates wet marshes reliably.</summary>
        public static VibroseisScanResult RunVibroseisScan(uint landblockId, byte terrainCode)
        {
            EnsureInitialized();
            var basin = GetBasinForTerrain(landblockId, terrainCode);
            var dep = FindNearestDeposit(landblockId, shallowOnly: false);
            if (dep == null)
            {
                return new VibroseisScanResult
                {
                    Succeeded = true,
                    AnomalyDetected = false,
                    BasinId = basin.BasinId,
                    Message = $"[Vibroseis] Clean 10-120 Hz sweep in {basin.Name}; no structural trap detected.",
                };
            }

            return new VibroseisScanResult
            {
                Succeeded = true,
                AnomalyDetected = true,
                DepositId = dep.DepositId,
                BasinId = dep.BasinId,
                DepthM = dep.DepthM,
                ResourceType = dep.ResourceType,
                ResourceKind = ClassifyResourceKind(dep.ResourceType, dep.ApiGravity, dep.SulfurBps),
                CoredFlag = dep.CoredFlag,
                Message = $"[Vibroseis] Structural trap #{dep.DepositId} imaged at {dep.DepthM:0.0}m ({dep.ResourceType}) in {basin.Name}. Cored={dep.CoredFlag}.",
            };
        }

        /// <summary>Stage 4a: Diamond Core Drilling Rig sets cored_flag = true and recovers physical core sample.</summary>
        public static bool TryDrillCore(ulong depositId, out CoreSampleData sample, out string error)
        {
            EnsureInitialized();
            sample = null;
            error = null;

            if (!deposits.TryGetValue(depositId, out var dep))
            {
                error = $"Subsurface deposit {depositId} not found.";
                return false;
            }

            SubsurfaceDeposit snap;
            var gate = depositLocks.GetOrAdd(depositId, _ => new object());
            lock (gate)
            {
                if (dep.RemainingTonnes <= 0f)
                {
                    error = $"Deposit {depositId} is depleted (remaining_tonnes = 0).";
                    return false;
                }
                dep.CoredFlag = true;
                dep.UpdatedUtc = DateTime.UtcNow;
                snap = CloneDeposit(dep);
            }

            PersistDeposit(snap);
            sample = new CoreSampleData
            {
                DepositId = snap.DepositId,
                BasinId = snap.BasinId,
                LandblockId = snap.LandblockId,
                DepthM = snap.DepthM,
                ResourceType = snap.ResourceType,
                ResourceKind = ClassifyResourceKind(snap.ResourceType, snap.ApiGravity, snap.SulfurBps),
                CoredFlag = true,
            };
            return true;
        }

        public static bool TryDrillCoreAtLandblock(uint landblockId, out CoreSampleData sample, out string error)
        {
            var dep = FindNearestDeposit(landblockId);
            if (dep == null)
            {
                sample = null;
                error = "No subsurface deposit located near landblock.";
                return false;
            }
            return TryDrillCore(dep.DepositId, out sample, out error);
        }

        /// <summary>Stage 4b: Mobile Assay Lab proves grade, tonnage, °API gravity, and sulfur wt%.</summary>
        public static bool RunMobileAssay(ulong depositId, out AssayReport report, out string error)
        {
            EnsureInitialized();
            report = null;
            error = null;

            if (!deposits.TryGetValue(depositId, out var dep))
            {
                error = $"Deposit {depositId} not found.";
                return false;
            }

            SubsurfaceDeposit snap;
            var gate = depositLocks.GetOrAdd(depositId, _ => new object());
            lock (gate)
            {
                if (!dep.CoredFlag)
                {
                    error = $"Deposit {depositId} has not been diamond-cored yet (cored_flag = false).";
                    return false;
                }
                snap = CloneDeposit(dep);
            }

            report = new AssayReport
            {
                DepositId = snap.DepositId,
                BasinId = snap.BasinId,
                ResourceType = snap.ResourceType,
                ResourceKind = ClassifyResourceKind(snap.ResourceType, snap.ApiGravity, snap.SulfurBps),
                GradeBps = snap.GradeBps,
                ApiGravity = snap.ApiGravity,
                SulfurBps = snap.SulfurBps,
                RemainingTonnes = snap.RemainingTonnes,
                CrudeClass = ClassifyCrude(snap.ResourceType, snap.ApiGravity, snap.SulfurBps),
            };
            return true;
        }

        public static bool TryExtractFromDepositForTesting(ulong depositId, double tonnes)
            => TryExtractTonnes(depositId, tonnes, requireCored: false, out _, out _);

        public static bool TryExtractTonnes(ulong depositId, double tonnes, out double extractedTonnes, out string error)
            => TryExtractTonnes(depositId, tonnes, requireCored: true, out extractedTonnes, out error);

        public static bool TryExtractTonnes(ulong depositId, double tonnes, bool requireCored, out double extractedTonnes, out string error)
        {
            EnsureInitialized();
            extractedTonnes = 0.0;
            error = null;

            if (depositId == 0 || !double.IsFinite(tonnes) || tonnes <= 0.0)
            {
                error = "Invalid deposit ID or extraction tonnage.";
                return false;
            }

            if (!deposits.TryGetValue(depositId, out var dep))
            {
                error = $"Subsurface deposit {depositId} does not exist.";
                return false;
            }

            SubsurfaceDeposit snap;
            var gate = depositLocks.GetOrAdd(depositId, _ => new object());
            lock (gate)
            {
                if (requireCored && !dep.CoredFlag)
                {
                    error = $"Deposit {depositId} must be diamond-cored before commercial extraction.";
                    return false;
                }

                if (dep.RemainingTonnes <= 0.0f)
                {
                    error = $"Deposit {depositId} is depleted (remaining_tonnes <= 0).";
                    return false;
                }

                double actual = Math.Min(tonnes, dep.RemainingTonnes);
                dep.RemainingTonnes = (float)Math.Max(0.0, dep.RemainingTonnes - actual);
                dep.UpdatedUtc = DateTime.UtcNow;
                extractedTonnes = actual;
                snap = CloneDeposit(dep);
            }

            PersistDeposit(snap);
            return true;
        }

        public static void SetDepositForTesting(SubsurfaceDeposit custom)
        {
            if (custom == null || custom.DepositId == 0 || custom.DepositId > MaxSafeDepositId)
                return;
            EnsureInitialized();
            custom.GradeBps = Math.Clamp(custom.GradeBps, 0, 10000);
            custom.RemainingTonnes = Math.Max(0.0f, custom.RemainingTonnes);
            deposits[custom.DepositId] = CloneDeposit(custom);
        }

        public static byte ResolveTerrainCodeAt(Position pos)
        {
            if (pos == null) return 0;
            try
            {
                var (gx, gy, _) = Vehicle.ToGlobal(pos);
                uint continent = pos.LandblockId.Continent;
                int lbX = pos.LandblockId.LandblockX;
                int lbY = pos.LandblockId.LandblockY;
                var grid = VehicleTerrain.GetGrid(lbX, lbY, continent);
                if (grid?.Terrain != null && grid.Terrain.Length >= 81)
                {
                    int cx = Math.Clamp((int)Math.Round(pos.PositionX / 24.0f), 0, 8);
                    int cy = Math.Clamp((int)Math.Round(pos.PositionY / 24.0f), 0, 8);
                    var t = grid.Terrain[cx * 9 + cy];
                    return (byte)((t >> 2) & 0x1F);
                }
            }
            catch
            {
                // Fallback for unit-test environments without loaded DAT files
            }
            return 0;
        }

        public static IndustrySurveyResultMsg HandleProspectingRequest(Player player, IndustryProspecting msg, out string error)
        {
            EnsureInitialized();
            error = null;
            if (player == null || msg == null)
            {
                error = "Invalid prospecting request.";
                return null;
            }
            if (player.Location == null || player.Location.Indoors)
            {
                error = "Geophysical prospecting requires an outdoor surface position.";
                return null;
            }

            Position targetPos;
            if (msg.Cell != 0)
            {
                var targetLb = new LandblockId(msg.Cell);
                var playerLb = player.Location.LandblockId;
                if (targetLb.Indoors)
                {
                    error = "Geophysical prospecting requires an outdoor surface cell.";
                    return null;
                }
                if (targetLb.Continent != playerLb.Continent ||
                    Math.Abs(targetLb.LandblockX - playerLb.LandblockX) > 1 ||
                    Math.Abs(targetLb.LandblockY - playerLb.LandblockY) > 1)
                {
                    error = "Target prospecting cell is out of range of your position.";
                    return null;
                }

                if (msg.Position != Vector3.Zero)
                {
                    if (!float.IsFinite(msg.Position.X) || !float.IsFinite(msg.Position.Y) || !float.IsFinite(msg.Position.Z))
                    {
                        error = "Prospecting position coordinates must be finite.";
                        return null;
                    }
                    targetPos = new Position(
                        msg.Cell,
                        Math.Clamp(msg.Position.X, 0f, 191.999f),
                        Math.Clamp(msg.Position.Y, 0f, 191.999f),
                        msg.Position.Z,
                        0, 0, 0, 1);
                }
                else if (targetLb == playerLb)
                {
                    targetPos = player.Location;
                }
                else
                {
                    targetPos = new Position(msg.Cell, 96f, 96f, 0f, 0, 0, 0, 1);
                }
            }
            else
            {
                targetPos = player.Location;
            }

            uint lbId = targetPos.LandblockId.Raw;
            byte terrainCode = ResolveTerrainCodeAt(targetPos);

            DeployableKind toolKind;
            ProspectingDeployable prospectingTool = null;
            if (msg.ToolGuid == 0)
            {
                if (msg.Mode != 0)
                {
                    error = "A deployed, powered prospecting unit is required for GPR, Vibroseis, Core Drill, and Assay Lab.";
                    return null;
                }
                if (msg.ToolKind != 0 && msg.ToolKind != (uint)DeployableKind.VibroseisSeismic)
                {
                    error = "Tool-free Mag-Grav recon cannot override ToolKind.";
                    return null;
                }
                toolKind = DeployableKind.VibroseisSeismic;
            }
            else
            {
                var tool = DeployableManager.GetDeployable(msg.ToolGuid);
                if (tool is not ProspectingDeployable pd || tool.IsDestroyed || tool.IsPacked || tool.IsStowed)
                {
                    error = "Prospecting unit is unavailable or stowed.";
                    return null;
                }
                if (tool.Location == null)
                {
                    error = "Prospecting unit has no world location.";
                    return null;
                }
                var (px, py, pz) = Vehicle.ToGlobal(player.Location);
                var dist = Vector3.Distance(new Vector3((float)px, (float)py, (float)pz), tool.GlobalPosition);
                if (dist > 15.0f)
                {
                    error = "Move within 15 m of the prospecting unit.";
                    return null;
                }
                if (IndustryManager.GetPowerSpecWatts(tool.Wcid) > 0f && !tool.IsPowered)
                {
                    error = $"{tool.Name} requires an active powered MicroGrid.";
                    return null;
                }
                if (msg.ToolKind != 0 && msg.ToolKind != (uint)tool.Kind)
                {
                    error = $"ToolKind mismatch: deployed unit is {tool.Kind}, not {(DeployableKind)msg.ToolKind}.";
                    return null;
                }
                prospectingTool = pd;
                toolKind = tool.Kind;
            }

            byte flags = 0;
            ulong depositId = 0;
            byte resourceKind = 0;
            float depthM = 0f;
            uint gradeBps = 0;
            float apiGravity = 0f;
            uint sulfurBps = 0;
            float remainingTonnes = 0f;

            // Route strictly by authoritative toolKind + protocol Mode (vehicles.protocol.xml:485-486:
            // ToolKind: 38=GprScanner, 39=VibroseisSeismic, 40=DiamondCoreDrill, 41=MobileAssayLab;
            // Mode: 0=MagGravRecon (Vibroseis/recon), 1=Scan, 2=Drill, 3=Assay)
            switch (toolKind)
            {
                case DeployableKind.GprScanner:
                {
                    if (msg.Mode != 1)
                    {
                        error = "GPR Scanner requires Mode=1 (Scan).";
                        return null;
                    }
                    var gpr = RunGprScan(lbId, terrainCode);
                    if (gpr.IsAttenuated) flags |= 0x01;
                    if (gpr.AnomalyDetected) flags |= 0x02;
                    depositId = gpr.DepositId;
                    resourceKind = gpr.ResourceKind;
                    depthM = gpr.DepthM;
                    break;
                }
                case DeployableKind.VibroseisSeismic:
                {
                    if (msg.Mode == 0)
                    {
                        var recon = RunMagGravRecon(lbId, terrainCode);
                        if (recon.AnomalyDetected) flags |= 0x02;
                        var dep = FindNearestDeposit(lbId);
                        if (dep != null)
                        {
                            depositId = dep.DepositId;
                            resourceKind = ClassifyResourceKind(dep.ResourceType, dep.ApiGravity, dep.SulfurBps);
                            depthM = dep.DepthM;
                        }
                    }
                    else if (msg.Mode == 1)
                    {
                        var seis = RunVibroseisScan(lbId, terrainCode);
                        if (seis.AnomalyDetected) flags |= 0x02;
                        if (seis.CoredFlag) flags |= 0x04;
                        depositId = seis.DepositId;
                        resourceKind = seis.ResourceKind;
                        depthM = seis.DepthM;
                    }
                    else
                    {
                        error = "Vibroseis Seismic requires Mode=0 (Mag-Grav Recon) or Mode=1 (Scan).";
                        return null;
                    }
                    break;
                }
                case DeployableKind.DiamondCoreDrill:
                {
                    if (msg.Mode != 2)
                    {
                        error = "Diamond Core Drill requires Mode=2 (Drill).";
                        return null;
                    }
                    if (!TryDrillCoreAtLandblock(lbId, out var core, out error))
                        return null;
                    if (prospectingTool != null)
                    {
                        prospectingTool.CoreDepositId = core.DepositId;
                        prospectingTool.CoreBasinId = core.BasinId;
                    }
                    flags |= 0x02 | 0x04;
                    depositId = core.DepositId;
                    resourceKind = core.ResourceKind;
                    depthM = core.DepthM;
                    break;
                }
                case DeployableKind.MobileAssayLab:
                {
                    if (msg.Mode != 3)
                    {
                        error = "Mobile Assay Lab requires Mode=3 (Assay).";
                        return null;
                    }
                    var nearest = FindNearestDeposit(lbId);
                    if (nearest == null || !RunMobileAssay(nearest.DepositId, out var assay, out error))
                    {
                        error ??= "No cored deposit available for Mobile Assay Lab.";
                        return null;
                    }
                    if (prospectingTool != null)
                        prospectingTool.CoreAssayed = true;
                    flags |= 0x02 | 0x04;
                    depositId = assay.DepositId;
                    resourceKind = assay.ResourceKind;
                    depthM = nearest.DepthM;
                    gradeBps = (uint)assay.GradeBps;
                    apiGravity = assay.ApiGravity;
                    sulfurBps = (uint)assay.SulfurBps;
                    remainingTonnes = assay.RemainingTonnes;
                    break;
                }
                default:
                    error = $"Unsupported prospecting tool kind {toolKind}.";
                    return null;
            }

            return new IndustrySurveyResultMsg
            {
                DepositId = Math.Min(depositId, MaxSafeDepositId),
                LandblockId = SiegeManager.PackOriginLandblockId(new LandblockId(lbId)),
                ToolKind = (uint)toolKind,
                Flags = flags,
                TerrainCode = terrainCode,
                ResourceKind = resourceKind,
                Reserved = 0,
                DepthM = depthM,
                GradeBps = gradeBps,
                ApiGravity = apiGravity,
                SulfurBps = sulfurBps,
                RemainingTonnes = remainingTonnes,
            };
        }

        private static void PersistDeposit(SubsurfaceDeposit snapshot)
        {
            try
            {
                DatabaseManager.Shard?.EnqueueSubsurfaceDepositUpsert(snapshot);
            }
            catch (Exception ex)
            {
                log.Warn($"[GEOLOGY] Failed to enqueue SubsurfaceDeposit upsert: {ex.Message}");
            }
        }

        private static SubsurfaceDeposit CloneDeposit(SubsurfaceDeposit d) => new()
        {
            DepositId = d.DepositId,
            BasinId = d.BasinId,
            LandblockId = d.LandblockId,
            DepthM = d.DepthM,
            ResourceType = d.ResourceType,
            GradeBps = Math.Clamp(d.GradeBps, 0, 10000),
            ApiGravity = d.ApiGravity,
            SulfurBps = d.SulfurBps,
            RemainingTonnes = Math.Max(0.0f, d.RemainingTonnes),
            CoredFlag = d.CoredFlag,
            UpdatedUtc = d.UpdatedUtc,
        };
    }
}
