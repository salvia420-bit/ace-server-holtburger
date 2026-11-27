using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ACE.Database;
using ACE.Database.Models.Shard;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Command.Handlers;
using ACE.Server.Factories;
using ACE.Server.Managers;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.Deployables;
using ACE.Server.WorldObjects;
using log4net;

namespace ACE.Server.Economy
{
    public sealed class AduProductSlate
    {
        public double InputCrudeBarrels { get; init; }
        public float ApiGravity { get; init; }
        public int SulfurBps { get; init; }
        public CrudeAssayClass CrudeClass { get; init; }
        public double LpgUnits { get; init; }
        public double NaphthaAvgasUnits { get; init; }
        public double KeroseneUnits { get; init; }
        public double UlsdDieselUnits { get; init; }
        public double AtmResidueUnits { get; init; }
    }

    public sealed class HdtVduProductSlate
    {
        public double InputResidueUnits { get; init; }
        public double ParaffinSlackWaxUnits { get; init; }
        public double BaseOilUnits { get; init; }
        public double ElementalSulfurUnits { get; init; }
        public double ExtraUlsdUnits { get; init; }
        public double BitumenUnits { get; init; }
    }

    public sealed record TownWorkshopRecipe(
        uint RecipeId,
        string Name,
        uint OutputItemWcid,
        int OutputQty,
        IReadOnlyDictionary<string, int> RequiredCommodities);

    /// <summary>
    /// Phase C (F11) Industrial Power Registry, Extraction/Refining/Smelting/Bio-Processing Pipeline,
    /// Town Mint (4000093), Town Workshop (4000094), and HBV1 v8 0x0914 Facility Handler.
    /// </summary>
    public static class IndustryManager
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public const uint PyrealBarWcid = 6329;
        public const uint QualityPyrealIngotWcid = 6331;
        public const uint PyrealMoteWcid = 6353;

        public const long PyrealsPerBar = 10_000L;
        public const long PyrealsPerIngot = 2_500L;
        public const long PyrealsPerMote = 100L;

        private static readonly ConcurrentDictionary<uint, IndustryFacility> facilities = new();

        public static readonly IReadOnlyDictionary<uint, TownWorkshopRecipe> WorkshopRecipes = new Dictionary<uint, TownWorkshopRecipe>
        {
            [1] = new TownWorkshopRecipe(1, "Prismatic Spell Taper Batch", TownEconomyManager.PrismaticTaperWcid, 10,
                new Dictionary<string, int> { ["paraffin_wax"] = 2 }),
            [2] = new TownWorkshopRecipe(2, "Healing Kit Batch", 628, 5,
                new Dictionary<string, int> { ["dried_herb"] = 2, ["cured_leather"] = 1 }),
            [3] = new TownWorkshopRecipe(3, "Arrow Bundle", 4586, 50,
                new Dictionary<string, int> { ["steel_ingot"] = 1, ["lumber"] = 1 }),
            [4] = new TownWorkshopRecipe(4, "Scroll Reagent Bundle", TownEconomyManager.ParchmentWcid, 10,
                new Dictionary<string, int> { ["lumber"] = 1, ["arcane_ink"] = 1 }),
            [5] = new TownWorkshopRecipe(5, "Leather Armor Kit", 36, 1,
                new Dictionary<string, int> { ["cured_leather"] = 4, ["steel_ingot"] = 1 }),
        };

        /// <summary>
        /// Canonical power rating in Watts. Negative = generation, Positive = consumption.
        /// Required by PhaseCGeologyColdChainWireE2ETests (4000086 => -150,000 W).
        /// </summary>
        public static float GetPowerSpecWatts(uint wcid) => wcid switch
        {
            // Phase 0 / Defense & Power
            4000011 => -50_000f,  // SolarPanels (up to 50 kW peak)
            4000012 => -45_000f,  // PowerGenerator (45 kW)
            4000013 => 0f,        // BatteryUnit (600 kJ)
            4000014 => 1_500f,    // MissileTurret
            4000015 => 500f,      // GroundRadar
            4000016 => 800f,      // MortarTurret
            4000017 => 2_000f,    // HeavyLaserTurret

            // F15 Marine Terminal Infrastructure (4000051-4000057)
            4000051 => 120_000f,  // StsGantryCrane (120 kW)
            4000052 => 80_000f,   // RmgYardCrane (80 kW)
            4000053 => 45_000f,   // RtgYardCrane (45 kW)
            4000054 => 0f,        // TerminalTractorShuttle
            4000055 => 18_000f,   // ReeferRackBay (18 kW shore-power bus)
            4000056 => 0f,        // QuayBollard
            4000057 => 0f,        // MarineFender

            // F12 Specialized ISO Containers
            4000060 => 5_000f,    // 22R1 20ft Reefer (5 kW)
            4000061 => 6_000f,    // 45R1 40HC Reefer (6 kW)
            4000062 => 0f,        // 22T1
            4000063 => 0f,        // 22K2
            4000064 => 0f,        // 22B0
            4000065 => 0f,        // 22U1
            4000066 => 0f,        // 22P1
            4000067 => 0f,        // 42P1

            // F11 Stage 2-4 Prospecting Pallets
            4000070 => 1_500f,    // GPR Scanner
            4000071 => 4_000f,    // Vibroseis Seismic
            4000072 => 18_000f,   // Diamond Core Drill
            4000073 => 6_000f,    // Mobile Assay Lab
            4000074 => 0f,        // Core Sample Crate

            // F11 Extraction, Refining & Industrial Skids
            4000075 => 28_000f,   // Borehole Miner
            4000076 => 45_000f,   // Jaw Crusher
            4000077 => 35_000f,   // Concentrator
            4000078 => 85_000f,   // Rotary Oil Rig + BOP
            4000079 => 15_000f,   // Christmas Tree / Pumpjack (0 kW free-flow -> 15 kW artificial lift)
            4000080 => 12_000f,   // 3-Phase Separator
            4000081 => 60_000f,   // ADU Refinery
            4000082 => 55_000f,   // HDT/VDU Dewaxer
            4000083 => 75_000f,   // Pyrometallurgical Smelter
            4000084 => 40_000f,   // Contact Acid Works
            4000085 => 18_000f,   // Bio-Processor & Tannery
            4000086 => -150_000f, // Industrial Genset 150 kW GEN
            4000087 => 0f,        // Industrial BESS 18 MJ

            // F11 Civic Skids
            4000093 => 30_000f,   // Town Mint (30 kW)
            4000094 => 25_000f,   // Town Workshop (25 kW)
            4000095 => 0f,        // Public Commons Starter Hearth (0 kW)
            _ => 0f,
        };

        /// <summary>
        /// Battery/BESS capacity in Joules (4000087 => 18,000,000 J; 4000013 => 600,000 J).
        /// </summary>
        public static double GetBatteryCapacityJoules(uint wcid) => wcid switch
        {
            4000087 => 18_000_000.0,
            4000013 => 600_000.0,
            _ => 0.0,
        };

        public static void ResetForTesting()
        {
            facilities.Clear();
        }

        public static void LoadPersistedFacilities(IEnumerable<IndustryFacility> rows)
        {
            if (rows == null) return;
            foreach (var f in rows)
            {
                if (f != null && f.FacilityGuid != 0)
                    facilities[f.FacilityGuid] = CloneFacility(f);
            }
        }

        public static IReadOnlyList<IndustryFacility> GetAllPersistedFacilities()
            => facilities.Values.Select(CloneFacility).OrderBy(f => f.FacilityGuid).ToList();

        public static void RecordFacilityState(DeployableBase dep, uint townId = 0, ulong depositId = 0, string activeRecipeId = "")
        {
            if (dep == null) return;
            uint monarchId = dep.OwnerMonarchId != 0
                ? dep.OwnerMonarchId
                : (dep.DeployerMonarchId != 0 ? dep.DeployerMonarchId : 1u);

            float ratedWatts = Math.Abs(GetPowerSpecWatts(dep.Wcid));
            float ratedKw = Math.Max(0.0f, ratedWatts / 1000.0f);
            uint effectiveTownId = townId != 0
                ? townId
                : (dep.AffiliatedTownId != 0 ? dep.AffiliatedTownId : (dep.Location != null ? (TownRegistry.ResolveTown(dep.Location)?.TownId ?? 0u) : 0u));

            var snap = new IndustryFacility
            {
                FacilityGuid = dep.Guid.Full,
                Wcid = dep.Wcid,
                OwnerMonarchId = monarchId,
                TownId = effectiveTownId,
                DepositId = depositId,
                ActiveRecipeId = activeRecipeId ?? "",
                PowerKw = ratedKw,
                UpdatedUtc = DateTime.UtcNow,
            };

            facilities[snap.FacilityGuid] = CloneFacility(snap);
            PersistFacility(snap);
        }

        /// <summary>
        /// Tier-1 Atmospheric Distillation Unit (ADU 4000081, 60 kW) assay-driven fractional cuts.
        /// Light Sweet (>35° API, <50 bps S): 5% LPG, 36% Naphtha/Avgas, 18% Kerosene, 26% ULSD, 15% Atm. Residue.
        /// Heavy Sour (<25° API, >150 bps S): 2% LPG, 14% Naphtha/Avgas, 9% Kerosene, 20% ULSD, 55% Atm. Residue.
        /// </summary>
        public static AduProductSlate RunAduDistillation(double crudeBarrels, float apiGravity, int sulfurBps)
        {
            if (!double.IsFinite(crudeBarrels) || crudeBarrels <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(crudeBarrels));

            var crudeClass = GeologyService.ClassifyCrude("crude_oil", apiGravity, sulfurBps);
            double sweetFactor;
            if (apiGravity > 35.0f && sulfurBps < 50)
                sweetFactor = 1.0;
            else if (apiGravity < 25.0f && sulfurBps > 150)
                sweetFactor = 0.0;
            else
            {
                double apiNorm = Math.Clamp((apiGravity - 21.0) / (39.5 - 21.0), 0.0, 1.0);
                double sulfurNorm = 1.0 - Math.Clamp((sulfurBps - 30.0) / 210.0, 0.0, 1.0);
                sweetFactor = 0.65 * apiNorm + 0.35 * sulfurNorm;
            }

            double lpgFrac = 0.02 + (0.05 - 0.02) * sweetFactor;
            double naphthaFrac = 0.14 + (0.36 - 0.14) * sweetFactor;
            double keroFrac = 0.09 + (0.18 - 0.09) * sweetFactor;
            double ulsdFrac = 0.20 + (0.26 - 0.20) * sweetFactor;
            double resFrac = 1.0 - (lpgFrac + naphthaFrac + keroFrac + ulsdFrac);

            return new AduProductSlate
            {
                InputCrudeBarrels = crudeBarrels,
                ApiGravity = apiGravity,
                SulfurBps = sulfurBps,
                CrudeClass = crudeClass,
                LpgUnits = crudeBarrels * lpgFrac,
                NaphthaAvgasUnits = crudeBarrels * naphthaFrac,
                KeroseneUnits = crudeBarrels * keroFrac,
                UlsdDieselUnits = crudeBarrels * ulsdFrac,
                AtmResidueUnits = crudeBarrels * resFrac,
            };
        }

        /// <summary>
        /// Tier-2 HDT/VDU & Dewaxer (4000082, 55 kW): cracks Atmospheric Residue into Paraffin Slack Wax
        /// (for 13 Spell Tapers), Base Oils, Elemental Sulfur (for Contact Acid Works), Extra ULSD, and Bitumen.
        /// </summary>
        public static HdtVduProductSlate RunHdtVduCrack(double atmResidueUnits, float apiGravity, int sulfurBps)
        {
            if (!double.IsFinite(atmResidueUnits) || atmResidueUnits <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(atmResidueUnits));

            double sulfurRatio = Math.Clamp(sulfurBps / 1000.0, 0.005, 0.20);
            double waxFrac = apiGravity >= 30.0f ? 0.26 : 0.16;
            double baseOilFrac = 0.22;
            double extraUlsdFrac = 0.28;
            double sulfurFrac = sulfurRatio;
            double bitumenFrac = Math.Max(0.10, 1.0 - (waxFrac + baseOilFrac + extraUlsdFrac + sulfurFrac));

            double norm = waxFrac + baseOilFrac + extraUlsdFrac + sulfurFrac + bitumenFrac;
            return new HdtVduProductSlate
            {
                InputResidueUnits = atmResidueUnits,
                ParaffinSlackWaxUnits = atmResidueUnits * (waxFrac / norm),
                BaseOilUnits = atmResidueUnits * (baseOilFrac / norm),
                ElementalSulfurUnits = atmResidueUnits * (sulfurFrac / norm),
                ExtraUlsdUnits = atmResidueUnits * (extraUlsdFrac / norm),
                BitumenUnits = atmResidueUnits * (bitumenFrac / norm),
            };
        }

        private static bool IsPetroleumDeposit(string resourceType)
        {
            if (string.IsNullOrWhiteSpace(resourceType))
                return false;
            var rt = resourceType.Trim().ToLowerInvariant();
            if (rt.Contains("oil") || rt.Contains("crude") || rt.Contains("petroleum") || rt.Contains("bitumen"))
                return true;
            return rt.Contains("gas") && !rt.Contains("sulfur") && !rt.Contains("silica");
        }

        public static bool TryRunMiningExtraction(
            IndustrySkidDeployable skid,
            ulong depositId,
            double requestedTonnes,
            out double concentrateTonnes,
            out string error)
        {
            concentrateTonnes = 0.0;
            if (skid == null || skid.IsDestroyed || skid.IsPacked || skid.IsStowed)
            {
                error = "Mining skid is unavailable.";
                return false;
            }
            if (!skid.IsPowered)
            {
                error = $"{skid.Name} is browned out (requires MicroGrid power).";
                return false;
            }

            var dep = GeologyService.GetDeposit(depositId);
            if (dep == null)
            {
                error = $"Subsurface deposit {depositId} does not exist.";
                return false;
            }
            if (IsPetroleumDeposit(dep.ResourceType))
            {
                error = $"Deposit {depositId} ({dep.ResourceType}) is a petroleum reservoir and cannot be mined with hard-rock equipment.";
                return false;
            }

            if (!GeologyService.TryExtractTonnes(depositId, requestedTonnes, out double extracted, out error))
                return false;

            double gradeFactor = Math.Clamp(dep.GradeBps / 10000.0, 0.1, 1.0);
            // Concentrator applies 5-10x mass reduction to concentrate
            concentrateTonnes = skid.Kind == DeployableKind.Concentrator
                ? Math.Max(0.1, extracted * gradeFactor * 0.15)
                : extracted;

            RecordFacilityState(skid, skid.AffiliatedTownId, depositId, "extract_ore");
            return true;
        }

        public static bool TryRunOilExtraction(
            PumpjackTreeDeployable pumpjack,
            ulong depositId,
            double requestedBarrels,
            out double crudeBarrels,
            out double assocGasUnits,
            out string error)
        {
            crudeBarrels = 0.0;
            assocGasUnits = 0.0;
            if (pumpjack == null || pumpjack.IsDestroyed || pumpjack.IsPacked || pumpjack.IsStowed)
            {
                error = "Wellhead / Pumpjack is unavailable.";
                return false;
            }
            if (!double.IsFinite(requestedBarrels) || requestedBarrels <= 0.0)
            {
                error = "Requested barrel count must be positive.";
                return false;
            }

            var dep = GeologyService.GetDeposit(depositId);
            if (dep == null)
            {
                error = $"Deposit {depositId} not found.";
                return false;
            }
            if (!IsPetroleumDeposit(dep.ResourceType))
            {
                error = $"Deposit {depositId} ({dep.ResourceType}) is not a petroleum/crude-oil reservoir.";
                return false;
            }

            bool needsLift = dep.RemainingTonnes < 300_000.0f;
            pumpjack.ArtificialLiftRequired = needsLift;
            if (needsLift && !pumpjack.IsPowered)
            {
                error = "Reservoir pressure declined: Pumpjack artificial lift (15 kW) requires MicroGrid power.";
                return false;
            }

            double tonnes = requestedBarrels * 0.136; // ~7.35 bbl per metric tonne
            if (!GeologyService.TryExtractTonnes(depositId, tonnes, out double extractedTonnes, out error))
                return false;

            crudeBarrels = extractedTonnes / 0.136;
            assocGasUnits = crudeBarrels * 0.18;
            RecordFacilityState(pumpjack, pumpjack.AffiliatedTownId, depositId, needsLift ? "pumpjack_lift" : "free_flow");
            return true;
        }

        public static bool TryProcessBioPerishable(
            IndustrySkidDeployable bioProcessor,
            WorldObject item,
            uint targetTownId,
            out string outputCommodity,
            out int outputQty,
            out string error)
        {
            outputCommodity = "";
            outputQty = 0;

            if (bioProcessor == null || bioProcessor.Kind != DeployableKind.BioProcessorTannery)
            {
                error = "Bio-Processor & Tannery (4000085) required.";
                return false;
            }
            if (!bioProcessor.IsPowered)
            {
                error = "Bio-Processor & Tannery (18 kW) is browned out.";
                return false;
            }
            if (item == null || item.IsDestroyed)
            {
                error = "Input perishable item is unavailable.";
                return false;
            }

            var cat = PerishableDecay.Classify(item.WeenieClassId, item.Name, item.WeenieType);
            if (cat == PerishableCategory.None)
            {
                error = "Item is not a raw biological/botanical feedstock.";
                return false;
            }

            double freshnessPct = PerishableDecay.GetFreshnessPercent(item);
            if (freshnessPct <= 0.0)
            {
                error = $"{item.Name} has spoiled (0% freshness) and cannot be processed.";
                return false;
            }

            int stack = Math.Max(1, item.StackSize ?? 1);
            outputQty = Math.Max(1, (int)Math.Round(stack * (0.5 + 0.5 * (freshnessPct / 100.0))));
            outputCommodity = cat switch
            {
                PerishableCategory.FreshHide => "cured_leather",
                PerishableCategory.BioGlandIchorVenom => "arcane_ink",
                PerishableCategory.FreshHerb => "dried_herb",
                PerishableCategory.DairyAndMeat => "preserved_rations",
                _ => "bio_intermediate",
            };

            if (targetTownId != 0)
                TownEconomyManager.RecordWarehouseDelivery(targetTownId, outputCommodity, outputQty, 10000, 100.0f, false);

            try { item.Destroy(false); } catch (NullReferenceException) { }
            RecordFacilityState(bioProcessor, targetTownId, 0, outputCommodity);
            error = null;
            return true;
        }

        public static bool HasAvailableMicroGridPower(DeployableBase dep)
        {
            if (dep == null || dep.IsDestroyed || dep.IsPacked || dep.IsStowed)
                return false;
            if (dep is IsoContainerDeployable ic && IsoContainerDeployable.IsReeferWcid(ic.Wcid) && ic.ExternalReeferPowerConnected)
                return true;
            if (dep.IsPowered)
                return true;
            return dep.Grid != null && dep.Grid.CanPowerUnit(dep);
        }

        /// <summary>
        /// Town Mint (4000093, 30 kW): converts Pyreal Bars (6329), Quality Pyreal Ingots (6331),
        /// or Pyreal Motes (6353) into Town Treasury pyreals (and optional physical Pyreal 273 coins).
        /// </summary>
        public static bool TryMintBullion(
            TownMintDeployable mint,
            Player actor,
            uint townId,
            uint bullionWcid,
            int quantity,
            bool depositToTreasury,
            out long mintedPyreals,
            out string error)
        {
            mintedPyreals = 0;
            error = null;

            if (mint == null || mint.IsDestroyed || mint.IsPacked || mint.IsStowed)
            {
                error = "Town Mint is unavailable.";
                return false;
            }
            if (!HasAvailableMicroGridPower(mint))
            {
                error = "Town Mint (30 kW) is browned out.";
                return false;
            }
            if (quantity <= 0)
            {
                error = "Quantity must be positive.";
                return false;
            }

            uint tid = townId != 0 ? townId : mint.AffiliatedTownId;
            if (tid == 0)
            {
                error = "Town Mint is not bound to a registered town.";
                return false;
            }

            if (actor != null && !TownCommands.CanExecuteTownLogistics(actor, tid))
            {
                error = "Only sworn Allegiance members of the controlling Monarch may operate this Town Mint.";
                return false;
            }

            var townState = TownEconomyManager.GetTownState(tid);
            if (townState == null)
            {
                error = $"Town {tid} not found.";
                return false;
            }
            lock (townState.SyncRoot)
            {
                if (townState.Control.State is "CONTESTED_HOLD" or "STARVING")
                {
                    error = "Town Mint operations are suspended while the town is under siege.";
                    return false;
                }
            }

            long ratePerUnit = bullionWcid switch
            {
                PyrealBarWcid => PyrealsPerBar,
                QualityPyrealIngotWcid => PyrealsPerIngot,
                PyrealMoteWcid => PyrealsPerMote,
                _ => 0L,
            };
            if (ratePerUnit <= 0)
            {
                error = $"Unsupported mint feedstock WCID {bullionWcid}. Expected Pyreal Bar (6329), Ingot (6331), or Mote (6353).";
                return false;
            }

            string whCommodity = bullionWcid switch
            {
                PyrealBarWcid => "pyreal_bar",
                QualityPyrealIngotWcid => "pyreal_ingot",
                PyrealMoteWcid => "pyreal_mote",
                _ => "pyreal_bar",
            };

            long totalPyreals;
            try
            {
                totalPyreals = checked(ratePerUnit * (long)quantity);
            }
            catch (OverflowException)
            {
                error = "Mint quantity overflows pyreal total.";
                return false;
            }

            if (!depositToTreasury && actor != null)
            {
                if (actor.Inventory == null)
                {
                    error = "Player inventory is unavailable to receive minted Pyreal coins.";
                    return false;
                }
                int neededSlots = (int)((totalPyreals + 24_999L) / 25_000L);
                int invCount = actor.GetNumInventoryItemsOfWCID(bullionWcid);
                int freedSlots = 0;
                long freedBurden = 0;
                if (invCount >= quantity)
                {
                    int rem = quantity;
                    foreach (var invItem in actor.GetInventoryItemsOfWCID(bullionWcid))
                    {
                        if (rem <= 0) break;
                        int st = invItem.StackSize ?? 1;
                        int take = Math.Min(rem, st);
                        if (st <= rem) freedSlots++;
                        int unitBurden = invItem.StackUnitEncumbrance ?? ((invItem.EncumbranceVal ?? 0) / Math.Max(1, st));
                        freedBurden += (long)unitBurden * take;
                        rem -= take;
                    }
                }
                if (actor.GetFreeInventorySlots() + freedSlots < neededSlots)
                {
                    error = $"Inventory full: need {neededSlots} free slot(s) to receive {totalPyreals:N0} minted Pyreals.";
                    return false;
                }
                if (actor.Session?.Network != null)
                {
                    Weenie pyrealWeenie = null;
                    try { pyrealWeenie = DatabaseManager.World?.GetCachedWeenie(TownEconomyManager.PyrealWcid); } catch { }
                    int unitCoinBurden = pyrealWeenie?.GetProperty(PropertyInt.StackUnitEncumbrance)
                        ?? pyrealWeenie?.GetProperty(PropertyInt.EncumbranceVal)
                        ?? 0;
                    long totalCoinBurden = (long)unitCoinBurden * totalPyreals;
                    if (freedBurden == 0)
                    {
                        int checkBurden = totalCoinBurden > int.MaxValue ? int.MaxValue : (int)totalCoinBurden;
                        if (!actor.HasEnoughBurdenToAddToInventory(checkBurden))
                        {
                            error = $"Encumbrance full: unable to carry {totalPyreals:N0} minted Pyreals.";
                            return false;
                        }
                    }
                    else
                    {
                        if (!actor.EncumbranceVal.HasValue)
                        {
                            error = $"Encumbrance full: unable to carry {totalPyreals:N0} minted Pyreals.";
                            return false;
                        }
                        long netEncumbrance = Math.Max(0L, actor.EncumbranceVal.Value - freedBurden) + totalCoinBurden;
                        if (netEncumbrance > (long)actor.GetEncumbranceCapacity() * 3L)
                        {
                            error = $"Encumbrance full: unable to carry {totalPyreals:N0} minted Pyreals.";
                            return false;
                        }
                    }
                }
            }

            bool consumedFromInventory = TryConsumePlayerInventoryItem(actor, bullionWcid, quantity);
            List<TownEconomyManager.ConsumedWarehouseSlice> consumedSlices = null;

            if (!consumedFromInventory && !TownEconomyManager.TryConsumeWarehouseStock(tid, whCommodity, quantity, out consumedSlices, out _))
            {
                error = $"Missing {quantity}x bullion/motes (WCID {bullionWcid}) in inventory or town warehouse.";
                return false;
            }

            mintedPyreals = totalPyreals;
            if (depositToTreasury)
            {
                TownEconomyManager.DepositToTownTill(tid, mintedPyreals, "TownMint");
            }
            else if (actor != null)
            {
                var addedCoins = new List<WorldObject>();
                long remainingCoins = mintedPyreals;
                bool coinFailed = false;
                while (remainingCoins > 0)
                {
                    int stackAmt = (int)Math.Min(remainingCoins, 25_000L);
                    var coin = CreateCraftedOutputObject(TownEconomyManager.PyrealWcid, "Pyreal", WeenieType.Coin, ItemType.Money, 1, 25_000);
                    if (coin == null)
                    {
                        coinFailed = true;
                        break;
                    }
                    coin.SetStackSize(stackAmt);
                    bool inserted = actor.Session?.Network != null
                        ? actor.TryCreateInInventoryWithNetworking(coin)
                        : actor.TryAddToInventory(coin, out _, burdenCheck: false);
                    if (!inserted)
                    {
                        try { coin.Destroy(false); } catch (NullReferenceException) { }
                        coinFailed = true;
                        break;
                    }
                    addedCoins.Add(coin);
                    remainingCoins -= stackAmt;
                }

                if (coinFailed)
                {
                    foreach (var added in addedCoins)
                    {
                        if (actor.Session?.Network != null)
                            actor.TryConsumeFromInventoryWithNetworking(added, added.StackSize ?? 1);
                        else
                        {
                            actor.TryRemoveFromInventory(added.Guid, out _);
                            try { added.Destroy(false); } catch (NullReferenceException) { }
                        }
                    }

                    if (consumedFromInventory)
                    {
                        GiveCraftedStarterItem(actor, bullionWcid, whCommodity, quantity, WeenieType.Stackable, ItemType.Misc, 100, 100);
                    }
                    else if (consumedSlices != null)
                    {
                        foreach (var slice in consumedSlices)
                        {
                            TownEconomyManager.RefundWarehouseStock(tid, whCommodity, slice.Qty, slice.GradeBps, slice.PoweredReefer, slice.FreshnessPct);
                        }
                    }

                    mintedPyreals = 0;
                    error = "Inventory full: unable to hold minted Pyreals (bullion refunded).";
                    return false;
                }

                if (actor.Session?.Network == null)
                    actor.CoinValue = actor.GetInventoryItemsOfTypeWeenieType(WeenieType.Coin).Sum(c => c.Value ?? 0);
            }

            RecordFacilityState(mint, tid, 0, $"mint_{bullionWcid}");
            return true;
        }

        /// <summary>
        /// Town Workshop (4000094, 25 kW): consumes refined intermediates from town_warehouse_stock
        /// and crafts finished retail goods directly into town_vendor_ledger.
        /// </summary>
        public static bool TryCraftWorkshopBatch(
            TownWorkshopDeployable workshop,
            Player actor,
            uint townId,
            uint vendorGuid,
            uint recipeId,
            int batches,
            out int craftedQty,
            out string error)
        {
            craftedQty = 0;
            error = null;

            if (workshop == null || workshop.IsDestroyed || workshop.IsPacked || workshop.IsStowed)
            {
                error = "Town Workshop is unavailable.";
                return false;
            }
            if (!HasAvailableMicroGridPower(workshop))
            {
                error = "Town Workshop (25 kW) is browned out.";
                return false;
            }
            if (batches <= 0 || !WorkshopRecipes.TryGetValue(recipeId, out var recipe))
            {
                error = $"Unknown workshop recipe {recipeId} or invalid batch count.";
                return false;
            }

            uint tid = townId != 0 ? townId : workshop.AffiliatedTownId;
            if (tid == 0)
            {
                error = "Town Workshop is not bound to a registered town.";
                return false;
            }

            if (actor != null && !TownCommands.CanExecuteTownLogistics(actor, tid))
            {
                error = "Only sworn Allegiance members of the controlling Monarch may operate this Town Workshop.";
                return false;
            }

            if (vendorGuid == 0)
            {
                error = "Target vendor GUID is required.";
                return false;
            }

            // Pre-check all inputs before consuming any commodity (with overflow protection)
            int totalCrafted;
            try
            {
                totalCrafted = checked(recipe.OutputQty * batches);
                foreach (var req in recipe.RequiredCommodities)
                {
                    int needed = checked(req.Value * batches);
                    int avail = TownEconomyManager.GetWarehouseStockQty(tid, req.Key);
                    if (avail < needed)
                    {
                        error = $"Town warehouse lacks {req.Key}: need {needed}, have {avail}.";
                        return false;
                    }
                }
            }
            catch (OverflowException)
            {
                error = "Workshop batch quantity overflows integer bounds.";
                return false;
            }

            foreach (var req in recipe.RequiredCommodities)
            {
                int needed = checked(req.Value * batches);
                if (!TownEconomyManager.TryConsumeWarehouseStock(tid, req.Key, needed, out error))
                    return false;
            }

            craftedQty = totalCrafted;
            TownEconomyManager.DepositVendorStock(tid, vendorGuid, recipe.OutputItemWcid, craftedQty);
            RecordFacilityState(workshop, tid, 0, recipe.Name);
            return true;
        }

        public const uint CrudeHealingKitWcid = 628;
        public const uint IronScarabWcid = 689;
        public const uint CrystallineResinWcid = 40146;
        public const uint HematiteWcid = 626;
        public const uint IronOreScrapWcid = 21053;
        public const uint RawHideScrapWcid = 21052;

        /// <summary>
        /// Rung-0 zero-circular-dependency cold-start recipes on Public Commons Starter Hearths (4000095).
        /// Runs at 0 kW, 0 fuel, and works even when the hosting town is UNCLAIMED_COLD.
        /// Recipes:
        ///  - hearth_tapers: 2x bio-glands/ichor/venom/dairy-meat or Crystalline Resin (40146) -> 5x Prismatic Taper (20631)
        ///  - hearth_smelt_pyreal: 1x Pyreal Mote (6353) -> 100x Pyreal (273)
        ///  - hearth_smelt_ingot: 25x Pyreal Mote (6353) -> 1x Quality Pyreal Ingot (6331)
        ///  - hearth_smelt_iron: 2x Hematite (626) / Iron Scrap (21053) -> 2x Iron Scarab (689)
        ///  - hearth_healing_kit: 2x Fresh Herb + 1x Fresh Hide -> 2x Crude Healing Kit (628)
        /// </summary>
        public static bool TryCraftStarterHearth(
            PublicCommonsStarterHearthDeployable hearth,
            Player actor,
            string recipeId,
            out string resultMessage)
        {
            if (hearth == null || hearth.IsDestroyed)
            {
                resultMessage = "Public Commons Starter Hearth is unavailable.";
                return false;
            }

            if (actor == null || actor.Inventory == null)
            {
                resultMessage = "Player inventory required to use Starter Hearth.";
                return false;
            }

            if (hearth.Location != null)
            {
                if (actor.Location == null)
                {
                    resultMessage = "Move within 15 m of the Public Commons Starter Hearth.";
                    return false;
                }

                var (px, py, pz) = Vehicle.ToGlobal(actor.Location);
                if (Vector3.Distance(new Vector3((float)px, (float)py, (float)pz), hearth.GlobalPosition) > 15.0f)
                {
                    resultMessage = "Move within 15 m of the Public Commons Starter Hearth.";
                    return false;
                }
            }

            string normalized = string.IsNullOrWhiteSpace(recipeId) ? null : recipeId.Trim().ToLowerInvariant();
            string[] order = normalized == null
                ? new[] { "hearth_tapers", "hearth_smelt_pyreal", "hearth_smelt_iron", "hearth_healing_kit" }
                : new[] { normalized };

            foreach (var candidate in order)
            {
                switch (candidate)
                {
                    case "hearth_tapers":
                    {
                        if (TryConsumeMatchingInventoryItems(actor, IsStarterTaperFeedstock, 2))
                        {
                            GiveCraftedStarterItem(actor, TownEconomyManager.PrismaticTaperWcid, "Prismatic Taper", 5,
                                WeenieType.SpellComponent, ItemType.SpellComponents, 5, 100);
                            resultMessage = "[Starter Hearth] Rendered 2x tallow/resin/gland feedstock into 5x Prismatic Taper (20631).";
                            return true;
                        }
                        if (normalized != null)
                        {
                            resultMessage = "[Starter Hearth] 'hearth_tapers' requires 2x bio-glands/ichor/venom, meat/dairy, or Crystalline Resin (40146).";
                            return false;
                        }
                        break;
                    }

                    case "hearth_smelt_ingot":
                    {
                        if (TryConsumePlayerInventoryItem(actor, PyrealMoteWcid, 25))
                        {
                            GiveCraftedStarterItem(actor, QualityPyrealIngotWcid, "Quality Pyreal Ingot", 1,
                                WeenieType.Generic, ItemType.Misc, 2500, null);
                            resultMessage = "[Starter Hearth] Smelted 25x Pyreal Motes (6353) into 1x Quality Pyreal Ingot (6331).";
                            return true;
                        }
                        if (normalized != null)
                        {
                            resultMessage = "[Starter Hearth] 'hearth_smelt_ingot' requires 25x Pyreal Motes (6353).";
                            return false;
                        }
                        break;
                    }

                    case "hearth_smelt_pyreal":
                    {
                        if (TryConsumePlayerInventoryItem(actor, PyrealMoteWcid, 1))
                        {
                            GiveCraftedStarterItem(actor, TownEconomyManager.PyrealWcid, "Pyreal", 100,
                                WeenieType.Coin, ItemType.Money, 1, 25000);
                            resultMessage = "[Starter Hearth] Smelted 1x Pyreal Mote (6353) into 100x Pyreal (273).";
                            return true;
                        }
                        if (normalized != null)
                        {
                            resultMessage = "[Starter Hearth] 'hearth_smelt_pyreal' requires 1x Pyreal Mote (6353).";
                            return false;
                        }
                        break;
                    }

                    case "hearth_smelt_iron":
                    {
                        if (TryConsumeMatchingInventoryItems(actor, IsStarterIronFeedstock, 2))
                        {
                            GiveCraftedStarterItem(actor, IronScarabWcid, "Iron Scarab", 2,
                                WeenieType.SpellComponent, ItemType.SpellComponents, 10, 100);
                            resultMessage = "[Starter Hearth] Smelted 2x crude iron/hematite into 2x Iron Scarab (689).";
                            return true;
                        }
                        if (normalized != null)
                        {
                            resultMessage = "[Starter Hearth] 'hearth_smelt_iron' requires 2x Hematite (626), Iron Ore/Scrap (21053), or Iron salvage.";
                            return false;
                        }
                        break;
                    }

                    case "hearth_healing_kit":
                    {
                        int herbCount = CountMatchingInventoryUnits(actor, IsStarterHerbFeedstock);
                        int hideCount = CountMatchingInventoryUnits(actor, IsStarterHideFeedstock);
                        if (herbCount >= 2 && hideCount >= 1 &&
                            TryConsumeMatchingInventoryItems(actor, IsStarterHerbFeedstock, 2) &&
                            TryConsumeMatchingInventoryItems(actor, IsStarterHideFeedstock, 1))
                        {
                            GiveCraftedStarterItem(actor, CrudeHealingKitWcid, "Crude Healing Kit", 2,
                                WeenieType.Healer, ItemType.Misc, 25, null);
                            resultMessage = "[Starter Hearth] Crafted 2x Crude Healing Kit (628) from 2x Fresh Herbs + 1x Fresh Hide.";
                            return true;
                        }
                        if (normalized != null)
                        {
                            resultMessage = "[Starter Hearth] 'hearth_healing_kit' requires 2x Fresh Herbs (625/765-781) + 1x Fresh Hide.";
                            return false;
                        }
                        break;
                    }

                    default:
                        resultMessage = $"Unknown Starter Hearth recipe '{recipeId}'. Valid: hearth_tapers, hearth_smelt_pyreal, hearth_smelt_ingot, hearth_smelt_iron, hearth_healing_kit.";
                        return false;
                }
            }

            resultMessage = "[Starter Hearth] Rung-0 Recipes (0 kW, 0 fuel): " +
                            "2x gland/tallow/resin -> 5x Prismatic Taper (20631); " +
                            "1x Pyreal Mote (6353) -> 100p (or 25 -> Ingot 6331); " +
                            "2x Hematite/Iron Scrap -> 2x Iron Scarab (689); " +
                            "2x Fresh Herb + 1x Fresh Hide -> 2x Crude Healing Kit (628).";
            return false;
        }

        private static bool IsStarterTaperFeedstock(WorldObject wo)
        {
            if (wo == null || wo.IsDestroyed) return false;
            if (wo.WeenieClassId == CrystallineResinWcid) return true;
            var cat = PerishableDecay.Classify(wo.WeenieClassId, wo.Name, wo.WeenieType);
            return cat is PerishableCategory.BioGlandIchorVenom or PerishableCategory.DairyAndMeat;
        }

        private static bool IsStarterIronFeedstock(WorldObject wo)
        {
            if (wo == null || wo.IsDestroyed) return false;
            if (wo.WeenieClassId is HematiteWcid or IronOreScrapWcid) return true;
            return wo.MaterialType == MaterialType.Iron;
        }

        private static bool IsStarterHerbFeedstock(WorldObject wo)
        {
            if (wo == null || wo.IsDestroyed) return false;
            return PerishableDecay.Classify(wo.WeenieClassId, wo.Name, wo.WeenieType) == PerishableCategory.FreshHerb;
        }

        private static bool IsStarterHideFeedstock(WorldObject wo)
        {
            if (wo == null || wo.IsDestroyed) return false;
            if (wo.WeenieClassId == RawHideScrapWcid) return true;
            return PerishableDecay.Classify(wo.WeenieClassId, wo.Name, wo.WeenieType) == PerishableCategory.FreshHide;
        }

        private static int CountMatchingInventoryUnits(Player actor, Func<WorldObject, bool> predicate)
        {
            int count = 0;
            foreach (var item in actor.Inventory.Values)
            {
                if (predicate(item))
                    count += Math.Max(1, item.StackSize ?? 1);
            }
            return count;
        }

        private static bool TryConsumeMatchingInventoryItems(Player actor, Func<WorldObject, bool> predicate, int quantity)
        {
            if (actor?.Inventory == null || quantity <= 0)
                return false;

            if (CountMatchingInventoryUnits(actor, predicate) < quantity)
                return false;

            int remaining = quantity;
            var matches = actor.Inventory.Values.Where(predicate).ToList();
            foreach (var item in matches)
            {
                if (remaining <= 0)
                    break;

                int stack = item.StackSize ?? 1;
                if (actor.Session?.Network != null)
                {
                    int take = Math.Min(remaining, stack);
                    if (!actor.TryConsumeFromInventoryWithNetworking(item, take))
                        return false;
                    remaining -= take;
                }
                else
                {
                    if (stack <= remaining)
                    {
                        if (!actor.TryRemoveFromInventory(item.Guid, out _))
                            return false;
                        try { item.Destroy(false); } catch (NullReferenceException) { }
                        remaining -= stack;
                    }
                    else
                    {
                        item.StackSize = stack - remaining;
                        remaining = 0;
                    }
                }
            }
            return remaining == 0;
        }

        private static void GiveCraftedStarterItem(
            Player actor,
            uint wcid,
            string name,
            int quantity,
            WeenieType weenieType,
            ItemType itemType,
            int unitValue,
            int? maxStackSize)
        {
            if (actor == null || quantity <= 0)
                return;

            if (maxStackSize.HasValue)
            {
                int remaining = quantity;
                while (remaining > 0)
                {
                    int stackAmt = Math.Min(remaining, maxStackSize.Value);
                    var wo = CreateCraftedOutputObject(wcid, name, weenieType, itemType, unitValue, maxStackSize);
                    if (wo != null)
                    {
                        wo.SetStackSize(stackAmt);
                        AddCraftedObjectToPlayer(actor, wo);
                    }
                    remaining -= stackAmt;
                }
            }
            else
            {
                for (int i = 0; i < quantity; i++)
                {
                    var wo = CreateCraftedOutputObject(wcid, name, weenieType, itemType, unitValue, null);
                    if (wo != null)
                        AddCraftedObjectToPlayer(actor, wo);
                }
            }
        }

        private static WorldObject CreateCraftedOutputObject(
            uint wcid,
            string name,
            WeenieType weenieType,
            ItemType itemType,
            int unitValue,
            int? maxStackSize)
        {
            if (DatabaseManager.World != null)
            {
                try
                {
                    var created = WorldObjectFactory.CreateNewWorldObject(wcid);
                    if (created != null)
                        return created;
                }
                catch { }
            }

            ObjectGuid guid;
            try
            {
                guid = GuidManager.NewDynamicGuid();
            }
            catch (NullReferenceException)
            {
                guid = new ObjectGuid(0x75000000u | ((uint)Random.Shared.Next(0x00010000, 0x000FFFFF)));
            }

            var weenie = new Weenie
            {
                WeenieClassId = wcid,
                ClassName = $"hbhearth_{wcid}",
                WeenieType = weenieType,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.ItemType] = (int)itemType,
                    [PropertyInt.Value] = unitValue,
                },
                PropertiesString = new Dictionary<PropertyString, string>
                {
                    [PropertyString.Name] = name,
                    [PropertyString.PluralName] = name + "s",
                },
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
                PropertiesDID = new Dictionary<PropertyDataId, uint>(),
                PropertiesInt64 = new Dictionary<PropertyInt64, long>(),
            };
            if (maxStackSize.HasValue)
            {
                weenie.PropertiesInt[PropertyInt.MaxStackSize] = maxStackSize.Value;
                weenie.PropertiesInt[PropertyInt.StackSize] = 1;
                weenie.PropertiesInt[PropertyInt.StackUnitValue] = unitValue;
                return new Stackable(weenie, guid);
            }
            return new GenericObject(weenie, guid);
        }

        private static void AddCraftedObjectToPlayer(Player actor, WorldObject wo)
        {
            if (actor.Session?.Network != null)
            {
                if (!actor.TryCreateInInventoryWithNetworking(wo))
                {
                    try { wo.Destroy(false); } catch (NullReferenceException) { }
                }
            }
            else
            {
                if (!actor.TryAddToInventory(wo, out _, burdenCheck: false))
                {
                    try { wo.Destroy(false); } catch (NullReferenceException) { }
                }
            }
        }


        public static IndustryFacilityStateMsg BuildFacilityStateMsg(DeployableBase dep, byte status = 1, float progressPct = 0f, uint recipeId = 0)
        {
            if (dep == null) return null;
            return new IndustryFacilityStateMsg
            {
                FacilityGuid = dep.Guid.Full,
                Kind = (uint)dep.Kind,
                TownId = dep.AffiliatedTownId,
                DepositId = dep is IndustrySkidDeployable sk ? sk.TargetDepositId : 0UL,
                OwnerMonarchId = dep.OwnerMonarchId != 0 ? dep.OwnerMonarchId : dep.DeployerMonarchId,
                Status = status,
                OnlineFlags = dep.OnlineFlags,
                Reserved = 0,
                PowerWatts = dep.PowerWatts,
                BufferJoules = dep.EnergyStoredJoules,
                ProgressPct = progressPct,
                RecipeId = recipeId,
            };
        }

        private static bool TryConsumePlayerInventoryItem(Player actor, uint wcid, int quantity)
        {
            if (actor?.Inventory == null || quantity <= 0)
                return false;

            if (actor.GetNumInventoryItemsOfWCID(wcid) < quantity)
                return false;

            if (actor.Session?.Network != null)
                return actor.TryConsumeFromInventoryWithNetworking(wcid, quantity);

            int remaining = quantity;
            foreach (var item in actor.GetInventoryItemsOfWCID(wcid))
            {
                if (remaining <= 0)
                    break;
                int stack = item.StackSize ?? 1;
                if (stack <= remaining)
                {
                    if (!actor.TryRemoveFromInventory(item.Guid, out _))
                        return false;
                    try { item.Destroy(false); } catch (NullReferenceException) { }
                    remaining -= stack;
                }
                else
                {
                    item.StackSize = stack - remaining;
                    remaining = 0;
                }
            }
            return remaining == 0;
        }

        public static bool CanOperateFacility(Player actor, DeployableBase facility, uint townId)
            => CanOperateFacility(actor, facility, townId, out _);

        public static bool CanOperateFacility(Player actor, DeployableBase facility, uint townId, out string error)
        {
            error = null;
            if (actor == null || facility == null)
            {
                error = "Invalid operator or facility.";
                return false;
            }

            uint effectiveTownId = townId != 0
                ? townId
                : (facility.AffiliatedTownId != 0
                    ? facility.AffiliatedTownId
                    : (facility.Location != null ? (TownRegistry.ResolveTown(facility.Location)?.TownId ?? 0u) : 0u));

            if (effectiveTownId != 0)
            {
                var townState = TownEconomyManager.GetTownState(effectiveTownId);
                uint townOwnerMonarchId = 0;
                if (townState != null)
                {
                    lock (townState.SyncRoot)
                        townOwnerMonarchId = townState.Control.OwnerMonarchId;
                }

                if (townOwnerMonarchId != 0)
                {
                    if (!TownCommands.CanExecuteTownLogistics(actor, effectiveTownId))
                    {
                        error = "Only sworn Allegiance members of the controlling Monarch may operate facilities in this town.";
                        return false;
                    }
                    return true;
                }
            }

            if (facility is TownMintDeployable or TownWorkshopDeployable)
            {
                error = "Civic town facilities can only be operated in a claimed town by the controlling Allegiance.";
                return false;
            }

            uint facilityMonarchId = facility.OwnerMonarchId != 0 ? facility.OwnerMonarchId : facility.DeployerMonarchId;
            uint actorMonarchId = TownCommands.ResolveEffectiveMonarchId(actor);

            if (facilityMonarchId != 0 && actorMonarchId != 0 && actorMonarchId == facilityMonarchId)
                return true;

            if (facility.DeployerPlayerGuid != 0 && facility.DeployerPlayerGuid == actor.Guid.Full)
            {
                if (facilityMonarchId == 0 || facilityMonarchId == facility.DeployerPlayerGuid)
                    return true;
            }

            error = "Only the facility owner or sworn Allegiance members may operate this facility.";
            return false;
        }

        public static IndustryFacilityStateMsg HandleFacilityAction(Player player, IndustryFacilityAction msg, out string error)
        {
            error = null;
            if (player == null || msg == null)
            {
                error = "Invalid facility action.";
                return null;
            }

            var dep = DeployableManager.GetDeployable(msg.FacilityGuid);
            if (dep == null || dep.IsDestroyed || dep.IsPacked)
            {
                error = "Industrial facility not found.";
                return null;
            }

            if (player.Location != null && dep.Location != null)
            {
                var (px, py, pz) = Vehicle.ToGlobal(player.Location);
                if (Vector3.Distance(new Vector3((float)px, (float)py, (float)pz), dep.GlobalPosition) > 15.0f)
                {
                    error = "Move within 15 m of the facility.";
                    return null;
                }
            }

            // Action: 1=Start, 2=Stop, 3=SelectRecipe, 4=LoadInput, 5=CollectOutput (vehicles.protocol.xml)
            if (msg.Action is < 1 or > 5)
            {
                error = $"Unsupported facility action {msg.Action}.";
                return null;
            }

            uint tid = dep.AffiliatedTownId != 0
                ? dep.AffiliatedTownId
                : (dep.Location != null ? (TownRegistry.ResolveTown(dep.Location)?.TownId ?? 0u) : 0u);

            if (dep is PublicCommonsStarterHearthDeployable hearth)
            {
                if (msg.Action == 2)
                    return BuildFacilityStateMsg(hearth, status: 1, progressPct: 0f, recipeId: 0);
                if (msg.Action is 3 or 4)
                    return BuildFacilityStateMsg(hearth, status: 1, progressPct: 0f, recipeId: msg.RecipeId);

                string hearthRecipe = msg.RecipeId switch
                {
                    1 => "hearth_tapers",
                    2 => "hearth_smelt_pyreal",
                    3 => "hearth_smelt_ingot",
                    4 => "hearth_smelt_iron",
                    5 => "hearth_healing_kit",
                    _ => null,
                };
                if (!TryCraftStarterHearth(hearth, player, hearthRecipe, out error))
                    return null;
                return BuildFacilityStateMsg(hearth, status: 2, progressPct: 100f, recipeId: msg.RecipeId);
            }

            if (!CanOperateFacility(player, dep, tid, out error))
                return null;

            if (dep is TownMintDeployable mint)
            {
                if (msg.Action == 2) // Stop
                {
                    mint.IsActive = false;
                    mint.OnlineFlags = (byte)(mint.OnlineFlags & ~(DeployableOnlineFlags.Active | DeployableOnlineFlags.Powered));
                    RecordFacilityState(mint, tid, 0, "");
                    mint.BroadcastState();
                    return BuildFacilityStateMsg(mint, status: 0, progressPct: 0f, recipeId: 0);
                }
                if (msg.Action is 3 or 4)
                {
                    return BuildFacilityStateMsg(mint, status: mint.IsPowered ? (byte)1 : (byte)0, progressPct: 0f, recipeId: msg.RecipeId);
                }

                // Action == 1 (Start -> Town Treasury Till) or Action == 5 (CollectOutput -> physical Pyreal 273 coins)
                if (msg.Param > int.MaxValue)
                {
                    error = "Mint quantity exceeds maximum allowed.";
                    return null;
                }
                uint bullionWcid = msg.RecipeId != 0 ? msg.RecipeId : PyrealBarWcid;
                int qty = msg.Param == 0 ? 1 : (int)msg.Param;
                bool depositToTreasury = msg.Action == 1;
                if (!TryMintBullion(mint, player, tid, bullionWcid, qty, depositToTreasury, out _, out error))
                    return null;

                mint.IsActive = true;
                mint.OnlineFlags |= DeployableOnlineFlags.Active | DeployableOnlineFlags.InFluxRange | DeployableOnlineFlags.Powered;
                mint.BroadcastState();
                return BuildFacilityStateMsg(mint, status: 2, progressPct: 100f, recipeId: bullionWcid);
            }

            if (dep is TownWorkshopDeployable ws)
            {
                if (msg.Action == 2) // Stop
                {
                    ws.IsActive = false;
                    ws.OnlineFlags = (byte)(ws.OnlineFlags & ~(DeployableOnlineFlags.Active | DeployableOnlineFlags.Powered));
                    RecordFacilityState(ws, tid, 0, "");
                    ws.BroadcastState();
                    return BuildFacilityStateMsg(ws, status: 0, progressPct: 0f, recipeId: 0);
                }
                if (msg.Action is 3 or 4)
                {
                    return BuildFacilityStateMsg(ws, status: ws.IsPowered ? (byte)1 : (byte)0, progressPct: 0f, recipeId: msg.RecipeId);
                }

                uint vendorGuid = msg.Param;
                uint recipeId = msg.RecipeId != 0 ? msg.RecipeId : 1u;
                if (!TryCraftWorkshopBatch(ws, player, tid, vendorGuid, recipeId, 1, out _, out error))
                    return null;

                ws.IsActive = true;
                ws.OnlineFlags |= DeployableOnlineFlags.Active | DeployableOnlineFlags.InFluxRange | DeployableOnlineFlags.Powered;
                ws.BroadcastState();
                return BuildFacilityStateMsg(ws, status: 2, progressPct: 100f, recipeId: recipeId);
            }

            if (dep is IndustrialGensetDeployable genset)
            {
                if (msg.Action == 2) // Stop
                {
                    genset.IsActive = false;
                    genset.OnlineFlags = (byte)(genset.OnlineFlags & ~(DeployableOnlineFlags.Active | DeployableOnlineFlags.Powered));
                    RecordFacilityState(genset, tid, 0, "");
                    genset.BroadcastState();
                    return BuildFacilityStateMsg(genset, status: 0, progressPct: 0f, recipeId: 0);
                }
                if (msg.Action == 4) // LoadInput (refuel)
                {
                    uint unitsU = msg.Param == 0 ? 1u : msg.Param;
                    if (unitsU > 100u)
                    {
                        error = "Genset refuel request exceeds maximum 100 fuel units per action.";
                        return null;
                    }
                    if (genset.FuelSecondsRemaining >= IndustrialGensetDeployable.MaxFuelSeconds)
                    {
                        error = "Industrial Genset fuel tank is already at maximum capacity.";
                        return null;
                    }

                    int requestedUnits = (int)unitsU;
                    double headroomSeconds = Math.Max(0.0, IndustrialGensetDeployable.MaxFuelSeconds - genset.FuelSecondsRemaining);
                    int warehouseUnits = Math.Min(requestedUnits, Math.Max(1, (int)Math.Ceiling(headroomSeconds / IndustrialGensetDeployable.SecondsPerFuelUnit)));
                    int scarabUnits = Math.Min(requestedUnits, Math.Max(1, (int)Math.Ceiling(headroomSeconds / PowerGeneratorDeployable.BurnRateSecondsPerScarab)));

                    int consumedUnits = 0;
                    double secondsPerUnit = IndustrialGensetDeployable.SecondsPerFuelUnit;
                    bool consumedFuel = false;

                    if (tid != 0 &&
                        (TownEconomyManager.TryConsumeWarehouseStock(tid, "ulsd_diesel", warehouseUnits, out _) ||
                         TownEconomyManager.TryConsumeWarehouseStock(tid, "assoc_gas", warehouseUnits, out _) ||
                         TownEconomyManager.TryConsumeWarehouseStock(tid, "lpg_gas", warehouseUnits, out _)))
                    {
                        consumedFuel = true;
                        consumedUnits = warehouseUnits;
                    }
                    else if (TryConsumePlayerInventoryItem(player, PowerGeneratorDeployable.ScarabWcid, scarabUnits))
                    {
                        consumedFuel = true;
                        consumedUnits = scarabUnits;
                        secondsPerUnit = PowerGeneratorDeployable.BurnRateSecondsPerScarab;
                    }

                    if (!consumedFuel)
                    {
                        int neededDisplay = tid != 0 ? warehouseUnits : scarabUnits;
                        error = $"Missing {neededDisplay}x fuel (ulsd_diesel, assoc_gas, lpg_gas in town warehouse or Platinum Scarab {PowerGeneratorDeployable.ScarabWcid} in inventory) to refuel Industrial Genset.";
                        return null;
                    }

                    genset.AddFuelSeconds(consumedUnits * secondsPerUnit);
                    RecordFacilityState(genset, tid, 0, "genset_fuel");
                    genset.BroadcastState();
                    return BuildFacilityStateMsg(genset, status: 1, progressPct: 100f, recipeId: msg.RecipeId);
                }
                if (msg.Action == 1) // Start
                {
                    if (genset.FuelSecondsRemaining <= 0.0)
                    {
                        error = "Industrial Genset has no fuel remaining.";
                        return null;
                    }
                    genset.IsActive = true;
                    genset.OnlineFlags |= DeployableOnlineFlags.Active;
                    RecordFacilityState(genset, tid, 0, "genset_run");
                    genset.BroadcastState();
                }
                return BuildFacilityStateMsg(genset, status: genset.IsActive && genset.FuelSecondsRemaining > 0.0 ? (byte)1 : (byte)0, progressPct: 0f, recipeId: msg.RecipeId);
            }

            if (dep is IndustrySkidDeployable skid)
            {
                if (msg.Action == 2) // Stop (does not require power)
                {
                    skid.IsActive = false;
                    skid.OnlineFlags = (byte)(skid.OnlineFlags & ~(DeployableOnlineFlags.Active | DeployableOnlineFlags.Powered));
                    RecordFacilityState(skid, tid, skid.TargetDepositId, "");
                    skid.BroadcastState();
                    return BuildFacilityStateMsg(skid, status: 0, progressPct: 0f, recipeId: skid.ActiveRecipeId);
                }
                if (msg.Action == 3) // SelectRecipe
                {
                    skid.ActiveRecipeId = msg.RecipeId;
                    RecordFacilityState(skid, tid, skid.TargetDepositId, $"recipe_{skid.ActiveRecipeId}");
                    return BuildFacilityStateMsg(skid, status: skid.IsPowered ? (byte)1 : (byte)0, progressPct: 0f, recipeId: skid.ActiveRecipeId);
                }
                if (msg.Action == 4) // LoadInput
                {
                    if (msg.Param != 0)
                        skid.TargetDepositId = msg.Param;
                    RecordFacilityState(skid, tid, skid.TargetDepositId, $"recipe_{skid.ActiveRecipeId}");
                    return BuildFacilityStateMsg(skid, status: skid.IsPowered ? (byte)1 : (byte)0, progressPct: 0f, recipeId: skid.ActiveRecipeId);
                }

                // Action == 1 (Start) or Action == 5 (CollectOutput)
                if (skid.IsStowed)
                {
                    error = $"{skid.Name} is stowed and must be deployed first.";
                    return null;
                }

                if (!HasAvailableMicroGridPower(skid))
                {
                    error = $"{skid.Name} requires an active powered MicroGrid.";
                    return null;
                }

                skid.IsActive = true;
                skid.OnlineFlags |= DeployableOnlineFlags.Active | DeployableOnlineFlags.InFluxRange | DeployableOnlineFlags.Powered;
                if (msg.RecipeId != 0)
                    skid.ActiveRecipeId = msg.RecipeId;
                RecordFacilityState(skid, tid, skid.TargetDepositId, $"recipe_{skid.ActiveRecipeId}");
                skid.BroadcastState();
                return BuildFacilityStateMsg(skid, status: msg.Action == 5 ? (byte)2 : (byte)1, progressPct: 100f, recipeId: skid.ActiveRecipeId);
            }

            if (msg.Action == 2)
            {
                dep.IsActive = false;
                dep.OnlineFlags = (byte)(dep.OnlineFlags & ~(DeployableOnlineFlags.Active | DeployableOnlineFlags.Powered));
                dep.BroadcastState();
                return BuildFacilityStateMsg(dep, status: 0, progressPct: 0f, recipeId: msg.RecipeId);
            }
            if (msg.Action == 1)
            {
                if (dep.IsStowed)
                {
                    error = $"{dep.Name} is stowed.";
                    return null;
                }
                bool hasExternalReeferPower = dep is IsoContainerDeployable reefer &&
                    IsoContainerDeployable.IsReeferWcid(reefer.Wcid) &&
                    reefer.ExternalReeferPowerConnected;
                bool hasGridPower = dep.IsPowered || (dep.Grid != null && dep.Grid.CanPowerUnit(dep));

                if (dep.IsPowerConsumerUnit && !hasGridPower && !hasExternalReeferPower)
                {
                    error = $"{dep.Name} requires an active powered MicroGrid.";
                    return null;
                }

                dep.IsActive = true;
                if (dep.IsPowerConsumerUnit)
                {
                    if (hasGridPower)
                        dep.OnlineFlags |= (byte)(DeployableOnlineFlags.Active | DeployableOnlineFlags.InFluxRange | DeployableOnlineFlags.Powered);
                    else
                    {
                        dep.OnlineFlags |= DeployableOnlineFlags.Active;
                        if (dep.Grid != null && dep.Grid.IsPodActive)
                            dep.OnlineFlags |= DeployableOnlineFlags.InFluxRange;
                    }
                }
                else
                {
                    dep.OnlineFlags |= DeployableOnlineFlags.Active;
                    if (dep.Grid != null && dep.Grid.IsPodActive)
                        dep.OnlineFlags |= DeployableOnlineFlags.InFluxRange;
                }
                dep.BroadcastState();
            }

            bool operational = dep.IsPowered ||
                (dep is IsoContainerDeployable ic && ic.IsPoweredReefer) ||
                (!dep.IsPowerConsumerUnit && dep.IsActive);
            return BuildFacilityStateMsg(dep, status: operational ? (byte)1 : (byte)0, progressPct: 0f, recipeId: msg.RecipeId);
        }

        private static void PersistFacility(IndustryFacility snapshot)
        {
            try
            {
                DatabaseManager.Shard?.EnqueueIndustryFacilityUpsert(snapshot);
            }
            catch (Exception ex)
            {
                log.Warn($"[INDUSTRY] Failed to enqueue IndustryFacility upsert: {ex.Message}");
            }
        }

        private static IndustryFacility CloneFacility(IndustryFacility f) => new()
        {
            FacilityGuid = f.FacilityGuid,
            Wcid = f.Wcid,
            OwnerMonarchId = f.OwnerMonarchId,
            TownId = f.TownId,
            DepositId = f.DepositId,
            ActiveRecipeId = f.ActiveRecipeId ?? "",
            PowerKw = Math.Max(0.0f, f.PowerKw),
            UpdatedUtc = f.UpdatedUtc,
        };
    }
}
