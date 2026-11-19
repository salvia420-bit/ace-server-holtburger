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

namespace ACE.Server.Vehicles.Deployables
{
    /// <summary>
    /// Base class for all modular deployable units in the 8-unit ecosystem.
    /// Excluded from shard persistence in WorldObject_Database.cs:146.
    /// </summary>
    public abstract class DeployableBase : WorldObject
    {
        public DeployableKind Kind { get; protected set; }
        public PalletSize Pallet { get; protected set; }
        public uint Wcid => WeenieClassId;

        public MicroGrid Grid { get; set; }
        public uint ParentVehicleGuid { get; set; }
        public uint DeployerPlayerGuid { get; set; }

        public byte OnlineFlags { get; set; } = 1;
        public virtual float PowerWatts { get; set; }
        public virtual float EnergyStoredJoules { get; set; }
        public virtual float EnergyCapacityJoules { get; set; }
        public virtual float FuelRemaining { get; set; }
        public virtual ushort AmmoRemaining { get; set; }

        public float PitchRad { get; set; }
        public float YawRad { get; set; }
        public float RollRad { get; set; }
        public float ElevationM { get; set; }

        public bool IsPacked { get; set; } = false;
        public bool IsActive { get; set; } = true;
        internal LandblockId? PendingRelocateFromLandblock { get; set; }

        public Vector3 Position => Location != null
            ? new Vector3((float)Location.Pos.X, (float)Location.Pos.Y, (float)Location.Pos.Z)
            : Vector3.Zero;

        public float Heading => Location != null
            ? (float)VehicleManager.HeadingOf(Location.Rotation)
            : 0.0f;

        protected DeployableBase(Weenie weenie, ObjectGuid guid, Vehicle parentVehicle = null, Player deployer = null)
            : base(weenie, guid)
        {
            ParentVehicleGuid = parentVehicle?.Guid.Full ?? 0;
            DeployerPlayerGuid = deployer?.Guid.Full ?? 0;
        }

        public VehicleDeployableStateMsg CreateStateMsg()
        {
            return new VehicleDeployableStateMsg
            {
                DeployableGuid = Guid.Full,
                DeployableKind = (uint)Kind,
                PalletSize = (byte)Pallet,
                OnlineFlags = (byte)(IsActive && !IsPacked ? OnlineFlags : 0),
                AmmoRemaining = AmmoRemaining,
                OwnerGuid = DeployerPlayerGuid,
                ParentVehicle = ParentVehicleGuid,
                Cell = Location != null ? Location.Cell : 0,
                Position = Position,
                Heading = Heading,
                PowerWatts = PowerWatts,
                EnergyStoredJoules = EnergyStoredJoules,
                EnergyCapacityJoules = EnergyCapacityJoules,
                FuelRemaining = FuelRemaining,
                PitchRad = PitchRad,
                YawRad = YawRad,
                RollRad = RollRad,
                ElevationM = ElevationM,
            };
        }

        public virtual void BroadcastState(float range = 600.0f)
        {
            if (Location == null) return;
            var deployer = DeployerPlayerGuid != 0 ? PlayerManager.GetOnlinePlayer(DeployerPlayerGuid) : null;
            VehicleManager.BroadcastNear(Location, range, deployer, () => CreateStateMsg());
        }

        public static Weenie BuildDeployableWeenie(uint wcid, string className, string name, string useDesc)
        {
            return new Weenie
            {
                WeenieClassId = wcid,
                ClassName = className,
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
                    [PropertyString.Name] = name,
                    [PropertyString.Use] = useDesc,
                },
            };
        }

        public override void Destroy(bool raiseNotifyOfDestructionEvent = true, bool fromLandblockUnload = false)
        {
            DeployableManager.Unregister(Guid.Full);
            if (Grid != null)
            {
                Grid.Unregister(this);
                Grid = null;
            }
            base.Destroy(raiseNotifyOfDestructionEvent, fromLandblockUnload);
        }

        public virtual void Tick(double elapsedSeconds)
        {
        }
    }
}
