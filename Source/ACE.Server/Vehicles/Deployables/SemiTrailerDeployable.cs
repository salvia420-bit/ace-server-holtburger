using System;
using System.Numerics;
using ACE.Entity;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Vehicles.Deployables
{
    /// <summary>
    /// Semi-trailer chassis deployable (20-ft skeletal WCID 4000030, 40-ft gooseneck WCID 4000031,
    /// 40-ft ISO 3874 self-loading Sidelifter WCID 4000032).
    /// Subclasses DeployableBase; excluded from shard DB persistence.
    /// Uses stand-in Setup 0x0200026B; capable clients render the procedural chassis and mounted container.
    /// </summary>
    public class SemiTrailerDeployable : DeployableBase
    {
        public const uint WcidChassis20 = TrailerKinematics.WcidChassis20;
        public const uint WcidChassis40 = TrailerKinematics.WcidChassis40;
        public const uint WcidSidelifter40 = TrailerKinematics.WcidSidelifter40;
        public const uint StandInSetup = 0x0200026B;

        public TrailerSpec Spec { get; private set; }
        public bool IsSidelifter => Wcid == WcidSidelifter40;

        public uint CoupledTractorGuid { get; set; }
        public uint MountedContainerGuid { get; set; }
        public byte ContainerSlot { get; set; }
        public bool ContainerExplicitCenter { get; set; }
        public bool TwistlockLocked { get; set; }
        public bool LandingGearRetracted { get; set; }
        public bool BrakeLights { get; set; }

        // v7: Sidelifter state machine & under-frame pallet jack rack
        public SideliftPhase SideliftPhase { get; private set; } = SideliftPhase.Idle;
        public sbyte SideliftSide { get; private set; } = 1;
        public float SideliftProgress { get; private set; }
        public float OutriggerProgress { get; private set; }
        public float CraneSpanY { get; private set; } = (float)SidelifterKinematics.CraneSpanY40ft;
        public bool SideliftIsLoad { get; private set; }
        public bool AutoCycleActive { get; private set; }
        public uint TransferContainerGuid { get; private set; }
        public uint StowedPalletJackGuid { get; set; }
        public double TransferGroundLocalZ { get; private set; }
        public byte TransferSlot { get; private set; }
        public bool TransferExplicitCenter { get; private set; }
        internal DateTime LastDriveLockAlertUtc { get; set; }

        private double _phaseBroadcastAcc;

        private double _headingRad;
        private bool _hasPose;

        public double HeadingRad
        {
            get => _hasPose || Location == null ? _headingRad : VehicleManager.HeadingOf(Location.Rotation);
            private set { _headingRad = value; _hasPose = true; }
        }
        public double PitchRadD { get; private set; }
        public double BankRad { get; private set; }

        private Vector3? _customGlobalPos;

        public override string Name => Wcid switch
        {
            WcidSidelifter40 => "40-ft ISO 3874 Sidelifter Semi-Trailer",
            WcidChassis40 => "40-ft Gooseneck Container Chassis",
            _ => "20-ft Skeletal Container Chassis"
        };

        public SemiTrailerDeployable(Weenie weenie, ObjectGuid guid, Vehicle parentVehicle = null, Player deployer = null)
            : base(weenie, guid, parentVehicle, deployer)
        {
            Pallet = PalletSize.None;
            InitializeTrailer(weenie.WeenieClassId);
        }

        public SemiTrailerDeployable(uint wcid, Vector3? globalPos = null, float heading = 0f)
            : base(BuildWeenie(wcid), new ObjectGuid(0x75000000u | ((uint)new Random().Next(0x00010000, 0x000FFFFF))), null, null)
        {
            Pallet = PalletSize.None;
            InitializeTrailer(wcid);
            if (globalPos.HasValue)
                SetWorldPose(globalPos.Value.X, globalPos.Value.Y, globalPos.Value.Z, heading, 0.0, 0.0);
            else
                HeadingRad = GroundModel.WrapHeading(heading);
        }

        public void SyncFromLocation()
        {
            if (Location == null) return;
            _headingRad = VehicleManager.HeadingOf(Location.Rotation);
            _hasPose = true;
            YawRad = (float)_headingRad;
        }

        private void InitializeTrailer(uint wcid)
        {
            if (wcid == WcidSidelifter40)
            {
                Kind = DeployableKind.TrailerSidelifter40;
                Spec = TrailerKinematics.Chassis40;
            }
            else if (wcid == WcidChassis40)
            {
                Kind = DeployableKind.TrailerChassis40;
                Spec = TrailerKinematics.Chassis40;
            }
            else
            {
                Kind = DeployableKind.TrailerChassis20;
                Spec = TrailerKinematics.Chassis20;
            }
        }

        public static Weenie BuildWeenie(uint wcid, Vehicle parentVehicle = null, Player deployer = null)
        {
            if (wcid == WcidSidelifter40)
            {
                return BuildDeployableWeenie(
                    WcidSidelifter40,
                    "hbtrailer_sidelifter40",
                    "40-ft ISO 3874 Sidelifter Semi-Trailer",
                    "Self-loading ISO 3874 sidelifter semi-trailer with dual sliding cranes and pallet jack rack.");
            }
            if (wcid == WcidChassis40)
            {
                return BuildDeployableWeenie(
                    WcidChassis40,
                    "hbtrailer_40ft",
                    "40-ft Gooseneck Container Chassis",
                    "40-ft gooseneck intermodal container chassis. Hitch to a semi-tractor with G or @trailer hitch.");
            }
            return BuildDeployableWeenie(
                WcidChassis20,
                "hbtrailer_20ft",
                "20-ft Skeletal Container Chassis",
                "20-ft skeletal intermodal container chassis. Hitch to a semi-tractor with G or @trailer hitch.");
        }

        public (double x, double y, double z) GetGlobalPose()
        {
            if (Location != null)
                return Vehicle.ToGlobal(Location);
            if (_customGlobalPos.HasValue)
                return (_customGlobalPos.Value.X, _customGlobalPos.Value.Y, _customGlobalPos.Value.Z);
            return (0.0, 0.0, 0.0);
        }

        public (double x, double y, double z) GetKingpinGlobalPose()
        {
            var (tx, ty, tz) = GetGlobalPose();
            var (kx, ky, kz) = TrailerKinematics.RotateByOrientation(HeadingRad, PitchRadD, BankRad, 0.0, Spec.KpY, Spec.KingpinZ);
            return (tx + kx, ty + ky, tz + kz);
        }

        public void SetWorldPose(double gx, double gy, double gz, double heading, double pitch = 0.0, double bank = 0.0)
        {
            var wrappedH = GroundModel.WrapHeading(heading);
            HeadingRad = wrappedH;
            PitchRadD = pitch;
            BankRad = bank;
            YawRad = (float)wrappedH;
            PitchRad = (float)pitch;
            RollRad = (float)bank;
            _customGlobalPos = null;
            if (Location != null && !PendingRelocateFromLandblock.HasValue)
                PendingRelocateFromLandblock = Location.LandblockId;
            Location = Vehicle.ToPosition(gx, gy, gz, Vehicle.Orientation(wrappedH, pitch, bank));
        }

        public void SetCustomGlobalPoseForTest(double gx, double gy, double gz, double heading, double pitch = 0.0, double bank = 0.0)
        {
            var wrappedH = GroundModel.WrapHeading(heading);
            HeadingRad = wrappedH;
            PitchRadD = pitch;
            BankRad = bank;
            YawRad = (float)wrappedH;
            PitchRad = (float)pitch;
            RollRad = (float)bank;
            _customGlobalPos = new Vector3((float)gx, (float)gy, (float)gz);
        }

        public byte ComputeTrailerFlags()
        {
            byte flags = 0;
            if (CoupledTractorGuid != 0) flags |= TrailerFlags.Coupled;
            if (TwistlockLocked) flags |= TrailerFlags.TwistlocksLocked;
            if (LandingGearRetracted) flags |= TrailerFlags.GearRetracted;
            if (BrakeLights) flags |= TrailerFlags.BrakeLights;
            return flags;
        }

        public bool CanFitContainer(IsoContainerDeployable container)
        {
            if (container == null) return false;
            if (Wcid == WcidChassis20)
                return container.Wcid == IsoContainerDeployable.Wcid20ft;
            if (Wcid == WcidChassis40 || Wcid == WcidSidelifter40)
            {
                return container.Wcid == IsoContainerDeployable.Wcid20ft
                    || container.Wcid == IsoContainerDeployable.Wcid40ft
                    || container.Wcid == IsoContainerDeployable.Wcid40ftHC;
            }
            return false;
        }

        public static bool IsContainerInSideliftTransfer(uint containerGuid, uint exceptTrailerGuid = 0)
        {
            if (containerGuid == 0) return false;
            foreach (var d in DeployableManager.GetAll())
            {
                if (d is SemiTrailerDeployable tr && !tr.IsDestroyed && tr.Guid.Full != exceptTrailerGuid &&
                    tr.IsSidelifter && tr.SideliftPhase != SideliftPhase.Idle && tr.TransferContainerGuid == containerGuid)
                {
                    return true;
                }
            }
            return false;
        }

        public bool TryMountContainer(IsoContainerDeployable container, byte slot, out string error, bool explicitCenter = false)
        {
            if (container == null || container.IsDestroyed || !container.IsActive || container.IsPacked)
            {
                error = "Target container is unavailable.";
                return false;
            }
            if (MountedContainerGuid != 0)
            {
                error = "Trailer already carries a mounted container.";
                return false;
            }
            if (SideliftPhase != SideliftPhase.Idle || TransferContainerGuid != 0)
            {
                error = "Cannot mount container while sidelifter is active.";
                return false;
            }
            if (container.MountedOnTrailerGuid != 0 && container.MountedOnTrailerGuid != Guid.Full)
            {
                error = "Container is already mounted on another trailer.";
                return false;
            }
            if (IsContainerInSideliftTransfer(container.Guid.Full, Guid.Full))
            {
                error = "Container is currently claimed by an active sidelifter transfer.";
                return false;
            }
            if (!CanFitContainer(container))
            {
                error = Wcid == WcidChassis20
                    ? "20-ft skeletal chassis can only mount a 20-ft ISO container."
                    : "Incompatible container for this trailer chassis.";
                return false;
            }

            MountedContainerGuid = container.Guid.Full;
            ContainerSlot = slot;
            ContainerExplicitCenter = explicitCenter;
            TwistlockLocked = true;
            if (IsSidelifter)
                CraneSpanY = (float)SidelifterKinematics.ComputeCraneSpanY(container.Kind);
            container.MountedOnTrailerGuid = Guid.Full;

            SyncMountedContainerPose(container);
            BroadcastState();
            container.BroadcastState();

            error = null;
            return true;
        }

        public void SyncMountedContainerPose(IsoContainerDeployable container)
        {
            if (container == null) return;
            if (IsSidelifter &&
                TransferContainerGuid == container.Guid.Full &&
                SideliftPhase >= SideliftPhase.Hoisting &&
                SideliftPhase <= SideliftPhase.Releasing)
            {
                return;
            }
            var (tx, ty, tz) = GetGlobalPose();
            var spec = Spec;
            var pose = TrailerKinematics.ComputeMountedContainerPose(
                tx, ty, tz,
                HeadingRad, PitchRadD, BankRad,
                in spec,
                container.ExternalDimensions.Y,
                ContainerSlot,
                ContainerExplicitCenter);
            container.SetWorldPose(pose.X, pose.Y, pose.Z, pose.Heading, pose.Pitch, pose.Bank);
        }

        public bool UnmountContainer(out string error, bool snapToGround = true, Func<double, double, double> groundZLookup = null)
        {
            if (SideliftPhase != SideliftPhase.Idle || TransferContainerGuid != 0)
            {
                error = "Cannot unmount container while sidelifter is active.";
                return false;
            }
            if (MountedContainerGuid == 0)
            {
                error = "No container mounted on this trailer.";
                return false;
            }

            var container = DeployableManager.GetDeployable(MountedContainerGuid) as IsoContainerDeployable;
            MountedContainerGuid = 0;
            ContainerSlot = 0;
            ContainerExplicitCenter = false;
            TwistlockLocked = false;

            if (container != null && !container.IsDestroyed)
            {
                container.MountedOnTrailerGuid = 0;
                if (snapToGround)
                {
                    var (cx, cy, cz) = container.Location != null
                        ? Vehicle.ToGlobal(container.Location)
                        : (container.Position.X, container.Position.Y, container.Position.Z);
                    var gz = groundZLookup != null ? groundZLookup(cx, cy) : VehicleManager.SampleTrailerTerrainZ(cx, cy, cz - Spec.DeckZ);
                    var targetZ = double.IsFinite(gz) ? gz : Math.Max(0.0, cz - Spec.DeckZ);
                    container.SetWorldPose(cx, cy, targetZ, container.HeadingRad, 0.0, 0.0);
                }
                container.BroadcastState();
            }

            BroadcastState();
            error = null;
            return true;
        }

        public byte ComputeSideliftFlags()
        {
            byte flags = 0;
            if (IsSidelifter) flags |= VehicleWireSideliftFlags.IsSidelifter;
            if (SideliftPhase >= SideliftPhase.OutriggersPlanted && SideliftPhase <= SideliftPhase.CranesStowing)
                flags |= VehicleWireSideliftFlags.OutriggersPlanted;
            if (SideliftPhase >= SideliftPhase.CranesPositioning && SideliftPhase <= SideliftPhase.CranesStowing)
                flags |= VehicleWireSideliftFlags.CranesActive;
            if (StowedPalletJackGuid != 0) flags |= VehicleWireSideliftFlags.HasStowedPalletJack;
            if (SideliftIsLoad) flags |= VehicleWireSideliftFlags.IsLoadDirection;
            return flags;
        }

        private static class VehicleWireSideliftFlags
        {
            public const byte IsSidelifter = SideliftFlags.IsSidelifter;
            public const byte OutriggersPlanted = SideliftFlags.OutriggersPlanted;
            public const byte CranesActive = SideliftFlags.CranesActive;
            public const byte HasStowedPalletJack = SideliftFlags.HasStowedPalletJack;
            public const byte IsLoadDirection = SideliftFlags.IsLoadDirection;
        }

        private bool CheckTractorParked(out string reason)
        {
            reason = null;
            if (CoupledTractorGuid != 0)
            {
                var tractor = VehicleManager.Get(CoupledTractorGuid);
                if (tractor != null && !tractor.IsDestroyed && (!tractor.IsParked || Math.Abs(tractor.State.Speed) > 0.25))
                {
                    reason = "ISO 3874: Park tractor completely before operating sidelifter.";
                    return false;
                }
            }
            return true;
        }

        private double SampleCornerZ(double localX, double localY, double refZ)
        {
            var (tx, ty, _) = GetGlobalPose();
            var (ox, oy, _) = TrailerKinematics.RotateByOrientation(HeadingRad, 0.0, 0.0, localX, localY, 0.0);
            return VehicleManager.SampleTrailerTerrainZ(tx + ox, ty + oy, refZ);
        }

        public bool CheckOutriggerAndDropTerrain(sbyte side, double spanY, double slotLocalY, out double centerDropZ, out string reason)
        {
            reason = null;
            sbyte effSide = side < 0 ? (sbyte)-1 : (sbyte)1;
            var (tx, ty, tz) = GetGlobalPose();
            var (cxOff, cyOff, _) = TrailerKinematics.RotateByOrientation(HeadingRad, 0.0, 0.0, effSide * SidelifterKinematics.SidelifterOutreachX, slotLocalY, 0.0);
            centerDropZ = VehicleManager.SampleTrailerTerrainZ(tx + cxOff, ty + cyOff, tz);
            if (!double.IsFinite(centerDropZ) || centerDropZ < 0.0)
            {
                reason = "ISO 3874: Invalid or underwater sidelifter transfer zone.";
                return false;
            }

            double yF = slotLocalY + spanY;
            double yR = slotLocalY - spanY;

            // Drop container 4-corner footprint
            double zFL = SampleCornerZ(effSide * SidelifterKinematics.SidelifterOutreachX - 1.22, yF, tz);
            double zFR = SampleCornerZ(effSide * SidelifterKinematics.SidelifterOutreachX + 1.22, yF, tz);
            double zRL = SampleCornerZ(effSide * SidelifterKinematics.SidelifterOutreachX - 1.22, yR, tz);
            double zRR = SampleCornerZ(effSide * SidelifterKinematics.SidelifterOutreachX + 1.22, yR, tz);
            if (!double.IsFinite(zFL) || !double.IsFinite(zFR) || !double.IsFinite(zRL) || !double.IsFinite(zRR) ||
                zFL < 0.0 || zFR < 0.0 || zRL < 0.0 || zRR < 0.0)
            {
                reason = "ISO 3874: Outrigger/drop footprint extends over invalid terrain.";
                return false;
            }
            var dropSlope = SidelifterKinematics.CheckOutriggerSlope(zFL, zFR, zRL, zRR, 2.44, 2.0 * spanY);
            if (!dropSlope.Ok)
            {
                reason = $"ISO 3874: Ground slope ({dropSlope.SlopeDeg:0.0} deg) exceeds 6 deg sidelifter limit.";
                return false;
            }

            // Cross-chassis to outrigger pad slope check
            double cFL = SampleCornerZ(0.0, +spanY, tz);
            double cRL = SampleCornerZ(0.0, -spanY, tz);
            double oFR = SampleCornerZ(effSide * SidelifterKinematics.OutriggerReachX, +spanY, tz);
            double oRR = SampleCornerZ(effSide * SidelifterKinematics.OutriggerReachX, -spanY, tz);
            if (double.IsFinite(cFL) && double.IsFinite(cRL) && double.IsFinite(oFR) && double.IsFinite(oRR))
            {
                var outriggerSlope = effSide > 0
                    ? SidelifterKinematics.CheckOutriggerSlope(cFL, oFR, cRL, oRR, SidelifterKinematics.OutriggerReachX, 2.0 * spanY)
                    : SidelifterKinematics.CheckOutriggerSlope(oFR, cFL, oRR, cRL, SidelifterKinematics.OutriggerReachX, 2.0 * spanY);
                if (!outriggerSlope.Ok)
                {
                    reason = $"ISO 3874: Outrigger terrain slope ({outriggerSlope.SlopeDeg:0.0} deg) exceeds 6 deg limit.";
                    return false;
                }
            }

            return true;
        }

        private void EmitSideliftEvent(VehicleEventKind kind, Player actor, uint subjectGuid, float val = 0f, uint? auxOverride = null)
        {
            var tractor = CoupledTractorGuid != 0 ? VehicleManager.Get(CoupledTractorGuid) : null;
            var at = Location ?? tractor?.Location;
            if (at == null) return;
            var alsoTo = actor ?? (tractor != null ? VehicleManager.PilotOf(tractor) : null);
            var vehicleGuid = tractor != null && !tractor.IsDestroyed ? tractor.Guid.Full : Guid.Full;
            var trailerGuid = Guid.Full;
            VehicleManager.BroadcastNear(at, 600.0f, alsoTo, () => new VehicleEventMsg
            {
                Vehicle = vehicleGuid,
                Kind = (uint)kind,
                Step = tractor?.SimStep ?? 0,
                Subject = subjectGuid,
                Cell = at.Cell,
                Position = at.Pos,
                Value = val,
                Aux = auxOverride ?? trailerGuid,
            });
        }

        public bool TryDeployOutriggers(sbyte side, out string reason, Player actor = null)
        {
            reason = null;
            if (!IsSidelifter) { reason = "Trailer is not a sidelifter."; return false; }
            sbyte effSide = side == 0 ? SideliftSide : (side < 0 ? (sbyte)-1 : (sbyte)1);
            if (SideliftPhase == SideliftPhase.OutriggersPlanted)
            {
                if (effSide == SideliftSide) return true;
                reason = "Retract outriggers before switching side.";
                return false;
            }
            if (SideliftPhase != SideliftPhase.Idle)
            {
                reason = "Sidelifter operation already in progress.";
                return false;
            }
            if (!CheckTractorParked(out reason)) return false;

            double spanY = CraneSpanY > 1.0f ? CraneSpanY : SidelifterKinematics.CraneSpanY40ft;
            if (MountedContainerGuid != 0)
            {
                var mc = DeployableManager.GetDeployable(MountedContainerGuid) as IsoContainerDeployable;
                if (mc != null) spanY = SidelifterKinematics.ComputeCraneSpanY(mc.Kind);
            }
            if (!CheckOutriggerAndDropTerrain(effSide, spanY, 0.0, out _, out reason)) return false;

            SideliftSide = effSide;
            CraneSpanY = (float)spanY;
            AutoCycleActive = false;
            SideliftPhase = SideliftPhase.OutriggersDeploying;
            SideliftProgress = 0f;
            OutriggerProgress = 0f;
            BroadcastState();
            return true;
        }

        public bool TryRetractOutriggers(out string reason)
        {
            reason = null;
            if (!IsSidelifter) { reason = "Trailer is not a sidelifter."; return false; }
            if (SideliftPhase == SideliftPhase.Idle) return true;
            if (SideliftPhase != SideliftPhase.OutriggersPlanted)
            {
                reason = "Cannot retract outriggers while cranes are active.";
                return false;
            }
            AutoCycleActive = false;
            SideliftPhase = SideliftPhase.OutriggersRetracting;
            SideliftProgress = 0f;
            BroadcastState();
            return true;
        }

        private double ComputeSlotLocalY(IsoContainerDeployable container, byte slot, bool explicitCenter)
        {
            if (Spec.Kind == "40ft" && container != null && container.ExternalDimensions.Y < 7.0f)
            {
                if (slot == 1) return 2.9295;
                if (explicitCenter) return 0.0;
                return -2.9295;
            }
            return 0.0;
        }

        private static bool ContainersOverlap2DAndZ(
            double ax, double ay, double az, double aHeading, Vector3 aDims,
            double bx, double by, double bz, double bHeading, Vector3 bDims)
        {
            if (az >= bz + bDims.Z - 0.05 || bz >= az + aDims.Z - 0.05)
                return false;

            double halfAX = aDims.X * 0.5;
            double halfAY = aDims.Y * 0.5;
            double halfBX = bDims.X * 0.5;
            double halfBY = bDims.Y * 0.5;

            double cosA = Math.Cos(aHeading), sinA = Math.Sin(aHeading);
            double cosB = Math.Cos(bHeading), sinB = Math.Sin(bHeading);

            // AC local X = (cosH, -sinH), local Y = (sinH, cosH)
            double uAx = cosA, uAy = -sinA;
            double vAx = sinA, vAy = cosA;
            double uBx = cosB, uBy = -sinB;
            double vBx = sinB, vBy = cosB;

            double dx = bx - ax;
            double dy = by - ay;

            bool SeparatedOnAxis(double axisX, double axisY)
            {
                double dist = Math.Abs(dx * axisX + dy * axisY);
                double projA = halfAX * Math.Abs(uAx * axisX + uAy * axisY) + halfAY * Math.Abs(vAx * axisX + vAy * axisY);
                double projB = halfBX * Math.Abs(uBx * axisX + uBy * axisY) + halfBY * Math.Abs(vBx * axisX + vBy * axisY);
                return dist >= projA + projB - 1e-3;
            }

            if (SeparatedOnAxis(uAx, uAy)) return false;
            if (SeparatedOnAxis(vAx, vAy)) return false;
            if (SeparatedOnAxis(uBx, uBy)) return false;
            if (SeparatedOnAxis(vBx, vBy)) return false;
            return true;
        }

        public bool TryStartSideliftOffload(sbyte side, bool autoCycle, out string reason, Player actor = null)
        {
            reason = null;
            if (!IsSidelifter) { reason = "Trailer is not a sidelifter."; return false; }
            if (MountedContainerGuid == 0) { reason = "No mounted container to offload."; return false; }

            var container = DeployableManager.GetDeployable(MountedContainerGuid) as IsoContainerDeployable;
            if (container == null || container.IsDestroyed || container.IsPacked)
            {
                reason = "Mounted container is unavailable.";
                return false;
            }

            if (!autoCycle && SideliftPhase != SideliftPhase.OutriggersPlanted)
            {
                reason = "ISO 3874: Deploy stabilizing outriggers before lifting.";
                return false;
            }
            if (autoCycle && SideliftPhase != SideliftPhase.Idle && SideliftPhase != SideliftPhase.OutriggersPlanted)
            {
                reason = "Sidelifter operation already in progress.";
                return false;
            }

            if (!CheckTractorParked(out reason)) return false;

            if (container.DoorState != ContainerDoorState.Closed || container.DoorProgress > 0.01f)
            {
                reason = "ISO 3874: Close and latch container doors before lifting.";
                return false;
            }

            if (!autoCycle && TwistlockLocked)
            {
                reason = "ISO 3874: Unlock chassis twistlocks before offloading.";
                return false;
            }

            sbyte effSide = side == 0 ? SideliftSide : (side < 0 ? (sbyte)-1 : (sbyte)1);
            if (SideliftPhase == SideliftPhase.OutriggersPlanted && effSide != SideliftSide)
            {
                reason = "Retract outriggers before switching side.";
                return false;
            }
            double spanY = SidelifterKinematics.ComputeCraneSpanY(container.Kind);
            double slotLocalY = ComputeSlotLocalY(container, ContainerSlot, ContainerExplicitCenter);
            if (!CheckOutriggerAndDropTerrain(effSide, spanY, slotLocalY, out double dropZ, out reason))
                return false;

            var (tx, ty, tz) = GetGlobalPose();
            var (dxOff, dyOff, _) = TrailerKinematics.RotateByOrientation(HeadingRad, 0.0, 0.0, effSide * SidelifterKinematics.SidelifterOutreachX, slotLocalY, 0.0);
            double dropX = tx + dxOff;
            double dropY = ty + dyOff;

            foreach (var d in DeployableManager.GetAll())
            {
                if (d is IsoContainerDeployable other && other != container && !other.IsDestroyed && !other.IsPacked && other.IsActive)
                {
                    var oGlobal = other.Location != null
                        ? Vehicle.ToGlobal(other.Location)
                        : ((double)other.Position.X, (double)other.Position.Y, (double)other.Position.Z);
                    if (ContainersOverlap2DAndZ(
                        dropX, dropY, dropZ, HeadingRad, container.ExternalDimensions,
                        oGlobal.Item1, oGlobal.Item2, oGlobal.Item3, other.HeadingRad, other.ExternalDimensions))
                    {
                        reason = "ISO 3874: Another container obstructs the sidelifter drop zone.";
                        return false;
                    }
                }
            }

            SideliftIsLoad = false;
            SideliftSide = effSide;
            CraneSpanY = (float)spanY;
            TransferContainerGuid = container.Guid.Full;
            TransferSlot = ContainerSlot;
            TransferExplicitCenter = ContainerExplicitCenter;
            TransferGroundLocalZ = dropZ - tz;
            AutoCycleActive = autoCycle;

            if (SideliftPhase == SideliftPhase.Idle)
            {
                SideliftPhase = SideliftPhase.OutriggersDeploying;
                SideliftProgress = 0f;
                OutriggerProgress = 0f;
            }
            else
            {
                if (autoCycle) TwistlockLocked = false;
                SideliftPhase = SideliftPhase.CranesPositioning;
                SideliftProgress = 0f;
                OutriggerProgress = 1f;
            }

            EmitSideliftEvent(VehicleEventKind.SideliftStarted, actor, container.Guid.Full, effSide);
            BroadcastState();
            return true;
        }

        public bool TryStartSideliftLoad(uint containerGuid, sbyte side, bool autoCycle, out string reason, Player actor = null)
        {
            reason = null;
            if (!IsSidelifter) { reason = "Trailer is not a sidelifter."; return false; }
            if (MountedContainerGuid != 0) { reason = "Trailer already carries a mounted container."; return false; }

            if (!autoCycle && SideliftPhase != SideliftPhase.OutriggersPlanted)
            {
                reason = "ISO 3874: Deploy stabilizing outriggers before lifting.";
                return false;
            }
            if (autoCycle && SideliftPhase != SideliftPhase.Idle && SideliftPhase != SideliftPhase.OutriggersPlanted)
            {
                reason = "Sidelifter operation already in progress.";
                return false;
            }

            if (!CheckTractorParked(out reason)) return false;

            var (tx, ty, tz) = GetGlobalPose();
            IsoContainerDeployable container = null;
            if (containerGuid != 0)
            {
                container = DeployableManager.GetDeployable(containerGuid) as IsoContainerDeployable;
            }
            else
            {
                double bestSq = 12.0 * 12.0;
                foreach (var d in DeployableManager.GetAll())
                {
                    if (d is IsoContainerDeployable cand && !cand.IsDestroyed && cand.IsActive && !cand.IsPacked &&
                        cand.MountedOnTrailerGuid == 0 && !IsContainerInSideliftTransfer(cand.Guid.Full, Guid.Full) &&
                        CanFitContainer(cand))
                    {
                        var cp = cand.Position;
                        double dSq = (cp.X - tx) * (cp.X - tx) + (cp.Y - ty) * (cp.Y - ty);
                        if (dSq <= bestSq)
                        {
                            bestSq = dSq;
                            container = cand;
                        }
                    }
                }
            }

            if (container == null || container.IsDestroyed || container.IsPacked || !container.IsActive)
            {
                reason = "No grounded ISO container found within crane reach.";
                return false;
            }
            if (container.MountedOnTrailerGuid != 0)
            {
                reason = "Target container is already mounted on a trailer.";
                return false;
            }
            if (IsContainerInSideliftTransfer(container.Guid.Full, Guid.Full))
            {
                reason = "Target container is currently claimed by another sidelifter.";
                return false;
            }
            if (!CanFitContainer(container))
            {
                reason = "Container is incompatible with this sidelifter.";
                return false;
            }
            if (container.DoorState != ContainerDoorState.Closed || container.DoorProgress > 0.01f)
            {
                reason = "ISO 3874: Close and latch container doors before lifting.";
                return false;
            }

            var cGlobal = container.Location != null
                ? Vehicle.ToGlobal(container.Location)
                : (container.Position.X, container.Position.Y, container.Position.Z);
            double dx = cGlobal.Item1 - tx;
            double dy = cGlobal.Item2 - ty;
            double cosH = Math.Cos(HeadingRad);
            double sinH = Math.Sin(HeadingRad);
            double localX = dx * cosH - dy * sinH;
            double localY = dx * sinH + dy * cosH;

            sbyte detectedSide = localX < 0.0 ? (sbyte)-1 : (sbyte)1;
            sbyte effSide = side == 0 ? detectedSide : (side < 0 ? (sbyte)-1 : (sbyte)1);
            if (SideliftPhase == SideliftPhase.OutriggersPlanted && effSide != SideliftSide)
            {
                reason = "Retract outriggers before switching side.";
                return false;
            }
            if (side != 0 && effSide != detectedSide)
            {
                reason = "Container is on the opposite side of the sidelifter.";
                return false;
            }
            if (Math.Abs(localX) < 1.8 || Math.Abs(localX) > 6.2 || Math.Abs(localY) > 4.5)
            {
                reason = "Container is outside sidelifter crane reach (2.0-6.0 m lateral).";
                return false;
            }

            byte slot = 0;
            bool explicitCenter = false;
            if (container.ExternalDimensions.Y < 7.0f)
            {
                if (localY > 1.2) slot = 1;
                else if (localY < -1.2) slot = 2;
                else explicitCenter = true;
            }
            double slotLocalY = ComputeSlotLocalY(container, slot, explicitCenter);
            double spanY = SidelifterKinematics.ComputeCraneSpanY(container.Kind);
            if (!CheckOutriggerAndDropTerrain(effSide, spanY, slotLocalY, out _, out reason))
                return false;

            TwistlockLocked = false;
            SideliftIsLoad = true;
            SideliftSide = effSide;
            CraneSpanY = (float)spanY;
            TransferContainerGuid = container.Guid.Full;
            TransferSlot = slot;
            TransferExplicitCenter = explicitCenter;
            TransferGroundLocalZ = cGlobal.Item3 - tz;
            AutoCycleActive = autoCycle;

            if (SideliftPhase == SideliftPhase.Idle)
            {
                SideliftPhase = SideliftPhase.OutriggersDeploying;
                SideliftProgress = 0f;
                OutriggerProgress = 0f;
            }
            else
            {
                SideliftPhase = SideliftPhase.CranesPositioning;
                SideliftProgress = 0f;
                OutriggerProgress = 1f;
            }

            EmitSideliftEvent(VehicleEventKind.SideliftStarted, actor, container.Guid.Full, effSide);
            BroadcastState();
            return true;
        }

        public bool CancelSidelift(out string reason)
        {
            reason = null;
            if (!IsSidelifter) { reason = "Trailer is not a sidelifter."; return false; }
            if (SideliftPhase == SideliftPhase.Idle) return true;
            if (SideliftPhase >= SideliftPhase.Hoisting && SideliftPhase <= SideliftPhase.Lowering)
            {
                reason = "ISO 3874: Cannot cancel sidelift while container is suspended mid-air.";
                return false;
            }

            AutoCycleActive = false;
            TransferContainerGuid = 0;
            SideliftIsLoad = false;

            if (SideliftPhase == SideliftPhase.OutriggersDeploying)
            {
                SideliftPhase = SideliftPhase.OutriggersRetracting;
                SideliftProgress = Math.Clamp(1.0f - OutriggerProgress, 0f, 1f);
            }
            else if (SideliftPhase == SideliftPhase.OutriggersPlanted)
            {
                SideliftPhase = SideliftPhase.OutriggersRetracting;
                SideliftProgress = 0f;
            }
            else if (SideliftPhase == SideliftPhase.CranesPositioning || SideliftPhase == SideliftPhase.CranesLatched)
            {
                SideliftPhase = SideliftPhase.CranesStowing;
                SideliftProgress = 0f;
            }

            BroadcastState();
            return true;
        }

        public void OnTransferContainerDestroyed(bool fromLandblockUnload = false)
        {
            TransferContainerGuid = 0;
            SideliftIsLoad = false;
            if (SideliftPhase >= SideliftPhase.CranesPositioning && SideliftPhase <= SideliftPhase.Releasing)
            {
                SideliftPhase = SideliftPhase.CranesStowing;
                SideliftProgress = 0f;
            }
            else if (AutoCycleActive && SideliftPhase == SideliftPhase.OutriggersDeploying)
            {
                SideliftPhase = SideliftPhase.OutriggersRetracting;
                SideliftProgress = Math.Clamp(1.0f - OutriggerProgress, 0f, 1f);
            }
            else if (SideliftPhase != SideliftPhase.CranesStowing && SideliftPhase != SideliftPhase.OutriggersRetracting)
            {
                AutoCycleActive = false;
            }
            if (!fromLandblockUnload && !IsDestroyed)
                BroadcastState();
        }

        private void UpdateTransferContainerPose()
        {
            if (TransferContainerGuid == 0) return;
            var container = DeployableManager.GetDeployable(TransferContainerGuid) as IsoContainerDeployable;
            if (container == null || container.IsDestroyed)
            {
                OnTransferContainerDestroyed();
                return;
            }

            double slotLocalY = ComputeSlotLocalY(container, TransferSlot, TransferExplicitCenter);
            var localPose = SidelifterKinematics.EvaluateContainerLocalPose(
                SideliftPhase,
                SideliftProgress,
                SideliftSide,
                SideliftIsLoad,
                Spec.DeckZ,
                TransferGroundLocalZ,
                slotLocalY);

            var (tx, ty, tz) = GetGlobalPose();
            var (dx, dy, dz) = TrailerKinematics.RotateByOrientation(
                HeadingRad, PitchRadD, BankRad,
                localPose.X, localPose.Y, localPose.Z);

            var tractor = CoupledTractorGuid != 0 ? VehicleManager.Get(CoupledTractorGuid) : null;
            container.SetWorldPose(tx + dx, ty + dy, tz + dz, HeadingRad, PitchRadD, BankRad);
            VehicleManager.MoveAuxWorldObject(container, container.Location, tractor);
        }

        private void CompleteTouchdown()
        {
            var container = TransferContainerGuid != 0
                ? DeployableManager.GetDeployable(TransferContainerGuid) as IsoContainerDeployable
                : null;
            var tractor = CoupledTractorGuid != 0 ? VehicleManager.Get(CoupledTractorGuid) : null;

            if (container != null && !container.IsDestroyed)
            {
                if (!SideliftIsLoad)
                {
                    double slotLocalY = ComputeSlotLocalY(container, TransferSlot, TransferExplicitCenter);
                    var (tx, ty, tz) = GetGlobalPose();
                    var (dx, dy, _) = TrailerKinematics.RotateByOrientation(
                        HeadingRad, PitchRadD, BankRad,
                        SideliftSide * SidelifterKinematics.SidelifterOutreachX, slotLocalY, 0.0);
                    double dropX = tx + dx;
                    double dropY = ty + dy;
                    double gz = VehicleManager.SampleTrailerTerrainZ(dropX, dropY, tz);
                    double targetZ = double.IsFinite(gz) ? gz : tz;

                    MountedContainerGuid = 0;
                    ContainerSlot = 0;
                    ContainerExplicitCenter = false;
                    TwistlockLocked = false;
                    container.MountedOnTrailerGuid = 0;
                    container.SetWorldPose(dropX, dropY, targetZ, HeadingRad, 0.0, 0.0);
                    VehicleManager.MoveAuxWorldObject(container, container.Location, tractor);
                    container.BroadcastState();

                    if (tractor != null && tractor.HitchedTrailerGuid == Guid.Full)
                    {
                        tractor.GroundState.TowMassMul = TrailerKinematics.TowMassEmptyChassis;
                        tractor.TrailerFlags = ComputeTrailerFlags();
                        tractor.PilotStateAcc = 1.0;
                        tractor.ObserverStateAcc = 1.0;
                    }
                }
                else
                {
                    MountedContainerGuid = container.Guid.Full;
                    ContainerSlot = TransferSlot;
                    ContainerExplicitCenter = TransferExplicitCenter;
                    container.MountedOnTrailerGuid = Guid.Full;
                    TwistlockLocked = true;
                    SyncMountedContainerPose(container);
                    VehicleManager.MoveAuxWorldObject(container, container.Location, tractor);
                    container.BroadcastState();

                    if (tractor != null && tractor.HitchedTrailerGuid == Guid.Full)
                    {
                        tractor.GroundState.TowMassMul = TrailerKinematics.TowMassLoaded;
                        tractor.TrailerFlags = ComputeTrailerFlags();
                        tractor.PilotStateAcc = 1.0;
                        tractor.ObserverStateAcc = 1.0;
                    }
                }

                EmitSideliftEvent(VehicleEventKind.SideliftComplete, null, container.Guid.Full, SideliftSide);
            }
        }

        public void TickSidelifter(double dt)
        {
            if (!IsSidelifter || IsDestroyed || IsPacked)
                return;
            if (SideliftPhase == SideliftPhase.Idle || SideliftPhase == SideliftPhase.OutriggersPlanted)
                return;
            if (!double.IsFinite(dt) || dt <= 0.0)
                return;

            double remaining = dt;
            bool transitioned = false;

            while (remaining > 1e-9 &&
                   SideliftPhase != SideliftPhase.Idle &&
                   SideliftPhase != SideliftPhase.OutriggersPlanted)
            {
                double dur = SidelifterKinematics.GetPhaseDuration(SideliftPhase);
                if (dur <= 0.0) break;

                double step = Math.Min(remaining, Math.Max(0.0, (1.0 - SideliftProgress) * dur));
                SideliftProgress = (float)Math.Clamp(SideliftProgress + step / dur, 0.0, 1.0);
                remaining -= step;

                if (SideliftPhase == SideliftPhase.OutriggersDeploying)
                    OutriggerProgress = SideliftProgress;
                else if (SideliftPhase == SideliftPhase.OutriggersRetracting)
                    OutriggerProgress = Math.Clamp(1.0f - SideliftProgress, 0f, 1f);

                if (SideliftPhase >= SideliftPhase.Hoisting && SideliftPhase <= SideliftPhase.Lowering)
                    UpdateTransferContainerPose();

                if (SideliftProgress >= 1.0f - 1e-6f)
                {
                    transitioned = true;
                    switch (SideliftPhase)
                    {
                        case SideliftPhase.OutriggersDeploying:
                            OutriggerProgress = 1.0f;
                            if (AutoCycleActive && TransferContainerGuid != 0)
                            {
                                var c = DeployableManager.GetDeployable(TransferContainerGuid) as IsoContainerDeployable;
                                if (c == null || c.IsDestroyed || c.DoorState != ContainerDoorState.Closed || c.DoorProgress > 0.01f ||
                                    (SideliftIsLoad && (c.MountedOnTrailerGuid != 0 || IsContainerInSideliftTransfer(c.Guid.Full, Guid.Full))) ||
                                    (!SideliftIsLoad && c.MountedOnTrailerGuid != Guid.Full) ||
                                    !CheckTractorParked(out _))
                                {
                                    uint reasonAux = (uint)SideliftRefusalReason.Generic;
                                    if (c != null && !c.IsDestroyed)
                                    {
                                        if (c.DoorState != ContainerDoorState.Closed || c.DoorProgress > 0.01f)
                                            reasonAux = (uint)SideliftRefusalReason.DoorsOpen;
                                        else if (!CheckTractorParked(out _))
                                            reasonAux = (uint)SideliftRefusalReason.TractorNotParked;
                                        else if ((SideliftIsLoad && (c.MountedOnTrailerGuid != 0 || IsContainerInSideliftTransfer(c.Guid.Full, Guid.Full))) ||
                                                 (!SideliftIsLoad && c.MountedOnTrailerGuid != Guid.Full))
                                            reasonAux = (uint)SideliftRefusalReason.ZoneObstructed;
                                    }
                                    else if (!CheckTractorParked(out _))
                                    {
                                        reasonAux = (uint)SideliftRefusalReason.TractorNotParked;
                                    }
                                    AutoCycleActive = false;
                                    TransferContainerGuid = 0;
                                    SideliftPhase = SideliftPhase.OutriggersPlanted;
                                    SideliftProgress = 0f;
                                    EmitSideliftEvent(VehicleEventKind.SideliftRefused, null, c?.Guid.Full ?? 0, SideliftSide, auxOverride: reasonAux);
                                }
                                else
                                {
                                    if (!SideliftIsLoad) TwistlockLocked = false;
                                    SideliftPhase = SideliftPhase.CranesPositioning;
                                    SideliftProgress = 0f;
                                }
                            }
                            else
                            {
                                SideliftPhase = SideliftPhase.OutriggersPlanted;
                                SideliftProgress = 0f;
                            }
                            break;

                        case SideliftPhase.CranesPositioning:
                            SideliftPhase = SideliftPhase.CranesLatched;
                            SideliftProgress = 0f;
                            break;

                        case SideliftPhase.CranesLatched:
                            SideliftPhase = SideliftPhase.Hoisting;
                            SideliftProgress = 0f;
                            break;

                        case SideliftPhase.Hoisting:
                            SideliftPhase = SideliftPhase.Swinging;
                            SideliftProgress = 0f;
                            break;

                        case SideliftPhase.Swinging:
                            SideliftPhase = SideliftPhase.Lowering;
                            SideliftProgress = 0f;
                            break;

                        case SideliftPhase.Lowering:
                            SideliftPhase = SideliftPhase.Releasing;
                            SideliftProgress = 0f;
                            CompleteTouchdown();
                            break;

                        case SideliftPhase.Releasing:
                            SideliftPhase = SideliftPhase.CranesStowing;
                            SideliftProgress = 0f;
                            TransferContainerGuid = 0;
                            break;

                        case SideliftPhase.CranesStowing:
                            SideliftIsLoad = false;
                            if (AutoCycleActive)
                            {
                                SideliftPhase = SideliftPhase.OutriggersRetracting;
                                SideliftProgress = 0f;
                            }
                            else
                            {
                                SideliftPhase = SideliftPhase.OutriggersPlanted;
                                SideliftProgress = 0f;
                            }
                            break;

                        case SideliftPhase.OutriggersRetracting:
                            SideliftPhase = SideliftPhase.Idle;
                            SideliftProgress = 0f;
                            OutriggerProgress = 0f;
                            AutoCycleActive = false;
                            TransferContainerGuid = 0;
                            SideliftIsLoad = false;
                            break;
                    }
                }
            }

            _phaseBroadcastAcc += dt;
            if (transitioned || _phaseBroadcastAcc >= 0.066)
            {
                _phaseBroadcastAcc = 0.0;
                BroadcastState();
                if (TransferContainerGuid != 0)
                {
                    var tc = DeployableManager.GetDeployable(TransferContainerGuid) as IsoContainerDeployable;
                    tc?.BroadcastState();
                }
            }
        }

        public override void Tick(double elapsedSeconds)
        {
            base.Tick(elapsedSeconds);
            TickSidelifter(elapsedSeconds);
        }

        private bool CheckTractorStoppedForRack(out string reason)
        {
            reason = null;
            if (CoupledTractorGuid != 0)
            {
                var tractor = VehicleManager.Get(CoupledTractorGuid);
                if (tractor != null && !tractor.IsDestroyed && !tractor.IsParked &&
                    Math.Max(Math.Abs(tractor.State.Speed), Math.Abs(tractor.GroundState.Speed)) > 0.25)
                {
                    reason = "Stop tractor before operating pallet jack rack.";
                    return false;
                }
            }
            return true;
        }

        public bool TryStowPalletJack(PalletJackDeployable jack, out string reason)
        {
            reason = null;
            if (!IsSidelifter) { reason = "Only sidelifter trailers have an under-frame pallet jack rack."; return false; }
            if (!CheckTractorStoppedForRack(out reason)) return false;
            if (StowedPalletJackGuid != 0) { reason = "Trailer pallet jack rack is already occupied."; return false; }
            if (jack == null || jack.IsDestroyed || jack.IsPacked) { reason = "Pallet jack unavailable."; return false; }
            if (jack.StowedOnTrailerGuid != 0) { reason = "Pallet jack is already stowed on a trailer."; return false; }
            if (jack.OperatorPlayerGuid != 0) { reason = "Release pallet jack before stowing on rack."; return false; }
            if (jack.CarriedWcid != 0) { reason = "Unload pallet jack cargo before stowing on rack."; return false; }

            var (tx, ty, tz) = GetGlobalPose();
            var jPos = jack.GlobalPosition;
            double distSq = (jPos.X - tx) * (jPos.X - tx) + (jPos.Y - ty) * (jPos.Y - ty) + (jPos.Z - tz) * (jPos.Z - tz);
            if (distSq > 6.5 * 6.5)
            {
                reason = "Move pallet jack within 6.5 m of trailer rack to stow.";
                return false;
            }

            StowedPalletJackGuid = jack.Guid.Full;
            jack.StowedOnTrailerGuid = Guid.Full;
            jack.IsActive = false;
            jack.OnContainerRampOrFloor = false;
            SyncStowedPalletJackPose(jack);
            VehicleManager.MoveAuxWorldObject(jack, jack.Location, null);
            jack.BroadcastState();
            BroadcastState();
            return true;
        }

        public void SyncStowedPalletJackPose(PalletJackDeployable jack)
        {
            if (jack == null || jack.IsDestroyed) return;
            var (tx, ty, tz) = GetGlobalPose();
            var (rx, ry, rz) = TrailerKinematics.RotateByOrientation(HeadingRad, PitchRadD, BankRad, -0.95, -1.6, 0.55);
            jack.SetWorldPose(tx + rx, ty + ry, tz + rz, HeadingRad);
        }

        public bool TryDeployPalletJack(Player actor, out PalletJackDeployable jack, out string reason, sbyte side = 1)
        {
            jack = null;
            reason = null;
            if (!IsSidelifter) { reason = "Trailer has no pallet jack rack."; return false; }
            if (!CheckTractorStoppedForRack(out reason)) return false;
            if (StowedPalletJackGuid == 0) { reason = "No pallet jack stowed in trailer rack."; return false; }

            jack = DeployableManager.GetDeployable(StowedPalletJackGuid) as PalletJackDeployable;
            StowedPalletJackGuid = 0;
            if (jack == null || jack.IsDestroyed)
            {
                BroadcastState();
                reason = "Stowed pallet jack no longer exists.";
                return false;
            }

            sbyte effSide = side < 0 ? (sbyte)-1 : (sbyte)1;
            var (tx, ty, tz) = GetGlobalPose();
            var (dx, dy, _) = TrailerKinematics.RotateByOrientation(HeadingRad, 0.0, 0.0, effSide * 2.1, -1.6, 0.0);
            double wx = tx + dx;
            double wy = ty + dy;
            double gz = VehicleManager.SampleTrailerTerrainZ(wx, wy, tz);
            double targetZ = double.IsFinite(gz) ? gz : tz;

            jack.StowedOnTrailerGuid = 0;
            jack.IsActive = true;
            jack.OnContainerRampOrFloor = false;
            jack.SetWorldPose(wx, wy, targetZ, HeadingRad);
            VehicleManager.MoveAuxWorldObject(jack, jack.Location, null);
            jack.BroadcastState();
            BroadcastState();
            return true;
        }

        public VehicleTrailerStateMsg CreateTrailerStateMsg()
        {
            return new VehicleTrailerStateMsg
            {
                TrailerGuid = Guid.Full,
                Kind = (uint)Kind,
                Cell = Location?.Cell ?? 0,
                Position = Location != null ? Location.Pos : Vector3.Zero, // wire contract: landblock-local Location.Pos
                Heading = (float)HeadingRad,
                Pitch = (float)PitchRadD,
                Bank = (float)BankRad,
                CoupledTractorGuid = CoupledTractorGuid,
                MountedContainerGuid = MountedContainerGuid,
                ContainerSlot = ContainerSlot,
                TrailerFlags = ComputeTrailerFlags(),
                Reserved = 0,
                OwnerGuid = DeployerPlayerGuid,
                SideliftPhase = (byte)SideliftPhase,
                SideliftSide = SideliftSide,
                SideliftFlags = ComputeSideliftFlags(),
                Reserved7 = 0,
                SideliftProgress = SideliftProgress,
                OutriggerProgress = OutriggerProgress,
                CraneSpanY = CraneSpanY,
                StowedPalletJackGuid = StowedPalletJackGuid,
                TransferContainerGuid = TransferContainerGuid,
            };
        }

        public override void BroadcastState(float range = 600.0f)
        {
            if (Location == null) return;
            var deployer = DeployerPlayerGuid != 0 ? PlayerManager.GetOnlinePlayer(DeployerPlayerGuid) : null;
            VehicleManager.BroadcastNear(Location, range, deployer, () => CreateTrailerStateMsg());
        }

        protected override bool BroadcastDespawnOnDestroy => false;

        public override void Destroy(bool raiseNotifyOfDestructionEvent = true, bool fromLandblockUnload = false)
        {
            if (IsDestroyed) return;

            if (CoupledTractorGuid != 0)
            {
                var tractor = VehicleManager.Get(CoupledTractorGuid);
                if (tractor != null && tractor.HitchedTrailerGuid == Guid.Full)
                {
                    tractor.HitchedTrailerGuid = 0;
                    tractor.TrailerHeading = 0f;
                    tractor.TrailerPitch = 0f;
                    tractor.TrailerFlags = 0;
                    tractor.TrailerState = default;
                    tractor.GroundState.TowMassMul = TrailerKinematics.TowMassBobtail;
                    tractor.PilotStateAcc = 1.0;
                    tractor.ObserverStateAcc = 1.0;
                }
                CoupledTractorGuid = 0;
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

            bool IsStraddlingOtherLandblock(WorldObject aux) =>
                (aux.CurrentLandblock != null && aux.CurrentLandblock != CurrentLandblock) ||
                (aux.Location != null && Location != null && aux.Location.LandblockId != Location.LandblockId);

            uint prevMountedGuid = MountedContainerGuid;
            if (prevMountedGuid != 0)
            {
                var container = DeployableManager.GetDeployable(prevMountedGuid) as IsoContainerDeployable;
                MountedContainerGuid = 0;
                ContainerSlot = 0;
                ContainerExplicitCenter = false;
                TwistlockLocked = false;
                if (container != null && !container.IsDestroyed)
                {
                    container.MountedOnTrailerGuid = 0;
                    if (!fromLandblockUnload || IsStraddlingOtherLandblock(container))
                    {
                        var (cx, cy, cz) = container.Location != null
                            ? Vehicle.ToGlobal(container.Location)
                            : (container.Position.X, container.Position.Y, container.Position.Z);
                        var gz = VehicleManager.SampleTrailerTerrainZ(cx, cy, cz - Spec.DeckZ);
                        var targetZ = double.IsFinite(gz) ? gz : Math.Max(0.0, cz - Spec.DeckZ);
                        container.SetWorldPose(cx, cy, targetZ, container.HeadingRad, 0.0, 0.0);
                        VehicleManager.MoveAuxWorldObject(container, container.Location, null);
                        container.BroadcastState();
                    }
                }
            }

            if (TransferContainerGuid != 0 && TransferContainerGuid != prevMountedGuid)
            {
                var tc = DeployableManager.GetDeployable(TransferContainerGuid) as IsoContainerDeployable;
                TransferContainerGuid = 0;
                if (tc != null && !tc.IsDestroyed)
                {
                    tc.MountedOnTrailerGuid = 0;
                    if (!fromLandblockUnload || IsStraddlingOtherLandblock(tc))
                    {
                        var (cx, cy, _) = tc.Location != null
                            ? Vehicle.ToGlobal(tc.Location)
                            : (tc.Position.X, tc.Position.Y, tc.Position.Z);
                        var (_, _, tz) = GetGlobalPose();
                        var gz = VehicleManager.SampleTrailerTerrainZ(cx, cy, tz);
                        var targetZ = double.IsFinite(gz) ? gz : tz;
                        tc.SetWorldPose(cx, cy, targetZ, tc.HeadingRad, 0.0, 0.0);
                        VehicleManager.MoveAuxWorldObject(tc, tc.Location, null);
                        tc.BroadcastState();
                    }
                }
            }

            if (StowedPalletJackGuid != 0)
            {
                var jack = DeployableManager.GetDeployable(StowedPalletJackGuid) as PalletJackDeployable;
                StowedPalletJackGuid = 0;
                if (jack != null && !jack.IsDestroyed)
                {
                    jack.StowedOnTrailerGuid = 0;
                    jack.IsActive = true;
                    if (!fromLandblockUnload || IsStraddlingOtherLandblock(jack))
                    {
                        double dropX, dropY, fallbackZ;
                        if (fromLandblockUnload && IsStraddlingOtherLandblock(jack))
                        {
                            var jackGlobal = jack.Location != null
                                ? Vehicle.ToGlobal(jack.Location)
                                : ((double)jack.GlobalPosition.X, (double)jack.GlobalPosition.Y, (double)jack.GlobalPosition.Z);
                            dropX = jackGlobal.Item1;
                            dropY = jackGlobal.Item2;
                            fallbackZ = jackGlobal.Item3;
                        }
                        else
                        {
                            var (tx, ty, tz) = GetGlobalPose();
                            dropX = tx;
                            dropY = ty;
                            fallbackZ = tz;
                        }
                        var gz = VehicleManager.SampleTrailerTerrainZ(dropX, dropY, fallbackZ);
                        var targetZ = double.IsFinite(gz) ? gz : fallbackZ;
                        jack.SetWorldPose(dropX, dropY, targetZ, HeadingRad);
                        VehicleManager.MoveAuxWorldObject(jack, jack.Location, null);
                        jack.BroadcastState();
                    }
                }
            }

            base.Destroy(raiseNotifyOfDestructionEvent, fromLandblockUnload);
        }
    }
}
