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
        public uint DeployerMonarchId { get; set; }
        public uint OriginLandblockId { get; set; }
        public uint AffiliatedTownId { get; set; }
        public uint OwnerMonarchId { get; set; }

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
        public bool IsStowed { get; set; } = false;
        internal LandblockId? PendingRelocateFromLandblock { get; set; }

        public virtual bool ConnectsToMicroGrid => Pallet != PalletSize.None;
        public virtual bool IsGeneratorUnit => Economy.IndustryManager.GetPowerSpecWatts(Wcid) < 0f;
        public virtual bool IsPowerConsumerUnit => !IsGeneratorUnit && Economy.IndustryManager.GetPowerSpecWatts(Wcid) > 0f;

        public bool IsPowered =>
            !IsPacked && IsActive && !IsStowed &&
            Grid != null &&
            (Grid.Pod == null || (!Grid.Pod.IsDestroyed && !Grid.Pod.IsPacked && Grid.Pod.IsActive && !Grid.Pod.IsStowed)) &&
            (OnlineFlags & DeployableOnlineFlags.Powered) != 0;

        public Vector3 Position => Location != null
            ? new Vector3((float)Location.Pos.X, (float)Location.Pos.Y, (float)Location.Pos.Z)
            : Vector3.Zero;

        public virtual Vector3 GlobalPosition
        {
            get
            {
                if (Location == null) return Vector3.Zero;
                var (gx, gy, gz) = Vehicle.ToGlobal(Location);
                return new Vector3((float)gx, (float)gy, (float)gz);
            }
        }

        public float Heading => Location != null
            ? (float)VehicleManager.HeadingOf(Location.Rotation)
            : 0.0f;

        protected DeployableBase(Weenie weenie, ObjectGuid guid, Vehicle parentVehicle = null, Player deployer = null)
            : base(weenie, guid)
        {
            ParentVehicleGuid = parentVehicle?.Guid.Full ?? 0;
            DeployerPlayerGuid = deployer?.Guid.Full ?? 0;
            DeployerMonarchId = deployer != null ? Command.Handlers.TownCommands.ResolveEffectiveMonarchId(deployer) : 0u;
            if (IsPowerConsumerUnit)
                OnlineFlags = 0;
        }

        public VehicleDeployableStateMsg CreateStateMsg()
        {
            byte wireOnlineFlags = 0;
            if (!IsPacked)
            {
                if (IsStowed)
                    wireOnlineFlags = DeployableOnlineFlags.Stowed;
                else if (IsActive)
                    wireOnlineFlags = OnlineFlags;
            }

            return new VehicleDeployableStateMsg
            {
                DeployableGuid = Guid.Full,
                DeployableKind = (uint)Kind,
                PalletSize = (byte)Pallet,
                OnlineFlags = wireOnlineFlags,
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

        public virtual PalletCargoState CaptureCargoState() => new PalletCargoState
        {
            HasState = true,
            AmmoRemaining = AmmoRemaining,
            FuelRemaining = FuelRemaining,
            EnergyStoredJoules = EnergyStoredJoules,
            ReloadTimerS = 0f,
            OriginLandblockId = OriginLandblockId,
        };

        public virtual void RestoreCargoState(PalletCargoState state)
        {
            if (state.OriginLandblockId != 0)
                OriginLandblockId = state.OriginLandblockId;
            if (!state.HasState) return;
            AmmoRemaining = state.AmmoRemaining;
            FuelRemaining = state.FuelRemaining;
            EnergyStoredJoules = state.EnergyStoredJoules;
        }

        public virtual bool SetStowed(bool stowed, Player actor = null)
        {
            if (IsDestroyed || IsPacked || Pallet == PalletSize.None)
                return false;

            if (stowed)
            {
                IsStowed = true;
                IsActive = false;
                OnlineFlags = (byte)((OnlineFlags | DeployableOnlineFlags.Stowed) & ~(DeployableOnlineFlags.Powered | DeployableOnlineFlags.Active | DeployableOnlineFlags.Elevated));
                PowerWatts = 0f;
                ElevationM = 0f;
                PitchRad = 0f;
                YawRad = 0f;
                RollRad = 0f;

                if (Grid != null)
                {
                    if (this is FluxPodDeployable)
                    {
                        foreach (var u in Grid.Units)
                        {
                            if (u != this)
                            {
                                Grid.Unregister(u);
                                byte nextFlags = (byte)(u.OnlineFlags & ~(DeployableOnlineFlags.Powered | DeployableOnlineFlags.InFluxRange));
                                if (nextFlags != u.OnlineFlags)
                                {
                                    u.OnlineFlags = nextFlags;
                                    u.BroadcastState();
                                }
                            }
                        }
                        DeployableManager.UnregisterGrid(Grid);
                    }
                    else
                    {
                        Grid.Unregister(this);
                        Grid = null;
                    }
                }
            }
            else
            {
                IsStowed = false;
                IsActive = true;
                OnlineFlags = (byte)((OnlineFlags & ~DeployableOnlineFlags.Stowed) | DeployableOnlineFlags.Active);

                if (this is FluxPodDeployable)
                {
                    if (Grid == null)
                        Grid = new MicroGrid((FluxPodDeployable)this);
                    Grid.Center = GlobalPosition;
                    DeployableManager.RegisterGrid(Grid);
                }
                else if (Grid == null)
                {
                    foreach (var g in DeployableManager.GetAllGrids())
                    {
                        if (g.Contains(GlobalPosition))
                        {
                            g.Register(this);
                            break;
                        }
                    }
                }
            }

            BroadcastState();
            return true;
        }

        public bool ToggleStow(Player actor = null) => SetStowed(!IsStowed, actor);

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

        protected virtual bool BroadcastDespawnOnDestroy => true;

        public override void Destroy(bool raiseNotifyOfDestructionEvent = true, bool fromLandblockUnload = false)
        {
            if (BroadcastDespawnOnDestroy && !IsDestroyed && !fromLandblockUnload && Location != null && PhysicsObj != null)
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
