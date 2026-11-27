using System;
using System.Collections.Generic;
using System.Numerics;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Vehicles.AirDefense
{
    public class RadarStation : WorldObject
    {
        public const uint RadarWeenieClassId = 4_000_002;
        public const float MastHeightM = 3.1f;
        public const float TargetBeaconHeightM = 1.2f;
        public const float MaxRangeM = 32187.0f; // 20 statute miles
        public const float MaxCeilingAglM = 1550.0f;
        public const float MinFloorAglM = 8.0f;
        public const float EarthRadiusM = 6371000.0f;

        public uint ParentVehicleGuid { get; }
        public uint DeployerPlayerGuid { get; }
        public uint DeployerMonarchId { get; internal set; }
        public uint DeployerFellowshipId { get; }
        public string DeployerMonarchName { get; }

        public uint OriginLandblockId { get; set; }
        public uint AffiliatedTownId { get; set; }
        public uint OwnerMonarchId { get; set; }

        public uint EffectiveMonarchId
        {
            get
            {
                if (AffiliatedTownId != 0)
                {
                    var state = Economy.TownEconomyManager.GetTownState(AffiliatedTownId);
                    if (state != null)
                    {
                        lock (state.SyncRoot)
                        {
                            if (state.Control.OwnerMonarchId != 0)
                                return state.Control.OwnerMonarchId;
                        }
                    }
                    if (OwnerMonarchId != 0)
                        return OwnerMonarchId;
                    return 0;
                }
                return OwnerMonarchId != 0 ? OwnerMonarchId : DeployerMonarchId;
            }
        }

        public GuildRadarPolicy EffectivePolicy =>
            Policy ?? (EffectiveMonarchId != 0 ? RadarIff.GetOrCreateMonarchPolicy(EffectiveMonarchId) : null);

        public bool IsOwnershipOverridden =>
            (AffiliatedTownId != 0 || OwnerMonarchId != 0) && EffectiveMonarchId != DeployerMonarchId;

        private bool _isActive = true;
        public bool IsActive
        {
            get => _isActive;
            set
            {
                _isActive = value;
                if (Sensor != null)
                {
                    Sensor.IsActive = value;
                    if (!value)
                        Sensor.ClearTracks();
                }
                if (!value)
                    SweepTimer = 0.0;
            }
        }
        public DateTime DeployedUtc { get; } = DateTime.UtcNow;
        public DateTime LastScanUtc { get; set; } = DateTime.MinValue;
        public double SweepTimer { get; set; } = 0.0;

        public IAirDefenseSensor Sensor { get; set; }
        public GuildRadarPolicy Policy { get; set; }

        public Vector3 Position
        {
            get
            {
                if (Location == null) return Vector3.Zero;
                var (gx, gy, gz) = Vehicle.ToGlobal(Location);
                return new Vector3((float)gx, (float)gy, (float)gz);
            }
        }

        public RadarStation(Weenie weenie, ObjectGuid guid, Vehicle parentVehicle, Player deployer)
            : base(weenie, guid)
        {
            ParentVehicleGuid = parentVehicle?.Guid.Full ?? 0;
            DeployerPlayerGuid = deployer?.Guid.Full ?? 0;
            DeployerMonarchId = deployer?.MonarchId ?? deployer?.Allegiance?.MonarchId ?? deployer?.Guid.Full ?? 0;
            DeployerFellowshipId = deployer?.Fellowship != null ? (uint)deployer.Fellowship.GetHashCode() : 0;
            DeployerMonarchName = deployer?.Allegiance?.Monarch?.Player?.Name ?? deployer?.Allegiance?.AllegianceName ?? deployer?.Name ?? string.Empty;
            Sensor = new AirDefenseSensor(guid.Full, Vector3.Zero, MaxRangeM, MaxCeilingAglM);
        }

        public void UpdateSensorPosition()
        {
            if (Sensor != null)
                Sensor.SensorPosition = Position;
        }

        public static Weenie BuildWeenie(Vehicle parentVehicle, Player deployer)
        {
            return new Weenie
            {
                WeenieClassId = RadarWeenieClassId,
                ClassName = "hbradar_station",
                WeenieType = WeenieType.Generic,
                PropertiesBool = new Dictionary<PropertyBool, bool>
                {
                    [PropertyBool.Stuck] = true,
                    [PropertyBool.Attackable] = false,
                    [PropertyBool.Ethereal] = true,
                    [PropertyBool.IgnoreCollisions] = true,
                    [PropertyBool.ReportCollisions] = false,
                    [PropertyBool.GravityStatus] = false,
                },
                PropertiesDID = new Dictionary<PropertyDataId, uint>
                {
                    [PropertyDataId.Setup] = 0x0200026B, // invisible generator shell; the r10 client_portal.dat (iteration 2074) has no 0x02000216, so the stand-in had no physics and AddWorldObject failed. The client draws its own model.
                    [PropertyDataId.Icon] = 0x06003711,
                },
                PropertiesFloat = new Dictionary<PropertyFloat, double>
                {
                    [PropertyFloat.DefaultScale] = 1.0,
                    [PropertyFloat.UseRadius] = 4.0,
                    [PropertyFloat.TimeToRot] = -1.0,
                },
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.ItemType] = (int)ItemType.Misc,
                    [PropertyInt.ItemUseable] = (int)Usable.Remote,
                    [PropertyInt.ShowableOnRadar] = (int)ACE.Entity.Enum.RadarBehavior.ShowAlways,
                    [PropertyInt.RadarBlipColor] = (int)ACE.Entity.Enum.RadarColor.Green,
                    [PropertyInt.Value] = 0,
                    [PropertyInt.EncumbranceVal] = 0,
                },
                PropertiesString = new Dictionary<PropertyString, string>
                {
                    [PropertyString.Name] = "AN/TPS-1 Mobile Air-Search Radar",
                    [PropertyString.Use] = "Autonomous mobile air-search radar station. Pack from vehicle rear.",
                },
            };
        }

        public VehicleDeployableStateMsg CreateStateMsg()
        {
            byte wireOnlineFlags = IsActive
                ? (byte)(DeployableOnlineFlags.Powered | DeployableOnlineFlags.Active)
                : DeployableOnlineFlags.Stowed;
            return new VehicleDeployableStateMsg
            {
                DeployableGuid = Guid.Full,
                DeployableKind = (uint)DeployableKind.RadarStation,
                PalletSize = (byte)PalletSize.Full,
                OnlineFlags = wireOnlineFlags,
                AmmoRemaining = 0,
                OwnerGuid = DeployerPlayerGuid,
                ParentVehicle = ParentVehicleGuid,
                Cell = Location?.Cell ?? 0,
                Position = Location != null ? new Vector3((float)Location.Pos.X, (float)Location.Pos.Y, (float)Location.Pos.Z) : Vector3.Zero, // wire contract: landblock-local
                Heading = Location != null ? (float)VehicleManager.HeadingOf(Location.Rotation) : 0.0f,
                PowerWatts = IsActive ? 1.0f : 0.0f,
                ElevationM = IsActive ? MastHeightM : 1.80f,
            };
        }

        public void BroadcastState(float range = 600.0f)
        {
            if (Location == null) return;
            var deployer = DeployerPlayerGuid != 0 ? PlayerManager.GetOnlinePlayer(DeployerPlayerGuid) : null;
            VehicleManager.BroadcastNear(Location, range, deployer, () => CreateStateMsg());
        }

        public void BroadcastContacts(IReadOnlyList<AirTrack> tracks)
        {
            if (Sensor == null || Location == null) return;
            var msg = Sensor.CreateRadarContactsMsg(ParentVehicleGuid);
            var deployer = DeployerPlayerGuid != 0 ? PlayerManager.GetOnlinePlayer(DeployerPlayerGuid) : null;
            VehicleManager.BroadcastNear(Location, MaxRangeM, deployer, () => msg);
        }

        public override void Destroy(bool raiseNotifyOfDestructionEvent = true, bool fromLandblockUnload = false)
        {
            if (!IsDestroyed && !fromLandblockUnload && Location != null && PhysicsObj != null)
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
            AirDefenseManager.UnregisterStation(Guid.Full);
            if (ParentVehicleGuid != 0)
            {
                var pv = VehicleManager.Get(ParentVehicleGuid);
                if (pv != null && pv.DeployedRadar == this)
                    pv.DeployedRadar = null;
            }
            base.Destroy(raiseNotifyOfDestructionEvent, fromLandblockUnload);
        }
    }
}
