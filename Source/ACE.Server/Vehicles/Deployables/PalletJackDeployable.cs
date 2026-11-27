using System;
using System.Linq;
using System.Numerics;
using ACE.Entity;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Vehicles.Deployables
{
    /// <summary>
    /// ISO 3691-5 walk-behind pedestrian low-lift pallet jack (WCID 4000035, DeployableKind.PalletJack = 16).
    /// Subclasses DeployableBase; excluded from shard DB persistence.
    /// </summary>
    public class PalletJackDeployable : DeployableBase
    {
        public const uint WcidPalletJack = 4000035;
        public const uint StandInSetup = 0x0200026B;

        public const float LoweredForkHeightM = (float)ContainerLogistics.ForkLoweredZ; // 0.085f
        public const float RaisedForkHeightM = (float)ContainerLogistics.ForkRaisedZ;   // 0.200f
        public const double MaxGrabDistanceM = 3.5;
        public const double MaxPickDistanceM = 1.6;
        public const double MaxSlotEngageDistanceM = 1.8;
        public const double AntiTeleportSpeedMps = 3.2;
        public const double MaxPoseBudgetM = 1.5;

        public uint OperatorPlayerGuid { get; set; }
        public uint StowedOnTrailerGuid { get; set; }
        public float TillerAngle { get; set; }
        public float ForkHeightM { get; set; } = LoweredForkHeightM;
        public byte ForkState { get; set; } = 0; // 0=Lowered, 1=Raising, 2=Raised, 3=Lowering
        public uint CarriedWcid { get; set; }
        public PalletSize CarriedPalletSize { get; set; } = PalletSize.None;
        public PalletCargoState CarriedCargoState { get; set; }
        public bool OnContainerRampOrFloor { get; set; }
        public DateTime LastPoseUtc { get; set; }

        private double _poseBudgetM = MaxPoseBudgetM;
        private double _headingRad;
        private bool _hasPose;
        private Vector3? _customGlobalPos;

        public float HeadingRad
        {
            get => _hasPose || Location == null ? (float)_headingRad : (float)VehicleManager.HeadingOf(Location.Rotation);
            private set { _headingRad = GroundModel.WrapHeading(value); _hasPose = true; YawRad = (float)_headingRad; }
        }

        public override Vector3 GlobalPosition
        {
            get
            {
                if (_customGlobalPos.HasValue) return _customGlobalPos.Value;
                if (Location != null)
                {
                    var (gx, gy, gz) = Vehicle.ToGlobal(Location);
                    return new Vector3((float)gx, (float)gy, (float)gz);
                }
                return Vector3.Zero;
            }
        }

        public override string Name => "ISO 3691-5 Walk-Behind Pallet Jack";

        public PalletJackDeployable(Weenie weenie, ObjectGuid guid, Vehicle parentVehicle = null, Player deployer = null)
            : base(weenie, guid, parentVehicle, deployer)
        {
            Kind = DeployableKind.PalletJack;
            Pallet = PalletSize.None;
        }

        public PalletJackDeployable(Vector3? globalPos = null, float heading = 0f, Player deployer = null)
            : base(BuildWeenie(null, deployer), new ObjectGuid(0x75000000u | ((uint)new Random().Next(0x00010000, 0x000FFFFF))), null, deployer)
        {
            Kind = DeployableKind.PalletJack;
            Pallet = PalletSize.None;
            if (globalPos.HasValue)
                SetWorldPose(globalPos.Value.X, globalPos.Value.Y, globalPos.Value.Z, heading);
            else
                HeadingRad = heading;
        }

        public static Weenie BuildWeenie(Vehicle parentVehicle = null, Player deployer = null) =>
            BuildDeployableWeenie(
                WcidPalletJack,
                "hbpallet_jack",
                "ISO 3691-5 Walk-Behind Pallet Jack",
                "Pedestrian low-lift pallet jack. Grab tiller with [B] to move ISO 6780 pallets.");

        public void SyncFromLocation()
        {
            if (Location == null) return;
            _headingRad = VehicleManager.HeadingOf(Location.Rotation);
            _hasPose = true;
            YawRad = (float)_headingRad;
        }

        public void SetWorldPose(double gx, double gy, double gz, double heading)
        {
            var wrappedH = GroundModel.WrapHeading(heading);
            _headingRad = wrappedH;
            _hasPose = true;
            YawRad = (float)wrappedH;
            PitchRad = 0f;
            RollRad = 0f;
            _customGlobalPos = null;
            if (Location != null && !PendingRelocateFromLandblock.HasValue)
                PendingRelocateFromLandblock = Location.LandblockId;
            Location = Vehicle.ToPosition(gx, gy, gz, Vehicle.YawOnly(wrappedH));
        }

        public VehiclePalletJackStateMsg CreatePalletJackStateMsg()
        {
            byte flags = 0;
            if (CarriedWcid != 0) flags |= PalletJackFlags.Carrying;
            if (OnContainerRampOrFloor) flags |= PalletJackFlags.OnContainerRampOrFloor;
            if (StowedOnTrailerGuid != 0) flags |= PalletJackFlags.Stowed;

            return new VehiclePalletJackStateMsg
            {
                PalletJackGuid = Guid.Full,
                OperatorGuid = OperatorPlayerGuid,
                StowedOnTrailerGuid = StowedOnTrailerGuid,
                Cell = Location?.Cell ?? 0,
                Position = Location != null ? Location.Pos : Vector3.Zero, // wire contract: landblock-local
                Heading = HeadingRad,
                TillerAngle = TillerAngle,
                ForkHeightM = ForkHeightM,
                ForkState = ForkState,
                CarriedPalletSize = (byte)CarriedPalletSize,
                Flags = flags,
                Reserved = 0,
                CarriedWcid = CarriedWcid,
                OwnerGuid = DeployerPlayerGuid,
            };
        }

        public override void BroadcastState(float range = 600.0f)
        {
            if (Location == null) return;
            var actor = OperatorPlayerGuid != 0
                ? PlayerManager.GetOnlinePlayer(OperatorPlayerGuid)
                : (DeployerPlayerGuid != 0 ? PlayerManager.GetOnlinePlayer(DeployerPlayerGuid) : null);
            VehicleManager.BroadcastNear(Location, range, actor, () => CreatePalletJackStateMsg());
        }

        public bool TryGrab(Player player, out string error)
        {
            error = null;
            if (IsDestroyed || IsPacked)
            {
                error = "Pallet jack is unavailable.";
                return false;
            }
            if (StowedOnTrailerGuid != 0 || !IsActive)
            {
                error = "Unstow pallet jack from trailer rack before grabbing tiller.";
                return false;
            }
            if (player == null || player.Location == null)
            {
                error = "Player unavailable.";
                return false;
            }
            if (VehicleManager.IsSeated(player))
            {
                error = "Exit vehicle before operating pallet jack.";
                return false;
            }
            if (OperatorPlayerGuid != 0 && OperatorPlayerGuid != player.Guid.Full)
            {
                error = "Pallet jack is operated by another player.";
                return false;
            }
            foreach (var other in DeployableManager.GetAll())
            {
                if (other is PalletJackDeployable pj && pj != this && !pj.IsDestroyed && pj.OperatorPlayerGuid == player.Guid.Full)
                {
                    error = "Already operating another pallet jack.";
                    return false;
                }
            }

            var (px, py, pz) = Vehicle.ToGlobal(player.Location);
            var pGlobal = new Vector3((float)px, (float)py, (float)pz);
            if (Vector3.Distance(pGlobal, GlobalPosition) > MaxGrabDistanceM)
            {
                error = "Too far from pallet jack (must be <= 3.5 m).";
                return false;
            }

            var now = DateTime.UtcNow;
            if (LastPoseUtc == default)
            {
                _poseBudgetM = MaxPoseBudgetM;
                LastPoseUtc = now;
            }
            else if (now > LastPoseUtc)
            {
                _poseBudgetM = Math.Min(MaxPoseBudgetM, _poseBudgetM + AntiTeleportSpeedMps * (now - LastPoseUtc).TotalSeconds);
                LastPoseUtc = now;
            }
            OperatorPlayerGuid = player.Guid.Full;
            BroadcastState();
            return true;
        }

        public bool Release(Player player, out string error)
        {
            error = null;
            if (OperatorPlayerGuid == 0)
                return true;
            if (player != null && OperatorPlayerGuid != player.Guid.Full)
            {
                error = "You are not operating this pallet jack.";
                return false;
            }
            ForceRelease();
            return true;
        }

        public void ForceRelease()
        {
            if (OperatorPlayerGuid == 0 && TillerAngle == 0f)
                return;
            var prevOp = OperatorPlayerGuid != 0 ? PlayerManager.GetOnlinePlayer(OperatorPlayerGuid) : null;
            OperatorPlayerGuid = 0;
            TillerAngle = 0f;
            if (Location != null)
            {
                var actor = prevOp ?? (DeployerPlayerGuid != 0 ? PlayerManager.GetOnlinePlayer(DeployerPlayerGuid) : null);
                VehicleManager.BroadcastNear(Location, 600.0f, actor, () => CreatePalletJackStateMsg());
            }
        }

        public bool ApplyPoseUpdate(Player player, uint cell, Vector3 localPos, float heading, float tillerAngle, out string error, DateTime? nowUtcOverride = null)
        {
            error = null;
            if (IsDestroyed || IsPacked || StowedOnTrailerGuid != 0 || !IsActive)
            {
                error = "Pallet jack is stowed or unavailable.";
                return false;
            }
            if (player == null || OperatorPlayerGuid != player.Guid.Full)
            {
                error = "You are not operating this pallet jack.";
                return false;
            }
            if (!float.IsFinite(localPos.X) || !float.IsFinite(localPos.Y) || !float.IsFinite(localPos.Z) ||
                !float.IsFinite(heading) || !float.IsFinite(tillerAngle))
            {
                error = "Invalid pallet jack pose.";
                return false;
            }

            var candidatePos = new Position(cell, localPos.X, localPos.Y, localPos.Z, 0f, 0f, 0f, 1f);
            var (gx, gy, gz) = Vehicle.ToGlobal(candidatePos);
            bool isDericost = VehicleManager.IsDericostCell(cell) || gy >= Vehicle.DericostYOffset;
            gx = VehicleManager.ClampBodyX(gx);
            gy = VehicleManager.ClampBodyY(gy, isDericost);

            var now = nowUtcOverride ?? DateTime.UtcNow;
            var cur = GlobalPosition;
            double horizDist = Math.Sqrt((gx - cur.X) * (gx - cur.X) + (gy - cur.Y) * (gy - cur.Y));
            double nextBudget = _poseBudgetM;
            if (LastPoseUtc != default)
            {
                double dt = Math.Max(0.0, (now - LastPoseUtc).TotalSeconds);
                nextBudget = Math.Min(MaxPoseBudgetM, _poseBudgetM + AntiTeleportSpeedMps * dt);
            }
            if (horizDist > nextBudget + 1e-6)
            {
                error = "Pallet jack movement exceeds 3.2 m/s ISO 3691-5 limit.";
                return false;
            }

            // Probe container walkable floor/ramp vs ground terrain
            bool onContainer = false;
            double clampedZ = gz;

            foreach (var d in DeployableManager.GetAll())
            {
                if (d is not IsoContainerDeployable c || c.IsDestroyed || c.IsPacked || !c.IsActive)
                    continue;
                var sup = c.ProbeWalkableSupport((float)gx, (float)gy, (float)gz);
                if (sup.Found)
                {
                    if (c.MountedOnTrailerGuid != 0 || SemiTrailerDeployable.IsContainerInSideliftTransfer(c.Guid.Full))
                    {
                        error = "ISO 3874: Offload container to ground before operating pallet jack on it.";
                        return false;
                    }
                    onContainer = true;
                    clampedZ = sup.DeckZ;
                    break;
                }
            }

            if (!onContainer)
            {
                var sampled = VehicleManager.SampleTrailerTerrainZ(gx, gy, gz);
                if (double.IsFinite(sampled))
                    clampedZ = sampled;
            }

            OnContainerRampOrFloor = onContainer;
            TillerAngle = Math.Clamp(tillerAngle, -(float)ContainerLogistics.MaxTillerRad, (float)ContainerLogistics.MaxTillerRad);
            _poseBudgetM = Math.Max(0.0, nextBudget - horizDist);
            LastPoseUtc = now;

            SetWorldPose(gx, gy, clampedZ, heading);
            VehicleManager.MoveAuxWorldObject(this, Location, null);
            if (player.PhysicsObj != null && player.Location != null)
            {
                double opX = gx - Math.Sin(heading) * 0.62;
                double opY = gy - Math.Cos(heading) * 0.62;
                var opPos = Vehicle.ToPosition(opX, opY, clampedZ, Vehicle.YawOnly(heading));
                if (opPos != null)
                    VehicleManager.MoveBody(player, opPos);
            }
            BroadcastState();
            return true;
        }

        public bool RaiseForks(Player player, out string error)
        {
            error = null;
            if (IsDestroyed || StowedOnTrailerGuid != 0 || !IsActive)
            {
                error = "Pallet jack is unavailable.";
                return false;
            }
            if (player == null || OperatorPlayerGuid != player.Guid.Full)
            {
                error = "You are not operating this pallet jack.";
                return false;
            }
            ForkHeightM = RaisedForkHeightM;
            ForkState = 2; // Raised
            BroadcastState();
            return true;
        }

        public bool LowerForks(Player player, out string error)
        {
            error = null;
            if (IsDestroyed || StowedOnTrailerGuid != 0 || !IsActive)
            {
                error = "Pallet jack is unavailable.";
                return false;
            }
            if (player == null || OperatorPlayerGuid != player.Guid.Full)
            {
                error = "You are not operating this pallet jack.";
                return false;
            }
            ForkHeightM = LoweredForkHeightM;
            ForkState = 0; // Lowered
            BroadcastState();
            return true;
        }

        public bool TryPickGroundDeployable(Player player, uint deployableGuid, out string error)
        {
            error = null;
            if (IsDestroyed || StowedOnTrailerGuid != 0 || !IsActive)
            {
                error = "Pallet jack is unavailable.";
                return false;
            }
            if (player == null || OperatorPlayerGuid != player.Guid.Full)
            {
                error = "Grab pallet jack before picking cargo.";
                return false;
            }
            if (CarriedWcid != 0)
            {
                error = "Pallet jack is already carrying a pallet.";
                return false;
            }
            if (ForkHeightM > 0.10f)
            {
                error = "ISO 3691-5: Lower forks completely before engaging a pallet.";
                return false;
            }

            var jackPos = GlobalPosition;
            DeployableBase target = null;
            if (deployableGuid != 0)
            {
                target = DeployableManager.GetDeployable(deployableGuid);
            }
            else
            {
                target = DeployableManager.FindNearbyGlobal<DeployableBase>(jackPos, (float)MaxPickDistanceM, includeInactive: true);
                if (target != null && target.Pallet == PalletSize.None)
                {
                    target = DeployableManager.GetAll()
                        .Where(d => !d.IsDestroyed && !d.IsPacked && d.Pallet != PalletSize.None && d.Location != null)
                        .Select(d =>
                        {
                            var (dx, dy, dz) = Vehicle.ToGlobal(d.Location);
                            return (d, dist: Vector3.Distance(jackPos, new Vector3((float)dx, (float)dy, (float)dz)));
                        })
                        .Where(x => x.dist <= MaxPickDistanceM)
                        .OrderBy(x => x.dist)
                        .FirstOrDefault().d;
                }
            }

            if (target == null)
            {
                AirDefense.RadarStation radar = null;
                if (deployableGuid != 0)
                {
                    radar = AirDefense.AirDefenseManager.Stations.FirstOrDefault(s => s.Guid.Full == deployableGuid);
                }
                else
                {
                    radar = AirDefense.AirDefenseManager.Stations
                        .Where(s => !s.IsDestroyed && s.Location != null)
                        .Select(s =>
                        {
                            var (rx, ry, rz) = Vehicle.ToGlobal(s.Location);
                            return (s, dist: Vector3.Distance(jackPos, new Vector3((float)rx, (float)ry, (float)rz)));
                        })
                        .Where(x => x.dist <= MaxPickDistanceM)
                        .OrderBy(x => x.dist)
                        .FirstOrDefault().s;
                }

                if (radar != null && !radar.IsDestroyed)
                {
                    if (radar.Location == null)
                    {
                        error = "Radar station location unavailable.";
                        return false;
                    }
                    var (rx, ry, rz) = Vehicle.ToGlobal(radar.Location);
                    if (Vector3.Distance(jackPos, new Vector3((float)rx, (float)ry, (float)rz)) > MaxPickDistanceM)
                    {
                        error = "Too far from radar station (must be <= 1.6 m).";
                        return false;
                    }
                    if (radar.IsActive)
                    {
                        error = "ISO 3691-5: Stow/power-down radar station [R] before pallet pickup.";
                        return false;
                    }
                    var radarOrigin = radar.OriginLandblockId != 0
                        ? radar.OriginLandblockId
                        : (radar.Location != null ? Economy.SiegeManager.PackOriginLandblockId(radar.Location.LandblockId) : 0u);
                    CarriedCargoState = new PalletCargoState
                    {
                        HasState = radarOrigin != 0,
                        OriginLandblockId = radarOrigin,
                    };
                    CarriedWcid = AirDefense.RadarStation.RadarWeenieClassId;
                    CarriedPalletSize = PalletSize.Full;
                    AirDefense.AirDefenseManager.UnregisterStation(radar.Guid.Full);
                    radar.Destroy();
                    ForkHeightM = RaisedForkHeightM;
                    ForkState = 2;
                    BroadcastState();
                    return true;
                }
            }

            if (target == null || target.IsDestroyed || target.IsPacked || target.Pallet == PalletSize.None)
            {
                error = "No palletized deployable within 1.6 m pickup range.";
                return false;
            }
            if (!target.IsStowed)
            {
                error = "ISO 3691-5: Stow/power-down deployable [R] before pallet pickup.";
                return false;
            }
            if (target.ElevationM > 0.02f)
            {
                error = "ISO 3691-5: Wait for deployable mast/turret to finish lowering.";
                return false;
            }

            var tGlobal = target.Location != null
                ? Vehicle.ToGlobal(target.Location)
                : (0.0, 0.0, 0.0);
            var tVec = new Vector3((float)tGlobal.Item1, (float)tGlobal.Item2, (float)tGlobal.Item3);
            if (Vector3.Distance(jackPos, tVec) > MaxPickDistanceM)
            {
                error = "Too far from deployable (must be <= 1.6 m).";
                return false;
            }

            CarriedCargoState = target.CaptureCargoState();
            CarriedWcid = target.Wcid;
            CarriedPalletSize = target.Pallet == PalletSize.Half ? PalletSize.Full : target.Pallet;

            target.Destroy();

            ForkHeightM = RaisedForkHeightM;
            ForkState = 2; // Raised
            BroadcastState();
            return true;
        }

        public bool TryDropToGround(Player player, out WorldObject spawned, out string error, bool activateOnDrop = false)
        {
            spawned = null;
            error = null;
            if (IsDestroyed || StowedOnTrailerGuid != 0 || !IsActive)
            {
                error = "Pallet jack is unavailable.";
                return false;
            }
            if (player == null || OperatorPlayerGuid != player.Guid.Full)
            {
                error = "Grab pallet jack before dropping cargo.";
                return false;
            }
            if (CarriedWcid == 0)
            {
                error = "Pallet jack is not carrying a pallet.";
                return false;
            }
            if (OnContainerRampOrFloor)
            {
                error = "Roll out of the container onto ground before placing deployable.";
                return false;
            }

            var jPos = GlobalPosition;
            double dropX = jPos.X + Math.Sin(HeadingRad) * 0.65;
            double dropY = jPos.Y + Math.Cos(HeadingRad) * 0.65;
            double gz = VehicleManager.SampleTrailerTerrainZ(dropX, dropY, jPos.Z);
            if (!double.IsFinite(gz) || gz < 0.0)
            {
                error = "Invalid or underwater ground drop location.";
                return false;
            }

            foreach (var d in DeployableManager.GetAll())
            {
                if (d is not IsoContainerDeployable c || c.IsDestroyed || c.IsPacked || !c.IsActive)
                    continue;
                if (c.ProbeWalkableSupport((float)dropX, (float)dropY, (float)gz).Found ||
                    c.ProbeWalkableSupport((float)dropX, (float)dropY, jPos.Z).Found)
                {
                    error = "Roll out of the container onto clear ground before placing deployable.";
                    return false;
                }
                if (Math.Abs(c.Position.Z - gz) <= 1.5)
                {
                    float dxC = (float)dropX - c.Position.X;
                    float dyC = (float)dropY - c.Position.Y;
                    float cosH = (float)Math.Cos(c.HeadingRad);
                    float sinH = (float)Math.Sin(c.HeadingRad);
                    float lx = dxC * cosH - dyC * sinH;
                    float ly = dxC * sinH + dyC * cosH;
                    if (Math.Abs(lx) <= c.ExternalDimensions.X * 0.5f && Math.Abs(ly) <= c.ExternalDimensions.Y * 0.5f)
                    {
                        error = "Cannot place deployable inside a container footprint.";
                        return false;
                    }
                }
            }

            var bridgeDrop = VehicleColliderCache.GetBridgeSupport((float)dropX, (float)dropY, jPos.Z);
            if (bridgeDrop.Found)
            {
                if (bridgeDrop.Nz < Physics.PhysicsGlobals.FloorZ)
                {
                    error = "Terrain is too steep to place deployable.";
                    return false;
                }
            }
            else
            {
                var tCenter = VehicleTerrain.HeightAt((float)dropX, (float)dropY);
                var gzX = VehicleTerrain.HeightAt((float)dropX + 0.5f, (float)dropY);
                var gzY = VehicleTerrain.HeightAt((float)dropX, (float)dropY + 0.5f);
                if (!float.IsNaN(tCenter) && !float.IsNaN(gzX) && !float.IsNaN(gzY))
                {
                    var normal = Vector3.Normalize(new Vector3(-(gzX - tCenter) / 0.5f, -(gzY - tCenter) / 0.5f, 1.0f));
                    if (normal.Z < Physics.PhysicsGlobals.FloorZ)
                    {
                        error = "Terrain is too steep to place deployable.";
                        return false;
                    }
                }
            }

            var dropPos = Vehicle.ToPosition(dropX, dropY, gz, Vehicle.YawOnly(HeadingRad));
            if (dropPos == null || dropPos.LandblockId.LandblockX > 254 || dropPos.LandblockId.LandblockY > 254)
            {
                error = "Drop location is outside valid world bounds.";
                return false;
            }

            if (CarriedWcid == 4000002)
            {
                var weenie = AirDefense.RadarStation.BuildWeenie(null, player);
                ObjectGuid guid;
                try { guid = GuidManager.NewDynamicGuid(); }
                catch (NullReferenceException) { guid = new ObjectGuid(0x75000000u | ((uint)new Random().Next(0x00010000, 0x000FFFFF))); }

                var station = new AirDefense.RadarStation(weenie, guid, null, player)
                {
                    Location = dropPos,
                    IsActive = activateOnDrop,
                    OriginLandblockId = CarriedCargoState.OriginLandblockId != 0
                        ? CarriedCargoState.OriginLandblockId
                        : Economy.SiegeManager.PackOriginLandblockId(dropPos.LandblockId),
                };
                if (!DeployableManager.TryEnterWorld(station))
                {
                    try { GuidManager.RecycleDynamicGuid(guid); } catch (NullReferenceException) { }
                    error = "Failed to place radar station in world.";
                    return false;
                }
                AirDefense.AirDefenseManager.RegisterStation(station);
                station.BroadcastState();
                spawned = station;
            }
            else
            {
                var dep = DeployableManager.SpawnDeployable(CarriedWcid, dropPos, player);
                if (dep == null)
                {
                    error = "Failed to place deployable in world.";
                    return false;
                }
                if (CarriedCargoState.HasState || CarriedCargoState.OriginLandblockId != 0)
                    dep.RestoreCargoState(CarriedCargoState);
                dep.SetStowed(!activateOnDrop, player);
                spawned = dep;
            }

            CarriedWcid = 0;
            CarriedPalletSize = PalletSize.None;
            CarriedCargoState = default;
            ForkHeightM = LoweredForkHeightM;
            ForkState = 0;
            BroadcastState();
            return true;
        }

        private IsoContainerDeployable ResolveContainerTarget(uint containerGuid)
        {
            if (containerGuid != 0)
                return DeployableManager.GetDeployable(containerGuid) as IsoContainerDeployable;
            return DeployableManager.FindNearbyGlobal<IsoContainerDeployable>(GlobalPosition, 12.0f, includeInactive: false);
        }

        private bool IsNearContainerSlot(IsoContainerDeployable container, int slotIndex, int subSlot, PalletSize palletSize, out string error)
        {
            error = null;
            if (!ContainerLogistics.ResolveSpec(container.Kind, out var interior, out var slotDefs))
            {
                error = "Invalid container type.";
                return false;
            }
            if (slotIndex < 0 || slotIndex >= slotDefs.Length)
            {
                error = $"Invalid container bay slot {slotIndex}.";
                return false;
            }

            var jPos = GlobalPosition;
            var cPos = container.Position;
            double dx = jPos.X - cPos.X;
            double dy = jPos.Y - cPos.Y;
            double cosH = Math.Cos(container.HeadingRad);
            double sinH = Math.Sin(container.HeadingRad);
            double localX = dx * cosH - dy * sinH;
            double localY = dx * sinH + dy * cosH;

            if (Math.Abs(localX) > 1.5 || localY < -(interior.HalfL + 1.8) || localY > interior.HalfL + 0.5)
            {
                error = "Position pallet jack inside container before engaging bay slots.";
                return false;
            }

            var box = ContainerLogistics.GetSlotSubBox(in slotDefs[slotIndex], PalletSize.Full, 0);
            double distToSlot = Math.Sqrt((localX - box.X) * (localX - box.X) + (localY - box.Y) * (localY - box.Y));
            if (distToSlot > MaxSlotEngageDistanceM)
            {
                error = $"Move pallet jack closer to bay {slotIndex} ({distToSlot:0.00} m > {MaxSlotEngageDistanceM:0.0} m).";
                return false;
            }

            return true;
        }

        public bool TryPickContainerSlot(Player player, uint containerGuid, byte slotIndex, byte subSlot, out string error)
        {
            error = null;
            if (IsDestroyed || StowedOnTrailerGuid != 0 || !IsActive)
            {
                error = "Pallet jack is unavailable.";
                return false;
            }
            if (player == null || OperatorPlayerGuid != player.Guid.Full)
            {
                error = "Grab pallet jack before unloading container.";
                return false;
            }
            if (CarriedWcid != 0)
            {
                error = "Pallet jack is already carrying a pallet.";
                return false;
            }
            if (ForkHeightM > 0.10f)
            {
                error = "ISO 3691-5: Lower forks completely before engaging a pallet.";
                return false;
            }

            var container = ResolveContainerTarget(containerGuid);
            if (container == null || container.IsDestroyed || container.IsPacked || !container.IsActive)
            {
                error = "Target container not found.";
                return false;
            }
            if (container.MountedOnTrailerGuid != 0 || SemiTrailerDeployable.IsContainerInSideliftTransfer(container.Guid.Full))
            {
                error = "ISO 3874: Offload container to ground before pallet jack unloading.";
                return false;
            }
            if (container.DoorProgress < 0.95f)
            {
                error = "Open container doors completely before unloading.";
                return false;
            }
            if (slotIndex >= container.Slots.Count)
            {
                error = $"Invalid container bay slot {slotIndex}.";
                return false;
            }
            if (subSlot != 0)
            {
                error = $"Invalid sub-slot {subSlot}.";
                return false;
            }

            if (!IsNearContainerSlot(container, slotIndex, 0, PalletSize.Full, out error))
                return false;

            var lifo = ContainerLogistics.IsSlotReachableForUnload(container, slotIndex, 0);
            if (!lifo.Reachable)
            {
                error = lifo.BlockedBySlotIndex.HasValue
                    ? $"ISO LIFO: Blocked by Bay {lifo.BlockedBySlotIndex.Value} — clear front pallet first."
                    : $"Slot {slotIndex} cannot be unloaded ({lifo.Reason}).";
                return false;
            }

            if (!container.TryUnpackSlot(slotIndex, out uint wcid, out PalletCargoState cargoState, 0))
            {
                error = $"Slot {slotIndex} is empty or unavailable.";
                return false;
            }

            CarriedWcid = wcid;
            CarriedPalletSize = IsoContainerDeployable.DeterminePalletSize(wcid);
            CarriedCargoState = cargoState;
            ForkHeightM = RaisedForkHeightM;
            ForkState = 2; // Raised

            container.BroadcastState();
            BroadcastState();
            return true;
        }

        public bool TryLoadContainerSlot(Player player, uint containerGuid, byte slotIndex, byte subSlot, out string error)
        {
            error = null;
            if (IsDestroyed || StowedOnTrailerGuid != 0 || !IsActive)
            {
                error = "Pallet jack is unavailable.";
                return false;
            }
            if (player == null || OperatorPlayerGuid != player.Guid.Full)
            {
                error = "Grab pallet jack before loading container.";
                return false;
            }
            if (CarriedWcid == 0)
            {
                error = "Pallet jack is not carrying a pallet.";
                return false;
            }

            var container = ResolveContainerTarget(containerGuid);
            if (container == null || container.IsDestroyed || container.IsPacked || !container.IsActive)
            {
                error = "Target container not found.";
                return false;
            }
            if (container.MountedOnTrailerGuid != 0 || SemiTrailerDeployable.IsContainerInSideliftTransfer(container.Guid.Full))
            {
                error = "ISO 3874: Offload container to ground before pallet jack loading.";
                return false;
            }
            if (container.DoorProgress < 0.95f)
            {
                error = "Open container doors completely before loading.";
                return false;
            }

            var palletSize = CarriedPalletSize != PalletSize.None
                ? (CarriedPalletSize == PalletSize.Half ? PalletSize.Full : CarriedPalletSize)
                : IsoContainerDeployable.DeterminePalletSize(CarriedWcid);
            if (palletSize == PalletSize.None)
            {
                error = "Carried cargo has no valid ISO 6780 pallet size.";
                return false;
            }
            if (subSlot != 0)
            {
                error = $"Invalid sub-slot {subSlot} for {palletSize} pallet.";
                return false;
            }

            if (!IsNearContainerSlot(container, slotIndex, 0, palletSize, out error))
                return false;

            var lifo = ContainerLogistics.IsSlotReachableForLoad(container, slotIndex, 0, palletSize);
            if (!lifo.Reachable)
            {
                if (lifo.Reason == "slot_occupied")
                    error = $"Bay {slotIndex} is already occupied.";
                else if (lifo.BlockedBySlotIndex.HasValue)
                    error = $"ISO LIFO: Bay {slotIndex} path blocked by Bay {lifo.BlockedBySlotIndex.Value}.";
                else
                    error = $"Bay {slotIndex} cannot be loaded ({lifo.Reason}).";
                return false;
            }

            if (!container.TryLoadWcid(slotIndex, CarriedWcid, palletSize, 0, ignoreDoorState: false, cargoState: CarriedCargoState))
            {
                error = $"Failed to load pallet into bay {slotIndex}.";
                return false;
            }

            CarriedWcid = 0;
            CarriedPalletSize = PalletSize.None;
            CarriedCargoState = default;
            ForkHeightM = LoweredForkHeightM;
            ForkState = 0;

            container.BroadcastState();
            BroadcastState();
            return true;
        }

        protected override bool BroadcastDespawnOnDestroy => false;

        public override void Destroy(bool raiseNotifyOfDestructionEvent = true, bool fromLandblockUnload = false)
        {
            if (IsDestroyed) return;

            var opPlayer = OperatorPlayerGuid != 0 ? PlayerManager.GetOnlinePlayer(OperatorPlayerGuid) : null;
            if (!fromLandblockUnload && OperatorPlayerGuid != 0)
                ForceRelease();
            else
            {
                OperatorPlayerGuid = 0;
                TillerAngle = 0f;
                LastPoseUtc = default;
                _poseBudgetM = MaxPoseBudgetM;
            }

            if (StowedOnTrailerGuid != 0)
            {
                var trailer = DeployableManager.GetDeployable(StowedOnTrailerGuid) as SemiTrailerDeployable;
                if (trailer != null && trailer.StowedPalletJackGuid == Guid.Full)
                {
                    trailer.StowedPalletJackGuid = 0;
                    if (!fromLandblockUnload && !trailer.IsDestroyed)
                        trailer.BroadcastState();
                }
                StowedOnTrailerGuid = 0;
            }

            if (!fromLandblockUnload && Location != null && PhysicsObj != null)
            {
                var actor = opPlayer ?? (DeployerPlayerGuid != 0 ? PlayerManager.GetOnlinePlayer(DeployerPlayerGuid) : null);
                var at = new Position(Location);
                var guid = Guid.Full;
                VehicleManager.BroadcastNear(at, 600.0f, actor, () => new VehicleEventMsg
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
