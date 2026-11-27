using System;
using System.Collections.Generic;
using ACE.Entity;
using ACE.Server.Managers;
using ACE.Server.Vehicles;
using ACE.Server.WorldObjects;

namespace ACE.Server.Economy
{
    public enum TownTier
    {
        Village = 1,
        RegionalHub = 2,
        CapitalPort = 3,
    }

    public sealed record TownDefinition(
        uint TownId,
        string Name,
        string Continent,
        byte ContinentId,
        uint AnchorLandblock,
        double WorldX,
        double WorldY,
        double WorldZ,
        int BaseVendorCount,
        TownTier Tier,
        string Province);

    /// <summary>
    /// Canonical 101-town registry (60 Dereth + 41 Dericost) and Sphere of Influence (SOI) spatial resolver.
    /// Exempts indoor dungeon landblocks while preserving town building interiors on overworld landblocks.
    /// </summary>
    public static class TownRegistry
    {
        public static int GetSupplyDrainPerHour(TownTier tier) => tier switch
        {
            TownTier.CapitalPort => 200,
            TownTier.RegionalHub => 100,
            _ => 40,
        };

        private static TownDefinition New(
            uint id,
            string name,
            string continent,
            byte continentId,
            uint anchorLandblock,
            double x,
            double y,
            double z,
            int vendors,
            TownTier tier,
            string province)
            => new(id, name, continent, continentId, anchorLandblock, x, y, z, vendors, tier, province);

        public static readonly IReadOnlyList<TownDefinition> AllTowns = new TownDefinition[]
        {
            // 1..60: Dereth primary towns (49 overworld POIs >= 3v + 10 non-POI clusters >= 3v + Tou-Tou)
            New(1, "Holtburg", "Dereth", 0, 0xA9B40001u, 32532.0, 34567.1, 94.0, 38, TownTier.CapitalPort, "Dereth"),
            New(2, "Sanamar", "Dereth", 0, 0x33D90001u, 9851.1, 41764.3, 52.0, 34, TownTier.CapitalPort, "Dereth"),
            New(3, "Hebian-To", "Dereth", 0, 0xE64E0001u, 44298.3, 15137.9, 20.0, 31, TownTier.CapitalPort, "Dereth"),
            New(4, "Zaikhal", "Dereth", 0, 0x80900001u, 24640.9, 27703.7, 124.0, 29, TownTier.CapitalPort, "Dereth"),
            New(5, "Shoushi", "Dereth", 0, 0xDA550001u, 41940.8, 16419.0, 20.0, 27, TownTier.CapitalPort, "Dereth"),
            New(6, "Cragstone", "Dereth", 0, 0xBB9F0001u, 36073.4, 30696.3, 54.0, 26, TownTier.CapitalPort, "Dereth"),
            New(7, "Yaraq", "Dereth", 0, 0x7D640001u, 24031.9, 19304.6, 11.9, 25, TownTier.CapitalPort, "Dereth"),
            New(8, "Glenden Wood", "Dereth", 0, 0xA0A40001u, 30816.3, 31607.8, 60.0, 24, TownTier.CapitalPort, "Dereth"),
            New(9, "Arwic", "Dereth", 0, 0xC6A90001u, 38062.8, 32452.2, 42.0, 22, TownTier.CapitalPort, "Dereth"),
            New(10, "Rithwic", "Dereth", 0, 0xC98C0001u, 38705.7, 27070.3, 22.0, 21, TownTier.RegionalHub, "Dereth"),
            New(11, "Qalaba'r", "Dereth", 0, 0x97220001u, 29160.4, 6552.6, 102.0, 19, TownTier.RegionalHub, "Dereth"),
            New(12, "Eastham", "Dereth", 0, 0xCE940001u, 39703.1, 28528.6, 17.4, 18, TownTier.RegionalHub, "Dereth"),
            New(13, "Samsur", "Dereth", 0, 0x977B0001u, 29017.8, 23689.9, 0.0, 18, TownTier.RegionalHub, "Dereth"),
            New(14, "Yanshi", "Dereth", 0, 0xB46F0001u, 34635.2, 21436.1, 34.7, 18, TownTier.RegionalHub, "Dereth"),
            New(15, "Lytelthorpe", "Dereth", 0, 0xC0800001u, 36875.7, 24731.6, 33.0, 17, TownTier.RegionalHub, "Dereth"),
            New(16, "Al-Arqas", "Dereth", 0, 0x8F580001u, 27639.9, 16956.2, 9.3, 16, TownTier.RegionalHub, "Dereth"),
            New(17, "Baishi", "Dereth", 0, 0xCE410001u, 39564.6, 12632.8, 55.1, 16, TownTier.RegionalHub, "Dereth"),
            New(18, "Nanto", "Dereth", 0, 0xE63E0001u, 44257.0, 11941.7, 74.5, 16, TownTier.RegionalHub, "Dereth"),
            New(19, "Candeth Keep", "Dereth", 0, 0x2B120001u, 8387.3, 3499.5, 52.4, 15, TownTier.RegionalHub, "Dereth"),
            New(20, "Khayyaban", "Dereth", 0, 0x9F440001u, 30618.0, 13080.6, 31.9, 15, TownTier.RegionalHub, "Dereth"),
            New(21, "Lin", "Dereth", 0, 0xDC3C0001u, 42299.7, 11530.8, 19.0, 15, TownTier.RegionalHub, "Dereth"),
            New(22, "Sawato", "Dereth", 0, 0xC95B0001u, 38606.8, 17472.3, 12.0, 15, TownTier.RegionalHub, "Dereth"),
            New(23, "Uziz", "Dereth", 0, 0xA2600001u, 31286.9, 18519.9, 20.0, 15, TownTier.RegionalHub, "Dereth"),
            New(24, "Ayan Baqur", "Dereth", 0, 0x11330001u, 3352.1, 9958.2, 64.8, 14, TownTier.RegionalHub, "Dereth"),
            New(25, "Dryreach", "Dereth", 0, 0xDA750001u, 41988.0, 22524.0, 18.0, 14, TownTier.RegionalHub, "Dereth"),
            New(26, "Tufa", "Dereth", 0, 0x876C0001u, 25922.0, 20922.9, 18.0, 14, TownTier.RegionalHub, "Dereth"),
            New(27, "Mayoi", "Dereth", 0, 0xE6320001u, 44267.4, 9610.8, 29.9, 13, TownTier.RegionalHub, "Dereth"),
            New(28, "Al-Jalima", "Dereth", 0, 0x85880001u, 25656.4, 26207.5, 90.0, 12, TownTier.RegionalHub, "Dereth"),
            New(29, "Xarabydun", "Dereth", 0, 0x934B0001u, 28332.3, 14406.1, 18.1, 12, TownTier.RegionalHub, "Dereth"),
            New(30, "Kara", "Dereth", 0, 0xBA170001u, 35893.2, 4419.2, 167.7, 11, TownTier.RegionalHub, "Dereth"),
            New(31, "Stonehold", "Dereth", 0, 0x64D50001u, 19230.0, 40946.0, 78.0, 11, TownTier.RegionalHub, "Dereth"),
            New(32, "Wai Jhou", "Dereth", 0, 0x3F310001u, 12152.3, 9576.1, 2.9, 11, TownTier.RegionalHub, "Dereth"),
            New(33, "Kryst", "Dereth", 0, 0xE8220001u, 44676.7, 6565.9, 20.1, 9, TownTier.Village, "Dereth"),
            New(34, "Silyun", "Dereth", 0, 0x26EC0001u, 7471.9, 45422.3, 80.0, 9, TownTier.Village, "Dereth"),
            New(35, "Eastwatch", "Dereth", 0, 0x49F00001u, 14086.0, 46150.0, 170.0, 8, TownTier.Village, "Dereth"),
            New(36, "Fort Tethana", "Dereth", 0, 0x26810001u, 7373.7, 24876.1, 240.0, 8, TownTier.Village, "Dereth"),
            New(37, "Plateau Village", "Dereth", 0, 0x49B70001u, 14116.1, 35156.8, 238.6, 8, TownTier.Village, "Dereth"),
            New(38, "Westwatch", "Dereth", 0, 0x23DA0001u, 6860.9, 41942.0, 2.0, 8, TownTier.Village, "Dereth"),
            New(39, "Ahurenga", "Dereth", 0, 0x0FB90001u, 2923.0, 35528.6, 0.0, 7, TownTier.Village, "Dereth"),
            New(40, "Bluespire", "Dereth", 0, 0x21B00001u, 6384.2, 33957.9, 0.0, 7, TownTier.Village, "Dereth"),
            New(41, "Timaru", "Dereth", 0, 0x1DB60001u, 5639.4, 35078.3, 90.0, 7, TownTier.Village, "Dereth"),
            New(42, "Linvak Tukal", "Dereth", 0, 0xA21E0001u, 31187.0, 5798.0, 560.4, 6, TownTier.Village, "Dereth"),
            New(43, "Oolutanga's Refuge", "Dereth", 0, 0xF6820001u, 47377.7, 25009.9, 58.0, 6, TownTier.Village, "Dereth"),
            New(44, "Redspire", "Dereth", 0, 0x17B20001u, 4548.6, 34201.8, 44.0, 6, TownTier.Village, "Dereth"),
            New(45, "Greenspire", "Dereth", 0, 0x2BB50001u, 8435.0, 34838.6, 0.0, 5, TownTier.Village, "Dereth"),
            New(46, "MacNiall's Freehold", "Dereth", 0, 0xF2240001u, 46545.8, 6945.0, 0.0, 5, TownTier.Village, "Dereth"),
            New(47, "Merwart Village", "Dereth", 0, 0xC9E30001u, 38651.5, 43642.9, 14.1, 5, TownTier.Village, "Dereth"),
            New(48, "Neydisa Castle", "Dereth", 0, 0x95D60001u, 28754.9, 41159.3, 99.8, 5, TownTier.Village, "Dereth"),
            New(49, "West Outpost", "Dereth", 0, 0x5A9C0001u, 17303.5, 30029.1, 6.0, 5, TownTier.Village, "Dereth"),
            New(50, "Bandit Castle", "Dereth", 0, 0xBDD00001u, 36304.9, 40056.5, 115.1, 4, TownTier.Village, "Dereth"),
            New(51, "Beach Fort", "Dereth", 0, 0x42DE0001u, 12697.0, 42708.5, 0.0, 4, TownTier.Village, "Dereth"),
            New(52, "Crater Lake Village", "Dereth", 0, 0x90D00001u, 27707.0, 40042.7, 285.8, 4, TownTier.Village, "Dereth"),
            New(53, "Fiun Outpost", "Dereth", 0, 0x38F70001u, 10843.0, 47478.0, -0.1, 4, TownTier.Village, "Dereth"),
            New(54, "Yanshi South Outpost", "Dereth", 0, 0xB6650001u, 35085.7, 19535.1, 14.5, 4, TownTier.Village, "Dereth"),
            New(55, "Highlands Trading Post", "Dereth", 0, 0x7ACA0001u, 23475.5, 38811.1, 200.0, 3, TownTier.Village, "Dereth"),
            New(56, "Nanto South Camp", "Dereth", 0, 0xE3370001u, 43738.1, 10694.2, 104.0, 3, TownTier.Village, "Dereth"),
            New(57, "Neydisa South Camp", "Dereth", 0, 0x8CDD0001u, 26988.2, 42587.1, 70.7, 3, TownTier.Village, "Dereth"),
            New(58, "Sanamar West Outpost", "Dereth", 0, 0x3ED50001u, 12082.0, 40990.8, 1.0, 3, TownTier.Village, "Dereth"),
            New(59, "Yanshi North Outpost", "Dereth", 0, 0xB9730001u, 35676.6, 21712.5, 22.0, 3, TownTier.Village, "Dereth"),
            New(60, "Tou-Tou", "Dereth", 0, 0xF5590001u, 47192.6, 17168.8, 20.0, 0, TownTier.Village, "Dereth"),

            // 61..101: Dericost (41 towns from dericost_towns_index.json across 6 provinces)
            New(61, "Vasmora", "Dericost", 1, 0x2CB28001u, 8636.4, 103272.7, 411.9, 5, TownTier.Village, "Gelid Plateau"),
            New(62, "Frore", "Dericost", 1, 0x3FE78001u, 12272.7, 113454.5, 433.9, 5, TownTier.Village, "Gelid Plateau"),
            New(63, "Frisirth", "Dericost", 1, 0x52C08001u, 15909.1, 105818.2, 453.8, 5, TownTier.Village, "Gelid Plateau"),
            New(64, "Minesh", "Dericost", 1, 0x65DA8001u, 19545.5, 110909.1, 508.2, 5, TownTier.Village, "Gelid Plateau"),
            New(65, "Kelnir", "Dericost", 1, 0x78CD8001u, 23181.8, 108363.6, 482.9, 5, TownTier.Village, "Gelid Plateau"),
            New(66, "Gelid-Keep", "Dericost", 1, 0x8BCD8001u, 26818.2, 108363.6, 588.6, 5, TownTier.Village, "Gelid Plateau"),
            New(67, "Coldwatch", "Dericost", 1, 0x9EDA8001u, 30454.5, 110909.1, 569.7, 5, TownTier.Village, "Gelid Plateau"),
            New(68, "Boreal-Spires", "Dericost", 1, 0xB1C08001u, 34090.9, 105818.2, 408.7, 5, TownTier.Village, "Gelid Plateau"),
            New(69, "Saliane", "Dericost", 1, 0xC4E78001u, 37727.3, 113454.5, 295.5, 5, TownTier.Village, "Gelid Plateau"),
            New(70, "Glacier-Reach", "Dericost", 1, 0xD7B28001u, 41363.6, 103272.7, 533.9, 5, TownTier.Village, "Gelid Plateau"),
            New(71, "Antaoc", "Dericost", 1, 0x1A6B8001u, 5111.1, 89555.6, 89.8, 5, TownTier.Village, "Ashatiri Lowlands"),
            New(72, "Hirschi", "Dericost", 1, 0x259C8001u, 7222.2, 98888.9, 94.4, 5, TownTier.Village, "Ashatiri Lowlands"),
            New(73, "Nehane", "Dericost", 1, 0x307B8001u, 9333.3, 92666.7, 126.4, 5, TownTier.Village, "Ashatiri Lowlands"),
            New(74, "Stone-Cleft", "Dericost", 1, 0x3B8B8001u, 11444.4, 95777.8, 128.0, 5, TownTier.Village, "Ashatiri Lowlands"),
            New(75, "Iron-Garrison", "Dericost", 1, 0x468B8001u, 13555.6, 95777.8, 175.0, 5, TownTier.Village, "Ashatiri Lowlands"),
            New(76, "Grymar's Stand", "Dericost", 1, 0x517B8001u, 15666.7, 92666.7, 62.7, 5, TownTier.Village, "Ashatiri Lowlands"),
            New(77, "Cynreft", "Dericost", 1, 0x5C9C8001u, 17777.8, 98888.9, 109.9, 5, TownTier.Village, "Ashatiri Lowlands"),
            New(78, "High-Quarry", "Dericost", 1, 0x676B8001u, 19888.9, 89555.6, 102.8, 5, TownTier.Village, "Ashatiri Lowlands"),
            New(79, "Cannthalo", "Dericost", 1, 0x766B8001u, 22777.8, 89555.6, 157.2, 5, TownTier.Village, "Valley of Tresimaen"),
            New(80, "Zemal Foothills", "Dericost", 1, 0x859C8001u, 25555.6, 98888.9, 132.2, 5, TownTier.Village, "Valley of Tresimaen"),
            New(81, "Tresimaen", "Dericost", 1, 0x937B8001u, 28333.3, 92666.7, 157.0, 5, TownTier.Village, "Valley of Tresimaen"),
            New(82, "Hendrel's Gate", "Dericost", 1, 0xA28B8001u, 31111.1, 95777.8, 251.5, 5, TownTier.Village, "Valley of Tresimaen"),
            New(83, "Obsidian-Bluff", "Dericost", 1, 0xB08B8001u, 33888.9, 95777.8, 150.6, 5, TownTier.Village, "Valley of Tresimaen"),
            New(84, "Ash-Haven", "Dericost", 1, 0xBE7B8001u, 36666.7, 92666.7, 190.8, 5, TownTier.Village, "Valley of Tresimaen"),
            New(85, "Sulfur-Springs", "Dericost", 1, 0xCD9C8001u, 39444.4, 98888.9, 50.7, 5, TownTier.Village, "Valley of Tresimaen"),
            New(86, "Orisis-Deep", "Dericost", 1, 0xDB6B8001u, 42222.2, 89555.6, 130.4, 5, TownTier.Village, "Valley of Tresimaen"),
            New(87, "Daralet", "Dericost", 1, 0x1A2D8001u, 5142.9, 77714.3, 6.0, 5, TownTier.Village, "Dericost Marshes"),
            New(88, "Fen-Gate", "Dericost", 1, 0x2B518001u, 8285.7, 84571.4, 87.4, 5, TownTier.Village, "Dericost Marshes"),
            New(89, "Mhoire-Crosse", "Dericost", 1, 0x3B3F8001u, 11428.6, 81142.9, 64.4, 5, TownTier.Village, "Dericost Marshes"),
            New(90, "Bog-Haven", "Dericost", 1, 0x4B3F8001u, 14571.4, 81142.9, 50.6, 5, TownTier.Village, "Dericost Marshes"),
            New(91, "Weeping-Creek", "Dericost", 1, 0x5C518001u, 17714.3, 84571.4, 19.5, 5, TownTier.Village, "Dericost Marshes"),
            New(92, "Mire-Watch", "Dericost", 1, 0x6C2D8001u, 20857.1, 77714.3, 10.3, 5, TownTier.Village, "Dericost Marshes"),
            New(93, "Shakrassekor", "Dericost", 1, 0x922D8001u, 28142.9, 77714.3, 267.4, 5, TownTier.Village, "The High Desert Plateau"),
            New(94, "Berkesh", "Dericost", 1, 0xA2518001u, 31285.7, 84571.4, 220.8, 5, TownTier.Village, "The High Desert Plateau"),
            New(95, "Ayn Tayan", "Dericost", 1, 0xB33F8001u, 34428.6, 81142.9, 280.7, 5, TownTier.Village, "The High Desert Plateau"),
            New(96, "Harebach Crose", "Dericost", 1, 0xC33F8001u, 37571.4, 81142.9, 308.3, 5, TownTier.Village, "The High Desert Plateau"),
            New(97, "Sand-Bastion", "Dericost", 1, 0xD4518001u, 40714.3, 84571.4, 277.5, 5, TownTier.Village, "The High Desert Plateau"),
            New(98, "Pines-Foot", "Dericost", 1, 0xE42D8001u, 43857.1, 77714.3, 169.1, 5, TownTier.Village, "The High Desert Plateau"),
            New(99, "Nesortania", "Dericost", 1, 0x680B8001u, 20000.0, 71125.0, 9.6, 5, TownTier.Village, "Nesortania Maritime Coast"),
            New(100, "Galleys-Anchorage", "Dericost", 1, 0x82138001u, 25000.0, 72750.0, 57.5, 5, TownTier.Village, "Nesortania Maritime Coast"),
            New(101, "South-Haven", "Dericost", 1, 0x9C1C8001u, 30000.0, 74375.0, 6.0, 5, TownTier.Village, "Nesortania Maritime Coast"),
        };

        private static readonly Dictionary<uint, TownDefinition> TownsById;
        private static readonly Dictionary<string, TownDefinition> TownsByName;
        private static readonly List<TownDefinition> DerethTowns = new();
        private static readonly List<TownDefinition> DericostTowns = new();

        private static readonly Dictionary<string, string> NameAliases = new(StringComparer.OrdinalIgnoreCase)
        {
            { "Hebian-to", "Hebian-To" },
            { "Qalabar", "Qalaba'r" },
            { "Plateau", "Plateau Village" },
            { "Fiun", "Fiun Outpost" },
            { "Freehold", "MacNiall's Freehold" },
            { "Refuge", "Oolutanga's Refuge" },
            { "Neydisa", "Neydisa Castle" },
            { "Outpost", "West Outpost" },
        };

        static TownRegistry()
        {
            TownsById = new Dictionary<uint, TownDefinition>(AllTowns.Count);
            TownsByName = new Dictionary<string, TownDefinition>(AllTowns.Count, StringComparer.OrdinalIgnoreCase);

            foreach (var town in AllTowns)
            {
                TownsById[town.TownId] = town;
                TownsByName[town.Name] = town;
                if (town.ContinentId == 1)
                    DericostTowns.Add(town);
                else
                    DerethTowns.Add(town);
            }
        }

        public static TownDefinition GetById(uint townId)
            => TownsById.TryGetValue(townId, out var town) ? town : null;

        public static TownDefinition FindByName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;

            var trimmed = name.Trim();
            if (TownsByName.TryGetValue(trimmed, out var direct))
                return direct;

            if (NameAliases.TryGetValue(trimmed, out var canonical) && TownsByName.TryGetValue(canonical, out var aliased))
                return aliased;

            return null;
        }

        public static bool IsDungeonLandblock(ushort lb)
        {
            var lbX = (lb >> 8) & 0xFF;
            var lbY = lb & 0xFF;
            return lbX <= 3 || lbY <= 4 || lb == 0x596B || lb == 0x89F4 || lb == 0x5660 || (lb >= 0x5360 && lb <= 0x5369) || HouseManager.ApartmentBlocks.ContainsKey(lb);
        }

        /// <summary>
        /// Returns true ONLY for indoor cells inside dedicated dungeon landblocks (Town Network,
        /// Societies, Marketplace, Gauntlet, etc.). Returns false for indoor cells inside town
        /// buildings on overworld landblocks (e.g., Holtburg/Yaraq/Sanamar shops).
        /// </summary>
        public static bool IsDungeonCell(uint objCellId)
        {
            if ((objCellId & 0x8000u) != 0)
                return false;

            if ((objCellId & 0x7FFFu) < 0x100u)
                return false;

            var lb = (ushort)(objCellId >> 16);
            return IsDungeonLandblock(lb);
        }

        /// <summary>
        /// Maps interior residential apartment hall landblocks (HouseManager.ApartmentBlocks)
        /// to their parent overworld hub town so Slumlord purchases and rent route cleanly.
        /// </summary>
        public static bool TryResolveApartmentTownId(ushort landblock, out uint townId)
        {
            if (landblock >= 0x5360 && landblock <= 0x5369)
            {
                townId = 6; // Cragstone (Sanctum Residential Halls)
                return true;
            }
            if (landblock >= 0x7200 && landblock <= 0x7B00 && (landblock & 0xFF) == 0)
            {
                townId = 8; // Glenden Wood (Atrium Residential Halls)
                return true;
            }
            if (landblock >= 0x7C00 && landblock <= 0x8500 && (landblock & 0xFF) == 0)
            {
                townId = 20; // Khayyaban (Oriel Residential Halls)
                return true;
            }
            if (landblock >= 0x8600 && landblock <= 0x8F00 && (landblock & 0xFF) == 0)
            {
                townId = 15; // Lytelthorpe (Haven Residential Halls)
                return true;
            }
            if (landblock >= 0x9000 && landblock <= 0x9900 && (landblock & 0xFF) == 0)
            {
                townId = 13; // Samsur (Victory Residential Halls)
                return true;
            }
            if (HouseManager.ApartmentBlocks.ContainsKey(landblock))
            {
                townId = 1; // Fallback Holtburg
                return true;
            }

            townId = 0;
            return false;
        }

        public static TownDefinition ResolveTown(WorldObject obj)
        {
            if (obj?.Location == null)
                return null;

            if (obj.CurrentLandblock?.IsDungeon == true && obj is not SlumLord)
                return null;

            return ResolveTown(obj.Location, includeApartments: obj is SlumLord);
        }

        public static TownDefinition ResolveTown(Position pos, bool includeApartments = false)
        {
            if (pos == null)
                return null;

            return ResolveTown(pos.Cell, pos.PositionX, pos.PositionY, includeApartments);
        }

        public static TownDefinition ResolveTown(uint objCellId, float originX, float originY, bool includeApartments = false)
        {
            var lb = (ushort)(objCellId >> 16);

            if (includeApartments && TryResolveApartmentTownId(lb, out var aptTownId))
                return GetById(aptTownId);

            if (IsDungeonCell(objCellId))
                return null;

            var isDericost = (objCellId & 0x8000u) != 0;
            var lbX = (objCellId >> 24) & 0xFFu;
            var lbY = (objCellId >> 16) & 0xFFu;
            var gx = lbX * 192.0 + originX;
            var gy = (isDericost ? Vehicle.DericostYOffset : 0.0) + lbY * 192.0 + originY;

            return ResolveTownGlobal(gx, gy);
        }

        public static TownDefinition ResolveTownGlobal(double gx, double gy)
        {
            var list = gy >= Vehicle.DericostYOffset ? DericostTowns : DerethTowns;
            TownDefinition best = null;
            var bestDistSq = double.MaxValue;

            for (int i = 0; i < list.Count; i++)
            {
                var town = list[i];
                var dx = gx - town.WorldX;
                var dy = gy - town.WorldY;
                var dSq = dx * dx + dy * dy;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    best = town;
                }
            }

            return best;
        }
    }
}
