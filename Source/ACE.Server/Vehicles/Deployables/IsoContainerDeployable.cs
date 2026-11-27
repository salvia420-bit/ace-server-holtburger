using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Vehicles.AirDefense;
using ACE.Server.WorldObjects;

namespace ACE.Server.Vehicles.Deployables
{
    public enum ContainerDoorState : byte
    {
        Closed = 0,
        Opening = 1,
        Open = 2,
        Closing = 3,
    }

    public class PinwheelBaySlot
    {
        public int SlotIndex { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public char Orient { get; set; }
        public float Dx { get; set; }
        public float Dy { get; set; }
        public bool Occupied { get; set; }
        public uint[] OccupiedWcids { get; } = new uint[2];
        public uint OccupiedWcid
        {
            get => OccupiedWcids[0] != 0 ? OccupiedWcids[0] : OccupiedWcids[1];
            set => OccupiedWcids[0] = value;
        }
        public PalletSize OccupiedPalletSize { get; set; } = PalletSize.None;
        public byte OccupiedSubSlots { get; set; } = 0; // bit 0: SubSlot 0, bit 1: SubSlot 1
        public PalletCargoState[] CargoStates { get; } = new PalletCargoState[2];
    }

    /// <summary>
    /// Interactive ISO 668 shipping containers (20-ft 22G1, 40-ft 42G1, 40-ft High-Cube 45G1).
    /// Subclasses DeployableBase; excluded from shard database persistence.
    /// Supports rear cargo doors, fold-down ramp, walkable deck collision, and multi-unit pallet logistics.
    /// </summary>
    public class IsoContainerDeployable : DeployableBase
    {
        public const uint Wcid20ft = 4000020;
        public const uint Wcid40ft = 4000021;
        public const uint Wcid40ftHC = 4000022;
        public const uint WcidReefer20 = 4000060;
        public const uint WcidReefer40HC = 4000061;
        public const uint WcidTank20 = 4000062;
        public const uint WcidGasTank20 = 4000063;
        public const uint WcidDryBulk20 = 4000064;
        public const uint WcidOpenTop20 = 4000065;
        public const uint WcidFlatRack20 = 4000066;
        public const uint WcidFlatRack40 = 4000067;

        public static bool Is20ftContainerWcid(uint wcid) =>
            wcid is Wcid20ft or WcidReefer20 or WcidTank20 or WcidGasTank20 or WcidDryBulk20 or WcidOpenTop20 or WcidFlatRack20;

        public static bool Is40ftContainerWcid(uint wcid) =>
            wcid is Wcid40ft or Wcid40ftHC or WcidReefer40HC or WcidFlatRack40;

        public static bool IsReeferWcid(uint wcid) =>
            wcid is WcidReefer20 or WcidReefer40HC;

        public static bool IsContainerWcid(uint wcid) =>
            Is20ftContainerWcid(wcid) || Is40ftContainerWcid(wcid);

        public const float FloorElevationZ = 0.162f;
        public const float StandardRoofElevationZ = 2.591f;
        public const float HighCubeRoofElevationZ = 2.896f;
        public const float RampLength = 0.85f;
        public const float DoorAnimationDurationSec = 1.2f;

        public static readonly Dictionary<char, int> LetterWeights = new Dictionary<char, int>
        {
            ['A'] = 10, ['B'] = 12, ['C'] = 13, ['D'] = 14, ['E'] = 15, ['F'] = 16, ['G'] = 17, ['H'] = 18, ['I'] = 19, ['J'] = 20,
            ['K'] = 21, ['L'] = 23, ['M'] = 24, ['N'] = 25, ['O'] = 26, ['P'] = 27, ['Q'] = 28, ['R'] = 29, ['S'] = 30, ['T'] = 31,
            ['U'] = 32, ['V'] = 34, ['W'] = 35, ['X'] = 36, ['Y'] = 37, ['Z'] = 38
        };

        public uint SerialNumber { get; set; } = 100000;
        public byte LiveryId { get; set; } = 0;
        public string IsoGroup { get; private set; }
        public string IsoType { get; private set; }
        public string IsoCode => "HLTB U " + SerialNumber.ToString("D6") + "-" + ComputeIso6346CheckDigit("HLTB", 'U', SerialNumber);

        public override string Name => Wcid switch
        {
            Wcid20ft => "20-ft Standard ISO Container (1CC / 22G1)",
            Wcid40ft => "40-ft Standard ISO Container (1AA / 42G1)",
            Wcid40ftHC => "40-ft High-Cube ISO Container (1AAA / 45G1)",
            WcidReefer20 => "20-ft Refrigerated ISO Container (22R1)",
            WcidReefer40HC => "40-ft High-Cube Refrigerated ISO Container (45R1)",
            WcidTank20 => "20-ft Liquid Tanktainer (22T1)",
            WcidGasTank20 => "20-ft Pressurized Gas Tanktainer (22K2)",
            WcidDryBulk20 => "20-ft Dry Bulk ISO Container (22B0)",
            WcidOpenTop20 => "20-ft Open-Top ISO Container (22U1)",
            WcidFlatRack20 => "20-ft Heavy Flat-Rack ISO Container (22P1)",
            WcidFlatRack40 => "40-ft Heavy Flat-Rack ISO Container (42P1)",
            _ => base.Name
        };

        public override bool ConnectsToMicroGrid => IsReeferWcid(Wcid);

        /// <summary>
        /// Connected to an external powered Reefer Rack (Marine Terminal 4000055) or M/V Dereth Feeder (4000050) Bay 06.
        /// </summary>
        public bool ExternalReeferPowerConnected { get; set; }

        public bool IsPoweredReefer =>
            IsReeferWcid(Wcid) && !IsDestroyed && !IsPacked && IsActive && !IsStowed &&
            (IsPowered || ExternalReeferPowerConnected);

        public float FluidCapacityLiters { get; private set; }
        public float FluidLiters { get; set; }
        public float BulkCapacityKg { get; private set; }
        public float BulkKg { get; set; }
        public string CargoCommodity { get; set; } = "";
        public float CargoApiGravity { get; set; }
        public int CargoSulfurBps { get; set; }
        public List<WorldObject> PerishableCargoItems { get; } = new List<WorldObject>();

        public Vector3 ExternalDimensions { get; private set; }
        public Vector3 InternalDimensions { get; private set; }
        public Vector2 DoorOpeningDimensions { get; private set; }

        public float FloorZ { get; private set; } = FloorElevationZ;
        public float RoofZ { get; private set; }
        public int MaxFullSlots { get; private set; }
        public int MaxHalfSlots { get; private set; }

        public bool HasForkliftPockets { get; private set; }
        public Vector3 ForkliftPocketDimensions { get; private set; }
        public float ForkliftPocketCenterDistance { get; private set; }

        public bool HasGooseneckTunnel { get; private set; }
        public Vector3 GooseneckTunnelDimensions { get; private set; }

        public bool HasHazardChevrons { get; private set; }
        public Vector2 CornerCastingsCenterDistance { get; private set; }

        public ContainerDoorState DoorState { get; private set; } = ContainerDoorState.Closed;
        public float DoorProgress { get; private set; } = 0.0f;
        public uint MountedOnTrailerGuid { get; set; }

        public List<PinwheelBaySlot> Slots { get; } = new List<PinwheelBaySlot>();
        public int OccupiedFullBayCount => Slots.Count(s => s.Occupied || s.OccupiedSubSlots != 0);

        private Vector3? _customPosition;
        public new Vector3 Position
        {
            get
            {
                if (_customPosition.HasValue) return _customPosition.Value;
                if (Location != null)
                {
                    var (gx, gy, gz) = Vehicle.ToGlobal(Location);
                    return new Vector3((float)gx, (float)gy, (float)gz);
                }
                return Vector3.Zero;
            }
            set => _customPosition = value;
        }

        private float? _customHeadingRad;
        public float HeadingRad
        {
            get
            {
                if (_customHeadingRad.HasValue) return _customHeadingRad.Value;
                return Heading;
            }
            set => _customHeadingRad = value;
        }

        public void SetWorldPose(double gx, double gy, double gz, double heading, double pitch = 0.0, double bank = 0.0)
        {
            _customPosition = null;
            _customHeadingRad = null;
            var wrappedH = GroundModel.WrapHeading(heading);
            PitchRad = (float)pitch;
            YawRad = (float)wrappedH;
            RollRad = (float)bank;
            if (Location != null && !PendingRelocateFromLandblock.HasValue)
                PendingRelocateFromLandblock = Location.LandblockId;
            Location = Vehicle.ToPosition(gx, gy, gz, Vehicle.Orientation(wrappedH, pitch, bank));
        }

        public bool CanOperateDoors(out string reason)
        {
            if (MountedOnTrailerGuid != 0)
            {
                var trailer = DeployableManager.GetDeployable(MountedOnTrailerGuid) as SemiTrailerDeployable;
                if (trailer != null)
                {
                    if (trailer.IsSidelifter &&
                        trailer.SideliftPhase != SideliftPhase.Idle &&
                        trailer.SideliftPhase != SideliftPhase.OutriggersPlanted)
                    {
                        reason = "ISO 3874: Cannot operate container doors during active sidelifter transfer.";
                        return false;
                    }
                    if (trailer.CoupledTractorGuid != 0)
                    {
                        var tractor = VehicleManager.Get(trailer.CoupledTractorGuid);
                        if (tractor != null && !tractor.IsDestroyed && (!tractor.IsParked || Math.Abs(tractor.State.Speed) > 0.25))
                        {
                            reason = "Container doors cannot be opened while mounted on a moving trailer.";
                            return false;
                        }
                    }
                }
            }

            foreach (var tr in DeployableManager.GetAll().OfType<SemiTrailerDeployable>())
            {
                if (!tr.IsDestroyed && tr.IsSidelifter && tr.TransferContainerGuid == Guid.Full &&
                    tr.SideliftPhase != SideliftPhase.Idle && tr.SideliftPhase != SideliftPhase.OutriggersPlanted)
                {
                    reason = "ISO 3874: Cannot operate container doors during active sidelifter transfer.";
                    return false;
                }
            }

            reason = null;
            return true;
        }

        public IsoContainerDeployable(Weenie weenie, ObjectGuid guid, Vehicle parentVehicle = null, Player deployer = null)
            : base(weenie, guid, parentVehicle, deployer)
        {
            Pallet = PalletSize.None;
            SerialNumber = (guid.Full & 0x000FFFFFu) % 900000u + 100000u;
            InitializeContainer(weenie.WeenieClassId);
        }

        public IsoContainerDeployable(uint wcid, Vector3? position = null, float heading = 0f)
            : base(BuildWeenie(wcid), new ObjectGuid(0x75000000u | ((uint)new Random().Next(0x00010000, 0x000FFFFF))), null, null)
        {
            Pallet = PalletSize.None;
            Position = position ?? Vector3.Zero;
            HeadingRad = heading;
            InitializeContainer(wcid);
        }

        private void InitializeContainer(uint wcid)
        {
            switch (wcid)
            {
                case Wcid20ft:
                    Kind = DeployableKind.IsoContainer20;
                    IsoGroup = "22G1";
                    IsoType = "1CC";
                    ExternalDimensions = new Vector3(2.438f, 6.058f, 2.591f);
                    InternalDimensions = new Vector3(2.352f, 5.898f, 2.393f);
                    DoorOpeningDimensions = new Vector2(2.340f, 2.280f);
                    FloorZ = FloorElevationZ;
                    RoofZ = StandardRoofElevationZ;
                    MaxFullSlots = 10;
                    MaxHalfSlots = 10;
                    HasForkliftPockets = true;
                    ForkliftPocketDimensions = new Vector3(0.356f, 0f, 0.115f);
                    ForkliftPocketCenterDistance = 2.050f;
                    HasGooseneckTunnel = false;
                    HasHazardChevrons = false;
                    CornerCastingsCenterDistance = new Vector2(2.259f, 5.853f);
                    Initialize20ftSlots();
                    break;

                case Wcid40ft:
                    Kind = DeployableKind.IsoContainer40;
                    IsoGroup = "42G1";
                    IsoType = "1AA";
                    ExternalDimensions = new Vector3(2.438f, 12.192f, 2.591f);
                    InternalDimensions = new Vector3(2.352f, 12.032f, 2.393f);
                    DoorOpeningDimensions = new Vector2(2.340f, 2.280f);
                    FloorZ = FloorElevationZ;
                    RoofZ = StandardRoofElevationZ;
                    MaxFullSlots = 20;
                    MaxHalfSlots = 20;
                    HasForkliftPockets = false; // Prohibited per ISO 1496-1
                    HasGooseneckTunnel = false;
                    HasHazardChevrons = false;
                    CornerCastingsCenterDistance = new Vector2(2.259f, 11.985f);
                    Initialize40ftSlots();
                    break;

                case Wcid40ftHC:
                    Kind = DeployableKind.IsoContainer40HC;
                    IsoGroup = "45G1";
                    IsoType = "1AAA";
                    ExternalDimensions = new Vector3(2.438f, 12.192f, 2.896f);
                    InternalDimensions = new Vector3(2.352f, 12.032f, 2.698f);
                    DoorOpeningDimensions = new Vector2(2.340f, 2.585f);
                    FloorZ = FloorElevationZ;
                    RoofZ = HighCubeRoofElevationZ;
                    MaxFullSlots = 20;
                    MaxHalfSlots = 20;
                    HasForkliftPockets = false;
                    HasGooseneckTunnel = true;
                    GooseneckTunnelDimensions = new Vector3(1.020f, 3.150f, 0.120f);
                    HasHazardChevrons = true;
                    CornerCastingsCenterDistance = new Vector2(2.259f, 11.985f);
                    Initialize40ftSlots();
                    break;

                case WcidReefer20:
                    Kind = DeployableKind.IsoReefer20;
                    IsoGroup = "22R1";
                    IsoType = "1CC";
                    ExternalDimensions = new Vector3(2.438f, 6.058f, 2.591f);
                    InternalDimensions = new Vector3(2.280f, 5.420f, 2.260f);
                    DoorOpeningDimensions = new Vector2(2.280f, 2.200f);
                    FloorZ = FloorElevationZ;
                    RoofZ = StandardRoofElevationZ;
                    MaxFullSlots = 8;
                    MaxHalfSlots = 8;
                    HasForkliftPockets = true;
                    ForkliftPocketDimensions = new Vector3(0.356f, 0f, 0.115f);
                    ForkliftPocketCenterDistance = 2.050f;
                    CornerCastingsCenterDistance = new Vector2(2.259f, 5.853f);
                    InitializeReefer20Slots();
                    break;

                case WcidReefer40HC:
                    Kind = DeployableKind.IsoReefer40HC;
                    IsoGroup = "45R1";
                    IsoType = "1AAA";
                    ExternalDimensions = new Vector3(2.438f, 12.192f, 2.896f);
                    InternalDimensions = new Vector3(2.280f, 11.550f, 2.550f);
                    DoorOpeningDimensions = new Vector2(2.280f, 2.480f);
                    FloorZ = FloorElevationZ;
                    RoofZ = HighCubeRoofElevationZ;
                    MaxFullSlots = 18;
                    MaxHalfSlots = 18;
                    HasForkliftPockets = false;
                    HasGooseneckTunnel = true;
                    GooseneckTunnelDimensions = new Vector3(1.020f, 3.150f, 0.120f);
                    HasHazardChevrons = true;
                    CornerCastingsCenterDistance = new Vector2(2.259f, 11.985f);
                    InitializeReefer40Slots();
                    break;

                case WcidTank20:
                    Kind = DeployableKind.IsoTank20;
                    IsoGroup = "22T1";
                    IsoType = "1CC";
                    ExternalDimensions = new Vector3(2.438f, 6.058f, 2.591f);
                    InternalDimensions = new Vector3(2.200f, 5.800f, 2.200f);
                    DoorOpeningDimensions = new Vector2(1.000f, 1.000f);
                    FloorZ = FloorElevationZ;
                    RoofZ = StandardRoofElevationZ;
                    MaxFullSlots = 0;
                    MaxHalfSlots = 0;
                    FluidCapacityLiters = 24_000.0f;
                    HasForkliftPockets = true;
                    ForkliftPocketCenterDistance = 2.050f;
                    CornerCastingsCenterDistance = new Vector2(2.259f, 5.853f);
                    break;

                case WcidGasTank20:
                    Kind = DeployableKind.IsoGasTank20;
                    IsoGroup = "22K2";
                    IsoType = "1CC";
                    ExternalDimensions = new Vector3(2.438f, 6.058f, 2.591f);
                    InternalDimensions = new Vector3(2.200f, 5.800f, 2.200f);
                    DoorOpeningDimensions = new Vector2(1.000f, 1.000f);
                    FloorZ = FloorElevationZ;
                    RoofZ = StandardRoofElevationZ;
                    MaxFullSlots = 0;
                    MaxHalfSlots = 0;
                    FluidCapacityLiters = 20_000.0f;
                    HasForkliftPockets = true;
                    HasHazardChevrons = true;
                    ForkliftPocketCenterDistance = 2.050f;
                    CornerCastingsCenterDistance = new Vector2(2.259f, 5.853f);
                    break;

                case WcidDryBulk20:
                    Kind = DeployableKind.IsoDryBulk20;
                    IsoGroup = "22B0";
                    IsoType = "1CC";
                    ExternalDimensions = new Vector3(2.438f, 6.058f, 2.591f);
                    InternalDimensions = new Vector3(2.352f, 5.898f, 2.393f);
                    DoorOpeningDimensions = new Vector2(2.340f, 2.280f);
                    FloorZ = FloorElevationZ;
                    RoofZ = StandardRoofElevationZ;
                    MaxFullSlots = 10;
                    MaxHalfSlots = 10;
                    BulkCapacityKg = 26_000.0f;
                    HasForkliftPockets = true;
                    ForkliftPocketCenterDistance = 2.050f;
                    CornerCastingsCenterDistance = new Vector2(2.259f, 5.853f);
                    Initialize20ftSlots();
                    break;

                case WcidOpenTop20:
                    Kind = DeployableKind.IsoOpenTop20;
                    IsoGroup = "22U1";
                    IsoType = "1CC";
                    ExternalDimensions = new Vector3(2.438f, 6.058f, 2.591f);
                    InternalDimensions = new Vector3(2.352f, 5.898f, 2.393f);
                    DoorOpeningDimensions = new Vector2(2.340f, 2.280f);
                    FloorZ = FloorElevationZ;
                    RoofZ = StandardRoofElevationZ;
                    MaxFullSlots = 10;
                    MaxHalfSlots = 10;
                    BulkCapacityKg = 27_000.0f;
                    HasForkliftPockets = true;
                    ForkliftPocketCenterDistance = 2.050f;
                    CornerCastingsCenterDistance = new Vector2(2.259f, 5.853f);
                    Initialize20ftSlots();
                    break;

                case WcidFlatRack20:
                    Kind = DeployableKind.IsoFlatRack20;
                    IsoGroup = "22P1";
                    IsoType = "1CC";
                    ExternalDimensions = new Vector3(2.438f, 6.058f, 2.591f);
                    InternalDimensions = new Vector3(2.352f, 5.898f, 2.393f);
                    DoorOpeningDimensions = new Vector2(2.340f, 2.280f);
                    FloorZ = FloorElevationZ;
                    RoofZ = StandardRoofElevationZ;
                    MaxFullSlots = 10;
                    MaxHalfSlots = 10;
                    BulkCapacityKg = 32_000.0f;
                    HasForkliftPockets = true;
                    ForkliftPocketCenterDistance = 2.050f;
                    CornerCastingsCenterDistance = new Vector2(2.259f, 5.853f);
                    Initialize20ftSlots();
                    break;

                case WcidFlatRack40:
                    Kind = DeployableKind.IsoFlatRack40;
                    IsoGroup = "42P1";
                    IsoType = "1AA";
                    ExternalDimensions = new Vector3(2.438f, 12.192f, 2.591f);
                    InternalDimensions = new Vector3(2.352f, 12.032f, 2.393f);
                    DoorOpeningDimensions = new Vector2(2.340f, 2.280f);
                    FloorZ = FloorElevationZ;
                    RoofZ = StandardRoofElevationZ;
                    MaxFullSlots = 20;
                    MaxHalfSlots = 20;
                    BulkCapacityKg = 40_000.0f;
                    HasForkliftPockets = false;
                    CornerCastingsCenterDistance = new Vector2(2.259f, 11.985f);
                    Initialize40ftSlots();
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(wcid), $"Unknown container WCID: {wcid}");
            }
        }

        private void InitializeReefer20Slots()
        {
            Slots.Clear();
            foreach (var r in ContainerLogistics.PinwheelSlotsReefer20)
            {
                Slots.Add(new PinwheelBaySlot
                {
                    SlotIndex = r.SlotIndex,
                    X = (float)r.X,
                    Y = (float)r.Y,
                    Orient = r.Orient,
                    Dx = (float)r.Dx,
                    Dy = (float)r.Dy,
                });
            }
        }

        private void InitializeReefer40Slots()
        {
            Slots.Clear();
            foreach (var r in ContainerLogistics.PinwheelSlotsReefer40)
            {
                Slots.Add(new PinwheelBaySlot
                {
                    SlotIndex = r.SlotIndex,
                    X = (float)r.X,
                    Y = (float)r.Y,
                    Orient = r.Orient,
                    Dx = (float)r.Dx,
                    Dy = (float)r.Dy,
                });
            }
        }

        private void Initialize20ftSlots()
        {
            Slots.Clear();
            foreach (var r in ContainerLogistics.PinwheelSlots20)
            {
                Slots.Add(new PinwheelBaySlot
                {
                    SlotIndex = r.SlotIndex,
                    X = (float)r.X,
                    Y = (float)r.Y,
                    Orient = r.Orient,
                    Dx = (float)r.Dx,
                    Dy = (float)r.Dy,
                });
            }
        }

        private void Initialize40ftSlots()
        {
            Slots.Clear();
            foreach (var r in ContainerLogistics.PinwheelSlots40)
            {
                Slots.Add(new PinwheelBaySlot
                {
                    SlotIndex = r.SlotIndex,
                    X = (float)r.X,
                    Y = (float)r.Y,
                    Orient = r.Orient,
                    Dx = (float)r.Dx,
                    Dy = (float)r.Dy,
                });
            }
        }

        public static Weenie BuildWeenie(uint wcid, Vehicle parentVehicle = null, Player deployer = null)
        {
            return wcid switch
            {
                Wcid20ft => BuildDeployableWeenie(Wcid20ft, "hbcontainer_20ft", "20-ft Standard ISO Container (1CC / 22G1)", "20-ft standard shipping container with rear cargo doors and fold-down ramp."),
                Wcid40ft => BuildDeployableWeenie(Wcid40ft, "hbcontainer_40ft", "40-ft Standard ISO Container (1AA / 42G1)", "40-ft standard shipping container with rear cargo doors and fold-down ramp."),
                Wcid40ftHC => BuildDeployableWeenie(Wcid40ftHC, "hbcontainer_40fthc", "40-ft High-Cube ISO Container (1AAA / 45G1)", "40-ft high-cube shipping container with rear cargo doors and fold-down ramp."),
                WcidReefer20 => BuildDeployableWeenie(WcidReefer20, "hbcontainer_reefer20", "20-ft Refrigerated ISO Container (22R1)", "20-ft 5 kW refrigerated ISO container. Freezes perishable decay at 0.0x while powered."),
                WcidReefer40HC => BuildDeployableWeenie(WcidReefer40HC, "hbcontainer_reefer40hc", "40-ft High-Cube Refrigerated ISO Container (45R1)", "40-ft HC 6 kW refrigerated ISO container. Freezes perishable decay at 0.0x while powered."),
                WcidTank20 => BuildDeployableWeenie(WcidTank20, "hbcontainer_tank20", "20-ft Liquid Tanktainer (22T1)", "24,000 L liquid chemical & crude oil tanktainer."),
                WcidGasTank20 => BuildDeployableWeenie(WcidGasTank20, "hbcontainer_gastank20", "20-ft Pressurized Gas Tanktainer (22K2)", "20,000 L pressurized LPG & associated gas tanktainer."),
                WcidDryBulk20 => BuildDeployableWeenie(WcidDryBulk20, "hbcontainer_drybulk20", "20-ft Dry Bulk ISO Container (22B0)", "26 t granular ore, coal, limestone & silica dry bulk container."),
                WcidOpenTop20 => BuildDeployableWeenie(WcidOpenTop20, "hbcontainer_opentop20", "20-ft Open-Top ISO Container (22U1)", "27 t crane-loaded open-top scrap, chitin & timber container."),
                WcidFlatRack20 => BuildDeployableWeenie(WcidFlatRack20, "hbcontainer_flatrack20", "20-ft Heavy Flat-Rack ISO Container (22P1)", "32 t heavy industrial flat-rack ISO container."),
                WcidFlatRack40 => BuildDeployableWeenie(WcidFlatRack40, "hbcontainer_flatrack40", "40-ft Heavy Flat-Rack ISO Container (42P1)", "40 t heavy industrial flat-rack for rotary oil rigs and large skids."),
                _ => BuildDeployableWeenie(wcid, "hbcontainer", "ISO Container", "Shipping container.")
            };
        }

        public void SetDoorProgress(float progress)
        {
            if (float.IsNaN(progress))
            {
                DoorProgress = 0.0f;
                DoorState = ContainerDoorState.Closed;
                return;
            }

            DoorProgress = Math.Clamp(progress, 0.0f, 1.0f);
            if (DoorProgress <= 0.0f)
                DoorState = ContainerDoorState.Closed;
            else if (DoorProgress >= 1.0f)
                DoorState = ContainerDoorState.Open;
            else if (DoorState == ContainerDoorState.Closed)
                DoorState = ContainerDoorState.Opening;
            else if (DoorState == ContainerDoorState.Open)
                DoorState = ContainerDoorState.Closing;
        }

        public void OpenDoors()
        {
            if (!CanOperateDoors(out _)) return;
            if (DoorState == ContainerDoorState.Open) return;
            DoorState = ContainerDoorState.Opening;
        }

        public void CloseDoors()
        {
            if (DoorState == ContainerDoorState.Closed) return;
            DoorState = ContainerDoorState.Closing;
        }

        public void ToggleDoors()
        {
            if ((DoorState == ContainerDoorState.Closed || DoorState == ContainerDoorState.Closing) && !CanOperateDoors(out _))
                return;

            switch (DoorState)
            {
                case ContainerDoorState.Closed:
                    DoorState = ContainerDoorState.Opening;
                    break;
                case ContainerDoorState.Open:
                    DoorState = ContainerDoorState.Closing;
                    break;
                case ContainerDoorState.Opening:
                    DoorState = ContainerDoorState.Closing;
                    break;
                case ContainerDoorState.Closing:
                    DoorState = ContainerDoorState.Opening;
                    break;
            }
        }

        public bool TryStorePerishableItem(WorldObject item, out string error)
        {
            error = null;
            if (item == null || item.IsDestroyed)
            {
                error = "Target item is unavailable.";
                return false;
            }
            if (!Economy.PerishableDecay.IsPerishable(item))
            {
                error = "Item is not a perishable commodity.";
                return false;
            }
            if (PerishableCargoItems.Count >= Math.Max(8, MaxFullSlots * 4))
            {
                error = "Reefer perishable cargo hold is full.";
                return false;
            }
            Economy.PerishableDecay.EnsureInitialized(item);
            if (!PerishableCargoItems.Contains(item))
                PerishableCargoItems.Add(item);
            return true;
        }

        public bool TryRetrievePerishableItem(uint itemGuid, out WorldObject item)
        {
            for (int i = 0; i < PerishableCargoItems.Count; i++)
            {
                if (PerishableCargoItems[i].Guid.Full == itemGuid)
                {
                    item = PerishableCargoItems[i];
                    PerishableCargoItems.RemoveAt(i);
                    return true;
                }
            }
            item = null;
            return false;
        }

        public override void Tick(double elapsedSeconds)
        {
            base.Tick(elapsedSeconds);

            if (double.IsFinite(elapsedSeconds) && elapsedSeconds > 0.0 && PerishableCargoItems.Count > 0)
            {
                bool reeferPowered = IsPoweredReefer;
                for (int i = PerishableCargoItems.Count - 1; i >= 0; i--)
                {
                    var item = PerishableCargoItems[i];
                    if (item == null || item.IsDestroyed || Economy.PerishableDecay.TickItem(item, elapsedSeconds, reeferPowered))
                    {
                        PerishableCargoItems.RemoveAt(i);
                        if (item != null && !item.IsDestroyed)
                        {
                            try { item.Destroy(false); } catch (NullReferenceException) { }
                        }
                    }
                }
            }

            if (DoorState == ContainerDoorState.Closed || DoorState == ContainerDoorState.Open)
                return;

            if (!double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0.0)
                return;

            float delta = (float)(elapsedSeconds / (double)DoorAnimationDurationSec);

            if (DoorState == ContainerDoorState.Opening)
            {
                DoorProgress = Math.Clamp(DoorProgress + delta, 0.0f, 1.0f);
                if (DoorProgress >= 0.9999f)
                {
                    DoorProgress = 1.0f;
                    DoorState = ContainerDoorState.Open;
                    BroadcastState();
                }
            }
            else if (DoorState == ContainerDoorState.Closing)
            {
                DoorProgress = Math.Clamp(DoorProgress - delta, 0.0f, 1.0f);
                if (DoorProgress <= 0.0001f)
                {
                    DoorProgress = 0.0f;
                    DoorState = ContainerDoorState.Closed;
                    BroadcastState();
                }
            }
        }

        public override void ActOnUse(WorldObject activator)
        {
            if ((DoorState == ContainerDoorState.Closed || DoorState == ContainerDoorState.Closing) && !CanOperateDoors(out var reason))
            {
                if (activator is Player p)
                    p.SendMessage(reason, ChatMessageType.Broadcast);
                return;
            }

            ToggleDoors();
            if (activator is Player player)
            {
                var doorStr = DoorState == ContainerDoorState.Opening ? "OPENING" :
                              DoorState == ContainerDoorState.Closing ? "CLOSING" :
                              DoorState == ContainerDoorState.Open ? "OPEN" : "CLOSED";
                var typeStr = IsoGroup;
                var checkDigit = ComputeIso6346CheckDigit("HLTB", 'U', SerialNumber);
                var label = OccupiedFullBayCount >= 7 ? " (FOB-in-a-Box)" : "";
                var msg = $"[ISO 6346] HLTB U {SerialNumber:D6}-{checkDigit} [{typeStr}] | Doors: {doorStr} | Cargo: {OccupiedFullBayCount}/{MaxFullSlots} Full Slots{label}";
                player.SendMessage(msg, ChatMessageType.Broadcast);
            }
            BroadcastState();
        }

        public static int ComputeIso6346CheckDigit(string owner, char category, uint serial)
        {
            if (serial > 999999)
                throw new ArgumentException($"Invalid ISO 6346 serial number (must be 0-999999): {serial}");

            var cleanedOwner = owner?.Trim().ToUpperInvariant() ?? "";
            string code;
            if (cleanedOwner.Length >= 4)
                code = $"{cleanedOwner}{serial:D6}";
            else
                code = $"{cleanedOwner}{char.ToUpperInvariant(category)}{serial:D6}";
            return ComputeIso6346CheckDigit(code);
        }

        public static int ComputeIso6346CheckDigit(string prefix, uint serial)
        {
            if (serial > 999999)
                throw new ArgumentException($"Invalid ISO 6346 serial number (must be 0-999999): {serial}");

            var cleaned = prefix?.Trim().ToUpperInvariant() ?? "";
            return ComputeIso6346CheckDigit($"{cleaned}{serial:D6}");
        }

        public static int ComputeIso6346CheckDigit(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                throw new ArgumentException("ISO 6346 container string cannot be null or empty.");

            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];

                if (char.IsWhiteSpace(ch) || ch == '-')
                    continue;

                if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
                {
                    sb.Append(char.ToUpperInvariant(ch));
                }
                else
                {
                    throw new ArgumentException($"Invalid character in ISO 6346 string: '{(ch == '\0' ? "\\0" : ch.ToString())}'");
                }
            }

            var cleaned = sb.ToString();

            if (cleaned.Length != 10 && cleaned.Length != 11)
                throw new ArgumentException($"Invalid ISO 6346 input length ({cleaned.Length}): '{raw}'");

            var prefix = cleaned.Substring(0, 4);
            var serial = cleaned.Substring(4, 6);

            if (!prefix.All(ch => ch >= 'A' && ch <= 'Z'))
                throw new ArgumentException($"Invalid ISO 6346 prefix: '{prefix}'");

            if (!serial.All(ch => ch >= '0' && ch <= '9'))
                throw new ArgumentException($"Invalid ISO 6346 serial: '{serial}'");

            if (cleaned.Length == 11 && (cleaned[10] < '0' || cleaned[10] > '9'))
                throw new ArgumentException($"Invalid ISO 6346 check digit: '{cleaned[10]}'");

            int sum = 0;
            for (int i = 0; i < 10; i++)
            {
                char ch = cleaned[i];
                int val;
                if (ch >= '0' && ch <= '9')
                {
                    val = ch - '0';
                }
                else
                {
                    if (!LetterWeights.TryGetValue(ch, out val))
                        throw new ArgumentException($"Invalid letter in ISO 6346: '{ch}'");
                }

                sum += val * (1 << i);
            }

            int remainder = sum % 11;
            return remainder % 10;
        }

        public static PalletSize DeterminePalletSize(uint wcid) => wcid switch
        {
            4000002 => PalletSize.Full, // RadarStation
            4000010 => PalletSize.Full, // FluxPod
            4000011 => PalletSize.Full, // SolarPanels
            4000012 => PalletSize.Full, // PowerGenerator
            4000013 => PalletSize.Full, // BatteryUnit (unified ISO 6780)
            4000014 => PalletSize.Full, // MissileTurret
            4000015 => PalletSize.Full, // GroundRadar (unified ISO 6780)
            4000016 => PalletSize.Full, // MortarTurret (unified ISO 6780)
            4000017 => PalletSize.Full, // LaserTurret (unified ISO 6780)
            4000070 => PalletSize.Full, // GprScanner (ISO 6780)
            4000071 => PalletSize.Full, // VibroseisSeismic (ISO 6780)
            4000072 => PalletSize.Full, // DiamondCoreDrill (ISO 6780)
            4000073 => PalletSize.Full, // MobileAssayLab (ISO 6780)
            4000074 => PalletSize.Full, // CoreSampleCrate (ISO 6780)
            4000092 => PalletSize.Full, // ForwardSiegeBeacon (unified ISO 6780)
            _ => PalletSize.None
        };

        public bool TryLoadWcid(int slotIndex, uint wcid, PalletSize palletSize, byte subSlot = 0, bool ignoreDoorState = false) =>
            TryLoadWcid(slotIndex, wcid, palletSize, subSlot, ignoreDoorState, null);

        public bool TryLoadWcid(int slotIndex, uint wcid, PalletSize palletSize, byte subSlot, bool ignoreDoorState, PalletCargoState? cargoState)
        {
            if (!ignoreDoorState && DoorProgress < 0.8f)
                return false;

            if (slotIndex < 0 || slotIndex >= Slots.Count)
                return false;

            if (palletSize != PalletSize.Full && palletSize != PalletSize.Half)
                return false;

            var slot = Slots[slotIndex];
            if (slot.Occupied || slot.OccupiedSubSlots != 0)
                return false;

            // Normalize any legacy Half pallet request onto unified Full slot (subSlot = 0)
            slot.Occupied = true;
            slot.OccupiedWcids[0] = wcid;
            slot.OccupiedWcids[1] = 0;
            slot.OccupiedPalletSize = PalletSize.Full;
            slot.OccupiedSubSlots = 0x03;
            slot.CargoStates[0] = cargoState ?? default;
            slot.CargoStates[1] = default;
            return true;
        }

        public bool TryLoadWcid(int slotIndex, uint wcid, byte subSlot = 0, bool ignoreDoorState = false)
        {
            var pallet = DeterminePalletSize(wcid);
            if (pallet == PalletSize.None) return false;
            return TryLoadWcid(slotIndex, wcid, pallet, 0, ignoreDoorState);
        }

        public bool TryPackDeployable(uint deployableGuid)
        {
            if (IsDestroyed || IsPacked || DoorProgress < 0.8f)
                return false;

            var radar = AirDefenseManager.Stations.FirstOrDefault(s => s.Guid.Full == deployableGuid);
            if (radar != null)
            {
                if (radar.IsDestroyed)
                    return false;
                var (rx, ry, rz) = radar.Location != null ? Vehicle.ToGlobal(radar.Location) : (0.0, 0.0, 0.0);
                var rPos = new Vector3((float)rx, (float)ry, (float)rz);
                if (Vector3.Distance(Position, rPos) > 15.0f)
                    return false;

                for (int i = 0; i < Slots.Count; i++)
                {
                    var slot = Slots[i];
                    if (!slot.Occupied && slot.OccupiedSubSlots == 0)
                    {
                        slot.Occupied = true;
                        slot.OccupiedWcids[0] = 4000002;
                        slot.OccupiedWcids[1] = 0;
                        slot.OccupiedPalletSize = PalletSize.Full;
                        slot.OccupiedSubSlots = 0x03;
                        var radarOrigin = radar.OriginLandblockId != 0
                            ? radar.OriginLandblockId
                            : (radar.Location != null ? Economy.SiegeManager.PackOriginLandblockId(radar.Location.LandblockId) : 0u);
                        slot.CargoStates[0] = new PalletCargoState
                        {
                            HasState = radarOrigin != 0,
                            OriginLandblockId = radarOrigin,
                        };
                        slot.CargoStates[1] = default;

                        AirDefenseManager.UnregisterStation(deployableGuid);
                        radar.Destroy();
                        return true;
                    }
                }
                return false;
            }

            var dep = DeployableManager.GetDeployable(deployableGuid);
            if (dep != null)
            {
                if (!DeployableManager.CanPackOrDestroy(dep) || dep.IsDestroyed || dep.IsPacked || dep.Pallet == PalletSize.None)
                    return false;
                var (dx, dy, dz) = dep.Location != null ? Vehicle.ToGlobal(dep.Location) : (0.0, 0.0, 0.0);
                var dPos = new Vector3((float)dx, (float)dy, (float)dz);
                if (Vector3.Distance(Position, dPos) > 15.0f)
                    return false;

                for (int i = 0; i < Slots.Count; i++)
                {
                    var slot = Slots[i];
                    if (!slot.Occupied && slot.OccupiedSubSlots == 0)
                    {
                        slot.Occupied = true;
                        slot.OccupiedWcids[0] = dep.Wcid;
                        slot.OccupiedWcids[1] = 0;
                        slot.OccupiedPalletSize = PalletSize.Full;
                        slot.OccupiedSubSlots = 0x03;
                        slot.CargoStates[0] = dep.CaptureCargoState();
                        slot.CargoStates[1] = default;

                        dep.Destroy();
                        return true;
                    }
                }
            }

            return false;
        }

        public bool TryUnpackSlot(int slotIndex, out uint wcid, sbyte subSlot = -1) =>
            TryUnpackSlot(slotIndex, out wcid, out _, subSlot);

        public bool TryUnpackSlot(int slotIndex, out uint wcid, out PalletCargoState cargoState, sbyte subSlot = -1)
        {
            wcid = 0;
            cargoState = default;
            if (DoorProgress < 0.8f)
                return false;

            if (slotIndex < 0 || slotIndex >= Slots.Count)
                return false;

            var slot = Slots[slotIndex];
            if (!slot.Occupied && slot.OccupiedSubSlots == 0)
                return false;
            if (slot.OccupiedPalletSize == PalletSize.None)
                return false;

            bool useZero = slot.OccupiedWcids[0] != 0;
            wcid = useZero ? slot.OccupiedWcids[0] : slot.OccupiedWcids[1];
            cargoState = useZero ? slot.CargoStates[0] : slot.CargoStates[1];
            slot.Occupied = false;
            slot.OccupiedWcids[0] = 0;
            slot.OccupiedWcids[1] = 0;
            slot.CargoStates[0] = default;
            slot.CargoStates[1] = default;
            slot.OccupiedPalletSize = PalletSize.None;
            slot.OccupiedSubSlots = 0;
            return true;
        }

        public bool TryUnpackSlot(int slotIndex, out WorldObject spawned, sbyte subSlot = -1)
        {
            spawned = null;
            if (DoorProgress < 0.8f || slotIndex < 0 || slotIndex >= Slots.Count)
                return false;

            var slot = Slots[slotIndex];
            if (!slot.Occupied && slot.OccupiedSubSlots == 0)
                return false;
            if (slot.OccupiedPalletSize == PalletSize.None)
                return false;

            if (!TryUnpackSlot(slotIndex, out uint wcid, out PalletCargoState cargoState, 0))
                return false;

            var (spawnPos, _) = ComputeUnpackSpawnLocation();
            var player = DeployerPlayerGuid != 0 ? PlayerManager.GetOnlinePlayer(DeployerPlayerGuid) : null;

            if (wcid == 4000002) // RadarStation
            {
                var weenie = RadarStation.BuildWeenie(null, player);
                ObjectGuid guid;
                try { guid = GuidManager.NewDynamicGuid(); }
                catch (NullReferenceException) { guid = new ObjectGuid(0x75000000u | ((uint)new Random().Next(0x00010000, 0x000FFFFF))); }

                var station = new RadarStation(weenie, guid, null, player)
                {
                    Location = spawnPos,
                    OriginLandblockId = cargoState.OriginLandblockId != 0
                        ? cargoState.OriginLandblockId
                        : Economy.SiegeManager.PackOriginLandblockId(spawnPos.LandblockId),
                };
                if (!DeployableManager.TryEnterWorld(station))
                {
                    try { GuidManager.RecycleDynamicGuid(guid); } catch (NullReferenceException) { }
                    TryLoadWcid(slotIndex, wcid, PalletSize.Full, 0, ignoreDoorState: true, cargoState);
                    return false;
                }
                AirDefenseManager.RegisterStation(station);
                station.BroadcastState();
                spawned = station;
                return true;
            }
            else
            {
                var dep = DeployableManager.SpawnDeployable(wcid, spawnPos, player);
                if (dep == null)
                {
                    TryLoadWcid(slotIndex, wcid, PalletSize.Full, 0, ignoreDoorState: true, cargoState);
                    return false;
                }
                if (cargoState.HasState || cargoState.OriginLandblockId != 0)
                {
                    dep.RestoreCargoState(cargoState);
                    dep.BroadcastState();
                }
                spawned = dep;
                return true;
            }
        }

        public int UnpackAll(out List<uint> unpackedWcids)
        {
            unpackedWcids = new List<uint>();
            if (DoorProgress < 0.8f)
                return 0;

            foreach (var slot in Slots)
            {
                if (slot.Occupied || slot.OccupiedSubSlots != 0)
                {
                    uint wcid = slot.OccupiedWcids[0] != 0 ? slot.OccupiedWcids[0] : slot.OccupiedWcids[1];
                    if (wcid != 0)
                        unpackedWcids.Add(wcid);

                    slot.Occupied = false;
                    slot.OccupiedWcids[0] = 0;
                    slot.OccupiedWcids[1] = 0;
                    slot.CargoStates[0] = default;
                    slot.CargoStates[1] = default;
                    slot.OccupiedPalletSize = PalletSize.None;
                    slot.OccupiedSubSlots = 0;
                }
            }

            return unpackedWcids.Count;
        }

        public int UnpackAll(out List<WorldObject> spawnedList)
        {
            spawnedList = new List<WorldObject>();
            if (DoorProgress < 0.8f)
                return 0;

            for (int i = 0; i < Slots.Count; i++)
            {
                while (Slots[i].Occupied || Slots[i].OccupiedSubSlots != 0)
                {
                    if (TryUnpackSlot(i, out WorldObject obj) && obj != null)
                        spawnedList.Add(obj);
                    else
                        break;
                }
            }

            return spawnedList.Count;
        }

        private (Position pos, float heading) ComputeUnpackSpawnLocation()
        {
            float halfExtL = ExternalDimensions.Y / 2f;
            float localX = 0f;
            float localY = -halfExtL - RampLength - 1.5f;

            float heading = HeadingRad;
            float cosH = (float)Math.Cos(heading);
            float sinH = (float)Math.Sin(heading);
            float spawnX = Position.X + localX * cosH + localY * sinH;
            float spawnY = Position.Y - localX * sinH + localY * cosH;

            var gz = VehicleTerrain.Ground(spawnX, spawnY);
            float spawnZ = !double.IsNaN(gz) ? (float)gz : Position.Z;

            var pos = Vehicle.ToPosition(spawnX, spawnY, spawnZ, Location?.Rotation ?? Vehicle.YawOnly(heading));
            return (pos, heading);
        }

        public BridgeSupport ProbeWalkableSupport(float worldX, float worldY, float worldZ)
        {
            float dx = worldX - Position.X;
            float dy = worldY - Position.Y;
            float cosH = (float)Math.Cos(HeadingRad);
            float sinH = (float)Math.Sin(HeadingRad);

            float localX = dx * cosH - dy * sinH;
            float localY = dx * sinH + dy * cosH;

            float halfExtW = ExternalDimensions.X / 2f;
            float halfExtL = ExternalDimensions.Y / 2f;
            float halfIntW = InternalDimensions.X / 2f;
            float halfIntL = InternalDimensions.Y / 2f;

            // 1. Roof Support
            if (Math.Abs(localX) <= halfExtW && Math.Abs(localY) <= halfExtL)
            {
                float deckZ = Position.Z + RoofZ;
                if (Math.Abs(worldZ - deckZ) <= 0.5f)
                {
                    return new BridgeSupport
                    {
                        Found = true,
                        DeckZ = deckZ,
                        Nx = 0,
                        Ny = 0,
                        Nz = 1.0,
                    };
                }
            }

            // 2. Interior Floor Support
            if (DoorProgress > 0.05f)
            {
                if (Math.Abs(localX) <= halfIntW && Math.Abs(localY) <= halfIntL)
                {
                    float deckZ = Position.Z + FloorZ;
                    if (Math.Abs(worldZ - deckZ) <= 0.5f)
                    {
                        return new BridgeSupport
                        {
                            Found = true,
                            DeckZ = deckZ,
                            Nx = 0,
                            Ny = 0,
                            Nz = 1.0,
                        };
                    }
                }
            }

            // 3. Fold-Down Ramp Support
            if (DoorProgress > 0.05f)
            {
                float rampStartY = -halfExtL;
                float rampEndY = rampStartY - RampLength;
                float halfDoorW = DoorOpeningDimensions.X / 2f;

                if (Math.Abs(localX) <= halfDoorW && localY <= rampStartY && localY >= rampEndY)
                {
                    float t = (rampStartY - localY) / RampLength;
                    float localDeckZ = FloorZ * (1.0f - t);
                    float deckZ = Position.Z + localDeckZ;

                    if (Math.Abs(worldZ - deckZ) <= 0.5f)
                    {
                        float sinTheta = FloorZ / RampLength;
                        float theta = (float)Math.Asin(sinTheta);
                        float cosTheta = (float)Math.Cos(theta);

                        float nx = -sinTheta * (float)Math.Sin(HeadingRad);
                        float ny = -sinTheta * (float)Math.Cos(HeadingRad);
                        float nz = cosTheta;

                        return new BridgeSupport
                        {
                            Found = true,
                            DeckZ = deckZ,
                            Nx = nx,
                            Ny = ny,
                            Nz = nz,
                        };
                    }
                }
            }

            return default;
        }

        public VehicleContainerStateMsg CreateContainerStateMsg()
        {
            var msg = new VehicleContainerStateMsg
            {
                ContainerGuid = Guid.Full,
                ContainerKind = (uint)Kind,
                DoorState = (byte)DoorState,
                LiveryId = LiveryId,
                MaxFullSlots = (byte)MaxFullSlots,
                Flags = 1,
                OwnerGuid = DeployerPlayerGuid,
                Cell = Location?.Cell ?? 0,
                Position = Location != null ? Location.Pos : Position, // wire contract: landblock-local (vehicles.protocol.xml); the Position property is global
                Heading = HeadingRad,
                DoorProgress = DoorProgress,
                SerialNumber = SerialNumber,
            };

            foreach (var s in Slots)
            {
                if (s.Occupied || s.OccupiedSubSlots != 0)
                {
                    if (s.OccupiedPalletSize == PalletSize.None) continue;
                    msg.Slots.Add(new ContainerSlotWire
                    {
                        SlotIndex = (byte)s.SlotIndex,
                        PalletSize = (byte)PalletSize.Full,
                        SubSlot = 0,
                        Reserved = 0,
                        CargoWcid = s.OccupiedWcid,
                    });
                }
            }

            return msg;
        }

        public override void BroadcastState(float range = 600.0f)
        {
            if (Location == null) return;
            var deployer = DeployerPlayerGuid != 0 ? PlayerManager.GetOnlinePlayer(DeployerPlayerGuid) : null;
            VehicleManager.BroadcastNear(Location, range, deployer, () => CreateContainerStateMsg());
        }

        protected override bool BroadcastDespawnOnDestroy => false;

        public override void Destroy(bool raiseNotifyOfDestructionEvent = true, bool fromLandblockUnload = false)
        {
            if (IsDestroyed) return;

            if (MountedOnTrailerGuid != 0)
            {
                var trailer = DeployableManager.GetDeployable(MountedOnTrailerGuid) as SemiTrailerDeployable;
                if (trailer != null && trailer.MountedContainerGuid == Guid.Full)
                {
                    trailer.MountedContainerGuid = 0;
                    trailer.ContainerSlot = 0;
                    trailer.ContainerExplicitCenter = false;
                    trailer.TwistlockLocked = false;
                    if (trailer.CoupledTractorGuid != 0)
                    {
                        var tractor = VehicleManager.Get(trailer.CoupledTractorGuid);
                        if (tractor != null && tractor.HitchedTrailerGuid == trailer.Guid.Full)
                        {
                            tractor.GroundState.TowMassMul = TrailerKinematics.TowMassEmptyChassis;
                            tractor.TrailerFlags = trailer.ComputeTrailerFlags();
                            tractor.PilotStateAcc = 1.0;
                            tractor.ObserverStateAcc = 1.0;
                        }
                    }
                    if (!fromLandblockUnload)
                        trailer.BroadcastState();
                }
                MountedOnTrailerGuid = 0;
            }

            foreach (var tr in DeployableManager.GetAll().OfType<SemiTrailerDeployable>())
            {
                if (!tr.IsDestroyed && tr.IsSidelifter && tr.TransferContainerGuid == Guid.Full)
                    tr.OnTransferContainerDestroyed(fromLandblockUnload);
            }

            if (!fromLandblockUnload && Location != null && PhysicsObj != null)
            {
                var deployer = DeployerPlayerGuid != 0 ? PlayerManager.GetOnlinePlayer(DeployerPlayerGuid) : null;
                var at = new Position(Location);
                var guid = Guid.Full;
                VehicleManager.BroadcastNear(at, 600.0f, deployer, () => new VehicleEventMsg
                {
                    Vehicle = guid,
                    Kind = (uint)VehicleEventKind.Despawn,
                    Step = 0,
                    Subject = guid,
                    Cell = at.Cell,
                    Position = at.Pos,
                    Value = 0f,
                });
            }

            base.Destroy(raiseNotifyOfDestructionEvent, fromLandblockUnload);
        }
    }
}
