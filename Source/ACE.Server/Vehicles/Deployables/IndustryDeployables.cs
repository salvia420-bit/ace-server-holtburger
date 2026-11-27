using System;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.Economy;
using ACE.Server.WorldObjects;

namespace ACE.Server.Vehicles.Deployables
{
    /// <summary>
    /// Prospecting pallets (4000070-4000074, ISO 6780 Full Pallets, DeployableKind 38-42).
    /// </summary>
    public class ProspectingDeployable : DeployableBase
    {
        public const uint WcidGprScanner = 4_000_070;
        public const uint WcidVibroseisSeismic = 4_000_071;
        public const uint WcidDiamondCoreDrill = 4_000_072;
        public const uint WcidMobileAssayLab = 4_000_073;
        public const uint WcidCoreSampleCrate = 4_000_074;

        public ulong CoreDepositId { get; set; }
        public string CoreBasinId { get; set; } = "";
        public bool CoreAssayed { get; set; }

        public override bool ConnectsToMicroGrid => true;

        public override float PowerWatts =>
            (!IsPacked && IsActive && !IsStowed) ? Math.Max(0f, IndustryManager.GetPowerSpecWatts(Wcid)) : 0f;

        public ProspectingDeployable(Weenie weenie, ObjectGuid guid, Vehicle parentVehicle = null, Player deployer = null)
            : base(weenie, guid, parentVehicle, deployer)
        {
            Kind = weenie.WeenieClassId switch
            {
                WcidGprScanner => DeployableKind.GprScanner,
                WcidVibroseisSeismic => DeployableKind.VibroseisSeismic,
                WcidDiamondCoreDrill => DeployableKind.DiamondCoreDrill,
                WcidMobileAssayLab => DeployableKind.MobileAssayLab,
                WcidCoreSampleCrate => DeployableKind.CoreSampleCrate,
                _ => throw new ArgumentOutOfRangeException(nameof(weenie)),
            };
            Pallet = PalletSize.Full;
        }

        public static Weenie BuildWeenie(uint wcid, Vehicle parentVehicle = null, Player deployer = null) => wcid switch
        {
            WcidGprScanner => BuildDeployableWeenie(wcid, "hbprospect_gpr", "Ground-Penetrating Radar (GPR)", "Stage 2 shallow EM scanner (1-35 m, 1.5 kW). Attenuates in wet marshes."),
            WcidVibroseisSeismic => BuildDeployableWeenie(wcid, "hbprospect_vibroseis", "Vibroseis Seismic & Mag-Grav Array", "Stage 1/3 acoustic & gravity-magnetic profiler (100-2,500 m, 4 kW). Works in wet marshes."),
            WcidDiamondCoreDrill => BuildDeployableWeenie(wcid, "hbprospect_coredrill", "Diamond Core Drilling Rig", "Stage 4 wireline core rig (18 kW). Recovers 1.5 m physical cores (cored_flag = true)."),
            WcidMobileAssayLab => BuildDeployableWeenie(wcid, "hbprospect_assaylab", "Mobile Assay Lab", "Stage 4 geochemical lab (6 kW). Evaluates grade, tonnage, °API gravity, and sulfur wt%."),
            WcidCoreSampleCrate => BuildDeployableWeenie(wcid, "hbprospect_corecrate", "Core Sample Crate", "Rack-storable ISO 6780 pallet holding proved subsurface core samples."),
            _ => BuildDeployableWeenie(wcid, "hbprospect_unit", "Prospecting Unit", "Geophysical prospecting pallet."),
        };

        public override void ActOnUse(WorldObject activator)
        {
            if (activator is not Player player || Location == null)
                return;

            if (IndustryManager.GetPowerSpecWatts(Wcid) > 0f && !IsPowered)
            {
                player.SendMessage($"{Name} requires an active powered MicroGrid.", ChatMessageType.Broadcast);
                return;
            }

            uint lbId = SiegeManager.PackOriginLandblockId(Location.LandblockId);
            byte terrain = GeologyService.ResolveTerrainCodeAt(Location);

            switch (Wcid)
            {
                case WcidGprScanner:
                    player.SendMessage(GeologyService.RunGprScan(lbId, terrain).Message, ChatMessageType.Broadcast);
                    break;
                case WcidVibroseisSeismic:
                    player.SendMessage(GeologyService.RunVibroseisScan(lbId, terrain).Message, ChatMessageType.Broadcast);
                    break;
                case WcidDiamondCoreDrill:
                    if (GeologyService.TryDrillCoreAtLandblock(lbId, out var core, out var drillErr))
                    {
                        CoreDepositId = core.DepositId;
                        CoreBasinId = core.BasinId;
                        player.SendMessage($"[Diamond Core Drill] Cored deposit #{core.DepositId} ({core.ResourceType}) in {core.BasinId}.", ChatMessageType.Broadcast);
                    }
                    else
                        player.SendMessage(drillErr, ChatMessageType.Broadcast);
                    break;
                case WcidMobileAssayLab:
                    var targetDep = CoreDepositId != 0 ? GeologyService.GetDeposit(CoreDepositId) : GeologyService.FindNearestDeposit(lbId);
                    string assayErr = null;
                    if (targetDep != null && GeologyService.RunMobileAssay(targetDep.DepositId, out var assay, out assayErr))
                    {
                        CoreAssayed = true;
                        player.SendMessage($"[Assay Lab] Deposit #{assay.DepositId}: Grade {assay.GradeBps / 100.0:0.0}%, {assay.RemainingTonnes:N0}t, {assay.ApiGravity:0.0}° API, {assay.SulfurBps / 100.0:0.00}% S ({assay.CrudeClass}).", ChatMessageType.Broadcast);
                    }
                    else
                        player.SendMessage(assayErr ?? "No cored deposit available for assay.", ChatMessageType.Broadcast);
                    break;
                case WcidCoreSampleCrate:
                    player.SendMessage($"[Core Sample Crate] Deposit #{CoreDepositId} ({CoreBasinId}) | Assayed: {CoreAssayed}.", ChatMessageType.Broadcast);
                    break;
            }
        }
    }

    /// <summary>
    /// Base class for 20ft/40ft ISO extraction, refining, smelting, acid, and bio-processing skids (4000075-4000085).
    /// </summary>
    public class IndustrySkidDeployable : DeployableBase
    {
        public const uint WcidBoreholeMiner = 4_000_075;
        public const uint WcidJawCrusher = 4_000_076;
        public const uint WcidConcentrator = 4_000_077;
        public const uint WcidRotaryOilRig = 4_000_078;
        public const uint WcidPumpjackTree = 4_000_079;
        public const uint WcidThreePhaseSeparator = 4_000_080;
        public const uint WcidAduRefinery = 4_000_081;
        public const uint WcidHdtVduDewaxer = 4_000_082;
        public const uint WcidPyroSmelter = 4_000_083;
        public const uint WcidContactAcidWorks = 4_000_084;
        public const uint WcidBioProcessorTannery = 4_000_085;

        public ulong TargetDepositId { get; set; }
        public uint ActiveRecipeId { get; set; }

        public override bool ConnectsToMicroGrid => true;

        public override float PowerWatts =>
            (!IsPacked && IsActive && !IsStowed) ? Math.Max(0f, IndustryManager.GetPowerSpecWatts(Wcid)) : 0f;

        public IndustrySkidDeployable(Weenie weenie, ObjectGuid guid, Vehicle parentVehicle = null, Player deployer = null)
            : base(weenie, guid, parentVehicle, deployer)
        {
            Kind = weenie.WeenieClassId switch
            {
                WcidBoreholeMiner => DeployableKind.BoreholeMiner,
                WcidJawCrusher => DeployableKind.JawCrusher,
                WcidConcentrator => DeployableKind.Concentrator,
                WcidRotaryOilRig => DeployableKind.RotaryOilRig,
                WcidPumpjackTree => DeployableKind.PumpjackTree,
                WcidThreePhaseSeparator => DeployableKind.ThreePhaseSeparator,
                WcidAduRefinery => DeployableKind.AduRefinery,
                WcidHdtVduDewaxer => DeployableKind.HdtVduDewaxer,
                WcidPyroSmelter => DeployableKind.PyroSmelter,
                WcidContactAcidWorks => DeployableKind.ContactAcidWorks,
                WcidBioProcessorTannery => DeployableKind.BioProcessorTannery,
                _ => throw new ArgumentOutOfRangeException(nameof(weenie)),
            };
            Pallet = PalletSize.None;
            if (deployer != null)
                OwnerMonarchId = Command.Handlers.TownCommands.ResolveEffectiveMonarchId(deployer);
        }

        public static Weenie BuildWeenie(uint wcid, Vehicle parentVehicle = null, Player deployer = null) => wcid switch
        {
            WcidBoreholeMiner => BuildDeployableWeenie(wcid, "hbind_borehole_miner", "Borehole Miner Skid (28 kW)", "Extracts proved hard-rock ore from cored subsurface deposits."),
            WcidJawCrusher => BuildDeployableWeenie(wcid, "hbind_jaw_crusher", "Jaw Crusher Skid (45 kW)", "Crushes run-of-mine ore for mineral concentration."),
            WcidConcentrator => BuildDeployableWeenie(wcid, "hbind_concentrator", "Mineral Concentrator Skid (35 kW)", "Achieves 5-10x mass reduction from crushed ore into smelter concentrate."),
            WcidRotaryOilRig => BuildDeployableWeenie(wcid, "hbind_rotary_oil_rig", "Rotary Oil Drilling Rig + BOP (85 kW)", "42P1 heavy rig that spuds and cases 300-2,000 m oil wells."),
            WcidPumpjackTree => BuildDeployableWeenie(wcid, "hbind_pumpjack_tree", "Wellhead Christmas Tree / Pumpjack (0/15 kW)", "0 kW free-flow wellhead switching to 15 kW beam pumpjack lift as reservoir pressure drops."),
            WcidThreePhaseSeparator => BuildDeployableWeenie(wcid, "hbind_separator", "3-Phase Separator & Tank Battery (12 kW)", "Splits wellhead fluid into stabilized crude (22T1), produced water, and associated gas (22K2)."),
            WcidAduRefinery => BuildDeployableWeenie(wcid, "hbind_adu_refinery", "Tier-1 ADU Refinery Skid (60 kW)", "Atmospheric distillation unit producing assay-driven LPG, Naphtha/Avgas, Kerosene, ULSD, and Atm. Residue."),
            WcidHdtVduDewaxer => BuildDeployableWeenie(wcid, "hbind_hdt_vdu", "Tier-2 HDT/VDU & Dewaxer Skid (55 kW)", "Hydrotreater & vacuum dewaxer producing Paraffin Slack Wax, Base Oils, Elemental Sulfur, ULSD, and Bitumen."),
            WcidPyroSmelter => BuildDeployableWeenie(wcid, "hbind_pyro_smelter", "Pyrometallurgical Smelter Skid (75 kW)", "Smelts mineral concentrates & Pyreal Motes with coking coal and limestone flux into ingots & Pyreal Bullion."),
            WcidContactAcidWorks => BuildDeployableWeenie(wcid, "hbind_acid_works", "Contact Sulfuric Acid Works (40 kW)", "Converts elemental sulfur / brimstone into sulfuric acid (Vitriol) for leaching and tanning."),
            WcidBioProcessorTannery => BuildDeployableWeenie(wcid, "hbind_bioprocessor", "Bio-Processor & Tannery Skid (18 kW)", "Processes fresh hides, bio-glands, and herbs from Reefers into cured leather, arcane ink, and dried reagents."),
            _ => BuildDeployableWeenie(wcid, "hbind_skid", "Industrial Skid", "Modular ISO industrial skid."),
        };
    }

    public class PumpjackTreeDeployable : IndustrySkidDeployable
    {
        public bool ArtificialLiftRequired { get; set; }

        public override float PowerWatts =>
            (!IsPacked && IsActive && !IsStowed && ArtificialLiftRequired) ? 15_000.0f : 0.0f;

        public PumpjackTreeDeployable(Weenie weenie, ObjectGuid guid, Vehicle parentVehicle = null, Player deployer = null)
            : base(weenie, guid, parentVehicle, deployer)
        {
            Kind = DeployableKind.PumpjackTree;
        }
    }

    /// <summary>
    /// Containerized 150 kW Industrial Genset (WCID 4000086, DeployableKind.IndustrialGenset150kW = 54).
    /// Burns ULSD Diesel or Associated Gas (22K2) to generate 150 kW steady MicroGrid power.
    /// </summary>
    public class IndustrialGensetDeployable : DeployableBase
    {
        public const uint WcidIndustrialGenset150kW = 4_000_086;
        public const float OutputPowerWatts = 150_000.0f; // 150 kW generation
        public const double MaxFuelSeconds = 28_800.0; // 8 hours tank capacity
        public const float SecondsPerFuelUnit = 1800.0f; // 30 minutes per ULSD/gas unit

        public double FuelSecondsRemaining { get; set; }
        public override float FuelRemaining => (float)FuelSecondsRemaining;
        public override bool ConnectsToMicroGrid => true;
        public override bool IsGeneratorUnit => true;
        public override bool IsPowerConsumerUnit => false;

        public override float PowerWatts =>
            (FuelSecondsRemaining > 0.0 && !IsPacked && IsActive && !IsStowed) ? OutputPowerWatts : 0.0f;

        public IndustrialGensetDeployable(Weenie weenie, ObjectGuid guid, Vehicle parentVehicle = null, Player deployer = null)
            : base(weenie, guid, parentVehicle, deployer)
        {
            Kind = DeployableKind.IndustrialGenset150kW;
            Pallet = PalletSize.None;
            FuelSecondsRemaining = 3600.0; // 1 hour initial priming charge
            if (deployer != null)
                OwnerMonarchId = Command.Handlers.TownCommands.ResolveEffectiveMonarchId(deployer);
        }

        public static Weenie BuildWeenie(Vehicle parentVehicle = null, Player deployer = null) =>
            BuildDeployableWeenie(
                WcidIndustrialGenset150kW,
                "hbind_genset_150kw",
                "150 kW Containerized Industrial Genset",
                "Burns ULSD diesel or associated natural gas (22K2) to generate 150 kW wireless MicroGrid power.");

        public void AddFuelSeconds(double seconds)
        {
            if (double.IsFinite(seconds) && seconds > 0.0)
                FuelSecondsRemaining = Math.Min(MaxFuelSeconds, FuelSecondsRemaining + seconds);
        }

        public override void Tick(double elapsedSeconds)
        {
            base.Tick(elapsedSeconds);
            if (!double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0.0)
                return;
            if (FuelSecondsRemaining > 0.0 && !IsPacked && IsActive && !IsStowed)
                FuelSecondsRemaining = Math.Max(0.0, FuelSecondsRemaining - elapsedSeconds);
        }
    }

    /// <summary>
    /// Containerized 18 MJ Industrial Battery Energy Storage System (WCID 4000087, DeployableKind.IndustrialBess18MJ = 55).
    /// Subclasses BatteryDeployable so MicroGrid charge/discharge/spike-buffering operates seamlessly.
    /// </summary>
    public class IndustrialBessDeployable : BatteryDeployable
    {
        public const uint WcidIndustrialBess18MJ = 4_000_087;
        public const float IndustrialCapacityJoules = 18_000_000.0f; // 18 MJ

        public override float CapacityJoules => IndustrialCapacityJoules;
        public override bool ConnectsToMicroGrid => true;

        public IndustrialBessDeployable(Weenie weenie, ObjectGuid guid, Vehicle parentVehicle = null, Player deployer = null)
            : base(weenie, guid, parentVehicle, deployer)
        {
            Kind = DeployableKind.IndustrialBess18MJ;
            Pallet = PalletSize.None;
            if (deployer != null)
                OwnerMonarchId = Command.Handlers.TownCommands.ResolveEffectiveMonarchId(deployer);
        }

        public new static Weenie BuildWeenie(Vehicle parentVehicle = null, Player deployer = null) =>
            BuildDeployableWeenie(
                WcidIndustrialBess18MJ,
                "hbind_bess_18mj",
                "18 MJ Containerized Industrial BESS",
                "18 MJ lithium-iron-phosphate battery storage system buffering MicroGrid industrial loads.");
    }

    /// <summary>
    /// Town Mint & Bullion Press (WCID 4000093, DeployableKind.TownMint = 59, 30 kW).
    /// </summary>
    public class TownMintDeployable : DeployableBase
    {
        public const uint TownMintWeenieClassId = 4_000_093;

        public override bool ConnectsToMicroGrid => true;
        public override float PowerWatts => (!IsPacked && IsActive && !IsStowed) ? 30_000.0f : 0.0f;

        public TownMintDeployable(Weenie weenie, ObjectGuid guid, Vehicle parentVehicle = null, Player deployer = null)
            : base(weenie, guid, parentVehicle, deployer)
        {
            Kind = DeployableKind.TownMint;
            Pallet = PalletSize.None;
            if (deployer != null)
                OwnerMonarchId = Command.Handlers.TownCommands.ResolveEffectiveMonarchId(deployer);
        }

        public static Weenie BuildWeenie(uint townId = 0, string townName = "Town", Vehicle parentVehicle = null, Player deployer = null) =>
            BuildDeployableWeenie(
                TownMintWeenieClassId,
                "hbtown_mint",
                $"{(string.IsNullOrWhiteSpace(townName) ? "Town" : townName)} Town Mint & Bullion Press",
                "30 kW minting press striking Pyreal Bars (6329), Ingots (6331), and Motes (6353) into Pyreal coinage and Town Treasury till.");
    }

    /// <summary>
    /// Town Workshop Terminal (WCID 4000094, DeployableKind.TownWorkshop = 60, 25 kW).
    /// </summary>
    public class TownWorkshopDeployable : DeployableBase
    {
        public const uint TownWorkshopWeenieClassId = 4_000_094;

        public override bool ConnectsToMicroGrid => true;
        public override float PowerWatts => (!IsPacked && IsActive && !IsStowed) ? 25_000.0f : 0.0f;

        public TownWorkshopDeployable(Weenie weenie, ObjectGuid guid, Vehicle parentVehicle = null, Player deployer = null)
            : base(weenie, guid, parentVehicle, deployer)
        {
            Kind = DeployableKind.TownWorkshop;
            Pallet = PalletSize.None;
            if (deployer != null)
                OwnerMonarchId = Command.Handlers.TownCommands.ResolveEffectiveMonarchId(deployer);
        }

        public static Weenie BuildWeenie(uint townId = 0, string townName = "Town", Vehicle parentVehicle = null, Player deployer = null) =>
            BuildDeployableWeenie(
                TownWorkshopWeenieClassId,
                "hbtown_workshop",
                $"{(string.IsNullOrWhiteSpace(townName) ? "Town" : townName)} Town Workshop Terminal",
                "25 kW workshop crafting town warehouse intermediates into retail vendor stock.");
    }
}
